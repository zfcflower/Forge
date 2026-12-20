using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Tools;
using Forge.IO.Tools;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>Everything a tool call card shows; captured from the agent loop's <see cref="ApprovalRequest"/> plus the session.</summary>
internal sealed record ToolApprovalCardRequest(
    string SessionId,
    string SessionTitle,
    string ToolName,
    ToolSideEffect SideEffect,
    string WorkingDirectory,
    string ArgumentsJson,
    McpApprovalServer? McpServer = null,
    bool OutsideWorkspace = false,
    IReadOnlyList<string>? OutsideDirectories = null);

/// <summary>
/// One tool call waiting for the user: session, tool name, side effect, working directory and the arguments as indented
/// JSON (formatted on a pool thread, collapsed when long), plus - when the tool belongs to an MCP server - the server's
/// name, transport, command line, working directory, URL and env/header key names. The buttons allow once or deny; an
/// outside card that can name the places it touches also offers to allow those directories for the rest of the session
/// (a rule that named only the tool would hand it out everywhere, so there is no "remember" button).
/// </summary>
internal sealed class ToolApprovalCardViewModel : ApprovalCardViewModel
{
    private const string PluginCommandApprovalPrefix = "plugin-command:";

    /// <summary>Arguments longer than this (or taller than <see cref="LongArgumentsLines"/>) start collapsed.</summary>
    private const int LongArgumentsChars = 1_500;

    private const int LongArgumentsLines = 24;

    /// <summary>How much of a file app the card shows: enough to see what it does, bounded so a huge file cannot build an unbounded text block.</summary>
    private const int ScriptPreviewLines = 60;

    private const int ScriptPreviewChars = 6_000;

    /// <summary>Hard cap so a pathological argument cannot build an unbounded text block.</summary>
    private const int MaxArgumentsChars = 200_000;

    /// <summary>Hard cap so a pathological MCP command line cannot build an unbounded text block.</summary>
    private const int MaxMcpCommandLineChars = 4_000;

    private readonly ToolApprovalCardRequest request;
    private readonly IApprovalDispatcher dispatcher;
    private readonly McpApprovalServer? mcpServer;
    private readonly string? fileAppPath;
    private string argumentsText = string.Empty;
    private string scriptText = string.Empty;
    private string mcpCommandLine = string.Empty;
    private bool isArgumentsLong;
    private bool isArgumentsExpanded;

    public ToolApprovalCardViewModel(ToolApprovalCardRequest request, IApprovalDispatcher dispatcher)
        : base("tool:" + Guid.NewGuid().ToString("N"), request.SessionId, request.SessionTitle, DateTimeOffset.UtcNow)
    {
        ArgumentNullException.ThrowIfNull(request);
        this.request = request;
        this.dispatcher = dispatcher ?? UiThreadDispatcher.Instance;
        mcpServer = request.McpServer;
        fileAppPath = request.ToolName == "shell" ? FileApps.PathOf(ShellReach.CommandOf(request.ArgumentsJson)) : null;

        AllowCommand = new RelayCommand(() => Decide(ApprovalCardDecision.Allow), () => !IsDecided);
        DenyCommand = new RelayCommand(() => Decide(ApprovalCardDecision.Deny), () => !IsDecided);
        AllowDirectoriesCommand = new RelayCommand(
            () => TryComplete(new ApprovalCardOutcome(ApprovalCardDecision.Allow, AllowDirectories: true)),
            () => CanAllowDirectories && !IsDecided);
        ToggleArgumentsCommand = new RelayCommand(ToggleArguments);
        AttachLanguageChanged(OnLanguageChanged);
        _ = FormatArgumentsAsync();
        if (mcpServer is not null)
        {
            _ = FormatMcpCommandLineAsync();
        }
    }

    public string ToolName => request.ToolName;

    public string WorkingDirectory => request.WorkingDirectory;

    internal string ArgumentsJson => request.ArgumentsJson;

    internal bool OutsideWorkspace => request.OutsideWorkspace;

    internal IReadOnlyList<string> OutsideDirectories => request.OutsideDirectories ?? [];

    /// <summary>True when the card carries what the tool's MCP server is; the whole server block binds to this.</summary>
    public bool HasMcpServer => mcpServer is not null;

    public string McpServerName => mcpServer?.ServerName ?? string.Empty;

    /// <summary>The transport in the current language; a token that is neither <c>stdio</c> nor <c>http</c> shows as it arrived.</summary>
    public string McpTransportText => mcpServer is null ? string.Empty : ExtensionsStrings.ToolMcpTransportText(mcpServer.Transport);

    public bool HasMcpCommand => mcpServer is { } server && (!string.IsNullOrEmpty(server.Command) || server.Args.Count > 0);

    /// <summary>The <c>command + args</c> line, empty until the background formatting finished.</summary>
    public string McpCommandLine => mcpCommandLine;

    public bool HasMcpWorkingDirectory => mcpServer is { WorkingDirectory.Length: > 0 };

    public string McpWorkingDirectory => mcpServer?.WorkingDirectory ?? string.Empty;

