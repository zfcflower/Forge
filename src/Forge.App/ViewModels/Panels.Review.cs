using Forge.Core.Agents;
using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Review;
using Forge.App.Services;
using Forge.Core.Tools;
using Forge.Editor.Highlighting;
using Forge.Editor.TextMate;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

// ---------------------------------------------------------------- review

/// <summary>
/// Where a review row, a file head or a guide step opens: a workspace-relative file, the line range the comment is about (0
/// when the target is only the file), the side of the diff (a base-side comment opens the changes diff at its old-side line), a
/// region comment (no lines: the rich preview owns the position) and the comment to focus when the destination shows it. The
/// panel hands this to the shell and never knows which editor or tab opens it.
/// </summary>
internal sealed record ReviewOpenTarget(
    string Path,
    int StartLine,
    int EndLine,
    ReviewCommentSide Side,
    bool IsRegion,
    long? CommentId);

/// <summary>
/// One review comment row. The position and the status are formatted when they are read, so the row follows the language
/// without subscribing to <see cref="Loc.LanguageChanged"/> itself; the body and the agent's answer are text somebody wrote
/// and are never translated.
/// <para>What the row offers is decided by the store's own facts - who wrote the comment and what state it waits in - and
/// every action writes through the panel's store and stops there: the change event the write raises is what refreshes the
/// panel. A draft offers the three things only its own message can do (send it, open the code it is about, delete it) and
/// none of the answers a sent comment waits for. The two plain actions (resolve, dismiss) are offered only while a sent
/// comment waits for nothing in particular; a disputed or awaiting one offers the decision it waits for instead. The row
/// draws its body first, then the meta line (author and weight), its position and its state, so the comment itself is what
/// the reader scans.</para>
/// </summary>
internal sealed class ReviewEntryViewModel : ObservableObject
{
    private readonly ReviewPanelViewModel panel;
    private readonly ReviewComment comment;
    private readonly int lineStart;
    private readonly int lineEnd;
    private bool isSelected;
    private int ordinal;
    private RelayCommand? openCommand;
    private AsyncRelayCommand? sendCommand;
    private AsyncRelayCommand? deleteCommand;
    private AsyncRelayCommand? resolveCommand;
    private AsyncRelayCommand? dismissCommand;
    private AsyncRelayCommand? acceptPushBackCommand;
    private AsyncRelayCommand? upholdCommand;
    private AsyncRelayCommand? answerCommand;

