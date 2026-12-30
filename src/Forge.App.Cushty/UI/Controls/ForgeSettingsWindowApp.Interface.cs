using System.Globalization;
using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

internal sealed partial class ForgeSettingsWindowApp
{
    private static readonly ForgeLocalizedLabels ThemeModeLabels = new("appearance.theme.system", "appearance.theme.light", "appearance.theme.dark");
    private static readonly int[] ThemeModeUiOrder = [2, 0, 1]; // host/backing index: 0 = Light, 1 = Dark, 2 = System
    private string[] _languageLabels = [];
    private static readonly string[] LanguageTokens = ["system", "en", "zh-Hans"];
    private static readonly string[] MermaidTypeTokens =
    [
        "flowchart", "sequence", "state", "class", "er", "pie", "quadrant", "timeline", "gitgraph", "mindmap",
        "gantt", "journey", "c4", "requirement", "kanban", "radar", "treemap", "venn", "sankey", "xychart",
        "packet", "architecture", "block", "treeview",
    ];

    private string[] _speechMicrophoneLabels = [Loc.Instance["speech.settings.microphone.system"]];
    private string[] _speechMicrophoneTokens = [""];

    private int _languageIndex;
    private int _speechProtocolIndex; // 0 = openai-transcriptions, 1 = openai-chat-audio
    private int _speechMicIndex;
    private int _speechReloadVersion;
    private bool _speechSaving;
    private bool _speechTestingMic;
    private float _speechMicLevel;
    private string _speechProblemRaw = string.Empty;
    private string _speechProblemDisplay = string.Empty;
    private string _speechTestError = string.Empty;
    private Forge.App.Cushty.Speech.SoundFlowSpeechRecorder? _speechTestRecorder;
    private Action<float>? _speechTestLevelHandler;

    private string? _capturingKeymapActionId;
    private string _keymapConflictText = string.Empty;
    private readonly KeyState _keymapCaptureKeyState = new();
    private string _keymapCapturedGesture = string.Empty;
    private string _keymapCapturedGestureDisplay = string.Empty;
    private readonly Dictionary<string, string> _keymapOverridesMap = new(StringComparer.Ordinal);
    private string[] _keymapEffectiveDisplays = [];
    private string[] _keymapDefaultLabels = [];

    // Pre-allocated editors for Group 1 (zero per-frame alloc)
    private string[] _installedFontFamilies = [];
    private string[]? _pendingInstalledFonts;
    private bool _fontCatalogLoaded;
    private bool _fontCatalogLoading;
    private readonly HashSet<string> _installedFontSet = new(StringComparer.OrdinalIgnoreCase);
    private int _fontPickerFor; // 0 = closed, 1 = UI font chain, 2 = code font chain
    private int[] _fontPickerFilteredUi = [];
    private int[] _fontPickerFilteredCode = [];
    private bool _fontPickerTruncated;
    private int _fontPickerMatchCount;
    private string _fontPickerHint = string.Empty;
    private string[] _uiFontChain = [];
    private string[] _codeFontChain = [];
    private string _uiEffectiveFontText = Loc.Instance["appearance.family.loading"];
    private string _codeEffectiveFontText = Loc.Instance["appearance.family.loading"];
    private readonly NumberState _uiFontSizeState = new(value: 13, min: 9, max: 28, step: 1);
    private readonly NumberState _codeFontSizeState = new(value: 13, min: 9, max: 28, step: 1);
    private readonly TextEditor _fontPickerSearchEditor = new() { Multiline = false };
    private bool _mermaidPickerOpen;
    private readonly TextEditor _mermaidSearchEditor = new() { Multiline = false };
    private readonly List<int> _mermaidTagOrder = [];
    private string _paletteLimitHint = string.Empty;
    private readonly TextEditor _editorRulersEditor = new() { Multiline = false };
    private readonly TextEditor _termFontEditor = new() { Multiline = false };
    private readonly TextEditor _termSizeEditor = new() { Multiline = false };
    private readonly TextEditor _termShellEditor = new() { Multiline = false };
    private readonly TextEditor _termArgsEditor = new() { Multiline = false };
    private readonly TextEditor _keymapSearchEditor = new() { Multiline = false };
    private readonly TextEditor _speechBaseUrlEditor = new() { Multiline = false };
    private readonly TextEditor _speechApiKeyEditor = new() { Multiline = false };
    private readonly TextEditor _speechModelEditor = new() { Multiline = false };
    private readonly TextEditor _speechLangEditor = new() { Multiline = false };

