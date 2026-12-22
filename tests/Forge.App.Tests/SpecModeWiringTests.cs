using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Verification;
using Forge.IO.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The app wiring that delivers the verification mode to the model on Spec writes: wrapped file writers
/// (write/edit/patch) and the policy-backed spec tools.
/// </summary>
public sealed class SpecModeWiringTests : IDisposable
{
    private const string SpecContent =
        "---\nid: demo\ntype: module-design\ntitle: Demo\nstatus: active\n---\n\n- `demo-1` [manual] Human check.\n";

    private readonly string root = TempDirectories.Create("forge-spec-mode-wiring-");

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task Wrapped_file_writers_and_spec_tools_deliver_the_live_mode()
    {
        var ct = TestContext.Current.CancellationToken;
        var policy = VerificationPolicy.Default;
        var fileTools = new FileTools();
        var tools = SpecModeWiring.WrapFileTools(fileTools.All, _ => policy);
        var originalPatch = fileTools.All.Single(static tool => tool.Definition.Name == "patch");
        var wrappedPatch = Assert.Single(tools, static tool => tool.Definition.Name == "patch");
        Assert.NotSame(originalPatch, wrappedPatch);

        var write = Assert.Single(tools, static tool => tool.Definition.Name == "write");
        var written = await write.InvokeAsync(
            new ToolCall("c1", "write", JsonSerializer.Serialize(new { path = "a/SPEC.md", content = SpecContent })),
            new ToolContext("session", root),
            ct);
        Assert.False(written.IsError, written.Content);
        Assert.EndsWith(VerificationModeGuide.Describe(VerificationMode.Hybrid), written.Content, StringComparison.Ordinal);

        var patchText = "*** Begin Patch\n*** Add File: b/SPEC.md\n"
            + string.Concat(SpecContent.Split('\n').Select(static line => "+" + line + "\n"))
            + "*** End Patch";
        var patched = await wrappedPatch.InvokeAsync(
            new ToolCall("c2", "patch", JsonSerializer.Serialize(new { patchText })),
            new ToolContext("session", root),
            ct);
        Assert.False(patched.IsError, patched.Content);
        Assert.EndsWith(VerificationModeGuide.Describe(VerificationMode.Hybrid), patched.Content, StringComparison.Ordinal);

        policy = policy with { Mode = VerificationMode.FormalE2E };
        var switched = await write.InvokeAsync(
            new ToolCall("c3", "write", JsonSerializer.Serialize(new { path = "c/SPEC.md", content = SpecContent })),
            new ToolContext("session", root),
            ct);
        Assert.False(switched.IsError, switched.Content);
        Assert.EndsWith(VerificationModeGuide.Describe(VerificationMode.FormalE2E), switched.Content, StringComparison.Ordinal);

        var switchPatchText = "*** Begin Patch\n*** Add File: d/SPEC.md\n"
            + string.Concat(SpecContent.Split('\n').Select(static line => "+" + line + "\n"))
            + "*** End Patch";
        var switchPatched = await wrappedPatch.InvokeAsync(
            new ToolCall("c4", "patch", JsonSerializer.Serialize(new { patchText = switchPatchText })),
            new ToolContext("session", root),
            ct);
        Assert.False(switchPatched.IsError, switchPatched.Content);
        Assert.EndsWith(VerificationModeGuide.Describe(VerificationMode.FormalE2E), switchPatched.Content, StringComparison.Ordinal);

        var validated = await SpecModeWiring.CreateSpecTools(_ => policy).Validate.InvokeAsync(
            new ToolCall("c5", "spec_validate", "{}"),
            new ToolContext("session", root),
            ct);
        Assert.False(validated.IsError, validated.Content);
        using var document = JsonDocument.Parse(validated.Content);
        Assert.Equal("FormalE2E", document.RootElement.GetProperty("mode").GetString());
        Assert.Equal(
            VerificationModeGuide.Describe(VerificationMode.FormalE2E),
            document.RootElement.GetProperty("modeNote").GetString());
    }

    [Fact]
    public void Wrapped_file_writers_keep_the_inner_scope_and_temp_refusal_answers()
    {
        var fileTools = new FileTools();
        var tools = SpecModeWiring.WrapFileTools(fileTools.All, _ => VerificationPolicy.Default);
        var tempTarget = Path.Combine(Path.GetTempPath(), "forge-wiring-refusal-" + Guid.NewGuid().ToString("n"), "x.txt");
        var context = new ToolContext("session", root);

        foreach (var (name, original, call) in new (string Name, ITool Original, ToolCall Call)[]
                 {
                     ("write", fileTools.All.Single(static t => t.Definition.Name == "write"), new ToolCall("w", "write", JsonSerializer.Serialize(new { path = tempTarget, content = "x" }))),
                     ("edit", fileTools.All.Single(static t => t.Definition.Name == "edit"), new ToolCall("e", "edit", JsonSerializer.Serialize(new { path = tempTarget, oldString = "a", newString = "b" }))),
                     ("patch", fileTools.All.Single(static t => t.Definition.Name == "patch"), new ToolCall("p", "patch", JsonSerializer.Serialize(new { patchText = "*** Begin Patch\n*** Add File: " + tempTarget + "\n+x\n*** End Patch" }))),
                 })
        {
            var wrapped = Assert.Single(tools, tool => tool.Definition.Name == name);
            var refusal = Assert.IsAssignableFrom<IToolCallRefusal>(original).RefusalOf(call, context);
            Assert.NotNull(refusal);
            Assert.Equal(refusal, Assert.IsAssignableFrom<IToolCallRefusal>(wrapped).RefusalOf(call, context));

            var inside = new ToolCall("s", name, JsonSerializer.Serialize(new { path = "a/SPEC.md", content = "x", oldString = "a", newString = "b", patchText = "*** Begin Patch\n*** Add File: a/SPEC.md\n+x\n*** End Patch" }));
            Assert.Equal(Assert.IsAssignableFrom<IToolCallScope>(original).ScopeOf(inside, root), ToolScopes.Of(wrapped, inside, root));
            var outside = new ToolCall("o", name, JsonSerializer.Serialize(new { path = Path.Combine(root, "..", "outside.txt"), content = "x", oldString = "a", newString = "b", patchText = "*** Begin Patch\n*** Add File: " + Path.Combine(root, "..", "outside.txt") + "\n+x\n*** End Patch" }));
            Assert.Equal(Assert.IsAssignableFrom<IToolCallScope>(original).ScopeOf(outside, root), ToolScopes.Of(wrapped, outside, root));
        }
    }
}
