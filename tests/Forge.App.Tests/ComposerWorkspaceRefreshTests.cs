using System.Threading.Channels;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A <c>/cd</c> invalidates the composer's cached picker data; a load started in the previous directory must not refill
/// the files list or replace the workflows after the workspace moved.
/// </summary>
public sealed class ComposerWorkspaceRefreshTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-composer-workspace-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Old_workspace_file_load_does_not_refill_the_mention_picker_after_cd()
    {
        Directory.CreateDirectory(directory);
        var providers = Providers();
        var oldLoad = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        using var composer = new ComposerViewModel(
            providers,
            static (_, _) => { },
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Interlocked.Increment(ref calls) == 1
                ? oldLoad.Task
                : Task.FromResult<IReadOnlyList<string>>(["new.txt"]),
            skillSource: () => [],
            templateSource: () => PromptTemplateSet.BuiltIn());

        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            composer.UpdateSuggestions("@", 1);
            composer.UpdateWorkspace(Path.Combine(directory, "nested"));
            oldLoad.SetResult(["old.txt"]);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var continuation = await context.Next().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        continuation();

        composer.UpdateSuggestions("@", 1);
        Assert.Contains(composer.Suggestions, static item => item.Value == "new.txt");
        Assert.DoesNotContain(composer.Suggestions, static item => item.Value == "old.txt");
    }

    [Fact]
    public async Task Old_workspace_workflow_load_does_not_replace_after_cd()
    {
        Directory.CreateDirectory(directory);
        var providers = Providers();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        var calls = 0;
        using var composer = new ComposerViewModel(
            providers,
            static (_, _) => { },
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>([]),
            skillSource: () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    return [new SlashEntry("old-workflow", "Old workflow", IsSkill: true, IsWorkflow: true)];
                }

                return [];
            },
            templateSource: () => PromptTemplateSet.BuiltIn());

        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            _ = composer.Orchestrations;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        composer.UpdateWorkspace(Path.Combine(directory, "nested"));
        release.SetResult();
        var continuation = await context.Next().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        continuation();

        Assert.Equal(2, composer.Orchestrations.Count);
        Assert.DoesNotContain(composer.Orchestrations, static option => option.Choice.Mode == OrchestrationMode.Workflow);
    }

    private ProviderServices Providers()
    {
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = "probe",
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = ["model-a"],
                    DefaultModel = "model-a",
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        return providers;
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Channel<Action> queue = Channel.CreateUnbounded<Action>();

        public override void Post(SendOrPostCallback d, object? state) =>
            queue.Writer.TryWrite(() => d(state));

        public async Task<Action> Next() =>
            await queue.Reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
    }
}
