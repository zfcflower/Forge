using System.Text.Json;

namespace Forge.Abstractions;

public enum ToolSideEffect { ReadOnly, Write, Execute }

/// <summary>
/// Who owns the execution of a tool call. <see cref="Agent"/> is a call Forge's own loop runs: it looks the tool up in the
/// registry, evaluates the approval policy and invokes it. <see cref="ProviderOwned"/> is a call a loop-owning provider
/// (ACP) reported from its own agent: the registry and the policy are not consulted by the loop, the external tool bridge
/// waits for the result the agent reports, and the source-keyed rules (directory grants, approval, tree snapshot) read
/// this marker rather than the tool's name - an ACP agent's tool names are its own.
/// </summary>
public enum ToolCallSource { Agent, ProviderOwned }

public sealed record ToolCall(string Id, string Name, string ArgumentsJson)
{
    /// <summary>Who owns this call's execution; <see cref="ToolCallSource.Agent"/> unless a loop-owning provider made it.</summary>
    public ToolCallSource Source { get; init; }
}

/// <summary>
/// What a tool returns: text, images and files in order. A text-only tool writes <c>new ToolResult("text")</c>; <see cref="Content"/> is
/// the flattened text for every consumer that reads text (an image shows as its placeholder, never as base64). Only
/// <see cref="TextBlock"/>, <see cref="ImageBlock"/> and <see cref="FileBlock"/> are allowed in <paramref name="Blocks"/>, and the list is treated as immutable once passed in.
/// </summary>
public sealed record ToolResult(IReadOnlyList<ContentBlock> Blocks, bool IsError = false)
{
    public ToolResult(string Content, bool IsError = false)
        : this([new TextBlock(Content)], IsError)
    {
    }

    private readonly IReadOnlyList<ContentBlock> blocks = ToolResultBlocks.Validate(Blocks);

    /// <summary>Text, image and file blocks only; a <c>with</c> expression is validated too.</summary>
    public IReadOnlyList<ContentBlock> Blocks
    {
        get => blocks;
        init => blocks = ToolResultBlocks.Validate(value);
    }

    /// <summary>The flattened text of <see cref="Blocks"/>; see <see cref="ToolResultBlocks.Flatten"/>.</summary>
    public string Content => ToolResultBlocks.Flatten(Blocks);

    /// <summary>The tool's own words, without a placeholder for its images; see <see cref="ToolResultBlocks.TextOnly"/>.</summary>
    public string Text => ToolResultBlocks.TextOnly(Blocks);

    /// <summary>
    /// Harness-written notes about the call itself - a script's call ledger, the files a command changed - carried outside the
    /// tool's text so the loop's spill leaves them whole: they describe what happened, which a preview cut may not drop. The
    /// loop appends them after the tool's own text (and after a spill receipt); null when the harness has nothing to add.
    /// </summary>
    public string? Footer { get; init; }

    /// <summary>
    /// True when the tool already applied the inline output budget or owns a retrieval strategy for its result (paging,
    /// narrowing, or a retained full-output file named in its own note). Mirrors OpenCode's <c>metadata.truncated</c>:
    /// the loop skips its generic head+tail spill for this result, so a shaped view is never cut or saved twice. Only a
    /// tool that guarantees its result is bounded, or whose result carries its own complete-output path, may set it.
    /// </summary>
    public bool SelfBounded { get; init; }

    /// <summary>Whether the result carries a picture, without building a list of them.</summary>
    public bool HasImages => ToolResultBlocks.HasImage(Blocks);

    /// <summary>
    /// Active execution time reported by tools whose wall clock includes user waiting time (such as <c>ask_user</c>).
    /// Null for ordinary tools, whose duration is measured from start to finish events.
    /// </summary>
    public TimeSpan? RunElapsed { get; init; }

    public bool Equals(ToolResult? other) =>
        other is not null && IsError == other.IsError && ToolResultBlocks.SequenceEqual(Blocks, other.Blocks);

    public override int GetHashCode() => HashCode.Combine(IsError, ToolResultBlocks.Hash(Blocks));
}

/// <summary>Execution context handed to every tool; the workspace root bounds file access.</summary>
public sealed record ToolContext(string SessionId, string WorkingDirectory, int AgentDepth = 0)
{
    /// <summary>The main session whose tab owns this agent tree, when different from <see cref="SessionId"/>.</summary>
    public string? OwnerSessionId { get; init; }

    /// <summary>Starts a background tool job; null where background work is unavailable (e.g. nested script calls).</summary>
    public IBackgroundJobSink? BackgroundJobs { get; init; }

