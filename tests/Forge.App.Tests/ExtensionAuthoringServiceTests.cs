using Forge.Abstractions;
using Forge.App.Approval;
using Forge.Core.Tools;
using Forge.PluginRuntime;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plugin authoring lifecycle through the app's <see cref="ExtensionAuthoringService"/>: a submitted draft is
/// compiled and installed at once, switched on, and its tools are registered; the plugin is then disabled, re-enabled and
/// deleted from the settings surface. Unsupported draft kinds and sources that do not compile are refused before anything
/// is installed.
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
    public async Task A_staged_draft_is_installed_and_enabled_at_once_and_can_be_disabled_re_enabled_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, service, refreshes) = await CreateAsync();
        try
        {
            var draft = Draft("greet.plugin", "1.0.0", isUpdate: false);
            var result = await service.SubmitAsync(draft, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Installed, result.Outcome);
            Assert.Equal(["greet"], result.ToolNames);
            Assert.True(result.Enabled);
            Assert.Single(refreshes);

            var plugin = Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin");
            Assert.Equal(("1.0.0", true, true), (plugin.Version, plugin.Enabled, plugin.IsRunnable));
            Assert.Equal(["greet"], plugin.ToolNames);
            var permission = Assert.Single(plugin.Permissions);
            Assert.Equal((0, "project"), (permission.Kind, permission.Scope));

            var listed = await service.ListAsync(ct);
            var summary = Assert.Single(listed, item => item.Id == "greet.plugin");
            Assert.Equal(("1.0.0", "Enabled", null), (summary.Version, summary.Status, summary.Error));
            Assert.Equal(["greet"], summary.ToolNames);

            // A second create of the same id is refused with the update instruction; an update installs the new version.
            var duplicate = await service.SubmitAsync(draft, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Invalid, duplicate.Outcome);
            Assert.Contains("mode \"update\"", duplicate.Message, StringComparison.Ordinal);

            var update = Draft("greet.plugin", "1.1.0", isUpdate: true);
            var updated = await service.SubmitAsync(update, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Installed, updated.Outcome);
            Assert.Equal(
                "1.1.0",
                Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin").Version);

            var disabled = await service.DisableAsync("greet.plugin", "1.1.0", ct);
            Assert.Contains("disabled 'greet.plugin' 1.1.0", disabled, StringComparison.Ordinal);
            var off = Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin");
            Assert.Equal((false, false), (off.Enabled, off.IsRunnable));
            Assert.Equal("Disabled", Assert.Single(await service.ListAsync(ct), item => item.Id == "greet.plugin").Status);

            // An update of a switched-off plugin installs the new version and leaves it off: nothing is registered.
            var whileOff = await service.SubmitAsync(Draft("greet.plugin", "1.2.0", isUpdate: true), new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Installed, whileOff.Outcome);
            Assert.False(whileOff.Enabled);
            var stillOff = Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin");
            Assert.Equal(("1.2.0", false, false), (stillOff.Version, stillOff.Enabled, stillOff.IsRunnable));
            Assert.Empty(await runtime.ListAvailableToolsAsync(ct));

            var admin = (IExtensionsAdmin)service;
            await admin.SetEnabledAsync("greet.plugin", "1.2.0", enabled: true, ct);
            var snapshot = await admin.ReadAsync(ct);
            Assert.Null(snapshot.Problem);
            Assert.True(Assert.Single(snapshot.Rows).Status.Enabled);

            var deleted = await service.DeleteAsync("greet.plugin", "1.2.0", ct);
            Assert.Contains("uninstalled 'greet.plugin' 1.2.0", deleted, StringComparison.Ordinal);
            Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), item => item.PluginId == "greet.plugin");
            Assert.Empty((await admin.ReadAsync(ct)).Rows);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_unsupported_kind_or_a_source_that_does_not_compile_is_refused_without_installing_anything()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, service, refreshes) = await CreateAsync();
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

            var broken = new ExtensionDraft(
                "broken.plugin",
                "1.0.0",
                ExtensionDraftKinds.Plugin,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["plugin.cs"] = "this is not C#" },
                [],
                [],
                IsUpdate: false);
            var failed = await service.SubmitAsync(broken, new ToolContext("session-1", workspace), ct);
            Assert.Equal(ExtensionSubmitOutcome.Invalid, failed.Outcome);
            Assert.Contains("did not compile", failed.Message, StringComparison.Ordinal);

            Assert.Empty(await runtime.ListInstalledAsync(ct));
            Assert.Empty(refreshes);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    private async Task<(PluginRuntimeService Runtime, ExtensionAuthoringService Service, List<int> Refreshes)> CreateAsync()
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
            });
        return (runtime, service, refreshes);
    }

    private static ExtensionDraft Draft(string id, string version, bool isUpdate) => new(
        id,
        version,
        ExtensionDraftKinds.Plugin,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["plugin.cs"] = Source },
        [new ExtensionPermissionDraft("ReadFile", "project")],
        [],
        isUpdate);
}
