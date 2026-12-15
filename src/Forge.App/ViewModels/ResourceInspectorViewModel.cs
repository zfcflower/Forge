using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.IO.Antigravity;
using Forge.Mcp;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Whether the prompt snapshot can be reloaded right now, and if not, why not.</summary>
internal enum PromptReloadState
{
    /// <summary>The session has no host to reload (read-only view, closed).</summary>
    Unavailable,

    /// <summary>Nothing holds the host: the reload works.</summary>
    Ready,

    /// <summary>A turn is running; the reload is refused until it ends.</summary>
    TurnRunning,

    /// <summary>A child started outside a turn is running; the reload is refused until it ends.</summary>
    AutomationRunning,
}

/// <summary>
/// The one session the resource window shows (implemented by <see cref="SessionWorkspaceViewModel"/>). The window only reads
/// through it and listens for "something changed"; it never writes into the session.
/// </summary>
internal interface IResourceInspectorSource
{
    /// <summary>UI thread: appends every live (queued or running) child an automation started, in the order they started.</summary>
    void CollectAutomationAgents(List<SubAgentViewModel> into);

    /// <summary>UI thread: what the session's tools and prompt snapshot cost in context. Empty before the first turn.</summary>
    ResourceUsage DescribeUsage();

    /// <summary>
    /// UI thread: the account windows the provider this session is on reported in its last answer, or null when it has not
    /// answered yet (or the picker moved to another provider). Not persisted: it is what this session saw, not a global ledger.
    /// </summary>
    ProviderUsageView? DescribeProviderUsage();

    /// <summary>
    /// UI thread: the Antigravity account windows this session last read, or null when it never delegated. Like the provider's
    /// block, it belongs to this session: another tab's reading is a different conversation's, even though the windows are the
    /// same account's.
    /// </summary>
    AntigravityUsageView? DescribeAntigravityUsage();

    /// <summary>
    /// Asks for one background re-read of those windows when this session already has a reading; a no-op before the first
    /// delegation, so opening the window never pays the CLI's network round trip for a session that does not delegate.
    /// </summary>
    void RequestAntigravityQuotaRefresh();

    /// <summary>True while the prompt files changed on disk since the snapshot the host holds was taken.</summary>
    bool PromptsStale { get; }

    /// <summary>Whether the snapshot can be reloaded now.</summary>
    PromptReloadState PromptReload { get; }

    /// <summary>Opens the child's tab (the window's automation rows are links to it).</summary>
    void OpenAgent(SubAgentViewModel agent);

    /// <summary>UI thread: the automation set, the prompt snapshot or the reload state changed, or the session is closing.</summary>
    event EventHandler? RunningResourcesChanged;
}

/// <summary>
/// One window of the account's usage as the resource window draws it: "5h  [bar] 62% · 2h41m 后重置". The bar is the
/// server's own share, so a reading the response did not mention (a null utilization) has a text but no fill.
/// </summary>
/// <param name="Name">The window's short name (5h / 周).</param>
/// <param name="Percent">Its used share as a whole percent, or an em dash when the response gave none.</param>
/// <param name="ResetText">"2h41m 后重置", or empty when there is no reset to count down to.</param>
/// <param name="BarWidth">The filled width in pixels at the bar's 64 px track; 0 when the share is unknown.</param>
internal sealed record ProviderUsageChip(string Name, string Percent, string ResetText, double BarWidth)
{
    /// <summary>Where the fill is: normal, the server's own near-limit warning, or refused.</summary>
    public bool IsWarning { get; init; }

    public bool IsRejected { get; init; }

    public bool HasReset => ResetText.Length > 0;

    private const double TrackWidth = 64;

    /// <summary>
    /// The chips one reading turns into, shorter window first. A window the response said nothing about (no share and no
    /// status) is left out rather than drawn empty; a reading with no windows at all (an API key's minute rate) yields none,
    /// and the window then draws no usage block.
    /// </summary>
    /// <param name="usage">What the session's last answer reported, or null.</param>
    /// <param name="now">The instant the countdowns count from.</param>
    /// <returns>The chips, possibly none.</returns>
    public static IReadOnlyList<ProviderUsageChip> For(ProviderUsageView? usage, DateTimeOffset now)
    {
        if (usage is not { } entry)
        {
            return [];
        }

        var chips = new List<ProviderUsageChip>(2);
        Add(RateLimitWindow.FiveHour, entry.Reading.FiveHourUtilization, entry.Reading.FiveHourResetAt, entry.Reading.FiveHour);
        Add(RateLimitWindow.Weekly, entry.Reading.WeeklyUtilization, entry.Reading.WeeklyResetAt, entry.Reading.Weekly);
        return chips;

        void Add(RateLimitWindow window, double? utilization, DateTimeOffset? resetAt, RateLimitStatus status)
        {
            if (utilization is null && resetAt is null && status == RateLimitStatus.Unknown)
            {
                return;
            }

            ProviderUsageChip Build() => new(
                InstrumentsStrings.QuotaWindowName(window),
                utilization is { } share ? SessionInstrumentsViewModel.QuotaPercentText(share) + "%" : "—",
                resetAt is { } at && at > now
                    ? InstrumentsStrings.SessionStripQuotaReset(InstrumentsStrings.QuotaCountdown(at - now))
                    : string.Empty,
                utilization is { } width ? Math.Round(Math.Clamp(width, 0, 1) * TrackWidth, 1) : 0)
            {
                IsWarning = status == RateLimitStatus.AllowedWarning,
                IsRejected = status == RateLimitStatus.Rejected,
            };

            chips.Add(Build());
        }
    }
}