    public bool HasMcpUrl => mcpServer is { Url.Length: > 0 };

    public string McpUrl => mcpServer?.Url ?? string.Empty;

    public bool HasMcpEnvKeys => mcpServer is { EnvKeys.Count: > 0 };

    public string McpEnvKeysText => mcpServer is null ? string.Empty : string.Join(", ", mcpServer.EnvKeys);

    public bool HasMcpHeaderKeys => mcpServer is { HeaderKeys.Count: > 0 };

    public string McpHeaderKeysText => mcpServer is null ? string.Empty : string.Join(", ", mcpServer.HeaderKeys);

    /// <summary>Always true: the card shows only key names, so the hint row under them is always there.</summary>
    public bool McpHidesValues => true;

    /// <summary>Side effect of the call in the current language.</summary>
    public string SideEffectText => ApprovalText.SideEffect(request.SideEffect);

    /// <summary>How many whole minutes this card has been waiting; kept current by the queue's ticker.</summary>
    public int WaitingMinutes
    {
        get => waitingMinutes;
        private set
        {
            if (!SetAndNotify(ref waitingMinutes, value, nameof(WaitingText)))
            {
                return;
            }

            OnPropertyChanged(nameof(HasWaiting));
        }
    }

    private int waitingMinutes;

    /// <summary>Whether the waiting line has anything to show: under a minute there is nothing to say.</summary>
    public bool HasWaiting => waitingMinutes > 0;

    /// <summary>The waiting line in the current language; a forgotten card is the one thing this is for.</summary>
    public string WaitingText => ExtensionsStrings.ExtensionsToolWaiting(waitingMinutes);

    /// <summary>Recomputes the waiting line against <paramref name="now"/>; the queue calls this on a ticker, not per paint.</summary>
    internal void RefreshWait(DateTimeOffset now)
    {
        var elapsed = now - CreatedAt;
        WaitingMinutes = elapsed > TimeSpan.Zero ? (int)elapsed.TotalMinutes : 0;
    }

    /// <summary>
    /// True for the extension deletion confirmation, which replaces the generic tool-call heading. The tool also disables, and
    /// that is undoable, so the heading follows the call's <c>action</c> rather than the tool's name.
    /// </summary>
    public bool IsDelete => string.Equals(request.ToolName, ExtensionToolNames.Extension, StringComparison.Ordinal)
        && ActionIs(ExtensionTool.DeleteAction);

    /// <summary>Whether this call's <c>action</c> is the named one; a call that does not parse is not it.</summary>
    private bool ActionIs(string action)
    {
        try
        {
            using var document = JsonDocument.Parse(request.ArgumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("action", out var value)
                && value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString()?.Trim(), action, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>True for a plugin command approval (<c>plugin-command:&lt;plugin&gt;:&lt;command&gt;</c>), a bare command confirmation.</summary>
    public bool IsPluginCommand => request.ToolName.StartsWith(PluginCommandApprovalPrefix, StringComparison.Ordinal);

    public string Title => Loc.Instance[
        IsDelete ? ExtensionsStrings.Keys.ExtensionsToolDeleteTitle : IsPluginCommand ? ExtensionsStrings.Keys.ExtensionsToolCommandTitle : ExtensionsStrings.Keys.ExtensionsToolTitle];

    public string Note => IsDelete
        ? ExtensionsStrings.ExtensionsToolDeleteNote
        : IsPluginCommand
            ? ExtensionsStrings.ExtensionsToolCommandNote
            : IsFileApp ? ExtensionsStrings.ExtensionsToolFileAppNote : string.Empty;

    public bool HasNote => IsDelete || IsPluginCommand || IsFileApp;

    /// <summary>True when the command runs a one-file C# app: allowing it allows everything the program does, and every run asks.</summary>
    public bool IsFileApp => fileAppPath is not null;

    /// <summary>The first lines of the program about to run, empty until read or when its file cannot be found.</summary>
    public string ScriptText => scriptText;

    public bool HasScript => scriptText.Length > 0;

    /// <summary>The indented JSON, empty until the background formatting finished.</summary>
    public string ArgumentsText => argumentsText;

    public bool HasArguments => argumentsText.Length > 0;

    /// <summary>The arguments pane is hidden while a long argument is folded.</summary>
    public bool IsArgumentsVisible => HasArguments && (!isArgumentsLong || isArgumentsExpanded);

    public bool IsArgumentsLong => isArgumentsLong;

    public bool IsArgumentsExpanded
    {
        get => isArgumentsExpanded;
        private set
        {
            if (SetAndNotify(ref isArgumentsExpanded, value, nameof(ArgumentsToggleText)))
            {
                OnPropertyChanged(nameof(IsArgumentsVisible));
            }
        }
    }

    public string ArgumentsToggleText =>
IsArgumentsExpanded ? ExtensionsStrings.ExtensionsToolArgumentsCollapse : ExtensionsStrings.ExtensionsToolArgumentsExpand;

    /// <summary>
    /// An outside call whose places could all be named offers "allow these directories for this session": a grant of the
    /// directories themselves, not of the tool, so it cannot widen into writing anywhere.
    /// </summary>
    public bool CanAllowDirectories => request.OutsideDirectories is { Count: > 0 };

    /// <summary>The directories the button would allow, one per line.</summary>
    public string DirectoriesText => string.Join('\n', request.OutsideDirectories ?? []);

    public RelayCommand AllowDirectoriesCommand { get; }

    public RelayCommand AllowCommand { get; }

    public RelayCommand DenyCommand { get; }

    public RelayCommand ToggleArgumentsCommand { get; }

    /// <summary>
    /// Indents a JSON argument so a tool call is readable on the card. A value that is not JSON is shown as it arrived;
    /// the only other transformation is the hard length cap.
    /// </summary>
    public static string FormatArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        string text;
        try
        {
            using var document = JsonDocument.Parse(json);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                document.WriteTo(writer);
            }

            text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            text = json;
        }

        return text.Length <= MaxArgumentsChars ? text : text[..MaxArgumentsChars] + "…";
    }

    /// <summary>
    /// Renders the server's command line for the card: the command and its arguments joined by spaces; an argument that
    /// contains whitespace or is empty is wrapped in double quotes. The only other transformation is the hard length cap.
    /// </summary>
    public static string FormatMcpCommandLine(McpApprovalServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var builder = new StringBuilder();
        if (!string.IsNullOrEmpty(server.Command))
        {
            builder.Append(server.Command);
        }

        foreach (var arg in server.Args)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            if (arg.Length == 0 || arg.Any(static character => char.IsWhiteSpace(character)))
            {
                builder.Append('"').Append(arg).Append('"');
            }
            else
            {
                builder.Append(arg);
            }
        }

        var text = builder.ToString();
        return text.Length <= MaxMcpCommandLineChars ? text : text[..MaxMcpCommandLineChars] + "…";
    }

