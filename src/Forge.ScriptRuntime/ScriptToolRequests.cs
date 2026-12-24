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

    /// <summary>The payload is the bare refusal sentence; the request type and its structure are added when the text is read.</summary>
    private readonly bool argumentFault;

    private ToolResult(bool isSuccess, string? payload, string? toolName, int callNumber, bool argumentFault = false)
    {
        IsSuccess = isSuccess;
        this.payload = payload;
        ToolName = toolName;
        CallNumber = callNumber;
        this.argumentFault = argumentFault;
    }

    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess { get; }

    /// <summary>The tool's text on success; null on failure.</summary>
    public string? Value => IsSuccess ? payload : null;

    /// <summary>The failure reason; never null when <see cref="IsSuccess"/> is false.</summary>
    public string? Error => IsSuccess ? null : Compose(payload ?? DefaultFailure);

    /// <summary>
    /// Composed on read rather than when the result is built: an argument refusal of a typed call is checked on the run's
    /// synchronous fast path, which allocates nothing, so the two-line text waits until someone actually reads it.
    /// </summary>
    private string Compose(string sentence) =>
        argumentFault ? Forge.Abstractions.ToolArgumentError.Refusal(ToolName ?? string.Empty, sentence) : sentence;

    internal static ToolResult Ok(string value, string? toolName = null, int callNumber = 0) =>
        new(true, value, toolName, callNumber);

    internal static ToolResult Fail(string error, string? toolName = null, int callNumber = 0) =>
        new(false, error, toolName, callNumber);

    /// <summary>
    /// A refusal of the request's own validation: it reads as the request type and its structure in front of
    /// <paramref name="sentence"/>, composed when the text is read so the validation stays allocation-free.
    /// </summary>
    internal static ToolResult FailArgument(string sentence, string toolName) =>
        new(false, sentence, toolName, 0, argumentFault: true);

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
    internal const int FindReferences = 18;
    internal const int SpecGet = 19;
    internal const int SpecGraph = 20;
    internal const int SpecValidate = 21;
    internal const int SpecSearch = 22;
    internal const int SpecEdit = 23;
    internal const int Patch = 24;
    internal const int GitBranch = 25;
    internal const int GitSync = 26;
    internal const int Models = 27;
    internal const int VerifySpecs = 28;
    internal const int McpResource = 29;
    internal const int ReviewComments = 30;
    internal const int ReviewCommentResolve = 31;
    internal const int TodoList = 32;
    internal const int TodoAdd = 33;
    internal const int TodoPromote = 34;
    internal const int TodoRemove = 35;
    internal const int TodoUpdate = 36;
    internal const int TodoWrite = 37;
    internal const int TodoPlanSummary = 38;
    internal const int GitDiff = 39;
    internal const int GitCommit = 40;
    internal const int SessionRead = 41;
    internal const int SessionSearch = 42;
    internal const int Skill = 43;
    internal const int SpawnAgent = 44;
    internal const int Subagent = 45;
    internal const int MessageSession = 46;
    internal const int Cancel = 47;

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

    public static string? Position(string path, int line, string? symbol, int? column)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "'path' must not be empty.";
        }

        if (line < 1)
        {
            return "'line' must be at least 1.";
        }

        if (string.IsNullOrWhiteSpace(symbol) && column is null)
        {
            return "either 'symbol' or 'column' is required.";
        }

        return PositiveInt(column, "column");
    }

    public static void WritePosition(Utf8JsonWriter writer, string path, int line, string? symbol, int? column)
    {
        writer.WriteString("path"u8, path);
        writer.WriteNumber("line"u8, line);
        if (!string.IsNullOrWhiteSpace(symbol))
        {
            writer.WriteString("symbol"u8, symbol);
        }

        if (column.HasValue)
        {
            writer.WriteNumber("column"u8, column.Value);
        }
    }
}

public readonly record struct ReadRequest : IScriptToolRequest
{
    public ReadRequest(string path, int? offset = null, int? limit = null, int? column = null)
    {
        Path = path;
        Offset = offset;
        Limit = limit;
        Column = column;
    }

    public string Path { get; init; }
    public int? Offset { get; init; }
    public int? Limit { get; init; }
    public int? Column { get; init; }

    public static string ToolName => "read";
    public static int BuiltInSlot => BuiltInToolSlots.Read;
    public string? Subject => Path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
        {
            return "'path' must not be empty.";
        }

        return RequestValidation.PositiveInt(Offset, "offset")
            ?? RequestValidation.PositiveInt(Limit, "limit")
            ?? RequestValidation.NonNegativeInt(Column, "column");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, Path);
        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (Column.HasValue)
        {
            writer.WriteNumber("column"u8, Column.Value);
        }
    }
}

public readonly record struct WriteRequest : IScriptToolRequest
{
    public WriteRequest(string path, string content, bool append = false)
    {
        Path = path;
        Content = content;
        Append = append;
    }

    public string Path { get; init; }
    public string Content { get; init; }
    public bool Append { get; init; }

    public static string ToolName => "write";
    public static int BuiltInSlot => BuiltInToolSlots.Write;
    public string? Subject => Path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
        {
            return "'path' must not be empty.";
        }

        return Content is null ? "'content' must not be null." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, Path);
        writer.WriteString("content"u8, Content);
        if (Append)
        {
            writer.WriteBoolean("append"u8, true);
        }
    }
}

public readonly record struct EditRequest : IScriptToolRequest
{
    public EditRequest(string path, string oldString, string newString, bool replaceAll = false)
    {
        Path = path;
        OldString = oldString;
        NewString = newString;
        ReplaceAll = replaceAll;
    }

    public string Path { get; init; }
    public string OldString { get; init; }
    public string NewString { get; init; }
    public bool ReplaceAll { get; init; }

    public static string ToolName => "edit";
    public static int BuiltInSlot => BuiltInToolSlots.Edit;
    public string? Subject => Path;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
        {
            return "'path' must not be empty.";
        }

        if (string.IsNullOrEmpty(OldString))
        {
            return "'oldString' must not be empty.";
        }

        return NewString is null ? "'newString' must not be null." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("path"u8, Path);
        writer.WriteString("oldString"u8, OldString);
        writer.WriteString("newString"u8, NewString);
        if (ReplaceAll)
        {
            writer.WriteBoolean("replaceAll"u8, true);
        }
    }
}

