using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Tools;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly List<TodoGroupEntry> _todoGroups = [];
    private readonly Dictionary<string, TodoGroupEntry> _todoGroupById = new(StringComparer.Ordinal);
    private readonly List<TodoDisplayRow> _todoDisplayRows = [];
    private string _todoPanelStatusText = Loc.Instance["changes.noSession"];
    private bool _todoPanelStatusFailure;
    private bool _todoPanelStatusReport;
    private bool _todoPanelStatusReadFailure;
    private string? _todoHandoffWorkItemId;
    private string? _todoHandoffSessionId;
    private bool _todoReloadRunning;
    private bool _todoReloadQueued;
    private bool _todoInputHasText;
    private readonly HashSet<string> _cancelledPendingTodoIds = new(StringComparer.Ordinal);

    private bool _planOverlayOpen;
    private string _planSummaryText = string.Empty;
    private MarkdownDocument? _planSummaryDoc;
    private bool _planSummaryLoading;
    private DateTimeOffset? _planSummaryUpdatedAt;
    private string _planSummaryStampText = string.Empty;
    private bool _planRefreshing;
    private string _planStatusText = string.Empty;
    private bool _planStatusFailure;
    private bool _planStatusReadFailure;
    private readonly HashSet<string> _planExpandedStepIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _planTouchedStepIds = new(StringComparer.Ordinal);
    private readonly List<PlanRowItem> _planRows = [];
    private readonly Dictionary<string, StepReviewEntry> _planVerdicts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _planReviewingStepIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _planOpenFindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> _planStepFiles = new(StringComparer.Ordinal);
    private readonly List<AdoptedCommit> _planAdopted = [];
    private bool _planRowsDirty = true;
    private bool _planLoadRunning;
    private bool _planLoadQueued;
    private long _planLoadGeneration;
    private int _planReviewSettledCount;
    private int _planReviewTotalCount;
    private int _planNextActionCount;
    private int _planStepsHeaderCacheKey = -1;
    private string _planStepsHeaderCache = string.Empty;
    private int _planReviewHeaderCacheKey = -1;
    private string _planReviewHeaderCache = string.Empty;
    private int _planNextActionBannerCacheKey = -1;
    private string _planNextActionBannerCache = string.Empty;
    private Action<Ui<Command>, ForgePalette>? _planHeaderActionsCallback;
    private PlanRowItem? _planNextActionTarget;

    private sealed class PlanRowItem
    {
        public required bool IsGroup { get; init; }
        public TodoGroupEntry? Group { get; init; }
        public TodoEntry? Item { get; init; }
        public string StepElementId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string? GroupTitle { get; init; }
        public string Key { get; init; } = string.Empty;
        public int Done { get; init; }
        public int Total { get; init; }
        public bool InProgress { get; init; }
        public bool IsAdoptedSection { get; init; }
        public int AdoptedCount { get; init; }
        public string ProgressText { get; init; } = string.Empty;
        public bool IsNext { get; set; }
        public string ReviewText { get; set; } = string.Empty;
        public string FileCountText { get; set; } = string.Empty;
        public string CommitLine { get; set; } = string.Empty;
        public int OpenBlocking { get; set; }
        public bool IsReviewable { get; set; }
        public bool NeedsFix { get; set; }
        public string NeedsFixText { get; set; } = string.Empty;
        public bool IsReviewing { get; set; }
        public bool IsReviewSettled { get; set; }
        public int? FileCount { get; set; }
        public List<PlanRevisionItem> Revisions { get; set; } = [];
    }

    private sealed record PlanRevisionItem(
        string PositionText,
        string ShortSha,
        bool IsUnreviewed,
        bool IsCurrent);

    private static int CompareTodoOrder(int orderA, string idA, int orderB, string idB)
    {
        var byOrder = orderA.CompareTo(orderB);
        return byOrder != 0 ? byOrder : string.CompareOrdinal(idA, idB);
    }

    private static TodoEntry CreateTodoEntry(TodoItem t) => new()
    {
        Id = t.Id,
        Text = t.Title,
        Status = t.Status,
        Origin = t.Origin,
        GroupId = t.GroupId,
        Order = t.Order,
        CommitId = t.CommitId,
        CommitError = t.CommitError,
        CommitSubject = t.CommitSubject,
        Note = t.Note,
        Summary = t.Summary,
        SummaryPreview = PlanSummaryPreview(t.Summary),
        VerificationLines = SplitPlanVerification(t.Verification),
        Verification = t.Verification,
        AllCommitIds = t.AllCommitIds(),
        HasReviewableChange = t.HasReviewableChange,
    };

    private void ApplyLiveTodos(IReadOnlyList<TodoItem> todos, IReadOnlyList<TodoGroup> groups)
    {
        _todos.Clear();
        for (var i = 0; i < todos.Count; i++)
        {
            _todos.Add(CreateTodoEntry(todos[i]));
        }

        var expandedGroupIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _todoGroups.Count; i++)
        {
            if (_todoGroups[i].IsExpanded)
            {
                expandedGroupIds.Add(_todoGroups[i].Id);
            }
        }

        _todoGroups.Clear();
        _todoGroupById.Clear();
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var entry = new TodoGroupEntry
            {
                Id = g.Id,
                Title = g.Title,
                Order = g.Order,
                IsExpanded = expandedGroupIds.Contains(g.Id),
            };
            _todoGroups.Add(entry);
            _todoGroupById[g.Id] = entry;
        }

        _todoGroups.Sort(static (a, b) => CompareTodoOrder(a.Order, a.Id, b.Order, b.Id));
        RebuildTodoDisplayRows();
        UpdateTodoPanelStatusFromRows();
    }

    private static void SortTodoItems(List<TodoEntry> items)
    {
        items.Sort((a, b) => CompareTodoOrder(a.Order, a.Id, b.Order, b.Id));
    }

    private void RebuildTodoDisplayRows()
    {
        _planRowsDirty = true;
        _todoDisplayRows.Clear();
        var openGroups = new List<(TodoGroupEntry Group, List<TodoEntry> Steps)>();
        var doneGroups = new List<(TodoGroupEntry Group, List<TodoEntry> Steps)>();
        var looseOpen = new List<TodoEntry>();
        var looseDone = new List<TodoEntry>();

        var stepsByGroup = new Dictionary<string, List<TodoEntry>>(StringComparer.Ordinal);
        for (var i = 0; i < _todos.Count; i++)
        {
            var item = _todos[i];
            if (item.GroupId is { Length: > 0 } gid && _todoGroupById.ContainsKey(gid))
            {
                if (!stepsByGroup.TryGetValue(gid, out var list))
                {
                    list = [];
                    stepsByGroup[gid] = list;
                }

                list.Add(item);
            }
            else if (item.Status == TodoStatus.Done)
            {
                looseDone.Add(item);
            }
            else
            {
                looseOpen.Add(item);
            }
        }

        for (var i = 0; i < _todoGroups.Count; i++)
        {
            var group = _todoGroups[i];
            stepsByGroup.TryGetValue(group.Id, out var steps);
            steps ??= [];
            SortTodoItems(steps);
            var allDone = steps.Count > 0;
            for (var s = 0; s < steps.Count; s++)
            {
                if (steps[s].Status != TodoStatus.Done)
                {
                    allDone = false;
                    break;
                }
            }

            if (allDone)
            {
                doneGroups.Add((group, steps));
            }
            else
            {
                group.IsExpanded = false;
                openGroups.Add((group, steps));
            }
        }

        SortTodoItems(looseOpen);
        SortTodoItems(looseDone);

        for (var g = 0; g < openGroups.Count; g++)
        {
            var (group, steps) = openGroups[g];
            var done = 0;
            var inProgress = false;
            for (var s = 0; s < steps.Count; s++)
            {
                if (steps[s].Status == TodoStatus.Done)
                {
                    done++;
                }
                else if (steps[s].Status == TodoStatus.InProgress)
                {
                    inProgress = true;
                }
            }

            var groupDone = steps.Count > 0 && done == steps.Count;
            _todoDisplayRows.Add(new TodoDisplayRow
            {
                Kind = TodoRowKind.GroupHeader,
                Group = group,
                Id = "todo_group_" + group.Id,
                Title = group.Title,
                Meta = done.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/"
                    + steps.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                IsDone = groupDone,
                IsInProgress = !groupDone && inProgress,
            });

            for (var s = 0; s < steps.Count; s++)
            {
                var step = steps[s];
                _todoDisplayRows.Add(CreateTodoItemRow(TodoRowKind.GroupStep, step, showGuide: true, canRemove: step.IsUserAdded));
            }
        }

        for (var i = 0; i < looseOpen.Count; i++)
        {
            var item = looseOpen[i];
            _todoDisplayRows.Add(CreateTodoItemRow(TodoRowKind.Loose, item, showGuide: false, canRemove: item.IsUserAdded));
        }

        if (doneGroups.Count > 0 || looseDone.Count > 0)
        {
            _todoDisplayRows.Add(new TodoDisplayRow
            {
                Kind = TodoRowKind.DoneHeader,
                Id = "todo_done_header",
                Title = Loc.Instance["todo.doneSection"],
            });

            for (var g = 0; g < doneGroups.Count; g++)
            {
                var (group, steps) = doneGroups[g];
                _todoDisplayRows.Add(new TodoDisplayRow
                {
                    Kind = TodoRowKind.DoneGroup,
                    Group = group,
                    Id = "todo_done_group_" + group.Id,
                    Title = group.Title,
                    Meta = Loc.Instance.Format(
                        "todo.groupSteps",
                        steps.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    IsDone = true,
                });
                if (group.IsExpanded)
                {
                    for (var s = 0; s < steps.Count; s++)
                    {
                        _todoDisplayRows.Add(CreateTodoItemRow(TodoRowKind.DoneGroupStep, steps[s], showGuide: false, canRemove: false));
                    }
                }
            }

            for (var i = 0; i < looseDone.Count; i++)
            {
                _todoDisplayRows.Add(CreateTodoItemRow(TodoRowKind.DoneLoose, looseDone[i], showGuide: false, canRemove: false));
            }
        }
    }

    private static TodoDisplayRow CreateTodoItemRow(TodoRowKind kind, TodoEntry item, bool showGuide, bool canRemove)
    {
        var commitShort = item.CommitShort;
        var detail = string.IsNullOrEmpty(commitShort) ? string.Empty : commitShort;
        return new TodoDisplayRow
        {
            Kind = kind,
            Item = item,
            Id = item.Id,
            Title = item.Text,
            DetailText = detail,
            IsDone = item.Status == TodoStatus.Done,
            IsInProgress = item.Status == TodoStatus.InProgress,
            ShowGuide = showGuide,
            CanRemove = canRemove && item.Status != TodoStatus.Done && item.IsUserAdded,
            ShowUserMark = item.IsUserAdded,
            HasCommitError = !string.IsNullOrEmpty(item.CommitError),
        };
    }

    private void UpdateTodoPanelStatusFromRows()
    {
        if (_todoPanelStatusReadFailure || !_todoPanelStatusReport)
        {
            if (_activeLiveSession is null)
            {
                _todoPanelStatusText = Loc.Instance["changes.noSession"];
            }
            else if (_todoDisplayRows.Count == 0)
            {
                _todoPanelStatusText = Loc.Instance["todo.empty"];
            }
            else
            {
                _todoPanelStatusText = string.Empty;
            }

            _todoPanelStatusFailure = false;
            _todoPanelStatusReadFailure = false;
        }
    }

    private void SetTodoPanelStatus(string text, bool failure)
    {
        _todoPanelStatusText = text;
        _todoPanelStatusFailure = failure;
        _todoPanelStatusReport = true;
        _todoPanelStatusReadFailure = false;
    }

    private void SetTodoPanelInformation(string text)
    {
        _todoPanelStatusText = text;
        _todoPanelStatusFailure = false;
        _todoPanelStatusReport = false;
        _todoPanelStatusReadFailure = false;
    }

    private void ResetTodoPanelForSession()
    {
        _todos.Clear();
        _todoGroups.Clear();
        _todoGroupById.Clear();
        _todoDisplayRows.Clear();
        _cancelledPendingTodoIds.Clear();
        _todoHandoffWorkItemId = null;
        _todoHandoffSessionId = null;
        _todoPanelStatusText = string.Empty;
        _todoPanelStatusFailure = false;
        _todoPanelStatusReport = false;
        _todoPanelStatusReadFailure = false;
        _planOverlayOpen = false;
        _planExpandedStepIds.Clear();
        _planTouchedStepIds.Clear();
        _planSummaryText = string.Empty;
        _planSummaryDoc = null;
        _planSummaryUpdatedAt = null;
        _planSummaryStampText = string.Empty;
        _planSummaryLoading = false;
        _planRefreshing = false;
        _planStatusText = string.Empty;
        _planStatusFailure = false;
        _planStatusReadFailure = false;
        _planRows.Clear();
        _planRowsDirty = true;
        _planVerdicts.Clear();
        _planReviewingStepIds.Clear();
        _planOpenFindings.Clear();
        _planStepFiles.Clear();
        _planAdopted.Clear();
        _planReviewSettledCount = 0;
        _planReviewTotalCount = 0;
        _planNextActionCount = 0;
        _planStepsHeaderCacheKey = -1;
        _planReviewHeaderCacheKey = -1;
        _planNextActionBannerCacheKey = -1;
        _planNextActionTarget = null;
        _planLoadRunning = false;
        _planLoadQueued = false;
        Interlocked.Increment(ref _planLoadGeneration);
    }

    private static string PlanSummaryPreview(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return string.Empty;
        }

        foreach (var line in summary.Split('\n'))
        {
            var builder = new System.Text.StringBuilder(line.Length);
            var space = false;
            foreach (var ch in line)
            {
                if (char.IsWhiteSpace(ch))
                {
                    space = builder.Length > 0;
                    continue;
                }

                if (space)
                {
                    builder.Append(' ');
                    space = false;
                }

                builder.Append(ch);
            }

            var collapsed = builder.ToString();
            if (collapsed.Length > 0)
            {
                return collapsed.Length <= 180 ? collapsed : collapsed[..180].TrimEnd() + "…";
            }
        }

        return string.Empty;
    }

    private static string[] SplitPlanVerification(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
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

    private void NotifyTodoTurnCompleted(string sessionId)
    {
        if (string.Equals(_todoHandoffSessionId, sessionId, StringComparison.Ordinal))
        {
            _todoHandoffWorkItemId = null;
            _todoHandoffSessionId = null;
        }
    }

    private void OnBackendPlanReviewPendingChanged(string sessionId)
    {
        if (_activeLiveSession is null
            || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (_planOverlayOpen && string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
            {
                LoadPlanData();
            }
        });
    }

    private void OnBackendTodoChanged(string sessionId)
    {
        if (_activeLiveSession is null
            || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (_planOverlayOpen)
            {
                LoadPlanData();
            }
            else
            {
                RequestLiveTodoReload();
            }
        });
    }

    private void RequestLiveTodoReload()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            return;
        }

        if (_todoReloadRunning)
        {
            _todoReloadQueued = true;
            return;
        }

        _todoReloadRunning = true;
        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<TodoItem>? todos = null;
            IReadOnlyList<TodoGroup>? groups = null;
            string? error = null;
            try
            {
                todos = await _backend.LoadTodosAsync(sessionId).ConfigureAwait(false);
                groups = await _backend.LoadTodoGroupsAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                _todoReloadRunning = false;
                if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    if (error is not null)
                    {
                        SetTodoPanelStatus(error, true);
                        _todoPanelStatusReadFailure = true;
                    }
                    else if (todos is not null && groups is not null)
                    {
                        ApplyLiveTodos(todos, groups);
                    }
                }

                if (_todoReloadQueued)
                {
                    _todoReloadQueued = false;
                    RequestLiveTodoReload();
                }
            });
        });
    }

    [Command]
    private void TodoInputChanged()
    {
        _todoInputHasText = !string.IsNullOrWhiteSpace(_todoInlineEditor.Text.ToString());
    }

    private int NextLooseTodoOrder()
    {
        var max = -1;
        for (var i = 0; i < _todos.Count; i++)
        {
            var item = _todos[i];
            if (item.GroupId is null or { Length: 0 } && item.Order > max)
            {
                max = item.Order;
            }
        }

        return max + 1;
    }

    [Command]
    private void AddInlineTodo()
    {
        var text = _todoInlineEditor.Text.ToString().Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (_activeLiveSession is null)
        {
            return;
        }

        _todoInlineEditor.SetText(string.Empty);
        _todoInputHasText = false;
        Focus(TodoInlineInputId);

        if (_backend is null || _activeLiveSession is not { } liveSession)
        {
            return;
        }

        var sessionId = liveSession.Id;
        var pendingId = "td_pending_" + Interlocked.Increment(ref _todosSyncVersion).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var optimistic = new TodoEntry
        {
            Id = pendingId,
            Text = text,
            Status = TodoStatus.Pending,
            Origin = TodoOrigin.User,
            Order = NextLooseTodoOrder(),
        };
        _todos.Add(optimistic);
        _todoPanelStatusReport = false;
        RebuildTodoDisplayRows();
        UpdateTodoPanelStatusFromRows();

        _ = Task.Run(async () =>
        {
            TodoItem? added = null;
            IReadOnlyList<TodoItem>? todos = null;
            IReadOnlyList<TodoGroup>? groups = null;
            string? error = null;
            try
            {
                added = await _backend.AddTodoAsync(sessionId, text).ConfigureAwait(false);
                todos = await _backend.LoadTodosAsync(sessionId).ConfigureAwait(false);
                groups = await _backend.LoadTodoGroupsAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    _cancelledPendingTodoIds.Remove(pendingId);
                    return;
                }

                if (error is not null || added is null || todos is null || groups is null)
                {
                    _cancelledPendingTodoIds.Remove(pendingId);
                    _todos.Remove(optimistic);
                    RebuildTodoDisplayRows();
                    SetTodoPanelStatus(error ?? "添加任务失败", true);
                    return;
                }

                if (_cancelledPendingTodoIds.Remove(pendingId))
                {
                    var cancelledId = added.Id;
                    var remaining = new List<TodoItem>(todos.Count);
                    for (var i = 0; i < todos.Count; i++)
                    {
                        if (!string.Equals(todos[i].Id, cancelledId, StringComparison.Ordinal))
                        {
                            remaining.Add(todos[i]);
                        }
                    }

                    ApplyLiveTodos(remaining, groups);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _backend!.DeleteTodoAsync(sessionId, cancelledId).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Forge.Logging.ForgeLog.Warn("todo", $"deleting cancelled todo {cancelledId} failed: {ex.Message}");
                        }
                    });
                    return;
                }

                ApplyLiveTodos(todos, groups);
                OfferTodoToAgent(added);
            });
        });
    }

    private bool HasQueuedComposerWork() => _composerQueue.Count > 0;

    private void OfferTodoToAgent(TodoItem item)
    {
        if (_isRunning || HasQueuedComposerWork())
        {
            return;
        }

        if (_activeLiveSession is null || _activeLiveSessionReadOnly || _composerCompacting || _composerLocalCommandRunning
            || _pendingRevert is not null)
        {
            SetTodoPanelStatus(Loc.Instance["todo.handoff.unavailable"], true);
            return;
        }

        var hasDraft = !_composerEditor.Text.IsEmpty && !_composerEditor.Text.IsWhiteSpace();
        if (hasDraft || _attachments.Count > 0)
        {
            SetTodoPanelStatus(Loc.Instance["todo.handoff.blocked"], true);
            return;
        }

        var prompt = "The user queued a todo item: \"" + item.Title + "\" (id `" + item.Id + "`).\n"
            + "Read the plan with `todo_list`, then promote this item with `todo_promote` (if loose) and add its steps with `todo_add` (via `run_code` when active); complete the work and mark each step `done` with `todo_update` including its summary and verification.";
        _todoHandoffWorkItemId = item.Id;
        _todoHandoffSessionId = _activeLiveSession?.Id;
        DispatchPrompt(prompt);
        SetTodoPanelStatus("已交给 Agent：" + item.Title, false);
    }

    [Command]
    private void RemoveTodo(string todoId)
    {
        if (string.IsNullOrEmpty(todoId))
        {
            return;
        }

        var index = -1;
        for (var i = 0; i < _todos.Count; i++)
        {
            if (string.Equals(_todos[i].Id, todoId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        var entry = _todos[index];
        if (entry.Status == TodoStatus.Done || !entry.IsUserAdded)
        {
            return;
        }

        var wasHandedOff = string.Equals(_todoHandoffWorkItemId, todoId, StringComparison.Ordinal);
        if (wasHandedOff)
        {
            _todoHandoffWorkItemId = null;
            _todoHandoffSessionId = null;
        }

        _todos.RemoveAt(index);
        RebuildTodoDisplayRows();

        if (wasHandedOff && _isRunning)
        {
            ComposerStop();
            SetTodoPanelStatus("已停下当前回合：「" + entry.Text + "」被删除了。", false);
        }

        if (_backend is null || _activeLiveSession is not { } liveSession
            || todoId.StartsWith("td_pending_", StringComparison.Ordinal))
        {
            if (todoId.StartsWith("td_pending_", StringComparison.Ordinal))
            {
                _cancelledPendingTodoIds.Add(todoId);
            }

            UpdateTodoPanelStatusFromRows();
            return;
        }

        var sessionId = liveSession.Id;
        var restoreEntry = entry;
        _ = Task.Run(async () =>
        {
            string? error = null;
            try
            {
                await _backend.DeleteTodoAsync(sessionId, todoId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error is null)
            {
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        RequestLiveTodoReload();
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    _todos.Add(restoreEntry);
                    RebuildTodoDisplayRows();
                    SetTodoPanelStatus(error, true);
                }
            });
        });
    }

    [Command]
    private void ToggleTodoDoneGroup(string groupId)
    {
        if (_todoGroupById.TryGetValue(groupId, out var group))
        {
            group.IsExpanded = !group.IsExpanded;
            RebuildTodoDisplayRows();
        }
    }

    [Command]
    private void RetryTodoCommit(string todoId)
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            SetTodoPanelStatus("当前环境无法重试提交。", true);
            return;
        }

        var sessionId = session.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.RetryTodoCommitAsync(sessionId, todoId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        SetTodoPanelStatus(ex.Message, true);
                    }
                });
            }
        });
    }

    [Command]
    private void TogglePlanOverlay()
    {
        if (_planOverlayOpen)
        {
            _planOverlayOpen = false;
            return;
        }

        if (_activeLiveSession is null)
        {
            return;
        }

        _planOverlayOpen = true;
        _planExpandedStepIds.Clear();
        _planTouchedStepIds.Clear();
        _planStatusText = string.Empty;
        _planStatusFailure = false;
        _planStatusReadFailure = false;
        _planRowsDirty = true;
        LoadPlanData();
    }

    [Command]
    private void RefreshPlan() => LoadPlanData();

    private void SetPlanStatus(string text, bool failure, bool readFailure = false)
    {
        _planStatusText = text;
        _planStatusFailure = failure;
        _planStatusReadFailure = readFailure;
    }

    private void LoadPlanData()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            _planSummaryLoading = false;
            _planRefreshing = false;
            if (_activeLiveSession is null)
            {
                SetPlanStatus(Loc.Instance["plan.noSession"], false);
            }

            return;
        }

        if (_planLoadRunning)
        {
            _planLoadQueued = true;
            return;
        }

        _planLoadRunning = true;
        var gen = Interlocked.Increment(ref _planLoadGeneration);
        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        _planRefreshing = true;
        if (_planSummaryText.Length == 0 && _planRows.Count == 0 && !_planSummaryLoading)
        {
            _planSummaryLoading = true;
        }

        _ = Task.Run(async () =>
        {
            PlanSummary? summary = null;
            IReadOnlyList<TodoItem>? todos = null;
            IReadOnlyList<TodoGroup>? groups = null;
            IReadOnlyList<AdoptedCommit> adopted = [];
            IReadOnlyDictionary<string, StepReviewEntry> verdicts = new Dictionary<string, StepReviewEntry>();
            IReadOnlySet<string> reviewing = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyDictionary<string, int> findings = new Dictionary<string, int>();
            Dictionary<string, int?> files = new(StringComparer.Ordinal);
            string? error = null;
            try
            {
                summary = await _backend.LoadPlanSummaryAsync(sessionId).ConfigureAwait(false);
                todos = await _backend.LoadTodosAsync(sessionId).ConfigureAwait(false);
                groups = await _backend.LoadTodoGroupsAsync(sessionId).ConfigureAwait(false);
                adopted = await _backend.LoadPlanAdoptedCommitsAsync(sessionId, workspace).ConfigureAwait(false);
                verdicts = await _backend.LoadPlanStepVerdictsAsync(sessionId).ConfigureAwait(false);
                reviewing = await _backend.LoadPlanReviewingStepIdsAsync(sessionId).ConfigureAwait(false);
                var steps = new List<TodoItem>(todos.Count + adopted.Count);
                steps.AddRange(todos);
                for (var i = 0; i < adopted.Count; i++)
                {
                    steps.Add(AdoptedCommitItem.Create(sessionId, adopted[i]));
                }

                findings = await _backend.LoadPlanOpenFindingsAsync(sessionId, steps).ConfigureAwait(false);
                for (var i = 0; i < steps.Count; i++)
                {
                    var commit = steps[i].CommitId;
                    if (!string.IsNullOrEmpty(commit))
                    {
                        files[steps[i].Id] = await _backend
                            .LoadPlanStepCommitFileCountAsync(workspace, commit)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _planLoadGeneration)
                    || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    return;
                }

                _planLoadRunning = false;
                _planSummaryLoading = false;
                _planRefreshing = false;
                if (error is not null)
                {
                    SetPlanStatus(Loc.Instance.Format("plan.status.failed", error), true, readFailure: true);
                    if (_planLoadQueued)
                    {
                        _planLoadQueued = false;
                        LoadPlanData();
                    }

                    return;
                }

                _planSummaryText = summary?.Text ?? string.Empty;
                _planSummaryUpdatedAt = summary?.UpdatedAt;
                _planSummaryStampText = _planSummaryUpdatedAt is { } updated
                    ? Loc.Instance.Format(
                        "plan.summary.updated",
                        updated.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
                    : string.Empty;
                _planSummaryDoc = _planSummaryText.Length > 0
                    ? MarkdownDocument.Parse(ForgeMath.PreprocessMarkdownForMath(_planSummaryText))
                    : null;
                if (todos is not null && groups is not null)
                {
                    ApplyLiveTodos(todos, groups);
                }

                _planAdopted.Clear();
                _planAdopted.AddRange(adopted);
                _planVerdicts.Clear();
                foreach (var pair in verdicts)
                {
                    _planVerdicts[pair.Key] = pair.Value;
                }

                _planReviewingStepIds.Clear();
                foreach (var stepId in reviewing)
                {
                    _planReviewingStepIds.Add(stepId);
                }

                _planOpenFindings.Clear();
                foreach (var pair in findings)
                {
                    _planOpenFindings[pair.Key] = pair.Value;
                }

                _planStepFiles.Clear();
                foreach (var pair in files)
                {
                    _planStepFiles[pair.Key] = pair.Value;
                }

                _planRowsDirty = true;
                if (_planStatusReadFailure)
                {
                    _planStatusText = string.Empty;
                    _planStatusFailure = false;
                    _planStatusReadFailure = false;
                }

                if (_planLoadQueued)
                {
                    _planLoadQueued = false;
                    LoadPlanData();
                }
            });
        });
    }

    private void RenderTodoPanelContent(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f).Pad(new Edges(8f, 8f, 8f, 8f)))
        {
            var canAdd = _todoInputHasText && _activeLiveSession is not null;
            var canOpenPlan = _activeLiveSession is not null;
            using (ui.Row().FillWidth().Pad(new Edges(0f, 0f, 0f, 3f)).Gap(0f).ItemsCenter())
            {
                ui.ForgeIconButton(
                    ForgeIcons.Plan,
                    Loc.Instance["plan.title"],
                    TogglePlanOverlayCommand,
                    size: ForgeIconButtonSize.Large,
                    disabled: !canOpenPlan,
                    tooltip: Loc.Instance["plan.tooltip"],
                    id: "plan-open");
                ui.ForgeTextField(
                    _todoInlineEditor,
                    Loc.Instance["todo.addPlaceholder"],
                    ariaLabel: Loc.Instance["todo.newTask.name"],
                    grow: true,
                    onChange: TodoInputChangedCommand,
                    onSubmit: AddInlineTodoCommand,
                    id: TodoInlineInputId);
                using (var addButton = ui.Row(id: "todo-add", role: Role.Button, label: Loc.Instance["todo.add"])
                    .Size(ForgeMetrics.IconButtonBoxLarge)
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(canAdd ? p.SurfaceSubtle : ColorF.Transparent)
                    .Cursor(canAdd ? PointerCursor.Pointer : PointerCursor.Default)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .Tooltip(Loc.Instance["todo.add"]))
                {
                    if (canAdd)
                    {
                        addButton.HoverFill(p.BrandAction)
                            .HoverTextColor(p.TextOnBrand)
                            .PressedFill(p.BrandPressed)
                            .PressedTextColor(p.TextOnBrand)
                            .OnClick(AddInlineTodoCommand);
                    }

                    ui.Icon(ForgeIcons.Plus)
                        .Size(ForgeMetrics.IconButtonGlyphLarge)
                        .TextColor(canAdd ? p.TextSecondary : p.TextDisabled)
                        .Decorative();
                }
            }

            ui.Box().FillWidth().Height(1f).Fill(p.SurfaceSubtle);

            if (_todoPanelStatusText.Length > 0)
            {
                ui.Text(_todoPanelStatusText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(_todoPanelStatusFailure ? p.StatusError : p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(0f, 6f, 0f, 0f));
            }

            using (ui.Column().Grow().MinHeight(0f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                if (_todoDisplayRows.Count == 0)
                {
                    return;
                }

                for (var i = 0; i < _todoDisplayRows.Count; i++)
                {
                    var row = _todoDisplayRows[i];
                    RenderTodoDisplayRow(ui, p, row);
                    if (row.Kind == TodoRowKind.GroupStep
                        && (i + 1 >= _todoDisplayRows.Count || _todoDisplayRows[i + 1].Kind != TodoRowKind.GroupStep))
                    {
                        ui.Box().Id(i).FillWidth().Height(6f);
                    }
                    else if (row.Kind == TodoRowKind.DoneGroupStep
                        && (i + 1 >= _todoDisplayRows.Count || _todoDisplayRows[i + 1].Kind != TodoRowKind.DoneGroupStep))
                    {
                        ui.Box().Id(i).FillWidth().Height(4f);
                    }
                }
            }
        }
    }

    private void RenderTodoDisplayRow(Ui<Command> ui, ForgePalette p, TodoDisplayRow row)
    {
        switch (row.Kind)
        {
            case TodoRowKind.GroupHeader:
            {
                using (ui.Row(id: row.Id).FillWidth().MinHeight(28f).Pad(new Edges(0f, 0f, 0f, 0f)).ItemsCenter())
                {
                    using (ui.Row().Width(30f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                    {
                        ui.Icon(row.IsDone ? ForgeIcons.TodoDone : row.IsInProgress ? ForgeIcons.TodoInProgress : ForgeIcons.TodoPending)
                            .Size(14f)
                            .TextColor(row.IsDone ? p.StatusSuccess : row.IsInProgress ? p.BrandAction : p.TextMuted)
                            .Decorative();
                    }

                    ui.Text(row.Title)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .UiBold()
                        .TextColor(p.TextPrimary)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                    ui.Text(row.Meta)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Pad(new Edges(6f, 0f, 8f, 0f));
                }

                break;
            }

            case TodoRowKind.DoneHeader:
            {
                ui.Text(row.Title)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Pad(new Edges(0f, 10f, 0f, 2f));
                break;
            }

            case TodoRowKind.DoneGroup:
            {
                var expanded = row.Group?.IsExpanded == true;
                using (ui.Row(id: row.Id, role: Role.Button, label: row.Title)
                    .FillWidth()
                    .MinHeight(28f)
                    .Gap(0f)
                    .Radius(6f)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(ToggleTodoDoneGroupCommand(row.Group?.Id ?? string.Empty)))
                {
                    using (ui.Row().Width(24f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                    {
                        ui.Icon(expanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                            .Size(10f)
                            .TextColor(p.TextMuted)
                            .Decorative();
                    }

                    using (ui.Row().Width(30f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                    {
                        ui.Icon(ForgeIcons.TodoDone).Size(14f).TextColor(p.StatusSuccess).Decorative();
                    }

                    ui.Text(row.Title)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                    ui.Text(row.Meta)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Pad(new Edges(6f, 0f, 8f, 0f));
                }

                break;
            }

            default:
            {
                RenderTodoItemRow(ui, p, row);
                break;
            }
        }
    }

    private void RenderTodoItemRow(Ui<Command> ui, ForgePalette p, TodoDisplayRow row)
    {
        var item = row.Item;
        if (item is null)
        {
            return;
        }

        using (ui.Row(id: row.Id)
            .FillWidth()
            .MinHeight(28f)
            .Gap(0f)
            .Radius(6f)
            .Fill(ColorF.Transparent)
            .HoverFill(p.SurfaceHover)
            .Focusable(true)
            .ItemsCenter())
        {
            if (row.ShowGuide)
            {
                using (ui.Row().Width(30f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Box().Width(1f).FillHeight().Fill(p.Border);
                }
            }
            else if (row.Kind == TodoRowKind.DoneGroupStep)
            {
                ui.Box().Width(30f).Height(1f).KeepSize();
            }

            using (ui.Row().Width(30f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
            {
                var icon = item.Status switch
                {
                    TodoStatus.Done => ForgeIcons.TodoDone,
                    TodoStatus.InProgress => ForgeIcons.TodoInProgress,
                    _ => ForgeIcons.TodoPending,
                };
                var iconColor = item.Status switch
                {
                    TodoStatus.Done => p.StatusSuccess,
                    TodoStatus.InProgress => p.BrandAction,
                    _ => p.TextMuted,
                };
                ui.Icon(icon).Size(14f).TextColor(iconColor).Decorative();
            }

            using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(0f, 4f, 6f, 4f)).Gap(1f))
            {
                using (ui.Row().FillWidth().Gap(4f).ItemsCenter())
                {
                    ui.Text(row.Title)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f)
                        .Tooltip(row.Title);

                    if (row.ShowUserMark)
                    {
                        ui.Icon(ForgeIcons.TodoUser)
                            .Size(14f)
                            .TextColor(p.TextMuted)
                            .Decorative()
                            .Tooltip(item.IsUserAdded ? Loc.Instance["todo.source.user"] : string.Empty);
                    }

                    if (row.CanRemove)
                    {
                        using (var remove = ui.Row(id: "todo-delete", role: Role.Button, label: Loc.Instance["automations.settings.list.delete"])
                            .Size(ForgeMetrics.IconButtonBoxSmall)
                            .KeepSize()
                            .Radius(4f)
                            .Fill(ColorF.Transparent)
                            .HoverFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .Justify(Justify.Center)
                            .Tooltip(Loc.Instance["automations.settings.list.delete"])
                            .OnClick(RemoveTodoCommand(item.Id))
                            .ShowOnHover())
                        {
                            ui.Icon(ForgeIcons.Close)
                                .Size(ForgeMetrics.IconButtonGlyphSmall)
                                .TextColor(p.TextMuted)
                                .Decorative();
                        }
                    }
                }

                if (row.DetailText.Length > 0 || row.HasCommitError)
                {
                    using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                    {
                        if (row.DetailText.Length > 0)
                        {
                            ui.Text(row.DetailText)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted)
                                .Tooltip(item.CommitId ?? row.DetailText);
                        }

                        if (row.HasCommitError)
                        {
                            ui.Text(Loc.Instance["git.todo.commitFailed"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.StatusError);
                            ui.Text(item.CommitError ?? string.Empty)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.StatusError)
                                .Ellipsis()
                                .Grow()
                                .MinWidth(0f)
                                .Tooltip(item.CommitError ?? string.Empty);
                            using (var retry = ui.Row(id: "todo-retry-commit", role: Role.Button, label: Loc.Instance["git.todo.commitRetry"])
                                .Height(18f)
                                .KeepSize()
                                .Pad(new Edges(6f, 0f, 6f, 0f))
                                .Gap(0f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Border(1f, p.Border)
                                .ItemsCenter()
                                .Justify(Justify.Center)
                                .HoverFill(p.IconButtonHover)
                                .Cursor(PointerCursor.Pointer)
                                .OnClick(RetryTodoCommitCommand(item.Id)))
                            {
                                ui.Text(Loc.Instance["git.todo.commitRetry"])
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary);
                            }
                        }
                    }
                }
            }
        }
    }

    private void EnsurePlanRows()
    {
        if (!_planRowsDirty)
        {
            return;
        }

        _planRowsDirty = false;
        _planRows.Clear();
        var scratch = new List<TodoEntry>();
        for (var g = 0; g < _todoGroups.Count; g++)
        {
            var group = _todoGroups[g];
            scratch.Clear();
            for (var i = 0; i < _todos.Count; i++)
            {
                var item = _todos[i];
                if (string.Equals(item.GroupId, group.Id, StringComparison.Ordinal))
                {
                    scratch.Add(item);
                }
            }

            if (scratch.Count == 0)
            {
                continue;
            }

            SortTodoItems(scratch);
            var done = 0;
            var inProgress = false;
            for (var i = 0; i < scratch.Count; i++)
            {
                if (scratch[i].Status == TodoStatus.Done)
                {
                    done++;
                }
                else if (scratch[i].Status == TodoStatus.InProgress)
                {
                    inProgress = true;
                }
            }

            _planRows.Add(new PlanRowItem
            {
                IsGroup = true,
                Group = group,
                Key = "group:" + group.Id,
                Title = group.Title,
                Done = done,
                Total = scratch.Count,
                ProgressText = string.Create(CultureInfo.InvariantCulture, $"{done}/{scratch.Count}"),
                InProgress = inProgress,
            });
            for (var i = 0; i < scratch.Count; i++)
            {
                _planRows.Add(CreatePlanStepRow(scratch[i], group.Title));
            }
        }

        scratch.Clear();
        for (var i = 0; i < _todos.Count; i++)
        {
            var item = _todos[i];
            if (item.GroupId is not { Length: > 0 } gid || !_todoGroupById.ContainsKey(gid))
            {
                scratch.Add(item);
            }
        }

        if (scratch.Count > 0)
        {
            SortTodoItems(scratch);
            var looseDone = 0;
            var looseInProgress = false;
            for (var i = 0; i < scratch.Count; i++)
            {
                if (scratch[i].Status == TodoStatus.Done)
                {
                    looseDone++;
                }
                else if (scratch[i].Status == TodoStatus.InProgress)
                {
                    looseInProgress = true;
                }
            }

            _planRows.Add(new PlanRowItem
            {
                IsGroup = true,
                Key = "group:loose",
                Title = Loc.Instance["plan.otherSteps"],
                Done = looseDone,
                Total = scratch.Count,
                ProgressText = string.Create(CultureInfo.InvariantCulture, $"{looseDone}/{scratch.Count}"),
                InProgress = looseInProgress,
            });
            for (var i = 0; i < scratch.Count; i++)
            {
                _planRows.Add(CreatePlanStepRow(scratch[i], null));
            }
        }

        if (_planAdopted.Count > 0)
        {
            var AdoptedTitle = Loc.Instance["plan.adopted.title"];
            _planRows.Add(new PlanRowItem
            {
                IsGroup = true,
                Key = "group:adopted",
                Title = AdoptedTitle,
                IsAdoptedSection = true,
                AdoptedCount = _planAdopted.Count,
                ProgressText = _planAdopted.Count > 0
                    ? PlanStrings.PlanAdoptedCount(_planAdopted.Count)
                    : string.Empty,
            });
            var sessionId = _activeLiveSession?.Id ?? string.Empty;
            for (var i = 0; i < _planAdopted.Count; i++)
            {
                var synthetic = AdoptedCommitItem.Create(sessionId, _planAdopted[i]);
                _planRows.Add(CreatePlanStepRow(CreateTodoEntry(synthetic), AdoptedTitle));
            }
        }

        PlanRowItem? next = null;
        PlanRowItem? pending = null;
        for (var i = 0; i < _planRows.Count; i++)
        {
            var row = _planRows[i];
            if (row.IsGroup || row.Item is not { } item || item.Status == TodoStatus.Done)
            {
                continue;
            }

            if (item.Status == TodoStatus.InProgress)
            {
                next = row;
                break;
            }

            pending ??= row;
        }

        next ??= pending;
        if (next is not null)
        {
            next.IsNext = true;
        }

        var reviewable = 0;
        var settled = 0;
        var flagged = 0;
        PlanRowItem? firstFlagged = null;
        for (var i = 0; i < _planRows.Count; i++)
        {
            var row = _planRows[i];
            if (row.IsGroup || !row.IsReviewable)
            {
                continue;
            }

            reviewable++;
            if (row.IsReviewSettled)
            {
                settled++;
            }

            if (row.NeedsFix)
            {
                flagged++;
                firstFlagged ??= row;
            }
        }

        _planReviewSettledCount = settled;
        _planReviewTotalCount = reviewable;
        _planNextActionCount = flagged;
        _planNextActionTarget = firstFlagged;
    }

    private PlanRowItem CreatePlanStepRow(TodoEntry item, string? groupTitle)
    {
        var row = new PlanRowItem
        {
            IsGroup = false,
            Item = item,
            Key = "step:" + item.Id,
            StepElementId = "plan_step_" + item.Id,
            Title = item.Text,
            GroupTitle = groupTitle,
        };

        _planVerdicts.TryGetValue(item.Id, out var entry);
        var open = _planOpenFindings.TryGetValue(item.Id, out var blocking) ? blocking : 0;
        var record = entry?.Record;
        row.OpenBlocking = open;
        row.FileCount = _planStepFiles.TryGetValue(item.Id, out var count) ? count : null;
        if (row.FileCount is { } fileCount)
        {
            row.FileCountText = PlanStrings.PlanFiles(fileCount);
        }

        if (!string.IsNullOrEmpty(item.CommitId))
        {
            row.CommitLine = string.IsNullOrEmpty(item.CommitSubject)
                ? item.CommitShort
                : item.CommitShort + " · " + item.CommitSubject;
        }
        row.IsReviewable = item.Id.Length > 0
            && (item.Status == TodoStatus.Done || item.Status == TodoStatus.InProgress)
            && item.HasReviewableChange;
        row.IsReviewing = _planReviewingStepIds.Contains(item.Id);
        row.ReviewText = row.IsReviewing ? Loc.Instance["plan.item.checking"] : BuildPlanReviewText(record?.Verdict, entry?.Rounds ?? 0, open);
        row.NeedsFix = record?.Verdict == ReviewVerdict.RequestChanges && !row.IsReviewing;
        row.NeedsFixText = open > 0 ? PlanStrings.PlanItemNeedsFixCount(open) : Loc.Instance["plan.item.needsFix"];

        var commits = item.AllCommitIds;
        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (record is not null)
        {
            if (record.ReviewedShas is { Count: > 0 } shas)
            {
                for (var i = 0; i < shas.Count; i++)
                {
                    reviewed.Add(shas[i]);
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
            for (var i = 0; i < commits.Count; i++)
            {
                if (!reviewed.Contains(commits[i]))
                {
                    unreviewed.Add(commits[i]);
                }
            }
        }

        var revisions = new List<PlanRevisionItem>(commits.Count);
        for (var i = 0; i < commits.Count; i++)
        {
            var sha = commits[i];
            revisions.Add(new PlanRevisionItem(
                string.Create(CultureInfo.InvariantCulture, $"#{i + 1}"),
                sha.Length > 7 ? sha[..7] : sha,
                unreviewed.Contains(sha),
                i == commits.Count - 1));
        }

        row.Revisions = revisions;
        row.IsReviewSettled = row.IsReviewable
            && record?.Verdict == ReviewVerdict.Approve
            && unreviewed.Count == 0;
        return row;
    }

    private static string BuildPlanReviewText(ReviewVerdict? verdict, int rounds, int open)
    {
        if (verdict is not { } value)
        {
            return open > 0
                ? Loc.Instance.Format("plan.review.plain", Loc.Instance["plan.review.unreviewed"]) + " · " + PlanStrings.PlanReviewOpen(open)
                : string.Empty;
        }

        var label = value switch
        {
            ReviewVerdict.Approve => Loc.Instance["plan.review.approve"],
            ReviewVerdict.RequestChanges => Loc.Instance["plan.review.requestChanges"],
            _ => Loc.Instance["plan.review.unstructured"],
        };
        var line = rounds > 0
            ? PlanStrings.PlanReviewRounds(rounds, label)
            : Loc.Instance.Format("plan.review.plain", label);
        return open > 0
            ? line + " · " + PlanStrings.PlanReviewOpen(open)
            : line;
    }

    private bool HasPlanSteps()
    {
        for (var i = 0; i < _planRows.Count; i++)
        {
            if (!_planRows[i].IsGroup)
            {
                return true;
            }
        }

        return false;
    }

    private PlanRowItem? FindPlanNextRow()
    {
        for (var i = 0; i < _planRows.Count; i++)
        {
            if (_planRows[i].IsNext)
            {
                return _planRows[i];
            }
        }

        return null;
    }

    private bool IsPlanStepExpanded(PlanRowItem row) =>
        row.Item is { } item
        && (_planTouchedStepIds.Contains(item.Id)
            ? _planExpandedStepIds.Contains(item.Id)
            : row.IsNext);

    private bool IsPlanStepExpanded(string id)
    {
        EnsurePlanRows();
        for (var i = 0; i < _planRows.Count; i++)
        {
            var row = _planRows[i];
            if (row.Item is { } item && string.Equals(item.Id, id, StringComparison.Ordinal))
            {
                return IsPlanStepExpanded(row);
            }
        }

        return false;
    }

    [Command]
    private void TogglePlanStep(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        var expanded = IsPlanStepExpanded(id);
        _planTouchedStepIds.Add(id);
        if (expanded)
        {
            _planExpandedStepIds.Remove(id);
        }
        else
        {
            _planExpandedStepIds.Add(id);
        }
    }

    private TodoEntry? FindTodoEntry(string id)
    {
        for (var i = 0; i < _todos.Count; i++)
        {
            if (string.Equals(_todos[i].Id, id, StringComparison.Ordinal))
            {
                return _todos[i];
            }
        }

        return null;
    }

    private string? FindTodoGroupTitle(string? groupId)
    {
        if (groupId is { Length: > 0 } id && _todoGroupById.TryGetValue(id, out var group))
        {
            return group.Title;
        }

        return null;
    }

    [Command]
    private void PlanHandoffStep(string id)
    {
        var item = FindTodoEntry(id);
        if (item is null || item.Done)
        {
            return;
        }

        var groupTitle = FindTodoGroupTitle(item.GroupId);
        var prompt = "Finish step \"" + item.Text + "\" (todo id " + item.Id;
        prompt += groupTitle is { Length: > 0 }
            ? ", group \"" + groupTitle + "\"): "
            : "): ";
        prompt += "do the work it describes, then mark it done with todo_update and record its summary and verification.";
        if (item.Note is { Length: > 0 } note)
        {
            prompt += " The step's note: " + note;
        }

        if (_activeLiveSession is null || _activeLiveSessionReadOnly)
        {
            SetPlanStatus(Loc.Instance["plan.handoff.readOnly"], true);
            return;
        }

        var hasDraftText = !_composerEditor.Text.IsEmpty && !_composerEditor.Text.IsWhiteSpace();
        if (hasDraftText || _attachments.Count > 0)
        {
            SetPlanStatus(Loc.Instance["plan.handoff.blocked"], true);
            return;
        }

        if (_composerCompacting || _composerLocalCommandRunning || _pendingRevert is not null)
        {
            SetPlanStatus(Loc.Instance["plan.handoff.unavailable"], true);
            return;
        }

        if (_isRunning || HasQueuedComposerWork())
        {
            EnqueueComposerPromptFromPanel(
                new ComposerPromptState(prompt, [], [], ForgeOrchestrationChoice.Auto, null, null, null, null),
                onWithdrawn: null);
            SetPlanStatus("已排队,本回合结束后发送:" + item.Text, false);
            return;
        }

        DispatchPrompt(prompt);
        SetPlanStatus("已交给 agent:" + item.Text, false);
    }

    [Command]
    private void ShowPlanNextFix()
    {
        EnsurePlanRows();
        if (_planNextActionTarget?.Item is not { } item)
        {
            return;
        }

        _planTouchedStepIds.Add(item.Id);
        _planExpandedStepIds.Add(item.Id);
        ScrollIntoView(_planNextActionTarget.StepElementId);
    }

    [Command]
    private void OpenReviewPanelFromPlan()
    {
        _planOverlayOpen = false;
        _showRightInspector = true;
        _rightBottomTabIndex = 1;
        _rightBottomMinimized = false;
    }

    private bool CanPlanOpenPullRequest() => CanComposePullRequest();

    [Command]
    private void PlanOpenPullRequest()
    {
        if (!CanPlanOpenPullRequest())
        {
            return;
        }

        if (_backend is null)
        {
            SetPlanStatus("打开 PR：当前分支 " + _activeGitBranch, false);
            return;
        }

        OpenPullRequestCompose(fromPlan: true);
    }

    private static string SuggestPlanExportName(string? title)
    {
        var builder = new System.Text.StringBuilder(60);
        foreach (var character in title ?? string.Empty)
        {
            if (builder.Length == 60)
            {
                break;
            }

            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }

        var name = builder.ToString().Trim('-', '_');
        return (name.Length == 0 ? "plan" : name) + "-plan.md";
    }

    private string BuildPlanMarkdown()
    {
        var sessionId = _activeLiveSession?.Id ?? string.Empty;
        var items = new List<TodoItem>(_todos.Count);
        for (var i = 0; i < _todos.Count; i++)
        {
            var item = _todos[i];
            items.Add(new TodoItem(
                item.Id,
                sessionId,
                item.Text,
                item.Status,
                item.Note,
                item.Order,
                DateTimeOffset.UtcNow,
                CommitSubject: item.CommitSubject,
                Summary: item.Summary,
                Verification: item.Verification,
                CommitId: item.CommitId,
                CommitError: item.CommitError,
                GroupId: item.GroupId,
                Origin: item.Origin));
        }

        var groups = new List<TodoGroup>(_todoGroups.Count);
        for (var i = 0; i < _todoGroups.Count; i++)
        {
            var group = _todoGroups[i];
            groups.Add(new TodoGroup(group.Id, sessionId, group.Title, group.Order, DateTimeOffset.UtcNow));
        }

        PlanSummary? summary = _planSummaryText.Length > 0
            ? new PlanSummary(sessionId, _planSummaryText, _planSummaryUpdatedAt ?? DateTimeOffset.UtcNow)
            : null;
        return Forge.Workspace.PrBodyRenderer.Render(summary, items, groups);
    }

    [Command]
    private void CopyPlanMarkdown()
    {
        var markdown = BuildPlanMarkdown();
        if (markdown.Length > 0)
        {
            SetClipboard(markdown);
        }
    }

    [Command]
    private async void ExportPlanMarkdown()
    {
        var markdown = BuildPlanMarkdown();
        var location = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var suggestedName = SuggestPlanExportName(_activeLiveSession?.Title);
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Save,
            Title = Loc.Instance["plan.export.title"],
            Location = location,
            FileName = suggestedName,
        });
        if (answer.Paths is not { Length: > 0 })
        {
            return;
        }

        var path = answer.Paths[0];
        try
        {
            await File.WriteAllTextAsync(path, markdown).ConfigureAwait(true);
            SetPlanStatus("已导出到 " + path, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetPlanStatus("导出失败:" + ex.Message, true);
        }
    }

    private void RenderPlanHeaderActions(Ui<Command> ui, ForgePalette p)
    {
        ui.ForgeIconButton(
            ForgeIcons.Refresh,
            Loc.Instance["settings.mcp.page.reload"],
            RefreshPlanCommand,
            size: ForgeIconButtonSize.Medium,
            disabled: _planRefreshing,
            tooltip: Loc.Instance["settings.mcp.page.reload"],
            id: "plan-refresh");
    }

    private void RenderPlanSummarySection(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Row()
            .FillWidth()
            .Height(28f)
            .Pad(new Edges(5f, 4f, 5f, 4f))
            .Gap(8f)
            .Radius(5f)
            .Fill(p.PanelTitleBar)
            .ItemsCenter())
        {
            ui.Text(Loc.Instance["plan.summary"])
                .FontSize(ForgeMetrics.FontSizeMd)
                .TextColor(p.TextSecondary);
            ui.Spacer();
            if (_planSummaryStampText.Length > 0)
            {
                ui.Text(_planSummaryStampText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }
        }

        using (ui.Column()
            .FillWidth()
            .MaxHeight(280f)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false))
        {
            if (_planSummaryDoc is not null)
            {
                ForgeTranscript.RenderMarkdownDocument<Command>(ui, p, _planSummaryDoc, ForgeTranscript.GetRichTextStyle(p), null, 7_002_000, enableCodeBlocks: false);
            }
            else
            {
                ui.Text(Loc.Instance["plan.summary.empty"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap();
            }
        }
    }

    private void RenderPlanActionBanner(Ui<Command> ui, ForgePalette p)
    {
        if (_planNextActionCount <= 0)
        {
            return;
        }

        using (ui.Row()
            .FillWidth()
            .Pad(new Edges(10f, 8f, 10f, 8f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceSubtle)
            .Border(1f, p.Border)
            .ItemsCenter())
        {
            if (_planNextActionCount != _planNextActionBannerCacheKey)
            {
                _planNextActionBannerCacheKey = _planNextActionCount;
                _planNextActionBannerCache = PlanStrings.PlanNextFix(_planNextActionCount);
            }

            ui.Text(_planNextActionBannerCache)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextPrimary)
                .Wrap()
                .Grow()
                .MinWidth(0f);
            ui.ForgeButton(
                Loc.Instance["plan.next.showStep"],
                ShowPlanNextFixCommand,
                ForgeButtonTier.Tinted,
                size: ForgeButtonSize.Small);
        }
    }

    private void RenderPlanStepsSection(Ui<Command> ui, ForgePalette p)
    {
        var done = 0;
        for (var i = 0; i < _todos.Count; i++)
        {
            if (_todos[i].Status == TodoStatus.Done)
            {
                done++;
            }
        }

        using (ui.Row()
            .FillWidth()
            .Height(28f)
            .Pad(new Edges(5f, 4f, 5f, 4f))
            .Gap(8f)
            .Radius(5f)
            .Fill(p.PanelTitleBar)
            .ItemsCenter())
        {
            ui.Text(Loc.Instance["plan.steps"])
                .FontSize(ForgeMetrics.FontSizeMd)
                .TextColor(p.TextSecondary);
            ui.Spacer();
            if (_todos.Count > 0)
            {
                var stepsKey = done * 1_000_000 + _todos.Count;
                if (stepsKey != _planStepsHeaderCacheKey)
                {
                    _planStepsHeaderCacheKey = stepsKey;
                    _planStepsHeaderCache = Loc.Instance.Format(
                        "plan.progress",
                        done.ToString(CultureInfo.InvariantCulture),
                        _todos.Count.ToString(CultureInfo.InvariantCulture));
                }

                ui.Text(_planStepsHeaderCache)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }

            if (_planReviewTotalCount > 0)
            {
                var reviewKey = _planReviewSettledCount * 1_000_000 + _planReviewTotalCount;
                if (reviewKey != _planReviewHeaderCacheKey)
                {
                    _planReviewHeaderCacheKey = reviewKey;
                    _planReviewHeaderCache = Loc.Instance.Format(
                        "plan.review.progress",
                        _planReviewSettledCount.ToString(CultureInfo.InvariantCulture),
                        _planReviewTotalCount.ToString(CultureInfo.InvariantCulture));
                }

                ui.Text(_planReviewHeaderCache)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }
        }

        using (ui.Column()
            .FillWidth()
            .Grow()
            .MinHeight(0f)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false))
        {
            if (!HasPlanSteps())
            {
                ui.Text(Loc.Instance["plan.steps.empty"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap();
                return;
            }

            for (var i = 0; i < _planRows.Count; i++)
            {
                var row = _planRows[i];
                if (row.IsGroup)
                {
                    RenderPlanGroupRow(ui, p, row, i);
                }
                else
                {
                    RenderPlanStepRow(ui, p, row, i);
                }
            }
        }
    }

    private static void RenderPlanGroupRow(Ui<Command> ui, ForgePalette p, PlanRowItem row, int index)
    {
        var isDone = !row.IsAdoptedSection && row.Total > 0 && row.Done == row.Total;
        var isInProgress = !row.IsAdoptedSection && !isDone && row.InProgress;
        using (ui.Row()
            .Id(index)
            .FillWidth()
            .Pad(new Edges(4f, 8f, 8f, 2f))
            .ItemsCenter())
        {
            using (ui.Row().Width(28f).KeepSize().ItemsCenter().Justify(Justify.Center))
            {
                ui.Icon(isDone ? ForgeIcons.TodoDone : isInProgress ? ForgeIcons.TodoInProgress : ForgeIcons.TodoPending)
                    .Size(14f)
                    .TextColor(isDone ? p.StatusSuccess : isInProgress ? p.BrandAction : p.TextMuted)
                    .Decorative();
            }

            ui.Text(row.Title)
                .FontSize(ForgeMetrics.FontSizeBase)
                .UiBold()
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f)
                .Pad(new Edges(0f, 0f, 8f, 0f));
            if (row.ProgressText.Length > 0)
            {
                ui.Text(row.ProgressText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }
        }
    }

    private void RenderPlanStepRow(Ui<Command> ui, ForgePalette p, PlanRowItem row, int index)
    {
        var item = row.Item;
        if (item is null)
        {
            return;
        }

        var expanded = IsPlanStepExpanded(row);
        var stepColumn = ui.Column()
            .Id(row.StepElementId)
            .FillWidth()
            .Pad(new Edges(4f, 4f, 8f, 4f))
            .Radius(ForgeMetrics.RadiusSm);
        if (row.IsNext)
        {
            stepColumn.BorderStart(2f, p.BrandInteractive);
        }
        else
        {
            stepColumn.BorderStart(2f, ColorF.Transparent);
        }

        using (stepColumn)
        {
            using (ui.Row().FillWidth().Gap(0f).ItemsStart())
            {
                using (ui.Row().Width(28f).KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    var icon = item.Status switch
                    {
                        TodoStatus.Done => ForgeIcons.TodoDone,
                        TodoStatus.InProgress => ForgeIcons.TodoInProgress,
                        _ => ForgeIcons.TodoPending,
                    };
                    var iconColor = item.Status switch
                    {
                        TodoStatus.Done => p.StatusSuccess,
                        TodoStatus.InProgress => p.BrandAction,
                        _ => p.TextMuted,
                    };
                    ui.Icon(icon).Size(14f).TextColor(iconColor).Decorative();
                }

                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                {
                    using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                    {
                        ui.Text(item.Text)
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.TextPrimary)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);
                        if (row.FileCountText.Length > 0)
                        {
                            ui.Text(row.FileCountText)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted);
                        }

                        if (row.IsReviewing)
                        {
                            ui.Text(Loc.Instance["plan.item.checking"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.BrandAction)
                                .Tooltip(Loc.Instance["plan.item.checkingTitle"]);
                        }

                        if (row.NeedsFix)
                        {
                            using (var fix = ui.Row(role: Role.Button, label: row.NeedsFixText)
                                .MinHeight(24f)
                                .Pad(new Edges(0f))
                                .Cursor(PointerCursor.Pointer)
                                .OnClick(OpenReviewPanelFromPlanCommand)
                                .Tooltip(Loc.Instance["plan.item.changesRequestedTitle"]))
                            {
                                ui.Text(row.NeedsFixText)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.StatusWarning);
                            }
                        }

                        if (row.IsNext)
                        {
                            using (ui.Row()
                                .Pad(new Edges(5f, 0f, 5f, 0f))
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.BrandTint)
                                .ItemsCenter())
                            {
                                ui.Text(Loc.Instance["plan.next"])
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.BrandAction);
                            }
                        }
                    }

                    if (!expanded && item.SummaryPreview.Length > 0)
                    {
                        ui.Text(item.SummaryPreview)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Ellipsis()
                            .Pad(new Edges(0f, 2f, 0f, 0f));
                    }
                }

                ui.ForgeIconButton(
                    expanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight,
                    expanded ? Loc.Instance["automations.settings.ci.collapse"] : Loc.Instance["extensions.queue.expand"],
                    TogglePlanStepCommand(item.Id),
                    size: ForgeIconButtonSize.Small,
                    tooltip: expanded ? Loc.Instance["automations.settings.ci.collapse"] : Loc.Instance["extensions.queue.expand"]);
            }

            if (expanded)
            {
                using (ui.Column().FillWidth().Pad(new Edges(28f, 4f, 0f, 2f)).Gap(0f))
                {
                    RenderPlanReceipt(ui, p, row, item);
                }
            }
        }
    }

    private void RenderPlanReceipt(Ui<Command> ui, ForgePalette p, PlanRowItem row, TodoEntry item)
    {
        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(8f, 6f, 8f, 6f))
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceSubtle)
            .Gap(6f))
        {
            using (ui.Row().FillWidth().Gap(8f).ItemsStart())
            {
                ui.Text(Loc.Instance["plan.changes"])
                    .Width(44f)
                    .KeepSize()
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
                var hasSummary = !string.IsNullOrEmpty(item.Summary);
                ui.Text(hasSummary ? item.Summary! : Loc.Instance["plan.changes.empty"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(hasSummary ? p.TextSecondary : p.TextMuted)
                    .Wrap()
                    .Grow()
                    .MinWidth(0f);
            }

            using (ui.Row().FillWidth().Gap(8f).ItemsStart())
            {
                ui.Text(Loc.Instance["plan.results"])
                    .Width(44f)
                    .KeepSize()
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                {
                    RenderPlanResults(ui, p, row, item);
                }
            }

            if (!item.Done)
            {
                ui.ForgeButton(
                    Loc.Instance["plan.handoff"],
                    PlanHandoffStepCommand(item.Id),
                    ForgeButtonTier.Tinted,
                    size: ForgeButtonSize.Small);
            }
        }
    }

    private static void RenderPlanResults(Ui<Command> ui, ForgePalette p, PlanRowItem row, TodoEntry item)
    {
        for (var i = 0; i < item.VerificationLines.Length; i++)
        {
            RenderPlanVerificationLine(ui, p, item.VerificationLines[i], i);
        }

        if (row.ReviewText.Length > 0)
        {
            ui.Text(row.ReviewText)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextSecondary)
                .Wrap();
        }

        if (row.Revisions.Count > 1)
        {
            ui.Text(Loc.Instance["plan.revisions.title"])
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted);
            for (var i = 0; i < row.Revisions.Count; i++)
            {
                RenderPlanRevisionRow(ui, p, row.Revisions[i], i);
            }
        }

        if (!string.IsNullOrEmpty(item.CommitId))
        {
            ui.Text(row.CommitLine)
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Wrap()
                .Tooltip(item.CommitId);
        }

        var hasResults = item.VerificationLines.Length > 0
            || row.ReviewText.Length > 0
            || !string.IsNullOrEmpty(item.CommitId)
            || !string.IsNullOrEmpty(item.CommitError)
            || !string.IsNullOrEmpty(item.Note);
        if (!hasResults)
        {
            ui.Text(Loc.Instance["plan.results.empty"])
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Wrap();
        }

        if (!string.IsNullOrEmpty(item.Note))
        {
            ui.Text(item.Note!)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Wrap();
        }

        if (!string.IsNullOrEmpty(item.CommitError))
        {
            ui.Text(item.CommitError!)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.StatusError)
                .Wrap();
        }
    }

    private static void RenderPlanVerificationLine(Ui<Command> ui, ForgePalette p, string line, int index)
    {
        using (ui.Row().Id(index).FillWidth().Gap(6f).ItemsStart())
        {
            ui.Icon(ForgeIcons.ShieldCheck)
                .Size(10f)
                .TextColor(p.StatusSuccess)
                .Decorative();
            ui.Text(line)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextSecondary)
                .Wrap()
                .Grow()
                .MinWidth(0f);
        }
    }

    private static void RenderPlanRevisionRow(Ui<Command> ui, ForgePalette p, PlanRevisionItem revision, int index)
    {
        using (ui.Row().Id(index).FillWidth().Gap(6f).ItemsCenter())
        {
            ui.Text(revision.PositionText)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted);
            ui.Text(revision.ShortSha)
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextSecondary);
            if (revision.IsUnreviewed)
            {
                ui.Text(Loc.Instance["plan.review.unreviewed"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.StatusWarning);
            }

            if (revision.IsCurrent)
            {
                ui.Text(Loc.Instance["plan.revisions.current"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }
        }
    }

    private void RenderPlanNextSection(Ui<Command> ui, ForgePalette p)
    {
        ui.Text(Loc.Instance["plan.next"])
            .FontSize(ForgeMetrics.FontSizeSm)
            .UiBold()
            .TextColor(p.TextSecondary);
        var next = FindPlanNextRow();
        if (next?.Item is not { } item)
        {
            ui.Text(Loc.Instance["plan.next.none"])
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Wrap();
            return;
        }

        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(10f, 6f, 8f, 6f))
            .Gap(3f)
            .Fill(p.SurfaceSubtle)
            .BorderStart(2f, p.BrandInteractive))
        {
            ui.Text(item.Text)
                .FontSize(ForgeMetrics.FontSizeBase)
                .UiBold()
                .TextColor(p.TextPrimary)
                .Wrap();
            if (next.GroupTitle is { Length: > 0 } groupTitle)
            {
                ui.Text(groupTitle)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap();
            }

            if (item.Note is { Length: > 0 } note)
            {
                ui.Text(note)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap();
            }

            ui.ForgeButton(
                Loc.Instance["plan.handoff"],
                PlanHandoffStepCommand(item.Id),
                ForgeButtonTier.Tinted,
                size: ForgeButtonSize.Small);
        }
    }

    internal bool PlanOverlayReadyForTest => _planOverlayOpen && !_planLoadRunning && !_planSummaryLoading && !_planRefreshing;

    internal string PlanStatusTextForTest => _planStatusText;

    internal bool PlanStatusFailureForTest => _planStatusFailure;

    internal void SetPlanOverlayOpenForTest(bool open)
    {
        if (_planOverlayOpen == open)
        {
            return;
        }

        if (open)
        {
            if (_activeLiveSession is null)
            {
                return;
            }

            _planOverlayOpen = true;
            _planExpandedStepIds.Clear();
            _planTouchedStepIds.Clear();
            _planStatusText = string.Empty;
            _planStatusFailure = false;
            _planStatusReadFailure = false;
            _planRowsDirty = true;
            LoadPlanData();
        }
        else
        {
            _planOverlayOpen = false;
        }

        Invalidate();
    }

    private void RenderPlanOverlay(Ui<Command> ui, ForgePalette p)
    {
        if (!_planOverlayOpen)
        {
            return;
        }

        EnsurePlanRows();
        var hasSession = _activeLiveSession is not null;
        var subtitle = _activeLiveSession?.Title ?? string.Empty;
        using (ui.BeginForgeDialog(
            Loc.Instance["plan.title"],
            TogglePlanOverlayCommand,
            ForgeIcons.Close,
            subtitle: subtitle,
            width: 1080f,
            id: "plan_overlay",
            headerActions: _planHeaderActionsCallback ??= RenderPlanHeaderActions))
        {
            using (ui.Row().FillWidth().Height(560f))
            {
                using (ui.Column()
                    .Grow()
                    .MinWidth(0f)
                    .MinHeight(0f)
                    .Pad(new Edges(18f, 16f, 18f, 16f))
                    .Gap(8f))
                {
                    RenderPlanSummarySection(ui, p);
                    RenderPlanActionBanner(ui, p);
                    RenderPlanStepsSection(ui, p);

                    var status = _planStatusText;
                    var isFailure = _planStatusFailure;
                    if (status.Length == 0 && _planSummaryLoading && _planSummaryText.Length == 0 && !HasPlanSteps())
                    {
                        status = Loc.Instance["plan.status.loading"];
                        isFailure = false;
                    }

                    if (status.Length > 0)
                    {
                        ui.Text(status)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(isFailure ? p.StatusError : p.TextMuted)
                            .Wrap();
                    }
                }

                using (ui.Column()
                    .Width(300f)
                    .KeepSize()
                    .FillHeight()
                    .Pad(new Edges(16f, 16f, 16f, 16f))
                    .Gap(6f)
                    .BorderStart(1f, p.Border))
                {
                    RenderPlanNextSection(ui, p);
                    if (!hasSession)
                    {
                        ui.Text(Loc.Instance["plan.noSession"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Wrap()
                            .Pad(new Edges(0f, 8f, 0f, 0f));
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(
                    Loc.Instance["plan.copy"],
                    CopyPlanMarkdownCommand,
                    ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Large,
                    disabled: !hasSession);
                ui.ForgeButton(
                    Loc.Instance["plan.export"],
                    ExportPlanMarkdownCommand,
                    ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Large,
                    disabled: !hasSession);
                ui.ForgeButton(
                    Loc.Instance["plan.pr"],
                    PlanOpenPullRequestCommand,
                    ForgeButtonTier.Primary,
                    size: ForgeButtonSize.Large,
                    disabled: !CanPlanOpenPullRequest(),
                    tooltip: Loc.Instance["plan.pr.hint"]);
            }
        }
    }
}
