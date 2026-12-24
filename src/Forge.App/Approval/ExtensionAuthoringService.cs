using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.Approval;
using Forge.Core.Tools;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>One installed extension as the extensions settings section lists it.</summary>
internal sealed record ExtensionRow(InstalledPlugin Status, IReadOnlyList<string> ToolNames, PluginOrigin Origin = PluginOrigin.Installed);

/// <summary>
/// What the settings section read from the plugin runtime: the registry rows, the staged drafts and, when the read
/// failed, the sentence that says why. A failed read is never an empty successful answer.
/// </summary>
internal sealed record ExtensionSnapshot(
    IReadOnlyList<ExtensionRow> Rows,
    IReadOnlyList<StagedPlugin> Pending,
    string? Problem)
{
    public bool IsAvailable => Problem is null;

    public static ExtensionSnapshot Unavailable(string problem) => new([], [], problem);
}

/// <summary>
/// The administration surface the extensions settings section drives: read the registry, enable/disable a version, delete
/// one, install a package. Nothing here reports failure as text - the view model turns the exception into its own
/// localized sentence.
/// </summary>
internal interface IExtensionsAdmin
{
    Task<ExtensionSnapshot> ReadAsync(CancellationToken ct);

    Task<StagedPlugin?> FindPendingAsync(string pluginId, CancellationToken ct);

    Task SetEnabledAsync(string pluginId, string version, bool enabled, CancellationToken ct);

    Task DeleteAsync(string pluginId, string version, CancellationToken ct);

    /// <summary>Installs an extracted package directory as a staged draft; the user still approves it on a card.</summary>
    Task InstallAsync(string sourceDir, CancellationToken ct);
}

/// <summary>
/// The app's implementation of Core's <see cref="IExtensionAuthoring"/>: the only place that can turn an agent's draft into
/// a live extension, and only through the user. <see cref="SubmitAsync"/> validates and stages the draft, puts an extension
/// approval card in the queue and waits; approving commits exactly the hashes the card showed, rejecting discards the
/// draft, cancelling withdraws the card and leaves the draft staged for the settings section. Packages installed from the
/// repository or a local zip are staged and put on the same approval card queue.
/// <para>What the settings section needs (the registry, enable/disable/delete, staged drafts) is also here. Runtime
/// failures become model-facing text for the agent tools and exceptions for the UI.</para>
/// </summary>
internal sealed class ExtensionAuthoringService : IExtensionAuthoring, IExtensionsAdmin
{
    private const string PendingStatus = "Pending";

    private readonly PluginRuntimeService runtime;
    private readonly Func<CancellationToken, Task> refreshTools;
    private readonly Action? changed;
    private readonly ApprovalQueue queue;
    private readonly ApprovalSessionDirectory sessions;
    private readonly INotifications? notifications;
    private readonly Lock gate = new();
    private readonly HashSet<string> inFlight = new(StringComparer.Ordinal);

