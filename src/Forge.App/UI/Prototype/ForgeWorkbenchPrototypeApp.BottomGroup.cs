using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

/// <summary>
/// The workbench's bottom tab group (native panel chrome +
/// <c>PanelTabStrip.cs</c> + <c>TabHeaderView.cs</c>): a 28 px title row with the Chrome tab strip,
/// the finished sub-agent menu, the new-terminal tool, the always-present minimize/restore button
/// and the float-active-tab button; the body carries the active tab, or the empty caption when the
/// user opened an empty group by hand.
/// </summary>
public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const float BottomTitleBarHeight = 28f;
    private const float BottomDefaultHeight = 220f;
    private const float BottomMinHeight = 80f;
    private const float BottomSplitterHeight = 1f;

    private bool _bottomGroupOpenWhileEmpty;
    private float _centerPaneHeight = 600f;
    private int _bottomContextTabIndex = -1;
    private int _selectedBackgroundJobIndex;
    private string? _selectedBackgroundJobId;
    private int _runningJobBadgeCount = -1;
    private string _runningJobBadgeText = "0";
    private readonly Dictionary<string, List<ForgeBackgroundJobItem>> _liveBackgroundJobsBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _selectedBackgroundJobBySession = new(StringComparer.Ordinal);
    private string? _liveJobsOwnerSessionId;
    private long _backgroundJobSequence;
    private long _pendingBottomDragFloatKey;
    private long _bottomDragTrackedKey;
    private float _bottomDragStartX;
    private float _bottomDragStartY;
    private float _bottomDragLastX;
    private float _bottomDragLastY;
    private int _bottomDragMode;
    private int? _floatingSeedX;
    private int? _floatingSeedY;
    private readonly Dictionary<string, bool> _bottomMinimizedBySession = new(StringComparer.Ordinal);
    private readonly HashSet<string> _floatingBottomTabIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppWindow> _floatingBottomTabWindows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForgeFloatingBottomTabWindowApp> _floatingBottomTabApps = new(StringComparer.Ordinal);
    private bool _suppressFloatingTabClosed;

    private string _bottomHistoryButtonText = Loc.Instance.Format("subagent.finishedMenu", 0);
    private int _bottomHistoryButtonCount = -1;
    private readonly List<ForgeLiveSubAgent> _bottomHistoryBuffer = [];
    private readonly List<int> _bottomOverflowTabIndices = [];
    private long _bottomOverflowSignature;
    private bool _isBottomOverflowOpen;
    private JobsViewCommands? _jobsViewCommands;

    private JobsViewCommands GetJobsViewCommands()
    {
        if (_jobsViewCommands is not { } commands)
        {
            commands = new JobsViewCommands(
                ClearCompletedBackgroundJobsCommand,
                CancelSelectedBackgroundJobCommand,
                SelectBackgroundJobCommand);
            _jobsViewCommands = commands;
        }

        return commands;
    }

    private void SaveBottomGroupWishForActiveSession()
    {
        if (string.IsNullOrEmpty(_activeLiveSession?.Id))
        {
            return;
        }

        _bottomMinimizedBySession[_activeLiveSession.Id] = _bottomDockMinimized;
    }

    private void AdoptBottomGroupWishForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        if (_bottomMinimizedBySession.TryGetValue(sessionId, out var wish))
        {
            _bottomDockMinimized = wish;
        }
        else
        {
            _bottomMinimizedBySession[sessionId] = _bottomDockMinimized;
        }

        _bottomGroupOpenWhileEmpty = false;
    }

    internal bool IsBottomDockMinimizedForTest => IsBottomGroupMinimizedNow();
    internal bool IsBottomDockVisibleForTest => IsBottomGroupVisibleForLayout();
    internal bool IsBottomBodyOpenForTest => IsBottomBodyOpenNow();
    internal int BottomTabCountForTest => _bottomTabs.Count;
    internal int BottomJobCountForTest => GetBottomBackgroundJobs().Count;

    private List<ForgeBackgroundJobItem> GetBottomBackgroundJobs() => _liveBackgroundJobs;

    private bool HasRunningLiveBackgroundJob() => CountRunningBackgroundJobs() > 0;

    private ForgeLiveSubAgent? FindBottomSubAgent(string tabId)
    {
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            if (string.Equals(_liveSubAgentList[i].BottomTabId, tabId, StringComparison.Ordinal))
            {
                return _liveSubAgentList[i];
            }
        }

        return null;
    }

    private bool BottomTabBlocksUserClose(WorkbenchTab tab)
    {
        if (!tab.CanClose)
        {
            return true;
        }

        if (tab.Kind == WorkbenchTabKind.Conversation)
        {
            if (FindBottomSubAgent(tab.Id) is { } sub)
            {
                return sub.IsInFlight;
            }

            // Fixture running child: the live run's tab has no close box until it finishes.
            return tab.Tone == ForgeTabIconTone.Running;
        }

        return false;
    }

    private bool CanCloseBottomTab(WorkbenchTab tab) => tab.CanClose && !BottomTabBlocksUserClose(tab);

    private bool IsBottomTabFloating(WorkbenchTab tab) => _floatingBottomTabIds.Contains(tab.Id);

    private bool IsSubAgentDisplayed(ForgeLiveSubAgent sub)
    {
        if (_floatingBottomTabIds.Contains(sub.BottomTabId))
        {
            return true;
        }

        if (!_showBottomDock || _bottomDockMinimized)
        {
            return false;
        }

        return _activeBottomTabIndex >= 0
            && _activeBottomTabIndex < _bottomTabs.Count
            && string.Equals(_bottomTabs[_activeBottomTabIndex].Id, sub.BottomTabId, StringComparison.Ordinal);
    }

    private bool HasDockedBottomTab()
    {
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (!IsBottomTabFloating(_bottomTabs[i]))
            {
                return true;
            }
        }

        return false;
    }

    private bool BottomGroupKeepsVisible() => _liveSubAgentList.Count > 0 || _liveBackgroundJobs.Count > 0;

    private bool IsBottomGroupVisibleForLayout()
    {
        if (!_showBottomDock)
        {
            return false;
        }

        return HasDockedBottomTab() || BottomGroupKeepsVisible();
    }

    private bool IsBottomGroupMinimizedNow()
    {
        if (!IsBottomGroupVisibleForLayout())
        {
            return false;
        }

        return _bottomDockMinimized || (!HasDockedBottomTab() && !_bottomGroupOpenWhileEmpty);
    }

    private bool IsBottomBodyOpenNow() => IsBottomGroupVisibleForLayout() && !IsBottomGroupMinimizedNow();

    private void NormalizeBottomGroupState()
    {
        if (_bottomTabs.Count == 0)
        {
            _activeBottomTabIndex = -1;
        }
        else if (_activeBottomTabIndex < 0 ||
                 _activeBottomTabIndex >= _bottomTabs.Count ||
                 IsBottomTabFloating(_bottomTabs[_activeBottomTabIndex]))
        {
            var next = -1;
            var start = Math.Clamp(_activeBottomTabIndex, 0, _bottomTabs.Count - 1);
            for (var i = start; i < _bottomTabs.Count; i++)
            {
                if (!IsBottomTabFloating(_bottomTabs[i]))
                {
                    next = i;
                    break;
                }
            }

            if (next < 0)
            {
                for (var i = start - 1; i >= 0; i--)
                {
                    if (!IsBottomTabFloating(_bottomTabs[i]))
                    {
                        next = i;
                        break;
                    }
                }
            }

            _activeBottomTabIndex = next;
        }

        if (HasDockedBottomTab())
        {
            _bottomGroupOpenWhileEmpty = false;
        }

        if (!IsBottomGroupVisibleForLayout())
        {
            _bottomGroupOpenWhileEmpty = false;
        }
    }

    private WorkbenchTab? GetActiveBottomTab()
    {
        if (_activeBottomTabIndex < 0 || _activeBottomTabIndex >= _bottomTabs.Count)
        {
            return null;
        }

        var tab = _bottomTabs[_activeBottomTabIndex];
        return IsBottomTabFloating(tab) ? null : tab;
    }

    private int GetActiveBottomTabIndex()
    {
        NormalizeBottomGroupState();
        return _activeBottomTabIndex;
    }

    private void RevealBottomGroupBody()
    {
        if (!IsBottomGroupVisibleForLayout())
        {
            return;
        }

        _bottomDockMinimized = false;
        _bottomGroupOpenWhileEmpty = !HasDockedBottomTab();
    }

    private void SetBottomGroupMinimizedWish(bool minimized)
    {
        _bottomDockMinimized = minimized;
        if (minimized)
        {
            _bottomGroupOpenWhileEmpty = false;
        }
        else if (!HasDockedBottomTab())
        {
            _bottomGroupOpenWhileEmpty = true;
        }
    }

    private void ToggleBottomGroupMinimize()
    {
        if (!IsBottomGroupVisibleForLayout())
        {
            return;
        }

        var minimized = IsBottomGroupMinimizedNow();
        if (minimized)
        {
            _bottomDockMinimized = false;
            _bottomGroupOpenWhileEmpty = !HasDockedBottomTab();
        }
        else
        {
            _bottomGroupOpenWhileEmpty = false;
            if (HasDockedBottomTab())
            {
                _bottomDockMinimized = true;
            }
        }
    }

    private void CloseBottomGroupContextMenu() => _bottomContextTabIndex = -1;

    private void RemoveBottomTabAt(int index, bool selectNeighbour)
    {
        if (index < 0 || index >= _bottomTabs.Count)
        {
            return;
        }

        var removed = _bottomTabs[index];
        var wasActive = index == _activeBottomTabIndex;
        _floatingBottomTabIds.Remove(removed.Id);
        CloseFloatingBottomTabWindowOnly(removed.Id);

        _bottomTabs.RemoveAt(index);
        if (removed.Kind == WorkbenchTabKind.Conversation &&
            FindBottomSubAgent(removed.Id) is { IsInFlight: false } closedSub)
        {
            // A closed finished tab drops its transcript (reopening replays it from the store; its row keeps the
            // identity, status and source-session metadata the roster needs). Live children finish with IsReadOnly still
            // false, so gating this on IsReadOnly used to keep every finished child's whole transcript forever. Bumping
            // the generation discards an in-flight load that belongs to the closed tab instead of filling it behind the
            // scenes.
            TrimSubAgentItemsForCache(closedSub);
            closedSub.HistoryGeneration++;
            closedSub.HistoryLoading = false;
            closedSub.HistoryLoaded = false;
            closedSub.Items.Clear();
            closedSub.Rows.Reset(0);
            closedSub.HasOlderMessages = false;
            closedSub.OlderLoadFailed = false;
            closedSub.OldestSeq = 0;
            closedSub.TurnsBefore = 0;
            closedSub.PagesLoaded = 0;
            closedSub.Metrics = null;
            closedSub.Usage = TokenUsage.Empty;
            closedSub.ContextTokens = 0;
            closedSub.Turn = null;
            closedSub.LastTurn = null;
        }
        if (selectNeighbour && wasActive)
        {
            _activeBottomTabIndex = -1;
            for (var i = index; i < _bottomTabs.Count; i++)
            {
                if (!IsBottomTabFloating(_bottomTabs[i]))
                {
                    _activeBottomTabIndex = i;
                    break;
                }
            }

            if (_activeBottomTabIndex < 0)
            {
                for (var i = Math.Min(index - 1, _bottomTabs.Count - 1); i >= 0; i--)
                {
                    if (!IsBottomTabFloating(_bottomTabs[i]))
                    {
                        _activeBottomTabIndex = i;
                        break;
                    }
                }
            }
        }
        else if (!wasActive && index < _activeBottomTabIndex)
        {
            _activeBottomTabIndex--;
        }

        if (_bottomContextTabIndex == index)
        {
            _bottomContextTabIndex = -1;
        }
        else if (_bottomContextTabIndex > index)
        {
            _bottomContextTabIndex--;
        }

        NormalizeBottomGroupState();
    }

    private void RefreshBottomHistoryButtonText()
    {
        var count = GetBottomHistoryCount();
        if (_bottomHistoryButtonCount == count)
        {
            return;
        }

        _bottomHistoryButtonCount = count;
        _bottomHistoryButtonText = Loc.Instance.Format("subagent.finishedMenu", count);
    }

    private bool IsLiveSubAgentTabOpen(ForgeLiveSubAgent sub)
    {
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (string.Equals(_bottomTabs[i].Id, sub.BottomTabId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Old <c>FinishedSubAgentsViewModel.Items</c>: a store-replayed row stays in the menu even while its read-only tab
    /// is open; a live roster child enters the menu once its tab closed (or it retired). A finished child whose tab is
    /// still docked stays on the roster, out of the menu, until it retires or its tab is closed.
    /// </summary>
    private bool IsInBottomHistoryMenu(ForgeLiveSubAgent sub) =>
        sub.IsReadOnly || (!sub.IsInFlight && !IsLiveSubAgentTabOpen(sub));

    private int GetBottomHistoryCount()
    {
        var count = 0;
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            if (IsInBottomHistoryMenu(_liveSubAgentList[i]))
            {
                count++;
            }
        }

        return count;
    }

    private void RebuildBottomHistoryBuffer()
    {
        _bottomHistoryBuffer.Clear();
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (IsInBottomHistoryMenu(sub))
            {
                _bottomHistoryBuffer.Add(sub);
            }
        }

        // Newest end first, matching FinishedSubAgentsViewModel.Bind.
        for (var i = 1; i < _bottomHistoryBuffer.Count; i++)
        {
            var item = _bottomHistoryBuffer[i];
            var j = i - 1;
            while (j >= 0 && (_bottomHistoryBuffer[j].FinishedAt ?? DateTimeOffset.MinValue) < (item.FinishedAt ?? DateTimeOffset.MinValue))
            {
                _bottomHistoryBuffer[j + 1] = _bottomHistoryBuffer[j];
                j--;
            }

            _bottomHistoryBuffer[j + 1] = item;
        }
    }

    private void RefreshBottomTabOverflow()
    {
        _bottomOverflowTabIndices.Clear();
        var lane = BoundsOf("bottom_tab_strip_lane");
        var needsLayoutPass = lane.Width <= 0f;
        if (lane.Width > 0f)
        {
            var left = lane.X - 0.5f;
            var right = lane.X + lane.Width + 0.5f;
            for (var i = 0; i < _bottomTabs.Count; i++)
            {
                var tab = _bottomTabs[i];
                if (IsBottomTabFloating(tab))
                {
                    continue;
                }

                var bounds = BoundsOf(tab.Id);
                if (bounds.Width <= 0f)
                {
                    needsLayoutPass = true;
                    continue;
                }

                if (bounds.X < left || bounds.X + bounds.Width > right)
                {
                    _bottomOverflowTabIndices.Add(i);
                }
            }
        }

        if (_bottomOverflowTabIndices.Count == 0)
        {
            _isBottomOverflowOpen = false;
        }

        var count = _bottomOverflowTabIndices.Count;
        var signature = count == 0
            ? 0L
            : ((long)count << 32) |
              ((long)_bottomOverflowTabIndices[0] << 16) |
              (long)_bottomOverflowTabIndices[count - 1];
        if (needsLayoutPass || signature != _bottomOverflowSignature)
        {
            // A freshly added tab or a strip resize has no presented bounds this frame; one follow-up render settles
            // the overflow button and its clipped list (old PanelTabStrip layout-pass RefreshOverflow).
            _bottomOverflowSignature = signature;
            Post(BottomTabStripResizedCommand);
        }
    }

    [Command]
    private void BottomTabStripResized() => Invalidate();

    [Command]
    private void ToggleBottomTabOverflow()
    {
        _isSubAgentsHistoryOpen = false;
        _bottomContextTabIndex = -1;
        _isBottomOverflowOpen = !_isBottomOverflowOpen;
        if (_isBottomOverflowOpen
            && _activeBottomTabIndex >= 0
            && _activeBottomTabIndex < _bottomTabs.Count
            && IsBottomGroupVisibleForLayout()
            && !IsBottomTabFloating(_bottomTabs[_activeBottomTabIndex]))
        {
            ScrollIntoView(_bottomTabs[_activeBottomTabIndex].Id);
        }
    }

    [Command]
    private void DismissBottomTabOverflow() => _isBottomOverflowOpen = false;

    [Command]
    private void OpenBottomOverflowTab(int index)
    {
        _isBottomOverflowOpen = false;
        OpenBottomTabByUser(index);
    }

    private void OpenBottomTabByUser(int index)
    {
        if (index < 0 || index >= _bottomTabs.Count)
        {
            return;
        }

        if (IsBottomTabFloating(_bottomTabs[index]))
        {
            return;
        }

        _activeBottomTabIndex = index;
        _bottomContextTabIndex = -1;
        _isBottomOverflowOpen = false;
        if (IsBottomGroupVisibleForLayout())
        {
            // ActivateTabByUser restores a minimized group; it never changes a group that is already open.
            if (IsBottomGroupMinimizedNow())
            {
                _bottomDockMinimized = false;
                _bottomGroupOpenWhileEmpty = false;
            }

            ScrollIntoView(_bottomTabs[index].Id);
            if (IsTerminalBottomTab(_bottomTabs[index]))
            {
                Focus(EnsureTerminalTabState(_bottomTabs[index]).SurfaceId);
            }
        }
    }

    internal void SelectBottomTabModeForTest(int index)
    {
        OpenBottomTabByUser(index);
        Invalidate();
    }

    private void FloatActiveBottomTab()
    {
        NormalizeBottomGroupState();
        FloatBottomTabAt(_activeBottomTabIndex);
    }

    private void FloatBottomTabAt(int index)
    {
        if (index < 0 || index >= _bottomTabs.Count)
        {
            return;
        }

        var tab = _bottomTabs[index];
        if (!_floatingBottomTabIds.Add(tab.Id))
        {
            if (_floatingBottomTabWindows.TryGetValue(tab.Id, out var openWindow))
            {
                openWindow.Raise();
            }

            return;
        }

        // The floating tab leaves the strip; when it was active the group activates its neighbour
        // (old WorkbenchLayout.FloatTab).
        if (index == _activeBottomTabIndex)
        {
            _activeBottomTabIndex = -1;
            for (var i = index; i < _bottomTabs.Count; i++)
            {
                if (!IsBottomTabFloating(_bottomTabs[i]))
                {
                    _activeBottomTabIndex = i;
                    break;
                }
            }

            if (_activeBottomTabIndex < 0)
            {
                for (var i = index - 1; i >= 0; i--)
                {
                    if (!IsBottomTabFloating(_bottomTabs[i]))
                    {
                        _activeBottomTabIndex = i;
                        break;
                    }
                }
            }
        }

        if (!OpenFloatingBottomTabWindow(tab))
        {
            NormalizeBottomGroupState();
            return;
        }

        NormalizeBottomGroupState();
        _statusMessage = Loc.Instance.Format("workbench.bottom.tabFloated", tab.Title);
    }

    private bool OpenFloatingBottomTabWindow(WorkbenchTab tab)
    {
        var app = new ForgeFloatingBottomTabWindowApp(this, tab.Id, tab.Title);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = tab.Title,
                Width = 900,
                Height = 640,
                MinWidth = 240,
                MinHeight = 160,
                Frame = WindowFrame.Custom,
                MinimizeButton = false,
                MaximizeButton = true,
                X = _floatingSeedX,
                Y = _floatingSeedY,
            });
            _floatingBottomTabApps[tab.Id] = app;
            _floatingBottomTabWindows[tab.Id] = window;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("workbench", $"could not open the floating window for tab '{tab.Id}': {ex.Message}", ex);
            app.Dispose();
            DockFloatingBottomTab(tab.Id, closeWindow: false);
            return false;
        }
    }

    private void DockFloatingBottomTab(string tabId, bool closeWindow)
    {
        if (!_floatingBottomTabIds.Remove(tabId))
        {
            return;
        }

        if (closeWindow)
        {
            CloseFloatingBottomTabWindowOnly(tabId);
        }
        else
        {
            _floatingBottomTabWindows.Remove(tabId);
            if (_floatingBottomTabApps.Remove(tabId, out var app))
            {
                app.Dispose();
            }
        }

        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (string.Equals(_bottomTabs[i].Id, tabId, StringComparison.Ordinal))
            {
                _activeBottomTabIndex = i;
                _showBottomDock = true;
                break;
            }
        }

        NormalizeBottomGroupState();
        _statusMessage = Loc.Instance["workbench.bottom.tabDocked"];
        Invalidate();
    }

    private void OnFloatingBottomTabClosed(string tabId)
    {
        if (_suppressFloatingTabClosed || _isDisposing)
        {
            return;
        }

        DockFloatingBottomTab(tabId, closeWindow: false);
    }

    private void CloseFloatingBottomTabWindowOnly(string tabId)
    {
        _floatingBottomTabWindows.Remove(tabId, out var win);
        _floatingBottomTabApps.Remove(tabId, out var app);
        _suppressFloatingTabClosed = true;
        try
        {
            if (win is not null)
            {
                win.Close();
            }

            app?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("workbench", $"closing the floating window for tab '{tabId}' failed: {ex.Message}", ex);
        }
        finally
        {
            _suppressFloatingTabClosed = false;
        }
    }

    private void DisposeFloatingBottomTabWindow()
    {
        _suppressFloatingTabClosed = true;
        try
        {
            foreach (var win in _floatingBottomTabWindows.Values)
            {
                try
                {
                    win.Close();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Forge.Logging.ForgeLog.Warn("workbench", $"closing a floating tab window failed: {ex.Message}", ex);
                }
            }

            foreach (var app in _floatingBottomTabApps.Values)
            {
                app.Dispose();
            }

            _floatingBottomTabWindows.Clear();
            _floatingBottomTabApps.Clear();
        }
        finally
        {
            _suppressFloatingTabClosed = false;
        }
    }

    [Command]
    private void FloatBottomTab() => FloatActiveBottomTab();

    [Command]
    private void FloatBottomTabByDragKey(long dragKey)
    {
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (_bottomTabs[i].DragKey == dragKey)
            {
                // Old PanelTabStrip.FloatOut: open near the release point, 80 px left of the pointer and half a
                // title bar up.
                var mainBounds = Window.Bounds;
                var screenX = (mainBounds.X ?? 0) + (int)MathF.Round(_bottomDragLastX) - 80;
                var screenY = (mainBounds.Y ?? 0) + (int)MathF.Round(_bottomDragLastY) - (int)(BottomTitleBarHeight * 0.5f);
                _floatingSeedX = Math.Max(0, screenX);
                _floatingSeedY = Math.Max(0, screenY);
                try
                {
                    FloatBottomTabAt(i);
                }
                finally
                {
                    _floatingSeedX = null;
                    _floatingSeedY = null;
                }

                Invalidate();
                return;
            }
        }
    }

    [Command]
    private void OpenBottomTabContextMenu(int index)
    {
        if (index >= 0 && index < _bottomTabs.Count)
        {
            DismissAllContextMenus();
            _isSubAgentsHistoryOpen = false;
            _isBottomOverflowOpen = false;
            _bottomContextTabIndex = index;
        }
    }

    [Command]
    private void DismissBottomTabContextMenu() => _bottomContextTabIndex = -1;

    [Command]
    private void FloatBottomTabFromMenu(int index)
    {
        _bottomContextTabIndex = -1;
        FloatBottomTabAt(index);
    }

    [Command]
    private void CloseBottomTabFromMenu(int index)
    {
        _bottomContextTabIndex = -1;
        CloseBottomTab(index);
    }

    [Command]
    private void CloseOtherBottomTabs(int keepIndex)
    {
        _bottomContextTabIndex = -1;
        if (keepIndex < 0 || keepIndex >= _bottomTabs.Count)
        {
            return;
        }

        var keepId = _bottomTabs[keepIndex].Id;
        for (var i = _bottomTabs.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_bottomTabs[i].Id, keepId, StringComparison.Ordinal))
            {
                continue;
            }

            var tab = _bottomTabs[i];
            if (!tab.CanClose || BottomTabBlocksUserClose(tab))
            {
                continue;
            }

            if (IsTerminalBottomTab(tab))
            {
                if (TryRequestCloseTerminalTab(i))
                {
                    // A running program or a pending foreground probe vetoes the sweep until the user answers.
                    var stillThere = false;
                    for (var t = 0; t < _bottomTabs.Count; t++)
                    {
                        if (string.Equals(_bottomTabs[t].Id, tab.Id, StringComparison.Ordinal))
                        {
                            stillThere = true;
                            break;
                        }
                    }

                    if (stillThere)
                    {
                        return;
                    }
                }
                else
                {
                    ForceCloseTerminalTabById(tab.Id);
                }
            }
            else
            {
                RemoveBottomTabAt(i, selectNeighbour: true);
            }
        }
    }

    [Command]
    private void SelectBackgroundJob(int index)
    {
        var jobs = GetBottomBackgroundJobs();
        if (index < 0 || index >= jobs.Count)
        {
            return;
        }

        _selectedBackgroundJobIndex = index;
        _selectedBackgroundJobId = jobs[index].JobId;
    }

    private void RevealBackgroundJobPanel(string jobId)
    {
        var jobs = GetBottomBackgroundJobs();
        var jobIndex = -1;
        for (var i = 0; i < jobs.Count; i++)
        {
            if (string.Equals(jobs[i].JobId, jobId, StringComparison.Ordinal))
            {
                jobIndex = i;
                break;
            }
        }

        _selectedBackgroundJobId = jobId;
        _selectedBackgroundJobIndex = jobIndex;
        SyncBottomJobsTab();
        var tabIndex = _bottomTabs.FindIndex(t => string.Equals(t.Id, "btab_jobs", StringComparison.Ordinal));
        if (tabIndex < 0)
        {
            return;
        }

        if (IsBottomTabFloating(_bottomTabs[tabIndex]))
        {
            DockFloatingBottomTab("btab_jobs", closeWindow: true);
            tabIndex = _bottomTabs.FindIndex(t => string.Equals(t.Id, "btab_jobs", StringComparison.Ordinal));
            if (tabIndex < 0)
            {
                return;
            }
        }

        _activeBottomTabIndex = tabIndex;
        _showBottomDock = true;
        _bottomDockMinimized = false;
        _bottomGroupOpenWhileEmpty = false;
        NormalizeBottomGroupState();
        ScrollIntoView(_bottomTabs[tabIndex].Id);
    }

    [Command]
    private void ClearCompletedBackgroundJobs()
    {
        var jobs = GetBottomBackgroundJobs();
        var removed = false;
        for (var i = jobs.Count - 1; i >= 0; i--)
        {
            if (jobs[i].IsRunning)
            {
                continue;
            }

            jobs.RemoveAt(i);
            removed = true;
        }

        if (!removed)
        {
            return;
        }

        // Old BackgroundJobsPanelViewModel.OnJobsChanged: only drops the selection when the selected row went away,
        // then picks the first running job (else the first job); with nothing left the selection is null.
        var selectedStillThere = false;
        if (!string.IsNullOrEmpty(_selectedBackgroundJobId))
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                if (string.Equals(jobs[i].JobId, _selectedBackgroundJobId, StringComparison.Ordinal))
                {
                    selectedStillThere = true;
                    break;
                }
            }
        }

        if (!selectedStillThere)
        {
            _selectedBackgroundJobId = null;
        }

        EnsureSelectedBackgroundJob(jobs);
        if (jobs.Count == 0)
        {
            SyncBottomJobsTab();
        }
    }

    [Command]
    private void CancelSelectedBackgroundJob()
    {
        var jobs = GetBottomBackgroundJobs();
        EnsureSelectedBackgroundJob(jobs);
        if (_selectedBackgroundJobIndex < 0 || _selectedBackgroundJobIndex >= jobs.Count)
        {
            return;
        }

        var job = jobs[_selectedBackgroundJobIndex];
        if (job.IsRunning)
        {
            CancelBackgroundJob(job.JobId);
        }
    }

    private void EnsureSelectedBackgroundJob(List<ForgeBackgroundJobItem> jobs)
    {
        if (jobs.Count == 0)
        {
            _selectedBackgroundJobIndex = -1;
            _selectedBackgroundJobId = null;
            return;
        }

        var hadSelection = !string.IsNullOrEmpty(_selectedBackgroundJobId);
        if (hadSelection)
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                if (string.Equals(jobs[i].JobId, _selectedBackgroundJobId, StringComparison.Ordinal))
                {
                    _selectedBackgroundJobIndex = i;
                    return;
                }
            }
        }

        // Old BackgroundJobsPanelViewModel: no selection yet picks the newest running job else the newest job; a
        // selection that disappeared picks the first running job else the first job.
        var picked = -1;
        if (hadSelection)
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                if (jobs[i].IsRunning)
                {
                    picked = i;
                    break;
                }
            }

            if (picked < 0)
            {
                picked = 0;
            }
        }
        else
        {
            for (var i = jobs.Count - 1; i >= 0; i--)
            {
                if (jobs[i].IsRunning)
                {
                    picked = i;
                    break;
                }
            }

            if (picked < 0)
            {
                picked = jobs.Count - 1;
            }
        }

        _selectedBackgroundJobIndex = picked;
        _selectedBackgroundJobId = jobs[picked].JobId;
    }

    private void AdoptLiveBackgroundJobsForSession(string? sessionId, bool notifyUi = true)
    {
        if (string.IsNullOrEmpty(sessionId) || string.Equals(_liveJobsOwnerSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.IsNullOrEmpty(_liveJobsOwnerSessionId))
        {
            _liveBackgroundJobsBySession[_liveJobsOwnerSessionId] = _liveBackgroundJobs;
            _selectedBackgroundJobBySession[_liveJobsOwnerSessionId] = _selectedBackgroundJobId;
        }

        if (!_liveBackgroundJobsBySession.TryGetValue(sessionId, out var list))
        {
            list = [];
            _liveBackgroundJobsBySession[sessionId] = list;
        }

        _liveBackgroundJobs = list;
        _liveJobsOwnerSessionId = sessionId;
        _selectedBackgroundJobId = _selectedBackgroundJobBySession.TryGetValue(sessionId, out var selected) ? selected : null;
        _selectedBackgroundJobIndex = -1;
        SettleBackgroundJobs(_liveBackgroundJobs, notifyUi);
        EnsureSelectedBackgroundJob(_liveBackgroundJobs);
        SyncBottomJobsTab();
    }

    /// <summary>
    /// The job list of <paramref name="sessionId"/>: one list per session, and the list on screen is the adopted session's
    /// own entry, so a background job event that names its session lands on that session's list no matter which session the
    /// window shows.
    /// </summary>
    private List<ForgeBackgroundJobItem> BackgroundJobsFor(string sessionId)
    {
        if (!_liveBackgroundJobsBySession.TryGetValue(sessionId, out var list))
        {
            list = [];
            _liveBackgroundJobsBySession[sessionId] = list;
        }

        return list;
    }

    private static ForgeBackgroundJobItem? FindBackgroundJob(List<ForgeBackgroundJobItem> jobs, string jobId)
    {
        for (var i = 0; i < jobs.Count; i++)
        {
            if (string.Equals(jobs[i].JobId, jobId, StringComparison.Ordinal))
            {
                return jobs[i];
            }
        }

        return null;
    }

    private ForgeBackgroundJobItem CreateLiveBackgroundJobItem(
        string jobId,
        string kind,
        string description,
        string sessionId,
        string ownerSessionId,
        string? agentId,
        string? callId,
        DateTimeOffset startedAt,
        BackgroundJobState state,
        TimeSpan elapsed,
        string? tail,
        string? body,
        bool isError)
    {
        return new ForgeBackgroundJobItem
        {
            JobId = jobId,
            Kind = kind,
            Description = description,
            SessionId = sessionId,
            OwnerSessionId = ownerSessionId,
            AgentId = agentId,
            CallId = callId,
            Sequence = ++_backgroundJobSequence,
            StartedAt = startedAt,
            State = NormalizeBackgroundJobState(state, isError),
            Elapsed = elapsed,
            Tail = tail,
            Body = body,
            IsError = NormalizeBackgroundJobState(state, isError) == BackgroundJobState.Error,
        };
    }

    private static BackgroundJobState NormalizeBackgroundJobState(BackgroundJobState state, bool isError) =>
        isError && state == BackgroundJobState.Completed ? BackgroundJobState.Error : state;

    private static bool LiveJobComesFirst(ForgeBackgroundJobItem left, ForgeBackgroundJobItem right) =>
        left.IsRunning != right.IsRunning ? left.IsRunning : left.Sequence < right.Sequence;

    private void OrderLiveBackgroundJobs(List<ForgeBackgroundJobItem> jobs)
    {
        for (var target = 0; target < jobs.Count; target++)
        {
            var earliest = target;
            for (var index = target + 1; index < jobs.Count; index++)
            {
                if (LiveJobComesFirst(jobs[index], jobs[earliest]))
                {
                    earliest = index;
                }
            }

            if (earliest != target)
            {
                var job = jobs[earliest];
                jobs.RemoveAt(earliest);
                jobs.Insert(target, job);
            }
        }
    }

    private const int MaxRetainedFinishedBackgroundJobs = 20;

    private const int MaxRetainedBackgroundJobOutputChars = 256 * 1024;

    private void TrimRetainedLiveBackgroundJobs(List<ForgeBackgroundJobItem> jobs)
    {
        var finishedCount = 0;
        for (var i = 0; i < jobs.Count; i++)
        {
            if (jobs[i].IsFinished)
            {
                finishedCount++;
            }
        }

        var protectedJobs = SelectedBackgroundJobs();
        for (var i = 0; i < jobs.Count && finishedCount > MaxRetainedFinishedBackgroundJobs;)
        {
            if (!jobs[i].IsFinished || protectedJobs.Contains(jobs[i]))
            {
                i++;
                continue;
            }

            // A row still referenced by a transcript strip keeps the object, so drop its output before removing it.
            jobs[i].Body = null;
            jobs[i].Tail = null;
            jobs.RemoveAt(i);
            finishedCount--;
        }
    }

    /// <summary>Every session's selected background job is still on screen in that session's jobs panel and must keep its output.</summary>
    private HashSet<ForgeBackgroundJobItem> SelectedBackgroundJobs()
    {
        var selected = new HashSet<ForgeBackgroundJobItem>(ReferenceEqualityComparer.Instance);
        var activeStored = false;
        foreach (var (sessionId, list) in _liveBackgroundJobsBySession)
        {
            if (ReferenceEquals(list, _liveBackgroundJobs))
            {
                activeStored = true;
            }

            var selectedId = ReferenceEquals(list, _liveBackgroundJobs) && !string.IsNullOrEmpty(_selectedBackgroundJobId)
                ? _selectedBackgroundJobId
                : _selectedBackgroundJobBySession.TryGetValue(sessionId, out var saved) ? saved : null;
            if (!string.IsNullOrEmpty(selectedId) && FindBackgroundJob(list, selectedId) is { } job)
            {
                selected.Add(job);
            }
        }

        if (!activeStored && !string.IsNullOrEmpty(_selectedBackgroundJobId)
            && FindBackgroundJob(_liveBackgroundJobs, _selectedBackgroundJobId) is { } activeJob)
        {
            selected.Add(activeJob);
        }

        return selected;
    }

    private static int BackgroundJobOutputChars(ForgeBackgroundJobItem job) =>
        (job.Body?.Length ?? 0) + (job.Tail?.Length ?? 0);

    /// <summary>
    /// Bounds all retained background-job output across sessions, not just row metadata: the newest/selected bodies stay,
    /// while older finished bodies and then unpinned live tails are released first.
    /// </summary>
    private void TrimRetainedLiveBackgroundJobOutput()
    {
        var total = 0;
        var activeStored = false;
        foreach (var list in _liveBackgroundJobsBySession.Values)
        {
            if (ReferenceEquals(list, _liveBackgroundJobs))
            {
                activeStored = true;
            }

            for (var i = 0; i < list.Count; i++)
            {
                total += BackgroundJobOutputChars(list[i]);
            }
        }

        if (!activeStored)
        {
            for (var i = 0; i < _liveBackgroundJobs.Count; i++)
            {
                total += BackgroundJobOutputChars(_liveBackgroundJobs[i]);
            }
        }

        if (total <= MaxRetainedBackgroundJobOutputChars)
        {
            return;
        }

        var protectedJobs = SelectedBackgroundJobs();
        while (total > MaxRetainedBackgroundJobOutputChars)
        {
            var victim = FindOldestBackgroundJobOutput(protectedJobs, finishedOnly: true, activeStored);
            if (victim is null)
            {
                victim = FindOldestBackgroundJobOutput(protectedJobs, finishedOnly: false, activeStored);
            }

            if (victim is null)
            {
                break;
            }

            total -= BackgroundJobOutputChars(victim);
            victim.Body = null;
            victim.Tail = null;
        }
    }

    private ForgeBackgroundJobItem? FindOldestBackgroundJobOutput(
        HashSet<ForgeBackgroundJobItem> protectedJobs,
        bool finishedOnly,
        bool activeStored)
    {
        ForgeBackgroundJobItem? oldest = null;
        foreach (var list in _liveBackgroundJobsBySession.Values)
        {
            oldest = InspectBackgroundJobOutput(list, protectedJobs, finishedOnly, oldest);
        }

        if (!activeStored)
        {
            oldest = InspectBackgroundJobOutput(_liveBackgroundJobs, protectedJobs, finishedOnly, oldest);
        }

        return oldest;
    }

    private static ForgeBackgroundJobItem? InspectBackgroundJobOutput(
        List<ForgeBackgroundJobItem> list,
        HashSet<ForgeBackgroundJobItem> protectedJobs,
        bool finishedOnly,
        ForgeBackgroundJobItem? oldest)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var job = list[i];
            if (protectedJobs.Contains(job) || BackgroundJobOutputChars(job) == 0)
            {
                continue;
            }

            if (finishedOnly ? !job.IsFinished : job.IsFinished)
            {
                continue;
            }

            if (oldest is null || job.Sequence < oldest.Sequence)
            {
                oldest = job;
            }
        }

        return oldest;
    }

    /// <summary>Re-orders a changed job list, caps its finished rows and re-syncs the panel when it is the list on screen.</summary>
    private void SettleBackgroundJobs(List<ForgeBackgroundJobItem> jobs, bool notifyUi = true)
    {
        OrderLiveBackgroundJobs(jobs);
        TrimRetainedLiveBackgroundJobs(jobs);
        TrimRetainedLiveBackgroundJobOutput();
        JobsChanged(jobs, notifyUi);
    }

    /// <summary>
    /// Repaints the panel when the job list that changed is the one on screen: the jobs tab appears with the first job and
    /// goes with the last, and the rows' status text and live output are what the panel is showing.
    /// </summary>
    private void JobsChanged(List<ForgeBackgroundJobItem> jobs, bool notifyUi = true)
    {
        if (!ReferenceEquals(jobs, _liveBackgroundJobs))
        {
            return;
        }

        SyncBottomJobsTab();
        if (notifyUi)
        {
            Invalidate();
        }
    }

    /// <summary>Records a started background job in the job list of its own session; returns the row that shows it.</summary>
    private ForgeBackgroundJobItem TrackBackgroundJobStarted(AgentBackgroundJobStarted started)
    {
        var jobs = BackgroundJobsFor(started.ResolvedOwnerSessionId);
        if (FindBackgroundJob(jobs, started.JobId) is { } existing)
        {
            return existing;
        }

        var job = CreateLiveBackgroundJobItem(
            started.JobId,
            started.Kind,
            started.Description,
            started.SessionId,
            started.ResolvedOwnerSessionId,
            started.AgentId,
            started.CallId,
            started.StartedAt == default ? DateTimeOffset.UtcNow : started.StartedAt,
            BackgroundJobState.Running,
            TimeSpan.Zero,
            tail: null,
            body: null,
            isError: false);
        jobs.Add(job);
        SettleBackgroundJobs(jobs);
        return job;
    }

    /// <summary>Records one bounded output tail on the job of its own session; null when that session knows no such job.</summary>
    private ForgeBackgroundJobItem? TrackBackgroundJobProgress(AgentBackgroundJobProgress progress)
    {
        var owner = progress.OwnerSessionId.Length > 0 ? progress.OwnerSessionId : progress.SessionId;
        var jobs = BackgroundJobsFor(owner);
        var job = FindBackgroundJob(jobs, progress.JobId);
        if (job is null)
        {
            return null;
        }

        job.Tail = progress.Tail;
        TrimRetainedLiveBackgroundJobOutput();
        JobsChanged(jobs);
        return job;
    }

    /// <summary>Records a settled background job in the job list of its own session; returns the row that shows it.</summary>
    private ForgeBackgroundJobItem TrackBackgroundJobFinished(AgentBackgroundJobFinished finished)
    {
        var jobs = BackgroundJobsFor(finished.ResolvedOwnerSessionId);
        var normalized = NormalizeBackgroundJobState(finished.State, finished.IsError);
        var job = FindBackgroundJob(jobs, finished.JobId);
        if (job is null)
        {
            job = CreateLiveBackgroundJobItem(
                finished.JobId,
                finished.Kind,
                finished.Description,
                finished.SessionId,
                finished.ResolvedOwnerSessionId,
                finished.AgentId,
                finished.CallId,
                DateTimeOffset.UtcNow - finished.Elapsed,
                normalized,
                finished.Elapsed,
                tail: null,
                body: finished.Body,
                isError: finished.IsError);
            jobs.Add(job);
        }
        else
        {
            job.State = normalized;
            job.Elapsed = finished.Elapsed;
            job.Body = finished.Body;
            job.Tail = null;
            job.IsError = normalized == BackgroundJobState.Error;
        }

        SettleBackgroundJobs(jobs);
        return job;
    }

    private void ApplyLiveBackgroundJobSnapshots(string sessionId, IReadOnlyList<BackgroundJobSnapshot> snapshots)
    {
        if (!string.Equals(_liveJobsOwnerSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var changed = false;
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];
            var existing = FindLiveBackgroundJob(snapshot.Id);
            if (existing is not null)
            {
                var normalized = NormalizeBackgroundJobState(snapshot.State, isError: false);
                existing.State = normalized;
                existing.Elapsed = snapshot.Elapsed;
                existing.Tail = snapshot.Tail;
                existing.Body = snapshot.Body;
                existing.IsError = normalized == BackgroundJobState.Error;
                continue;
            }

            var job = CreateLiveBackgroundJobItem(
                snapshot.Id,
                snapshot.Kind,
                snapshot.Description,
                snapshot.SessionId,
                snapshot.OwnerSessionId,
                snapshot.AgentId,
                snapshot.CallId,
                snapshot.StartedAt,
                snapshot.State,
                snapshot.Elapsed,
                snapshot.Tail,
                snapshot.Body,
                isError: false);
            _liveBackgroundJobs.Add(job);
            changed = true;
        }

        if (changed)
        {
            SettleBackgroundJobs(_liveBackgroundJobs);
            return;
        }

        TrimRetainedLiveBackgroundJobOutput();
        JobsChanged(_liveBackgroundJobs);
    }

    private void SyncBottomJobsTab()
    {
        var jobs = GetBottomBackgroundJobs();
        var existingIndex = -1;
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (string.Equals(_bottomTabs[i].Id, "btab_jobs", StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (jobs.Count == 0)
        {
            if (existingIndex >= 0)
            {
                RemoveBottomTabAt(existingIndex, selectNeighbour: true);
            }

            return;
        }

        if (existingIndex >= 0)
        {
            return;
        }

        if (existingIndex < 0)
        {
            // Dock without stealing the active tab (old SyncBackgroundJobsTab).
            var insertAt = _bottomTabs.Count;
            _bottomTabs.Add(new WorkbenchTab
            {
                Id = "btab_jobs",
                Title = Loc.Instance["subagent.toggle"],
                Kind = WorkbenchTabKind.CodeFile,
                Icon = ForgeIcons.Bolt,
                Tone = ForgeTabIconTone.Default,
                CanClose = false,
                DragKey = _nextBottomDragKey++,
            });
            if ((_activeBottomTabIndex < 0 ||
                 _activeBottomTabIndex >= _bottomTabs.Count ||
                 IsBottomTabFloating(_bottomTabs[_activeBottomTabIndex])) && insertAt >= 0)
            {
                _activeBottomTabIndex = _bottomTabs.Count - 1;
            }
        }
    }

    // ─── Rendering ──────────────────────────────────────────────────────────

    private void RenderBottomGroupPanel(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        NormalizeBottomGroupState();
        using (ui.Column(id: "panel-bottom", role: Role.Region, label: Loc.Instance["workbench.bottom.groupName"]).Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            RenderBottomTitleBar(ui, p, wrap);
            if (IsBottomGroupMinimizedNow())
            {
                return;
            }

            var active = GetActiveBottomTab();
            if (active is null)
            {
                RenderBottomEmptyState(ui, p);
            }
            else if (IsTerminalBottomTab(active))
            {
                RenderOverhauledTerminalBody(ui, p, active, wrap);
            }
            else if (IsBottomJobsTab(active) || active.Kind == WorkbenchTabKind.CodeFile)
            {
                RenderBottomBackgroundJobs(ui, p, wrap);
            }
            else
            {
                RenderBottomSubAgentBody(ui, p, active, wrap);
            }
        }
    }

    private static bool IsBottomJobsTab(WorkbenchTab tab) =>
        string.Equals(tab.Id, "btab_jobs", StringComparison.Ordinal);

    /// <summary>
    /// Standard medium (24px box / 14px glyph) icon button used by the tab-strip trailing actions.
    /// </summary>
    internal static void ForgeTitleBarIconButton(
        Ui<Command> ui,
        ForgePalette p,
        VectorPath icon,
        string ariaLabel,
        Command onClick,
        string? tooltip = null,
        ElementId? id = null)
    {
        _ = p;
        var tip = string.IsNullOrEmpty(tooltip) ? ariaLabel : tooltip;
        ui.ForgeIconButton(
            icon,
            ariaLabel,
            onClick,
            tooltip: tip,
            id: id);
    }

    private void RenderBottomTitleBar(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        var activeIndex = GetActiveBottomTabIndex();
        RefreshBottomTabOverflow();
        var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
        var isBottomTabDrag = ActiveTabDragGroup == TabDragGroup.Bottom;
        if (isBottomTabDrag)
        {
            if (_bottomDragTrackedKey != Drag.Payload)
            {
                _bottomDragTrackedKey = Drag.Payload;
                _bottomDragStartX = Drag.Point.X;
                _bottomDragStartY = Drag.Point.Y;
                _bottomDragMode = 0;
                _pendingBottomDragFloatKey = 0;
            }

            _bottomDragLastX = Drag.Point.X;
            _bottomDragLastY = Drag.Point.Y;
            if (_bottomDragMode == 0)
            {
                var stripBounds = BoundsOf("bottom_tab_strip");
                var dy = Drag.Point.Y - _bottomDragStartY;
                var dx = Drag.Point.X - _bottomDragStartX;
                if (stripBounds.Height > 0f &&
                    MathF.Abs(dy) > 32f &&
                    (Drag.Point.Y < stripBounds.Y || Drag.Point.Y > stripBounds.Y + stripBounds.Height))
                {
                    // Old PanelTabStrip: a vertical pull past TabFloatOutDistance while outside the strip floats the tab.
                    _bottomDragMode = 2;
                    _pendingBottomDragFloatKey = Drag.Payload;
                }
                else if (MathF.Abs(dx) > 6f)
                {
                    _bottomDragMode = 1;
                }
            }
        }
        else
        {
            _bottomDragTrackedKey = 0;
            if (_pendingBottomDragFloatKey != 0 && !Drag.Active && !Drag.Dropped)
            {
                // Released off the strip: old PanelTabStrip.FloatOut floats the tab into its own window.
                var key = _pendingBottomDragFloatKey;
                _pendingBottomDragFloatKey = 0;
                Post(WrapCommand(wrap, FloatBottomTabByDragKeyCommand(key)));
            }
        }

        _bottomTabSpecBuffer.Clear();
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            var tab = _bottomTabs[i];
            if (IsBottomTabFloating(tab))
            {
                continue;
            }

            var isActive = i == activeIndex;
            _bottomTabSpecBuffer.Add(new ForgeChromeTabSpec<Command>(
                Id: tab.Id,
                Title: tab.Title,
                IsActive: isActive,
                OnSelect: WrapCommand(wrap, SelectBottomTabCommand(i)),
                Icon: ResolveBottomTabBarIcon(tab, isActive),
                IconTone: ResolveBottomTabIconTone(tab),
                CanClose: CanCloseBottomTab(tab),
                IsDirty: false,
                OnClose: WrapCommand(wrap, CloseBottomTabCommand(i)),
                OnContextMenu: WrapCommand(wrap, OpenBottomTabContextMenuCommand(i)),
                DragKey: tab.DragKey,
                Tooltip: ResolveBottomTabBarTooltip(tab)));
        }

        using (ui.BeginForgeChromeTabStrip(
            _bottomTabSpecBuffer,
            ForgeIcons.Close,
            Loc.Instance["workbench.bottom.groupName"],
            onDropTabLane: isRegionDrag ? null : WrapCommand(wrap, DropBottomTabCommand),
            draggedTabKey: isBottomTabDrag ? Drag.Payload : null,
            dragRegionKey: RegionDragKeyBase + (long)WorkbenchRegion.Main,
            dropGapId: "bottom_tab_drop_gap",
            id: "bottom_tab_strip",
            laneId: "bottom_tab_strip_lane",
            onResize: WrapCommand(wrap, BottomTabStripResizedCommand)))
        {
            if (_bottomOverflowTabIndices.Count > 0)
            {
                ForgeTitleBarIconButton(
                    ui,
                    p,
                    ForgeIcons.EllipsisSolid,
                    Loc.Instance["workbench.moreTabs"],
                    WrapCommand(wrap, ToggleBottomTabOverflowCommand),
                    tooltip: Loc.Instance["workbench.moreTabs"],
                    id: "bottom_tab_overflow");

                if (_isBottomOverflowOpen)
                {
                    RenderBottomOverflowFlyout(ui, p, wrap);
                }
            }

            RefreshBottomHistoryButtonText();
            var historyCount = _bottomHistoryButtonCount < 0 ? 0 : _bottomHistoryButtonCount;
            var historyEnabled = historyCount > 0;
            using (var historyButton = ui.Row(
                    id: "finished-subagents-menu",
                    role: Role.Button,
                    label: _bottomHistoryButtonText)
                .Height(24f)
                .MinHeight(24f)
                .PadX(6f)
                .Gap(3f)
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(ColorF.Transparent)
                .HoverFill(p.SurfaceHover)
                .PressedFill(p.Border)
                .Cursor(PointerCursor.Pointer)
                .Focusable(historyEnabled)
                .FocusRing(historyEnabled)
                .ItemsCenter()
                .OnClick(WrapCommand(wrap, ToggleSubAgentsHistoryCommand))
                .Tooltip(Loc.Instance["subagent.finishedHint"]))
            {
                if (!historyEnabled)
                {
                    historyButton.Disabled(true);
                }

                ui.Text(_bottomHistoryButtonText)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextSecondary);

                ui.Icon(ForgeIcons.ChevronDown)
                    .Size(12f)
                    .TextColor(p.TextSecondary)
                    .Decorative();
            }

            if (_isSubAgentsHistoryOpen)
            {
                RenderBottomHistoryFlyout(ui, p, wrap);
            }

            ForgeTitleBarIconButton(
                ui,
                p,
                ForgeIcons.Plus,
                Loc.Instance["keymap.action.window.newTerminal"],
                WrapCommand(wrap, OpenNewTerminalTabCommand),
                tooltip: Loc.Instance["keymap.action.window.newTerminal"],
                id: "terminal-new");

            var minimized = IsBottomGroupMinimizedNow();
            var minimizeTip = minimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"];
            ForgeTitleBarIconButton(
                ui,
                p,
                minimized ? ForgeIcons.ArrowMaximizeVertical : ForgeIcons.Minimize,
                minimizeTip,
                WrapCommand(wrap, ToggleBottomDockMinimizeCommand),
                tooltip: minimizeTip,
                id: "panel-bottom-minimize");

            if (GetActiveBottomTab() is not null)
            {
                ForgeTitleBarIconButton(
                    ui,
                    p,
                    ForgeIcons.WindowExternal,
                    Loc.Instance["workbench.float"],
                    WrapCommand(wrap, FloatBottomTabCommand),
                    tooltip: Loc.Instance["workbench.float"],
                    id: "panel-bottom-float");
            }

            if (_bottomContextTabIndex >= 0 && _bottomContextTabIndex < _bottomTabs.Count)
            {
                RenderBottomTabContextMenu(ui, p, wrap);
            }
        }
    }

    private static VectorPath? ResolveBottomTabBarIcon(WorkbenchTab tab, bool isActive)
    {
        if (tab.Kind == WorkbenchTabKind.Conversation)
        {
            return isActive ? ForgeIcons.ChatLockFilled : ForgeIcons.ChatLock;
        }

        if (IsBottomJobsTab(tab))
        {
            return ForgeIcons.Bolt;
        }

        // Old TabHeaderView gives Terminal, file and generic kinds no leading glyph.
        return null;
    }

    private ForgeTabIconTone ResolveBottomTabIconTone(WorkbenchTab tab)
    {
        if (tab.Kind == WorkbenchTabKind.Conversation)
        {
            if (FindBottomSubAgent(tab.Id) is { } sub)
            {
                return sub.IsInFlight
                    ? ForgeTabIconTone.Running
                    : sub.IsReadOnly
                        ? ForgeTabIconTone.History
                        : ForgeTabIconTone.Default;
            }

            return tab.Tone;
        }

        return ForgeTabIconTone.Default;
    }

    private string? ResolveBottomTabBarTooltip(WorkbenchTab tab)
    {
        if (tab.Kind == WorkbenchTabKind.Conversation && FindBottomSubAgent(tab.Id) is not null)
        {
            return null;
        }

        return tab.Title;
    }

    private static void RenderBottomEmptyState(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().FillWidth().MinHeight(0f).ItemsCenter().JustifyCenter())
        {
            ui.Text(Loc.Instance["workbench.bottomGroupEmpty"])
                .FontSize(10f)
                .TextColor(p.TextMuted);
        }
    }

    private void RenderBottomOverflowFlyout(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        using (ui.ForgeFlyout(
            WrapCommand(wrap, DismissBottomTabOverflowCommand),
            placement: PopupPlacement.BelowEnd,
            minWidth: 180f,
            maxWidth: 240f,
            id: "bottom_tab_overflow_flyout"))
        {
            for (var i = 0; i < _bottomOverflowTabIndices.Count; i++)
            {
                var index = _bottomOverflowTabIndices[i];
                if (index < 0 || index >= _bottomTabs.Count)
                {
                    continue;
                }

                var tab = _bottomTabs[index];
                ui.ForgeMenuRow(tab.Title, WrapCommand(wrap, OpenBottomOverflowTabCommand(index)), id: tab.Id);
            }
        }
    }

    private void RenderBottomHistoryFlyout(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        using (ui.ForgeFlyout(
            WrapCommand(wrap, DismissSubAgentsHistoryCommand),
            placement: PopupPlacement.BelowEnd,
            minWidth: 260f,
            maxWidth: 320f,
            id: "bottom_subagent_history_flyout"))
        {
            RebuildBottomHistoryBuffer();
            if (_bottomHistoryBuffer.Count == 0)
            {
                ui.Text(Loc.Instance["workbench.bottom.noSubAgents"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Pad(8f);
                return;
            }

            for (var i = 0; i < _bottomHistoryBuffer.Count; i++)
            {
                var sub = _bottomHistoryBuffer[i];
                var liveIndex = _liveSubAgentList.IndexOf(sub);
                // Old FinishedSubAgentsHeaderView dot precedence: a child watched live in this run wears the brand
                // tint (agent-lived declared after the fate classes); stored rows keep the colour of their fate.
                var dotColor = sub.WasLiveTab
                    ? p.BrandAction
                    : sub.OutcomeUnknown
                        ? p.TextMuted
                        : sub.Status switch
                        {
                            SubAgentStatus.Completed => p.StatusSuccess,
                            SubAgentStatus.Stopped => p.StatusWarning,
                            SubAgentStatus.Failed => p.StatusError,
                            _ => p.TextMuted,
                        };
                RenderBottomHistoryRow(
                    ui,
                    p,
                    sub.AgentId,
                    sub.DisplayName,
                    dotColor,
                    WrapCommand(wrap, ReopenLiveSubAgentTabCommand(liveIndex)));
            }
        }
    }

    internal static void RenderBottomHistoryRow(
        Ui<Command> ui,
        ForgePalette p,
        string id,
        string label,
        ColorF dotColor,
        Command onClick)
    {
        using (ui.Row(id: id, role: Role.MenuItem, label: label)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(onClick))
        {
            ui.Box().Size(7f).Radius(3.5f).Fill(dotColor);
            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f);
        }
    }

    private void RenderBottomTabContextMenu(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        var index = _bottomContextTabIndex;
        if (index < 0 || index >= _bottomTabs.Count)
        {
            return;
        }

        using (ui.ForgeContextMenu(WrapCommand(wrap, DismissBottomTabContextMenuCommand), minWidth: 180f, maxWidth: 260f, id: "bottom_tab_ctx_menu"))
        {
            ui.ForgeMenuRow(
                Loc.Instance["workbench.float"],
                WrapCommand(wrap, FloatBottomTabFromMenuCommand(index)));
            ui.ForgeMenuRow(
                Loc.Instance["workbench.tabs.closeCurrent"],
                WrapCommand(wrap, CloseBottomTabFromMenuCommand(index)));
            ui.ForgeMenuRow(
                Loc.Instance["workbench.closeOtherTabs"],
                WrapCommand(wrap, CloseOtherBottomTabsCommand(index)));
        }
    }

    private void RenderBottomSubAgentBody(Ui<Command> ui, ForgePalette p, WorkbenchTab tab, Func<Command, Command>? wrap = null)
    {
        if (FindBottomSubAgent(tab.Id) is { } sub)
        {
            EnsureSubAgentHistoryLoaded(sub);
            RenderActiveSubAgentDock(ui, p, sub, wrap);
            return;
        }

        // Sub-agent tab without a live transcript: the same 3-row SubAgentView silhouette (breadcrumb/status header,
        // transcript body, instrument foot band) without a live transcript behind it.
        var isRunning = tab.Tone == ForgeTabIconTone.Running;
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            using (ui.Row()
                .FillWidth()
                .Height(28f)
                .Pad(new Edges(12f, 2f, 12f, 2f))
                .Gap(2f)
                .Fill(p.CardBg)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                using (ui.Row(id: "subagent-breadcrumb-parent", role: Role.Button, label: Loc.Instance["workbench.bottom.backToParentSession"])
                    .Pad(new Edges(4f, 2f, 4f, 2f))
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(WrapCommand(wrap, FocusMainSessionFromSubAgentCommand))
                    .Tooltip(Loc.Instance["workbench.bottom.backToMainSession"]))
                {
                    ui.Text(Loc.Instance["workbench.bottom.mainSession"])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextMuted);
                }

                ui.Text("›").FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted).Pad(new Edges(2f, 0f, 2f, 0f));
                ui.Text(tab.Title)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .MaxWidth(420f)
                    .Grow()
                    .MinWidth(0f);

                ui.Box().Size(7f).Radius(3.5f).Fill(isRunning ? p.BrandAction : p.TextMuted);
                ui.Text(isRunning ? Loc.Instance["automations.settings.global.running"] : Loc.Instance["changes.diff.viewed"])
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextSecondary);

                if (isRunning)
                {
                    using (ui.Row(role: Role.Button, label: Loc.Instance["lifecycle.handover.stop"])
                        .Height(24f)
                        .PadX(6f)
                        .Gap(5f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.IconButtonHover)
                        .Cursor(PointerCursor.Pointer)
                        .ItemsCenter()
                        .OnClick(WrapCommand(wrap, StopSubAgentTabCommand))
                        .Tooltip(Loc.Instance["subagent.stopTooltip"]))
                    {
                        ui.Icon(ForgeIcons.Stop).Size(14f).TextColor(p.StatusError).Decorative();
                        ui.Text(Loc.Instance["lifecycle.handover.stop"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                    }
                }
            }

            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Pad(12f)
                .Gap(8f)
                .Fill(p.CardBg)
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true))
            {
                using (ui.Column()
                    .FillWidth()
                    .Pad(new Edges(12f, 10f, 12f, 10f))
                    .Gap(6f)
                    .Radius(ForgeMetrics.RadiusMd)
                    .Fill(p.BrandTint)
                    .Border(1f, p.BrandTintBorder))
                {
                    ui.Text(isRunning
                            ? Loc.Instance["workbench.bottom.subagentRunningNote"]
                            : Loc.Instance["workbench.bottom.subagentDoneNote"])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Wrap();
                    ui.Text(_telemetryText)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextSecondary);
                }
            }

            using (ui.Row()
                .FillWidth()
                .Height(28f)
                .Pad(new Edges(10f, 0f, 10f, 0f))
                .Gap(10f)
                .Fill(p.PanelTitleBar)
                .BorderTop(1f, p.Border)
                .ItemsCenter())
            {
                ui.Text(_activeModelOptions[_selectedModelIndex].Label)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                if (!string.IsNullOrEmpty(_sessionCacheTtlLabel))
                {
                    ui.Text(_sessionCacheTtlLabel).FontSize(10f).TextColor(p.TextMuted);
                }

                if (!string.IsNullOrEmpty(_sessionUsageLabel))
                {
                    ui.Text(_sessionUsageLabel).Font(ForgeFonts.Code).FontSize(10f).TextColor(p.TextSecondary);
                }

                ui.Text(_contextUsageLabel).Font(ForgeFonts.CodeBold).FontSize(10f).TextColor(p.BrandAction);
            }
        }
    }

    private void RenderBottomBackgroundJobs(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        var jobs = GetBottomBackgroundJobs();
        EnsureSelectedBackgroundJob(jobs);

        var runningCount = 0;
        var hasFinished = false;
        for (var i = 0; i < jobs.Count; i++)
        {
            if (jobs[i].IsRunning)
            {
                runningCount++;
            }
            else
            {
                hasFinished = true;
            }
        }

        if (_runningJobBadgeCount != runningCount)
        {
            _runningJobBadgeCount = runningCount;
            _runningJobBadgeText = runningCount.ToString(CultureInfo.InvariantCulture);
        }

        var commands = GetJobsViewCommands();
        if (wrap is not null)
        {
            commands = new JobsViewCommands(
                WrapCommand(wrap, commands.ClearCompleted),
                WrapCommand(wrap, commands.CancelSelected),
                new WrappedJobsSelect(commands.Select, wrap).Invoke);
        }

        RenderBackgroundJobsView(
            ui,
            p,
            jobs,
            _selectedBackgroundJobIndex,
            runningCount,
            hasFinished,
            _runningJobBadgeText,
            in commands);
    }

    internal readonly record struct JobsViewCommands(
        Command ClearCompleted,
        Command CancelSelected,
        Func<int, Command> Select);

    private sealed class WrappedJobsSelect(Func<int, Command> source, Func<Command, Command> wrap)
    {
        public Command Invoke(int index) => WrapCommand(wrap, source(index));
    }

    internal static void RenderBackgroundJobsView(
        Ui<Command> ui,
        ForgePalette p,
        List<ForgeBackgroundJobItem> jobs,
        int selectedIndex,
        int runningCount,
        bool hasFinished,
        string runningBadgeText,
        in JobsViewCommands commands)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg).Gap(0f))
        {
            using (ui.Row()
                .FillWidth()
                .Pad(new Edges(12f, 7f, 10f, 6f))
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                using (ui.Row().Gap(7f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["subagent.toggle"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .UiBold()
                        .TextColor(p.TextPrimary);
                    if (runningCount > 0)
                    {
                        using (ui.Row()
                            .MinWidth(16f)
                            .Height(16f)
                            .PadX(4f)
                            .Radius(8f)
                            .Fill(p.BrandAction)
                            .ItemsCenter()
                            .JustifyCenter()
                            .Tooltip(runningBadgeText))
                        {
                            ui.Text(runningBadgeText)
                                .FontSize(10f)
                                .TextColor(p.TextOnBrand);
                        }
                    }
                }

                ui.Spacer();
                using (var clear = ui.Row(role: Role.Button, label: Loc.Instance["session.backgroundJobs.panel.clearCompleted"])
                    .Height(18f)
                    .MinHeight(18f)
                    .Pad(new Edges(2f, 2f, 2f, 2f))
                    .Radius(ForgeMetrics.RadiusButton)
                    .Fill(ColorF.Transparent)
                    .HoverFill(ColorF.Transparent)
                    .PressedFill(p.IconButtonHover)
                    .Cursor(hasFinished ? PointerCursor.Pointer : PointerCursor.Default)
                    .Focusable(hasFinished)
                    .FocusRing(hasFinished)
                    .ItemsCenter()
                    .OnClick(commands.ClearCompleted)
                    .Tooltip(Loc.Instance["session.backgroundJobs.panel.clearCompleted"]))
                {
                    if (!hasFinished)
                    {
                        clear.Disabled(true).Opacity(0.45f);
                    }

                    ui.Text(Loc.Instance["session.backgroundJobs.panel.clearCompleted"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.BrandAction);
                }
            }

            using (ui.Row().Grow().MinWidth(0f).MinHeight(0f).Gap(0f))
            {
                using (ui.Column()
                    .Width(230f)
                    .MinHeight(0f)
                    .Fill(ColorF.Transparent)
                    .Border(new Edges(0f, 0f, 1f, 0f), p.Border)
                    .ScrollY()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                    .Pad(new Edges(6f, 6f, 6f, 6f))
                    .Gap(1f))
                {
                    for (var i = 0; i < jobs.Count; i++)
                    {
                        RenderBottomJobRow(ui, p, jobs[i], i, i == selectedIndex, commands.Select(i));
                    }
                }

                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(ColorF.Transparent))
                {
                    if (jobs.Count == 0 || selectedIndex < 0 || selectedIndex >= jobs.Count)
                    {
                        using (ui.Column().Grow().FillWidth().ItemsCenter().JustifyCenter())
                        {
                            ui.Text(Loc.Instance["session.backgroundJobs.panel.empty"])
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .TextColor(p.TextSecondary);
                        }
                    }
                    else
                    {
                        RenderBottomJobDetail(ui, p, jobs[selectedIndex], commands.CancelSelected);
                    }
                }
            }
        }
    }

    private static void RenderBottomJobRow(Ui<Command> ui, ForgePalette p, ForgeBackgroundJobItem job, int index, bool selected, Command onSelect)
    {
        if (index > 0)
        {
            using (ui.Row().FillWidth().Pad(new Edges(2f, 2f, 2f, 2f)))
            {
                ui.Box()
                    .FillWidth()
                    .Height(1f)
                    .Fill(ColorF.Transparent)
                    .BorderTop(1f, p.DividerSubtle)
                    .BorderLine(BorderLine.Dashed);
            }
        }

        using (ui.Row(id: job.JobId, role: Role.ListItem, label: job.Description)
            .FillWidth()
            .MinHeight(39f)
            .Pad(new Edges(2f, 4f, 2f, 4f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(selected ? p.SurfaceSelected : p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(onSelect))
        {
            var dot = job.State switch
            {
                BackgroundJobState.Running => p.BrandAction,
                BackgroundJobState.Error => p.StatusError,
                _ => p.TextMuted,
            };
            ui.Box().Size(7f).Radius(3.5f).Fill(dot).Tooltip(JobStatusLabel(job));

            using (ui.Column().Grow().MinWidth(0f).Gap(1f))
            {
                ui.Text(JobKindLabel(job.Kind))
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold()
                    .TextColor(p.TextPrimary)
                    .Ellipsis();
                ui.Text(JobAgentLabel(job))
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextSecondary)
                    .Ellipsis();
            }

            using (ui.Row().Gap(6f).ItemsCenter())
            {
                ui.Text(JobElapsedText(job))
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextSecondary);
                ui.Text(JobStatusLabel(job))
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextSecondary);
            }
        }
    }

    private static void RenderBottomJobDetail(Ui<Command> ui, ForgePalette p, ForgeBackgroundJobItem job, Command cancelSelected)
    {
        using (ui.Column()
            .Grow()
            .MinHeight(0f)
            .Fill(ColorF.Transparent)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false)
            .Pad(new Edges(12f, 10f, 12f, 10f))
            .Gap(9f))
        {
            using (ui.Row().FillWidth().Gap(8f).ItemsStart())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(JobKindLabel(job.Kind))
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .UiBold()
                        .TextColor(p.TextPrimary)
                        .Wrap();
                    using (ui.Row().Gap(6f).ItemsCenter())
                    {
                        ui.Text(job.JobId).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                        ui.Text("·").FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                        ui.Text(JobAgentLabel(job)).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                        ui.Text("·").FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                        ui.Text(JobElapsedText(job))
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextSecondary);
                        ui.Text(JobStatusLabel(job)).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary);
                    }
                }

                if (job.IsRunning)
                {
                    using (ui.Row(role: Role.Button, label: Loc.Instance["session.backgroundJobs.cancel"])
                        .Height(18f)
                        .MinHeight(18f)
                        .Pad(new Edges(2f, 2f, 2f, 2f))
                        .Radius(ForgeMetrics.RadiusButton)
                        .Fill(ColorF.Transparent)
                        .HoverFill(ColorF.Transparent)
                        .PressedFill(p.IconButtonHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .ItemsCenter()
                        .OnClick(cancelSelected))
                    {
                        ui.Text(Loc.Instance["session.backgroundJobs.cancel"])
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.BrandAction);
                    }
                }
            }

            using (ui.Column()
                .FillWidth()
                .Pad(new Edges(8f, 6f, 8f, 6f))
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(p.SurfaceSubtle)
                .Border(1f, p.Border))
            {
                ui.Text(job.Description)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.Column().FillWidth().Gap(4f))
            {
                ui.Text(job.IsRunning ? Loc.Instance["session.backgroundJobs.output.live"] : Loc.Instance["files.preview.notebook.output.stream"])
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextSecondary);

                var output = job.IsRunning
                    ? !string.IsNullOrEmpty(job.Tail) ? job.Tail : job.Body ?? string.Empty
                    : job.Body ?? string.Empty;
                using (ui.Column()
                    .FillWidth()
                    .Pad(new Edges(8f, 6f, 8f, 6f))
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(p.SurfaceSubtle)
                    .Border(1f, p.Border))
                {
                    if (output.Length > 0)
                    {
                        ui.Text(output)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextPrimary)
                            .Wrap()
                            .Selectable(true);
                    }
                }

                if (output.Length == 0)
                {
                    ui.Text(Loc.Instance["session.backgroundJobs.output.empty"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextSecondary);
                }
            }
        }
    }

    private static string JobKindLabel(string kind) =>
        string.Equals(kind, "codemode", StringComparison.OrdinalIgnoreCase)
            ? Loc.Instance["extensions.tool.script"]
            : Loc.Instance["session.synthetic.actor.shell"];

    private static string JobAgentLabel(ForgeBackgroundJobItem job) =>
        string.IsNullOrEmpty(job.AgentId) || string.Equals(job.AgentId, "root", StringComparison.Ordinal)
            ? Loc.Instance["providers.agents.main"]
            : job.AgentId;

    private static string JobElapsedText(ForgeBackgroundJobItem job) => job.ElapsedText;

    private static string JobStatusLabel(ForgeBackgroundJobItem job) =>
        job.State switch
        {
            BackgroundJobState.Running => Loc.Instance["automations.settings.global.running"],
            BackgroundJobState.Completed => Loc.Instance["automations.settings.status.completed"],
            BackgroundJobState.Error => Loc.Instance["automations.settings.status.failed"],
            _ => Loc.Instance["automations.settings.status.cancelled"],
        };

    // Host bridge for the floating single-tab window.
    internal string GetFloatingBottomTabTitle(string tabId)
    {
        for (var i = 0; i < _bottomTabs.Count; i++)
        {
            if (string.Equals(_bottomTabs[i].Id, tabId, StringComparison.Ordinal))
            {
                return _bottomTabs[i].Title;
            }
        }

        return Loc.Instance["workbench.bottom.tabFallback"];
    }

    internal void CopyFloatingBottomTabLines(string tabId, List<string> target)
    {
        if (FindBottomSubAgent(tabId) is { } sub)
        {
            for (var i = 0; i < sub.Items.Count; i++)
            {
                var item = sub.Items[i];
                target.Add(string.IsNullOrEmpty(item.Text) ? item.Kind.ToString() : item.Text);
            }

            return;
        }

    }

    internal void OnFloatingBottomTabClosedRequested(string tabId) => OnFloatingBottomTabClosed(tabId);

    internal bool IsBottomTabFloatingForTest(string tabId) => _floatingBottomTabIds.Contains(tabId);
    internal void ExpandBottomGroupForTest()
    {
        RevealBottomGroupBody();
        Invalidate();
    }

    internal void FloatActiveBottomTabForTest()
    {
        FloatActiveBottomTab();
        Invalidate();
    }

    internal void DockFloatingBottomTabForTest()
    {
        foreach (var id in _floatingBottomTabIds.ToArray())
        {
            DockFloatingBottomTab(id, closeWindow: true);
        }

        Invalidate();
    }

    bool IForgeFloatingBottomTabHost.IsDarkTheme => _isDark;
    string IForgeFloatingBottomTabHost.GetFloatingTabTitle(string tabId) => GetFloatingBottomTabTitle(tabId);
    void IForgeFloatingBottomTabHost.CopyFloatingTabLines(string tabId, List<string> lines) => CopyFloatingBottomTabLines(tabId, lines);
    void IForgeFloatingBottomTabHost.OnFloatingTabClosed(string tabId) => OnFloatingBottomTabClosedRequested(tabId);

    string IForgeFloatingBottomTabHost.GetFloatingHistoryButtonText()
    {
        RefreshBottomHistoryButtonText();
        return _bottomHistoryButtonText;
    }

    bool IForgeFloatingBottomTabHost.IsFloatingHistoryEnabled()
    {
        RefreshBottomHistoryButtonText();
        return _bottomHistoryButtonCount > 0;
    }

    void IForgeFloatingBottomTabHost.CopyFloatingHistoryRows(List<FloatingHistoryRow> rows)
    {
        rows.Clear();
        var palette = _isDark ? ForgePalette.Dark : ForgePalette.Light;
        RebuildBottomHistoryBuffer();
        for (var i = 0; i < _bottomHistoryBuffer.Count; i++)
        {
            var sub = _bottomHistoryBuffer[i];
            var dotColor = sub.WasLiveTab
                ? palette.BrandAction
                : sub.OutcomeUnknown
                    ? palette.TextMuted
                    : sub.Status switch
                    {
                        SubAgentStatus.Completed => palette.StatusSuccess,
                        SubAgentStatus.Stopped => palette.StatusWarning,
                        SubAgentStatus.Failed => palette.StatusError,
                        _ => palette.TextMuted,
                    };
            rows.Add(new FloatingHistoryRow(
                sub.AgentId,
                sub.DisplayName,
                dotColor,
                _liveSubAgentList.IndexOf(sub)));
        }
    }

    void IForgeFloatingBottomTabHost.OpenFloatingHistoryRow(int index)
    {
        ReopenLiveSubAgentTab(index);
        Invalidate();
    }

    void IForgeFloatingBottomTabHost.OpenFloatingNewTerminal()
    {
        OpenNewTerminalTab();
        Invalidate();
    }

    TerminalTabState? IForgeFloatingBottomTabHost.GetFloatingTerminalState(string tabId) =>
        _terminalTabs.TryGetValue(tabId, out var state) ? state : null;

    void IForgeFloatingBottomTabHost.SendFloatingTerminalInput(string tabId, string data)
    {
        if (_terminalTabs.TryGetValue(tabId, out var state))
        {
            SendTerminalInput(state, data);
        }
    }

    void IForgeFloatingBottomTabHost.RestartFloatingTerminal(string tabId)
    {
        if (_terminalTabs.TryGetValue(tabId, out var state))
        {
            RestartTerminalState(state);
        }
    }

    void IForgeFloatingBottomTabHost.ForceCloseFloatingTerminal(string tabId)
    {
        ForceCloseTerminalTabById(tabId);
        _statusMessage = Loc.Instance["workbench.bottom.terminalTabClosed"];
        Invalidate();
    }

    bool IForgeFloatingBottomTabHost.IsFloatingJobsTab(string tabId) =>
        string.Equals(tabId, "btab_jobs", StringComparison.Ordinal);

    FloatingJobsView? IForgeFloatingBottomTabHost.GetFloatingJobsView(string tabId)
    {
        if (!string.Equals(tabId, "btab_jobs", StringComparison.Ordinal))
        {
            return null;
        }

        var jobs = GetBottomBackgroundJobs();
        EnsureSelectedBackgroundJob(jobs);
        var runningCount = 0;
        var hasFinished = false;
        for (var i = 0; i < jobs.Count; i++)
        {
            if (jobs[i].IsRunning)
            {
                runningCount++;
            }
            else
            {
                hasFinished = true;
            }
        }

        return new FloatingJobsView(jobs, _selectedBackgroundJobIndex, runningCount, hasFinished);
    }

    void IForgeFloatingBottomTabHost.SelectFloatingJob(int index)
    {
        SelectBackgroundJob(index);
        Invalidate();
    }

    void IForgeFloatingBottomTabHost.ClearFloatingCompletedJobs()
    {
        ClearCompletedBackgroundJobs();
        Invalidate();
    }

    void IForgeFloatingBottomTabHost.CancelFloatingSelectedJob()
    {
        CancelSelectedBackgroundJob();
        Invalidate();
    }

    internal sealed class FloatingSubAgentUi
    {
        public required ForgeLiveSubAgent Sub { get; init; }
        public required ForgeTranscriptCallbacks<Command> Callbacks { get; init; }
        public required Command BackToParent { get; init; }
        public required Command Stop { get; init; }
        public required Command LoadOlder { get; init; }
    }

    private FloatingSubAgentUi GetOrBuildFloatingSubAgentUi(ForgeFloatingBottomTabWindowApp window, ForgeLiveSubAgent sub)
    {
        if (window.SubAgentUi is { } existing && ReferenceEquals(existing.Sub, sub))
        {
            return existing;
        }

        window.SubAgentContextMenuRow = -1;
        var wrap = new Func<Command, Command>(command => WrapSubAgentCommand(command, sub, window));
        var callbacks = WrapTranscriptCallbacks(EnsureSubAgentTranscriptCallbacks(), wrap);
        var context = new FloatingSubAgentUi
        {
            Sub = sub,
            Callbacks = callbacks,
            BackToParent = wrap(FocusMainSessionFromSubAgentCommand),
            Stop = wrap(StopSubAgentTabCommand),
            LoadOlder = wrap(SubAgentLoadOlderCommand),
        };
        window.SubAgentUi = context;
        return context;
    }

    bool IForgeFloatingBottomTabHost.RenderFloatingSubAgent(
        Ui<Command> ui,
        ForgePalette p,
        string tabId,
        ForgeFloatingBottomTabWindowApp window,
        bool usagePopupOpen,
        int contextMenuRowIndex,
        bool hasTextSelection,
        float viewportWidth,
        float viewportHeight,
        Command toggleUsage,
        Command dismissUsage)
    {
        if (FindBottomSubAgent(tabId) is not { } sub)
        {
            return false;
        }

        EnsureSubAgentHistoryLoaded(sub);
        var context = GetOrBuildFloatingSubAgentUi(window, sub);
        var previousWindow = _activeFloatingBottomTabUiApp;
        _activeFloatingBottomTabUiApp = window;
        try
        {
            var dockCommands = new SubAgentDockCommands(
                context.BackToParent,
                context.Stop,
                toggleUsage,
                dismissUsage,
                context.LoadOlder);
            var callbacks = context.Callbacks;
            RenderSubAgentDockView(
                ui,
                p,
                sub,
                in dockCommands,
                in callbacks,
                TranscriptWorkspaceRoot,
                usagePopupOpen,
                contextMenuRowIndex,
                hasTextSelection,
                viewportWidth,
                viewportHeight,
                _transcriptDrawerDrag);
        }
        finally
        {
            _activeFloatingBottomTabUiApp = previousWindow;
        }

        return true;
    }

    void IForgeFloatingBottomTabHost.DismissAllContextMenus() => DismissAllContextMenus();

    internal void InvalidateFloatingBottomTabWindows()
    {
        if (_floatingBottomTabApps.Count == 0)
        {
            return;
        }

        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.Invalidate();
        }
    }

    private bool HasBottomSubAgentActivity() => _liveSubAgentList.Count > 0 || _liveBackgroundJobs.Count > 0;
}

