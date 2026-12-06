using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Forge.App.Localization;
using Forge.App.Skills;
using Forge.App.ViewModels;
using Forge.IO;
using Forge.IO.Tools;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Preferences;

/// <summary>
/// Light/dark choice of the whole window; <see cref="System"/> follows the OS theme (Avalonia's
/// <c>ThemeVariant.Default</c>), the other two pin it.
/// </summary>
internal enum ThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>
/// User preferences that apply live (no restart). Owned by <see cref="PreferencesStore"/>, edited only on the UI thread;
/// every setter raises PropertyChanged and the store persists after a short debounce. Values are validated by the
/// setters: an empty font chain means the OS default font family, sizes are clamped to
/// [<see cref="MinFontSize"/>, <see cref="MaxFontSize"/>].
/// </summary>
internal sealed class AppPreferences : ObservableObject
{
    public const double MinFontSize = 9;
    public const double MaxFontSize = 28;
    /// <summary>
    /// The default font chains: one pair per OS, each naming a font that system ships plus the fallback covering the
    /// scripts it does not carry (a CJK face behind the Latin one). The app embeds no font of its own, so every entry has to
    /// come from the OS; a chain is applied in order - the first installed family draws the text and the next one supplies
    /// the glyphs it lacks, because <c>FontFamily</c> turns a comma list into a composite family.
    /// </summary>
    public static string DefaultUiFontFamily { get; } = OperatingSystem.IsWindows()
        ? "Segoe UI, Microsoft YaHei"
        : OperatingSystem.IsMacOS() ? "PingFang SC, Helvetica Neue" : "Noto Sans, DejaVu Sans";

    public static string DefaultCodeFontFamily { get; } = OperatingSystem.IsWindows()
        ? "Consolas, Cascadia Mono"
        : OperatingSystem.IsMacOS() ? "Menlo, Monaco" : "DejaVu Sans Mono, Noto Sans Mono";

    public const double DefaultUiFontSize = 13;
    public const double DefaultCodeFontSize = 13;

    /// <summary>
    /// Which light/dark variant the window wears. The default follows the OS, so a fresh install matches the rest of the
    /// desktop; pinning one of the two is a display choice like the font pair.
    /// </summary>
    public const ThemeMode DefaultTheme = ThemeMode.System;

    /// <summary>Lower bound of the terminal scrollback; below it the ring is too short to scroll a build log.</summary>
    public const int MinScrollbackLines = 1000;
    /// <summary>Upper bound of the terminal scrollback; the emulator caps there too.</summary>
    public const int MaxScrollbackLines = 100000;

    /// <summary>
    /// Lines a fresh terminal keeps. The same order of magnitude as VS Code's <c>terminal.integrated.scrollback</c> (1 000):
    /// each retained line costs its full width in cells, so a high default is paid per open terminal.
    /// </summary>
    public const int DefaultScrollbackLines = 1000;
    /// <summary>The pull-strategy tokens of the <c>preferences</c> section; an unknown token falls back to <see cref="GitPullStrategyFastForwardOnly"/>.</summary>
    public const string GitPullStrategyFastForwardOnly = "ff-only";
    public const string GitPullStrategyRebase = "rebase";
    public const string GitPullStrategyMerge = "merge";
    public const string DefaultGitPullStrategy = GitPullStrategyFastForwardOnly;

    /// <summary>
    /// The tool permission tokens of the <c>preferences</c> section (<c>toolsPermission</c>); an unknown token falls back to
    /// <see cref="ToolsPermissionWorkspace"/>. <see cref="ToolsPermissionWorkspace"/> allows every write and execution inside
    /// the session's workspace and asks about one that names a path outside it; <see cref="ToolsPermissionAll"/> asks about no
    /// tool call at all.
    /// </summary>
    public const string ToolsPermissionWorkspace = "workspace";
    public const string ToolsPermissionAll = "all";
    public const string DefaultToolsPermission = ToolsPermissionWorkspace;
    public const int MinGitNetworkTimeoutSeconds = 10;
    public const int MaxGitNetworkTimeoutSeconds = 600;
    public const int DefaultGitNetworkTimeoutSeconds = 120;
    public const bool DefaultGitStepCommits = true;
    public const int MinGitChecksPollSeconds = 10;
    public const int MaxGitChecksPollSeconds = 300;
    public const int DefaultGitChecksPollSeconds = 30;
    public const int MinGitChecksMaxWaitMinutes = 1;
    public const int MaxGitChecksMaxWaitMinutes = 180;
    public const int DefaultGitChecksMaxWaitMinutes = 30;

    /// <summary>Whether any notification is shown at all (toast in the window, desktop notification in the background).</summary>
    public const bool DefaultNotifications = true;

    /// <summary>Longest a <c>bash</c> call may run unless the model asks for less; clamped to [<see cref=MinToolBashTimeoutSeconds/>, <see cref=MaxToolBashTimeoutSeconds/>].</summary>
    public const int MinToolBashTimeoutSeconds = 1;
    public const int MaxToolBashTimeoutSeconds = 600;
    public const int DefaultToolBashTimeoutSeconds = 120;

    /// <summary>Editor indentation width; clamped to [<see cref="MinEditorIndentationSize"/>, <see cref="MaxEditorIndentationSize"/>].</summary>
    public const int MinEditorIndentationSize = 1;
    public const int MaxEditorIndentationSize = 8;
    public const int DefaultEditorIndentationSize = 4;

    /// <summary>The largest column a ruler may mark; beyond it the ruler would never be reached by a sane line.</summary>
    public const int MaxEditorColumnRuler = 400;

    /// <summary>The three TextMate theme tokens: follow the UI, always light, always dark.</summary>
    public const string EditorThemeAuto = "auto";
    public const string EditorThemeLight = "light";
    public const string EditorThemeDark = "dark";
    public const string DefaultEditorTheme = EditorThemeAuto;

    // Settings the settings pages read. They all live here so a new page only reads them and adds its own section.
    public const int MinAgentsMaxParallelSubAgents = 1;
    public const int MaxAgentsMaxParallelSubAgents = 16;
    public const int DefaultAgentsMaxParallelSubAgents = 4;
    public const bool DefaultOrchestrationEnabled = true;
    public const bool DefaultReviewToolEnabled = false;
    public const bool DefaultStepReviewRequired = true;
    public const bool DefaultPlanApprovalRequired = false;
    public const bool DefaultReviewAutoFix = false;

    /// <summary>
    /// Whether a fix that was just committed is re-reviewed automatically (<c>reviewAutoRereview</c>). On by default: a review
    /// that asked for changes is not answered until somebody reads what changed since, and the host can read that delta without
    /// costing a turn.
    /// </summary>
    public const bool DefaultReviewAutoRereview = true;
    public const int MinReviewAutoFixMaxRounds = 1;
    public const int MaxReviewAutoFixMaxRounds = 10;
    public const int DefaultReviewAutoFixMaxRounds = 3;

