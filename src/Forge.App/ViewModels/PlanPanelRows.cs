using System.Text;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Core.Tools;

namespace Forge.App.ViewModels;

/// <summary>
/// One line of the plan panel: a group's header row or one step. Both shapes live in this one type because the list renders
/// them with a single template - a group row carries the title, the count of its done steps and the status they add up to, a
/// step row carries its title, a one-line summary preview and, once opened, the recorded change, the verification checks, the
/// last review verdict, the commit (or why that commit failed) and the changed-file count. A group row's step-only members
/// stay at their defaults, which is what the template's visibility bindings read.
/// <para>Rows are keyed and patched in place: a refresh updates the row it already holds instead of rebuilding the list, so
/// the panel keeps its scroll position while the agent works, and a realized row is never replaced for a field it did not
/// change.</para>
/// </summary>
internal sealed class PlanRowViewModel : NotifyingObject
{
    /// <summary>Length of the commit id shown on a step row (the same seven characters the PR body and the TODO row use).</summary>
    internal const int ShortCommitLength = 7;

    /// <summary>How much of a step's summary the collapsed row previews, before the rest is only in the expanded detail.</summary>
    internal const int PreviewLength = 180;

    private readonly PlanPanelViewModel? owner;
    private string title;
    private TodoStatus status;
    private int done;
    private int total;
    private string? note;
    private string? summary;
    private string summaryPreview = string.Empty;
    private string? verification;
    private string[] verificationLines = [];
    private string? commitId;
    private string? commitSubject;
    private string? commitError;
    private int? fileCount;
    private bool isNext;
    private bool isExpanded;
    private bool expandedByUser;
    private StepReviewEntry? review;
    private int openBlocking;

    /// <summary>A group's header row: its title, and whether it is the heading of the steps that belong to no group.</summary>
    public PlanRowViewModel(string key, string title, bool isLooseSection)
    {
        Key = key;
        IsGroupRow = true;
        IsLooseSection = isLooseSection;
        this.title = title;
    }

    /// <summary>A step row, built from one stored item; <paramref name="groupTitle"/> is null for an item of the session queue.</summary>
    public PlanRowViewModel(PlanPanelViewModel owner, TodoItem item, string? groupTitle)
    {
        this.owner = owner;
        Key = "step:" + item.Id;
        Id = item.Id;
        GroupTitle = groupTitle;
        HandoffCommand = new RelayCommand(() => owner.Handoff(this), () => !IsDone);
        ReviewCommand = new AsyncRelayCommand(ct => owner.ReviewAsync(this, ct), () => CanReview);
        ToggleCommand = new RelayCommand(Toggle);
        Source = item;
        title = item.Title;
        status = item.Status;
        note = Normalize(item.Note);
        summary = Normalize(item.Summary);
        summaryPreview = Normalize(item.Summary) is { } text ? Preview(text) : string.Empty;
        verification = Normalize(item.Verification);
        verificationLines = SplitVerification(verification);
        commitId = Normalize(item.CommitId);
        commitSubject = Normalize(item.CommitSubject);
        commitError = Normalize(item.CommitError);
    }

    /// <summary>The stable identity of the row across refreshes: a step id or a group id, prefixed by its kind.</summary>
    public string Key { get; }

    /// <summary>True for a group's header row; the template then draws the group band instead of a step.</summary>
    public bool IsGroupRow { get; }

    /// <summary>True for a step row.</summary>
    public bool IsStepRow => !IsGroupRow;

    /// <summary>True for the heading of the steps that belong to no group (the session's queue).</summary>
    public bool IsLooseSection { get; }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    public TodoStatus Status => status;

    public bool IsDone => status == TodoStatus.Done;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPaused => status == TodoStatus.Paused;

    public bool IsPending => status == TodoStatus.Pending;

    /// <summary>The accessible name of the row's status icon ("not started", "in progress", "paused", "done").</summary>
    public string StatusName => Loc.Instance[TodoRowViewModel.StatusKey(status)];

    // ---------------------------------------------------------------- the group shape

    /// <summary>How many of the group's steps are done, and how many it has; both zero for a step row.</summary>
    public int Done => done;

    public int Total => total;

    /// <summary>"2/4": the count a group row shows at the right end of its title.</summary>
    public string ProgressText => total == 0 ? string.Empty : InspectorStrings.TodoProgress(done, total);

    public bool HasProgress => total > 0;

    // ---------------------------------------------------------------- the step shape

