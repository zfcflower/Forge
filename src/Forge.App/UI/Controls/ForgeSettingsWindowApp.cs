using System.Globalization;
using System.Runtime.InteropServices;
using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

/// <summary>
/// Callback bridge connecting the independent native Settings Window (<see cref="ForgeSettingsWindowApp"/>)
/// back to the main workbench window (all windows run on CushtyUI's single app thread).
/// </summary>
internal interface IForgeSettingsWindowHost
{
    bool IsDarkTheme { get; }
    string SettingsFilePath { get; }
    string DataDirectory { get; }
    string WorkspaceDirectory { get; }
    string VerificationPolicy { get; }
    IReadOnlyList<ForgeEditableProvider> EditableProviders { get; }

    void OnSettingsThemeChanged(int themeMode); // 0 = Light, 1 = Dark, 2 = System
    void OnSettingsVerificationPolicyChanged(string policy);
    void OnSettingsPreferencesChanged(Forge.App.Backend.ForgePreferencesSnapshot preferences);
    void OnSettingsWindowClosed();
    void OnSettingsRefreshRequested();
}

/// <summary>
/// Optional shell actions the settings window can delegate to its host: opening a project file in the built-in editor
/// and running a sign-in program in a terminal tab of the active session. A host without them keeps the settings text
/// fallback and hides the terminal sign-in action.
/// </summary>
internal interface IForgeSettingsShellHost
{
    bool OpenInEditor(string fullPath);

    bool RunInTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string>? environment,
        Action? onExited);
}

/// <summary>
/// Optional app-lifetime services owned by the main workbench. A settings window opened over that host borrows the
/// same MCP/plugin/prerequisite/update services instead of creating a second private set; the host keeps ownership.
/// </summary>
internal interface IForgeSettingsRuntimeHost
{
    ForgeAppRuntime? Runtime { get; }
}

/// <summary>
/// Optional workbench action used by the automations page to jump to the session an automation run created or attached to.
/// </summary>
internal interface IForgeSettingsSessionHost
{
    bool OpenSession(string sessionId);
}

/// <summary>
/// Independent native Settings Window aligned with the Forge settings design
/// (20 sections across 5 groups, full <c>settings.json</c> / <c>mcp.json</c> / <c>automations.json</c> /
/// <c>prompts/</c> persistence, and zero per-frame heap allocations).
/// </summary>
internal sealed partial class ForgeSettingsWindowApp : CushtyUI.App, IDisposable
{
    private readonly record struct SettingsNavItem(string Key, string LabelKey, VectorPath Icon);
    private readonly record struct SettingsNavGroup(string Key, string TitleKey, SettingsNavItem[] Items);

    private static readonly string DotNetVersionText = Environment.Version.ToString();
    private static readonly string AppVersionText = typeof(ForgeSettingsWindowApp).Assembly.GetName().Version?.ToString(2) ?? "0.10";

    private static readonly SettingsNavGroup[] NavGroups =
    [
        new("interface", "settings.group.interface",
        [
            new("appearance", "appearance.section", ForgeIcons.Color),
            new("editor", "editor.settings.title", ForgeIcons.Edit),
            new("terminal", "settings.section.terminal", ForgeIcons.Terminal),
            new("keymap", "keymap.settings.title", ForgeIcons.Slash),
            new("speech", "speech.settings.title", ForgeIcons.Mic),
        ]),
        new("agent", "settings.group.agent",
        [
            new("provider", "providers.section.title", ForgeIcons.Plug),
            new("agents", "agents.section", ForgeIcons.Bot),
            new("prompts", "prompts.section.title", ForgeIcons.Slash),
            new("verification", "verification.section", ForgeIcons.ShieldCheck),
        ]),
        new("tools-extensions", "settings.group.toolsExtensions",
        [
            new("tools", "settings.tools.title", ForgeIcons.Wrench),
            new("skills", "settings.skills.title", ForgeIcons.Book),
            new("mcp", "settings.mcp.title", ForgeIcons.Server),
            new("extensions", "extensions.settings.section", ForgeIcons.Sparkle),
        ]),
        new("repository", "settings.group.repository",
        [
            new("automations", "automations.settings.section.title", ForgeIcons.Bolt),
            new("git", "git.settings.section", ForgeIcons.Branch),
            new("projects", "projectFlow.sectionTitle", ForgeIcons.Folder),
        ]),
        new("system", "settings.group.system",
        [
            new("network", "network.section", ForgeIcons.Globe),
            new("notifications", "notifications.section", ForgeIcons.Bell),
            new("updates", "updates.settings.title", ForgeIcons.ArrowUp),
            new("environment", "environment.settings.title", ForgeIcons.Info),
        ]),
    ];

