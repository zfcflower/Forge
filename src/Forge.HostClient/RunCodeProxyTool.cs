using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Sdk = Forge.Plugin.Sdk;
using CodeExecutionOptions = Forge.Plugin.Sdk.CodeExecutionOptions;

namespace Forge.HostClient;

/// <summary>
/// <c>run_code</c> as the main program exposes it: AOT-safe proxy that validates the arguments locally and sends
/// one <c>code.execute</c> request to the Extension Host, which owns compilation, the script worker and its
/// lifetime. The stable description is built from the budgets alone - never from the tool set - so two turns with the
/// same budgets send identical bytes even when tools were added or removed.
/// </summary>
internal sealed class RunCodeProxyTool : ITool
{
    internal const string Name = "run_code";

    private const string SchemaJson =
        """{"type":"object","properties":{"code":{"type":"string","description":"C# script body. Top-level await/var/return are allowed and the final expression is the result."},"timeoutSeconds":{"type":"integer","minimum":1,"description":"Whole seconds of wall-clock budget for the whole script; a larger value is clamped to the maximum, and a run that hits it says so."}},"required":["code"],"additionalProperties":false}""";

    private readonly ExtensionHostClient client;
    private readonly IToolRegistry registry;
    private readonly RunCodeProxyOptions options;
    private Published? published;

    internal RunCodeProxyTool(ExtensionHostClient client, IToolRegistry registry, RunCodeProxyOptions options)
    {
        this.client = client;
        this.registry = registry;
        this.options = options;
    }

    public ToolDefinition Definition
    {
        get
        {
            var execution = CurrentExecution;
            var fingerprint = RunCodeToolSurface.Fingerprint(options.DefaultTimeout, options.MaxTimeout, execution);
            var current = Volatile.Read(ref published);
            if (current is null || fingerprint != current.Fingerprint)
            {
                // The fingerprint and the definition built from it are one object, so a concurrent reader can never pair
                // one thread's fingerprint with another thread's definition.
                current = new Published(
                    fingerprint, new ToolDefinition(Name, RunCodeDescription.Build(options, execution), SchemaJson));
                Volatile.Write(ref published, current);
            }

            return current.Definition;
        }
    }

    /// <summary>A built definition together with the fingerprint of the inputs it was built from.</summary>
    private sealed record Published(int Fingerprint, ToolDefinition Definition);

    /// <summary>
    /// Runs code, and says so: the script worker itself cannot touch files, the network or processes (the reference whitelist
    /// has none of those APIs), but the classification belongs to what the tool does rather than to what it can reach. It costs
    /// no card anyway - a script names no path, so its <see cref="ToolCallScope"/> is inside the workspace and
    /// <c>DefaultApprovalPolicy</c> allows it there; only a tool that names a path outside the workspace asks.
    /// </summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Execute;

    /// <summary>The bounds in force right now: the live provider when one is configured, else the fixed options.
    /// Read once per description build and once per invocation, so a settings change reaches the next turn's prompt
    /// and every later script without rebuilding the tool. A provider that answers null is a misconfiguration and throws:
    /// falling back to <see cref="RunCodeProxyOptions.Execution"/> would silently run a script under budgets nobody chose.
    /// The provider is validated only when the tool is created, so each answer is also clamped here
    /// (<see cref="RunCodeProxyOptionsExtensions.Clamped"/>): a later zero or negative bound must not turn into a semaphore
    /// that never admits an inner call.</summary>
    private CodeExecutionOptions CurrentExecution =>
        options.ExecutionProvider is { } provider
            ? (provider() ?? throw new InvalidOperationException(
                "RunCodeProxyOptions.ExecutionProvider returned null; the run_code execution bounds are never optional."))
                .Clamped()
            : options.Execution;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        var execution = CurrentExecution;
        if (!TryParseArguments(call.ArgumentsJson, execution, out var code, out var timeout, out var argumentError))
        {
            return new ToolResult(argumentError, IsError: true);
        }