    public ExtensionAuthoringService(
        PluginRuntimeService runtime,
        Func<CancellationToken, Task> refreshTools,
        ApprovalQueue queue,
        ApprovalSessionDirectory sessions,
        INotifications? notifications = null,
        Action? changed = null)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.refreshTools = refreshTools ?? throw new ArgumentNullException(nameof(refreshTools));
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.notifications = notifications;
        this.changed = changed;
    }

    // ---------------------------------------------------------------- agent-facing (IExtensionAuthoring)

    public async Task<IReadOnlyList<ExtensionSummary>> ListAsync(CancellationToken ct)
    {
        try
        {
            var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
            var pending = await runtime.ListPendingAsync(ct).ConfigureAwait(false);
            var pendingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var staged in pending)
            {
                pendingIds.Add(staged.PluginId);
            }

            var summaries = new List<ExtensionSummary>(installed.Count + pending.Count);
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var plugin in installed)
            {
                listed.Add(plugin.PluginId);
                summaries.Add(new ExtensionSummary(
                    plugin.PluginId,
                    plugin.Version,
                    plugin.Status.ToString(),
                    plugin.ToolNames,
                    pendingIds.Contains(plugin.PluginId),
                    plugin.IsRunnable ? null : plugin.StatusReason));
            }

            foreach (var staged in pending)
            {
                if (listed.Add(staged.PluginId))
                {
                    summaries.Add(new ExtensionSummary(staged.PluginId, staged.Version, PendingStatus, [], true));
                }
            }

            return summaries;
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            // The tool gets one row that says the registry is unknown, never an empty list that reads as "no extensions".
            return [new ExtensionSummary("-", "-", "Unavailable", [], false, Describe(exception))];
        }
    }

    public async Task<ExtensionSubmitResult> SubmitAsync(ExtensionDraft draft, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(context);

        if (!TryMap(draft, out var request, out var invalid))
        {
            return Invalid(invalid);
        }

        var pluginId = draft.Id;

        // The registry decides create vs update. An uninstalled id counts as absent: after a delete the same id and version
        // stay blocked, so a fresh version is submitted as a new extension.
        IReadOnlyList<InstalledPlugin> installed;
        try
        {
            installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return Invalid("the plugin registry could not be read: " + Describe(exception));
        }

        InstalledPlugin? existing = null;
        foreach (var plugin in installed)
        {
            if (string.Equals(plugin.PluginId, pluginId, StringComparison.Ordinal) &&
                plugin.Status != PluginStatus.Uninstalled)
            {
                existing = plugin;
                break;
            }
        }

        if (draft.IsUpdate && existing is null)
        {
            return Invalid(
                $"extension '{pluginId}' is not installed, so there is nothing to update; stage it with mode \"create\".");
        }

        if (!draft.IsUpdate && existing is not null)
        {
            return Invalid(
                $"extension '{pluginId}' already exists; stage the change with mode \"update\".");
        }

        lock (gate)
        {
            if (!inFlight.Add(pluginId))
            {
                return Invalid($"another submission for extension '{pluginId}' is already waiting for the user.");
            }
        }

        try
        {
            PluginStageResult stageResult;
            try
            {
                stageResult = await runtime.StageSourceAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsCallerCancellation(exception, ct))
            {
                return Invalid("the draft could not be staged: " + Describe(exception));
            }

            if (!stageResult.Success || stageResult.Staged is null)
            {
                var detail = stageResult.Diagnostics.Count > 0
                    ? JoinDiagnostics(stageResult.Diagnostics)
                    : stageResult.ErrorText ?? "the plugin did not compile.";
                return Invalid("the draft was not staged: " + detail);
            }

            var staged = stageResult.Staged;
            NotifyChanged();
            var card = new ExtensionApprovalCardViewModel(
                staged,
                context.SessionId,
                sessions.TitleOf(context.SessionId),
                fromPreviousRun: false,
                existing?.Version);

            // A card for the same plugin (typically one restored at startup) is superseded by this newer draft; it must not
            // discard the draft this submission just staged.
            if (await queue.FindAsync(card.Id).ConfigureAwait(false) is { } existingCard)
            {
                await queue
                    .WithdrawAsync(existingCard, new ApprovalCardOutcome(ApprovalCardDecision.Superseded))
                    .ConfigureAwait(false);
            }

            bool enqueued;
            try
            {
                enqueued = await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
            }
            catch
            {
                card.Dispose();
                throw;
            }

            if (!enqueued)
            {
                card.Dispose();
                return Invalid($"another approval for extension '{pluginId}' is already on screen.");
            }

            notifications?.Notify(
                NotificationLevel.Warning,
                NotificationsStrings.NotificationsTitleApprovalText(),
                NotificationsStrings.NotificationsBodyApprovalText(sessions.TitleOf(context.SessionId), pluginId),
                "approval:" + card.Id,
                sound: true);
            try
            {
                var outcome = await card.Decision.WaitAsync(ct).ConfigureAwait(false);
                return outcome.Decision switch
                {
                    ApprovalCardDecision.Allow => await CommitAsync(staged).ConfigureAwait(false),
                    ApprovalCardDecision.Deny => await DiscardAsync(staged).ConfigureAwait(false),
                    ApprovalCardDecision.Withdrawn => Withdrawn(staged),
                    _ => Invalid("the approval card was replaced by a newer draft before the user decided; the newer draft is staged."),
                };
            }
            finally
            {
                // Cancellation lands here too: the card leaves the queue but the staged draft stays for the settings
                // section, and the caller sees the OperationCanceledException.
                await queue.WithdrawAsync(card).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (gate)
            {
                inFlight.Remove(pluginId);
            }
        }
    }

    public async Task<string> DisableAsync(string id, string version, CancellationToken ct)
    {
        try
        {
            await DisableCoreAsync(id, version, ct).ConfigureAwait(false);
            return $"disabled '{id}' {version}; its tools are no longer registered.";
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return $"'{id}' {version} could not be disabled: {Describe(exception)}";
        }
    }

    public async Task<string> DeleteAsync(string id, string version, CancellationToken ct)
    {
        try
        {
            await DeleteCoreAsync(id, version, ct).ConfigureAwait(false);
            return $"uninstalled '{id}' {version}. The same id and version stay blocked, so a new version number is needed.";
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return $"'{id}' {version} could not be deleted: {Describe(exception)}";
        }
    }

    // ---------------------------------------------------------------- extensions settings (IExtensionsAdmin)

    public async Task<ExtensionSnapshot> ReadAsync(CancellationToken ct)
    {
        try
        {
            var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
            var pending = await runtime.ListPendingAsync(ct).ConfigureAwait(false);
            var origins = await ReadOriginsAsync(ct).ConfigureAwait(false);
            var rows = new List<ExtensionRow>(installed.Count);
            foreach (var plugin in installed)
            {
                rows.Add(new ExtensionRow(
                    plugin,
                    plugin.ToolNames,
                    origins.TryGetValue((plugin.PluginId, plugin.Version), out var origin)
                        ? origin
                        : PluginOrigin.Installed));
            }

            return new ExtensionSnapshot(rows, pending, null);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return ExtensionSnapshot.Unavailable(Describe(exception));
        }
    }

    public async Task<StagedPlugin?> FindPendingAsync(string pluginId, CancellationToken ct)
    {
        var pending = await runtime.ListPendingAsync(ct).ConfigureAwait(false);
        foreach (var staged in pending)
        {
            if (string.Equals(staged.PluginId, pluginId, StringComparison.Ordinal))
            {
                return staged;
            }
        }

        return null;
    }

    public Task SetEnabledAsync(string pluginId, string version, bool enabled, CancellationToken ct) =>
        enabled ? EnableCoreAsync(pluginId, version, ct) : DisableCoreAsync(pluginId, version, ct);

    public async Task InstallAsync(string sourceDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        var result = await runtime.InstallPackageAsync(sourceDir, ct).ConfigureAwait(false);
        if (!result.Success || result.Staged is null)
        {
            throw new PluginRuntimeException(
                "install_failed",
                result.ErrorText ?? "The package could not be installed.");
        }

        var staged = result.Staged;
        try
        {
            var liveVersion = await FindInstalledVersionAsync(staged.PluginId, ct).ConfigureAwait(false);
            await EnqueueInstallCardAsync(staged, liveVersion, ct).ConfigureAwait(false);
        }
        finally
        {
            NotifyChanged();
        }
    }

    /// <summary>Puts a freshly staged repository/local package on screen as an approval card.</summary>
    private async Task EnqueueInstallCardAsync(StagedPlugin staged, string? liveVersion, CancellationToken ct)
    {
        var card = new ExtensionApprovalCardViewModel(
            staged,
            sessionId: string.Empty,
            sessionTitle: string.Empty,
            fromPreviousRun: false,
            liveVersion);

        // A draft staged through the repository or local zip replaces any card already waiting for the same plugin;
        // the older card's hashes would no longer match the staged bytes.
        if (await queue.FindAsync(card.Id).ConfigureAwait(false) is { } existingCard)
        {
            await queue
                .WithdrawAsync(existingCard, new ApprovalCardOutcome(ApprovalCardDecision.Superseded))
                .ConfigureAwait(false);
        }

        bool enqueued;
        try
        {
            enqueued = await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
        }
        catch
        {
            card.Dispose();
            throw;
        }

        if (!enqueued)
        {
            card.Dispose();
            throw new PluginRuntimeException(
                "install_failed",
                $"another approval for extension '{staged.PluginId}' is already on screen.");
        }

        notifications?.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleApprovalText(),
            NotificationsStrings.NotificationsBodyApprovalRestoredText(staged.PluginId),
            "approval:" + card.Id,
            sound: true);
        _ = CompleteQueuedCardAsync(card);
    }

    Task IExtensionsAdmin.DeleteAsync(string pluginId, string version, CancellationToken ct) =>
        DeleteCoreAsync(pluginId, version, ct);

    // ---------------------------------------------------------------- restored drafts

    /// <summary>
    /// Re-queues the drafts the runtime still has staged after a restart as "submitted before the restart" cards. They block
    /// no agent: approving commits exactly the shown hashes and rejecting discards the draft, both on a pool task.
    /// </summary>
    public async Task RestorePendingAsync(CancellationToken ct)
    {
        IReadOnlyList<StagedPlugin> pending;
        try
        {
            pending = await runtime.ListPendingAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            AppLogs.Approval.ZLogWarning($"staged extensions could not be read: {Describe(exception)}");
            return;
        }

        if (pending.Count == 0)
        {
            return;
        }

        IReadOnlyList<InstalledPlugin> installed;
        try
        {
            installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            AppLogs.Approval.ZLogWarning($"staged extensions could not be read: {Describe(exception)}");
            return;
        }

        var liveVersions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plugin in installed)
        {
            liveVersions[plugin.PluginId] = plugin.Version;
        }

        foreach (var staged in pending)
        {
            liveVersions.TryGetValue(staged.PluginId, out var liveVersion);
            await EnqueueRestoredCardAsync(staged, liveVersion, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Puts one staged draft on screen as a restored card; false when it is already queued or being submitted.</summary>
    public async Task<bool> EnqueueRestoredCardAsync(StagedPlugin staged, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var liveVersion = await FindInstalledVersionAsync(staged.PluginId, ct).ConfigureAwait(false);
        return await EnqueueRestoredCardAsync(staged, liveVersion, ct).ConfigureAwait(false);
    }

    private async Task<bool> EnqueueRestoredCardAsync(StagedPlugin staged, string? liveVersion, CancellationToken ct)
    {
        var cardId = "extension:" + staged.PluginId;
        if (await queue.ContainsAsync(cardId).ConfigureAwait(false))
        {
            return false;
        }

        lock (gate)
        {
            if (inFlight.Contains(staged.PluginId))
            {
                return false;
            }
        }

        var card = new ExtensionApprovalCardViewModel(
            staged,
            sessionId: string.Empty,
            sessionTitle: string.Empty,
            fromPreviousRun: true,
            liveVersion);
        bool enqueued;
        try
        {
            enqueued = await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
        }
        catch
        {
            card.Dispose();
            throw;
        }

        if (!enqueued)
        {
            card.Dispose();
            return false;
        }

        notifications?.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleApprovalText(),
            NotificationsStrings.NotificationsBodyApprovalRestoredText(staged.PluginId),
            "approval:" + card.Id,
            sound: true);
        _ = CompleteQueuedCardAsync(card);
        return true;
    }

    private async Task<string?> FindInstalledVersionAsync(string pluginId, CancellationToken ct)
    {
        try
        {
            var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
            foreach (var plugin in installed)
            {
                if (string.Equals(plugin.PluginId, pluginId, StringComparison.Ordinal))
                {
                    return plugin.Version;
                }
            }
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            AppLogs.Approval.ZLogWarning($"the installed version of '{pluginId}' could not be read: {Describe(exception)}");
        }

        return null;
    }

    /// <summary>Refuses a lifecycle action whose version does not match the active installed version.</summary>
    private async Task RequireActiveVersionAsync(string pluginId, string version, CancellationToken ct)
    {
        var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
        InstalledPlugin? active = null;
        foreach (var plugin in installed)
        {
            if (string.Equals(plugin.PluginId, pluginId, StringComparison.Ordinal))
            {
                active = plugin;
                break;
            }
        }

        if (active is null)
        {
            throw new PluginRuntimeException("unknown_plugin", $"No plugin '{pluginId}' is installed.");
        }

        if (!string.Equals(active.Version, version, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(
                "version_mismatch",
                $"Plugin '{pluginId}' is installed at version '{active.Version}', not '{version}'.");
        }
    }

    /// <summary>Number of submissions currently waiting for the user.</summary>
    internal int SubmissionsInFlight
    {
        get
        {
            lock (gate)
            {
                return inFlight.Count;
            }
        }
    }

    // ---------------------------------------------------------------- core steps

    /// <summary>Validates the draft into a stage request; a permission name that does not parse makes the draft invalid.</summary>
    public static bool TryMap(ExtensionDraft draft, out PluginStageRequest request, out string problem)
    {
        ArgumentNullException.ThrowIfNull(draft);
        request = null!;
        problem = string.Empty;

        if (string.IsNullOrWhiteSpace(draft.Id))
        {
            problem = "the extension id is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(draft.Version))
        {
            problem = "the extension version is empty.";
            return false;
        }

        if (!string.Equals(draft.Kind, ExtensionDraftKinds.Plugin, StringComparison.Ordinal))
        {
            problem = $"'{draft.Kind}' is not a supported extension kind; use '{ExtensionDraftKinds.Plugin}'.";
            return false;
        }

        var permissions = new List<WorkerPermissionSpec>(draft.Permissions.Count);
        foreach (var permission in draft.Permissions)
        {
            if (!TryPermissionKind(permission.Kind, out var kind))
            {
                problem =
                    $"'{permission.Kind}' is not a known permission; use one of " +
                    "ReadFile, WriteFile, ExecuteCommand, Network, Database.";
                return false;
            }

            string? scope = null;
            if (permission.Scope is not null)
            {
                scope = permission.Scope.Trim();
                if (scope.Length == 0)
                {
                    problem = $"the scope of permission '{permission.Kind}' must not be empty.";
                    return false;
                }
            }

            permissions.Add(new WorkerPermissionSpec { Kind = kind, Scope = scope });
        }

        var dependencies = new List<PluginDependencySpec>(draft.Dependencies.Count);
        foreach (var dependency in draft.Dependencies)
        {
            if (string.IsNullOrWhiteSpace(dependency.Name))
            {
                problem = "a dependency has no name.";
                return false;
            }

            dependencies.Add(new PluginDependencySpec
            {
                Name = dependency.Name.Trim(),
                Version = dependency.Version?.Trim() ?? string.Empty,
            });
        }

        var sources = new List<string>(2);
        foreach (var file in draft.Files)
        {
            if (file.Key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                sources.Add(file.Key);
            }
        }

        if (sources.Count != 1)
        {
            problem = $"a plugin draft needs exactly one .cs source file in 'files', found {sources.Count}.";
            return false;
        }

        if (draft.Files.Count != 1)
        {
            problem = "a plugin draft must contain only its single .cs source file.";
            return false;
        }

        var source = draft.Files[sources[0]];
        if (string.IsNullOrWhiteSpace(source))
        {
            problem = $"the source file '{sources[0]}' is empty.";
            return false;
        }

        request = new PluginStageRequest
        {
            PluginId = draft.Id,
            Version = draft.Version,
            Source = source,
            Permissions = permissions,
            Dependencies = dependencies,
        };
        return true;
    }

    /// <summary>Commits exactly the hashes the card showed; the approval is for this content, not for the plugin's name.</summary>
    private async Task<ExtensionSubmitResult> CommitAsync(StagedPlugin staged)
    {
        InstalledPlugin committed;
        try
        {
            committed = await runtime
                .CommitAsync(
                    new PluginCommitRequest
                    {
                        PluginId = staged.PluginId,
                        Version = staged.Version,
                        SourceHash = staged.SourceHash,
                        AssemblySha256 = staged.AssemblySha256,
                        DependencyHash = staged.DependencyHash,
                        SdkVersion = staged.SdkVersion,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Invalid("the user approved, but the extension could not be committed: " + Describe(exception));
        }

        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();

        // ExtensionTool.Report formats the standard Approved line from draft + ToolNames; leave Message empty
        // so the confirmation is not repeated twice.
        return new ExtensionSubmitResult(
            ExtensionSubmitOutcome.Approved,
            string.Empty,
            committed.ToolNames);
    }

    /// <summary>Drops the staged draft; the live version (if any) is untouched.</summary>
    private async Task<ExtensionSubmitResult> DiscardAsync(StagedPlugin staged)
    {
        try
        {
            await runtime.DiscardStagedAsync(staged.PluginId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new ExtensionSubmitResult(
                ExtensionSubmitOutcome.Rejected,
                $"the user rejected '{staged.PluginId}' {staged.Version}; dropping the staged draft failed ({Describe(exception)}), " +
                "so it is still staged and can be handled in the extensions settings.",
                []);
        }

        NotifyChanged();
        return new ExtensionSubmitResult(
            ExtensionSubmitOutcome.Rejected,
            string.Empty,
            []);
    }

    private async Task CompleteQueuedCardAsync(ExtensionApprovalCardViewModel card)
    {
        try
        {
            var outcome = await card.Decision.ConfigureAwait(false);
            if (outcome.IsUndecided)
            {
                // A newer submission replaced the staged draft, or the card was withdrawn without a decision (shutdown,
                // release): acting on it would discard a draft nobody rejected.
                return;
            }

            if (outcome.IsAllowed)
            {
                var result = await CommitAsync(card.Staged).ConfigureAwait(false);
                if (result.Outcome != ExtensionSubmitOutcome.Approved)
                {
                    AppLogs.Approval.ZLogWarning($"approving '{card.Staged.PluginId}' {card.Staged.Version} failed: {result.Message}");
                }
            }
            else
            {
                var result = await DiscardAsync(card.Staged).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    AppLogs.Approval.ZLogWarning($"rejecting '{card.Staged.PluginId}' {card.Staged.Version} failed: {result.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"an extension approval card failed: {exception.Message}");
        }
        finally
        {
            try
            {
                await queue.WithdrawAsync(card).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Approval.ZLogWarning($"an extension approval card could not be withdrawn: {exception.Message}");
            }
        }
    }

    private async Task EnableCoreAsync(string pluginId, string version, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        await RequireActiveVersionAsync(pluginId, version, ct).ConfigureAwait(false);
        await runtime.EnablePluginAsync(pluginId, ct).ConfigureAwait(false);
        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();
    }

    private async Task DisableCoreAsync(string pluginId, string version, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        await RequireActiveVersionAsync(pluginId, version, ct).ConfigureAwait(false);
        await runtime.DisablePluginAsync(pluginId, ct).ConfigureAwait(false);
        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();
    }

    private async Task DeleteCoreAsync(string pluginId, string version, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        await RequireActiveVersionAsync(pluginId, version, ct).ConfigureAwait(false);
        await runtime.DeletePluginAsync(pluginId, ct).ConfigureAwait(false);
        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();
    }

    private async Task RefreshToolsAsync()
    {
        try
        {
            await refreshTools(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"the plugin tool surface could not be refreshed: {exception.Message}");
        }
    }

    private void NotifyChanged()
    {
        try
        {
            changed?.Invoke();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"an extensions subscriber failed: {exception.Message}");
        }
    }

    /// <summary>Reads the persisted origin of each approval record over a read-only connection.</summary>
    private async Task<IReadOnlyDictionary<(string PluginId, string Version), PluginOrigin>> ReadOriginsAsync(CancellationToken ct)
    {
        try
        {
            var records = await ApprovalStore.ListReadOnlyAsync(
                    Path.Combine(runtime.DataDirectory, ApprovalStore.FileName),
                    ct)
                .ConfigureAwait(false);
            var origins = new Dictionary<(string, string), PluginOrigin>();
            foreach (var record in records)
            {
                origins[(record.PluginId, record.Version)] = record.Origin;
            }

            return origins;
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidDataException
            or IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Approval.ZLogWarning($"the plugin origins could not be read: {exception.Message}");
            return new Dictionary<(string, string), PluginOrigin>();
        }
    }

    /// <summary>
    /// The card went away without a user decision (session released, app closing). The draft is deliberately kept: it
    /// reappears as a "submitted before restart" card, so the agent must not report a rejection.
    /// </summary>
    private static ExtensionSubmitResult Withdrawn(StagedPlugin staged) =>
        new(
            ExtensionSubmitOutcome.Withdrawn,
            $"the approval for '{staged.PluginId}' {staged.Version} was withdrawn before the user decided (the session closed or " +
            "the app is shutting down). This is not a rejection: the draft is kept pending and the user can still approve or " +
            "reject it from the extensions settings; do not resubmit it.",
            []);

    private static ExtensionSubmitResult Invalid(string problem) =>
        new(ExtensionSubmitOutcome.Invalid, problem, []);

    private static bool TryPermissionKind(string? name, out int kind)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "readfile":
                kind = 0;
                return true;
            case "writefile":
                kind = 1;
                return true;
            case "executecommand":
                kind = 2;
                return true;
            case "network":
                kind = 3;
                return true;
            case "database":
                kind = 4;
                return true;
            default:
                kind = -1;
                return false;
        }
    }

    private static string JoinDiagnostics(IReadOnlyList<WorkerDiagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(FormatDiagnostic));

    private static string FormatDiagnostic(WorkerDiagnostic diagnostic)
    {
        var location = diagnostic.Line > 0
            ? $" ({diagnostic.Line}:{diagnostic.Column})"
            : string.Empty;
        return diagnostic.Severity + " " + diagnostic.Code + location + ": " + diagnostic.Message;
    }

    private static bool IsCallerCancellation(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>Model-facing text for a runtime failure; the runtime's error code keeps its documented meaning.</summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            PluginRuntimeException runtimeException => runtimeException.Code switch
            {
                "approval_mismatch" =>
                    "the staged files no longer match what the approval card showed, so nothing was applied; submit the draft again",
                "plugin_blocked" =>
                    "the plugin runtime refuses this extension id and version (a deleted version stays blocked); submit a new version number",
                "worker_missing" => runtimeException.Message,
                _ => runtimeException.Message,
            },
            OperationCanceledException => "the plugin runtime cancelled the request",
            _ => exception.Message,
        };
    }
}
