using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Forge.Scripting.Tools;

/// <summary>
/// Non-throwing outcome of one inner tool call in a <c>run_code</c> script: the tool's plain text on success, the failure
/// reason otherwise. Kept at 24 bytes (two references, the host ledger number and one flag) so building or logging a
/// result stays allocation-free; <see cref="Error"/> falls back to a fixed sentence so even <c>default(ToolResult)</c>
/// prints a complete failure line.
/// </summary>
public readonly struct ToolResult
{
    private const string DefaultFailure = "Tool call failed.";

    private readonly string? payload;

    internal readonly string? ToolName;

    internal readonly int CallNumber;

    private ToolResult(bool isSuccess, string? payload, string? toolName, int callNumber)
    {
        IsSuccess = isSuccess;
        this.payload = payload;
        ToolName = toolName;
        CallNumber = callNumber;
    }

    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess { get; }

    /// <summary>The tool's text on success; null on failure.</summary>
    public string? Value => IsSuccess ? payload : null;

    /// <summary>The failure reason; never null when <see cref="IsSuccess"/> is false.</summary>
    public string? Error => IsSuccess ? null : (payload ?? DefaultFailure);

    internal static ToolResult Ok(string value, string? toolName = null, int callNumber = 0) =>
        new(true, value, toolName, callNumber);

    internal static ToolResult Fail(string error, string? toolName = null, int callNumber = 0) =>
        new(false, error, toolName, callNumber);

    /// <summary>Returns <see cref="Value"/> on success, or throws <see cref="ToolCallException"/> on failure.</summary>
    public string ValueOrThrow() =>
        IsSuccess ? payload! : throw new ToolCallException(ToolName ?? string.Empty, Error!);

    public override string ToString() =>
        IsSuccess ? (payload ?? string.Empty) : "Error: " + Error;
}