        var declarations = RunCodeToolSurface.Declarations(RunCodeToolSurface.Snapshot(registry.Tools), context);
        return await client
            .InvokeCodeAsync(registry, execution, code, declarations, timeout, context, ct)
            .ConfigureAwait(false);
    }

    private bool TryParseArguments(
        string argumentsJson,
        CodeExecutionOptions execution,
        out string code,
        out TimeSpan timeout,
        out string error)
    {
        code = string.Empty;
        timeout = options.DefaultTimeout;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            error = "run_code needs {\"code\": \"...\"}.";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException ex)
        {
            error = $"run_code arguments are not valid JSON: {ex.Message}";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "run_code arguments must be a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String)
            {
                error = "run_code requires a 'code' string.";
                return false;
            }

            code = codeElement.GetString() ?? string.Empty;
            if (code.Trim().Length == 0)
            {
                error = "run_code requires a non-empty 'code' script.";
                return false;
            }

            if (code.Length > execution.MaxScriptChars)
            {
                error = $"The script is {code.Length} chars; the limit is {execution.MaxScriptChars}.";
                return false;
            }

            if (root.TryGetProperty("timeoutSeconds", out var timeoutElement) &&
                timeoutElement.ValueKind != JsonValueKind.Null)
            {
                if (timeoutElement.ValueKind != JsonValueKind.Number ||
                    !timeoutElement.TryGetDouble(out var seconds) ||
                    !double.IsFinite(seconds) ||
                    seconds <= 0)
                {
                    error = "'timeoutSeconds' must be a positive number.";
                    return false;
                }

                timeout = ClampSeconds(seconds);
            }

            return true;
        }
    }

    private TimeSpan ClampSeconds(double seconds)
    {
        var maximum = options.MaxTimeout;
        if (seconds >= maximum.TotalSeconds)
        {
            return maximum;
        }

        var requested = TimeSpan.FromSeconds(seconds);
        return requested < maximum ? requested : maximum;
    }
}

/// <summary>One callable tool as the script sees it: the four definition fields, read exactly once.</summary>
internal readonly record struct RunCodeToolEntry(
    string Name, string Description, string SchemaJson, ToolSideEffect SideEffect);

