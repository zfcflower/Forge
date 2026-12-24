namespace Forge.Abstractions;

/// <summary>
/// Each built-in tool's script request as an argument error prints it: the request type and its constructor, exactly as the
/// <c>codemode</c> skill lists them. The error text is composed in the main program, which holds no reference to
/// <c>Forge.ScriptRuntime</c> (only the script worker does), so the structure is stated here beside
/// <see cref="ScriptToolNaming"/>; <c>RequestReferenceTests</c> compares every row against the compiled request structs, so a
/// renamed or added parameter cannot leave the table behind. A request-constructor compile error looks its row up by request
/// type name (<see cref="OfRequestType"/>), so both errors print the same line.
/// </summary>
public static class ToolStructures
{
    private static readonly (string Tool, string Structure)[] Rows =
    [
        ("cancel", "CancelRequest(IReadOnlyList<string> ids)"),
        ("copy", "CopyRequest(string | string[] from, string to, bool overwrite = false)"),
        ("delete", "DeleteRequest(string | string[] path, bool recursive = false, bool includeIgnored = false)"),
        ("edit", "EditRequest(string path, string oldString, string newString, bool replaceAll = false)"),
        ("file_symbols", "FileSymbolsRequest(string path)"),
        ("find", "FindRequest(string? glob = null, string? path = null, int? depth = null, int? totalBytes = null, bool includeIgnored = false)"),
        ("find_definition", "FindDefinitionRequest(string path, int line, string symbol, int? column = null)"),
        ("find_references", "FindReferencesRequest(string path, int line, string symbol, int? column = null)"),
        ("find_symbol", "FindSymbolRequest(string query, string? language = null)"),
        ("git_branch", "GitBranchRequest(string operation, string? name = null, string? startPoint = null, string? upstream = null, bool force = false)"),
        ("git_commit", "GitCommitRequest(string subject, string? body = null)"),
        ("git_diff", "GitDiffRequest(string? @base = null, string? to = null, string? commit = null, bool uncommitted = false, IReadOnlyList<string>? paths = null, bool statOnly = false)"),
        ("git_fetch", "GitFetchRequest(string? remote = null)"),
        ("git_log", "GitLogRequest(string? revision = null, IReadOnlyList<string>? paths = null, bool patch = false, int? limit = null)"),
        ("git_status", "GitStatusRequest()"),
        ("git_sync", "GitSyncRequest(string operation, string? onto = null, string? remote = null, bool? setUpstream = null, bool forceWithLease = false, string? tag = null)"),
        ("grep", "GrepRequest(string pattern, string? path = null, string? glob = null, bool regex = false, bool? caseSensitive = null, int? context = null, int? limit = null, bool filesOnly = false, int? totalBytes = null, bool includeIgnored = false)"),
        ("ls", "LsRequest(string? path = null, int? totalBytes = null, bool includeIgnored = false)"),
        ("mcp_resource", "McpResourceRequest(string action, string? server = null, string? uri = null)"),
        ("message_session", "MessageSessionRequest(string target, string message)"),
        ("models", "ModelsRequest(string? provider = null, string? model = null)"),
        ("move", "MoveRequest(string | string[] from, string to, bool overwrite = false)"),
        ("patch", "PatchRequest(string patchText)"),
        ("read", "ReadRequest(string path, int? offset = null, int? limit = null, int? column = null)"),
        ("repo_map", "RepoMapRequest(string? path = null, int? depth = null)"),
        ("review_comment_resolve", "ReviewCommentResolveRequest(int commentId, string verdict, string? note = null)"),
        ("review_comments", "ReviewCommentsRequest(bool all = false)"),
        ("session_read", "SessionReadRequest(string? sessionID = null, string? messageID = null, string? direction = null, int? limit = null, bool full = false)"),
        ("session_search", "SessionSearchRequest(string? query = null, string? scope = null, string? sessionID = null, string? directory = null, bool? subagents = null, int? limit = null, int? offset = null)"),
        ("shell", "ShellRequest(string command, int? timeoutSeconds = null, string? workdir = null, bool background = false)"),
        ("skill", "SkillRequest(string name)"),
        ("spawn_agent", "SpawnAgentRequest(string kind, string task, string? resumeId = null, bool fresh = false, string? model = null, string? provider = null, string? thinking = null, SpawnReviewRequest? review = null)"),
        ("spec_edit", "SpecEditRequest(string action, string? id = null, string? path = null, string? type = null, string? title = null, string? status = null, string? parent = null, IReadOnlyList<string>? dependsOn = null, IReadOnlyList<string>? references = null, IReadOnlyList<string>? implements = null, IReadOnlyList<string>? tags = null, IReadOnlyDictionary<string, string>? set = null, IReadOnlyList<string>? remove = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? addList = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null)"),
        ("spec_get", "SpecGetRequest(string? id = null, string? path = null, string? section = null)"),
        ("spec_graph", "SpecGraphRequest(string id, string? direction = null, string? edge = null, int? depth = null)"),
        ("spec_search", "SpecSearchRequest(string? | string[]? query = null, string? pattern = null, bool? regex = null, bool? ignoreCase = null, string? type = null, string? tag = null, string? parent = null, string? dependsOn = null, int? limit = null, int? offset = null)"),
        ("spec_validate", "SpecValidateRequest()"),
        ("subagent", "SubagentRequest(string action, string? agentId = null, string? instruction = null, string? reason = null)"),
        ("symbol_info", "SymbolInfoRequest(string path, int line, string symbol, int? column = null)"),
        ("todo_add", "TodoAddRequest(string title, string? group = null, string? after = null, string? note = null)"),
        ("todo_list", "TodoListRequest(string? status = null, int? offset = null)"),
        ("todo_plan_summary", "TodoPlanSummaryRequest(string summary)"),
        ("todo_promote", "TodoPromoteRequest(string id, string? title = null)"),
        ("todo_remove", "TodoRemoveRequest(string id)"),
        ("todo_update", "TodoUpdateRequest(string id, string? status = null, string? title = null, string? note = null, string? summary = null, string? verification = null, string? commitSubject = null)"),
        ("todo_write", "TodoWriteRequest(IReadOnlyList<TodoWriteGroupRequest> groups)"),
        ("verify_specs", "VerifySpecsRequest(string? action = null, IReadOnlyList<string>? rules = null, string? seed = null)"),
        ("web_fetch", "WebFetchRequest(string url, int? maxBytes = null)"),
        ("web_search", "WebSearchRequest(string query, int? limit = null)"),
        ("write", "WriteRequest(string path, string content, bool append = false)"),
    ];