public readonly record struct LsRequest : IScriptToolRequest
{
    public LsRequest(string? path = null, int? totalBytes = null, bool includeIgnored = false)
    {
        Path = path;
        TotalBytes = totalBytes;
        IncludeIgnored = includeIgnored;
    }

    public string? Path { get; init; }
    public int? TotalBytes { get; init; }
    public bool IncludeIgnored { get; init; }

    public static string ToolName => "ls";
    public static int BuiltInSlot => BuiltInToolSlots.Ls;
    public string? Subject => Path;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (TotalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, TotalBytes.Value);
        }

        if (IncludeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct FindRequest : IScriptToolRequest
{
    public FindRequest(
        string? glob = null,
        string? path = null,
        int? depth = null,
        int? totalBytes = null,
        bool includeIgnored = false
    )
    {
        Glob = glob;
        Path = path;
        Depth = depth;
        TotalBytes = totalBytes;
        IncludeIgnored = includeIgnored;
    }

    public string? Glob { get; init; }
    public string? Path { get; init; }
    public int? Depth { get; init; }
    public int? TotalBytes { get; init; }
    public bool IncludeIgnored { get; init; }

    public static string ToolName => "find";
    public static int BuiltInSlot => BuiltInToolSlots.Find;
    public string? Subject => Path;

    public string? Validate() => RequestValidation.PositiveInt(Depth, "depth");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Glob is not null)
        {
            writer.WriteString("glob"u8, Glob);
        }

        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (Depth.HasValue)
        {
            writer.WriteNumber("depth"u8, Depth.Value);
        }

        if (TotalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, TotalBytes.Value);
        }

        if (IncludeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct GrepRequest : IScriptToolRequest
{
    public GrepRequest(
        string pattern,
        string? path = null,
        string? glob = null,
        bool regex = false,
        bool? caseSensitive = null,
        int? context = null,
        int? limit = null,
        bool filesOnly = false,
        int? totalBytes = null,
        bool includeIgnored = false
    )
    {
        Pattern = pattern;
        Path = path;
        Glob = glob;
        Regex = regex;
        CaseSensitive = caseSensitive;
        Context = context;
        Limit = limit;
        FilesOnly = filesOnly;
        TotalBytes = totalBytes;
        IncludeIgnored = includeIgnored;
    }

    public string Pattern { get; init; }
    public string? Path { get; init; }
    public string? Glob { get; init; }
    public bool Regex { get; init; }
    public bool? CaseSensitive { get; init; }
    public int? Context { get; init; }
    public int? Limit { get; init; }
    public bool FilesOnly { get; init; }
    public int? TotalBytes { get; init; }
    public bool IncludeIgnored { get; init; }

    public static string ToolName => "grep";
    public static int BuiltInSlot => BuiltInToolSlots.Grep;
    public string? Subject => Path;

    public string? Validate()
    {
        if (string.IsNullOrEmpty(Pattern))
        {
            return "'pattern' must not be empty.";
        }

        return RequestValidation.NonNegativeInt(Context, "context")
            ?? RequestValidation.PositiveInt(Limit, "limit");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("pattern"u8, Pattern);
        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (Glob is not null)
        {
            writer.WriteString("glob"u8, Glob);
        }

        if (Regex)
        {
            writer.WriteBoolean("regex"u8, true);
        }

        if (CaseSensitive.HasValue)
        {
            writer.WriteBoolean("caseSensitive"u8, CaseSensitive.Value);
        }

        if (Context.HasValue)
        {
            writer.WriteNumber("context"u8, Context.Value);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (FilesOnly)
        {
            writer.WriteBoolean("filesOnly"u8, true);
        }

        if (TotalBytes.HasValue)
        {
            writer.WriteNumber("totalBytes"u8, TotalBytes.Value);
        }

        if (IncludeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct CopyRequest : IScriptToolRequest
{
    public CopyRequest(StringOrArray from, string to, bool overwrite = false)
    {
        From = from;
        To = to;
        Overwrite = overwrite;
    }

    public StringOrArray From { get; init; }
    public string To { get; init; }
    public bool Overwrite { get; init; }

    public static string ToolName => "copy";
    public static int BuiltInSlot => BuiltInToolSlots.Copy;
    public string? Subject => To;

    public string? Validate() =>
        From.Validate("from") ?? (string.IsNullOrWhiteSpace(To) ? "'to' must not be empty." : null);

    public void WriteArguments(Utf8JsonWriter writer)
    {
        From.WriteProperty(writer, "from"u8);
        writer.WriteString("to"u8, To);
        if (Overwrite)
        {
            writer.WriteBoolean("overwrite"u8, true);
        }
    }
}

public readonly record struct MoveRequest : IScriptToolRequest
{
    public MoveRequest(StringOrArray from, string to, bool overwrite = false)
    {
        From = from;
        To = to;
        Overwrite = overwrite;
    }

    public StringOrArray From { get; init; }
    public string To { get; init; }
    public bool Overwrite { get; init; }

    public static string ToolName => "move";
    public static int BuiltInSlot => BuiltInToolSlots.Move;
    public string? Subject => To;

    public string? Validate() =>
        From.Validate("from") ?? (string.IsNullOrWhiteSpace(To) ? "'to' must not be empty." : null);

    public void WriteArguments(Utf8JsonWriter writer)
    {
        From.WriteProperty(writer, "from"u8);
        writer.WriteString("to"u8, To);
        if (Overwrite)
        {
            writer.WriteBoolean("overwrite"u8, true);
        }
    }
}

public readonly record struct DeleteRequest : IScriptToolRequest
{
    public DeleteRequest(StringOrArray path, bool recursive = false, bool includeIgnored = false)
    {
        Path = path;
        Recursive = recursive;
        IncludeIgnored = includeIgnored;
    }

    public StringOrArray Path { get; init; }
    public bool Recursive { get; init; }
    public bool IncludeIgnored { get; init; }

    public static string ToolName => "delete";
    public static int BuiltInSlot => BuiltInToolSlots.Delete;
    public string? Subject => Path.FirstSubject();

    public string? Validate() => Path.Validate("path");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        Path.WriteProperty(writer, "path"u8);
        if (Recursive)
        {
            writer.WriteBoolean("recursive"u8, true);
        }

        if (IncludeIgnored)
        {
            writer.WriteBoolean("includeIgnored"u8, true);
        }
    }
}

public readonly record struct ShellRequest : IScriptToolRequest
{
    public ShellRequest(
        string command,
        int? timeoutSeconds = null,
        string? workdir = null,
        bool background = false
    )
    {
        Command = command;
        TimeoutSeconds = timeoutSeconds;
        Workdir = workdir;
        Background = background;
    }

    public string Command { get; init; }
    public int? TimeoutSeconds { get; init; }
    public string? Workdir { get; init; }
    public bool Background { get; init; }

    public static string ToolName => "shell";
    public static int BuiltInSlot => BuiltInToolSlots.Shell;
    public string? Subject => Command;

    public string? Validate() =>
        Background
            ? "'background' is not available from script tool requests; use the shell tool directly from a turn."
            : string.IsNullOrWhiteSpace(Command)
                ? "'command' must not be empty."
                : RequestValidation.PositiveInt(TimeoutSeconds, "timeoutSeconds");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("command"u8, Command);
        if (TimeoutSeconds.HasValue)
        {
            writer.WriteNumber("timeoutSeconds"u8, TimeoutSeconds.Value);
        }

        if (Workdir is not null)
        {
            writer.WriteString("workdir"u8, Workdir);
        }

        if (Background)
        {
            writer.WriteBoolean("background"u8, true);
        }
    }
}

public readonly record struct RepoMapRequest : IScriptToolRequest
{
    public RepoMapRequest(string? path = null, int? depth = null)
    {
        Path = path;
        Depth = depth;
    }

    public string? Path { get; init; }
    public int? Depth { get; init; }

    public static string ToolName => "repo_map";
    public static int BuiltInSlot => BuiltInToolSlots.RepoMap;
    public string? Subject => Path;

    public string? Validate() => RequestValidation.PositiveInt(Depth, "depth");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (Depth.HasValue)
        {
            writer.WriteNumber("depth"u8, Depth.Value);
        }
    }
}

public readonly record struct WebFetchRequest : IScriptToolRequest
{
    public WebFetchRequest(string url, int? maxBytes = null)
    {
        Url = url;
        MaxBytes = maxBytes;
    }

    public string Url { get; init; }
    public int? MaxBytes { get; init; }

    public static string ToolName => "web_fetch";
    public static int BuiltInSlot => BuiltInToolSlots.WebFetch;
    public string? Subject => Url;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Url) ||
            !Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "'url' must be an absolute http or https URL.";
        }

        return RequestValidation.NonNegativeInt(MaxBytes, "maxBytes");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("url"u8, Url);
        if (MaxBytes.HasValue)
        {
            writer.WriteNumber("maxBytes"u8, MaxBytes.Value);
        }
    }
}