/// <summary>The single derivation of the callable tool surface: one <see cref="Snapshot"/> result is what the
/// <c>code.execute</c> declarations are built from, so the declaration cannot disagree with itself about which tools are
/// callable or which definition content was read. The description has no tool content at all - its fingerprint is the
/// budgets alone.</summary>
internal static class RunCodeToolSurface
{
    /// <summary>Callable tools of a live registry, ordinal-sorted by name. Every <see cref="RunCodeProxyTool"/> is
    /// dropped <b>by type before any <c>Definition</c> is read</b>: a proxy is never part of the surface it computes, and
    /// dropping by type (rather than by name) keeps that true whatever a tool is called. Tools that are merely
    /// <i>named</i> <c>run_code</c> are dropped afterwards, by name, from the remaining (proxy-free) tools.</summary>
    internal static List<RunCodeToolEntry> Snapshot(IReadOnlyList<ITool> tools)
    {
        var entries = new List<RunCodeToolEntry>(tools.Count);
        foreach (var tool in tools)
        {
            if (tool is RunCodeProxyTool)
            {
                continue;
            }

            var definition = tool.Definition;
            if (string.Equals(definition.Name, RunCodeProxyTool.Name, StringComparison.Ordinal))
            {
                continue;
            }

            entries.Add(new RunCodeToolEntry(
                definition.Name,
                definition.Description ?? string.Empty,
                string.IsNullOrWhiteSpace(definition.InputSchemaJson) ? "{}" : definition.InputSchemaJson,
                tool.SideEffect));
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return entries;
    }

    /// <summary>Hash of the budgets the description states. The description depends on nothing else - the callable tool
    /// names are deliberately not in it (a script reads them through <c>Tools.List()</c>), so adding or removing a tool
    /// never changes the tool definition the model is sent and never breaks the prompt cache.</summary>
    internal static int Fingerprint(TimeSpan defaultTimeout, TimeSpan maxTimeout, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var hash = new HashCode();
        hash.Add(defaultTimeout);
        hash.Add(maxTimeout);
        hash.Add(execution.MaxConcurrentToolCalls);
        hash.Add(execution.MaxInnerResultChars);
        hash.Add(execution.MaxResultChars);
        return hash.ToHashCode();
    }

    /// <summary>
    /// What one run may call, as the Extension Host is told it. <b>A script may call only tools its own agent holds</b>
    /// (<see cref="ToolContext.Tools"/>: the caller's allow-list after the user's switches), because the session's script
    /// surface can be wider than the agent that is calling — plugin tools with write or execute side effects belong to the
    /// root, and the Reviewer is deliberately without web tools. Filtering by side effect alone would have handed the Reviewer
    /// a web fetch inside a script, which is the one thing its allow-list exists to prevent.
    /// <para>Where the caller is not an agent loop (<c>Tools</c> is null: a plugin bridge, a workflow step, a test), the answer
    /// is empty: nothing is callable without a list to intersect with, and a second rule must not grow back here.</para>
    /// </summary>
    internal static Sdk.ToolDeclaration[] Declarations(List<RunCodeToolEntry> surface, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(context);
        var held = context.Tools;
        var countable = 0;
        foreach (var entry in surface)
        {
            if (Callable(entry, held))
            {
                countable++;
            }
        }

        var declarations = new Sdk.ToolDeclaration[countable];
        var index = 0;
        foreach (var entry in surface)
        {
            if (!Callable(entry, held))
            {
                continue;
            }

            declarations[index++] = new Sdk.ToolDeclaration(
                entry.Name,
                entry.Description,
                entry.SchemaJson,
                entry.SideEffect switch
                {
                    ToolSideEffect.ReadOnly => Sdk.ToolSideEffect.ReadOnly,
                    ToolSideEffect.Write => Sdk.ToolSideEffect.Write,
                    _ => Sdk.ToolSideEffect.Execute,
                });
        }

        return declarations;
    }

    private static bool Callable(RunCodeToolEntry entry, IToolRegistry? held) => IsHeld(entry.Name, held);

    /// <summary>
    /// The one rule both passes use - the declarations the script is told about and the main program's resolution of each
    /// inner call: the caller holds the tool. Fail closed when it holds nothing to compare with.
    /// </summary>
    internal static bool IsHeld(string name, IToolRegistry? held) =>
        held is not null && held.TryGet(name, out _);
}

/// <summary>Builds <c>run_code</c>'s description: the script surface and the enforced budgets. The callable tool names,
/// descriptions and schemas are deliberately <b>not</b> inlined: the model asks the script for them through
/// <c>Tools.List()</c> and <c>Tools.Describe</c>. The text depends only on the budgets, so it stays byte-identical while the
/// tool set changes (MCP, plugins, switched-off tools) and does not invalidate the prompt cache.</summary>
internal static class RunCodeDescription
{
    private static readonly (string Form, string Meaning)[] Surface =
    [
        ("""await Tools.Call(new ReadRequest("a.cs", offset: 1, limit: 50))""", "strongly-typed non-throwing call returning ToolResult<string> (IsSuccess, Value, Error); parameter names/types checked at compile time and validated locally with zero allocation (also EditRequest, WriteRequest, GrepRequest, FindRequest, LsRequest, CopyRequest, MoveRequest, DeleteRequest, ShellRequest, RepoMapRequest, WebFetchRequest, WebSearchRequest, GitStatusRequest, GitLogRequest, GitFetchRequest, FileOutlineRequest, FindSymbolRequest, HoverRequest, GotoDefinitionRequest, FindReferencesRequest, SpecGetRequest, SpecGraphRequest, SpecValidateRequest)"),
        ("""await Tools.WhenAll(calls)""", "await a batch of Tools.Call / Tools.TryCall tasks in parallel without throwing on individual failures"),
        ("""await Tools.TryCall("name", new { arg = 1 })""", "non-throwing dynamic call returning ToolResult<string> (or TryCall<T>); use for MCP/plugin tools when partial failures are handled inline"),
        ("""await Tools.Call("name", new { arg = 1 })""", "the tool's own text back; throws ToolCallException when the call fails or is denied"),
        ("""await Tools.Call<T>("name", new { arg = 1 })""", "the result deserialized into T"),
        ("await Edit(path, oldString, newString)", "a held tool as one line (`Read`/`Edit`/`Write`/`Copy`/`Move`/`Delete`/`Ls`/`Find`/`Grep`/`Shell`/`RepoMap`/`WebFetch`/`WebSearch`/`GitStatus`/`GitLog`/`GitFetch`/`FileOutline`/`FindSymbol`/`Hover`/`GotoDefinition`/`FindReferences`/`SpecGet`/`SpecGraph`/`SpecValidate`), returning the tool's own text as a `string` - no result object, so no `.Content` to read: the tool's own schema argument names, positional and in schema order; `Copy`/`Move`/`Delete` accept a single path or `string[]`/`List<string>`"),
        ("Tools.List()", "the names this script may call"),
        ("""Tools.Describe("name")""", "one tool's side effect, description and schema, synchronous; the name is the one `Tools.List()` printed and the arguments are that schema's own property names - read them from the schema, never assume a casing"),
        ("Tools.Json<T>(jsonText)", "parse JSON text into T"),
        ("Log(value)", "one output block: a header naming it, then the value"),
        ("Cancellation", "cancelled when the run times out; call ThrowIfCancellationRequested() in long loops"),
    ];

