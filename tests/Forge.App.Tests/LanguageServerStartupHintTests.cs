using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.Editor.Languages;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one startup fact nothing else in the shell states (forge-app-editor/R6): a machine where no language here names a
/// server that actually exists, opening a code project, gets one warning toast naming what is missing. Without it the editor
/// simply looks unhelpful, and the per-file banner cannot say it either — that one only speaks once a file of that language
/// is opened, which a user who does not know what is missing never gets to.
/// <para>The table the predicate reads is the one composition the editor and the code tools share for that workspace, so
/// workspace <c>.forge/languages.json</c> is included — because that file is what the toast tells the user to edit.</para>
/// </summary>
public sealed class LanguageServerStartupHintTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-hint-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    /// <summary>A resolver shaped the way the app composes one: the global table plus this workspace's own config file.</summary>
    private static Func<string, CancellationToken, ValueTask<LanguageRegistry>> Resolve(string userConfigPath) =>
        async (workspace, ct) => await LanguageRegistry.LoadAsync(workspace, userConfigPath, ct).ConfigureAwait(false);

    /// <summary>
    /// The editor's pool over <paramref name="resolve"/>. The hint asks the pool — that is the wiring the app has, so a test
    /// handing it a bare delegate would pass whatever the pool did with the cache.
    /// </summary>
    private static LanguageSessionPool Pool(Func<string, CancellationToken, ValueTask<LanguageRegistry>> resolve) =>
        new(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            RegistryForWorkspace = resolve,
            // No background sweep: these tests start no server, and a timer would outlive the assertion.
            SweepInterval = TimeSpan.Zero,
        });

    /// <summary>Writes <paramref name="json"/> to <paramref name="path"/>, creating the directory it needs.</summary>
    private static string Config(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>A config that disables the built-in C# entry: nothing is served anywhere.</summary>
    private string NoServers() => Config(Path.Combine(root, "global", "languages.json"), """{"csharp":{"disabled":true}}""");

    /// <summary>
    /// A config whose only language names <paramref name="command"/>. An absolute path is what makes the case deterministic:
    /// whether <c>roslyn-language-server</c> happens to be on this machine's <c>PATH</c> is not something a test can decide.
    /// </summary>
    private string WithServerCommand(string command) =>
        Config(
            Path.Combine(root, "global", "languages.json"),
            "{\"csharp\":{\"server\":{\"command\":" + System.Text.Json.JsonSerializer.Serialize(command) + "}}}");

    [Fact]
    public async Task A_code_project_without_any_language_server_is_told_once()
    {
        // forge-app-editor/R6
        File.WriteAllText(Path.Combine(root, "Forge.slnx"), string.Empty);
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(NoServers()));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        // The exact sentence, level and key: the level is what the user has to act on, and the key is what keeps a second
        // window's composition from adding a second copy of the same fact. Resolved through the same accessor production
        // uses, so the assertion is about the shipped text and not a copy of it.
        var shown = Assert.Single(notifications.Shown);
        Assert.Equal(NotificationLevel.Warning, shown.Level);
        Assert.Equal(NotificationsStrings.NotificationsTitleLspMissingText().Resolve(), shown.Title);
        Assert.Equal(NotificationsStrings.NotificationsBodyLspMissingText().Resolve(), shown.Body);
        Assert.Equal("lsp-missing", shown.Key);
    }

    [Fact]
    public async Task A_directory_that_is_not_a_code_project_stays_silent()
    {
        // Notes, a scratch folder, a general chat workspace: none of them needs a language server, so a warning there is noise
        // with nothing to act on.
        File.WriteAllText(Path.Combine(root, "todo.md"), "# notes");
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(NoServers()));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Empty(notifications.Shown);
    }

    [Fact]
    public async Task A_named_server_that_is_not_installed_still_gets_the_hint()
    {
        // The bug this pins: "a language names a server" is not the same fact as "this machine has one". The built-in C#
        // entry names roslyn whether or not it is installed, so a table with an unresolved command — the built-in entry's
        // exact situation, made deterministic — must still produce the toast.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(WithServerCommand(Path.Combine(root, "no-such-language-server"))));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Single(notifications.Shown);
    }

    [Fact]
    public async Task A_server_whose_program_exists_silences_the_hint()
    {
        // A configured server is a server: it was never "discovered", it has no ServerOrigin, and it works. The question is
        // whether the program resolves on this machine, and for this one it does — the running app's own host is that file.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(WithServerCommand(Environment.ProcessPath!)));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Empty(notifications.Shown);
    }

    [Fact]
    public async Task A_server_configured_only_in_the_workspace_still_silences_the_hint()
    {
        // The regression this pins: the toast tells the user to write a server "in .forge/languages.json", and the editor then
        // works, because that file is part of this workspace's table. A predicate over the app's global table alone would
        // greet that same user with the same false toast on every start of the very workspace that is now configured.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        Config(
            Path.Combine(root, LanguageRegistry.WorkspaceConfigDirectory, LanguageRegistry.ConfigFileName),
            "{\"csharp\":{\"server\":{\"command\":"
            + System.Text.Json.JsonSerializer.Serialize(Environment.ProcessPath!)
            + "}}}");
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(NoServers()));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Empty(notifications.Shown);
    }

    [Fact]
    public async Task A_config_written_after_a_first_hint_is_seen_by_the_next_one()
    {
        // The table must be composed per ask, never cached by the hint itself. A pool caches a workspace's table on first use
        // and evicts it only when the workspace closes, so a hint that warmed that cache would keep reporting the machine as
        // serverless after the user did exactly what the toast asked — until a restart. Same resolver, same workspace, file
        // written in between: the second call has to see it.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        var resolver = Resolve(NoServers());
        var notifications = new RecordingNotifications();
        await using var pool = Pool(resolver);

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);
        Assert.Single(notifications.Shown);

        Config(
            Path.Combine(root, LanguageRegistry.WorkspaceConfigDirectory, LanguageRegistry.ConfigFileName),
            "{\"csharp\":{\"server\":{\"command\":"
            + System.Text.Json.JsonSerializer.Serialize(Environment.ProcessPath!)
            + "}}}");

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Single(notifications.Shown);
    }

    [Fact]
    public async Task The_hint_does_not_fill_the_pools_workspace_cache()
    {
        // The cache is the pool's, and the hint must not write it: a table composed here and stored there would be the one the
        // editor reads for the rest of the session, so the config a user writes after the toast would go unseen until the
        // workspace is closed. Asserted through the pool's own accessors, because that is the wiring: a hint given a bare
        // delegate could be right while AppComposition hands it a cache-filling one.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        var notifications = new RecordingNotifications();
        await using var pool = Pool(Resolve(NoServers()));

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Single(notifications.Shown);

        // A cached entry is what GetRegistry answers with after the hint; filling it would also have silenced the toast, because
        // the resolved table in this case has no server either. The pool's default is the fact that nothing was stored.
        Assert.Same(pool.Registry, pool.GetRegistry(root));
    }

    [Fact]
    public async Task A_configured_server_behind_an_unresolved_discovered_one_silences_the_hint()
    {
        // The discovered server serves the language, and the one the user configured waits behind it as the pool's fallback —
        // that one resolves, so the machine has a server even though the entry it is in names one that is missing. Counting
        // only the primary server would report this machine as serverless.
        File.WriteAllText(Path.Combine(root, "Forge.csproj"), string.Empty);
        var configured = await LanguageRegistry.LoadAsync(
            workspacePath: null,
            userConfigPath: WithServerCommand(Environment.ProcessPath!),
            TestContext.Current.CancellationToken);
        var withDiscovery = configured.WithDiscoveredServers(
        [
            new DiscoveredLanguageServer(
                "csharp",
                [".cs"],
                [],
                LanguageServerConfig.Create(Path.Combine(root, "no-such-language-server")),
                "test")
        ]);
        var notifications = new RecordingNotifications();
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            RegistryForWorkspace = (_, _) => ValueTask.FromResult(withDiscovery),
            SweepInterval = TimeSpan.Zero,
        });

        await LanguageServerStartupHint.NotifyIfMissingAsync(notifications, pool, root);

        Assert.Empty(notifications.Shown);
    }

    /// <summary>A code project is recognised by the same name list <c>repo_map</c> prints its build entries from.</summary>
    [Fact]
    public void The_build_entry_names_the_map_prints_are_the_ones_the_hint_accepts()
    {
        Assert.True(LanguageServerStartupHint.IsCodeProject(Project("nested", ("pom.xml", "<project/>"))));

        // Not a build entry: an ordinary source file at the root says nothing about what builds it.
        Assert.False(LanguageServerStartupHint.IsCodeProject(Project("plain", ("Program.cs", "class P { }"))));

        string Project(string name, (string Name, string Content) file)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, file.Name), file.Content);
            return path;
        }
    }

    private sealed class RecordingNotifications : INotifications
    {
        public List<(NotificationLevel Level, string Title, string Body, string? Key)> Shown { get; } = [];

        public Task NotifyAsync(NotificationLevel level, LocText title, LocText body, string? key = null, NotificationAction? action = null, CancellationToken ct = default)
        {
            Shown.Add((level, title.Resolve(), body.Resolve(), key));
            return Task.CompletedTask;
        }
    }
}