public readonly record struct WebSearchRequest : IScriptToolRequest
{
    public WebSearchRequest(string query, int? limit = null)
    {
        Query = query;
        Limit = limit;
    }

    public string Query { get; init; }
    public int? Limit { get; init; }

    public static string ToolName => "web_search";
    public static int BuiltInSlot => BuiltInToolSlots.WebSearch;
    public string? Subject => Query;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Query)
            ? "'query' must not be empty."
            : RequestValidation.PositiveInt(Limit, "limit");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("query"u8, Query);
        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }
    }
}

public readonly record struct GitStatusRequest : IScriptToolRequest
{
    public static string ToolName => "git_status";
    public static int BuiltInSlot => BuiltInToolSlots.GitStatus;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
    }
}

public readonly record struct GitLogRequest : IScriptToolRequest
{
    public GitLogRequest(
        string? revision = null,
        IReadOnlyList<string>? paths = null,
        bool patch = false,
        int? limit = null
    )
    {
        Revision = revision;
        Paths = paths;
        Patch = patch;
        Limit = limit;
    }

    public string? Revision { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
    public bool Patch { get; init; }
    public int? Limit { get; init; }

    public static string ToolName => "git_log";
    public static int BuiltInSlot => BuiltInToolSlots.GitLog;
    public string? Subject => Paths is { Count: > 0 } ? Paths[0] : null;

    public string? Validate() => RequestValidation.PositiveInt(Limit, "limit");

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Revision is not null)
        {
            writer.WriteString("revision"u8, Revision);
        }

        if (Paths is not null)
        {
            writer.WriteStartArray("paths"u8);
            for (var i = 0; i < Paths.Count; i++)
            {
                writer.WriteStringValue(Paths[i]);
            }

            writer.WriteEndArray();
        }

        if (Patch)
        {
            writer.WriteBoolean("patch"u8, true);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }
    }
}

public readonly record struct GitFetchRequest : IScriptToolRequest
{
    public GitFetchRequest(string? remote = null)
    {
        Remote = remote;
    }

    public string? Remote { get; init; }

    public static string ToolName => "git_fetch";
    public static int BuiltInSlot => BuiltInToolSlots.GitFetch;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Remote is not null)
        {
            writer.WriteString("remote"u8, Remote);
        }
    }
}

public readonly record struct FileSymbolsRequest : IScriptToolRequest
{
    public FileSymbolsRequest(string path)
    {
        Path = path;
    }

    public string Path { get; init; }

    public static string ToolName => "file_symbols";
    public static int BuiltInSlot => BuiltInToolSlots.FileSymbols;
    public string? Subject => Path;

    public string? Validate() => string.IsNullOrWhiteSpace(Path) ? "'path' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("path"u8, Path);
}

public readonly record struct FindSymbolRequest : IScriptToolRequest
{
    public FindSymbolRequest(string query, string? language = null)
    {
        Query = query;
        Language = language;
    }

    public string Query { get; init; }
    public string? Language { get; init; }

    public static string ToolName => "find_symbol";
    public static int BuiltInSlot => BuiltInToolSlots.FindSymbol;
    public string? Subject => Query;

    public string? Validate() => string.IsNullOrWhiteSpace(Query) ? "'query' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("query"u8, Query);
        if (Language is not null)
        {
            writer.WriteString("language"u8, Language);
        }
    }
}

public readonly record struct FindReferencesRequest : IScriptToolRequest
{
    public FindReferencesRequest(string path, int line, string? symbol = null, int? column = null)
    {
        Path = path;
        Line = line;
        Symbol = symbol;
        Column = column;
    }

    public string Path { get; init; }
    public int Line { get; init; }
    public string? Symbol { get; init; }
    public int? Column { get; init; }

    public static string ToolName => "find_references";
    public static int BuiltInSlot => BuiltInToolSlots.FindReferences;
    public string? Subject => Path;

    public string? Validate() => RequestValidation.Position(Path, Line, Symbol, Column);

    public void WriteArguments(Utf8JsonWriter writer) => RequestValidation.WritePosition(writer, Path, Line, Symbol, Column);
}

public readonly record struct PatchRequest : IScriptToolRequest
{
    public PatchRequest(string patchText)
    {
        PatchText = patchText;
    }

    public string PatchText { get; init; }

    public static string ToolName => "patch";
    public static int BuiltInSlot => BuiltInToolSlots.Patch;
    public string? Subject => null;

    public string? Validate() => string.IsNullOrWhiteSpace(PatchText) ? "'patchText' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("patchText"u8, PatchText);
}

public readonly record struct SpecGetRequest : IScriptToolRequest
{
    public SpecGetRequest(string? id = null, string? path = null, string? section = null)
    {
        Id = id;
        Path = path;
        Section = section;
    }

    public string? Id { get; init; }
    public string? Path { get; init; }
    public string? Section { get; init; }

    public static string ToolName => "spec_get";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGet;
    public string? Subject => Path;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) == string.IsNullOrWhiteSpace(Path)
            ? "spec_get needs exactly one of 'id' or 'path'."
            : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Id is not null)
        {
            writer.WriteString("id"u8, Id);
        }

        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (Section is not null)
        {
            writer.WriteString("section"u8, Section);
        }
    }
}

public readonly record struct SpecGraphRequest : IScriptToolRequest
{
    public SpecGraphRequest(string id, string? direction = null, string? edge = null, int? depth = null)
    {
        Id = id;
        Direction = direction;
        Edge = edge;
        Depth = depth;
    }

    public string Id { get; init; }
    public string? Direction { get; init; }
    public string? Edge { get; init; }
    public int? Depth { get; init; }

    public static string ToolName => "spec_graph";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGraph;
    public string? Subject => null;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            return "'id' must not be empty.";
        }

        if (Direction is not null && Direction is not ("subtree" or "ancestors" or "neighbors"))
        {
            return "'direction' must be subtree, ancestors or neighbors.";
        }

        if (Edge is not null && Edge is not ("parent" or "depends-on" or "references" or "implements"))
        {
            return "'edge' must be parent, depends-on, references or implements.";
        }

        return RequestValidation.PositiveInt(Depth, "depth");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Direction is not null)
        {
            writer.WriteString("direction"u8, Direction);
        }

        if (Edge is not null)
        {
            writer.WriteString("edge"u8, Edge);
        }

        if (Depth.HasValue)
        {
            writer.WriteNumber("depth"u8, Depth.Value);
        }
    }
}

