using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Workbench;
using Forge.App.Logging;
using Forge.Editor.Lsp;
using Forge.IO;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// The list follows the active session's workspace: the problems shown are the ones a Worker started from this tab could
    /// actually fix, so the hand-off never has to guess which workspace it is aiming at. Without a live session there is
    /// nothing to follow and nothing to hand off.
    /// </summary>
    private void SyncProblemsWorkspace() =>
        Problems.SetWorkspace(activeSession?.WorkDir, activeSession is { IsReadOnlyView: false });

    /// <summary>The footer button's command: hand the picked diagnostics to a Worker agent session of this workspace.</summary>
    private void HandOffProblems(IReadOnlyList<WorkspaceDiagnostic> problems) => _ = HandOffProblemsAsync(problems);

    /// <summary>
    /// Opens a Worker agent session under the workspace's active root and leaves the problem list in its composer as a draft —
    /// the user reads it and sends it, the same way the home page's flow cards open a session. The root comes from the active
    /// session's own lineage (an agent session's parent, or the session itself), and the kind is resolved the way the project
    /// tree's "new agent session" menu resolves it, so both entries offer what the workspace has.
    /// </summary>
    private async Task HandOffProblemsAsync(IReadOnlyList<WorkspaceDiagnostic> problems)
    {
        if (problems.Count == 0 || activeSession is not { IsReadOnlyView: false } session)
        {
            return;
        }

        var workspace = session.WorkDir;
        if (string.IsNullOrEmpty(workspace))
        {
            return;
        }

        var rootId = session.SessionId;
        SessionInfo? root;
        AgentDefinition? kind;
        try
        {
            root = await BackgroundRead.RunAsync(
                    token => composition.Sessions.GetSessionAsync(rootId, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
            kind = await BackgroundRead.RunAsync(_ => Task.FromResult(WorkerKind(workspace)), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or Microsoft.Data.Sqlite.SqliteException)
        {
            Status.SetWorkspaceProblem(LocText.Literal(AgentSessionStrings.AgentSessionOpenFailed(exception.Message)));
            AppLogs.Session.ZLogWarning($"problems hand-off refused: {exception.Message}");
            return;
        }

        if (root is null || root.Status != SessionStatus.Active)
        {
            Status.SetWorkspaceProblem(InspectorStrings.ProblemsFixNoSessionText());
            return;
        }

        if (kind is null)
        {
            Status.SetWorkspaceProblem(InspectorStrings.ProblemsFixNoWorkerText());
            return;
        }

        try
        {
            var created = await BackgroundRead.RunAsync(
                    token => composition.Catalog.CreateAsync(
                        new SessionCreate(root.WorkspacePath, kind.Name)
                        {
                            ProjectId = root.ProjectId,
                            WorktreePath = root.WorktreePath,
                            Branch = root.Branch,
                            AgentKind = kind.Name,
                        },
                        token),
                    CancellationToken.None)
                .ConfigureAwait(true);
            await OpenSessionByIdAsync(created.Id, CancellationToken.None).ConfigureAwait(true);
            if (sessions.TryGetValue(created.Id, out var opened) && !opened.IsReadOnlyView)
            {
                opened.Draft = Problems.BuildDraft(problems);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException
                                              or Microsoft.Data.Sqlite.SqliteException)
        {
            Status.SetWorkspaceProblem(LocText.Literal(AgentSessionStrings.AgentSessionOpenFailed(exception.Message)));
            AppLogs.Session.ZLogWarning($"problems hand-off refused: {exception.Message}");
        }
    }

    /// <summary>
    /// The Worker kind of a workspace, resolved from the prompt templates the way the tree's agent menu resolves it, and only
    /// when the kind can actually drive a user-opened session. Reads template files, so it belongs on the background reader.
    /// </summary>
    private AgentDefinition? WorkerKind(string workspace)
    {
        try
        {
            var kinds = AgentCatalogue.Resolve(composition.PromptTemplates.Resolve(workspace), composition.AgentDefaults);
            var kind = kinds.FirstOrDefault(static candidate =>
                string.Equals(candidate.Name, "Worker", StringComparison.Ordinal));
            return kind is not null && AgentCatalogue.UnavailableReason(kind) is null ? kind : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Tree.ZLogWarning($"agent kinds unreadable in '{workspace}': {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Opens the file a problem row points at, with the caret on the diagnostic. A file already open is activated rather
    /// than reopened. The workspace still comes from the diagnostic itself and not from the active session: the list is
    /// scoped to one workspace, but its rows outlive a switch by a publish, and the file must open where it actually lives.
    /// </summary>
    private void OpenProblem(WorkspaceDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        _ = OpenProblemAsync(diagnostic);
    }

    private async Task OpenProblemAsync(WorkspaceDiagnostic diagnostic)
    {
        try
        {
            var target = new EditorLspDefinitionTarget(diagnostic.Path, diagnostic.Range.Start, diagnostic.Encoding);

            // The list spans workspaces, so the review owner has to come from the workspace the diagnostic names — not from the
            // active session, which would key a comment on another project's file to the wrong conversation. No session of that
            // workspace means no owner, so review stays off for the file instead of being attached to a stranger.
            var owner = FindReviewOwner(diagnostic.Workspace);
            if (FindFileTab(diagnostic.Path) is { } existing)
            {
                WorkbenchLayout.ActivateTab(existing);
            }
            else
            {
                await OpenFileAsync(
                    diagnostic.Path,
                    newTab: true,
                    CancellationToken.None,
                    workspaceOverride: diagnostic.Workspace,
                    reviewOwnerOverride: owner,
                    hasReviewOwnerOverride: true,
                    hasWorkspaceOverride: true).ConfigureAwait(true);
            }

            if (FindFileTab(diagnostic.Path) is { Content: FileDocumentViewModel opened } &&
                opened.HasDocument && !opened.HasError && !opened.IsEditorFaulted)
            {
                opened.RevealEditorPosition(target);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Status.SetWorkspaceProblem(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
        }
    }

    /// <summary>
    /// The review owner of a workspace: the active session when it is the one that has this workspace open, else the first
    /// session that does, else null. Several sessions can share one workspace, and the reader is looking at the active one, so
    /// a comment written from this panel must not land in a different conversation's queue.
    /// </summary>
    private Review.ReviewOwner? FindReviewOwner(string workspace)
    {
        if (workspace.Length == 0)
        {
            return null;
        }

        if (activeSession is { WorkDir: { Length: > 0 } activeDirectory } active &&
            WorkspacePath.SamePath(activeDirectory, workspace))
        {
            return new Review.ReviewOwner(active.WorkDir, active.SessionId);
        }

        foreach (var open in sessions.Values)
        {
            if (open.WorkDir is { Length: > 0 } directory && WorkspacePath.SamePath(directory, workspace))
            {
                return new Review.ReviewOwner(open.WorkDir, open.SessionId);
            }
        }

        return null;
    }
}