    /// <summary>The stored item this row was built from; the panel reads it back when it patches the row in place.</summary>
    internal TodoItem? Source { get; private set; }

    /// <summary>The checklist item's id: what the agent's <c>todo</c> call needs to find the step.</summary>
    public string? Id { get; }

    /// <summary>The group's title, for the message the panel hands to the agent; null for a loose item.</summary>
    public string? GroupTitle { get; }

    /// <summary>True when the step belongs to a named group (the loose section has no title of its own to show).</summary>
    public bool HasGroupTitle => GroupTitle is { Length: > 0 };

    /// <summary>
    /// Open on the step's receipt: the collapsed row is a title and one line of summary, and the full changes, the results and
    /// the commit sit under it. The panel opens the step it says is next and leaves every other row as the user left it: the
    /// rows are patched in place, so a row that a refresh did not touch keeps its state.
    /// </summary>
    public bool IsExpanded
    {
        get => isExpanded;
        private set
        {
            if (Set(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ToggleName));
                OnPropertyChanged(nameof(ShowPreview));
            }
        }
    }

    /// <summary>The one-line summary preview: only while the receipt is closed, which is where it adds something.</summary>
    public bool ShowPreview => !isExpanded && summaryPreview.Length > 0;

    /// <summary>"Expand" / "Collapse": what the row's chevron does next, as its accessible name.</summary>
    public string ToggleName => Loc.Instance[IsExpanded ? InspectorStrings.Keys.TodoCollapse : InspectorStrings.Keys.TodoExpand];

    /// <summary>Opens or closes this row; a row the user opened stays open across refreshes. Null on a group row.</summary>
    public RelayCommand? ToggleCommand { get; }

    /// <summary>The step to work on next: the first in-progress one, else the first pending one, in plan order.</summary>
    public bool IsNext
    {
        get => isNext;
        private set => Set(ref isNext, value);
    }

    /// <summary>True while the row offers "have the agent finish this step": every step that is not done yet.</summary>
    public bool CanHandoff => IsStepRow && !IsDone;

    /// <summary>
    /// True while the row offers "review this step": the steps whose change set there is something to read in a review - the
    /// done ones and the one being worked on. A pending step has nothing to show a reviewer yet, so its row stays without the
    /// button (and the review panel's "review all steps" skips it for the same reason).
    /// </summary>
    public bool CanReview => IsStepRow && Id is { Length: > 0 } && (IsDone || IsInProgress);

    /// <summary>The short note the agent attached to the step, or null.</summary>
    public string? Note
    {
        get => note;
        private set
        {
            if (SetAndNotify(ref note, value, nameof(HasNote)))
            {
                OnPropertyChanged(nameof(HasResults));
            }
        }
    }

    public bool HasNote => note is { Length: > 0 };

    /// <summary>What the step changed, as the agent recorded it: the line the PR body shows for the step.</summary>
    public string? Summary
    {
        get => summary;
        private set => SetAndNotify(ref summary, value, nameof(HasSummary));
    }

    public bool HasSummary => summary is { Length: > 0 };

    /// <summary>The one line of summary a collapsed row shows: the first line, its whitespace collapsed and cut to a preview.</summary>
    public string SummaryPreview => summaryPreview;

    /// <summary>
    /// The verification split into its checks, one line each: the agent writes <c>check → result</c> pairs, several of them as
    /// a Markdown list, and each is its own line under the result's heading. Empty before anything was recorded.
    /// </summary>
    public IReadOnlyList<string> VerificationLines => verificationLines;

    /// <summary>
    /// True when the step recorded any outcome at all: a check, a review verdict, an open finding, a commit, why that commit
    /// failed, or the note the agent attached. Every one of them lives in the receipt, so none may sit beside the "nothing
    /// recorded yet" line.
    /// </summary>
    public bool HasResults =>
        verificationLines.Length > 0 || HasReview || commitId is not null || commitError is not null || note is not null;

    /// <summary>The full commit id of the step, or null when the step produced no commit.</summary>
    public string? CommitId
    {
        get => commitId;
        private set => SetAndNotify(ref commitId, value, nameof(HasCommitId));
    }

    /// <summary>The first <see cref="ShortCommitLength"/> characters of <see cref="CommitId"/>; empty when there is none.</summary>
    public string CommitShort => commitId is null ? string.Empty : commitId[..Math.Min(ShortCommitLength, commitId.Length)];

    public bool HasCommitId => commitId is not null;

    /// <summary>"3f2a1c9 · the commit subject" - the step's commit as one line; empty when it produced none.</summary>
    public string CommitLine => commitId is null
        ? string.Empty
        : commitSubject is { Length: > 0 } subject
            ? PlanStrings.PlanCommit(CommitShort, subject)
            : CommitShort;

    /// <summary>How many files the step's commit changed; null while nothing is known about it.</summary>
    public int? FileCount
    {
        get => fileCount;
        private set
        {
            if (Set(ref fileCount, value))
            {
                OnPropertyChanged(nameof(FilesText));
                OnPropertyChanged(nameof(HasFiles));
                OnPropertyChanged(nameof(HasResults));
            }
        }
    }

    /// <summary>"3 files"; empty until the count is known.</summary>
    public string FilesText => fileCount is { } count ? PlanStrings.PlanFiles(count) : string.Empty;

    public bool HasFiles => fileCount is not null;

    /// <summary>Why the step commit failed (git's message, English), or null.</summary>
    public string? CommitError
    {
        get => commitError;
        private set
        {
            if (SetAndNotify(ref commitError, value, nameof(HasCommitError)))
            {
                OnPropertyChanged(nameof(HasResults));
            }
        }
    }

    public bool HasCommitError => commitError is not null;

    /// <summary>Hands this step to the agent; the panel writes the report of that attempt into its status line.</summary>
    public RelayCommand? HandoffCommand { get; }

    /// <summary>
    /// Starts one review of this step without a turn (the reviewer reads the step's change set in the background and reports into
    /// the session); the panel writes the answer into its status line.
    /// </summary>
    public AsyncRelayCommand? ReviewCommand { get; }

    /// <summary>
    /// "Review: approved · 2 open findings" - the step's last review verdict (and the rounds of changes it took) and how many
    /// blocking comments still hold the step back; empty only when there is neither.
    /// </summary>
    public string ReviewText =>
        PlanStrings.ReviewLine(review?.Record.Verdict, review is { } entry ? entry.Rounds : 0, openBlocking);

    /// <summary>True when the receipt has a review line to show, verdict or open findings.</summary>
    public bool HasReview => ReviewText.Length > 0;

    /// <summary>Sets the step's last review verdict from the review ledger; null when it was never reviewed.</summary>
    internal void SetReview(StepReviewEntry? entry)
    {
        if (review == entry)
        {
            return;
        }

        review = entry;
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(HasReview));
        OnPropertyChanged(nameof(HasResults));
    }

    /// <summary>
    /// Sets how many blocking comments the step still has, read from the review store in the same pass as the verdicts: the
    /// row names them after the verdict so the plan shows where a reviewer is still holding a step back.
    /// </summary>
    internal void SetOpenBlocking(int count)
    {
        if (openBlocking == count)
        {
            return;
        }

        openBlocking = count;
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(HasReview));
        OnPropertyChanged(nameof(HasResults));
    }

    /// <summary>Patches a group row from a fresh read, raising a notification only for what actually changed.</summary>
    internal void UpdateGroup(string newTitle, int newDone, int newTotal, TodoStatus newStatus)
    {
        Title = newTitle;
        if (done != newDone || total != newTotal)
        {
            done = newDone;
            total = newTotal;
            OnPropertyChanged(nameof(Done));
            OnPropertyChanged(nameof(Total));
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(HasProgress));
        }

        SetStatus(newStatus);
    }

    /// <summary>Patches a step row from a fresh read of its item, raising a notification only for what actually changed.</summary>
    internal void UpdateStep(TodoItem item, bool next)
    {
        Source = item;
        Title = item.Title;
        Note = Normalize(item.Note);
        var newSummary = Normalize(item.Summary);
        if (!string.Equals(summary, newSummary, StringComparison.Ordinal))
        {
            Summary = newSummary;
            summaryPreview = newSummary is { } text ? Preview(text) : string.Empty;
            OnPropertyChanged(nameof(SummaryPreview));
            OnPropertyChanged(nameof(ShowPreview));
        }

        var newVerification = Normalize(item.Verification);
        if (!string.Equals(verification, newVerification, StringComparison.Ordinal))
        {
            verification = newVerification;
            verificationLines = SplitVerification(newVerification);
            OnPropertyChanged(nameof(VerificationLines));
            OnPropertyChanged(nameof(HasResults));
        }

        CommitId = Normalize(item.CommitId);
        commitSubject = Normalize(item.CommitSubject);
        CommitError = Normalize(item.CommitError);
        OnPropertyChanged(nameof(CommitLine));
        OnPropertyChanged(nameof(HasResults));
        IsNext = next;

        // The step the plan says is next opens itself; a row the user opened or closed keeps that choice.
        if (!expandedByUser)
        {
            IsExpanded = next;
        }

        SetStatus(item.Status);
    }

    /// <summary>Patches the step's changed-file count, which comes from git rather than the store and lands after the read.</summary>
    internal void UpdateFileCount(int? count)
    {
        if (fileCount != count)
        {
            FileCount = count;
        }
    }

    /// <summary>Re-reads the texts that follow the interface language.</summary>
    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(StatusName));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(ToggleName));
        OnPropertyChanged(nameof(CommitLine));
        OnPropertyChanged(nameof(FilesText));
    }

    private void Toggle()
    {
        expandedByUser = true;
        IsExpanded = !IsExpanded;
    }

    /// <summary>
    /// The collapsed row's one line: the first line with anything on it, whitespace collapsed, cut to <see cref="PreviewLength"/>.
    /// A summary is Markdown, so bullets and emphasis are left in place rather than half-rendered in a single line.
    /// </summary>
    private static string Preview(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = Collapse(line);
            if (trimmed.Length == 0)
            {
                continue;
            }

            return trimmed.Length <= PreviewLength ? trimmed : trimmed[..PreviewLength].TrimEnd() + "…";
        }

        return string.Empty;
    }

    /// <summary>The verification as its lines, with list markers removed: the agent writes <c>check → result</c> pairs as a list.</summary>
    private static string[] SplitVerification(string? text)
    {
        if (text is null)
        {
            return [];
        }

        var lines = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim().TrimStart('-', '*', '•').Trim();
            if (trimmed.Length > 0)
            {
                lines.Add(trimmed);
            }
        }

        return [.. lines];
    }

    /// <summary>One line of text with every run of whitespace turned into a single space.</summary>
    private static string Collapse(string line)
    {
        var builder = new StringBuilder(line.Length);
        var space = false;
        foreach (var character in line)
        {
            if (char.IsWhiteSpace(character))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0)
            {
                builder.Append(' ');
            }

            space = false;
            builder.Append(character);
        }

        return builder.ToString();
    }

    private void SetStatus(TodoStatus value)
    {
        if (status == value)
        {
            return;
        }

        status = value;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(StatusName));
        OnPropertyChanged(nameof(CanHandoff));
        OnPropertyChanged(nameof(CanReview));
        HandoffCommand?.NotifyCanExecuteChanged();
        ReviewCommand?.NotifyCanExecuteChanged();
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// One replaced version of the plan summary: when it was replaced, its first line as a preview, and its full text - which
/// the panel can show in place of the current summary and copy to the clipboard. Immutable: a revision never changes once
/// the store recorded it, so a refresh only adds and drops rows.
/// </summary>
internal sealed class PlanRevisionViewModel : ObservableObject, ICopyableText
{
    private const int PreviewLength = 160;