    /// <summary>
    /// The thinking steps a review may be pinned to, as the wire names the model tool also uses; empty means the step
    /// <c>BuiltInAgents.Reviewer</c> runs. A value outside this list is not a step and is stored as empty.
    /// </summary>
    public static readonly IReadOnlyList<string> ReviewThinkingSteps = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];
    public const bool DefaultIdleArchiveEnabled = true;
    public const int MinIdleArchiveDays = 1;
    public const int MaxIdleArchiveDays = 365;
    public const int DefaultIdleArchiveDays = 7;
    public const bool DefaultNotificationPermissionReprompt = true;
    public const int MinPalettePerSourceLimit = 10;
    public const int MaxPalettePerSourceLimit = 500;
    public const int DefaultPalettePerSourceLimit = 50;
    public const int MinChatToolImageThumbnailPixels = 64;
    public const int MaxChatToolImageThumbnailPixels = 1024;
    public const int DefaultChatToolImageThumbnailPixels = 256;
    public const bool DefaultChatToolImagesToModel = true;

    /// <summary>How much of one command's output is kept, in kilobytes; clamped to [16, 4096] by the setter.</summary>
    public const int MinToolsBashCaptureKilobytes = 16;
    public const int MaxToolsBashCaptureKilobytes = 4096;
    public const int DefaultToolsBashCaptureKilobytes = 512;

    /// <summary>How many matching lines one search returns; clamped to [1, 10000].</summary>
    public const int MinToolsGrepMaxResults = 1;
    public const int MaxToolsGrepMaxResults = 10000;
    public const int DefaultToolsGrepMaxResults = 1000;

    /// <summary>Directory names a search skips below the path it was given; the default covers the common build layouts.</summary>
    public static string DefaultToolsIgnoredDirectories => ToolOptions.DefaultIgnoredDirectoryText;

    /// <summary>Characters of one tool result that stay inline before the rest becomes an artifact; clamped to [4000, 256000].</summary>
    public const int MinChatArtifactSpillChars = 4000;
    public const int MaxChatArtifactSpillChars = 256000;
    public const int DefaultChatArtifactSpillChars = 16000;

    /// <summary>Characters of that result kept as a preview (head and tail); clamped to [500, 100000].</summary>
    public const int MinChatArtifactPreviewChars = 500;
    public const int MaxChatArtifactPreviewChars = 100000;
    public const int DefaultChatArtifactPreviewChars = 2000;
    public const int MinFilesCsvMaxRows = 100;
    public const int MaxFilesCsvMaxRows = 100000;
    public const int DefaultFilesCsvMaxRows = 1000;
    public const int MinFilesNotebookOutputKilobytes = 1;
    public const int MaxFilesNotebookOutputKilobytes = 1024;
    public const int DefaultFilesNotebookOutputKilobytes = 20;
    public const int MinFilesImagePreviewMaxMegabytes = 1;
    public const int MaxFilesImagePreviewMaxMegabytes = 256;
    public const int DefaultFilesImagePreviewMaxMegabytes = 20;
    public const int MinGitChecksNoChecksConfirmations = 1;
    public const int MaxGitChecksNoChecksConfirmations = 10;
    public const int DefaultGitChecksNoChecksConfirmations = 3;
    public const int MinGitChecksFailureLogTailLines = 20;
    public const int MaxGitChecksFailureLogTailLines = 2000;
    public const int DefaultGitChecksFailureLogTailLines = 200;
    public const int MinGitReviewDiffMaxChars = 1000;
    public const int MaxGitReviewDiffMaxChars = 500000;
    public const int DefaultGitReviewDiffMaxChars = 48000;
    public const int MinGitReviewMaxCommits = 5;
    public const int MaxGitReviewMaxCommits = 500;
    public const int DefaultGitReviewMaxCommits = 50;
    public const int MinGitReviewMaxFiles = 20;
    public const int MaxGitReviewMaxFiles = 2000;
    public const int DefaultGitReviewMaxFiles = 200;
    public const int MinGitReviewFieldMaxChars = 200;
    public const int MaxGitReviewFieldMaxChars = 20000;
    public const int DefaultGitReviewFieldMaxChars = 2000;
    public const int MinMcpRequestTimeoutSeconds = 5;
    public const int MaxMcpRequestTimeoutSeconds = 600;
    public const int DefaultMcpRequestTimeoutSeconds = 60;
    public const int MinMcpReconnectInitialDelaySeconds = 1;
    public const int MaxMcpReconnectInitialDelaySeconds = 60;
    public const int DefaultMcpReconnectInitialDelaySeconds = 1;
    public const int MinMcpToolSearchLimit = 0;
    public const int MaxMcpToolSearchLimit = 1000;
    public const int DefaultMcpToolSearchLimit = 0;
    public const int MinMcpStderrTailLines = 20;
    public const int MaxMcpStderrTailLines = 2000;
    public const int DefaultMcpStderrTailLines = 200;
    public const int MinInspectorLogTailLines = 20;
    public const int MaxInspectorLogTailLines = 1000;
    public const int DefaultInspectorLogTailLines = 200;
    public const int MinChatMermaidTimeoutMilliseconds = 500;
    public const int MaxChatMermaidTimeoutMilliseconds = 30000;
    public const int DefaultChatMermaidTimeoutMilliseconds = 2000;
    public const int MinProjectsCloneTimeoutSeconds = 0;
    public const int MaxProjectsCloneTimeoutSeconds = 3600;
    public const int DefaultProjectsCloneTimeoutSeconds = 0;
    // The per-provider budget (wave W15). The defaults are the limiter's own (<c>ProviderRateLimitPolicy</c>): a fresh
    // profile starts on the loose numbers the core ships, not on a second set that only looks the same.
    public const bool DefaultRateLimitEnabled = true;
    public const int MinRateLimitRequestsPerMinute = 1;
    public const int MaxRateLimitRequestsPerMinute = 100000;
    public const int DefaultRateLimitRequestsPerMinute = 600;
    public const int MinRateLimitTokensPerMinute = 1000;
    public const int MaxRateLimitTokensPerMinute = 1000000000;
    public const int DefaultRateLimitTokensPerMinute = 4000000;
    public const int MinRateLimitAutomationGapSeconds = 0;
    public const int MaxRateLimitAutomationGapSeconds = 600;
    public const int DefaultRateLimitAutomationGapSeconds = 10;

    /// <summary>
    /// One provider override as <c>id|requests|tokens</c>, an empty field meaning "inherit the global number" (wave W15). A
    /// provider id is a lowercase slug (letters, digits, hyphen), so the pipe cannot appear in the key.
    /// </summary>
    public const char RateLimitOverrideSeparator = '|';

    /// <summary>How many fields a stored override entry has.</summary>
    private const int RateLimitOverrideFields = 3;
    public const string DefaultIdleArchiveScope = "automation";
    private static readonly string[] IdleArchiveScopeTokens = ["automation", "all"];
    public const string DefaultUpdatesCheckFrequency = "daily";
    private static readonly string[] UpdatesCheckFrequencyTokens = ["daily", "weekly", "never"];
    public const string DefaultUpdatesChannel = "stable";
    private static readonly string[] UpdatesChannelTokens = ["stable", "beta"];
    // Wave W10/W17 registers the update source, the extension repository index, the keymap overrides, the review mode and
    // the terminal font overrides. The manifest default is this repository's GitHub release asset (user decision 2026-11-15);
    // the repository index starts empty so a fresh profile only shows installed extensions and local zip installs.
    public const string DefaultUpdatesManifestUrl = "https://github.com/zfcflower/Forge/releases/download/manifest/updates.json";
    public const string DefaultExtensionRepositoryUrl = "";
    public const string DefaultReviewMode = "subagent";
    private static readonly string[] ReviewModeTokens = ["subagent", "manual"];
    public const bool DefaultReviewAfterStepCommit = false;
    public const string DefaultTerminalFontFamily = "";
    public const double DefaultTerminalFontSize = 0;
    public const double MinTerminalFontSize = 8;
    public const double MaxTerminalFontSize = 32;

    /// <summary>One keymap override as <c>actionId|gesture</c> (wave W10e); the action id cannot contain the pipe.</summary>
    public const char KeymapOverrideSeparator = '|';
    public const string DefaultPaletteExcludeDirectories = "";
    public const string DefaultChatMermaidDiagramTypes = "flowchart,sequence,state,class,er";
    public const string DefaultProjectsCloneDirectory = "";

    // Wave W14 registers the `run_code` script surface: how many inner tool calls one script keeps in flight, the character
    // limit of one Tools.Call result inside the script, and the tools a script may name (blank means every candidate). The
    // script's own result has no dial: the loop's spill bounds what enters the conversation, like any other tool's.
    public const int MinCodeScriptMaxConcurrentCalls = 1;
    public const int MaxCodeScriptMaxConcurrentCalls = 32;
    public const int DefaultCodeScriptMaxConcurrentCalls = 8;
    public const int MinCodeScriptInnerResultChars = 500;
    public const int MaxCodeScriptInnerResultChars = 400000;
    public const int DefaultCodeScriptInnerResultChars = 20000;
    public const string DefaultCodeScriptTools = "";

    private string uiFontFamily = DefaultUiFontFamily;
    private double uiFontSize = DefaultUiFontSize;
    private string codeFontFamily = DefaultCodeFontFamily;
    private double codeFontSize = DefaultCodeFontSize;
    private ThemeMode theme = DefaultTheme;
    private string language = Loc.System;
    private string terminalShell = string.Empty;
    private string terminalArguments = string.Empty;
    private int terminalScrollbackLines = DefaultScrollbackLines;
    private string gitPullStrategy = DefaultGitPullStrategy;
    private int gitNetworkTimeoutSeconds = DefaultGitNetworkTimeoutSeconds;
    private bool gitStepCommits = DefaultGitStepCommits;
    private int gitChecksPollSeconds = DefaultGitChecksPollSeconds;
    private int gitChecksMaxWaitMinutes = DefaultGitChecksMaxWaitMinutes;
    private bool notifications = DefaultNotifications;
    private string gitGhPath = string.Empty;
    private string toolsShellPath = string.Empty;
    private string toolsRipgrepPath = string.Empty;
    private int toolsBashTimeoutSeconds = DefaultToolBashTimeoutSeconds;
    private IReadOnlyList<string> toolsDisabled = DefaultToolsDisabled;
    private string toolsPermission = DefaultToolsPermission;
    private IReadOnlyList<string> skillImports = [];
    private IReadOnlyList<string> skillsDisabled = [];
    private IReadOnlyList<string> skillSets = [];
    private bool editorShowLineNumbers = true;
    private bool editorWordWrap;
    private bool editorShowSpaces;
    private bool editorShowTabs;
    private bool editorShowEndOfLine;
    private bool editorShowControlCharacters;
    private bool editorScrollBelowDocument = true;
    private bool editorHighlightCurrentLine = true;
    private bool editorHyperlinks = true;
    private bool editorAutoFolding = true;
    private bool editorShowInlayHints = true;
    private int editorIndentationSize = DefaultEditorIndentationSize;
    private bool editorTabsToSpaces = true;
    private string editorColumnRulers = string.Empty;
    private string editorTheme = DefaultEditorTheme;
    private int agentsMaxParallelSubAgents = DefaultAgentsMaxParallelSubAgents;
    private bool orchestrationEnabled = DefaultOrchestrationEnabled;
    private bool reviewToolEnabled = DefaultReviewToolEnabled;
    private bool stepReviewRequired = DefaultStepReviewRequired;
    private bool planApprovalRequired = DefaultPlanApprovalRequired;
    private bool reviewAutoFix = DefaultReviewAutoFix;
    private bool reviewAutoRereview = DefaultReviewAutoRereview;
    private int reviewAutoFixMaxRounds = DefaultReviewAutoFixMaxRounds;
    private string reviewModelId = string.Empty;
    private string reviewThinking = string.Empty;
    private bool idleArchiveEnabled = DefaultIdleArchiveEnabled;
    private int idleArchiveDays = DefaultIdleArchiveDays;
    private bool notificationPermissionReprompt = DefaultNotificationPermissionReprompt;
    private int palettePerSourceLimit = DefaultPalettePerSourceLimit;
    private int chatToolImageThumbnailPixels = DefaultChatToolImageThumbnailPixels;
    private bool chatToolImagesToModel = DefaultChatToolImagesToModel;
    private int toolsBashCaptureKilobytes = DefaultToolsBashCaptureKilobytes;
    private int toolsGrepMaxResults = DefaultToolsGrepMaxResults;
    private string toolsIgnoredDirectories = DefaultToolsIgnoredDirectories;
    private int chatArtifactSpillChars = DefaultChatArtifactSpillChars;
    private int chatArtifactPreviewChars = DefaultChatArtifactPreviewChars;
    private int filesCsvMaxRows = DefaultFilesCsvMaxRows;
    private int filesNotebookOutputKilobytes = DefaultFilesNotebookOutputKilobytes;
    private int filesImagePreviewMaxMegabytes = DefaultFilesImagePreviewMaxMegabytes;
    private int gitChecksNoChecksConfirmations = DefaultGitChecksNoChecksConfirmations;
    private int gitChecksFailureLogTailLines = DefaultGitChecksFailureLogTailLines;
    private int gitReviewDiffMaxChars = DefaultGitReviewDiffMaxChars;
    private int gitReviewMaxCommits = DefaultGitReviewMaxCommits;
    private int gitReviewMaxFiles = DefaultGitReviewMaxFiles;
    private int gitReviewFieldMaxChars = DefaultGitReviewFieldMaxChars;
    private int mcpRequestTimeoutSeconds = DefaultMcpRequestTimeoutSeconds;
    private int mcpReconnectInitialDelaySeconds = DefaultMcpReconnectInitialDelaySeconds;
    private int mcpToolSearchLimit = DefaultMcpToolSearchLimit;
    private int mcpStderrTailLines = DefaultMcpStderrTailLines;
    private int inspectorLogTailLines = DefaultInspectorLogTailLines;
    private int chatMermaidTimeoutMilliseconds = DefaultChatMermaidTimeoutMilliseconds;
    private int projectsCloneTimeoutSeconds = DefaultProjectsCloneTimeoutSeconds;
    private bool rateLimitEnabled = DefaultRateLimitEnabled;
    private int rateLimitRequestsPerMinute = DefaultRateLimitRequestsPerMinute;
    private int rateLimitTokensPerMinute = DefaultRateLimitTokensPerMinute;
    private int rateLimitAutomationGapSeconds = DefaultRateLimitAutomationGapSeconds;
    private IReadOnlyList<string> rateLimitOverrides = [];
    private string idleArchiveScope = DefaultIdleArchiveScope;
    private string updatesCheckFrequency = DefaultUpdatesCheckFrequency;
    private string updatesChannel = DefaultUpdatesChannel;
    private string updatesManifestUrl = DefaultUpdatesManifestUrl;
    private string extensionRepositoryUrl = DefaultExtensionRepositoryUrl;
    private IReadOnlyList<string> keymapOverrides = [];
    private string reviewMode = DefaultReviewMode;
    private bool reviewAfterStepCommit = DefaultReviewAfterStepCommit;
    private string terminalFontFamily = DefaultTerminalFontFamily;
    private double terminalFontSize = DefaultTerminalFontSize;
    private string paletteExcludeDirectories = DefaultPaletteExcludeDirectories;
    private string chatMermaidDiagramTypes = DefaultChatMermaidDiagramTypes;
    private string projectsCloneDirectory = DefaultProjectsCloneDirectory;
    private int codeScriptMaxConcurrentCalls = DefaultCodeScriptMaxConcurrentCalls;
    private int codeScriptInnerResultChars = DefaultCodeScriptInnerResultChars;
    private string codeScriptTools = DefaultCodeScriptTools;
    private IReadOnlyList<string> modelsHidden = [];

    public string UiFontFamily { get => uiFontFamily; set => Set(ref uiFontFamily, Family(value, DefaultUiFontFamily)); }

    public double UiFontSize { get => uiFontSize; set => Set(ref uiFontSize, Size(value, DefaultUiFontSize)); }

    public string CodeFontFamily { get => codeFontFamily; set => Set(ref codeFontFamily, Family(value, DefaultCodeFontFamily)); }

    public double CodeFontSize { get => codeFontSize; set => Set(ref codeFontSize, Size(value, DefaultCodeFontSize)); }

    /// <summary>Light/dark variant of the whole app; see <see cref="DefaultTheme"/>.</summary>
    public ThemeMode Theme { get => theme; set => Set(ref theme, value); }

    /// <summary>
    /// <see cref="Loc.System"/>, or a BCP-47 tag this build ships (<c>en</c>, <c>zh-Hans</c>, …). Stored as the tag itself so
    /// adding a language never needs a new enum member and an old file keeps meaning what it said.
    /// </summary>
    public string Language { get => language; set => Set(ref language, string.IsNullOrWhiteSpace(value) ? Loc.System : value.Trim()); }

    /// <summary>Shell executable for new terminals; empty means the platform default (pwsh/powershell on Windows, $SHELL or /bin/sh elsewhere).</summary>
    public string TerminalShell { get => terminalShell; set => Set(ref terminalShell, (value ?? string.Empty).Trim()); }

    /// <summary>Arguments for <see cref="TerminalShell"/>, space separated with double quotes for grouping.</summary>
    public string TerminalArguments { get => terminalArguments; set => Set(ref terminalArguments, value ?? string.Empty); }

    /// <summary>Scrollback lines a terminal keeps; clamped to [<see cref="MinScrollbackLines"/>, <see cref="MaxScrollbackLines"/>].
    /// The emulator bounds the same ring by <c>TerminalEmulator.ScrollbackBudgetBytes</c>, so a wide terminal keeps fewer lines
    /// than this value asks for.</summary>
    public int TerminalScrollbackLines
    {
        get => terminalScrollbackLines;
        set => Set(ref terminalScrollbackLines, Math.Clamp(value, MinScrollbackLines, MaxScrollbackLines));
    }

    /// <summary>
    /// How <see cref="Forge.Workspace.GitPullStrategy"/> integrates the upstream: <see cref="GitPullStrategyFastForwardOnly"/>
    /// (default), <see cref="GitPullStrategyRebase"/> or <see cref="GitPullStrategyMerge"/>. The token is stored as is, so a
    /// file written by a newer build still opens; an unknown token means the default.
    /// </summary>
    public string GitPullStrategy { get => gitPullStrategy; set => Set(ref gitPullStrategy, PullStrategy(value)); }

    /// <summary>Bounded wait for fetch, pull and push, in seconds; clamped to [<see cref="MinGitNetworkTimeoutSeconds"/>, <see cref="MaxGitNetworkTimeoutSeconds"/>].</summary>
    public int GitNetworkTimeoutSeconds
    {
        get => gitNetworkTimeoutSeconds;
        set => Set(ref gitNetworkTimeoutSeconds, Math.Clamp(value, MinGitNetworkTimeoutSeconds, MaxGitNetworkTimeoutSeconds));
    }

    /// <summary>
    /// Whether finishing a TODO item commits that step's changes to the session branch (default on). Read at the start of
    /// every step commit, so a change applies to the next item that is marked done.
    /// </summary>
    public bool GitStepCommits { get => gitStepCommits; set => Set(ref gitStepCommits, value); }

    /// <summary>Seconds between two polls of a pull request's checks in wait mode; clamped to [<see cref="MinGitChecksPollSeconds"/>, <see cref="MaxGitChecksPollSeconds"/>].</summary>
    public int GitChecksPollSeconds
    {
        get => gitChecksPollSeconds;
        set => Set(ref gitChecksPollSeconds, Math.Clamp(value, MinGitChecksPollSeconds, MaxGitChecksPollSeconds));
    }

    /// <summary>Longest wait mode keeps polling, in minutes; clamped to [<see cref="MinGitChecksMaxWaitMinutes"/>, <see cref="MaxGitChecksMaxWaitMinutes"/>].</summary>
    public int GitChecksMaxWaitMinutes
    {
        get => gitChecksMaxWaitMinutes;
        set => Set(ref gitChecksMaxWaitMinutes, Math.Clamp(value, MinGitChecksMaxWaitMinutes, MaxGitChecksMaxWaitMinutes));
    }

    /// <summary>
    /// Whether the user wants to be told about things at all: off means neither a toast in the window nor a desktop
    /// notification. Read at the start of every notification, so a change applies without a restart.
    /// </summary>
    public bool Notifications { get => notifications; set => Set(ref notifications, value); }

    /// <summary>
    /// The GitHub CLI executable; empty (default) means <c>gh</c> from PATH. Trimmed. Read at the start of every <c>gh</c>
    /// call, so a change applies to the next call without a restart.
    /// </summary>
    public string GitGhPath { get => gitGhPath; set => Set(ref gitGhPath, (value ?? string.Empty).Trim()); }

    /// <summary>
    /// The shell a script-mode <c>bash</c> call runs in; empty (default) means the platform default (<c>pwsh</c> then
    /// <c>cmd</c> on Windows, <c>/bin/bash</c> then <c>/bin/sh</c> elsewhere). Trimmed; read when the file tools are built.
    /// </summary>
    public string ToolsShellPath { get => toolsShellPath; set => Set(ref toolsShellPath, (value ?? string.Empty).Trim()); }

    /// <summary>
    /// An optional ripgrep executable used to speed up <c>grep</c>; empty (default) means the managed search engine. Trimmed;
    /// read when the file tools are built.
    /// </summary>
    public string ToolsRipgrepPath { get => toolsRipgrepPath; set => Set(ref toolsRipgrepPath, (value ?? string.Empty).Trim()); }

    /// <summary>Default timeout of a <c>bash</c> call in seconds; clamped to [<see cref=MinToolBashTimeoutSeconds/>, <see cref=MaxToolBashTimeoutSeconds/>].</summary>
    public int ToolsBashTimeoutSeconds
    {
        get => toolsBashTimeoutSeconds;
        set => Set(ref toolsBashTimeoutSeconds, Math.Clamp(value, MinToolBashTimeoutSeconds, MaxToolBashTimeoutSeconds));
    }

    /// <summary>Whether the editor shows a line-number margin (default on).</summary>
    public bool EditorShowLineNumbers { get => editorShowLineNumbers; set => Set(ref editorShowLineNumbers, value); }

    /// <summary>Word wrap a newly opened file starts with (default off, matching the wrap icon's default state).</summary>
    public bool EditorWordWrap { get => editorWordWrap; set => Set(ref editorWordWrap, value); }

    /// <summary>Whether spaces are drawn as interpuncts (default off).</summary>
    public bool EditorShowSpaces { get => editorShowSpaces; set => Set(ref editorShowSpaces, value); }

    /// <summary>Whether tabs are drawn as arrows (default off).</summary>
    public bool EditorShowTabs { get => editorShowTabs; set => Set(ref editorShowTabs, value); }

    /// <summary>Whether line ends are drawn as pilcrows (default off).</summary>
    public bool EditorShowEndOfLine { get => editorShowEndOfLine; set => Set(ref editorShowEndOfLine, value); }

    /// <summary>Whether other control characters are drawn as boxes (default off).</summary>
    public bool EditorShowControlCharacters { get => editorShowControlCharacters; set => Set(ref editorShowControlCharacters, value); }

    /// <summary>Whether the editor may scroll past the last line (default on).</summary>
    public bool EditorScrollBelowDocument { get => editorScrollBelowDocument; set => Set(ref editorScrollBelowDocument, value); }

    /// <summary>Whether the caret's line is highlighted (default on).</summary>
    public bool EditorHighlightCurrentLine { get => editorHighlightCurrentLine; set => Set(ref editorHighlightCurrentLine, value); }

    /// <summary>Whether http/https/mailto text is clickable with Ctrl/Cmd (default on).</summary>
    public bool EditorHyperlinks { get => editorHyperlinks; set => Set(ref editorHyperlinks, value); }

    /// <summary>Whether foldable ranges are computed while editing (default on).</summary>
    public bool EditorAutoFolding { get => editorAutoFolding; set => Set(ref editorAutoFolding, value); }

    /// <summary>Whether the editor renders LSP inlay hints (wave W17c); the menu toggle writes through here.</summary>
    public bool EditorShowInlayHints { get => editorShowInlayHints; set => Set(ref editorShowInlayHints, value); }

    /// <summary>Indentation width in columns; clamped to [<see cref="MinEditorIndentationSize"/>, <see cref="MaxEditorIndentationSize"/>].</summary>
    public int EditorIndentationSize
    {
        get => editorIndentationSize;
        set => Set(ref editorIndentationSize, Math.Clamp(value, MinEditorIndentationSize, MaxEditorIndentationSize));
    }

    /// <summary>Whether Tab inserts spaces instead of a tab character (default on).</summary>
    public bool EditorTabsToSpaces { get => editorTabsToSpaces; set => Set(ref editorTabsToSpaces, value); }

    /// <summary>
    /// Comma-separated column numbers that draw a ruler; empty (default) draws none. Stored as typed (only trimmed): a
    /// settings field is edited one character at a time, and rewriting the list under the caret fights the user. The
    /// editor parses it with <see cref="ParseRulers"/>.
    /// </summary>
    public string EditorColumnRulers { get => editorColumnRulers; set => Set(ref editorColumnRulers, (value ?? string.Empty).Trim()); }

    /// <summary>TextMate theme token: <c>auto</c> (default), <c>light</c> or <c>dark</c>; unknown tokens mean the default.</summary>
    public string EditorTheme { get => editorTheme; set => Set(ref editorTheme, ThemeToken(value)); }

    /// <summary>
    /// Tools that start switched off until the user turns them on: the five extension-authoring tools are rarely needed, and
    /// their definitions cost every request. Used only while no switch was ever saved.
    /// </summary>
    public static readonly string[] DefaultToolsDisabled =
    [
        "extension_list", "extension_create", "extension_update", "extension_disable", "extension_delete",
    ];

    /// <summary>
    /// Names of the built-in tools the user switched off (sorted, deduplicated). Read before every turn of every session, so a
    /// switch applies from the next turn; extension and MCP tools are governed by their own approval and enable state.
    /// </summary>
    public IReadOnlyList<string> ToolsDisabled
    {
        get => toolsDisabled;
        set
        {
            var normalized = NormalizeNames(value);
            if (!toolsDisabled.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                toolsDisabled = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Whether the named tool is switched on (absent from <see cref="ToolsDisabled"/>).</summary>
    public bool IsToolEnabled(string name) => !toolsDisabled.Contains(name, StringComparer.Ordinal);

    /// <summary>Switches one tool on or off; raises PropertyChanged for <see cref="ToolsDisabled"/> only when it moved.</summary>
    public void SetToolEnabled(string name, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ToolsDisabled = enabled ? [.. toolsDisabled.Where(n => !string.Equals(n, name, StringComparison.Ordinal))] : [.. toolsDisabled, name];
    }

    /// <summary>
    /// The skill folders the user added one by one (<c>preferences.skillImports</c>); every entry is one skill directory with
    /// its own <c>SKILL.md</c>. Stored relative to the workspace when the folder lies inside it (so the entry follows a
    /// worktree), absolute otherwise; trimmed, deduplicated and sorted. Read when a session host is built, so a change applies
    /// to the next host or to a reload.
    /// </summary>
    public IReadOnlyList<string> SkillImports
    {
        get => skillImports;
        set
        {
            var normalized = SkillSettings.NormalizeImports(value);
            if (!skillImports.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                skillImports = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Skills switched off for every session type (<c>preferences.skillsDisabled</c>), by name. A switched-off skill is not
    /// indexed, not offered by the composer and not readable through the <c>skill</c> tool; switching off
    /// <c>choosing-a-workflow</c> removes the whole routing block.
    /// </summary>
    public IReadOnlyList<string> SkillsDisabled
    {
        get => skillsDisabled;
        set
        {
            var normalized = NormalizeNames(value);
            if (!skillsDisabled.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                skillsDisabled = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Whether the named skill is switched on (absent from <see cref="SkillsDisabled"/>).</summary>
    public bool IsSkillEnabled(string name) => !skillsDisabled.Contains(name, StringComparer.Ordinal);

    /// <summary>Switches one skill on or off; raises PropertyChanged for <see cref="SkillsDisabled"/> only when it moved.</summary>
    public void SetSkillEnabled(string name, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SkillsDisabled = enabled
            ? [.. skillsDisabled.Where(n => !string.Equals(n, name, StringComparison.Ordinal))]
            : [.. skillsDisabled, name];
    }

    /// <summary>
    /// The skill collections (<c>preferences.skillSets</c>), as <c>key|name,name</c> entries: <c>regular</c> and <c>main</c>
    /// for the two root conversation types, and an agent kind's name for that kind. An absent collection takes its default (a
    /// root sees every enabled skill, a kind gets <see cref="AgentSkillPlan.Default"/>); <c>key|</c> is the explicit “none”.
    /// </summary>
    public IReadOnlyList<string> SkillSets
    {
        get => skillSets;
        set
        {
            var normalized = SkillSettings.NormalizeSets(value);
            if (!skillSets.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                skillSets = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Replaces one collection's set; an empty list writes the explicit “none” entry.</summary>
    public void SetSkillSet(string key, IReadOnlyList<string> names)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var rest = skillSets.Where(entry => !SkillSettings.HasKey(entry, key)).ToList();
        rest.Add(SkillSettings.Entry(key, names));
        SkillSets = rest;
    }

    /// <summary>Drops one collection's entry, so its default applies again.</summary>
    public void ResetSkillSet(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        SkillSets = skillSets.Where(entry => !SkillSettings.HasKey(entry, key)).ToList();
    }

    /// <summary>
    /// Adds skill folders, ignoring ones already in the list; raises PropertyChanged once. Each entry must already be in the
    /// stored form (<see cref="SkillSources.StorePath"/>: relative inside the workspace, absolute outside).
    /// </summary>
    public void AddSkillImports(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        SkillImports = [.. skillImports, .. paths];
    }

    /// <summary>Removes one skill folder (exact entry); raises PropertyChanged only when it was there.</summary>
    public void RemoveSkillImport(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        SkillImports = skillImports.Where(path => !string.Equals(path, entry, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// The global tool permission setting: <see cref="ToolsPermissionWorkspace"/> (the default - a write or execution inside the
    /// session's workspace needs no card, one that names a path outside asks once) or <see cref="ToolsPermissionAll"/> (no tool
    /// call asks; plugin approvals and deletion confirmations are not tool permissions and stay). Read on every approval
    /// evaluation, so a change applies to the next call of every session.
    /// </summary>
    public string ToolsPermission { get => toolsPermission; set => Set(ref toolsPermission, Permission(value)); }

    /// <summary>How many sub-agents one turn may run at the same time (wave W1; replaces the fixed 4 of <c>AgentOptions</c>). Clamped to [<see cref="MinAgentsMaxParallelSubAgents"/>, <see cref="MaxAgentsMaxParallelSubAgents"/>].</summary>
    public int AgentsMaxParallelSubAgents
    {
        get => agentsMaxParallelSubAgents;
        set => Set(ref agentsMaxParallelSubAgents, Math.Clamp(value, MinAgentsMaxParallelSubAgents, MaxAgentsMaxParallelSubAgents));
    }

    /// <summary>
    /// Whether the default orchestration is injected into the root agent: the skill index and the per-task routing rule
    /// that sends features, behavior changes and bug fixes through the workflow skills. Read when a session's agent host
    /// is built, so a change applies to the next host and never rewrites a cached prefix mid-turn.
    /// </summary>
    public bool OrchestrationEnabled { get => orchestrationEnabled; set => Set(ref orchestrationEnabled, value); }

    /// <summary>
    /// Whether the agent is offered <c>request_review</c> (it may start an independent review on its own). Read when a
    /// session's agent host is built; without the tool the step gate below cannot exist either.
    /// </summary>
    public bool ReviewToolEnabled { get => reviewToolEnabled; set => Set(ref reviewToolEnabled, value); }

    /// <summary>
    /// Whether a checklist step that changed code needs an approving review and a real verification before it may be marked
    /// done. Read on every attempt, so turning it off applies to the next one. (<c>pr_create</c>'s own five gates are not
    /// configurable; <see cref="PlanApprovalRequired"/> only adds to the fifth.)
    /// </summary>
    public bool StepReviewRequired { get => stepReviewRequired; set => Set(ref stepReviewRequired, value); }

    /// <summary>
    /// Whether a plan's steps (and <c>pr_create</c>) wait for the user's approval of the plan summary and its steps, given
    /// in the plan panel. Off by default; read on every update that starts or finishes a step, so a change applies to the next one.
    /// </summary>
    public bool PlanApprovalRequired { get => planApprovalRequired; set => Set(ref planApprovalRequired, value); }

    /// <summary>
    /// Whether the agent fixes the findings of a "request changes" review itself and asks for another review; off, it
    /// reports them to the user and waits. Read on every review result.
    /// </summary>
    public bool ReviewAutoFix { get => reviewAutoFix; set => Set(ref reviewAutoFix, value); }

    /// <summary>
    /// Whether committing a fix starts one delta re-review by itself. Read at each step commit, so a change applies to the next
    /// one; it never asks the agent for anything and never costs a turn.
    /// </summary>
    public bool ReviewAutoRereview { get => reviewAutoRereview; set => Set(ref reviewAutoRereview, value); }

    /// <summary>Non-approving reviews of one step the auto-fix loop may spend before it stops and asks the user; clamped to [1, 10].</summary>
    public int ReviewAutoFixMaxRounds
    {
        get => reviewAutoFixMaxRounds;
        set => Set(ref reviewAutoFixMaxRounds, Math.Clamp(value, MinReviewAutoFixMaxRounds, MaxReviewAutoFixMaxRounds));
    }

    /// <summary>
    /// The model a review runs with (<c>reviewModelId</c>), matched against the connected catalogue when a review starts; empty
    /// keeps the Reviewer's own model. Read per review, so a change applies to the next one.
    /// </summary>
    public string ReviewModelId
    {
        get => reviewModelId;
        set => Set(ref reviewModelId, (value ?? string.Empty).Trim());
    }

    /// <summary>
    /// The thinking step a review runs with (<c>reviewThinking</c>), one of <see cref="ReviewThinkingSteps"/>; empty keeps the
    /// step the Reviewer's model is configured with. An unknown token is stored as empty rather than failing the save.
    /// </summary>
    public string ReviewThinking
    {
        get => reviewThinking;
        set => Set(ref reviewThinking, ReviewThinkingToken(value));
    }

    /// <summary>Whether idle workspaces are archived automatically (wave W1).</summary>
    public bool IdleArchiveEnabled { get => idleArchiveEnabled; set => Set(ref idleArchiveEnabled, value); }

    /// <summary>Days without activity before an idle workspace is archived (wave W1; replaces the fixed 7 of <c>Housekeeping</c>). Clamped to [<see cref="MinIdleArchiveDays"/>, <see cref="MaxIdleArchiveDays"/>].</summary>
    public int IdleArchiveDays
    {
        get => idleArchiveDays;
        set => Set(ref idleArchiveDays, Math.Clamp(value, MinIdleArchiveDays, MaxIdleArchiveDays));
    }

    /// <summary>Whether the app keeps offering to fix a blocked notification permission (wave W1).</summary>
    public bool NotificationPermissionReprompt { get => notificationPermissionReprompt; set => Set(ref notificationPermissionReprompt, value); }

    /// <summary>Most results one palette source returns (wave W3). Clamped to [<see cref="MinPalettePerSourceLimit"/>, <see cref="MaxPalettePerSourceLimit"/>].</summary>
    public int PalettePerSourceLimit
    {
        get => palettePerSourceLimit;
        set => Set(ref palettePerSourceLimit, Math.Clamp(value, MinPalettePerSourceLimit, MaxPalettePerSourceLimit));
    }

    /// <summary>Longest edge of a tool-result image thumbnail, in pixels (wave W4). Clamped to [<see cref="MinChatToolImageThumbnailPixels"/>, <see cref="MaxChatToolImageThumbnailPixels"/>].</summary>
    public int ChatToolImageThumbnailPixels
    {
        get => chatToolImageThumbnailPixels;
        set => Set(ref chatToolImageThumbnailPixels, Math.Clamp(value, MinChatToolImageThumbnailPixels, MaxChatToolImageThumbnailPixels));
    }

    /// <summary>Whether images a tool returned are sent back to the model (wave W4).</summary>
    public bool ChatToolImagesToModel { get => chatToolImagesToModel; set => Set(ref chatToolImagesToModel, value); }

    /// <summary>
    /// Whether every request carries one trailing line telling the model its own context usage and trigger line. On by
    /// default: the model then knows how much room is left instead of inferring it from truncated tool output.
    /// </summary>

    /// <summary>Kilobytes of one command's output the model sees; the rest is dropped and the result says so.</summary>
    public int ToolsBashCaptureKilobytes
    {
        get => toolsBashCaptureKilobytes;
        set => Set(ref toolsBashCaptureKilobytes, Math.Clamp(value, MinToolsBashCaptureKilobytes, MaxToolsBashCaptureKilobytes));
    }

    /// <summary>Matching lines one search returns; past it the result reports how many matched in all.</summary>
    public int ToolsGrepMaxResults
    {
        get => toolsGrepMaxResults;
        set => Set(ref toolsGrepMaxResults, Math.Clamp(value, MinToolsGrepMaxResults, MaxToolsGrepMaxResults));
    }

    /// <summary>Directory names a search skips below the path it was given (comma separated); the default covers the common build layouts.</summary>
    public string ToolsIgnoredDirectories
    {
        get => toolsIgnoredDirectories;
        set => Set(ref toolsIgnoredDirectories, value ?? string.Empty);
    }

    /// <summary>Characters of a tool result kept inline; past it the result is stored as an artifact and only a preview stays.</summary>
    public int ChatArtifactSpillChars
    {
        get => chatArtifactSpillChars;
        set => Set(ref chatArtifactSpillChars, Math.Clamp(value, MinChatArtifactSpillChars, MaxChatArtifactSpillChars));
    }

    /// <summary>Characters of that preview, split between the head and the tail of the stored output.</summary>
    public int ChatArtifactPreviewChars
    {
        get => chatArtifactPreviewChars;
        set => Set(ref chatArtifactPreviewChars, Math.Clamp(value, MinChatArtifactPreviewChars, MaxChatArtifactPreviewChars));
    }

    /// <summary>Most rows the CSV/TSV preview shows (wave W4). Clamped to [<see cref="MinFilesCsvMaxRows"/>, <see cref="MaxFilesCsvMaxRows"/>].</summary>
    public int FilesCsvMaxRows
    {
        get => filesCsvMaxRows;
        set => Set(ref filesCsvMaxRows, Math.Clamp(value, MinFilesCsvMaxRows, MaxFilesCsvMaxRows));
    }

    /// <summary>Most kilobytes of one notebook cell output the preview shows (wave W4). Clamped to [<see cref="MinFilesNotebookOutputKilobytes"/>, <see cref="MaxFilesNotebookOutputKilobytes"/>].</summary>
    public int FilesNotebookOutputKilobytes
    {
        get => filesNotebookOutputKilobytes;
        set => Set(ref filesNotebookOutputKilobytes, Math.Clamp(value, MinFilesNotebookOutputKilobytes, MaxFilesNotebookOutputKilobytes));
    }

    /// <summary>Largest image the file preview loads, in megabytes (wave W4). Clamped to [<see cref="MinFilesImagePreviewMaxMegabytes"/>, <see cref="MaxFilesImagePreviewMaxMegabytes"/>].</summary>
    public int FilesImagePreviewMaxMegabytes
    {
        get => filesImagePreviewMaxMegabytes;
        set => Set(ref filesImagePreviewMaxMegabytes, Math.Clamp(value, MinFilesImagePreviewMaxMegabytes, MaxFilesImagePreviewMaxMegabytes));
    }

    /// <summary>Polls in a row that must find no checks before wait mode concludes there are none (wave W5). Clamped to [<see cref="MinGitChecksNoChecksConfirmations"/>, <see cref="MaxGitChecksNoChecksConfirmations"/>].</summary>
    public int GitChecksNoChecksConfirmations
    {
        get => gitChecksNoChecksConfirmations;
        set => Set(ref gitChecksNoChecksConfirmations, Math.Clamp(value, MinGitChecksNoChecksConfirmations, MaxGitChecksNoChecksConfirmations));
    }

    /// <summary>Lines of a failed check log handed to the agent (wave W5). Clamped to [<see cref="MinGitChecksFailureLogTailLines"/>, <see cref="MaxGitChecksFailureLogTailLines"/>].</summary>
    public int GitChecksFailureLogTailLines
    {
        get => gitChecksFailureLogTailLines;
        set => Set(ref gitChecksFailureLogTailLines, Math.Clamp(value, MinGitChecksFailureLogTailLines, MaxGitChecksFailureLogTailLines));
    }

    /// <summary>Characters of diff a review package carries before it cuts and says so (request_review; read for each review). Clamped to [<see cref="MinGitReviewDiffMaxChars"/>, <see cref="MaxGitReviewDiffMaxChars"/>].</summary>
    public int GitReviewDiffMaxChars
    {
        get => gitReviewDiffMaxChars;
        set => Set(ref gitReviewDiffMaxChars, Math.Clamp(value, MinGitReviewDiffMaxChars, MaxGitReviewDiffMaxChars));
    }

    /// <summary>Commit lines a review package lists (request_review; read for each review). Clamped to [<see cref="MinGitReviewMaxCommits"/>, <see cref="MaxGitReviewMaxCommits"/>].</summary>
    public int GitReviewMaxCommits
    {
        get => gitReviewMaxCommits;
        set => Set(ref gitReviewMaxCommits, Math.Clamp(value, MinGitReviewMaxCommits, MaxGitReviewMaxCommits));
    }

    /// <summary>File lines a review package lists (request_review; read for each review). Clamped to [<see cref="MinGitReviewMaxFiles"/>, <see cref="MaxGitReviewMaxFiles"/>].</summary>
    public int GitReviewMaxFiles
    {
        get => gitReviewMaxFiles;
        set => Set(ref gitReviewMaxFiles, Math.Clamp(value, MinGitReviewMaxFiles, MaxGitReviewMaxFiles));
    }

    /// <summary>Characters kept of each intent, step text, focus, commit subject and the narrowed-to path list in a review package (request_review; read for each review). Clamped to [<see cref="MinGitReviewFieldMaxChars"/>, <see cref="MaxGitReviewFieldMaxChars"/>].</summary>
    public int GitReviewFieldMaxChars
    {
        get => gitReviewFieldMaxChars;
        set => Set(ref gitReviewFieldMaxChars, Math.Clamp(value, MinGitReviewFieldMaxChars, MaxGitReviewFieldMaxChars));
    }

    /// <summary>Default MCP request timeout; a server's own <c>timeout</c> still overrides it (wave W6). Clamped to [<see cref="MinMcpRequestTimeoutSeconds"/>, <see cref="MaxMcpRequestTimeoutSeconds"/>].</summary>
    public int McpRequestTimeoutSeconds
    {
        get => mcpRequestTimeoutSeconds;
        set => Set(ref mcpRequestTimeoutSeconds, Math.Clamp(value, MinMcpRequestTimeoutSeconds, MaxMcpRequestTimeoutSeconds));
    }

    /// <summary>First delay before an MCP server is reconnected (wave W6). Clamped to [<see cref="MinMcpReconnectInitialDelaySeconds"/>, <see cref="MaxMcpReconnectInitialDelaySeconds"/>].</summary>
    public int McpReconnectInitialDelaySeconds
    {
        get => mcpReconnectInitialDelaySeconds;
        set => Set(ref mcpReconnectInitialDelaySeconds, Math.Clamp(value, MinMcpReconnectInitialDelaySeconds, MaxMcpReconnectInitialDelaySeconds));
    }

    /// <summary>Most MCP tools offered to the model per turn; 0 means no limit (wave W6). Clamped to [<see cref="MinMcpToolSearchLimit"/>, <see cref="MaxMcpToolSearchLimit"/>].</summary>
    public int McpToolSearchLimit
    {
        get => mcpToolSearchLimit;
        set => Set(ref mcpToolSearchLimit, Math.Clamp(value, MinMcpToolSearchLimit, MaxMcpToolSearchLimit));
    }

    /// <summary>Lines of an MCP server's stderr the settings page shows (wave W6). Clamped to [<see cref="MinMcpStderrTailLines"/>, <see cref="MaxMcpStderrTailLines"/>].</summary>
    public int McpStderrTailLines
    {
        get => mcpStderrTailLines;
        set => Set(ref mcpStderrTailLines, Math.Clamp(value, MinMcpStderrTailLines, MaxMcpStderrTailLines));
    }

    /// <summary>Lines of a running command's output tail the resource inspector shows (wave W8). Clamped to [<see cref="MinInspectorLogTailLines"/>, <see cref="MaxInspectorLogTailLines"/>].</summary>
    public int InspectorLogTailLines
    {
        get => inspectorLogTailLines;
        set => Set(ref inspectorLogTailLines, Math.Clamp(value, MinInspectorLogTailLines, MaxInspectorLogTailLines));
    }

    /// <summary>Longest one Mermaid diagram may take to render (wave W11). Clamped to [<see cref="MinChatMermaidTimeoutMilliseconds"/>, <see cref="MaxChatMermaidTimeoutMilliseconds"/>].</summary>
    public int ChatMermaidTimeoutMilliseconds
    {
        get => chatMermaidTimeoutMilliseconds;
        set => Set(ref chatMermaidTimeoutMilliseconds, Math.Clamp(value, MinChatMermaidTimeoutMilliseconds, MaxChatMermaidTimeoutMilliseconds));
    }

    /// <summary>Longest a clone may run; 0 means no timeout (wave W9). Clamped to [<see cref="MinProjectsCloneTimeoutSeconds"/>, <see cref="MaxProjectsCloneTimeoutSeconds"/>].</summary>
    public int ProjectsCloneTimeoutSeconds
    {
        get => projectsCloneTimeoutSeconds;
        set => Set(ref projectsCloneTimeoutSeconds, Math.Clamp(value, MinProjectsCloneTimeoutSeconds, MaxProjectsCloneTimeoutSeconds));
    }

    /// <summary>Whether the local per-provider budget is enforced at all (wave W15). Read on the next request, so switching it takes effect without a restart.</summary>
    public bool RateLimitEnabled { get => rateLimitEnabled; set => Set(ref rateLimitEnabled, value); }

    /// <summary>Requests per minute one provider may receive (wave W15); the next request already obeys it. Clamped to [<see cref="MinRateLimitRequestsPerMinute"/>, <see cref="MaxRateLimitRequestsPerMinute"/>].</summary>
    public int RateLimitRequestsPerMinute
    {
        get => rateLimitRequestsPerMinute;
        set => Set(ref rateLimitRequestsPerMinute, Math.Clamp(value, MinRateLimitRequestsPerMinute, MaxRateLimitRequestsPerMinute));
    }

    /// <summary>Tokens per minute one provider may receive (wave W15); the next request already obeys it. Clamped to [<see cref="MinRateLimitTokensPerMinute"/>, <see cref="MaxRateLimitTokensPerMinute"/>].</summary>
    public int RateLimitTokensPerMinute
    {
        get => rateLimitTokensPerMinute;
        set => Set(ref rateLimitTokensPerMinute, Math.Clamp(value, MinRateLimitTokensPerMinute, MaxRateLimitTokensPerMinute));
    }

    /// <summary>Seconds between two automated resumes of the same provider (wave W15); 0 spaces nothing. Read on the next resume, so it takes effect without a restart. Clamped to [<see cref="MinRateLimitAutomationGapSeconds"/>, <see cref="MaxRateLimitAutomationGapSeconds"/>].</summary>
    public int RateLimitAutomationGapSeconds
    {
        get => rateLimitAutomationGapSeconds;
        set => Set(ref rateLimitAutomationGapSeconds, Math.Clamp(value, MinRateLimitAutomationGapSeconds, MaxRateLimitAutomationGapSeconds));
    }

    /// <summary>
    /// Providers whose own ceilings differ from the global ones (wave W15), as normalized <c>id|requests|tokens</c> entries
    /// (empty field = inherit). A provider's own reported limit can only tighten it further (the lower number wins); an entry is for a gateway whose operator
    /// knows it is tighter than the defaults. Sorted and de-duplicated; an entry that states nothing is dropped.
    /// </summary>
    public IReadOnlyList<string> RateLimitOverrides
    {
        get => rateLimitOverrides;
        set
        {
            var normalized = NormalizeRateLimitOverrides(value);
            if (!rateLimitOverrides.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                rateLimitOverrides = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>This provider's own ceilings, or null when it inherits both global numbers (see <see cref="RateLimitOverrides"/>).</summary>
    public (int? RequestsPerMinute, int? TokensPerMinute)? RateLimitOverrideFor(string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var prefix = providerId + RateLimitOverrideSeparator;
        foreach (var entry in rateLimitOverrides)
        {
            if (!entry.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var parts = entry.Split(RateLimitOverrideSeparator);
            return (Number(parts[1], MaxRateLimitRequestsPerMinute), Number(parts[2], MaxRateLimitTokensPerMinute));
        }

        return null;
    }

    /// <summary>
    /// Sets or clears one provider's ceilings (null on both clears the entry). Raises PropertyChanged for
    /// <see cref="RateLimitOverrides"/> only when the entry moved, so a field left as it was costs nothing.
    /// </summary>
    public void SetRateLimitOverride(string providerId, int? requestsPerMinute, int? tokensPerMinute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var entries = new List<string>(rateLimitOverrides);
        entries.RemoveAll(entry => entry.StartsWith(providerId + RateLimitOverrideSeparator, StringComparison.Ordinal));
        if (requestsPerMinute is not null || tokensPerMinute is not null)
        {
            entries.Add(FormatRateLimitOverride(providerId, requestsPerMinute, tokensPerMinute));
        }

        RateLimitOverrides = entries;
    }

    /// <summary>Which workspaces idle archiving covers: <c>automation</c> (sessions an automation created) or <c>all</c> root sessions (wave W1). An unknown token means the default.</summary>
    public string IdleArchiveScope { get => idleArchiveScope; set => Set(ref idleArchiveScope, Token(value, IdleArchiveScopeTokens, DefaultIdleArchiveScope)); }

    /// <summary>How often the app checks for an update (wave W10). An unknown token means the default.</summary>
    public string UpdatesCheckFrequency { get => updatesCheckFrequency; set => Set(ref updatesCheckFrequency, Token(value, UpdatesCheckFrequencyTokens, DefaultUpdatesCheckFrequency)); }

    /// <summary>Which release channel updates come from (wave W10). An unknown token means the default.</summary>
    public string UpdatesChannel { get => updatesChannel; set => Set(ref updatesChannel, Token(value, UpdatesChannelTokens, DefaultUpdatesChannel)); }

    /// <summary>The update manifest URL (wave W10b); empty disables update checks. Validated by the update service, not here.</summary>
    public string UpdatesManifestUrl { get => updatesManifestUrl; set => Set(ref updatesManifestUrl, Text(value, DefaultUpdatesManifestUrl)); }

    /// <summary>The extension repository index URL (wave W10a); empty means no remote repository, local zip installs still work.</summary>
    public string ExtensionRepositoryUrl { get => extensionRepositoryUrl; set => Set(ref extensionRepositoryUrl, Text(value, DefaultExtensionRepositoryUrl)); }

    /// <summary>Keymap overrides as <c>actionId|gesture</c> entries (wave W10e); absent actions use the catalog default.</summary>
    public IReadOnlyList<string> KeymapOverrides
    {
        get => keymapOverrides;
        set
        {
            var normalized = NormalizeKeymapOverrides(value);
            if (!keymapOverrides.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                keymapOverrides = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>How a plan step is reviewed (wave W17b): <c>subagent</c> (one Reviewer pass) or <c>manual</c>. An unknown token means the default.</summary>
    public string ReviewMode { get => reviewMode; set => Set(ref reviewMode, Token(value, ReviewModeTokens, DefaultReviewMode)); }

    /// <summary>Whether a step commit automatically starts a review (wave W17b); off by default.</summary>
    public bool ReviewAfterStepCommit { get => reviewAfterStepCommit; set => Set(ref reviewAfterStepCommit, value); }

    /// <summary>Terminal font family override (wave W17a); empty follows <see cref="CodeFontFamily"/>.</summary>
    public string TerminalFontFamily { get => terminalFontFamily; set => Set(ref terminalFontFamily, Text(value, DefaultTerminalFontFamily)); }

    /// <summary>Terminal font size override (wave W17a); 0 follows <see cref="CodeFontSize"/>, otherwise clamped to [8, 32]. NaN reads as the default, never persisted.</summary>
    public double TerminalFontSize
    {
        get => terminalFontSize;
        set => Set(ref terminalFontSize, value <= 0 || double.IsNaN(value) ? 0 : Math.Clamp(value, MinTerminalFontSize, MaxTerminalFontSize));
    }

    /// <summary>Directories (comma or newline separated) the palette content search skips besides what <c>.gitignore</c> excludes (wave W3).</summary>
    public string PaletteExcludeDirectories { get => paletteExcludeDirectories; set => Set(ref paletteExcludeDirectories, Text(value, DefaultPaletteExcludeDirectories)); }

    /// <summary>Mermaid diagram types that are rendered, comma separated; others stay source text (wave W11).</summary>
    public string ChatMermaidDiagramTypes { get => chatMermaidDiagramTypes; set => Set(ref chatMermaidDiagramTypes, Text(value, DefaultChatMermaidDiagramTypes)); }

    /// <summary>Folder new clones go into; empty means beside the project (wave W9).</summary>
    public string ProjectsCloneDirectory { get => projectsCloneDirectory; set => Set(ref projectsCloneDirectory, Text(value, DefaultProjectsCloneDirectory)); }

    /// <summary>Most inner tool calls one <c>run_code</c> script keeps in flight at once (wave W14). Clamped to [<see cref="MinCodeScriptMaxConcurrentCalls"/>, <see cref="MaxCodeScriptMaxConcurrentCalls"/>].</summary>
    public int CodeScriptMaxConcurrentCalls
    {
        get => codeScriptMaxConcurrentCalls;
        set => Set(ref codeScriptMaxConcurrentCalls, Math.Clamp(value, MinCodeScriptMaxConcurrentCalls, MaxCodeScriptMaxConcurrentCalls));
    }

    /// <summary>Characters of one <c>Tools.Call</c> result inside a script (wave W14). Clamped to [<see cref="MinCodeScriptInnerResultChars"/>, <see cref="MaxCodeScriptInnerResultChars"/>].</summary>
    public int CodeScriptInnerResultChars
    {
        get => codeScriptInnerResultChars;
        set => Set(ref codeScriptInnerResultChars, Math.Clamp(value, MinCodeScriptInnerResultChars, MaxCodeScriptInnerResultChars));
    }

    /// <summary>
    /// Tools a <c>run_code</c> script may call (wave W14): names separated by commas, semicolons or newlines, an optional
    /// trailing <c>*</c> as a wildcard; blank means every read-only candidate.
    /// </summary>
    public string CodeScriptTools { get => codeScriptTools; set => Set(ref codeScriptTools, Text(value, DefaultCodeScriptTools)); }

    /// <summary>
    /// Model ids every model picker hides (sorted, deduplicated; wave W1). Read through <see cref="IsModelHidden"/> so the
    /// session composer, the agent-defaults combo and the settings section share one definition of "hidden".
    /// </summary>
    public IReadOnlyList<string> ModelsHidden
    {
        get => modelsHidden;
        set
        {
            var normalized = NormalizeNames(value);
            if (!modelsHidden.SequenceEqual(normalized, StringComparer.Ordinal))
            {
                modelsHidden = normalized;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Whether the named model is hidden from the pickers (present in <see cref="ModelsHidden"/>).</summary>
    public bool IsModelHidden(string name) => modelsHidden.Contains(name, StringComparer.Ordinal);

    /// <summary>Hides or shows one model; raises PropertyChanged for <see cref="ModelsHidden"/> only when it moved.</summary>
    public void SetModelHidden(string name, bool hidden)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ModelsHidden = hidden ? [.. modelsHidden, name] : [.. modelsHidden.Where(n => !string.Equals(n, name, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Applies the section read from <c>settings.json</c>. Never raises PropertyChanged: the load runs on a pool thread
    /// before the first window is bound, and the composition root pushes <see cref="Language"/> into <c>Loc</c> itself.
    /// Values go through the same validation as the setters.
    /// </summary>
    internal void ApplyLoaded(PreferencesSection section, string loadedLanguage)
    {
        uiFontFamily = Family(section.UiFontFamily, DefaultUiFontFamily);
        uiFontSize = Size(section.UiFontSize, DefaultUiFontSize);
        codeFontFamily = Family(section.CodeFontFamily, DefaultCodeFontFamily);
        codeFontSize = Size(section.CodeFontSize, DefaultCodeFontSize);
        theme = ParseTheme(section.Theme);
        language = loadedLanguage;
        terminalShell = (section.TerminalShell ?? string.Empty).Trim();
        terminalArguments = section.TerminalArguments ?? string.Empty;
        terminalScrollbackLines = section.TerminalScrollbackLines is { } scrollback
            ? Math.Clamp(scrollback, MinScrollbackLines, MaxScrollbackLines)
            : DefaultScrollbackLines;
        gitPullStrategy = PullStrategy(section.GitPullStrategy);
        gitNetworkTimeoutSeconds = section.GitNetworkTimeoutSeconds is { } seconds
            ? Math.Clamp(seconds, MinGitNetworkTimeoutSeconds, MaxGitNetworkTimeoutSeconds)
            : DefaultGitNetworkTimeoutSeconds;
        gitStepCommits = section.GitStepCommits ?? DefaultGitStepCommits;
        gitChecksPollSeconds = section.GitChecksPollSeconds is { } pollSeconds
            ? Math.Clamp(pollSeconds, MinGitChecksPollSeconds, MaxGitChecksPollSeconds)
            : DefaultGitChecksPollSeconds;
        gitChecksMaxWaitMinutes = section.GitChecksMaxWaitMinutes is { } waitMinutes
            ? Math.Clamp(waitMinutes, MinGitChecksMaxWaitMinutes, MaxGitChecksMaxWaitMinutes)
            : DefaultGitChecksMaxWaitMinutes;
        notifications = section.Notifications ?? section.LegacyGitNotifications ?? DefaultNotifications;
        gitGhPath = (section.GitGhPath ?? string.Empty).Trim();
        toolsShellPath = (section.ToolsShellPath ?? string.Empty).Trim();
        toolsRipgrepPath = (section.ToolsRipgrepPath ?? string.Empty).Trim();
        toolsBashTimeoutSeconds = section.ToolsBashTimeoutSeconds is { } bashTimeout
            ? Math.Clamp(bashTimeout, MinToolBashTimeoutSeconds, MaxToolBashTimeoutSeconds)
            : DefaultToolBashTimeoutSeconds;
        // Absent means the user never touched a switch: the default-off tools apply. A saved list, even an empty one, is theirs.
        toolsDisabled = NormalizeNames(section.ToolsDisabled ?? DefaultToolsDisabled);
        toolsPermission = Permission(section.ToolsPermission);
        skillImports = SkillSettings.NormalizeImports(section.SkillImports);
        skillsDisabled = NormalizeNames(section.SkillsDisabled);
        skillSets = SkillSettings.NormalizeSets(section.SkillSets);
        editorShowLineNumbers = section.EditorShowLineNumbers ?? true;
        editorWordWrap = section.EditorWordWrap ?? false;
        editorShowSpaces = section.EditorShowSpaces ?? false;
        editorShowTabs = section.EditorShowTabs ?? false;
        editorShowEndOfLine = section.EditorShowEndOfLine ?? false;
        editorShowControlCharacters = section.EditorShowControlCharacters ?? false;
        editorScrollBelowDocument = section.EditorScrollBelowDocument ?? true;
        editorHighlightCurrentLine = section.EditorHighlightCurrentLine ?? true;
        editorHyperlinks = section.EditorHyperlinks ?? true;
        editorAutoFolding = section.EditorAutoFolding ?? true;
        editorShowInlayHints = section.EditorShowInlayHints ?? true;
        editorIndentationSize = section.EditorIndentationSize is { } indentationSize
            ? Math.Clamp(indentationSize, MinEditorIndentationSize, MaxEditorIndentationSize)
            : DefaultEditorIndentationSize;
        editorTabsToSpaces = section.EditorTabsToSpaces ?? true;
        editorColumnRulers = (section.EditorColumnRulers ?? string.Empty).Trim();
        editorTheme = ThemeToken(section.EditorTheme);
        agentsMaxParallelSubAgents = section.AgentsMaxParallelSubAgents is { } agentsMaxParallelSubAgentsLoaded
            ? Math.Clamp(agentsMaxParallelSubAgentsLoaded, MinAgentsMaxParallelSubAgents, MaxAgentsMaxParallelSubAgents)
            : DefaultAgentsMaxParallelSubAgents;
        orchestrationEnabled = section.OrchestrationEnabled ?? DefaultOrchestrationEnabled;
        reviewToolEnabled = section.ReviewToolEnabled ?? DefaultReviewToolEnabled;
        // The old master switch (workflowGatesEnabled) became three independent settings; an old file that turned it off keeps
        // the step gate off (its pr_create half is now fixed behaviour).
        stepReviewRequired = section.StepReviewRequired ?? section.WorkflowGatesEnabled ?? DefaultStepReviewRequired;
        planApprovalRequired = section.PlanApprovalRequired ?? DefaultPlanApprovalRequired;
        reviewAutoFix = section.ReviewAutoFix ?? DefaultReviewAutoFix;
        reviewAutoRereview = section.ReviewAutoRereview ?? DefaultReviewAutoRereview;
        reviewAutoFixMaxRounds = section.ReviewAutoFixMaxRounds is { } reviewRounds
            ? Math.Clamp(reviewRounds, MinReviewAutoFixMaxRounds, MaxReviewAutoFixMaxRounds)
            : DefaultReviewAutoFixMaxRounds;
        reviewModelId = (section.ReviewModelId ?? string.Empty).Trim();
        reviewThinking = ReviewThinkingToken(section.ReviewThinking);
        idleArchiveEnabled = section.IdleArchiveEnabled ?? DefaultIdleArchiveEnabled;
        idleArchiveDays = section.IdleArchiveDays is { } idleArchiveDaysLoaded
            ? Math.Clamp(idleArchiveDaysLoaded, MinIdleArchiveDays, MaxIdleArchiveDays)
            : DefaultIdleArchiveDays;
        notificationPermissionReprompt = section.NotificationPermissionReprompt ?? DefaultNotificationPermissionReprompt;
        palettePerSourceLimit = section.PalettePerSourceLimit is { } palettePerSourceLimitLoaded
            ? Math.Clamp(palettePerSourceLimitLoaded, MinPalettePerSourceLimit, MaxPalettePerSourceLimit)
            : DefaultPalettePerSourceLimit;
        chatToolImageThumbnailPixels = section.ChatToolImageThumbnailPixels is { } chatToolImageThumbnailPixelsLoaded
            ? Math.Clamp(chatToolImageThumbnailPixelsLoaded, MinChatToolImageThumbnailPixels, MaxChatToolImageThumbnailPixels)
            : DefaultChatToolImageThumbnailPixels;
        chatToolImagesToModel = section.ChatToolImagesToModel ?? DefaultChatToolImagesToModel;
        toolsBashCaptureKilobytes = section.ToolsBashCaptureKilobytes is { } bashCaptureLoaded
            ? Math.Clamp(bashCaptureLoaded, MinToolsBashCaptureKilobytes, MaxToolsBashCaptureKilobytes)
            : DefaultToolsBashCaptureKilobytes;
        toolsGrepMaxResults = section.ToolsGrepMaxResults is { } grepLoaded
            ? Math.Clamp(grepLoaded, MinToolsGrepMaxResults, MaxToolsGrepMaxResults)
            : DefaultToolsGrepMaxResults;
        toolsIgnoredDirectories = section.ToolsIgnoredDirectories ?? DefaultToolsIgnoredDirectories;
        chatArtifactSpillChars = section.ChatArtifactSpillChars is { } spillLoaded
            ? Math.Clamp(spillLoaded, MinChatArtifactSpillChars, MaxChatArtifactSpillChars)
            : DefaultChatArtifactSpillChars;
        chatArtifactPreviewChars = section.ChatArtifactPreviewChars is { } previewLoaded
            ? Math.Clamp(previewLoaded, MinChatArtifactPreviewChars, MaxChatArtifactPreviewChars)
            : DefaultChatArtifactPreviewChars;
        filesCsvMaxRows = section.FilesCsvMaxRows is { } filesCsvMaxRowsLoaded
            ? Math.Clamp(filesCsvMaxRowsLoaded, MinFilesCsvMaxRows, MaxFilesCsvMaxRows)
            : DefaultFilesCsvMaxRows;
        filesNotebookOutputKilobytes = section.FilesNotebookOutputKilobytes is { } filesNotebookOutputKilobytesLoaded
            ? Math.Clamp(filesNotebookOutputKilobytesLoaded, MinFilesNotebookOutputKilobytes, MaxFilesNotebookOutputKilobytes)
            : DefaultFilesNotebookOutputKilobytes;
        filesImagePreviewMaxMegabytes = section.FilesImagePreviewMaxMegabytes is { } filesImagePreviewMaxMegabytesLoaded
            ? Math.Clamp(filesImagePreviewMaxMegabytesLoaded, MinFilesImagePreviewMaxMegabytes, MaxFilesImagePreviewMaxMegabytes)
            : DefaultFilesImagePreviewMaxMegabytes;
        gitChecksNoChecksConfirmations = section.GitChecksNoChecksConfirmations is { } gitChecksNoChecksConfirmationsLoaded
            ? Math.Clamp(gitChecksNoChecksConfirmationsLoaded, MinGitChecksNoChecksConfirmations, MaxGitChecksNoChecksConfirmations)
            : DefaultGitChecksNoChecksConfirmations;
        gitChecksFailureLogTailLines = section.GitChecksFailureLogTailLines is { } gitChecksFailureLogTailLinesLoaded
            ? Math.Clamp(gitChecksFailureLogTailLinesLoaded, MinGitChecksFailureLogTailLines, MaxGitChecksFailureLogTailLines)
            : DefaultGitChecksFailureLogTailLines;
        gitReviewDiffMaxChars = section.GitReviewDiffMaxChars is { } gitReviewDiffMaxCharsLoaded
            ? Math.Clamp(gitReviewDiffMaxCharsLoaded, MinGitReviewDiffMaxChars, MaxGitReviewDiffMaxChars)
            : DefaultGitReviewDiffMaxChars;
        gitReviewMaxCommits = section.GitReviewMaxCommits is { } gitReviewMaxCommitsLoaded
            ? Math.Clamp(gitReviewMaxCommitsLoaded, MinGitReviewMaxCommits, MaxGitReviewMaxCommits)
            : DefaultGitReviewMaxCommits;
        gitReviewMaxFiles = section.GitReviewMaxFiles is { } gitReviewMaxFilesLoaded
            ? Math.Clamp(gitReviewMaxFilesLoaded, MinGitReviewMaxFiles, MaxGitReviewMaxFiles)
            : DefaultGitReviewMaxFiles;
        gitReviewFieldMaxChars = section.GitReviewFieldMaxChars is { } gitReviewFieldMaxCharsLoaded
            ? Math.Clamp(gitReviewFieldMaxCharsLoaded, MinGitReviewFieldMaxChars, MaxGitReviewFieldMaxChars)
            : DefaultGitReviewFieldMaxChars;
        mcpRequestTimeoutSeconds = section.McpRequestTimeoutSeconds is { } mcpRequestTimeoutSecondsLoaded
            ? Math.Clamp(mcpRequestTimeoutSecondsLoaded, MinMcpRequestTimeoutSeconds, MaxMcpRequestTimeoutSeconds)
            : DefaultMcpRequestTimeoutSeconds;
        mcpReconnectInitialDelaySeconds = section.McpReconnectInitialDelaySeconds is { } mcpReconnectInitialDelaySecondsLoaded
            ? Math.Clamp(mcpReconnectInitialDelaySecondsLoaded, MinMcpReconnectInitialDelaySeconds, MaxMcpReconnectInitialDelaySeconds)
            : DefaultMcpReconnectInitialDelaySeconds;
        mcpToolSearchLimit = section.McpToolSearchLimit is { } mcpToolSearchLimitLoaded
            ? Math.Clamp(mcpToolSearchLimitLoaded, MinMcpToolSearchLimit, MaxMcpToolSearchLimit)
            : DefaultMcpToolSearchLimit;
        mcpStderrTailLines = section.McpStderrTailLines is { } mcpStderrTailLinesLoaded
            ? Math.Clamp(mcpStderrTailLinesLoaded, MinMcpStderrTailLines, MaxMcpStderrTailLines)
            : DefaultMcpStderrTailLines;
        inspectorLogTailLines = section.InspectorLogTailLines is { } inspectorLogTailLinesLoaded
            ? Math.Clamp(inspectorLogTailLinesLoaded, MinInspectorLogTailLines, MaxInspectorLogTailLines)
            : DefaultInspectorLogTailLines;
        chatMermaidTimeoutMilliseconds = section.ChatMermaidTimeoutMilliseconds is { } chatMermaidTimeoutMillisecondsLoaded
            ? Math.Clamp(chatMermaidTimeoutMillisecondsLoaded, MinChatMermaidTimeoutMilliseconds, MaxChatMermaidTimeoutMilliseconds)
            : DefaultChatMermaidTimeoutMilliseconds;
        projectsCloneTimeoutSeconds = section.ProjectsCloneTimeoutSeconds is { } projectsCloneTimeoutSecondsLoaded
            ? Math.Clamp(projectsCloneTimeoutSecondsLoaded, MinProjectsCloneTimeoutSeconds, MaxProjectsCloneTimeoutSeconds)
            : DefaultProjectsCloneTimeoutSeconds;
        rateLimitEnabled = section.RateLimitEnabled ?? DefaultRateLimitEnabled;
        rateLimitRequestsPerMinute = section.RateLimitRequestsPerMinute is { } rateLimitRequestsPerMinuteLoaded
            ? Math.Clamp(rateLimitRequestsPerMinuteLoaded, MinRateLimitRequestsPerMinute, MaxRateLimitRequestsPerMinute)
            : DefaultRateLimitRequestsPerMinute;
        rateLimitTokensPerMinute = section.RateLimitTokensPerMinute is { } rateLimitTokensPerMinuteLoaded
            ? Math.Clamp(rateLimitTokensPerMinuteLoaded, MinRateLimitTokensPerMinute, MaxRateLimitTokensPerMinute)
            : DefaultRateLimitTokensPerMinute;
        rateLimitAutomationGapSeconds = section.RateLimitAutomationGapSeconds is { } rateLimitAutomationGapSecondsLoaded
            ? Math.Clamp(rateLimitAutomationGapSecondsLoaded, MinRateLimitAutomationGapSeconds, MaxRateLimitAutomationGapSeconds)
            : DefaultRateLimitAutomationGapSeconds;
        rateLimitOverrides = NormalizeRateLimitOverrides(section.RateLimitOverrides);
        idleArchiveScope = Token(section.IdleArchiveScope, IdleArchiveScopeTokens, DefaultIdleArchiveScope);
        updatesCheckFrequency = Token(section.UpdatesCheckFrequency, UpdatesCheckFrequencyTokens, DefaultUpdatesCheckFrequency);
        updatesChannel = Token(section.UpdatesChannel, UpdatesChannelTokens, DefaultUpdatesChannel);
        updatesManifestUrl = Text(section.UpdatesManifestUrl, DefaultUpdatesManifestUrl);
        extensionRepositoryUrl = Text(section.ExtensionRepositoryUrl, DefaultExtensionRepositoryUrl);
        keymapOverrides = NormalizeKeymapOverrides(section.KeymapOverrides);
        reviewMode = Token(section.ReviewMode, ReviewModeTokens, DefaultReviewMode);
        reviewAfterStepCommit = section.ReviewAfterStepCommit ?? DefaultReviewAfterStepCommit;
        terminalFontFamily = Text(section.TerminalFontFamily, DefaultTerminalFontFamily);
        terminalFontSize = section.TerminalFontSize is { } terminalFontSizeLoaded && !double.IsNaN(terminalFontSizeLoaded)
            ? (terminalFontSizeLoaded <= 0 ? 0 : Math.Clamp(terminalFontSizeLoaded, MinTerminalFontSize, MaxTerminalFontSize))
            : DefaultTerminalFontSize;
        paletteExcludeDirectories = Text(section.PaletteExcludeDirectories, DefaultPaletteExcludeDirectories);
        chatMermaidDiagramTypes = Text(section.ChatMermaidDiagramTypes, DefaultChatMermaidDiagramTypes);
        projectsCloneDirectory = Text(section.ProjectsCloneDirectory, DefaultProjectsCloneDirectory);
        codeScriptMaxConcurrentCalls = section.CodeScriptMaxConcurrentCalls is { } codeScriptMaxConcurrentCallsLoaded
            ? Math.Clamp(codeScriptMaxConcurrentCallsLoaded, MinCodeScriptMaxConcurrentCalls, MaxCodeScriptMaxConcurrentCalls)
            : DefaultCodeScriptMaxConcurrentCalls;
        codeScriptInnerResultChars = section.CodeScriptInnerResultChars is { } codeScriptInnerResultCharsLoaded
            ? Math.Clamp(codeScriptInnerResultCharsLoaded, MinCodeScriptInnerResultChars, MaxCodeScriptInnerResultChars)
            : DefaultCodeScriptInnerResultChars;
        codeScriptTools = Text(section.CodeScriptTools, DefaultCodeScriptTools);
        modelsHidden = NormalizeNames(section.ModelsHidden);
    }

    /// <summary>The section written back to <c>settings.json</c>; the stored text is the live, validated value.</summary>
    internal PreferencesSection ToSection() =>
        new()
        {
            UiFontFamily = uiFontFamily,
            UiFontSize = uiFontSize,
            CodeFontFamily = codeFontFamily,
            CodeFontSize = codeFontSize,
            Theme = ThemeToken(theme),
            Language = language,
            TerminalShell = terminalShell,
            TerminalArguments = terminalArguments,
            TerminalScrollbackLines = terminalScrollbackLines,
            GitPullStrategy = gitPullStrategy,
            GitNetworkTimeoutSeconds = gitNetworkTimeoutSeconds,
            GitStepCommits = gitStepCommits,
            GitChecksPollSeconds = gitChecksPollSeconds,
            GitChecksMaxWaitMinutes = gitChecksMaxWaitMinutes,
            Notifications = notifications,
            GitGhPath = gitGhPath,
            ToolsShellPath = toolsShellPath,
            ToolsRipgrepPath = toolsRipgrepPath,
            ToolsBashTimeoutSeconds = toolsBashTimeoutSeconds,
            ToolsDisabled = [.. toolsDisabled],
            ToolsPermission = toolsPermission,
            SkillImports = [.. skillImports],
            SkillsDisabled = [.. skillsDisabled],
            SkillSets = [.. skillSets],
            EditorShowLineNumbers = editorShowLineNumbers,
            EditorWordWrap = editorWordWrap,
            EditorShowSpaces = editorShowSpaces,
            EditorShowTabs = editorShowTabs,
            EditorShowEndOfLine = editorShowEndOfLine,
            EditorShowControlCharacters = editorShowControlCharacters,
            EditorScrollBelowDocument = editorScrollBelowDocument,
            EditorHighlightCurrentLine = editorHighlightCurrentLine,
            EditorHyperlinks = editorHyperlinks,
            EditorAutoFolding = editorAutoFolding,
            EditorShowInlayHints = editorShowInlayHints,
            EditorIndentationSize = editorIndentationSize,
            EditorTabsToSpaces = editorTabsToSpaces,
            EditorColumnRulers = editorColumnRulers,
            EditorTheme = editorTheme,
            AgentsMaxParallelSubAgents = agentsMaxParallelSubAgents,
            OrchestrationEnabled = orchestrationEnabled,
            ReviewToolEnabled = reviewToolEnabled,
            StepReviewRequired = stepReviewRequired,
            PlanApprovalRequired = planApprovalRequired,
            ReviewAutoFix = reviewAutoFix,
            ReviewAutoRereview = reviewAutoRereview,
            ReviewAutoFixMaxRounds = reviewAutoFixMaxRounds,
            ReviewModelId = reviewModelId.Length == 0 ? null : reviewModelId,
            ReviewThinking = reviewThinking.Length == 0 ? null : reviewThinking,
            IdleArchiveEnabled = idleArchiveEnabled,
            IdleArchiveDays = idleArchiveDays,
            NotificationPermissionReprompt = notificationPermissionReprompt,
            PalettePerSourceLimit = palettePerSourceLimit,
            ChatToolImageThumbnailPixels = chatToolImageThumbnailPixels,
            ChatToolImagesToModel = chatToolImagesToModel,
            ToolsBashCaptureKilobytes = toolsBashCaptureKilobytes,
            ToolsGrepMaxResults = toolsGrepMaxResults,
            ToolsIgnoredDirectories = toolsIgnoredDirectories,
            ChatArtifactSpillChars = chatArtifactSpillChars,
            ChatArtifactPreviewChars = chatArtifactPreviewChars,
            FilesCsvMaxRows = filesCsvMaxRows,
            FilesNotebookOutputKilobytes = filesNotebookOutputKilobytes,
            FilesImagePreviewMaxMegabytes = filesImagePreviewMaxMegabytes,
            GitChecksNoChecksConfirmations = gitChecksNoChecksConfirmations,
            GitChecksFailureLogTailLines = gitChecksFailureLogTailLines,
            GitReviewDiffMaxChars = gitReviewDiffMaxChars,
            GitReviewMaxCommits = gitReviewMaxCommits,
            GitReviewMaxFiles = gitReviewMaxFiles,
            GitReviewFieldMaxChars = gitReviewFieldMaxChars,
            McpRequestTimeoutSeconds = mcpRequestTimeoutSeconds,
            McpReconnectInitialDelaySeconds = mcpReconnectInitialDelaySeconds,
            McpToolSearchLimit = mcpToolSearchLimit,
            McpStderrTailLines = mcpStderrTailLines,
            InspectorLogTailLines = inspectorLogTailLines,
            ChatMermaidTimeoutMilliseconds = chatMermaidTimeoutMilliseconds,
            ProjectsCloneTimeoutSeconds = projectsCloneTimeoutSeconds,
            RateLimitEnabled = rateLimitEnabled,
            RateLimitRequestsPerMinute = rateLimitRequestsPerMinute,
            RateLimitTokensPerMinute = rateLimitTokensPerMinute,
            RateLimitAutomationGapSeconds = rateLimitAutomationGapSeconds,
            RateLimitOverrides = rateLimitOverrides.Count == 0 ? null : [.. rateLimitOverrides],
            IdleArchiveScope = idleArchiveScope,
            UpdatesCheckFrequency = updatesCheckFrequency,
            UpdatesChannel = updatesChannel,
            UpdatesManifestUrl = updatesManifestUrl,
            ExtensionRepositoryUrl = extensionRepositoryUrl,
            KeymapOverrides = keymapOverrides.Count == 0 ? null : [.. keymapOverrides],
            ReviewMode = reviewMode,
            ReviewAfterStepCommit = reviewAfterStepCommit,
            TerminalFontFamily = terminalFontFamily,
            TerminalFontSize = terminalFontSize,
            PaletteExcludeDirectories = paletteExcludeDirectories,
            ChatMermaidDiagramTypes = chatMermaidDiagramTypes,
            ProjectsCloneDirectory = projectsCloneDirectory,
            CodeScriptMaxConcurrentCalls = codeScriptMaxConcurrentCalls,
            CodeScriptInnerResultChars = codeScriptInnerResultChars,
            CodeScriptTools = codeScriptTools,
            ModelsHidden = modelsHidden.Count == 0 ? null : [.. modelsHidden],
        };

    /// <summary>
    /// Normalizes keymap override entries (wave W10e): <c>actionId|gesture</c>, both sides trimmed and non-empty, one entry
    /// per action (the last wins). Gesture syntax itself is validated by the keymap catalog, not here — the preference only
    /// keeps the shape, exactly like <see cref="NormalizeRateLimitOverrides"/> keeps the provider-override shape.
    /// </summary>
    private static string[] NormalizeKeymapOverrides(IEnumerable<string>? entries)
    {
        if (entries is null)
        {
            return [];
        }

        var byAction = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var separator = entry.IndexOf(KeymapOverrideSeparator);
            if (separator <= 0 || separator == entry.Length - 1)
            {
                continue;
            }

            var actionId = entry[..separator].Trim();
            var gesture = entry[(separator + 1)..].Trim();
            if (actionId.Length == 0 || gesture.Length == 0 || actionId.Contains(KeymapOverrideSeparator))
            {
                continue;
            }

            byAction[actionId] = actionId + KeymapOverrideSeparator + gesture;
        }

        return [.. byAction.Values.Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Reads the stored <c>language</c> value into <see cref="Loc.System"/> or a shipped tag. The three values older
    /// versions wrote (<c>chinese</c>, <c>english</c>, <c>system</c>) are user data, not a compatibility layer: they are
    /// translated once on read and written back as tags. A value that matches no shipped language is reported so the
    /// settings page can say so, and the preference behaves as <see cref="Loc.System"/>.
    /// </summary>
    internal static bool TryParseLanguage(string? text, out string parsed)
    {
        parsed = Loc.System;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var trimmed = text.Trim();
        switch (trimmed.ToLowerInvariant())
        {
            case "system":
                return true;
            case "chinese" or "zh" or "zh-cn" or "zh-hans":
                parsed = "zh-Hans";
                return true;
            case "english" or "en" or "en-us":
                parsed = "en";
                return true;
        }

        if (LanguageMatcher.Match(trimmed, LocTable.Languages) is { } tag)
        {
            parsed = tag;
            return true;
        }

        return false;
    }

    /// <summary>Reads a <c>theme</c> token; empty or unknown text means <see cref="ThemeMode.System"/>.</summary>
    internal static ThemeMode ParseTheme(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "light" => ThemeMode.Light,
        "dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    private static string ThemeToken(ThemeMode theme) => theme switch
    {
        ThemeMode.Light => "light",
        ThemeMode.Dark => "dark",
        _ => "system",
    };

    /// <summary>The valid ruler columns of <paramref name="value"/>, ascending and deduplicated; the editor feeds them to the view.</summary>
    internal static IReadOnlyList<int> ParseRulers(string? value)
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
        return columns;
    }

    /// <summary>Reads a review thinking token; a missing, unknown or differently cased one means “the Reviewer's own step”.</summary>
    internal static string ReviewThinkingToken(string? value)
    {
        var token = (value ?? string.Empty).Trim().ToLowerInvariant();
        return ReviewThinkingSteps.Contains(token, StringComparer.Ordinal) ? token : string.Empty;
    }

    /// <summary>Reads a theme token; a missing or unknown value means “follow the UI”.</summary>
    internal static string ThemeToken(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            EditorThemeLight => EditorThemeLight,
            EditorThemeDark => EditorThemeDark,
            _ => EditorThemeAuto,
        };

    /// <summary>
    /// Keeps the readable override entries, normalized: the id is trimmed but its case is kept (provider ids are compared ordinally everywhere else: the limiter, the table), the two
    /// numbers are clamped to the same ranges the fields offer, and an entry that states nothing is dropped. Sorted by id so the
    /// file and the published policy are stable across edits.
    /// </summary>
    private static string[] NormalizeRateLimitOverrides(IEnumerable<string>? entries)
    {
        if (entries is null)
        {
            return [];
        }

        var byProvider = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var parts = entry.Split(RateLimitOverrideSeparator);
            if (parts.Length < RateLimitOverrideFields)
            {
                continue;
            }

            var providerId = parts[0].Trim();
            var requests = Number(parts[1], MaxRateLimitRequestsPerMinute);
            var tokens = Number(parts[2], MaxRateLimitTokensPerMinute);
            if (providerId.Length == 0 || (requests is null && tokens is null))
            {
                continue;
            }

            byProvider[providerId] = FormatRateLimitOverride(providerId, requests, tokens);
        }

        return [.. byProvider.Values.Order(StringComparer.Ordinal)];
    }

    private static string FormatRateLimitOverride(string providerId, int? requestsPerMinute, int? tokensPerMinute) =>
        providerId + RateLimitOverrideSeparator
        + (requestsPerMinute?.ToString(CultureInfo.InvariantCulture) ?? string.Empty) + RateLimitOverrideSeparator
        + (tokensPerMinute?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary>
    /// One stored number, clamped to <paramref name="maximum"/>; an empty field inherits and therefore reads as null. A number
    /// too large for an int is clamped rather than dropped: a hand-edited file that says "one billion" asked for a ceiling, not
    /// for the default, and silently reading it as "inherit" would loosen a limit the user meant to tighten.
    /// </summary>
    private static int? Number(string text, int maximum)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wide))
        {
            return (int)Math.Clamp(wide, 0, maximum);
        }

        return null;
    }

    private static string[] NormalizeNames(IEnumerable<string>? names) =>
        names is null
            ? []
            : [.. names.Select(static n => n?.Trim() ?? string.Empty)
                .Where(static n => n.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)];

    private static string Token(string? value, string[] allowed, string fallback)
    {
        var trimmed = value?.Trim();
        foreach (var token in allowed)
        {
            if (string.Equals(token, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }
        }

        return fallback;
    }

    private static string Text(string? value, string fallback) => value?.Trim() ?? fallback;

    /// <summary>
    /// A stored font chain: a missing value (a section written before the key existed) is the OS default chain, an empty one
    /// stays empty - that is the explicit "follow the system default font" choice the appearance page offers.
    /// </summary>
    private static string Family(string? value, string fallback) => value is null ? fallback : value.Trim();

    private static double Size(double? value, double fallback) =>
        value is { } size && !double.IsNaN(size) ? Math.Clamp(size, MinFontSize, MaxFontSize) : fallback;

    /// <summary>Reads a <c>toolsPermission</c> token; a missing or unknown value is the workspace default, never an error.</summary>
    private static string Permission(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            ToolsPermissionAll => ToolsPermissionAll,
            _ => ToolsPermissionWorkspace,
        };

    /// <summary>Reads a <c>gitPullStrategy</c> token; a missing or unknown value is the default, never an error.</summary>
    private static string PullStrategy(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            GitPullStrategyRebase => GitPullStrategyRebase,
            GitPullStrategyMerge => GitPullStrategyMerge,
            _ => DefaultGitPullStrategy,
        };
}

/// <summary>
/// The <c>preferences</c> section of <c>settings.json</c>: every property optional, so a hand-written or older file still
/// loads and a value that is absent keeps its default. The language is stored as a token, not as a number.
/// </summary>
internal sealed class PreferencesSection
{
    [JsonPropertyName("uiFontFamily")]
    public string? UiFontFamily { get; set; }

    [JsonPropertyName("uiFontSize")]
    public double? UiFontSize { get; set; }

    [JsonPropertyName("codeFontFamily")]
    public string? CodeFontFamily { get; set; }

    [JsonPropertyName("codeFontSize")]
    public double? CodeFontSize { get; set; }

    /// <summary><c>system</c> | <c>light</c> | <c>dark</c>; absent means <c>system</c>.</summary>
    [JsonPropertyName("theme")]
    public string? Theme { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("terminalShell")]
    public string? TerminalShell { get; set; }

    [JsonPropertyName("terminalArguments")]
    public string? TerminalArguments { get; set; }

    [JsonPropertyName("terminalScrollbackLines")]
    public int? TerminalScrollbackLines { get; set; }
    [JsonPropertyName("gitPullStrategy")]
    public string? GitPullStrategy { get; set; }

    [JsonPropertyName("gitNetworkTimeoutSeconds")]
    public int? GitNetworkTimeoutSeconds { get; set; }

    [JsonPropertyName("gitStepCommits")]
    public bool? GitStepCommits { get; set; }

    [JsonPropertyName("gitChecksPollSeconds")]
    public int? GitChecksPollSeconds { get; set; }

    [JsonPropertyName("gitChecksMaxWaitMinutes")]
    public int? GitChecksMaxWaitMinutes { get; set; }

    [JsonPropertyName("notifications")]
    public bool? Notifications { get; set; }

    /// <summary>
    /// The key this one switch used when it only covered the end of a checks wait. Still read so an older settings file does
    /// not lose the choice; never written back.
    /// </summary>
    [JsonPropertyName("gitNotifications")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyGitNotifications { get; set; }

    [JsonPropertyName("gitGhPath")]
    public string? GitGhPath { get; set; }

    [JsonPropertyName("toolsShellPath")]
    public string? ToolsShellPath { get; set; }

    [JsonPropertyName("toolsRipgrepPath")]
    public string? ToolsRipgrepPath { get; set; }

    [JsonPropertyName("toolsBashTimeoutSeconds")]
    public int? ToolsBashTimeoutSeconds { get; set; }

    /// <summary>Names of the built-in tools switched off; absent when every tool is on.</summary>
    [JsonPropertyName("toolsDisabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ToolsDisabled { get; set; }

    /// <summary><c>workspace</c> | <c>all</c>; absent means the workspace mode.</summary>
    [JsonPropertyName("toolsPermission")]
    public string? ToolsPermission { get; set; }

    /// <summary>The skill directories the user added one by one; absent when none were added.</summary>
    [JsonPropertyName("skillImports")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SkillImports { get; set; }

    /// <summary>Names of the skills switched off everywhere; absent when every skill is on.</summary>
    [JsonPropertyName("skillsDisabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SkillsDisabled { get; set; }

    /// <summary><c>key|name,name</c> entries for the two root sets and each agent kind; an absent key uses its default.</summary>
    [JsonPropertyName("skillSets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SkillSets { get; set; }

    [JsonPropertyName("editorShowLineNumbers")]
    public bool? EditorShowLineNumbers { get; set; }

    [JsonPropertyName("editorWordWrap")]
    public bool? EditorWordWrap { get; set; }

    [JsonPropertyName("editorShowSpaces")]
    public bool? EditorShowSpaces { get; set; }

    [JsonPropertyName("editorShowTabs")]
    public bool? EditorShowTabs { get; set; }

    [JsonPropertyName("editorShowEndOfLine")]
    public bool? EditorShowEndOfLine { get; set; }

    [JsonPropertyName("editorShowControlCharacters")]
    public bool? EditorShowControlCharacters { get; set; }

    [JsonPropertyName("editorScrollBelowDocument")]
    public bool? EditorScrollBelowDocument { get; set; }

    [JsonPropertyName("editorHighlightCurrentLine")]
    public bool? EditorHighlightCurrentLine { get; set; }

    [JsonPropertyName("editorHyperlinks")]
    public bool? EditorHyperlinks { get; set; }

    [JsonPropertyName("editorAutoFolding")]
    public bool? EditorAutoFolding { get; set; }

    [JsonPropertyName("editorShowInlayHints")]
    public bool? EditorShowInlayHints { get; set; }

    [JsonPropertyName("editorIndentationSize")]
    public int? EditorIndentationSize { get; set; }

    [JsonPropertyName("editorTabsToSpaces")]
    public bool? EditorTabsToSpaces { get; set; }

    [JsonPropertyName("editorColumnRulers")]
    public string? EditorColumnRulers { get; set; }

    [JsonPropertyName("editorTheme")]
    public string? EditorTheme { get; set; }

    [JsonPropertyName("agentsMaxParallelSubAgents")]
    public int? AgentsMaxParallelSubAgents { get; set; }


    [JsonPropertyName("orchestrationEnabled")]
    public bool? OrchestrationEnabled { get; set; }

    /// <summary>The retired master switch: read so an old file keeps its meaning, never written back.</summary>
    [JsonPropertyName("workflowGatesEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WorkflowGatesEnabled { get; set; }

    [JsonPropertyName("reviewToolEnabled")]
    public bool? ReviewToolEnabled { get; set; }

    [JsonPropertyName("stepReviewRequired")]
    public bool? StepReviewRequired { get; set; }

    [JsonPropertyName("planApprovalRequired")]
    public bool? PlanApprovalRequired { get; set; }

    [JsonPropertyName("reviewAutoFix")]
    public bool? ReviewAutoFix { get; set; }

    [JsonPropertyName("reviewAutoRereview")]
    public bool? ReviewAutoRereview { get; set; }

    [JsonPropertyName("reviewAutoFixMaxRounds")]
    public int? ReviewAutoFixMaxRounds { get; set; }

    [JsonPropertyName("reviewModelId")]
    public string? ReviewModelId { get; set; }

    [JsonPropertyName("reviewThinking")]
    public string? ReviewThinking { get; set; }

    [JsonPropertyName("idleArchiveEnabled")]
    public bool? IdleArchiveEnabled { get; set; }

    [JsonPropertyName("idleArchiveDays")]
    public int? IdleArchiveDays { get; set; }

    [JsonPropertyName("notificationPermissionReprompt")]
    public bool? NotificationPermissionReprompt { get; set; }

    [JsonPropertyName("palettePerSourceLimit")]
    public int? PalettePerSourceLimit { get; set; }

    [JsonPropertyName("chatToolImageThumbnailPixels")]
    public int? ChatToolImageThumbnailPixels { get; set; }

    [JsonPropertyName("chatToolImagesToModel")]
    public bool? ChatToolImagesToModel { get; set; }

    [JsonPropertyName("toolsBashCaptureKilobytes")]
    public int? ToolsBashCaptureKilobytes { get; set; }

    [JsonPropertyName("toolsGrepMaxResults")]
    public int? ToolsGrepMaxResults { get; set; }

    [JsonPropertyName("toolsIgnoredDirectories")]
    public string? ToolsIgnoredDirectories { get; set; }

    [JsonPropertyName("chatArtifactSpillChars")]
    public int? ChatArtifactSpillChars { get; set; }

    [JsonPropertyName("chatArtifactPreviewChars")]
    public int? ChatArtifactPreviewChars { get; set; }

    [JsonPropertyName("filesCsvMaxRows")]
    public int? FilesCsvMaxRows { get; set; }

    [JsonPropertyName("filesNotebookOutputKilobytes")]
    public int? FilesNotebookOutputKilobytes { get; set; }

    [JsonPropertyName("filesImagePreviewMaxMegabytes")]
    public int? FilesImagePreviewMaxMegabytes { get; set; }

    [JsonPropertyName("gitChecksNoChecksConfirmations")]
    public int? GitChecksNoChecksConfirmations { get; set; }

    [JsonPropertyName("gitChecksFailureLogTailLines")]
    public int? GitChecksFailureLogTailLines { get; set; }

    [JsonPropertyName("gitReviewDiffMaxChars")]
    public int? GitReviewDiffMaxChars { get; set; }

    [JsonPropertyName("gitReviewMaxCommits")]
    public int? GitReviewMaxCommits { get; set; }

    [JsonPropertyName("gitReviewMaxFiles")]
    public int? GitReviewMaxFiles { get; set; }

    [JsonPropertyName("gitReviewFieldMaxChars")]
    public int? GitReviewFieldMaxChars { get; set; }

    [JsonPropertyName("mcpRequestTimeoutSeconds")]
    public int? McpRequestTimeoutSeconds { get; set; }

    [JsonPropertyName("mcpReconnectInitialDelaySeconds")]
    public int? McpReconnectInitialDelaySeconds { get; set; }

    [JsonPropertyName("mcpToolSearchLimit")]
    public int? McpToolSearchLimit { get; set; }

    [JsonPropertyName("mcpStderrTailLines")]
    public int? McpStderrTailLines { get; set; }

    [JsonPropertyName("inspectorLogTailLines")]
    public int? InspectorLogTailLines { get; set; }

    [JsonPropertyName("chatMermaidTimeoutMilliseconds")]
    public int? ChatMermaidTimeoutMilliseconds { get; set; }

    [JsonPropertyName("projectsCloneTimeoutSeconds")]
    public int? ProjectsCloneTimeoutSeconds { get; set; }

    [JsonPropertyName("rateLimitEnabled")]
    public bool? RateLimitEnabled { get; set; }

    [JsonPropertyName("rateLimitRequestsPerMinute")]
    public int? RateLimitRequestsPerMinute { get; set; }

    [JsonPropertyName("rateLimitTokensPerMinute")]
    public int? RateLimitTokensPerMinute { get; set; }

    [JsonPropertyName("rateLimitAutomationGapSeconds")]
    public int? RateLimitAutomationGapSeconds { get; set; }

    /// <summary>Per-provider ceilings as <c>id|requests|tokens</c>; absent when every provider uses the global numbers.</summary>
    [JsonPropertyName("rateLimitOverrides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RateLimitOverrides { get; set; }

    [JsonPropertyName("idleArchiveScope")]
    public string? IdleArchiveScope { get; set; }

    [JsonPropertyName("updatesCheckFrequency")]
    public string? UpdatesCheckFrequency { get; set; }

    [JsonPropertyName("updatesChannel")]
    public string? UpdatesChannel { get; set; }

    [JsonPropertyName("updatesManifestUrl")]
    public string? UpdatesManifestUrl { get; set; }

    [JsonPropertyName("extensionRepositoryUrl")]
    public string? ExtensionRepositoryUrl { get; set; }

    /// <summary>Keymap overrides as <c>actionId|gesture</c>; absent when every action uses its default.</summary>
    [JsonPropertyName("keymapOverrides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? KeymapOverrides { get; set; }

    [JsonPropertyName("reviewMode")]
    public string? ReviewMode { get; set; }

    [JsonPropertyName("reviewAfterStepCommit")]
    public bool? ReviewAfterStepCommit { get; set; }

    [JsonPropertyName("terminalFontFamily")]
    public string? TerminalFontFamily { get; set; }

    [JsonPropertyName("terminalFontSize")]
    public double? TerminalFontSize { get; set; }

    [JsonPropertyName("paletteExcludeDirectories")]
    public string? PaletteExcludeDirectories { get; set; }

    [JsonPropertyName("chatMermaidDiagramTypes")]
    public string? ChatMermaidDiagramTypes { get; set; }

    [JsonPropertyName("projectsCloneDirectory")]
    public string? ProjectsCloneDirectory { get; set; }

    [JsonPropertyName("codeScriptMaxConcurrentCalls")]
    public int? CodeScriptMaxConcurrentCalls { get; set; }

    [JsonPropertyName("codeScriptInnerResultChars")]
    public int? CodeScriptInnerResultChars { get; set; }

    [JsonPropertyName("codeScriptTools")]
    public string? CodeScriptTools { get; set; }

    [JsonPropertyName("modelsHidden")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ModelsHidden { get; set; }
}

/// <summary>The <c>preferences</c> section, serialized through this source-generated context (no reflection, AOT safe).</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PreferencesSection))]
internal sealed partial class PreferencesJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Loads and saves <see cref="AppPreferences"/> as the <c>preferences</c> section of <c>settings.json</c>, preserving every
/// other section byte-for-byte in meaning (the provider section is read by <c>ProviderStore</c>). Reads and writes
/// run on a background thread; a corrupt or missing section yields defaults and is reported through <see cref="LoadProblem"/>.
/// </summary>
internal sealed class PreferencesStore : IAsyncDisposable
{
    /// <summary>How long a burst of edits waits before it becomes one file write.</summary>
    private const int DebounceMilliseconds = 500;

    private const string SectionName = "preferences";
    private const string BackupSuffix = ".bak";

    /// <summary>Whole-document output: other sections keep their values, only their whitespace is normalized.</summary>
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly string settingsPath;
    private readonly Lock gate = new();
    private readonly AppPreferences current = new();
    private CancellationTokenSource? debounce;
    private byte[]? originalBytes;
    private LocText loadProblem;
    private bool protectOriginal;
    private bool dirty;
    private bool disposed;
    private int version;
    private int saveCount;

    public PreferencesStore(string settingsPath)
    {
        this.settingsPath = Path.GetFullPath(settingsPath);
        BackupPath = this.settingsPath + BackupSuffix;
        current.PropertyChanged += OnCurrentChanged;
    }

    public AppPreferences Current => current;

    /// <summary>Null when the last load succeeded or the file did not exist. Resolved on read, so the row in the
    /// settings page follows a language switch.</summary>
    public string? LoadProblem
    {
        get
        {
            lock (gate)
            {
                return loadProblem.IsEmpty ? null : loadProblem.Resolve();
            }
        }
    }

    /// <summary>Where an unreadable <c>settings.json</c> is preserved before the first write replaces it.</summary>
    internal string BackupPath { get; }

    /// <summary>Completed file writes; a burst of edits still lands as one write.</summary>
    internal int SaveCount
    {
        get
        {
            lock (gate)
            {
                return saveCount;
            }
        }
    }

    public async Task LoadAsync(CancellationToken ct)
    {
        var outcome = await Task.Run(() => Read(ct), ct).ConfigureAwait(false);

        lock (gate)
        {
            loadProblem = outcome.Problem;
            protectOriginal = !outcome.Problem.IsEmpty;
            originalBytes = outcome.Protect ? outcome.Raw : null;
            dirty = false;
        }

        current.ApplyLoaded(outcome.Section ?? new PreferencesSection(), outcome.Language ?? Loc.System);
    }

    /// <summary>Writes immediately (atomic replace via Forge.IO); normally called by the debounce, and once on dispose.</summary>
    public async Task SaveAsync(CancellationToken ct)
    {
        CancellationTokenSource? pending;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            pending = debounce;
            debounce = null;
        }

        Cancel(pending);
        await Task.Run(() => SaveCore(ct), ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? pending;
        bool flush;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            pending = debounce;
            debounce = null;
            flush = dirty;
        }

        Cancel(pending);

        if (!flush)
        {
            return;
        }

        try
        {
            await Task.Run(() => SaveCore(CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            AppLogs.Preferences.ZLogError(exception, $"the final save failed");
        }
    }

    /// <summary>
    /// Any preference change is a user edit: the load path writes the fields without notifying, so a notification can only
    /// come from a setter. Each edit restarts the 500 ms window; the write itself runs on the thread pool.
    /// </summary>
    private void OnCurrentChanged(object? sender, PropertyChangedEventArgs e)
    {
        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            version++;
            dirty = true;
            previous = debounce;
            cts = new CancellationTokenSource();
            debounce = cts;
        }

        Cancel(previous);
        _ = DebounceAsync(cts.Token);
    }

    private async Task DebounceAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(DebounceMilliseconds, ct).ConfigureAwait(false);
            SaveCore(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            AppLogs.Preferences.ZLogError(exception, $"save failed");
        }
    }

    /// <summary>The one write path: keep every other section, back up an unreadable file once, then replace atomically.</summary>
    private void SaveCore(CancellationToken ct)
    {
        // The provider store rewrites the same file: both merges have to see each other's writes.
        using var lease = Composition.SettingsFileMutex.Acquire(settingsPath);

        var section = current.ToSection();
        int snapshot;
        bool shouldBackUp;
        byte[]? retained;
        lock (gate)
        {
            snapshot = version;
            shouldBackUp = protectOriginal;
            retained = originalBytes;
        }

        var existing = ReadExistingBytes(ct);
        var document = existing is { Length: > 0 } ? TryParseDocument(existing) : null;

        // A file that turned invalid after the load is still the user's content: back it up before it is replaced.
        var unreadable = existing is { Length: > 0 } && document is null;
        if (shouldBackUp || unreadable)
        {
            var source = existing is { Length: > 0 } ? existing : retained;
            if (source is { Length: > 0 })
            {
                AtomicFile.WriteAllBytes(BackupPath, source, null, ct);
            }
        }

        document ??= new JsonObject();
        document[SectionName] = JsonSerializer.SerializeToNode(section, PreferencesJsonContext.Default.PreferencesSection);

        AtomicFile.WriteAllBytes(settingsPath, Encoding.UTF8.GetBytes(document.ToJsonString(WriteOptions) + "\n"), null, ct);

        lock (gate)
        {
            if (snapshot == version)
            {
                dirty = false;
            }

            protectOriginal = false;
            originalBytes = null;
            saveCount++;
        }
    }

    private LoadOutcome Read(CancellationToken ct)
    {
        byte[]? bytes;
        try
        {
            bytes = AtomicFile.ReadAllBytesShared(settingsPath, null, ct);
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            return new LoadOutcome(null, null, ShellStrings.DiagPreferencesReadText(exception.Message), null, false);
        }

        if (bytes is null || bytes.Length == 0)
        {
            return new LoadOutcome(null, null, default, null, false);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(bytes);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return new LoadOutcome(null, null, ShellStrings.DiagPreferencesInvalidJsonText(exception.Message), bytes, true);
        }

        if (parsed is not JsonObject document)
        {
            return new LoadOutcome(null, null, ShellStrings.DiagPreferencesNotObjectText(), bytes, true);
        }

        if (document[SectionName] is not { } node)
        {
            return new LoadOutcome(null, null, default, null, false);
        }

        if (node is not JsonObject)
        {
            return new LoadOutcome(null, null, ShellStrings.DiagPreferencesSectionNotObjectText(), bytes, true);
        }

        PreferencesSection? section;
        try
        {
            section = node.Deserialize(PreferencesJsonContext.Default.PreferencesSection);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            return new LoadOutcome(null, null, ShellStrings.DiagPreferencesSectionInvalidText(exception.Message), bytes, true);
        }

        if (section is null)
        {
            return new LoadOutcome(null, null, default, null, false);
        }

        if (!AppPreferences.TryParseLanguage(section.Language, out var language))
        {
            return new LoadOutcome(section, Loc.System, ShellStrings.DiagPreferencesLanguageUnknownText(section.Language), bytes, true);
        }

        return new LoadOutcome(section, language, default, null, false);
    }

    /// <summary>Re-reads the whole file so the write is a merge, not an overwrite; null when it is missing.</summary>
    private byte[]? ReadExistingBytes(CancellationToken ct)
    {
        try
        {
            return AtomicFile.ReadAllBytesShared(settingsPath, null, ct);
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            AppLogs.Preferences.ZLogWarning($"the existing settings.json could not be read: {exception.Message}");
            return null;
        }
    }

    private static JsonObject? TryParseDocument(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void Cancel(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        cancellation.Dispose();
    }

    private static bool IsFileFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;

    /// <summary>What one read of <c>settings.json</c> produced: values, the resolved language, and whether the file must survive.</summary>
    private readonly record struct LoadOutcome(
        PreferencesSection? Section,
        string? Language,
        LocText Problem,
        byte[]? Raw,
        bool Protect);
}
