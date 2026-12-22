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
    private bool isReviewing;
    private bool isAdoptedSection;
    private int adoptedCount;
    private IReadOnlyList<string> unreviewedShas = [];
    private IReadOnlyList<PlanRevisionViewModel> revisions = [];

    /// <summary>A group's header row: its title, and whether it is the heading of the steps that belong to no group.</summary>
    public PlanRowViewModel(string key, string title, bool isLooseSection, bool isAdoptedSection = false)
    {
        Key = key;
        IsGroupRow = true;
        IsLooseSection = isLooseSection;
        this.isAdoptedSection = isAdoptedSection;
        this.title = title;
    }

    /// <summary>A step row, built from one stored item; <paramref name="groupTitle"/> is null for an item of the session queue.</summary>
    public PlanRowViewModel(PlanPanelViewModel owner, TodoItem item, string? groupTitle)
    {
        this.owner = owner;
        Key = "step:" + item.Id;
        Id = item.Id;
        IsAdopted = item.Id.StartsWith(Forge.Core.Tools.AdoptedCommitItem.IdPrefix, StringComparison.Ordinal);
        GroupTitle = groupTitle;
        HandoffCommand = new RelayCommand(() => owner.Handoff(this), () => !IsDone);
        ReviewCommand = new AsyncRelayCommand(ct => owner.ReviewAsync(this, ct), () => CanReview && owner.IsReviewingAny != true);
        OpenReviewCommand = new RelayCommand(owner.OpenReview);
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

    /// <summary>True for a synthetic row representing a branch commit no step owns.</summary>
    public bool IsAdopted { get; }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    public TodoStatus Status => status;

    public bool IsDone => status == TodoStatus.Done;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPending => status == TodoStatus.Pending;

    /// <summary>The accessible name of the row's status icon ("not started", "in progress", "done").</summary>
    public string StatusName => Loc.Instance[TodoRowViewModel.StatusKey(status)];

    // ---------------------------------------------------------------- the group shape

    /// <summary>How many of the group's steps are done, and how many it has; both zero for a step row.</summary>
    public int Done => done;

    public int Total => total;

    /// <summary>"2/4" (or "3 commits" for the adopted section): the count a group row shows at the right end of its title.</summary>
    public string ProgressText => isAdoptedSection
        ? PlanStrings.PlanAdoptedCount(adoptedCount)
        : total == 0 ? string.Empty : InspectorStrings.TodoProgress(done, total);

    public bool HasProgress => isAdoptedSection ? adoptedCount > 0 : total > 0;

    internal int AdoptedCount => adoptedCount;

    internal bool IsAdoptedSection => isAdoptedSection;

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
    /// True while the row offers "review this step": a done or in-progress step with a reviewable change set (a commit or
    /// changed-path artifact). A step that changed nothing has nothing to show a reviewer and is not counted as awaiting review.
    /// </summary>
    public bool CanReview =>
        IsStepRow && Id is { Length: > 0 } && (IsDone || IsInProgress) && Source is { HasReviewableChange: true };

    /// <summary>True when the row is a reviewable planned step or adopted commit.</summary>
    public bool IsReviewable => IsStepRow && CanReview;

    /// <summary>True while a review of this row is in flight (or queued behind the plan gate).</summary>
    public bool IsReviewing
    {
        get => isReviewing;
        private set
        {
            if (!Set(ref isReviewing, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsChangesRequested));
            OnPropertyChanged(nameof(NeedsFix));
            OnPropertyChanged(nameof(NeedsFixText));
            OnPropertyChanged(nameof(ReviewText));
            OnPropertyChanged(nameof(HasReview));
            OnPropertyChanged(nameof(IsReviewSettled));
            OnPropertyChanged(nameof(NeedsReview));
            OnPropertyChanged(nameof(HasResults));
            ReviewCommand?.NotifyCanExecuteChanged();
        }
    }

    /// <summary>True while the last review asked for changes and no review is currently reading the step.</summary>
    public bool IsChangesRequested => review?.Record.Verdict == ReviewVerdict.RequestChanges && !IsReviewing;

    public bool NeedsFix => IsChangesRequested;

    /// <summary>"Needs a fix" or "Needs a fix — 2": the title-row warning opening the Review panel.</summary>
    public string NeedsFixText => openBlocking > 0
        ? PlanStrings.PlanItemNeedsFixCount(openBlocking)
        : PlanStrings.PlanItemNeedsFix;

    /// <summary>True when the step is approved at its latest commit: no open revision delta remains.</summary>
    public bool IsReviewSettled =>
        IsReviewable && review?.Record.Verdict == ReviewVerdict.Approve && unreviewedShas.Count == 0;

    /// <summary>True for a reviewable row that is not approved at its latest commit (including one being reviewed).</summary>
    public bool NeedsReview => IsReviewable && !IsReviewSettled;

    /// <summary>Commit shas of this step not yet covered by its review watermark.</summary>
    public IReadOnlyList<string> UnreviewedShas => unreviewedShas;

    /// <summary>The step's commits in chronological order, each marked unreviewed/current for the revisions block.</summary>
    public IReadOnlyList<PlanRevisionViewModel> Revisions => revisions;

    public bool HasRevisions => revisions.Count > 1;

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

    /// <summary>Opens the Review panel where the findings are.</summary>
    public RelayCommand? OpenReviewCommand { get; }

    /// <summary>
    /// "Review: approved · 2 open findings" - the step's last review verdict (and the rounds of changes it took) and how many
    /// open reviewer findings still hold the step back; empty only when there is neither.
    /// </summary>
    public string ReviewText => IsReviewing
        ? PlanStrings.PlanItemChecking
        : PlanStrings.ReviewLine(review?.Record.Verdict, review is { } entry ? entry.Rounds : 0, openBlocking);

    /// <summary>True when the receipt has a review line to show, verdict, open findings or an in-flight review.</summary>
    public bool HasReview => ReviewText.Length > 0;

    /// <summary>Sets the step's last review verdict from the review ledger; null when it was never reviewed.</summary>
    internal void SetReview(StepReviewEntry? entry)
    {
        review = entry;
        RecalculateRevisions();
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(HasReview));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsChangesRequested));
        OnPropertyChanged(nameof(NeedsFix));
        OnPropertyChanged(nameof(NeedsFixText));
        OnPropertyChanged(nameof(IsReviewSettled));
        OnPropertyChanged(nameof(NeedsReview));
    }

    /// <summary>Sets whether a review of this step is currently in flight.</summary>
    internal void SetReviewing(bool value) => IsReviewing = value;

    /// <summary>
    /// Sets how many open reviewer findings the step still has, read from the review store in the same pass as the verdicts: the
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
        OnPropertyChanged(nameof(NeedsFixText));
    }

    internal void Expand()
    {
        expandedByUser = true;
        IsExpanded = true;
    }

    private void RecalculateRevisions()
    {
        var commits = Source?.AllCommitIds() ?? [];
        var record = review?.Record;
        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (record is not null)
        {
            if (record.ReviewedShas is { Count: > 0 } shas)
            {
                foreach (var sha in shas)
                {
                    reviewed.Add(sha);
                }
            }
            else if (!string.IsNullOrWhiteSpace(record.CommitId))
            {
                reviewed.Add(record.CommitId);
            }
        }

        var unreviewed = new List<string>();
        if (record is not null)
        {
            foreach (var sha in commits)
            {
                if (!reviewed.Contains(sha))
                {
                    unreviewed.Add(sha);
                }
            }
        }

        var updated = new List<PlanRevisionViewModel>(commits.Count);
        for (var index = 0; index < commits.Count; index++)
        {
            var sha = commits[index];
            updated.Add(new PlanRevisionViewModel(index + 1, sha, unreviewed.Contains(sha), index == commits.Count - 1));
        }

        if (!unreviewed.SequenceEqual(unreviewedShas, StringComparer.Ordinal))
        {
            unreviewedShas = unreviewed;
            OnPropertyChanged(nameof(UnreviewedShas));
        }

        if (!updated.SequenceEqual(revisions))
        {
            revisions = updated;
            OnPropertyChanged(nameof(Revisions));
            OnPropertyChanged(nameof(HasRevisions));
        }

        OnPropertyChanged(nameof(IsReviewSettled));
        OnPropertyChanged(nameof(NeedsReview));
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

    internal void UpdateAdoptedSection(string newTitle, int count)
    {
        Title = newTitle;
        if (adoptedCount != count)
        {
            adoptedCount = count;
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(HasProgress));
        }
    }

    /// <summary>Patches a step row from a fresh read of its item, raising a notification only for what actually changed.</summary>
    internal void UpdateStep(TodoItem item, bool next)
    {
        Source = item;
        RecalculateRevisions();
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
        OnPropertyChanged(nameof(NeedsFixText));
        OnPropertyChanged(nameof(ToggleName));
        OnPropertyChanged(nameof(CommitLine));
        OnPropertyChanged(nameof(FilesText));
        foreach (var revision in revisions)
        {
            revision.RefreshTexts();
        }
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
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(StatusName));
        OnPropertyChanged(nameof(CanHandoff));
        OnPropertyChanged(nameof(CanReview));
        HandoffCommand?.NotifyCanExecuteChanged();
        ReviewCommand?.NotifyCanExecuteChanged();
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>One commit of a step's revision list as the expanded receipt shows it.</summary>
internal sealed class PlanRevisionViewModel(int position, string sha, bool isUnreviewed, bool isCurrent) : NotifyingObject
{
    public int Position { get; } = position;

    public string Sha { get; } = sha;

    public string ShortSha { get; } = sha.Length > PlanRowViewModel.ShortCommitLength ? sha[..PlanRowViewModel.ShortCommitLength] : sha;

    public string OrdinalText { get; } = "#" + position.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool IsUnreviewed { get; } = isUnreviewed;

    public bool IsCurrent { get; } = isCurrent;

    public string UnreviewedLabel => PlanStrings.PlanRevisionsUnreviewed;

    public string CurrentLabel => PlanStrings.PlanRevisionsCurrent;

    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(UnreviewedLabel));
        OnPropertyChanged(nameof(CurrentLabel));
    }
}
