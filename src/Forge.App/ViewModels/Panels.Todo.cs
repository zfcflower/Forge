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

// ---------------------------------------------------------------- todo

/// <summary>
/// One row of the TODO panel: a loose item of the session queue, or a step of a group. The row shows the outcome of its step
/// commit below the title (the short sha once committed, or the failure reason with a "Retry commit" button) and marks an item
/// the user queued with an outline user icon.
/// <para>A row is patched in place when the store changes - its status, title, layer and commit outcome are re-read into the
/// object that is already on screen - so a status the agent writes appears on that row at the next read instead of waiting for
/// the panel to be rebuilt or reopened.</para>
/// <para>Only an item the user added carries a delete button: a step of the plan is the agent's to finish or correct, and a
/// click in the panel must not be able to throw one away. Nothing here writes the status either - the agent's <c>todo</c> tool
/// is the only writer, so the panel cannot tick a row done and a tick never commits a step.</para>
/// </summary>
internal sealed class TodoRowViewModel : NotifyingObject
{
    /// <summary>Length of the commit id shown on the row.</summary>
    internal const int ShortCommitLength = 7;

    private readonly TodoListViewModel owner;
    private string title = string.Empty;
    private TodoStatus status;
    private int order;
    private string? groupId;
    private string? commitId;
    private string? commitError;
    private bool isReadOnly;

    /// <param name="owner">The panel the row acts on (delete, retry).</param>
    /// <param name="item">The stored item the row mirrors; a refresh patches the row from a fresh read.</param>
    /// <param name="readOnly">True for a row of the panel's done section, which is a record and not an editor.</param>
    public TodoRowViewModel(TodoListViewModel owner, TodoItem item, bool readOnly = false)
    {
        this.owner = owner;
        Id = item.Id;
        Origin = item.Origin;

        // The commands come first: patching the row notifies them (a row that moves into the done section cannot be deleted).
        RetryCommitCommand = new AsyncRelayCommand(
            ct => owner.RetryCommitAsync(Id, ct),
            () => HasCommitError,
            owner.ReportFailure);
        RemoveCommand = new AsyncRelayCommand(
            ct => owner.RemoveAsync(this, ct),
            () => CanRemove,
            owner.ReportFailure);
        Apply(item, readOnly);
    }

    /// <summary>The stored item's id: what the agent's <c>todo</c> call needs to find the row.</summary>
    public string Id { get; }

    /// <summary>The group this row is a step of, or null for a loose item of the session queue (both are a layer of their own).</summary>
    public string? GroupId
    {
        get => groupId;
        private set => Set(ref groupId, value);
    }

