using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Core.Tools;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>One installed extension as the extensions settings section lists it.</summary>
internal sealed record ExtensionRow(InstalledPlugin Status, IReadOnlyList<string> ToolNames);

/// <summary>
/// What the settings section read from the plugin runtime: the registry rows and, when the read failed, the sentence that
/// says why. A failed read is never an empty successful answer.
/// </summary>
internal sealed record ExtensionSnapshot(IReadOnlyList<ExtensionRow> Rows, string? Problem)
{
    public bool IsAvailable => Problem is null;

    public static ExtensionSnapshot Unavailable(string problem) => new([], problem);
}

/// <summary>
/// The administration surface the extensions settings section drives: read the registry, enable/disable one plugin,
/// delete one, install a package. Nothing here reports failure as text - the view model turns the exception into its own
/// localized sentence.
/// </summary>
internal interface IExtensionsAdmin
{
    Task<ExtensionSnapshot> ReadAsync(CancellationToken ct);

    Task SetEnabledAsync(string pluginId, string version, bool enabled, CancellationToken ct);

    Task DeleteAsync(string pluginId, string version, CancellationToken ct);

    /// <summary>Installs an extracted package directory as the plugin's active version, switched on.</summary>
    Task InstallAsync(string sourceDir, CancellationToken ct);
}

/// <summary>
/// The app's implementation of Core's <see cref="IExtensionAuthoring"/> and the settings section's
/// <see cref="IExtensionsAdmin"/>: the only place that turns an agent's draft or an installed package into a live
/// extension. Installing is one step - the compiled package becomes the active version, switched on - and the user's
/// control is the plugin's switch and delete in the extensions settings.
/// <para>Runtime failures become model-facing text for the agent tools and exceptions for the UI.</para>
/// </summary>
internal sealed class ExtensionAuthoringService : IExtensionAuthoring, IExtensionsAdmin
{
    private readonly PluginRuntimeService runtime;
    private readonly Func<CancellationToken, Task> refreshTools;
    private readonly Action? changed;

    public ExtensionAuthoringService(
        PluginRuntimeService runtime,
        Func<CancellationToken, Task> refreshTools,
        Action? changed = null)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.refreshTools = refreshTools ?? throw new ArgumentNullException(nameof(refreshTools));
        this.changed = changed;
    }

    // ---------------------------------------------------------------- agent-facing (IExtensionAuthoring)

    public async Task<IReadOnlyList<ExtensionSummary>> ListAsync(CancellationToken ct)
    {
        try
        {
            var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
            var summaries = new List<ExtensionSummary>(installed.Count);
            foreach (var plugin in installed)
            {
                summaries.Add(new ExtensionSummary(
                    plugin.PluginId,
                    plugin.Version,
                    plugin.Enabled ? "Enabled" : "Disabled",
                    plugin.ToolNames,
                    plugin.Problem));
            }

            return summaries;
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            // The tool gets one row that says the registry is unknown, never an empty list that reads as "no extensions".
            return [new ExtensionSummary("-", "-", "Unavailable", [], Describe(exception))];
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
            if (string.Equals(plugin.PluginId, pluginId, StringComparison.Ordinal))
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

        PluginInstallResult result;
        try
        {
            result = await runtime.InstallSourceAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return Invalid("the draft was not installed: " + Describe(exception));
        }

        if (!result.Success || result.Installed is null)
        {
            var detail = result.Diagnostics.Count > 0
                ? JoinDiagnostics(result.Diagnostics)
                : result.ErrorText ?? "the plugin did not compile.";
            return Invalid("the draft did not compile: " + detail);
        }

        return await InstalledAsync(result.Installed).ConfigureAwait(false);
    }

    public async Task<string> DisableAsync(string id, string version, CancellationToken ct)
    {
        try
        {
            await SetEnabledCoreAsync(id, version, enabled: false, ct).ConfigureAwait(false);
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
            return $"uninstalled '{id}' {version}; the same id and version can be installed again.";
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return $"'{id}' {version} could not be deleted: {Describe(exception)}";
        }
    }

    // ---------------------------------------------------------------- extensions settings (IExtensionsAdmin)

    /// <summary>The settings section deletes by the active version and reports the exception itself.</summary>
    Task IExtensionsAdmin.DeleteAsync(string pluginId, string version, CancellationToken ct) =>
        DeleteCoreAsync(pluginId, version, ct);

    public async Task<ExtensionSnapshot> ReadAsync(CancellationToken ct)
    {
        try
        {
            var installed = await runtime.ListInstalledAsync(ct).ConfigureAwait(false);
            var rows = new List<ExtensionRow>(installed.Count);
            foreach (var plugin in installed)
            {
                rows.Add(new ExtensionRow(plugin, plugin.ToolNames));
            }

            return new ExtensionSnapshot(rows, null);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, ct))
        {
            return ExtensionSnapshot.Unavailable(Describe(exception));
        }
    }

    public Task SetEnabledAsync(string pluginId, string version, bool enabled, CancellationToken ct) =>
        SetEnabledCoreAsync(pluginId, version, enabled, ct);

    public async Task InstallAsync(string sourceDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        var result = await runtime.InstallPackageAsync(sourceDir, ct).ConfigureAwait(false);
        if (!result.Success || result.Installed is null)
        {
            throw new PluginRuntimeException(
                "install_failed",
                result.ErrorText ?? "The package could not be installed.");
        }

        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();
    }

    private async Task<ExtensionSubmitResult> InstalledAsync(InstalledPlugin installed)
    {
        await RefreshToolsAsync().ConfigureAwait(false);
        NotifyChanged();

        // ExtensionTool.Report formats the standard Installed line from draft + ToolNames and the switch; leave Message
        // empty so the confirmation is not repeated twice.
        return new ExtensionSubmitResult(
            ExtensionSubmitOutcome.Installed,
            string.Empty,
            installed.ToolNames,
            installed.Enabled);
    }

    private async Task SetEnabledCoreAsync(string pluginId, string version, bool enabled, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        await RequireActiveVersionAsync(pluginId, version, ct).ConfigureAwait(false);
        await runtime.SetEnabledAsync(pluginId, enabled, ct).ConfigureAwait(false);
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

    // ---------------------------------------------------------------- draft mapping

    /// <summary>Validates the draft into an install request; a permission name that does not parse makes the draft invalid.</summary>
    public static bool TryMap(ExtensionDraft draft, out PluginInstallRequest request, out string problem)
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

        request = new PluginInstallRequest
        {
            PluginId = draft.Id,
            Version = draft.Version,
            Source = source,
            Permissions = permissions,
            Dependencies = dependencies,
        };
        return true;
    }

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

    /// <summary>Model-facing text for a runtime failure.</summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            OperationCanceledException => "the plugin runtime cancelled the request",
            _ => exception.Message,
        };
    }
}
