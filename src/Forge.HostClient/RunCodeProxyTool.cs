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
        """{"type":"object","properties":{"code":{"type":"string","description":"C# script body. Top-level await/var/return are allowed and the final expression is the result."},"timeout_seconds":{"type":"number","description":"Wall-clock budget for the whole script; clamped to the maximum stated in the description."}},"required":["code"],"additionalProperties":false}""";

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

            if (root.TryGetProperty("timeout_seconds", out var timeoutElement) &&
                timeoutElement.ValueKind != JsonValueKind.Null)
            {
                if (timeoutElement.ValueKind != JsonValueKind.Number ||
                    !timeoutElement.TryGetDouble(out var seconds) ||
                    !double.IsFinite(seconds) ||
                    seconds <= 0)
                {
                    error = "'timeout_seconds' must be a positive number.";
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
        ("""await Tools.Call("tool_name", new { arg = 1 })""", "tool result text; throws ToolCallException when the call fails or is denied"),
        ("""await Tools.Call<T>("tool_name", new { arg = 1 })""", "result deserialized from JSON into T"),
        ("""await Tools.CallJson("tool_name", "{\"arg\":1}")""", "same as Call, for hand-written JSON"),
        ("""await Edit(path, oldText, newText)""", "built-in tools as one-line calls, the tool's own text back: Read(path, offset?, limit?, maxBytes?, pattern?, context?, maxChars?), Edit(path, oldText, newText, replaceAll?), Write(path, content, append?), Copy/Move(from, to, overwrite?), Delete(path, recursive?), Ls(path?, depth?), Find(pattern, path?, depth?, limit?), Grep(pattern, path?, glob?, regex?, caseSensitive?, context?, limit?, filesOnly?, maxPerFile?, totalChars?), Sh(command, timeoutSeconds?, workdir?), WebFetch(url, maxChars?), WebSearch(query, count?); each throws unless Tools.List() names its tool"),
        ("Tools.List()", "names of the tools this script may call"),
        ("""Tools.Describe("tool_name")""", "one tool's side effect, description and argument schema"),
        ("Tools.Json<T>(jsonText)", "parse JSON text into T"),
        ("Log(value)", "captured and appended to the result"),
        ("Cancellation", "token cancelled when the run times out; call ThrowIfCancellationRequested() in long loops"),
    ];

    /// <summary>Tools a script can never call, whatever the agent holds: the harness's own tools - the session, the agent
    /// tree and the code-mode layer itself rather than a workspace action. The text renders this set verbatim and a test
    /// pins it against the tool catalog, so adding a harness tool means either a surface entry or a line here.</summary>
    internal static readonly string[] NeverCallable =
    [
        "run_code", "read_artifact", "read_history", "read_context", "search_history", "search_context", "pin_context",
        "ask_user", "todo", "set_title", "skill", "models", "spawn_agent",
        "subagent_steer", "subagent_followup", "subagent_stop", "message_session", "request_review",
    ];

    private static readonly int SurfaceWidth = WidestForm() + 2;

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(2048);
        text.Append("Runs one C# script in a separate process and returns its value once.\n\n");
        text.Append("Every tool you hold but are not offered as a direct tool (edit, write, bash, grep, MCP tools, ...) is called ")
            .Append("here, one line each: `await Edit(path, oldText, newText)`. Put related calls in one script - several edits, ")
            .Append("an edit then the build - and chain calls whose **next step depends on the result of the previous one**. A ")
            .Append("tool you are offered directly stays a direct call.\n\n");
        text.Append("Worth chaining:\n");
        text.Append("  - fan-out: search first, then read only the files the search returned - the set is computed from that ")
            .Append("result, not known when you write the script\n");
        text.Append("  - conditional steps: read one implementation, then decide which of its callers to look up\n");
        text.Append("  - shaping: filter, group, dedupe or compare twenty results and return the few lines that carry the ")
            .Append("answer, each with its path and line number\n");
        text.Append("  - bulk that should not reach the conversation at all: the script reads everything, you receive what it ")
            .Append("returns\n");
        text.Append("The script cannot touch files, processes or connections itself; it works through tool calls. To compute over ")
            .Append("file contents (counts, statistics, comparisons), Read the files here and compute in C#, not in a shell program. ")
            .Append("Heavier work (rewriting hundreds of files, converting data, a semantic refactoring) is a one-file C# app: ")
            .Append("Write .forge/context/_work/scripts/<name>.cs whose first lines are `#:property PublishAot=false` and ")
            .Append("`#:property TreatWarningsAsErrors=false`, then `return await Sh(\"dotnet run --file <path>\")`, printing only ")
            .Append("the answer (skill csharp-file-apps); the files it changes come back as [changed].\n\n");
        // The rules a built-in tool's own description carries: a tool reached only through scripts is never shown with that
        // description, so what the model must know to call it right is said here (measured: tools/Forge.Eval).
        text.Append("Built-in rules (their own descriptions are not shown when you reach them only here):\n");
        text.Append("  - Read: offset is a 1-based line number, never negative; pattern keeps only matching lines.\n");
        text.Append("  - Grep: literal unless regex: true; output is capped (totalChars at most 32000, limit lines) - filesOnly ")
            .Append("for paths only.\n");
        text.Append("  - Edit: oldText must match exactly once (whitespace and line ends included) unless replaceAll.\n");
        text.Append("  - Write: overwriting an existing file needs a read of it first, here or earlier; prefer Edit.\n");
        text.Append("  - ls/find/grep: ls lists one directory, find matches paths by name or glob, grep matches file ")
            .Append("contents. Not knowing the exact path is find's job, not grep's; find stops at its entry and depth ")
            .Append("caps, ls at its depth cap, so narrow the search with pattern or path, or pass find's limit/depth ")
            .Append("when the walk must go further.\n");
        text.Append("  - Copy/Move/Delete are the tools that copy, move and delete paths when your Tools.List() names ")
            .Append("them; do not run cp, mv or rm in Sh instead.\n");
        text.Append("  - Sh: prefer Read/Grep/Find/Ls/Edit/Write/WebFetch for what they do (bounded output, calls the harness records); ")
            .Append("the shell equivalents still run. Reading commands joined only by | (no redirection or ~; a glob is fine except on find) ask nothing; ")
            .Append("other commands ask only for a path outside the workspace (the network never asks); non-trivial ")
            .Append("commands run one at a time per workspace.\n");
        text.Append("  - Each one-line call follows its tool's schema: same order, camelCase names (the schema's ")
            .Append("max_chars is maxChars). Array arguments are the exception - read's paths and the several ")
            .Append("sources of Copy/Move/Delete go through Tools.Call.\n");
        text.Append("  - Tools.Describe takes the tool's name (grep), not the call's (Grep), and returns a string (no await).\n\n");
        text.Append("Script surface:\n");
        foreach (var (form, meaning) in Surface)
        {
            text.Append("  ").Append(form.PadRight(SurfaceWidth)).Append(meaning).Append('\n');
        }

        text.Append("  The last expression, or a top-level `return`, is serialized as the result; `await` and `var` work at top level.\n");
        text.Append("  Awaiting calls one by one serializes them; use Task.WhenAll(...) to overlap independent calls.\n\n");
        text.Append("Language: C# 15 on .NET 11 - async/await, LINQ, collections, Task.WhenAll, System.Text.Json, System.Text.RegularExpressions, string/Math/DateTime/Guid/CultureInfo.\n");
        text.Append("Refused at compile time (the error names the line and column): file and network access, processes, reflection, Environment/AppContext, AppDomain, assembly loading, Console, explicit threads, P/Invoke, unsafe code, #r and #load.\n");
        text.Append("Limits: default timeout ")
            .Append(Seconds(options.DefaultTimeout))
            .Append(" s, maximum ")
            .Append(Seconds(options.MaxTimeout))
            .Append(" s (send timeout_seconds); at most ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" inner calls in flight; inner results are cut at ")
            .Append(execution.MaxInnerResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars; a long result - Log output included - is kept whole as an artifact up to ")
            .Append(execution.MaxResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars, and you see its head and tail (read_artifact for the rest), so one script can gather everything ")
            .Append("the next step needs.\n");
        text.Append("Each script runs in its own process with an exclusive slot: a run that exceeds its budget is terminated ")
            .Append("with that process, and the main program never runs script code itself. The script needs no approval of its ")
            .Append("own: it cannot touch files, the network or other processes, so every effect it has goes through the tools it ")
            .Append("calls, and each of those is approval-checked on its own, exactly like a direct call. That is process ")
            .Append("separation, not an OS sandbox - the tools you call keep their own access. A compile or runtime error loses ")
            .Append("the whole script, so keep it short and split it when in doubt; when the script made any call, the result ends with a ")
            .Append("[calls] ledger naming each tool call and how it ended (up to 50 lines, the rest counted), so you can see ")
            .Append("what already landed before a failure. A failed or denied call throws ToolCallException; catch it to go on. run_code cannot be ")
            .Append("invoked from inside another extension invocation - a script or a plugin callback - and a plugin may not be ")
            .Append("called back into while it is already on the call chain.\n\n");

        text.Append("Callable tools: this description does not list them, because the set changes between requests. Call Tools.List() for the names available in this run, and Tools.Describe(\"name\") for one tool's description and argument schema.\n");
        text.Append("A script may call only tools its own agent holds **and** that belong to the script surface. Never callable, whatever the agent holds: the harness's own tools (")
            .Append(string.Join(", ", NeverCallable))
            .Append("); the spec tools (call those directly); git_diff and the git write tools; every pull-request tool; the extension authoring tools. Tools.List() is the authority; a name outside it throws.\n");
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
            .Append("\n[... ")
            .Append(what)
            .Append(" truncated: kept ")
            .Append(maxChars)
            .Append(" of ")
            .Append(text.Length)
            .Append(" chars]")
            .ToString();
    }
}