    /// <summary>Dense, zero-based position inside the row's own layer (the loose queue, or one group).</summary>
    public int Order
    {
        get => order;
        private set => Set(ref order, value);
    }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    public TodoStatus Status
    {
        get => status;
        private set
        {
            if (!Set(ref status, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsInProgress));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(StatusName));
        }
    }

    /// <summary>Who added the item; it decides whether the panel may delete it, and never changes.</summary>
    public TodoOrigin Origin { get; }

    public bool IsDone => status == TodoStatus.Done;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPending => status == TodoStatus.Pending;

    /// <summary>True for an item the user queued in the panel, which shows the outline user mark at its right end.</summary>
    public bool IsUserAdded => Origin == TodoOrigin.User;

    /// <summary>True for a row of the done section: it has no delete button, the section is a record of what happened.</summary>
    public bool IsReadOnly
    {
        get => isReadOnly;
        private set
        {
            if (SetAndNotify(ref isReadOnly, value, nameof(CanRemove)))
            {
                RemoveCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>True only for a live item the user added: the plan's items are the agent's to remove, this panel's are the user's.</summary>
    public bool CanRemove => !isReadOnly && IsUserAdded;

    /// <summary>The accessible name of the row's status icon ("not started", "in progress", "paused", "done").</summary>
    public string StatusName => Loc.Instance[StatusKey(Status)];

    /// <summary>The full commit id of the step, or null when the step has no commit.</summary>
    public string? CommitId
    {
        get => commitId;
        private set
        {
            if (SetAndNotify(ref commitId, value, nameof(HasCommitId)) | SetDetail())
            {
                OnPropertyChanged(nameof(CommitShort));
            }
        }
    }

    /// <summary>The first <see cref="ShortCommitLength"/> characters of <see cref="CommitId"/>; empty when there is none.</summary>
    public string CommitShort => commitId is null ? string.Empty : commitId[..Math.Min(ShortCommitLength, commitId.Length)];

    public bool HasCommitId => commitId is not null;

    /// <summary>Why the step commit failed (git's message, English), or null.</summary>
    public string? CommitError
    {
        get => commitError;
        private set
        {
            if (SetAndNotify(ref commitError, value, nameof(HasCommitError)) | SetDetail())
            {
                RetryCommitCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasCommitError => commitError is not null;

    /// <summary>The row's second line: the short sha of the step's commit, or the failure that has to be dealt with.</summary>
    public bool HasDetailLine => HasCommitId || HasCommitError;

    /// <summary>Commits the step again (the failure was a hook, a rebase in progress, a detached HEAD, ...).</summary>
    public AsyncRelayCommand RetryCommitCommand { get; }

    /// <summary>Deletes the row; only a row of a user-added item offers it.</summary>
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>The table key of one status, shared by a row and the group it belongs to.</summary>
    internal static string StatusKey(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => InspectorStrings.Keys.TodoStatusInProgress,
        TodoStatus.Done => InspectorStrings.Keys.TodoStatusDone,
        _ => InspectorStrings.Keys.TodoStatusPending,
    };

    /// <summary>Patches the row from a fresh read of its item, raising a notification only for what actually changed.</summary>
    internal void Apply(TodoItem item, bool readOnly)
    {
        GroupId = item.GroupId;
        Order = item.Order;
        Title = item.Title;
        CommitId = string.IsNullOrEmpty(item.CommitId) ? null : item.CommitId;
        CommitError = string.IsNullOrWhiteSpace(item.CommitError) ? null : item.CommitError;
        IsReadOnly = readOnly;
        Status = item.Status;
    }

    /// <summary>Re-reads the texts that follow the interface language (the panel calls this on a language switch).</summary>
    internal void RefreshTexts() => OnPropertyChanged(nameof(StatusName));

    /// <summary>Raises the detail line's own notification; true so the callers can use it as a short-circuit operand.</summary>
    private bool SetDetail()
    {
        OnPropertyChanged(nameof(HasDetailLine));
        return true;
    }
}

/// <summary>
/// One group of the session's plan: a title, its steps and the progress the steps add up to. The status is derived from the
/// steps and never stored - all done, one in progress, one paused, else pending (an empty group is pending). A group carries
/// no actions of its own: no delete button and no chevron while it is unfinished, because an unfinished plan stays open. A
/// finished group folds to a single row in the done section and opens again from there.
/// </summary>
internal sealed class TodoGroupViewModel : NotifyingObject
{
    private readonly TodoListViewModel owner;
    private string title = string.Empty;
    private int order;
    private TodoStatus status;
    private bool isReadOnly;
    private bool isExpanded;
    private int doneCount;

    /// <param name="owner">The panel its step rows act on.</param>
    /// <param name="group">The stored group the row mirrors.</param>
    /// <param name="readOnly">True when the group is finished and sits in the done section.</param>
    public TodoGroupViewModel(TodoListViewModel owner, TodoGroup group, bool readOnly)
    {
        this.owner = owner;
        Id = group.Id;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        Apply(group, readOnly);
        Recompute();
    }

    public string Id { get; }

    /// <summary>The panel the group's rows belong to, for the rows the panel creates while patching.</summary>
    internal TodoListViewModel Owner => owner;

    /// <summary>Dense, zero-based position across the session's groups.</summary>
    public int Order
    {
        get => order;
        private set => Set(ref order, value);
    }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    /// <summary>The group's steps, in their own layer order; the panel patches this list in place.</summary>
    public ObservableCollection<TodoRowViewModel> Entries { get; } = [];

    /// <summary>What the steps add up to, recomputed from <see cref="Entries"/> after every patch.</summary>
    public TodoStatus Status
    {
        get => status;
        private set
        {
            if (!Set(ref status, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsInProgress));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(StatusName));
        }
    }

    public bool IsDone => status == TodoStatus.Done;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPending => status == TodoStatus.Pending;

    public int TotalCount => Entries.Count;

    public int DoneCount => doneCount;

    /// <summary>"1/3": how many of the group's steps are done, out of all of them.</summary>
    public string Progress => InspectorStrings.TodoProgress(DoneCount, TotalCount);

    /// <summary>"4 个步骤" / "4 steps": the count a folded group shows in the done section.</summary>
    public string StepsText => InspectorStrings.TodoGroupStepsText(TotalCount).Resolve();

    /// <summary>The accessible name of the group's status icon (its derived status).</summary>
    public string StatusName => Loc.Instance[TodoRowViewModel.StatusKey(Status)];

    /// <summary>"展开" / "收起": what the done section's fold row does next.</summary>
    public string ToggleName => IsExpanded ? InspectorStrings.TodoCollapse : InspectorStrings.TodoExpand;

    /// <summary>True for a group of the done section, folded to one row.</summary>
    public bool IsReadOnly => isReadOnly;

    /// <summary>Open in the done section (a finished group is folded by default); an unfinished group is always open.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set => SetAndNotify(ref isExpanded, value, nameof(ToggleName));
    }

    public RelayCommand ToggleCommand { get; }

    /// <summary>Patches the group from a fresh read; a group that just finished folds itself back to its one row.</summary>
    internal void Apply(TodoGroup group, bool readOnly)
    {
        Title = group.Title;
        Order = group.Order;
        if (isReadOnly != readOnly)
        {
            isReadOnly = readOnly;
            IsExpanded = false;
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    /// <summary>Re-reads the status and the counts its steps add up to, after the panel patched <see cref="Entries"/>.</summary>
    internal void Recompute()
    {
        var done = 0;
        for (var i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].IsDone)
            {
                done++;
            }
        }

        doneCount = done;
        Status = TodoStatusRule.Derive(Entries, static step => step.Status);
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(DoneCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StepsText));
    }

    /// <summary>Re-reads the texts that follow the interface language (the panel calls this on a language switch).</summary>
    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StepsText));
        OnPropertyChanged(nameof(StatusName));
        OnPropertyChanged(nameof(ToggleName));
        foreach (var entry in Entries)
        {
            entry.RefreshTexts();
        }
    }
}