    /// <summary>
    /// Completes when new user/automation input has been queued for the running agent, so a blocking tool such as <c>wait</c>
    /// can return early and let the loop deliver that input at its next boundary. Null outside an agent loop.
    /// </summary>
    public Func<CancellationToken, Task>? WaitForInput { get; init; }
    /// <summary>The calling agent instance's id; null when the caller is not an agent loop (a script, a plugin bridge).</summary>
    public string? AgentId { get; init; }

    /// <summary>The calling agent's display name (its definition name, e.g. "main", "scout"); null like <see cref="AgentId"/>.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// The seq the store gave the assistant message that carries this call; 0 when there is none (a host without a store, or a
    /// call a seam drives directly, with no message of its own). A tool that leaves a later reader something to look up - the
    /// dispatch a receipt answers, say - records this seq and prints the <c>session_read</c> call it feeds, so the reader gets the
    /// whole message back instead of a shortened copy of it.
    /// </summary>
    public long MessageSeq { get; init; }

    /// <summary>
    /// Where a long-running tool reports what it is doing: each call carries the <em>latest tail</em> of its live output (a
    /// snapshot, not a delta, so a listener may drop calls without losing state). Bounded by the producer, throttled by the
    /// producer, callable from any thread. Null when nobody watches; a tool must not require it.
    /// </summary>
    public Action<string>? Progress { get; init; }

    /// <summary>
    /// The tools the calling agent actually holds (its permissions after the user's switches), as of the start of the tool batch; null when the caller
    /// is not an agent loop. A tool that must not become a back door around another tool's ownership (<c>shell</c> and git)
    /// asks this instead of guessing from the agent's role.
    /// </summary>
    public IToolRegistry? Tools { get; init; }

    /// <summary>
    /// Hands the caller's parallelism slot back while a tool waits on something it does not control (another agent's
    /// command in the same workspace); disposing the result takes the slot back (with the turn's own token, whatever token is passed in). Null when the caller has no slot.
    /// </summary>
    public Func<CancellationToken, IAsyncDisposable>? YieldSlot { get; init; }

    /// <summary>
    /// The calling agent's file-version ledger, which <c>write</c> consults before overwriting an existing file: no record
    /// means it never read the file, a stale record means someone changed it since. Null when the caller is not an agent loop
    /// (a script, a plugin bridge) - tools must then not check.
    /// </summary>
    public IFileVersionLedger? FileVersions { get; init; }

    /// <summary>
    /// This session's own temporary folder inside the workspace
    /// (<c>Abstractions.WorkspaceLayout.SessionScratchPath</c>). <c>shell</c> points the child's <c>TMPDIR</c>/<c>TMP</c>/
    /// <c>TEMP</c> at it, so a compiler, a package manager or <c>mktemp</c> writes somewhere the agent can read and the
    /// session's release can delete, instead of the OS temp folder the write tools refuse to name. Null when the caller has no
    /// session of its own (a script's nested call, a bridge): the child then inherits the ambient temp folder.
    /// </summary>
    public string? ScratchDirectory { get; init; }

    /// <summary>
    /// The loop's retained tool-output store, so a tool that owns its output shaping (shell) can stream its complete output
    /// to the same OpenCode-style <c>tool-output</c> location the loop uses. Null outside a loop (direct tool calls in tests,
    /// bridges): the tool falls back to its session scratch folder or reports the save failure in its bounded view.
    /// </summary>
    public IToolOutputStore? ToolOutputs { get; init; }

    /// <summary>
    /// The inline output budget of the loop invoking this call. A tool that shapes its own answer (read, grep, find, ls, shell,
    /// code-intelligence, git_diff) uses this exact bound and marks its result <see cref="ToolResult.SelfBounded"/>, so the
    /// tools and the loop can never disagree about how large an answer may be. Null outside an agent loop, where a tool
    /// falls back to <c>ToolOptions.ReadMaxBytes</c>.
    /// </summary>
    public OutputBudget? Budget { get; init; }

    /// <summary>
    /// Whether this call belongs to a turn that answers another session's receipt. Such a turn still declares
    /// <c>message_session</c> - dropping it would rewrite the tools block and the cached prefix - so the tool itself refuses
    /// here instead: a receipt is answered, never delivered further back, which is what keeps two sessions from ping-ponging.
    /// </summary>
    public bool ReceiptTurn { get; init; }

