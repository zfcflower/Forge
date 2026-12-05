using Avalonia.Threading;
using AvaloniaEdit.Document;
using Forge.App.Changes;
using Forge.App.Localization;
using Forge.Workspace;

namespace Forge.App.Review;

/// <summary>
/// Review drafts over the multi-file diff document. A draft is displayed on document lines of the diff editor but lives in the
/// coordinates of its side's file (<see cref="DraftInfo"/>): the store, the anchor and the quote never see document lines.
/// Sending does not save any file; the messages are built per file like the single-file editor does.
/// <para>One instance draws one side of the diff. <see cref="ReviewCommentSide.Worktree"/> is the new side - the only document
/// of a stacked diff and the right one of a split diff; <see cref="ReviewCommentSide.Base"/> is the left editor of a split
/// diff, where the old side's lines are the ones a comment names. Each side reads, draws and sends only its own comments, so
/// the two overlays of a split diff never show each other's markers.</para>
/// </summary>
internal sealed class DiffReviewController : ReviewSurfaceCore, IDisposable
{
    private readonly Dictionary<ReviewDraft, DraftInfo> infos = [];
    private IReadOnlyList<IDiffFileItem> files = [];
    private DiffRowMap map = DiffRowMap.Empty;
    private TextDocument? document;
    private DiffReviewContext? context;
    private readonly ReviewCommentSide side;

    /// <param name="side">
    /// Which side of the diff this surface draws. <see cref="ReviewCommentSide.Base"/> is the old side: its comments are stored
    /// with <c>side=base</c> and the change set's base commit, counted in the base commit's line numbers.
    /// </param>
    public DiffReviewController(ReviewCommentSide side = ReviewCommentSide.Worktree) => this.side = side;

    /// <summary>The store this surface listens to, or null while it listens to none.</summary>
    private ReviewStore? subscribedStore;

    /// <summary>
    /// Whether the view is on screen. Avalonia never disposes a control, so a diff that leaves the tree would otherwise be kept
    /// alive for the process by the store's event list - the view's side calls <see cref="FollowStore"/> on both edges.
    /// </summary>
    private bool followStore;

    public override TextDocument? Document => document;

    /// <summary>Which side of the diff this surface draws.</summary>
    public ReviewCommentSide Side => side;

    /// <summary>
    /// A comment on the old side is stored with the base commit it was written against, so without one this surface cannot
    /// compose at all: there is nothing to pin the comment to. The overlay's status line says so instead of an empty icon.
    /// </summary>
    public override bool CanCompose =>
        !disposed && context is not null && document is not null && files.Count > 0
        && (side == ReviewCommentSide.Worktree || context.BaseCommit is not null);

    /// <summary>
    /// Without an owner the diff stays silent: headers and block bars work without comments, and a status line at the top edge
    /// would sit on the first file header's buttons. (The single-file editor keeps its own "no owner" message.)
    /// </summary>
    public override LocText Status =>
        side == ReviewCommentSide.Base && context is { BaseCommit: null }
            ? ReviewStrings.ReviewEditorNoBaseText()
            : context is null ? default : message;

    protected override ReviewServices? Services => context?.Services;

    protected override string FailureNotificationKey => "review-diff";

    /// <summary>Sets (or clears) the review services; reloads the drafts.</summary>
    public void Configure(DiffReviewContext? value)
    {
        context = value;
        Subscribe(followStore ? value?.Services.Store : null);
        _ = Fire(ReloadAsync);
    }

    /// <summary>
    /// Starts or stops following the review store, called by the view when it attaches to and detaches from the visual tree. A
    /// diff that is not on screen has nothing to refresh, and the subscription would keep it alive: the store outlives every
    /// view of it.
    /// </summary>
    internal void FollowStore(bool follow)
    {
        if (followStore == follow)
        {
            return;
        }

        followStore = follow;
        Subscribe(follow ? context?.Services.Store : null);
    }

    /// <summary>The one place the store subscription is moved; null unsubscribes without subscribing anything else.</summary>
    private void Subscribe(ReviewStore? store)
    {
        if (ReferenceEquals(subscribedStore, store))
        {
            return;
        }

        if (subscribedStore is { } previous)
        {
            previous.Changed -= OnStoreChanged;
        }

        if (store is not null)
        {
            store.Changed += OnStoreChanged;
        }

        subscribedStore = store;
    }