/// <summary>
/// The account behind the provider this session ran on, as its last answer reported it: the provider's name, the windows and
/// the instant they were read. <c>null</c> from <see cref="IResourceInspectorSource.DescribeProviderUsage"/> before the first
/// answer, which is why the window can show nothing rather than zeroes.
/// </summary>
internal sealed record ProviderUsageView(string ProviderName, ProviderRateLimit Reading, DateTimeOffset ObservedAt);

/// <summary>
/// One Antigravity quota window, drawn like a provider chip but reading a <em>remaining</em> share: the CLI reports what is
/// left ("Weekly Limit Remaining 14%"), so the bar is a fuel gauge and its width is the share still available.
/// </summary>
/// <param name="Name">The window's short name (weekly, 5h), localized.</param>
/// <param name="Percent">"14% left", or an em dash when the CLI reported no number.</param>
/// <param name="ResetText">"resets in 2h41m", or empty when there is no reset to count down to.</param>
/// <param name="BarWidth">The remaining width in pixels at the bar's 64 px track; 0 when the share is unknown.</param>
/// <param name="IsWarning">True when a tenth or less is left.</param>
internal sealed record AntigravityQuotaChip(string Name, string Percent, string ResetText, double BarWidth, bool IsWarning)
{
    /// <summary>Whether there is a reset to count down to (a window without one draws no text after the share).</summary>
    public bool HasReset => ResetText.Length > 0;
}

/// <summary>One group of models that shares a quota (Gemini, Claude and GPT).</summary>
internal sealed record AntigravityQuotaGroupView(string Name, IReadOnlyList<AntigravityQuotaChip> Chips);

/// <summary>The Antigravity account windows one session read, and when.</summary>
internal sealed record AntigravityUsageView(string ObservedText, IReadOnlyList<AntigravityQuotaGroupView> Groups)
{
    /// <summary>
    /// Maps one CLI reading, or null when nothing is drawable (no group has a window that applies). A disabled window is
    /// left out rather than drawn empty: the CLI says it does not apply right now (a 5h window under a spent weekly one).
    /// </summary>
    public static AntigravityUsageView? For(AntigravityQuota? reading, DateTimeOffset now)
    {
        if (reading is null)
        {
            return null;
        }

        var groups = new List<AntigravityQuotaGroupView>(reading.Groups.Count);
        foreach (var group in reading.Groups)
        {
            var chips = new List<AntigravityQuotaChip>(group.Buckets.Count);
            foreach (var bucket in group.Buckets)
            {
                if (bucket.Disabled)
                {
                    continue;
                }

                var remaining = bucket.Remaining is { } share ? Math.Clamp(share, 0, 1) : (double?)null;
                chips.Add(new AntigravityQuotaChip(
                    WindowName(bucket),
                    remaining is { } left
                        ? AntigravityStrings.AntigravityQuotaLeft(Math.Round(left * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture))
                        : "—",
                    bucket.ResetAt is { } reset && reset > now
                        ? AntigravityStrings.AntigravityQuotaResetsIn(InstrumentsStrings.QuotaCountdown(reset - now))
                        : string.Empty,
                    remaining is { } width ? Math.Round(width * 64, 1) : 0,
                    remaining is { } warn && warn <= 0.1));
            }

            if (chips.Count > 0)
            {
                groups.Add(new AntigravityQuotaGroupView(group.Name, chips));
            }
        }

        return groups.Count == 0
            ? null
            : new AntigravityUsageView(AntigravityStrings.AntigravityQuotaObserved(TextFormat.ShortStamp(reading.ReadAt)), groups);

        static string WindowName(AntigravityQuotaBucket bucket) => bucket.Window switch
        {
            "weekly" => InstrumentsStrings.QuotaWindowName(RateLimitWindow.Weekly),
            "5h" => InstrumentsStrings.QuotaWindowName(RateLimitWindow.FiveHour),
            _ => bucket.Name,
        };
    }
}

/// <summary>One tool of a group: its name and what its definition costs; a tool reached only inside run_code costs nothing
/// and says where it is instead.</summary>
internal sealed record ResourceToolViewModel(string Name, UsageSize Size, bool InScripts = false, int Calls = 0)
{
    public string CharsText => InScripts ? ResourceInspectorStrings.ResourcesToolsInScripts : TextFormat.Number(Size.Chars);

    public string TokensText => InScripts ? "—" : "≈ " + TextFormat.Number(Size.Tokens);

    /// <summary>Calls the session made with it; zero is a real answer (a tool it never used) and reads as "0".</summary>
    public string CallsText => TextFormat.Number(Calls);
}

/// <summary>
/// One tool category: the summary line the table always had, and the tools behind it once the row is expanded. The
/// expanded state lives in the window, not here, so a refresh that keeps the row does not fold it.
/// </summary>
internal sealed class ResourceToolGroupViewModel : NotifyingObject
{
    private readonly ObservableCollection<ResourceToolViewModel> tools = [];
    private readonly Action toggle;
    private string name;
    private int count;
    private int calls;
    private UsageSize size;
    private bool isExpanded;

    public ResourceToolGroupViewModel(string key, string name, ToolUsageRow row, bool isExpanded, Action toggle)
    {
        Key = key;
        this.name = name;
        this.isExpanded = isExpanded;
        this.toggle = toggle;
        Tools = new ReadOnlyObservableCollection<ResourceToolViewModel>(tools);
        ToggleCommand = new RelayCommand(() => this.toggle());
        Update(row, name);
    }

    /// <summary>The group key (<see cref="ToolGroups"/>), which is also how the window remembers the expanded state.</summary>
    public string Key { get; }

    public string Name => name;

    public ReadOnlyObservableCollection<ResourceToolViewModel> Tools { get; }

    public string ToolsText => TextFormat.Number(count);

    public string CallsText => TextFormat.Number(calls);

    public string CharsText => TextFormat.Number(size.Chars);

    public string TokensText => "≈ " + TextFormat.Number(size.Tokens);