internal readonly record struct FloatingHistoryRow(
    string Id,
    string Name,
    ColorF DotColor,
    int ActionIndex);

internal readonly record struct FloatingJobsView(
    List<ForgeBackgroundJobItem> Jobs,
    int SelectedIndex,
    int RunningCount,
    bool HasFinished);

/// <summary>Host callbacks for the floating single bottom-tab window.</summary>
internal interface IForgeFloatingBottomTabHost
{
    bool IsDarkTheme { get; }
    string GetFloatingTabTitle(string tabId);
    void CopyFloatingTabLines(string tabId, List<string> lines);
    void OnFloatingTabClosed(string tabId);
    string GetFloatingHistoryButtonText();
    bool IsFloatingHistoryEnabled();
    void CopyFloatingHistoryRows(List<FloatingHistoryRow> rows);
    void OpenFloatingHistoryRow(int index);
    void OpenFloatingNewTerminal();
    ForgeWorkbenchPrototypeApp.TerminalTabState? GetFloatingTerminalState(string tabId);
    void SendFloatingTerminalInput(string tabId, string data);
    void RestartFloatingTerminal(string tabId);
    void ForceCloseFloatingTerminal(string tabId);
    bool IsFloatingJobsTab(string tabId);
    FloatingJobsView? GetFloatingJobsView(string tabId);
    void SelectFloatingJob(int index);
    void ClearFloatingCompletedJobs();
    void CancelFloatingSelectedJob();
    bool RenderFloatingSubAgent(
        Ui<Command> ui,
        ForgePalette p,
        string tabId,
        ForgeFloatingBottomTabWindowApp window,
        bool usagePopupOpen,
        int contextMenuRowIndex,
        bool hasTextSelection,
        float viewportWidth,
        float viewportHeight,
        Command toggleUsage,
        Command dismissUsage);
    void DismissAllContextMenus();
}