/// <summary>
/// Represents a schema parameter whose JSON type is <c>string | string[]</c> (used by <c>copy</c>, <c>move</c>, and
/// <c>delete</c>), allowing both single paths and path arrays without method overload ambiguity.
/// </summary>
[CollectionBuilder(typeof(StringOrArray), nameof(Create))]
public readonly struct StringOrArray : IEquatable<StringOrArray>, IEnumerable<string>
{
    private readonly string? single;
    private readonly IReadOnlyList<string>? many;

    private StringOrArray(string? single, IReadOnlyList<string>? many)
    {
        this.single = single;
        this.many = many;
    }

    public bool IsEmpty => single is null && many is null;

    public static StringOrArray Create(ReadOnlySpan<string> values) => FromArray(values.ToArray());

    public static StringOrArray FromString(string value) => new(value, null);

    public static StringOrArray FromArray(string[] values) => new(null, values);

    public static StringOrArray FromList(List<string> values) => new(null, values);

    public static StringOrArray FromReadOnlyList(IReadOnlyList<string> values) => new(null, values);

    public static implicit operator StringOrArray(string value) => FromString(value);

    public static implicit operator StringOrArray(string[] values) => FromArray(values);

    public static implicit operator StringOrArray(List<string> values) => FromList(values);

    /// <summary>
    /// True when at least one entry carries non-whitespace text. Fields whose consumers drop blank entries instead of
    /// refusing them (the search phrasings) validate with this, so both layers of one tool agree on what is empty.
    /// </summary>
    internal bool HasAnyText()
    {
        if (single is not null)
        {
            return !string.IsNullOrWhiteSpace(single);
        }

        if (many is not null)
        {
            for (var i = 0; i < many.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(many[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal string? Validate(string fieldName)
    {
        if (single is not null)
        {
            return string.IsNullOrWhiteSpace(single) ? $"{fieldName} must not be empty." : null;
        }

        if (many is null || many.Count == 0)
        {
            return $"{fieldName} must not be empty.";
        }

        for (var i = 0; i < many.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(many[i]))
            {
                return $"{fieldName}[{i}] must not be empty.";
            }
        }

        return null;
    }

    internal string? FirstSubject() =>
        single ?? (many is { Count: > 0 } ? many[0] : null);

    internal void WriteProperty(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName)
    {
        if (single is not null)
        {
            writer.WriteString(propertyName, single);
            return;
        }

        if (many is not null)
        {
            writer.WriteStartArray(propertyName);
            for (var i = 0; i < many.Count; i++)
            {
                writer.WriteStringValue(many[i]);
            }

            writer.WriteEndArray();
        }
    }

    public IEnumerator<string> GetEnumerator()
    {
        if (single is not null)
        {
            yield return single;
        }
        else if (many is not null)
        {
            for (var i = 0; i < many.Count; i++)
            {
                yield return many[i];
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(StringOrArray other)
    {
        if (single is not null || other.single is not null)
        {
            return string.Equals(single, other.single, StringComparison.Ordinal);
        }

        if (ReferenceEquals(many, other.many))
        {
            return true;
        }

        if (many is null || other.many is null || many.Count != other.many.Count)
        {
            return false;
        }

        for (var i = 0; i < many.Count; i++)
        {
            if (!string.Equals(many[i], other.many[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is StringOrArray other && Equals(other);

    public override int GetHashCode()
    {
        if (single is not null)
        {
            return StringComparer.Ordinal.GetHashCode(single);
        }

        if (many is null)
        {
            return 0;
        }

        var hash = new HashCode();
        for (var i = 0; i < many.Count; i++)
        {
            hash.Add(many[i], StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public static bool operator ==(StringOrArray left, StringOrArray right) => left.Equals(right);

    public static bool operator !=(StringOrArray left, StringOrArray right) => !left.Equals(right);
}

/// <summary>
/// Strongly-typed tool request contract for <c>Tools.CallAsync</c>. Implementations are <c>readonly record struct</c>s
/// that validate parameters with zero allocation and write UTF-8 JSON directly without reflection or DOM creation.
/// </summary>
public interface IScriptToolRequest
{
    static abstract string ToolName { get; }

    static virtual int BuiltInSlot => -1;

    string? Validate();

    void WriteArguments(Utf8JsonWriter writer);

    string? Subject => null;
}

internal static class BuiltInToolSlots
{
    internal const int Read = 0;
    internal const int Write = 1;
    internal const int Edit = 2;
    internal const int Ls = 3;
    internal const int Find = 4;
    internal const int Grep = 5;
    internal const int Copy = 6;
    internal const int Move = 7;
    internal const int Delete = 8;
    internal const int Shell = 9;
    internal const int RepoMap = 10;
    internal const int WebFetch = 11;
    internal const int WebSearch = 12;
    internal const int GitStatus = 13;
    internal const int GitLog = 14;
    internal const int GitFetch = 15;
    internal const int FileSymbols = 16;
    internal const int FindSymbol = 17;
    internal const int SymbolInfo = 18;
    internal const int FindDefinition = 19;
    internal const int FindReferences = 20;
    internal const int SpecGet = 21;
    internal const int SpecGraph = 22;
    internal const int SpecValidate = 23;
    internal const int SpecSearch = 24;
    internal const int SpecEdit = 25;
    internal const int Patch = 26;
    internal const int GitBranch = 27;
    internal const int GitSync = 28;
    internal const int Models = 29;
    internal const int VerifySpecs = 30;
    internal const int McpResource = 31;
    internal const int ReviewComments = 32;
    internal const int ReviewCommentResolve = 33;
    internal const int TodoList = 34;
    internal const int TodoAdd = 35;
    internal const int TodoPromote = 36;
    internal const int TodoRemove = 37;
    internal const int TodoUpdate = 38;
    internal const int TodoWrite = 39;
    internal const int TodoPlanSummary = 40;
    internal const int GitDiff = 41;
    internal const int GitCommit = 42;
    internal const int SessionRead = 43;
    internal const int SessionSearch = 44;
    internal const int Skill = 45;
    internal const int SpawnAgent = 46;
    internal const int Subagent = 47;
    internal const int MessageSession = 48;
    internal const int Cancel = 49;

    public static int GetSlot(string toolName) => toolName switch
    {
        "read" => Read,
        "write" => Write,
        "edit" => Edit,
        "ls" => Ls,
        "find" => Find,
        "grep" => Grep,
        "copy" => Copy,
        "move" => Move,
        "delete" => Delete,
        "shell" => Shell,
        "repo_map" => RepoMap,
        "web_fetch" => WebFetch,
        "web_search" => WebSearch,
        "git_status" => GitStatus,
        "git_log" => GitLog,
        "git_fetch" => GitFetch,
        "file_symbols" => FileSymbols,
        "find_symbol" => FindSymbol,
        "symbol_info" => SymbolInfo,
        "find_definition" => FindDefinition,
        "find_references" => FindReferences,
        "spec_get" => SpecGet,
        "spec_graph" => SpecGraph,
        "spec_search" => SpecSearch,
        "spec_validate" => SpecValidate,
        "spec_edit" => SpecEdit,
        "patch" => Patch,
        "git_branch" => GitBranch,
        "git_sync" => GitSync,
        "models" => Models,
        "verify_specs" => VerifySpecs,
        "mcp_resource" => McpResource,
        "review_comments" => ReviewComments,
        "review_comment_resolve" => ReviewCommentResolve,
        "todo_list" => TodoList,
        "todo_add" => TodoAdd,
        "todo_promote" => TodoPromote,
        "todo_remove" => TodoRemove,
        "todo_update" => TodoUpdate,
        "todo_write" => TodoWrite,
        "todo_plan_summary" => TodoPlanSummary,
        "git_diff" => GitDiff,
        "git_commit" => GitCommit,
        "session_read" => SessionRead,
        "session_search" => SessionSearch,
        "skill" => Skill,
        "spawn_agent" => SpawnAgent,
        "subagent" => Subagent,
        "message_session" => MessageSession,
        "cancel" => Cancel,
        _ => -1,
    };
}

internal static class RequestValidation
{
    public static string? PositiveInt(int? value, string name) =>
        value is < 1 ? PositiveError(name) : null;

    public static string? NonNegativeInt(int? value, string name) =>
        value is < 0 ? NonNegativeError(name) : null;

    private static string PositiveError(string name) => name switch
    {
        "offset" => "'offset' must be at least 1.",
        "limit" => "'limit' must be at least 1.",
        "depth" => "'depth' must be at least 1.",
        "timeoutSeconds" => "'timeoutSeconds' must be at least 1.",
        "column" => "'column' must be at least 1.",
        _ => "argument must be at least 1.",
    };

    private static string NonNegativeError(string name) => name switch
    {
        "column" => "'column' must be at least 0.",
        "context" => "'context' must be at least 0.",
        "maxBytes" => "'maxBytes' must be at least 0.",
        _ => "argument must be at least 0.",
    };

    public static string? Position(string path, int line, string symbol, int? column)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "'path' must not be empty.";
        }

        if (line < 1)
        {
            return "'line' must be at least 1.";
        }

        if (string.IsNullOrWhiteSpace(symbol))
        {
            return "'symbol' must not be empty.";
        }

        return PositiveInt(column, "column");
    }

    public static void WritePosition(Utf8JsonWriter writer, string path, int line, string symbol, int? column)
    {
        writer.WriteString("path"u8, path);
        writer.WriteNumber("line"u8, line);
        writer.WriteString("symbol"u8, symbol);
        if (column.HasValue)
        {
            writer.WriteNumber("column"u8, column.Value);
        }
    }
}

public readonly record struct ReadRequest(string path, int? offset = null, int? limit = null, int? column = null)
    : IScriptToolRequest
{
    public static string ToolName => "read";
    public static int BuiltInSlot => BuiltInToolSlots.Read;
    public string? Subject => path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "'path' must not be empty.";
        }

        return RequestValidation.PositiveInt(offset, "offset")
            ?? RequestValidation.PositiveInt(limit, "limit")
            ?? RequestValidation.NonNegativeInt(column, "column");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, path);
        if (offset.HasValue)
        {
            writer.WriteNumber("offset"u8, offset.Value);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }

        if (column.HasValue)
        {
            writer.WriteNumber("column"u8, column.Value);
        }
    }
}

public readonly record struct WriteRequest(string path, string content, bool append = false)
    : IScriptToolRequest
{
    public static string ToolName => "write";
    public static int BuiltInSlot => BuiltInToolSlots.Write;
    public string? Subject => path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "'path' must not be empty.";
        }

        return content is null ? "'content' must not be null." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, path);
        writer.WriteString("content"u8, content);
        if (append)
        {
            writer.WriteBoolean("append"u8, true);
        }
    }
}

public readonly record struct EditRequest(string path, string oldString, string newString, bool replaceAll = false)
    : IScriptToolRequest
{
    public static string ToolName => "edit";
    public static int BuiltInSlot => BuiltInToolSlots.Edit;
    public string? Subject => path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "'path' must not be empty.";
        }

        if (string.IsNullOrEmpty(oldString))
        {
            return "'oldString' must not be empty.";
        }

        return newString is null ? "'newString' must not be null." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, path);
        writer.WriteString("oldString"u8, oldString);
        writer.WriteString("newString"u8, newString);
        if (replaceAll)
        {
            writer.WriteBoolean("replaceAll"u8, true);
        }
    }
}

public readonly record struct LsRequest(string? path = null, int? totalBytes = null, bool includeIgnored = false)
    : IScriptToolRequest
{
    public static string ToolName => "ls";
    public static int BuiltInSlot => BuiltInToolSlots.Ls;
    public string? Subject => path;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (path is not null)
        {
            writer.WriteString("path"u8, path);
        }

        if (totalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, totalBytes.Value);
        }

        if (includeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct FindRequest(
    string? glob = null,
    string? path = null,
    int? depth = null,
    int? totalBytes = null,
    bool includeIgnored = false) : IScriptToolRequest
{
    public static string ToolName => "find";
    public static int BuiltInSlot => BuiltInToolSlots.Find;
    public string? Subject => path;

    public string? Validate() => RequestValidation.PositiveInt(depth, "depth");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (glob is not null)
        {
            writer.WriteString("glob"u8, glob);
        }

        if (path is not null)
        {
            writer.WriteString("path"u8, path);
        }

        if (depth.HasValue)
        {
            writer.WriteNumber("depth"u8, depth.Value);
        }

        if (totalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, totalBytes.Value);
        }

        if (includeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct GrepRequest(
    string pattern,
    string? path = null,
    string? glob = null,
    bool regex = false,
    bool? caseSensitive = null,
    int? context = null,
    int? limit = null,
    bool filesOnly = false,
    int? totalBytes = null,
    bool includeIgnored = false) : IScriptToolRequest
{
    public static string ToolName => "grep";
    public static int BuiltInSlot => BuiltInToolSlots.Grep;
    public string? Subject => path;

    public string? Validate()
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return "'pattern' must not be empty.";
        }

        return RequestValidation.NonNegativeInt(context, "context")
            ?? RequestValidation.PositiveInt(limit, "limit");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("pattern"u8, pattern);
        if (path is not null)
        {
            writer.WriteString("path"u8, path);
        }

        if (glob is not null)
        {
            writer.WriteString("glob"u8, glob);
        }

        if (regex)
        {
            writer.WriteBoolean("regex"u8, true);
        }

        if (caseSensitive.HasValue)
        {
            writer.WriteBoolean("caseSensitive"u8, caseSensitive.Value);
        }

        if (context.HasValue)
        {
            writer.WriteNumber("context"u8, context.Value);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }

        if (filesOnly)
        {
            writer.WriteBoolean("filesOnly"u8, true);
        }

        if (totalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, totalBytes.Value);
        }

        if (includeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct CopyRequest(StringOrArray from, string to, bool overwrite = false)
    : IScriptToolRequest
{
    public static string ToolName => "copy";
    public static int BuiltInSlot => BuiltInToolSlots.Copy;
    public string? Subject => to;

    public string? Validate() =>
        from.Validate("from") ?? (string.IsNullOrWhiteSpace(to) ? "'to' must not be empty." : null);

    public void WriteArguments(Utf8JsonWriter writer)
    {
        from.WriteProperty(writer, "from"u8);
        writer.WriteString("to"u8, to);
        if (overwrite)
        {
            writer.WriteBoolean("overwrite"u8, true);
        }
    }
}

public readonly record struct MoveRequest(StringOrArray from, string to, bool overwrite = false)
    : IScriptToolRequest
{
    public static string ToolName => "move";
    public static int BuiltInSlot => BuiltInToolSlots.Move;
    public string? Subject => to;

    public string? Validate() =>
        from.Validate("from") ?? (string.IsNullOrWhiteSpace(to) ? "'to' must not be empty." : null);

    public void WriteArguments(Utf8JsonWriter writer)
    {
        from.WriteProperty(writer, "from"u8);
        writer.WriteString("to"u8, to);
        if (overwrite)
        {
            writer.WriteBoolean("overwrite"u8, true);
        }
    }
}

public readonly record struct DeleteRequest(StringOrArray path, bool recursive = false, bool includeIgnored = false)
    : IScriptToolRequest
{
    public static string ToolName => "delete";
    public static int BuiltInSlot => BuiltInToolSlots.Delete;
    public string? Subject => path.FirstSubject();

    public string? Validate() => path.Validate("path");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        path.WriteProperty(writer, "path"u8);
        if (recursive)
        {
            writer.WriteBoolean("recursive"u8, true);
        }

        if (includeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct ShellRequest(
    string command,
    int? timeoutSeconds = null,
    string? workdir = null,
    bool background = false)
    : IScriptToolRequest
{
    public static string ToolName => "shell";
    public static int BuiltInSlot => BuiltInToolSlots.Shell;
    public string? Subject => command;

    public string? Validate() =>
        background
            ? "'background' is not available from script tool requests; use the shell tool directly from a turn."
            : string.IsNullOrWhiteSpace(command)
                ? "'command' must not be empty."
                : RequestValidation.PositiveInt(timeoutSeconds, "timeoutSeconds");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("command"u8, command);
        if (timeoutSeconds.HasValue)
        {
            writer.WriteNumber("timeoutSeconds"u8, timeoutSeconds.Value);
        }

        if (workdir is not null)
        {
            writer.WriteString("workdir"u8, workdir);
        }

        if (background)
        {
            writer.WriteBoolean("background"u8, true);
        }
    }
}

public readonly record struct RepoMapRequest(string? path = null, int? depth = null)
    : IScriptToolRequest
{
    public static string ToolName => "repo_map";
    public static int BuiltInSlot => BuiltInToolSlots.RepoMap;
    public string? Subject => path;

    public string? Validate() => RequestValidation.PositiveInt(depth, "depth");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (path is not null)
        {
            writer.WriteString("path"u8, path);
        }

        if (depth.HasValue)
        {
            writer.WriteNumber("depth"u8, depth.Value);
        }
    }
}

public readonly record struct WebFetchRequest(string url, int? maxBytes = null)
    : IScriptToolRequest
{
    public static string ToolName => "web_fetch";
    public static int BuiltInSlot => BuiltInToolSlots.WebFetch;
    public string? Subject => url;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "'url' must be an absolute http or https URL.";
        }

        return RequestValidation.NonNegativeInt(maxBytes, "maxBytes");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("url"u8, url);
        if (maxBytes.HasValue)
        {
            writer.WriteNumber("maxBytes"u8, maxBytes.Value);
        }
    }
}

public readonly record struct WebSearchRequest(string query, int? limit = null)
    : IScriptToolRequest
{
    public static string ToolName => "web_search";
    public static int BuiltInSlot => BuiltInToolSlots.WebSearch;
    public string? Subject => query;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(query)
            ? "'query' must not be empty."
            : RequestValidation.PositiveInt(limit, "limit");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("query"u8, query);
        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }
    }
}

public readonly record struct GitStatusRequest() : IScriptToolRequest
{
    public static string ToolName => "git_status";
    public static int BuiltInSlot => BuiltInToolSlots.GitStatus;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
    }
}

public readonly record struct GitLogRequest(
    string? revision = null,
    IReadOnlyList<string>? paths = null,
    bool patch = false,
    int? limit = null) : IScriptToolRequest
{
    public static string ToolName => "git_log";
    public static int BuiltInSlot => BuiltInToolSlots.GitLog;
    public string? Subject => paths is { Count: > 0 } ? paths[0] : null;

    public string? Validate() => RequestValidation.PositiveInt(limit, "limit");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (revision is not null)
        {
            writer.WriteString("revision"u8, revision);
        }

        if (paths is not null)
        {
            writer.WriteStartArray("paths"u8);
            for (var i = 0; i < paths.Count; i++)
            {
                writer.WriteStringValue(paths[i]);
            }

            writer.WriteEndArray();
        }

        if (patch)
        {
            writer.WriteBoolean("patch"u8, true);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }
    }
}