public readonly record struct SpecValidateRequest : IScriptToolRequest
{
    public static string ToolName => "spec_validate";
    public static int BuiltInSlot => BuiltInToolSlots.SpecValidate;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
    }
}

public readonly record struct SpecSearchRequest : IScriptToolRequest
{
    public SpecSearchRequest(
        StringOrArray? query = null,
        string? pattern = null,
        bool? regex = null,
        bool? ignoreCase = null,
        string? type = null,
        string? tag = null,
        string? parent = null,
        string? dependsOn = null,
        int? limit = null,
        int? offset = null
    )
    {
        Query = query;
        Pattern = pattern;
        Regex = regex;
        IgnoreCase = ignoreCase;
        Type = type;
        Tag = tag;
        Parent = parent;
        DependsOn = dependsOn;
        Limit = limit;
        Offset = offset;
    }

    public StringOrArray? Query { get; init; }
    public string? Pattern { get; init; }
    public bool? Regex { get; init; }
    public bool? IgnoreCase { get; init; }
    public string? Type { get; init; }
    public string? Tag { get; init; }
    public string? Parent { get; init; }
    public string? DependsOn { get; init; }
    public int? Limit { get; init; }
    public int? Offset { get; init; }

    public static string ToolName => "spec_search";
    public static int BuiltInSlot => BuiltInToolSlots.SpecSearch;
    public string? Subject => null;

    public string? Validate()
    {
        if (Query.HasValue == (Pattern is not null))
        {
            return "spec_search needs exactly one of 'query' or 'pattern'.";
        }

        if (Query is { } texts)
        {
            if (!texts.HasAnyText())
            {
                return "'query' must not be empty.";
            }

            if (Regex.HasValue || IgnoreCase.HasValue || Offset.HasValue)
            {
                return "'regex', 'ignoreCase' and 'offset' apply to 'pattern', not to 'query'.";
            }
        }
        else if (string.IsNullOrWhiteSpace(Pattern))
        {
            return "'pattern' must not be empty.";
        }

        return RequestValidation.PositiveInt(Limit, "limit") ?? (Offset is < 0 ? "'offset' must be at least 0." : null);
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Query is { } texts)
        {
            texts.WriteProperty(writer, "query"u8);
        }

        if (Pattern is not null)
        {
            writer.WriteString("pattern"u8, Pattern);
        }

        if (Regex is { } asRegex)
        {
            writer.WriteBoolean("regex"u8, asRegex);
        }

        if (IgnoreCase is { } caseInsensitive)
        {
            writer.WriteBoolean("ignoreCase"u8, caseInsensitive);
        }

        if (Type is not null)
        {
            writer.WriteString("type"u8, Type);
        }

        if (Tag is not null)
        {
            writer.WriteString("tag"u8, Tag);
        }

        if (Parent is not null)
        {
            writer.WriteString("parent"u8, Parent);
        }

        if (DependsOn is not null)
        {
            writer.WriteString("dependsOn"u8, DependsOn);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }
    }
}

