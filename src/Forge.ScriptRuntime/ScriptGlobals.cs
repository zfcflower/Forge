using System.Globalization;
using System.Text.Json;
using Forge.Plugin.Sdk;
using Forge.Scripting.Tools;
using HarnessMarkers = Forge.Abstractions.HarnessMarkers;

namespace Forge.Scripting;

/// <summary>
/// The globals one script run sees: <c>Tools</c> for inner calls (the only way out of the process), <c>Log</c> for
/// captured output and <c>Cancellation</c> for long loops. The entry point creates exactly one instance per invocation,
/// so a run never reuses another run's facade, log or token.
/// </summary>
public class ScriptGlobals
{
    private readonly Action<object?> log;
    private int blocks;

    /// <summary>Public, and not sealed, so the compiled script type (a separate assembly) can derive from it and see
    /// <c>Tools</c>, <c>Log</c> and <c>Cancellation</c> as its own members, exactly as the old script engine exposed them.</summary>
    public ScriptGlobals(ToolsFacade tools, Action<object?> log, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(log);
        Tools = tools;
        this.log = log;
        Cancellation = cancellation;
    }

    /// <summary>Carries one run's members into the compiled script type. The block counter starts at zero for that
    /// instance, which is why the copy is made once per run.</summary>
    protected ScriptGlobals(ScriptGlobals source)
        : this(source.Tools, source.log, source.Cancellation)
    {
    }

    public ToolsFacade Tools { get; }

    public CancellationToken Cancellation { get; }