    public ReviewEntryViewModel(ReviewPanelViewModel panel, ReviewComment comment, bool isSelected)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(comment);
        this.panel = panel;
        this.comment = comment;
        this.isSelected = isSelected;
        lineStart = comment.NewLineStart;
        lineEnd = comment.NewLineEnd;
    }

    /// <summary>The review comment id in <c>review_comments</c> (the same id the agent answers with <c>review_comment_resolve</c>).</summary>
    public long Id => comment.Id;

    /// <summary>When the comment was written, which is what orders the file cards it sits in.</summary>
    internal DateTimeOffset CreatedAt => comment.CreatedAt;

    /// <summary>The file as stored; empty for a review-level comment, which is about no file.</summary>
    public string Path => comment.FilePath;

    /// <summary>The reviewer finding is stale: its anchor changed and a newer step commit superseded its reviewed sha.</summary>
    public bool IsStale => comment.Stale;

    /// <summary>The comment is about the review, not a line: it is stored with no file, no lines and no anchor.</summary>
    public bool IsReviewLevel => comment.IsReviewLevel;

    /// <summary>The comment points at a region of a rich file rather than at lines, so its position is geometry and its anchor a hash.</summary>
    public bool IsRegion => comment.IsRegion;

    /// <summary>The comment is about the base side of the diff, so its line numbers count the base commit's lines.</summary>
    public bool IsBaseSide => comment.Side == ReviewCommentSide.Base;

    /// <summary>
    /// Where the comment sits: "L12" or "L12–14" on the new side, "旧侧 · L88" on the old one, the region it was drawn on for a
    /// comment about a part of a rich file ("区域 · 图片区域 12%-40%…"), and the word for the review itself on a review-level
    /// comment - its stored lines are 0, which is not a position and would read as one. A region whose file's bytes changed since
    /// says so: its hash is the only anchor there is, so "outdated" is the one honest thing to add.
    /// </summary>
    public string Line
    {
        get
        {
            if (IsReviewLevel)
            {
                return InspectorStrings.ReviewPanelReviewLevel;
            }

            if (comment.Region is { } region)
            {
                var where = InspectorStrings.ReviewPanelMeta(InspectorStrings.ReviewPanelRegion, region.Describe());
                return region.IsOutdatedAgainst(currentHash)
                    ? InspectorStrings.ReviewPanelMeta(where, PreviewStrings.RegionOutdatedLabel)
                    : where;
            }

            return IsBaseSide
                ? InspectorStrings.ReviewPanelMeta(InspectorStrings.ReviewPanelBaseSide, InspectorStrings.ReviewLine(lineStart, lineEnd))
                : InspectorStrings.ReviewLine(lineStart, lineEnd);
        }
    }

    /// <summary>
    /// The hash of the file's current bytes, for a region comment: the panel is given the same answer the preview computes, so
    /// "outdated" means the same thing in both places. Null for every other comment, which have lines to be re-anchored instead.
    /// </summary>
    internal string? CurrentHash
    {
        get => currentHash;
        set
        {
            if (string.Equals(currentHash, value, StringComparison.Ordinal))
            {
                return;
            }

            currentHash = value;
            OnPropertyChanged(nameof(Line));
        }
    }

    private string? currentHash;

    /// <summary>
    /// A review-level comment has no position of its own (its file slot already says "评审整体"), and a base-side one says which
    /// side its numbers belong to. Drawing the word twice would spend the position column on a repeat.
    /// </summary>
    public bool HasLine => !IsReviewLevel;

    public string Body => comment.Body;

    /// <summary>"草稿" / "未解决" / "待裁决" / "待回答" / "已解决" / "已驳回": the one state word the row carries.</summary>
    public string Status => InspectorStrings.ReviewPanelRowStatus(comment.Status == ReviewCommentStatus.Draft, comment.IsResolved, comment.State);

    /// <summary>"我 · 严重" / "Me · Major": who wrote the comment and how heavy it is; a note adds no weight word.</summary>
    public string Meta => InspectorStrings.ReviewPanelRowMeta(Author, Severity);

    /// <summary>The agent's answer (apply, push back or a clarifying question); empty until it has answered.</summary>
    public string Reply => InspectorStrings.ReviewReplyLine(comment.ReplyVerdict, comment.ReplyText);

    public bool HasReply => !string.IsNullOrWhiteSpace(comment.ReplyVerdict);

    /// <summary>The user, or the reviewer that reported the finding (the panel writes <c>author</c> and nothing else).</summary>
    public ReviewAuthor Author => comment.Author;

    public ReviewSeverity Severity => comment.Severity;

    /// <summary>Nothing, a dispute waiting for the user's decision, a question waiting for an answer, or the user's own dismissal.</summary>
    public ReviewCommentState State => comment.State;

    /// <summary>Still to be dealt with: not resolved and not dismissed (the store's one definition).</summary>
    public bool IsOpen => comment.IsOpen;

    /// <summary>Never given to the agent: the panel's first subsection, and the only rows it sends.</summary>
    public bool IsDraft => comment.Status == ReviewCommentStatus.Draft;

    /// <summary>Done with: resolved by somebody or dismissed by the user. The archive batch is the only action left on it.</summary>
    public bool IsClosed => !IsDraft && !comment.IsOpen;

    /// <summary>Whether the row carries a tick at all: a draft (to send or delete) or a closed comment (to archive).</summary>
    public bool IsSelectable => IsDraft || IsClosed;

    /// <summary>A review-level comment is about no file, so there is nothing to open for it.</summary>
    public bool CanOpen => comment.FilePath.Length > 0;

    /// <summary>"1.", "2.": where a draft sits in its file's draft subsection; empty for every other row.</summary>
    public string OrdinalText => IsDraft && ordinal > 0 ? ordinal.ToString(CultureInfo.InvariantCulture) + "." : string.Empty;

    public bool HasOrdinal => OrdinalText.Length > 0;

    /// <summary>
    /// Sent and waiting for no decision of the user's: the two plain actions apply to this one. A draft is not here because
    /// it was never given to the agent - its only actions live in the row's own menu (send, edit, delete).
    /// </summary>
    private bool IsPlain =>
        comment.IsOpen && comment.Status == ReviewCommentStatus.Sent && comment.State == ReviewCommentState.None;

    public bool CanResolve => IsPlain;

    public bool CanDismiss => IsPlain;

    /// <summary>The agent pushed back and the user has to say whether the push back stands.</summary>
    public bool CanAdjudicate => comment.IsOpen && comment.State == ReviewCommentState.Disputed;

    /// <summary>The agent asked a question; answering it puts the comment back in the open queue.</summary>
    public bool CanAnswer => comment.IsOpen && comment.State == ReviewCommentState.Awaiting;

    /// <summary>Whether the row offers any of the decisions a sent comment can take, so a closed row draws no empty ellipsis.</summary>
    public bool HasActions => CanResolve || CanDismiss || CanAdjudicate || CanAnswer;

    /// <summary>Whether the row draws the ellipsis at all: a draft's three message actions or a sent comment's decision.</summary>
    public bool HasAnyActions => IsDraft || HasActions;

    /// <summary>"Edit" needs a file to open: a review-level draft has none, so it offers only send and delete.</summary>
    public bool ShowEdit => IsDraft && CanOpen;

    /// <summary>The tick of the row's checkbox; a change of it is what moves the panel's batch labels.</summary>
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (!Set(ref isSelected, value) || !IsSelectable)
            {
                return;
            }

            panel.RowSelectionChanged(this);
        }
    }

    /// <summary>Where the row opens: its file, its line range or region, its side and its own id so the destination can focus it.</summary>
    internal ReviewOpenTarget Target => new(Path, lineStart, lineEnd, comment.Side, IsRegion, Id);

    public RelayCommand OpenCommand => openCommand ??= new RelayCommand(() => panel.Open(this), () => CanOpen);

    public AsyncRelayCommand SendCommand => sendCommand ??= new AsyncRelayCommand(ct => panel.SendDraftsAsync([Id], ct), () => IsDraft);

    public AsyncRelayCommand DeleteCommand => deleteCommand ??= new AsyncRelayCommand(ct => panel.DeleteDraftsAsync([Id], ct), () => IsDraft);

    public AsyncRelayCommand ResolveCommand => resolveCommand ??= new AsyncRelayCommand(ct => panel.ResolveAsync(Id, ct), () => CanResolve);

    public AsyncRelayCommand DismissCommand => dismissCommand ??= new AsyncRelayCommand(ct => panel.DismissAsync(Id, ct), () => CanDismiss);

    public AsyncRelayCommand AcceptPushBackCommand => acceptPushBackCommand ??= new AsyncRelayCommand(ct => panel.AcceptPushBackAsync(Id, ct), () => CanAdjudicate);

    public AsyncRelayCommand UpholdCommand => upholdCommand ??= new AsyncRelayCommand(ct => panel.UpholdAsync(Id, ct), () => CanAdjudicate);

    public AsyncRelayCommand AnswerCommand => answerCommand ??= new AsyncRelayCommand(ct => panel.AnswerAsync(Id, ct), () => CanAnswer);

    /// <summary>Numbers a draft inside its file: "1.", "2.", ...; other rows ignore it.</summary>
    internal void SetOrdinal(int value)
    {
        ordinal = value;
        OnPropertyChanged(nameof(OrdinalText));
        OnPropertyChanged(nameof(HasOrdinal));
    }

    /// <summary>Re-reads the localized texts after a language switch; the panel calls this for every row.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Line));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(Reply));
    }
}