    /// <summary>Tools a script can never call, whatever the agent holds: the harness's own tools - the session, the agent
    /// tree and the code-mode layer itself rather than a workspace action. The description names the categories in one line,
    /// and a test holds this set to the tool catalog and to the codemode skill, so a new harness tool cannot go unclassified.</summary>
    internal static readonly string[] NeverCallable =
    [
        "run_code", "read_artifact", "read_session", "search_session", "pin_context",
        "ask_user", "todo", "set_title", "skill", "models", "spawn_agent",
        "subagent_steer", "subagent_followup", "subagent_stop", "message_session",
    ];

    private static readonly int SurfaceWidth = WidestForm() + 2;

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(2048);
        text.Append("Run one C# script in an isolated process and return its final value once.\n\n");
        text.Append("Use it when one script replaces several round trips: a dependent chain (search → read hits → edit → build), a ")
            .Append("cross-file aggregation, or the same action over many files. Placement is one rule: a call whose own answer ends the ")
            .Append("step is offered directly - the ten file and shell tools, plus `web_fetch`, `git_status` and `git_log` - while an index to ")
            .Append("read on (`web_search`), a remote write (`git_fetch`), and MCP and plugin tools are offered only inside a script; keep an ")
            .Append("isolated operation a direct call. ")
            .Append("Never split a chain into repeated one-call turns, and return only what decides ")
            .Append("the next step (with `path:line`) rather than the raw output. A script sees only what `Tools.List()` names, and has ")
            .Append("no file, process or network APIs of its own: each effect is an inner tool call, approval-checked like a direct one.\n");
        text.Append("For heavy machine work (bulk file rewrites, data conversion, Roslyn), Write `.forge/context/_work/scripts/<name>.cs` ")
            .Append("starting with `#:property PublishAot=false` and `#:property TreatWarningsAsErrors=false`, then ")
            .Append("`return await Shell(\"dotnet run --file <path>\")` (skill `csharp-file-apps`).\n\n");
        text.Append("Script surface:\n");
        foreach (var (form, meaning) in Surface)
        {
            text.Append("  ").Append(form.PadRight(SurfaceWidth)).Append(meaning).Append('\n');
        }