    /// <summary>
    /// The sessions whose receipts this turn already took off its inbox; null when it took none. A receipt folded into a
    /// running turn is answered by that turn, so delivering straight back to the same session would let two sessions
    /// ping-pong with nobody reading in between: <c>message_session</c> refuses that one target and leaves every other
    /// session deliverable. <see cref="ReceiptTurn"/> still refuses the whole turn a receipt started.
    /// </summary>
    public IReadOnlySet<string>? AnsweredSessionIds { get; init; }

    /// <summary>
    /// Set on the one call the user allowed across the workspace boundary: the file and shell tools then resolve their paths
    /// outside the workspace instead of refusing them. Never set for a call that stayed inside - their own containment check
    /// is the second gate behind the approval policy, so a policy the caller forgot still cannot write outside.
    /// </summary>
    public bool OutOfWorkspaceAllowed { get; init; }

    /// <summary>
    /// Told about every tool call a script made under this call (<c>run_code</c>'s inner calls), once that call has ended,
    /// from whichever thread answered it. The agent loop listens so a script's reads and edits count as the turn's own
    /// evidence; null when nobody listens.
    /// </summary>
    public Action<InnerToolCall>? InnerCalls { get; init; }
}

/// <summary>How one inner call of a script ended, as the main program decided it.</summary>
public enum InnerCallOutcome
{
    /// <summary>The tool ran and answered without an error.</summary>
    Ok,

    /// <summary>The tool ran and answered with an error, or threw.</summary>
    Failed,

    /// <summary>The approval path denied it; the tool never ran.</summary>
    Denied,

    /// <summary>The main program refused it before approval (unknown, not held, or the run had ended); the tool never ran.</summary>
    Refused,
}

/// <summary>One tool call a <c>run_code</c> script made: what it asked for, how it ended and the text it answered with
/// (bounded like every inner result).</summary>
public sealed record InnerToolCall(string Name, string ArgumentsJson, InnerCallOutcome Outcome, string Content);

/// <summary>
/// One file's identity, as cheaply as the filesystem can tell it. <paramref name="LastWriteTicks"/> is
/// <c>FileInfo.LastWriteTimeUtc.Ticks</c> (UTC) — mixing local time in makes every read/write comparison mismatch and the
/// overwrite check refuse or miss files wholesale (same convention as the spec-graph's spec cache).
/// </summary>
public readonly record struct FileVersion(long Length, long LastWriteTicks)
{
    /// <summary>
    /// Whether the agent has read this file's lines from the first to the last one. A whole-file overwrite needs this: a page
    /// read out of a 9,000-line file says what lines 100–200 hold and nothing about the other 8,800, so replacing all of it
    /// with the page's text is a loss nobody asked for.
    /// </summary>
    public bool Complete { get; init; }

    /// <summary>
    /// XxHash64 of the file's raw bytes as the read that produced this record delivered them (the whole file whenever the read
    /// ran to its end), or 0 when this record's hash is unknown: a record made by <c>edit</c>, <c>copy</c>, <c>move</c> or by
    /// the successful write itself never read the bytes back, so only the identity above can speak for it.
    /// <para>It is consulted only when the identity above already differs, to tell "somebody touched the file" from
    /// "somebody changed it": <c>git checkout</c> of the same bytes, <c>cp -p</c>, an editor re-saving, a rebuild writing an
    /// identical file all move the timestamp and change nothing. Not a security boundary - whoever can change the bytes can
    /// change the timestamp - so a non-cryptographic hash is the right cost.</para>
    /// </summary>
    public ulong ContentHash { get; init; }

    /// <summary>
    /// The line an answer was cut inside, and the column that continues it; 0/0 when the last read of this file was not cut.
    /// It lives in the record because the tool has to know whether a read that starts inside a line is the continuation it
    /// itself handed out: a whole-file overwrite may count that line only when the prefix was delivered by the answer that
    /// named this column. The next read replaces the record, so the marker survives exactly one call.
    /// </summary>
    public int CutLine { get; init; }

    /// <summary>See <see cref="CutLine"/>: the column the answer said to continue at, 0 when nothing was cut.</summary>
    public int CutColumn { get; init; }

    /// <summary>The same file's identity regardless of how much of it was read.</summary>
    public bool SameFileAs(FileVersion other) =>
        Length == other.Length && LastWriteTicks == other.LastWriteTicks;
}