/// <summary>
/// One file of the review panel: its heading (path or "评审整体", the blocking count it still holds, its draft/unresolved/resolved
/// counts and its own "done") and, when expanded, its three subsections of rows. Every comment of one file - draft, open and
/// closed - lives here, so a file is read top to bottom in one place; a review-level comment has no file and is its own group
/// whose heading is a word and which opens nothing.
/// </summary>
internal sealed class ReviewFileGroupViewModel : ObservableObject
{
    private readonly ReviewPanelViewModel panel;
    private readonly int blockingCount;
    private bool isExpanded;

    public ReviewFileGroupViewModel(
        ReviewPanelViewModel panel,
        string path,
        int blockingCount,
        IReadOnlyList<ReviewEntryViewModel> drafts,
        IReadOnlyList<ReviewEntryViewModel> open,
        IReadOnlyList<ReviewEntryViewModel> resolved,
        bool isExpanded,
        Action<ReviewFileGroupViewModel>? finish)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(drafts);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(resolved);
        this.panel = panel;
        Path = path;
        this.blockingCount = blockingCount;
        this.isExpanded = isExpanded;
        var ordinal = 0;
        foreach (var item in drafts)
        {
            item.SetOrdinal(++ordinal);
            Drafts.Add(item);
        }

        foreach (var item in open)
        {
            Open.Add(item);
        }

        foreach (var item in resolved)
        {
            Resolved.Add(item);
        }

        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        OpenCommand = new RelayCommand(() => panel.Open(this));
        FinishCommand = finish is null
            ? null
            : new AsyncRelayCommand(ct => { finish(this); return Task.CompletedTask; }, () => true);
    }

    /// <summary>The file's path as stored, or empty for the group of review-level comments.</summary>
    public string Path { get; }

    /// <summary>The path, or the word that stands in for it when the comments are about the review as a whole.</summary>
    public string Title => Path.Length > 0 ? Path : InspectorStrings.ReviewPanelReviewLevel;

    /// <summary>Whether the heading opens anything: a review-level group has no file to open.</summary>
    public bool CanOpen => Path.Length > 0;

    public ObservableCollection<ReviewEntryViewModel> Drafts { get; } = [];

    public ObservableCollection<ReviewEntryViewModel> Open { get; } = [];

    public ObservableCollection<ReviewEntryViewModel> Resolved { get; } = [];

    public int DraftCount => Drafts.Count;

    public int OpenCount => Open.Count;

    public int ResolvedCount => Resolved.Count;

    public bool HasDrafts => Drafts.Count > 0;

    public bool HasOpen => Open.Count > 0;

    public bool HasResolved => Resolved.Count > 0;

    /// <summary>Whether this file still holds something that gates its step; a count of zero draws no badge at all.</summary>
    public bool HasBlocking => blockingCount > 0;

    public int BlockingCount => blockingCount;

    /// <summary>"3 条待处理" / "3 open": how many open reviewer findings this file still holds.</summary>
    public string BlockingLabel => HasBlocking ? InspectorStrings.ReviewPanelBlockingCount(blockingCount) : string.Empty;

    /// <summary>"草稿 1 · 未解决 1 · 已解决 2": the file's rows by subsection, so the collapsed heading still says what is inside.</summary>
    public string CountsText => InspectorStrings.ReviewPanelFileCounts(DraftCount, OpenCount, ResolvedCount);

    /// <summary>Whether the subsections are shown; unfolded by the reader and remembered across refreshes by path.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                panel.GroupExpansionChanged(this);
            }
        }
    }

    /// <summary>Folds or unfolds the file's subsections.</summary>
    public RelayCommand ToggleCommand { get; }

    /// <summary>Opens the file (at the first comment's anchor when it has one; the panel turns it into a shell jump).</summary>
    public RelayCommand OpenCommand { get; }

    /// <summary>
    /// "Done": mark this file finished from the review panel, with the same mark the changes view writes (its own "done"). Null
    /// when the panel was built without a way to learn the file's content fingerprint, which is what a test gets; the button is
    /// then not drawn. A review-level group has no file to finish, and a file with open reviewer findings is refused there.
    /// </summary>
    public AsyncRelayCommand? FinishCommand { get; }

    /// <summary>Whether this group draws a "done" action at all.</summary>
    public bool CanFinish => FinishCommand is not null && Path.Length > 0;

    /// <summary>Re-reads the localized texts after a language switch; the panel calls this for every group.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(BlockingLabel));
        OnPropertyChanged(nameof(CountsText));
        foreach (var row in Drafts)
        {
            row.RefreshText();
        }

        foreach (var row in Open)
        {
            row.RefreshText();
        }

        foreach (var row in Resolved)
        {
            row.RefreshText();
        }
    }
}

