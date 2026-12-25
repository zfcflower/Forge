using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.App.Approval;
using Forge.App.Localization;
using Forge.PluginRuntime;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The extensions settings page as the user sees it: the install sources are named on the page and browsing needs a URL;
/// a repository install marks its row installed and a delete makes it installable again; a failed delete keeps the row and
/// shows the error above the list; and a plugin whose files do not verify shows the reinstall sentence instead of a switch.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ExtensionsSettingsPageTests
{
    private const string IndexTemplate =
        """
        {"schema":1,"name":"Test repository","packages":[{"id":"greet.plugin","version":"1.0.0","kind":"plugin","title":"Greet","description":"Greets a name","url":"https://repo.test/greet.zip","sha256":"{0}","sizeBytes":{1},"sdkVersion":"forge.declarative-plugin/1","publishedAt":"2026-12-25"}]}
        """;

    [Fact]
    public Task The_page_names_the_install_sources_and_browses_only_with_a_url() => SharedUi.RunAsync(() =>
    {
        var admin = new FakeAdmin();
        using var section = Section(admin, repositoryHttp: null);
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        var hint = view.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == "extensions-hint");
        Assert.True(hint.IsVisible);
        Assert.Contains("extension", hint.Text, StringComparison.Ordinal);

        // An empty index URL is not an invitation to press the button and read an error.
        Assert.False(section.BrowseRepositoryCommand.CanExecute(null));
        section.RepositoryUrl = "https://repo.test/repo.json";
        Assert.True(section.BrowseRepositoryCommand.CanExecute(null));

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Installing_a_repository_package_marks_its_row_installed_and_deleting_it_makes_it_installable_again() =>
        SharedUi.RunAsync(async () =>
        {
            var admin = new FakeAdmin { InstalledOnInstall = Row("greet.plugin", "1.0.0") };
            using var section = Section(admin, repositoryHttp: RepositoryHttp());
            var view = new ExtensionsSettingsView { DataContext = section };
            var window = Pane(view);

            section.RepositoryUrl = "https://repo.test/repo.json";
            await section.BrowseRepositoryCommand.ExecuteAsync(null);
            Assert.Null(section.RepositoryProblem);
            var listed = Assert.Single(section.Repository);
            Assert.True(listed.CanInstall);
            Assert.False(listed.IsInstalled);
            Assert.Equal(string.Empty, listed.InstalledText);

            await listed.InstallCommand.ExecuteAsync(null);
            Assert.Null(section.RepositoryProblem);
            Assert.Equal("greet.plugin", Assert.Single(section.Installed).Id);
            var updated = Assert.Single(section.Repository);
            Assert.Same(listed, updated);
            Assert.True(updated.IsInstalled);
            Assert.False(updated.CanInstall);
            Assert.Equal(ExtensionsStrings.ExtensionsSettingsRepositoryInstalled("1.0.0"), updated.InstalledText);

            await Assert.Single(section.Installed).ConfirmDeleteCommand.ExecuteAsync(null);
            Assert.Empty(section.Installed);
            var afterDelete = Assert.Single(section.Repository);
            Assert.True(afterDelete.CanInstall);
            Assert.False(afterDelete.IsInstalled);
            Assert.Equal(string.Empty, afterDelete.InstalledText);

            window.Close();
        });

    [Fact]
    public Task A_failed_delete_keeps_the_row_and_shows_the_error_above_the_list() => SharedUi.RunAsync(async () =>
    {
        const string reason = "The plugin directory is locked.";
        var admin = new FakeAdmin
        {
            DeleteFailure = _ => new PluginRuntimeException("delete_failed", reason),
        };
        admin.Add(Row("greet.plugin", "1.0.0"));
        using var section = Section(admin, repositoryHttp: null);
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        await Assert.Single(section.Installed).ConfirmDeleteCommand.ExecuteAsync(null);

        var kept = Assert.Single(section.Installed);
        Assert.Equal("greet.plugin", kept.Id);
        Assert.True(section.HasActionProblem);
        Assert.Equal(ExtensionsStrings.ExtensionsSettingsActionFailed(reason), section.ActionProblem);
        var notice = view.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == section.ActionProblem);
        Assert.True(notice.IsVisible);

        window.Close();
    });

    [Fact]
    public Task Toggling_the_switch_writes_through_to_the_plugin_and_the_row_comes_back_switched_off() => SharedUi.RunAsync(() =>
    {
        var admin = new FakeAdmin();
        admin.Add(Row("greet.plugin", "1.0.0"));
        using var section = Section(admin, repositoryHttp: null);
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        var row = Assert.Single(section.Installed);
        Assert.True(row.CanToggle);
        Assert.True(row.IsEnabled);
        row.IsEnabled = false;

        Assert.Equal([("greet.plugin", false)], admin.EnableCalls);
        Assert.False(Assert.Single(section.Installed).IsEnabled);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_plugin_whose_files_do_not_verify_shows_the_reinstall_sentence_and_no_switch() => SharedUi.RunAsync(() =>
    {
        const string problem = "The plugin assembly hash 'a' does not match the recorded hash 'b'.";
        var admin = new FakeAdmin();
        admin.Add(Row("broken.plugin", "1.0.0", problem: problem));
        using var section = Section(admin, repositoryHttp: null);
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        var row = Assert.Single(section.Installed);
        Assert.False(row.CanToggle);
        Assert.Equal(ExtensionsStrings.ExtensionsSettingsProblem(problem), row.ErrorText);
        Assert.False(view.GetVisualDescendants().OfType<ToggleSwitch>().Single().IsVisible);
        var error = view.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == row.ErrorText);
        Assert.True(error.IsVisible);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_failed_switch_rolls_the_toggle_back_and_shows_the_error_above_the_list() => SharedUi.RunAsync(() =>
    {
        const string reason = "Plugin 'greet.plugin' 1.0.0 is switched off and cannot be switched on right now.";
        var admin = new FakeAdmin
        {
            SetEnabledFailure = _ => new PluginRuntimeException("invalid_state", reason),
        };
        admin.Add(Row("greet.plugin", "1.0.0"));
        using var section = Section(admin, repositoryHttp: null);
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        var row = Assert.Single(section.Installed);
        row.IsEnabled = false;

        var kept = Assert.Single(section.Installed);
        Assert.True(kept.IsEnabled);
        Assert.True(section.HasActionProblem);
        Assert.Equal(ExtensionsStrings.ExtensionsSettingsActionFailed(reason), section.ActionProblem);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_refresh_a_newer_one_superseded_neither_wins_nor_leaves_the_repository_rows_stale() => SharedUi.RunAsync(async () =>
    {
        var admin = new FakeAdmin();
        using var section = Section(admin, repositoryHttp: RepositoryHttp());
        var view = new ExtensionsSettingsView { DataContext = section };
        var window = Pane(view);

        section.RepositoryUrl = "https://repo.test/repo.json";
        await section.BrowseRepositoryCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(section.Repository).CanInstall);

        // One refresh hangs on its read while the runtime reports an install; the newer refresh is the one that lands.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        admin.ReadGate = gate;
        var superseded = section.RefreshAsync(CancellationToken.None);
        admin.Install(Row("greet.plugin", "1.0.0"));
        gate.SetResult();
        await superseded;
        SharedUi.Settle(window);

        var row = Assert.Single(section.Repository);
        Assert.True(row.IsInstalled);
        Assert.False(row.CanInstall);

        window.Close();
    });

    private static ExtensionsSettingsSectionViewModel Section(FakeAdmin admin, HttpClient? repositoryHttp) =>
        new(admin, admin, UiThreadDispatcher.Instance, preferences: null, repositoryHttp: repositoryHttp);

    private static ExtensionRow Row(string id, string version, bool enabled = true, string? problem = null) =>
        new(
            new InstalledPlugin
            {
                PluginId = id,
                Version = version,
                Enabled = enabled,
                Problem = problem,
                ToolNames = ["greet"],
            },
            ["greet"]);

    /// <summary>A repository that serves one package: the index at <c>repo.json</c>, the zip at everything else.</summary>
    private static HttpClient RepositoryHttp()
    {
        var zip = PackageZip();
        var index = IndexTemplate
            .Replace("{0}", Convert.ToHexStringLower(SHA256.HashData(zip)), StringComparison.Ordinal)
            .Replace("{1}", zip.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return new HttpClient(new StubRepositoryHandler(zip, index)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static byte[] PackageZip()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "manifest.json", "{}"u8.ToArray());
            WriteEntry(archive, "plugin.dll", [1, 2, 3, 4]);
        }

        return buffer.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static Window Pane(Control content)
    {
        var window = new Window { Width = 900, Height = 700, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    private sealed class StubRepositoryHandler(byte[] zip, string indexJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var bytes = path.EndsWith("repo.json", StringComparison.Ordinal)
                ? Encoding.UTF8.GetBytes(indexJson)
                : zip;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    /// <summary>
    /// The plugin runtime as the page sees it: scripted rows, no worker, no disk. Every mutation raises <see cref="Changed"/>,
    /// as the real service does, so the page's reaction to a runtime change is exercised too.
    /// </summary>
    private sealed class FakeAdmin : IExtensionsAdmin, IExtensionRuntimeState
    {
        private readonly List<ExtensionRow> rows = [];

        public Func<string, Exception?>? DeleteFailure { get; set; }

        public Func<string, Exception?>? SetEnabledFailure { get; set; }

        public ExtensionRow? InstalledOnInstall { get; set; }

        public TaskCompletionSource? ReadGate { get; set; }

        public List<(string Id, bool Enabled)> EnableCalls { get; } = [];

        public bool HasExtensions => true;

        public string? ExtensionsProblem => null;

        public event Action? Changed;

        public void Add(ExtensionRow row) => rows.Add(row);

        /// <summary>Installs one plugin the way the runtime does: the row appears and the registry change is announced.</summary>
        public void Install(ExtensionRow row)
        {
            rows.Add(row);
            Changed?.Invoke();
        }

        public async Task<ExtensionSnapshot> ReadAsync(CancellationToken ct)
        {
            // The read sees the registry as it was when it started: a slow read must carry stale data, or a superseded
            // refresh would look identical to the newer one and the generation guard could not be observed.
            var read = new ExtensionSnapshot([.. rows], null);
            if (ReadGate is { } gate)
            {
                ReadGate = null;
                await gate.Task.ConfigureAwait(true);
            }

            return read;
        }

        public Task SetEnabledAsync(string pluginId, string version, bool enabled, CancellationToken ct)
        {
            EnableCalls.Add((pluginId, enabled));
            if (SetEnabledFailure?.Invoke(pluginId) is { } failure)
            {
                return Task.FromException(failure);
            }

            var index = rows.FindIndex(row => string.Equals(row.Status.PluginId, pluginId, StringComparison.Ordinal));
            if (index >= 0)
            {
                rows[index] = rows[index] with { Status = rows[index].Status with { Enabled = enabled } };
            }

            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string pluginId, string version, CancellationToken ct)
        {
            if (DeleteFailure?.Invoke(pluginId) is { } failure)
            {
                return Task.FromException(failure);
            }

            rows.RemoveAll(row => string.Equals(row.Status.PluginId, pluginId, StringComparison.Ordinal));
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task InstallAsync(string sourceDir, CancellationToken ct)
        {
            if (InstalledOnInstall is { } installed)
            {
                rows.Add(installed);
            }

            Changed?.Invoke();
            return Task.CompletedTask;
        }
    }

}