    public bool IsExpanded
    {
        get => isExpanded;
        set => Set(ref isExpanded, value);
    }

    public RelayCommand ToggleCommand { get; }

    /// <summary>Applies one usage row, raising only what moved; the tool list is rebuilt only when a name or size changed.</summary>
    internal void Update(ToolUsageRow row, string groupName)
    {
        if (!string.Equals(name, groupName, StringComparison.Ordinal))
        {
            name = groupName;
            OnPropertyChanged(nameof(Name));
        }

        if (count != row.Count || size != row.Size || calls != row.Calls)
        {
            count = row.Count;
            calls = row.Calls;
            size = row.Size;
            OnPropertyChanged(nameof(ToolsText));
            OnPropertyChanged(nameof(CallsText));
            OnPropertyChanged(nameof(CharsText));
            OnPropertyChanged(nameof(TokensText));
        }

        var same = tools.Count == row.Entries.Count;
        for (var index = 0; same && index < tools.Count; index++)
        {
            same = string.Equals(tools[index].Name, row.Entries[index].Name, StringComparison.Ordinal)
                && tools[index].Size == row.Entries[index].Size
                && tools[index].InScripts == row.Entries[index].InScripts
                && tools[index].Calls == row.Entries[index].Calls;
        }

        if (same)
        {
            return;
        }

        tools.Clear();
        foreach (var entry in row.Entries)
        {
            tools.Add(new ResourceToolViewModel(entry.Name, entry.Size, entry.InScripts, entry.Calls));
        }
    }
}

/// <summary>The bold total line under a usage table.</summary>
internal sealed class ResourceUsageTotalsViewModel : NotifyingObject
{
    private int count;
    private int calls;
    private UsageSize size;

    public string CountText => TextFormat.Number(count);

    public string CallsText => TextFormat.Number(calls);

    public string CharsText => TextFormat.Number(size.Chars);

    public string TokensText => "≈ " + TextFormat.Number(size.Tokens);

    internal void Update(int tools, UsageSize usage, int toolCalls)
    {
        if (tools == count && usage == size && toolCalls == calls)
        {
            return;
        }

        count = tools;
        calls = toolCalls;
        size = usage;
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CallsText));
        OnPropertyChanged(nameof(CharsText));
        OnPropertyChanged(nameof(TokensText));
    }
}

/// <summary>One line of the skill index's breakdown: its name, what it costs and the file it was read from.</summary>
internal sealed class ResourcePromptPartViewModel
{
    public ResourcePromptPartViewModel(PromptPartUsage part, Action<string>? open)
    {
        IsFramework = part.Kind == PromptPartKind.Framework;
        Name = part.Name;
        CharsText = TextFormat.Number(part.Size.Chars);
        TokensText = "≈ " + TextFormat.Number(part.Size.Tokens);
        FileText = part.File?.DisplayPath ?? (IsFramework ? ResourceInspectorStrings.ResourcesPromptsGenerated : ResourceInspectorStrings.ResourcesPromptsBuiltin);
        FileTooltip = part.File?.Path ?? (IsFramework ? ResourceInspectorStrings.ResourcesPromptsGeneratedTooltip : ResourceInspectorStrings.ResourcesPromptsSkillBuiltinTooltip);
        IsLink = part.File is not null && open is not null;
        OpenCommand = IsLink ? new RelayCommand(() => open!(part.File!.Path)) : null;
    }

    /// <summary>The fixed text around the index (the builder names it: only a root's part carries a routing rule), shown as a
    /// plain label rather than a skill's mono name.</summary>
    public bool IsFramework { get; }

    public string Name { get; }

    public string CharsText { get; }

    public string TokensText { get; }

    /// <summary>The file, or the muted word that says why there is none.</summary>
    public string FileText { get; }

    public string FileTooltip { get; }

    public bool IsLink { get; }

    public RelayCommand? OpenCommand { get; }
}

/// <summary>
/// One prompt source: its name and what it costs, the file it came from (a click opens it), and — for the skill index —
/// the skills behind the single row.
/// </summary>
internal sealed class ResourcePromptRowViewModel : NotifyingObject
{
    private readonly IReadOnlyList<ResourcePromptPartViewModel> parts;
    private bool isExpanded;

    public ResourcePromptRowViewModel(PromptUsageRow row, bool expanded, Action toggle, Action<string>? open)
    {
        Kind = row.Kind;
        Name = row.Label ?? ResourceInspectorStrings.PromptSource(row.Kind);
        CharsText = TextFormat.Number(row.Size.Chars);
        TokensText = "≈ " + TextFormat.Number(row.Size.Tokens);

        if (row.Parts is { Count: > 0 } breakdown)
        {
            parts = [.. breakdown.Select(part => new ResourcePromptPartViewModel(part, open))];
            HasParts = true;
            isExpanded = expanded;
            ToggleCommand = new RelayCommand(toggle);
            FileText = ResourceInspectorStrings.SkillsCount(Math.Max(0, parts.Count - 1));
            FileTooltip = ResourceInspectorStrings.ResourcesPromptsSkillsCountTooltip;
            return;
        }

        parts = [];
        FilePath = row.File?.Path;
        FileText = row.File?.DisplayPath ?? ResourceInspectorStrings.ResourcesPromptsBuiltin;
        FileTooltip = row.File?.Path
            ?? (row.Kind is PromptUsageKind.System or PromptUsageKind.Role
                ? ResourceInspectorStrings.ResourcesPromptsBuiltinTooltip
                : ResourceInspectorStrings.ResourcesPromptsGeneratedTooltip);
        IsLink = row.File is not null && open is not null;
        OpenCommand = IsLink ? new RelayCommand(() => open!(row.File!.Path)) : null;
    }

    public PromptUsageKind Kind { get; }

    public string Name { get; }

    public string CharsText { get; }

    public string TokensText { get; }