/// <summary>
/// The little window a floated bottom tab lives in:
/// a 40 px WindowShell header with the group's header tools, the real tab body and maximize/close buttons;
/// closing the window docks the tab back.
/// </summary>
internal sealed partial class ForgeFloatingBottomTabWindowApp : CushtyUI.App, IDisposable
{
    private readonly IForgeFloatingBottomTabHost _host;
    private readonly string _tabId;
    private readonly string _title;
    private readonly ForgeNotificationCenter _notificationCenter = ForgeNotificationCenter.Current;
    private readonly ForgeNotificationView[] _notificationViewBuffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
    private Func<string, Command>? _dismissNotificationCommandFactory;
    private Func<string, Command>? _invokeNotificationActionCommandFactory;
    private bool _windowTracked;
    private AppWindow? _trackedWindow;
    private readonly List<string> _lines = [];
    private readonly List<FloatingHistoryRow> _historyRows = [];
    private bool _closedNotified;
    private bool _historyOpen;
    private ForgeWorkbenchPrototypeApp.JobsViewCommands? _jobsViewCommands;
    private int _floatingRunningJobBadgeCount = -1;
    private string _floatingRunningJobBadgeText = "0";
    private ForgeWorkbenchPrototypeApp.TerminalViewCommands? _terminalCommands;
    private bool _subAgentUsageOpen;
    private bool _terminalInitialFocusDone;
    private int _subAgentContextMenuRow = -1;
    private char[] _selectionBuffer = [];
    internal ForgeWorkbenchPrototypeApp.FloatingSubAgentUi? SubAgentUi { get; set; }
    internal int SubAgentContextMenuRow { get => _subAgentContextMenuRow; set => _subAgentContextMenuRow = value; }