/// <summary>
/// The file versions one agent has seen: <c>read</c> records, <c>write</c> compares before overwriting and records after a
/// successful write, <c>edit</c>/<c>append</c> record only when the pre-edit state still matched. Implemented per agent
/// instance, not per session id - a rebuilt agent has not seen what its predecessor read. Thread-safe; callers pass a path
/// already normalized by <c>WorkspacePath.Normalize</c>. Null in <see cref="ToolContext.FileVersions"/> means "do not check".
/// </summary>
public interface IFileVersionLedger
{
    /// <summary>Whether this agent has a record for <paramref name="path"/>; false when it never read the file.</summary>
    bool TryGet(string path, out FileVersion version);

    /// <summary>
    /// Records the file's identity while keeping the coverage already accumulated (an <c>edit</c>, which changes a span and
    /// leaves the rest of the file exactly as the agent last saw it, whole or not).
    /// </summary>
    void Record(string path, FileVersion version);

    /// <summary>Records a file this agent itself wrote whole: its lines are all known because it supplied them.</summary>
    void RecordWrite(string path, FileVersion version);

    /// <summary>
    /// Records a read of lines <paramref name="first"/>–<paramref name="last"/> (1-based) and, when the window reached the end
    /// of the file, closes the coverage behind it. Called before the text is handed back.
    /// </summary>
    void RecordRead(string path, FileVersion version, int first, int last, bool reachedEnd);

    /// <summary>
    /// The 1-based line ranges of <paramref name="path"/> this agent has not read, in order; empty when it has read the whole
    /// file (or has no record at all). An open-ended range has <see cref="int.MaxValue"/> as its last line.
    /// </summary>
    IReadOnlyList<(int First, int Last)> UnreadLines(string path);

    /// <summary>Drops the record (the file is gone: deleted, or moved away).</summary>
    void Forget(string path);
}

/// <summary>Where a tool comes from. Declared by whoever registers the tool, never reported by the tool itself.</summary>
public enum ToolOrigin
{
    /// <summary>Ships with Forge (Core or App). The user may switch it off in settings.</summary>
    BuiltIn,

    /// <summary>A plugin tool declared by an installed extension; switched on and off per plugin.</summary>
    Extension,

    /// <summary>A tool of an MCP server; switched on and off per server.</summary>
    Mcp,
}

/// <summary>
/// Catalog entry for one tool. <paramref name="Group"/> is one of <see cref="ToolGroups"/> for a built-in tool and the
/// plugin or server name otherwise; <paramref name="Source"/> names the plugin or MCP server (null for a built-in tool).
/// <paramref name="CanDisable"/> is false only for a built-in tool another feature cannot run without.
/// </summary>
public sealed record ToolDescriptor(
    string Name,
    ToolOrigin Origin,
    string Group,
    string? Source = null,
    bool CanDisable = true);

/// <summary>Groups of built-in tools, used to lay out the settings page.</summary>
public static class ToolGroups
{
    public const string Files = "files";
    public const string Git = "git";
    public const string Web = "web";
    public const string Session = "session";
    public const string Agents = "agents";
    public const string Retrieval = "retrieval";
    public const string Extensions = "extensions";
}

/// <summary>
/// The five code-intelligence tools' names, in the order they are offered: what a file declares, where a name is declared,
/// what a place is (its type and signature), where that place comes from, and who else uses it. One list because three
/// readers must agree — the built-in agent permissions (<c>Forge.Core.Prompts.BuiltInAgents</c>), the <c>tools</c> page that
/// has to show a switch for each (<c>ToolCatalog</c>), and the factory that builds them — and a stale copy in any of them
/// would drop a tool from one reader only.
/// </summary>
public static class CodeToolNames
{
    public const string FileOutline = "file_outline";
    public const string FindSymbol = "find_symbol";
    public const string Hover = "hover";
    public const string GotoDefinition = "goto_definition";
    public const string FindReferences = "find_references";

    public static IReadOnlyList<string> All { get; } = [FileOutline, FindSymbol, Hover, GotoDefinition, FindReferences];
}

public interface ITool
{
    ToolDefinition Definition { get; }
    ToolSideEffect SideEffect { get; }
    ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct);
}

/// <summary>
/// A tool whose call is a no-op the second time it is made in the same turn with the same meaning. A turn's request carries
/// the same instruction every time it is sent, so a model that has already answered it can send the same call again on the next
/// request; for a tool that starts work elsewhere (a delivery) that repeat is a second execution, not a retry. The loop answers
/// such a call from the first one's result and does not run it again; a different argument still runs, and the next turn starts
/// clean.
/// <para><see cref="RepeatKey"/> is what "the same" means: the default is the argument JSON byte for byte, and a tool whose
/// arguments can be spelled in more than one way (key order, whitespace, escapes) overrides it with the meaning it actually acts
/// on - otherwise a model that re-emits the same intent reformatted delivers the same message twice.</para>
/// </summary>
public interface ITurnRepeatableTool : ITool
{
    /// <summary>One key per meaning: two calls of this turn with equal keys are one call. Must be stable for equal meaning.</summary>
    string RepeatKey(ToolCall call) => call.ArgumentsJson;
}