/// <summary>
/// What the review panel needs from the changes view to finish a file there: the fingerprint the file's "done" mark is stored
/// against. The changes view is the one that computes it (from the diff), so the panel asks instead of deriving a second answer -
/// a mark the changes view cannot match is a file that stays unfinished however often it is ticked.
/// </summary>
/// <param name="FingerprintOf">The diff fingerprint of a workspace-relative path, or null when the file is not in the change set.</param>
internal sealed record FileReviewSeam(Func<string, string?> FingerprintOf)
{
    /// <summary>
    /// The hash of a file's current bytes, for a region comment's "outdated": the review panel has no file reader of its own,
    /// and the answer has to be the same one the preview's own region surface computes. It takes the workspace and the
    /// workspace-relative path, which is the shape the panel holds - an absolute path would have to be guessed against the
    /// process's current directory.
    /// </summary>
    public Func<string, string, string?>? ContentHashOf { get; init; }
}

/// <summary>
/// Review comments of the active tab's session, grouped by file the way a reader walks them: every file has its heading
/// (blocking count, the three counts, its own "done") and, when expanded, its drafts, unresolved and closed rows. A comment
/// belongs to the session that wrote it, so the sessions sharing one worktree each read only their own.
/// <para>Ticks are kept as comment ids, not as row objects: a refresh rebuilds every row, because the store is the only truth,
/// and a selection that lived on the rows would be gone after the first write of another overlay. The action bar's batches
/// write through <see cref="ReviewSender"/>, the store or one of its batch calls and stop there - the change event the write
/// raises is the panel's one refresh path, and a refresh of its own would read the same rows twice. What a batch did goes into
/// the status line, which a refresh does not clear: it stays until the next action or another session.</para>
/// </summary>
internal sealed class ReviewPanelViewModel : ObservableObject, IDisposable
{
    /// <summary>The <c>review_comments.resolved_by</c> word a resolve made in this panel is stored with.</summary>
    private const string UserResolver = "user";

    private readonly ReviewStore store;
    private readonly Action<ReviewOpenTarget> openTarget;
    private readonly Func<ReviewServices?> services;
    private readonly ITodoStore? todos;
    private readonly FileReviewSeam? fileReview;

    /// <summary>The drafts the user ticked, by id; the rows of that subsection are rebuilt on every refresh.</summary>
    private readonly HashSet<long> selectedDrafts = [];

    /// <summary>The closed comments the user ticked, by id; kept apart from the drafts so one batch never mixes them.</summary>
    private readonly HashSet<long> selectedClosed = [];

    /// <summary>The files the reader unfolded, by path; an untouched file starts collapsed and the choice survives a refresh.</summary>
    private readonly HashSet<string> expandedPaths = new(StringComparer.Ordinal);

    private PanelContext context = PanelContext.Empty;
    private LocText? receipt;
    private bool receiptIsFailure;

    /// <summary>
    /// One write at a time from this panel's own buttons: the batch buttons are disabled while one runs, because two sends that
    /// overlap would hand the same draft to the agent twice. A row's own decision shares the flag for its brief duration, so
    /// the batches never start in the middle of one.
    /// </summary>
    private bool busy;