    public ForgeFloatingBottomTabWindowApp(IForgeFloatingBottomTabHost host, string tabId, string title)
    {
        _host = host;
        _tabId = tabId;
        _title = title;
        Theme = host.IsDarkTheme ? ForgeTheme.Dark : ForgeTheme.Light;
    }

    [Command]
    private void FloatingToggleMaximize() => Window.ToggleMaximize();

    [Command]
    private void FloatingCloseWindow() => Window.Close();

    [Command]
    private void ToggleFloatingHistory() => _historyOpen = !_historyOpen;

    [Command]
    private void DismissFloatingHistory() => _historyOpen = false;

    [Command]
    private void OpenFloatingHistory(int index)
    {
        _historyOpen = false;
        _host.OpenFloatingHistoryRow(index);
    }

    [Command]
    private void OpenFloatingNewTerminal() => _host.OpenFloatingNewTerminal();

    [Command]
    private void SelectFloatingJob(int index) => _host.SelectFloatingJob(index);

    [Command]
    private void ClearFloatingCompletedJobs() => _host.ClearFloatingCompletedJobs();

    [Command]
    private void CancelFloatingSelectedJob() => _host.CancelFloatingSelectedJob();

    [Command]
    private void FloatingTerminalInput(string data) => _host.SendFloatingTerminalInput(_tabId, data);