    private readonly IForgeSettingsWindowHost? _host;
    private readonly ForgeAppRuntime? _sharedRuntime;
    private readonly ForgeNotificationCenter _notificationCenter = ForgeNotificationCenter.Current;
    private readonly ForgeNotificationToasts _notificationToasts = new();
    private string _activeSectionKey;
    private int _openDropdownId;
    private readonly Lock _prefsSaveGate = new();
    private ForgePreferencesSnapshot? _prefsPersistSnapshot;
    private long _prefsSaveVersion;
    private long _prefsSavedVersion;
    private CancellationTokenSource? _prefsSaveDelayCts;
    private bool _prefsSaveClosed;

    // Authoritative persisted state snapshots (1:1 with Forge.App)
    private ForgePreferencesSnapshot _prefs = ForgeSettingsStore.CreateDefaultPreferencesSnapshot();
    private ForgeSpeechSettings _speech = new();
    private ForgeCompactionSettings _compaction = new();
    private ForgeModelCatalogSettings _modelCatalog = new();
    private ForgeVerificationSettings _verification = new();
    private ForgeWebSearchSettings _webSearch = new();
    private ForgeNetworkSettings _network = new();
    private Dictionary<string, ForgeAgentDefaultEntry> _agentDefaults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NumberState> _numberStates = new(StringComparer.Ordinal);
    private readonly Dictionary<int, SelectState> _selectStates = new();
    private readonly Dictionary<int, SelectOption[]> _selectOptions = new();
    private readonly Dictionary<int, string[]> _selectOptionLabels = new();
    private readonly Dictionary<int, bool[]> _selectOptionUsable = new();

    // Theme
    private int _themeModeIndex; // 0 = Light, 1 = Dark, 2 = System
    private bool _windowStarted;
    private bool _windowTracked;
    private AppWindow? _trackedWindow;

    public ForgeSettingsWindowApp(
        IForgeSettingsWindowHost? host = null,
        string initialSectionKey = "appearance")
    {
        _host = host;
        _sharedRuntime = (host as IForgeSettingsRuntimeHost)?.Runtime;
        _activeSectionKey = string.IsNullOrWhiteSpace(initialSectionKey) ? "appearance" : initialSectionKey;

        LoadAllSettingsFromDisk();
        Forge.App.Localization.Loc.Instance.Apply(_prefs.Language);
        RefreshLocalizedSettingsCaches();
        StartAutomationScheduler();

        var isDark = ResolveEffectiveIsDark(_themeModeIndex, host?.IsDarkTheme ?? false);
        Theme = isDark ? ForgeTheme.Dark : ForgeTheme.Light;
    }

    public string ActiveSectionKey => _activeSectionKey;

    private float UiTextScale => _osTextScale * (float)(_prefs.UiFontSize / DefaultUiFontSizePx);

    protected override async void Started(UiContext ui)
    {
        base.Started(ui);
        ForgeWindowShell.SuppressTaskbarButtonForOwnedWindow(Window);
        ForgeWindowShell.ApplyWindowIcon(Window);
        _windowStarted = true;
        ApplyWindowTheme();
        ForgeFonts.RegisterWindow(this);
        _trackedWindow = Window;
        ForgeNotificationWindowTracker.Track(Window, rendersNotifications: true);
        _windowTracked = true;
        _notificationCenter.ConfigureSettingsPath(SettingsPath);
        _notificationCenter.UpdatePreferences(_prefs);
        _notificationCenter.AttachUi(this, Invalidate);
        _osTextScale = ui.TextScale > 0f ? ui.TextScale : 1f;
        ui.TextScale = UiTextScale;
        await StartPostShownAsync().ConfigureAwait(true);
    }

    public override void OnWindowChanged(UiContext ui, WindowChanges changes)
    {
        base.OnWindowChanged(ui, changes);
        ForgeNotificationWindowTracker.Update(Window);
    }

    private void ApplyWindowTheme()
    {
        if (_windowStarted)
        {
            ForgeWindowShell.ApplyWindowTheme(Window, Theme.IsDark);
        }
    }

    private void ApplyUiTextScale()
    {
        Context.TextScale = UiTextScale;
        SyncModelMetadataWindowTextScale(UiTextScale);
    }

    public void NavigateToSection(string sectionKey)
    {
        if (string.IsNullOrWhiteSpace(sectionKey))
        {
            return;
        }

        if (string.Equals(_activeSectionKey, sectionKey, StringComparison.Ordinal))
        {
            Invalidate();
            return;
        }

        ApplySectionSelection(sectionKey);
    }

    internal void SyncLanguage(string tag)
    {
        Language = tag;
        RefreshLocalizedSettingsCaches();
        if (_selectedAutomationId.Length > 0)
        {
            _ = ReloadAutomationsAsync();
        }

        _automationEditorWindowApp?.SyncLanguage(tag);
        _providerEditorWindowApp?.SyncLanguage(tag);
        _acpCatalogWindowApp?.SyncLanguage(tag);
        _skillsAddWindowApp?.SyncLanguage(tag);
        foreach (var pair in _modelMetadataWindows.Values)
        {
            pair.App.SyncLanguage(tag);
        }
    }