    private static readonly Dictionary<string, string> ByTool = Index(static row => row.Tool);

    private static readonly Dictionary<string, string> ByRequestType = Index(static row => RequestTypeOf(row.Structure));

    /// <summary>
    /// The request structure of <paramref name="toolName"/>, or null for a tool with no typed request (an MCP or plugin
    /// tool, whose arguments come from its own schema).
    /// </summary>
    public static string? Of(string toolName) =>
        ByTool.TryGetValue(toolName, out var structure) ? structure : null;

    /// <summary>
    /// The request structure of the request type <paramref name="requestTypeName"/> (e.g. <c>GrepRequest</c>), or null for a
    /// type no built-in request carries — a script's own type of that name included.
    /// </summary>
    public static string? OfRequestType(string requestTypeName) =>
        ByRequestType.TryGetValue(requestTypeName, out var structure) ? structure : null;

    private static Dictionary<string, string> Index(Func<(string Tool, string Structure), string> key)
    {
        var index = new Dictionary<string, string>(Rows.Length, StringComparer.Ordinal);
        foreach (var row in Rows)
        {
            index[key(row)] = row.Structure;
        }

        return index;
    }

    /// <summary>The type name a structure row begins with, e.g. <c>GrepRequest</c>.</summary>
    private static string RequestTypeOf(string structure)
    {
        var open = structure.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? structure : structure[..open];
    }
}
