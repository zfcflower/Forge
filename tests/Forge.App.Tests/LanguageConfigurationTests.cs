using System.Text.Json.Nodes;
using Forge.App.ViewModels;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Who serves a language when the user's languages.json and the servers found on the machine disagree: the discovered server
/// serves it, because that is the one that exists here, and the user's own choice waits behind it as the fallback. What the
/// user wrote still decides everything else it can — files, settings, and a disabled entry stays gone.
/// </summary>
[Collection("forge-app-ui")]
public sealed class LanguageConfigurationTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);

    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-config-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static DiscoveredLanguageServer DiscoveredJavaScript() =>
        new(
            "javascript",
            [".js"],
            [],
            LanguageServerConfig.Create("good-ls", "--stdio"),
            "PATH",
            Settings: JsonNode.Parse("""{"implicitProjectConfiguration":{"checkJs":true,"strict":true},"other":1}"""));

    private async Task<LanguageRegistry> LoadAsync(string config)
    {
        var path = Path.Combine(root, "languages.json");
        File.WriteAllText(path, config);
        var registry = await LanguageRegistry.LoadAsync(null, path, TestContext.Current.CancellationToken);
        return registry.WithDiscoveredServers([DiscoveredJavaScript()]);
    }

    [Fact]
    public async Task An_entry_that_only_sets_settings_keeps_the_discovered_server_and_wins_the_keys_it_names()
    {
        var registry = await LoadAsync("""{"javascript":{"settings":{"implicitProjectConfiguration":{"checkJs":false}}}}""");

        var javascript = registry.DetectByPath(@"C:\src\a.js")!;

        Assert.Equal("good-ls", javascript.Server!.Command);
        Assert.Equal("PATH", javascript.ServerOrigin);
        Assert.Equal("""{"implicitProjectConfiguration":{"checkJs":false,"strict":true},"other":1}""", javascript.Settings!.ToJsonString());
        Assert.Null(javascript.Fallback);
    }

    [Fact]
    public async Task A_server_the_user_names_waits_behind_the_discovered_one_as_its_fallback()
    {
        var registry = await LoadAsync("""{"javascript":{"server":{"command":"mine","args":["--x"]}}}""");

        var javascript = registry.GetById("javascript")!;

        // forge-editor「发现优先,用户配置兜底」: the server that exists on this machine serves the language; the one the user
        // named runs when the discovered one cannot start, so the choice is kept rather than lost.
        Assert.Equal("good-ls", javascript.Server!.Command);
        Assert.Equal("PATH", javascript.ServerOrigin);
        Assert.Equal("mine", javascript.Fallback!.Server!.Command);
        Assert.Equal(["--x"], javascript.Fallback.Server.Arguments);
        Assert.Null(javascript.Fallback.ServerOrigin);
        // Which files the language covers still comes from discovery: the user named a server, not the language's extensions.
        Assert.Equal("javascript", registry.DetectByPath(@"C:\src\a.js")?.Id);
        Assert.Equal("JavaScript", javascript.DisplayName);
    }

    [Fact]
    public async Task A_null_server_leaves_nothing_to_fall_back_to_and_a_disabled_language_stays_gone()
    {
        var none = await LoadAsync("""{"javascript":{"server":null,"extensions":[".js"]}}""");
        var disabled = await LoadAsync("""{"javascript":{"disabled":true}}""");

        // "server": null says there is nothing to fall back to; it does not outrank a server that is installed here.
        Assert.Equal("good-ls", none.GetById("javascript")!.Server!.Command);
        Assert.Null(none.GetById("javascript")!.Fallback);
        Assert.Null(disabled.GetById("javascript"));
    }

    [Fact]
    public async Task A_server_section_that_is_wrong_is_reported_and_the_discovered_server_serves_instead()
    {
        var registry = await LoadAsync("""{"javascript":{"server":{"args":["--stdio"]}}}""");

        Assert.Equal("good-ls", registry.GetById("javascript")!.Server!.Command);
        Assert.Contains("invalid server section", Assert.Single(registry.LoadErrors));
    }

    [Fact]
    public async Task A_discovered_server_that_cannot_start_is_replaced_by_the_configured_one_with_a_notice()
    {
        // forge-editor「发现优先,用户配置兜底」 seen from the pool: the discovered server is the one that runs, and when it does
        // not come up the user's own choice takes over rather than the file being left without a server.
        var path = Path.Combine(root, "languages.json");
        File.WriteAllText(path, """{"javascript":{"server":{"command":"mine"}}}""");
        var registry = (await LanguageRegistry.LoadAsync(null, path, TestContext.Current.CancellationToken))
            .WithDiscoveredServers(
            [
                new DiscoveredLanguageServer("javascript", [".js"], [], LanguageServerConfig.Create("broken-ls", "--stdio"), "PATH")
            ]);
        var server = new ScriptedServer();
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (launch, _) => launch.Command == "broken-ls" ? new MissingProcess(launch) : new ScriptedProcess(server);
        try
        {
            await using var pool = new LanguageSessionPool(registry);
            ServerFallbackEventArgs? notice = null;
            pool.ServerFellBack += (_, fallback) => notice = fallback;

            var session = await pool.GetSessionAsync("javascript", root, TestContext.Current.CancellationToken);

            Assert.Equal("mine", session!.Launch.Command);
            Assert.Null(session.Options.ServerOrigin);
            Assert.Equal(("javascript", "broken-ls", "mine"), (notice!.LanguageId, notice.FailedCommand, notice.UsedCommand));
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    }

    [Fact]
    public async Task A_configured_server_that_cannot_start_and_has_no_fallback_leaves_the_file_without_a_session()
    {
        var path = Path.Combine(root, "languages.json");
        File.WriteAllText(path, """{"javascript":{"extensions":[".js"],"server":{"command":"missing-ls"}}}""");
        var registry = await LanguageRegistry.LoadAsync(null, path, TestContext.Current.CancellationToken);
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (launch, _) => new MissingProcess(launch);
        try
        {
            await using var pool = new LanguageSessionPool(registry);

            Assert.Null(await pool.GetSessionAsync("javascript", root, TestContext.Current.CancellationToken));
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    }

    [Theory]
    [InlineData("app.js", "JavaScript", "typescript-language-server")]
    [InlineData("index.html", "HTML", "vscode-langservers-extracted")]
    [InlineData("Program.cs", "C#", "roslyn-language-server")]
    public void A_file_of_a_known_language_names_what_to_install(string file, string language, string package)
    {
        var hint = LanguageServerHints.ForPath(file)!;

        Assert.Equal(language, hint.DisplayName);
        Assert.Contains(package, hint.Install);
    }

    [Fact]
    public void A_file_no_known_server_serves_gets_no_hint()
    {
        Assert.Null(LanguageServerHints.ForPath("notes.md"));
    }

    [Fact]
    public Task A_file_without_a_server_gets_a_banner_with_the_install_command_until_it_is_dismissed() => SharedUi.RunAsync(async () =>
    {
        var first = Path.Combine(root, "script.lua");
        var second = Path.Combine(root, "other.lua");
        File.WriteAllText(first, "print(1)");
        File.WriteAllText(second, "print(2)");
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);
        var model = FileDocumentViewModel.Create(sessions: pool);
        model.Workspace = root;

        await model.LoadAsync(first, CancellationToken.None);

        // The missing-server banner names the install command without starting anything.
        Assert.True(model.HasLspBanner);
        Assert.Contains("Lua", model.LspBanner);
        Assert.Contains("lua-language-server", model.LspBanner);

        model.DismissLspBannerCommand.Execute(null);
        Assert.False(model.HasLspBanner);

        // One dismissal quiets the language: the next Lua file opens without the banner.
        await model.LoadAsync(second, CancellationToken.None, discardEdits: true);
        Assert.False(model.HasLspBanner);
        await model.ReleaseDocumentAsync();
    });

    [Fact]
    public Task Workspace_symbols_come_from_the_running_server_of_the_workspace_whatever_file_is_open() => SharedUi.RunAsync(async () =>
    {
        var code = Path.Combine(root, "a.js");
        var notes = Path.Combine(root, "notes.txt");
        File.WriteAllText(code, "let a;");
        File.WriteAllText(notes, "hello");
        var config = Path.Combine(root, "languages.json");
        File.WriteAllText(config, """{"javascript":{"extensions":[".js"],"server":{"command":"js-ls"}}}""");
        var registry = await LanguageRegistry.LoadAsync(null, config, CancellationToken.None);
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (_, _) => new ScriptedProcess(new ScriptedServer());
        try
        {
            await using var pool = new LanguageSessionPool(registry);
            var codeModel = FileDocumentViewModel.Create(sessions: pool);
            codeModel.Workspace = root;
            await codeModel.LoadAsync(code, CancellationToken.None);
            codeModel.StartEditorLsp();
            await codeModel.LspOpening;
            var notesModel = FileDocumentViewModel.Create(sessions: pool);
            notesModel.Workspace = root;
            await notesModel.LoadAsync(notes, CancellationToken.None);

            Assert.True(notesModel.SupportsWorkspaceSymbol);
            var symbols = await notesModel.RequestWorkspaceSymbolsAsync("w", CancellationToken.None);

            var symbol = Assert.Single(symbols!);
            Assert.Equal(("Widget", "Ui · Widget.cs"), (symbol.Name, symbol.Detail));
            await codeModel.ReleaseDocumentAsync();
            await notesModel.ReleaseDocumentAsync();
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    });

    [Fact]
    public Task Workspace_symbols_merge_every_running_server_one_row_in_turn() => SharedUi.RunAsync(async () =>
    {
        var script = Path.Combine(root, "a.js");
        var ruby = Path.Combine(root, "b.rb");
        File.WriteAllText(script, "let a;");
        File.WriteAllText(ruby, "a = 1");
        var config = Path.Combine(root, "languages.json");
        File.WriteAllText(
            config,
            """{"javascript":{"extensions":[".js"],"server":{"command":"js-ls"}},"ruby":{"extensions":[".rb"],"server":{"command":"rb-ls"}}}""");
        var registry = await LanguageRegistry.LoadAsync(null, config, CancellationToken.None);
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (_, _) => new ScriptedProcess(new ScriptedServer());
        try
        {
            await using var pool = new LanguageSessionPool(registry);
            var scriptModel = FileDocumentViewModel.Create(sessions: pool);
            scriptModel.Workspace = root;
            await scriptModel.LoadAsync(script, CancellationToken.None);
            scriptModel.StartEditorLsp();
            await scriptModel.LspOpening;
            var rubyModel = FileDocumentViewModel.Create(sessions: pool);
            rubyModel.Workspace = root;
            await rubyModel.LoadAsync(ruby, CancellationToken.None);
            rubyModel.StartEditorLsp();
            await rubyModel.LspOpening;

            var symbols = await scriptModel.RequestWorkspaceSymbolsAsync("w", CancellationToken.None);

            Assert.Equal(2, symbols!.Count);
            Assert.All(symbols, symbol => Assert.Equal("Widget", symbol.Name));
            await scriptModel.ReleaseDocumentAsync();
            await rubyModel.ReleaseDocumentAsync();
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    });

    [Fact]
    public Task A_workspace_symbol_search_that_every_server_fails_tells_the_user() => SharedUi.RunAsync(async () =>
    {
        var script = Path.Combine(root, "a.js");
        File.WriteAllText(script, "let a;");
        var config = Path.Combine(root, "languages.json");
        File.WriteAllText(config, """{"javascript":{"extensions":[".js"],"server":{"command":"js-ls"}}}""");
        var registry = await LanguageRegistry.LoadAsync(null, config, CancellationToken.None);
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (_, _) => new ScriptedProcess(new ScriptedServer { FailMethod = "workspace/symbol" });
        try
        {
            await using var pool = new LanguageSessionPool(registry);
            var model = FileDocumentViewModel.Create(sessions: pool);
            model.Workspace = root;
            await model.LoadAsync(script, CancellationToken.None);

            // The user asking for workspace symbols brings the server up by itself.
            var symbols = await model.RequestWorkspaceSymbolsAsync("w", CancellationToken.None);

            Assert.Null(symbols);
            Assert.Contains("boom", model.LspStatus);
            await model.ReleaseDocumentAsync();
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    });

    [Fact]
    public Task A_server_that_cannot_be_restarted_after_the_file_was_opened_updates_the_banner_and_the_status_line() => SharedUi.RunAsync(async () =>
    {
        var script = Path.Combine(root, "a.js");
        File.WriteAllText(script, "let a;");
        var config = Path.Combine(root, "languages.json");
        File.WriteAllText(config, """{"javascript":{"extensions":[".js"],"server":{"command":"js-ls"}}}""");
        var registry = await LanguageRegistry.LoadAsync(null, config, CancellationToken.None);
        var process = new ScriptedProcess(new ScriptedServer());
        var previous = LanguageServerProcess.DefaultFactory;
        LanguageServerProcess.DefaultFactory = (_, _) => process;
        try
        {
            await using var pool = new LanguageSessionPool(registry);
            var model = FileDocumentViewModel.Create(sessions: pool);
            model.Workspace = root;
            await model.LoadAsync(script, CancellationToken.None);
            model.StartEditorLsp();
            await model.LspOpening;
            Assert.False(model.HasLspBanner);
            Assert.False(model.HasLspStatus);

            // The server cannot be started again after the file was opened: nothing about the file open changes, yet the banner and
            // the status line must follow the session into "unavailable".
            var session = pool.Sessions.Single();
            process.FailStart = true;
            await Assert.ThrowsAsync<LanguageServerNotFoundException>(() => session.RestartAsync(CancellationToken.None));
            await session.RequestWorkspaceSymbolsAsync("w", CancellationToken.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.True(model.HasLspBanner);
            Assert.True(model.HasLspStatus);
            await model.ReleaseDocumentAsync();
        }
        finally
        {
            LanguageServerProcess.DefaultFactory = previous;
        }
    });

    [Fact]
    public async Task The_watcher_reports_a_new_file_the_server_asked_about_and_ignores_the_rest()
    {
        var reported = new TaskCompletionSource<IReadOnlyList<WatchedFileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new WorkspaceWatcher(root, changes =>
        {
            reported.TrySetResult(changes);
            return ValueTask.CompletedTask;
        });
        watcher.Register("w1", [new WatchedGlob("**/*.cs", 7)]);

        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "notes.txt"), "x");
        var wanted = Path.Combine(root, "src", "A.cs");
        File.WriteAllText(wanted, "class A;");

        var batch = await reported.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        Assert.Equal([new WatchedFileChange(LspUri.FromPath(wanted), 1)], batch);
    }
}