/// <summary>
/// The TODO panel of the active session: the pinned queue row on top, then the unfinished groups with their steps, the loose
/// queue, and last the done section (finished groups folded, then finished loose items). The agent's <c>todo</c> tool is the
/// only writer of the status; the panel queues an item, deletes an item the user added, retries a failed step commit, and
/// opens the plan overlay.
/// <para>A store change never rebuilds the panel: it coalesces into one read (a change arriving while a read runs schedules
/// one follow-up read instead of a second one), and the read patches the rows it already holds, so a status the agent writes
/// lands on the row on screen and neither the scroll position nor the row under the pointer is lost.</para>
/// <para>Adding an item also starts the work: while the session runs nothing and has nothing queued, the new item is handed to
/// the agent as a message, and deleting that item while it is being worked on stops the turn.</para>
/// </summary>
internal sealed class TodoListViewModel : ObservableObject, IDisposable
{
    private readonly ITodoStore store;
    private readonly IStepCommitter? committer;
    private readonly ITodoPanelHost? host;
    private string sessionId = string.Empty;
    private string newTitle = string.Empty;
    private LocText statusText = InspectorStrings.TodoNoSessionText();
    private bool statusIsFailure;
    private bool statusIsReport;
    private bool statusIsReadFailure;
    private bool refreshing;
    private bool refreshQueued;
    private bool disposed;
    private Task refreshTask = Task.CompletedTask;