    public void SyncThemeFromHost(bool isDark)
    {
        _themeModeIndex = isDark ? 1 : 0;
        _prefs = _prefs with { Theme = isDark ? "dark" : "light" };
        Theme = isDark ? ForgeTheme.Dark : ForgeTheme.Light;
        ApplyWindowTheme();
        SyncModelMetadataWindowThemes();
        Invalidate();
    }

    public override void OnClosed(UiContext ui)
    {
        ForgeFonts.UnregisterWindow(this);
        base.OnClosed(ui);
        Dispose();
    }

    public void Dispose()
    {
        ForgeFonts.UnregisterWindow(this);
        _notificationCenter.DetachUi(this);
        if (_windowTracked && _trackedWindow is { } window)
        {
            _windowTracked = false;
            _trackedWindow = null;
            ForgeNotificationWindowTracker.Untrack(window);
        }

        _closed = true;
        CancelModelPickerRefresh();
        CancelPromptValidation();
        StopSpeechTest();
        DisposeMcpRuntime();
        DisposePluginRuntime();
        DisposeEnvironmentRuntime();
        CloseAutomationEditorWindowOnly();
        CloseProviderEditorWindowOnly();
        CloseSkillsAddWindowOnly();
        CancelProviderTest();
        CancelLogin();
        DisposeAcpCatalog();
        if (_catalogRefreshService is not null)
        {
            _catalogRefreshService.Changed -= OnCatalogRefreshServiceChanged;
            _catalogRefreshService = null;
        }

        _ownedModelCatalogRefresh?.Dispose();
        _ownedModelCatalogRefresh = null;
        DisposeAutomationRuntime();
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        if (_ownsUpdateService)
        {
            _updateService?.Dispose();
        }

        _updateService = null;
        _ownsUpdateService = false;
        CancelGitPlatformCheck();
        CloseModelMetadataWindows();
        _provApiKeyEditor.SetText(string.Empty);
        _speechApiKeyEditor.SetText(string.Empty);
        _webSearchApiKeyEditor.SetText(string.Empty);
        FlushPreferencesSave();
        _host?.OnSettingsWindowClosed();
    }

    private string SettingsPath => _host?.SettingsFilePath ?? string.Empty;
    private string DataDir => _host?.DataDirectory ?? string.Empty;
    private string WorkspaceDir => _host?.WorkspaceDirectory ?? string.Empty;
    private bool CanPersist => _host is not null && !string.IsNullOrWhiteSpace(SettingsPath);

    private static bool ResolveEffectiveIsDark(int themeModeIndex, bool hostFallbackDark) =>
        ForgeTheme.ResolveIsDark(themeModeIndex, hostFallbackDark);

    private void LoadAllSettingsFromDisk()
    {
        var path = SettingsPath;
        var dataDir = DataDir;
        var wsDir = WorkspaceDir;

        _prefs = !string.IsNullOrWhiteSpace(path)
            ? ForgeSettingsStore.LoadPreferencesSnapshot(path)
            : ForgeSettingsStore.CreateDefaultPreferencesSnapshot();
        Volatile.Write(ref _prefsPersistSnapshot, _prefs);
        _notificationCenter.ConfigureSettingsPath(path);
        _notificationCenter.UpdatePreferences(_prefs);

        _themeModeIndex = ForgeSettingsStore.ParseThemeMode(_prefs.Theme) ?? 2;

        _speech = ForgeSettingsStore.LoadSpeechSettings(path, dataDir);
        _compaction = ForgeSettingsStore.LoadCompactionSettings(path);
        _modelCatalog = ForgeSettingsStore.LoadModelCatalogSettings(path);
        // A workspace that overrides verification opens on its own override instead of showing the global values.
        _verificationWorkspaceScope = ForgeSettingsStore.HasWorkspaceVerificationOverride(wsDir);
        _verification = ForgeSettingsStore.LoadVerificationSettings(path, wsDir, _verificationWorkspaceScope);
        _webSearch = ForgeSettingsStore.LoadWebSearchSettings(path, dataDir);
        _network = ForgeSettingsStore.LoadNetworkSettings(path);
        _agentDefaults = ForgeSettingsStore.LoadAgentDefaults(path);

        SyncInterfaceEditorsFromState();
        SyncAgentEditorsFromState();
        SyncToolsExtensionsFromDisk();
        SyncRepositoryFromDisk();
        SyncSystemFromDisk();
        RefreshRemovedProviders();
        _ = GetModelCatalogRefreshService();
    }

    private void SavePreferences(string toast)
    {
        _ = toast;
        _notificationCenter.UpdatePreferences(_prefs);
        _host?.OnSettingsPreferencesChanged(_prefs);
        SchedulePreferencesPersist();
    }