    private bool isLoading;
    private LocText? loadError;
    private int draftCount;
    private int openCount;
    private int closedCount;
    private int refreshGeneration;
    private bool disposed;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ReviewPanelViewModel(
        ReviewStore store,
        Action<ReviewOpenTarget> openTarget,
        Func<ReviewServices?> services,
        ITodoStore? todos = null,
        FileReviewSeam? fileReview = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(openTarget);
        ArgumentNullException.ThrowIfNull(services);
        this.store = store;
        this.openTarget = openTarget;
        this.services = services;
        this.todos = todos;
        this.fileReview = fileReview;
        RefreshCommand = new AsyncRelayCommand(
            ct => RefreshAsync(ct),
            () => true,
            exception => SetReceipt(LocText.Literal(exception.Message), failure: true));
        SendSelectedCommand = new AsyncRelayCommand(
            ct => SendDraftsAsync([.. selectedDrafts], ct),
            () => !busy && selectedDrafts.Count > 0 && context.HasSession && services() is not null,
            Report);
        DeleteSelectedCommand = new AsyncRelayCommand(
            ct => DeleteDraftsAsync([.. selectedDrafts], ct),
            () => !busy && selectedDrafts.Count > 0 && context.HasSession,
            Report);
        SendAllCommand = new AsyncRelayCommand(
            ct => SendDraftsAsync([.. AllDrafts()], ct),
            () => !busy && draftCount > 0,
            Report);
        ArchiveSelectedCommand = new AsyncRelayCommand(
            ct => ArchiveAsync([.. selectedClosed], ct),
            () => !busy && selectedClosed.Count > 0 && context.HasSession,
            Report);
        // One subscription for the life of the panel: the store never changes, and an event names its scope, which is
        // compared with the context attached at that moment (a tab switch re-reads on its own anyway).
        store.Changed += OnStoreChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The file-grouped list: one group per file (and one for the review-level comments), newest comment first.</summary>
    public ObservableCollection<ReviewFileGroupViewModel> Files { get; } = [];

    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Sends the ticked drafts, one message per file, through <see cref="ReviewSender"/>.</summary>
    public AsyncRelayCommand SendSelectedCommand { get; }

    /// <summary>Deletes the ticked drafts; only a draft can go, so nothing the agent was given is lost.</summary>
    public AsyncRelayCommand DeleteSelectedCommand { get; }

    /// <summary>Sends every draft of the session, ticked or not: the whole list in one go.</summary>
    public AsyncRelayCommand SendAllCommand { get; }

    /// <summary>Files away the ticked closed comments (the store archives only a resolved or dismissed row).</summary>
    public AsyncRelayCommand ArchiveSelectedCommand { get; }

    public int DraftCount => draftCount;

    /// <summary>How many rows sit in the open subsections; the groups they are spread over are its files.</summary>
    public int OpenCount => openCount;

    public int ResolvedCount => closedCount;

    public int TotalCount => draftCount + openCount + closedCount;

    public bool HasDrafts => draftCount > 0;

    public bool HasOpen => openCount > 0;

    public bool HasResolved => closedCount > 0;

    /// <summary>An open session with nothing in it: the panel says so instead of drawing an empty list.</summary>
    public bool IsEmpty => context.HasSession && TotalCount == 0 && !isLoading && loadError is null;

    /// <summary>No rows yet and a read in flight: a caption rather than an empty list that would read as "no comments".</summary>
    public bool ShowsLoading => isLoading && TotalCount == 0;

    /// <summary>No rows and the read failed: the only place the reason and the retry reach the user.</summary>
    public bool ShowLoadFailure => loadError is { IsEmpty: false } && TotalCount == 0;

    public string LoadFailureText => loadError?.Resolve() ?? string.Empty;

    /// <summary>
    /// "已发送 2 个文件 · 1 个文件未发出：a.cs（已撤回）" after a batch, "没有打开的会话" without a session, and empty the rest of
    /// the time - the file heads carry their own counts.
    /// </summary>
    public string Summary => StatusText().Resolve();

    public bool HasSummary => !StatusText().IsEmpty;

    /// <summary>"发送所选 2" / "Send 2 selected": the button names its own scope, so it never reads as "send everything".</summary>
    public string SendSelectedLabel => InspectorStrings.ReviewPanelSendSelected(selectedDrafts.Count);

    public string DeleteSelectedLabel => InspectorStrings.ReviewPanelDeleteSelected(selectedDrafts.Count);

    /// <summary>"归档所选 2" / "Archive 2 selected".</summary>
    public string ArchiveSelectedLabel => InspectorStrings.ReviewPanelArchiveSelected(selectedClosed.Count);

    /// <summary>"发送全部 3" / "Send all 3".</summary>
    public string SendAllLabel => InspectorStrings.ReviewPanelSendAllCount(draftCount);

    /// <summary>"已选 2" / "2 selected": how many rows the two batches would take.</summary>
    public string SelectionLabel => InspectorStrings.ReviewPanelSelectedCount(selectedDrafts.Count + selectedClosed.Count);

    public bool HasSelection => selectedDrafts.Count > 0 || selectedClosed.Count > 0;

    public bool HasSelectedDrafts => selectedDrafts.Count > 0;

    public bool HasSelectedClosed => selectedClosed.Count > 0;

    /// <summary>Whether the bottom action bar has anything to offer: drafts to send or rows ticked.</summary>
    public bool ShowActionBar => draftCount > 0 || HasSelection;

    public void Attach(PanelContext panelContext)
    {
        var changed = !context.CoversReviewScope(panelContext.WorkingDirectory, panelContext.SessionId);
        context = panelContext;
        if (changed)
        {
            // Another session's rows are not this one's to keep, not even for the moment a read takes: the ticks, the folds,
            // the status line and every group all start from nothing.
            Clear();
        }

        // Always re-read: the rows are one query for one context, and a tab switch must never leave another session's
        // rows on screen.
        _ = RefreshAsync(CancellationToken.None);
    }

    /// <summary>Opens the code the row is about (the shell decides which editor, diff or preview shows it and focuses it).</summary>
    internal void Open(ReviewEntryViewModel entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.CanOpen)
        {
            openTarget(entry.Target);
        }
    }

    /// <summary>Opens the file: the first anchored comment of the group (open, then draft, then closed) decides which surface shows it.</summary>
    internal void Open(ReviewFileGroupViewModel group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var row = group.Open.FirstOrDefault(static item => item.CanOpen)
            ?? group.Drafts.FirstOrDefault(static item => item.CanOpen)
            ?? group.Resolved.FirstOrDefault(static item => item.CanOpen);
        if (row is not null)
        {
            openTarget(row.Target);
        }
        else if (group.CanOpen)
        {
            openTarget(new ReviewOpenTarget(group.Path, 0, 0, ReviewCommentSide.Worktree, false, null));
        }
    }
    public async Task RefreshAsync(CancellationToken ct)
    {
        var generation = Interlocked.Increment(ref refreshGeneration);
        if (!context.HasSession)
        {
            Clear();
            return;
        }

        if (TotalCount == 0)
        {
            isLoading = true;
            loadError = null;
            RaiseState();
        }

        var workingDirectory = context.WorkingDirectory;
        var sessionId = context.SessionId;
        try
        {
            var read = await BackgroundRead.RunAsync(
                    async token =>
                    {
                        var comments = await store
                            // The store clamps to its own maximum: a panel that stopped at the default page size would hide an
                            // old reviewer finding that still keeps a step's review from settling.
                            .QueryAsync(
                                new ReviewQuery { WorkspacePath = workingDirectory, SessionId = sessionId, Limit = int.MaxValue },
                                token)
                            .ConfigureAwait(false);
                        var stepsById = new Dictionary<string, TodoItem>(StringComparer.Ordinal);
                        if (todos is { } plan)
                        {
                            try
                            {
                                foreach (var item in await plan.ListAsync(sessionId, token).ConfigureAwait(false))
                                {
                                    stepsById[item.Id] = item;
                                }
                            }
                            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                            {
                                // A plan-store failure only loses the stale marking; the review comments themselves stay readable.
                                AppLogs.Review.ZLogWarning($"could not read the plan to mark stale findings of session '{sessionId}': {exception.Message}");
                            }
                        }

                        comments = await ReviewStaleness.MarkStaleAsync(comments, stepsById, token).ConfigureAwait(false);
                        // The file heads count this session's open reviewer findings, excluding stale ones.
                        var blocking = comments
                            .Where(static comment => comment.Author == ReviewAuthor.Reviewer && comment.IsOpen && !comment.Stale)
                            .GroupBy(static comment => comment.FilePath, StringComparer.Ordinal)
                            .Select(static group => new FileBlockingCount(group.Key, group.Count()))
                            .ToArray();
                        return new ReviewRead(comments, blocking);
                    },
                    ct)
                .ConfigureAwait(true);
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                // Another context was attached while this read ran: its rows belong to the session that asked for them.
                return;
            }

            Apply(read);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                return;
            }