public readonly record struct SpecEditRequest : IScriptToolRequest
{
    public SpecEditRequest(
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
        IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null
    )
    {
        Action = action;
        Id = id;
        Path = path;
        Type = type;
        Title = title;
        Status = status;
        Parent = parent;
        DependsOn = dependsOn;
        References = references;
        Implements = implements;
        Tags = tags;
        Set = set;
        Remove = remove;
        AddList = addList;
        RemoveList = removeList;
    }

    public string Action { get; init; }
    public string? Id { get; init; }
    public string? Path { get; init; }
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    public string? Parent { get; init; }
    public IReadOnlyList<string>? DependsOn { get; init; }
    public IReadOnlyList<string>? References { get; init; }
    public IReadOnlyList<string>? Implements { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyDictionary<string, string>? Set { get; init; }
    public IReadOnlyList<string>? Remove { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? AddList { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? RemoveList { get; init; }

    public static string ToolName => "spec_edit";
    public static int BuiltInSlot => BuiltInToolSlots.SpecEdit;
    public string? Subject => Id;

    public string? Validate()
    {
        if (Action is not ("create" or "update" or "delete"))
        {
            return "spec_edit: 'action' must be create, update or delete.";
        }

        // Before the action's own required fields: the host refuses a misplaced property first too.
        if (Misplaced() is { } misplaced)
        {
            return misplaced;
        }

        if (string.IsNullOrWhiteSpace(Id))
        {
            return "'id' must be a non-empty string.";
        }

        if (Action == "create")
        {
            if (string.IsNullOrWhiteSpace(Type))
            {
                return "'type' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(Title))
            {
                return "'title' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(Path))
            {
                return "'path' must be a non-empty string.";
            }
        }

        if (Action == "update"
            && (Set is null || Set.Count == 0)
            && (Remove is null || Remove.Count == 0)
            && (AddList is null || AddList.Count == 0)
            && (RemoveList is null || RemoveList.Count == 0))
        {
            return "spec_edit: 'update' needs at least one of 'set', 'remove', 'addList' or 'removeList'.";
        }

        return null;
    }

    /// <summary>
    /// The property an action does not read, which the host would refuse anyway: catching it here keeps the whole call
    /// local instead of spending a host roundtrip on it. A property left null counts as absent, as it does in the host.
    /// </summary>
    private string? Misplaced()
    {
        if (Action != "create")
        {
            var createOnly = Misplaced(Path, "path", "create") ?? Misplaced(Type, "type", "create")
                ?? Misplaced(Title, "title", "create") ?? Misplaced(Status, "status", "create")
                ?? Misplaced(Parent, "parent", "create") ?? Misplaced(DependsOn, "dependsOn", "create")
                ?? Misplaced(References, "references", "create") ?? Misplaced(Implements, "implements", "create")
                ?? Misplaced(Tags, "tags", "create");
            if (createOnly is not null)
            {
                return createOnly;
            }
        }

        if (Action != "update")
        {
            return Misplaced(Set, "set", "update") ?? Misplaced(Remove, "remove", "update")
                ?? Misplaced(AddList, "addList", "update") ?? Misplaced(RemoveList, "removeList", "update");
        }

        return null;
    }

    private static string? Misplaced(object? given, string name, string owner) =>
        given is null ? null : $"spec_edit: '{name}' applies to `{owner}` only.";

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, Action);
        WriteString(writer, "id"u8, Id);
        WriteString(writer, "path"u8, Path);
        WriteString(writer, "type"u8, Type);
        WriteString(writer, "title"u8, Title);
        WriteString(writer, "status"u8, Status);
        WriteString(writer, "parent"u8, Parent);
        WriteStrings(writer, "dependsOn"u8, DependsOn);
        WriteStrings(writer, "references"u8, References);
        WriteStrings(writer, "implements"u8, Implements);
        WriteStrings(writer, "tags"u8, Tags);
        WriteMap(writer, "set"u8, Set);
        WriteStrings(writer, "remove"u8, Remove);
        WriteListMap(writer, "addList"u8, AddList);
        WriteListMap(writer, "removeList"u8, RemoveList);
    }

    private static void WriteString(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(Name, value);
        }
    }

    private static void WriteStrings(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartArray(Name);
        for (var i = 0; i < values.Count; i++)
        {
            writer.WriteStringValue(values[i]);
        }

        writer.WriteEndArray();
    }

    private static void WriteMap(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(Name);
        foreach (var (key, value) in values)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteListMap(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> Name,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(Name);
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
public readonly record struct GitBranchRequest : IScriptToolRequest
{
    public GitBranchRequest(
        string operation,
        string? name = null,
        string? startPoint = null,
        string? upstream = null,
        bool force = false
    )
    {
        Operation = operation;
        Name = name;
        StartPoint = startPoint;
        Upstream = upstream;
        Force = force;
    }

    public string Operation { get; init; }
    public string? Name { get; init; }
    public string? StartPoint { get; init; }
    public string? Upstream { get; init; }
    public bool Force { get; init; }

    public static string ToolName => "git_branch";
    public static int BuiltInSlot => BuiltInToolSlots.GitBranch;
    public string? Subject => Name ?? Operation;

    public string? Validate()
    {
        if (Operation is not ("create" or "switch" or "set_upstream" or "delete"))
        {
            return $"Unknown operation '{Operation}'; use create, switch, set_upstream or delete.";
        }

        if ((Operation is "create" or "switch" or "delete") && string.IsNullOrWhiteSpace(Name))
        {
            return "'name' must be a non-empty string.";
        }

        return Operation == "set_upstream" && string.IsNullOrWhiteSpace(Upstream)
            ? "'upstream' must be a non-empty string."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("operation"u8, Operation);
        if (Name is not null)
        {
            writer.WriteString("name"u8, Name);
        }

        if (StartPoint is not null)
        {
            writer.WriteString("startPoint"u8, StartPoint);
        }

        if (Upstream is not null)
        {
            writer.WriteString("upstream"u8, Upstream);
        }

        if (Force)
        {
            writer.WriteBoolean("force"u8, true);
        }
    }
}

public readonly record struct GitSyncRequest : IScriptToolRequest
{
    public GitSyncRequest(
        string operation,
        string? onto = null,
        string? remote = null,
        bool? setUpstream = null,
        bool forceWithLease = false,
        string? tag = null
    )
    {
        Operation = operation;
        Onto = onto;
        Remote = remote;
        SetUpstream = setUpstream;
        ForceWithLease = forceWithLease;
        Tag = tag;
    }

    public string Operation { get; init; }
    public string? Onto { get; init; }
    public string? Remote { get; init; }
    public bool? SetUpstream { get; init; }
    public bool ForceWithLease { get; init; }
    public string? Tag { get; init; }

    public static string ToolName => "git_sync";
    public static int BuiltInSlot => BuiltInToolSlots.GitSync;
    public string? Subject => Tag ?? Operation;

    public string? Validate()
    {
        if (Operation is not ("pull" or "push" or "rebase" or "merge" or "continue" or "abort"))
        {
            return $"Unknown operation '{Operation}'; use pull, push, rebase, merge, continue or abort.";
        }

        return Tag is not null && Operation != "push"
            ? "'tag' applies to the push operation only."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("operation"u8, Operation);
        if (Onto is not null)
        {
            writer.WriteString("onto"u8, Onto);
        }

        if (Remote is not null)
        {
            writer.WriteString("remote"u8, Remote);
        }

        // Left out when not given: the tool decides the default from the branch's upstream state.
        if (SetUpstream.HasValue)
        {
            writer.WriteBoolean("setUpstream"u8, SetUpstream.Value);
        }

        if (ForceWithLease)
        {
            writer.WriteBoolean("forceWithLease"u8, true);
        }

        if (Tag is not null)
        {
            writer.WriteString("tag"u8, Tag);
        }
    }
}

public readonly record struct ModelsRequest : IScriptToolRequest
{
    public ModelsRequest(string? provider = null, string? model = null)
    {
        Provider = provider;
        Model = model;
    }

    public string? Provider { get; init; }
    public string? Model { get; init; }

    public static string ToolName => "models";
    public static int BuiltInSlot => BuiltInToolSlots.Models;
    public string? Subject => Provider ?? Model;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Provider is not null)
        {
            writer.WriteString("provider"u8, Provider);
        }

        if (Model is not null)
        {
            writer.WriteString("model"u8, Model);
        }
    }
}

public readonly record struct VerifySpecsRequest : IScriptToolRequest
{
    public VerifySpecsRequest(string? action = null, IReadOnlyList<string>? rules = null, string? seed = null)
    {
        Action = action;
        Rules = rules;
        Seed = seed;
    }

    public string? Action { get; init; }
    public IReadOnlyList<string>? Rules { get; init; }
    public string? Seed { get; init; }

    public static string ToolName => "verify_specs";
    public static int BuiltInSlot => BuiltInToolSlots.VerifySpecs;
    public string? Subject => Action;

    public string? Validate()
    {
        var action = Action?.Trim().ToLowerInvariant();
        if (Action is not null && action is not ("verify" or "audit"))
        {
            return "verify_specs: 'action' must be verify or audit.";
        }

        if (action == "audit" && (Rules is not null || Seed is not null))
        {
            return "verify_specs: 'rules' and 'seed' apply to 'verify' only.";
        }

        if (Rules is null)
        {
            return null;
        }

        for (var i = 0; i < Rules.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Rules[i]))
            {
                return "verify_specs: 'rules' must contain non-empty strings.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Action is not null)
        {
            writer.WriteString("action"u8, Action);
        }

        if (Rules is not null)
        {
            writer.WriteStartArray("rules"u8);
            for (var i = 0; i < Rules.Count; i++)
            {
                writer.WriteStringValue(Rules[i].Trim());
            }

            writer.WriteEndArray();
        }

        if (Seed is not null)
        {
            writer.WriteString("seed"u8, Seed);
        }
    }
}

public readonly record struct McpResourceRequest : IScriptToolRequest
{
    public McpResourceRequest(string action, string? server = null, string? uri = null)
    {
        Action = action;
        Server = server;
        Uri = uri;
    }

    public string Action { get; init; }
    public string? Server { get; init; }
    public string? Uri { get; init; }

    public static string ToolName => "mcp_resource";
    public static int BuiltInSlot => BuiltInToolSlots.McpResource;
    public string? Subject => Uri ?? Server ?? Action;

    public string? Validate()
    {
        var normalized = Action?.Trim();
        if (normalized is not ("list" or "read"))
        {
            return "mcp_resource: 'action' must be 'list' or 'read'.";
        }

        if (normalized == "read")
        {
            if (string.IsNullOrWhiteSpace(Server))
            {
                return "mcp_resource: 'server' is required when action is 'read'.";
            }

            if (string.IsNullOrWhiteSpace(Uri))
            {
                return "mcp_resource: 'uri' is required when action is 'read'.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, Action.Trim());
        if (Server is not null)
        {
            writer.WriteString("server"u8, Server);
        }

        if (Uri is not null)
        {
            writer.WriteString("uri"u8, Uri);
        }
    }
}

public readonly record struct ReviewCommentsRequest : IScriptToolRequest
{
    public ReviewCommentsRequest(bool all = false)
    {
        All = all;
    }

    public bool All { get; init; }

    public static string ToolName => "review_comments";
    public static int BuiltInSlot => BuiltInToolSlots.ReviewComments;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (All)
        {
            writer.WriteBoolean("all"u8, true);
        }
    }
}

public readonly record struct ReviewCommentResolveRequest : IScriptToolRequest
{
    public ReviewCommentResolveRequest(int commentId, string verdict, string? note = null)
    {
        CommentId = commentId;
        Verdict = verdict;
        Note = note;
    }

    public int CommentId { get; init; }
    public string Verdict { get; init; }
    public string? Note { get; init; }

    public static string ToolName => "review_comment_resolve";
    public static int BuiltInSlot => BuiltInToolSlots.ReviewCommentResolve;
    public string? Subject => FormattableString.Invariant($"#{CommentId}");

    public string? Validate()
    {
        if (CommentId <= 0)
        {
            return "'commentId' must be a positive integer (the number in [#N] from the review report, or the id from review_comments).";
        }

        if (Verdict is not ("apply" or "push_back" or "clarify"))
        {
            return $"Unknown verdict '{Verdict}'; use apply, push_back or clarify.";
        }

        return Verdict switch
        {
            "push_back" when string.IsNullOrWhiteSpace(Note) =>
                "push_back needs 'note' with your reasons: a comment you disagree with must say why, and the user reads it before deciding.",
            "clarify" when string.IsNullOrWhiteSpace(Note) =>
                "clarify needs 'note' with your question: the reviewer reads it in the review panel, and without it there is nothing to answer.",
            _ => null,
        };
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteNumber("commentId"u8, CommentId);
        writer.WriteString("verdict"u8, Verdict);
        if (Note is not null)
        {
            writer.WriteString("note"u8, Note.Trim());
        }
    }
}

public readonly record struct TodoListRequest : IScriptToolRequest
{
    public TodoListRequest(string? status = null, int? offset = null)
    {
        Status = status;
        Offset = offset;
    }

    public string? Status { get; init; }
    public int? Offset { get; init; }

    public static string ToolName => "todo_list";
    public static int BuiltInSlot => BuiltInToolSlots.TodoList;
    public string? Subject => Status;

    public string? Validate()
    {
        if (Status is not null && Status is not ("pending" or "in_progress" or "done"))
        {
            return "todo_list 'status' must be one of pending, in_progress or done.";
        }

        return Offset is < 0 ? "Use a nonnegative integer offset." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Status is not null)
        {
            writer.WriteString("status"u8, Status);
        }

        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }
    }
}

public readonly record struct TodoAddRequest : IScriptToolRequest
{
    public TodoAddRequest(string title, string? group = null, string? after = null, string? note = null)
    {
        Title = title;
        Group = group;
        After = after;
        Note = note;
    }

    public string Title { get; init; }
    public string? Group { get; init; }
    public string? After { get; init; }
    public string? Note { get; init; }

    public static string ToolName => "todo_add";
    public static int BuiltInSlot => BuiltInToolSlots.TodoAdd;
    public string? Subject => Title;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Title) ? "todo_add requires a non-empty 'title'." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("title"u8, Title);
        if (Group is not null)
        {
            writer.WriteString("group"u8, Group);
        }

        if (After is not null)
        {
            writer.WriteString("after"u8, After);
        }

        if (Note is not null)
        {
            writer.WriteString("note"u8, Note);
        }
    }
}

