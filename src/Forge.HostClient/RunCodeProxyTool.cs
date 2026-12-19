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
/// lifetime. The base description is built from the budgets alone, so it stays byte-identical while tools change; the
/// selected registry appends OpenCode's compact per-agent script catalog when the request offers hidden script tools.
/// </summary>
internal sealed class RunCodeProxyTool : ITool
{
    internal const string Name = "run_code";

    private const string SchemaJson =
        """{"type":"object","properties":{"code":{"type":"string","description":"C# script body (top-level await/var/return; final expression is result)."},"timeoutSeconds":{"type":"integer","minimum":1,"description":"Wall-clock timeout in whole seconds (clamped to max)."},"background":{"type":"boolean","description":"Run the script in the background and return immediately; you will be notified when it finishes. Do not poll for completion."}},"required":["code"],"additionalProperties":false}""";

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
        if (!TryParseArguments(call.ArgumentsJson, execution, out var code, out var timeout, out var background, out var argumentError))
        {
            return new ToolResult(argumentError, IsError: true);
        }

        var declarations = RunCodeToolSurface.Declarations(RunCodeToolSurface.Snapshot(registry.Tools), context);
        if (background)
        {
            if (context.BackgroundJobs is null)
            {
                return new ToolResult("Background scripts are not available in this context.", IsError: true);
            }

            ct.ThrowIfCancellationRequested();
            var handle = await context.BackgroundJobs.StartAsync(
                BackgroundJobKinds.CodeMode,
                "Code Mode script",
                async token =>
                {
                    var jobContext = context with { BackgroundJobs = null, Progress = null, YieldSlot = null };
                    var completed = await client
                        .InvokeCodeAsync(registry, execution, code, declarations, timeout, jobContext, token)
                        .ConfigureAwait(false);
                    return new BackgroundJobResult(completed.IsError, completed.Text, completed.Footer);
                }).ConfigureAwait(false);
            return new ToolResult(
                $"run_code started in the background (job id: {handle.Id}). You will receive a <background-result kind=\"codemode\" id=\"{handle.Id}\"> when it finishes; do not poll for completion.");
        }

        return await client
            .InvokeCodeAsync(registry, execution, code, declarations, timeout, context, ct)
            .ConfigureAwait(false);
    }

    private bool TryParseArguments(
        string argumentsJson,
        CodeExecutionOptions execution,
        out string code,
        out TimeSpan timeout,
        out bool background,
        out string error)
    {
        code = string.Empty;
        timeout = options.DefaultTimeout;
        background = false;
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

            if (root.TryGetProperty("background", out var backgroundElement) &&
                backgroundElement.ValueKind != JsonValueKind.Null)
            {
                if (backgroundElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "'background' must be a boolean.";
                    return false;
                }

                background = backgroundElement.GetBoolean();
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
    /// names are deliberately not in it (a script reads them through <c>Tools.Names</c>), so adding or removing a tool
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

/// <summary>Builds <c>run_code</c>'s base description: the script surface and the enforced budgets. Tool schemas are not
/// inlined; a script reads the callable names and schemas through <c>Tools.Names</c> and <c>Tools.Describe</c>, while the
/// selected registry appends a compact catalog of the script-only tools for that agent. The base text depends only on the
/// budgets, so it stays byte-identical while the tool set changes (MCP, plugins, switched-off tools).</summary>
internal static class RunCodeDescription
{
    /// <summary>Tools a script can never call, whatever the agent holds: the harness's own tools - the session, the agent
    /// tree and the code-mode layer itself rather than a workspace action. The description names the categories in one line,
    /// and a test holds this set to the tool catalog and to the codemode skill, so a new harness tool cannot go unclassified.</summary>
    internal static readonly string[] NeverCallable =
    [
        "run_code", "read_artifact", "session_read", "session_search",
        "ask_user", "todo", "set_title", "skill", "spawn_agent",
        "subagent", "message_session", "wait", "cancel",
    ];

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(1280);
        text.Append("Run a C# 15/.NET 11 top-level script (`await`/`var`/`return`; last expression is the result) in an isolated sandbox: no direct file/network/process/reflection/`Environment`/`Console`/`Thread`/unsafe/`#r`/`#load`; supports LINQ, collections, `System.Text.Json`, `Regex`, `Path`/`Uri` and local types.\n")
            .Append("Use for multi-call chains (loops, filtering, aggregates, edit-then-build) or for tools not offered directly (`spec_*`, `repo_map`, code-intelligence, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `copy`/`move`/`delete`, `models`, MCP, plugins, review comments); direct tools (`read`, `write`, `edit`, `shell`, `grep`, `find`, `ls`, `web_fetch`, `web_search`, `patch`, `git_diff`) can still be called inside a script for chains. Call `Tools.Names` first when unsure what this agent holds. Full API, landmines and recipes: skill `codemode`; standalone programs: skill `csharp-file-apps`.\n\n")
            .Append("Async API (must `await`; only `Tools.CallAsync` and `Tools.WhenAll` need `await`):\n")
            .Append("- `Tools.CallAsync(new <PascalCase>Request(...))`: built-in tools; request type = PascalCase(tool) + `Request`, constructor args = schema names in order (`ReadRequest(\"a.cs\", offset: 1, limit: 50)`; `copy`/`move`/`delete` take `string`, `string[]`, or `List<string>`); callability is checked at call time (`Tools.Names` is authoritative).\n")
            .Append("- `Tools.CallAsync(\"name\", new { arg = 1 })`: dynamic/MCP/plugin calls (omit args for `{}`); argument names from `Tools.Describe(name)` — never assume a casing.\n")
            .Append("- Both return `ValueTask<ToolResult>`; tool failures come back as a `ToolResult` with `IsSuccess == false` and `Error` set (only cancellation/budget throws): `(await Tools.CallAsync(...)).ValueOrThrow()`, or inspect `IsSuccess`/`Value`/`Error` (`Value ?? fallback`).\n")
            .Append("- `await Tools.WhenAll(calls)`: parallel batch; starts every call, keeps input order, failed items stay their own `ToolResult`.\n")
            .Append("\nSync helpers (no `await`, no `Async` suffix): `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)` (`ToolCallException` if unknown), `ParseJson<T>(s)`/`JsonElement ParseJson(s)`, `void Log(value)`/`Log(result)`, `Cancellation.ThrowIfCancellationRequested()`.\n")
            .Append("\nLimits: timeout ")
            .Append(Seconds(options.DefaultTimeout))
            .Append("s default / ")
            .Append(Seconds(options.MaxTimeout))
            .Append("s max; ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" concurrent calls; inner results cut at ")
            .Append(execution.MaxInnerResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars; output spills past session budget, cap ")
            .Append(execution.MaxResultChars.ToString(CultureInfo.InvariantCulture))
            .Append(" chars (`read_artifact`).\n")
            .Append("Boundaries: appends `[--- calls N total ... ---]`/`[--- changed N files ---]`; no nesting; excludes harness tools, `mcp_tool_search`, `git_diff`, `git_commit` and extension-authoring tools.\n");
        return text.ToString();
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
