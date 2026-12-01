using System.Text.Json.Nodes;

namespace Forge.Scripting;

/// <summary>
/// The globals one script run sees: <c>Tools</c> for inner calls (the only way out of the process), <c>Log</c> for
/// captured output and <c>Cancellation</c> for long loops. The entry point creates exactly one instance per invocation,
/// so a run never reuses another run's facade, log or token.
/// </summary>
public class ScriptGlobals
{
    private readonly Action<object?> log;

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

    public ToolsFacade Tools { get; }

    public CancellationToken Cancellation { get; }

    public void Log(object? value) => log(value);

    // The built-in tools as one-line calls, so a single edit in a script is no longer than the direct call it replaces:
    // `await Edit("a.cs", "3", "5")`. Fixed text (no per-run generation), so the run_code description and the compile cache
    // never vary with them; each is exactly Tools.CallJson with the tool's own argument names, omitting what was not given.

    public Task<string> Read(string path, int? offset = null, int? limit = null, string? pattern = null) =>
        Call("read", ("path", path), ("offset", offset), ("limit", limit), ("pattern", pattern));

    public Task<string> Edit(string path, string oldText, string newText, bool replaceAll = false) =>
        Call("edit", ("path", path), ("old_string", oldText), ("new_string", newText), ("replace_all", replaceAll ? true : null));

    public Task<string> Write(string path, string content, bool append = false) =>
        Call("write", ("path", path), ("content", content), ("append", append ? true : null));

    public Task<string> Copy(string from, string to, bool overwrite = false) =>
        Call("copy", ("from", from), ("to", to), ("overwrite", overwrite ? true : null));

    public Task<string> Move(string from, string to, bool overwrite = false) =>
        Call("move", ("from", from), ("to", to), ("overwrite", overwrite ? true : null));

    public Task<string> Delete(string path, bool recursive = false) =>
        Call("delete", ("path", path), ("recursive", recursive ? true : null));

    public Task<string> Ls(string? path = null, int? depth = null) =>
        Call("ls", ("path", path), ("depth", depth));

    public Task<string> Find(string pattern, string? path = null) =>
        Call("find", ("pattern", pattern), ("path", path));

    public Task<string> Grep(
        string pattern,
        string? path = null,
        string? glob = null,
        bool filesOnly = false,
        bool regex = false,
        int? limit = null,
        int? totalChars = null,
        int? context = null) =>
        Call(
            "grep",
            ("pattern", pattern),
            ("path", path),
            ("glob", glob),
            ("files_only", filesOnly ? true : null),
            ("regex", regex ? true : null),
            ("limit", limit),
            ("total_chars", totalChars),
            ("context", context));

    public Task<string> Sh(string command, int? timeoutSeconds = null) =>
        Call("bash", ("command", command), ("timeout_seconds", timeoutSeconds));

    public Task<string> WebFetch(string url) => Call("web_fetch", ("url", url));

    public Task<string> WebSearch(string query) => Call("web_search", ("query", query));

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

        return Tools.CallJson(toolName, json.ToJsonString());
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