public readonly record struct GitFetchRequest(string? remote = null) : IScriptToolRequest
{
    public static string ToolName => "git_fetch";
    public static int BuiltInSlot => BuiltInToolSlots.GitFetch;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (remote is not null)
        {
            writer.WriteString("remote"u8, remote);
        }
    }
}

public readonly record struct FileSymbolsRequest(string path) : IScriptToolRequest
{
    public static string ToolName => "file_symbols";
    public static int BuiltInSlot => BuiltInToolSlots.FileSymbols;
    public string? Subject => path;

    public string? Validate() => string.IsNullOrWhiteSpace(path) ? "'path' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("path"u8, path);
}

public readonly record struct FindSymbolRequest(string query, string? language = null) : IScriptToolRequest
{
    public static string ToolName => "find_symbol";
    public static int BuiltInSlot => BuiltInToolSlots.FindSymbol;
    public string? Subject => query;

    public string? Validate() => string.IsNullOrWhiteSpace(query) ? "'query' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("query"u8, query);
        if (language is not null)
        {
            writer.WriteString("language"u8, language);
        }
    }
}

public readonly record struct SymbolInfoRequest(string path, int line, string symbol, int? column = null)
    : IScriptToolRequest
{
    public static string ToolName => "symbol_info";
    public static int BuiltInSlot => BuiltInToolSlots.SymbolInfo;
    public string? Subject => path;

    public string? Validate() => RequestValidation.Position(path, line, symbol, column);

    public void WriteArguments(Utf8JsonWriter writer) => RequestValidation.WritePosition(writer, path, line, symbol, column);
}

