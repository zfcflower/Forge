using System.Globalization;
using System.Text.Json.Nodes;
using Forge.Plugin.Sdk;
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
    private string Label(object? value, string? expression) =>
        Tools.CallLabel(value) ?? "expression: " + Expression(expression);

    private static string Expression(string? expression) => string.IsNullOrWhiteSpace(expression)
        ? "(no expression)"
        : ToolCallSubject.OneLine(expression);

    // The built-in tools as one-line calls, so a single edit in a script is no longer than the direct call it replaces:
    // `await Edit("a.cs", "3", "5")`. Fixed text (no per-run generation), so the run_code description and the compile cache
    // never vary with them; every parameter is the tool's schema argument name verbatim (forge-script-runtime R6). Every
    // call takes every scalar argument of its tool's schema, in the schema's order; the array arguments (read's paths, the
    // several sources of copy/move/delete) stay on Tools.Call. A subset or a reordering was a compile error per turn.

    public Task<string> Read(string path, int? offset = null, int? limit = null, int? column = null) =>
        Call("read", ("path", path), ("offset", offset), ("limit", limit), ("column", column));

    public Task<string> Edit(string path, string oldString, string newString, bool replaceAll = false) =>
        Call("edit", ("path", path), ("oldString", oldString), ("newString", newString), ("replaceAll", replaceAll ? true : null));

    public Task<string> Write(string path, string content, bool append = false) =>
        Call("write", ("path", path), ("content", content), ("append", append ? true : null));

    public Task<string> Copy(string from, string to, bool overwrite = false) =>
        Call("copy", ("from", from), ("to", to), ("overwrite", overwrite ? true : null));

    public Task<string> Move(string from, string to, bool overwrite = false) =>
        Call("move", ("from", from), ("to", to), ("overwrite", overwrite ? true : null));

    public Task<string> Delete(string path, bool recursive = false, bool includeIgnored = false) =>
        Call("delete", ("path", path), ("recursive", recursive ? true : null), ("includeIgnored", includeIgnored ? true : null));

    public Task<string> Ls(string? path = null, int? totalChars = null, bool includeIgnored = false) =>
        Call(
            "ls",
            ("path", path),
            ("totalChars", totalChars),
            ("includeIgnored", includeIgnored ? true : null));

    public Task<string> Find(
        string glob,
        string? path = null,
        int? depth = null,
        int? totalChars = null,
        bool includeIgnored = false) =>
        Call(
            "find",
            ("glob", glob),
            ("path", path),
            ("depth", depth),
            ("totalChars", totalChars),
            ("includeIgnored", includeIgnored ? true : null));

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
        Call(
            "grep",
            ("pattern", pattern),
            ("path", path),
            ("glob", glob),
            ("regex", regex ? true : null),
            ("caseSensitive", caseSensitive),
            ("context", context),
            ("limit", limit),
            ("filesOnly", filesOnly ? true : null),
            ("totalChars", totalChars),
            ("includeIgnored", includeIgnored ? true : null));

    public Task<string> Shell(string command, int? timeoutSeconds = null, string? workdir = null) =>
        Call("shell", ("command", command), ("timeoutSeconds", timeoutSeconds), ("workdir", workdir));

    public Task<string> WebFetch(string url, int? maxChars = null) => Call("web_fetch", ("url", url), ("maxChars", maxChars));

    public Task<string> WebSearch(string query, int? limit = null) => Call("web_search", ("query", query), ("limit", limit));

    private Task<string> Call(string toolName, params (string Name, object? Value)[] arguments)
    {
        var json = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            switch (value)
            {
                case null:
                    break;
                case string text:
                    json[name] = text;
                    break;
                case int number:
                    json[name] = number;
                    break;
                case bool flag:
                    json[name] = flag;
                    break;
                default:
                    throw new ArgumentException($"'{name}' has an unsupported type {value.GetType().Name}.", nameof(arguments));
            }
        }

        return Tools.Call(toolName, json);
    }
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