    private async Task FormatMcpCommandLineAsync()
    {
        var server = mcpServer;
        if (server is null)
        {
            return;
        }

        var formatted = await Task.Run(() => FormatMcpCommandLine(server)).ConfigureAwait(false);
        try
        {
            await dispatcher
                .InvokeAsync(
                    () =>
                    {
                        mcpCommandLine = formatted;
                        OnPropertyChanged(nameof(McpCommandLine));
                    })
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The dispatcher went away while the card was being formatted (application shutdown): nothing to show.
            AppLogs.Approval.ZLogWarning($"the MCP command line could not be shown: {exception.Message}");
        }
    }

    private async Task FormatArgumentsAsync()
    {
        var (formatted, script) = await Task.Run(() => (FormatArguments(request.ArgumentsJson), ReadScriptHead(fileAppPath, request.WorkingDirectory)))
            .ConfigureAwait(false);
        try
        {
            await dispatcher
                .InvokeAsync(
                    () =>
                    {
                        scriptText = script;
                        OnPropertyChanged(nameof(ScriptText));
                        OnPropertyChanged(nameof(HasScript));
                        argumentsText = formatted;
                        isArgumentsLong = formatted.Length > LongArgumentsChars ||
                                          CountLines(formatted) > LongArgumentsLines;
                        OnPropertyChanged(nameof(ArgumentsText));
                        OnPropertyChanged(nameof(HasArguments));
                        OnPropertyChanged(nameof(IsArgumentsLong));
                        IsArgumentsExpanded = !isArgumentsLong;
                        OnPropertyChanged(nameof(IsArgumentsVisible));
                    })
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The dispatcher went away while the card was being formatted (application shutdown): nothing to show.
            AppLogs.Approval.ZLogWarning($"the arguments could not be shown: {exception.Message}");
        }
    }

    /// <summary>
    /// The first <see cref="ScriptPreviewLines"/> lines of the program a file-app run names, with a marker when more follow. The
    /// card is the only place the user can see what they are about to allow without limit; a file that cannot be read shows nothing.
    /// </summary>
    private static string ReadScriptHead(string? path, string workingDirectory)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        try
        {
            var lines = File.ReadLines(Path.GetFullPath(path, workingDirectory)).Take(ScriptPreviewLines + 1).ToList();
            var text = string.Join('\n', lines.Take(ScriptPreviewLines));
            if (text.Length > ScriptPreviewChars)
            {
                text = text[..ScriptPreviewChars];
                return text + "\n…";
            }

            return lines.Count > ScriptPreviewLines ? text + "\n…" : text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    private static int CountLines(string text)
    {
        var lines = 1;
        foreach (var character in text)
        {
            if (character == '\n')
            {
                lines++;
            }
        }

        return lines;
    }

    private void ToggleArguments() => IsArgumentsExpanded = !IsArgumentsExpanded;

    private void Decide(ApprovalCardDecision decision)
    {
        if (IsDecided)
        {
            return;
        }

        TryComplete(new ApprovalCardOutcome(decision));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SideEffectText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(ArgumentsToggleText));
        OnPropertyChanged(nameof(McpTransportText));
    }
}