public readonly record struct FindDefinitionRequest(string path, int line, string symbol, int? column = null)
    : IScriptToolRequest
{
    public static string ToolName => "find_definition";
    public static int BuiltInSlot => BuiltInToolSlots.FindDefinition;
    public string? Subject => path;

    public string? Validate() => RequestValidation.Position(path, line, symbol, column);

    public void WriteArguments(Utf8JsonWriter writer) => RequestValidation.WritePosition(writer, path, line, symbol, column);
}

public readonly record struct FindReferencesRequest(string path, int line, string symbol, int? column = null)
    : IScriptToolRequest
{
    public static string ToolName => "find_references";
    public static int BuiltInSlot => BuiltInToolSlots.FindReferences;
    public string? Subject => path;

    public string? Validate() => RequestValidation.Position(path, line, symbol, column);

    public void WriteArguments(Utf8JsonWriter writer) => RequestValidation.WritePosition(writer, path, line, symbol, column);
}

public readonly record struct PatchRequest(string patchText) : IScriptToolRequest
{
    public static string ToolName => "patch";
    public static int BuiltInSlot => BuiltInToolSlots.Patch;
    public string? Subject => null;

    public string? Validate() => string.IsNullOrWhiteSpace(patchText) ? "'patchText' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("patchText"u8, patchText);
}

public readonly record struct SpecGetRequest(string? id = null, string? path = null, string? section = null)
    : IScriptToolRequest
{
    public static string ToolName => "spec_get";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGet;
    public string? Subject => path;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(id) == string.IsNullOrWhiteSpace(path)
            ? "spec_get needs exactly one of 'id' or 'path'."
            : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (id is not null)
        {
            writer.WriteString("id"u8, id);
        }

        if (path is not null)
        {
            writer.WriteString("path"u8, path);
        }

        if (section is not null)
        {
            writer.WriteString("section"u8, section);
        }
    }
}

public readonly record struct SpecGraphRequest(
    string id,
    string? direction = null,
    string? edge = null,
    int? depth = null) : IScriptToolRequest
{
    public static string ToolName => "spec_graph";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGraph;
    public string? Subject => null;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "'id' must not be empty.";
        }

        if (direction is not null && direction is not ("subtree" or "ancestors" or "neighbors"))
        {
            return "'direction' must be subtree, ancestors or neighbors.";
        }

        if (edge is not null && edge is not ("parent" or "depends-on" or "references" or "implements"))
        {
            return "'edge' must be parent, depends-on, references or implements.";
        }

        return RequestValidation.PositiveInt(depth, "depth");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, id);
        if (direction is not null)
        {
            writer.WriteString("direction"u8, direction);
        }

        if (edge is not null)
        {
            writer.WriteString("edge"u8, edge);
        }

        if (depth.HasValue)
        {
            writer.WriteNumber("depth"u8, depth.Value);
        }
    }
}

public readonly record struct SpecValidateRequest() : IScriptToolRequest
{
    public static string ToolName => "spec_validate";
    public static int BuiltInSlot => BuiltInToolSlots.SpecValidate;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
    }
}

