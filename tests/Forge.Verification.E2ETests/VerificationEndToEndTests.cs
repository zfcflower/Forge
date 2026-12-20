using Forge.Abstractions;
using Forge.Verification;
using Forge.Verification.Specs;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.Verification.E2ETests;

public sealed class VerificationEndToEndTests
{
    [Fact]
    [SpecRule("verification-1")]
    [SpecRule("verification-5")]
    public async Task Real_workspace_lock_freezes_contract_files_blocks_writes_and_detects_tamper_while_sqlite_data_survives()
    {
        var root = TempWorkspace.Create("forge-verify-e2e-");
        try
        {
            var workspace = TempWorkspace.WriteSampleWorkspace(root);
            var policy = VerificationPolicy.Default;
            var engine = new VerificationEngine(Path.Combine(root, "data"));
            var guard = new VerificationToolGuard(engine, _ => policy);

            var dbPath = Path.Combine(workspace, "cache", "sample.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            await using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE items(id INTEGER PRIMARY KEY, name TEXT NOT NULL); INSERT INTO items(id, name) VALUES (1, 'locked');";
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var dbHash = WorkspaceFiles.HashFile(dbPath);
            Assert.NotNull(dbHash);

            var productWrite = Request(workspace, "write", """{"path":"src/Demo/App.cs","content":"public static class App {}"}""");
            var blockedBeforeLock = await guard.BeforeCallAsync(productWrite, TestContext.Current.CancellationToken);
            Assert.False(blockedBeforeLock.Allow);
            Assert.Contains("not locked", blockedBeforeLock.Reason, StringComparison.OrdinalIgnoreCase);

            var lockResult = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
            Assert.True(lockResult.Succeeded, lockResult.Report.ToJson());
            Assert.Equal(ContractPhase.Locked, engine.StateFor(workspace).Phase);

            var frozenSpecWrite = Request(workspace, "write", """{"path":"src/Demo/SPEC.md","content":"changed"}""");
            var deniedFrozen = await guard.BeforeCallAsync(frozenSpecWrite, TestContext.Current.CancellationToken);
            Assert.False(deniedFrozen.Allow);
            Assert.Contains("frozen", deniedFrozen.Reason, StringComparison.OrdinalIgnoreCase);

            var layerWrite = Request(workspace, "edit", """{"path":"tests/Demo.E2ETests/ContractTests.cs","oldString":"a","newString":"b"}""");
            var deniedLayer = await guard.BeforeCallAsync(layerWrite, TestContext.Current.CancellationToken);
            Assert.False(deniedLayer.Allow);

            var policyWrite = Request(workspace, "write", """{"path":".forge/verification.json","content":"{}"}""");
            var deniedPolicy = await guard.BeforeCallAsync(policyWrite, TestContext.Current.CancellationToken);
            Assert.False(deniedPolicy.Allow);
            Assert.Contains("Settings", deniedPolicy.Reason, StringComparison.Ordinal);

            var productAllowed = await guard.BeforeCallAsync(productWrite, TestContext.Current.CancellationToken);
            Assert.True(productAllowed.Allow, productAllowed.Reason);
            var afterProduct = await guard.AfterCallAsync(productWrite, TestContext.Current.CancellationToken);
            Assert.True(afterProduct.Allow, afterProduct.Reason);

            // A direct out-of-band write simulates a shell/plugin bypassing argument inspection; the post-call integrity
            // check must catch it and mark the contract tampered.
            await File.WriteAllTextAsync(
                Path.Combine(workspace, "src/Demo/SPEC.md"),
                File.ReadAllText(Path.Combine(workspace, "src/Demo/SPEC.md")) + "\nchanged\n",
                TestContext.Current.CancellationToken);
            var drift = await guard.AfterCallAsync(
                new ToolGuardRequest("shell", """{"command":"mutated spec"}""", ToolSideEffect.Execute, workspace),
                TestContext.Current.CancellationToken);
            Assert.False(drift.Allow);
            Assert.Contains("drifted", drift.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);

            var blockedAfterTamper = await guard.BeforeCallAsync(productWrite, TestContext.Current.CancellationToken);
            Assert.False(blockedAfterTamper.Allow);
            Assert.Contains("tampered", blockedAfterTamper.Reason, StringComparison.OrdinalIgnoreCase);

            var snapshot = ContractSnapshotMapper.FromPersisted(engine.StateFor(workspace), policy, workspaceRevision: 2);
            ContractInvariants.Check(snapshot);
            Assert.Equal(dbHash, WorkspaceFiles.HashFile(dbPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-6")]
    public async Task Turn_gate_accepts_the_matching_receipt_and_rejects_a_stale_workspace_with_compact_gap_feedback()
    {
        var root = TempWorkspace.Create("forge-verify-gate-");
        try
        {
            var workspace = TempWorkspace.WriteManualWorkspace(root);
            var policy = VerificationPolicy.Default;
            var engine = new VerificationEngine(Path.Combine(root, "data"));
            var gate = new VerificationTurnGate(engine, _ => policy);

            gate.BeginTurn("s1", workspace);
            var readOnly = await gate.CheckAsync(
                new TurnCompletionContext("s1", "root", workspace, 0, HadSideEffects: false, RepairAttempt: 0),
                TestContext.Current.CancellationToken);
            Assert.True(readOnly.Allow);

            var verify = await engine.VerifyAsync(workspace, policy, new VerificationRequest(), TestContext.Current.CancellationToken);
            Assert.True(verify.Passed, verify.ToJson());
            Assert.True(engine.HasValidReceipt(workspace, policy));

            gate.BeginTurn("s1", workspace);
            var allowed = await gate.CheckAsync(
                new TurnCompletionContext("s1", "root", workspace, 0, HadSideEffects: true, RepairAttempt: 0),
                TestContext.Current.CancellationToken);
            Assert.True(allowed.Allow);

            var specPath = Path.Combine(workspace, "src/Demo/SPEC.md");
            gate.BeginTurn("s1", workspace);
            await File.AppendAllTextAsync(
                specPath,
                "\n- `demo-2` [e2e] Missing binding introduced after the receipt.\n",
                TestContext.Current.CancellationToken);
            var stale = await gate.CheckAsync(
                new TurnCompletionContext("s1", "root", workspace, 0, HadSideEffects: true, RepairAttempt: 0),
                TestContext.Current.CancellationToken);
            Assert.False(stale.Allow);
            Assert.NotNull(stale.Feedback);
            Assert.Contains("missing-rule-binding", stale.Feedback, StringComparison.Ordinal);
            Assert.Contains("demo-2", stale.Feedback, StringComparison.Ordinal);

            gate.BeginTurn("child-turn", workspace);
            await File.AppendAllTextAsync(specPath, "\n- `demo-3` [e2e] Another unbound rule.\n", TestContext.Current.CancellationToken);
            var childEdit = await gate.CheckAsync(
                new TurnCompletionContext("child-turn", "root", workspace, 0, HadSideEffects: false, RepairAttempt: 0),
                TestContext.Current.CancellationToken);
            Assert.False(childEdit.Allow);
            Assert.Contains("demo-3", childEdit.Feedback, StringComparison.Ordinal);
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-6")]
    public async Task Locked_workspace_rejects_drift_without_a_guard_call_even_on_a_read_only_gate_check()
    {
        var root = TempWorkspace.Create("forge-verify-gate-drift-");
        try
        {
            var workspace = TempWorkspace.WriteSampleWorkspace(root);
            var policy = VerificationPolicy.Default;
            var engine = new VerificationEngine(Path.Combine(root, "data"));
            var gate = new VerificationTurnGate(engine, _ => policy);
            var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
            Assert.True(locked.Succeeded, locked.Report.ToJson());

            gate.BeginTurn("s1", workspace);
            await File.AppendAllTextAsync(
                Path.Combine(workspace, "src", "Demo", "SPEC.md"),
                "\nchanged outside the guard\n",
                TestContext.Current.CancellationToken);
            engine.Invalidate(workspace);
            var decision = await gate.CheckAsync(
                new TurnCompletionContext("s1", "root", workspace, 0, HadSideEffects: false, RepairAttempt: 0),
                TestContext.Current.CancellationToken);

            Assert.False(decision.Allow);
            Assert.Contains("drifted", decision.Feedback, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);
            Assert.False(engine.HasValidReceipt(workspace, policy));
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-6")]
    public async Task Locked_workspace_with_unverified_change_since_lock_requires_verification_on_a_later_read_only_turn()
    {
        var root = TempWorkspace.Create("forge-verify-gate-since-lock-");
        try
        {
            var workspace = TempWorkspace.WriteManualWorkspace(root);
            var policy = VerificationPolicy.Default;
            var engine = new VerificationEngine(Path.Combine(root, "data"));
            var gate = new VerificationTurnGate(engine, _ => policy);
            var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
            Assert.True(locked.Succeeded, locked.Report.ToJson());

            // A background child finished after the previous root turn and the next root turn begins on the edited tree.
            await File.WriteAllTextAsync(
                Path.Combine(workspace, "src", "Demo", "Product.cs"),
                "public static class Product { }\n",
                TestContext.Current.CancellationToken);
            engine.Invalidate(workspace);
            gate.BeginTurn("s2", workspace);
            var decision = await gate.CheckAsync(
                new TurnCompletionContext("s2", "root", workspace, 0, HadSideEffects: false, RepairAttempt: 0),
                TestContext.Current.CancellationToken);

            Assert.True(decision.Allow, decision.Feedback);
            Assert.True(engine.HasValidReceipt(workspace, policy));
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-6")]
    public async Task Deactivating_a_verification_surface_during_a_turn_cannot_bypass_the_gate()
    {
        var root = TempWorkspace.Create("forge-verify-gate-deactivate-");
        try
        {
            var workspace = TempWorkspace.WriteManualWorkspace(root);
            var policy = VerificationPolicy.Default;
            var engine = new VerificationEngine(Path.Combine(root, "data"));
            var gate = new VerificationTurnGate(engine, _ => policy);
            gate.BeginTurn("s1", workspace);
            File.Delete(Path.Combine(workspace, "src", "Demo", "SPEC.md"));
            engine.Invalidate(workspace);

            var decision = await gate.CheckAsync(
                new TurnCompletionContext("s1", "root", workspace, 0, HadSideEffects: false, RepairAttempt: 0),
                TestContext.Current.CancellationToken);

            Assert.False(decision.Allow);
            Assert.Contains("no-active-specs", decision.Feedback, StringComparison.Ordinal);
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    private static ToolGuardRequest Request(string workspace, string tool, string argumentsJson) =>
        new(tool, argumentsJson, ToolSideEffect.Write, workspace, "session", 0);
}

internal static class TempWorkspace
{
    public static string Create(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return Path.GetFullPath(path);
    }

    public static void Delete(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    public static string WriteSampleWorkspace(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "src", "Demo"));
        Directory.CreateDirectory(Path.Combine(workspace, "tests", "Demo.E2ETests"));
        File.WriteAllText(
            Path.Combine(workspace, "src", "Demo", "SPEC.md"),
            """
            ---
            id: demo
            type: module-design
            title: Demo
            status: active
            ---

            ## Rules

            - `demo-1` [e2e] The demo boundary preserves input.
            """);
        File.WriteAllText(
            Path.Combine(workspace, "tests", "Demo.E2ETests", "Demo.E2ETests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        File.WriteAllText(
            Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractTests.cs"),
            """
            public sealed class ContractTests
            {
                [Fact]
                [SpecRule("demo-1")]
                public void Demo_boundary_is_stable() { }
            }
            """);
        return workspace;
    }

    public static string WriteManualWorkspace(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "src", "Demo"));
        File.WriteAllText(
            Path.Combine(workspace, "src", "Demo", "SPEC.md"),
            """
            ---
            id: demo
            type: module-design
            title: Demo
            status: active
            ---

            ## Rules

            - `demo-1` [manual] Human verification step.
            """);
        return workspace;
    }
}
