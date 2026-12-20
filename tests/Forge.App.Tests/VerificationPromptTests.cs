using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Verification routing lives in the stable prompt of agents that can change or verify the workspace: mutating agents get
/// the lock/receipt workflow, Reviewer gets the read-only coverage-check block, and a read-only agent without a review role
/// (Scout) gets none. It never enters the per-request dynamic tail.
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
    public async Task Stable_context_carries_mode_and_phase_only_for_agents_that_can_act_on_it()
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
        using var scoutRuntime = new SessionRuntime(services, new SessionInfo("scout", workspace, "Scout", DateTimeOffset.UtcNow));
        var rootDefinition = new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("test-model"));
        var rootAgent = new AgentInstance("root", rootDefinition, "active", workspace, 0, new ComposedPrompt("base"));
        var inactiveAgent = new AgentInstance("root", rootDefinition, "inactive", inactive, 0, new ComposedPrompt("base"));
        var scoutAgent = new AgentInstance("Scout-1", BuiltInAgents.Scout, "scout", workspace, 1, new ComposedPrompt("base"));
        var reviewerAgent = new AgentInstance("Reviewer-1", BuiltInAgents.Reviewer, "reviewer", workspace, 1, new ComposedPrompt("base"));
        var inactiveReviewer = new AgentInstance("Reviewer-2", BuiltInAgents.Reviewer, "inactive", inactive, 1, new ComposedPrompt("base"));

        Assert.Null(inactiveRuntime.StableContext(inactiveAgent));
        Assert.Null(activeRuntime.DynamicContext("root"));
        Assert.Null(scoutRuntime.StableContext(scoutAgent));
        Assert.Null(inactiveRuntime.StableContext(inactiveReviewer));
        var hybrid = scoutRuntime.StableContext(rootAgent);
        Assert.NotNull(hybrid);
        Assert.Contains("<verification-contract>", hybrid, StringComparison.Ordinal);
        Assert.Contains("Hybrid mode", hybrid, StringComparison.Ordinal);
        Assert.Contains("Phase: unlocked", hybrid, StringComparison.Ordinal);
        var reviewerHybrid = scoutRuntime.StableContext(reviewerAgent);
        Assert.NotNull(reviewerHybrid);
        Assert.Contains("<verification-contract role=\"reviewer\">", reviewerHybrid, StringComparison.Ordinal);
        Assert.Contains("Hybrid mode", reviewerHybrid, StringComparison.Ordinal);
        Assert.Contains("Phase: unlocked", reviewerHybrid, StringComparison.Ordinal);
        Assert.Contains(".UnitTests", reviewerHybrid, StringComparison.Ordinal);
        Assert.Contains(".E2ETests", reviewerHybrid, StringComparison.Ordinal);
        Assert.DoesNotContain("Run verify_specs action=contract", reviewerHybrid, StringComparison.Ordinal);
        Assert.DoesNotContain("<verification-contract>", BuiltInPrompts.System, StringComparison.Ordinal);
        Assert.Equal(PromptProfile.Coding, PromptProfiles.Of(rootDefinition));
        Assert.Equal(PromptProfile.ReadOnly, PromptProfiles.Of(BuiltInAgents.Scout));
        Assert.Equal(PromptProfile.ReadOnly, PromptProfiles.Of(BuiltInAgents.Reviewer));

        policy = policy with { Mode = VerificationMode.FormalE2E };
        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        var formal = scoutRuntime.StableContext(rootAgent);
        Assert.NotNull(formal);
        Assert.Contains("Formal+E2E mode", formal, StringComparison.Ordinal);
        Assert.Contains("Phase: locked", formal, StringComparison.Ordinal);
        Assert.DoesNotContain("Hybrid mode", formal, StringComparison.Ordinal);
        var reviewerFormal = scoutRuntime.StableContext(reviewerAgent);
        Assert.NotNull(reviewerFormal);
        Assert.Contains("<verification-contract role=\"reviewer\">", reviewerFormal, StringComparison.Ordinal);
        Assert.Contains("Formal+E2E mode", reviewerFormal, StringComparison.Ordinal);
        Assert.Contains("Phase: locked", reviewerFormal, StringComparison.Ordinal);
        Assert.DoesNotContain("Hybrid mode", reviewerFormal, StringComparison.Ordinal);

        // Unchanged context keeps the composed prefix reference, so the request loop never rewrites it; a phase change
        // replaces the prefix once and leaves the base prompt untouched.
        rootAgent.SetStableSuffix(hybrid);
        var first = rootAgent.Prompt;
        rootAgent.SetStableSuffix(hybrid);
        Assert.Same(first, rootAgent.Prompt);
        rootAgent.SetStableSuffix(formal);
        Assert.NotSame(first, rootAgent.Prompt);
        Assert.StartsWith("base\n\n", rootAgent.Prompt.StablePrefix, StringComparison.Ordinal);
        Assert.Contains("Phase: locked", rootAgent.Prompt.StablePrefix, StringComparison.Ordinal);

        // The composed base prompt itself is independent of the contract and stays byte-identical across mode/phase.
        var composer = new PromptComposer();
        var layers = new PromptLayers(BuiltInPrompts.System, null, null);
        var prefixKey = PromptComposer.PrefixKey(composer.Compose(layers, "role"));
        Assert.Equal(prefixKey, PromptComposer.PrefixKey(composer.Compose(layers, "role")));
        Assert.DoesNotContain("<verification-contract>", BuiltInPrompts.Delegation, StringComparison.Ordinal);
    }
}
