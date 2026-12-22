using System.Text.Json;
using Forge.Abstractions;
using Forge.Verification;
using Forge.Workspace;
using Xunit;

namespace Forge.Verification.E2ETests;

public sealed class VerificationEndToEndTests
{
    [Fact]
    [SpecRule("verification-9")]
    public async Task Specs_without_a_valid_status_line_fail_the_audit_while_spec_edit_always_writes_one()
    {
        var root = TempWorkspace.Create("forge-verify-status-");
        try
        {
            var workspace = TempWorkspace.WriteManualWorkspace(root);
            var engine = new VerificationEngine();
            var policy = VerificationPolicy.Default;
            var ct = TestContext.Current.CancellationToken;

            var valid = await engine.AuditAsync(workspace, policy, ct);
            Assert.True(valid.Passed, valid.ToJson());

            TempWorkspace.Write(
                workspace,
                "src/NoStatus/SPEC.md",
                "---\nid: no-status\ntype: module-design\ntitle: No status\n---\n\n- `no-status-1` [manual] Human check.\n");
            TempWorkspace.Write(
                workspace,
                "src/UnknownStatus/SPEC.md",
                "---\nid: unknown-status\ntype: module-design\ntitle: Unknown status\nstatus: locked\n---\n\n- `unknown-status-1` [manual] Human check.\n");

            var broken = await engine.AuditAsync(workspace, policy, ct);
            Assert.False(broken.Passed);
            Assert.Equal(VerificationStage.SpecAudit, broken.Stage);
            Assert.Contains(broken.Diagnostics, static diagnostic =>
                diagnostic.Code == "missing-status" && diagnostic.Path == "src/NoStatus/SPEC.md");
            Assert.Contains(broken.Diagnostics, static diagnostic =>
                diagnostic.Code == "invalid-status" && diagnostic.Path == "src/UnknownStatus/SPEC.md");

            var validated = await new SpecTools(new SpecGraph(workspace)).Validate.InvokeAsync(
                new ToolCall("call", "spec_validate", "{}"),
                new ToolContext("session", workspace),
                ct);
            Assert.False(validated.IsError);
            Assert.Contains("missing-status", validated.Content, StringComparison.Ordinal);
            Assert.Contains("invalid-status", validated.Content, StringComparison.Ordinal);

            var created = await new SpecTools(new SpecGraph(workspace)).Edit.InvokeAsync(
                new ToolCall("call", "spec_edit", """{"action":"create","id":"fresh","type":"module-design","title":"Fresh","path":"src/Fresh/SPEC.md"}"""),
                new ToolContext("session", workspace),
                ct);
            Assert.False(created.IsError, created.Content);
            Assert.Equal(
                "---\nid: fresh\ntype: module-design\nstatus: draft\ntitle: Fresh\n---\n\n## Responsibility\n\n## Boundary\n",
                await File.ReadAllTextAsync(Path.Combine(workspace, "src", "Fresh", "SPEC.md"), ct));
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-10")]
    public async Task Spec_write_and_update_calls_report_the_verification_mode_and_follow_a_mode_change()
    {
        var root = TempWorkspace.Create("forge-verify-mode-");
        try
        {
            var workspace = TempWorkspace.WriteManualWorkspace(root);
            var ct = TestContext.Current.CancellationToken;
            var policy = VerificationPolicy.Default;
            var tools = new SpecTools(new SpecGraph(workspace), _ => policy);

            var created = await tools.Edit.InvokeAsync(
                new ToolCall("call", "spec_edit", """{"action":"create","id":"fresh","type":"module-design","title":"Fresh","path":"src/Fresh/SPEC.md","status":"draft"}"""),
                new ToolContext("session", workspace),
                ct);
            Assert.False(created.IsError, created.Content);
            using (var document = JsonDocument.Parse(created.Content))
            {
                Assert.Equal("Hybrid", document.RootElement.GetProperty("mode").GetString());
                Assert.Equal(
                    VerificationModeGuide.Describe(VerificationMode.Hybrid),
                    document.RootElement.GetProperty("modeNote").GetString());
            }

            policy = policy with { Mode = VerificationMode.FormalE2E };
            var updated = await tools.Edit.InvokeAsync(
                new ToolCall("call", "spec_edit", """{"action":"update","id":"fresh","set":{"status":"active"}}"""),
                new ToolContext("session", workspace),
                ct);
            Assert.False(updated.IsError, updated.Content);
            using (var document = JsonDocument.Parse(updated.Content))
            {
                Assert.Equal("FormalE2E", document.RootElement.GetProperty("mode").GetString());
                Assert.Equal(
                    VerificationModeGuide.Describe(VerificationMode.FormalE2E),
                    document.RootElement.GetProperty("modeNote").GetString());
            }

            var validated = await tools.Validate.InvokeAsync(
                new ToolCall("call", "spec_validate", "{}"),
                new ToolContext("session", workspace),
                ct);
            Assert.False(validated.IsError, validated.Content);
            using (var document = JsonDocument.Parse(validated.Content))
            {
                Assert.Equal("FormalE2E", document.RootElement.GetProperty("mode").GetString());
                Assert.Equal(
                    VerificationModeGuide.Describe(VerificationMode.FormalE2E),
                    document.RootElement.GetProperty("modeNote").GetString());
            }

            var notice = new SpecModeNoticeTool(new StubFileWriteTool(), _ => policy);
            var written = await notice.InvokeAsync(
                new ToolCall(
                    "call",
                    "write",
                    """{"path":"src/Fresh/SPEC.md","content":"---\nid: fresh\ntype: module-design\ntitle: Fresh\nstatus: active\n---\n\n- `fresh-1` [manual] Human check.\n"}"""),
                new ToolContext("session", workspace),
                ct);
            Assert.False(written.IsError, written.Content);
            Assert.EndsWith(VerificationModeGuide.Describe(VerificationMode.FormalE2E), written.Content, StringComparison.Ordinal);

            var plain = await notice.InvokeAsync(
                new ToolCall("call", "write", """{"path":"src/Fresh/Notes.md","content":"plain notes"}"""),
                new ToolContext("session", workspace),
                ct);
            Assert.Equal("wrote src/Fresh/Notes.md", plain.Content);
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    [Fact]
    [SpecRule("verification-11")]
    public async Task Audit_reports_an_active_rule_without_a_required_layer_binding_as_a_gap()
    {
        var root = TempWorkspace.Create("forge-verify-gap-");
        try
        {
            var workspace = TempWorkspace.CreateWorkspace(root);
            var engine = new VerificationEngine();
            var policy = VerificationPolicy.Default;
            var ct = TestContext.Current.CancellationToken;

            var missing = await engine.AuditAsync(workspace, policy, ct);
            Assert.False(missing.Passed);
            Assert.Equal(VerificationStage.StaticAudit, missing.Stage);
            Assert.Contains(missing.Diagnostics, static diagnostic =>
                diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-1");
            Assert.Equal(["demo-1"], missing.Gaps);

            TempWorkspace.Write(
                workspace,
                "tests/Demo.E2ETests/Demo.E2ETests.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            TempWorkspace.Write(
                workspace,
                "tests/Demo.E2ETests/ContractTests.cs",
                """
                public sealed class ContractTests
                {
                    [Fact]
                    [SpecRule("demo-1")]
                    public void Demo_boundary_is_stable() { }
                }
                """);

            var bound = await engine.AuditAsync(workspace, policy, ct);
            Assert.True(bound.Passed, bound.ToJson());
            Assert.Equal(1, bound.RulesTotal);
            Assert.Equal(1, bound.RulesCovered);
            Assert.Empty(bound.Gaps);
        }
        finally
        {
            TempWorkspace.Delete(root);
        }
    }

    private sealed class StubFileWriteTool : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "write",
            "Writes a file.",
            """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false}""");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var relative = document.RootElement.GetProperty("path").GetString()!;
            var content = document.RootElement.GetProperty("content").GetString()!;
            var full = Path.Combine(context.WorkingDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, ct);
            return new ToolResult("wrote " + relative);
        }
    }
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

    public static void Write(string workspace, string relative, string content)
    {
        var full = Path.Combine(workspace, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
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

    public static string CreateWorkspace(string root)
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

            - `demo-1` [e2e] The demo boundary preserves input.
            """);
        return workspace;
    }
}