public readonly record struct TodoPromoteRequest : IScriptToolRequest
{
    public TodoPromoteRequest(string id, string? title = null)
    {
        Id = id;
        Title = title;
    }

    public string Id { get; init; }
    public string? Title { get; init; }

    public static string ToolName => "todo_promote";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPromote;
    public string? Subject => Id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) ? "todo_promote requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Title is not null)
        {
            writer.WriteString("title"u8, Title);
        }
    }
}

public readonly record struct TodoRemoveRequest : IScriptToolRequest
{
    public TodoRemoveRequest(string id)
    {
        Id = id;
    }

    public string Id { get; init; }

    public static string ToolName => "todo_remove";
    public static int BuiltInSlot => BuiltInToolSlots.TodoRemove;
    public string? Subject => Id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) ? "todo_remove requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("id"u8, Id);
}

public readonly record struct TodoWriteItemRequest
{
    public TodoWriteItemRequest(string title, string? status = null, string? note = null)
    {
        Title = title;
        Status = status;
        Note = note;
    }

    public string Title { get; init; }
    public string? Status { get; init; }
    public string? Note { get; init; }
}

public readonly record struct TodoWriteGroupRequest
{
    public TodoWriteGroupRequest(string title, IReadOnlyList<TodoWriteItemRequest> todos)
    {
        Title = title;
        Todos = todos;
    }

    public string Title { get; init; }
    public IReadOnlyList<TodoWriteItemRequest> Todos { get; init; }
}

public readonly record struct SpawnReviewRequest
{
    public SpawnReviewRequest(
        string? @base = null,
        string? to = null,
        string? commit = null,
        bool uncommitted = false,
        IReadOnlyList<string>? steps = null,
        IReadOnlyList<string>? paths = null,
        string? focus = null,
        string? stepId = null
    )
    {
        Base = @base;
        To = to;
        Commit = commit;
        Uncommitted = uncommitted;
        Steps = steps;
        Paths = paths;
        Focus = focus;
        StepId = stepId;
    }

    public string? Base { get; init; }
    public string? To { get; init; }
    public string? Commit { get; init; }
    public bool Uncommitted { get; init; }
    public IReadOnlyList<string>? Steps { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
    public string? Focus { get; init; }
    public string? StepId { get; init; }
}

public readonly record struct TodoUpdateRequest : IScriptToolRequest
{
    public TodoUpdateRequest(
        string id,
        string? status = null,
        string? title = null,
        string? note = null,
        string? summary = null,
        string? verification = null,
        string? commitSubject = null
    )
    {
        Id = id;
        Status = status;
        Title = title;
        Note = note;
        Summary = summary;
        Verification = verification;
        CommitSubject = commitSubject;
    }

    public string Id { get; init; }
    public string? Status { get; init; }
    public string? Title { get; init; }
    public string? Note { get; init; }
    public string? Summary { get; init; }
    public string? Verification { get; init; }
    public string? CommitSubject { get; init; }

    public static string ToolName => "todo_update";
    public static int BuiltInSlot => BuiltInToolSlots.TodoUpdate;
    public string? Subject => Id;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            return "todo_update requires the 'id' string.";
        }

        return Status is not null && Status is not ("pending" or "in_progress" or "done")
            ? "todo_update 'status' must be one of pending, in_progress or done."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Status is not null)
        {
            writer.WriteString("status"u8, Status);
        }

        if (Title is not null)
        {
            writer.WriteString("title"u8, Title);
        }

        if (Note is not null)
        {
            writer.WriteString("note"u8, Note);
        }

        if (Summary is not null)
        {
            writer.WriteString("summary"u8, Summary);
        }

        if (Verification is not null)
        {
            writer.WriteString("verification"u8, Verification);
        }

        if (CommitSubject is not null)
        {
            writer.WriteString("commitSubject"u8, CommitSubject);
        }
    }
}