    /// <summary>
    /// A review write in this diff's workspace and session - the panel resolving a comment, the agent answering one, the
    /// reviewer's findings landing, the single-file editor saving a draft of one of these files - may have changed the
    /// comments this diff shows. The event is raised on the thread that committed the write, so the check and the read are
    /// queued onto the UI thread the drafts are bound to.
    /// </summary>
    private void OnStoreChanged(object? sender, ReviewChangedEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || context is not { } scope || !scope.Owner.Covers(e.WorkspacePath, e.SessionId))
            {
                return;
            }

            // Only the comments of the files on screen are loaded by this surface, so only those can count as "ours changed".
            var shown = files;
            var services = scope.Services;
            var owner = scope.Owner;
            _ = ReloadIfDraftsChangedAsync(
                async token => ShownOf(
                    shown,
                    side,
                    await services.Store.QueryAsync(CommentsOf(owner), token).ConfigureAwait(false)),
                CancellationToken.None);
        });
    }

    /// <summary>
    /// Every comment of the owner's session, draft or not: the drafts stay editable here and the rest is shown read-only. No
    /// status filter - the overlay draws the sent and resolved ones too - and archived comments stay out (the default), which
    /// is what the review panel does. The limit is raised to the store's own cap: the markers are drawn from the session's
    /// whole comment history, not from one page of it.
    /// </summary>
    private static ReviewQuery CommentsOf(ReviewOwner owner) => new()
    {
        WorkspacePath = owner.WorkspacePath,
        SessionId = owner.SessionId,
        IncludeArchived = false,
        Limit = int.MaxValue,
    };

    /// <summary>
    /// The comments this surface shows: the files of the diff and this surface's side. A comment of a file outside the loaded set,
    /// or of the other side of a split diff, is another surface's business - reloading for it would release this one's drafts and
    /// close the composer somebody is typing in.
    /// </summary>
    private static IReadOnlyList<ReviewComment> ShownOf(IReadOnlyList<IDiffFileItem> shown, ReviewCommentSide side, IReadOnlyList<ReviewComment> stored)
    {
        var mine = new List<ReviewComment>(stored.Count);
        foreach (var comment in stored)
        {
            if (comment.Side == side && IndexOf(shown, comment.FilePath) >= 0)
            {
                mine.Add(comment);
            }
        }

        return mine;
    }

    /// <summary>The diff document was rebuilt: re-resolve every stored draft of the shown files against it.</summary>
    public void Rebind(TextDocument? newDocument, DiffRowMap newMap, IReadOnlyList<IDiffFileItem> newFiles)
    {
        document = newDocument;
        map = newMap;
        files = newFiles;
        _ = Fire(ReloadAsync);
    }

    public override bool CanCommentOn(int startLine, int endLine) =>
        CanCompose && TryMapRange(startLine, endLine, out _);

    public override ReviewDraft? BeginDraft(int startLine, int endLine)
    {
        if (!CanCompose || document is not { LineCount: > 0 } doc)
        {
            return null;
        }

        startLine = Math.Clamp(startLine, 1, doc.LineCount);
        endLine = Math.Clamp(endLine, startLine, doc.LineCount);
        if (!TryMapRange(startLine, endLine, out var range))
        {
            return null;
        }

        var draft = ReviewDraft.Create(doc, startLine, endLine);
        infos[draft] = new DraftInfo(range.File, range.NewStart, range.NewEnd, QuoteOf(range.File, range.NewStart, range.NewEnd));
        return draft;
    }

    public override void Discard(ReviewDraft draft)
    {
        if (!IsBusy)
        {
            draft.Release();
            infos.Remove(draft);
        }
    }

    public override bool IsLost(ReviewDraft draft) => document is not { } doc || draft.IsLostCached(doc, generation);

    public override Task<bool> SendAsync(ReviewDraft draft, string body) =>
        SendBatchAsync([draft], draft, body, single: true, PathOf(draft));

    /// <summary>Sends every unsent draft of the shown files, one message per file.</summary>
    public override async Task<bool> SendFileAsync()
    {
        var targets = drafts.Where(static draft => !draft.IsSent).ToArray();
        if (targets.Length == 0)
        {
            if (!drafts.Any(static draft => draft.IsSent))
            {
                SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
                return false;
            }

            await RunAsync(async (_, _) =>
            {
                if (context?.Services is { } svc)
                {
                    await RetryUnmarkedAsync(svc).ConfigureAwait(true);
                }

                return true;
            }).ConfigureAwait(true);
            SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
            return false;
        }

        foreach (var group in targets.GroupBy(PathOf))
        {
            if (!await SendBatchAsync([.. group], null, null, single: false, group.Key).ConfigureAwait(true))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        generation++;
        Subscribe(null);
        ReleaseAll();
    }

    private string PathOf(ReviewDraft draft) =>
        infos.TryGetValue(draft, out var info) && (uint)info.File < (uint)files.Count ? files[info.File].Path : string.Empty;

    /// <summary>
    /// Document lines to the line range of this surface's side. The new side is <see cref="DiffRowMap.TryMapRange"/> (context and
    /// added rows); the old side is the same rule over the removed and context rows, whose old-side numbers are what a base
    /// comment names.
    /// </summary>
    private bool TryMapRange(int startLine, int endLine, out DiffRange range)
    {
        if (side == ReviewCommentSide.Worktree)
        {
            return map.TryMapRange(startLine, endLine, out range);
        }

        range = default;
        if (startLine < 1 || endLine < startLine || endLine > map.Count)
        {
            return false;
        }

        var file = map.ForLine(startLine).File;
        var hunk = -2;
        int min = int.MaxValue, max = 0;
        for (var line = startLine; line <= endLine; line++)
        {
            var row = map.ForLine(line);
            if (row.File != file)
            {
                return false;
            }

            if (row.Kind is not (DiffRowKind.Context or DiffRowKind.Removed) || row.OldLine <= 0)
            {
                continue;
            }

            if (hunk == -2)
            {
                hunk = row.Hunk;
            }
            else if (hunk != row.Hunk)
            {
                // One comment never spans two hunks: the lines between them are not the same change.
                return false;
            }

            min = Math.Min(min, row.OldLine);
            max = Math.Max(max, row.OldLine);
        }

        if (max == 0)
        {
            return false;
        }

        range = new DiffRange(file, hunk, min, max);
        return true;
    }

    /// <summary>The document line showing line <paramref name="line"/> of this surface's side of <paramref name="file"/>, if the row is on screen in the built document.</summary>
    private bool TryFindLine(DiffRowMap rows, int file, int line, out int docLine)
    {
        if (side == ReviewCommentSide.Worktree)
        {
            return rows.TryFindNewLine(file, line, out docLine);
        }

        docLine = 0;
        var first = rows.HeaderLine(file);
        var last = rows.FileLastLine(file);
        for (var doc = first; doc >= 1 && doc <= last; doc++)
        {
            var row = rows.ForLine(doc);
            if (row.OldLine == line && row.Kind is DiffRowKind.Context or DiffRowKind.Removed)
            {
                docLine = doc;
                return true;
            }
        }

        return false;
    }

    /// <summary>Text of the lines <paramref name="start"/>..<paramref name="end"/> of this surface's side of a file, from the real diff.</summary>
    private string QuoteOf(int file, int start, int end)
    {
        if ((uint)file >= (uint)files.Count)
        {
            return string.Empty;
        }

        return QuoteOf(files, file, start, end, side);
    }

    /// <summary>
    /// One side's text of a line range: the new side's lines (everything but a removed row), or the old side's (everything but
    /// an added one, whose old-side number is 0).
    /// </summary>
    private static string QuoteOf(IReadOnlyList<IDiffFileItem> shown, int file, int start, int end, ReviewCommentSide side)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var hunk in shown[file].Diff.Hunks)
        {
            foreach (var line in hunk.Lines)
            {
                var number = side == ReviewCommentSide.Base ? line.OldLineNumber : line.NewLineNumber;
                var present = side == ReviewCommentSide.Base ? line.Kind != DiffLineKind.Added : line.Kind != DiffLineKind.Removed;
                if (present && number >= start && number <= end)
                {
                    if (builder.Length > 0)
                    {
                        builder.Append('\n');
                    }

                    builder.Append(line.Text);
                }
            }
        }

        return builder.ToString();
    }

    private Task<bool> SendBatchAsync(IReadOnlyList<ReviewDraft> targets, ReviewDraft? edited, string? body, bool single, string path) =>
        RunAsync(async (g, doc) =>
        {
            if (context?.Services is not { } svc || context.Owner is not { } scope || path.Length == 0)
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

            if (targets.Any(IsLost))
            {
                SetMessage(ReviewStrings.ReviewEditorLostText());
                return false;
            }

            if (!single && drafts.Any(draft => !draft.IsSent && IsLost(draft) && string.Equals(PathOf(draft), path, StringComparison.Ordinal)))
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

            if (Stale(g, doc))
            {
                return FailChanged();
            }

            var quotes = targets.ToDictionary(static draft => draft.Id, draft => infos.TryGetValue(draft, out var info) ? info.Quote : null);
            string? Quote(ReviewComment comment) => quotes.TryGetValue(comment.Id, out var quote) ? quote : null;
            var ids = targets.Select(static draft => draft.Id).ToArray();
            var dispatcher = new ReviewDispatcher(svc.Store);
            // Built from exactly the drafts of this surface: one file's drafts are split over the two editors of a split diff
            // (new side and old side), so the file's whole draft set is not this editor's to send.
            var dispatch = single
                ? await dispatcher.BuildSingleAsync(targets[0].Id, null, 2, Quote, CancellationToken.None).ConfigureAwait(true)
                : await dispatcher.BuildSelectedAsync(ids, null, 2, Quote, CancellationToken.None).ConfigureAwait(true);
            if (dispatch is null)
            {
                SetMessage(ReviewStrings.ReviewEditorNoDraftsText());
                return false;
            }

            var sameSet = dispatch.CommentIds.Count == targets.Count && dispatch.CommentIds.All(quotes.ContainsKey);
            if (!sameSet || Stale(g, doc))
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

            if (!svc.Send(scope.SessionId, dispatch.Text, OnWithdrawn))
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
                    RemoveDraft(target);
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
        if (context?.Services is not { } svc || context.Owner is not { } scope || !infos.TryGetValue(draft, out var info)
            || (uint)info.File >= (uint)files.Count)
        {
            return false;
        }

        var item = files[info.File];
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

        if (IsLost(draft))
        {
            SetMessage(ReviewStrings.ReviewEditorLostText());
            return false;
        }

        DiffAnchor? anchor;
        if (side == ReviewCommentSide.Base)
        {
            // v1 deliberately does not re-anchor the old side: the base commit's content is fixed, so the stored lines only go
            // stale if the base commit itself is gone, and a text anchor there would only add a second way to be wrong. A base
            // comment is therefore stored with no anchor and keeps the old-side lines it was written on.
            anchor = null;
        }
        else
        {
            try
            {
                anchor = DiffAnchor.Create(item.Diff, info.NewStart, info.NewEnd - info.NewStart + 1);
            }
            catch (ArgumentOutOfRangeException)
            {
                SetMessage(ReviewStrings.ReviewEditorLostText());
                return false;
            }
        }

        var start = info.NewStart;
        var end = info.NewEnd;
        if (draft.Id == 0)
        {
            // The step this comment belongs to is read from the owner's own session before the row exists (see
            // ReviewServices.CurrentStepId): the session's checklist says which step is in progress.
            var stepId = svc.CurrentStepId is { } currentStepId
                ? await currentStepId(scope.SessionId, CancellationToken.None).ConfigureAwait(true)
                : null;
            var added = await svc.Store.AddAsync(new NewReviewComment
            {
                WorkspacePath = scope.WorkspacePath,
                SessionId = scope.SessionId,
                FilePath = item.Path,
                NewLineStart = start,
                NewLineEnd = end,
                Body = text,
                BaseCommit = context.BaseCommit,
                Anchor = anchor,
                Side = side,
                // The step the session is working on right now, so the comment counts against that step's completion gate
                // (forge-core reads the step's open blocking findings). Read at creation time: the row keeps the step it was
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
        return true;
    }

    protected override async Task LoadAsync(int current, TextDocument? doc)
    {
        var shown = files;
        var rows = map;
        if (disposed || doc is null || context?.Services is not { } svc || context.Owner is not { } scope)
        {
            return;
        }

        await RetryUnmarkedAsync(svc).ConfigureAwait(true);
        var comments = await Task.Run(() => svc.Store.QueryAsync(CommentsOf(scope))).ConfigureAwait(true);
        if (comments.Count == 0 || current != generation)
        {
            return;
        }

        var unmarked = UnmarkedOf(svc.Store);
        var resolvers = new DiffAnchorResolver?[shown.Count];
        foreach (var comment in comments)
        {
            // The other side's comments belong to the other editor of a split diff; only this side's are drawn here.
            if (comment.Side != side)
            {
                continue;
            }

            var file = IndexOf(shown, comment.FilePath);
            if (file < 0 || !rows.Contains(rows.HeaderLine(file)))
            {
                continue;
            }

            int start;
            int end;
            int first;
            int last;
            bool detached;
            if (side == ReviewCommentSide.Base)
            {
                // v1 never re-anchors the old side (see PersistAsync): the comment keeps the base commit's lines it was written
                // on, and they are looked up in this document's old-side rows. A line that is not on screen - a collapsed file,
                // a folded stretch, a base commit that moved on - hangs its marker on the file's header rather than nowhere.
                start = comment.NewLineStart;
                end = comment.NewLineEnd;
                detached = !TryFindLine(rows, file, start, out first);
                if (detached)
                {
                    first = rows.HeaderLine(file);
                    last = first;
                }
                else if (!TryFindLine(rows, file, end, out last) || last < first)
                {
                    last = first;
                }
            }
            else
            {
                var resolver = resolvers[file] ??= new DiffAnchorResolver(shown[file].Diff);
                var match = comment.Anchor is { } anchor ? resolver.Resolve(anchor) : null;
                detached = match is null || match.State == DiffAnchorState.Stale || match.NewCount < 1;
                if (detached)
                {
                    // The code is gone or unrecognisable, or the comment carries no anchor: it hangs on the file's header, where
                    // a collapsed file's comments go as well, so it stays visible as history instead of leaving the diff.
                    first = rows.HeaderLine(file);
                    last = first;
                    start = comment.NewLineStart;
                    end = comment.NewLineEnd;
                }
                else
                {
                    start = match!.NewStart;
                    end = match.NewStart + match.NewCount - 1;
                    (first, last) = DisplayLines(rows, shown, file, start, end);
                }
            }

            if (comment.Status != ReviewCommentStatus.Draft)
            {
                stored.Add(new StoredReview(comment, first, last));
                continue;
            }

            var draft = detached
                ? ReviewDraft.Detached(comment with { NewLineStart = first, NewLineEnd = last })
                : ReviewDraft.Create(doc, first, last, comment.Id, comment.Body);
            draft.IsSent = unmarked.Contains(comment.Id);
            drafts.Add(draft);
            infos[draft] = new DraftInfo(file, start, end, detached ? string.Empty : QuoteOf(shown, file, start, end, side));
        }

        drafts.Sort(static (a, b) => a.StoredStart.CompareTo(b.StoredStart));
        stored.Sort(static (a, b) =>
            a.StartLine != b.StartLine ? a.StartLine.CompareTo(b.StartLine) : a.Comment.Id.CompareTo(b.Comment.Id));
    }

    /// <summary>
    /// Document lines a new-side draft over lines start..end is displayed on: the lines themselves when visible, else the fold
    /// bar that hides them, else the file's header (collapsed file).
    /// </summary>
    private static (int First, int Last) DisplayLines(DiffRowMap rows, IReadOnlyList<IDiffFileItem> shown, int file, int start, int end)
    {
        if (rows.TryFindNewLine(file, start, out var first))
        {
            if (!rows.TryFindNewLine(file, end, out var last) || last < first)
            {
                last = first;
            }

            return (first, last);
        }

        var from = rows.HeaderLine(file);
        var to = rows.FileLastLine(file);
        for (var line = from; line <= to; line++)
        {
            var row = rows.ForLine(line);
            if (row.Kind == DiffRowKind.Fold && row.Key >= 0 && start >= row.Key && start < row.Key + row.Count)
            {
                return (line, line);
            }
        }

        return (from, from);
    }

    private static int IndexOf(IReadOnlyList<IDiffFileItem> shown, string path)
    {
        for (var i = 0; i < shown.Count; i++)
        {
            if (string.Equals(shown[i].Path, path, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    protected override bool Stale(int g, TextDocument doc) => disposed || g != generation || !ReferenceEquals(document, doc);

    protected override void RemoveDraft(ReviewDraft draft)
    {
        infos.Remove(draft);
        base.RemoveDraft(draft);
    }

    protected override void ReleaseAll()
    {
        base.ReleaseAll();
        infos.Clear();
    }

    /// <summary>A draft in new-file coordinates: file index, new-side range and the new-side text it quotes.</summary>
    private sealed record DraftInfo(int File, int NewStart, int NewEnd, string Quote);
}
