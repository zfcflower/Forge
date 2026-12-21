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
/// (Scout) gets none. It never enters the per-request dynamic context.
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
    public async Task DescribeUsage_uses_the_read_only_system_and_counts_the_stable_verification_contract()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var engine = new VerificationEngine(Path.Combine(root, "usage-data"));
        var policy = VerificationPolicy.Default;
        var store = TempDirectories.Sessions(stores);
        var provider = new EndTurnProvider();
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => provider,
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(stores),
            Model: new ModelSettings("test-model"))
        {
            Verification = engine,
            VerificationPolicy = _ => policy,
        };
        var created = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(workspace, "usage prompt"),
            TestContext.Current.CancellationToken);
        using var runtime = new SessionRuntime(services, created);
        await runtime.RunTurnAsync("hello", [], static _ => { }, TestContext.Current.CancellationToken);

        var rootUsage = runtime.DescribeUsage(AgentUsageScope.Root(null));
        var contract = VerificationPrompt.Routing(policy, ContractPhase.Unlocked);
        var rootRole = Assert.Single(rootUsage.Prompts, static row => row.Kind == PromptUsageKind.Role);
        // The root's role carries the always-on todo rule followed by the stable verification contract.
        Assert.Equal(contract.Length + 2 + OrchestrationPrompt.TodoRule.Length, rootRole.Size.Chars);

        var scoutUsage = runtime.DescribeUsage(new AgentUsageScope(BuiltInAgents.Scout, 1));
        var scoutSystem = Assert.Single(scoutUsage.Prompts, static row => row.Kind == PromptUsageKind.System);
        var readOnlySystem = PromptComposer.EffectiveSystem(BuiltInPrompts.System, PromptProfile.ReadOnly);
        Assert.Equal(UsageSize.Of(readOnlySystem).Chars, scoutSystem.Size.Chars);
        var scoutRole = Assert.Single(scoutUsage.Prompts, static row => row.Kind == PromptUsageKind.Role);
        Assert.Equal(UsageSize.Of(BuiltInAgents.Scout.Prompt).Chars, scoutRole.Size.Chars);
    }

    [Fact]
    public void Role_prompt_for_usage_puts_the_todo_rule_before_the_stable_suffix_with_mcp_instructions()
    {
        var contract = VerificationPrompt.Routing(VerificationPolicy.Default, ContractPhase.Unlocked);
        var mcpInstructions = "## MCP Server Instructions\nThe docs server answers about the wiki.";
        var stableSuffix = contract + "\n\n" + mcpInstructions;

        Assert.Equal(
            "my role\n\n" + OrchestrationPrompt.TodoRule + "\n\n" + stableSuffix,
            SessionRuntime.RolePromptForUsage("my role", stableSuffix, withTodoRule: true));
        Assert.Equal(
            OrchestrationPrompt.TodoRule + "\n\n" + stableSuffix,
            SessionRuntime.RolePromptForUsage(null, stableSuffix, withTodoRule: true));
        Assert.Equal(
            "my role\n\n" + stableSuffix,
            SessionRuntime.RolePromptForUsage("my role", stableSuffix, withTodoRule: false));
    }

    private sealed class EndTurnProvider : IChatProvider
    {
        public string Id => "end-turn";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new MessageCompleted(ChatMessage.Assistant("done"), TokenUsage.Empty, StopReason.EndTurn);
        }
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