public readonly record struct TodoWriteRequest : IScriptToolRequest
{
    public TodoWriteRequest(IReadOnlyList<TodoWriteGroupRequest> groups)
    {
        Groups = groups;
    }

    public IReadOnlyList<TodoWriteGroupRequest> Groups { get; init; }

    public static string ToolName => "todo_write";
    public static int BuiltInSlot => BuiltInToolSlots.TodoWrite;
    public string? Subject => null;

    public string? Validate()
    {
        if (Groups is null)
        {
            return "todo_write requires a 'groups' array.";
        }

        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            if (string.IsNullOrWhiteSpace(group.Title))
            {
                return $"todo_write group {i + 1} requires a non-empty 'title'.";
            }

            if (group.Todos is null)
            {
                return $"todo_write group {i + 1} requires a 'todos' array.";
            }

            for (var j = 0; j < group.Todos.Count; j++)
            {
                var item = group.Todos[j];
                if (string.IsNullOrWhiteSpace(item.Title))
                {
                    return $"todo_write group {i + 1} item {j + 1} requires a non-empty 'title'.";
                }

                if (item.Status is not null && item.Status is not ("pending" or "in_progress" or "done"))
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
        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            writer.WriteStartObject();
            writer.WriteString("title"u8, group.Title);
            writer.WriteStartArray("todos"u8);
            for (var j = 0; j < group.Todos.Count; j++)
            {
                var item = group.Todos[j];
                writer.WriteStartObject();
                writer.WriteString("title"u8, item.Title);
                if (item.Status is not null)
                {
                    writer.WriteString("status"u8, item.Status);
                }

                if (item.Note is not null)
                {
                    writer.WriteString("note"u8, item.Note);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}

public readonly record struct TodoPlanSummaryRequest : IScriptToolRequest
{
    public TodoPlanSummaryRequest(string summary)
    {
        Summary = summary;
    }

    public string Summary { get; init; }

    public static string ToolName => "todo_plan_summary";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPlanSummary;
    public string? Subject => null;

    public string? Validate() =>
        Summary is null ? "todo_plan_summary requires the 'summary' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("summary"u8, Summary);
}

public readonly record struct GitDiffRequest : IScriptToolRequest
{
    public GitDiffRequest(
        string? @base = null,
        string? to = null,
        string? commit = null,
        bool uncommitted = false,
        IReadOnlyList<string>? paths = null,
        bool statOnly = false
    )
    {
        Base = @base;
        To = to;
        Commit = commit;
        Uncommitted = uncommitted;
        Paths = paths;
        StatOnly = statOnly;
    }

    public string? Base { get; init; }
    public string? To { get; init; }
    public string? Commit { get; init; }
    public bool Uncommitted { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
    public bool StatOnly { get; init; }

    public static string ToolName => "git_diff";
    public static int BuiltInSlot => BuiltInToolSlots.GitDiff;
    public string? Subject => Paths is { Count: > 0 } ? Paths[0] : Commit ?? Base ?? To;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Base is not null)
        {
            writer.WriteString("base"u8, Base);
        }

        if (To is not null)
        {
            writer.WriteString("to"u8, To);
        }

        if (Commit is not null)
        {
            writer.WriteString("commit"u8, Commit);
        }

        if (Uncommitted)
        {
            writer.WriteBoolean("uncommitted"u8, true);
        }

        if (Paths is not null)
        {
            writer.WriteStartArray("paths"u8);
            for (var i = 0; i < Paths.Count; i++)
            {
                writer.WriteStringValue(Paths[i]);
            }

            writer.WriteEndArray();
        }

        if (StatOnly)
        {
            writer.WriteBoolean("statOnly"u8, true);
        }
    }
}

public readonly record struct GitCommitRequest : IScriptToolRequest
{
    public GitCommitRequest(string subject, string? body = null)
    {
        Subject = subject;
        Body = body;
    }

    public string Subject { get; init; }
    public string? Body { get; init; }

    public static string ToolName => "git_commit";
    public static int BuiltInSlot => BuiltInToolSlots.GitCommit;
    string? IScriptToolRequest.Subject => Subject;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Subject) ? "'subject' must be a non-empty string." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("subject"u8, Subject);
        if (Body is not null)
        {
            writer.WriteString("body"u8, Body);
        }
    }
}

public readonly record struct SessionReadRequest : IScriptToolRequest
{
    public SessionReadRequest(
        string? sessionID = null,
        string? messageID = null,
        string? direction = null,
        int? limit = null,
        bool full = false
    )
    {
        SessionID = sessionID;
        MessageID = messageID;
        Direction = direction;
        Limit = limit;
        Full = full;
    }

    public string? SessionID { get; init; }
    public string? MessageID { get; init; }
    public string? Direction { get; init; }
    public int? Limit { get; init; }
    public bool Full { get; init; }

    public static string ToolName => "session_read";
    public static int BuiltInSlot => BuiltInToolSlots.SessionRead;
    public string? Subject => SessionID ?? MessageID;

    public string? Validate()
    {
        if (Direction is not null && Direction is not ("around" or "before" or "after"))
        {
            return "session_read takes direction \"around\", \"before\" or \"after\".";
        }

        return RequestValidation.PositiveInt(Limit, "limit");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (SessionID is not null)
        {
            writer.WriteString("sessionID"u8, SessionID);
        }

        if (MessageID is not null)
        {
            writer.WriteString("messageID"u8, MessageID);
        }

        if (Direction is not null)
        {
            writer.WriteString("direction"u8, Direction);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (Full)
        {
            writer.WriteBoolean("full"u8, true);
        }
    }
}

public readonly record struct SessionSearchRequest : IScriptToolRequest
{
    public SessionSearchRequest(
        string? query = null,
        string? scope = null,
        string? sessionID = null,
        string? directory = null,
        bool? subagents = null,
        int? limit = null,
        int? offset = null
    )
    {
        Query = query;
        Scope = scope;
        SessionID = sessionID;
        Directory = directory;
        Subagents = subagents;
        Limit = limit;
        Offset = offset;
    }

    public string? Query { get; init; }
    public string? Scope { get; init; }
    public string? SessionID { get; init; }
    public string? Directory { get; init; }
    public bool? Subagents { get; init; }
    public int? Limit { get; init; }
    public int? Offset { get; init; }

    public static string ToolName => "session_search";
    public static int BuiltInSlot => BuiltInToolSlots.SessionSearch;
    public string? Subject => Query ?? SessionID;

    public string? Validate()
    {
        if (Scope is not null && Scope is not ("project" or "all"))
        {
            return "session_search takes scope \"project\" or \"all\".";
        }

        return RequestValidation.PositiveInt(Limit, "limit")
            ?? (Offset is < 0 ? "'offset' must be at least 0." : null);
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Query is not null)
        {
            writer.WriteString("query"u8, Query);
        }

        if (Scope is not null)
        {
            writer.WriteString("scope"u8, Scope);
        }

        if (SessionID is not null)
        {
            writer.WriteString("sessionID"u8, SessionID);
        }

        if (Directory is not null)
        {
            writer.WriteString("directory"u8, Directory);
        }

        if (Subagents.HasValue)
        {
            writer.WriteBoolean("subagents"u8, Subagents.Value);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }
    }
}

public readonly record struct SkillRequest : IScriptToolRequest
{
    public SkillRequest(string name)
    {
        Name = name;
    }

    public string Name { get; init; }

    public static string ToolName => "skill";
    public static int BuiltInSlot => BuiltInToolSlots.Skill;
    public string? Subject => Name;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Name) ? "'name' must not be empty." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("name"u8, Name);
}