public interface IToolRegistry
{
    IReadOnlyList<ITool> Tools { get; }
    bool TryGet(string name, out ITool tool);
}

/// <summary>
/// Whether one call's paths all stay inside the session's workspace. It is the boundary the approval policy answers on: a
/// read-only call is always allowed, a write or an execution inside the workspace needs no card, and one that names a path
/// outside asks the user once.
/// </summary>
public enum ToolCallScope { InsideWorkspace, OutsideWorkspace }

/// <summary>
/// A tool whose approval side effect depends on the arguments of the call: a checklist that reads or writes, a command line
/// that only reads. Every approval path asks it per call (the agent loop and a script's inner calls alike), so a call is never
/// judged by the tool's broadest effect when its own is narrower.
/// </summary>
public interface IToolSideEffectResolver
{
    ToolSideEffect Resolve(ToolCall call);

    /// <summary>The side effect of one call: the tool's own answer for it, or its declared side effect.</summary>
    static ToolSideEffect Of(ITool tool, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool is IToolSideEffectResolver resolver ? resolver.Resolve(call) : tool.SideEffect;
    }
}

/// <summary>
/// A tool that must always be confirmed for some of its calls, whatever the approval policy would decide. It exists for the
/// one tool that merged two intents behind an <c>action</c> argument: removing an extension for good is the only extension
/// change that asks, and a name-keyed rule can no longer say that once <c>disable</c> and <c>delete</c> are one name. The
/// answer is per call, read before the policy, and it can only make the call ask - never allow it.
/// </summary>
public interface IToolCallConfirmation
{
    /// <summary>Whether this call must be confirmed even where the policy would allow it. Must not throw.</summary>
    bool RequiresConfirmation(ToolCall call);

    /// <summary>The tool's own answer for one call, or false for a tool that never forces a confirmation.</summary>
    static bool Of(ITool tool, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool is IToolCallConfirmation confirmation && confirmation.RequiresConfirmation(call);
    }
}

/// <summary>
/// A tool that refuses a call outright, before any approval card: the answer is the text the call would give if it ran, and
/// no confirmation changes it. The five file writers refuse a target inside the OS temp folder for that reason - it is a
/// place whose content the user never sees - so asking first wastes a click on a call that is going to fail anyway.
/// </summary>
public interface IToolCallRefusal
{
    /// <summary>
    /// The refusal text for this call, or null when the call may proceed (including when its arguments cannot be read: a
    /// malformed call is the tool's own error, shown by the tool, not a refusal).
    /// </summary>
    string? RefusalOf(ToolCall call, ToolContext context);
}

/// <summary>
/// A tool that can say, before it runs, whether this call would touch a path outside the session's workspace. Implemented by
/// the file and shell tools (<c>Forge.IO</c>), which resolve exactly the paths they later execute; every other tool falls back
/// to <see cref="ToolScopes.Of"/>'s argument scan, which is a best effort at path-shaped arguments and no guess at behaviour.
/// </summary>
public interface IToolCallScope
{
    /// <summary>
    /// The scope of one call. Must not throw and must not touch the disk more than resolving the paths costs: an argument it
    /// cannot read is <see cref="ToolCallScope.OutsideWorkspace"/>, so the user is asked rather than silently skipped.
    /// </summary>
    ToolCallScope ScopeOf(ToolCall call, string workingDirectory);
}

/// <summary>
/// How one call's scope is answered: the tool's own resolution when it has one, otherwise a scan of the arguments for path-shaped
/// values — the only reading available for a plugin or MCP tool, whose arguments are all the main program knows about it.
/// </summary>
public static class ToolScopes
{
    /// <summary>
    /// Key words that mark a string as a path, matched as the start of a key's word: <c>paths</c>, <c>file_path</c>,
    /// <c>filePath</c> and <c>dirname</c> count, <c>profile</c> does not.
    /// </summary>
    private static readonly string[] PathKeyWords =
    [
        "path", "file", "dir", "folder", "cwd", "workdir", "root", "target", "source", "src", "dest", "dst", "input", "output",
    ];