            AppLogs.Review.ZLogWarning($"review panel read failed: {exception.Message}");
            loadError = LocText.Literal(exception.Message);
            isLoading = false;
            SetReceipt(loadError, failure: true);
            RaiseState();
        }
    }

    /// <summary>
    /// "Done" on one file group: the same mark the changes view's own per-file done writes, stored against the file's content
    /// fingerprint so a changed diff drops it. Refused with the count when that file still holds an open, non-stale reviewer
    /// finding - the same judgement the changes view applies, read from the same rows - because a file with queued findings is
    /// not finished. A file the changes view does not list has no fingerprint to bind to and is refused by name.
    /// </summary>
    private async Task FinishFileAsync(ReviewFileGroupViewModel group)
    {
        if (fileReview is not { } files || !context.HasSession)
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (files.FingerprintOf(group.Path) is not { } fingerprint)
            {
                SetReceipt(InspectorStrings.ReviewPanelFinishNoFileText(group.Path), failure: true);
                return;
            }

            var sessionId = context.SessionId;
            var counts = await ReviewStaleness
                .OpenBlockingByFileAsync(store, todos, context.WorkingDirectory, sessionId, CancellationToken.None)
                .ConfigureAwait(true);
            var open = counts.FirstOrDefault(count => string.Equals(count.FilePath, group.Path, StringComparison.Ordinal))?.Count ?? 0;
            if (open > 0)
            {
                SetReceipt(InspectorStrings.ReviewPanelFinishBlockedText(group.Path, open), failure: true);
                return;
            }

            // The changes view reads marks back through the store's change event, so this mark is the "done" the file shows
            // there - one mark, one answer, no second table.
            await store
                .SetMarkAsync(context.WorkingDirectory, sessionId, ReviewMarkKind.Viewed, group.Path, fingerprint)
                .ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelFinishDoneText(group.Path));
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// "Resolve": the comment was dealt with. Written as the user, so the row says who closed it; the store's change event
    /// brings the panel to the new state.
    /// </summary>
    internal Task ResolveAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.ResolveAsync(id, UserResolver, ct));

    /// <summary>"Dismiss": the user rejects the comment. It stays unresolved on purpose (that is what dismissed means) and leaves the open queue.</summary>
    internal Task DismissAsync(long id, CancellationToken ct) => WriteAsync(() => store.DismissAsync(id, ct));

    /// <summary>"Accept the push back": the user agrees with the agent, and the store dismisses the comment as the agent's answer having been right.</summary>
    internal Task AcceptPushBackAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.AdjudicateAsync(id, accept: true, ct));

    /// <summary>"It stands": the push back is rejected and the comment is open again for a new answer.</summary>
    internal Task UpholdAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.AdjudicateAsync(id, accept: false, ct));

    /// <summary>
    /// "Answer": the user answered the agent's question, so the comment returns to the open queue and waits for the agent to
    /// act on it. The answer itself is not typed here - the user's words go to the agent in the composer, where they belong to
    /// a turn.
    /// </summary>
    internal Task AnswerAsync(long id, CancellationToken ct) => WriteAsync(() => store.AnswerAsync(id, ct));

    /// <summary>
    /// "Send": one message per file, each file atomic on its own (see <see cref="ReviewSender"/>), and the result - files sent,
    /// files not sent and why - into the status line. A file that fails does not stop the ones after it, and the store's
    /// change event refreshes the rows that went out.
    /// </summary>
    internal Task SendDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            if (!context.HasSession || services() is not { } svc)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            var sender = new ReviewSender(store, new ReviewOwner(context.WorkingDirectory, context.SessionId), svc);
            var result = await sender.SendAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(SendResultText(result));
        });

    /// <summary>"Delete": the ticked drafts go; the store refuses every id that is not a draft, so a row the agent was given is never lost.</summary>
    internal Task DeleteDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            var removed = await store.DeleteDraftsAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelDeletedCountText(removed));
        });

    /// <summary>"Archive": the ticked closed comments leave the panel but stay rows - the store archives only a resolved or dismissed one.</summary>
    internal Task ArchiveAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            var archived = await store.ArchiveAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelArchivedCountText(archived));
        });

    /// <summary>
    /// A row's tick changed. It is kept by id in the subsection the row belongs to, and the things a tick moves are re-read at
    /// once: the labels and the batch commands behind them.
    /// </summary>
    internal void RowSelectionChanged(ReviewEntryViewModel row)
    {
        var selected = row.IsDraft ? selectedDrafts : selectedClosed;
        if (row.IsSelected)
        {
            selected.Add(row.Id);
        }
        else
        {
            selected.Remove(row.Id);
        }

        NotifyActions();
    }

    /// <summary>Remembers which files the reader unfolded, so a refresh (or another overlay's write) keeps the reader's choice.</summary>
    internal void GroupExpansionChanged(ReviewFileGroupViewModel group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.IsExpanded)
        {
            expandedPaths.Add(group.Path);
        }
        else
        {
            expandedPaths.Remove(group.Path);
        }
    }

    /// <summary>
    /// Rebuilds the file list from one read. Rows are new objects every time, so the ticks are reconciled against what
    /// the store still holds: one that survived keeps its tick, one that left (sent, deleted, archived, resolved elsewhere) is
    /// forgotten rather than waiting to reappear on an id that may be reused later in the session.
    /// </summary>
    private void Apply(ReviewRead read)
    {
        var blocking = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in read.Blocking)
        {
            blocking[file.FilePath] = file.Count;
        }

        if (selectedDrafts.Count > 0)
        {
            var liveDrafts = new HashSet<long>();
            for (var i = 0; i < read.Comments.Count; i++)
            {
                var comment = read.Comments[i];
                if (comment.Status == ReviewCommentStatus.Draft)
                {
                    liveDrafts.Add(comment.Id);
                }
            }

            selectedDrafts.IntersectWith(liveDrafts);
        }

        if (selectedClosed.Count > 0)
        {
            var liveClosed = new HashSet<long>();
            for (var i = 0; i < read.Comments.Count; i++)
            {
                var comment = read.Comments[i];
                if (comment.Status != ReviewCommentStatus.Draft && !comment.IsOpen)
                {
                    liveClosed.Add(comment.Id);
                }
            }

            selectedClosed.IntersectWith(liveClosed);
        }

        var rows = new List<ReviewEntryViewModel>(read.Comments.Count);
        foreach (var comment in read.Comments)
        {
            rows.Add(new ReviewEntryViewModel(
                this,
                comment,
                selectedDrafts.Contains(comment.Id) || selectedClosed.Contains(comment.Id)));
        }

        var files = new List<ReviewFileGroupViewModel>(read.Comments.Count);
        // A file card sits where its newest comment does, so the list reads newest to oldest across files too; the rows
        // inside each card keep the store's own newest-first order.
        foreach (var group in rows
            .GroupBy(static row => row.Path, StringComparer.Ordinal)
            .OrderByDescending(static group => group.Max(static row => row.CreatedAt))
            .ThenByDescending(static group => group.Max(static row => row.Id)))
        {
            var drafts = new List<ReviewEntryViewModel>();
            var open = new List<ReviewEntryViewModel>();
            var closed = new List<ReviewEntryViewModel>();
            foreach (var row in group)
            {
                if (row.IsDraft)
                {
                    drafts.Add(row);
                }
                else if (row.IsOpen)
                {
                    open.Add(row);
                }
                else
                {
                    closed.Add(row);
                }
            }

            files.Add(new ReviewFileGroupViewModel(
                this,
                group.Key,
                blocking.GetValueOrDefault(group.Key),
                drafts,
                open,
                closed,
                expandedPaths.Contains(group.Key),
                fileReview is null ? null : rowGroup => _ = FinishFileAsync(rowGroup)));
        }

        Files.Clear();
        foreach (var file in files)
        {
            Files.Add(file);
        }

        _ = ApplyRegionHashesAsync(files);

        if (receiptIsFailure)
        {
            // A read that succeeded withdraws the failure the previous one reported; a batch's own receipt is not a failure
            // and stays, because it is what the user asked for.
            receipt = null;
            receiptIsFailure = false;
        }

        isLoading = false;
        loadError = null;
        draftCount = rows.Count(static row => row.IsDraft);
        openCount = rows.Count(static row => !row.IsDraft && row.IsOpen);
        closedCount = rows.Count - draftCount - openCount;
        RaiseCounts();
    }

    /// <summary>
    /// Hands each region comment the hash of its file's current bytes, which is what makes "outdated" observable: the same
    /// predicate the preview uses, answered from the same place. Read off the UI thread, once per file that has a region
    /// comment, and only when the panel was given the seam - without it a region row simply shows where it points.
    /// </summary>
    private async Task ApplyRegionHashesAsync(IReadOnlyList<ReviewFileGroupViewModel> files)
    {
        if (fileReview?.ContentHashOf is not { } hashOf)
        {
            return;
        }

        var rows = files
            .SelectMany(static group => group.Drafts.Concat(group.Open).Concat(group.Resolved))
            .Where(static row => row.IsRegion)
            .ToArray();
        if (rows.Length == 0)
        {
            return;
        }

        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in rows.Select(static row => row.Path).Distinct(StringComparer.Ordinal))
        {
            try
            {
                hashes[path] = await Task.Run(() => hashOf(context.WorkingDirectory, path)).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Review.ZLogWarning($"could not hash '{path}' for its region comments: {exception.Message}");
                hashes[path] = null;
            }
        }

        if (disposed)
        {
            return;
        }

        foreach (var row in rows)
        {
            row.CurrentHash = hashes.GetValueOrDefault(row.Path);
        }
    }

    /// <summary>Drops every group and everything selected with it, for a context that has no session to read.</summary>
    private void Clear()
    {
        receipt = null;
        receiptIsFailure = false;
        loadError = null;
        isLoading = false;
        selectedDrafts.Clear();
        selectedClosed.Clear();
        expandedPaths.Clear();
        Files.Clear();
        draftCount = 0;
        openCount = 0;
        closedCount = 0;
        RaiseCounts();
    }

    /// <summary>The drafts currently listed, across every file group; the send-all batch works on this set.</summary>
    private IReadOnlyList<long> AllDrafts()
    {
        var ids = new List<long>(draftCount);
        foreach (var file in Files)
        {
            foreach (var row in file.Drafts)
            {
                ids.Add(row.Id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Runs one row action or batch. Nothing is refreshed afterwards: every write raises <see cref="ReviewStore.Changed"/>, which
    /// is the panel's one refresh path, and a refresh here as well would read the same rows twice. A store failure lands in the
    /// status line, exactly like a failed read; the rows it did not reach are left as the store has them.
    /// </summary>
    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        NotifyActions();
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            AppLogs.Review.ZLogWarning($"review panel action failed: {exception.Message}");
            SetReceipt(LocText.Literal(exception.Message), failure: true);
        }
        finally
        {
            busy = false;
            NotifyActions();
        }
    }

    private Task WriteAsync(Func<Task<bool>> write) => RunAsync(async () => await write().ConfigureAwait(true));

    /// <summary>
    /// "已发送 2 个文件" / "2 files sent", and when a file did not go out, why: one entry per failing file, in the order the sender
    /// tried them, each naming the file (or the review-level word for the group that has none).
    /// </summary>
    private static LocText SendResultText(ReviewSendResult result)
    {
        var failures = default(LocText);
        foreach (var failure in result.Failures)
        {
            var path = failure.FilePath.Length > 0
                ? LocText.Literal(failure.FilePath)
                : InspectorStrings.ReviewPanelReviewLevelText();
            var item = InspectorStrings.ReviewPanelSendFailureText(path, ReasonText(failure.Problem));
            failures = failures.IsEmpty ? item : InspectorStrings.ReviewPanelSendFailuresText(failures, item);
        }

        return InspectorStrings.ReviewPanelSendResult(result.SentFiles, result.FailedFiles, failures);
    }

    private static LocText ReasonText(ReviewSendProblem problem) => problem switch
    {
        ReviewSendProblem.SessionGone => InspectorStrings.ReviewPanelReasonSessionGoneText(),
        ReviewSendProblem.Withdrawn => InspectorStrings.ReviewPanelReasonWithdrawnText(),
        ReviewSendProblem.NotMarked => InspectorStrings.ReviewPanelReasonNotMarkedText(),
        ReviewSendProblem.RestoreFailed => InspectorStrings.ReviewPanelReasonRestoreFailedText(),
        _ => InspectorStrings.ReviewPanelReasonNoDraftsText(),
    };

    private LocText StatusText()
    {
        if (receipt is { } text)
        {
            return text;
        }

        return context.HasSession ? default : InspectorStrings.ReviewNoSessionText();
    }

    private void SetReceipt(LocText? value, bool failure = false)
    {
        receipt = value;
        receiptIsFailure = failure && value is { IsEmpty: false };
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSummary));
    }

    /// <summary>
    /// Re-reads the counts the group heads and the action bar show and everything derived from them: the loading, failure and
    /// empty states, the status line and the labels and commands a selection moves.
    /// </summary>
    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(DraftCount));
        OnPropertyChanged(nameof(OpenCount));
        OnPropertyChanged(nameof(ResolvedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HasDrafts));
        OnPropertyChanged(nameof(HasOpen));
        OnPropertyChanged(nameof(HasResolved));
        RaiseState();
        NotifyActions();
    }

    /// <summary>The state layer reads these: it only speaks while the list has no rows.</summary>
    private void RaiseState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowsLoading));
        OnPropertyChanged(nameof(ShowLoadFailure));
        OnPropertyChanged(nameof(LoadFailureText));
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(SendSelectedLabel));
        OnPropertyChanged(nameof(DeleteSelectedLabel));
        OnPropertyChanged(nameof(ArchiveSelectedLabel));
        OnPropertyChanged(nameof(SendAllLabel));
        OnPropertyChanged(nameof(SelectionLabel));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSelectedDrafts));
        OnPropertyChanged(nameof(HasSelectedClosed));
        OnPropertyChanged(nameof(ShowActionBar));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSummary));
        SendSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        SendAllCommand.NotifyCanExecuteChanged();
        ArchiveSelectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A command that failed outside the store's own channel reports itself in the status line instead of vanishing.</summary>
    private void Report(Exception exception) => SetReceipt(LocText.Literal(exception.Message), failure: true);

    /// <summary>
    /// A review write in this panel's scope - one of the row actions, another overlay saving a draft, the agent answering a
    /// comment, the reviewer's findings landing - means the rows on screen are stale. The event is raised on the thread that
    /// committed the write, so the read is queued onto the UI thread the rows are bound to; another session or another
    /// worktree is not this panel's business.
    /// </summary>
    private void OnStoreChanged(object? sender, ReviewChangedEventArgs e)
    {
        if (disposed || !context.CoversReviewScope(e.WorkspacePath, e.SessionId))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && context.CoversReviewScope(e.WorkspacePath, e.SessionId))
            {
                _ = RefreshAsync(CancellationToken.None);
            }
        });
    }

    /// <summary>
    /// Re-reads the status line, the batch labels and hands the refresh down to every group and row: a row never subscribes to
    /// <see cref="Loc.LanguageChanged"/> itself, one strong reference per row would keep the panel alive.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the comment rows are bound on the
        // thread that built the panel.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SendSelectedLabel));
        OnPropertyChanged(nameof(DeleteSelectedLabel));
        OnPropertyChanged(nameof(ArchiveSelectedLabel));
        OnPropertyChanged(nameof(SendAllLabel));
        OnPropertyChanged(nameof(SelectionLabel));
        foreach (var file in Files)
        {
            file.RefreshText();
        }
    }

    /// <summary>Drops the store and language subscriptions; a panel that is gone must not be refreshed by either.</summary>
    public void Dispose()
    {
        disposed = true;
        store.Changed -= OnStoreChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>One read of the panel: the comments themselves and the open reviewer-finding count of every file.</summary>
    private sealed record ReviewRead(
        IReadOnlyList<ReviewComment> Comments,
        IReadOnlyList<FileBlockingCount> Blocking);
}
