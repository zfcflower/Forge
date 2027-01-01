using CushtyUI;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly List<ForgeEditableProvider> _editableProviders = [];

    private enum AddProjectSourceMode
    {
        ExistingFolder = 0,
        CloneRepository = 1,
        CreateNew = 2,
    }

    internal int EditableProviderCountForTest => _editableProviders.Count;

    private void LoadPersistedThemePreference()
    {
        if (_backend is null)
        {
            return;
        }

        var prefs = ForgeSettingsStore.LoadPreferences(_backend.Paths.SettingsPath);
        if (prefs.ThemeMode is { } themeMode)
        {
            // "Follow the system" is a stored choice, not a resolved colour: ask the OS, the same way the settings
            // window does, or the main window comes up light while the settings window is dark.
            _isDark = ForgeTheme.ResolveIsDark(themeMode, _isDark);
            Theme = _isDark ? ForgeTheme.Dark : ForgeTheme.Light;
        }

        var wbSettings = ForgeSettingsStore.LoadWorkbenchSettings(_backend.Paths.SettingsPath);
        if (!string.IsNullOrWhiteSpace(wbSettings.VerificationPolicy))
        {
            _verificationPolicy = wbSettings.VerificationPolicy;
        }

        RefreshTerminalPreferencesFromSettings();
        RefreshGitTooltipPreferences();
    }

    private void PersistThemePreferenceIfLive()
    {
        if (_backend is null)
        {
            return;
        }

        var settingsPath = _backend.Paths.SettingsPath;
        var dark = _isDark;
        _ = Task.Run(() => ForgeSettingsStore.SaveThemePreference(settingsPath, dark));
    }

    private void ReloadLiveProviders()
    {
        if (_backend is null)
        {
            return;
        }

        var previousModel = GetSelectedModelId();
        var previousProvider = GetComposerSelectedProviderId();
        var previousEffort = _selectedThinkingEffort;
        _backend.ClearAgentHostCache();
        var providerResult = _backend.LoadProviders();
        lock (_configuredModelsLock)
        {
            _configuredModels.Clear();
            _configuredModels.AddRange(providerResult.Models);
        }

        if (_configuredModels.Count > 0)
        {
            _selectedModelIndex = Math.Clamp(providerResult.DefaultModelIndex, 0, _configuredModels.Count - 1);
        }
        else
        {
            _selectedModelIndex = 0;
        }

        RefreshComposerModelGroupsAndPins();
        var restored = !string.IsNullOrWhiteSpace(previousModel) &&
            RestoreComposerModelSelection(previousModel, previousProvider, previousEffort);
        if (!restored)
        {
            RefreshEffortOptionsForSelectedModel();
        }
    }

    private void RefreshEditableProviders()
    {
        _editableProviders.Clear();
        if (_backend is not null)
        {
            _editableProviders.AddRange(ForgeSettingsStore.ListEditableProviders(
                _backend.Paths.SettingsPath,
                _backend.Paths.UserDataDirectory));
        }
    }

    [Command]
    private void ArchiveActiveSession()
    {
        SidebarNode? target = null;
        if (_activeLiveSession is { } active)
        {
            target = FindSidebarNodeBySessionId(active.Id);
        }

        if (target is null)
        {
            _statusMessage = "当前没有可归档的活动会话";
            return;
        }

        ActionArchiveSession(target);
    }

    // ─── Modals Rendering (Resources, Add Project, Rename Session) ─────────
    private void RenderPhase33Modals(Ui<Command> ui, ForgePalette p)
    {
        RenderResourceInspectorModal(ui, p);
        RenderComposerComposerImagePreviewModal(ui, p);
        RenderAddProjectFlow(ui, p);
        RenderDirtyGuardDialog(ui, p);
    }
}