    private void SchedulePreferencesPersist()
    {
        if (!CanPersist || _prefsSaveClosed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_prefsSaveGate)
        {
            if (_prefsSaveClosed)
            {
                cts.Dispose();
                return;
            }

            Volatile.Write(ref _prefsPersistSnapshot, _prefs);
            Interlocked.Increment(ref _prefsSaveVersion);
            previous = _prefsSaveDelayCts;
            _prefsSaveDelayCts = cts;
        }

        var path = SettingsPath;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                ForgeLog.Debug("settings", "previous preferences save cancellation token was already disposed");
            }
        }

        _ = SavePreferencesDebouncedAsync(path, cts);
    }

    private async Task SavePreferencesDebouncedAsync(string path, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(500, cts.Token).ConfigureAwait(false);
            (bool Ok, string Message) res;
            lock (_prefsSaveGate)
            {
                if (_prefsSaveClosed)
                {
                    return;
                }

                res = SavePreferencesCore(path);
            }

            if (!res.Ok)
            {
                ForgeLog.Warn("settings", "saving preferences failed: " + res.Message);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ForgeLog.Debug("settings", "pending preferences save was superseded");
        }
        finally
        {
            lock (_prefsSaveGate)
            {
                if (ReferenceEquals(_prefsSaveDelayCts, cts))
                {
                    _prefsSaveDelayCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private (bool Ok, string Message) SavePreferencesCore(string path)
    {
        var version = Volatile.Read(ref _prefsSaveVersion);
        var snapshot = Volatile.Read(ref _prefsPersistSnapshot);
        if (snapshot is null || version == Volatile.Read(ref _prefsSavedVersion))
        {
            return (true, string.Empty);
        }

        try
        {
            // The editor's right-click menu owns these switches — the settings window neither shows nor edits them, so it
            // must not write back the stale copy it loaded either. Reading the disk copy and writing back happen under the
            // store's one lock, so a toggle from the editor menu cannot slip between the two.
            var res = ForgeSettingsStore.UpdatePreferencesSnapshot(
                path,
                onDisk => ForgeSettingsStore.WithEditorOwnedSwitches(snapshot, onDisk));
            if (res.Ok)
            {
                Volatile.Write(ref _prefsSavedVersion, version);
            }

            return (res.Ok, res.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("settings", "saving preferences failed: " + ex.Message, ex);
            return (false, ex.Message);
        }
    }

    private void FlushPreferencesSave()
    {
        CancellationTokenSource? pending;
        lock (_prefsSaveGate)
        {
            pending = _prefsSaveDelayCts;
            _prefsSaveDelayCts = null;
        }

        if (pending is not null)
        {
            try
            {
                pending.Cancel();
            }
            catch (ObjectDisposedException)
            {
                ForgeLog.Debug("settings", "pending preferences save cancellation token was already disposed while closing");
            }
        }

        var path = SettingsPath;
        lock (_prefsSaveGate)
        {
            if (_prefsSaveClosed)
            {
                return;
            }

            _prefsSaveClosed = true;
            if (!CanPersist || string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var (ok, message) = SavePreferencesCore(path);
            if (!ok)
            {
                ForgeLog.Warn("settings", "the final preferences save failed: " + message);
            }
        }
    }

    [Command]
    private void SelectSection(int flatIndex)
    {
        var seen = 0;
        for (var g = 0; g < NavGroups.Length; g++)
        {
            var items = NavGroups[g].Items;
            for (var i = 0; i < items.Length; i++)
            {
                if (seen == flatIndex)
                {
                    var nextSection = items[i].Key;
                    if (string.Equals(_activeSectionKey, nextSection, StringComparison.Ordinal))
                    {
                        return;
                    }

                    ApplySectionSelection(nextSection);
                    return;
                }

                seen++;
            }
        }
    }

    private void ApplySectionSelection(string nextSection)
    {
        if (string.Equals(_activeSectionKey, "speech", StringComparison.Ordinal) &&
            !string.Equals(nextSection, "speech", StringComparison.Ordinal))
        {
            StopSpeechTest();
        }

        _activeSectionKey = nextSection;
        _openDropdownId = 0;
        _confirmDeleteProvider = false;
        _confirmDeletePrompt = false;
        _provApiKeyEditor.SetText(string.Empty);
        OnSectionShown(nextSection);
        Invalidate();
    }

    private void OnSectionShown(string section)
    {
        if (string.Equals(section, "speech", StringComparison.Ordinal))
        {
            ReloadSpeechSectionFromDisk();
        }
        else if (string.Equals(section, "provider", StringComparison.Ordinal))
        {
            RefreshRemovedProviders();
            RefreshCatalogStatusFromDisk();
            RefreshProviderProblemFromStore();
            SyncProviderFormFromSelection();
        }
        else if (string.Equals(section, "git", StringComparison.Ordinal))
        {
            CheckGitPlatform();
        }
        else if (string.Equals(section, "agents", StringComparison.Ordinal))
        {
            ReloadAgentsSectionFromDisk();
        }

        if (_host is null)
        {
            return;
        }

        if (string.Equals(section, "automations", StringComparison.Ordinal))
        {
            _ = ReloadAutomationsAsync();
        }
        else if (string.Equals(section, "extensions", StringComparison.Ordinal))
        {
            RefreshExtensions();
        }
        else if (string.Equals(section, "updates", StringComparison.Ordinal))
        {
            _ = RefreshLastUpdateCheckAsync();
        }
        else if (string.Equals(section, "prompts", StringComparison.Ordinal))
        {
            RefreshPromptListOnShow();
        }
        else if (string.Equals(section, "skills", StringComparison.Ordinal))
        {
            ReloadSkills();
        }
        else if (string.Equals(section, "mcp", StringComparison.Ordinal))
        {
            _ = RefreshMcpOnShowAsync();
        }
        else if (string.Equals(section, "tools", StringComparison.Ordinal))
        {
            _ = RefreshToolsSectionOnShowAsync();
        }
        else if (string.Equals(section, "environment", StringComparison.Ordinal))
        {
            RefreshEnvironmentSection();
        }
        else if (string.Equals(section, "verification", StringComparison.Ordinal))
        {
            ReloadVerificationFromDisk();
        }
    }

    [Command]
    private void RefreshSettings()
    {
        _host?.OnSettingsRefreshRequested();
        LoadAllSettingsFromDisk();
        ApplyUiTextScale();
        ForgeFonts.ApplyFonts(_prefs.UiFontFamily, _prefs.CodeFontFamily, _prefs.CodeFontSize);
        OnSectionShown(_activeSectionKey);
    }

    [Command]
    private void ToggleDropdown(int dropdownId) =>
        _openDropdownId = _openDropdownId == dropdownId ? 0 : dropdownId;

    [Command]
    private void DismissDropdown() => _openDropdownId = 0;

    protected override void Render()
    {
        ForgeTextContextMenu.BeginRender(this);
        var ui = CurrentUi;
        var p = ui.Palette();

        Root.Font(ForgeFonts.UiRegular);
        using (Content(Loc.Instance["settings.title"]).Fill(p.WindowBg))
        {
            using (ui.BeginForgeTitleBar())
            {
                ui.Text(Loc.Instance["settings.title"]).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);

                ui.Spacer();

                ui.ForgeIconButton(
                    ForgeIcons.Refresh,
                    Loc.Instance["settings.reload"],
                    RefreshSettingsCommand,
                    size: ForgeIconButtonSize.Large,
                    usePrimaryInk: true,
                    tooltip: Loc.Instance["settings.reload"]);
            }

            using (ui.Row().Grow().MinWidth(0f).MinHeight(0f).Gap(0f))
            {
                RenderNavSidebar(ui, p);
                ui.Box().Width(1f).FillHeight().Fill(p.Border);
                RenderActiveSectionContent(ui, p);
            }

            RenderUpdateConfirmDialog(ui, p);
            RenderAutomationDeleteConfirmDialog(ui, p);
            RenderAutomationEditorDialog(ui, p);
            RenderProviderEditorDialog(ui, p);
            RenderProviderDeleteDialog(ui, p);
            RenderModelMetadataDialog(ui, p);
            RenderProviderLoginDialog(ui, p);
            _notificationToasts.Render(ui, _notificationCenter, NotificationToastChangedCommand);
            ForgeTextContextMenu.Render(ui, this);
        }
    }

    [Command]
    private void NotificationToastChanged() => _notificationToasts.HandleEvent();

    private void RenderNavSidebar(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column(id: "settings_nav_sidebar")
            .Width(240f)
            .FillHeight()
            .KeepSize()
            .Fill(p.SidebarBg)
            .Pad(new Edges(16f, 12f, 6f, 12f))
            .Gap(10f))
        {
            using (ui.Column()
                .Grow()
                .MinHeight(0f)
                .Gap(10f)
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true))
            {
                var flatIdx = 0;
                for (var g = 0; g < NavGroups.Length; g++)
                {
                    var group = NavGroups[g];
                    using (ui.Column(id: group.Key).FillWidth().Gap(2f))
                    {
                        ui.Text(Loc.Instance[group.TitleKey])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Pad(new Edges(10f, 4f, 0f, 4f));

                        for (var i = 0; i < group.Items.Length; i++)
                        {
                            var item = group.Items[i];
                            var itemLabel = Loc.Instance[item.LabelKey];
                            var isSelected = string.Equals(_activeSectionKey, item.Key, StringComparison.Ordinal);
                            using (ui.Row(id: item.Key, role: Role.Tab, label: itemLabel)
                                .FillWidth()
                                .MinHeight(28f)
                                .Pad(new Edges(10f, 6f, 10f, 6f))
                                .Gap(10f)
                                .Radius(6f)
                                .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
                                .HoverFill(isSelected ? p.SurfaceSelected : p.IconButtonHover)
                                .HoverTextColor(isSelected ? p.BrandAction : p.TextPrimary)
                                .Cursor(PointerCursor.Pointer)
                                .Focusable(true)
                                .FocusRing(true)
                                .ItemsCenter()
                                .OnClick(SelectSectionCommand(flatIdx)))
                            {
                                ui.Icon(item.Icon)
                                    .Size(15f)
                                    .TextColor(isSelected ? p.BrandAction : p.TextPrimary)
                                    .Decorative();
                                ui.Text(itemLabel)
                                    .FontSize(ForgeMetrics.FontSizeBase)
                                    .TextColor(isSelected ? p.BrandAction : p.TextPrimary)
                                    .Ellipsis()
                                    .Grow();
                            }

                            flatIdx++;
                        }
                    }
                }
            }
        }
    }

    private void RenderActiveSectionContent(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column(id: "settings_content_scroll")
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Fill(p.CardBg)
            .Pad(new Edges(20f, 16f, 18f, 40f))
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true))
        {
            using (ui.Column(id: _activeSectionKey).FillWidth().Gap(16f))
            {
                switch (_activeSectionKey)
                {
                    case "appearance": RenderAppearanceSection(ui, p); break;
                    case "editor": RenderEditorSection(ui, p); break;
                    case "terminal": RenderTerminalSection(ui, p); break;
                    case "keymap": RenderKeymapSection(ui, p); break;
                    case "speech": RenderSpeechSection(ui, p); break;
                    case "provider": RenderProviderSection(ui, p); break;
                    case "agents": RenderAgentsSection(ui, p); break;
                    case "prompts": RenderPromptsSection(ui, p); break;
                    case "verification": RenderVerificationSection(ui, p); break;
                    case "tools": RenderToolsSection(ui, p); break;
                    case "skills": RenderSkillsSection(ui, p); break;
                    case "mcp": RenderMcpSection(ui, p); break;
                    case "extensions": RenderExtensionsSection(ui, p); break;
                    case "automations": RenderAutomationsSection(ui, p); break;
                    case "git": RenderGitSection(ui, p); break;
                    case "projects": RenderProjectsSection(ui, p); break;
                    case "network": RenderNetworkSection(ui, p); break;
                    case "notifications": RenderNotificationsSection(ui, p); break;
                    case "updates": RenderUpdatesSection(ui, p); break;
                    case "environment": RenderEnvironmentSection(ui, p); break;
                    default: RenderAppearanceSection(ui, p); break;
                }
            }
        }
    }

    // ─── Shared Zero-Alloc GroupedCards Helpers ─────────────────────────────
    private static void RenderSectionHeader(Ui<Command> ui, ForgePalette p, string title, string subtitle)
    {
        using (ui.Column(id: "sec_hdr").FillWidth().Gap(4f))
        {
            ui.Text(title).FontSize(18f).UiBold().TextColor(p.TextPrimary);
            ui.Text(subtitle).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary).Wrap();
        }
    }

    private static void RenderSectionSubtitle(Ui<Command> ui, ForgePalette p, string subtitle)
    {
        using (ui.Column(id: "sec_sub").FillWidth().Gap(4f))
        {
            ui.Text(subtitle).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary).Wrap();
        }
    }

    /// <summary>
    /// Opens a titled GroupedCards block with explicit unique <paramref name="cardId"/> (fixes CUSHTY no-id warnings).
    /// </summary>
    private readonly struct GroupCardScope : IDisposable
    {
        private readonly Container<Command>? _wrapper;
        private readonly Container<Command> _card;

        public GroupCardScope(Container<Command>? wrapper, Container<Command> card)
        {
            _wrapper = wrapper;
            _card = card;
        }

        public void Dispose()
        {
            _card.Dispose();
            if (_wrapper is { } wrapper)
            {
                wrapper.Dispose();
            }
        }
    }

    private static GroupCardScope BeginGroupCard(Ui<Command> ui, ForgePalette p, string groupTitle, string cardId)
    {
        Container<Command>? wrapper = null;
        if (groupTitle.Length > 0)
        {
            wrapper = ui.Open(ui.Column().Id(cardId.GetHashCode(StringComparison.Ordinal) ^ 0x5A5A5A5A).FillWidth().Gap(6f));
            ui.Text(groupTitle)
                .Id(cardId.GetHashCode(StringComparison.Ordinal))
                .FontSize(ForgeMetrics.FontSizeBase)
                .UiBold()
                .TextColor(p.TextPrimary);
        }

        var card = ui.Open(ui.Column(id: cardId)
            .FillWidth()
            .Radius(ForgeMetrics.RadiusLg)
            .Fill(p.SidebarBg)
            .Border(1f, p.Border)
            .Clip());
        return new GroupCardScope(wrapper, card);
    }

    private static void RenderGroupDivider(Ui<Command> ui, ForgePalette p, int dividerId = 0)
    {
        ui.Box(id: dividerId).FillWidth().Height(1f).Margin(new Edges(12f, 0f, 12f, 0f)).Fill(p.DividerSubtle);
    }

    private static void RenderToggleRow(
        Ui<Command> ui,
        ForgePalette p,
        string title,
        string description,
        bool isOn,
        int flagId,
        Command onToggle,
        bool disabled = false)
    {
        using (ui.Row(id: title).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
        {
            using (ui.Column().Grow().MinWidth(0f).Gap(2f))
            {
                ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(disabled ? p.TextDisabled : p.TextPrimary).Wrap();
                if (description.Length > 0)
                {
                    ui.Text(description).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            ui.Switch(isOn, onToggle, ForgeThemeFactory.SwitchStyleFor(p), id: flagId, label: title).Disabled(disabled);
        }
    }

    private static void RenderNotice(Ui<Command> ui, ForgePalette p, string text, bool isError, string id)
    {
        using (ui.Column(id: id).FillWidth().Margin(new Edges(0f, 3f, 0f, 3f)).Pad(new Edges(8f, 3f, 8f, 3f)).Border(new Edges(2f, 0f, 0f, 0f), isError ? p.StatusError : p.BrandAction).Gap(2f))
        {
            ui.Text(text).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
        }
    }

    private NumberState NumberStateFor(string rowId, double value, double min, double max, double step)
    {
        var clamped = Math.Clamp(value, min, max);
        if (!_numberStates.TryGetValue(rowId, out var state) ||
            state.Min != min || state.Max != max || state.Step != step)
        {
            state = new NumberState(clamped, min, max, step);
            _numberStates[rowId] = state;
            return state;
        }

        if (state.Value != clamped)
        {
            state.Set(clamped);
        }

        return state;
    }

    private void RenderNumericRow(
        Ui<Command> ui,
        ForgePalette p,
        string title,
        string description,
        double value,
        double min,
        double max,
        double step,
        string rowId,
        string? unitSuffix = null,
        bool disabled = false)
    {
        var state = NumberStateFor(rowId, value, min, max, step);
        using (ui.Row(id: rowId).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
        {
            using (ui.Column().Grow().MinWidth(0f).Gap(2f))
            {
                ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(disabled ? p.TextDisabled : p.TextPrimary).Wrap();
                if (description.Length > 0)
                {
                    ui.Text(description).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            var field = ui.NumberField(state, CommitNumberFieldCommand(rowId), id: rowId, label: title).Width(132f);
            if (disabled)
            {
                field.Disabled(true);
            }

            if (!string.IsNullOrEmpty(unitSuffix))
            {
                ui.Text(unitSuffix).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            }
        }
    }

    [Command]
    private void CommitNumberField(string rowId)
    {
        if (!_numberStates.TryGetValue(rowId, out var state))
        {
            return;
        }

        var value = state.Value;
        switch (rowId)
        {
            case "ed_indent":
                _prefs = _prefs with { EditorIndentationSize = (int)value };
                SavePreferences(string.Empty);
                break;
            case "files_csv":
                _prefs = _prefs with { FilesCsvMaxRows = (int)value };
                SavePreferences(string.Empty);
                break;
            case "files_nb":
                _prefs = _prefs with { FilesNotebookOutputKilobytes = (int)value };
                SavePreferences(string.Empty);
                break;
            case "files_img":
                _prefs = _prefs with { FilesImagePreviewMaxMegabytes = (int)value };
                SavePreferences(string.Empty);
                break;
            case "palette_limit":
                _prefs = _prefs with { PalettePerSourceLimit = (int)value };
                SavePreferences(string.Empty);
                break;
            case "term_scrollback":
                _prefs = _prefs with { TerminalScrollbackLines = (int)value };
                SavePreferences(string.Empty);
                break;
            case "tools_spill":
                _prefs = _prefs with { ChatArtifactSpillBytes = (int)value };
                SavePreferences(string.Empty);
                break;
            case "tools_bash_to":
                _prefs = _prefs with { ToolsBashTimeoutSeconds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "rc_conc":
                _prefs = _prefs with { CodeScriptMaxConcurrentCalls = (int)value };
                SavePreferences(string.Empty);
                break;
            case "rc_bytes":
                var minInner = Math.Max(500, _prefs.ChatArtifactSpillBytes);
                var clampedInner = (int)Math.Clamp(value, minInner, 400000);
                _prefs = _prefs with { CodeScriptInnerResultBytes = clampedInner };
                state.Set(clampedInner);
                SavePreferences(string.Empty);
                break;
            case "mcp_g_to":
                _prefs = _prefs with { McpRequestTimeoutSeconds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "mcp_g_rec":
                _prefs = _prefs with { McpReconnectInitialDelaySeconds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "mcp_g_lim":
                _prefs = _prefs with { McpToolSearchLimit = (int)value };
                SavePreferences(string.Empty);
                break;
            case "mcp_g_tail":
                _prefs = _prefs with { McpStderrTailLines = (int)value };
                SavePreferences(string.Empty);
                break;
            case "ag_max_par":
                _prefs = _prefs with { AgentsMaxParallelSubAgents = (int)value };
                SavePreferences(string.Empty);
                break;
            case "ver_autofix_rounds":
                _prefs = _prefs with { ReviewAutoFixRounds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "git_timeout":
                _prefs = _prefs with { GitNetworkTimeoutSeconds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "settings_projects_timeout":
                _prefs = _prefs with { ProjectsCloneTimeoutSeconds = (int)value };
                SavePreferences(string.Empty);
                break;
            case "idle_archive_days":
                _prefs = _prefs with { IdleArchiveDays = (int)value };
                SavePreferences(string.Empty);
                break;
            case "inspector_tail_lines":
                _prefs = _prefs with { InspectorLogTailLines = (int)value };
                SavePreferences(string.Empty);
                break;
        }
    }

    private SelectState SelectStateFor(int id, int selected, int count)
    {
        if (!_selectStates.TryGetValue(id, out var state))
        {
            state = new SelectState(selected);
            _selectStates[id] = state;
        }

        state.Selected = selected < 0 ? -1 : Math.Min(selected, Math.Max(0, count - 1));
        return state;
    }

    private SelectOption[] SelectOptionsFor(int id, IReadOnlyList<string> labels, IReadOnlyList<bool>? usable = null)
    {
        if (_selectOptions.TryGetValue(id, out var options) &&
            _selectOptionLabels.TryGetValue(id, out var cached) &&
            _selectOptionUsable.TryGetValue(id, out var cachedUsable) &&
            SelectLabelsEqual(cached, labels) &&
            SelectUsableEqual(cachedUsable, usable))
        {
            return options;
        }

        var readyText = Loc.Instance["web.backend.ready"];
        var copy = new string[labels.Count];
        var usableCopy = new bool[usable?.Count ?? 0];
        var built = new SelectOption[labels.Count];
        for (var i = 0; i < labels.Count; i++)
        {
            copy[i] = labels[i];
            var isUsable = usable is not null && i < usable.Count && usable[i];
            if (i < usableCopy.Length)
            {
                usableCopy[i] = isUsable;
            }

            built[i] = new SelectOption(labels[i], isUsable ? readyText : null);
        }

        _selectOptionLabels[id] = copy;
        _selectOptionUsable[id] = usableCopy;
        _selectOptions[id] = built;
        return built;
    }

    private static bool SelectUsableEqual(bool[] cached, IReadOnlyList<bool>? usable)
    {
        var count = usable?.Count ?? 0;
        if (cached.Length != count)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (cached[i] != usable![i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool SelectLabelsEqual(string[] cached, IReadOnlyList<string> labels)
    {
        if (cached.Length != labels.Count)
        {
            return false;
        }

        for (var i = 0; i < cached.Length; i++)
        {
            if (!string.Equals(cached[i], labels[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void RenderDropdownRow(
        Ui<Command> ui,
        ForgePalette p,
        string title,
        string description,
        string[] options,
        int selectedIndex,
        int dropdownId,
        Command changed,
        float minWidth = 188f,
        bool disabled = false,
        IReadOnlyList<bool>? usable = null)
    {
        using (ui.Row(id: title).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
        {
            using (ui.Column().Grow().MinWidth(0f).Gap(2f))
            {
                ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(disabled ? p.TextDisabled : p.TextPrimary).Wrap();
                if (description.Length > 0)
                {
                    ui.Text(description).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            using (ui.Row().Gap(6f).ItemsCenter())
            {
                if (usable is not null && selectedIndex >= 0 && selectedIndex < usable.Count && usable[selectedIndex])
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(p.StatusSuccess).Tooltip(Loc.Instance["web.backend.ready"]);
                }

                ui.Select(
                    SelectStateFor(dropdownId, selectedIndex, options.Length),
                    SelectOptionsFor(dropdownId, options, usable),
                    changed,
                    id: dropdownId,
                    label: title).MinWidth(minWidth).Disabled(disabled);
            }
        }
    }

    private static void RenderInfoRow(Ui<Command> ui, ForgePalette p, string label, string value, bool mono = false, string? rowId = null)
    {
        using (ui.Row(id: rowId ?? label).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(12f).ItemsCenter())
        {
            ui.Text(label).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
            var t = ui.Text(value).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            if (mono)
            {
                t.Font(ForgeFonts.Code);
            }
        }
    }
}
