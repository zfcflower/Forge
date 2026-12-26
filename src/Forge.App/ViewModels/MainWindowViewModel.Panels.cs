using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.Terminal;
using Forge.App.Git;
using Forge.App.Workbench;
using Forge.App.Lifecycle;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    // ---------------------------------------------------------------- panels and documents

    private void ApplyPanelContext()
    {
        var session = activeSession;
        if (session is null)
        {
            Changes.Attach(PanelContext.Empty);
            Files.Attach(PanelContext.Empty);
            Todos.Attach(null);
            Reviews.Attach(PanelContext.Empty);
            Specs.Attach(PanelContext.Empty);
            Artifacts.Attach(PanelContext.Empty);
            GitSync.Attach(PanelContext.Empty);
            // Same tail as the non-empty path: the finished menu, the sub-agent tabs and the tree's current row go together.
            SyncSubAgentRegion();
            ReapplyReviewOwners();
            return;
        }

        var projectRoot = session.Info.ProjectId is { } projectId && projectRoots.TryGetValue(projectId, out var root)
            ? root
            : null;

        var context = new PanelContext(session.SessionId, session.WorkDir, projectRoot)
        {
            GitWrites = true,
            GitCommits = true,
        };
        Changes.Attach(context);
        Files.Attach(context);
        Todos.Attach(session.SessionId);
        Reviews.Attach(context);
        Specs.Attach(context);
        Artifacts.Attach(context);
        GitSync.Attach(context);
        ReapplyReviewOwners();
        SyncSubAgentRegion();
    }

    /// <summary>
    /// The fixed changes tab's name carries the range the document lists: one tab shows different
    /// comparisons, so the tab is the only place outside the panel that says which one is in front.
    /// </summary>
    private void OnChangesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(ChangesViewModel.ScopeLabel), StringComparison.Ordinal))
        {
            Workbench.ChangesTabTitle = Changes.TabTitle;
        }
    }

    /// <summary>
    /// The files panel's git row feeds the composer's strip: the branch in the title row and the ahead/behind markers. The
    /// CI marker went away with the Git panel — a pull request is a conversation topic now, not a status readout.
    /// </summary>
    private void OnGitSyncPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(GitSyncViewModel.BranchLabel):
                OnPropertyChanged(nameof(ActiveBranchText));
                OnPropertyChanged(nameof(HasActiveBranch));
                break;
            case nameof(GitSyncViewModel.AheadBehindText):
                Status.SetAheadBehind(GitSync.AheadBehindText);
                break;
        }
    }

    /// <summary>
    /// The description the 打开 PR dialog starts with: the plan summary plus
    /// the generated plan), rendered from this session's plan. Nothing is sent until the dialog is confirmed.
    /// </summary>
    private async Task<string?> DescribePullRequestAsync()
    {
        if (activeSession is not { } session)
        {
            return null;
        }

        try
        {
            // Three store reads: awaited, so the UI thread is free while they run.
            var todos = composition.Todos;
            var plan = await composition.Plans.GetPlanSummaryAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var steps = await todos.ListAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var groups = await composition.TodoGroups.ListGroupsAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var body = Forge.Workspace.PrBodyRenderer.Render(plan, steps, groups);
            return body.Length > 0 ? body : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Ship.ZLogWarning($"could not render the plan for the pull request body: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The row's own confirmations (a merge commit, deleting the remote branch) go through the same shell dialog as every other
    /// question, so nothing destructive happens without one modal.
    /// </summary>
    private Task<bool> ConfirmGitRowActionAsync(string title, string message) =>
        dialogs is null ? Task.FromResult(false) : dialogs.ConfirmAsync(title, message, ShellStrings.DialogOk, ShellStrings.DialogCancel);

    /// <summary>
    /// What the commit form starts with: the subject the step being worked on would commit under (its own commit subject, else
    /// its title). A loose queue item is not a step, and a failed read means no suggestion rather than an error.
    /// </summary>
    private async Task<string?> SuggestCommitMessageAsync(string sessionId)
    {
        try
        {
            var items = await composition.Todos.ListAsync(sessionId, CancellationToken.None).ConfigureAwait(true);
            var step = items.FirstOrDefault(static item => item.Status == TodoStatus.InProgress && item.GroupId is not null);
            return step is null ? null : step.CommitSubject ?? step.Title;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The dock's "打开 PR…": the dialog lives in the view, the row only gets the answer.</summary>
    private Task<Git.PullRequestDraft?> ComposePullRequestAsync(Git.PullRequestDraft draft) =>
        dialogs is null ? Task.FromResult<Git.PullRequestDraft?>(null) : dialogs.ComposePullRequestAsync(draft, CancellationToken.None);

    private void OpenFile(string path, bool newTab) => _ = OpenFileAsync(path, newTab, CancellationToken.None);

    /// <summary>
    /// Opens or reuses a file tab. The two overrides are independent on purpose: a caller that knows which workspace owns the
    /// file (a stored diagnostic, a definition target) can pass it without also claiming a review owner, and a caller that
    /// knows the review owner does not have to know the workspace.
    /// </summary>
    private async Task OpenFileAsync(
        string path, bool newTab, CancellationToken ct, string? workspaceOverride = null,
        Review.ReviewOwner? reviewOwnerOverride = null, bool hasReviewOwnerOverride = false,
        bool hasWorkspaceOverride = false)
    {
        var resolved = ResolveFilePath(path);
        if (resolved is null)
        {
            return;
        }

        var id = newTab ? WorkbenchIds.PinnedFileTab(resolved) : WorkbenchIds.PreviewTab;
        var workspace = hasWorkspaceOverride ? workspaceOverride : activeSession?.WorkDir;
        if (FindFileTab(resolved) is { Content: FileDocumentViewModel same } sameTab)
        {
            if (!same.IsDirty && !same.IsSaving)
            {
                await same.LoadAsync(resolved, ct).ConfigureAwait(true);
                sameTab.Title = same.TabTitle;
            }

            if (newTab && same.IsPreviewTab)
            {
                // "Open in new tab" on the file the preview tab shows pins that tab in place; its server is already loading.
                same.IsPreviewTab = false;
                Workbench.RekeyTab(sameTab, WorkbenchIds.PinnedFileTab(resolved));
                same.StartEditorLsp();
            }

            WorkbenchLayout.ActivateTab(sameTab);
            return;
        }

        if (Workbench.FindTab(id) is { Content: FileDocumentViewModel open } tab)
        {
            if (open.IsDirty && !await ConfirmDiscardManyAsync(() => [open]).ConfigureAwait(true))
            {
                return;
            }

            open.Workspace = workspace;
            open.IsPreviewTab = !newTab;
            ConfigureReview(open, reviewOwnerOverride, hasReviewOwnerOverride);
            await open.LoadAsync(resolved, ct, discardEdits: true).ConfigureAwait(true);
            tab.Title = open.TabTitle;
            WorkbenchLayout.ActivateTab(tab);
            return;
        }

        var document = FileDocumentViewModel.Create(composition.Editor?.Grammars, composition.Editor?.Sessions);
        document.Workspace = workspace;
        document.IsPreviewTab = !newTab;
        document.FindOpenDocument = path => FindFileTab(path)?.Content as FileDocumentViewModel;
        document.PinPreviewTabRequested += OnFileDocumentPinRequested;
        ConfigureReview(document, reviewOwnerOverride, hasReviewOwnerOverride);
        var opened = false;
        try
        {
            await document.LoadAsync(resolved, ct).ConfigureAwait(true);
            if (Workbench.FindTab(id) is not null || FindFileTab(resolved) is not null)
            {
                return;
            }

            Workbench.OpenTab(Workbench.PreviewTabs, id, TabKind.FilePreview, document, document.TabTitle);
            document.PropertyChanged += OnFileDocumentChanged;
            AttachEditorNavigation(document);
            opened = true;
        }
        finally
        {
            if (!opened)
            {
                document.DisposeReview();
                await document.ReleaseDocumentAsync().ConfigureAwait(true);
            }
        }
    }

    private void ConfigureReview(FileDocumentViewModel document, Review.ReviewOwner? ownerOverride = null, bool hasOverride = false)
    {
        // The opener either pins an owner (a stored diagnostic, a definition target) or leaves the document to the tab on
        // screen: a preview has no owner of its own, so every tab switch re-resolves it (ApplyPanelContext).
        document.PinReviewOwner(hasOverride ? ownerOverride : null);
        document.ConfigureReview(CreateReviewServices(), hasOverride ? ownerOverride : ActiveReviewOwner());
    }

    /// <summary>
    /// The session a preview's review comments belong to: the one on screen, same as the review panel and the diff view, so
    /// an opinion written in A's preview is A's and is gone after switching to B (forge-app "Agent 会话的界面与接线").
    /// </summary>
    private Review.ReviewOwner? ActiveReviewOwner()
    {
        if (activeSession is not { WorkDir.Length: > 0 } session)
        {
            return null;
        }

        return new Review.ReviewOwner(session.WorkDir, session.SessionId);
    }

    /// <summary>
    /// Hands every open preview the owner of the tab on screen again. Without this, a document keeps the owner it was opened
    /// under, and a comment written in one agent session's preview would be filed - and shown - under another session.
    /// </summary>
    private void ReapplyReviewOwners()
    {
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is not FileDocumentViewModel document)
            {
                continue;
            }

            var owner = document.PinnedReviewOwner ?? ActiveReviewOwner();
            if (document.ReviewOwner != owner)
            {
                document.ConfigureReview(CreateReviewServices(), owner);
            }
        }
    }

    /// <summary>The review panel, the file previews and the changes view share one review store, delivery path and panel refresh.</summary>
    private Review.ReviewServices CreateReviewServices() =>
        reviewServices ??= new(
            reviews,
            (sessionId, text, withdrawn) => sessions.TryGetValue(sessionId, out var target) && target.TryQueueMessage(text, withdrawn),
            () => _ = RefreshReviewsAsync(),
            // The step a comment written over a file belongs to: the in-progress row of the session that owns the comment,
            // read from the plan store when the draft is created (null when nothing is in progress). It is the owner's plan,
            // not the active tab's, because the problem list opens files from other sessions.
            CurrentStepAsync)
        {
            // Unified review comment routing: active root / user-driven Agent session -> itself,
            // model-spawned child -> parent Agent session, archived/removed -> active root session.
            ResolveTargetSession = ResolveReviewTargetSessionAsync,
            Todos = composition.Todos,
        };

    /// <summary>
    /// The step a review comment belongs to: the session's own in-progress checklist row, read from the plan store rather than
    /// from a panel that may never have been attached. Null when that session has nothing in progress, which is the honest
    /// answer - a comment written after the step finished belongs to no step and cannot hold one back.
    /// </summary>
    private async Task<string?> CurrentStepAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var items = await composition.Todos.ListAsync(sessionId, ct).ConfigureAwait(true);
        foreach (var item in items)
        {
            if (item.Status == TodoStatus.InProgress)
            {
                return item.Id;
            }
        }

        return null;
    }

    private async Task RefreshReviewsAsync()
    {
        try
        {
            await Reviews.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Review.ZLogWarning($"panel refresh failed: {exception.Message}");
        }
    }

    private TabModel? FindFileTab(string resolved)
    {
        var full = Path.GetFullPath(resolved);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel file && string.Equals(file.Path, full, comparison))
            {
                return tab;
            }
        }

        return null;
    }

    private void OnFileDocumentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FileDocumentViewModel.TabTitle) || sender is not FileDocumentViewModel file)
        {
            return;
        }

        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (ReferenceEquals(tab.Content, file))
            {
                tab.Title = file.TabTitle;
            }
        }
    }

    /// <summary>
    /// A preview file tab the user edited or asked a semantic question in becomes a pinned tab: the same view model, editor
    /// and language session stay, only the tab id changes, so a later click on another file no longer replaces the edited
    /// buffer (and the saved layout keeps it as a pinned file).
    /// </summary>
    private void OnFileDocumentPinRequested(object? sender, EventArgs e)
    {
        if (sender is not FileDocumentViewModel document || string.IsNullOrEmpty(document.Path))
        {
            return;
        }

        var id = WorkbenchIds.PinnedFileTab(Path.GetFullPath(document.Path));
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (ReferenceEquals(tab.Content, document))
            {
                Workbench.RekeyTab(tab, id);
                return;
            }
        }
    }

    private async Task<bool> ConfirmDiscardAsync(FileDocumentViewModel file, bool archive = false)
    {
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(InspectorStrings.FilesUnsavedText());
            return false;
        }

        var name = Path.GetFileName(file.Path);
        return await dialogs.ConfirmAsync(
archive ? InspectorStrings.FilesArchiveTitle : InspectorStrings.FilesDiscardTitle,
                archive ? InspectorStrings.FilesArchiveMessage(name) : InspectorStrings.FilesDiscardMessage(name),
archive ? InspectorStrings.FilesArchiveConfirm : InspectorStrings.FilesDiscardConfirm,
                ShellStrings.DialogCancel)
            .ConfigureAwait(true);
    }

    private async Task<bool> ConfirmDiscardManyAsync(Func<List<FileDocumentViewModel>> collect, bool archive = false)
    {
        for (var round = 0; round < 2; round++)
        {
            var snapshot = new List<(FileDocumentViewModel File, string Text)>();
            foreach (var file in collect())
            {
                if (file.IsSaving)
                {
                    Status.SetWorkspaceProblem(InspectorStrings.FilesBusyText());
                    return false;
                }

                if (file.IsDirty)
                {
                    snapshot.Add((file, file.EditText));
                }
            }

            if (snapshot.Count == 0)
            {
                return true;
            }

            foreach (var (file, _) in snapshot)
            {
                if (!await ConfirmDiscardAsync(file, archive).ConfigureAwait(true))
                {
                    return false;
                }
            }

            if (SnapshotStillCurrent(snapshot, collect()))
            {
                return true;
            }
        }

        Status.SetWorkspaceProblem(InspectorStrings.FilesUnsavedText());
        return false;
    }

    private static bool SnapshotStillCurrent(List<(FileDocumentViewModel File, string Text)> snapshot, List<FileDocumentViewModel> now)
    {
        foreach (var file in now)
        {
            if (!file.IsDirty)
            {
                continue;
            }

            var found = false;
            foreach (var (known, text) in snapshot)
            {
                if (ReferenceEquals(known, file))
                {
                    found = string.Equals(text, file.EditText, StringComparison.Ordinal);
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private List<FileDocumentViewModel> DirtyFiles(string? underRoot)
    {
        var result = new List<FileDocumentViewModel>();
        string? prefix = null;
        if (!string.IsNullOrEmpty(underRoot))
        {
            prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(underRoot)) + Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel { IsDirty: true } file
                && (prefix is null || file.Path.StartsWith(prefix, comparison)))
            {
                result.Add(file);
            }
        }

        return result;
    }

    private async Task<bool> ConfirmCloseTabAsync(TabModel tab)
    {
        // The one unconditional refusal: a live sub-agent's tab is the window onto a run, so no user gesture closes it
        // (the strip hides its close box; this stands in for the middle click and whatever else reaches the guard).
        if (TabModel.BlocksUserClose(tab))
        {
            return false;
        }

        return tab.Content is not FileDocumentViewModel { IsDirty: true } file
            || await ConfirmDiscardManyAsync(() => [file]).ConfigureAwait(true);
    }

    private Task<bool> ConfirmArchiveAsync(string sessionId)
    {
        if (!sessions.TryGetValue(sessionId, out var session) || string.IsNullOrEmpty(session.WorkDir))
        {
            return Task.FromResult(true);
        }

        var root = session.WorkDir;
        return ConfirmDiscardManyAsync(() => DirtyFiles(root), archive: true);
    }
    public bool HasUnsavedFiles
    {
        get
        {
            foreach (var tab in Workbench.PreviewTabs.Tabs)
            {
                if (tab.Content is FileDocumentViewModel { IsDirty: true })
                {
                    return true;
                }
            }

            return false;
        }
    }

    public Task<bool> ConfirmCloseWindowAsync() => ConfirmDiscardManyAsync(() => DirtyFiles(null));

    /// <summary>
    /// File-panel rows carry workspace-relative paths, while spec-tree rows and restored snapshots are already absolute.
    /// A relative path is resolved against the active session's working directory so the document never depends on the
    /// process working directory. Without an active session there is nothing to resolve against: the open is skipped with
    /// a status-bar hint instead of throwing.
    /// </summary>
    private string? ResolveFilePath(string path)
    {
        if (Path.IsPathFullyQualified(path))
        {
            return path;
        }

        if (activeSession is null || activeSession.WorkDir.Length == 0)
        {
            Status.SetWorkspaceProblem(ShellStrings.ShellNoOpenSessionText());
            return null;
        }

        return Path.GetFullPath(Path.Combine(activeSession.WorkDir, path));
    }

    private void ShowChangesAsync(string? path) => _ = ShowChangesCoreAsync(path);

    /// <summary>Opens the fixed changes tab of the preview group and optionally jumps to one file's diff.</summary>
    private async Task ShowChangesCoreAsync(string? path)
    {
        if (!await EnsureRequiredEnvironmentAsync(CancellationToken.None).ConfigureAwait(true))
        {
            return;
        }

        ShowChangesTab(activate: true);
        if (path is null)
        {
            await Changes.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            return;
        }

        await Changes.ShowFileAsync(path, CancellationToken.None).ConfigureAwait(true);
    }

    private void ShowChangesTab(bool activate)
    {
        Workbench.OpenTab(
            Workbench.PreviewTabs,
            WorkbenchIds.ChangesTab,
            TabKind.Changes,
            Changes,
            Changes.TabTitle,
            activate: activate,
            closable: false);
    }
}