    [Command]
    private void FloatingTerminalTyped()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            var text = state.TypedText.Text;
            if (ForgeWorkbenchPrototypeApp.ContainsPrintableTerminalText(text))
            {
                ForgeWorkbenchPrototypeApp.ClearPendingTerminalAmbiguous(state);
                if (ReferenceEquals(_floatingPendingAmbiguousTerminalState, state))
                {
                    _floatingPendingAmbiguousTerminalState = null;
                }

                _host.SendFloatingTerminalInput(_tabId, text.ToString());
            }
        }
    }

    [Command]
    private void FloatingTerminalCancelClose()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.IsClosePromptVisible = false;
        }
    }

    [Command]
    private void FloatingTerminalConfirmClose() => _host.ForceCloseFloatingTerminal(_tabId);

    [Command]
    private void FloatingTerminalToggleSearchCase()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            ForgeWorkbenchPrototypeApp.ToggleTerminalSearchCaseState(state);
            ScrollFloatingTerminalSearchIntoView(state);
        }
    }

    [Command]
    private void FloatingTerminalStepSearch(int delta)
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            var lineIndex = ForgeWorkbenchPrototypeApp.StepTerminalSearchState(state, delta);
            if (lineIndex >= 0 &&
                ForgeWorkbenchPrototypeApp.ShouldScrollTerminalSearchToLine(
                    state,
                    lineIndex,
                    ScrollOffsetOf(state.SurfaceId).Y))
            {
                ScrollTo(state.SurfaceId, ForgeWorkbenchPrototypeApp.TerminalSearchScrollY(state, lineIndex));
            }
        }
    }

    [Command]
    private void FloatingTerminalCloseSearch()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            ForgeWorkbenchPrototypeApp.CloseTerminalSearchState(state);
        }
    }

    [Command]
    private void FloatingTerminalRestart() => _host.RestartFloatingTerminal(_tabId);

    [Command]
    private void FloatingTerminalPaste()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            _host.SendFloatingTerminalInput(
                _tabId,
                ForgeWorkbenchPrototypeApp.WrapTerminalPaste(
                    state,
                    ForgeWorkbenchPrototypeApp.NormalizeTerminalPaste(ClipboardText())));
        }
    }

    [Command]
    private void FloatingTerminalSurfaceResized()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            ForgeWorkbenchPrototypeApp.ResizeTerminalToBounds(state, LaidOutBoundsOf(state.SurfaceId));
        }
    }

    [Command]
    private void FloatingTerminalSurfaceFocusChanged()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.IsSurfaceFocused = FocusIsIn(state.SurfaceId);
        }
    }

    [Command]
    private void FloatingTerminalCopySelection()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.IsContextMenuOpen = false;
            var text = ForgeWorkbenchPrototypeApp.GetTerminalSelectionText(state);
            if (text.Length > 0)
            {
                SetClipboard(text);
            }
        }
    }

    [Command]
    private void FloatingTerminalOpenContextMenu()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            _host.DismissAllContextMenus();
            state.IsContextMenuOpen = true;
            Focus(state.SurfaceId);
        }
    }

    [Command]
    private void FloatingTerminalDismissContextMenu()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.IsContextMenuOpen = false;
        }
    }

    [Command]
    private void FloatingTerminalClearScreen()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.IsContextMenuOpen = false;
            state.ClearBuffer();
        }
    }

    [Command]
    private void FloatingTerminalOpenSearch()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            ForgeWorkbenchPrototypeApp.OpenTerminalSearchState(state);
            Focus(state.SearchInputId);
        }
    }

    [Command]
    private void FloatingTerminalSearchChanged()
    {
        if (_host.GetFloatingTerminalState(_tabId) is { } state)
        {
            state.SearchDirty = true;
            ForgeWorkbenchPrototypeApp.RecomputeTerminalSearch(state, force: true);
            ScrollFloatingTerminalSearchIntoView(state);
        }
    }

    private void ScrollFloatingTerminalSearchIntoView(ForgeWorkbenchPrototypeApp.TerminalTabState state)
    {
        if (ForgeWorkbenchPrototypeApp.TryGetCurrentTerminalSearchLine(state, out var lineIndex) &&
            ForgeWorkbenchPrototypeApp.ShouldScrollTerminalSearchToLine(
                state,
                lineIndex,
                ScrollOffsetOf(state.SurfaceId).Y))
        {
            ScrollTo(state.SurfaceId, ForgeWorkbenchPrototypeApp.TerminalSearchScrollY(state, lineIndex));
        }
    }

    [Command]
    private void FloatingSubAgentToggleUsage() => _subAgentUsageOpen = !_subAgentUsageOpen;

    [Command]
    private void FloatingSubAgentDismissUsage() => _subAgentUsageOpen = false;

    [Command]
    private void DismissNotification(string key) => _notificationCenter.Dismiss(key);

    [Command]
    private void InvokeNotificationAction(string key) => _notificationCenter.InvokeAction(key);

    private Func<string, Command> DismissNotificationCommandFactory =>
        _dismissNotificationCommandFactory ??= DismissNotificationCommand;

    private Func<string, Command> InvokeNotificationActionCommandFactory =>
        _invokeNotificationActionCommandFactory ??= InvokeNotificationActionCommand;

    private void RenderFloatingNotifications(Ui<Command> ui, ForgePalette p) =>
        ForgeNotificationOverlay.Render(
            ui,
            p,
            _notificationCenter,
            _notificationViewBuffer,
            DismissNotificationCommandFactory,
            InvokeNotificationActionCommandFactory);

    public override void OnWindowChanged(CushtyUI.UiContext ui, WindowChanges changes)
    {
        base.OnWindowChanged(ui, changes);
        Forge.App.Backend.ForgeNotificationWindowTracker.Update(Window);
        if ((changes & (WindowChanges.Size | WindowChanges.Scale)) != 0)
        {
            Invalidate();
        }
    }

    protected override void Started(CushtyUI.UiContext ui)
    {
        base.Started(ui);
        ForgeWindowShell.SuppressTaskbarButtonForOwnedWindow(Window);
        ForgeWindowShell.ApplyWindowIcon(Window);
        ForgeFonts.RegisterWindow(this);
        _trackedWindow = Window;
        ForgeNotificationWindowTracker.Track(Window, rendersNotifications: true);
        _windowTracked = true;
        _notificationCenter.AttachUi(this, Invalidate);
    }

    public override void OnClosed(CushtyUI.UiContext ui)
    {
        _notificationCenter.DetachUi(this);
        if (_windowTracked && _trackedWindow is { } window)
        {
            _windowTracked = false;
            _trackedWindow = null;
            ForgeNotificationWindowTracker.Untrack(window);
        }

        ForgeFonts.UnregisterWindow(this);
        if (!_closedNotified)
        {
            _closedNotified = true;
            _host.OnFloatingTabClosed(_tabId);
        }

        base.OnClosed(ui);
    }

    public void SyncTheme(bool isDark)
    {
        var theme = isDark ? ForgeTheme.Dark : ForgeTheme.Light;
        if (Theme != theme)
        {
            Theme = theme;
            Invalidate();
        }
    }

    internal void SyncLanguage(string tag)
    {
        Language = tag;
    }

    public void Dispose()
    {
        SubAgentUi = null;
        _notificationCenter.DetachUi(this);
        if (_windowTracked && _trackedWindow is { } window)
        {
            _windowTracked = false;
            _trackedWindow = null;
            ForgeNotificationWindowTracker.Untrack(window);
        }

        ForgeFonts.UnregisterWindow(this);
        if (!_closedNotified)
        {
            _closedNotified = true;
            _host.OnFloatingTabClosed(_tabId);
        }
    }

    private ForgeWorkbenchPrototypeApp.TerminalViewCommands GetTerminalCommands()
    {
        if (_terminalCommands is { } cached)
        {
            return cached;
        }

        var commands = new ForgeWorkbenchPrototypeApp.TerminalViewCommands(
            ConfirmClose: FloatingTerminalConfirmCloseCommand,
            CancelClose: FloatingTerminalCancelCloseCommand,
            ToggleSearchCase: FloatingTerminalToggleSearchCaseCommand,
            StepPrev: FloatingTerminalStepSearchCommand(-1),
            StepNext: FloatingTerminalStepSearchCommand(1),
            CloseSearch: FloatingTerminalCloseSearchCommand,
            SurfaceTyped: FloatingTerminalTypedCommand,
            KeyTab: FloatingTerminalInputCommand("\t"),
            KeyShiftTab: FloatingTerminalInputCommand("\x1b[Z"),
            KeyPaste: FloatingTerminalPasteCommand,
            Restart: FloatingTerminalRestartCommand,
            CopySelection: FloatingTerminalCopySelectionCommand,
            OpenContextMenu: FloatingTerminalOpenContextMenuCommand,
            DismissContextMenu: FloatingTerminalDismissContextMenuCommand,
            ClearScreen: FloatingTerminalClearScreenCommand,
            SearchChanged: FloatingTerminalSearchChangedCommand,
            SurfaceResized: FloatingTerminalSurfaceResizedCommand,
            SurfaceFocusChanged: FloatingTerminalSurfaceFocusChangedCommand,
            KeyEvent: FloatingTerminalKeyEventCommand,
            PointerDragEvent: FloatingTerminalPointerDragEventCommand,
            PointerMoveEvent: FloatingTerminalPointerMoveEventCommand,
            WheelEvent: FloatingTerminalWheelEventCommand,
            KeyState: _floatingTerminalKeyState,
            DragState: _floatingTerminalPointerDrag,
            PointerState: _floatingTerminalPointerState,
            WheelState: _floatingTerminalWheelState);
        _terminalCommands = commands;
        return commands;
    }

    private ForgeWorkbenchPrototypeApp.JobsViewCommands GetJobsViewCommands()
    {
        if (_jobsViewCommands is not { } commands)
        {
            commands = new ForgeWorkbenchPrototypeApp.JobsViewCommands(
                ClearFloatingCompletedJobsCommand,
                CancelFloatingSelectedJobCommand,
                SelectFloatingJobCommand);
            _jobsViewCommands = commands;
        }

        return commands;
    }

    private void RenderHeader(Ui<Command> ui, ForgePalette p, string windowTitle)
    {
        var barHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var maximized = Window.State == WindowState.Maximized;
        using (var outer = ui.Open(ui.TitleBar()
            .Height(barHeight)
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .ItemsCenter()))
        {
            using (ui.Row().Grow().FillHeight().PadX(14f).ItemsCenter())
            {
                ui.Text(windowTitle)
                    .FontSize(ForgeMetrics.FontSizeMd)
                    .UiBold()
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                using (ui.Row().Pad(new Edges(8f, 0f, 0f, 0f)).Gap(2f).ItemsCenter())
                {
                    using (ui.Row().Pad(new Edges(0f, 0f, 2f, 0f)).Gap(2f).ItemsCenter())
                    {
                        RenderHistoryButton(ui, p);
                        ForgeWorkbenchPrototypeApp.ForgeTitleBarIconButton(
                            ui,
                            p,
                            ForgeIcons.Plus,
                            Loc.Instance["keymap.action.window.newTerminal"],
                            OpenFloatingNewTerminalCommand,
                            tooltip: Loc.Instance["keymap.action.window.newTerminal"],
                            id: "terminal-new");
                    }

                    FloatingTitleBoxButton(
                        ui,
                        p,
                        maximized ? ForgeIcons.Restore : ForgeIcons.Maximize,
                        maximized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["window.maximize"],
                        maximized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["window.maximize"],
                        13f,
                        id: "floating-maximize",
                        onClick: FloatingToggleMaximizeCommand,
                        caption: WindowPart.Maximize);
                    FloatingTitleBoxButton(
                        ui,
                        p,
                        ForgeIcons.Close,
                        Loc.Instance["window.closeWindow"],
                        Loc.Instance["providers.acp.close"],
                        12f,
                        id: "floating-close",
                        onClick: FloatingCloseWindowCommand,
                        caption: WindowPart.Close);
                }
            }
        }
    }

    private static void FloatingTitleBoxButton(
        Ui<Command> ui,
        ForgePalette p,
        VectorPath icon,
        string label,
        string tooltip,
        float iconSize,
        ElementId? id = null,
        Command? onClick = null,
        WindowPart? caption = null)
    {
        using (var button = ui.Row(id: id, role: Role.Button, label: label)
            .Width(30f)
            .Height(26f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.IconButtonHover)
            .PressedFill(p.IconButtonPressed)
            .TextColor(p.TextPrimary)
            .HoverTextColor(p.TextPrimary)
            .ItemsCenter()
            .JustifyCenter()
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .Tooltip(tooltip))
        {
            if (caption.HasValue)
            {
                button.WindowCaption(caption.Value);
            }

            if (onClick.HasValue)
            {
                button.OnClick(onClick.Value);
            }

            ui.Icon(icon).Size(iconSize).TextColor(p.TextPrimary).Decorative();
        }
    }

    private void RenderHistoryButton(Ui<Command> ui, ForgePalette p)
    {
        var text = _host.GetFloatingHistoryButtonText();
        var enabled = _host.IsFloatingHistoryEnabled();
        if (!enabled)
        {
            _historyOpen = false;
        }

        using (var button = ui.Row(
                id: "finished-subagents-menu",
                role: Role.Button,
                label: text)
            .Height(24f)
            .MinHeight(24f)
            .PadX(6f)
            .Gap(3f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.Border)
            .Cursor(PointerCursor.Pointer)
            .Focusable(enabled)
            .FocusRing(enabled)
            .ItemsCenter()
            .OnClick(ToggleFloatingHistoryCommand)
            .Tooltip(Loc.Instance["subagent.finishedHint"]))
        {
            if (!enabled)
            {
                button.Disabled(true);
            }

            ui.Text(text)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextSecondary);
            ui.Icon(ForgeIcons.ChevronDown)
                .Size(12f)
                .TextColor(p.TextSecondary)
                .Decorative();
        }

        if (_historyOpen)
        {
            using (ui.ForgeFlyout(
                DismissFloatingHistoryCommand,
                placement: PopupPlacement.BelowEnd,
                minWidth: 260f,
                maxWidth: 320f,
                id: "floating_finished_subagents_flyout"))
            {
                _historyRows.Clear();
                _host.CopyFloatingHistoryRows(_historyRows);
                if (_historyRows.Count == 0)
                {
                    ui.Text(Loc.Instance["workbench.bottom.noSubAgents"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Pad(8f);
                }
                else
                {
                    for (var i = 0; i < _historyRows.Count; i++)
                    {
                        var row = _historyRows[i];
                        ForgeWorkbenchPrototypeApp.RenderBottomHistoryRow(
                            ui,
                            p,
                            row.Id,
                            row.Name,
                            row.DotColor,
                            OpenFloatingHistoryCommand(row.ActionIndex));
                    }
                }
            }
        }
    }

    protected override void Render()
    {
        var ui = CurrentUi;
        var p = ui.Palette();
        var windowTitle = _host.GetFloatingTabTitle(_tabId);
        if (string.IsNullOrEmpty(windowTitle))
        {
            windowTitle = _title;
        }

        Root.Font(ForgeFonts.UiRegular);
        using (Content(windowTitle).Fill(p.WindowBg))
        {
            RenderHeader(ui, p, windowTitle);

            if (_host.GetFloatingTerminalState(_tabId) is { } terminalState)
            {
                if (!_terminalInitialFocusDone)
                {
                    _terminalInitialFocusDone = true;
                    Focus(terminalState.SurfaceId);
                }

                var terminalCommands = GetTerminalCommands();
                ForgeWorkbenchPrototypeApp.RenderTerminalView(ui, p, terminalState, in terminalCommands);
                RenderFloatingNotifications(ui, p);
                return;
            }

            if (_host.IsFloatingJobsTab(_tabId))
            {
                if (_host.GetFloatingJobsView(_tabId) is { } jobsView)
                {
                    if (_floatingRunningJobBadgeCount != jobsView.RunningCount)
                    {
                        _floatingRunningJobBadgeCount = jobsView.RunningCount;
                        _floatingRunningJobBadgeText = jobsView.RunningCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }

                    var jobsCommands = GetJobsViewCommands();
                    ForgeWorkbenchPrototypeApp.RenderBackgroundJobsView(
                        ui,
                        p,
                        jobsView.Jobs,
                        jobsView.SelectedIndex,
                        jobsView.RunningCount,
                        jobsView.HasFinished,
                        _floatingRunningJobBadgeText,
                        in jobsCommands);
                }

                RenderFloatingNotifications(ui, p);
                return;
            }

            var viewportWidth = BoundsOf(ForgeWorkbenchPrototypeApp.SubAgentTranscriptListId).Width;
            var viewportHeight = BoundsOf(ForgeWorkbenchPrototypeApp.SubAgentTranscriptListId).Height;
            if (_host.RenderFloatingSubAgent(
                    ui,
                    p,
                    _tabId,
                    this,
                    _subAgentUsageOpen,
                    _subAgentContextMenuRow,
                    HasTextSelection,
                    viewportWidth,
                    viewportHeight,
                    FloatingSubAgentToggleUsageCommand,
                    FloatingSubAgentDismissUsageCommand))
            {
                RenderFloatingNotifications(ui, p);
                return;
            }

            _lines.Clear();
            _host.CopyFloatingTabLines(_tabId, _lines);
            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Pad(12f)
                .Gap(6f)
                .Fill(p.CardBg)
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true)
                .Selectable(true))
            {
                if (_lines.Count == 0)
                {
                    ui.Text(Loc.Instance["workbench.bottom.emptyTab"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                }
                else
                {
                    for (var i = 0; i < _lines.Count; i++)
                    {
                        ui.Text(_lines[i], id: i)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextPrimary)
                            .Wrap();
                    }
                }
            }

            RenderFloatingNotifications(ui, p);
        }
    }
}
