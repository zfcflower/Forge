using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private sealed class ReviewRowEntry
    {
        public required ReviewComment Comment { get; init; }
        public long Id => Comment.Id;
        public string RowId { get; init; } = string.Empty;
        public string ActionId { get; init; } = string.Empty;
        public int Ordinal { get; init; }
        public string OrdinalText { get; init; } = string.Empty;
        public string Body => Comment.Body;
        public string FilePath => Comment.FilePath;
        public string StatusText { get; init; } = string.Empty;
        public string MetaText { get; init; } = string.Empty;
        public string LineText { get; init; } = string.Empty;
        public string ReplyText { get; init; } = string.Empty;
        public bool HasLine { get; init; }
        public bool HasReply { get; init; }
        public bool IsDraft { get; init; }
        public bool IsClosed { get; init; }
        public bool IsSelectable { get; init; }
        public bool IsSelected { get; set; }
        public bool CanOpen { get; init; }
        public bool CanResolve { get; init; }
        public bool CanDismiss { get; init; }
        public bool CanAdjudicate { get; init; }
        public bool CanAnswer { get; init; }
        public bool HasAnyActions { get; init; }
        public bool IsStale => Comment.Stale;
    }

    private sealed class ReviewSendGroup
    {
        public required string Path { get; init; }
        public required IReadOnlyList<long> Ids { get; init; }
        public int Withdrawn;
    }

    private sealed class ReviewGroupEntry
    {
        public required string Path { get; init; }
        public string Title => Path.Length > 0 ? Path : Loc.Instance["review.panel.reviewLevel"];
        public bool CanOpen => Path.Length > 0;
        public bool IsExpanded { get; set; }
        public int DraftCount { get; init; }
        public int OpenCount { get; init; }
        public int ResolvedCount { get; init; }
        public int DisputedCount { get; init; }
        public string DisputedCountText { get; init; } = string.Empty;
        public string CountsText { get; init; } = string.Empty;
        public string DisputedLabel { get; init; } = string.Empty;
        public List<ReviewRowEntry> Drafts { get; } = [];
        public List<ReviewRowEntry> Open { get; } = [];
        public List<ReviewRowEntry> Resolved { get; } = [];
    }

    private readonly List<ReviewComment> _reviewCommentsRaw = [];
    private readonly List<ReviewGroupEntry> _reviewGroups = [];
    private readonly HashSet<long> _selectedReviewDrafts = [];
    private readonly HashSet<long> _selectedReviewClosed = [];
    private readonly HashSet<long> _outdatedRegionIds = [];
    private readonly HashSet<string> _expandedReviewPaths = new(StringComparer.Ordinal);
    private string? _reviewContextWorkspace;
    private string? _reviewContextSessionId;
    private long _reviewRefreshGeneration;
    private bool _reviewLoading;
    private string? _reviewLoadError;
    private bool _reviewBusy;
    private bool _reviewReloadRunning;
    private bool _reviewReloadQueued;
    private long _openReviewActionId;

    private string _reviewSummaryText = string.Empty;
    private bool _reviewSummaryFailure;
    private string _reviewSelectionLabel = Loc.Instance.Format("review.panel.selectedCount", "0");
    private string _reviewSendSelectedLabel = Loc.Instance.Format("review.panel.sendSelected", "0");
    private string _reviewDeleteSelectedLabel = Loc.Instance.Format("review.panel.deleteSelected", "0");
    private string _reviewArchiveSelectedLabel = Loc.Instance.Format("review.panel.archiveSelected", "0");
    private string _reviewSendAllLabel = Loc.Instance.Format("review.panel.sendAllCount", "0");
    private bool _reviewHasSelection;
    private bool _reviewHasSelectedDrafts;
    private bool _reviewHasSelectedClosed;
    private bool _reviewHasDrafts;
    private bool _reviewShowActionBar;
    private int _reviewDraftCount;
    private int _reviewSelectionCount;

    private bool ReviewContextMatches(string workspacePath, string sessionId)
    {
        if (_activeLiveSession is not { } session)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(session.Id, sessionId, StringComparison.Ordinal)
            && string.Equals(session.WorkspacePath, workspacePath, comparison);
    }

    private void InitializeReviewContext()
    {
        _reviewCommentsRaw.Clear();
        _reviewCommentsVersion++;
        _reviewGroups.Clear();
        _selectedReviewDrafts.Clear();
        _selectedReviewClosed.Clear();
        _outdatedRegionIds.Clear();
        _expandedReviewPaths.Clear();
        _deliveredUnmarkedDrafts.Clear();
        _openReviewActionId = 0;
        _reviewLoadError = null;
        _reviewLoading = false;
        _reviewSummaryText = string.Empty;
        _reviewSummaryFailure = false;
        _reviewContextWorkspace = _activeLiveSession?.WorkspacePath;
        _reviewContextSessionId = _activeLiveSession?.Id;
        UpdateReviewDerivedLabels();
        LoadReviewCommentsForActiveContext();
    }

    private void LoadReviewCommentsForActiveContext()
    {
        if (_activeLiveSession is not { } session)
        {
            _reviewRefreshGeneration++;
            _reviewCommentsRaw.Clear();
            _reviewCommentsVersion++;
            _reviewGroups.Clear();
            _reviewSummaryText = string.Empty;
            _reviewSummaryFailure = false;
            _reviewLoading = false;
            _reviewLoadError = null;
            UpdateReviewDerivedLabels();
            return;
        }

        var gen = Interlocked.Increment(ref _reviewRefreshGeneration);
        if (_reviewGroups.Count == 0)
        {
            _reviewLoading = true;
        }

        _reviewLoadError = null;
        _reviewContextWorkspace = session.WorkspacePath;
        _reviewContextSessionId = session.Id;
        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        RetryUnmarkedReviewDrafts();
        _ = Task.Run(async () =>
        {
            try
            {
                var comments = await _backend!.LoadReviewsAsync(workspace, sessionId).ConfigureAwait(false);
                var outdated = await ForgeBackendService.LoadOutdatedRegionIdsAsync(workspace, comments).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (gen != Interlocked.Read(ref _reviewRefreshGeneration) || !ReviewContextMatches(workspace, sessionId))
                    {
                        return;
                    }

                    ApplyReviewSnapshot(comments, outdated);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    if (gen != Interlocked.Read(ref _reviewRefreshGeneration) || !ReviewContextMatches(workspace, sessionId))
                    {
                        return;
                    }

                    _reviewLoading = false;
                    _reviewLoadError = ex.Message;
                    SetReviewSummary(ex.Message, failure: true);
                    UpdateReviewDerivedLabels();
                });
            }
        });
    }

    private void OnBackendReviewCompleted(Forge.Core.Tools.ReviewCompletion notice)
    {
        EnqueueUiUpdate(() =>
        {
            var isActiveSession = _activeLiveSession is not null
                && string.Equals(_activeLiveSession.Id, notice.SessionId, StringComparison.Ordinal);
            if (notice.Status is Forge.Core.Tools.ReviewCompletionStatus.Failed or Forge.Core.Tools.ReviewCompletionStatus.Stopped)
            {
                var subject = notice.StepId is { Length: > 0 } stepId
                    ? "step #" + stepId
                    : notice.Subject is { Length: > 0 } scope
                        ? scope
                        : "this review";
                var detail = string.IsNullOrWhiteSpace(notice.Detail) ? notice.Status.ToString() : notice.Detail;
                var message = Loc.Instance.Format("review.status", subject, detail);
                _statusMessage = message;
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Error,
                    new LocText("notifications.title.reviewFailed"),
                    new LocText("notifications.body.reviewFailed", [subject, detail]),
                    "review-failed:" + notice.SessionId + ":" + (notice.StepId ?? notice.Subject));
                if (isActiveSession && _planOverlayOpen)
                {
                    SetPlanStatus(message, true);
                }
            }

            if (isActiveSession && _planOverlayOpen)
            {
                LoadPlanData();
            }
        });
    }

    private void OnBackendReviewChanged(string workspacePath, string sessionId)
    {
        if (_activeLiveSession is null
            || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var planMatches = _planOverlayOpen
            && (workspacePath.Length == 0 || ReviewContextMatches(workspacePath, sessionId));
        if (planMatches)
        {
            EnqueueUiUpdate(() =>
            {
                if (_planOverlayOpen
                    && string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    LoadPlanData();
                }
            });
        }

        if (!ReviewContextMatches(workspacePath, sessionId))
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            RequestReviewReload();
            LoadLiveReviewMarks();
            ReloadChangesDocGuide();
        });
    }

    private void RequestReviewReload()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            return;
        }

        if (_reviewReloadRunning)
        {
            _reviewReloadQueued = true;
            return;
        }

        _reviewReloadRunning = true;
        var gen = Interlocked.Increment(ref _reviewRefreshGeneration);
        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<ReviewComment>? comments = null;
            IReadOnlyList<long> outdated = [];
            string? error = null;
            try
            {
                comments = await _backend.LoadReviewsAsync(workspace, sessionId).ConfigureAwait(false);
                outdated = await ForgeBackendService.LoadOutdatedRegionIdsAsync(workspace, comments).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                _reviewReloadRunning = false;
                if (gen == Interlocked.Read(ref _reviewRefreshGeneration) && ReviewContextMatches(workspace, sessionId))
                {
                    if (error is not null)
                    {
                        _reviewLoadError = error;
                        SetReviewSummary(error, failure: true);
                        UpdateReviewDerivedLabels();
                    }
                    else if (comments is not null)
                    {
                        ApplyReviewSnapshot(comments, outdated);
                    }
                }

                if (_reviewReloadQueued)
                {
                    _reviewReloadQueued = false;
                    RequestReviewReload();
                }
            });
        });
    }

    private readonly HashSet<long> _deliveredUnmarkedDrafts = [];
    private bool _unmarkedRetryRunning;

    private void ClearDeliveredUnmarkedIds(IReadOnlyList<long> ids)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            _deliveredUnmarkedDrafts.Remove(ids[i]);
        }
    }

    /// <summary>
    /// Retries marking the drafts a previous send delivered but could not mark as sent. Mirrors
    /// <c>ReviewSurfaceCore.RetryUnmarkedAsync</c>: ids that became sent or disappeared leave the ledger, and any that
    /// are still drafts stay blocked so a retry never sends the same message twice.
    /// </summary>
    private void RetryUnmarkedReviewDrafts()
    {
        if (_backend is not { } backend || _deliveredUnmarkedDrafts.Count == 0 || _unmarkedRetryRunning)
        {
            return;
        }

        _unmarkedRetryRunning = true;
        var ids = new List<long>(_deliveredUnmarkedDrafts).ToArray();
        _ = Task.Run(async () =>
        {
            IReadOnlyList<ReviewComment>? marked = null;
            try
            {
                marked = await backend.MarkReviewsSentAsync(ids).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                Forge.Logging.ForgeLog.Warn("review", $"retrying to mark review drafts sent failed: {ex.Message}");
            }

            EnqueueUiUpdate(() =>
            {
                _unmarkedRetryRunning = false;
                if (marked is null)
                {
                    return;
                }

                var released = false;
                for (var i = 0; i < ids.Length; i++)
                {
                    var id = ids[i];
                    if (!_deliveredUnmarkedDrafts.Contains(id))
                    {
                        continue;
                    }

                    var stillDraft = false;
                    for (var m = 0; m < marked.Count; m++)
                    {
                        if (marked[m].Id == id && marked[m].IsDraft)
                        {
                            stillDraft = true;
                            break;
                        }
                    }

                    if (!stillDraft)
                    {
                        _deliveredUnmarkedDrafts.Remove(id);
                        released = true;
                    }
                }

                if (released)
                {
                    RequestReviewReload();
                }
            });
        });
    }

    private void ApplyReviewSnapshot(IReadOnlyList<ReviewComment> comments, IReadOnlyList<long>? outdatedRegions = null)
    {
        if (_deliveredUnmarkedDrafts.Count > 0)
        {
            foreach (var id in new List<long>(_deliveredUnmarkedDrafts))
            {
                var present = false;
                var stillDraft = false;
                for (var i = 0; i < comments.Count; i++)
                {
                    if (comments[i].Id != id)
                    {
                        continue;
                    }

                    present = true;
                    stillDraft = comments[i].IsDraft;
                    break;
                }

                if (present && !stillDraft)
                {
                    _deliveredUnmarkedDrafts.Remove(id);
                }
            }
        }

        _reviewCommentsRaw.Clear();
        _reviewCommentsVersion++;
        for (var i = 0; i < comments.Count; i++)
        {
            _reviewCommentsRaw.Add(comments[i]);
        }

        _outdatedRegionIds.Clear();
        if (outdatedRegions is not null)
        {
            for (var i = 0; i < outdatedRegions.Count; i++)
            {
                _outdatedRegionIds.Add(outdatedRegions[i]);
            }
        }

        _reviewLoading = false;
        _reviewLoadError = null;
        if (_reviewSummaryFailure)
        {
            _reviewSummaryText = string.Empty;
            _reviewSummaryFailure = false;
        }

        RebuildReviewGroups();
        ValidateSurfaceComposers();
        RefreshOpenChangesDocComments();
    }

    private void SetReviewSummary(string text, bool failure)
    {
        _reviewSummaryText = text;
        _reviewSummaryFailure = failure && text.Length > 0;
    }

    private string DisplayReviewSummary()
    {
        if (_reviewSummaryText.Length > 0)
        {
            return _reviewSummaryText;
        }

        return _activeLiveSession is null ? Loc.Instance["changes.noSession"] : string.Empty;
    }

    private string FormatReviewLine(ReviewComment comment)
    {
        if (comment.Region is { } region)
        {
            var where = Loc.Instance["review.panel.region"] + " · " + region.Describe();
            return _outdatedRegionIds.Contains(comment.Id) ? where + " · " + Loc.Instance["review.panel.stale"] : where;
        }

        var range = comment.NewLineStart == comment.NewLineEnd
            ? "L" + comment.NewLineStart.ToString(CultureInfo.InvariantCulture)
            : "L" + comment.NewLineStart.ToString(CultureInfo.InvariantCulture)
                + "–" + comment.NewLineEnd.ToString(CultureInfo.InvariantCulture);
        return comment.Side == ReviewCommentSide.Base
            ? Loc.Instance["review.panel.baseSide"] + " · " + range
            : range;
    }

    private static string FormatReviewMeta(ReviewComment comment)
    {
        var who = comment.Author == ReviewAuthor.Reviewer
            ? Loc.Instance["agents.groupReview"]
            : Loc.Instance["review.panel.author.user"];
        var severity = comment.Severity switch
        {
            ReviewSeverity.Minor => Loc.Instance["review.panel.severity.minor"],
            ReviewSeverity.Major => Loc.Instance["review.panel.severity.major"],
            ReviewSeverity.Blocking => Loc.Instance["review.panel.severity.blocking"],
            _ => string.Empty,
        };
        return severity.Length > 0 ? who + " · " + severity : who;
    }

    private static string FormatReviewStatus(ReviewComment comment)
    {
        if (comment.IsDraft)
        {
            return Loc.Instance["review.draft"];
        }

        if (comment.IsResolved)
        {
            return Loc.Instance["review.resolved"];
        }

        return comment.State switch
        {
            ReviewCommentState.Dismissed => Loc.Instance["review.panel.state.dismissed"],
            ReviewCommentState.Disputed => Loc.Instance["review.panel.state.disputed"],
            ReviewCommentState.Awaiting => Loc.Instance["review.panel.state.awaiting"],
            _ => Loc.Instance["review.unresolved"],
        };
    }

    private void RebuildReviewGroups()
    {
        _reviewGroups.Clear();

        var liveDrafts = new HashSet<long>();
        var liveClosed = new HashSet<long>();
        var pathOrder = new List<string>();
        var buckets = new Dictionary<string, List<ReviewComment>>(StringComparer.Ordinal);
        var latestByPath = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var latestIdByPath = new Dictionary<string, long>(StringComparer.Ordinal);

        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            var comment = _reviewCommentsRaw[i];
            if (comment.IsDraft)
            {
                liveDrafts.Add(comment.Id);
            }
            else if (!comment.IsOpen)
            {
                liveClosed.Add(comment.Id);
            }

            var path = comment.FilePath;
            if (!buckets.TryGetValue(path, out var list))
            {
                list = [];
                buckets[path] = list;
                pathOrder.Add(path);
                latestByPath[path] = comment.CreatedAt;
                latestIdByPath[path] = comment.Id;
            }
            else
            {
                if (comment.CreatedAt > latestByPath[path])
                {
                    latestByPath[path] = comment.CreatedAt;
                }

                if (comment.Id > latestIdByPath[path])
                {
                    latestIdByPath[path] = comment.Id;
                }
            }

            list.Add(comment);
        }

        _selectedReviewDrafts.IntersectWith(liveDrafts);
        _selectedReviewClosed.IntersectWith(liveClosed);

        pathOrder.Sort((a, b) =>
        {
            var byTime = latestByPath[b].CompareTo(latestByPath[a]);
            return byTime != 0 ? byTime : latestIdByPath[b].CompareTo(latestIdByPath[a]);
        });

        for (var p = 0; p < pathOrder.Count; p++)
        {
            var path = pathOrder[p];
            var list = buckets[path];
            var disputed = 0;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].State == ReviewCommentState.Disputed)
                {
                    disputed++;
                }
            }

            var drafts = new List<ReviewRowEntry>();
            var open = new List<ReviewRowEntry>();
            var closed = new List<ReviewRowEntry>();
            var ordinal = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var comment = list[i];
                var isDraft = comment.IsDraft;
                var isClosed = !isDraft && !comment.IsOpen;
                var isOpen = !isDraft && !isClosed;
                if (isDraft)
                {
                    ordinal++;
                }

                var canOpen = comment.FilePath.Length > 0;
                var isPlain = isOpen && comment.Status == ReviewCommentStatus.Sent && comment.State == ReviewCommentState.None;
                var row = new ReviewRowEntry
                {
                    Comment = comment,
                    RowId = "review_" + comment.Id.ToString(CultureInfo.InvariantCulture),
                    ActionId = "review_action_" + comment.Id.ToString(CultureInfo.InvariantCulture),
                    Ordinal = isDraft ? ordinal : 0,
                    OrdinalText = isDraft ? ordinal.ToString(CultureInfo.InvariantCulture) + "." : string.Empty,
                    StatusText = FormatReviewStatus(comment),
                    MetaText = FormatReviewMeta(comment),
                    LineText = FormatReviewLine(comment),
                    HasLine = !comment.IsReviewLevel,
                    ReplyText = string.IsNullOrWhiteSpace(comment.ReplyVerdict) ? string.Empty : "↳ " + (comment.ReplyText ?? string.Empty),
                    HasReply = !string.IsNullOrWhiteSpace(comment.ReplyVerdict),
                    IsDraft = isDraft,
                    IsClosed = isClosed,
                    IsSelectable = isDraft || isClosed,
                    IsSelected = (isDraft && _selectedReviewDrafts.Contains(comment.Id))
                        || (isClosed && _selectedReviewClosed.Contains(comment.Id)),
                    CanOpen = canOpen,
                    CanResolve = isPlain,
                    CanDismiss = isPlain,
                    CanAdjudicate = isOpen && comment.State == ReviewCommentState.Disputed,
                    CanAnswer = isOpen && comment.State == ReviewCommentState.Awaiting,
                    HasAnyActions = isDraft || isPlain || (isOpen && comment.State is ReviewCommentState.Disputed or ReviewCommentState.Awaiting),
                };

                if (isDraft)
                {
                    drafts.Add(row);
                }
                else if (isOpen)
                {
                    open.Add(row);
                }
                else
                {
                    closed.Add(row);
                }
            }

            var counts = InspectorStrings.ReviewPanelFileCounts(
                drafts.Count.ToString(CultureInfo.InvariantCulture),
                open.Count.ToString(CultureInfo.InvariantCulture),
                closed.Count.ToString(CultureInfo.InvariantCulture));
            var group = new ReviewGroupEntry
            {
                Path = path,
                IsExpanded = _expandedReviewPaths.Contains(path),
                DraftCount = drafts.Count,
                OpenCount = open.Count,
                ResolvedCount = closed.Count,
                DisputedCount = disputed,
                DisputedCountText = disputed.ToString(CultureInfo.InvariantCulture),
                CountsText = counts,
                DisputedLabel = disputed > 0 ? InspectorStrings.ReviewPanelDisputedCount(disputed) : string.Empty,
            };
            group.Drafts.AddRange(drafts);
            group.Open.AddRange(open);
            group.Resolved.AddRange(closed);
            _reviewGroups.Add(group);
        }

        UpdateReviewDerivedLabels();
    }

    private void UpdateReviewDerivedLabels()
    {
        var draftTotal = 0;
        var selectedDraftCount = 0;
        var selectedClosedCount = 0;
        for (var g = 0; g < _reviewGroups.Count; g++)
        {
            var group = _reviewGroups[g];
            draftTotal += group.DraftCount;
            for (var i = 0; i < group.Drafts.Count; i++)
            {
                if (group.Drafts[i].IsSelected)
                {
                    selectedDraftCount++;
                }
            }

            for (var i = 0; i < group.Resolved.Count; i++)
            {
                if (group.Resolved[i].IsSelected)
                {
                    selectedClosedCount++;
                }
            }
        }

        _reviewDraftCount = draftTotal;
        _reviewSelectionCount = selectedDraftCount + selectedClosedCount;
        _reviewSelectionLabel = Loc.Instance.Format("review.panel.selectedCount", _reviewSelectionCount.ToString(CultureInfo.InvariantCulture));
        _reviewSendSelectedLabel = Loc.Instance.Format("review.panel.sendSelected", selectedDraftCount.ToString(CultureInfo.InvariantCulture));
        _reviewDeleteSelectedLabel = Loc.Instance.Format("review.panel.deleteSelected", selectedDraftCount.ToString(CultureInfo.InvariantCulture));
        _reviewArchiveSelectedLabel = Loc.Instance.Format("review.panel.archiveSelected", selectedClosedCount.ToString(CultureInfo.InvariantCulture));
        _reviewSendAllLabel = Loc.Instance.Format("review.panel.sendAllCount", draftTotal.ToString(CultureInfo.InvariantCulture));
        _reviewHasSelection = _reviewSelectionCount > 0;
        _reviewHasSelectedDrafts = selectedDraftCount > 0;
        _reviewHasSelectedClosed = selectedClosedCount > 0;
        _reviewHasDrafts = draftTotal > 0;
        _reviewShowActionBar = draftTotal > 0 || _reviewHasSelection;
    }

    [Command]
    private void RetryReviews()
    {
        _reviewLoadError = null;
        LoadReviewCommentsForActiveContext();
    }

    [Command]
    private void ToggleReviewGroup(string path)
    {
        if (path is null)
        {
            return;
        }

        if (!_expandedReviewPaths.Remove(path))
        {
            _expandedReviewPaths.Add(path);
        }

        for (var i = 0; i < _reviewGroups.Count; i++)
        {
            if (string.Equals(_reviewGroups[i].Path, path, StringComparison.Ordinal))
            {
                _reviewGroups[i].IsExpanded = _expandedReviewPaths.Contains(path);
                break;
            }
        }
    }

    [Command]
    private void ToggleReviewRowSelected(long id)
    {
        for (var g = 0; g < _reviewGroups.Count; g++)
        {
            var group = _reviewGroups[g];
            for (var i = 0; i < group.Drafts.Count; i++)
            {
                var row = group.Drafts[i];
                if (row.Id == id)
                {
                    row.IsSelected = !row.IsSelected;
                    if (row.IsSelected)
                    {
                        _selectedReviewDrafts.Add(id);
                    }
                    else
                    {
                        _selectedReviewDrafts.Remove(id);
                    }

                    UpdateReviewDerivedLabels();
                    return;
                }
            }

            for (var i = 0; i < group.Resolved.Count; i++)
            {
                var row = group.Resolved[i];
                if (row.Id == id)
                {
                    row.IsSelected = !row.IsSelected;
                    if (row.IsSelected)
                    {
                        _selectedReviewClosed.Add(id);
                    }
                    else
                    {
                        _selectedReviewClosed.Remove(id);
                    }

                    UpdateReviewDerivedLabels();
                    return;
                }
            }
        }
    }

    [Command]
    private void ToggleReviewActionMenu(long id)
    {
        _openReviewActionId = _openReviewActionId == id ? 0 : id;
    }

    [Command]
    private void DismissReviewActionMenu() => _openReviewActionId = 0;

    private ReviewRowEntry? FindReviewRow(long id)
    {
        for (var g = 0; g < _reviewGroups.Count; g++)
        {
            var group = _reviewGroups[g];
            for (var i = 0; i < group.Drafts.Count; i++)
            {
                if (group.Drafts[i].Id == id)
                {
                    return group.Drafts[i];
                }
            }

            for (var i = 0; i < group.Open.Count; i++)
            {
                if (group.Open[i].Id == id)
                {
                    return group.Open[i];
                }
            }

            for (var i = 0; i < group.Resolved.Count; i++)
            {
                if (group.Resolved[i].Id == id)
                {
                    return group.Resolved[i];
                }
            }
        }

        return null;
    }

    private void OpenReviewCodeFile(string relativePath, int startLine = 0, int endLine = 0, long commentId = 0)
    {
        if (relativePath.Length == 0)
        {
            return;
        }

        var rootDir = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var fullPath = string.IsNullOrEmpty(rootDir) ? relativePath : Path.Combine(rootDir, relativePath);
        var isRegion = commentId > 0 && FindReviewCommentById(commentId)?.Region is not null;
        OpenCodeFileTab(
            fullPath,
            relativePath,
            revealStartLine: startLine,
            revealEndLine: endLine,
            revealCommentId: commentId,
            startMarkdownPreview: isRegion && IsChangesDocMarkdownPath(relativePath));
    }

    private bool TrySelectChangedFile(string relativePath, ReviewCommentSide side, int startLine, long commentId = 0)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (FindChangesDocumentState() is { } docState)
        {
            for (var i = 0; i < docState.Files.Count; i++)
            {
                if (StringEqualsPath(docState.Files[i].Path, normalized))
                {
                    OpenChangesDocumentTab(normalized, startLine, side, commentId);
                    return true;
                }
            }
        }

        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (StringEqualsPath(_activeChangedFiles[i].Path, normalized))
            {
                SelectChangedFile(i, startLine, side, commentId);
                return true;
            }
        }

        return false;
    }

    private void OpenReviewChangedDiff(
        string relativePath,
        ReviewCommentSide side,
        int startLine = 0,
        int endLine = 0,
        long commentId = 0)
    {
        if (TrySelectChangedFile(relativePath, side, startLine, commentId))
        {
            return;
        }

        if (_activeLiveSession is null)
        {
            _statusMessage = Loc.Instance["changes.noSession"];
            return;
        }

        OpenChangesDocumentTab(relativePath, startLine, side, commentId);
    }

    [Command]
    private void OpenChangesMarkdownLink(MarkdownDocument document)
    {
        if (document.LinkClicked is { Length: > 0 } url)
        {
            OpenResolvedLink(url);
        }
    }

    private void OpenReviewRowTarget(ReviewRowEntry row)
    {
        if (!row.CanOpen)
        {
            return;
        }

        if (row.Comment.Region is not null)
        {
            OpenReviewCodeFile(row.Comment.FilePath, 0, 0, row.Comment.Id);
            return;
        }

        if (row.Comment.Side == ReviewCommentSide.Base)
        {
            OpenReviewChangedDiff(row.Comment.FilePath, ReviewCommentSide.Base, row.Comment.NewLineStart, row.Comment.NewLineEnd, row.Comment.Id);
        }
        else if (row.Comment.NewLineStart > 0
            && !File.Exists(Path.Combine(_activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty, row.Comment.FilePath)))
        {
            // A worktree-side comment whose file is gone (deleted or renamed) still opens its deletion diff.
            OpenReviewChangedDiff(row.Comment.FilePath, ReviewCommentSide.Worktree, row.Comment.NewLineStart, row.Comment.NewLineEnd, row.Comment.Id);
        }
        else
        {
            OpenReviewCodeFile(row.Comment.FilePath, row.Comment.NewLineStart, row.Comment.NewLineEnd, row.Comment.Id);
        }
    }

    [Command]
    private void OpenReviewRow(long id)
    {
        var row = FindReviewRow(id);
        if (row is not null)
        {
            OpenReviewRowTarget(row);
        }
    }

    [Command]
    private void OpenReviewGroup(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        for (var g = 0; g < _reviewGroups.Count; g++)
        {
            var group = _reviewGroups[g];
            if (!string.Equals(group.Path, path, StringComparison.Ordinal))
            {
                continue;
            }

            var first = FirstOpenable(group.Open)
                ?? FirstOpenable(group.Drafts)
                ?? FirstOpenable(group.Resolved);
            if (first is not null)
            {
                OpenReviewRowTarget(first);
            }
            else
            {
                OpenReviewCodeFile(path);
            }

            return;
        }
    }

    private static ReviewRowEntry? FirstOpenable(List<ReviewRowEntry> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].CanOpen)
            {
                return rows[i];
            }
        }

        return null;
    }

    private ChangedFileEntry? FindActiveChangedFile(string relativePath)
    {
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            var entry = _activeChangedFiles[i];
            if (string.Equals(NormalizeRelativePath(entry.Path), NormalizeRelativePath(relativePath), StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    [Command]
    private void FinishReviewGroup(string path)
    {
        if (string.IsNullOrEmpty(path) || _reviewBusy)
        {
            return;
        }

        if (_backend is null || _activeLiveSession is not { } session)
        {
            SetReviewSummary(Loc.Instance["changes.noSession"], failure: false);
            return;
        }

        var entry = FindActiveChangedFile(path);
        if (entry is null || entry.Fingerprint.Length == 0)
        {
            SetReviewSummary(path + " 已不在变更集里，没有可以标为完成的对象。", failure: true);
            return;
        }

        var fingerprint = entry.Fingerprint;
        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<FileBlockingCount>? blocking = null;
            string? error = null;
            try
            {
                blocking = await _backend.LoadOpenReviewBlockingAsync(workspace, sessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error is null && blocking is not null)
            {
                var open = 0;
                for (var i = 0; i < blocking.Count; i++)
                {
                    if (string.Equals(blocking[i].FilePath, path, StringComparison.Ordinal))
                    {
                        open = blocking[i].Count;
                        break;
                    }
                }

                if (open > 0)
                {
                    EnqueueUiUpdate(() =>
                    {
                        _reviewBusy = false;
                        if (ReviewContextMatches(workspace, sessionId))
                        {
                            SetReviewSummary(
                                path + " 还有 " + open.ToString(CultureInfo.InvariantCulture) + " 条未解决的评审发现：先解决或驳回它们，再完成这个文件。",
                                failure: true);
                        }
                    });
                    return;
                }

                try
                {
                    await _backend.SetReviewedMarkAsync(workspace, sessionId, path, fingerprint, viewed: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }

            EnqueueUiUpdate(() =>
            {
                _reviewBusy = false;
                if (!ReviewContextMatches(workspace, sessionId))
                {
                    return;
                }

                if (error is not null)
                {
                    SetReviewSummary(error, failure: true);
                }
                else
                {
                    MarkChangedFileViewedLocally(path, fingerprint);
                    RefreshOpenChangesDocMarks();
                    SetReviewSummary(path + "：已完成。", failure: false);
                }
            });
        });
    }

    private static ComposerPromptState NewReviewPrompt(string prompt) =>
        new(prompt, [], [], ForgeOrchestrationChoice.Auto, null, null, null, null);

    private void QueueReviewMessage(string prompt) =>
        EnqueueComposerPromptFromPanel(NewReviewPrompt(prompt), onWithdrawn: null);

    private void QueueReviewMessage(string prompt, Action onWithdrawn) =>
        EnqueueComposerPromptFromPanel(NewReviewPrompt(prompt), onWithdrawn);

    private void RestoreReviewGroupQuietly(string path, IReadOnlyList<long> ids, string? restoreSessionId = null)
    {
        if (_backend is not { } backend)
        {
            return;
        }

        _ = Task.Run(() => RestoreReviewDraftsWithOwnerAsync(backend, path, ids, restoreSessionId));
    }

    /// <summary>
    /// Restores withdrawn drafts, returns their ownership to <paramref name="restoreSessionId"/> when the send had
    /// reassigned them, and drops the unmarked ledger entries only after the restore actually succeeded.
    /// </summary>
    private async Task<bool> RestoreReviewDraftsWithOwnerAsync(
        ForgeBackendService backend,
        string path,
        IReadOnlyList<long> ids,
        string? restoreSessionId)
    {
        try
        {
            await backend.RestoreReviewDraftsAsync(ids).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Forge.Logging.ForgeLog.Warn("review", $"restoring review drafts of {path} after withdrawal failed: {ex.Message}");
            return false;
        }

        if (restoreSessionId is { Length: > 0 })
        {
            try
            {
                await backend.ReassignReviewSessionAsync(ids, restoreSessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                Forge.Logging.ForgeLog.Warn("review", $"returning withdrawn review drafts of {path} to session '{restoreSessionId}' failed: {ex.Message}");
            }
        }

        EnqueueUiUpdate(() => ClearDeliveredUnmarkedIds(ids));
        return true;
    }

    private static string FormatReviewSendSummary(
        int sentFiles,
        List<(string Path, string Reason)> failures)
    {
        if (failures.Count == 0)
        {
            return InspectorStrings.ReviewPanelSentFiles(sentFiles);
        }

        var parts = new List<string>(failures.Count);
        for (var i = 0; i < failures.Count; i++)
        {
            var name = failures[i].Path.Length > 0 ? failures[i].Path : Loc.Instance["review.panel.reviewLevel"];
            parts.Add(Loc.Instance.Format("review.panel.sendFailure", name, failures[i].Reason));
        }

        var joined = parts[0];
        for (var i = 1; i < parts.Count; i++)
        {
            joined = Loc.Instance.Format("review.panel.sendFailures", joined, parts[i]);
        }

        return Loc.Instance.Format(
            "review.panel.sendFailed",
            InspectorStrings.ReviewPanelSentFiles(sentFiles),
            InspectorStrings.ReviewPanelUnsentFiles(failures.Count),
            joined);
    }

    private void SendReviewDrafts(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0 || _reviewBusy)
        {
            return;
        }

        var validDraftIds = new List<long>();
        var selectedComments = new List<ReviewComment>();
        var skippedUnmarked = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            if (_deliveredUnmarkedDrafts.Contains(id))
            {
                skippedUnmarked++;
                continue;
            }

            for (var c = 0; c < _reviewCommentsRaw.Count; c++)
            {
                if (_reviewCommentsRaw[c].Id == id && _reviewCommentsRaw[c].IsDraft && !ContainsId(validDraftIds, id))
                {
                    validDraftIds.Add(id);
                    selectedComments.Add(_reviewCommentsRaw[c]);
                    break;
                }
            }
        }

        if (skippedUnmarked > 0)
        {
            RetryUnmarkedReviewDrafts();
            if (validDraftIds.Count == 0)
            {
                SetReviewSummary("这些草稿此前已交给会话，状态尚未同步；已重试标记，请稍后再试。", failure: true);
                FinishPendingReviewComposer(false, "草稿已交给会话，正在重试同步状态。");
                return;
            }
        }
        else if (validDraftIds.Count == 0)
        {
            return;
        }

        if (TryBeginCodeSaveBeforeReviewSend(validDraftIds, selectedComments))
        {
            return;
        }

        if (_backend is null || _activeLiveSession is not { } session)
        {
            SetReviewSummary(Loc.Instance["changes.noSession"], failure: false);
            FinishPendingReviewComposer(false, Loc.Instance["changes.noSession"]);
            return;
        }

        // One atomic message per file/side group, mirroring the desktop ReviewSender: read the drafts fresh from the store
        // so a draft deleted or sent by another surface meanwhile is neither quoted nor reported missing.
        var wanted = new HashSet<long>(validDraftIds);
        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        var backend = _backend;
        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<ReviewComment>? drafts = null;
            string? readError = null;
            try
            {
                drafts = await backend.LoadReviewDraftsAsync(workspace, sessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                readError = ex.Message;
            }

            if (readError is not null || drafts is null)
            {
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    if (ReviewContextMatches(workspace, sessionId))
                    {
                        SetReviewSummary(readError ?? "读取草稿失败", failure: true);
                    }

                    FinishPendingReviewComposer(false, readError ?? "读取草稿失败");
                });
                return;
            }

            var groupKeys = new List<(string Path, ReviewCommentSide Side)>();
            var groups = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            for (var i = 0; i < drafts.Count; i++)
            {
                var draft = drafts[i];
                if (!wanted.Contains(draft.Id))
                {
                    continue;
                }

                var key = draft.FilePath + "\u0001" + ((int)draft.Side).ToString(CultureInfo.InvariantCulture);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                    groupKeys.Add((draft.FilePath, draft.Side));
                }

                list.Add(draft.Id);
            }

            groupKeys.Sort(static (a, b) =>
            {
                var byPath = string.CompareOrdinal(a.Path, b.Path);
                return byPath != 0 ? byPath : a.Side.CompareTo(b.Side);
            });

            var dispatchGroups = new List<(string Path, List<long> Ids)>(groupKeys.Count);
            for (var i = 0; i < groupKeys.Count; i++)
            {
                var key = groupKeys[i].Path + "\u0001" + ((int)groupKeys[i].Side).ToString(CultureInfo.InvariantCulture);
                dispatchGroups.Add((groupKeys[i].Path, groups[key]));
            }

            var dispatches = new List<(string Path, List<long> RequestedIds, ReviewDispatch? Dispatch, string? Error)>(dispatchGroups.Count);
            for (var i = 0; i < dispatchGroups.Count; i++)
            {
                try
                {
                    var dispatch = await backend
                        .BuildReviewDispatchAsync(workspace, sessionId, dispatchGroups[i].Path, dispatchGroups[i].Ids)
                        .ConfigureAwait(false);
                    dispatches.Add((dispatchGroups[i].Path, dispatchGroups[i].Ids, dispatch, null));
                }
                catch (Exception ex)
                {
                    dispatches.Add((dispatchGroups[i].Path, dispatchGroups[i].Ids, null, ex.Message));
                }
            }

            SessionInfo? target = null;
            string? routeError = null;
            try
            {
                target = await backend.ResolveReviewTargetSessionAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                Forge.Logging.ForgeLog.Warn("review", $"resolving the review target session for '{sessionId}' failed: {ex.Message}");
                routeError = ex.Message;
            }

            var reassigned = false;
            var reassignIds = new List<long>();
            if (target is not null && !string.Equals(target.Id, sessionId, StringComparison.Ordinal))
            {
                for (var i = 0; i < dispatches.Count; i++)
                {
                    if (dispatches[i].Dispatch is { } dispatch)
                    {
                        reassignIds.AddRange(dispatch.CommentIds);
                    }
                }

                if (reassignIds.Count > 0)
                {
                    try
                    {
                        await backend.ReassignReviewSessionAsync(reassignIds, target!.Id).ConfigureAwait(false);
                        reassigned = true;
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                    {
                        Forge.Logging.ForgeLog.Warn("review", $"reassigning review comments from '{sessionId}' to '{target!.Id}' failed: {ex.Message}");
                        routeError = ex.Message;
                    }
                }
            }

            EnqueueUiUpdate(() =>
            {
                if (!ReviewContextMatches(workspace, sessionId))
                {
                    _reviewBusy = false;
                    if (reassigned)
                    {
                        RollbackReviewReassignQuietly(reassignIds, sessionId);
                    }

                    return;
                }

                var failures = new List<(string Path, string Reason)>();
                var ready = new List<(string Path, ReviewDispatch Dispatch)>(dispatches.Count);
                for (var i = 0; i < dispatches.Count; i++)
                {
                    var item = dispatches[i];
                    if (item.Dispatch is null)
                    {
                        failures.Add((item.Path, item.Error ?? Loc.Instance["review.panel.reason.noDrafts"]));
                        continue;
                    }

                    if (target is null || routeError is not null)
                    {
                        failures.Add((item.Path, Loc.Instance["review.panel.reason.sessionGone"]));
                        continue;
                    }

                    ready.Add((item.Path, item.Dispatch));
                }

                if (ready.Count == 0)
                {
                    _reviewBusy = false;
                    if (reassigned)
                    {
                        RollbackReviewReassignQuietly(reassignIds, sessionId);
                    }

                    SetReviewSummary(FormatReviewSendSummary(0, failures), failure: false);
                    FinishPendingReviewComposer(false, failures.Count > 0 ? failures[0].Reason : "发送失败");
                    return;
                }

                if (!string.Equals(target!.Id, _activeLiveSession?.Id, StringComparison.Ordinal))
                {
                    var routeSession = FindReviewRouteSession(target);
                    if (CanDeliverReviewInactiveSession(routeSession))
                    {
                        QueueAndMarkReviewGroups(ready, workspace, sessionId, failures, reassigned, reassignIds, routeSession);
                        return;
                    }

                    OpenLiveSidebarSession(
                        routeSession,
                        afterLoaded: () => QueueAndMarkReviewGroups(
                            ready,
                            workspace,
                            sessionId,
                            failures,
                            reassigned,
                            reassignIds,
                            backgroundSession: null),
                        afterLoadFailed: () =>
                        {
                            for (var i = 0; i < ready.Count; i++)
                            {
                                failures.Add((ready[i].Path, Loc.Instance["review.panel.reason.sessionGone"]));
                            }

                            if (reassigned)
                            {
                                RollbackReviewReassignQuietly(reassignIds, sessionId);
                            }

                            FinishReviewSend(workspace, sessionId, 0, failures);
                        });
                    return;
                }

                QueueAndMarkReviewGroups(ready, workspace, sessionId, failures, reassigned, reassignIds, backgroundSession: null);
            });
        });
    }

    private ForgeConfiguredModel? ResolveReviewFallbackModel(SessionInfo session)
    {
        if (session.Model is { Model.Length: > 0 } stored)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var model = _configuredModels[i];
                if (model.IsConfigured
                    && string.Equals(model.ModelId, stored.Model, StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(stored.ProviderId)
                        || string.Equals(model.ProviderId, stored.ProviderId, StringComparison.Ordinal)))
                {
                    return model;
                }
            }
        }

        return GetComposerCurrentConfiguredModel() is { IsConfigured: true } active ? active : null;
    }

    private CachedComposerState EnsureBackgroundComposerState(SessionInfo session)
    {
        if (!_composerSessionStates.TryGetValue(session.Id, out var composerState))
        {
            composerState = new CachedComposerState();
            _composerSessionStates[session.Id] = composerState;
            _composerSessionStateOrder.Remove(session.Id);
            _composerSessionStateOrder.Add(session.Id);
        }

        if (ResolveBackgroundSessionModel(session, composerState) is not { IsConfigured: true })
        {
            var fallback = ResolveReviewFallbackModel(session);
            if (fallback is not null)
            {
                composerState.SelectedModelId = fallback.ModelId;
                composerState.SelectedProviderId = fallback.ProviderId;
                composerState.SelectedEffort = session.Model?.Thinking ?? _selectedThinkingEffort;
                composerState.AgentKind ??= _composerAgentKind;
                if (composerState.DiscoveredSkills.Count == 0)
                {
                    composerState.DiscoveredSkills = [.. _discoveredSkills];
                }
            }
        }

        return composerState;
    }

    private bool CanDeliverReviewInactiveSession(SessionInfo session)
    {
        if (_backend is null
            || session.Status != SessionStatus.Active
            || string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal)
            || IsBackgroundSessionWorkspaceBlocked(session))
        {
            return false;
        }

        if (_sessionUiStates.ContainsKey(session.Id))
        {
            var composerState = EnsureBackgroundComposerState(session);
            return ResolveBackgroundSessionModel(session, composerState) is { IsConfigured: true };
        }

        return !_backend.HasActiveTurn(session.Id)
            && ResolveReviewFallbackModel(session) is { IsConfigured: true };
    }

    internal bool SuppressReviewBackendLaunchForTest { get; set; }

    internal bool HasActiveTurnForTest(string sessionId) => _backend?.HasActiveTurn(sessionId) ?? false;

    internal bool IsSessionMarkedUnreadForTest(string sessionId)
    {
        if (_locallyUnreadIds.Contains(sessionId))
        {
            return true;
        }

        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                return _liveSessions[i].Unread;
            }
        }

        return false;
    }

    internal Task<IReadOnlyList<Forge.Abstractions.StoredMessage>> LoadSessionMessagesForTestAsync(string sessionId) =>
        _backend is { } backend
            ? backend.LoadSessionMessagesAsync(sessionId, 200)
            : Task.FromResult<IReadOnlyList<Forge.Abstractions.StoredMessage>>([]);

    internal string LastUncachedReviewPromptForTest { get; private set; } = string.Empty;

    internal string LastUncachedReviewTargetSessionForTest { get; private set; } = string.Empty;

    internal string LastUncachedReviewModelForTest { get; private set; } = string.Empty;

    internal int QueuedReviewPromptsForSessionForTest(string sessionId) =>
        _composerSessionStates.TryGetValue(sessionId, out var state) && state.Queue is { } queue
            ? queue.Entries.Count
            : 0;

    internal string LastQueuedReviewPromptForSessionForTest(string sessionId)
    {
        if (_composerSessionStates.TryGetValue(sessionId, out var state)
            && state.Queue is { Entries.Count: > 0 } queue)
        {
            return queue.Entries[queue.Entries.Count - 1].Text;
        }

        return string.Empty;
    }

    private bool TryQueueReviewMessageToBackgroundSession(SessionInfo session, string prompt, Action onWithdrawn)
    {
        if (!_composerSessionStates.TryGetValue(session.Id, out var composerState))
        {
            return false;
        }

        var queue = composerState.Queue;
        if (queue is null)
        {
            queue = new CachedComposerQueue([], 0);
            composerState.Queue = queue;
        }

        var entry = CreateComposerQueueEntry(NewReviewPrompt(prompt), [], isInterjection: false, handle: null);
        entry.InboxSessionId = session.Id;
        entry.OnWithdrawn = onWithdrawn;
        PersistComposerQueueInbox(entry, SessionInboxDelivery.Queue);
        queue.Entries.Add(entry);
        if (!SuppressReviewBackendLaunchForTest
            && _backend is not null
            && !_backgroundTurnsRunning.ContainsKey(session.Id)
            && !_backend.HasActiveTurn(session.Id))
        {
            TryDispatchBackgroundQueuedPrompt(session.Id);
        }

        return true;
    }

    private bool TryDeliverReviewMessageToUncachedSession(SessionInfo session, string prompt)
    {
        if (_backend is not { } backend || ResolveReviewFallbackModel(session) is not { IsConfigured: true } model)
        {
            return false;
        }

        var effort = session.Model?.Thinking ?? _selectedThinkingEffort;
        var promptState = NewReviewPrompt(prompt);
        var message = BuildComposerChatMessage(promptState);
        var rootDefinition = BuildLiveRootDefinition(model, effort);
        if (SuppressReviewBackendLaunchForTest)
        {
            LastUncachedReviewPromptForTest = prompt;
            LastUncachedReviewTargetSessionForTest = session.Id;
            LastUncachedReviewModelForTest = model.ModelId;
            return true;
        }

        var sessionId = session.Id;
        _backgroundTurnsRunning.TryAdd(sessionId, 0);
        _turnsInFlight.TryAdd(sessionId, 0);
        _ = Task.Run(async () =>
        {
            var report = new RootReportText();
            var outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, "turn aborted");
            try
            {
                await backend.RunAgentTurnAsync(
                    session,
                    model,
                    effort,
                    message,
                    report.Observe,
                    (req, approvalId) => EnqueueUiUpdate(() => QueueReviewApprovalForSession(sessionId, req, approvalId)),
                    rootDefinition: rootDefinition,
                    onQuestionRequested: (request, questionId) => EnqueueUiUpdate(() => HandleLiveQuestionRequest(sessionId, request, questionId)),
                    generateTitle: false).ConfigureAwait(false);
                outcome = DeliveredOutcomeOf(report, SessionReplyStatus.Completed, null);
            }
            catch (OperationCanceledException)
            {
                outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Stopped, Loc.Instance["settings.mcp.row.stopped"]);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("review", $"direct review delivery to session '{sessionId}' failed: {ex.Message}");
                outcome = new SessionTurnOutcome(report.Report, SessionReplyStatus.Failed, ex.Message);
            }
            finally
            {
                EnqueueUiUpdate(() =>
                {
                    _backgroundTurnsRunning.TryRemove(sessionId, out _);
                    _turnsInFlight.TryRemove(sessionId, out _);
                    FinishDeliveredTurnOnUi(sessionId, outcome.Status, outcome.Reason);
                    NotifyTodoTurnCompleted(sessionId);
                    RefreshLiveSidebarTree();
                    FlushPendingSessionMessages(sessionId);
                });
            }
        });
        return true;
    }

    internal bool ReviewSendBusyForTest => _reviewBusy;

    internal string ActiveComposerLastQueuedPromptForTest =>
        _composerQueue.Count > 0 ? _composerQueue[_composerQueue.Count - 1].Text : string.Empty;

    internal bool ActiveReviewComposerOpenForTest => ActiveReviewComposer() is { IsOpen: true };

    internal void CloseReviewComposerForTest() => ActiveReviewComposer()?.Close();

    internal bool HasReviewCommentForTest(long id) => FindReviewCommentById(id) is not null;

    internal bool IsReviewCommentLostForTest(long id) => IsReviewCommentLostInActiveTab(id);

    internal void TrySendReviewCommentForTest(long id) => SendReviewComment(id);

    internal void ResetUncachedReviewPromptForTest()
    {
        LastUncachedReviewPromptForTest = string.Empty;
        LastUncachedReviewTargetSessionForTest = string.Empty;
        LastUncachedReviewModelForTest = string.Empty;
    }

    internal void ForgetCachedReviewSessionForTest(string sessionId)
    {
        _sessionUiStates.Remove(sessionId);
        _sessionUiStateOrder.Remove(sessionId);
        _composerSessionStates.Remove(sessionId);
        _composerSessionStateOrder.Remove(sessionId);
    }

    internal async Task<long> SeedReviewDraftForActiveContextAsync(
        string relativePath,
        int startLine,
        int endLine,
        string body,
        bool clampToWorktree)
    {
        var backend = _backend;
        var session = _activeLiveSession;
        if (backend is null || session is null)
        {
            return 0;
        }

        var comment = await backend
            .AddReviewDraftOnSideAsync(
                session.WorkspacePath ?? string.Empty,
                session.Id,
                NormalizeRelativePath(relativePath),
                startLine,
                endLine,
                body,
                ReviewCommentSide.Worktree,
                null,
                clampToWorktree)
            .ConfigureAwait(false);
        UpsertReviewCommentSnapshot(comment);
        return comment.Id;
    }

    internal long ActiveReviewCommentIdForTest => ActiveCodeState?.ReviewComposer.ActiveCommentId ?? 0;

    internal void OpenReviewRowForTest(long id) => OpenReviewRow(id);

    internal bool IsReviewCommentResolvedForTest(long id) => FindReviewCommentById(id)?.IsResolved == true;

    internal async Task<long> SeedReviewSentCommentForActiveContextAsync(
        string relativePath,
        int startLine,
        int endLine,
        string body,
        bool clampToWorktree)
    {
        var draftId = await SeedReviewDraftForActiveContextAsync(relativePath, startLine, endLine, body, clampToWorktree).ConfigureAwait(false);
        if (draftId <= 0 || _backend is not { } backend)
        {
            return 0;
        }

        var sent = await backend.MarkReviewsSentAsync([draftId]).ConfigureAwait(false);
        for (var i = 0; i < sent.Count; i++)
        {
            if (sent[i].Id == draftId)
            {
                UpsertReviewCommentSnapshot(sent[i]);
                return sent[i].Id;
            }
        }

        return 0;
    }

    internal void OpenCodeFileForReviewTest(string relativePath)
    {
        var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        OpenCodeFileTab(Path.Combine(root, relativePath), relativePath);
        Invalidate();
    }

    internal bool HasActiveCodeTabForTest(string relativePath)
    {
        var state = ActiveCodeState;
        return state is not null && StringEqualsPath(state.RelativePath, relativePath);
    }

    internal int ActiveCodeEditorSelectionStartLineForTest()
    {
        if (ActiveCodeState is not { } state)
        {
            return 0;
        }

        var text = state.Editor.Text.ToString();
        var offset = Math.Clamp(Math.Min(state.Editor.SelectionStart, state.Editor.SelectionEnd), 0, text.Length);
        var line = 1;
        for (var i = 0; i < offset; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private void QueueReviewApprovalForSession(string sessionId, ApprovalRequest req, string approvalId)
    {
        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal)
            || _sessionUiStates.ContainsKey(sessionId))
        {
            HandleLiveApprovalRequest(sessionId, req, approvalId);
            return;
        }

        _queuedApprovals[approvalId] = new QueuedApproval(sessionId, req);
        NotifyApprovalRequestOnce(sessionId, req, approvalId);
    }

    private static string BuildCombinedReviewPrompt(List<(string Path, ReviewDispatch Dispatch)> ready)
    {
        if (ready.Count == 1)
        {
            return ready[0].Dispatch.Text;
        }

        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < ready.Count; i++)
        {
            if (i > 0)
            {
                builder.Append("\n\n");
            }

            builder.Append(ready[i].Dispatch.Text);
        }

        return builder.ToString();
    }

    private bool TryBeginCodeSaveBeforeReviewSend(List<long> ids, List<ReviewComment> selectedComments)
    {
        if (ActiveCodeState is not { IsDirty: true, IsReadOnly: false } code)
        {
            return false;
        }

        var affectsCode = false;
        for (var i = 0; i < selectedComments.Count; i++)
        {
            if (StringEqualsPath(selectedComments[i].FilePath, code.RelativePath))
            {
                affectsCode = true;
                break;
            }
        }

        if (!affectsCode)
        {
            return false;
        }

        if (_backend is null)
        {
            code.IsDirty = false;
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (ReferenceEquals(_tabs[i].CodeState, code))
                {
                    _tabs[i].IsDirty = false;
                    break;
                }
            }

            return false;
        }

        if (code.IsSaving)
        {
            const string busy = "正在保存文件，请稍后再发送。";
            if (ReviewContextMatches(_activeLiveSession?.WorkspacePath ?? string.Empty, _activeLiveSession?.Id ?? string.Empty))
            {
                SetReviewSummary(busy, failure: true);
            }

            FinishPendingReviewComposer(false, busy);
            return true;
        }

        if (_activeLiveSession is not { } session)
        {
            return false;
        }

        var savedVersion = code.EditVersion;
        var text = code.Editor.Text.ToString();
        var workspaceDir = code.WorkspaceRoot ?? session.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var fullPath = code.FullPath;
        var ownerWorkspace = session.WorkspacePath ?? string.Empty;
        var sessionId = session.Id;
        var idsSnapshot = ids.ToArray();
        code.IsSaving = true;
        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            var res = await SaveCodeTextFileAsync(workspaceDir, fullPath, text).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                code.IsSaving = false;
                _reviewBusy = false;
                if (!res.Ok)
                {
                    var detail = res.Message.StartsWith("保存失败：", StringComparison.Ordinal) ? res.Message[5..] : res.Message;
                    var message = "保存文件失败，评论未发送：" + detail;
                    if (ReviewContextMatches(ownerWorkspace, sessionId))
                    {
                        SetReviewSummary(message, failure: true);
                    }

                    FinishPendingReviewComposer(false, message);
                    return;
                }

                if (code.EditVersion != savedVersion)
                {
                    var changed = Loc.Instance["review.editor.changedDuringSave"];
                    if (ReviewContextMatches(ownerWorkspace, sessionId))
                    {
                        SetReviewSummary(changed, failure: true);
                    }

                    FinishPendingReviewComposer(false, changed);
                    return;
                }

                code.IsDirty = false;
                for (var i = 0; i < _tabs.Count; i++)
                {
                    if (ReferenceEquals(_tabs[i].CodeState, code))
                    {
                        _tabs[i].IsDirty = false;
                        break;
                    }
                }

                RefreshLiveGitSnapshot();
                if (!ReviewContextMatches(ownerWorkspace, sessionId))
                {
                    FinishPendingReviewComposer(false, Loc.Instance["review.editor.sessionGone"]);
                    return;
                }

                SendReviewDrafts(idsSnapshot);
            });
        });
        return true;
    }

    private void QueueAndMarkReviewGroups(
        List<(string Path, ReviewDispatch Dispatch)> ready,
        string ownerWorkspace,
        string ownerSessionId,
        List<(string Path, string Reason)> failures,
        bool reassigned,
        IReadOnlyList<long> reassignedIds,
        SessionInfo? backgroundSession)
    {
        if (backgroundSession is null)
        {
            if (_activeLiveSession is null || _activeLiveSessionReadOnly || _pendingRevert is not null)
            {
                for (var i = 0; i < ready.Count; i++)
                {
                    failures.Add((ready[i].Path, Loc.Instance["review.panel.reason.sessionGone"]));
                }

                if (reassigned)
                {
                    RollbackReviewReassignQuietly(reassignedIds, ownerSessionId);
                }

                FinishReviewSend(ownerWorkspace, ownerSessionId, 0, failures);
                return;
            }
        }
        else if (backgroundSession.Status != SessionStatus.Active || IsBackgroundSessionWorkspaceBlocked(backgroundSession))
        {
            for (var i = 0; i < ready.Count; i++)
            {
                failures.Add((ready[i].Path, Loc.Instance["review.panel.reason.sessionGone"]));
            }

            if (reassigned)
            {
                RollbackReviewReassignQuietly(reassignedIds, ownerSessionId);
            }

            FinishReviewSend(ownerWorkspace, ownerSessionId, 0, failures);
            return;
        }

        var pendingMarks = new List<ReviewSendGroup>(ready.Count);
        if (backgroundSession is not null && !_sessionUiStates.ContainsKey(backgroundSession.Id))
        {
            var combinedPrompt = BuildCombinedReviewPrompt(ready);
            if (!TryDeliverReviewMessageToUncachedSession(backgroundSession, combinedPrompt))
            {
                for (var i = 0; i < ready.Count; i++)
                {
                    failures.Add((ready[i].Path, Loc.Instance["review.panel.reason.sessionGone"]));
                }

                if (reassigned)
                {
                    RollbackReviewReassignQuietly(reassignedIds, ownerSessionId);
                }

                FinishReviewSend(ownerWorkspace, ownerSessionId, 0, failures);
                return;
            }

            for (var i = 0; i < ready.Count; i++)
            {
                pendingMarks.Add(new ReviewSendGroup
                {
                    Path = ready[i].Path,
                    Ids = ready[i].Dispatch.CommentIds,
                });
            }
        }
        else
        {
            for (var i = 0; i < ready.Count; i++)
            {
                var item = ready[i];
                var group = new ReviewSendGroup
                {
                    Path = item.Path,
                    Ids = item.Dispatch.CommentIds,
                };
                void OnWithdrawn()
                {
                    Volatile.Write(ref group.Withdrawn, 1);
                    RestoreReviewGroupQuietly(group.Path, group.Ids, reassigned ? ownerSessionId : null);
                }

                if (backgroundSession is null)
                {
                    QueueReviewMessage(item.Dispatch.Text, OnWithdrawn);
                }
                else if (!TryQueueReviewMessageToBackgroundSession(backgroundSession, item.Dispatch.Text, OnWithdrawn))
                {
                    failures.Add((item.Path, Loc.Instance["review.panel.reason.sessionGone"]));
                    continue;
                }

                pendingMarks.Add(group);
            }
        }

        if (reassigned && reassignedIds.Count > 0)
        {
            HashSet<long>? delivered = null;
            if (pendingMarks.Count > 0)
            {
                delivered = [];
                for (var i = 0; i < pendingMarks.Count; i++)
                {
                    var ids = pendingMarks[i].Ids;
                    for (var k = 0; k < ids.Count; k++)
                    {
                        delivered.Add(ids[k]);
                    }
                }
            }

            var undelivered = new List<long>();
            for (var i = 0; i < reassignedIds.Count; i++)
            {
                var id = reassignedIds[i];
                if (delivered is null || !delivered.Contains(id))
                {
                    undelivered.Add(id);
                }
            }

            if (undelivered.Count > 0)
            {
                RollbackReviewReassignQuietly(undelivered, ownerSessionId);
            }
        }

        if (pendingMarks.Count == 0)
        {
            FinishReviewSend(ownerWorkspace, ownerSessionId, 0, failures);
            return;
        }

        if (_backend is null)
        {
            for (var i = 0; i < pendingMarks.Count; i++)
            {
                failures.Add((pendingMarks[i].Path, Loc.Instance["review.panel.reason.sessionGone"]));
            }

            FinishReviewSend(ownerWorkspace, ownerSessionId, 0, failures);
            return;
        }

        var backend = _backend;
        _ = Task.Run(async () =>
        {
            var markFailures = new List<(string Path, string Reason)>();
            var unmarkedIds = new List<long>();
            var sentFiles = 0;
            for (var i = 0; i < pendingMarks.Count; i++)
            {
                var group = pendingMarks[i];
                try
                {
                    var marked = await backend.MarkReviewsSentAsync(group.Ids).ConfigureAwait(false);
                    if (Volatile.Read(ref group.Withdrawn) != 0)
                    {
                        var restored = await RestoreReviewDraftsWithOwnerAsync(
                            backend,
                            group.Path,
                            group.Ids,
                            reassigned ? ownerSessionId : null).ConfigureAwait(false);
                        markFailures.Add((group.Path, Loc.Instance[restored
                            ? "review.panel.reason.withdrawn"
                            : "review.panel.reason.restoreFailed"]));
                        continue;
                    }

                    var allSent = marked.Count == group.Ids.Count;
                    for (var k = 0; k < group.Ids.Count; k++)
                    {
                        var foundSent = false;
                        for (var m = 0; m < marked.Count; m++)
                        {
                            if (marked[m].Id == group.Ids[k] && marked[m].Status == ReviewCommentStatus.Sent)
                            {
                                foundSent = true;
                                break;
                            }
                        }

                        if (!foundSent)
                        {
                            unmarkedIds.Add(group.Ids[k]);
                            allSent = false;
                        }
                    }

                    if (allSent)
                    {
                        sentFiles++;
                    }
                    else
                    {
                        markFailures.Add((group.Path, Loc.Instance["review.panel.reason.notMarked"]));
                    }
                }
                catch (Exception ex)
                {
                    Forge.Logging.ForgeLog.Warn("review", $"marking review drafts sent failed: {ex.Message}");
                    for (var k = 0; k < group.Ids.Count; k++)
                    {
                        unmarkedIds.Add(group.Ids[k]);
                    }

                    markFailures.Add((group.Path, Loc.Instance["review.panel.reason.notMarked"]));
                }
            }

            failures.AddRange(markFailures);
            EnqueueUiUpdate(() =>
            {
                for (var i = 0; i < unmarkedIds.Count; i++)
                {
                    _deliveredUnmarkedDrafts.Add(unmarkedIds[i]);
                }

                FinishReviewSend(ownerWorkspace, ownerSessionId, sentFiles, failures);
            });
        });
    }

    private void FinishReviewSend(
        string ownerWorkspace,
        string ownerSessionId,
        int sentFiles,
        List<(string Path, string Reason)> failures)
    {
        _reviewBusy = false;
        var summary = FormatReviewSendSummary(sentFiles, failures);
        if (ReviewContextMatches(ownerWorkspace, ownerSessionId))
        {
            SetReviewSummary(summary, failure: false);
        }
        else
        {
            _statusMessage = summary;
        }

        if (failures.Count == 0 && sentFiles > 0)
        {
            FinishPendingReviewComposer(true, null);
        }
        else
        {
            FinishPendingReviewComposer(false, failures.Count > 0 ? failures[0].Reason : "发送失败");
        }
    }

    private ForgeReviewComposerState? _pendingSendComposer;

    private void FinishPendingReviewComposer(bool sent, string? error)
    {
        var composer = _pendingSendComposer;
        if (composer is null)
        {
            return;
        }

        _pendingSendComposer = null;
        if (!composer.IsOpen)
        {
            return;
        }

        if (sent)
        {
            ClearRichRegionPending(composer);
            composer.Close();
            RestoreActiveCodeEditorFocus();
            return;
        }

        composer.IsBusy = false;
        composer.StatusText = error ?? "发送失败";
        composer.StatusIsError = true;
    }

    private SessionInfo FindReviewRouteSession(SessionInfo target)
    {
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, target.Id, StringComparison.Ordinal))
            {
                return _liveSessions[i];
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            var live = _regularChats[i].LiveSession;
            if (live is not null && string.Equals(live.Id, target.Id, StringComparison.Ordinal))
            {
                return live;
            }
        }

        return target;
    }

    private void RollbackReviewReassignQuietly(IReadOnlyList<long> ids, string originalSessionId)
    {
        if (_backend is null || ids.Count == 0)
        {
            return;
        }

        var backend = _backend;
        _ = Task.Run(async () =>
        {
            try
            {
                await backend.ReassignReviewSessionAsync(ids, originalSessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                Forge.Logging.ForgeLog.Warn("review", $"rolling back review comment ownership to '{originalSessionId}' failed: {ex.Message}");
            }
        });
    }

    [Command]
    private void SendReviewDraft(long id) => SendReviewDrafts([id]);

    [Command]
    private void SendSelectedReviews()
    {
        var ids = new List<long>(_selectedReviewDrafts);
        SendReviewDrafts(ids);
    }

    [Command]
    private void SendAllReviews()
    {
        var ids = new List<long>(_reviewDraftCount);
        for (var g = 0; g < _reviewGroups.Count; g++)
        {
            var drafts = _reviewGroups[g].Drafts;
            for (var i = 0; i < drafts.Count; i++)
            {
                ids.Add(drafts[i].Id);
            }
        }

        SendReviewDrafts(ids);
    }

    [Command]
    private void DeleteReviewDraft(long id) => DeleteReviewDrafts([id]);

    [Command]
    private void DeleteSelectedReviews()
    {
        var ids = new List<long>(_selectedReviewDrafts);
        DeleteReviewDrafts(ids);
    }

    private void DeleteReviewDrafts(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0 || _reviewBusy)
        {
            return;
        }

        if (_backend is null)
        {
            return;
        }

        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var removed = await _backend.DeleteDraftReviewsAsync(ids).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    ClearDeliveredUnmarkedIds(ids);
                    SetReviewSummary(InspectorStrings.ReviewPanelDeletedCount(removed), failure: false);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    SetReviewSummary(ex.Message, failure: true);
                });
            }
        });
    }

    private static bool ContainsId(IReadOnlyList<long> ids, long id)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            if (ids[i] == id)
            {
                return true;
            }
        }

        return false;
    }

    [Command]
    private void ArchiveSelectedReviews()
    {
        var ids = new List<long>(_selectedReviewClosed);
        ArchiveReviews(ids);
    }

    private void ArchiveReviews(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0 || _reviewBusy)
        {
            return;
        }

        if (_backend is null)
        {
            return;
        }

        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var archived = await _backend.ArchiveReviewsAsync(ids).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    SetReviewSummary(InspectorStrings.ReviewPanelArchivedCount(archived), failure: false);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    SetReviewSummary(ex.Message, failure: true);
                });
            }
        });
    }

    [Command]
    private void ResolveReview(long id) => ApplyReviewFieldChange((b, ct) => b.ResolveReviewAsync(id, resolved: true, ct));

    [Command]
    private void DismissReview(long id) => ApplyReviewFieldChange((b, ct) => b.DismissReviewAsync(id, ct));

    [Command]
    private void AcceptReviewDismissal(long id) => ApplyReviewFieldChange((b, ct) => b.AdjudicateReviewAsync(id, true, ct));

    [Command]
    private void KeepReviewComment(long id) => ApplyReviewFieldChange((b, ct) => b.AdjudicateReviewAsync(id, false, ct));

    [Command]
    private void AnswerReview(long id) => ApplyReviewFieldChange((b, ct) => b.AnswerReviewAsync(id, ct));

    private void ApplyReviewFieldChange(Func<ForgeBackendService, CancellationToken, Task<bool>> storeAction)
    {
        if (_backend is null || _reviewBusy)
        {
            return;
        }

        _reviewBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await storeAction(_backend, CancellationToken.None).ConfigureAwait(false);
                EnqueueUiUpdate(() => _reviewBusy = false);
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _reviewBusy = false;
                    SetReviewSummary(ex.Message, failure: true);
                });
            }
        });
    }

    private void RenderReviewPanelContent(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f))
        {
            var summary = DisplayReviewSummary();
            using (ui.Row().FillWidth().Pad(new Edges(8f, 8f, 8f, 0f)))
            {
                if (summary.Length > 0)
                {
                    ui.Text(summary)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .Grow()
                        .MinWidth(0f);
                }
            }

            using (ui.Column().Grow().MinHeight(0f).Pad(new Edges(8f, 6f, 8f, 8f)).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                if (_reviewGroups.Count == 0)
                {
                    if (_reviewLoading)
                    {
                        using (ui.Column().FillWidth().ItemsCenter().Pad(new Edges(0f, 8f, 0f, 0f)))
                        {
                            ui.Text(Loc.Instance["review.panel.loading"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted);
                        }
                    }
                    else if (_reviewLoadError is not null)
                    {
                        using (ui.Column().FillWidth().ItemsCenter().Pad(new Edges(0f, 8f, 0f, 0f)))
                        {
                            RenderReviewLinkButton(
                                ui,
                                p,
                                Loc.Instance["review.panel.loadFailed"],
                                RetryReviewsCommand,
                                tooltip: _reviewLoadError);
                        }
                    }
                    else if (_activeLiveSession is not null)
                    {
                        using (ui.Column().FillWidth().ItemsCenter().Pad(new Edges(0f, 8f, 0f, 0f)))
                        {
                            ui.Text(Loc.Instance["review.panel.empty"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted)
                                .Wrap()
                                .TextAlign(TextAlign.Center)
                                .MaxWidth(280f);
                        }
                    }
                }
                else
                {
                    using (ui.Column().FillWidth().Gap(8f))
                    {
                        for (var g = 0; g < _reviewGroups.Count; g++)
                        {
                            RenderReviewGroupCard(ui, p, _reviewGroups[g]);
                        }
                    }
                }
            }

            if (_reviewShowActionBar)
            {
                RenderReviewActionBar(ui, p);
            }
        }
    }

    private static void RenderReviewLinkButton(
        Ui<Command> ui,
        ForgePalette p,
        string label,
        Command onClick,
        bool disabled = false,
        string? tooltip = null)
    {
        var button = ui.Row(role: Role.Button, label: label)
            .MinHeight(28f)
            .MinWidth(24f)
            .KeepSize()
            .Pad(new Edges(2f, 0f, 2f, 0f))
            .Radius(ForgeMetrics.RadiusButton)
            .Fill(ColorF.Transparent)
            .TextColor(p.BrandAction)
            .Focusable(!disabled)
            .FocusRing(!disabled)
            .ItemsCenter()
            .Justify(Justify.Center);
        if (disabled)
        {
            button.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            button.PressedFill(p.IconButtonHover).Cursor(PointerCursor.Pointer).OnClick(onClick);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            button.Tooltip(tooltip);
        }

        using (button)
        {
            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.BrandAction);
        }
    }

    private void RenderReviewGroupCard(Ui<Command> ui, ForgePalette p, ReviewGroupEntry group)
    {
        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(12f, 12f, 12f, 12f))
            .Gap(2f)
            .Radius(ForgeMetrics.RadiusLg)
            .Fill(p.CardBg)
            .Border(1f, p.Border))
        {
            using (ui.Row().FillWidth().Height(28f).Gap(4f).ItemsCenter())
            {
                ui.ForgeIconButton(
                    group.IsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight,
                    group.Title,
                    ToggleReviewGroupCommand(group.Path),
                    size: ForgeIconButtonSize.Large,
                    tooltip: group.Title);
                if (group.CanOpen)
                {
                    using (ui.Row(role: Role.Button, label: group.Title)
                        .Grow()
                        .MinWidth(0f)
                        .Height(28f)
                        .Cursor(PointerCursor.Pointer)
                        .ItemsCenter()
                        .OnClick(OpenReviewGroupCommand(group.Path))
                        .Tooltip(group.Title))
                    {
                        ui.Text(group.Title)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.BrandAction)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);
                    }
                }
                else
                {
                    ui.Text(group.Title)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                }

                if (group.DisputedCount > 0)
                {
                    using (ui.Row()
                        .Height(18f)
                        .MinWidth(18f)
                        .Pad(new Edges(5f, 0f, 5f, 0f))
                        .Radius(9f)
                        .Fill(p.CountBadge)
                        .ItemsCenter()
                        .Justify(Justify.Center)
                        .Tooltip(group.DisputedLabel))
                    {
                        ui.Text(group.DisputedCountText)
                            .FontSize(10f)
                            .TextColor(p.TextSecondary);
                    }
                }

                if (group.CanOpen)
                {
                    RenderReviewLinkButton(
                        ui,
                        p,
                        Loc.Instance["changes.diff.viewed"],
                        FinishReviewGroupCommand(group.Path),
                        disabled: _reviewBusy);
                }
            }

            ui.Text(group.CountsText)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextSecondary)
                .Pad(new Edges(26f, 0f, 0f, 0f));

            if (!group.IsExpanded)
            {
                return;
            }

            using (ui.Column().FillWidth().Pad(new Edges(14f, 2f, 0f, 0f)).Gap(2f))
            {
                if (group.Drafts.Count > 0)
                {
                    ui.Text(Loc.Instance["review.draft"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(0f, 4f, 0f, 0f));
                    for (var i = 0; i < group.Drafts.Count; i++)
                    {
                        RenderReviewRow(ui, p, group.Drafts[i]);
                    }
                }

                if (group.Open.Count > 0)
                {
                    ui.Text(Loc.Instance["review.unresolved"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(0f, 4f, 0f, 0f));
                    for (var i = 0; i < group.Open.Count; i++)
                    {
                        RenderReviewRow(ui, p, group.Open[i]);
                    }
                }

                if (group.Resolved.Count > 0)
                {
                    ui.Text(Loc.Instance["review.resolved"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(0f, 4f, 0f, 0f));
                    for (var i = 0; i < group.Resolved.Count; i++)
                    {
                        RenderReviewRow(ui, p, group.Resolved[i]);
                    }
                }
            }
        }
    }

    private void RenderReviewRow(Ui<Command> ui, ForgePalette p, ReviewRowEntry row)
    {
        using (ui.Row(id: row.RowId)
            .FillWidth()
            .Pad(new Edges(0f, 3f, 0f, 3f))
            .Gap(6f)
            .Radius(6f)
            .HoverFill(p.SurfaceHover)
            .ItemsStart())
        {
            if (row.IsSelectable)
            {
                var checkedFill = row.IsSelected ? p.BrandAction : p.SurfaceInput;
                using (ui.Row(role: Role.Checkbox, label: row.Body)
                    .Width(18f)
                    .Height(18f)
                    .KeepSize()
                    .Radius(4f)
                    .Fill(checkedFill)
                    .Border(1f, row.IsSelected ? p.BrandAction : p.Border)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnClick(ToggleReviewRowSelectedCommand(row.Id)))
                {
                    if (row.IsSelected)
                    {
                        ui.Icon(ForgeIcons.Check).Size(11f).TextColor(p.TextOnBrandFill).Decorative();
                    }
                }
            }

            var contentColumn = ui.Column().Grow().MinWidth(0f).Gap(1f);
            if (!row.IsClosed)
            {
                contentColumn.Tooltip(Loc.Instance["review.panel.openInCode"]);
            }

            if (row.CanOpen)
            {
                contentColumn.Cursor(PointerCursor.Pointer).OnClick(OpenReviewRowCommand(row.Id));
            }

            using (contentColumn)
            {
                if (row.IsClosed)
                {
                    if (row.CanOpen)
                    {
                        using (ui.Row(role: Role.Button, label: row.Body)
                            .FillWidth()
                            .Gap(6f)
                            .ItemsCenter()
                            .Tooltip(row.Body))
                        {
                            RenderReviewClosedBody(ui, p, row);
                        }
                    }
                    else
                    {
                        using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                        {
                            RenderReviewClosedBody(ui, p, row);
                        }
                    }
                }
                else
                {
                    if (row.CanOpen)
                    {
                        using (ui.Row(role: Role.Button, label: row.Body)
                            .FillWidth()
                            .MinWidth(0f)
                            .Gap(4f)
                            .ItemsCenter())
                        {
                            RenderReviewTopLine(ui, p, row);
                        }
                    }
                    else
                    {
                        using (ui.Row().FillWidth().MinWidth(0f).Gap(4f).ItemsCenter())
                        {
                            RenderReviewTopLine(ui, p, row);
                        }
                    }

                    RenderReviewRowMeta(ui, p, row);
                }
            }

            if (!row.IsClosed && row.HasAnyActions)
            {
                RenderReviewRowActionButton(ui, p, row);
            }
        }
    }

    private static void RenderReviewClosedBody(Ui<Command> ui, ForgePalette p, ReviewRowEntry row)
    {
        ui.Text(row.Body)
            .FontSize(ForgeMetrics.FontSizeBase)
            .TextColor(p.TextSecondary)
            .Decoration(TextDecoration.Strikethrough)
            .Ellipsis()
            .Grow()
            .MinWidth(0f)
            .Tooltip(row.Body);
        ui.Text(row.StatusText)
            .FontSize(ForgeMetrics.FontSizeXs)
            .TextColor(p.TextMuted);
    }

    private static void RenderReviewTopLine(Ui<Command> ui, ForgePalette p, ReviewRowEntry row)
    {
        if (row.OrdinalText.Length > 0)
        {
            ui.Text(row.OrdinalText)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted);
        }

        ui.Text(row.Body)
            .FontSize(ForgeMetrics.FontSizeBase)
            .TextColor(p.TextPrimary)
            .Ellipsis()
            .Grow()
            .MinWidth(0f)
            .Tooltip(row.Body);
    }

    private static void RenderReviewRowMeta(Ui<Command> ui, ForgePalette p, ReviewRowEntry row)
    {
        using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
        {
            ui.Text(row.MetaText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
            if (row.HasLine)
            {
                ui.Text(row.LineText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
            }

            ui.Text(row.StatusText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            if (row.IsStale)
            {
                ui.Text(Loc.Instance["review.panel.stale"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.StatusWarning)
                    .Tooltip(Loc.Instance["review.panel.staleTitle"]);
            }
        }

        if (row.HasReply)
        {
            ui.Text(row.ReplyText)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Ellipsis()
                .Tooltip(row.ReplyText);
        }
    }

    private void RenderReviewRowActionButton(Ui<Command> ui, ForgePalette p, ReviewRowEntry row)
    {
        using (var button = ui.Row(role: Role.Button, label: Loc.Instance["git.dock.more"], id: row.ActionId)
            .Size(ForgeMetrics.IconButtonBoxLarge)
            .KeepSize()
            .Radius(ForgeMetrics.RadiusSm)
            .HoverFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Tooltip(Loc.Instance["git.dock.more"])
            .OnClick(ToggleReviewActionMenuCommand(row.Id)))
        {
            ui.Icon(ForgeIcons.EllipsisSolid).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.TextSecondary).Decorative();
            if (_openReviewActionId == row.Id)
            {
                using (ui.ForgeFlyout(DismissReviewActionMenuCommand, placement: PopupPlacement.BelowEnd, minWidth: 190f, maxWidth: 230f, id: "review_row_menu_" + row.Id.ToString(CultureInfo.InvariantCulture)))
                {
                    if (row.IsDraft)
                    {
                        ui.ForgeMenuRow(Loc.Instance["review.panel.send"], SendReviewDraftCommand(row.Id), tooltip: Loc.Instance["review.panel.send.tip"]);
                        if (row.CanOpen)
                        {
                            ui.ForgeMenuRow(Loc.Instance["automations.settings.list.edit"], OpenReviewRowCommand(row.Id), tooltip: Loc.Instance["review.panel.edit.tip"]);
                        }

                        ui.ForgeMenuRow(Loc.Instance["automations.settings.list.delete"], DeleteReviewDraftCommand(row.Id));
                    }
                    else if (row.CanResolve)
                    {
                        ui.ForgeMenuRow(Loc.Instance["review.panel.resolve"], ResolveReviewCommand(row.Id));
                        ui.ForgeMenuRow(Loc.Instance["review.panel.dismiss"], DismissReviewCommand(row.Id));
                    }
                    else if (row.CanAdjudicate)
                    {
                        ui.ForgeMenuRow(Loc.Instance["review.panel.acceptPushBack"], AcceptReviewDismissalCommand(row.Id), tooltip: Loc.Instance["review.panel.acceptPushBack.tip"]);
                        ui.ForgeMenuRow(Loc.Instance["review.panel.uphold"], KeepReviewCommentCommand(row.Id), tooltip: Loc.Instance["review.panel.uphold.tip"]);
                    }
                    else if (row.CanAnswer)
                    {
                        ui.ForgeMenuRow(Loc.Instance["review.panel.answer"], AnswerReviewCommand(row.Id), tooltip: Loc.Instance["review.panel.answer.tip"]);
                    }
                }
            }
        }
    }

    private void RenderReviewActionBar(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().FillWidth().Fill(p.PanelBand))
        {
            ui.Box().FillWidth().Height(1f).Fill(p.Border);
            using (ui.Row()
                .FillWidth()
                .MinHeight(27f)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .Gap(8f)
                .Wrap(true)
                .ItemsCenter())
            {
                if (_reviewHasSelection)
                {
                    ui.Text(_reviewSelectionLabel)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextSecondary);
                }

                if (_reviewHasSelectedDrafts)
                {
                    RenderReviewActionBarButton(ui, p, "review-send-selected", _reviewSendSelectedLabel, SendSelectedReviewsCommand, _reviewBusy);
                    RenderReviewActionBarButton(ui, p, "review-delete-selected", _reviewDeleteSelectedLabel, DeleteSelectedReviewsCommand, _reviewBusy);
                }

                if (_reviewHasSelectedClosed)
                {
                    RenderReviewActionBarButton(ui, p, "review-archive-selected", _reviewArchiveSelectedLabel, ArchiveSelectedReviewsCommand, _reviewBusy);
                }

                if (_reviewHasDrafts)
                {
                    RenderReviewActionBarButton(ui, p, "review-send-all", _reviewSendAllLabel, SendAllReviewsCommand, _reviewBusy, extraLeftPad: 6f);
                }
            }
        }
    }

    private static void RenderReviewActionBarButton(
        Ui<Command> ui,
        ForgePalette p,
        string id,
        string label,
        Command onClick,
        bool disabled,
        float extraLeftPad = 0f)
    {
        using (var button = ui.Row(id: id, role: Role.Button, label: label)
            .MinWidth(24f)
            .MinHeight(24f)
            .Height(24f)
            .Pad(new Edges(12f, 0f, 12f, 0f))
            .Radius(ForgeMetrics.RadiusButton)
            .Fill(ColorF.Transparent)
            .TextColor(p.TextSecondary)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Focusable(!disabled)
            .FocusRing(!disabled))
        {
            if (extraLeftPad > 0f)
            {
                button.Margin(new Edges(extraLeftPad, 0f, 0f, 0f));
            }

            if (disabled)
            {
                button.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
            }
            else
            {
                button.HoverFill(p.SurfaceHover)
                    .PressedFill(p.IconButtonHover)
                    .Cursor(PointerCursor.Pointer)
                    .OnClick(onClick);
            }

            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextSecondary);
        }
    }
}