    /// <summary>The item whose hand-off is what the running turn is working on; null when the panel started nothing.</summary>
    private string? workItemId;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <param name="store">The checklist the panel reads and edits.</param>
    /// <param name="committer">
    /// Commits a step again when its row's "Retry commit" button runs; null means the panel only reads and
    /// edits the checklist. The agent's own updates commit inside Core, never through here.
    /// </param>
    /// <param name="host">
    /// The shell seam: the plan overlay's entry, and the hand-off to the agent a newly queued item triggers. Null leaves the
    /// panel a plain checklist (no plan button, nothing started) - what a window-less composition and the tests get.
    /// </param>
    public TodoListViewModel(ITodoStore store, IStepCommitter? committer = null, ITodoPanelHost? host = null)
    {
        this.store = store;
        this.committer = committer;
        this.host = host;
        AddCommand = new AsyncRelayCommand(
            ct => AddAsync(ct),
            () => sessionId.Length > 0 && !string.IsNullOrWhiteSpace(newTitle),
            exception => SetStatus(LocText.Literal(exception.Message), failure: true));
        OpenPlanCommand = new RelayCommand(() => host?.OpenPlan(), () => host is not null && sessionId.Length > 0);
        store.Changed += OnStoreChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The unfinished groups, in group order; each one carries its steps.</summary>
    public ObservableCollection<TodoGroupViewModel> Groups { get; } = [];

    /// <summary>The unfinished loose items of the session queue, in queue order.</summary>
    public ObservableCollection<TodoRowViewModel> Loose { get; } = [];

    /// <summary>The finished groups, in group order; each is folded to one row and opens on demand.</summary>
    public ObservableCollection<TodoGroupViewModel> DoneGroups { get; } = [];

    /// <summary>The finished loose items, in queue order.</summary>
    public ObservableCollection<TodoRowViewModel> DoneLoose { get; } = [];

    public AsyncRelayCommand AddCommand { get; }

    /// <summary>Opens the plan overlay of this session: the plan button at the head of the panel's input row.</summary>
    public RelayCommand OpenPlanCommand { get; }

    public string SessionId => sessionId;

    public string NewTitle
    {
        get => newTitle;
        set
        {
            if (Set(ref newTitle, value))
            {
                AddCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Why there is nothing to show, a store failure, or what happened to the last hand-off; empty when there is nothing to say.</summary>
    public string StatusText => statusText.Resolve();

    /// <summary>Only "nothing to show", failures and hand-off reports get a line; a panel with rows shows none of its own.</summary>
    public bool HasStatus => StatusText.Length > 0;

    /// <summary>True when the status line reports a failure (the view draws it in the danger colour).</summary>
    public bool StatusIsFailure => statusIsFailure;

    /// <summary>True when the done section has anything in it.</summary>
    public bool HasDone => DoneGroups.Count > 0 || DoneLoose.Count > 0;

    /// <summary>True when the session has no group, no loose item and nothing done.</summary>
    public bool IsEmpty => Groups.Count == 0 && Loose.Count == 0 && !HasDone;

    public void Attach(string? newSessionId)
    {
        var next = newSessionId ?? string.Empty;
        if (string.Equals(sessionId, next, StringComparison.Ordinal))
        {
            return;
        }

        sessionId = next;
        workItemId = null;
        ClearLists();
        SetInformation(next.Length == 0 ? InspectorStrings.TodoNoSessionText() : default);
        AddCommand.NotifyCanExecuteChanged();
        OpenPlanCommand.NotifyCanExecuteChanged();
        _ = RefreshAsync(CancellationToken.None);
    }

    /// <summary>
    /// Reads the session's items and groups (one read each) and patches the panel from them. A change that arrives while the
    /// read runs schedules exactly one follow-up read, so a burst of writes settles into the newest state instead of queueing a
    /// read per write; a failure lands in the status line and never leaves the panel silently stale.
    /// </summary>
    public Task RefreshAsync(CancellationToken ct)
    {
        if (disposed)
        {
            return Task.CompletedTask;
        }

        if (refreshing)
        {
            // One follow-up read, not a read per change: the caller waits for the run that already covers its change.
            refreshQueued = true;
            return refreshTask;
        }

        refreshing = true;
        refreshTask = RefreshLoopAsync(ct);
        return refreshTask;
    }

    /// <summary>The read loop behind <see cref="RefreshAsync"/>: one read now, plus one more if a change arrived meanwhile.</summary>
    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        try
        {
            do
            {
                refreshQueued = false;
                await LoadAsync(ct).ConfigureAwait(true);
            }
            while (refreshQueued && !disposed);
        }
        finally
        {
            refreshing = false;
        }
    }

    /// <summary>
    /// Clears the tracked work item when that session's turn ends so deleting an old loose item later cannot stop an unrelated turn.
    /// </summary>
    public void NotifyTurnCompleted(string completedSessionId)
    {
        if (string.Equals(sessionId, completedSessionId, StringComparison.Ordinal))
        {
            workItemId = null;
        }
    }

    /// <summary>
    /// The "Retry commit" button: reads the item again (the agent may have changed its summary or committed meanwhile),
    /// and commits it while it is done or still carries a failed commit to retry (a gated step whose commit failed stays
    /// in_progress with its CommitError set). Runs on the thread pool; the awaiting command stays disabled until it ends.
    /// </summary>
    internal Task RetryCommitAsync(string id, CancellationToken ct)
    {
        var owningSession = sessionId;
        if (committer is null || owningSession.Length == 0)
        {
            return Task.CompletedTask;
        }

        return BackgroundRead.RunAsync(
            async token =>
            {
                var items = await store.ListAsync(owningSession, token).ConfigureAwait(false);
                var item = items.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
                if (item is { Status: TodoStatus.Done } or { CommitError: not null })
                {
                    await committer.CommitStepAsync(item, token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>Shows an unexpected failure of a row command in the panel's status line.</summary>
    internal void ReportFailure(Exception exception) => SetStatus(LocText.Literal(exception.Message), failure: true);

    /// <summary>
    /// Deletes a row the user added. Deleting the item the panel handed to the agent while that turn is still running stops the
    /// turn: the work the user just took back must not keep going. A plan item is never deleted here - its row offers no button,
    /// and the guard keeps a command that outlived its row from taking one out.
    /// </summary>
    internal async Task RemoveAsync(TodoRowViewModel row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.CanRemove)
        {
            return;
        }

        // The stop comes first: the turn must not keep working on an item that is already on its way out of the checklist.
        if (string.Equals(workItemId, row.Id, StringComparison.Ordinal))
        {
            workItemId = null;
            if (host is { IsRunning: true } running)
            {
                running.StopTurn();
                SetStatus(InspectorStrings.TodoStoppedText(row.Title));
            }
        }

        try
        {
            var id = row.Id;
            await BackgroundRead.RunAsync(token => store.RemoveAsync(id, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            SetStatus(LocText.Literal(exception.Message), failure: true);
        }
    }

    /// <summary>
    /// Queues a loose item for the agent, then offers it to the agent when nothing is running and nothing is queued: a todo the
    /// user added would otherwise sit there until the user also typed a message. The agent promotes the item into a group when
    /// it takes the work on.
    /// </summary>
    internal async Task AddAsync(CancellationToken ct)
    {
        var title = newTitle.Trim();
        if (title.Length == 0 || sessionId.Length == 0)
        {
            return;
        }

        NewTitle = string.Empty;
        var id = sessionId;
        var added = await BackgroundRead
            .RunAsync(token => store.AddAsync(new TodoAddRequest(id, title, Origin: TodoOrigin.User), token), ct)
            .ConfigureAwait(true);
        OfferToAgent(added);
    }

    /// <summary>
    /// Hands a freshly added item to the agent when the session is idle and its queue is empty - the case where nobody would
    /// pick the item up. The message is the user's, so it appears in the transcript and can be stopped like any other turn.
    /// </summary>
    private void OfferToAgent(TodoItem item)
    {
        if (host is not { IsRunning: false, HasQueuedWork: false } current)
        {
            return;
        }

        var outcome = current.HandoffToAgent(TodoPrompts.WorkItemPrompt(item.Title, item.Id));
        switch (outcome)
        {
            case AgentHandoff.Sent:
                workItemId = item.Id;
                SetStatus(InspectorStrings.TodoHandoffSentText(item.Title));
                break;
            case AgentHandoff.Queued:
                workItemId = item.Id;
                SetStatus(InspectorStrings.TodoHandoffQueuedText(item.Title));
                break;
            case AgentHandoff.BlockedByDraft:
                SetStatus(InspectorStrings.TodoHandoffBlockedText(), failure: true);
                break;
            default:
                SetStatus(InspectorStrings.TodoHandoffUnavailableText(), failure: true);
                break;
        }
    }

    /// <summary>One read of the checklist; a failure is reported instead of leaving the previous rows in place unannounced.</summary>
    private async Task LoadAsync(CancellationToken ct)
    {
        if (sessionId.Length == 0)
        {
            SetInformation(InspectorStrings.TodoNoSessionText());
            ClearLists();
            return;
        }

        try
        {
            var id = sessionId;
            var items = await BackgroundRead.RunAsync(token => store.ListAsync(id, token), ct).ConfigureAwait(true);
            IReadOnlyList<TodoGroup> groups = store is ITodoGroupStore groupStore
                ? await BackgroundRead.RunAsync(token => groupStore.ListGroupsAsync(id, token), ct).ConfigureAwait(true)
                : [];
            if (disposed)
            {
                return;
            }

            Apply(items, groups);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"could not read the TODO panel of session '{sessionId}': {exception.Message}");
            SetStatus(LocText.Literal(exception.Message), failure: true);
            statusIsReadFailure = true;
        }
    }

    /// <summary>
    /// Patches the panel to what the store returned: groups and rows keep the objects already on screen (by id), a row that
    /// changed layer - a step that finished, a group that finished, a promoted loose item - moves to its section, and the ones
    /// the store no longer holds leave. Sections are the same four collections the panel has always had.
    /// </summary>
    private void Apply(IReadOnlyList<TodoItem> items, IReadOnlyList<TodoGroup> groups)
    {
        var rows = new Dictionary<string, TodoRowViewModel>(StringComparer.Ordinal);
        var groupModels = new Dictionary<string, TodoGroupViewModel>(StringComparer.Ordinal);
        foreach (var group in Groups.Concat(DoneGroups))
        {
            groupModels[group.Id] = group;
            foreach (var row in group.Entries)
            {
                rows[row.Id] = row;
            }
        }

        foreach (var row in Loose.Concat(DoneLoose))
        {
            rows[row.Id] = row;
        }

        var stepsByGroup = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
        var loose = new List<TodoItem>();
        foreach (var item in items)
        {
            if (item.GroupId is { Length: > 0 } groupId)
            {
                if (!stepsByGroup.TryGetValue(groupId, out var steps))
                {
                    stepsByGroup[groupId] = steps = [];
                }

                steps.Add(item);
            }
            else
            {
                loose.Add(item);
            }
        }

        // Once the handed-off loose item is promoted, completed, or removed, it is no longer the active loose work item.
        if (workItemId is not null
            && !loose.Any(item => item.Status != TodoStatus.Done && string.Equals(item.Id, workItemId, StringComparison.Ordinal)))
        {
            workItemId = null;
        }

        var openGroups = new List<TodoGroupViewModel>();
        var finishedGroups = new List<TodoGroupViewModel>();
        foreach (var group in groups.OrderBy(static group => group.Order).ThenBy(static group => group.Id, StringComparer.Ordinal))
        {
            stepsByGroup.Remove(group.Id, out var steps);
            steps ??= [];
            SortLayer(steps);
            var finished = steps.Count > 0 && steps.All(static step => step.Status == TodoStatus.Done);
            if (!groupModels.TryGetValue(group.Id, out var model))
            {
                model = new TodoGroupViewModel(this, group, readOnly: finished);
                groupModels[group.Id] = model;
            }
            else
            {
                model.Apply(group, readOnly: finished);
            }

            SyncGroupSteps(model, steps, finished, rows);
            (finished ? finishedGroups : openGroups).Add(model);
        }

        // A step whose group the store no longer returns falls into the queue instead of vanishing (the plan panel's rule).
        foreach (var orphaned in stepsByGroup.Values)
        {
            loose.AddRange(orphaned);
        }

        SortLayer(loose);
        var openLoose = new List<TodoRowViewModel>();
        var doneLoose = new List<TodoRowViewModel>();
        foreach (var item in loose)
        {
            var done = item.Status == TodoStatus.Done;
            if (!rows.TryGetValue(item.Id, out var row))
            {
                row = new TodoRowViewModel(this, item, readOnly: done);
                rows[item.Id] = row;
            }
            else
            {
                row.Apply(item, readOnly: done);
            }

            (done ? doneLoose : openLoose).Add(row);
        }

        SyncSection(Groups, DoneGroups, openGroups);
        SyncSection(DoneGroups, Groups, finishedGroups);
        SyncSection(Loose, DoneLoose, openLoose);
        SyncSection(DoneLoose, Loose, doneLoose);

        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(IsEmpty));

        // A read that succeeds again retires the report of the one that failed; a hand-off or stop report stays.
        if (statusIsReadFailure || !statusIsReport)
        {
            SetInformation(IsEmpty ? InspectorStrings.TodoEmptyText() : default);
        }
    }

    /// <summary>Patches one group's steps in place, keeping the row objects it already holds.</summary>
    private static void SyncGroupSteps(
        TodoGroupViewModel group,
        IReadOnlyList<TodoItem> steps,
        bool readOnly,
        Dictionary<string, TodoRowViewModel> rows)
    {
        var desired = new List<TodoRowViewModel>(steps.Count);
        foreach (var step in steps)
        {
            if (!rows.TryGetValue(step.Id, out var row))
            {
                row = new TodoRowViewModel(group.Owner, step, readOnly);
                rows[step.Id] = row;
            }
            else
            {
                row.Apply(step, readOnly);
            }

            desired.Add(row);
        }

        Sync(group.Entries, desired);
        group.Recompute();
    }

    /// <summary>Moves the wanted models into <paramref name="primary"/>, in order, out of <paramref name="secondary"/>.</summary>
    private static void SyncSection(
        ObservableCollection<TodoGroupViewModel> primary,
        ObservableCollection<TodoGroupViewModel> secondary,
        IReadOnlyList<TodoGroupViewModel> desired)
    {
        foreach (var model in desired)
        {
            secondary.Remove(model);
        }

        Sync(primary, desired);
    }

    private static void SyncSection(
        ObservableCollection<TodoRowViewModel> primary,
        ObservableCollection<TodoRowViewModel> secondary,
        IReadOnlyList<TodoRowViewModel> desired)
    {
        foreach (var model in desired)
        {
            secondary.Remove(model);
        }

        Sync(primary, desired);
    }

    /// <summary>Brings one collection to exactly <paramref name="desired"/>, moving the items it already holds instead of replacing them.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            var item = desired[index];
            var current = target.IndexOf(item);
            if (current < 0)
            {
                target.Insert(index, item);
            }
            else if (current != index)
            {
                target.Move(current, index);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    /// <summary>One layer's order: the stored order, ties broken by id so a refresh never reorders two equal entries by chance.</summary>
    private static void SortLayer(List<TodoItem> items) =>
        items.Sort(static (left, right) =>
        {
            var byOrder = left.Order.CompareTo(right.Order);
            return byOrder != 0 ? byOrder : string.CompareOrdinal(left.Id, right.Id);
        });

    private void ClearLists()
    {
        Groups.Clear();
        Loose.Clear();
        DoneGroups.Clear();
        DoneLoose.Clear();
        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void OnStoreChanged(string changedSessionId)
    {
        if (disposed || !string.Equals(changedSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => _ = RefreshAsync(CancellationToken.None));
    }

    /// <summary>A line that says what the panel has to say about itself (nothing to show, a read failure, a hand-off).</summary>
    private void SetStatus(LocText value, bool failure = false)
    {
        statusText = value;
        statusIsFailure = failure;
        statusIsReport = true;
        statusIsReadFailure = false;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
    }

    /// <summary>The panel's own state, which a refresh recomputes: a report from a row command is not cleared by a later read.</summary>
    private void SetInformation(LocText value)
    {
        statusText = value;
        statusIsFailure = false;
        statusIsReport = false;
        statusIsReadFailure = false;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
    }

    /// <summary>The status line and the rows' derived texts are resolved when they are read; a language switch re-reads them.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the groups and rows are bound on
        // the thread that built the panel.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
        foreach (var group in Groups.Concat(DoneGroups))
        {
            group.RefreshTexts();
        }

        foreach (var row in Loose.Concat(DoneLoose))
        {
            row.RefreshTexts();
        }
    }

    /// <summary>Drops the store and language subscriptions; a panel that is gone must not be refreshed by either.</summary>
    public void Dispose()
    {
        disposed = true;
        store.Changed -= OnStoreChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }
}
