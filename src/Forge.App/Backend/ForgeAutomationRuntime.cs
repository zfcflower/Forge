using System.Collections.Concurrent;
using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Automations;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Logging;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// Runs automations on demand from the settings window through the shared <see cref="AutomationEngine"/> and its SQLite
/// run store, with real runners for reminders, prompt runs and the catalog/housekeeping built-ins.
/// </summary>
internal sealed partial class ForgeAutomationRuntime : IAsyncDisposable
{
    private const string ForkStatePrefix = "fork.session:";
    private const int RunsPerAutomation = 200;
    private const int RunsTotal = 2000;
    private static readonly TimeSpan ScratchMinAge = TimeSpan.FromHours(1);
    private static readonly IReadOnlyList<string> ReadOnlyAutomationTools = ["read", "grep", "find", "ls"];

    private readonly string dataDirectory;
    private readonly string settingsPath;
    private readonly string workspaceDirectory;
    private readonly TimeProvider time = TimeProvider.System;
    private readonly IForgeNotifications? notifications;
    private readonly DefinitionStore definitions;
    private readonly ForgeModelCatalogRefreshService modelCatalogRefresh;
    private readonly WorktreeManager worktrees = new(new GitCli(), new WorktreeOptions { Layout = WorktreeLayout.SiblingOfRepository });
    private SqliteAutomationRunStore? runs;
    private AutomationEngine? engine;
    private ForgeBackendService? backend;
    private CancellationTokenSource? schedulerCts;
    private Task? schedulerTask;
    private readonly SemaphoreSlim startGate = new(1, 1);
    private readonly Lock attachedBackendGate = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> deliveryGates = new(StringComparer.Ordinal);
    private ForgeBackendService? attachedBackend;
    private Task? watchTask;
    private Task? ciWatchTask;
    private Task? catalogCatchUpTask;
    private HttpClient? probeHttp;
    private ProviderQuotaProbe? quotaProbe;
    private QuotaProbeSchedule? quotaSchedule;
    private int started;
    private int disposed;

    public event Action? Changed;

