using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private ForgeAutomationRuntime? _automationRuntime;
    private string _automationTooltip = string.Empty;
    private AutomationRun? _automationBannerRun;
    private string _automationBannerText = string.Empty;
    private long _automationBannerCountdownSecond = long.MinValue;
    private readonly Dictionary<string, string> _pendingAutomationOrigins = new(StringComparer.Ordinal);

    private sealed record AutomationTurnLaunch(
        bool HasView,
        Task<MailboxResult>? Turn = null,
        MailboxResult? Immediate = null,
        TaskCompletionSource? Idle = null);

    private void InitializeAutomationUi()
    {
        if (_backend is null)
        {
            return;
        }

        _automationRuntime = _backend.Runtime.EnsureAutomationRuntime();
        _automationRuntime.Changed += OnAutomationRuntimeChanged;
        RefreshAutomationUiState();
    }

    private void DisposeAutomationUi()
    {
        if (_automationRuntime is not null)
        {
            _automationRuntime.Changed -= OnAutomationRuntimeChanged;
            _automationRuntime = null;
        }
    }

    private void OnAutomationRuntimeChanged() => EnqueueUiUpdate(() =>
    {
        if (_isDisposing)
        {
            return;
        }

        RefreshAutomationUiState();
        Invalidate();
    });

    private void OnBackendModelCatalogRefreshed() => EnqueueUiUpdate(() =>
    {
        if (_isDisposing)
        {
            return;
        }

        ApplySettingsRefreshRequested();
    });

    private void RefreshAutomationUiState()
    {
        _automationTaskCount = _automationRuntime?.ActiveCount ?? 0;
        _automationTooltip = Loc.Instance.Format(
            "automations.titleBar.tooltip",
            _automationTaskCount.ToString(CultureInfo.CurrentCulture));
        RefreshAutomationBannerState();
    }

    private void RefreshAutomationBannerState()
    {
        var sessionId = _activeLiveSession?.Id;
        var run = _automationRuntime is not null &&
                  !string.IsNullOrEmpty(sessionId) &&
                  !_activeLiveSessionReadOnly
            ? _automationRuntime.ActiveRunFor(sessionId)
            : null;
        _automationBannerRun = run;
        _automationBannerText = run is null ? string.Empty : ForgeAutomationText.Banner(run, _automationRuntime!.Now);
        _automationBannerCountdownSecond = run is { Status: AutomationRunStatus.WaitingQuota, ResumeAt: not null }
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            : long.MinValue;
    }

    private void UpdateAutomationBannerCountdownIfDue()
    {
        if (_automationBannerRun is not { Status: AutomationRunStatus.WaitingQuota, ResumeAt: not null } run)
        {
            return;
        }

        var second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (second == _automationBannerCountdownSecond)
        {
            return;
        }

        _automationBannerCountdownSecond = second;
        _automationBannerText = ForgeAutomationText.Banner(run, _automationRuntime?.Now ?? DateTimeOffset.UtcNow);
    }

    [Command]
    private void CancelAutomationRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || _automationRuntime?.Cancel(runId) != true)
        {
            return;
        }

        RefreshAutomationUiState();
        Invalidate();
    }

    private async Task EnsureAutomationSessionVisibleAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _backend is null || _isDisposing)
        {
            return;
        }

        var known = await RunOnUiThreadAsync(() => FindLiveSessionInfoById(sessionId) is not null).ConfigureAwait(false);
        if (known)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (_isDisposing)
                {
                    return;
                }

                if (FindLiveSessionInfoById(sessionId) is { } session)
                {
                    EnsureSessionTab(session, activate: false);
                    RefreshLiveSidebarTree();
                }
            }).ConfigureAwait(false);
            return;
        }

        var snapshots = await _backend.LoadProjectsAndSessionsAsync(ct).ConfigureAwait(false);
        await RunOnUiThreadAsync(() =>
        {
            if (_isDisposing)
            {
                return;
            }

            RebuildLiveProjectAndSessionLists(snapshots, _activeLiveSession);
            if (FindLiveSessionInfoById(sessionId) is { } session)
            {
                EnsureSessionTab(session, activate: false);
                RefreshLiveSidebarTree();
            }

            SignalAllSessionsIdle();
        }).ConfigureAwait(false);
    }

    private void ApplyPendingAutomationOriginNotice(string sessionId)
    {
        if (_pendingAutomationOrigins.Remove(sessionId, out var origin))
        {
            AddComposerNoticeRow(Loc.Instance.Format("automations.session.origin", origin), false);
        }
    }

    private void RenderAutomationBanner(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap)
    {
        if (_automationBannerRun is not { } run || string.IsNullOrEmpty(_automationBannerText))
        {
            return;
        }

        var cancel = CancelAutomationRunCommand(run.Id);
        if (wrap is not null)
        {
            cancel = wrap(cancel);
        }

        using (ui.Row(id: "automation_banner")
            .FillWidth()
            .Pad(new Edges(ForgeMetrics.ChatTranscriptPadding, 4f, ForgeMetrics.ChatTranscriptPadding, 0f)))
        {
            using (ui.Row()
                .FillWidth()
                .Pad(new Edges(10f, 5f, 6f, 5f))
                .Gap(8f)
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(p.SurfaceSubtle)
                .Border(1f, p.Border)
                .ItemsCenter())
            {
                ui.Icon(ForgeIcons.Bolt).Size(12f).TextColor(p.BrandAction).Decorative();
                ui.Text(_automationBannerText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                ui.ForgeButton(
                    Loc.Instance["automations.banner.cancel"],
                    cancel,
                    tier: ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Compact,
                    id: "automation_banner_cancel");
            }
        }
    }

    internal Task<MailboxResult?> RunAutomationTurnForTestAsync(
        string sessionId,
        string text,
        string origin,
        CancellationToken ct = default) =>
        RunAutomationTurnInWindowAsync(sessionId, text, origin, null, null, ct);

    /// <summary>
    /// Runs one automation turn inside the window when the target session has a live view: the active session gets a
    /// normal live turn (streaming transcript, stop button, todos/git refresh) and a background session runs as a
    /// delivered turn with unread marking. Null means the window has no view of the session and the runtime falls back
    /// to a backend-only turn. Automation turns are unattended: tool approvals are denied and questions declined,
    /// matching the engine's rule that nobody is in front of the window to answer them.
    /// </summary>
    private async Task<MailboxResult?> RunAutomationTurnInWindowAsync(
        string sessionId,
        string text,
        string origin,
        AgentDefinition? agent,
        IProgress<bool>? progress,
        CancellationToken ct)
    {
        var reportedWaiting = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var launch = await RunOnUiThreadAsync(() => PrepareAutomationTurn(sessionId, text, origin, agent, ct)).ConfigureAwait(false);
                if (!launch.HasView)
                {
                    return null;
                }

                if (launch.Immediate is { } immediate)
                {
                    return immediate;
                }

                if (launch.Turn is { } turn)
                {
                    if (reportedWaiting)
                    {
                        reportedWaiting = false;
                        progress?.Report(false);
                    }

                    return await turn.ConfigureAwait(false);
                }

                if (!reportedWaiting)
                {
                    reportedWaiting = true;
                    progress?.Report(true);
                }

                try
                {
                    await launch.Idle!.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new MailboxResult(MailboxStatus.Cancelled, Loc.Instance["automations.session.turnStopped"]);
                }
            }

            return new MailboxResult(MailboxStatus.Cancelled, Loc.Instance["automations.session.turnStopped"]);
        }
        finally
        {
            if (reportedWaiting)
            {
                progress?.Report(false);
            }
        }
    }

    private AutomationTurnLaunch PrepareAutomationTurn(
        string sessionId,
        string text,
        string origin,
        AgentDefinition? agent,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return new AutomationTurnLaunch(
                true,
                Immediate: new MailboxResult(MailboxStatus.Cancelled, Loc.Instance["automations.session.turnStopped"]));
        }

        if (_backend is null)
        {
            return new AutomationTurnLaunch(false);
        }

        var session = FindLiveSessionInfoById(sessionId);
        if (session is null)
        {
            return new AutomationTurnLaunch(false);
        }

        if (session.Status != SessionStatus.Active || session.ParentSessionId is not null)
        {
            return new AutomationTurnLaunch(
                true,
                Immediate: new MailboxResult(MailboxStatus.Withdrawn, Loc.Instance["automations.session.unavailable"]));
        }

        var isActive = string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal);
        if (isActive && _activeLiveSessionReadOnly)
        {
            return new AutomationTurnLaunch(
                true,
                Immediate: new MailboxResult(MailboxStatus.Withdrawn, Loc.Instance["automations.session.unavailable"]));
        }

        if (IsAutomationBusyOnUiThread(sessionId) || IsBackgroundSessionWorkspaceBlocked(session))
        {
            return new AutomationTurnLaunch(true, Idle: SessionIdleWaiter(sessionId));
        }

        if (ResolveAutomationModel(session, agent) is not { } model)
        {
            return new AutomationTurnLaunch(
                true,
                Immediate: new MailboxResult(MailboxStatus.TurnFailed, Loc.Instance["backend.providerConfig.noModels"]));
        }

        var hasSessionComposer = _composerSessionStates.TryGetValue(session.Id, out var composerState);
        var effort = agent?.Model?.Thinking
            ?? (hasSessionComposer && composerState!.SelectedModelId.Length > 0 ? composerState.SelectedEffort : (ThinkingEffort?)null)
            ?? session.Model?.Thinking
            ?? (isActive ? _selectedThinkingEffort : model.DefaultThinking);
        var rootDefinition = agent ?? BuildAutomationRootDefinition(model, effort, isActive, hasSessionComposer ? composerState : null);
        var displayText = ForgeTranscriptMapper.CompactText(text, 160);
        var message = ChatMessage.Synthetic(text, source: SyntheticSources.Automation);
        _backgroundTurnsRunning.TryAdd(sessionId, 0);
        var turn = isActive
            ? RunActiveAutomationTurnAsync(session, model, effort, message, displayText, origin, rootDefinition, ct)
            : RunAutomationBackgroundTurnAsync(session, model, effort, message, displayText, origin, rootDefinition, ct);
        return new AutomationTurnLaunch(true, Turn: turn);
    }

    private AgentDefinition? BuildAutomationRootDefinition(
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        bool isActive,
        CachedComposerState? composerState)
    {
        if (isActive)
        {
            return BuildLiveRootDefinition(model, effort, _composerAgentKind, _discoveredSkills);
        }

        if (composerState is not null)
        {
            return BuildLiveRootDefinition(model, effort, composerState.AgentKind, composerState.DiscoveredSkills);
        }

        // A parked session with no cached composer state belongs to its own workspace: let the backend resolve the
        // session's agent definition and skills there instead of borrowing the active workspace's.
        return null;
    }

    private ForgeConfiguredModel? ResolveAutomationModel(SessionInfo session, AgentDefinition? agent)
    {
        if (agent?.Model is { Model.Length: > 0 } requested)
        {
            lock (_configuredModelsLock)
            {
                for (var i = 0; i < _configuredModels.Count; i++)
                {
                    var model = _configuredModels[i];
                    if (model.IsConfigured
                        && string.Equals(model.ModelId, requested.Model, StringComparison.Ordinal)
                        && (string.IsNullOrWhiteSpace(requested.ProviderId)
                            || string.Equals(model.ProviderId, requested.ProviderId, StringComparison.OrdinalIgnoreCase)))
                    {
                        return model;
                    }
                }
            }

            // The automation definition pinned a model/provider that is not configured: fail instead of drifting to another.
            return null;
        }

        if (_composerSessionStates.TryGetValue(session.Id, out var composerState) &&
            ResolveBackgroundSessionModel(session, composerState) is { } cached)
        {
            return cached;
        }

        if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal) &&
            GetComposerCurrentConfiguredModel() is { IsConfigured: true } active)
        {
            return active;
        }

        return ResolveSessionConfiguredModel(session);
    }

    private ForgeConfiguredModel? ResolveSessionConfiguredModel(SessionInfo session)
    {
        ForgeConfiguredModel? first = null;
        ForgeConfiguredModel? defaultProvider = null;
        lock (_configuredModelsLock)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var model = _configuredModels[i];
                if (!model.IsConfigured)
                {
                    continue;
                }

                if (session.Model is { Model.Length: > 0 } stored &&
                    string.Equals(model.ModelId, stored.Model, StringComparison.Ordinal) &&
                    (string.IsNullOrWhiteSpace(stored.ProviderId) ||
                     string.Equals(model.ProviderId, stored.ProviderId, StringComparison.OrdinalIgnoreCase)))
                {
                    return model;
                }

                first ??= model;
                if (model.IsDefaultProvider)
                {
                    defaultProvider ??= model;
                }
            }
        }

        return defaultProvider ?? first;
    }

    private Task<MailboxResult> RunActiveAutomationTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        ChatMessage message,
        string displayText,
        string origin,
        AgentDefinition? rootDefinition,
        CancellationToken ct)
    {
        var report = new RootReportText();
        var completion = new TaskCompletionSource<DeliveredTurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGen = NextTurnGeneration();
        Interlocked.Exchange(ref _turnGeneration, turnGen);
        _isRunning = true;
        _runningLiveSessionId = session.Id;
        _pendingAutomationOrigins.Remove(session.Id);
        AddComposerNoticeRow(Loc.Instance.Format("automations.session.origin", origin), false);
        StartLiveTurn(session.Id, model, displayText, null);
        _statusMessage = "正在调用 " + model.DisplayName + "…";
        LaunchLiveTurnBackend(
            session,
            model,
            effort,
            message,
            turnGen,
            rootDefinition,
            report.Observe,
            completion,
            generateTitle: false,
            unattended: true,
            externalCt: ct);
        return CompleteAutomationTurnAsync(completion.Task, report);
    }

    private async Task<MailboxResult> RunAutomationBackgroundTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        ChatMessage message,
        string displayText,
        string origin,
        AgentDefinition? rootDefinition,
        CancellationToken ct)
    {
        var report = new RootReportText();
        var completion = new TaskCompletionSource<DeliveredTurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGen = NextTurnGeneration();
        if (_sessionUiStates.TryGetValue(session.Id, out var uiState))
        {
            _pendingAutomationOrigins.Remove(session.Id);
            uiState.TurnGeneration = turnGen;
            uiState.IsRunning = true;
            uiState.RunningLiveSessionId = session.Id;
            EnqueueBufferedSessionEntry(
                session.Id,
                new BufferedTurnStart(turnGen, model, displayText, null, null, string.Empty, Origin: origin));
        }
        else
        {
            _pendingAutomationOrigins[session.Id] = origin;
        }

        LaunchLiveTurnBackend(
            session,
            model,
            effort,
            message,
            turnGen,
            rootDefinition,
            report.Observe,
            completion,
            generateTitle: false,
            unattended: true,
            externalCt: ct);
        var ended = new DeliveredTurnResult(SessionReplyStatus.Failed, "turn aborted");
        try
        {
            ended = await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            var outcome = DeliveredOutcomeOf(report, ended.Status, ended.Reason);
            EnqueueUiUpdate(() =>
            {
                SignalSessionIdle(session.Id);
                FinishDeliveredTurnOnUi(session.Id, outcome.Status, outcome.Reason);
                NotifyTodoTurnCompleted(session.Id);
                RefreshLiveSidebarTree();
            });
        }

        return MapAutomationReport(report, ended);
    }

    private static async Task<MailboxResult> CompleteAutomationTurnAsync(
        Task<DeliveredTurnResult> result,
        RootReportText report)
    {
        var ended = await result.ConfigureAwait(false);
        return MapAutomationReport(report, ended);
    }

    private static MailboxResult MapAutomationReport(RootReportText report, DeliveredTurnResult ended)
    {
        if (ended.Status == SessionReplyStatus.Stopped)
        {
            return new MailboxResult(
                MailboxStatus.Cancelled,
                ended.Reason ?? Loc.Instance["automations.session.turnStopped"],
                report.Usage);
        }

        if (report.Quota is { } quota)
        {
            return new MailboxResult(MailboxStatus.TurnFailed, report.Failure ?? quota.Message, report.Usage) { Quota = quota };
        }

        if (ended.Status == SessionReplyStatus.Failed)
        {
            return new MailboxResult(MailboxStatus.TurnFailed, ended.Reason ?? report.Failure ?? "turn failed", report.Usage);
        }

        return report.Failure is { } failure
            ? new MailboxResult(MailboxStatus.TurnFailed, failure, report.Usage)
            : new MailboxResult(MailboxStatus.Completed, null, report.Usage);
    }
}
