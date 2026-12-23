using Forge.App.Preferences;

namespace Forge.App.ViewModels;

/// <summary>
/// The window's setup prompt slot: the startup provider reminder (shown on every start while no provider is configured) and
/// the on-demand required-environment prompt raised when a Git-dependent action is used without Git. There is no step wizard
/// and no "seen" record: the provider card appears whenever the catalogue is empty at start, and every other prompt is
/// driven by the action the user is actually taking.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private object? setupPrompt;

    public object? SetupPrompt
    {
        get => setupPrompt;
        private set => Set(ref setupPrompt, value);
    }

    /// <summary>
    /// Whether the window created by the real application asks for the startup provider prompt on start. Left off by every
    /// headless host that builds its own window, so those tests keep an unobstructed workbench.
    /// </summary>
    public bool ShowProviderPromptOnStartup { get; set; }

    /// <summary>
    /// Shows the startup provider prompt when no provider is configured. Runs on every start, not only the first one: the
    /// card follows the live catalogue, so connecting a provider in the settings window flips it to ready without a restart.
    /// Called once by the window after initialization.
    /// </summary>
    internal void ShowProviderPromptIfNeeded()
    {
        if (composition.Providers.IsConfigured)
        {
            return;
        }

        if (SetupPrompt is SetupPromptViewModel { Kind: SetupPromptKind.Provider })
        {
            return;
        }

        ShowSetupPrompt(new SetupPromptViewModel(composition.Providers, composition.Prerequisites, SetupPromptKind.Provider));
    }

    /// <summary>A session asked for the provider prompt because the user tried to send without a provider.</summary>
    private void OnProviderPromptRequested()
    {
        if (!disposed)
        {
            ShowProviderPromptIfNeeded();
        }
    }

    /// <summary>
    /// Checks the required prerequisites before an action that needs Git: refreshes the probe, and when a blocking item is
    /// missing raises the on-demand prompt and answers false so the action stops. Only required (blocking) items are listed
    /// by the prompt; recommended and optional items stay on the settings page.
    /// </summary>
    internal async Task<bool> EnsureRequiredEnvironmentAsync(CancellationToken ct)
    {
        var report = composition.Prerequisites.Current;
        if (report.Items.Count == 0 || report.HasBlocking)
        {
            await composition.Prerequisites.Refresh().ConfigureAwait(true);
            report = composition.Prerequisites.Current;
        }

        if (!report.HasBlocking)
        {
            return true;
        }

        ShowSetupPrompt(new SetupPromptViewModel(composition.Providers, composition.Prerequisites, SetupPromptKind.RequiredEnvironment));
        return false;
    }

    private void ShowSetupPrompt(SetupPromptViewModel model)
    {
        if (SetupPrompt is SetupPromptViewModel previous)
        {
            previous.Dispose();
        }

        // The provider prompt opens the provider settings section; the required-environment prompt opens runtime environment.
        model.OpenSettingsRequested += (_, _) => OpenSettingsSection(
            model.Kind == SetupPromptKind.Provider ? SettingsSectionIds.Provider : SettingsSectionIds.Environment);
        model.DismissRequested += (_, _) => CloseSetupPrompt(model);
        SetupPrompt = model;
    }

    private void CloseSetupPrompt(SetupPromptViewModel model)
    {
        if (!ReferenceEquals(SetupPrompt, model))
        {
            return;
        }

        SetupPrompt = null;
        model.Dispose();
    }

    /// <summary>Drops the prompt, if one is open, without treating it as a decision; called when the window is disposed.</summary>
    private void CloseSetupPrompt()
    {
        if (SetupPrompt is SetupPromptViewModel model)
        {
            SetupPrompt = null;
            model.Dispose();
        }
    }
}