    public ForgeAutomationRuntime(
        string dataDirectory,
        string settingsPath,
        string workspaceDirectory,
        IForgeNotifications? notifications)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        this.dataDirectory = dataDirectory;
        this.settingsPath = settingsPath;
        this.workspaceDirectory = workspaceDirectory ?? string.Empty;
        this.notifications = notifications;
        definitions = new DefinitionStore(dataDirectory);
        modelCatalogRefresh = new ForgeModelCatalogRefreshService(settingsPath, dataDirectory);
    }

    public ForgeModelCatalogRefreshService ModelCatalogRefresh => modelCatalogRefresh;

    private long configRevision;

    /// <summary>Changes whenever the automation definitions are (re)loaded, so cached per-session model lookups invalidate.</summary>
    public long ConfigRevision => Interlocked.Read(ref configRevision);

    /// <summary>The explicit model an automation definition pins for its sessions, or null when it follows the session/default model.</summary>
    public ModelSettings? ExplicitModelForAutomation(string? automationId)
    {
        if (string.IsNullOrWhiteSpace(automationId))
        {
            return null;
        }

        var definitions = Config.Definitions;
        for (var i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            if (string.Equals(definition.Id, automationId, StringComparison.Ordinal))
            {
                if (definition.Model is not { Model.Length: > 0 } explicitModel)
                {
                    return null;
                }

                var resolved = PickModel(explicitModel);
                return resolved is null
                    ? explicitModel
                    : explicitModel with { Model = resolved.ModelId, ProviderId = resolved.ProviderId };
            }
        }

        return null;
    }

    public DateTimeOffset Now => time.GetUtcNow();

    public bool IsStarted => Volatile.Read(ref started) != 0;

    /// <summary>The config the running engine holds, or the stored file while the engine has not started yet.</summary>
    public AutomationConfig Config =>
        IsStarted && engine is { } running
            ? running.Config
            : ForgeSettingsStore.LoadAutomationConfig(dataDirectory).Config;

    public IReadOnlyList<AutomationDefinitionError> ConfigErrors =>
        IsStarted && engine is { } running
            ? running.ConfigErrors
            : ForgeSettingsStore.LoadAutomationConfig(dataDirectory).Errors;

    /// <summary>Running and waiting runs (the title-bar badge).</summary>
    public int ActiveCount
    {
        get
        {
            if (engine is not { } running)
            {
                return 0;
            }

            var count = 0;
            var active = running.ActiveRuns;
            for (var i = 0; i < active.Count; i++)
            {
                if (AutomationRunStatuses.IsActive(active[i].Status))
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>The active run attached to <paramref name="sessionId"/>, if any (the session banner).</summary>
    public AutomationRun? ActiveRunFor(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || engine is not { } running)
        {
            return null;
        }

        var active = running.ActiveRuns;
        for (var i = 0; i < active.Count; i++)
        {
            var run = active[i];
            if (string.Equals(run.TargetSessionId, sessionId, StringComparison.Ordinal) ||
                string.Equals(run.SessionId, sessionId, StringComparison.Ordinal))
            {
                return run;
            }
        }

        return null;
    }

    /// <summary>Cancels one active run on behalf of the user (the banner's cancel button).</summary>
    public bool Cancel(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || engine is not { } running)
        {
            return false;
        }

        return running.Cancel(runId, Loc.Instance["automations.session.cancelledByUser"]);
    }

    public async Task UpdateConfigAsync(AutomationConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        await EnsureStartedAsync(ct).ConfigureAwait(false);
        await engine!.UpdateConfigAsync(_ => config, ct).ConfigureAwait(false);
        Interlocked.Increment(ref configRevision);
    }

    public async Task<AutomationStartResult> RunNowAsync(
        string automationId,
        AutomationConfig config,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(automationId);
        await UpdateConfigAsync(config, ct).ConfigureAwait(false);
        return await engine!.StartAsync(new AutomationRunRequest(automationId, AutomationTriggerSource.Manual), ct).ConfigureAwait(false);
    }

    public Task StartSchedulerAsync(CancellationToken ct) => EnsureStartedAsync(ct);

    /// <summary>
    /// Lets the app's live workbench backend serve automation deliveries and report open-session activity, so an
    /// automation run waits for a live turn instead of racing a second backend against the same session.
    /// </summary>
    public void AttachBackend(ForgeBackendService backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        lock (attachedBackendGate)
        {
            attachedBackend = backend;
        }
    }

    /// <summary>
    /// A person (or queued user prompt) just started a turn on <paramref name="sessionId"/>: a quota-resume run that was
    /// still waiting for that session is no longer needed, the user went first.
    /// </summary>
    public void OnUserTurnStarted(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || engine is not { } running)
        {
            return;
        }

        foreach (var run in running.ActiveRuns)
        {
            if (run.AutomationId == BuiltInAutomations.QuotaResume &&
                string.Equals(run.TargetSessionId, sessionId, StringComparison.Ordinal) &&
                run.Status is AutomationRunStatus.WaitingQuota or AutomationRunStatus.WaitingIdle)
            {
                running.Cancel(run.Id, Loc.Instance["automations.session.userContinued"]);
            }
        }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Volatile.Read(ref started) != 0)
        {
            return;
        }

        await startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref started) != 0)
            {
                return;
            }

            var newRuns = new SqliteAutomationRunStore(dataDirectory);
            var newEngine = new AutomationEngine(definitions, newRuns, TimeProvider.System, TimeZoneInfo.Local, new DispatchRunner(this));
            newEngine.RegisterRunner(BuiltInAutomations.ModelCatalogRefresh, new ModelCatalogRunner(this));
            newEngine.RegisterRunner(BuiltInAutomations.Housekeeping, new HousekeepingRunnerImpl(this));
            newEngine.RegisterRunner(BuiltInAutomations.QuotaResume, new QuotaResumeRunnerImpl(this));
            newEngine.RegisterRunner(BuiltInAutomations.SessionWatch, new SessionWatchRunnerImpl(this));
            newEngine.RegisterRunner(BuiltInAutomations.CiChain, new CiChainRunnerImpl(this));
            newEngine.Changed += OnEngineChanged;
            runs = newRuns;
            engine = newEngine;
            try
            {
                await newEngine.StartupAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                newEngine.Changed -= OnEngineChanged;
                runs = null;
                engine = null;
                await newEngine.DisposeAsync().ConfigureAwait(false);
                await newRuns.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            schedulerCts = new CancellationTokenSource();
            schedulerTask = newEngine.RunAsync(schedulerCts.Token);
            watchTask = RunSessionWatchLoopAsync(schedulerCts.Token);
            ciWatchTask = RunCiWatchLoopAsync(schedulerCts.Token);
            catalogCatchUpTask = RunModelCatalogCatchUpAsync(schedulerCts.Token);
            Interlocked.Increment(ref configRevision);
            Volatile.Write(ref started, 1);
        }
        finally
        {
            startGate.Release();
        }
    }

    private void OnEngineChanged(object? sender, EventArgs e) => Changed?.Invoke();

    private bool Notify(
        ForgeNotificationLevel level,
        LocText title,
        LocText body,
        string? key = null,
        bool sound = false) =>
        notifications?.Notify(level, title, body, key, sound: sound) ?? false;

    /// <summary>Mirrors the mailbox's "waiting for the session to be idle" onto the run status, in order.</summary>
    private sealed class AutomationWaitingProgress(IAutomationRunContext context) : IProgress<bool>
    {
        private readonly object gate = new();
        private Task last = Task.CompletedTask;

        public void Report(bool value)
        {
            var status = value ? AutomationRunStatus.WaitingIdle : AutomationRunStatus.Running;
            lock (gate)
            {
                last = last.ContinueWith(_ => UpdateAsync(status), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            }
        }

        public Task DrainAsync()
        {
            lock (gate)
            {
                return last;
            }
        }

        private async Task UpdateAsync(AutomationRunStatus status)
        {
            try
            {
                await context.UpdateAsync(run => run with { Status = status }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("automation", $"status update failed: {exception.Message}", exception);
            }
        }
    }

    private ForgeBackendService GetBackend()
    {
        lock (attachedBackendGate)
        {
            if (attachedBackend is not null)
            {
                return attachedBackend;
            }

            if (backend is null)
            {
                var defaults = ForgeAppPaths.Create(dataDirectory, string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory);
                var paths = new ForgeAppPaths(
                    dataDirectory,
                    settingsPath,
                    string.IsNullOrWhiteSpace(workspaceDirectory) ? defaults.WorkspaceDirectory : workspaceDirectory,
                    defaults.GeneralWorkspaceDirectory);
                backend = new ForgeBackendService(paths);
            }

            return backend;
        }
    }

    private ForgeBackendService? GetAttachedBackend()
    {
        lock (attachedBackendGate)
        {
            return attachedBackend;
        }
    }

    private Task<AutomationRunOutcome> RunReminderAsync(AutomationDefinition definition, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var name = DisplayName(definition);
        if (notifications is null)
        {
            return Task.FromResult(AutomationRunOutcome.Completed(Loc.Instance["backend.automation.notificationsUnsupported"]));
        }

        if (!notifications.IsEnabled)
        {
            return Task.FromResult(AutomationRunOutcome.Completed(Loc.Instance["backend.automation.notificationsDisabled"]));
        }

        var ok = Notify(
            ForgeNotificationLevel.Info,
            new LocText("backend.automation.reminder", [name]),
            LocText.Literal(definition.Prompt ?? string.Empty),
            "automation-remind:" + definition.Id);
        return Task.FromResult(ok
            ? AutomationRunOutcome.Completed()
            : AutomationRunOutcome.Completed(Loc.Instance["backend.automation.notificationsUnsupported"]));
    }

    private async Task<AutomationRunOutcome> RunPromptAsync(IAutomationRunContext context, CancellationToken ct)
    {
        var definition = context.Definition;
        var displayName = DisplayName(definition);
        if (definition.Placement == AutomationPlacement.Scout)
        {
            return await RunScoutAsync(context, definition, displayName, ct).ConfigureAwait(false);
        }

        try
        {
            var backendService = GetBackend();
            SessionInfo? session;
            if (definition.Placement == AutomationPlacement.FixedFork)
            {
                session = await GetOrCreateForkSessionAsync(definition, context.Run.Id, ct).ConfigureAwait(false);
            }
            else
            {
                var title = displayName + " " + DateTimeOffset.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                session = await CreateScratchSessionAsync(definition, context.Run.Id, title, ct).ConfigureAwait(false);
            }

            if (session is null)
            {
                return FailAutomation(
                    context,
                    displayName,
                    definition.Placement == AutomationPlacement.Scratch
                        ? Loc.Instance["automations.run.noProject"]
                        : Loc.Instance["automations.run.noTarget"]);
            }

            await context.UpdateAsync(run => run with { SessionId = session.Id }, ct).ConfigureAwait(false);
            AgentDefinition? agent = null;
            if (definition.ReadOnlyTools || definition.Model is not null)
            {
                var model = PickModel(definition.Model);
                if (model is null)
                {
                    return FailAutomation(context, displayName, Loc.Instance["backend.automation.noProvider"]);
                }

                var thinking = definition.Model?.Thinking ?? model.DefaultThinking;
                agent = new AgentDefinition(
                    "Root",
                    "Main coding agent.",
                    string.Empty,
                    new ModelSettings(model.ModelId, thinking, definition.Model?.MaxOutputTokens, model.ProviderId),
                    definition.ReadOnlyTools ? ToolPermissions.FromAllowList(ReadOnlyAutomationTools) : null);
            }

            var result = await DeliverToSessionAsync(
                    session.Id,
                    definition.Prompt ?? string.Empty,
                    displayName,
                    agent,
                    context,
                    ct)
                .ConfigureAwait(false);
            if (result.Usage is { } usage)
            {
                await context.UpdateAsync(run => run with { Usage = usage }, CancellationToken.None).ConfigureAwait(false);
            }

            switch (result.Status)
            {
                case MailboxStatus.Completed:
                    return AutomationRunOutcome.Completed();
                case MailboxStatus.Withdrawn:
                    Notify(
                        ForgeNotificationLevel.Warning,
                        new LocText("automations.run.failedTitle"),
                        new LocText("automations.run.withdrawnBody", [displayName, result.Reason ?? string.Empty]),
                        "automation-failed:" + context.Run.Id);
                    return AutomationRunOutcome.Cancelled(result.Reason ?? string.Empty);
                case MailboxStatus.Cancelled:
                    return AutomationRunOutcome.Cancelled(result.Reason ?? string.Empty);
                default:
                    return FailAutomation(context, displayName, result.Reason ?? string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailAutomation(context, displayName, ex.Message);
        }
    }

    private AutomationRunOutcome FailAutomation(IAutomationRunContext context, string displayName, string reason)
    {
        Notify(
            ForgeNotificationLevel.Error,
            new LocText("automations.run.failedTitle"),
            new LocText("automations.run.failedBody", [displayName, reason]),
            "automation-failed:" + context.Run.Id);
        return AutomationRunOutcome.Failed(reason);
    }

    private async Task<AutomationRunOutcome> RunScoutAsync(
        IAutomationRunContext context,
        AutomationDefinition definition,
        string displayName,
        CancellationToken ct)
    {
        try
        {
            var targetId = definition.TargetSessionId ?? context.Run.TargetSessionId;
            if (string.IsNullOrWhiteSpace(targetId))
            {
                return FailAutomation(context, displayName, Loc.Instance["automations.run.noTarget"]);
            }

            using var sessions = new SqliteSessionStore(dataDirectory);
            var session = await sessions.GetSessionAsync(targetId, ct).ConfigureAwait(false);
            if (session is null || session.Status != SessionStatus.Active || session.ParentSessionId is not null)
            {
                return FailAutomation(context, displayName, Loc.Instance["automations.run.noTarget"]);
            }

            await context.UpdateAsync(run => run with { TargetSessionId = session.Id }, ct).ConfigureAwait(false);
            var model = definition.Model is { } explicitModel
                ? PickModel(explicitModel)
                : PickModel(session.Model) ?? PickModel(null);
            if (model is null)
            {
                return FailAutomation(context, displayName, Loc.Instance["backend.automation.noProvider"]);
            }

            var backendService = GetBackend();
            await EnsureSessionVisibleAsync(backendService, session.Id, ct).ConfigureAwait(false);
            var thinking = definition.Model?.Thinking ?? session.Model?.Thinking ?? model.DefaultThinking;
            var result = await backendService.SpawnScoutAsync(
                    session,
                    model,
                    thinking,
                    definition.Prompt ?? string.Empty,
                    static _ => { },
                    definition.Model?.MaxOutputTokens ?? session.Model?.MaxOutputTokens,
                    ct)
                .ConfigureAwait(false);
            await context.UpdateAsync(
                    run => run with
                    {
                        SessionId = string.IsNullOrEmpty(result.ChildSessionId) ? null : result.ChildSessionId,
                        Usage = result.Usage,
                    },
                    ct)
                .ConfigureAwait(false);
            if (result.IsError)
            {
                return FailAutomation(context, displayName, result.Text);
            }

            Notify(
                ForgeNotificationLevel.Success,
                new LocText("backend.automation.runCompletedTitle"),
                new LocText("backend.automation.runCompletedBody", [displayName, session.Title]),
                "automation-done:" + context.Run.Id);
            return AutomationRunOutcome.Completed();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailAutomation(context, displayName, ex.Message);
        }
    }

    private ForgeConfiguredModel? PickModel(ModelSettings? requested)
    {
        var load = ForgeProviderConfigReader.Load(settingsPath, dataDirectory);
        if (requested is not null && !string.IsNullOrWhiteSpace(requested.Model))
        {
            for (var i = 0; i < load.Models.Count; i++)
            {
                var candidate = load.Models[i];
                if (!candidate.IsConfigured || !string.Equals(candidate.ModelId, requested.Model, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(requested.ProviderId) &&
                    !string.Equals(candidate.ProviderId, requested.ProviderId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return candidate;
            }

            // An explicit override is a contract: a missing model or provider is an error, never a silent fallback.
            return null;
        }

        if (load.Models.Count == 0)
        {
            return null;
        }

        if (load.DefaultModelIndex >= 0 && load.DefaultModelIndex < load.Models.Count &&
            load.Models[load.DefaultModelIndex].IsConfigured)
        {
            return load.Models[load.DefaultModelIndex];
        }

        for (var i = 0; i < load.Models.Count; i++)
        {
            if (load.Models[i].IsConfigured)
            {
                return load.Models[i];
            }
        }

        return null;
    }

    private async Task<SessionInfo?> CreateScratchSessionAsync(
        AutomationDefinition definition,
        string runId,
        string title,
        CancellationToken ct)
    {
        var defaults = ForgeAppPaths.Create(dataDirectory, string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory);
        Directory.CreateDirectory(defaults.GeneralWorkspaceDirectory);
        using var projects = new SqliteProjectRegistry(dataDirectory);
        var all = await projects.ListAsync(ct).ConfigureAwait(false);
        ProjectInfo? general = null;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Kind == ProjectKind.General)
            {
                general = all[i];
                break;
            }
        }

        general ??= await projects.AddAsync(defaults.GeneralWorkspaceDirectory, Loc.Instance["skills.root.regular"], ProjectKind.General, ct).ConfigureAwait(false);
        var scratch = ForgeBackendService.CreateGeneralScratchFolder(general.RootPath, title);
        using var sessions = new SqliteSessionStore(dataDirectory);
        return await sessions.CreateAsync(
                new SessionCreate(scratch, title)
                {
                    ProjectId = general.Id,
                    AutomationId = definition.Id,
                    AutomationRunId = runId,
                },
                ct)
            .ConfigureAwait(false);
    }

    private async Task<SessionInfo?> GetOrCreateForkSessionAsync(AutomationDefinition definition, string runId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.ProjectId) || runs is null)
        {
            return null;
        }

        var key = ForkStatePrefix + definition.Id;
        using var projects = new SqliteProjectRegistry(dataDirectory);
        using var sessions = new SqliteSessionStore(dataDirectory);
        var existingId = await runs.GetStateAsync(key, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existingId))
        {
            var existing = await sessions.GetSessionAsync(existingId, ct).ConfigureAwait(false);
            if (existing is { Status: SessionStatus.Active, ParentSessionId: null })
            {
                return existing;
            }
        }

        var all = await projects.ListAsync(ct).ConfigureAwait(false);
        ProjectInfo? project = null;
        for (var i = 0; i < all.Count; i++)
        {
            if (string.Equals(all[i].Id, definition.ProjectId, StringComparison.Ordinal))
            {
                project = all[i];
                break;
            }
        }

        if (project is null || project.Kind != ProjectKind.Repository)
        {
            return null;
        }

        var worktree = await worktrees.CreateAsync(project.RootPath, definition.Name, ct).ConfigureAwait(false);
        SessionInfo created;
        try
        {
            created = await sessions.CreateAsync(
                    new SessionCreate(worktree.Path, definition.Name)
                    {
                        ProjectId = project.Id,
                        WorktreePath = worktree.Path,
                        Branch = worktree.Branch,
                        AutomationId = definition.Id,
                        AutomationRunId = runId,
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            try
            {
                await worktrees.RemoveAsync(worktree.RepositoryRoot, worktree.Path, force: false, baseBranch: worktree.BaseCommit, ct: CancellationToken.None)
                    .ConfigureAwait(false);
                await worktrees.TryDeleteCreatedBranchAsync(worktree, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                ForgeLog.Warn("automation", "removing a failed automation worktree failed: " + cleanup.Message);
            }

            throw;
        }

        await runs.SetStateAsync(key, created.Id, ct).ConfigureAwait(false);
        return created;
    }

    private async Task<AutomationRunOutcome> RunModelCatalogRefreshAsync(IAutomationRunContext context, CancellationToken ct)
    {
        var mode = context.Run.Source switch
        {
            AutomationTriggerSource.Event => ForgeModelCatalogRefreshMode.Startup,
            AutomationTriggerSource.Manual => ForgeModelCatalogRefreshMode.Manual,
            _ => ForgeModelCatalogRefreshMode.Scheduled,
        };
        var result = await modelCatalogRefresh.RefreshAsync(mode, force: false, ct).ConfigureAwait(false);
        if (result.Outcome == ForgeModelCatalogRefreshOutcome.Failed)
        {
            return AutomationRunOutcome.Failed(
                Loc.Instance.Format("backend.automation.catalogUpdateFailed", result.Failure ?? string.Empty));
        }

        if (result.Outcome == ForgeModelCatalogRefreshOutcome.Skipped)
        {
            return AutomationRunOutcome.Skipped(
                modelCatalogRefresh.IsFromToday()
                    ? Loc.Instance["modelCatalog.skippedToday"]
                    : Loc.Instance["modelCatalog.updating"]);
        }

        if (result.Outcome == ForgeModelCatalogRefreshOutcome.Updated || result.ProviderLists > 0)
        {
            NotifyModelCatalogRefreshed();
        }

        var message = result.Outcome == ForgeModelCatalogRefreshOutcome.Updated
            ? Loc.Instance.Format(
                "backend.automation.catalogUpdated",
                result.ProviderCount.ToString(CultureInfo.InvariantCulture),
                result.ModelCount.ToString(CultureInfo.InvariantCulture))
            : Loc.Instance["modelCatalog.unchanged"];
        if (result.ProviderLists > 0)
        {
            message += Loc.Instance.Format("backend.automation.catalogRefreshed", result.ProviderLists.ToString(CultureInfo.InvariantCulture));
        }

        if (result.ProviderProblems is { Count: > 0 } problems)
        {
            message += Loc.Instance.Format(
                "backend.automation.catalogProblems",
                problems.Count.ToString(CultureInfo.InvariantCulture),
                problems[0]);
        }

        return AutomationRunOutcome.Completed(message);
    }

    private void NotifyModelCatalogRefreshed() => GetAttachedBackend()?.NotifyModelCatalogRefreshed();

    private async Task<AutomationRunOutcome> RunHousekeepingAsync(CancellationToken ct)
    {
        using var projects = new SqliteProjectRegistry(dataDirectory);
        var allProjects = await projects.ListAsync(ct).ConfigureAwait(false);
        var pruned = 0;
        for (var i = 0; i < allProjects.Count; i++)
        {
            var project = allProjects[i];
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            try
            {
                await worktrees.PruneAsync(project.RootPath, ct).ConfigureAwait(false);
                pruned++;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                ForgeLog.Warn("housekeeping", "prune failed for " + project.RootPath + ": " + ex.Message);
            }
        }

        using var catalog = new SqliteSessionStore(dataDirectory);
        var sessions = await catalog.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        var folders = 0;
        ProjectInfo? general = null;
        for (var i = 0; i < allProjects.Count; i++)
        {
            if (allProjects[i].Kind == ProjectKind.General)
            {
                general = allProjects[i];
                break;
            }
        }

        if (general is not null)
        {
            folders = await RemoveEmptyScratchAsync(catalog, general.RootPath, sessions, ct).ConfigureAwait(false);
        }

        var liveBackend = GetAttachedBackend();
        var sessionScratches = RemoveStaleSessionScratch(allProjects, sessions, liveBackend);
        var trimmed = runs is not null ? await runs.TrimAsync(RunsPerAutomation, RunsTotal, ct).ConfigureAwait(false) : 0;
        var archived = await ArchiveIdleAsync(catalog, sessions, liveBackend, ct).ConfigureAwait(false);
        var summary = Loc.Instance.Format(
            "backend.automation.cleanupSummary",
            pruned.ToString(CultureInfo.InvariantCulture),
            folders.ToString(CultureInfo.InvariantCulture),
            sessionScratches.ToString(CultureInfo.InvariantCulture),
            trimmed.ToString(CultureInfo.InvariantCulture),
            archived.ToString(CultureInfo.InvariantCulture));
        return AutomationRunOutcome.Completed(summary);
    }

    private static bool IsYoung(string folder, DateTimeOffset now)
    {
        var created = Directory.GetCreationTimeUtc(folder);
        var modified = Directory.GetLastWriteTimeUtc(folder);
        var newest = new DateTimeOffset(DateTime.SpecifyKind(created > modified ? created : modified, DateTimeKind.Utc));
        return now - newest < ScratchMinAge;
    }

    private static List<string> FindEmptyScratchFolders(string generalRoot, IReadOnlyList<SessionInfo> sessions, DateTimeOffset now)
    {
        var found = new List<string>();
        var scratchRoot = Path.Combine(generalRoot, "scratch");
        if (!Directory.Exists(scratchRoot))
        {
            return found;
        }

        var used = UsedPaths(sessions);
        foreach (var folder in Directory.EnumerateDirectories(scratchRoot))
        {
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (!used.Contains(full) && !IsYoung(full, now) && !Directory.EnumerateFileSystemEntries(full).Any())
                {
                    found.Add(full);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("housekeeping", "scratch folder kept: " + ex.Message);
            }
        }

        return found;
    }

    private static HashSet<string> UsedPaths(IReadOnlyList<SessionInfo> sessions)
    {
        var used = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            used.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessions[i].WorkspacePath)));
        }

        return used;
    }

    private static int DeleteUnusedFolders(List<string> candidates, IReadOnlyList<SessionInfo> sessions, DateTimeOffset now)
    {
        var used = UsedPaths(sessions);
        var removed = 0;
        foreach (var full in candidates)
        {
            try
            {
                if (used.Contains(full) || IsYoung(full, now) || Directory.EnumerateFileSystemEntries(full).Any())
                {
                    continue;
                }

                Directory.Delete(full, recursive: false);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("housekeeping", "scratch folder kept: " + ex.Message);
            }
        }

        return removed;
    }

    private static async Task<int> RemoveEmptyScratchAsync(
        SqliteSessionStore catalog,
        string generalRoot,
        IReadOnlyList<SessionInfo> sessions,
        CancellationToken ct)
    {
        var candidates = FindEmptyScratchFolders(generalRoot, sessions, TimeProvider.System.GetUtcNow());
        if (candidates.Count == 0)
        {
            return 0;
        }

        var fresh = await catalog.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        return DeleteUnusedFolders(candidates, fresh, TimeProvider.System.GetUtcNow());
    }

    private static IEnumerable<string> ScratchRoots(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<SessionInfo> sessions)
    {
        var roots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            roots.Add(project.RootPath);
            if (project.Kind != ProjectKind.General)
            {
                continue;
            }

            var scratch = Path.Combine(project.RootPath, "scratch");
            try
            {
                if (Directory.Exists(scratch))
                {
                    foreach (var child in Directory.GetDirectories(scratch))
                    {
                        roots.Add(child);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("housekeeping", "scratch folders unreadable: " + ex.Message);
            }
        }

        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            roots.Add(session.WorkspacePath);
            if (session.WorktreePath is { Length: > 0 } worktree)
            {
                roots.Add(worktree);
            }
        }

        foreach (var root in roots)
        {
            yield return Path.Combine(WorkspaceLayout.ContextPath(root), WorkspaceLayout.ScratchFolder);
        }
    }

    private static int RemoveStaleSessionScratch(
        IReadOnlyList<ProjectInfo> projects,
        IReadOnlyList<SessionInfo> sessions,
        ForgeBackendService? liveBackend)
    {
        // A folder is kept while its session - or any session below it - is open in the window or still has live work.
        var byId = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            byId[sessions[i].Id] = sessions[i];
        }

        var live = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (live.Contains(session.Id))
            {
                continue;
            }

            SessionInfo? current = session;
            for (var hops = 0; current is not null && hops <= 64; hops++)
            {
                if (liveBackend is not null &&
                    (liveBackend.HasLiveWork(current.Id) || liveBackend.IsSessionOpenInUi(current.Id)))
                {
                    live.Add(session.Id);
                    break;
                }

                current = current.ParentSessionId is { Length: > 0 } parent && byId.TryGetValue(parent, out var next)
                    ? next
                    : null;
            }
        }

        var now = TimeProvider.System.GetUtcNow();
        var removed = 0;
        foreach (var scratchRoot in ScratchRoots(projects, sessions))
        {
            if (!Directory.Exists(scratchRoot))
            {
                continue;
            }

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(scratchRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("housekeeping", "session scratch folders kept: " + ex.Message);
                continue;
            }

            foreach (var folder in folders)
            {
                var sessionId = Path.GetFileName(folder);
                if (!Guid.TryParseExact(sessionId, "N", out _) || live.Contains(sessionId))
                {
                    continue;
                }

                try
                {
                    if (IsYoung(folder, now) || !SessionScratch.Remove(folder))
                    {
                        continue;
                    }

                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("housekeeping", "session scratch folder kept: " + ex.Message);
                }
            }
        }

        return removed;
    }

    private async Task<HashSet<string>?> ReferencedForkSessionsAsync(CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (runs is null)
            {
                return ids;
            }

            var load = ForgeSettingsStore.LoadAutomationConfig(dataDirectory);
            if (load.Errors.Count > 0)
            {
                ForgeLog.Warn(
                    "housekeeping",
                    $"automation config could not be read fully ({load.Errors.Count} errors); keeping fork-referenced sessions");
                return null;
            }

            for (var i = 0; i < load.Config.Definitions.Count; i++)
            {
                var definition = load.Config.Definitions[i];
                var id = await runs.GetStateAsync(ForkStatePrefix + definition.Id, ct).ConfigureAwait(false);
                if (id is { Length: > 0 })
                {
                    ids.Add(id);
                }
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("housekeeping", "fork references unreadable: " + ex.Message);
            return null;
        }

        return ids;
    }

    private async Task<int> ArchiveIdleAsync(
        SqliteSessionStore catalog,
        IReadOnlyList<SessionInfo> sessions,
        ForgeBackendService? liveBackend,
        CancellationToken ct)
    {
        var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath);
        if (!prefs.IdleArchiveEnabled)
        {
            return 0;
        }

        var forks = await ReferencedForkSessionsAsync(ct).ConfigureAwait(false);
        if (forks is null)
        {
            return 0;
        }

        var cutoff = TimeProvider.System.GetUtcNow() - TimeSpan.FromDays(prefs.IdleArchiveDays);
        var archiveAll = string.Equals(prefs.IdleArchiveScope, "all", StringComparison.OrdinalIgnoreCase);
        List<string>? archivedIds = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session is not { Status: SessionStatus.Active, ParentSessionId: null } ||
                (!archiveAll && session.AutomationId is null) ||
                session.LastActiveAt > cutoff ||
                forks.Contains(session.Id) ||
                (liveBackend is not null &&
                 (liveBackend.HasLiveWork(session.Id) || liveBackend.IsSessionOpenInUi(session.Id))))
            {
                continue;
            }

            try
            {
                await catalog.SetStatusAsync(session.Id, SessionStatus.Archived, ct).ConfigureAwait(false);
                (archivedIds ??= []).Add(session.Id);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                ForgeLog.Warn("housekeeping", "archive of '" + session.Id + "' failed: " + ex.Message);
            }
        }

        if (archivedIds is not null)
        {
            if (liveBackend is not null)
            {
                try
                {
                    liveBackend.NotifySessionsArchivedExternally(archivedIds);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The archive itself already happened; a window cleanup failure must not fail the run.
                    ForgeLog.Warn("housekeeping", $"archive cleanup failed: {ex.Message}", ex);
                }
            }

            return archivedIds.Count;
        }

        return 0;
    }

    private static string DisplayName(AutomationDefinition definition) =>
        ForgeAutomationText.DisplayName(definition.Id, definition.Name);

    private async Task<string> ResolveSessionPromptSlotAsync(
        string? sessionId,
        string slotId,
        string fallback,
        CancellationToken ct)
    {
        string? workspace = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            using var sessions = new SqliteSessionStore(dataDirectory);
            workspace = (await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false))?.WorkspacePath;
        }

        return ForgeSettingsStore.ResolvePromptSlot(workspace, slotId, fallback);
    }

    private static async Task EnsureSessionVisibleAsync(
        ForgeBackendService backend,
        string sessionId,
        CancellationToken ct)
    {
        if (backend.AutomationSessionVisibility is not { } visibility)
        {
            return;
        }

        try
        {
            await visibility(sessionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("automation", $"ensuring session '{sessionId}' is visible failed: {exception.Message}", exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (schedulerCts is not null)
            {
                await schedulerCts.CancelAsync().ConfigureAwait(false);
            }

            foreach (var loop in new[] { schedulerTask, watchTask, ciWatchTask, catalogCatchUpTask })
            {
                if (loop is null)
                {
                    continue;
                }

                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("automation", "an automation loop stopped with an error: " + ex.Message, ex);
                }
            }

            schedulerCts?.Dispose();
            schedulerCts = null;
            schedulerTask = null;
            watchTask = null;
            ciWatchTask = null;
            catalogCatchUpTask = null;
            if (engine is not null)
            {
                engine.Changed -= OnEngineChanged;
                await engine.DisposeAsync().ConfigureAwait(false);
            }

            if (runs is not null)
            {
                await runs.DisposeAsync().ConfigureAwait(false);
            }

            probeHttp?.Dispose();
            probeHttp = null;
            quotaProbe = null;
            quotaSchedule = null;
            modelCatalogRefresh.Dispose();
            ForgeBackendService? ownedBackend;
            lock (attachedBackendGate)
            {
                ownedBackend = backend;
                backend = null;
                attachedBackend = null;
            }

            if (ownedBackend is not null)
            {
                await ownedBackend.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            startGate.Release();
            startGate.Dispose();
        }
    }

    private sealed class DefinitionStore(string dataDirectory) : IAutomationDefinitionStore
    {
        public Task<AutomationConfigLoad> LoadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ForgeSettingsStore.LoadAutomationConfig(dataDirectory));
        }

        public Task SaveAsync(AutomationConfig config, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var res = ForgeSettingsStore.SaveAutomationConfig(dataDirectory, config);
            if (!res.Ok)
            {
                throw new IOException(res.Message);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class DispatchRunner(ForgeAutomationRuntime runtime) : IAutomationRunner
    {
        public Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct) =>
            context.Definition.Action == AutomationAction.Remind
                ? runtime.RunReminderAsync(context.Definition, ct)
                : runtime.RunPromptAsync(context, ct);
    }

    private sealed class ModelCatalogRunner(ForgeAutomationRuntime runtime) : IAutomationRunner
    {
        public Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct) =>
            runtime.RunModelCatalogRefreshAsync(context, ct);
    }

    private sealed class HousekeepingRunnerImpl(ForgeAutomationRuntime runtime) : IAutomationRunner
    {
        public Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct) =>
            runtime.RunHousekeepingAsync(ct);
    }
}