public readonly record struct SpawnAgentRequest : IScriptToolRequest
{
    public SpawnAgentRequest(
        string kind,
        string task,
        string? resumeId = null,
        bool fresh = false,
        string? model = null,
        string? provider = null,
        string? thinking = null,
        SpawnReviewRequest? review = null
    )
    {
        Kind = kind;
        Task = task;
        ResumeId = resumeId;
        Fresh = fresh;
        Model = model;
        Provider = provider;
        Thinking = thinking;
        Review = review;
    }

    public string Kind { get; init; }
    public string Task { get; init; }
    public string? ResumeId { get; init; }
    public bool Fresh { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public string? Thinking { get; init; }
    public SpawnReviewRequest? Review { get; init; }

    public static string ToolName => "spawn_agent";
    public static int BuiltInSlot => BuiltInToolSlots.SpawnAgent;
    public string? Subject => Kind;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Kind) || string.IsNullOrWhiteSpace(Task))
        {
            return "spawn_agent requires a non-empty 'kind' and 'task'.";
        }

        if (Fresh && ResumeId is not null)
        {
            return "spawn_agent cannot combine 'fresh' with 'resumeId'.";
        }

        if ((Model is not null && string.IsNullOrWhiteSpace(Model))
            || (Provider is not null && string.IsNullOrWhiteSpace(Provider))
            || (Thinking is not null && string.IsNullOrWhiteSpace(Thinking)))
        {
            return "spawn_agent's 'model', 'provider' and 'thinking' must not be empty when given.";
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("kind"u8, Kind);
        writer.WriteString("task"u8, Task);
        if (ResumeId is not null)
        {
            writer.WriteString("resumeId"u8, ResumeId);
        }

        if (Fresh)
        {
            writer.WriteBoolean("fresh"u8, true);
        }

        if (Model is not null)
        {
            writer.WriteString("model"u8, Model);
        }

        if (Provider is not null)
        {
            writer.WriteString("provider"u8, Provider);
        }

        if (Thinking is not null)
        {
            writer.WriteString("thinking"u8, Thinking);
        }

        if (Review is { } r)
        {
            writer.WriteStartObject("review"u8);
            if (r.Base is not null)
            {
                writer.WriteString("base"u8, r.Base);
            }

            if (r.To is not null)
            {
                writer.WriteString("to"u8, r.To);
            }

            if (r.Commit is not null)
            {
                writer.WriteString("commit"u8, r.Commit);
            }

            if (r.Uncommitted)
            {
                writer.WriteBoolean("uncommitted"u8, true);
            }

            if (r.Steps is not null)
            {
                writer.WriteStartArray("steps"u8);
                for (var i = 0; i < r.Steps.Count; i++)
                {
                    writer.WriteStringValue(r.Steps[i]);
                }

                writer.WriteEndArray();
            }

            if (r.Paths is not null)
            {
                writer.WriteStartArray("paths"u8);
                for (var i = 0; i < r.Paths.Count; i++)
                {
                    writer.WriteStringValue(r.Paths[i]);
                }

                writer.WriteEndArray();
            }

            if (r.Focus is not null)
            {
                writer.WriteString("focus"u8, r.Focus);
            }

            if (r.StepId is not null)
            {
                writer.WriteString("stepId"u8, r.StepId);
            }

            writer.WriteEndObject();
        }
    }
}

public readonly record struct SubagentRequest : IScriptToolRequest
{
    public SubagentRequest(
        string action,
        string? agentId = null,
        string? instruction = null,
        string? reason = null
    )
    {
        Action = action;
        AgentId = agentId;
        Instruction = instruction;
        Reason = reason;
    }

    public string Action { get; init; }
    public string? AgentId { get; init; }
    public string? Instruction { get; init; }
    public string? Reason { get; init; }

    public static string ToolName => "subagent";
    public static int BuiltInSlot => BuiltInToolSlots.Subagent;
    public string? Subject => AgentId ?? Action;

    public string? Validate()
    {
        var normalized = Action?.Trim().ToLowerInvariant();
        if (normalized is not ("list" or "steer" or "follow_up" or "stop"))
        {
            return "subagent requires an 'action' string (list, steer, follow_up or stop).";
        }

        if (normalized != "list" && string.IsNullOrWhiteSpace(AgentId))
        {
            return "subagent requires a non-empty 'agentId'.";
        }

        if (normalized is "steer" or "follow_up" && string.IsNullOrWhiteSpace(Instruction))
        {
            return $"subagent requires a non-empty 'instruction' for action '{normalized}'.";
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, Action.Trim().ToLowerInvariant());
        if (AgentId is not null)
        {
            writer.WriteString("agentId"u8, AgentId);
        }

        if (Instruction is not null)
        {
            writer.WriteString("instruction"u8, Instruction);
        }

        if (Reason is not null)
        {
            writer.WriteString("reason"u8, Reason);
        }
    }
}

public readonly record struct MessageSessionRequest : IScriptToolRequest
{
    public MessageSessionRequest(string target, string message)
    {
        Target = target;
        Message = message;
    }

    public string Target { get; init; }
    public string Message { get; init; }

    public static string ToolName => "message_session";
    public static int BuiltInSlot => BuiltInToolSlots.MessageSession;
    public string? Subject => Target;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Target) || string.IsNullOrWhiteSpace(Message)
            ? "message_session needs both 'target' and 'message', as strings."
            : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("target"u8, Target);
        writer.WriteString("message"u8, Message);
    }
}

public readonly record struct CancelRequest : IScriptToolRequest
{
    public CancelRequest(IReadOnlyList<string> ids)
    {
        Ids = ids;
    }

    public IReadOnlyList<string> Ids { get; init; }

    public static string ToolName => "cancel";
    public static int BuiltInSlot => BuiltInToolSlots.Cancel;
    public string? Subject => Ids is { Count: > 0 } ? Ids[0] : null;

    public string? Validate()
    {
        if (Ids is null || Ids.Count == 0)
        {
            return "cancel requires a non-empty 'ids' array.";
        }

        for (var i = 0; i < Ids.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Ids[i]))
            {
                return "cancel 'ids' entries must be non-empty strings.";
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("ids"u8);
        for (var i = 0; i < Ids.Count; i++)
        {
            writer.WriteStringValue(Ids[i].Trim());
        }

        writer.WriteEndArray();
    }
}