    /// <summary>What a command line is cut on to get fragments that can stand alone as paths.</summary>
    private static readonly char[] ShellSeparators =
    [
        ' ', '\t', '\r', '\n', '"', '\'', '(', ')', ',', ';', '|', '&', '{', '}', '<', '>',
    ];

    /// <summary>
    /// Every piece of a command line that can stand alone as a path: the words, whatever a quote, bracket or comma sets apart (an
    /// interpreter payload such as <c>python -c "open('/etc/x','w')"</c>), the right-hand side of an assignment
    /// (<c>OUT=/tmp/x tool</c>, whose left side the analyzer drops) and the tail glued to a switch (<c>-I/abs/include</c>,
    /// <c>--output=/tmp/x</c>). Still a guard rail, not a shell: a value a variable or a script file supplies is not seen.
    /// </summary>
    public static void AddShellFragments(string command, List<string> into)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(into);
        foreach (var word in command.Split(ShellSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            AddWord(word, into);
            if (word.IndexOf('=') < 0)
            {
                continue;
            }

            foreach (var part in word.Split('='))
            {
                if (part.Length > 0)
                {
                    AddWord(part, into);
                }
            }
        }
    }

    /// <summary>
    /// One word, plus the path glued to a switch in it (<c>-I/abs/include</c>, <c>/log:C:\x</c>), each kept only when it can
    /// name a place (<see cref="MayBePath"/>). <c>/dev/null</c> is the one device every shell redirects to, on any platform,
    /// and touches nothing.
    /// </summary>
    private static void AddWord(string word, List<string> into)
    {
        if (MayBePath(word) && !word.Equals("/dev/null", StringComparison.Ordinal))
        {
            into.Add(word);
        }

        var separator = word.IndexOfAny(['/', '\\'], word[0] == '/' ? 1 : 0);
        if (word[0] is '-' or '/' && separator >= 0 && MayBePath(word[separator..]))
        {
            into.Add(word[separator..]);
        }
    }

    /// <summary>
    /// Whether a fragment of a command line can name a place. A fragment with no letter or digit cannot (a comment marker such
    /// as <c>//</c> or <c>/*</c> in a script's text, an operator). On Windows a fragment that starts with one <c>/</c> or
    /// <c>\</c> and no drive is read by the platform as the current drive's root, which a command practically never means:
    /// there it is a switch (<c>cmd /c</c>, <c>dotnet build /p:X=1</c>) or a regular expression (<c>\s+</c>, <c>\r?\n</c>), so it
    /// counts only when it reads like a real path - two or more segments of plain path characters (<c>/tmp/out</c>,
    /// <c>\Users\me\x</c>). A share (<c>\\host\x</c>) and every other fragment are judged as written.
    /// </summary>
    private static bool MayBePath(string fragment)
    {
        if (!fragment.Any(char.IsLetterOrDigit))
        {
            return false;
        }

        if (!OperatingSystem.IsWindows() || fragment.Length < 2 || fragment[0] is not ('/' or '\\') || fragment[1] is '/' or '\\')
        {
            return true;
        }

        var segments = fragment.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && segments.All(static segment =>
            segment.All(static character => char.IsLetterOrDigit(character) || character is '.' or '_' or '-' or '~' or '*'));
    }

    /// <summary>
    /// The strings of a call's arguments that name a place outside the workspace, whatever their key: each string whole plus its
    /// shell fragments, with a leading <c>~</c> already expanded (a grant must store a path that can be compared with the next
    /// call). Reading more than a tool's own scope check does can only add paths, so a grant built from this list covers a call
    /// only when it covers everything the check could have seen. Empty when the arguments are not JSON.
    /// </summary>
    public static IReadOnlyList<string> OutsidePaths(string? argumentsJson, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return [];
        }