public readonly record struct SpecSearchRequest(
    StringOrArray? query = null,
    string? pattern = null,
    bool? regex = null,
    bool? ignoreCase = null,
    string? type = null,
    string? tag = null,
    string? parent = null,
    string? dependsOn = null,
    int? limit = null,
    int? offset = null) : IScriptToolRequest
{
    public static string ToolName => "spec_search";
    public static int BuiltInSlot => BuiltInToolSlots.SpecSearch;
    public string? Subject => null;

    public string? Validate()
    {
        if (query.HasValue == (pattern is not null))
        {
            return "spec_search needs exactly one of 'query' or 'pattern'.";
        }

        if (query is { } texts)
        {
            if (!texts.HasAnyText())
            {
                return "'query' must not be empty.";
            }

            if (regex.HasValue || ignoreCase.HasValue || offset.HasValue)
            {
                return "'regex', 'ignoreCase' and 'offset' apply to 'pattern', not to 'query'.";
            }
        }
        else if (string.IsNullOrWhiteSpace(pattern))
        {
            return "'pattern' must not be empty.";
        }

        return RequestValidation.PositiveInt(limit, "limit") ?? (offset is < 0 ? "'offset' must be at least 0." : null);
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (query is { } texts)
        {
            texts.WriteProperty(writer, "query"u8);
        }

        if (pattern is not null)
        {
            writer.WriteString("pattern"u8, pattern);
        }

        if (regex is { } asRegex)
        {
            writer.WriteBoolean("regex"u8, asRegex);
        }

        if (ignoreCase is { } caseInsensitive)
        {
            writer.WriteBoolean("ignoreCase"u8, caseInsensitive);
        }

        if (type is not null)
        {
            writer.WriteString("type"u8, type);
        }

        if (tag is not null)
        {
            writer.WriteString("tag"u8, tag);
        }

        if (parent is not null)
        {
            writer.WriteString("parent"u8, parent);
        }

        if (dependsOn is not null)
        {
            writer.WriteString("dependsOn"u8, dependsOn);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }

        if (offset.HasValue)
        {
            writer.WriteNumber("offset"u8, offset.Value);
        }
    }
}