        text.Append("  The last expression or a top-level `return` is the result; top-level `await`/`var` work. ")
            .Append("A one-line helper and a `*Request` struct exist for every held built-in script tool (`Read`..`SpecValidate`), and every one-line helper returns the tool's own text as a ")
            .Append("`string`: `var hits = await Grep(pattern: \"x\", path: \"src\");` leaves the text in `hits` - never an object, so there is no `.Content` to read. ")
            .Append("Prefer `await Tools.Call(new *Request(...))` with `Tools.WhenAll(...)` when fan-out/fault tolerance matters (`ToolResult<string>` never throws). ")
            .Append("Its arguments are the tool's own schema argument names verbatim, positional and in schema order, optional ones omitted. ")
            .Append("MCP and plugin tools use `Tools.Call` or `Tools.TryCall` with the schema from `Tools.Describe`.\n\n");
        text.Append("Parallel: a helper starts its call the moment it is called, so independent calls belong in one round trip - start them, then await them together: ")
            .Append("`var hitsCall = Grep(pattern: \"x\", path: \"src\"); var listCall = Ls(path: \"src\"); await Task.WhenAll(hitsCall, listCall); var (hits, listing) = (await hitsCall, await listCall);`. ")
            .Append("`await` inside a `foreach` is one inner round trip per item, not a batch; `await Task.WhenAll(paths.Select(p => Read(path: p)))` is one round trip and keeps input order, so answer `i` belongs to `paths[i]`. ")
            .Append("`Task.WhenAll` waits for every task, then throws the first failure; each task keeps its own outcome, so survivors are still readable through `IsCompletedSuccessfully` after the throw: ")
            .Append("`Task<string>[] reads = [.. paths.Select(p => Read(path: p))]; try { await Task.WhenAll(reads); } catch (ToolCallException) { } var survived = reads.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToArray();`. ")
            .Append("A call that needs another call's answer stays serial - that is a chain, not a fan-out, and parallelizing it is a compile error in spirit and a wrong result in practice. ")
            .Append("The ceiling is the concurrent-inner-call number below: past it calls queue, they do not fail, and `Shell` commands serialize per workspace.\n");
        text.Append("Runtime: C# 15 on .NET 11 - LINQ, collections, `System.Collections.Concurrent`, `Task.Run`/`Task.WhenAll`, `System.Text.Json` (`JsonSerializer`, `JsonNode`), `Regex`, `Path`/`Uri`. ")
            .Append("Top-level `record`/`class`/`struct`/`interface`/`enum`/`delegate` declarations are supported (lifted into the script entry type), alongside tuples and anonymous types. ")
            .Append("Blocked at compile time: file/network/process APIs, reflection, `Environment`/`AppContext`/`AppDomain`, assembly loading, `Console`, ")
            .Append("thread types (`Thread`, `ThreadPool`, `TaskFactory`), P/Invoke, `unsafe`, `#r`/`#load`.\n");
        text.Append("Limits: timeout default ")
            .Append(Seconds(options.DefaultTimeout))
            .Append(" s / max ")
            .Append(Seconds(options.MaxTimeout))
            .Append(" s (`timeoutSeconds`); max ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" concurrent inner calls; inner results cut at ")
            .Append(execution.MaxInnerResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars (a direct `Read`/`Grep` answers inside the session's own budget instead); long outputs (including `Log`) spill whole to an artifact up to ")
            .Append(execution.MaxResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars (head+tail inline, `read_artifact` for the rest).\n");
        text.Append("Output: the result is `[--- result ---]` followed by the returned value, and every `Log(x)` appends one block - a fact line `[--- log N · … ---]` and then the value, N counting Log calls in print order. ")
            .Append("`return` is the answer to this step; `Log` is the evidence along the way (the ledger records calls, never their text), so do not both log and return the same call. ")
            .Append("A script that answers nothing writes no `[--- result ---]` line at all: there is no `null` answer, the logged blocks are the whole result, and a run that also logged nothing answers with an empty result while the ledger still says it ran. ")
            .Append("The header names the call that produced the value (`call #3: grep src`, the same number the ledger prints) when x is a tool result, and otherwise echoes your argument as written (`expression: hits.Count`) - so `Log(hits)` shows `hits`, while `Log(await Grep(...))` shows the call: log the call, or name the variable after it, when a reader must tell two similar results apart. ")
            .Append("The body depends only on the type: a `ToolResult<string>` prints the tool's own text, another `ToolResult<T>` prints `ok: <value>`, and a failure prints `Error: <reason>` - never a structure dump. ")
            .Append("A logged sequence is read only up to a fixed item cap, and its block then says `first N items · more not read`: an unbounded iterator still answers, and `Log(huge)` is not a way to see all of it - log a count, or `Take(n)`. The returned value is never cut this way.\n");
        text.Append("Errors/ledger: any compile or unhandled runtime error aborts the script, and every block already logged still arrives with it; failed or denied inner calls throw `ToolCallException` (catch to continue). ")
            .Append("A batch abandoned by such a throw keeps its own outcomes: `Task.WhenAll` waits for all of them, so read what survived before the exception ends the script. ")
            .Append("A run that calls tools ends with a `[--- calls N total · M failed · D denied · R refused ---]` fact line (the parts that did not happen are omitted) and one `#k name · outcome · subject — detail` line per call (failures always listed, up to 50 lines), then `[--- changed N files ---]` when the working tree changed. Cannot nest inside another script or plugin callback.\n");
        text.Append("Never callable from a script: the harness's own tools (session, agent tree, code mode itself, retrieval), `git_diff`, git write tools, review-comment tools and extension authoring tools.\n");
        return text.ToString();
    }

    private static int WidestForm()
    {
        var widest = 0;
        foreach (var (form, _) in Surface)
        {
            widest = Math.Max(widest, form.Length);
        }

        return widest;
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>Validation of the trusted <c>run_code</c> configuration. Invalid values are rejected when the tool is
/// created instead of being silently clamped, so a misconfigured budget never reaches a script.</summary>
internal static class RunCodeProxyOptionsExtensions
{
    /// <summary>The bounds with every non-positive one raised to the smallest usable value (the cache capacity to zero).
    /// Returns the same instance when nothing is out of range, so the live path allocates nothing.</summary>
    internal static CodeExecutionOptions Clamped(this CodeExecutionOptions execution)
    {
        if (execution.MaxConcurrentToolCalls > 0 && execution.MaxScriptChars > 0 && execution.MaxResultChars > 0
            && execution.MaxInnerResultChars > 0 && execution.MaxDiagnosticChars > 0
            && execution.MaxDiagnosticCount > 0 && execution.CompilationCacheCapacity >= 0)
        {
            return execution;
        }

        return execution with
        {
            MaxConcurrentToolCalls = Math.Max(1, execution.MaxConcurrentToolCalls),
            MaxScriptChars = Math.Max(1, execution.MaxScriptChars),
            MaxResultChars = Math.Max(1, execution.MaxResultChars),
            MaxInnerResultChars = Math.Max(1, execution.MaxInnerResultChars),
            MaxDiagnosticChars = Math.Max(1, execution.MaxDiagnosticChars),
            MaxDiagnosticCount = Math.Max(1, execution.MaxDiagnosticCount),
            CompilationCacheCapacity = Math.Max(0, execution.CompilationCacheCapacity),
        };
    }

    internal static RunCodeProxyOptions Validated(this RunCodeProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.DefaultTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.DefaultTimeout, "DefaultTimeout must be positive.");
        }

        if (options.MaxTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxTimeout, "MaxTimeout must be positive.");
        }

        if (options.MaxTimeout < options.DefaultTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxTimeout, "MaxTimeout must not be shorter than DefaultTimeout.");
        }

        var execution = options.ExecutionProvider is { } provider
            ? provider() ?? throw new ArgumentException(
                "ExecutionProvider returned null; the run_code execution bounds are never optional.", nameof(options))
            : options.Execution;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxConcurrentToolCalls, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxScriptChars, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxResultChars, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxInnerResultChars, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxDiagnosticChars, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxDiagnosticCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(execution.CompilationCacheCapacity, 0);
        return options;
    }
}

/// <summary>Main-side truncation of callback results and script output.</summary>
internal static class TextBounds
{
    public static string Truncate(string text, int maxChars, string what)
    {
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        return new StringBuilder(maxChars + 96)
            .Append(text, 0, maxChars)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + maxChars + " of " + text.Length + " chars"))
            .ToString();
    }
}