        using (document)
        {
            var found = new List<string>();
            CollectOutside(document.RootElement, workingDirectory, found);
            return found.Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    private static void CollectOutside(JsonElement element, string workingDirectory, List<string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (element.GetString() is not { Length: > 0 } text)
                {
                    break;
                }

                var candidates = new List<string> { text };
                AddShellFragments(text, candidates);
                into.AddRange(candidates
                    .Where(candidate => NamesOutside(candidate, workingDirectory))
                    .Select(candidate => HomePath.ExpandOrSelf(candidate).Trim()));
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectOutside(item, workingDirectory, into);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectOutside(property.Value, workingDirectory, into);
                }

                break;
        }
    }

    public static ToolCallScope Of(ITool tool, ToolCall call, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);
        if (tool is IToolCallScope scope)
        {
            try
            {
                return scope.ScopeOf(call, workingDirectory);
            }
            catch (Exception)
            {
                return ToolCallScope.OutsideWorkspace;
            }
        }

        return ScanArguments(call.ArgumentsJson, workingDirectory);
    }

    /// <summary>
    /// True when the path is the root itself or below it, compared the way the platform compares paths (no volume probing:
    /// macOS' case-insensitive default therefore counts a differently-cased spelling as outside, which asks instead of allowing).
    /// </summary>
    public static bool IsWithin(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string full;
        string fullRoot;
        try
        {
            full = Trim(Path.GetFullPath(path));
            fullRoot = Trim(Path.GetFullPath(root));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(full, fullRoot, comparison)
               || full.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison)
               || full.StartsWith(fullRoot + Path.AltDirectorySeparatorChar, comparison);
    }

    private static ToolCallScope ScanArguments(string json, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ToolCallScope.InsideWorkspace;
        }

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return ToolCallScope.OutsideWorkspace;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return ToolCallScope.OutsideWorkspace;
        }

        using (document)
        {
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? Scan(document.RootElement, workingDirectory)
                : ToolCallScope.OutsideWorkspace;
        }
    }

    private static ToolCallScope Scan(JsonElement element, string workingDirectory)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var scope = LooksLikePathKey(property.Name)
                        ? ScanValue(property.Value, workingDirectory)
                        : Scan(property.Value, workingDirectory);
                    if (scope == ToolCallScope.OutsideWorkspace)
                    {
                        return scope;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (Scan(item, workingDirectory) == ToolCallScope.OutsideWorkspace)
                    {
                        return ToolCallScope.OutsideWorkspace;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            default:
                return ToolCallScope.InsideWorkspace;
        }
    }

    /// <summary>One path-shaped value: a string, or an array of them; anything else is inspected as plain JSON.</summary>
    private static ToolCallScope ScanValue(JsonElement value, string workingDirectory)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return NamesOutside(value.GetString(), workingDirectory) ? ToolCallScope.OutsideWorkspace : ToolCallScope.InsideWorkspace;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        ? NamesOutside(item.GetString(), workingDirectory)
                        : Scan(item, workingDirectory) == ToolCallScope.OutsideWorkspace)
                    {
                        return ToolCallScope.OutsideWorkspace;
                    }
                }

                return ToolCallScope.InsideWorkspace;
            default:
                return Scan(value, workingDirectory);
        }
    }

    /// <summary>
    /// True when a path argument can only mean something outside the workspace: home-relative (<c>~</c> is expanded through
    /// <see cref="HomePath"/>; a form it refuses counts as outside, so the user is asked rather than silently skipped), or rooted
    /// or escaping upwards by a <c>..</c> segment and resolving outside, or a path the platform refuses to parse. The test is
    /// lexical - it reads no directory - so a plain relative name is inside; a link inside the workspace that points outside is left
    /// to the tool's own containment check, which then answers with an error rather than a card.
    /// </summary>
    public static bool NamesOutside(string? value, string workingDirectory)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed[0] == '~')
        {
            try
            {
                trimmed = HomePath.Expand(trimmed);
            }
            catch (ArgumentException)
            {
                // `~user` or a host without a home directory: the caller can only tell the user why after asking.
                return true;
            }
        }

        var rooted = Path.IsPathRooted(trimmed);
        if (!rooted && !HasParentSegment(trimmed))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(rooted ? trimmed : Path.Combine(workingDirectory, trimmed));
            return !IsWithin(full, workingDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static bool HasParentSegment(string value)
    {
        var span = value.AsSpan();
        var start = 0;
        for (var index = 0; index <= span.Length; index++)
        {
            if (index < span.Length && span[index] is not ('/' or '\\'))
            {
                continue;
            }

            if (index - start == 2 && span[start] == '.' && span[start + 1] == '.')
            {
                return true;
            }

            start = index + 1;
        }

        return false;
    }

    /// <summary>True when a property name has a path word among its parts (<c>file_path</c>, <c>filePath</c>, <c>target</c>).</summary>
    private static bool LooksLikePathKey(string name)
    {
        var start = 0;
        for (var index = 0; index <= name.Length; index++)
        {
            var boundary = index == name.Length
                           || name[index] is '_' or '-' or '.'
                           || (index > start && char.IsUpper(name[index]));
            if (!boundary)
            {
                continue;
            }

            if (index - start > 0 && StartsWithPathWord(name.AsSpan(start, index - start)))
            {
                return true;
            }

            start = index;
            if (index < name.Length && name[index] is '_' or '-' or '.')
            {
                start = index + 1;
            }
        }

        return false;
    }

    private static bool StartsWithPathWord(ReadOnlySpan<char> word)
    {
        foreach (var key in PathKeyWords)
        {
            if (word.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Trim(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

public enum ApprovalMode { Allow, Ask, Deny }
public enum ApprovalDecision { Allow, Deny }

/// <summary>
/// The user's global tool permission setting (<c>settings.json</c> <c>preferences.toolsPermission</c>), read on every evaluation
/// so a change reaches the next call of every session.
/// </summary>
public enum ToolPermissionMode
{
    /// <summary>Writes and executions are free inside the session's workspace; one that names a path outside asks once.</summary>
    Workspace,

    /// <summary>Every call runs without a card. Plugin approvals and deletion confirmations are not tool permissions and still ask.</summary>
    All,
}

/// <summary>
/// One approval ask. <paramref name="Scope"/> is that call's boundary, answered by <see cref="ToolScopes.Of"/> before the
/// policy runs; it has no default so a caller cannot forget it and get a silent allow - a call whose arguments name no path but
/// whose reach is known to be the app's own state (a plugin command, say) says <see cref="ToolCallScope.InsideWorkspace"/> out
/// loud, next to the reason. The policy allows a call inside the workspace and asks about one outside, and only an allowed
/// outside call carries <see cref="ToolContext.OutOfWorkspaceAllowed"/> into the tool.
/// </summary>
public sealed record ApprovalRequest(
    string ToolName,
    string ArgumentsJson,
    ToolSideEffect SideEffect,
    string WorkingDirectory,
    ToolCallScope Scope)
{
    /// <summary>
    /// Who owns the call this request is about. A provider-owned request (an ACP agent's action) never offers a directory
    /// grant - the arguments are another agent's own tool input and do not bound what it reaches.
    /// </summary>
    public ToolCallSource Source { get; init; }
}

/// <summary>Pure policy evaluation; configurable per tool/directory in settings.</summary>
public interface IApprovalPolicy
{
    ApprovalMode Evaluate(ApprovalRequest request);
}

/// <summary>Interactive side of approval; implemented by the UI layer.</summary>
public interface IApprovalHandler
{
    ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct);
}

/// <summary>
/// The one approval path a loop-owning provider's bridge calls: the agent loop binds it around <see cref="IApprovalPolicy.Evaluate"/>
/// and the gated <c>IsApprovedAsync</c> (one card per tree, refusal once the host is released), so a permission request is judged
/// by the same policy and the same card a <c>write</c> or <c>shell</c> call goes through, and the loop branch never evaluates a
/// provider-owned call a second time.
/// </summary>
public delegate ValueTask<ApprovalDecision> ApprovalJudge(ApprovalRequest request, CancellationToken ct);

/// <summary>
/// A loop-owning provider's bridge (ACP): a provider that implements this runs the agent's own loop, so its messages' tool calls
/// carry <see cref="ToolCallSource.ProviderOwned"/>. The agent loop then does not look the call up in the registry and does not
/// evaluate the policy for it; it hands the call here and waits for the result the agent reports. The bridge calls the bound
/// <see cref="ApprovalJudge"/> for every permission request the agent sends while a turn runs.
/// </summary>
public interface IExternalToolBridge
{
    /// <summary>
    /// Runs one provider-owned call: waits until the agent reports the call's result (<c>tool_call_update</c> completed or
    /// failed). A turn that ends or a connection that drops fails the wait rather than leaving the loop parked.
    /// </summary>
    ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct);

    /// <summary>
    /// Binds the approval delegate for one turn. Disposing the result unbinds it (and withdraws a permission ask still waiting
    /// on a card), so a delegate from a finished turn is never called by a later one.
    /// </summary>
    IDisposable BindApproval(ApprovalJudge approve);
}

/// <summary>
/// Names of the git tools whose contract lives outside <c>Forge.Workspace</c>'s assembly (Core decides who is shown them, the
/// workspace project defines them), so the name is written once.
/// </summary>
public static class GitToolNames
{
    /// <summary>
    /// <c>git_commit</c>: the one git write the root, or a session the user drives under it, may make on its own behalf, over
    /// the paths its own turns changed (see <see cref="ISessionCommitScopeSource"/>). Never shown to a model-spawned child.
    /// </summary>
    public const string Commit = "git_commit";
}