    /// <summary>
    /// Appends one output block to the result: a fact line naming the block (<c>[--- log N · call #M: grep src ---]</c> or
    /// <c>[--- log N · expression: hits.Count ---]</c>, its number in print order, and the call it holds when the value is one a
    /// tool call returned) followed by the value formatted by <see cref="ScriptOutput.FormatLog"/>: the same text the answer
    /// would carry, except that a sequence is read only up to <see cref="ScriptOutput.LogItemCap"/> items and says so - a log is
    /// evidence, and evidence that has to enumerate an unbounded iterator to exist is not evidence the run can afford. The header
    /// is what lets a reader tell two similar results apart, so it names the call rather than the expression when both are known;
    /// the two numbers are labelled differently because one line cannot carry two bare numerals.
    /// </summary>
    /// <param name="value">The value to print.</param>
    /// <param name="expression">The argument as the script wrote it, filled in by the compiler.</param>
    public void Log(object? value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
    {
        var number = Interlocked.Increment(ref blocks);
        log(HarnessMarkers.FactJoin(
                "log " + number.ToString(CultureInfo.InvariantCulture),
                Label(value, expression)) +
            "\n" +
            ScriptOutput.FormatLog(value));
    }

    /// <summary>The call a value came from (<c>call #4: read src/a.cs</c>), else the argument's own source text
    /// (<c>expression: hits.Count</c>); see <see cref="ToolsFacade.CallLabel"/>. The two are labelled differently on purpose:
    /// the header carries a log number and a call number, and two bare numbers side by side read as one. Both are written as
    /// one bounded line, the same rule the call ledger follows.</summary>
    private string Label(object? value, string? expression)
    {
        if (Tools.CallLabel(value) is { } direct)
        {
            return direct;
        }

        if (value is ToolResult<string> { IsSuccess: true, Value: { } inner } && Tools.CallLabel(inner) is { } typed)
        {
            return typed;
        }

        return "expression: " + Expression(expression);
    }

    private static string Expression(string? expression) => string.IsNullOrWhiteSpace(expression)
        ? "(no expression)"
        : ToolCallSubject.OneLine(expression);

    /// <summary>Synchronously parses JSON text into a <see cref="JsonElement"/>.</summary>
    public static JsonElement ParseJson(string json) => ParseJson<JsonElement>(json);

    /// <summary>Synchronously parses JSON text into <typeparamref name="T"/>.</summary>
    public static T ParseJson<T>(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            if (typeof(T) == typeof(JsonElement))
            {
                using var document = JsonDocument.Parse(json);
                return (T)(object)document.RootElement.Clone();
            }

            return JsonSerializer.Deserialize<T>(json, ToolsFacade.JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException("json", $"Text is not JSON that fits {typeof(T).Name}: {ex.Message}");
        }
    }

    // Strongly-typed one-line helpers for every built-in script-callable tool (forge-script-runtime R6).
    // Parameters match each tool's schema argument names and order verbatim, and route through Tools.InvokeBuiltInAsync
    // so they share zero-DOM UTF-8 serialization and local validation with Tools.Call(in request).

    public Task<string> Read(string path, int? offset = null, int? limit = null, int? column = null) =>
        Tools.InvokeBuiltInAsync(new ReadRequest(path, offset, limit, column));

    public Task<string> Edit(string path, string oldString, string newString, bool replaceAll = false) =>
        Tools.InvokeBuiltInAsync(new EditRequest(path, oldString, newString, replaceAll));

    public Task<string> Write(string path, string content, bool append = false) =>
        Tools.InvokeBuiltInAsync(new WriteRequest(path, content, append));

    public Task<string> Copy(StringOrArray from, string to, bool overwrite = false) =>
        Tools.InvokeBuiltInAsync(new CopyRequest(from, to, overwrite));

    public Task<string> Move(StringOrArray from, string to, bool overwrite = false) =>
        Tools.InvokeBuiltInAsync(new MoveRequest(from, to, overwrite));

    public Task<string> Delete(StringOrArray path, bool recursive = false, bool includeIgnored = false) =>
        Tools.InvokeBuiltInAsync(new DeleteRequest(path, recursive, includeIgnored));

    public Task<string> Ls(string? path = null, int? totalChars = null, bool includeIgnored = false) =>
        Tools.InvokeBuiltInAsync(new LsRequest(path, totalChars, includeIgnored));

    public Task<string> Find(
        string? glob = null,
        string? path = null,
        int? depth = null,
        int? totalChars = null,
        bool includeIgnored = false) =>
        Tools.InvokeBuiltInAsync(new FindRequest(glob, path, depth, totalChars, includeIgnored));

    public Task<string> Grep(
        string pattern,
        string? path = null,
        string? glob = null,
        bool regex = false,
        bool? caseSensitive = null,
        int? context = null,
        int? limit = null,
        bool filesOnly = false,
        int? totalChars = null,
        bool includeIgnored = false) =>
        Tools.InvokeBuiltInAsync(
            new GrepRequest(pattern, path, glob, regex, caseSensitive, context, limit, filesOnly, totalChars, includeIgnored));

    public Task<string> Shell(string command, int? timeoutSeconds = null, string? workdir = null) =>
        Tools.InvokeBuiltInAsync(new ShellRequest(command, timeoutSeconds, workdir));

    public Task<string> RepoMap(string? path = null, int? depth = null) =>
        Tools.InvokeBuiltInAsync(new RepoMapRequest(path, depth));

    public Task<string> WebFetch(string url, int? maxChars = null) =>
        Tools.InvokeBuiltInAsync(new WebFetchRequest(url, maxChars));

    public Task<string> WebSearch(string query, int? limit = null) =>
        Tools.InvokeBuiltInAsync(new WebSearchRequest(query, limit));

    public Task<string> GitStatus() =>
        Tools.InvokeBuiltInAsync(new GitStatusRequest());

    public Task<string> GitLog(string? revision = null, IReadOnlyList<string>? paths = null, bool patch = false, int? limit = null) =>
        Tools.InvokeBuiltInAsync(new GitLogRequest(revision, paths, patch, limit));

    public Task<string> GitFetch(string? remote = null) =>
        Tools.InvokeBuiltInAsync(new GitFetchRequest(remote));

    public Task<string> FileOutline(string path) =>
        Tools.InvokeBuiltInAsync(new FileOutlineRequest(path));

    public Task<string> FindSymbol(string query, string? language = null) =>
        Tools.InvokeBuiltInAsync(new FindSymbolRequest(query, language));

    public Task<string> Hover(string path, int line, string symbol, int? column = null) =>
        Tools.InvokeBuiltInAsync(new HoverRequest(path, line, symbol, column));

    public Task<string> GotoDefinition(string path, int line, string symbol, int? column = null) =>
        Tools.InvokeBuiltInAsync(new GotoDefinitionRequest(path, line, symbol, column));

    public Task<string> FindReferences(string path, int line, string symbol, int? column = null) =>
        Tools.InvokeBuiltInAsync(new FindReferencesRequest(path, line, symbol, column));

    public Task<string> SpecGet(string? id = null, string? path = null, string? section = null) =>
        Tools.InvokeBuiltInAsync(new SpecGetRequest(id, path, section));

    public Task<string> SpecGraph(string id, string? direction = null, string? edge = null, int? depth = null) =>
        Tools.InvokeBuiltInAsync(new SpecGraphRequest(id, direction, edge, depth));

    public Task<string> SpecValidate() =>
        Tools.InvokeBuiltInAsync(new SpecValidateRequest());
}

/// <summary>
/// Raised for a failed, refused or rejected inner tool call; scripts may catch it. The main program owns approval and
/// result truncation, so a refusal arrives as the tool result text with <c>IsError</c> set: this module never re-derives
/// an approval decision and <see cref="Denied"/> is only set for calls the script surface refuses outright (calling
/// <c>run_code</c> from inside a script).
/// </summary>
public sealed class ToolCallException(string toolName, string message, bool denied = false) : Exception(message)
{
    public string ToolName { get; } = toolName;

    public bool Denied { get; } = denied;
}
