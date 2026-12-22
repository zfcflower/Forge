using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Verification;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>The shared guard, contract lifecycle tools and user-approval boundary.</summary>
public sealed class VerificationGuardTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-verify-guard-");
    private readonly string data = Path.Combine(TempDirectories.Create("forge-verify-guard-state-"), "data");

    public void Dispose()
    {
        TempDirectories.Delete(root);
        TempDirectories.Delete(Path.GetDirectoryName(data)!);
    }

    [Fact]
    public async Task Guard_blocks_product_writes_until_locked_and_freezes_contract_files_after_lock()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default;
        var guard = new VerificationToolGuard(engine, _ => policy);

        var deniedProduct = await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(deniedProduct.Allow);
        Assert.Contains("not locked", deniedProduct.Reason, StringComparison.Ordinal);

        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/SPEC.md", "x"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "src/New/SPEC.md", "x"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "tests/Demo.UnitTests/Extra.cs", "x"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, ".forge/context/_work/TASK-1.md", "notes"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "Directory.Build.props", "<Project />"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(new ToolGuardRequest("spec_edit", """{"action":"update","id":"demo"}""", ToolSideEffect.Write, workspace), TestContext.Current.CancellationToken)).Allow);

        var policyFile = await guard.BeforeCallAsync(WriteCall(workspace, ".forge/verification.json", "{}"), TestContext.Current.CancellationToken);
        Assert.False(policyFile.Allow);
        Assert.Contains("Settings", policyFile.Reason, StringComparison.Ordinal);

        var shellBeforeLock = await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"echo hi > src/Demo/App.cs"}""", ToolSideEffect.Execute, workspace),
            TestContext.Current.CancellationToken);
        Assert.False(shellBeforeLock.Allow);
        Assert.Contains("locked", shellBeforeLock.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True((await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"dotnet test --project tests/Demo.E2ETests"}""", ToolSideEffect.Execute, workspace),
            TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(new ToolGuardRequest("run_code", """{"code":"1"}""", ToolSideEffect.Execute, workspace), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(new ToolGuardRequest("spawn_agent", "{}", ToolSideEffect.Write, workspace), TestContext.Current.CancellationToken)).Allow);

        var providerOwnedBefore = await guard.BeforeCallAsync(
            new ToolGuardRequest("acp_edit", "{}", ToolSideEffect.Execute, workspace, ProviderOwned: true),
            TestContext.Current.CancellationToken);
        Assert.True(providerOwnedBefore.Allow);

        var providerOwnedPolicy = await guard.BeforeCallAsync(
            new ToolGuardRequest("acp_edit", "{}", ToolSideEffect.Write, workspace, ProviderOwned: true, TargetPaths: [Path.Combine(workspace, ".forge", "verification.json")]),
            TestContext.Current.CancellationToken);
        Assert.False(providerOwnedPolicy.Allow);
        Assert.Contains("Settings", providerOwnedPolicy.Reason, StringComparison.Ordinal);

        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        var providerOwnedFrozen = await guard.BeforeCallAsync(
            new ToolGuardRequest("acp_edit", "{}", ToolSideEffect.Write, workspace, ProviderOwned: true, TargetPaths: [Path.Combine(workspace, "src", "Demo", "SPEC.md")]),
            TestContext.Current.CancellationToken);
        Assert.False(providerOwnedFrozen.Allow);
        Assert.Contains("frozen", providerOwnedFrozen.Reason, StringComparison.OrdinalIgnoreCase);

        var providerOwnedWildcard = await guard.BeforeCallAsync(
            new ToolGuardRequest("acp_edit", "{}", ToolSideEffect.Write, workspace, ProviderOwned: true, TargetPaths: [Path.Combine(workspace, "src", "*.cs")]),
            TestContext.Current.CancellationToken);
        Assert.False(providerOwnedWildcard.Allow);
        Assert.Contains("wildcard", providerOwnedWildcard.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken)).Allow);

        var frozenSpec = await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/SPEC.md", "x"), TestContext.Current.CancellationToken);
        Assert.False(frozenSpec.Allow);
        Assert.Contains("frozen", frozenSpec.Reason, StringComparison.OrdinalIgnoreCase);
        var deleteDirectory = await guard.BeforeCallAsync(
            new ToolGuardRequest("delete", """{"path":"src/Demo","recursive":true}""", ToolSideEffect.Write, workspace),
            TestContext.Current.CancellationToken);
        Assert.False(deleteDirectory.Allow);
        Assert.Contains("frozen", deleteDirectory.Reason, StringComparison.OrdinalIgnoreCase);
        var newSpec = await guard.BeforeCallAsync(WriteCall(workspace, "src/New/SPEC.md", "x"), TestContext.Current.CancellationToken);
        Assert.False(newSpec.Allow);
        var outside = await guard.BeforeCallAsync(
            WriteCall(workspace, Path.Combine(Path.GetTempPath(), "forge-outside-" + Guid.NewGuid().ToString("N") + ".txt"), "x"),
            TestContext.Current.CancellationToken);
        Assert.False(outside.Allow);
        Assert.Contains("outside the workspace", outside.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False((await guard.BeforeCallAsync(WriteCall(workspace, "tests/Demo.UnitTests/Extra.cs", "x"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "Directory.Build.props", "<Project />"), TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, ".forge/context/_work/TASK-1.md", "notes"), TestContext.Current.CancellationToken)).Allow);
        Assert.False((await guard.BeforeCallAsync(
            new ToolGuardRequest(
                "patch",
                """{"patchText":"*** Begin Patch\n*** Update File: src/Demo/SPEC.md\n@@\n-old\n+new\n*** End Patch"}""",
                ToolSideEffect.Write,
                workspace),
            TestContext.Current.CancellationToken)).Allow);
        Assert.False((await guard.BeforeCallAsync(
            new ToolGuardRequest("move", """{"from":"src/Demo/SPEC.md","to":"src/Demo/Moved.md"}""", ToolSideEffect.Write, workspace),
            TestContext.Current.CancellationToken)).Allow);
        Assert.True((await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"dotnet build"}""", ToolSideEffect.Execute, workspace),
            TestContext.Current.CancellationToken)).Allow);

        await File.AppendAllTextAsync(
            Path.Combine(workspace, "src", "Demo", "SPEC.md"),
            "\nchanged outside guard\n",
            TestContext.Current.CancellationToken);
        var drift = await guard.AfterCallAsync(
            new ToolGuardRequest("shell", """{"command":"mutated spec"}""", ToolSideEffect.Execute, workspace),
            TestContext.Current.CancellationToken);
        Assert.False(drift.Allow);
        Assert.Contains("drifted", drift.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);

        var blockedTampered = await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(blockedTampered.Allow);
        Assert.Contains("tampered", blockedTampered.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Guard_enforces_formal_e2e_unit_prohibition_and_legacy_tamper_detection()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        VerificationTestSupport.Write(
            workspace,
            "tests/Legacy.Tests/Legacy.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        VerificationTestSupport.Write(
            workspace,
            "tests/Legacy.Tests/OldTests.cs",
            "public sealed class OldTests { [Fact] public void Old() { } }");
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E };
        var guard = new VerificationToolGuard(engine, _ => policy);

        var unitWrite = await guard.BeforeCallAsync(WriteCall(workspace, "tests/Demo.UnitTests/Extra.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(unitWrite.Allow);
        Assert.Contains("Formal+E2E", unitWrite.Reason, StringComparison.Ordinal);
        var legacyWrite = await guard.BeforeCallAsync(WriteCall(workspace, "tests/Legacy.Tests/OldTests.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(legacyWrite.Allow);
        Assert.Contains("Formal+E2E", legacyWrite.Reason, StringComparison.Ordinal);
        Assert.True((await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/SPEC.md", "x"), TestContext.Current.CancellationToken)).Allow);

        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        await File.AppendAllTextAsync(
            Path.Combine(workspace, "tests", "Legacy.Tests", "OldTests.cs"),
            "\n// changed\n",
            TestContext.Current.CancellationToken);
        var drift = await guard.AfterCallAsync(
            new ToolGuardRequest("shell", """{"command":"echo x >> tests/Legacy.Tests/OldTests.cs"}""", ToolSideEffect.Execute, workspace),
            TestContext.Current.CancellationToken);
        Assert.False(drift.Allow);
        Assert.Contains("drifted", drift.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);
    }

    [Fact]
    public async Task Verification_tools_require_user_approval_for_lock_and_contract_change()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var engine = new VerificationEngine(data, new ScriptedVerificationRunner(request =>
        {
            var layer = VerificationTestSupport.LayerFromProject(VerificationTestSupport.ProjectArgument(request));
            VerificationTestSupport.WriteProbe(
                request,
                ("engine", layer == "formal" ? "cscheck" : layer),
                ("category", layer + "-property"));
            return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
        }));
        var policy = VerificationPolicy.Default;
        var approved = false;
        var approvals = new List<string>();
        ValueTask<bool> Approve(string tool, string arguments, CancellationToken ct)
        {
            approvals.Add(tool + ":" + arguments);
            return ValueTask.FromResult(approved);
        }

        var verifyTool = new VerifySpecsTool(engine, _ => policy, Approve);
        var changeTool = new ContractChangeTool(engine, Approve);

        var contract = await verifyTool.InvokeAsync(
            new ToolCall("1", VerificationToolNames.VerifySpecs, """{"action":"contract"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.False(contract.IsError, contract.Content);
        using (var document = JsonDocument.Parse(contract.Content))
        {
            Assert.True(document.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal("Hybrid", document.RootElement.GetProperty("mode").GetString());
            Assert.Equal(1, document.RootElement.GetProperty("manual").GetArrayLength());
        }

        Assert.Empty(approvals);
        var deniedLock = await verifyTool.InvokeAsync(
            new ToolCall("2", VerificationToolNames.VerifySpecs, """{"action":"lock"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.True(deniedLock.IsError);
        Assert.Equal(ContractPhase.Unlocked, engine.StateFor(workspace).Phase);
        var lockEntry = Assert.Single(approvals);
        Assert.Contains("lock_contract", lockEntry, StringComparison.Ordinal);
        Assert.Contains("\"rulesCovered\":3", lockEntry, StringComparison.Ordinal);

        approved = true;
        var locked = await verifyTool.InvokeAsync(
            new ToolCall("3", VerificationToolNames.VerifySpecs, """{"action":"lock"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.False(locked.IsError, locked.Content);
        Assert.Equal(ContractPhase.Locked, engine.StateFor(workspace).Phase);

        approved = false;
        var deniedChange = await changeTool.InvokeAsync(
            new ToolCall("4", VerificationToolNames.ContractChange, """{"reason":"fix a mistaken rule","rules":["demo-1"]}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.True(deniedChange.IsError);
        Assert.Equal(ContractPhase.Locked, engine.StateFor(workspace).Phase);
        Assert.Contains("\"reason\":\"fix a mistaken rule\"", approvals[^1], StringComparison.Ordinal);

        approved = true;
        var changed = await changeTool.InvokeAsync(
            new ToolCall("5", VerificationToolNames.ContractChange, """{"reason":"fix a mistaken rule"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.False(changed.IsError, changed.Content);
        Assert.Equal(ContractPhase.Unlocked, engine.StateFor(workspace).Phase);

        var approvalsBefore = approvals.Count;
        var alreadyUnlocked = await changeTool.InvokeAsync(
            new ToolCall("6", VerificationToolNames.ContractChange, """{"reason":"again"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.True(alreadyUnlocked.IsError);
        Assert.Equal(approvalsBefore, approvals.Count);
    }

    [Fact]
    public async Task Unchecking_freeze_allows_spec_and_invariant_edits_while_bound_layer_tests_stay_frozen()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        VerificationTestSupport.Write(
            workspace,
            "tests/Demo.Specs/Demo.Specs.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        VerificationTestSupport.Write(workspace, "tests/Demo.Specs/ContractInvariants.cs", "public static class ContractInvariants { }");
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default with { FreezeSpecsAndInvariants = false };
        var guard = new VerificationToolGuard(engine, _ => policy);

        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        var specWrite = WriteCall(workspace, "src/Demo/SPEC.md", "x");
        Assert.True((await guard.BeforeCallAsync(specWrite, TestContext.Current.CancellationToken)).Allow);
        var invariantWrite = WriteCall(workspace, "tests/Demo.Specs/ContractInvariants.cs", "x");
        Assert.True((await guard.BeforeCallAsync(invariantWrite, TestContext.Current.CancellationToken)).Allow);
        var layerWrite = await guard.BeforeCallAsync(WriteCall(workspace, "tests/Demo.E2ETests/ContractE2ETests.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(layerWrite.Allow);
        Assert.Contains("frozen", layerWrite.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Guard_blocks_product_writes_after_spec_is_drafted_or_deleted_and_detects_drift_before_a_call()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var specPath = Path.Combine(workspace, "src", "Demo", "SPEC.md");
        var spec = await File.ReadAllTextAsync(specPath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            specPath,
            spec.Replace("status: active", "status: draft", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default;
        var guard = new VerificationToolGuard(engine, _ => policy);

        Assert.True(engine.IsActive(workspace));
        var draftProductWrite = await guard.BeforeCallAsync(WriteCall(workspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(draftProductWrite.Allow);
        Assert.Contains("not locked", draftProductWrite.Reason, StringComparison.Ordinal);
        var draftAudit = await engine.AuditContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.False(draftAudit.Passed);
        Assert.Contains(draftAudit.Diagnostics, static diagnostic => diagnostic.Code == "no-active-specs");

        var surfaceRoot = Path.Combine(root, "deleted-surface");
        var surfaceWorkspace = Path.Combine(surfaceRoot, "workspace");
        VerificationTestSupport.Write(
            surfaceWorkspace,
            "src/Demo/SPEC.md",
            "---\nid: demo\ntype: module-design\ntitle: Demo\nstatus: active\n---\n\n## Rules\n\n- `demo-1` [manual] Human check.\n");
        var surfaceEngine = new VerificationEngine(Path.Combine(root, "surface-data"));
        var surfaceGuard = new VerificationToolGuard(surfaceEngine, _ => policy);
        Assert.True(surfaceEngine.IsActive(surfaceWorkspace));
        File.Delete(Path.Combine(surfaceWorkspace, "src", "Demo", "SPEC.md"));
        surfaceEngine.Invalidate(surfaceWorkspace);
        Assert.True(surfaceEngine.IsActive(surfaceWorkspace));
        var afterDelete = await surfaceGuard.BeforeCallAsync(WriteCall(surfaceWorkspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(afterDelete.Allow);
        Assert.Contains("not locked", afterDelete.Reason, StringComparison.Ordinal);

        var lockedWorkspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "locked-drift"));
        var lockedEngine = new VerificationEngine(data);
        var lockedGuard = new VerificationToolGuard(lockedEngine, _ => policy);
        var locked = await lockedEngine.LockContractAsync(lockedWorkspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());
        await File.AppendAllTextAsync(
            Path.Combine(lockedWorkspace, "src", "Demo", "SPEC.md"),
            "\ndrifted\n",
            TestContext.Current.CancellationToken);
        lockedEngine.Invalidate(lockedWorkspace);
        var drift = await lockedGuard.BeforeCallAsync(WriteCall(lockedWorkspace, "src/Demo/App.cs", "x"), TestContext.Current.CancellationToken);
        Assert.False(drift.Allow);
        Assert.Contains("tampered", drift.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ContractPhase.Tampered, lockedEngine.StateFor(lockedWorkspace).Phase);
    }

    [Fact]
    public async Task Marker_only_workspace_can_be_cleared_through_user_approved_contract_change()
    {
        var workspace = Path.Combine(root, "marker-workspace");
        VerificationTestSupport.Write(
            workspace,
            "src/Demo/SPEC.md",
            "---\nid: demo\ntype: module-design\ntitle: Demo\nstatus: active\n---\n\n## Rules\n\n- `demo-1` [manual] Human check.\n");
        var engine = new VerificationEngine(Path.Combine(root, "marker-data"));
        var policy = VerificationPolicy.Default;

        Assert.True(engine.IsActive(workspace));
        File.Delete(Path.Combine(workspace, "src", "Demo", "SPEC.md"));
        engine.Invalidate(workspace);
        Assert.True(engine.IsActive(workspace));
        Assert.False(engine.HasVerificationSurfaceFiles(workspace));

        var approvals = 0;
        var allow = false;
        ValueTask<bool> Approve(string toolName, string argumentsJson, CancellationToken ct)
        {
            approvals++;
            return ValueTask.FromResult(allow);
        }

        var tool = new ContractChangeTool(engine, Approve);
        var denied = await tool.InvokeAsync(
            new ToolCall("1", VerificationToolNames.ContractChange, """{"reason":"remove deleted verification workspace"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.True(denied.IsError);
        Assert.Equal(1, approvals);
        Assert.True(engine.IsActive(workspace));

        allow = true;
        var cleared = await tool.InvokeAsync(
            new ToolCall("2", VerificationToolNames.ContractChange, """{"reason":"remove deleted verification workspace"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.False(cleared.IsError, cleared.Content);
        Assert.Equal(2, approvals);
        Assert.False(engine.StateStore.HasState(workspace));
        Assert.False(engine.IsActive(workspace));
        var afterClear = await new VerificationToolGuard(engine, _ => policy).BeforeCallAsync(
            WriteCall(workspace, "src/Demo/App.cs", "x"),
            TestContext.Current.CancellationToken);
        Assert.True(afterClear.Allow, afterClear.Reason);
    }

    [Fact]
    public async Task Lock_tool_does_not_ask_for_approval_when_the_contract_audit_fails()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        await File.AppendAllTextAsync(
            Path.Combine(workspace, "src", "Demo", "SPEC.md"),
            "\n- `demo-5` [e2e] Missing binding.\n",
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);
        var approvals = 0;
        var tool = new VerifySpecsTool(
            engine,
            _ => VerificationPolicy.Default,
            (_, _, _) =>
            {
                approvals++;
                return ValueTask.FromResult(true);
            });

        var result = await tool.InvokeAsync(
            new ToolCall("1", VerificationToolNames.VerifySpecs, """{"action":"lock"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(0, approvals);
        Assert.Contains("missing-rule-binding", result.Content, StringComparison.Ordinal);
        Assert.Equal(ContractPhase.Unlocked, engine.StateFor(workspace).Phase);
    }

    private static ToolGuardRequest WriteCall(string workspace, string path, string content) =>
        new(
            "write",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = path, ["content"] = content }),
            ToolSideEffect.Write,
            workspace);
}
