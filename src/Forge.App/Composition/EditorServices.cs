using System.Diagnostics;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.Editor.Languages;
using Forge.Editor.TextMate;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Composition;

/// <summary>
/// Editor-layer services: the language table, the lazy language-server session pool and the TextMate grammar registry.
/// Nothing is started here; a language server only launches when a document asks for one.
/// </summary>
internal sealed class EditorServices : IAsyncDisposable
{
    private readonly LanguageSessionPool sessions;
    private bool disposed;

    private EditorServices(
        LanguageRegistry languages,
        LanguageSessionPool sessions,
        GrammarRegistry grammars,
        string? problem,
        IReadOnlyList<DiscoveredLanguageServer> discovered)
    {
        Languages = languages;
        this.sessions = sessions;
        Grammars = grammars;
        Problem = problem;
        DiscoveredServers = discovered;
    }

    public LanguageRegistry Languages { get; }

    public GrammarRegistry Grammars { get; }

    /// <summary>Why the language table fell back to the built-in defaults, or null.</summary>
    public string? Problem { get; }

    /// <summary>Servers found on this machine without being configured; the language table already includes them.</summary>
    public IReadOnlyList<DiscoveredLanguageServer> DiscoveredServers { get; }

    public int LanguageCount => Languages.Languages.Count;

    public int GrammarCount => Grammars.ScopeNames.Count;

    public LanguageSessionPool Sessions => sessions;

    public static EditorServices Create(AppPaths paths)
    {
        var grammars = new GrammarRegistry();
        try
        {
            grammars.AddUserGrammarDirectories(paths.WorkspaceDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A user grammar directory that cannot be read contributes no grammars; the editor still opens on the built-in ones.
        }

        // LoadAsync with null workspace reads only global defaults + user languages.json; each workspace resolves its own
        // <workspace>/.forge/languages.json lazily through RegistryForWorkspace so configs never leak across workspaces.
        var languages = LanguageRegistry.LoadAsync(workspacePath: null).AsTask().GetAwaiter().GetResult();
        var problem = languages.LoadErrors.Count == 0 ? null : languages.LoadErrors[0];

        // Servers already installed (PATH, VS Code/Cursor extensions and installations) are used as they are; a language
        // the user configured in languages.json keeps its own choice. Discovery never downloads or starts anything.
        IReadOnlyList<DiscoveredLanguageServer> discovered = [];
        try
        {
            discovered = LanguageServerDiscovery.Discover();
            languages = languages.WithDiscoveredServers(discovered);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Editor.ZLogWarning($"language server discovery failed: {exception.Message}");
        }

        var discoveredSnapshot = discovered;
        var globalErrors = new HashSet<string>(languages.LoadErrors, StringComparer.Ordinal);

        // One composition for every caller: the pool caches it per workspace, the startup hint asks the same function
        // through ComposeRegistryAsync and gets the file as it is now.
        ValueTask<LanguageRegistry> ResolveLanguages(string workspace, CancellationToken ct) =>
            ResolveWorkspaceLanguagesAsync(workspace, discoveredSnapshot, globalErrors, ct);

        // Server state, window/logMessage and stderr land in the app log: without them a server that never loads a project
        // or exits during the handshake leaves the editor silently without diagnostics and nothing to diagnose it from.
        var pool = new LanguageSessionPool(languages, new LanguageSessionPoolOptions
        {
            Log = static message => AppLogs.Editor.ZLogInformation($"lsp {message}"),
            RegistryForWorkspace = ResolveLanguages,
        });
        // A discovered server that cannot start is replaced by the one the user configured; the user has to know the server
        // they asked for is now the one running, so a toast says it once (a repeat of the same sentence collapses into one).
        pool.ServerFellBack += static (_, fallback) =>
            NotificationCenter.Current?.Notify(
                NotificationLevel.Warning,
                InspectorStrings.FilesLspFallbackTitleText(),
                InspectorStrings.FilesLspFallbackBodyText(
                    LocText.Literal(fallback.LanguageId),
                    LocText.Literal(fallback.FailedCommand),
                    LocText.Literal(fallback.Reason.Length == 0 ? "?" : fallback.Reason.Split('\n')[0].Trim()),
                    LocText.Literal(fallback.UsedCommand)),
                "lsp-fallback:" + fallback.LanguageId);

        // A languages.json that does not parse (or names a server wrongly) is reported once, after the window exists.
        if (languages.LoadErrors.Count > 0)
        {
            var errors = string.Join(Environment.NewLine, languages.LoadErrors);
            Dispatcher.UIThread.Post(
                () => NotificationCenter.Current?.Notify(
                    NotificationLevel.Warning,
                    InspectorStrings.FilesLspConfigTitleText(),
                    LocText.Literal(errors),
                    "lsp-config"),
                DispatcherPriority.Background);
        }

        return new EditorServices(languages, pool, grammars, problem, discovered);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        await sessions.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Kills the running language servers at once without their shutdown handshake: the last-resort process teardown.</summary>
    public void Abort() => sessions.Abort();

    /// <summary>
    /// Loads <paramref name="workspace"/>'s own <c>.forge/languages.json</c> over the global table and appends the servers
    /// discovery found, reporting the errors that only this workspace's file contributed. No caching here: the pool caches
    /// the result per workspace, and the startup hint deliberately does not.
    /// </summary>
    private static async ValueTask<LanguageRegistry> ResolveWorkspaceLanguagesAsync(
        string workspace,
        IReadOnlyList<DiscoveredLanguageServer> discovered,
        HashSet<string> globalErrors,
        CancellationToken ct)
    {
        var loaded = await LanguageRegistry.LoadAsync(workspace, ct: ct).ConfigureAwait(false);
        var workspaceOnlyErrors = loaded.LoadErrors.Where(err => !globalErrors.Contains(err)).ToArray();
        if (workspaceOnlyErrors.Length > 0)
        {
            var workspaceErrors = string.Join(Environment.NewLine, workspaceOnlyErrors);
            var key = "lsp-config:" + workspace;
            Dispatcher.UIThread.Post(
                () => NotificationCenter.Current?.Notify(
                    NotificationLevel.Warning,
                    InspectorStrings.FilesLspConfigTitleText(),
                    LocText.Literal(workspaceErrors),
                    key),
                DispatcherPriority.Background);
        }

        return loaded.WithDiscoveredServers(discovered);
    }
}