    public PlanRevisionViewModel(PlanPanelViewModel owner, PlanRevision revision)
    {
        ReplacedAt = revision.ReplacedAt;
        Text = revision.Text;
        TimeText = TextFormat.ShortStamp(revision.ReplacedAt);
        PreviewText = FirstLine(revision.Text);
        ViewCommand = new RelayCommand(() => owner.PreviewRevision(this));
    }

    public DateTimeOffset ReplacedAt { get; }

    /// <summary>The full text the plan summary held before it was replaced.</summary>
    public string Text { get; }

    /// <summary>The replacement time in the short local form the rest of the app uses ("06-01 12:00").</summary>
    public string TimeText { get; }

    /// <summary>The first non-empty line, trimmed to <see cref="PreviewLength"/> characters, as the row's one-liner.</summary>
    public string PreviewText { get; }

    /// <summary>Shows this version in the summary area.</summary>
    public RelayCommand ViewCommand { get; }

    /// <summary>The revision's whole text, for the row's copy button.</summary>
    public string CopyText => Text;

    /// <summary>
    /// The row's one-liner: the first line with anything on it, cut to <see cref="PreviewLength"/> characters. Computed once
    /// in the constructor - a revision never changes, and the row would otherwise re-split its whole text on every read.
    /// </summary>
    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            return trimmed.Length <= PreviewLength ? trimmed : trimmed[..PreviewLength] + "…";
        }

        return string.Empty;
    }
}
