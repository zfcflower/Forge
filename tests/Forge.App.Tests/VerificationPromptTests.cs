using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Prompts;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Mode/phase routing reaches models only through the dynamic context; the static system prompt and cache prefix stay
/// byte-identical while the policy mode and contract phase change.
/// </summary>
public sealed class VerificationPromptTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-verify-prompt-");
    private readonly string stores = TempDirectories.Create("forge-verify-prompt-stores-");

    public void Dispose()
    {
        TempDirectories.Delete(root);
        TempDirectories.Delete(stores);
    }

    [Fact]
    public async Task Dynamic_context_carries_mode_and_phase_while_the_static_prompt_never_changes()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var inactive = Path.Combine(root, "inactive");
        Directory.CreateDirectory(inactive);
        var data = Path.Combine(root, "data");
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default;
        var store = TempDirectories.Sessions(stores);
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => throw new InvalidOperationException("this test never runs a model"),
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(stores),
            Model: new ModelSettings("test-model"))
        {
            Verification = engine,
            VerificationPolicy = _ => policy,
        };
        using var activeRuntime = new SessionRuntime(services, new SessionInfo("active", workspace, "Active", DateTimeOffset.UtcNow));
        using var inactiveRuntime = new SessionRuntime(
            services,
            new SessionInfo("inactive", inactive, "Inactive", DateTimeOffset.UtcNow));
        var composer = new PromptComposer();
        var layers = new PromptLayers(BuiltInPrompts.System, null, null);
        var prefixKey = PromptComposer.PrefixKey(composer.Compose(layers, "role"));

        Assert.Null(inactiveRuntime.DynamicContext("root"));
        var hybrid = activeRuntime.DynamicContext("root");
        Assert.NotNull(hybrid);
        Assert.Contains("<verification-contract>", hybrid, StringComparison.Ordinal);
        Assert.Contains("Hybrid mode", hybrid, StringComparison.Ordinal);
        Assert.Contains("Phase: unlocked", hybrid, StringComparison.Ordinal);
        Assert.DoesNotContain("<verification-contract>", BuiltInPrompts.System, StringComparison.Ordinal);

        policy = policy with { Mode = VerificationMode.FormalE2E };
        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        var formal = activeRuntime.DynamicContext("root");
        Assert.NotNull(formal);
        Assert.Contains("Formal+E2E mode", formal, StringComparison.Ordinal);
        Assert.Contains("Phase: locked", formal, StringComparison.Ordinal);
        Assert.DoesNotContain("Hybrid mode", formal, StringComparison.Ordinal);
        Assert.Equal(prefixKey, PromptComposer.PrefixKey(composer.Compose(layers, "role")));
        Assert.DoesNotContain("<verification-contract>", BuiltInPrompts.Delegation, StringComparison.Ordinal);
    }
}
