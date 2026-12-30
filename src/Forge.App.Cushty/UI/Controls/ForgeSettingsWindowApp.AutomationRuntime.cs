using Forge.App.Cushty.Backend;
using Forge.Logging;

namespace Forge.UI.Cushty;

internal sealed partial class ForgeSettingsWindowApp
{
    private ForgeAutomationRuntime? _automationRuntime;
    private bool _ownsAutomationRuntime;

    private void StartAutomationScheduler()
    {
        // The shared runtime belongs to the workbench, which starts its scheduler only after the initial session list
        // has loaded; a settings window opened first must not start it early. A standalone host still owns its runtime.
        if (_sharedRuntime is not null || !CanPersist || string.IsNullOrWhiteSpace(DataDir))
        {
            return;
        }

        var runtime = EnsureAutomationRuntime();
        _ = StartAutomationSchedulerAsync(runtime);
    }

    private static async Task StartAutomationSchedulerAsync(ForgeAutomationRuntime runtime)
    {
        try
        {
            await runtime.StartSchedulerAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("automation", "the automation scheduler could not start: " + ex.Message, ex);
        }
    }

    private ForgeAutomationRuntime EnsureAutomationRuntime()
    {
        if (_automationRuntime is null)
        {
            if (!string.IsNullOrWhiteSpace(SettingsPath))
            {
                ForgeNotificationCenter.Current.ConfigureSettingsPath(SettingsPath);
            }

            if (_sharedRuntime is not null)
            {
                _automationRuntime = _sharedRuntime.EnsureAutomationRuntime();
                _ownsAutomationRuntime = false;
            }
            else
            {
                _automationRuntime = new ForgeAutomationRuntime(
                    DataDir,
                    SettingsPath,
                    WorkspaceDir,
                    ForgeNotificationCenter.Current);
                _ownsAutomationRuntime = true;
            }

            _automationRuntime.Changed += OnAutomationRuntimeChanged;
        }

        return _automationRuntime;
    }

    private void OnAutomationRuntimeChanged()
    {
        Post(RefreshAutomationRunsFromRuntimeCommand);
    }

    [Command]
    private void RefreshAutomationRunsFromRuntime()
    {
        if (_activeSectionKey == "automations" && _automationRuntime is not null)
        {
            _ = ReloadAutomationsAsync();
        }
    }

    private void DisposeAutomationRuntime()
    {
        var runtime = _automationRuntime;
        _automationRuntime = null;
        if (runtime is not null)
        {
            runtime.Changed -= OnAutomationRuntimeChanged;
            if (_ownsAutomationRuntime)
            {
                try
                {
                    Task.Run(async () => await runtime.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ForgeLog.Warn("automation", "disposing the automation runtime failed: " + ex.Message, ex);
                }
            }

            _ownsAutomationRuntime = false;
        }
    }
}