    private void RefreshLanguageLabels()
    {
        var labels = new string[LanguageTokens.Length];
        labels[0] = LanguageStrings.LanguageSystemResolved(SystemLanguageEndonym());
        for (var i = 1; i < labels.Length; i++)
        {
            labels[i] = LanguageTokens[i];
            for (var l = 0; l < Loc.Languages.Count; l++)
            {
                if (string.Equals(Loc.Languages[l].Tag, LanguageTokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    labels[i] = Loc.Languages[l].Endonym;
                    break;
                }
            }
        }

        _languageLabels = labels;
    }

    private void SyncInterfaceEditorsFromState()
    {
        RefreshLanguageLabels();
        _languageIndex = _prefs.Language.ToLowerInvariant() switch
        {
            "en" or "en-us" or "english" => 1,
            "zh-hans" or "zh-cn" or "zh" or "chinese" => 2,
            _ => 0,
        };

        _uiFontSizeState.Set(_prefs.UiFontSize);
        _codeFontSizeState.Set(_prefs.CodeFontSize);
        SyncFontChainsFromPreferences();
        UpdateEffectiveFontTexts();
        SyncMermaidTagOrder();
        _paletteLimitHint = string.Format(Loc.Instance["palette.settings.limitHint"], 10, 500);
        _editorRulersEditor.SetText(_prefs.EditorColumnRulers);
        _termFontEditor.SetText(_prefs.TerminalFontFamily);
        _termSizeEditor.SetText(_prefs.TerminalFontSize is { } terminalFontSize
            ? terminalFontSize.ToString(CultureInfo.InvariantCulture)
            : string.Empty);
        _termShellEditor.SetText(_prefs.TerminalShell);
        _termArgsEditor.SetText(_prefs.TerminalArguments);

        _keymapOverridesMap.Clear();
        if (_prefs.KeymapOverrides is { Length: > 0 } overrides)
        {
            for (var i = 0; i < overrides.Length; i++)
            {
                var entry = overrides[i];
                var sep = entry.IndexOf('|');
                if (sep > 0 && sep < entry.Length - 1)
                {
                    _keymapOverridesMap[entry[..sep]] = entry[(sep + 1)..];
                }
            }
        }

        RefreshKeymapDisplayCache();
        _speechProtocolIndex = string.Equals(_speech.Protocol, "openai-chat-audio", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _speechBaseUrlEditor.SetText(_speech.BaseUrl);
        _speechApiKeyEditor.SetText(string.Empty);
        _speechModelEditor.SetText(_speech.Model);
        _speechLangEditor.SetText(_speech.Language);
        SetSpeechProblem(_speech.LoadProblem ?? string.Empty);
        _speechTestError = string.Empty;
    }

    private void SetSpeechProblem(string rawProblem)
    {
        _speechProblemRaw = rawProblem;
        _speechProblemDisplay = rawProblem.Length == 0
            ? string.Empty
            : string.Format(Loc.Instance["speech.settings.problem"], rawProblem);
    }

    private void ApplySpeechMicrophones(IReadOnlyList<string> devices)
    {
        var labels = new List<string>(devices.Count + 1) { Loc.Instance["speech.settings.microphone.system"] };
        var tokens = new List<string>(devices.Count + 1) { string.Empty };
        for (var i = 0; i < devices.Count; i++)
        {
            labels.Add(devices[i]);
            tokens.Add(devices[i]);
        }

        _speechMicrophoneLabels = [.. labels];
        _speechMicrophoneTokens = [.. tokens];
        var found = Array.FindIndex(_speechMicrophoneTokens, t => string.Equals(t, _speech.MicrophoneDevice, StringComparison.OrdinalIgnoreCase));
        _speechMicIndex = found >= 0 ? found : 0;
    }

    private void ReloadSpeechSectionFromDisk()
    {
        StopSpeechTest();
        if (_host is null)
        {
            ApplySpeechLoaded(
                ForgeSettingsStore.LoadSpeechSettings(SettingsPath, DataDir),
                Forge.App.Cushty.Speech.SoundFlowSpeechRecorder.DeviceNames());
            return;
        }

        _ = ReloadSpeechSectionAsync();
    }

    private async Task ReloadSpeechSectionAsync()
    {
        var version = ++_speechReloadVersion;
        var path = SettingsPath;
        var dataDir = DataDir;
        var loaded = await Task.Run(() =>
        {
            var settings = ForgeSettingsStore.LoadSpeechSettings(path, dataDir);
            var devices = Forge.App.Cushty.Speech.SoundFlowSpeechRecorder.DeviceNames();
            return (Settings: settings, Devices: devices);
        }).ConfigureAwait(true);
        if (version != _speechReloadVersion)
        {
            return;
        }

        StopSpeechTest();
        ApplySpeechLoaded(loaded.Settings, loaded.Devices);
    }

    private void ApplySpeechLoaded(ForgeSpeechSettings speech, IReadOnlyList<string> devices)
    {
        _speech = speech;
        _speechProtocolIndex = string.Equals(speech.Protocol, "openai-chat-audio", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _speechBaseUrlEditor.SetText(speech.BaseUrl);
        _speechApiKeyEditor.SetText(string.Empty);
        _speechModelEditor.SetText(speech.Model);
        _speechLangEditor.SetText(speech.Language);
        SetSpeechProblem(speech.LoadProblem ?? string.Empty);
        _speechTestError = string.Empty;
        ApplySpeechMicrophones(devices);
    }

    // ─── Commands: Group 1 ──────────────────────────────────────────────────
    private const string DefaultUiFontFamily = ForgeFonts.DefaultUiFamily;
    private const double DefaultUiFontSizePx = 13;
    private float _osTextScale = 1f;
    private bool _closed;

    private const string DefaultCodeFontFamily = ForgeFonts.DefaultCodeFamily;

    [Command]
    private void SetThemeMode(int mode)
    {
        _themeModeIndex = Math.Clamp(mode, 0, 2);
        var token = _themeModeIndex == 0 ? "light" : _themeModeIndex == 1 ? "dark" : "system";
        _prefs = _prefs with { Theme = token };
        var effectiveDark = ResolveEffectiveIsDark(_themeModeIndex, _host?.IsDarkTheme ?? false);
        Theme = effectiveDark ? ForgeTheme.Dark : ForgeTheme.Light;
        ApplyWindowTheme();
        SyncModelMetadataWindowThemes();
        _host?.OnSettingsThemeChanged(_themeModeIndex);
        SavePreferences(string.Empty);
    }

    [Command]
    private void SelectThemeModeUi(int uiIndex)
    {
        if (uiIndex >= 0 && uiIndex < ThemeModeUiOrder.Length)
        {
            SetThemeMode(ThemeModeUiOrder[uiIndex]);
        }
    }

    [Command]
    private void SetLanguage(int idx)
    {
        _languageIndex = Math.Clamp(idx, 0, LanguageTokens.Length - 1);
        _openDropdownId = 0;
        _prefs = _prefs with { Language = LanguageTokens[_languageIndex] };
        RefreshLanguageLabels();
        SavePreferences(string.Empty);
        if (_host is null)
        {
            Loc.Instance.Apply(_prefs.Language);
            SyncLanguage(Loc.Instance.Language.Tag);
        }

        if (_prerequisiteService is not null)
        {
            _ = _prerequisiteService.Refresh(ForgeCjkFontProbe.Check());
        }
    }

    private static string SystemLanguageEndonym()
    {
        if (TryMatchLanguage(CultureInfo.CurrentUICulture.Name, out var matched) ||
            TryMatchLanguage(CultureInfo.InstalledUICulture.Name, out matched))
        {
            return matched;
        }

        if (OperatingSystem.IsWindows() && TryReadWindowsUiLanguage(out var windowsLanguage))
        {
            return TryMatchLanguage(windowsLanguage, out matched) ? matched : "English";
        }

        foreach (var variable in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return TryMatchLanguage(value, out matched) ? matched : "English";
            }
        }

        return "English";
    }

    private static bool TryMatchLanguage(string? candidate, out string endonym)
    {
        endonym = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var normalized = candidate.Trim().Replace('_', '-').Split('.', '@')[0];
        if (string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
        {
            endonym = "English";
            return true;
        }

        if (string.Equals(normalized, "zh", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
        {
            endonym = "中文(简体)";
            return true;
        }

        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryReadWindowsUiLanguage(out string value)
    {
        value = string.Empty;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            if (key?.GetValue("PreferredUILanguages") is string[] { Length: > 0 } preferred)
            {
                value = preferred[0];
                return !string.IsNullOrWhiteSpace(value);
            }

            if (key?.GetValue("PreferredUILanguages") is string single && !string.IsNullOrWhiteSpace(single))
            {
                value = single;
                return true;
            }

            using var cached = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\MuiCached");
            if (cached?.GetValue("MachinePreferredUILanguages") is string[] { Length: > 0 } machine)
            {
                value = machine[0];
                return !string.IsNullOrWhiteSpace(value);
            }

            using var international = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\International");
            if (international?.GetValue("LocaleName") is string locale && !string.IsNullOrWhiteSpace(locale))
            {
                value = locale;
                return true;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "reading the system UI language failed: " + ex.Message, ex);
        }

        return false;
    }

    [Command]
    private void UiFontSizeCommitted()
    {
        _prefs = _prefs with { UiFontSize = _uiFontSizeState.Value };
        ApplyUiTextScale();
        Invalidate();
        SavePreferences(string.Empty);
    }

    [Command]
    private void CodeFontSizeCommitted()
    {
        _prefs = _prefs with { CodeFontSize = _codeFontSizeState.Value };
        if (ForgeFonts.ApplyFonts(_prefs.UiFontFamily, _prefs.CodeFontFamily, _prefs.CodeFontSize))
        {
            Invalidate();
        }

        SavePreferences(string.Empty);
    }

    private void BeginLoadInstalledFonts()
    {
        if ((_fontCatalogLoaded && ForgeFontCatalog.IsLoaded) || _fontCatalogLoading)
        {
            return;
        }

        _fontCatalogLoading = true;
        _ = LoadInstalledFontsAsync();
    }

    private async Task LoadInstalledFontsAsync()
    {
        Volatile.Write(ref _pendingInstalledFonts, await Task.Run(ForgeFontCatalog.GetInstalledFamilies).ConfigureAwait(false));
        Post(ApplyInstalledFontsLoadedCommand);
    }

    [Command]
    private void ApplyInstalledFontsLoaded()
    {
        _fontCatalogLoading = false;
        var fonts = Interlocked.Exchange(ref _pendingInstalledFonts, null) ?? [];
        _installedFontFamilies = fonts;
        _installedFontSet.Clear();
        foreach (var name in fonts)
        {
            _installedFontSet.Add(name);
        }

        _fontCatalogLoaded = true;
        UpdateEffectiveFontTexts();
        UpdateFontPickerFilter();
        UpdateFontPickerHint();
    }

    private static bool IsUiFontPicker(int which) => which == 1;

    private static string FontPickerTriggerId(int which) =>
        which == 1 ? "uifont_picker_trigger" : "codefont_picker_trigger";

    [Command]
    private void ToggleFontPicker(int which)
    {
        if (_fontPickerFor == which)
        {
            _fontPickerFor = 0;
            _fontPickerSearchEditor.SetText(string.Empty);
            _openDropdownId = 0;
            Focus(FontPickerTriggerId(which));
        }
        else
        {
            _fontPickerFor = Math.Clamp(which, 1, 2);
            _fontPickerSearchEditor.SetText(string.Empty);
            _openDropdownId = 0;
            BeginLoadInstalledFonts();
            UpdateFontPickerFilter();
            Focus("font_picker_search");
        }

        UpdateFontPickerHint();
    }

    [Command]
    private void DismissFontPicker()
    {
        _fontPickerFor = 0;
        _fontPickerSearchEditor.SetText(string.Empty);
        UpdateFontPickerHint();
    }

    [Command]
    private void FontPickerSearchChanged()
    {
        UpdateFontPickerFilter();
        UpdateFontPickerHint();
    }

    private void UpdateFontPickerFilter()
    {
        if (_fontPickerFor == 0)
        {
            return;
        }

        if (!_fontCatalogLoaded)
        {
            return;
        }

        var filter = _fontPickerSearchEditor.Text;
        var matched = new List<int>(Math.Min(_installedFontFamilies.Length, 100));
        var matching = 0;
        for (var i = 0; i < _installedFontFamilies.Length; i++)
        {
            var name = _installedFontFamilies[i];
            if (filter.IsEmpty || name.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                matching++;
                if (matched.Count < 100)
                {
                    matched.Add(i);
                }
            }
        }

        _fontPickerTruncated = matching > matched.Count;
        _fontPickerMatchCount = matching;
        var indexes = matched.ToArray();
        if (IsUiFontPicker(_fontPickerFor))
        {
            _fontPickerFilteredUi = indexes;
        }
        else
        {
            _fontPickerFilteredCode = indexes;
        }
    }

    private void UpdateFontPickerHint()
    {
        if (_fontPickerFor == 0 || !_fontCatalogLoaded)
        {
            _fontPickerHint = string.Empty;
            return;
        }

        var chain = _fontPickerFor == 1 ? _uiFontChain : _codeFontChain;
        if (chain.Length >= ForgeFontChain.MaxFamilies)
        {
            _fontPickerHint = Loc.Instance["appearance.fallbacks.full"];
            return;
        }

        if (_fontPickerTruncated)
        {
            var shown = _fontPickerFor == 2 ? _fontPickerFilteredCode.Length : _fontPickerFilteredUi.Length;
            _fontPickerHint = string.Format(
                Loc.Instance["appearance.family.truncated"],
                TextFormat.Number(shown),
                TextFormat.Number(_fontPickerMatchCount));
            return;
        }

        _fontPickerHint = Loc.Instance["appearance.fallbacks.order"];
    }

    private void SyncFontChainsFromPreferences()
    {
        _uiFontChain = ForgeFontChain.Parse(_prefs.UiFontFamily);
        _codeFontChain = ForgeFontChain.Parse(_prefs.CodeFontFamily);
    }

    private void RefreshFontUiAfterChange()
    {
        SyncFontChainsFromPreferences();
        UpdateEffectiveFontTexts();
        UpdateFontPickerFilter();
        UpdateFontPickerHint();
    }

    private void SaveFontChain(bool isUi, IReadOnlyList<string> families)
    {
        var chain = ForgeFontChain.Join(families);
        _prefs = isUi
            ? _prefs with { UiFontFamily = chain }
            : _prefs with { CodeFontFamily = chain };
        ForgeFonts.ApplyFonts(_prefs.UiFontFamily, _prefs.CodeFontFamily, _prefs.CodeFontSize);
        SavePreferences(string.Empty);
        RefreshFontUiAfterChange();
    }

    private void ToggleFontFamily(bool isUi, string family)
    {
        var current = ForgeFontChain.Parse(isUi ? _prefs.UiFontFamily : _prefs.CodeFontFamily).ToList();
        var existing = current.FindIndex(name => string.Equals(name, family, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            current.RemoveAt(existing);
        }
        else
        {
            if (current.Count >= ForgeFontChain.MaxFamilies)
            {
                return;
            }

            current.Add(family);
        }

        SaveFontChain(isUi, current);
    }

    private void RemoveFontFamily(bool isUi, int slot)
    {
        var current = ForgeFontChain.Parse(isUi ? _prefs.UiFontFamily : _prefs.CodeFontFamily).ToList();
        if (slot < 0 || slot >= current.Count)
        {
            return;
        }

        current.RemoveAt(slot);
        SaveFontChain(isUi, current);
    }

    [Command]
    private void ToggleFontFallback(int packed)
    {
        var which = packed / 100000;
        var index = packed % 100000;
        if (index < 0 || index >= _installedFontFamilies.Length)
        {
            return;
        }

        ToggleFontFamily(which == 0, _installedFontFamilies[index]);
    }

    [Command]
    private void RemoveFontFallback(int packed)
    {
        var which = packed / 100000;
        var slot = packed % 100000;
        RemoveFontFamily(which == 0, slot);
    }

    [Command]
    private void PickFirstFontMatch()
    {
        if (_fontPickerFor == 0 || !_fontCatalogLoaded)
        {
            return;
        }

        var isUi = IsUiFontPicker(_fontPickerFor);
        var filtered = isUi ? _fontPickerFilteredUi : _fontPickerFilteredCode;
        if (filtered.Length == 0)
        {
            return;
        }

        var chain = isUi ? _uiFontChain : _codeFontChain;
        for (var i = 0; i < filtered.Length; i++)
        {
            var candidate = _installedFontFamilies[filtered[i]];
            if (chain.Any(name => string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (chain.Length >= ForgeFontChain.MaxFamilies)
            {
                return;
            }

            _fontPickerSearchEditor.SetText(string.Empty);
            ToggleFontFamily(isUi, candidate);
            return;
        }
    }

    [Command]
    private void ResetUiFont()
    {
        _uiFontSizeState.Set(13);
        _prefs = _prefs with { UiFontFamily = DefaultUiFontFamily, UiFontSize = 13 };
        ApplyUiTextScale();
        ForgeFonts.ApplyFonts(_prefs.UiFontFamily, _prefs.CodeFontFamily, _prefs.CodeFontSize);
        SavePreferences(string.Empty);
        Invalidate();
        RefreshFontUiAfterChange();
    }

    [Command]
    private void ResetCodeFont()
    {
        _codeFontSizeState.Set(13);
        _prefs = _prefs with { CodeFontFamily = DefaultCodeFontFamily, CodeFontSize = 13 };
        ForgeFonts.ApplyFonts(_prefs.UiFontFamily, _prefs.CodeFontFamily, _prefs.CodeFontSize);
        SavePreferences(string.Empty);
        RefreshFontUiAfterChange();
    }

    private void UpdateEffectiveFontTexts()
    {
        var inheritedUiFallbacks = _uiFontChain.Length > 1 ? _uiFontChain[1..] : [];
        _uiEffectiveFontText = BuildEffectiveFontText(_uiFontChain, null, DefaultUiFontFamily);
        _codeEffectiveFontText = BuildEffectiveFontText(_codeFontChain, inheritedUiFallbacks, DefaultCodeFontFamily);
    }

    private string BuildEffectiveFontText(string[] chain, string[]? inheritedFallbacks, string defaultFamily)
    {
        string text;
        if (chain.Length == 0)
        {
            text = string.Format(Loc.Instance["appearance.family.effective.none"], defaultFamily);
        }
        else if (_fontCatalogLoaded && !_installedFontSet.Contains(chain[0]))
        {
            text = string.Format(Loc.Instance["appearance.family.effective.missing"], defaultFamily);
        }
        else
        {
            text = string.Format(Loc.Instance["appearance.family.effective.single"], chain[0]);
        }

        if (chain.Length > 1)
        {
            text += string.Format(Loc.Instance["appearance.family.effective.fallbackSuffix"], string.Join(", ", chain[1..]));
        }
        else if (inheritedFallbacks is { Length: > 0 })
        {
            text += string.Format(Loc.Instance["appearance.fallbacks.inherited"], string.Join(", ", inheritedFallbacks));
        }

        return text;
    }

    [Command]
    private void ToggleEditorFlag(int flagId)
    {
        _prefs = flagId switch
        {
            1 => _prefs with { EditorShowLineNumbers = !_prefs.EditorShowLineNumbers },
            2 => _prefs with { EditorWordWrap = !_prefs.EditorWordWrap },
            3 => _prefs with { EditorTabsToSpaces = !_prefs.EditorTabsToSpaces },
            4 => _prefs with { EditorHighlightCurrentLine = !_prefs.EditorHighlightCurrentLine },
            5 => _prefs with { EditorScrollBelowDocument = !_prefs.EditorScrollBelowDocument },
            6 => _prefs with { EditorHyperlinks = !_prefs.EditorHyperlinks },
            7 => _prefs with { EditorAutoFolding = !_prefs.EditorAutoFolding },
            8 => _prefs with { EditorShowInlayHints = !_prefs.EditorShowInlayHints },
            9 => _prefs with { EditorShowSpaces = !_prefs.EditorShowSpaces },
            10 => _prefs with { EditorShowTabs = !_prefs.EditorShowTabs },
            11 => _prefs with { EditorShowEndOfLine = !_prefs.EditorShowEndOfLine },
            12 => _prefs with { EditorShowControlCharacters = !_prefs.EditorShowControlCharacters },
            _ => _prefs,
        };
        SavePreferences(string.Empty);
    }

    [Command]
    private void EditorRulersChanged()
    {
        _prefs = _prefs with { EditorColumnRulers = _editorRulersEditor.Text.ToString().Trim() };
        SavePreferences(string.Empty);
    }

    private bool IsMermaidTypeSelected(string token)
    {
        var stored = _prefs.ChatMermaidDiagramTypes;
        var pos = 0;
        while (pos < stored.Length)
        {
            while (pos < stored.Length && (stored[pos] == ',' || stored[pos] == ';' || char.IsWhiteSpace(stored[pos])))
            {
                pos++;
            }

            var start = pos;
            while (pos < stored.Length && stored[pos] != ',' && stored[pos] != ';' && !char.IsWhiteSpace(stored[pos]))
            {
                pos++;
            }

            if (pos > start && stored.AsSpan(start, pos - start).Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void SyncMermaidTagOrder()
    {
        _mermaidTagOrder.Clear();
        for (var i = 0; i < MermaidTypeTokens.Length; i++)
        {
            if (IsMermaidTypeSelected(MermaidTypeTokens[i]))
            {
                _mermaidTagOrder.Add(i);
            }
        }
    }

    [Command]
    private void ToggleMermaidPicker()
    {
        _mermaidPickerOpen = !_mermaidPickerOpen;
        _mermaidSearchEditor.SetText(string.Empty);
        _openDropdownId = 0;
        Focus(_mermaidPickerOpen ? "mermaid_picker_search" : "mermaid_picker_trigger");
    }

    [Command]
    private void DismissMermaidPicker()
    {
        _mermaidPickerOpen = false;
        _mermaidSearchEditor.SetText(string.Empty);
    }

    [Command]
    private void MermaidSearchChanged() => Invalidate();

    [Command]
    private void PickFirstMermaidMatch()
    {
        var filter = _mermaidSearchEditor.Text;
        for (var i = 0; i < MermaidTypeTokens.Length; i++)
        {
            var token = MermaidTypeTokens[i];
            if (!filter.IsEmpty && !token.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsMermaidTypeSelected(token))
            {
                ToggleMermaidType(i);
            }

            _mermaidSearchEditor.SetText(string.Empty);
            return;
        }
    }

    [Command]
    private void ToggleMermaidType(int idx)
    {
        if (idx < 0 || idx >= MermaidTypeTokens.Length)
        {
            return;
        }

        var token = MermaidTypeTokens[idx];
        var current = _prefs.ChatMermaidDiagramTypes.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var existingIdx = current.FindIndex(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            current.RemoveAt(existingIdx);
            _mermaidTagOrder.Remove(idx);
        }
        else
        {
            current.Add(token);
            _mermaidTagOrder.Add(idx);
        }

        // Store in the catalog's canonical order (Forge.App MermaidDiagramTypes.Format), not click order.
        var ordered = new List<string>(MermaidTypeTokens.Length);
        for (var i = 0; i < MermaidTypeTokens.Length; i++)
        {
            var candidate = MermaidTypeTokens[i];
            for (var c = 0; c < current.Count; c++)
            {
                if (string.Equals(current[c], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    ordered.Add(candidate);
                    break;
                }
            }
        }

        _prefs = _prefs with { ChatMermaidDiagramTypes = string.Join(',', ordered) };
        SavePreferences(string.Empty);
    }

    [Command]
    private void TerminalFontSizeChanged()
    {
        var text = _termSizeEditor.Text.ToString().Trim();
        double? size;
        if (text.Length == 0)
        {
            size = null;
        }
        else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            size = Math.Clamp(parsed, 8, 32);
        }
        else
        {
            return;
        }

        if (_prefs.TerminalFontSize == size)
        {
            return;
        }

        _prefs = _prefs with { TerminalFontSize = size };
        SavePreferences(string.Empty);
    }

    [Command]
    private void TerminalTextFieldsChanged()
    {
        _prefs = _prefs with
        {
            TerminalFontFamily = _termFontEditor.Text.ToString().Trim(),
            TerminalShell = _termShellEditor.Text.ToString().Trim(),
            TerminalArguments = _termArgsEditor.Text.ToString(),
        };
        SavePreferences(string.Empty);
    }

    [Command]
    private void StartKeymapRebind(int catalogIdx)
    {
        if (catalogIdx < 0 || catalogIdx >= ForgeKeymapCatalog.Defs.Length)
        {
            return;
        }

        var def = ForgeKeymapCatalog.Defs[catalogIdx];
        _capturingKeymapActionId = def.ActionId;
        _keymapConflictText = string.Empty;
        _keymapCapturedGesture = string.Empty;
        _keymapCapturedGestureDisplay = string.Empty;
        Focus("km_capture_surface");
    }

    [Command]
    private void FocusKeymapCapture() => Focus("km_capture_surface");

    [Command]
    private void CaptureKeymapKey()
    {
        if (string.IsNullOrEmpty(_capturingKeymapActionId) || _keymapCaptureKeyState.Repeat)
        {
            return;
        }

        var key = _keymapCaptureKeyState.Key;
        var modifiers = _keymapCaptureKeyState.Modifiers;
        if (Keys.IsModifier(key))
        {
            return;
        }

        if (!TryFormatCapturedKey(key, modifiers, out var gesture))
        {
            return;
        }

        _keymapCapturedGesture = gesture;
        _keymapCapturedGestureDisplay = FormatGesture(gesture);
        var conflict = FindKeymapConflict(_capturingKeymapActionId, gesture);
        _keymapConflictText = conflict is null ? string.Empty : string.Format(Loc.Instance["keymap.conflict"], conflict);
    }

    private static bool TryFormatCapturedKey(int key, KeyModifiers modifiers, out string gesture)
    {
        string? keyToken = key switch
        {
            Keys.Backquote => "OemTilde",
            Keys.LeftBracket => "OemOpenBrackets",
            Keys.RightBracket => "OemCloseBrackets",
            Keys.Period => "OemPeriod",
            Keys.Minus => "OemMinus",
            Keys.EqualsSign => "OemPlus",
            Keys.Slash => "OemQuestion",
            Keys.Backslash => "OemPipe",
            Keys.Semicolon => "OemSemicolon",
            Keys.Quote => "OemQuotes",
            Keys.Comma => "OemComma",
            Keys.Enter or Keys.KeypadEnter => "Return",
            Keys.Tab => "Tab",
            Keys.Escape => "Escape",
            Keys.Space => "Space",
            Keys.Backspace => "Back",
            Keys.Delete => "Delete",
            Keys.Insert => "Insert",
            Keys.Home => "Home",
            Keys.End => "End",
            Keys.PageUp => "PageUp",
            Keys.PageDown => "PageDown",
            Keys.Up => "Up",
            Keys.Down => "Down",
            Keys.Left => "Left",
            Keys.Right => "Right",
            Keys.Application or Keys.Menu => "Apps",
            Keys.BrowserBack => "BrowserBack",
            Keys.BrowserForward => "BrowserForward",
            >= Keys.F1 and <= Keys.F12 => Keys.Name(key),
            >= Keys.A and <= Keys.Z => char.ToUpperInvariant((char)key).ToString(),
            Keys.D0 => "D0",
            Keys.D1 => "D1",
            Keys.D2 => "D2",
            Keys.D3 => "D3",
            Keys.D4 => "D4",
            Keys.D5 => "D5",
            Keys.D6 => "D6",
            Keys.D7 => "D7",
            Keys.D8 => "D8",
            Keys.D9 => "D9",
            _ => null,
        };
        if (keyToken is null)
        {
            gesture = string.Empty;
            return false;
        }

        var parts = new List<string>(5);
        if (modifiers.HasFlag(KeyModifiers.Ctrl))
        {
            parts.Add("Ctrl");
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            parts.Add("Meta");
        }

        parts.Add(keyToken);
        gesture = string.Join('+', parts);
        return true;
    }

    [Command]
    private void ConfirmKeymapRebind()
    {
        if (string.IsNullOrEmpty(_capturingKeymapActionId))
        {
            return;
        }

        if (_keymapCapturedGesture.Length == 0)
        {
            return;
        }

        _keymapOverridesMap[_capturingKeymapActionId] = _keymapCapturedGesture;
        _capturingKeymapActionId = null;
        _keymapConflictText = string.Empty;
        _keymapCapturedGesture = string.Empty;
        _keymapCapturedGestureDisplay = string.Empty;
        PersistKeymapOverrides();
    }

    [Command]
    private void CancelKeymapRebind()
    {
        _capturingKeymapActionId = null;
        _keymapConflictText = string.Empty;
        _keymapCapturedGesture = string.Empty;
        _keymapCapturedGestureDisplay = string.Empty;
    }

    [Command]
    private void ResetKeymapRow(int catalogIdx)
    {
        if (catalogIdx < 0 || catalogIdx >= ForgeKeymapCatalog.Defs.Length)
        {
            return;
        }

        var actionId = ForgeKeymapCatalog.Defs[catalogIdx].ActionId;
        if (string.Equals(_capturingKeymapActionId, actionId, StringComparison.Ordinal))
        {
            CancelKeymapRebind();
        }

        if (_keymapOverridesMap.Remove(actionId))
        {
            PersistKeymapOverrides();
        }
    }

    [Command]
    private void ResetAllKeymaps()
    {
        _keymapOverridesMap.Clear();
        _capturingKeymapActionId = null;
        _keymapConflictText = string.Empty;
        _keymapCapturedGesture = string.Empty;
        _keymapCapturedGestureDisplay = string.Empty;
        PersistKeymapOverrides();
    }

    private static bool KeymapSameGroup(ForgeKeymapDef left, ForgeKeymapDef right) =>
        left.EditorAndViewConflictGroup == right.EditorAndViewConflictGroup;

    private string? FindKeymapConflict(string actionId, string normalizedGesture)
    {
        ForgeKeymapDef? captureDef = null;
        for (var i = 0; i < ForgeKeymapCatalog.Defs.Length; i++)
        {
            if (string.Equals(ForgeKeymapCatalog.Defs[i].ActionId, actionId, StringComparison.Ordinal))
            {
                captureDef = ForgeKeymapCatalog.Defs[i];
                break;
            }
        }

        if (captureDef is not { } current)
        {
            return null;
        }

        for (var i = 0; i < ForgeKeymapCatalog.Defs.Length; i++)
        {
            var other = ForgeKeymapCatalog.Defs[i];
            if (string.Equals(other.ActionId, actionId, StringComparison.Ordinal) || !KeymapSameGroup(current, other))
            {
                continue;
            }

            if (string.Equals(NormalizeGestureText(GetEffectiveGesture(other)), normalizedGesture, StringComparison.Ordinal))
            {
                return other.Title;
            }
        }

        return null;
    }

    private static string NormalizeGestureText(string? text) =>
        TryNormalizeGestureText(text, out var gesture) ? gesture : string.Empty;

    private static bool TryNormalizeGestureText(string? text, out string gesture)
    {
        gesture = string.Empty;
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        var parts = raw.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        if (!TryNormalizeKeyToken(parts[^1], out var key))
        {
            return false;
        }

        var ctrl = false;
        var shift = false;
        var alt = false;
        var meta = false;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    ctrl = true;
                    break;
                case "shift":
                    shift = true;
                    break;
                case "alt":
                case "option":
                    alt = true;
                    break;
                case "meta":
                case "cmd":
                case "win":
                case "super":
                    meta = true;
                    break;
                default:
                    return false;
            }
        }

        var modifiers = new List<string>(5);
        if (ctrl)
        {
            modifiers.Add("Ctrl");
        }

        if (shift)
        {
            modifiers.Add("Shift");
        }

        if (alt)
        {
            modifiers.Add("Alt");
        }

        if (meta)
        {
            modifiers.Add("Meta");
        }

        modifiers.Add(key);
        gesture = string.Join('+', modifiers);
        return true;
    }

    private static bool TryNormalizeKeyToken(string token, out string canonical)
    {
        canonical = string.Empty;
        if (token.Length == 0)
        {
            return false;
        }

        switch (token)
        {
            case "`":
            case "~":
                canonical = "Oem3";
                return true;
            case "[":
            case "{":
                canonical = "Oem4";
                return true;
            case "]":
            case "}":
                canonical = "OemCloseBrackets";
                return true;
            case ".":
            case ">":
                canonical = "OemPeriod";
                return true;
            case ",":
            case "<":
                canonical = "OemComma";
                return true;
            case "/":
            case "?":
                canonical = "OemQuestion";
                return true;
            case "-":
            case "_":
                canonical = "OemMinus";
                return true;
            case "=":
                canonical = "OemPlus";
                return true;
            case "\\":
            case "|":
                canonical = "OemPipe";
                return true;
            case ";":
            case ":":
                canonical = "OemSemicolon";
                return true;
            case "'":
            case "\"":
                canonical = "OemQuotes";
                return true;
        }

        if (token.Length == 1)
        {
            var ch = token[0];
            if (char.IsAsciiLetter(ch))
            {
                canonical = char.ToUpperInvariant(ch).ToString();
                return true;
            }

            if (char.IsAsciiDigit(ch))
            {
                canonical = string.Concat("D", ch.ToString());
                return true;
            }

            return false;
        }

        var lower = token.ToLowerInvariant();
        switch (lower)
        {
            case "space":
            case "spacebar":
                canonical = "Space";
                return true;
            case "enter":
            case "return":
                canonical = "Return";
                return true;
            case "escape":
            case "esc":
                canonical = "Escape";
                return true;
            case "tab":
                canonical = "Tab";
                return true;
            case "backspace":
            case "back":
                canonical = "Back";
                return true;
            case "delete":
            case "del":
                canonical = "Delete";
                return true;
            case "insert":
            case "ins":
                canonical = "Insert";
                return true;
            case "home":
                canonical = "Home";
                return true;
            case "end":
                canonical = "End";
                return true;
            case "pageup":
                canonical = "PageUp";
                return true;
            case "pagedown":
                canonical = "PageDown";
                return true;
            case "up":
                canonical = "Up";
                return true;
            case "down":
                canonical = "Down";
                return true;
            case "left":
                canonical = "Left";
                return true;
            case "right":
                canonical = "Right";
                return true;
            case "apps":
            case "application":
            case "menu":
                canonical = "Apps";
                return true;
            case "oemtilde":
            case "oem3":
            case "backquote":
                canonical = "OemTilde";
                return true;
            case "oemopenbrackets":
            case "oem4":
            case "leftbracket":
                canonical = "OemOpenBrackets";
                return true;
            case "oemclosebrackets":
            case "oem6":
            case "rightbracket":
                canonical = "OemCloseBrackets";
                return true;
            case "oemperiod":
            case "period":
                canonical = "OemPeriod";
                return true;
            case "oemcomma":
            case "comma":
                canonical = "OemComma";
                return true;
            case "oemquestion":
            case "oem2":
            case "slash":
                canonical = "OemQuestion";
                return true;
            case "oemminus":
            case "minus":
                canonical = "OemMinus";
                return true;
            case "oemplus":
            case "equal":
            case "equals":
            case "equalssign":
                canonical = "OemPlus";
                return true;
            case "oempipe":
            case "oem5":
            case "pipe":
                canonical = "OemPipe";
                return true;
            case "oemsemicolon":
            case "oem1":
            case "semicolon":
                canonical = "OemSemicolon";
                return true;
            case "oemquotes":
            case "oem7":
            case "quote":
                canonical = "OemQuotes";
                return true;
            case "oembackslash":
            case "oem102":
            case "backslash":
                canonical = "OemBackslash";
                return true;
            case "oem8":
                canonical = "Oem8";
                return true;
            case "printscreen":
                canonical = "PrintScreen";
                return true;
            case "scroll":
                canonical = "Scroll";
                return true;
            case "pause":
                canonical = "Pause";
                return true;
            case "capslock":
                canonical = "CapsLock";
                return true;
            case "numlock":
                canonical = "NumLock";
                return true;
            case "clear":
                canonical = "Clear";
                return true;
        }

        if (lower.Length is 2 or 3 && lower[0] == 'f' && int.TryParse(lower.AsSpan(1), out var fn) && fn is >= 1 and <= 24)
        {
            canonical = "F" + fn.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (lower.Length == 2 && lower[0] == 'd' && char.IsAsciiDigit(lower[1]))
        {
            canonical = "D" + lower[1];
            return true;
        }

        if (lower.StartsWith("numpad", StringComparison.Ordinal) && lower.Length > 6)
        {
            var suffix = lower[6..];
            if (suffix is "0" or "1" or "2" or "3" or "4" or "5" or "6" or "7" or "8" or "9" or
                "add" or "subtract" or "multiply" or "divide" or "decimal" or "enter")
            {
                canonical = string.Concat(token.AsSpan(0, 6), char.ToUpperInvariant(suffix[0]).ToString(), suffix.AsSpan(1));
                return true;
            }
        }

        return false;
    }

    private static string FormatGesture(string gesture)
    {
        var normalized = NormalizeGestureText(gesture);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var sep = normalized.LastIndexOf('+');
        var key = sep < 0 ? normalized : normalized[(sep + 1)..];
        var pretty = key switch
        {
            "OemTilde" => "`",
            "OemOpenBrackets" => "[",
            "OemCloseBrackets" => "]",
            "OemPeriod" => ".",
            "OemComma" => ",",
            "OemQuestion" => "/",
            "OemMinus" => "-",
            "OemPlus" => "+",
            "OemPipe" => "\\",
            "OemSemicolon" => ";",
            "OemQuotes" => "\"",
            "OemBackslash" => "\\",
            "Back" => "Backspace",
            "Up" => "Up Arrow",
            "Down" => "Down Arrow",
            "Left" => "Left Arrow",
            "Right" => "Right Arrow",
            _ when key.Length == 2 && key[0] == 'D' && char.IsAsciiDigit(key[1]) => key[1..],
            _ => key,
        };
        return sep < 0 ? pretty : string.Concat(normalized.AsSpan(0, sep + 1), pretty);
    }

    private void RefreshKeymapDisplayCache()
    {
        if (_keymapEffectiveDisplays.Length != ForgeKeymapCatalog.Defs.Length)
        {
            _keymapEffectiveDisplays = new string[ForgeKeymapCatalog.Defs.Length];
            _keymapDefaultLabels = new string[ForgeKeymapCatalog.Defs.Length];
        }

        for (var i = 0; i < ForgeKeymapCatalog.Defs.Length; i++)
        {
            var def = ForgeKeymapCatalog.Defs[i];
            _keymapEffectiveDisplays[i] = FormatGesture(GetEffectiveGesture(def));
            _keymapDefaultLabels[i] = string.Format(Loc.Instance["keymap.defaultGesture"], FormatGesture(def.DefaultGesture));
        }
    }

    private void PersistKeymapOverrides()
    {
        var arr = new string[_keymapOverridesMap.Count];
        var idx = 0;
        foreach (var kv in _keymapOverridesMap)
        {
            arr[idx++] = kv.Key + "|" + kv.Value;
        }

        Array.Sort(arr, StringComparer.Ordinal);
        _prefs = _prefs with { KeymapOverrides = arr };
        RefreshKeymapDisplayCache();
        SavePreferences(string.Empty);
    }

    private string GetEffectiveGesture(ForgeKeymapDef def)
    {
        if (_keymapOverridesMap.TryGetValue(def.ActionId, out var custom) &&
            TryNormalizeGestureText(custom, out var normalized))
        {
            return normalized;
        }

        return NormalizeGestureText(def.DefaultGesture);
    }

    [Command]
    private void SelectSpeechProtocol(int idx) => _speechProtocolIndex = Math.Clamp(idx, 0, 1);

    [Command]
    private void SelectSpeechMic(int idx)
    {
        _speechMicIndex = Math.Clamp(idx, 0, Math.Max(0, _speechMicrophoneTokens.Length - 1));
        _openDropdownId = 0;
    }

    [Command]
    private async void ToggleSpeechTestMic()
    {
        if (_speechTestRecorder is not null)
        {
            StopSpeechTest();
            return;
        }

        var recorder = new Forge.App.Cushty.Speech.SoundFlowSpeechRecorder();
        var device = _speechMicrophoneTokens.Length > 0
            ? _speechMicrophoneTokens[Math.Clamp(_speechMicIndex, 0, _speechMicrophoneTokens.Length - 1)]
            : string.Empty;
        Action<float> handler = level => Post(SetSpeechMicLevelCommand(Math.Clamp(level, 0f, 1f)));
        recorder.LevelChanged += handler;
        _speechTestRecorder = recorder;
        _speechTestLevelHandler = handler;
        _speechTestingMic = false;
        _speechMicLevel = 0f;
        _speechTestError = string.Empty;

        try
        {
            await Task.Run(() => recorder.Start(string.IsNullOrEmpty(device) ? null : device)).ConfigureAwait(true);
            if (ReferenceEquals(_speechTestRecorder, recorder))
            {
                _speechTestingMic = true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ReferenceEquals(_speechTestRecorder, recorder))
            {
                StopSpeechTest();
                _speechTestError = ex.Message;
            }
        }
    }

    [Command]
    private void SetSpeechMicLevel(float level)
    {
        if (_speechTestingMic)
        {
            _speechMicLevel = level;
        }
    }

    private void StopSpeechTest()
    {
        var recorder = _speechTestRecorder;
        if (recorder is null)
        {
            return;
        }

        _speechTestRecorder = null;
        if (_speechTestLevelHandler is { } handler)
        {
            recorder.LevelChanged -= handler;
            _speechTestLevelHandler = null;
        }

        _speechTestingMic = false;
        _speechMicLevel = 0f;
        try
        {
            recorder.Abort();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _speechTestError = ex.Message;
        }

        recorder.Dispose();
    }

    [Command]
    private async void SaveSpeechSettings()
    {
        if (_speechSaving)
        {
            return;
        }

        var baseUrl = _speechBaseUrlEditor.Text.ToString().Trim();
        var model = _speechModelEditor.Text.ToString().Trim();
        var newKey = _speechApiKeyEditor.Text.ToString().Trim();
        var updated = new ForgeSpeechSettings(
            Protocol: _speechProtocolIndex == 1 ? "openai-chat-audio" : "openai-transcriptions",
            BaseUrl: baseUrl,
            Model: model,
            Language: _speechLangEditor.Text.ToString().Trim(),
            MicrophoneDevice: _speechMicrophoneTokens.Length > 0
                ? _speechMicrophoneTokens[Math.Clamp(_speechMicIndex, 0, _speechMicrophoneTokens.Length - 1)]
                : string.Empty,
            HasStoredApiKey: _speech.HasStoredApiKey || newKey.Length > 0);

        if (!CanPersist)
        {
            _speech = updated;
            _speechApiKeyEditor.SetText(string.Empty);
            SetSpeechProblem(string.Empty);
            return;
        }

        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        _speechSaving = true;
        try
        {
            var res = await Task.Run(() =>
                ForgeSettingsStore.SaveSpeechSettings(settingsPath, dataDir, updated, newKey.Length > 0 ? newKey : null))
                .ConfigureAwait(true);
            SetSpeechProblem(res.Ok ? string.Empty : res.Message);
            if (res.Ok)
            {
                _speech = updated with { HasStoredApiKey = _speech.HasStoredApiKey || newKey.Length > 0 };
                if (newKey.Length > 0)
                {
                    _speechApiKeyEditor.SetText(string.Empty);
                }
            }
            else
            {
                var hasKey = await Task.Run(() => ForgeSettingsStore.HasStoredSpeechApiKey(dataDir)).ConfigureAwait(true);
                _speech = _speech with { HasStoredApiKey = hasKey };
            }
        }
        finally
        {
            _speechSaving = false;
        }
    }

    // ─── Render: Group 1 ────────────────────────────────────────────────────
    private void RenderAppearanceSection(Ui<Command> ui, ForgePalette p)
    {
        using (BeginGroupCard(ui, p, Loc.Instance["language.section.title"], "card_app_language"))
        {
            using (ui.Row(id: "app_lang_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(12f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["language.section.title"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["language.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                ui.ForgeDropdown(
                    _languageLabels,
                    _languageIndex,
                    _openDropdownId == 1,
                    ToggleDropdownCommand(1),
                    DismissDropdownCommand,
                    SetLanguageCommand,
                    ForgeIcons.ChevronDown,
                    ForgeIcons.Check,
                    minWidth: 180f,
                    id: 1);
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["appearance.theme.title"], "card_app_theme"))
        {
            var themeUiIndex = Array.IndexOf(ThemeModeUiOrder, _themeModeIndex);
            using (ui.Row(id: "app_theme_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f).ItemsCenter())
            {
                ui.ForgeSegmentPicker(ThemeModeLabels.Value, themeUiIndex < 0 ? 0 : themeUiIndex, SelectThemeModeUiCommand, stretch: false, id: "seg_theme");
            }
        }

        RenderFontCard(ui, p, true);
        RenderFontCard(ui, p, false);
    }

    private void RenderFontCard(Ui<Command> ui, ForgePalette p, bool isUi)
    {
        var chain = isUi ? _uiFontChain : _codeFontChain;
        var size = isUi ? _prefs.UiFontSize : _prefs.CodeFontSize;
        var cardId = isUi ? "card_app_uifont" : "card_app_codefont";
        var title = isUi ? Loc.Instance["appearance.ui.title"] : Loc.Instance["appearance.code.title"];
        using (BeginGroupCard(ui, p, title, cardId))
        {
            using (ui.Column().FillWidth())
            {
                using (ui.Column(id: isUi ? "uifont_family_row" : "codefont_family_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(4f))
                {
                    RenderFontChainPicker(ui, p, isUi, chain);

                    ui.Text(isUi ? _uiEffectiveFontText : _codeEffectiveFontText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                RenderGroupDivider(ui, p, 1);

                using (ui.Row(id: isUi ? "uifont_size_row" : "codefont_size_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(10f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["appearance.size"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                    ui.NumberField(
                        isUi ? _uiFontSizeState : _codeFontSizeState,
                        isUi ? UiFontSizeCommittedCommand : CodeFontSizeCommittedCommand,
                        id: isUi ? "uifont_size" : "codefont_size",
                        label: Loc.Instance["appearance.size"]).Width(96f);
                    ui.ForgeLinkButton(Loc.Instance["appearance.reset"], isUi ? ResetUiFontCommand : ResetCodeFontCommand, id: isUi ? "reset_uifont_btn" : "reset_codefont_btn");
                }

                RenderGroupDivider(ui, p, 2);

                using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                {
                    using (ui.Row().FillWidth().Pad(new Edges(12f, 12f, 12f, 12f)).Radius(ForgeMetrics.RadiusMd).Fill(p.SurfaceSubtle))
                    {
                        var previewSize = (float)size / MathF.Max(0.001f, (float)(_prefs.UiFontSize / DefaultUiFontSizePx));
                        if (isUi)
                        {
                            ui.Text(Loc.Instance["appearance.ui.preview"])
                                .Font(ForgeFonts.UiRegular)
                                .FontSize(previewSize)
                                .TextColor(p.TextPrimary)
                                .Wrap();
                        }
                        else
                        {
                            ui.Text(Loc.Instance["appearance.code.preview"])
                                .Font(ForgeFonts.Code)
                                .FontSize(previewSize)
                                .TextColor(p.TextPrimary)
                                .Wrap();
                        }
                    }
                }
            }
        }
    }

    private void RenderFontChainPicker(
        Ui<Command> ui,
        ForgePalette p,
        bool isUi,
        string[] chain)
    {
        var pickerId = isUi ? 1 : 2;
        var isOpen = _fontPickerFor == pickerId;
        var title = Loc.Instance["appearance.family"];
        using (ui.Column(id: isUi ? "uifont_chain_block" : "codefont_chain_block").FillWidth().Gap(ForgeMetrics.Space1))
        {
            ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
            using (ui.Column().FillWidth().Gap(ForgeMetrics.Space1))
            {
                var field = ui.Column(id: isUi ? "uifont_picker_trigger" : "codefont_picker_trigger", role: Role.Button, label: title)
                    .FillWidth()
                    .Radius(ForgeMetrics.RadiusControl)
                    .Fill(p.SurfaceInput)
                    .Border(
                        isOpen ? new Edges(1f, 1f, 1f, 1f) : new Edges(1f, 1f, 1f, 0f),
                        isOpen ? p.BrandAction : p.Border)
                    .Clip()
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .OnKey(Keys.Enter, ToggleFontPickerCommand(pickerId))
                    .OnKey(Keys.Space, ToggleFontPickerCommand(pickerId))
                    .OnKey(Keys.Down, ToggleFontPickerCommand(pickerId))
                    .OnClick(ToggleFontPickerCommand(pickerId));
                if (!isOpen)
                {
                    field.HoverBorder(p.BorderStrong);
                }

                using (field)
                {
                    using (ui.Row().FillWidth().MinHeight(isOpen ? 30f : 29f).Pad(new Edges(5f, 4f, 8f, 4f)).Gap(4f).ItemsCenter())
                    {
                        if (chain.Length == 0)
                        {
                            var emptyKey = !isUi && _uiFontChain.Length > 1
                                ? "appearance.fallbacks.empty.inherits"
                                : "appearance.fallbacks.empty";
                            ui.Text(Loc.Instance[emptyKey]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted).Grow().Ellipsis();
                        }
                        else
                        {
                            using (ui.Row().Grow().MinWidth(0f).Gap(4f).Wrap().ItemsCenter())
                            {
                                for (var t = 0; t < chain.Length; t++)
                                {
                                    var tag = chain[t];
                                    var installed = !_fontCatalogLoaded || _installedFontSet.Contains(tag);
                                    using (var row = ui.Row(id: (isUi ? 5700 : 5900) + t)
                                        .MinHeight(20f)
                                        .Pad(new Edges(6f, 0f, 1f, 0f))
                                        .Gap(4f)
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .Fill(installed ? p.BrandTint : ColorF.Transparent)
                                        .Border(1f, installed ? p.BrandTintBorder : p.Border)
                                        .BorderLine(installed ? BorderLine.Solid : BorderLine.Dashed)
                                        .ItemsCenter())
                                    {
                                        ui.Text(tag).FontSize(ForgeMetrics.FontSizeSm).TextColor(installed ? p.BrandAction : p.TextMuted);
                                        ui.ForgeIconButton(
                                            ForgeIcons.Close,
                                            tag,
                                            RemoveFontFallbackCommand((isUi ? 0 : 100000) + t),
                                            size: ForgeIconButtonSize.Small,
                                            isAccent: true,
                                            id: (isUi ? 5800 : 6000) + t);
                                    }
                                }
                            }
                        }

                        ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(isOpen ? p.BrandAction : p.TextMuted).Decorative();
                    }

                    if (!isOpen)
                    {
                        ui.Box().FillWidth().Height(1f).Margin(new Edges(1f, 0f, 1f, 0f)).Fill(p.FieldEdge);
                    }
                }

                if (isOpen)
                {
                    using (ui.ForgeFlyout(
                        DismissFontPickerCommand,
                        placement: PopupPlacement.Below,
                        minWidth: 420f,
                        maxWidth: 420f,
                        maxHeight: 420f,
                        scrollableItems: false,
                        id: isUi ? "uifont_picker_popup" : "codefont_picker_popup"))
                    {
                        ui.ForgeTextField(_fontPickerSearchEditor, Loc.Instance["appearance.family.search"], leadingIcon: ForgeIcons.Search, onChange: FontPickerSearchChangedCommand, onSubmit: PickFirstFontMatchCommand, onEscape: DismissFontPickerCommand, id: "font_picker_search");
                        if (_fontCatalogLoaded)
                        {
                            var filtered = isUi ? _fontPickerFilteredUi : _fontPickerFilteredCode;
                            if (filtered.Length == 0)
                            {
                                ui.Text(Loc.Instance["appearance.family.noMatch"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(8f, 8f, 8f, 8f));
                            }
                            else
                            {
                                var listHeight = MathF.Min(filtered.Length * 28f, ForgeMetrics.MenuMaxHeight - 80f);
                                using (Container<Command> fontList = ui.Column(id: isUi ? "uifont_picker_list" : "codefont_picker_list")
                                    .FillWidth()
                                    .Height(listHeight)
                                    .Gap(0f)
                                    .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                                    .Virtualize(filtered.Length, 28f))
                                {
                                    foreach (int rowIndex in fontList.RowsOnScreen)
                                    {
                                        if ((uint)rowIndex >= (uint)filtered.Length)
                                        {
                                            continue;
                                        }

                                        var fontIndex = filtered[rowIndex];
                                        var familyName = _installedFontFamilies[fontIndex];
                                        var order = -1;
                                        for (var f = 0; f < chain.Length; f++)
                                        {
                                            if (string.Equals(chain[f], familyName, StringComparison.OrdinalIgnoreCase))
                                            {
                                                order = f;
                                                break;
                                            }
                                        }

                                        var selected = order >= 0;
                                        var disabled = !selected && chain.Length >= ForgeFontChain.MaxFamilies;
                                        var row = ui.Row(id: 8000 + fontIndex, role: Role.Option, label: familyName)
                                            .FillWidth()
                                            .MinHeight(28f)
                                            .Pad(new Edges(8f, 4f, 8f, 4f))
                                            .Gap(8f)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                                            .ItemsCenter();
                                        if (disabled)
                                        {
                                            row.Disabled(true).Opacity(0.45f);
                                        }
                                        else
                                        {
                                            row.HoverFill(p.SurfaceHover)
                                                .Cursor(PointerCursor.Pointer)
                                                .Focusable(true)
                                                .FocusRing(true)
                                                .OnClick(ToggleFontFallbackCommand((isUi ? 0 : 100000) + fontIndex));
                                        }

                                        using (row)
                                        {
                                            ui.Text(familyName).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Grow().Ellipsis();
                                            if (selected)
                                            {
                                                using (ui.Row().Size(16f).Radius(8f).Fill(p.BrandTintStrong).ItemsCenter().Justify(Justify.Center))
                                                {
                                                    ui.Text(ui.Format($"{order + 1}")).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            ui.Text(Loc.Instance["appearance.family.loading"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(8f, 8f, 8f, 8f));
                        }

                        if (_fontPickerHint.Length > 0)
                        {
                            ui.Text(_fontPickerHint).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                }
            }

            ui.Text(Loc.Instance["appearance.fallbacks.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
        }
    }

    private void RenderEditorSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["settings.path.editor"], Loc.Instance["editor.settings.hint"]);

        using (BeginGroupCard(ui, p, Loc.Instance["settings.path.editor"], "card_ed_layout"))
        {
            RenderNumericRow(ui, p, Loc.Instance["editor.settings.indentation"], string.Empty, _prefs.EditorIndentationSize, 1, 8, 1, "ed_indent");
            RenderGroupDivider(ui, p, 1);
            using (ui.Row(id: "ed_rulers_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["editor.settings.rulers"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["editor.settings.rulersHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(220f))
                {
                    ui.ForgeTextField(_editorRulersEditor, string.Empty, onChange: EditorRulersChangedCommand, id: "ed_rulers_input", ariaLabel: Loc.Instance["editor.settings.rulers"]);
                }
            }

            RenderGroupDivider(ui, p, 2);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.lineNumbers"], string.Empty, _prefs.EditorShowLineNumbers, 1, ToggleEditorFlagCommand(1));
            RenderGroupDivider(ui, p, 3);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.wordWrap"], string.Empty, _prefs.EditorWordWrap, 2, ToggleEditorFlagCommand(2));
            RenderGroupDivider(ui, p, 4);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.tabsToSpaces"], string.Empty, _prefs.EditorTabsToSpaces, 3, ToggleEditorFlagCommand(3));
            RenderGroupDivider(ui, p, 5);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.currentLine"], string.Empty, _prefs.EditorHighlightCurrentLine, 4, ToggleEditorFlagCommand(4));
            RenderGroupDivider(ui, p, 6);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.scrollBelow"], string.Empty, _prefs.EditorScrollBelowDocument, 5, ToggleEditorFlagCommand(5));
            RenderGroupDivider(ui, p, 7);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.hyperlinks"], string.Empty, _prefs.EditorHyperlinks, 6, ToggleEditorFlagCommand(6));
            RenderGroupDivider(ui, p, 8);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.folding"], string.Empty, _prefs.EditorAutoFolding, 7, ToggleEditorFlagCommand(7));
            RenderGroupDivider(ui, p, 9);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.inlayHints"], string.Empty, _prefs.EditorShowInlayHints, 8, ToggleEditorFlagCommand(8));
            RenderGroupDivider(ui, p, 10);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.spaces"], string.Empty, _prefs.EditorShowSpaces, 9, ToggleEditorFlagCommand(9));
            RenderGroupDivider(ui, p, 11);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.tabs"], string.Empty, _prefs.EditorShowTabs, 10, ToggleEditorFlagCommand(10));
            RenderGroupDivider(ui, p, 12);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.endOfLine"], string.Empty, _prefs.EditorShowEndOfLine, 11, ToggleEditorFlagCommand(11));
            RenderGroupDivider(ui, p, 13);
            RenderToggleRow(ui, p, Loc.Instance["editor.settings.controlCharacters"], string.Empty, _prefs.EditorShowControlCharacters, 12, ToggleEditorFlagCommand(12));
        }

        using (BeginGroupCard(ui, p, Loc.Instance["files.preview.settings.sectionTitle"], "card_ed_files"))
        {
            using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
            {
                ui.Text(Loc.Instance["files.preview.settings.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["files.preview.settings.rows"], string.Empty, _prefs.FilesCsvMaxRows, 100, 100000, 100, "files_csv");
            RenderGroupDivider(ui, p, 2);
            RenderNumericRow(ui, p, Loc.Instance["files.preview.settings.notebookKilobytes"], string.Empty, _prefs.FilesNotebookOutputKilobytes, 1, 1024, 4, "files_nb");
            RenderGroupDivider(ui, p, 3);
            RenderNumericRow(ui, p, Loc.Instance["files.preview.settings.imageLimit"], string.Empty, _prefs.FilesImagePreviewMaxMegabytes, 1, 256, 1, "files_img");
            RenderGroupDivider(ui, p, 4);
            using (ui.Column(id: "ed_mermaid_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(4f))
            {
                ui.Text(Loc.Instance["chat.settings.mermaidTypes"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                using (ui.Column().FillWidth().Gap(ForgeMetrics.Space1))
                {
                    var field = ui.Column(id: "mermaid_picker_trigger", role: Role.Button, label: Loc.Instance["chat.settings.mermaidTypes"])
                        .FillWidth()
                        .Radius(ForgeMetrics.RadiusControl)
                        .Fill(p.SurfaceInput)
                        .Border(
                            _mermaidPickerOpen ? new Edges(1f, 1f, 1f, 1f) : new Edges(1f, 1f, 1f, 0f),
                            _mermaidPickerOpen ? p.BrandAction : p.Border)
                        .Clip()
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnKey(Keys.Enter, ToggleMermaidPickerCommand)
                        .OnKey(Keys.Space, ToggleMermaidPickerCommand)
                        .OnKey(Keys.Down, ToggleMermaidPickerCommand)
                        .OnClick(ToggleMermaidPickerCommand);
                    if (!_mermaidPickerOpen)
                    {
                        field.HoverBorder(p.BorderStrong);
                    }

                    using (field)
                    {
                        using (ui.Row().FillWidth().MinHeight(_mermaidPickerOpen ? 30f : 29f).Pad(new Edges(5f, 4f, 8f, 4f)).Gap(4f).ItemsCenter())
                        {
                            if (_mermaidTagOrder.Count == 0)
                            {
                                ui.Text(Loc.Instance["chat.settings.mermaidTypesEmpty"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted).Grow().Ellipsis();
                            }
                            else
                            {
                                using (ui.Row().Grow().MinWidth(0f).Gap(4f).Wrap().ItemsCenter())
                                {
                                    for (var t = 0; t < _mermaidTagOrder.Count; t++)
                                    {
                                        var tokenIndex = _mermaidTagOrder[t];
                                        if ((uint)tokenIndex >= (uint)MermaidTypeTokens.Length)
                                        {
                                            continue;
                                        }

                                        var tagName = MermaidTypeTokens[tokenIndex];
                                        using (ui.Row(id: 5500 + t).MinHeight(20f).Pad(new Edges(6f, 0f, 1f, 0f)).Gap(4f).Radius(ForgeMetrics.RadiusSm).Fill(p.BrandTint).Border(1f, p.BrandTintBorder).ItemsCenter())
                                        {
                                            ui.Text(tagName).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.BrandAction);
                                            ui.ForgeIconButton(
                                                ForgeIcons.Close,
                                                tagName,
                                                ToggleMermaidTypeCommand(tokenIndex),
                                                size: ForgeIconButtonSize.Small,
                                                isAccent: true,
                                                id: 5600 + t);
                                        }
                                    }
                                }
                            }

                            ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(_mermaidPickerOpen ? p.BrandAction : p.TextMuted).Decorative();
                        }

                        if (!_mermaidPickerOpen)
                        {
                            ui.Box().FillWidth().Height(1f).Margin(new Edges(1f, 0f, 1f, 0f)).Fill(p.FieldEdge);
                        }
                    }

                    if (_mermaidPickerOpen)
                    {
                        using (ui.ForgeFlyout(
                            DismissMermaidPickerCommand,
                            placement: PopupPlacement.Below,
                            minWidth: 420f,
                            maxWidth: 420f,
                            maxHeight: 420f,
                            scrollableItems: false,
                            id: "mermaid_picker_popup"))
                        {
                            ui.ForgeTextField(
                                _mermaidSearchEditor,
                                Loc.Instance["chat.settings.mermaidTypesSearch"],
                                leadingIcon: ForgeIcons.Search,
                                onChange: MermaidSearchChangedCommand,
                                onSubmit: PickFirstMermaidMatchCommand,
                                onEscape: DismissMermaidPickerCommand,
                                id: "mermaid_picker_search");
                            var filter = _mermaidSearchEditor.Text;
                            var matchCount = 0;
                            for (var i = 0; i < MermaidTypeTokens.Length; i++)
                            {
                                if (filter.IsEmpty || MermaidTypeTokens[i].AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
                                {
                                    matchCount++;
                                }
                            }

                            if (matchCount == 0)
                            {
                                ui.Text(Loc.Instance["appearance.family.noMatch"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Pad(new Edges(8f, 8f, 8f, 8f));
                            }
                            else
                            {
                                var listHeight = MathF.Min(matchCount * 28f, ForgeMetrics.MenuMaxHeight);
                                using (ui.Column(id: "mermaid_picker_list").FillWidth().Height(listHeight).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                                {
                                    for (var i = 0; i < MermaidTypeTokens.Length; i++)
                                    {
                                        var token = MermaidTypeTokens[i];
                                        if (!filter.IsEmpty && !token.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
                                        {
                                            continue;
                                        }

                                        var order = _mermaidTagOrder.IndexOf(i);
                                        var selected = order >= 0;
                                        using (ui.Row(id: 7500 + i, role: Role.Option, label: token)
                                            .FillWidth()
                                            .MinHeight(28f)
                                            .Pad(new Edges(8f, 4f, 8f, 4f))
                                            .Gap(8f)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                                            .HoverFill(p.SurfaceHover)
                                            .Cursor(PointerCursor.Pointer)
                                            .Focusable(true)
                                            .FocusRing(true)
                                            .ItemsCenter()
                                            .OnClick(ToggleMermaidTypeCommand(i)))
                                        {
                                            ui.Text(token).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Grow().Ellipsis();
                                            if (selected)
                                            {
                                                using (ui.Row().Size(16f).Radius(8f).Fill(p.BrandTintStrong).ItemsCenter().Justify(Justify.Center))
                                                {
                                                    ui.Text(ui.Format($"{order + 1}")).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction);
                                                }
                                            }
                                        }
                                    }
                                }
                            }

                            ui.Text(Loc.Instance["chat.settings.mermaidTypesPicker"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                }

                ui.Text(Loc.Instance["chat.settings.mermaidTypesHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["palette.settings.title"], "card_ed_palette"))
        {
            RenderNumericRow(ui, p, Loc.Instance["palette.settings.limit"], _paletteLimitHint, _prefs.PalettePerSourceLimit, 10, 500, 1, "palette_limit");
        }
    }

    private void RenderTerminalSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["settings.section.terminal"], Loc.Instance["settings.section.terminal.subtitle"]);

        using (BeginGroupCard(ui, p, Loc.Instance["settings.terminal.group.appearance"], "card_term_font"))
        {
            using (ui.Row(id: "term_font_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["terminal.settings.fontFamily"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["terminal.settings.fontsHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(220f))
                {
                    ui.ForgeTextField(_termFontEditor, Loc.Instance["terminal.settings.fontFamily.placeholder"], onChange: TerminalTextFieldsChangedCommand, id: "term_font_input", ariaLabel: Loc.Instance["terminal.settings.fontFamily"], mono: true);
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Row(id: "term_size_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                ui.Text(Loc.Instance["terminal.settings.fontSize"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                using (ui.Column().Width(132f))
                {
                    ui.ForgeTextField(_termSizeEditor, string.Empty, onChange: TerminalFontSizeChangedCommand, id: "term_size_input", ariaLabel: Loc.Instance["terminal.settings.fontSize"]);
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["settings.terminal.group.shell"], "card_term_shell"))
        {
            using (ui.Row(id: "term_shell_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    using (ui.Row().Gap(6f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["terminal.settings.shell"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                        ui.ForgeGroupBadge(Loc.Instance["settings.badge.newTerminal"], ForgeTone.Warning);
                    }

                    ui.Text(Loc.Instance["terminal.settings.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(220f))
                {
                    ui.ForgeTextField(_termShellEditor, "pwsh", onChange: TerminalTextFieldsChangedCommand, id: "term_shell_input", ariaLabel: Loc.Instance["terminal.settings.shell"], mono: true);
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Row(id: "term_args_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Row().Grow().Gap(6f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["terminal.settings.arguments"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.ForgeGroupBadge(Loc.Instance["settings.badge.newTerminal"], ForgeTone.Warning);
                }

                using (ui.Column().Width(220f))
                {
                    ui.ForgeTextField(_termArgsEditor, "-l", onChange: TerminalTextFieldsChangedCommand, id: "term_args_input", ariaLabel: Loc.Instance["terminal.settings.arguments"], mono: true);
                }
            }

            RenderGroupDivider(ui, p, 2);
            using (ui.Row(id: "term_scrollback_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                ui.Text(Loc.Instance["terminal.settings.scrollback"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                ui.NumberField(NumberStateFor("term_scrollback", _prefs.TerminalScrollbackLines, 1000, 100000, 1000), CommitNumberFieldCommand("term_scrollback"), id: "term_scrollback", label: Loc.Instance["terminal.settings.scrollback"]).Width(132f);
            }
        }
    }

    private void RenderKeymapSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionSubtitle(ui, p, Loc.Instance["keymap.hint"]);

        using (ui.Row(id: "km_toolbar").FillWidth().Gap(12f).ItemsCenter())
        {
            ui.ForgeTextField(_keymapSearchEditor, Loc.Instance["keymap.search.placeholder"], grow: true, id: "km_search");
            var canResetAll = _keymapOverridesMap.Count > 0;
            var resetAll = ui.Row(id: "km_reset_all", role: Role.Button, label: Loc.Instance["keymap.resetAll"])
                .MinHeight(28f)
                .PadX(8f)
                .Radius(ForgeMetrics.RadiusButton)
                .Fill(p.CardBg)
                .Border(1f, p.Border)
                .TextColor(p.StatusError)
                .ItemsCenter()
                .Justify(Justify.Center)
                .Focusable(canResetAll)
                .FocusRing(canResetAll);
            if (canResetAll)
            {
                resetAll.HoverFill(p.SurfaceHover)
                    .HoverBorder(1f, p.Border)
                    .PressedFill(p.IconButtonHover)
                    .Cursor(PointerCursor.Pointer)
                    .OnClick(ResetAllKeymapsCommand);
            }
            else
            {
                resetAll.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
            }

            using (resetAll)
            {
                ui.Text(Loc.Instance["keymap.resetAll"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.StatusError);
            }
        }

        if (!string.IsNullOrEmpty(_capturingKeymapActionId))
        {
            var surface = ui.Column(id: "km_capture_surface", role: Role.Region, label: Loc.Instance["keymap.capture.prompt"])
                .FillWidth()
                .Pad(new Edges(14f, 12f, 14f, 12f))
                .Gap(6f)
                .Radius(ForgeMetrics.RadiusLg)
                .Fill(p.SidebarBg)
                .Border(1f, p.BrandAction)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(FocusKeymapCaptureCommand)
                .OnKey(_keymapCaptureKeyState, CaptureKeymapKeyCommand);
            using (surface)
            {
                ui.Text(Loc.Instance["keymap.capture.prompt"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                if (_keymapCapturedGestureDisplay.Length > 0)
                {
                    ui.Text(_keymapCapturedGestureDisplay).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary);
                }

                if (_keymapConflictText.Length > 0)
                {
                    ui.Text(_keymapConflictText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                }

                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.Spacer();
                    ui.ForgeButton(Loc.Instance["keymap.capture.cancel"], CancelKeymapRebindCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "km_capture_cancel");
                    ui.ForgeButton(Loc.Instance["keymap.capture.confirm"], ConfirmKeymapRebindCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _keymapCapturedGesture.Length == 0, id: "km_capture_ok");
                }
            }
        }

        var filter = _keymapSearchEditor.Text.Trim();
        RenderKeymapScopeCard(ui, p, Loc.Instance["keymap.scope.window"], "card_km_window", filter);
        RenderKeymapScopeCard(ui, p, Loc.Instance["keymap.scope.editor"], "card_km_editor", filter);
        RenderKeymapScopeCard(ui, p, Loc.Instance["keymap.scope.view"], "card_km_view", filter);
    }

    private void RenderKeymapScopeCard(Ui<Command> ui, ForgePalette p, string scope, string cardId, ReadOnlySpan<char> filter)
    {
        using (BeginGroupCard(ui, p, scope, cardId))
        {
            for (var i = 0; i < ForgeKeymapCatalog.Defs.Length; i++)
            {
                var d = ForgeKeymapCatalog.Defs[i];
                if (!string.Equals(d.Scope, scope, StringComparison.Ordinal))
                {
                    continue;
                }

                var gesture = _keymapEffectiveDisplays[i];
                if (!filter.IsEmpty &&
                    !d.Title.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !gesture.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isOverridden = _keymapOverridesMap.ContainsKey(d.ActionId);
                using (ui.Row(id: d.ActionId).FillWidth().BorderBottom(1f, p.Border).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(10f).ItemsCenter())
                {
                    ui.Text(d.Title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Wrap().Grow();

                    var gestureButton = ui.Row(id: 30000 + i, role: Role.Button, label: d.Title)
                        .MinHeight(28f)
                        .MinWidth(110f)
                        .PadX(8f)
                        .Gap(8f)
                        .Radius(ForgeMetrics.RadiusButton)
                        .Fill(p.CardBg)
                        .Border(1f, p.Border)
                        .HoverFill(p.SurfaceHover)
                        .HoverBorder(1f, p.Border)
                        .PressedFill(p.IconButtonHover)
                        .Tooltip(Loc.Instance["keymap.rebind"])
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .ItemsCenter()
                        .OnClick(StartKeymapRebindCommand(i));
                    using (gestureButton)
                    {
                        ui.Text(gesture).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary);
                        if (isOverridden)
                        {
                            ui.Box().Width(1f).Height(14f).Fill(p.Border);
                            ui.Text(_keymapDefaultLabels[i]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                        }
                    }

                    if (isOverridden)
                    {
                        ui.ForgeButton(Loc.Instance["keymap.reset"], ResetKeymapRowCommand(i), tier: ForgeButtonTier.Flat, size: ForgeButtonSize.Small, id: 31000 + i);
                    }
                }
            }
        }
    }

    private void RenderSpeechSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["speech.settings.title"], Loc.Instance["speech.settings.intro"]);

        using (BeginGroupCard(ui, p, Loc.Instance["speech.settings.provider"], "card_speech_api"))
        {
            using (ui.Column(id: "sp_protocol_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["speech.settings.protocol"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                using (ui.Column().Gap(6f))
                {
                    ui.ForgeRadioButton(Loc.Instance["speech.settings.protocol.transcriptions"], _speechProtocolIndex == 0, SelectSpeechProtocolCommand(0), id: "speech_protocol_transcriptions");
                    ui.ForgeRadioButton(Loc.Instance["speech.settings.protocol.chatAudio"], _speechProtocolIndex == 1, SelectSpeechProtocolCommand(1), id: "speech_protocol_chat_audio");
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Column(id: "sp_url_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["speech.settings.baseUrl"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.ForgeTextField(_speechBaseUrlEditor, Loc.Instance["speech.settings.baseUrl.placeholder"], ariaLabel: Loc.Instance["speech.settings.baseUrl"], id: "sp_url", mono: true);
            }

            RenderGroupDivider(ui, p, 2);
            using (ui.Column(id: "sp_key_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["speech.settings.apiKey"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.ForgePasswordField(
                    _speechApiKeyEditor,
                    Loc.Instance["speech.settings.apiKey.placeholder"],
                    id: "sp_key",
                    ariaLabel: Loc.Instance["speech.settings.apiKey"]);
                if (_speech.HasStoredApiKey)
                {
                    ui.Text(Loc.Instance["speech.settings.apiKey.stored"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            RenderGroupDivider(ui, p, 3);
            using (ui.Column(id: "sp_model_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["speech.settings.model"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.ForgeTextField(_speechModelEditor, Loc.Instance["speech.settings.model.placeholder"], ariaLabel: Loc.Instance["speech.settings.model"], id: "sp_model");
            }

            RenderGroupDivider(ui, p, 4);
            using (ui.Column(id: "sp_lang_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["speech.settings.language"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.ForgeTextField(_speechLangEditor, Loc.Instance["speech.settings.language.placeholder"], ariaLabel: Loc.Instance["speech.settings.language"], id: "sp_lang");
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["speech.settings.microphone"], "card_speech_mic"))
        {
            RenderDropdownRow(ui, p, Loc.Instance["speech.settings.microphone"], Loc.Instance["speech.settings.microphone.hint"], _speechMicrophoneLabels, _speechMicIndex, 10, SelectSpeechMicCommand, minWidth: 180f);
            RenderGroupDivider(ui, p, 1);
            using (ui.Column(id: "sp_mic_test_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.ForgeButton(_speechTestingMic ? Loc.Instance["speech.settings.test.stop"] : Loc.Instance["speech.settings.test"], ToggleSpeechTestMicCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "speech_test");
                    if (_speechTestingMic)
                    {
                        using (ui.Row().Width(160f).Height(6f).Radius(3f).Fill(p.SurfaceSubtle).Clip())
                        {
                            if (_speechMicLevel > 0f)
                            {
                                ui.Box().Width(Math.Clamp(_speechMicLevel, 0f, 1f) * 160f).FillHeight().Fill(p.BrandAction);
                            }
                        }
                    }
                }

                if (_speechTestError.Length > 0)
                {
                    ui.Text(_speechTestError).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }
        }

        using (BeginGroupCard(ui, p, string.Empty, "card_speech_save"))
        {
            using (ui.Column().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                using (ui.Row().FillWidth())
                {
                    ui.ForgeButton(Loc.Instance["speech.settings.save"], SaveSpeechSettingsCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _speechSaving, id: "speech_save");
                    ui.Spacer();
                }

                if (_speechProblemDisplay.Length > 0)
                {
                    ui.Text(_speechProblemDisplay).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }
        }
    }
}