public readonly record struct SpecEditRequest(
    string action,
    string? id = null,
    string? path = null,
    string? type = null,
    string? title = null,
    string? status = null,
    string? parent = null,
    IReadOnlyList<string>? dependsOn = null,
    IReadOnlyList<string>? references = null,
    IReadOnlyList<string>? implements = null,
    IReadOnlyList<string>? tags = null,
    IReadOnlyDictionary<string, string>? set = null,
    IReadOnlyList<string>? remove = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? addList = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null) : IScriptToolRequest
{
    public static string ToolName => "spec_edit";
    public static int BuiltInSlot => BuiltInToolSlots.SpecEdit;
    public string? Subject => id;

    public string? Validate()
    {
        if (action is not ("create" or "update" or "delete"))
        {
            return "spec_edit: 'action' must be create, update or delete.";
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            return "'id' must be a non-empty string.";
        }

        if (action == "create")
        {
            if (string.IsNullOrWhiteSpace(type))
            {
                return "'type' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                return "'title' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return "'path' must be a non-empty string.";
            }
        }

        if (action == "update"
            && (set is null || set.Count == 0)
            && (remove is null || remove.Count == 0)
            && (addList is null || addList.Count == 0)
            && (removeList is null || removeList.Count == 0))
        {
            return "spec_edit: 'update' needs at least one of 'set', 'remove', 'addList' or 'removeList'.";
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, action);
        WriteString(writer, "id"u8, id);
        WriteString(writer, "path"u8, path);
        WriteString(writer, "type"u8, type);
        WriteString(writer, "title"u8, title);
        WriteString(writer, "status"u8, status);
        WriteString(writer, "parent"u8, parent);
        WriteStrings(writer, "dependsOn"u8, dependsOn);
        WriteStrings(writer, "references"u8, references);
        WriteStrings(writer, "implements"u8, implements);
        WriteStrings(writer, "tags"u8, tags);
        WriteMap(writer, "set"u8, set);
        WriteStrings(writer, "remove"u8, remove);
        WriteListMap(writer, "addList"u8, addList);
        WriteListMap(writer, "removeList"u8, removeList);
    }

    private static void WriteString(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteStrings(Utf8JsonWriter writer, ReadOnlySpan<byte> name, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartArray(name);
        for (var i = 0; i < values.Count; i++)
        {
            writer.WriteStringValue(values[i]);
        }

        writer.WriteEndArray();
    }

    private static void WriteMap(Utf8JsonWriter writer, ReadOnlySpan<byte> name, IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach (var (key, value) in values)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteListMap(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> name,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(name);
        foreach (var (key, items) in values)
        {
            writer.WriteStartArray(key);
            for (var i = 0; i < items.Count; i++)
            {
                writer.WriteStringValue(items[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }
}
public readonly record struct GitBranchRequest(
    string operation,
    string? name = null,
    string? startPoint = null,
    string? upstream = null,
    bool force = false) : IScriptToolRequest
{
    public static string ToolName => "git_branch";
    public static int BuiltInSlot => BuiltInToolSlots.GitBranch;
    public string? Subject => name ?? operation;

    public string? Validate()
    {
        if (operation is not ("create" or "switch" or "set_upstream" or "delete"))
        {
            return $"Unknown operation '{operation}'; use create, switch, set_upstream or delete.";
        }

        if ((operation is "create" or "switch" or "delete") && string.IsNullOrWhiteSpace(name))
        {
            return "'name' must be a non-empty string.";
        }

        return operation == "set_upstream" && string.IsNullOrWhiteSpace(upstream)
            ? "'upstream' must be a non-empty string."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("operation"u8, operation);
        if (name is not null)
        {
            writer.WriteString("name"u8, name);
        }

        if (startPoint is not null)
        {
            writer.WriteString("startPoint"u8, startPoint);
        }

        if (upstream is not null)
        {
            writer.WriteString("upstream"u8, upstream);
        }

        if (force)
        {
            writer.WriteBoolean("force"u8, true);
        }
    }
}

public readonly record struct GitSyncRequest(
    string operation,
    string? onto = null,
    string? remote = null,
    bool? setUpstream = null,
    bool forceWithLease = false,
    string? tag = null) : IScriptToolRequest
{
    public static string ToolName => "git_sync";
    public static int BuiltInSlot => BuiltInToolSlots.GitSync;
    public string? Subject => tag ?? operation;

    public string? Validate()
    {
        if (operation is not ("pull" or "push" or "rebase" or "merge" or "continue" or "abort"))
        {
            return $"Unknown operation '{operation}'; use pull, push, rebase, merge, continue or abort.";
        }

        return tag is not null && operation != "push"
            ? "'tag' applies to the push operation only."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("operation"u8, operation);
        if (onto is not null)
        {
            writer.WriteString("onto"u8, onto);
        }

        if (remote is not null)
        {
            writer.WriteString("remote"u8, remote);
        }

        // Left out when not given: the tool decides the default from the branch's upstream state.
        if (setUpstream.HasValue)
        {
            writer.WriteBoolean("setUpstream"u8, setUpstream.Value);
        }

        if (forceWithLease)
        {
            writer.WriteBoolean("forceWithLease"u8, true);
        }

        if (tag is not null)
        {
            writer.WriteString("tag"u8, tag);
        }
    }
}

public readonly record struct ModelsRequest(string? provider = null, string? model = null) : IScriptToolRequest
{
    public static string ToolName => "models";
    public static int BuiltInSlot => BuiltInToolSlots.Models;
    public string? Subject => provider ?? model;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (provider is not null)
        {
            writer.WriteString("provider"u8, provider);
        }

        if (model is not null)
        {
            writer.WriteString("model"u8, model);
        }
    }
}

public readonly record struct VerifySpecsRequest(
    string? action = null,
    IReadOnlyList<string>? rules = null,
    string? seed = null) : IScriptToolRequest
{
    public static string ToolName => "verify_specs";
    public static int BuiltInSlot => BuiltInToolSlots.VerifySpecs;
    public string? Subject => action;

    public string? Validate()
    {
        if (action is not null && action.Trim().ToLowerInvariant() is not ("verify" or "audit"))
        {
            return "verify_specs: 'action' must be verify or audit.";
        }

        if (rules is null)
        {
            return null;
        }

        for (var i = 0; i < rules.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(rules[i]))
            {
                return "verify_specs: 'rules' must contain non-empty strings.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (action is not null)
        {
            writer.WriteString("action"u8, action);
        }

        if (rules is not null)
        {
            writer.WriteStartArray("rules"u8);
            for (var i = 0; i < rules.Count; i++)
            {
                writer.WriteStringValue(rules[i].Trim());
            }

            writer.WriteEndArray();
        }

        if (seed is not null)
        {
            writer.WriteString("seed"u8, seed);
        }
    }
}

public readonly record struct McpResourceRequest(string action, string? server = null, string? uri = null)
    : IScriptToolRequest
{
    public static string ToolName => "mcp_resource";
    public static int BuiltInSlot => BuiltInToolSlots.McpResource;
    public string? Subject => uri ?? server ?? action;

    public string? Validate()
    {
        var normalized = action?.Trim();
        if (normalized is not ("list" or "read"))
        {
            return "mcp_resource: 'action' must be 'list' or 'read'.";
        }

        if (normalized == "read")
        {
            if (string.IsNullOrWhiteSpace(server))
            {
                return "mcp_resource: 'server' is required when action is 'read'.";
            }

            if (string.IsNullOrWhiteSpace(uri))
            {
                return "mcp_resource: 'uri' is required when action is 'read'.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, action.Trim());
        if (server is not null)
        {
            writer.WriteString("server"u8, server);
        }

        if (uri is not null)
        {
            writer.WriteString("uri"u8, uri);
        }
    }
}

public readonly record struct ReviewCommentsRequest(bool all = false) : IScriptToolRequest
{
    public static string ToolName => "review_comments";
    public static int BuiltInSlot => BuiltInToolSlots.ReviewComments;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (all)
        {
            writer.WriteBoolean("all"u8, true);
        }
    }
}

public readonly record struct ReviewCommentResolveRequest(int commentId, string verdict, string? note = null)
    : IScriptToolRequest
{
    public static string ToolName => "review_comment_resolve";
    public static int BuiltInSlot => BuiltInToolSlots.ReviewCommentResolve;
    public string? Subject => FormattableString.Invariant($"#{commentId}");

    public string? Validate()
    {
        if (commentId <= 0)
        {
            return "'commentId' must be a positive integer (the number in [#N] from the review report, or the id from review_comments).";
        }

        if (verdict is not ("apply" or "push_back" or "clarify"))
        {
            return $"Unknown verdict '{verdict}'; use apply, push_back or clarify.";
        }

        return verdict switch
        {
            "push_back" when string.IsNullOrWhiteSpace(note) =>
                "push_back needs 'note' with your reasons: a comment you disagree with must say why, and the user reads it before deciding.",
            "clarify" when string.IsNullOrWhiteSpace(note) =>
                "clarify needs 'note' with your question: the reviewer reads it in the review panel, and without it there is nothing to answer.",
            _ => null,
        };
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteNumber("commentId"u8, commentId);
        writer.WriteString("verdict"u8, verdict);
        if (note is not null)
        {
            writer.WriteString("note"u8, note.Trim());
        }
    }
}

public readonly record struct TodoListRequest(string? status = null, int? offset = null)
    : IScriptToolRequest
{
    public static string ToolName => "todo_list";
    public static int BuiltInSlot => BuiltInToolSlots.TodoList;
    public string? Subject => status;

    public string? Validate()
    {
        if (status is not null && status is not ("pending" or "in_progress" or "done"))
        {
            return "todo_list 'status' must be one of pending, in_progress or done.";
        }

        return offset is < 0 ? "Use a nonnegative integer offset." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (status is not null)
        {
            writer.WriteString("status"u8, status);
        }

        if (offset.HasValue)
        {
            writer.WriteNumber("offset"u8, offset.Value);
        }
    }
}

public readonly record struct TodoAddRequest(
    string title,
    string? group = null,
    string? after = null,
    string? note = null) : IScriptToolRequest
{
    public static string ToolName => "todo_add";
    public static int BuiltInSlot => BuiltInToolSlots.TodoAdd;
    public string? Subject => title;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(title) ? "todo_add requires a non-empty 'title'." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("title"u8, title);
        if (group is not null)
        {
            writer.WriteString("group"u8, group);
        }

        if (after is not null)
        {
            writer.WriteString("after"u8, after);
        }

        if (note is not null)
        {
            writer.WriteString("note"u8, note);
        }
    }
}

public readonly record struct TodoPromoteRequest(string id, string? title = null)
    : IScriptToolRequest
{
    public static string ToolName => "todo_promote";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPromote;
    public string? Subject => id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(id) ? "todo_promote requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, id);
        if (title is not null)
        {
            writer.WriteString("title"u8, title);
        }
    }
}

public readonly record struct TodoRemoveRequest(string id) : IScriptToolRequest
{
    public static string ToolName => "todo_remove";
    public static int BuiltInSlot => BuiltInToolSlots.TodoRemove;
    public string? Subject => id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(id) ? "todo_remove requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("id"u8, id);
}

public readonly record struct TodoWriteItemRequest(string title, string? status = null, string? note = null);

public readonly record struct TodoWriteGroupRequest(string title, IReadOnlyList<TodoWriteItemRequest> todos);

public readonly record struct SpawnReviewRequest(
    string? @base = null,
    string? to = null,
    string? commit = null,
    bool uncommitted = false,
    IReadOnlyList<string>? steps = null,
    IReadOnlyList<string>? paths = null,
    string? focus = null,
    string? stepId = null);

public readonly record struct TodoUpdateRequest(
    string id,
    string? status = null,
    string? title = null,
    string? note = null,
    string? summary = null,
    string? verification = null,
    string? commitSubject = null) : IScriptToolRequest
{
    public static string ToolName => "todo_update";
    public static int BuiltInSlot => BuiltInToolSlots.TodoUpdate;
    public string? Subject => id;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "todo_update requires the 'id' string.";
        }

        return status is not null && status is not ("pending" or "in_progress" or "done")
            ? "todo_update 'status' must be one of pending, in_progress or done."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, id);
        if (status is not null)
        {
            writer.WriteString("status"u8, status);
        }

        if (title is not null)
        {
            writer.WriteString("title"u8, title);
        }

        if (note is not null)
        {
            writer.WriteString("note"u8, note);
        }

        if (summary is not null)
        {
            writer.WriteString("summary"u8, summary);
        }

        if (verification is not null)
        {
            writer.WriteString("verification"u8, verification);
        }

        if (commitSubject is not null)
        {
            writer.WriteString("commitSubject"u8, commitSubject);
        }
    }
}

public readonly record struct TodoWriteRequest(IReadOnlyList<TodoWriteGroupRequest> groups) : IScriptToolRequest
{
    public static string ToolName => "todo_write";
    public static int BuiltInSlot => BuiltInToolSlots.TodoWrite;
    public string? Subject => null;

    public string? Validate()
    {
        if (groups is null)
        {
            return "todo_write requires a 'groups' array.";
        }

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (string.IsNullOrWhiteSpace(group.title))
            {
                return $"todo_write group {i + 1} requires a non-empty 'title'.";
            }

            if (group.todos is null)
            {
                return $"todo_write group {i + 1} requires a 'todos' array.";
            }

            for (var j = 0; j < group.todos.Count; j++)
            {
                var item = group.todos[j];
                if (string.IsNullOrWhiteSpace(item.title))
                {
                    return $"todo_write group {i + 1} item {j + 1} requires a non-empty 'title'.";
                }

                if (item.status is not null && item.status is not ("pending" or "in_progress" or "done"))
                {
                    return "todo_write 'status' must be one of pending, in_progress or done.";
                }
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("groups"u8);
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            writer.WriteStartObject();
            writer.WriteString("title"u8, group.title);
            writer.WriteStartArray("todos"u8);
            for (var j = 0; j < group.todos.Count; j++)
            {
                var item = group.todos[j];
                writer.WriteStartObject();
                writer.WriteString("title"u8, item.title);
                if (item.status is not null)
                {
                    writer.WriteString("status"u8, item.status);
                }

                if (item.note is not null)
                {
                    writer.WriteString("note"u8, item.note);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}

public readonly record struct TodoPlanSummaryRequest(string summary) : IScriptToolRequest
{
    public static string ToolName => "todo_plan_summary";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPlanSummary;
    public string? Subject => null;

    public string? Validate() =>
        summary is null ? "todo_plan_summary requires the 'summary' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("summary"u8, summary);
}

public readonly record struct GitDiffRequest(
    string? @base = null,
    string? to = null,
    string? commit = null,
    bool uncommitted = false,
    IReadOnlyList<string>? paths = null,
    bool statOnly = false) : IScriptToolRequest
{
    public static string ToolName => "git_diff";
    public static int BuiltInSlot => BuiltInToolSlots.GitDiff;
    public string? Subject => paths is { Count: > 0 } ? paths[0] : commit ?? @base ?? to;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (@base is not null)
        {
            writer.WriteString("base"u8, @base);
        }

        if (to is not null)
        {
            writer.WriteString("to"u8, to);
        }

        if (commit is not null)
        {
            writer.WriteString("commit"u8, commit);
        }

        if (uncommitted)
        {
            writer.WriteBoolean("uncommitted"u8, true);
        }

        if (paths is not null)
        {
            writer.WriteStartArray("paths"u8);
            for (var i = 0; i < paths.Count; i++)
            {
                writer.WriteStringValue(paths[i]);
            }

            writer.WriteEndArray();
        }

        if (statOnly)
        {
            writer.WriteBoolean("statOnly"u8, true);
        }
    }
}

public readonly record struct GitCommitRequest(string subject, string? body = null) : IScriptToolRequest
{
    public static string ToolName => "git_commit";
    public static int BuiltInSlot => BuiltInToolSlots.GitCommit;
    string? IScriptToolRequest.Subject => subject;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(subject) ? "'subject' must be a non-empty string." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("subject"u8, subject);
        if (body is not null)
        {
            writer.WriteString("body"u8, body);
        }
    }
}

public readonly record struct SessionReadRequest(
    string? sessionID = null,
    string? messageID = null,
    string? direction = null,
    int? limit = null,
    bool full = false) : IScriptToolRequest
{
    public static string ToolName => "session_read";
    public static int BuiltInSlot => BuiltInToolSlots.SessionRead;
    public string? Subject => sessionID ?? messageID;

    public string? Validate()
    {
        if (direction is not null && direction is not ("around" or "before" or "after"))
        {
            return "session_read takes direction \"around\", \"before\" or \"after\".";
        }

        return RequestValidation.PositiveInt(limit, "limit");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (sessionID is not null)
        {
            writer.WriteString("sessionID"u8, sessionID);
        }

        if (messageID is not null)
        {
            writer.WriteString("messageID"u8, messageID);
        }

        if (direction is not null)
        {
            writer.WriteString("direction"u8, direction);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }

        if (full)
        {
            writer.WriteBoolean("full"u8, true);
        }
    }
}

public readonly record struct SessionSearchRequest(
    string? query = null,
    string? scope = null,
    string? sessionID = null,
    string? directory = null,
    bool? subagents = null,
    int? limit = null,
    int? offset = null) : IScriptToolRequest
{
    public static string ToolName => "session_search";
    public static int BuiltInSlot => BuiltInToolSlots.SessionSearch;
    public string? Subject => query ?? sessionID;

    public string? Validate()
    {
        if (scope is not null && scope is not ("project" or "all"))
        {
            return "session_search takes scope \"project\" or \"all\".";
        }

        return RequestValidation.PositiveInt(limit, "limit")
            ?? (offset is < 0 ? "'offset' must be at least 0." : null);
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (query is not null)
        {
            writer.WriteString("query"u8, query);
        }

        if (scope is not null)
        {
            writer.WriteString("scope"u8, scope);
        }

        if (sessionID is not null)
        {
            writer.WriteString("sessionID"u8, sessionID);
        }

        if (directory is not null)
        {
            writer.WriteString("directory"u8, directory);
        }

        if (subagents.HasValue)
        {
            writer.WriteBoolean("subagents"u8, subagents.Value);
        }

        if (limit.HasValue)
        {
            writer.WriteNumber("limit"u8, limit.Value);
        }

        if (offset.HasValue)
        {
            writer.WriteNumber("offset"u8, offset.Value);
        }
    }
}

public readonly record struct SkillRequest(string name) : IScriptToolRequest
{
    public static string ToolName => "skill";
    public static int BuiltInSlot => BuiltInToolSlots.Skill;
    public string? Subject => name;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(name) ? "'name' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("name"u8, name);
}

public readonly record struct SpawnAgentRequest(
    string kind,
    string task,
    string? resumeId = null,
    bool fresh = false,
    string? model = null,
    string? provider = null,
    string? thinking = null,
    SpawnReviewRequest? review = null) : IScriptToolRequest
{
    public static string ToolName => "spawn_agent";
    public static int BuiltInSlot => BuiltInToolSlots.SpawnAgent;
    public string? Subject => kind;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(task))
        {
            return "spawn_agent requires a non-empty 'kind' and 'task'.";
        }

        if (fresh && resumeId is not null)
        {
            return "spawn_agent cannot combine 'fresh' with 'resumeId'.";
        }

        if ((model is not null && string.IsNullOrWhiteSpace(model))
            || (provider is not null && string.IsNullOrWhiteSpace(provider))
            || (thinking is not null && string.IsNullOrWhiteSpace(thinking)))
        {
            return "spawn_agent's 'model', 'provider' and 'thinking' must not be empty when given.";
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("kind"u8, kind);
        writer.WriteString("task"u8, task);
        if (resumeId is not null)
        {
            writer.WriteString("resumeId"u8, resumeId);
        }

        if (fresh)
        {
            writer.WriteBoolean("fresh"u8, true);
        }

        if (model is not null)
        {
            writer.WriteString("model"u8, model);
        }

        if (provider is not null)
        {
            writer.WriteString("provider"u8, provider);
        }

        if (thinking is not null)
        {
            writer.WriteString("thinking"u8, thinking);
        }

        if (review is { } r)
        {
            writer.WriteStartObject("review"u8);
            if (r.@base is not null)
            {
                writer.WriteString("base"u8, r.@base);
            }

            if (r.to is not null)
            {
                writer.WriteString("to"u8, r.to);
            }

            if (r.commit is not null)
            {
                writer.WriteString("commit"u8, r.commit);
            }

            if (r.uncommitted)
            {
                writer.WriteBoolean("uncommitted"u8, true);
            }

            if (r.steps is not null)
            {
                writer.WriteStartArray("steps"u8);
                for (var i = 0; i < r.steps.Count; i++)
                {
                    writer.WriteStringValue(r.steps[i]);
                }

                writer.WriteEndArray();
            }

            if (r.paths is not null)
            {
                writer.WriteStartArray("paths"u8);
                for (var i = 0; i < r.paths.Count; i++)
                {
                    writer.WriteStringValue(r.paths[i]);
                }

                writer.WriteEndArray();
            }

            if (r.focus is not null)
            {
                writer.WriteString("focus"u8, r.focus);
            }

            if (r.stepId is not null)
            {
                writer.WriteString("stepId"u8, r.stepId);
            }

            writer.WriteEndObject();
        }
    }
}

public readonly record struct SubagentRequest(
    string action,
    string? agentId = null,
    string? instruction = null,
    string? reason = null) : IScriptToolRequest
{
    public static string ToolName => "subagent";
    public static int BuiltInSlot => BuiltInToolSlots.Subagent;
    public string? Subject => agentId ?? action;

    public string? Validate()
    {
        var normalized = action?.Trim().ToLowerInvariant();
        if (normalized is not ("list" or "steer" or "follow_up" or "stop"))
        {
            return "subagent requires an 'action' string (list, steer, follow_up or stop).";
        }

        if (normalized != "list" && string.IsNullOrWhiteSpace(agentId))
        {
            return "subagent requires a non-empty 'agentId'.";
        }

        if (normalized is "steer" or "follow_up" && string.IsNullOrWhiteSpace(instruction))
        {
            return $"subagent requires a non-empty 'instruction' for action '{normalized}'.";
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, action.Trim().ToLowerInvariant());
        if (agentId is not null)
        {
            writer.WriteString("agentId"u8, agentId);
        }

        if (instruction is not null)
        {
            writer.WriteString("instruction"u8, instruction);
        }

        if (reason is not null)
        {
            writer.WriteString("reason"u8, reason);
        }
    }
}

public readonly record struct MessageSessionRequest(string target, string message) : IScriptToolRequest
{
    public static string ToolName => "message_session";
    public static int BuiltInSlot => BuiltInToolSlots.MessageSession;
    public string? Subject => target;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(message)
            ? "message_session needs both 'target' and 'message', as strings."
            : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("target"u8, target);
        writer.WriteString("message"u8, message);
    }
}

public readonly record struct CancelRequest(IReadOnlyList<string> ids) : IScriptToolRequest
{
    public static string ToolName => "cancel";
    public static int BuiltInSlot => BuiltInToolSlots.Cancel;
    public string? Subject => ids is { Count: > 0 } ? ids[0] : null;

    public string? Validate()
    {
        if (ids is null || ids.Count == 0)
        {
            return "cancel requires a non-empty 'ids' array.";
        }

        for (var i = 0; i < ids.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(ids[i]))
            {
                return "cancel 'ids' entries must be non-empty strings.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("ids"u8);
        for (var i = 0; i < ids.Count; i++)
        {
            writer.WriteStringValue(ids[i].Trim());
        }

        writer.WriteEndArray();
    }
}