    /// <summary>The absolute path the row's link opens; null for a source without a file.</summary>
    public string? FilePath { get; }

    /// <summary>The file as the row spells it, or the muted word that says why there is none (the skill count for the index).</summary>
    public string FileText { get; }

    public string FileTooltip { get; }

    public bool IsLink { get; }

    public RelayCommand? OpenCommand { get; }

    /// <summary>True for the skill index, whose row expands into the skills it names.</summary>
    public bool HasParts { get; }

    public IReadOnlyList<ResourcePromptPartViewModel> Parts => parts;

    public RelayCommand? ToggleCommand { get; }

    public bool IsExpanded
    {
        get => isExpanded;
        set => Set(ref isExpanded, value);
    }

    /// <summary>Whether another row shows the same thing, so a refresh can keep this one (and its open state) as it is.</summary>
    internal bool Matches(ResourcePromptRowViewModel other)
    {
        if (Kind != other.Kind
            || Name != other.Name
            || FileText != other.FileText
            || FilePath != other.FilePath
            || CharsText != other.CharsText
            || TokensText != other.TokensText
            || IsLink != other.IsLink
            || parts.Count != other.parts.Count)
        {
            return false;
        }

        for (var index = 0; index < parts.Count; index++)
        {
            if (parts[index].Name != other.parts[index].Name
                || parts[index].FileText != other.parts[index].FileText
                || parts[index].CharsText != other.parts[index].CharsText
                || parts[index].TokensText != other.parts[index].TokensText)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>One MCP server in the window's table: its run state, what its tools cost and the buttons that act on it.</summary>
internal sealed class ResourceMcpRowViewModel : NotifyingObject
{
    private readonly McpServices mcp;
    private McpServerState state;
    private int tools;
    private UsageSize size;

    public ResourceMcpRowViewModel(McpServices mcp, McpServerState state, Action<Exception, string> onError)
    {
        this.mcp = mcp;
        this.state = state;
        Name = state.Name;
        RestartCommand = new AsyncRelayCommand(
            ct => mcp.Manager.RestartAsync(Name, ct),
            () => state.Enabled,
            exception => onError(exception, Name));
        StopCommand = new AsyncRelayCommand(
            ct => mcp.Manager.StopAsync(Name, ct),
            () => state.Enabled,
            exception => onError(exception, Name));
        StartCommand = new AsyncRelayCommand(
            async ct => await mcp.Manager.StartAsync(Name, ct).ConfigureAwait(true),
            () => state.Enabled,
            exception => onError(exception, Name));
        SignInCommand = new AsyncRelayCommand(
            ct => mcp.SignInAsync(Name, ct),
            null,
            exception => onError(exception, Name));
    }

    public string Name { get; }

    public AsyncRelayCommand RestartCommand { get; }

    public AsyncRelayCommand StopCommand { get; }

    public AsyncRelayCommand StartCommand { get; }

    public AsyncRelayCommand SignInCommand { get; }

    public McpServerStatus Status => state.Status;

    public bool IsReady => state.Status == McpServerStatus.Ready;

    public bool IsFailed => state.Status == McpServerStatus.Failed;

    public bool IsStarting => state.Status == McpServerStatus.Starting;

    public string StatusText => state.Enabled ? McpSettingsStrings.StatusOf(state) : ResourceInspectorStrings.ResourcesMcpDisabled;

    /// <summary>The failure message as the tooltip of the status; null while the server is not failed.</summary>
    public string? ErrorText => state.Status == McpServerStatus.Failed ? state.LastError : null;

    public string ToolsText => TextFormat.Number(tools);

    public string CharsText => TextFormat.Number(size.Chars);

    public string TokensText => "≈ " + TextFormat.Number(size.Tokens);

    /// <summary>Running or starting: the stop and reconnect buttons apply.</summary>
    public bool CanStopOrRestart => state.Enabled && state.Status is McpServerStatus.Ready or McpServerStatus.Starting or McpServerStatus.Failed;

    /// <summary>Enabled but not running: the start button applies.</summary>
    public bool CanStart => state.Enabled && state.Status == McpServerStatus.Stopped;

    public bool CanSignIn => state.NeedsSignIn && mcp.CanSignIn;

    public bool IsDisabled => !state.Enabled;

    public string RestartText => ResourceInspectorStrings.ResourcesMcpRestart;

    public string StopText => ResourceInspectorStrings.ResourcesMcpStop;

    public string StartText => ResourceInspectorStrings.ResourcesMcpStart;

    public string SignInText => ResourceInspectorStrings.ResourcesMcpSignIn;

    /// <summary>Applies the manager's current state and this server's usage; raises only what moved.</summary>
    internal void Update(McpServerState current, int toolCount, UsageSize usage)
    {
        var stateChanged = !Equals(state, current);
        state = current;
        if (stateChanged)
        {
            OnPropertyChanged(string.Empty);
            RestartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
        }

        if (toolCount != tools || usage != size)
        {
            tools = toolCount;
            size = usage;
            OnPropertyChanged(nameof(ToolsText));
            OnPropertyChanged(nameof(CharsText));
            OnPropertyChanged(nameof(TokensText));
        }
    }

    internal void RefreshText() => OnPropertyChanged(string.Empty);
}

/// <summary>
/// The resource window: for the one session whose composer button opened it, the automation agents that are running, the MCP
/// servers (with their reconnect and stop), what the tool definitions cost — down to each tool — and what the prompt snapshot
/// costs, down to the file each part came from.
/// <para>It is event-driven, not polled: <see cref="Refresh"/> runs when the session says its automation set or prompt
/// snapshot changed, when the MCP manager reports a state or tool change (posted to the UI thread, coalesced into one
/// background-priority pass however many arrive in a burst) and when the language changes. Rows are reconciled in place, so a
/// binding, the scroll position and an expanded category survive every pass. The window holds listeners only while it is open
/// (see <see cref="Dispose"/>).</para>
/// </summary>
internal sealed class ResourceInspectorViewModel : NotifyingObject, IDisposable
{
    private static readonly Action<Action> DefaultPost =
        static action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);

    private readonly IResourceInspectorSource source;
    private readonly McpServices? mcp;
    private readonly Action? close;
    private readonly Action? reloadPrompts;
    private readonly Action<string>? openFile;
    private readonly Action<Action> post;
    private readonly List<SubAgentViewModel> agentBuffer = [];
    private readonly ObservableCollection<SubAgentViewModel> agents = [];
    private readonly ObservableCollection<ResourceMcpRowViewModel> mcpRows = [];
    private readonly ObservableCollection<ResourceToolGroupViewModel> toolRows = [];
    private readonly ObservableCollection<ResourcePromptRowViewModel> promptRows = [];
    private readonly Dictionary<string, ResourceMcpRowViewModel> mcpByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceToolGroupViewModel> toolByGroup = new(StringComparer.Ordinal);
    private readonly HashSet<string> expandedToolGroups = new(StringComparer.Ordinal);
    private readonly EventHandler onSourceChanged;
    private readonly Action<McpServerState> onMcpState;
    private readonly Action onMcpTools;
    private readonly Action runQueuedRefresh;
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    private bool promptsStale;
    private PromptReloadState reloadState;
    private ProviderUsageView? providerUsage;
    private IReadOnlyList<ProviderUsageChip> providerUsageChips = [];
    private AntigravityUsageView? antigravityUsage;
    private bool skillsExpanded;
    private int refreshQueued;

    // The usage snapshot costs a pass over every tool definition; a server flapping between states does not change it, so only
    // the session's own events and a tool-list change mark it dirty.
    private int usageDirty = 1;
    private ResourceUsage usageSnapshot = ResourceUsage.Empty;
    private bool disposed;

    /// <param name="source">The session the window shows.</param>
    /// <param name="mcp">The app-wide MCP services; null when the app runs without any.</param>
    /// <param name="close">Closes the overlay (its close button, Escape or a click on the scrim).</param>
    /// <param name="reloadPrompts">Reloads the session's prompt snapshot (and tells the user how it went).</param>
    /// <param name="openFile">Opens a prompt file in the editor; the window closes after it, so the file is in sight.</param>
    /// <param name="post">How a coalesced refresh is queued; defaults to one background-priority dispatcher post.</param>
    public ResourceInspectorViewModel(
        IResourceInspectorSource source,
        McpServices? mcp,
        Action? close = null,
        Action? reloadPrompts = null,
        Action<string>? openFile = null,
        Action<Action>? post = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        this.mcp = mcp;
        this.close = close;
        this.reloadPrompts = reloadPrompts;
        this.openFile = openFile;
        this.post = post ?? DefaultPost;
        onSourceChanged = (_, _) => RequestRefresh(usageChanged: true);
        onMcpState = _ => RequestRefresh(usageChanged: false);
        onMcpTools = () => RequestRefresh(usageChanged: true);
        runQueuedRefresh = RunQueuedRefresh;

        Agents = new ReadOnlyObservableCollection<SubAgentViewModel>(agents);
        McpServers = new ReadOnlyObservableCollection<ResourceMcpRowViewModel>(mcpRows);
        Tools = new ReadOnlyObservableCollection<ResourceToolGroupViewModel>(toolRows);
        Prompts = new ReadOnlyObservableCollection<ResourcePromptRowViewModel>(promptRows);
        ToolsTotal = new ResourceUsageTotalsViewModel();
        PromptsTotal = new ResourceUsageTotalsViewModel();
        CloseCommand = new RelayCommand(() => this.close?.Invoke(), () => !disposed);
        ReloadCommand = new RelayCommand(Reload, () => !disposed && reloadState == PromptReloadState.Ready);
        ExpandAllCommand = new RelayCommand(ExpandAll, () => !disposed && toolRows.Count > 0);

        source.RunningResourcesChanged += onSourceChanged;
        if (mcp is not null)
        {
            mcp.Manager.StateChanged += onMcpState;
            mcp.Manager.ToolsChanged += onMcpTools;
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public ReadOnlyObservableCollection<SubAgentViewModel> Agents { get; }

    public ReadOnlyObservableCollection<ResourceMcpRowViewModel> McpServers { get; }

    public ReadOnlyObservableCollection<ResourceToolGroupViewModel> Tools { get; }

    public ReadOnlyObservableCollection<ResourcePromptRowViewModel> Prompts { get; }

    public ResourceUsageTotalsViewModel ToolsTotal { get; }

    public ResourceUsageTotalsViewModel PromptsTotal { get; }

    public RelayCommand CloseCommand { get; }

    public RelayCommand ReloadCommand { get; }

    /// <summary>Expands every tool category, or folds them all when at least one is open.</summary>
    public RelayCommand ExpandAllCommand { get; }

    /// <summary>The label of <see cref="ExpandAllCommand"/>: it says what the next click does, not what the state is.</summary>
    public string ExpandAllText => toolRows.Any(static row => row.IsExpanded)
        ? ResourceInspectorStrings.ResourcesToolsCollapseAll
        : ResourceInspectorStrings.ResourcesToolsExpandAll;

    public bool HasAgents => agents.Count > 0;

    public bool HasMcp => mcpRows.Count > 0;

    public bool HasTools => toolRows.Count > 0;

    public bool HasPrompts => promptRows.Count > 0;

    public bool HasUsage => HasTools || HasPrompts;

    public bool PromptsAreStale => promptsStale;

    /// <summary>Why the reload button is disabled; null when it works (or when there is nothing to reload).</summary>
    public string? ReloadBlockedReason => reloadState switch
    {
        PromptReloadState.TurnRunning => ResourceInspectorStrings.ResourcesPromptsTurnRunning,
        PromptReloadState.AutomationRunning => ResourceInspectorStrings.ResourcesPromptsAgentRunning,
        _ => null,
    };

    /// <summary>The reload button's tooltip: the reason it is disabled, otherwise what it does.</summary>
    public string ReloadTooltip => ReloadBlockedReason ?? ResourceInspectorStrings.ResourcesPromptsReloadTooltip;

    public string Title => ResourceInspectorStrings.ResourcesTitle;

    public string AgentsTitle => ResourceInspectorStrings.ResourcesAgentsTitle;

    public string AgentsEmpty => ResourceInspectorStrings.ResourcesAgentsEmpty;

    public static string AgentsOpenTooltip => ResourceInspectorStrings.ResourcesAgentsOpenTooltip;

    public string McpTitle => ResourceInspectorStrings.ResourcesMcpTitle;

    public string McpNote => ResourceInspectorStrings.ResourcesMcpNote;

    public string McpEmpty => ResourceInspectorStrings.ResourcesMcpEmpty;

    public string McpServerHeader => ResourceInspectorStrings.ResourcesMcpServer;

    public string McpStatusHeader => ResourceInspectorStrings.ResourcesMcpStatus;

    public string ToolsTitle => ResourceInspectorStrings.ResourcesToolsTitle;

    public string ToolsNote => ResourceInspectorStrings.ResourcesToolsNote;

    public string ToolsCategoryHeader => ResourceInspectorStrings.ResourcesToolsCategory;

    public string ToolsEmpty => ResourceInspectorStrings.ResourcesToolsEmpty;

    public string PromptsTitle => ResourceInspectorStrings.ResourcesPromptsTitle;

    public string PromptsSourceHeader => ResourceInspectorStrings.ResourcesPromptsSource;

    public string PromptsFileHeader => ResourceInspectorStrings.ResourcesPromptsFile;

    public string PromptsEmpty => ResourceInspectorStrings.ResourcesPromptsEmpty;

    public string PromptsStaleText => ResourceInspectorStrings.ResourcesPromptsStale;

    public string PromptsReloadText => ResourceInspectorStrings.ResourcesPromptsReload;

    public string TotalLabel => ResourceInspectorStrings.ResourcesTotal;

    public string ColumnTools => ResourceInspectorStrings.ResourcesColumnTools;

    public string ColumnCalls => ResourceInspectorStrings.ResourcesColumnCalls;

    /// <summary>What the count column means: it is the session's, and a script's inner calls count as the script.</summary>
    public string ColumnCallsTooltip => ResourceInspectorStrings.ResourcesColumnCallsTooltip;

    public string ColumnChars => ResourceInspectorStrings.ResourcesColumnChars;

    public string ColumnTokens => ResourceInspectorStrings.ResourcesColumnTokens;

    public string EstimateNote => ResourceInspectorStrings.ResourcesEstimateNote;

    // ---------------------------------------------------------------- the account behind this session's provider

    public string ProviderUsageTitle => ResourceInspectorStrings.ResourcesUsageTitle;

    /// <summary>What the numbers are and are not: the account's windows, read from this session's last answer.</summary>
    public string ProviderUsageHint => ResourceInspectorStrings.ResourcesUsageHint;

    /// <summary>True once this session's provider reported its windows in an answer; the block is absent before that.</summary>
    public bool HasProviderUsage => providerUsageChips.Count > 0;

    /// <summary>The provider the session is on, named above the windows.</summary>
    public string ProviderUsageProvider => providerUsage?.ProviderName ?? string.Empty;

    /// <summary>The windows, shorter first — the same two the strip shows, with the bar and the reset countdown.</summary>
    public IReadOnlyList<ProviderUsageChip> ProviderUsageChips => providerUsageChips;

    /// <summary>"读数 12:03": the numbers move only when a request happens, so the window dates them.</summary>
    public string ProviderUsageObservedText => providerUsage is { } reading
        ? ResourceInspectorStrings.ResourcesUsageObserved(TextFormat.ShortStamp(reading.ObservedAt))
        : string.Empty;

    /// <summary>The Antigravity block's title and hint; its groups carry the CLI's own names.</summary>
    public string AntigravityUsageTitle => AntigravityStrings.AntigravityQuotaTitle;

    public string AntigravityUsageHint => AntigravityStrings.AntigravityQuotaHint;

    /// <summary>True once this session delegated a task and its reading landed; the block is absent before that.</summary>
    public bool HasAntigravityUsage => antigravityUsage is not null;

    public IReadOnlyList<AntigravityQuotaGroupView> AntigravityUsageGroups => antigravityUsage?.Groups ?? [];

    public string AntigravityUsageObservedText => antigravityUsage?.ObservedText ?? string.Empty;

    /// <summary>Reads the session and the MCP manager once, so the window is drawn populated on its first frame, and asks for a
    /// fresh Antigravity reading when this session already has one (the CLI takes seconds, so it never blocks the frame).</summary>
    public void Start()
    {
        source.RequestAntigravityQuotaRefresh();
        Refresh();
    }

    /// <summary>
    /// Queues one refresh; further requests before it runs are absorbed. Safe from any thread (the refresh itself runs where
    /// <c>post</c> puts it, the UI thread by default).
    /// </summary>
    internal void RequestRefresh(bool usageChanged = true)
    {
        if (usageChanged)
        {
            Volatile.Write(ref usageDirty, 1);
        }

        if (disposed || Interlocked.Exchange(ref refreshQueued, 1) == 1)
        {
            return;
        }

        post(runQueuedRefresh);
    }

    /// <summary>Re-reads everything and reconciles the rows in place. UI thread only.</summary>
    internal void Refresh()
    {
        if (disposed)
        {
            return;
        }

        RefreshAgents();
        if (Interlocked.Exchange(ref usageDirty, 0) == 1)
        {
            usageSnapshot = source.DescribeUsage();
        }

        // The account's windows come from the session itself (its last answer), not from any cache: before the first answer
        // there is nothing to draw, which is the honest state rather than a zeroed bar.
        var hadProviderUsage = HasProviderUsage;
        providerUsage = source.DescribeProviderUsage();
        providerUsageChips = ProviderUsageChip.For(providerUsage, DateTimeOffset.UtcNow);
        if (hadProviderUsage != HasProviderUsage)
        {
            OnPropertyChanged(nameof(HasProviderUsage));
        }

        OnPropertyChanged(nameof(ProviderUsageProvider));
        OnPropertyChanged(nameof(ProviderUsageChips));
        OnPropertyChanged(nameof(ProviderUsageObservedText));

        var hadAntigravityUsage = HasAntigravityUsage;
        antigravityUsage = source.DescribeAntigravityUsage();
        if (hadAntigravityUsage != HasAntigravityUsage)
        {
            OnPropertyChanged(nameof(HasAntigravityUsage));
        }

        OnPropertyChanged(nameof(AntigravityUsageGroups));
        OnPropertyChanged(nameof(AntigravityUsageObservedText));

        var usage = usageSnapshot;
        var hadTools = HasTools;
        var hadPrompts = HasPrompts;
        var hadUsage = HasUsage;
        RefreshMcp(usage);
        RefreshTools(usage);
        RefreshPrompts(usage);
        if (hadTools != HasTools)
        {
            OnPropertyChanged(nameof(HasTools));
        }

        if (hadPrompts != HasPrompts)
        {
            OnPropertyChanged(nameof(HasPrompts));
        }

        if (hadUsage != HasUsage)
        {
            OnPropertyChanged(nameof(HasUsage));
        }

        var stale = source.PromptsStale;
        var reload = source.PromptReload;
        var staleMoved = stale != promptsStale;
        var reloadMoved = reload != reloadState;
        promptsStale = stale;
        reloadState = reload;
        if (staleMoved)
        {
            OnPropertyChanged(nameof(PromptsAreStale));
        }

        if (reloadMoved)
        {
            OnPropertyChanged(nameof(ReloadBlockedReason));
            OnPropertyChanged(nameof(ReloadTooltip));
            ReloadCommand.NotifyCanExecuteChanged();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        source.RunningResourcesChanged -= onSourceChanged;
        if (mcp is not null)
        {
            mcp.Manager.StateChanged -= onMcpState;
            mcp.Manager.ToolsChanged -= onMcpTools;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        agents.Clear();
        mcpRows.Clear();
        mcpByName.Clear();
        toolRows.Clear();
        toolByGroup.Clear();
        promptRows.Clear();
        CloseCommand.NotifyCanExecuteChanged();
        ReloadCommand.NotifyCanExecuteChanged();
        ExpandAllCommand.NotifyCanExecuteChanged();
    }

    private void RefreshAgents()
    {
        agentBuffer.Clear();
        source.CollectAutomationAgents(agentBuffer);
        var before = agents.Count;
        Reconcile(agents, agentBuffer);
        agentBuffer.Clear();
        if ((before == 0) != (agents.Count == 0))
        {
            OnPropertyChanged(nameof(HasAgents));
        }
    }

    private void RefreshMcp(ResourceUsage usage)
    {
        var before = mcpRows.Count;
        if (mcp is null)
        {
            if (before > 0)
            {
                mcpRows.Clear();
                mcpByName.Clear();
                OnPropertyChanged(nameof(HasMcp));
            }

            return;
        }

        // The rows are the servers whose tools this session's agent actually holds (its own allow-list, depth and the user's
        // switches already applied), in the manager's order, so a connected server it cannot reach takes no room in the table.
        // The one exception is a server that is enabled but not ready: it holds tools for nobody, and this table is where the
        // user reconnects or restarts it. State (and the actions on it) always comes from the manager, which is app-wide:
        // stopping or reconnecting a server affects every session.
        var states = mcp.States;
        var usageByServer = new Dictionary<string, McpUsageRow>(usage.McpServers.Count, StringComparer.Ordinal);
        foreach (var server in usage.McpServers)
        {
            usageByServer[server.Server] = server;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (var state in states)
        {
            var used = usageByServer.TryGetValue(state.Name, out var found) ? found : null;
            if (used is null && (state.Status == McpServerStatus.Ready || !state.Enabled))
            {
                continue;
            }

            seen.Add(state.Name);
            if (!mcpByName.TryGetValue(state.Name, out var row))
            {
                row = new ResourceMcpRowViewModel(mcp, state, OnMcpError);
                mcpByName[state.Name] = row;
                mcpRows.Insert(position, row);
            }
            else if (mcpRows.IndexOf(row) != position)
            {
                // The manager's order is the table's order, also after a server was removed and added again.
                mcpRows.Move(mcpRows.IndexOf(row), position);
            }

            row.Update(state, used?.Tools ?? 0, used?.Size ?? default);
            position++;
        }

        for (var index = mcpRows.Count - 1; index >= 0; index--)
        {
            if (!seen.Contains(mcpRows[index].Name))
            {
                mcpByName.Remove(mcpRows[index].Name);
                mcpRows.RemoveAt(index);
            }
        }

        if ((before == 0) != (mcpRows.Count == 0))
        {
            OnPropertyChanged(nameof(HasMcp));
        }
    }

    private void RefreshTools(ResourceUsage usage)
    {
        var expandAllText = ExpandAllText;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < usage.Tools.Count; index++)
        {
            var group = usage.Tools[index];
            seen.Add(group.Group);
            if (!toolByGroup.TryGetValue(group.Group, out var row))
            {
                var key = group.Group;
                row = new ResourceToolGroupViewModel(key, InstrumentsStrings.ToolsGroup(key), group, expandedToolGroups.Contains(key), () => ToggleToolGroup(key));
                toolByGroup[key] = row;
                toolRows.Insert(Math.Min(index, toolRows.Count), row);
            }
            else
            {
                row.Update(group, InstrumentsStrings.ToolsGroup(group.Group));
                if (index < toolRows.Count && !ReferenceEquals(toolRows[index], row))
                {
                    toolRows.Move(toolRows.IndexOf(row), index);
                }
            }
        }

        for (var index = toolRows.Count - 1; index >= 0; index--)
        {
            if (!seen.Contains(toolRows[index].Key))
            {
                toolByGroup.Remove(toolRows[index].Key);
                toolRows.RemoveAt(index);
            }
        }

        var count = 0;
        var calls = 0;
        var size = default(UsageSize);
        foreach (var group in usage.Tools)
        {
            count += group.Count;
            calls += group.Calls;
            size += group.Size;
        }

        ToolsTotal.Update(count, size, calls);
        ExpandAllCommand.NotifyCanExecuteChanged();
        if (ExpandAllText != expandAllText)
        {
            OnPropertyChanged(nameof(ExpandAllText));
        }
    }

    private void RefreshPrompts(ResourceUsage usage)
    {
        var lines = new List<ResourcePromptRowViewModel>(usage.Prompts.Count);
        var total = default(UsageSize);
        foreach (var row in usage.Prompts)
        {
            lines.Add(new ResourcePromptRowViewModel(row, skillsExpanded, ToggleSkills, OpenPromptFile));
            total += row.Size;
        }

        var same = promptRows.Count == lines.Count;
        for (var index = 0; same && index < lines.Count; index++)
        {
            same = promptRows[index].Matches(lines[index]);
        }

        if (!same)
        {
            promptRows.Clear();
            foreach (var line in lines)
            {
                promptRows.Add(line);
            }
        }

        PromptsTotal.Update(0, total, 0);
    }

    /// <summary>Expands every category, or folds them all when one is open; the rows keep their state in the window's set.</summary>
    private void ExpandAll()
    {
        if (disposed)
        {
            return;
        }

        var collapse = toolRows.Any(static row => row.IsExpanded);
        if (collapse)
        {
            expandedToolGroups.Clear();
        }
        else
        {
            foreach (var row in toolRows)
            {
                expandedToolGroups.Add(row.Key);
            }
        }

        foreach (var row in toolRows)
        {
            row.IsExpanded = !collapse;
        }

        OnPropertyChanged(nameof(ExpandAllText));
    }

    private void ToggleToolGroup(string key)
    {
        if (disposed)
        {
            return;
        }

        if (!expandedToolGroups.Add(key))
        {
            expandedToolGroups.Remove(key);
        }

        if (toolByGroup.TryGetValue(key, out var row))
        {
            row.IsExpanded = expandedToolGroups.Contains(key);
        }

        OnPropertyChanged(nameof(ExpandAllText));
    }

    private void ToggleSkills()
    {
        if (disposed)
        {
            return;
        }

        skillsExpanded = !skillsExpanded;
        foreach (var row in promptRows)
        {
            if (row.HasParts)
            {
                row.IsExpanded = skillsExpanded;
            }
        }
    }

    /// <summary>Opens a prompt file in the editor and closes the window, so the file it opened is in sight.</summary>
    private void OpenPromptFile(string path)
    {
        if (disposed || openFile is null)
        {
            return;
        }

        openFile(path);
        close?.Invoke();
    }

    /// <summary>Brings <paramref name="target"/> to <paramref name="desired"/> keeping instances that stayed.</summary>
    private static void Reconcile<T>(ObservableCollection<T> target, List<T> desired)
        where T : class
    {
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!desired.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < desired.Count; index++)
        {
            if (index < target.Count && ReferenceEquals(target[index], desired[index]))
            {
                continue;
            }

            var at = -1;
            for (var scan = index + 1; scan < target.Count; scan++)
            {
                if (ReferenceEquals(target[scan], desired[index]))
                {
                    at = scan;
                    break;
                }
            }

            if (at >= 0)
            {
                target.Move(at, index);
            }
            else
            {
                target.Insert(index, desired[index]);
            }
        }
    }

    private void Reload()
    {
        if (disposed || reloadState != PromptReloadState.Ready)
        {
            return;
        }

        reloadPrompts?.Invoke();
        Volatile.Write(ref usageDirty, 1);
        Refresh();
    }

    /// <summary>Opens the automation agent a row names in its own tab and closes the window (called by the row's name button).</summary>
    public void OpenAgent(SubAgentViewModel? agent)
    {
        if (agent is null || disposed)
        {
            return;
        }

        source.OpenAgent(agent);
        close?.Invoke();
    }

    private static void OnMcpError(Exception exception, string name) =>
        AppLogs.Instruments.ZLogWarning($"resource window: MCP server '{name}' action failed: {exception.Message}");

    private void RunQueuedRefresh()
    {
        Volatile.Write(ref refreshQueued, 0);
        if (disposed)
        {
            return;
        }

        try
        {
            Refresh();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A posted callback that throws takes the dispatcher's loop with it; a bad row is not worth the window.
            AppLogs.Instruments.ZLogWarning($"resource window refresh failed: {exception.Message}");
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A notification from another thread belongs to a window that is gone; re-reading off this one would
        // touch bound controls from the wrong thread.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(string.Empty);
        foreach (var row in mcpRows)
        {
            row.RefreshText();
        }

        foreach (var agent in agents)
        {
            agent.RefreshText();
        }

        // Role names and the total label are localized text: the group names are re-applied in place, the prompt rows
        // are rebuilt because their names are baked in (their expanded state comes from the window's own flags).
        Refresh();
    }
}
