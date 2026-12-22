using System.ComponentModel;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.ViewModels;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.Review;

/// <summary>Where one review session's comments live: the session's directory and its id.</summary>
internal sealed record ReviewOwner(string WorkspacePath, string SessionId)
{
    /// <summary>
    /// True when a <see cref="ReviewStore.Changed"/> event names this owner's scope, which is the one a surface may react to.
    /// The session is compared ordinally (an id is one string) and the directory the way the file system spells it: a store
    /// hands back the spelling the writer used, which is the session's own directory here.
    /// </summary>
    internal bool Covers(string workspacePath, string sessionId) =>
        string.Equals(SessionId, sessionId, StringComparison.Ordinal)
        && string.Equals(
            WorkspacePath,
            workspacePath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>
/// Where one review session's comments live and how their drafts are filed: the store, the delivery path, the panel refresh
/// and the step a new draft belongs to. <see cref="CurrentStepId"/> takes the comment owner's session because that is the
/// session the step belongs to - the active tab may be another one (the problem list opens files from other sessions).
/// </summary>
internal sealed record ReviewServices(
    ReviewStore Store,
    Func<string, string, Action, bool> Send,
    Action Changed,
    Func<string, CancellationToken, Task<string?>>? CurrentStepId = null)
{
    /// <summary>Where the session's plan is read for stale-finding exclusion; null means findings never become stale.</summary>
    public ITodoStore? Todos { get; init; }

    /// <summary>Open reviewer findings per file, with stale findings excluded.</summary>
    public Task<IReadOnlyList<FileBlockingCount>> OpenBlockingByFileAsync(
        string workspacePath,
        string sessionId,
        CancellationToken ct) =>
        ReviewStaleness.OpenBlockingByFileAsync(Store, Todos, workspacePath, sessionId, ct);

    /// <summary>
    /// Resolves which active session receives review comments owned by a given session id:
    /// active root or user-driven agent session -> itself; model-spawned sub-agent -> its parent agent session;
    /// archived/removed/unavailable -> active root session of that worktree.
    /// Null keeps the owner session (used in tests without a window).
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? ResolveTargetSession { get; init; }

    /// <summary>Resolves the active target session id for comments owned by <paramref name="ownerSessionId"/>.</summary>
    public async Task<string?> ResolveTargetAsync(string ownerSessionId, CancellationToken ct) =>
        ResolveTargetSession is null
            ? ownerSessionId
            : await ResolveTargetSession(ownerSessionId, ct).ConfigureAwait(true);

    /// <summary>
    /// Routes and delivers a formatted review message for <paramref name="commentIds"/> owned by
    /// <paramref name="ownerSessionId"/>. When routing redirects comments away from their original owner
    /// (for example a model sub-agent or an archived session falling back to the active root), reassigns
    /// their <c>session_id</c> to the target session before handing the message to the queue so the
    /// receiving agent can list and resolve them via <c>review_comments</c>/<c>review_comment_resolve</c>.
    /// </summary>
    public async Task<bool> DeliverAsync(
        string ownerSessionId,
        IReadOnlyList<long> commentIds,
        string text,
        Action onWithdrawn,
        CancellationToken ct)
    {
        var target = await ResolveTargetAsync(ownerSessionId, ct).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var reassigned = !string.Equals(target, ownerSessionId, StringComparison.Ordinal);
        if (reassigned)
        {
            try
            {
                await Store.ReassignSessionAsync(commentIds, target, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
            {
                AppLogs.Review.ZLogWarning($"review send: reassigning comments from '{ownerSessionId}' to '{target}' failed: {exception.Message}");
                return false;
            }
        }

        if (Send(target, text, onWithdrawn))
        {
            return true;
        }

        if (reassigned)
        {
            try
            {
                await Store.ReassignSessionAsync(commentIds, ownerSessionId, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
            {
                AppLogs.Review.ZLogWarning($"review send: rolling back comment ownership to '{ownerSessionId}' failed: {exception.Message}");
            }
        }

        return false;
    }
}

/// <summary>Drafts pinned to the file's owning session. Sending saves and validates before queueing.</summary>
internal sealed class FileReviewController : ReviewSurfaceCore, IDisposable
{
    private readonly FileDocumentViewModel model;
    private ReviewServices? services;
    private ReviewOwner? owner;
    private TextDocument? bound;
    private int edits;

    public FileReviewController(FileDocumentViewModel model)
    {
        this.model = model;
        model.PropertyChanged += OnModelChanged;
    }

    public override TextDocument? Document => model.EditorMirror?.Document;

    public ReviewOwner? Owner => owner;

    public override bool CanCompose =>
        !disposed && services is not null && owner is not null && Document is not null
        && !model.IsEditorFaulted && RelativePath() is not null;

    public override LocText Status
    {
        get
        {
            if (owner is null || services is null || (model.Path.Length > 0 && RelativePath() is null))
            {
                return ReviewStrings.ReviewEditorNoOwnerText();
            }

            return model.IsEditorFaulted ? ReviewStrings.ReviewEditorFaultedText() : message;
        }
    }

    protected override ReviewServices? Services => services;

    protected override string FailureNotificationKey => "review-file";

    public void Configure(ReviewServices? newServices, ReviewOwner? newOwner)
    {
        // The store is the surface's one subscription: it is the same instance for every owner, and a surface that is gone
        // unsubscribes in Dispose either way.
        if (!ReferenceEquals(services?.Store, newServices?.Store))
        {
            if (services is { } previous)
            {
                previous.Store.Changed -= OnStoreChanged;
            }

            if (newServices is { } next)
            {
                next.Store.Changed += OnStoreChanged;
            }
        }

        services = newServices;
        owner = newOwner;
        _ = Fire(ReloadAsync);
    }

    /// <summary>
    /// Whether the controller already works for exactly these services and this owner. The shell re-resolves a preview's
    /// owner on every tab switch (forge-app "Agent 会话的界面与接线"), so it needs a way to leave an unchanged one alone.
    /// </summary>
    internal bool IsConfiguredFor(ReviewServices? newServices, ReviewOwner? newOwner) =>
        ReferenceEquals(services, newServices) && owner == newOwner;

    public override bool CanCommentOn(int startLine, int endLine) => true;

    public override ReviewDraft? BeginDraft(int startLine, int endLine)
    {
        if (!CanCompose || Document is not { LineCount: > 0 } doc)
        {
            return null;
        }

        startLine = Math.Clamp(startLine, 1, doc.LineCount);
        return ReviewDraft.Create(doc, startLine, Math.Clamp(endLine, startLine, doc.LineCount));
    }

    public override void Discard(ReviewDraft draft)
    {
        if (!IsBusy)
        {
            draft.Release();
        }
    }

    public override bool IsLost(ReviewDraft draft) => Document is not { } doc || draft.IsLostCached(doc, edits);

    public override Task<bool> SendAsync(ReviewDraft draft, string body) => SendCoreAsync([draft], draft, body, single: true);

    public override Task<bool> SendFileAsync()
    {
        var targets = drafts.Where(static draft => !draft.IsSent).ToArray();
        if (targets.Length == 0 && !drafts.Any(static draft => draft.IsSent))
        {
            SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
            return Task.FromResult(false);
        }

        return SendCoreAsync(targets, null, null, single: false);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        generation++;
        if (services is { } svc)
        {
            svc.Store.Changed -= OnStoreChanged;
        }

        model.PropertyChanged -= OnModelChanged;
        Unbind();
        ReleaseAll();
    }

    /// <summary>
    /// A review write in this preview's workspace and session - the panel resolving a comment, the agent answering one, the
    /// reviewer's findings landing, another overlay saving a draft of the same file - may have changed the comments this file
    /// shows. The event is raised on the thread that committed the write, so the check and the read are queued onto the UI
    /// thread the drafts are bound to.
    /// </summary>
    private void OnStoreChanged(object? sender, ReviewChangedEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && owner is { } scope && scope.Covers(e.WorkspacePath, e.SessionId) && services is { } svc
                && RelativePath() is { } path)
            {
                _ = ReloadIfDraftsChangedAsync(
                    async token => WorktreeOnly(await svc.Store.QueryAsync(CommentsOf(scope, path), token).ConfigureAwait(false)),
                    CancellationToken.None);
            }
        });
    }

    /// <summary>
    /// Only the new side's comments: a base-side one counts the base commit's lines, so its numbers point at other code here and
    /// it belongs to the old editor of the diff, not to this file.
    /// </summary>
    private static IReadOnlyList<ReviewComment> WorktreeOnly(IReadOnlyList<ReviewComment> comments)
    {
        var mine = new List<ReviewComment>(comments.Count);
        foreach (var comment in comments)
        {
            if (comment.Side == ReviewCommentSide.Worktree)
            {
                mine.Add(comment);
            }
        }

        return mine;
    }

    /// <summary>
    /// Every comment of one file in the owner's session, draft or not: the drafts stay editable here and the rest is shown
    /// read-only. No status filter - the overlay draws the sent and resolved ones too - and archived comments stay out (the
    /// default), which is what the review panel does. The limit is raised to the store's own cap, because a file's whole
    /// comment history is what the markers are drawn from, not one page of it.
    /// </summary>
    private static ReviewQuery CommentsOf(ReviewOwner scope, string path) => new()
    {
        WorkspacePath = scope.WorkspacePath,
        SessionId = scope.SessionId,
        FilePath = path,
        IncludeArchived = false,
        Limit = int.MaxValue,
    };

    private Task<bool> SendCoreAsync(IReadOnlyList<ReviewDraft> targets, ReviewDraft? edited, string? body, bool single) =>
        RunAsync(async (g, doc) =>
        {
            if (services is not { } svc || owner is not { } scope || RelativePath() is not { } path)
            {
                return false;
            }

            if (!single && !await RetryUnmarkedAsync(svc).ConfigureAwait(true))
            {
                return false;
            }

            if (Stale(g, doc))
            {
                return FailChanged();
            }

            var version = model.ReviewVersion;
            if (targets.Any(target => IsBlocked(svc.Store, target)))
            {
                SetMessage(ReviewStrings.ReviewEditorSentNotMarkedText(LocText.Literal(string.Empty)));
                return false;
            }

            if (targets.Count == 0)
            {
                SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
                return false;
            }

            if (targets.Any(target => target.IsLost(doc)))
            {
                SetMessage(ReviewStrings.ReviewEditorLostText());
                return false;
            }

            if (!single && drafts.Any(draft => !draft.IsSent && draft.IsLost(doc)))
            {
                SetMessage(ReviewStrings.ReviewEditorLostInFileText());
                return false;
            }

            foreach (var target in targets)
            {
                if (!await PersistAsync(g, doc, target, ReferenceEquals(target, edited) ? body : null).ConfigureAwait(true))
                {
                    return false;
                }
            }

            if (!await model.ReviewSaveAsync().ConfigureAwait(true))
            {
                SetMessage(ReviewStrings.ReviewEditorSaveFailedText(LocText.Literal(model.SaveError ?? string.Empty)));
                return false;
            }

            if (!Unchanged(g, doc, version, targets))
            {
                return FailChanged();
            }

            var quotes = targets.ToDictionary(static draft => draft.Id);
            string? Quote(ReviewComment comment) => quotes.TryGetValue(comment.Id, out var draft) ? draft.Quote : null;
            var ids = targets.Select(static draft => draft.Id).ToArray();
            var dispatcher = new ReviewDispatcher(svc.Store);
            // Built from exactly this preview's drafts: the file may also carry comments on the old side of the diff, and those
            // belong to that editor's message, not to this one's.
            var dispatch = single
                ? await dispatcher.BuildSingleAsync(targets[0].Id, null, 2, Quote, CancellationToken.None).ConfigureAwait(true)
                : await dispatcher.BuildSelectedAsync(ids, null, 2, Quote, CancellationToken.None).ConfigureAwait(true);
            if (dispatch is null)
            {
                SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
                return false;
            }

            var sameSet = dispatch.CommentIds.Count == targets.Count && dispatch.CommentIds.All(quotes.ContainsKey);
            if (!sameSet || !Unchanged(g, doc, version, targets))
            {
                if (!sameSet)
                {
                    _ = Fire(ReloadAsync);
                }

                return FailChanged();
            }

            var withdrawn = false;
            var marked = false;
            void OnWithdrawn()
            {
                withdrawn = true;
                if (marked)
                {
                    _ = Fire(() => RestoreAsync(svc, ids));
                }
            }
            if (!await svc.DeliverAsync(scope.SessionId, dispatch.CommentIds, dispatch.Text, OnWithdrawn, CancellationToken.None).ConfigureAwait(true))
            {
                SetMessage(ReviewStrings.ReviewEditorSessionGoneText());
                return false;
            }

            await MarkAsync(svc, ids).ConfigureAwait(true);
            marked = true;
            if (withdrawn)
            {
                await RestoreAsync(svc, ids).ConfigureAwait(true);
                return true;
            }
            var unmarked = UnmarkedOf(svc.Store);
            foreach (var target in targets)
            {
                target.IsSent = true;
                if (!unmarked.Contains(target.Id))
                {
                    target.Release();
                    drafts.Remove(target);
                }
            }

            if (!targets.Any(target => unmarked.Contains(target.Id)))
            {
                SetMessage(ReviewStrings.ReviewEditorSentText());
            }

            Raise();
            svc.Changed();
            return true;
        });

    protected override async Task<bool> PersistAsync(int g, TextDocument doc, ReviewDraft draft, string? body)
    {
        if (services is not { } svc || owner is not { } scope || RelativePath() is not { } path)
        {
            return false;
        }

        var text = (body ?? draft.Body).Trim();
        if (IsBlocked(svc.Store, draft))
        {
            SetMessage(ReviewStrings.ReviewEditorSentNotMarkedText(LocText.Literal(string.Empty)));
            return false;
        }

        if (text.Length == 0)
        {
            SetMessage(ReviewStrings.ReviewEditorBodyEmptyText());
            return false;
        }

        if (!draft.TryGetLines(out var start, out var end) || draft.IsLost(doc))
        {
            SetMessage(ReviewStrings.ReviewEditorLostText());
            return false;
        }

        var anchor = ReviewTextAnchors.Create(path, ReviewTextAnchors.RangeLines(doc, start, end), start);
        if (draft.Id == 0)
        {
            // The step this comment belongs to is read from the owner's own session before the row exists: the session's
            // checklist says which step is in progress, and a row keeps the step it was written for after the agent moves on.
            var stepId = svc.CurrentStepId is { } currentStepId
                ? await currentStepId(scope.SessionId, CancellationToken.None).ConfigureAwait(true)
                : null;
            var added = await svc.Store.AddAsync(new NewReviewComment
            {
                WorkspacePath = scope.WorkspacePath,
                SessionId = scope.SessionId,
                FilePath = path,
                NewLineStart = start,
                NewLineEnd = end,
                Body = text,
                Anchor = anchor,
                // The step the session is working on right now, so the comment counts against that step's completion gate
                // (forge-core reads the step's open reviewer findings). Read at creation time: the row keeps the step it was
                // written for even after the agent moves on. Null when nothing is in progress.
                StepId = stepId,
            }).ConfigureAwait(true);
            draft.Id = added.Id;
            if (Stale(g, doc) || draft.IsReleased)
            {
                return FailChanged();
            }

            drafts.Add(draft);
        }
        else
        {
            if (!string.Equals(text, draft.Body, StringComparison.Ordinal))
            {
                if (!await svc.Store.UpdateDraftBodyAsync(draft.Id, text).ConfigureAwait(true))
                {
                    throw new InvalidOperationException("The comment no longer exists as a draft.");
                }

                if (Stale(g, doc) || draft.IsReleased)
                {
                    return FailChanged();
                }
            }

            if (!await svc.Store.UpdateLocationAsync(draft.Id, start, end, anchor).ConfigureAwait(true))
            {
                throw new InvalidOperationException("The comment no longer exists as a draft.");
            }

            if (Stale(g, doc) || draft.IsReleased)
            {
                return FailChanged();
            }
        }

        draft.Body = text;
        draft.SetStored(start, end);
        return true;
    }

    protected override async Task LoadAsync(int current, TextDocument? doc)
    {
        if (disposed || doc is null || services is not { } svc || owner is not { } scope || RelativePath() is not { } path)
        {
            return;
        }

        await RetryUnmarkedAsync(svc).ConfigureAwait(true);
        var comments = await Task.Run(() => svc.Store.QueryAsync(CommentsOf(scope, path))).ConfigureAwait(true);
        if (comments.Count == 0 || current != generation)
        {
            return;
        }

        var snapshot = ReviewTextAnchors.Snapshot(doc);
        var seen = edits;
        var resolved = await Task.Run(() =>
        {
            var lines = ReviewTextAnchors.SplitLines(snapshot);
            return comments.Select(comment => ReviewTextAnchors.Resolve(comment, lines)).ToArray();
        }).ConfigureAwait(true);
        if (current != generation)
        {
            return;
        }

        if (edits != seen)
        {
            _ = Fire(ReloadAsync);
            return;
        }

        var unmarked = UnmarkedOf(svc.Store);
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            if (comment.Side != ReviewCommentSide.Worktree)
            {
                // A base-side comment counts the base commit's lines: it is the diff's old editor's marker, not this file's.
                continue;
            }

            var found = resolved[i];
            if (comment.Status != ReviewCommentStatus.Draft)
            {
                // Read-only: a lost anchor hands back the lines the comment was stored with, so it still marks the place it
                // was written about instead of disappearing from the file.
                stored.Add(new StoredReview(comment, found.Start, found.End));
                continue;
            }

            var draft = found.State == ReviewAnchorState.Lost
                ? ReviewDraft.Detached(comment)
                : ReviewDraft.Create(doc, found.Start, found.End, comment.Id, comment.Body);
            draft.IsSent = unmarked.Contains(comment.Id);
            drafts.Add(draft);
        }

        drafts.Sort(static (a, b) => a.StoredStart.CompareTo(b.StoredStart));
        stored.Sort(static (a, b) =>
            a.StartLine != b.StartLine ? a.StartLine.CompareTo(b.StartLine) : a.Comment.Id.CompareTo(b.Comment.Id));
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileDocumentViewModel.EditorDocument))
        {
            _ = Fire(ReloadAsync);
        }
        else if (e.PropertyName == nameof(FileDocumentViewModel.IsEditorFaulted))
        {
            Raise();
        }
    }

    private void OnDocumentChanged(object? sender, DocumentChangeEventArgs e) => edits++;

    protected override void OnReloadBegin(TextDocument? doc)
    {
        if (!ReferenceEquals(doc, bound))
        {
            Unbind();
            bound = doc;
            if (doc is not null)
            {
                doc.Changed += OnDocumentChanged;
            }
        }
    }

    protected override bool Stale(int g, TextDocument doc) =>
        disposed || g != generation || !ReferenceEquals(Document, doc) || model.IsEditorFaulted;

    private bool Unchanged(int g, TextDocument doc, int version, IReadOnlyList<ReviewDraft> targets) =>
        !Stale(g, doc) && !model.IsDirty && model.ReviewVersion == version && !targets.Any(target => target.IsLost(doc));

    private void Unbind()
    {
        if (bound is not null)
        {
            bound.Changed -= OnDocumentChanged;
            bound = null;
        }
    }

    private string? RelativePath()
    {
        if (owner is null || model.Path.Length == 0)
        {
            return null;
        }

        var relative = Path.GetRelativePath(owner.WorkspacePath, model.Path);
        if (relative == "." || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)
            || relative.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }

        return relative.Replace('\\', '/');
    }
}
