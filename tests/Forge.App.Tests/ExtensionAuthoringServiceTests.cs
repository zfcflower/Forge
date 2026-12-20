using Forge.Abstractions;
using Forge.App.Approval;
using Forge.Approval;
using Forge.Core.Tools;
using Forge.PluginRuntime;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plugin authoring lifecycle through the app's <see cref="ExtensionAuthoringService"/> and its real approval queue:
/// a staged draft becomes an approval card showing the hashes and declared metadata, approving commits exactly that draft,
/// rejecting discards it, and the installed plugin can be disabled, re-enabled and uninstalled. Unsupported draft kinds
/// are refused before anything is staged.
/// </summary>
public sealed class ExtensionAuthoringServiceTests : IDisposable
{
    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record GreetArgs([property: PluginParameter("Name to greet")] string Name);

        [Plugin]
        public sealed class GreetPlugin
        {
            [PluginTool("greet", "Greets a name", SideEffect = ToolSideEffect.ReadOnly)]
            public Task<PluginToolResult> Greet(GreetArgs args, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginToolResult("hello " + args.Name));
        }
        """;

    private readonly string workspace = TempDirectories.Create("forge-authoring");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task Stage_approve_disable_enable_delete_flows_through_the_approval_card()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, service, queue, refreshes) = await CreateAsync();
        try
        {
            var draft = Draft("greet.plugin", "1.0.0", isUpdate: false);
            var shown = NextCard(queue);
            var submit = service.SubmitAsync(draft, new ToolContext("session-1", workspace), ct);

            var card = await shown.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.Equal("extension:greet.plugin", card.Id);
            Assert.Equal("greet.plugin", card.PluginId);
            Assert.Equal("1.0.0", card.Version);
            Assert.Equal(PluginRuntimeService.SdkVersion, card.SdkVersion);
            Assert.Equal(card.Staged.SourceHash, card.SourceHash);
            Assert.Equal(card.Staged.AssemblySha256, card.AssemblySha256);
            Assert.Equal(card.Staged.DependencyHash, card.DependencyHash);
            Assert.Equal(64, card.SourceHash.Length);
            Assert.Equal(64, card.AssemblySha256.Length);
            Assert.Equal("greet", Assert.Single(card.Tools).Name);
            Assert.False(card.HasCommands);
            Assert.True(card.CanApprove);
            var permission = Assert.Single(card.Staged.Permissions);
            Assert.Equal((0, "project"), (permission.Kind, permission.Scope));
            Assert.NotEmpty(card.PermissionsText);

            card.ApproveCommand.Execute(null);
            var result = await submit.WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.Equal(ExtensionSubmitOutcome.Approved, result.Outcome);
            Assert.Equal(["greet"], result.ToolNames);
            Assert.Single(refreshes);

            var installed = await runtime.ListInstalledAsync(ct);
            var plugin = Assert.Single(installed, item => item.PluginId == "greet.plugin");
            Assert.Equal((PluginStatus.Approved, true), (plugin.Status, plugin.IsRunnable));
            Assert.Empty(await runtime.ListPendingAsync(ct));
            var listed = await service.ListAsync(ct);
            Assert.Contains(listed, item => item.Id == "greet.plugin" && item.Status == nameof(PluginStatus.Approved) && item.ToolNames.SequenceEqual(["greet"]));

            // A second create of the same id is refused with the update instruction; an update stages and commits the new version.
            var duplicate = await service.SubmitAsync(draft, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Invalid, duplicate.Outcome);
            Assert.Contains("mode \"update\"", duplicate.Message, StringComparison.Ordinal);

            var update = Draft("greet.plugin", "1.1.0", isUpdate: true);
            var updateShown = NextCard(queue);
            var updateSubmit = service.SubmitAsync(update, new ToolContext("session-1", workspace), ct);
            var updateCard = await updateShown.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.True(updateCard.IsUpdate);
            Assert.Equal("1.0.0", updateCard.LiveVersion);
            updateCard.ApproveCommand.Execute(null);
            var updated = await updateSubmit.WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.Equal(ExtensionSubmitOutcome.Approved, updated.Outcome);

            var disabled = await service.DisableAsync("greet.plugin", "1.1.0", ct);
            Assert.Contains("disabled 'greet.plugin' 1.1.0", disabled, StringComparison.Ordinal);
            Assert.Equal(PluginStatus.Disabled, Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin").Status);

            var admin = (IExtensionsAdmin)service;
            await admin.SetEnabledAsync("greet.plugin", "1.1.0", enabled: true, ct);
            var snapshot = await admin.ReadAsync(ct);
            Assert.Null(snapshot.Problem);
            Assert.Equal(PluginStatus.Approved, Assert.Single(snapshot.Rows).Status.Status);

            var deleted = await service.DeleteAsync("greet.plugin", "1.1.0", ct);
            Assert.Contains("uninstalled 'greet.plugin' 1.1.0", deleted, StringComparison.Ordinal);
            Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin");
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task Rejecting_a_draft_discards_it_without_installing_and_unsupported_kinds_are_refused_before_staging()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, service, queue, refreshes) = await CreateAsync();
        try
        {
            var unsupported = new ExtensionDraft(
                "other.ext",
                "1.0.0",
                "unknown",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["plugin.cs"] = Source },
                [],
                [],
                IsUpdate: false);
            var refused = await service.SubmitAsync(unsupported, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Invalid, refused.Outcome);
            Assert.Contains("not a supported extension kind", refused.Message, StringComparison.Ordinal);

            var draft = Draft("reject.me", "1.0.0", isUpdate: false);
            var shown = NextCard(queue);
            var submit = service.SubmitAsync(draft, new ToolContext("session-1", workspace), ct);
            var card = await shown.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            card.RejectCommand.Execute(null);

            var result = await submit.WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.Equal(ExtensionSubmitOutcome.Rejected, result.Outcome);
            Assert.Empty(await runtime.ListInstalledAsync(ct));
            Assert.Empty(await runtime.ListPendingAsync(ct));
            Assert.Empty(refreshes);
            var admin = (IExtensionsAdmin)service;
            Assert.Empty((await admin.ReadAsync(ct)).Pending);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    private async Task<(PluginRuntimeService Runtime, ExtensionAuthoringService Service, ApprovalQueue Queue, List<int> Refreshes)> CreateAsync()
    {
        var data = Path.Combine(workspace, "runtime-" + Guid.NewGuid().ToString("N")[..8]);
        var plugins = Path.Combine(data, "plugins");
        Directory.CreateDirectory(plugins);
        var runtime = new PluginRuntimeService(new PluginRuntimeOptions
        {
            PluginsDirectory = plugins,
            DataDirectory = data,
            WorkerExecutablePath = WorkerHostOptions.Locate(),
        });
        await Task.CompletedTask;
        var queue = new ApprovalQueue(new InlineDispatcher());
        var sessions = new ApprovalSessionDirectory();
        sessions.Register("session-1", "Authoring session");
        var refreshes = new List<int>();
        var service = new ExtensionAuthoringService(
            runtime,
            _ =>
            {
                lock (refreshes)
                {
                    refreshes.Add(refreshes.Count);
                }

                return Task.CompletedTask;
            },
            queue,
            sessions);
        return (runtime, service, queue, refreshes);
    }

    private static ExtensionDraft Draft(string id, string version, bool isUpdate) => new(
        id,
        version,
        ExtensionDraftKinds.Plugin,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["plugin.cs"] = Source },
        [new ExtensionPermissionDraft("ReadFile", "project")],
        [],
        isUpdate);

    private static TaskCompletionSource<ExtensionApprovalCardViewModel> NextCard(ApprovalQueue queue)
    {
        var shown = new TaskCompletionSource<ExtensionApprovalCardViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.CardAdded += card =>
        {
            if (card is ExtensionApprovalCardViewModel extension)
            {
                shown.TrySetResult(extension);
            }
        };
        return shown;
    }

    private sealed class InlineDispatcher : IApprovalDispatcher
    {
        public bool CheckAccess() => true;

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());

        public void Post(Action action) => action();
    }
}
