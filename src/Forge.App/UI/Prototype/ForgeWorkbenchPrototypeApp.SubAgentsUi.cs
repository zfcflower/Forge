using System.Globalization;
using System.Text;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    internal const string SubAgentTranscriptListId = "subagent_transcript_list";
    private ForgeTranscriptCallbacks<Command>? _subAgentTranscriptCallbacks;
    private int _subAgentContextMenuRow = -1;
    private SidebarNode? _pendingSidebarSubAgentNode;

    private void TryOpenPendingSidebarSubAgent(SessionInfo rootSession)
    {
        if (_pendingSidebarSubAgentNode is not { } node ||
            !string.Equals(node.AgentSessionId, rootSession.Id, StringComparison.Ordinal))
        {
            return;
        }

        _pendingSidebarSubAgentNode = null;
        if (EnsureSubAgentForSidebarNode(node) is { } sub)
        {
            EnsureSubAgentHistoryLoaded(sub);
            OpenSubAgentTab(sub, reveal: true);
            RefreshLiveSidebarTree();
        }
    }

    private ForgeLiveSubAgent? GetActiveBottomSubAgent()
    {
        if (_activeBottomTabIndex < 0 || _activeBottomTabIndex >= _bottomTabs.Count)
        {
            return null;
        }

        var tabId = _bottomTabs[_activeBottomTabIndex].Id;
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            if (string.Equals(_liveSubAgentList[i].BottomTabId, tabId, StringComparison.Ordinal))
            {
                return _liveSubAgentList[i];
            }
        }

        return null;
    }

    private ForgeTranscriptCallbacks<Command> EnsureSubAgentTranscriptCallbacks()
    {
        if (_subAgentTranscriptCallbacks is { } cached)
        {
            return cached;
        }

        var callbacks = new ForgeTranscriptCallbacks<Command>(
            OnEdgesChanged: TranscriptEdgesChangedCommand,
            OnJumpToLatest: SubAgentJumpToLatestCommand,
            OnOpenLink: SubAgentOpenMarkdownLinkCommand,
            OnOpenImageLink: SubAgentOpenMarkdownImageLinkCommand,
            OnDismissRowContextMenu: SubAgentDismissRowContextMenuCommand,
            OnCopySelection: CopySelectedTextCommand,
            OnOpenRowContextMenu: SubAgentOpenRowContextMenuCommand,
            OnToggleTurnSteps: SubAgentPackToggleStepsCommand,
            OnToggleStepDetail: SubAgentPackStepDetailCommand,
            OnCopyRow: SubAgentCopyRowCommand,
            OnEditUserRow: SubAgentIgnoreIntCommand,
            OnForkUserRow: SubAgentIgnoreIntCommand,
            OnApproveRow: SubAgentApproveRowCommand,
            OnRejectRow: SubAgentRejectRowCommand,
            OnApproveGrantDirectoryRow: SubAgentApproveGrantDirectoryRowCommand,
            OnToggleApprovalArguments: SubAgentToggleApprovalArgumentsCommand,
            OnToggleCompaction: SubAgentToggleCompactionCommand,
            OnOpenTurnCluster: SubAgentPackOpenClusterCommand,
            OnDrillClusterStep: SubAgentPackDrillClusterStepCommand,
            OnBackToCluster: SubAgentBackToClusterCommand,
            OnCloseTurnDrawer: SubAgentCloseTurnDrawerCommand,
            OnRevertUserRow: SubAgentIgnoreIntCommand,
            OnRetryTurn: SubAgentIgnoreIntCommand,
            OnResumeTurn: SubAgentIgnoreIntCommand,
            OnCancelBackgroundJob: SubAgentCancelBackgroundJobCommand,
            OnOpenNoticeTarget: SubAgentOpenNoticeTargetCommand,
            OnToggleNarration: SubAgentToggleNarrationCommand,
            OnLoadImage: LoadTranscriptMarkdownImage,
            OnOpenPath: OpenTranscriptPathCommand,
            OnOpenAttachment: SubAgentOpenAttachmentCommand,
            OnToggleDiagramSource: SubAgentToggleDiagramSourceCommand,
            OnSelectAllRow: SubAgentSelectAllRowCommand,
            OnDrawerGripDrag: SubAgentDrawerGripDragCommand,
            OnFixMermaid: SubAgentFixMermaidBlockCommand,
            OnOpenMermaidViewer: SubAgentOpenMermaidViewerBlockCommand,
            OnRequestAttachmentImage: RequestReloadAttachmentImage);
        _subAgentTranscriptCallbacks = callbacks;
        return callbacks;
    }

    private ForgeTranscriptCallbacks<Command> GetSubAgentTranscriptCallbacks(ForgeLiveSubAgent sub)
    {
        var baseCallbacks = EnsureSubAgentTranscriptCallbacks();
        if (sub.WrappedCommandCallbacks is { } cached)
        {
            return cached;
        }

        var wrap = GetSubAgentCommandWrapper(sub);
        var wrapped = WrapTranscriptCallbacks(baseCallbacks, wrap);
        sub.WrappedCommandCallbacks = wrapped;
        return wrapped;
    }

    private Func<Command, Command> GetSubAgentCommandWrapper(ForgeLiveSubAgent sub) =>
        sub.CommandWrapper ??= command => WrapSubAgentCommand(command, sub);

    private sealed class SubAgentCommandBinding(Command inner, ForgeLiveSubAgent sub, ForgeFloatingBottomTabWindowApp? window)
    {
        public Command Inner { get; } = inner;
        public ForgeLiveSubAgent Sub { get; } = sub;
        public ForgeFloatingBottomTabWindowApp? Window { get; } = window;
    }

    private Command WrapSubAgentCommand(Command inner, ForgeLiveSubAgent sub, ForgeFloatingBottomTabWindowApp? window = null)
    {
        if (!inner.IsSet)
        {
            return inner;
        }

        return Command.Of<ForgeWorkbenchPrototypeApp, SubAgentCommandBinding>(
            this,
            static (app, ui, binding) => app.InvokeSubAgentCommand(ui, binding),
            new SubAgentCommandBinding(inner, sub, window));
    }

    private void InvokeSubAgentCommand(UiContext ui, SubAgentCommandBinding binding)
    {
        var previousTarget = _commandSubAgentTarget;
        var previousWindow = _activeFloatingBottomTabUiApp;
        _commandSubAgentTarget = binding.Sub;
        if (binding.Window is not null)
        {
            _activeFloatingBottomTabUiApp = binding.Window;
        }

        try
        {
            binding.Inner.Invoke(ui, this);
        }
        finally
        {
            _commandSubAgentTarget = previousTarget;
            _activeFloatingBottomTabUiApp = previousWindow;
            binding.Window?.Invalidate();
            Invalidate();
        }
    }

    internal readonly record struct SubAgentDockCommands(
        Command BackToParent,
        Command Stop,
        Command ToggleUsage,
        Command DismissUsage,
        Command LoadOlder);

    private void RenderActiveSubAgentDock(Ui<Command> ui, ForgePalette p, ForgeLiveSubAgent sub, Func<Command, Command>? wrap = null)
    {
        var callbacks = GetSubAgentTranscriptCallbacks(sub);
        SubAgentDockCommands commands;
        if (wrap is null)
        {
            sub.WrapCache = null;
            commands = new SubAgentDockCommands(
                BackToParent: FocusMainSessionFromSubAgentCommand,
                Stop: StopSubAgentTabCommand,
                ToggleUsage: ToggleSubAgentUsageSummaryCommand,
                DismissUsage: DismissSubAgentUsageSummaryCommand,
                LoadOlder: SubAgentLoadOlderCommand);
        }
        else
        {
            var cache = sub.WrapCache;
            if (cache is null || !cache.Wrap.Equals(wrap))
            {
                cache = new ForgeSubAgentWrapCache
                {
                    Wrap = wrap,
                    Callbacks = WrapTranscriptCallbacks(callbacks, wrap),
                    BackToParent = wrap(FocusMainSessionFromSubAgentCommand),
                    Stop = wrap(StopSubAgentTabCommand),
                    ToggleUsage = wrap(ToggleSubAgentUsageSummaryCommand),
                    DismissUsage = wrap(DismissSubAgentUsageSummaryCommand),
                    LoadOlder = wrap(SubAgentLoadOlderCommand),
                };
                sub.WrapCache = cache;
            }

            callbacks = cache.Callbacks;
            commands = new SubAgentDockCommands(
                cache.BackToParent,
                cache.Stop,
                cache.ToggleUsage,
                cache.DismissUsage,
                cache.LoadOlder);
        }

        if (_subAgentUsagePopup is not null && !ReferenceEquals(_subAgentUsagePopup, sub))
        {
            _subAgentUsagePopup = null;
        }

        RenderSubAgentDockView(
            ui,
            p,
            sub,
            in commands,
            in callbacks,
            TranscriptWorkspaceRoot,
            usagePopupOpen: ReferenceEquals(_subAgentUsagePopup, sub),
            contextMenuRowIndex: GetSubAgentContextMenuRow(),
            hasTextSelection: HasTextSelection,
            viewportWidth: BoundsOf(SubAgentTranscriptListId).Width,
            viewportHeight: BoundsOf(SubAgentTranscriptListId).Height,
            drawerGripDrag: _transcriptDrawerDrag);
    }

    /// <summary>
    /// The shared 3-row sub-agent body used by both the docked bottom panel and the floating tab
    /// window: breadcrumb/status header, virtualized transcript and the 28 px instrument foot band.
    /// </summary>
    internal static void RenderSubAgentDockView(
        Ui<Command> ui,
        ForgePalette p,
        ForgeLiveSubAgent sub,
        in SubAgentDockCommands commands,
        in ForgeTranscriptCallbacks<Command> callbacks,
        string? workspaceRoot,
        bool usagePopupOpen,
        int contextMenuRowIndex,
        bool hasTextSelection,
        float viewportWidth,
        float viewportHeight = 0f,
        PointerDrag? drawerGripDrag = null)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg).Gap(0f))
        {
            using (ui.Row()
                .FillWidth()
                .Height(28f)
                .Pad(new Edges(12f, 2f, 12f, 2f))
                .Fill(p.CardBg)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                using (ui.Row().Grow().MinWidth(0f).Gap(2f).ItemsCenter())
                {
                    if (!string.IsNullOrEmpty(sub.ParentSessionTitle))
                    {
                        var parentTitle = sub.ParentSessionTitle;
                        var backText = sub.BackToParentLabel;
                        using (ui.Row(id: "subagent_breadcrumb_parent", role: Role.Button, label: backText)
                            .MinWidth(24f)
                            .MinHeight(24f)
                            .KeepSize()
                            .Pad(new Edges(4f, 2f, 4f, 2f))
                            .Radius(ForgeMetrics.RadiusSm)
                            .HoverFill(p.SurfaceHover)
                            .HoverTextColor(p.TextPrimary)
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .OnClick(commands.BackToParent)
                            .Tooltip(backText))
                        {
                            ui.Text(parentTitle)
                                .FontSize(ForgeMetrics.FontSizeBase)
                                .TextColor(p.TextMuted);
                        }

                        ui.Text("›")
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.TextMuted)
                            .Pad(new Edges(2f, 0f, 2f, 0f))
                            .KeepSize();
                    }

                    ui.Text(sub.DisplayName)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Ellipsis()
                        .MaxWidth(420f);
                }

                using (ui.Row().Gap(6f).ItemsCenter().KeepSize())
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(sub.IsInFlight ? p.BrandAction : p.TextMuted);
                    ui.Text(sub.StatusText)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary);

                    if (!string.IsNullOrEmpty(sub.StatusNote))
                    {
                        ui.Text(sub.StatusNote)
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .Ellipsis()
                            .Tooltip(sub.StatusNote);
                    }

                    if (sub.HasQuota && !string.IsNullOrEmpty(sub.QuotaLabel))
                    {
                        var quotaColor = sub.IsQuotaRejected
                            ? p.StatusError
                            : sub.IsQuotaWarning
                                ? p.StatusWarning
                                : p.TextMuted;
                        ui.Text(sub.QuotaLabel)
                            .FontSize(10f)
                            .TextColor(quotaColor)
                            .Tooltip(sub.QuotaTooltip);
                    }

                    if (sub.CanStop)
                    {
                        using (ui.Row(role: Role.Button, label: Loc.Instance["subagent.stopName"])
                            .Height(28f)
                            .MinHeight(28f)
                            .Pad(new Edges(8f, 2f, 8f, 2f))
                            .Gap(5f)
                            .Radius(ForgeMetrics.RadiusButton)
                            .Fill(ColorF.Transparent)
                            .HoverFill(p.SurfaceHover)
                            .PressedFill(p.IconButtonHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(commands.Stop)
                            .Tooltip(Loc.Instance["subagent.stopTooltip"]))
                        {
                            ui.Icon(ForgeIcons.Stop).Size(14f).TextColor(p.TextSecondary).Decorative();
                            ui.Text(Loc.Instance["lifecycle.handover.stop"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        }
                    }
                }
            }

            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
            {
                ui.RenderForgeTranscript(
                    SubAgentTranscriptListId,
                    sub.Rows,
                    sub.Items,
                    in callbacks,
                    workspaceRoot,
                    contextMenuRowIndex: contextMenuRowIndex,
                    hasTextSelection: hasTextSelection,
                    viewportWidth: viewportWidth,
                    hasOlderMessages: sub.HasOlderMessages,
                    isLoadingOlder: sub.LoadingOlderMessages,
                    olderLoadFailed: sub.OlderLoadFailed,
                    onLoadOlder: commands.LoadOlder,
                    viewportHeight: viewportHeight,
                    drawerGripDrag: drawerGripDrag,
                    isLoading: sub.HistoryLoading);
            }

            using (ui.Row()
                .FillWidth()
                .Height(28f)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .Gap(10f)
                .Fill(p.PanelBand)
                .BorderTop(1f, p.Border)
                .ItemsCenter())
            {
                if (sub.HasRoundHeader && !string.IsNullOrEmpty(sub.RoundHeader))
                {
                    ui.Text(sub.RoundHeader)
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                }
                else
                {
                    ui.Spacer();
                }

                using (ui.Row().Gap(8f).ItemsCenter())
                {
                    if (!string.IsNullOrEmpty(sub.CacheTtlLabel))
                    {
                        ui.Text(sub.CacheTtlLabel)
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .Tooltip(sub.CacheTtlTooltip);
                    }

                    using (var usageChip = ui.Row(
                        id: "subagent_usage_chip",
                        role: Role.Button,
                        label: Loc.Instance["usage.summary.title"])
                        .Height(24f)
                        .MinHeight(24f)
                        .PadX(7f)
                        .Gap(5f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(ColorF.Transparent)
                        .HoverFill(p.IconButtonHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .ItemsCenter()
                        .OnClick(commands.ToggleUsage)
                        .Tooltip(string.IsNullOrEmpty(sub.UsageTooltip)
                            ? "点击查看整个会话的用量、费用与回合统计"
                            : sub.UsageTooltip))
                    {
                        ui.Icon(ForgeIcons.Layers).Size(13f).TextColor(p.TextMuted).Decorative();
                        ui.Text(sub.UsageChipLabel)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextMuted);
                        ui.Icon(ForgeIcons.ChevronDown).Size(11f).TextColor(p.TextMuted).Decorative();

                        if (usagePopupOpen)
                        {
                            RenderSubAgentUsageFlyout(ui, p, sub, commands.DismissUsage);
                        }
                    }

                    var clamped = Math.Clamp(sub.ContextRatio, 0f, 1f);
                    var filledBlocks = Math.Clamp((int)MathF.Round(clamped * 5f, MidpointRounding.AwayFromZero), 0, 5);
                    var levelColor = sub.ContextLevel switch
                    {
                        ForgeContextLevel.Over => p.StatusError,
                        ForgeContextLevel.Warning => p.StatusWarning,
                        _ => p.BrandAction,
                    };
                    var outlineColor = sub.ContextLevel == ForgeContextLevel.Normal ? p.BrandInteractive : levelColor;
                    var labelColor = sub.ContextLevel switch
                    {
                        ForgeContextLevel.Over => p.StatusError,
                        ForgeContextLevel.Warning => p.StatusWarning,
                        _ => p.TextMuted,
                    };
                    using (ui.Row(
                        id: "subagent_context_gauge",
                        role: Role.Button,
                        label: Loc.Instance["compaction.command.description"])
                        .Height(24f)
                        .MinHeight(24f)
                        .Pad(new Edges(4f, 0f, 4f, 0f))
                        .Gap(8f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(ColorF.Transparent)
                        .HoverFill(p.IconButtonHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .ItemsCenter()
                        .Tooltip(sub.ContextGaugeTooltip))
                    {
                        ui.Image(ForgeComposer.GetContextGaugeImage(filledBlocks, levelColor, outlineColor))
                            .Size(ForgeComposer.GaugeLogicalWidth, ForgeComposer.GaugeLogicalHeight)
                            .Decorative();
                        ui.Text(sub.ContextLabel)
                            .FontSize(10f)
                            .TextColor(labelColor);
                    }
                }
            }
        }
    }

    private const int SubAgentHistoryPageLimit = 8;

    private ForgeLiveSubAgent? EnsureSubAgentForSidebarNode(SidebarNode node)
    {
        if (string.IsNullOrEmpty(node.AgentSessionId))
        {
            return null;
        }

        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var existing = _liveSubAgentList[i];
            if (string.Equals(existing.ParentSessionId, node.AgentSessionId, StringComparison.Ordinal) &&
                (string.Equals(existing.AgentId, node.AgentId, StringComparison.Ordinal) ||
                 string.Equals(existing.ChildSessionId, node.ChildSessionId, StringComparison.Ordinal)))
            {
                return existing;
            }
        }

        var child = node.LiveSession;
        if (child is null)
        {
            return null;
        }

        var agentId = !string.IsNullOrEmpty(node.AgentId) ? node.AgentId : child.Id;
        var task = child.Task ?? string.Empty;
        var sub = new ForgeLiveSubAgent
        {
            ParentSessionId = node.AgentSessionId,
            ParentSessionTitle = _activeLiveSession?.Id == node.AgentSessionId ? _activeLiveSession.Title : string.Empty,
            AgentId = agentId,
            ParentAgentId = string.IsNullOrEmpty(node.AgentParentId) ? "root" : node.AgentParentId,
            ChildSessionId = child.Id,
            Kind = child.AgentKind ?? string.Empty,
            Task = task,
            LastTask = task,
            Model = child.Model?.Model ?? string.Empty,
            ProviderId = child.Model?.ProviderId,
            Thinking = child.Model?.Thinking,
            BottomTabId = "btab_sub_" + agentId,
            StartedAt = child.LastActiveAt,
            FinishedAt = child.LastActiveAt,
            Status = SubAgentStatus.Completed,
            OutcomeUnknown = true,
            StatusNote = string.Empty,
            IsReadOnly = true,
            FromStoredRow = true,
            HistoryLoaded = false,
        };
        _liveSubAgentList.Add(sub);
        return sub;
    }

    private void BeginLoadStoredSubAgents(SessionInfo? rootSession)
    {
        if (_backend is null || rootSession is null || !string.IsNullOrEmpty(rootSession.ParentSessionId))
        {
            return;
        }

        var root = rootSession;
        var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var states = await _backend.LoadSubAgentStatesAsync(root.Id).ConfigureAwait(false);
                var stateBySession = new Dictionary<string, RestorableSubAgent>(StringComparer.Ordinal);
                for (var i = 0; i < states.Count; i++)
                {
                    var state = states[i];
                    stateBySession[state.State.SessionId] = state;
                }

                // Old RestoreSubAgentsAsync walked the whole child tree, not only direct children: a grandchild nests under
                // its parent row's agent id and keeps the root session as its owning tab group.
                var stored = new List<ForgeLiveSubAgent>();
                var visited = new HashSet<string>(StringComparer.Ordinal) { root.Id };
                var seenAgentIds = new HashSet<string>(StringComparer.Ordinal);
                var parents = new Queue<(string SessionId, string AgentId)>();
                parents.Enqueue((root.Id, "root"));
                while (parents.Count > 0)
                {
                    var (parentSessionId, parentAgentId) = parents.Dequeue();
                    var children = await _backend.LoadChildSessionsAsync(parentSessionId).ConfigureAwait(false);
                    for (var i = 0; i < children.Count; i++)
                    {
                        var child = children[i];
                        if (child.Status == SessionStatus.Deleted || !visited.Add(child.Id))
                        {
                            continue;
                        }

                        stateBySession.TryGetValue(child.Id, out var restorable);
                        var state = restorable?.State;
                        // Facts only: the scheduler's live run, then the child's own stored turn records - never the message
                        // tail, whose last message of a turn still running is a tool call and no ending at all.
                        var restore = await _backend.DeriveSubAgentStateAsync(root.Id, child.Id).ConfigureAwait(false);
                        var restored = restore.State;
                        // A finished child still inside the scheduler's reuse window comes back on the live roster;
                        // everything else keeps only what the store alone can say (a replayed history row).
                        var reusable = state is { Reusable: true, FinishedAt: { } reuseFinishedAt }
                            && DateTimeOffset.UtcNow - reuseFinishedAt < AgentOptions.DefaultSubAgentReuseWindow;
                        var stateForRow = reusable ? state : null;
                        // A run still in flight is keyed by the scheduler's agent id - never the child session id, and never a
                        // stored row that may be missing: the id its finish and delta events name has to come from the scheduler.
                        var agentId = stateForRow?.AgentId ?? restore.LiveAgentId ?? child.Id;
                        if (!seenAgentIds.Add(string.Concat(parentAgentId, "\u0000", state?.AgentId ?? agentId)))
                        {
                            parents.Enqueue((child.Id, agentId));
                            continue;
                        }

                        var kind = child.AgentKind ?? stateForRow?.Kind ?? string.Empty;
                        var task = child.Task ?? stateForRow?.Task ?? string.Empty;
                        var model = child.Model?.Model ?? stateForRow?.Model.Model ?? string.Empty;
                        var providerId = child.Model?.ProviderId ?? stateForRow?.Model.ProviderId;
                        var endedAt = stateForRow?.FinishedAt ?? child.LastActiveAt;
                        stored.Add(new ForgeLiveSubAgent
                        {
                            ParentSessionId = root.Id,
                            ParentSessionTitle = root.Title,
                            AgentId = agentId,
                            ParentAgentId = parentAgentId,
                            ChildSessionId = child.Id,
                            Kind = kind,
                            Task = task,
                            LastTask = task,
                            Model = model,
                            ProviderId = providerId,
                            Thinking = child.Model?.Thinking ?? stateForRow?.Model.Thinking,
                            BottomTabId = "btab_sub_" + agentId,
                            StartedAt = endedAt,
                            FinishedAt = restored == SubAgentRestoreState.Running ? null : endedAt,
                            Status = restored switch
                            {
                                SubAgentRestoreState.Running => SubAgentStatus.Running,
                                SubAgentRestoreState.Stopped or SubAgentRestoreState.Interrupted => SubAgentStatus.Stopped,
                                SubAgentRestoreState.Failed => SubAgentStatus.Failed,
                                _ => SubAgentStatus.Completed,
                            },
                            OutcomeUnknown = restored == SubAgentRestoreState.Unknown,
                            Interrupted = restored == SubAgentRestoreState.Interrupted,
                            StatusNote = string.Empty,
                            IsReadOnly = !reusable && restored != SubAgentRestoreState.Running,
                            FromStoredRow = true,
                            HistoryLoaded = false,
                        });
                        parents.Enqueue((child.Id, agentId));
                    }
                }

                if (stored.Count == 0)
                {
                    return;
                }

                EnqueueUiUpdate(() =>
                {
                    if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) ||
                        !string.Equals(_activeLiveSession?.Id, root.Id, StringComparison.Ordinal))
                    {
                        return;
                    }

                    for (var i = 0; i < stored.Count; i++)
                    {
                        AddRestoredSubAgent(stored[i]);
                    }

                    RefreshLiveSidebarTree();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "加载子代理历史列表失败：" + ex.Message);
            }
        });
    }

    /// <summary>
    /// Adds one sub-agent row rebuilt from storage, unless a row for the same child is there already. A row whose run is
    /// still in flight is registered by its agent id, and a finish that reached the window before the row existed is applied
    /// at once - otherwise the row would stay "running" for good and keep the session busy.
    /// </summary>
    internal void AddRestoredSubAgent(ForgeLiveSubAgent s)
    {
        for (var j = 0; j < _liveSubAgentList.Count; j++)
        {
            var existing = _liveSubAgentList[j];
            if (string.Equals(existing.ChildSessionId, s.ChildSessionId, StringComparison.Ordinal)
                || (string.Equals(existing.ParentSessionId, s.ParentSessionId, StringComparison.Ordinal)
                    && string.Equals(existing.ParentAgentId, s.ParentAgentId, StringComparison.Ordinal)
                    && string.Equals(existing.AgentId, s.AgentId, StringComparison.Ordinal)))
            {
                return;
            }
        }

        SeedSubAgentCacheTtl(s);
        RefreshSubAgentReadout(s);
        _liveSubAgentList.Add(s);
        if (s.Status is SubAgentStatus.Queued or SubAgentStatus.Running)
        {
            // A run still in flight owns this row: its deltas and its finish event arrive by agent id.
            _liveSubAgentsById[s.AgentId] = s;
            DrainEarlyChildDeltas(s);
            if (_orphanChildFinishes.Remove(s.AgentId, out var finished))
            {
                HandleLiveSubAgentFinished(finished);
            }
        }

        if (!s.IsReadOnly)
        {
            // Docked finished roster child: old SyncSubAgentRegion docks every roster child without activating it.
            OpenSubAgentTab(s, reveal: false);
        }
    }

    private void EnsureSubAgentHistoryLoaded(ForgeLiveSubAgent sub)
    {
        if (sub.HistoryLoaded || sub.HistoryLoading || _backend is null || string.IsNullOrEmpty(sub.ChildSessionId))
        {
            return;
        }

        // A live child has streamed its whole transcript already; only a stored row (including one resumed live after a
        // restart) has history to bring back from the store.
        if (!sub.FromStoredRow && sub.Items.Count > 0)
        {
            return;
        }

        sub.HistoryLoading = true;
        sub.OlderLoadFailed = false;
        var generation = ++sub.HistoryGeneration;
        var childSession = sub.ChildSessionId;
        var modelBadge = sub.Model;
        var parentSessionId = sub.ParentSessionId;
        var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var pageLoad = await _backend.LoadSessionPageAsync(childSession, long.MaxValue, 100, null, null).ConfigureAwait(false);
                var historyBoundary = SnapshotExclusiveSeq(pageLoad);
                var mapped = ForgeTranscriptMapper.MapMessages(
                    pageLoad.Page.Messages,
                    pageLoad.Compactions,
                    pageLoad.LatestCompletedCompactionSeq,
                    pageLoad.Metrics,
                    subAgent: true,
                    modelBadge: modelBadge,
                    turnsBefore: pageLoad.Page.TurnsBefore,
                    resolveCost: ResolveTurnCostText);
                var fullUsage = TokenUsage.Empty;
                try
                {
                    fullUsage = await _backend.LoadSessionTokenUsageAsync(childSession, historyBoundary, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("session.usage", $"token usage for sub-agent session '{childSession}' could not be read: {exception.Message}", exception);
                }

                EnqueueUiUpdate(() =>
                {
                    if (generation != sub.HistoryGeneration)
                    {
                        return;
                    }

                    if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) ||
                        !TryApplyInSubAgentSession(parentSessionId, () => ApplySubAgentHistoryLoaded(sub, pageLoad, mapped, fullUsage, historyBoundary)))
                    {
                        sub.HistoryLoading = false;
                    }
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    if (generation != sub.HistoryGeneration)
                    {
                        return;
                    }

                    var applied = loadGen == Interlocked.Read(ref _sessionLoadGeneration) &&
                                  TryApplyInSubAgentSession(parentSessionId, () =>
                                  {
                                      sub.HistoryLoading = false;
                                      sub.HistoryLoaded = false;
                                      sub.OlderLoadFailed = true;
                                      _statusMessage = "重放子代理会话失败：" + ex.Message;
                                  });
                    if (!applied)
                    {
                        sub.HistoryLoading = false;
                    }
                });
            }
        });
    }

    private bool TryApplyInSubAgentSession(string parentSessionId, Action apply)
    {
        if (string.Equals(_activeLiveSession?.Id, parentSessionId, StringComparison.Ordinal))
        {
            apply();
            return true;
        }

        if (IsFloatingConversationTab(parentSessionId) && EnterFloatingTranscriptSession(parentSessionId))
        {
            try
            {
                apply();
            }
            finally
            {
                ExitFloatingTranscriptSession();
                InvalidateFloatingConversationWindow(parentSessionId);
            }

            return true;
        }

        return false;
    }

    private void ApplySubAgentHistoryLoaded(ForgeLiveSubAgent sub, ForgeSessionPageLoad pageLoad, List<ForgeTranscriptItem> mapped, TokenUsage fullUsage, long historyBoundary)
    {
        sub.HistoryLoading = false;
        var hasLiveRows = sub.Items.Count > 0;
        var cutoffSeq = 0L;
        if (mapped.Count > 0)
        {
            if (hasLiveRows)
            {
                cutoffSeq = TrimPersistedLiveTurn(sub, mapped);

                // A stored child resumed while its history was loading: the replayed rows belong before
                // the new live task and answer, and indices owned by the live turn shift with them.
                if (mapped.Count > 0)
                {
                    sub.Items.InsertRange(0, mapped);
                    sub.Rows.Insert(0, mapped.Count);
                    ShiftSubAgentRowIndicesForInsert(sub, 0, mapped.Count);
                }
            }
            else
            {
                sub.Items.AddRange(mapped);
                sub.Rows.Reset(sub.Items.Count);
            }
        }
        else if (!hasLiveRows)
        {
            sub.Rows.Reset(sub.Items.Count);
        }

        NormalizeSubAgentCompactionBoundary(sub, promoteNewestCompleted: false);

        var retainedMetrics = pageLoad.Metrics;
        var metricsBoundary = cutoffSeq > 0 ? cutoffSeq : hasLiveRows ? historyBoundary : long.MaxValue;
        if (metricsBoundary != long.MaxValue)
        {
            retainedMetrics = FilterMetricsBefore(pageLoad.Metrics, metricsBoundary);
        }

        if (cutoffSeq > 0 && _backend is { } backend)
        {
            var childSession = sub.ChildSessionId;
            var generation = sub.HistoryGeneration;
            _ = Task.Run(async () =>
            {
                var historicalUsage = TokenUsage.Empty;
                try
                {
                    historicalUsage = await backend.LoadSessionTokenUsageAsync(childSession, cutoffSeq, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("session.usage", $"token usage for sub-agent session '{childSession}' could not be read: {exception.Message}", exception);
                }

                EnqueueUiUpdate(() =>
                {
                    if (generation != sub.HistoryGeneration)
                    {
                        return;
                    }

                    sub.Usage = AddUsage(sub.Usage, historicalUsage);
                    RefreshSubAgentReadout(sub);
                });
            });
        }
        else if (hasLiveRows)
        {
            // The live path already accumulated this run's usage; add only the retained history on top of it
            // so live deltas and baselines stay untouched.
            sub.Usage = AddUsage(sub.Usage, fullUsage);
        }
        else
        {
            sub.Usage = fullUsage;
        }

        var lastContextTokens = LastTurnContextTokens(
            pageLoad.Page.Messages,
            pageLoad.Compactions,
            cutoffSeq > 0 ? cutoffSeq : long.MaxValue);
        if (sub.ContextTokens == 0 && lastContextTokens > 0)
        {
            sub.ContextTokens = lastContextTokens;
        }

        if (!pageLoad.MetricsKnown)
        {
            sub.SpillCount = null;
            sub.SpillBytes = null;
        }
        else
        {
            var (historicalSpills, historicalSpillBytes) = SummarizeMetricSpills(retainedMetrics);
            if (hasLiveRows)
            {
                sub.SpillCount = AddOptional(historicalSpills, sub.SpillCount);
                sub.SpillBytes = AddOptional(historicalSpillBytes, sub.SpillBytes);
            }
            else
            {
                sub.SpillCount = historicalSpills;
                sub.SpillBytes = historicalSpillBytes;
            }
        }

        sub.OldestSeq = pageLoad.Page.Messages.Count > 0 ? pageLoad.Page.Messages[0].Seq : 0;
        sub.TurnsBefore = pageLoad.Page.TurnsBefore;
        sub.PagesLoaded = 1;
        sub.HasOlderMessages = pageLoad.Page.HasMore && sub.PagesLoaded < SubAgentHistoryPageLimit;
        sub.Metrics = retainedMetrics;
        sub.HistoryLoaded = true;
        SeedSubAgentCacheTtl(sub);
        RefreshSubAgentReadout(sub);
        if (sub.Items.Count > 0)
        {
            ScrollToRow(SubAgentTranscriptListId, sub.Items.Count - 1);
        }
    }

    private static int LastTurnContextTokens(
        IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<CompactionRecord> compactions,
        long beforeSeq)
    {
        StoredMessage? anchor = null;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var stored = messages[i];
            if (stored.Seq >= beforeSeq)
            {
                continue;
            }

            if (stored.Message.Role == MessageRole.Assistant && stored.Usage is { InputTokens: > 0 })
            {
                anchor = stored;
                break;
            }
        }

        if (anchor?.Usage is not { } usage)
        {
            return 0;
        }

        for (var i = 0; i < compactions.Count; i++)
        {
            var compaction = compactions[i];
            if (compaction.Seq < beforeSeq
                && compaction.Status == CompactionStatus.Completed
                && compaction.Seq > anchor.Seq)
            {
                return 0;
            }
        }

        return (int)Math.Min(int.MaxValue, (long)usage.InputTokens + usage.OutputTokens);
    }

    private static long SnapshotExclusiveSeq(ForgeSessionPageLoad pageLoad)
    {
        long max = 0;
        for (var i = 0; i < pageLoad.Page.Messages.Count; i++)
        {
            var seq = pageLoad.Page.Messages[i].Seq;
            if (seq > max)
            {
                max = seq;
            }
        }

        for (var i = 0; i < pageLoad.Compactions.Count; i++)
        {
            var seq = pageLoad.Compactions[i].Seq;
            if (seq > max)
            {
                max = seq;
            }
        }

        return max >= long.MaxValue ? long.MaxValue : max + 1;
    }

    private static (int? Count, long? Bytes) SummarizeMetricSpills(IReadOnlyList<TurnMetric>? metrics)
    {
        if (metrics is not { Count: > 0 })
        {
            return (0, 0);
        }

        var countKnown = true;
        var bytesKnown = true;
        long count = 0;
        long bytes = 0;
        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (metric.SpillCount is { } spillCount)
            {
                count += spillCount;
            }
            else
            {
                countKnown = false;
            }

            if (metric.SpillBytes is { } spillBytes)
            {
                bytes += spillBytes;
            }
            else
            {
                bytesKnown = false;
            }
        }

        return (countKnown ? (int)Math.Min(int.MaxValue, count) : null, bytesKnown ? bytes : null);
    }

    private static IReadOnlyList<TurnMetric> FilterMetricsBefore(IReadOnlyList<TurnMetric>? metrics, long cutoffSeq)
    {
        if (metrics is not { Count: > 0 })
        {
            return [];
        }

        List<TurnMetric>? retained = null;
        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (metric.LastSeq is { } lastSeq && lastSeq >= cutoffSeq)
            {
                if (retained is null)
                {
                    retained = new List<TurnMetric>(metrics.Count);
                    for (var j = 0; j < i; j++)
                    {
                        retained.Add(metrics[j]);
                    }
                }

                continue;
            }

            retained?.Add(metric);
        }

        return retained ?? metrics;
    }

    private static long TrimPersistedLiveTurn(ForgeLiveSubAgent sub, List<ForgeTranscriptItem> mapped)
    {
        // The persisted page can include the turn the live tab is already painting. Drop that trailing turn so the
        // replayed history does not duplicate the current task or answer.
        ForgeTranscriptItem? liveTask = null;
        for (var i = 0; i < sub.Items.Count; i++)
        {
            var item = sub.Items[i];
            if (item.Kind is ForgeTranscriptRowKind.UserMessage or ForgeTranscriptRowKind.SyntheticNotice)
            {
                liveTask = item;
                break;
            }
        }

        if (liveTask is null || string.IsNullOrEmpty(liveTask.Text))
        {
            return 0;
        }

        for (var i = mapped.Count - 1; i >= 0; i--)
        {
            var item = mapped[i];
            if (item.Kind != liveTask.Kind || !string.Equals(item.Text, liveTask.Text, StringComparison.Ordinal))
            {
                continue;
            }

            if (liveTask.At != default && item.At != default &&
                Math.Abs((item.At - liveTask.At).TotalSeconds) > 5)
            {
                continue;
            }

            var cutoff = CutoffSeqFrom(mapped, i);
            mapped.RemoveRange(i, mapped.Count - i);
            return cutoff;
        }

        if (liveTask.At != default)
        {
            var liveStart = -1;
            for (var i = 0; i < mapped.Count; i++)
            {
                var at = mapped[i].At;
                if (at != default && at >= liveTask.At)
                {
                    liveStart = i;
                    break;
                }
            }

            if (liveStart >= 0)
            {
                var cutoff = CutoffSeqFrom(mapped, liveStart);
                mapped.RemoveRange(liveStart, mapped.Count - liveStart);
                return cutoff;
            }
        }

        return 0;
    }

    private static long CutoffSeqFrom(List<ForgeTranscriptItem> mapped, int startIndex)
    {
        var cutoff = 0L;
        for (var j = startIndex; j < mapped.Count; j++)
        {
            var seq = mapped[j].Seq;
            if (seq > 0 && (cutoff == 0 || seq < cutoff))
            {
                cutoff = seq;
            }
        }

        return cutoff;
    }

    private void ShiftSubAgentRowIndicesForInsert(ForgeLiveSubAgent sub, int at, int count)
    {
        if (count <= 0)
        {
            return;
        }

        ShiftSubAgentRowIndicesCore(sub, index => index >= at ? index + count : index);
    }

    private void ShiftSubAgentRowIndicesForRemove(ForgeLiveSubAgent sub, int start, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var end = start + count;
        ShiftSubAgentRowIndicesCore(sub, index =>
            index >= end ? index - count : index >= start ? -1 : index);
    }

    private void NormalizeSubAgentCompactionBoundary(ForgeLiveSubAgent sub, bool promoteNewestCompleted = true)
    {
        if (sub.Items.Count == 0)
        {
            return;
        }

        var plan = ForgeTranscriptMapper.PlanCompactionBoundary(sub.Items, promoteNewestCompleted);
        ForgeTranscriptItem? splitSource = null;
        ForgeTranscriptItem? splitBefore = null;
        ForgeTranscriptItem? splitAfter = null;
        var splitStep = -1;
        ForgeTranscriptMapper.ApplyCompactionBoundaryPlan(
            plan,
            index => sub.Items.RemoveAt(index),
            index =>
            {
                sub.Rows.Remove(index, 1);
                ShiftSubAgentRowIndicesForRemove(sub, index, 1);
            },
            (index, row) => sub.Items.Insert(index, row),
            index =>
            {
                sub.Rows.Insert(index, 1);
                ShiftSubAgentRowIndicesForInsert(sub, index, 1);
            },
            (index, stepIndex) =>
            {
                var source = sub.Items[index];
                if (source.Kind != ForgeTranscriptRowKind.TurnProcess || source.Steps is not { } steps ||
                    stepIndex <= 0 || stepIndex >= steps.Count)
                {
                    return;
                }

                var (before, after) = ForgeTranscriptMapper.SplitStageRow(source, stepIndex);
                splitSource = source;
                splitBefore = before;
                splitAfter = after;
                splitStep = stepIndex;
                sub.Items[index] = before;
                sub.Items.Insert(index + 1, after);
            },
            index =>
            {
                sub.Rows.Insert(index, 1);
                ShiftSubAgentRowIndicesForInsert(sub, index, 1);
            });

        if (splitSource is not null)
        {
            if (sub.Turn is { } turn)
            {
                UpdateLiveTurnAfterStageSplit(turn, splitSource, splitBefore!, splitAfter!, splitStep);
            }

            if (sub.LastTurn is { } last && !ReferenceEquals(last, sub.Turn))
            {
                UpdateLiveTurnAfterStageSplit(last, splitSource, splitBefore!, splitAfter!, splitStep);
            }
        }
    }

    private void ShiftSubAgentRowIndicesCore(ForgeLiveSubAgent sub, Func<int, int> map)
    {
        Shift(sub.Turn);
        if (!ReferenceEquals(sub.LastTurn, sub.Turn))
        {
            Shift(sub.LastTurn);
        }

        foreach (var key in _backgroundJobRows.Keys.ToArray())
        {
            var entry = _backgroundJobRows[key];
            if (ReferenceEquals(entry.Owner, sub) && entry.RowIndex >= 0)
            {
                _backgroundJobRows[key] = (entry.Owner, map(entry.RowIndex));
            }
        }

        ClearSubAgentContextMenus();

        void Shift(ForgeLiveTurnState? turn)
        {
            if (turn is null)
            {
                return;
            }

            if (turn.UserRowIndex >= 0) turn.UserRowIndex = map(turn.UserRowIndex);
            if (turn.MetaRowIndex >= 0) turn.MetaRowIndex = map(turn.MetaRowIndex);
            if (turn.ProcessRowIndex >= 0) turn.ProcessRowIndex = map(turn.ProcessRowIndex);
            if (turn.OpenResponseIndex >= 0) turn.OpenResponseIndex = map(turn.OpenResponseIndex);
            if (turn.FootnoteRowIndex >= 0) turn.FootnoteRowIndex = map(turn.FootnoteRowIndex);
            if (turn.DividerRowIndex >= 0) turn.DividerRowIndex = map(turn.DividerRowIndex);
            if (turn.ActiveCompactionRowIndex >= 0) turn.ActiveCompactionRowIndex = map(turn.ActiveCompactionRowIndex);
        }
    }

    private void LoadOlderForSubAgent(ForgeLiveSubAgent sub)
    {
        if (!sub.HistoryLoaded)
        {
            EnsureSubAgentHistoryLoaded(sub);
            return;
        }

        LoadOlderSubAgentMessages(sub);
    }

    [Command]
    private void SubAgentLoadOlder()
    {
        if (GetTargetSubAgent() is { } sub)
        {
            LoadOlderForSubAgent(sub);
        }
    }

    private void LoadOlderSubAgentMessages(ForgeLiveSubAgent? sub)
    {
        if (sub is null || _backend is null || sub.LoadingOlderMessages || !sub.HasOlderMessages || sub.OldestSeq <= 1 ||
            string.IsNullOrEmpty(sub.ChildSessionId))
        {
            return;
        }

        if (sub.PagesLoaded >= SubAgentHistoryPageLimit)
        {
            sub.HasOlderMessages = false;
            sub.Metrics = null;
            return;
        }

        sub.LoadingOlderMessages = true;
        sub.OlderLoadFailed = false;
        var generation = sub.HistoryGeneration;
        var childSession = sub.ChildSessionId;
        var beforeSeq = sub.OldestSeq;
        var turnsBefore = sub.TurnsBefore;
        var cachedMetrics = sub.Metrics;
        var modelBadge = sub.Model;
        var parentSessionId = sub.ParentSessionId;
        var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var pageLoad = await _backend.LoadSessionPageAsync(
                    childSession, beforeSeq, 100, turnsBefore, cachedMetrics).ConfigureAwait(false);
                var mapped = ForgeTranscriptMapper.MapMessages(
                    pageLoad.Page.Messages,
                    pageLoad.Compactions,
                    pageLoad.LatestCompletedCompactionSeq,
                    pageLoad.Metrics,
                    subAgent: true,
                    modelBadge: modelBadge,
                    turnsBefore: pageLoad.Page.TurnsBefore,
                    resolveCost: ResolveTurnCostText);
                EnqueueUiUpdate(() =>
                {
                    sub.LoadingOlderMessages = false;
                    if (generation != sub.HistoryGeneration)
                    {
                        return;
                    }

                    if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) ||
                        !TryApplyInSubAgentSession(parentSessionId, () => ApplyLoadedOlderSubAgentMessages(sub, pageLoad, mapped)))
                    {
                        return;
                    }
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    if (generation != sub.HistoryGeneration)
                    {
                        return;
                    }

                    var applied = loadGen == Interlocked.Read(ref _sessionLoadGeneration) &&
                                  TryApplyInSubAgentSession(parentSessionId, () =>
                                  {
                                      sub.LoadingOlderMessages = false;
                                      sub.OlderLoadFailed = true;
                                      _statusMessage = "加载更早子代理消息失败：" + ex.Message;
                                  });
                    if (!applied)
                    {
                        sub.LoadingOlderMessages = false;
                    }
                });
            }
        });
    }

    private void ApplyLoadedOlderSubAgentMessages(ForgeLiveSubAgent sub, ForgeSessionPageLoad pageLoad, List<ForgeTranscriptItem> mapped)
    {
        if (mapped.Count == 0)
        {
            sub.HasOlderMessages = false;
            return;
        }

        var insertCount = mapped.Count;
        if (insertCount > 0)
        {
            var (anchorItem, anchorWithin) = CaptureTranscriptAnchor(sub.Rows, sub.Items);
            sub.Items.InsertRange(0, mapped);
            sub.Rows.Insert(0, insertCount);
            ShiftSubAgentRowIndicesForInsert(sub, 0, insertCount);
            NormalizeSubAgentCompactionBoundary(sub, promoteNewestCompleted: false);
            RestoreTranscriptAnchor(sub.Rows, sub.Items, anchorItem, anchorWithin);
        }

        sub.PagesLoaded++;
        sub.OldestSeq = pageLoad.Page.Messages.Count > 0 ? pageLoad.Page.Messages[0].Seq : sub.OldestSeq;
        sub.TurnsBefore = pageLoad.Page.TurnsBefore;
        sub.Metrics = pageLoad.Metrics;
        sub.HasOlderMessages = pageLoad.Page.HasMore && sub.PagesLoaded < SubAgentHistoryPageLimit;
        if (!sub.HasOlderMessages)
        {
            sub.Metrics = null;
        }

        _statusMessage = "已加载 " + insertCount.ToString(CultureInfo.InvariantCulture) + " 条更早子代理消息";
    }

    [Command]
    private void ReopenLiveSubAgentTab(int index)
    {
        _isSubAgentsHistoryOpen = false;
        if (index < 0 || index >= _liveSubAgentList.Count)
        {
            return;
        }

        var sub = _liveSubAgentList[index];
        if (!sub.IsInFlight)
        {
            sub.IsReadOnly = true;
        }

        EnsureSubAgentHistoryLoaded(sub);
        OpenSubAgentTab(sub, reveal: true);
        _statusMessage = "已打开子代理：" + sub.DisplayName;
    }

    [Command]
    private void SubAgentJumpToLatest()
    {
        var sub = GetTargetSubAgent();
        if (sub is not null && sub.Items.Count > 0)
        {
            ScrollToRow(SubAgentTranscriptListId, sub.Items.Count - 1);
        }
    }

    [Command]
    private void SubAgentOpenNoticeTarget(int rowIndex)
    {
        if (GetTargetSubAgent() is { } sub && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            OpenTranscriptNoticeTarget(sub.Items[rowIndex]);
        }
    }

    private void OpenSubAgentAttachment(ForgeLiveSubAgent sub, int rowIndex, int attachmentIndex)
    {
        if (rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        if (item.Attachments is { } attachments && attachmentIndex >= 0 && attachmentIndex < attachments.Count)
        {
            OpenMessageAttachment(attachments[attachmentIndex]);
        }
    }

    [Command]
    private void SubAgentToggleDiagramSource(long blockId)
    {
        var sub = GetTargetSubAgent();
        var rowIndex = (int)(blockId >> 32) - 1;
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        item.ExpandedDiagramBlocks ??= [];
        if (!item.ExpandedDiagramBlocks.Remove(blockId))
        {
            item.ExpandedDiagramBlocks.Add(blockId);
        }
    }

    [Command]
    private void SubAgentOpenAttachment(int rowIndex, int attachmentIndex)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            OpenSubAgentAttachment(sub, rowIndex, attachmentIndex);
        }
    }

    private void OpenSubAgentMarkdownLink(ForgeLiveSubAgent sub, int rowIndex)
    {
        if (rowIndex >= 0 && rowIndex < sub.Items.Count &&
            FindClickedLink(sub.Items[rowIndex]) is { } url)
        {
            OpenResolvedLink(url);
            return;
        }

        _statusMessage = "未找到链接地址";
    }

    [Command]
    private void SubAgentOpenMarkdownLink(int rowIndex)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            OpenSubAgentMarkdownLink(sub, rowIndex);
        }
    }

    [Command]
    private void SubAgentOpenMarkdownImageLink(string url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            OpenResolvedLink(url);
        }
    }

    private int GetSubAgentContextMenuRow() =>
        _activeFloatingBottomTabUiApp is { } floating ? floating.SubAgentContextMenuRow : _subAgentContextMenuRow;

    private void ClearSubAgentContextMenus()
    {
        _subAgentContextMenuRow = -1;
        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.SubAgentContextMenuRow = -1;
        }
    }

    private void SetSubAgentContextMenuRow(int rowIndex)
    {
        if (_activeFloatingBottomTabUiApp is { } floating)
        {
            floating.SubAgentContextMenuRow = rowIndex;
        }
        else
        {
            _subAgentContextMenuRow = rowIndex;
        }
    }

    [Command]
    private void SubAgentDismissRowContextMenu() => SetSubAgentContextMenuRow(-1);

    [Command]
    private void SubAgentOpenRowContextMenu(int rowIndex)
    {
        DismissAllContextMenus();
        SetSubAgentContextMenuRow(rowIndex);
    }

    private void CopySubAgentRow(ForgeLiveSubAgent sub, int index)
    {
        if (index >= 0 && index < sub.Items.Count)
        {
            var item = sub.Items[index];
            SetClipboard(item.Text);
            if (item.Kind is ForgeTranscriptRowKind.UserMessage or ForgeTranscriptRowKind.AssistantResponse)
            {
                item.IsCopied = true;
                _ = ResetCopiedFlagAsync(item);
            }

            _statusMessage = "已复制子代理消息内容";
        }

        SetSubAgentContextMenuRow(-1);
    }

    [Command]
    private void SubAgentCopyRow(int index)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            CopySubAgentRow(sub, index);
        }
        else
        {
            SetSubAgentContextMenuRow(-1);
        }
    }

    [Command]
    private void SubAgentSelectAllRow(int index)
    {
        if (GetTargetSubAgent() is { } sub && index >= 0 && index < sub.Items.Count)
        {
            var item = sub.Items[index];
            var id = item.IsStepsExpanded
                ? ForgeTranscript.DrawerSelectableId(index)
                : ForgeTranscript.RowSelectableId(index);
            SelectAllText(id);
        }

        SetSubAgentContextMenuRow(-1);
    }

    [Command]
    private void SubAgentIgnoreInt(int value)
    {
        _ = value;
        SetSubAgentContextMenuRow(-1);
    }

    [Command]
    private void SubAgentIgnorePair(int first, int second)
    {
        _ = first;
        _ = second;
        SetSubAgentContextMenuRow(-1);
    }

    private Command SubAgentPackToggleStepsCommand(int row, int stepIndex)
    {
        if (row is < 0 or >= 0x7FFFFF || stepIndex is < 0 or >= 256)
        {
            return SubAgentToggleStepsCommand(-1);
        }

        return SubAgentToggleStepsCommand((row << 8) | (stepIndex & 0xFF));
    }

    private void ApplySubAgentToggleSteps(ForgeLiveSubAgent sub, int rowIndex, int stepIndex)
    {
        if (rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        var wasSingleSame = item.IsStepsExpanded && item.ActiveClusterFirst < 0 && item.ActiveSegmentIndex == stepIndex;
        item.ActiveClusterFirst = -1;
        item.ActiveClusterCount = 0;
        item.DrilledFromCluster = false;
        if (wasSingleSame)
        {
            item.IsStepsExpanded = false;
            item.ReleaseClosedDrawerDetails();
        }
        else
        {
            CloseOtherTurnDrawers(rowIndex, sub);
            item.IsStepsExpanded = true;
            item.ActiveSegmentIndex = stepIndex;
            LoadStepFromStoreIfNeeded(item, stepIndex, sub.ChildSessionId);
        }
    }

    [Command]
    private void SubAgentToggleSteps(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        if (GetTargetSubAgent() is { } sub)
        {
            ApplySubAgentToggleSteps(sub, packed >> 8, packed & 0xFF);
        }
    }

    [Command]
    private void SubAgentCloseTurnDrawer(int rowIndex)
    {
        var sub = GetTargetSubAgent();
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        item.IsStepsExpanded = false;
        item.ActiveClusterFirst = -1;
        item.ActiveClusterCount = 0;
        item.DrilledFromCluster = false;
        item.ReleaseClosedDrawerDetails();
    }

    private Command SubAgentPackOpenClusterCommand(int row, int first, int count)
    {
        if (row is < 0 or >= 262144 || first is < 0 or >= 128 || count is <= 0 or > 64)
        {
            return SubAgentOpenClusterCommand(-1);
        }

        return SubAgentOpenClusterCommand((row << 13) | ((first & 0x7F) << 6) | ((count - 1) & 0x3F));
    }

    private void ApplySubAgentOpenCluster(ForgeLiveSubAgent sub, int rowIndex, int first, int count)
    {
        if (rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        var (firstStep, stepCount) = ForgeTranscript.StepsOfCluster(item, first, count);
        if (item.IsStepsExpanded && !item.DrilledFromCluster && item.ActiveClusterFirst == firstStep && item.ActiveClusterCount == stepCount)
        {
            item.IsStepsExpanded = false;
            item.ActiveClusterFirst = -1;
            item.ActiveClusterCount = 0;
            item.ReleaseClosedDrawerDetails();
        }
        else
        {
            CloseOtherTurnDrawers(rowIndex, sub);
            item.IsStepsExpanded = true;
            item.ActiveClusterFirst = firstStep;
            item.ActiveClusterCount = stepCount;
            item.ActiveSegmentIndex = firstStep;
            item.DrilledFromCluster = false;
            LoadStepFromStoreIfNeeded(item, firstStep, sub.ChildSessionId);
        }
    }

    [Command]
    private void SubAgentOpenCluster(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        if (GetTargetSubAgent() is { } sub)
        {
            ApplySubAgentOpenCluster(sub, packed >> 13, (packed >> 6) & 0x7F, (packed & 0x3F) + 1);
        }
    }

    private Command SubAgentPackDrillClusterStepCommand(int row, int stepIndex)
    {
        if (row is < 0 or >= 0x7FFFFF || stepIndex is < 0 or >= 256)
        {
            return SubAgentDrillClusterStepCommand(-1);
        }

        return SubAgentDrillClusterStepCommand((row << 8) | (stepIndex & 0xFF));
    }

    private void ApplySubAgentDrillClusterStep(ForgeLiveSubAgent sub, int rowIndex, int stepIndex)
    {
        if (rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        item.IsStepsExpanded = true;
        item.ActiveSegmentIndex = stepIndex;
        item.DrilledFromCluster = item.ActiveClusterFirst >= 0 && item.ActiveClusterCount > 1;
        LoadStepFromStoreIfNeeded(item, stepIndex, sub.ChildSessionId);
    }

    [Command]
    private void SubAgentDrillClusterStep(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        if (GetTargetSubAgent() is { } sub)
        {
            ApplySubAgentDrillClusterStep(sub, packed >> 8, packed & 0xFF);
        }
    }

    [Command]
    private void SubAgentBackToCluster(int rowIndex)
    {
        var sub = GetTargetSubAgent();
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        if (item.ActiveClusterFirst >= 0 && item.ActiveClusterCount > 1)
        {
            item.IsStepsExpanded = true;
            item.DrilledFromCluster = false;
        }
    }

    [Command]
    private void SubAgentCloseDrawer(int rowIndex) => SubAgentCloseTurnDrawer(rowIndex);

    private Command SubAgentPackStepDetailCommand(int row, int step)
    {
        if (row is < 0 or >= 32768 || step is < 0 or >= 65536)
        {
            return SubAgentToggleStepDetailCommand(-1);
        }

        return SubAgentToggleStepDetailCommand((row << 16) | (step & 0xFFFF));
    }

    [Command]
    private void SubAgentToggleStepDetail(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        var sub = GetTargetSubAgent();
        var rowIndex = (int)((uint)packed >> 16);
        var stepIndex = packed & 0xFFFF;
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var steps = sub.Items[rowIndex].Steps;
        if (steps is not null && stepIndex >= 0 && stepIndex < steps.Count)
        {
            var step = steps[stepIndex];
            step.IsExpanded = !step.IsExpanded;
            if (!step.IsExpanded)
            {
                step.ReleaseReloadableDetail();
            }
        }
    }

    [Command]
    private void SubAgentToggleCompaction(int rowIndex)
    {
        var sub = GetTargetSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            var item = sub.Items[rowIndex];
            if (item.Kind == ForgeTranscriptRowKind.CompactionDivider && !string.IsNullOrWhiteSpace(item.CompactionSummary))
            {
                item.IsCompactionExpanded = !item.IsCompactionExpanded;
                if (!item.IsCompactionExpanded)
                {
                    item.ReleaseClosedDrawerDetails();
                }
            }
        }
    }

    [Command]
    private void SubAgentToggleNarration(int rowIndex)
    {
        var sub = GetTargetSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            var item = sub.Items[rowIndex];
            if (item.Kind == ForgeTranscriptRowKind.AssistantResponse)
            {
                item.IsNarrationExpanded = !item.IsNarrationExpanded;
            }
        }
    }

    private void StopActiveSubAgent()
    {
        if (GetTargetSubAgent() is { } sub)
        {
            StopSubAgent(sub);
        }
    }

    private void StopSubAgent(ForgeLiveSubAgent sub)
    {
        if (_backend is null)
        {
            return;
        }

        if (sub.CanStop)
        {
            sub.StopRequested = true;
            sub.StatusNote = Loc.Instance["subagent.stopRequested"];
            _backend.StopSubAgent(sub.ParentSessionId, sub.AgentId);
            _statusMessage = "正在停止子代理：" + sub.DisplayName;
        }
        else
        {
            _statusMessage = "子代理已结束：" + sub.DisplayName;
        }
    }

}
