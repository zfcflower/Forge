using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.IO.Tools;
using ZLogger;

namespace Forge.App.Composition;

/// <summary>
/// The one thing the shell says at startup when this machine has no language server at all: a code project keeps working —
/// editing, the file tools and a build through <c>shell</c> all stay — but completion, error marks, go-to-definition and the
/// five code-intelligence tools are silently absent, and "this editor is just not very clever" is not something a user can
/// diagnose or fix.
/// <para>The predicate is whether any named server's program exists on this machine — not whether the language table names
/// one, and not whether discovery returned anything. The built-in C# entry names a server whether or not it is installed,
/// and a server the user wrote in <c>languages.json</c> was never "discovered" yet works; both cases are decided by the
/// same question the per-file banner asks, which is whether the command resolves.</para>
/// <para>Whether a directory is a code project is <see cref="RepoMapTool.IsBuildEntry"/>'s list, not a second one: a map that
/// calls a directory a project and a hint that does not would disagree with nothing to notice.</para>
/// </summary>
internal static class LanguageServerStartupHint
{
    /// <summary>
    /// Whether <paramref name="root"/>'s own entries include a build entry point. One directory level, never a walk: a
    /// project file below the root is still a project, but finding one costs a whole tree visit at startup, and the hint is
    /// only worth having while it is cheap.
    /// </summary>
    public static bool IsCodeProject(string root)
    {
        if (!Directory.Exists(root))
        {
            return false;
        }

        foreach (var file in Directory.EnumerateFiles(root))
        {
            if (RepoMapTool.IsBuildEntry(Path.GetFileName(file)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Says so, once, when no language here has an installed server and the startup workspace is a code project. A workspace
    /// that is not one stays silent: a notes folder needs no language server, and a warning there would be noise the user
    /// cannot act on.
    /// <para>The table asked is the composition the editor and the code tools share — the built-in defaults, the global
    /// <c>languages.json</c>, that workspace's <c>.forge/languages.json</c> and the servers discovery found — not the app's
    /// global table. The workspace file is part of the answer: a user who takes this hint's advice and writes a server there
    /// gets the editor and the code tools working, and a predicate reading the global table alone would greet them with the
    /// same toast on every start.</para>
    /// <para>It is composed afresh rather than read from the pool's cache: the pool caches a workspace's table on first use
    /// and evicts it only when the workspace closes, so warming it before any document is open would make the very file this
    /// toast asks the user to write unread until a restart.</para>
    /// </summary>
    /// <param name="notifications">The shell's one notification seam; null in a headless composition, which then says nothing.</param>
    /// <param name="pool">The editor's own session pool: its composition of a workspace table is the one asked.</param>
    /// <param name="workspaceRoot">The workspace the app started in.</param>
    public static async Task NotifyIfMissingAsync(
        INotifications? notifications,
        LanguageSessionPool pool,
        string workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(pool);

        if (notifications is null)
        {
            return;
        }

        LanguageRegistry languages;
        try
        {
            // The pool's own composition, by its own normalization: it is the table the editor and the five code tools will
            // read for this workspace, so a second resolver here could only differ from it.
            var root = Path.GetFullPath(workspaceRoot);

            // The project check comes first: it is one directory listing, while resolution reads config files, and a
            // workspace that is not a code project needs neither.
            if (!IsCodeProject(root))
            {
                return;
            }

            languages = await pool.ComposeRegistryAsync(root, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // One toast is never worth failing startup over. This runs unawaited from the dispatcher, so the alternative is
            // losing the failure entirely: a workspace that cannot be listed or a config that cannot be read is recorded
            // rather than thrown into a task nobody observes.
            AppLogs.Editor.ZLogWarning($"language server hint skipped: {exception.Message}");
            return;
        }

        if (HasInstalledServer(languages))
        {
            return;
        }

        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleLspMissingText(),
            NotificationsStrings.NotificationsBodyLspMissingText(),
            // One key for the one fact: a second window, a second composition in the same process, one toast.
            "lsp-missing");
    }

    /// <summary>
    /// Whether any language here names a server program that exists on this machine. Asked of the disk, because that is the
    /// fact the hint is about: the built-in C# entry names a server whether or not roslyn is installed (it is how the editor
    /// knows what to look for), so counting entries that name one would leave the hint silent on a default machine without
    /// it — exactly the machine it was written for. <see cref="LanguageDefinition.ServerOrigin"/> cannot answer it either: a
    /// server the user wrote in <c>languages.json</c> has no origin and is just as real.
    /// <para>A discovered server that does not resolve still leaves the one the user configured behind it as
    /// <see cref="LanguageDefinition.Fallback"/>, which the pool starts when the discovered one fails — so that one counts
    /// too, or the hint would report a machine as serverless while a working fallback sits in the same entry.</para>
    /// </summary>
    private static bool HasInstalledServer(LanguageRegistry languages)
    {
        foreach (var language in languages.Languages)
        {
            if (Resolves(language.Server) || Resolves(language.Fallback?.Server))
            {
                return true;
            }
        }

        return false;

        static bool Resolves(LanguageServerConfig? server)
        {
            if (server is null)
            {
                return false;
            }

            try
            {
                LanguageServerProcess.ResolveExecutable(server.Command);
                return true;
            }
            catch (LanguageServerNotFoundException)
            {
                // Not installed; the next candidate — the fallback, or the next language — may be.
                return false;
            }
        }
    }
}
