using CushtyUI;
using Forge.App.Backend;
using Forge.App.Backend.Updates;
using Forge.App.UI.Theme;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const double DefaultUiFontSizePx = 13d;
    private float _uiBaseTextScale;
    private string _uiFontFamilyApplied = string.Empty;
    private string _codeFontFamilyApplied = string.Empty;
    private double _codeFontSizeApplied = double.NaN;
    private bool _editorAutoFolding = true;
    private bool _editorShowInlayHints;
    private bool _editorShowSpaces;
    private bool _editorShowTabs;
    private bool _editorShowEndOfLine;
    private bool _editorShowControlCharacters;
    private bool _editorShowLineNumbers = true;
    private bool _editorWordWrap;
    private int[] _editorColumnRulers = [];
    private bool _editorHighlightCurrentLine = true;
    private bool _editorScrollBelowDocument = true;
    private bool _editorHyperlinks = true;
    private int _editorIndentationSize = 4;
    private bool _editorTabsToSpaces = true;
    private int _filesCsvMaxRows = 1000;
    private int _filesNotebookOutputChars = 20 * 1024;
    private int _inspectorLogTailLines = 200;

    protected override void Started(UiContext ui)
    {
        base.Started(ui);
        _uiThreadId = Environment.CurrentManagedThreadId;
        ForgeFonts.RegisterWindow(this);
        _trackedWindow = Window;
        ForgeNotificationWindowTracker.Track(Window, rendersNotifications: true);
        _windowTracked = true;
        _uiBaseTextScale = ui.TextScale > 0f ? ui.TextScale : 1f;
        var settingsPath = _backend?.Paths.SettingsPath;
        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            ApplyWorkbenchUiPreferences(ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath));
        }
        else
        {
            Loc.Instance.Apply(Loc.System);
            Language = Loc.Instance.Language.Tag;
            RefreshLocalizedCachesAfterLanguageChange();
        }

        if (_backend is not null)
        {
            var dataRoot = _backend.Paths.UserDataDirectory;
            _ = Task.Run(() => UpdateApplyStartup.RunAfterMainWindowShown(dataRoot, Environment.GetCommandLineArgs()));
        }
    }

    internal void ApplyWorkbenchUiPreferences(ForgePreferencesSnapshot preferences)
    {
        _backend?.Runtime.UpdatePreferences(preferences);
        ForgeNotificationCenter.Current.UpdatePreferences(preferences);
        var changed = false;
        var previousLanguage = Loc.Instance.Language.Tag;
        Loc.Instance.Apply(preferences.Language);
        if (!string.Equals(previousLanguage, Loc.Instance.Language.Tag, StringComparison.Ordinal))
        {
            Language = Loc.Instance.Language.Tag;
            RefreshLocalizedCachesAfterLanguageChange();
            ApplyLanguageToChildWindows();
            changed = true;
        }
        if (_uiBaseTextScale <= 0f)
        {
            var current = Context.TextScale;
            _uiBaseTextScale = current > 0f ? current : 1f;
        }

        var scale = _uiBaseTextScale * (float)(preferences.UiFontSize / DefaultUiFontSizePx);
        if (MathF.Abs(Context.TextScale - scale) > 0.0005f)
        {
            Context.TextScale = scale;
            ApplyUiTextScaleToChildWindows(scale);
            if (_terminalTabs.Count > 0)
            {
                ApplyTerminalPreferencesToStates(fontChanged: true, scrollbackChanged: false);
            }

            changed = true;
        }

        var uiFontFamily = preferences.UiFontFamily ?? string.Empty;
        var codeFontFamily = preferences.CodeFontFamily ?? string.Empty;
        var uiFontChanged = !string.Equals(_uiFontFamilyApplied, uiFontFamily, StringComparison.OrdinalIgnoreCase);
        var codeFontChanged = !string.Equals(_codeFontFamilyApplied, codeFontFamily, StringComparison.OrdinalIgnoreCase);
        var codeFontSizeChanged = double.IsNaN(_codeFontSizeApplied)
            || Math.Abs(_codeFontSizeApplied - preferences.CodeFontSize) > 0.001d;
        _uiFontFamilyApplied = uiFontFamily;
        _codeFontFamilyApplied = codeFontFamily;
        _codeFontSizeApplied = preferences.CodeFontSize;
        if (uiFontChanged || codeFontChanged || codeFontSizeChanged)
        {
            if (ForgeFonts.ApplyFonts(uiFontFamily, codeFontFamily, preferences.CodeFontSize))
            {
                changed = true;
            }

            if ((codeFontChanged || codeFontSizeChanged) && _terminalTabs.Count > 0)
            {
                ApplyTerminalPreferencesToStates(fontChanged: true, scrollbackChanged: false);
            }
        }

        var folding = preferences.EditorAutoFolding;
        var inlay = preferences.EditorShowInlayHints;
        var foldingChanged = folding != _editorAutoFolding;
        var inlayChanged = inlay != _editorShowInlayHints;
        _editorAutoFolding = folding;
        _editorShowInlayHints = inlay;
        if (foldingChanged || inlayChanged)
        {
            ApplyEditorFeaturePreferences(foldingChanged, inlayChanged);
            changed = true;
        }

        var showSpaces = preferences.EditorShowSpaces;
        var showTabs = preferences.EditorShowTabs;
        var showEndOfLine = preferences.EditorShowEndOfLine;
        var showControlCharacters = preferences.EditorShowControlCharacters;
        var highlightCurrentLine = preferences.EditorHighlightCurrentLine;
        var scrollBelowDocument = preferences.EditorScrollBelowDocument;
        var hyperlinks = preferences.EditorHyperlinks;
        var columnRulers = ParseEditorColumnRulers(preferences.EditorColumnRulers);
        var rulersChanged = !_editorColumnRulers.AsSpan().SequenceEqual(columnRulers);
        var displayChanged = showSpaces != _editorShowSpaces
            || showTabs != _editorShowTabs
            || showEndOfLine != _editorShowEndOfLine
            || showControlCharacters != _editorShowControlCharacters
            || highlightCurrentLine != _editorHighlightCurrentLine
            || scrollBelowDocument != _editorScrollBelowDocument
            || hyperlinks != _editorHyperlinks
            || rulersChanged;
        _editorShowSpaces = showSpaces;
        _editorShowTabs = showTabs;
        _editorShowEndOfLine = showEndOfLine;
        _editorShowControlCharacters = showControlCharacters;
        _editorHighlightCurrentLine = highlightCurrentLine;
        _editorScrollBelowDocument = scrollBelowDocument;
        _editorHyperlinks = hyperlinks;
        if (rulersChanged)
        {
            _editorColumnRulers = columnRulers;
        }

        if (displayChanged)
        {
            ApplyEditorDisplayPreferences();
            changed = true;
        }

        var indentationSize = Math.Clamp(preferences.EditorIndentationSize, 1, 8);
        var tabsToSpaces = preferences.EditorTabsToSpaces;
        if (indentationSize != _editorIndentationSize || tabsToSpaces != _editorTabsToSpaces)
        {
            _editorIndentationSize = indentationSize;
            _editorTabsToSpaces = tabsToSpaces;
            ApplyEditorIndentationPreferences();
            changed = true;
        }

        var showLineNumbers = preferences.EditorShowLineNumbers;
        var wordWrap = preferences.EditorWordWrap;
        if (showLineNumbers != _editorShowLineNumbers || wordWrap != _editorWordWrap)
        {
            _editorShowLineNumbers = showLineNumbers;
            _editorWordWrap = wordWrap;
            foreach (var state in AllCodeStates())
            {
                state.ShowLineNumbers = showLineNumbers;
                state.WordWrap = wordWrap;
            }

            changed = true;
        }

        var paletteLimit = Math.Clamp(preferences.PalettePerSourceLimit, MinPaletteResultLimit, MaxPaletteResultLimit);
        if (paletteLimit != _paletteResultLimit)
        {
            _paletteResultLimit = paletteLimit;
            if (_isCommandPaletteOpen)
            {
                RefreshPaletteResultsIfNeeded(force: true);
            }

            changed = true;
        }

        var csvRows = Math.Clamp(preferences.FilesCsvMaxRows, 100, 100000);
        if (csvRows != _filesCsvMaxRows)
        {
            _filesCsvMaxRows = csvRows;
            changed = true;
        }

        var notebookChars = Math.Clamp(preferences.FilesNotebookOutputKilobytes, 1, 1024) * 1024;
        if (notebookChars != _filesNotebookOutputChars)
        {
            _filesNotebookOutputChars = notebookChars;
            changed = true;
        }

        var logTailLines = Math.Clamp(preferences.InspectorLogTailLines, 20, 1000);
        if (logTailLines != _inspectorLogTailLines)
        {
            _inspectorLogTailLines = logTailLines;
            changed = true;
        }

        if (ApplyKeymapPreferences(preferences.KeymapOverrides))
        {
            changed = true;
        }

        if (changed)
        {
            Invalidate();
        }
    }

    private const int MaxEditorColumnRuler = 400;

    private static int[] ParseEditorColumnRulers(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var columns = new List<int>(4);
        foreach (var part in value.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var column) || column < 1 || column > MaxEditorColumnRuler || columns.Contains(column))
            {
                continue;
            }

            columns.Add(column);
        }

        columns.Sort();
        return [.. columns];
    }

    private ForgeCodeEditorDisplayOptions EditorDisplayOptions => new(
        _editorShowSpaces,
        _editorShowTabs,
        _editorShowEndOfLine,
        _editorShowControlCharacters,
        _editorHighlightCurrentLine,
        _editorScrollBelowDocument,
        _editorHyperlinks,
        _editorColumnRulers);

    private void ApplyEditorDisplayPreferences()
    {
        foreach (var state in AllCodeStates())
        {
            state.Editor.HyperlinksEnabled = _editorHyperlinks;
        }
    }

    private bool OpenCodeHyperlink(string url) => _editorHyperlinks && Context.OpenUrl(url);

    private void RefreshLocalizedCachesAfterLanguageChange()
    {
        RefreshOrchestrationOptions();
        RebuildComposerModelInfos(resetGroups: true);
        RebuildComposerModelRows();
        RefreshChangedScopeLabels();
        RefreshGitTooltipPreferences();
        RefreshGitTextCaches();
        UpdateTodoPanelStatusFromRows();
        _composerSubAgentLabelCount = -1;
        SyncBottomJobsTab();
        RefreshTelemetryText();
        RefreshTranscriptLocalization();
        RefreshComposerInstrumentReadout();
        RefreshComposerQuota();
        RefreshAutomationUiState();
        RefreshLiveSidebarTree();
        if (_backend is not null)
        {
            RefreshResourceSnapshot(GetComposerWorkingDirectory());
        }
    }

    private void ApplyLanguageToChildWindows()
    {
        var tag = Loc.Instance.Language.Tag;
        foreach (var app in _floatingItemApps.Values)
        {
            app.SyncLanguage(tag);
            app.Invalidate();
        }

        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.SyncLanguage(tag);
            app.Invalidate();
        }

        if (_settingsWindowApp is not null)
        {
            _settingsWindowApp.SyncLanguage(tag);
            _settingsWindowApp.Invalidate();
        }
    }

    private void ApplyUiTextScaleToChildWindows(float scale)
    {
        foreach (var app in _floatingItemApps.Values)
        {
            app.Context.TextScale = scale;
            app.Invalidate();
        }

        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.Context.TextScale = scale;
            app.Invalidate();
        }
    }

    internal void ApplyThemeModeFromSettings(int themeMode)
    {
        var dark = ForgeTheme.ResolveIsDark(themeMode, _isDark);
        _isDark = dark;
        Theme = dark ? ForgeTheme.Dark : ForgeTheme.Light;
        foreach (var app in _floatingItemApps.Values)
        {
            app.SyncTheme(dark);
        }

        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.SyncTheme(dark);
        }

        Invalidate();
    }
}