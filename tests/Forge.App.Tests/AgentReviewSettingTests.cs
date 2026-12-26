using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Preferences;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

public sealed class AgentReviewSettingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-agent-review-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    private sealed class RecordingProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Snapshot()
        {
            lock (gate)
            {
                return [.. requests];
            }
        }

        public string Id => "scripted-review";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                requests.Add(request);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class UnusedChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("This test never starts a review.");
    }

    [Fact]
    public void The_review_settings_use_the_thinkrail_keys_and_defaults()
    {
        var preferences = new AppPreferences();

        Assert.False(preferences.AgentReviewEnabled);
        Assert.False(preferences.ReviewAutoFix);
        Assert.Equal(3, preferences.ReviewAutoFixRounds);
        Assert.Equal(1, AppPreferences.MinReviewAutoFixRounds);
        Assert.Equal(10, AppPreferences.MaxReviewAutoFixRounds);
        var json = System.Text.Json.JsonSerializer.Serialize(new PreferencesSection { AgentReviewEnabled = true, ReviewAutoFixRounds = 5 });
        Assert.Contains("\"agentReviewEnabled\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"reviewAutoFixRounds\":5", json, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewToolEnabled", json, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewAutoRereview", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_review_setting_toggles_review_arguments_and_system_prompt_guidance_live()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var todos = TempDirectories.Todos(directory);
        var row = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "review guidance"),
            ct);
        var provider = new RecordingProvider();
        var enabled = false;
        using var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: todos,
                Model: new ModelSettings("test-model"))
            {
                Reviews = new UnusedChangeSets(),
                AgentReviewEnabled = () => enabled,
            },
            row);
        static void Sink(AgentEvent _)
        {
        }

        await runtime.RunTurnAsync("first", [], Sink, ct, generateTitle: false);
        var offRequest = Assert.Single(provider.Snapshot());
        Assert.DoesNotContain(BuiltInPrompts.ReviewGuidance, offRequest.SystemPrompt, StringComparison.Ordinal);
        var offTool = Assert.Single(offRequest.Tools, static tool => tool.Name == SpawnAgentTool.Name);
        // The scope fields exist without the switch; only stepId (and its guidance) is gated by agentReviewEnabled.
        Assert.Contains("\"review\"", offTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("\"steps\"", offTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"stepId\"", offTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("review.stepId", offTool.Description, StringComparison.Ordinal);
        var offUpdate = Assert.Single(offRequest.Tools, static tool => tool.Name == TodoUpdateTool.Name);
        Assert.DoesNotContain("agent-triggered step reviews on", offUpdate.Description, StringComparison.Ordinal);

        enabled = true;
        runtime.RefreshAgentReview();
        await runtime.RunTurnAsync("second", [], Sink, ct, generateTitle: false);
        var onRequest = provider.Snapshot()[^1];
        Assert.Contains(BuiltInPrompts.ReviewGuidance, onRequest.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("Marking a plan step done with `todo_update` commits its changes", onRequest.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("A step that changed no files has no change set to review", onRequest.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("You are the only one who starts a step review", onRequest.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("The host never starts a review on its own", onRequest.SystemPrompt, StringComparison.Ordinal);
        var onTool = Assert.Single(onRequest.Tools, static tool => tool.Name == SpawnAgentTool.Name);
        Assert.Contains("\"review\"", onTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("\"stepId\"", onTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("review.stepId", onTool.Description, StringComparison.Ordinal);
        var onUpdate = Assert.Single(onRequest.Tools, static tool => tool.Name == TodoUpdateTool.Name);
        Assert.Contains("marking a step `done` commits its changes but does not complete it", onUpdate.Description, StringComparison.Ordinal);

        enabled = false;
        runtime.RefreshAgentReview();
        await runtime.RunTurnAsync("third", [], Sink, ct, generateTitle: false);
        var offAgain = provider.Snapshot()[^1];
        Assert.DoesNotContain(BuiltInPrompts.ReviewGuidance, offAgain.SystemPrompt, StringComparison.Ordinal);
        var offAgainTool = Assert.Single(offAgain.Tools, static tool => tool.Name == SpawnAgentTool.Name);
        Assert.Contains("\"review\"", offAgainTool.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"stepId\"", offAgainTool.InputSchemaJson, StringComparison.Ordinal);
        var offAgainUpdate = Assert.Single(offAgain.Tools, static tool => tool.Name == TodoUpdateTool.Name);
        Assert.DoesNotContain("agent-triggered step reviews on", offAgainUpdate.Description, StringComparison.Ordinal);
    }
}
