using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Plugin.Sdk;
using Forge.Scripting.Tools;
using ToolResult = Forge.Scripting.Tools.ToolResult;

namespace Forge.Scripting;

/// <summary>
/// Fast-path host callback interface that accepts pre-serialized UTF-8 JSON arguments directly, skipping
/// <see cref="JsonElement"/> / <see cref="JsonDocument"/> materialization on every inner call.
/// </summary>
public interface IScriptHostFacade : IHostFacade
{
    ValueTask<HostToolResult> CallToolUtf8Async(string name, ReadOnlyMemory<byte> argumentsUtf8, CancellationToken ct);
}

internal static class ScriptJsonBuffer
{
    private const int InitialCapacity = 512;
    private const int MaxRetainedCapacity = 64 * 1024;
    internal static readonly ReadOnlyMemory<byte> EmptyObjectUtf8 = "{}"u8.ToArray();

    [ThreadStatic]
    private static BufferState? threadState;

    /// <summary>
    /// A buffer one thread reuses for the arguments it serializes. It is bounded rather than disposed: a thread-static object
    /// cannot be released from the thread that owns it, so past <see cref="MaxRetainedCapacity"/> the next write replaces the
    /// buffer - the ceiling is what keeps the retention a fixed cost per worker thread. <see cref="Dispose"/> exists for
    /// <see cref="Utf8JsonWriter"/>'s ownership rule (CA1001) and is never called; the writer holds no unmanaged state of its
    /// own until it is disposed, and this one is meant to outlive every script run.
    /// </summary>
    private sealed class BufferState : IDisposable
    {
        public ArrayBufferWriter<byte> Buffer = new(InitialCapacity);
        public readonly Utf8JsonWriter Writer;

        public BufferState()
        {
            Writer = new Utf8JsonWriter(Buffer);
        }

        public void Dispose() => Writer.Dispose();
    }

    public static ReadOnlyMemory<byte> Write<TRequest>(in TRequest request)
        where TRequest : struct, IScriptToolRequest
    {
        var state = Begin();
        state.Writer.WriteStartObject();
        request.WriteArguments(state.Writer);
        state.Writer.WriteEndObject();
        state.Writer.Flush();
        return state.Buffer.WrittenMemory;
    }

    public static ReadOnlyMemory<byte> WriteObject(string toolName, object? arguments, JsonSerializerOptions options)
    {
        if (arguments is null)
        {
            return EmptyObjectUtf8;
        }

        if (arguments is JsonElement existing)
        {
            if (existing.ValueKind != JsonValueKind.Object)
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            var state = Begin();
            existing.WriteTo(state.Writer);
            state.Writer.Flush();
            return state.Buffer.WrittenMemory;
        }

        if (arguments is JsonDocument document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            var state = Begin();
            document.RootElement.WriteTo(state.Writer);
            state.Writer.Flush();
            return state.Buffer.WrittenMemory;
        }

        if (arguments is JsonNode node)
        {
            if (node is not JsonObject)
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            var state = Begin();
            node.WriteTo(state.Writer, options);
            state.Writer.Flush();
            return state.Buffer.WrittenMemory;
        }

        try
        {
            var state = Begin();
            JsonSerializer.Serialize(state.Writer, arguments, arguments.GetType(), options);
            state.Writer.Flush();
            var written = state.Buffer.WrittenSpan;
            if (!IsJsonObject(written))
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            return state.Buffer.WrittenMemory;
        }
        catch (ToolCallException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ToolCallException(
                toolName,
                string.Create(CultureInfo.InvariantCulture, $"arguments for '{toolName}' cannot be serialized to JSON: {ex.Message}"));
        }
    }

    public static JsonElement ToElement(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length <= 2 && utf8.Span.SequenceEqual("{}"u8))
        {
            return ToolsFacade.EmptyObjectElement;
        }

        using var doc = JsonDocument.Parse(utf8);
        return doc.RootElement.Clone();
    }

    private static BufferState Begin()
    {
        var state = threadState ??= new BufferState();
        if (state.Buffer.Capacity > MaxRetainedCapacity)
        {
            state.Buffer = new ArrayBufferWriter<byte>(InitialCapacity);
        }
        else
        {
            state.Buffer.Clear();
        }

        state.Writer.Reset(state.Buffer);
        return state;
    }

    private static bool IsJsonObject(ReadOnlySpan<byte> utf8)
    {
        foreach (var b in utf8)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b == (byte)'{';
        }

        return false;
    }
}

/// <summary>
/// The tool surface one script run sees. Every call goes to the main program through <see cref="IHostFacade"/>; this
/// module resolves no tool in-process and never decides approval. The names a script may call come from this run's
/// <see cref="ToolDeclaration"/> metadata only, and calls are bounded by a per-run concurrency limit and truncated to
/// the configured UTF-8 byte size.
/// <para>
/// Two call verbs, one per kind of tool — <see cref="CallAsync{TRequest}"/> for every built-in (its strongly-typed
/// request object) and <see cref="CallExternalAsync(string, object?, CancellationToken)"/> for MCP server and plugin
/// tools, which have no request object — and both answer with a <see cref="ToolResult"/> instead of throwing. The same
/// metadata is what a script may read about itself:
/// <see cref="Names"/> and <see cref="Describe"/> report the callable names and one tool's side effect, description and
/// argument schema from this run's declarations. That is why the <c>run_code</c> tool definition in the model prompt
/// carries no per-tool schema list: a script looks a tool up by name when it needs it, at no cost to every turn's prompt.
/// </para>
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The run's harness releases the semaphore in finally through Release(); a script never owns the facade's lifetime.")]
public sealed class ToolsFacade
{
    /// <summary>The script's own tool on the main side; a script can never call it (no recursion).</summary>
    public const string ReservedToolName = "run_code";

    private const int ListedNames = 40;

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly IHostFacade host;
    private readonly IScriptHostFacade? scriptHost;
    private readonly Dictionary<string, ToolDeclaration> callable;
    private readonly ulong callableMask;
    private readonly SemaphoreSlim slots;
    private readonly int maxResultBytes;
    private readonly CancellationToken ct;

    /// <summary>
    /// Which call produced a string value, keyed by reference. Weak keys, so a result stays alive exactly as long as the
    /// script (or the log) still holds it, and there is no cap to tune. Used for scripts that log the tool's text itself;
    /// a <see cref="ToolResult"/> is attributed by its own ledger number instead (<see cref="numberedCalls"/>).
    /// </summary>
    private readonly ConditionalWeakTable<object, CallRef> calls = new();

    /// <summary>The same call records by host ledger number, so logging a result (success or failure) finds its call in
    /// one lookup instead of relying on the text's identity.</summary>
    private readonly ConcurrentDictionary<int, CallRef> numberedCalls = new();

    internal static readonly JsonElement EmptyObjectElement = ParseEmptyObject();

    internal ToolsFacade(
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools,
        int maxConcurrency,
        int maxResultBytes,
        CancellationToken ct)
    {
        this.host = host;
        scriptHost = host as IScriptHostFacade;
        this.maxResultBytes = maxResultBytes;
        this.ct = ct;
        slots = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        callable = new Dictionary<string, ToolDeclaration>(tools.Count, StringComparer.Ordinal);
        ulong mask = 0;
        foreach (var tool in tools)
        {
            if (!string.Equals(tool.Name, ReservedToolName, StringComparison.Ordinal))
            {
                callable[tool.Name] = tool;
                var slot = BuiltInToolSlots.GetSlot(tool.Name);
                if (slot >= 0)
                {
                    mask |= 1UL << slot;
                }
            }
        }

        callableMask = mask;
        if (callable.Count == 0)
        {
            Names = Array.Empty<string>();
        }
        else
        {
            var sortedNames = new string[callable.Count];
            var index = 0;
            foreach (var name in callable.Keys)
            {
                sortedNames[index++] = name;
            }

            Array.Sort(sortedNames, StringComparer.Ordinal);
            Names = Array.AsReadOnly(sortedNames);
        }
    }

    /// <summary>The names this script may call, ordinal-sorted. Read-only: it reports this run's declarations and calls nothing.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>
    /// One callable tool as text: its name, side effect, full description and argument schema. Calls nothing — the answer
    /// comes from this run's declaration, so it is stable for the whole run and costs no main-program round trip.
    /// </summary>
    /// <exception cref="ToolCallException">The name is not callable in this run.</exception>
    public string Describe(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (!callable.TryGetValue(toolName, out var tool))
        {
            throw new ToolCallException(toolName, UnknownToolMessage(toolName));
        }

        var schema = string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson.Trim();
        var description = string.IsNullOrWhiteSpace(tool.Description) ? "(no description)" : tool.Description.Trim();
        return new StringBuilder(description.Length + schema.Length + 64)
            .Append(tool.Name)
            .Append(" [")
            .Append(SideEffectToken(tool.SideEffect))
            .Append("] ")
            .Append(description)
            .Append("\nargs=")
            .Append(schema)
            .ToString();
    }

    private static string SideEffectToken(ToolSideEffect sideEffect) => sideEffect switch
    {
        ToolSideEffect.ReadOnly => "read-only",
        ToolSideEffect.Write => "write",
        _ => "execute",
    };

    private static JsonElement ParseEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Strongly-typed, non-throwing tool call — the one way a script calls a built-in. Parameter names, types and
    /// required fields are checked at compile time; runtime parameter rules (<see cref="IScriptToolRequest.Validate"/>)
    /// and tool availability are checked with zero allocation before any host call, and the arguments are written straight
    /// to UTF-8 without a DOM or reflection.
    /// </summary>
    public ValueTask<ToolResult> CallAsync<TRequest>(in TRequest request, CancellationToken ct = default)
        where TRequest : struct, IScriptToolRequest
    {
        if (request.Validate() is { } validationError)
        {
            // The request's own refusal is still an argument error the model has to fix: it reads as the same two lines a
            // direct call gets (the request type, then the structure to copy), composed when the text is read so this
            // validation stays allocation-free.
            return ValueTask.FromResult(ToolResult.FailArgument(validationError, TRequest.ToolName));
        }

        var toolName = TRequest.ToolName;
        if (!IsCallable<TRequest>())
        {
            return ValueTask.FromResult(ToolResult.Fail(UnknownToolMessage(toolName), toolName));
        }

        if (scriptHost is not null && (!ct.CanBeCanceled || ct == this.ct))
        {
            if (this.ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ToolResult>(this.ct);
            }

            // Serialized before the permit is taken: a writer failure then costs this call, not one of the run's
            // concurrency permits, which no later call would ever get back.
            var utf8 = ScriptJsonBuffer.Write(in request);
            if (slots.Wait(0, this.ct))
            {
                return InvokeWithSlotAsync(toolName, request.Subject, subjectNormalized: false, utf8);
            }
        }

        return InvokeTypedSlowAsync(request, ct);
    }

    /// <summary>
    /// Dynamic, non-throwing tool call by name, for the tools that have no request object: MCP server tools and plugin
    /// tools. Every built-in has an <see cref="IScriptToolRequest"/> and is called with it through
    /// <see cref="CallAsync{TRequest}"/>; a built-in's name is still accepted here (the host refuses nothing, the run_code
    /// prompt forbids it), but the arguments are serialized with reflection and no parameter name is checked, so the
    /// request object is the only compile-checked way to call one. A name this script cannot call, or arguments that are
    /// not a serializable JSON object, come back as a failed result. Omitting <paramref name="arguments"/> sends an empty
    /// object without touching the serializer.
    /// </summary>
    public ValueTask<ToolResult> CallExternalAsync(string toolName, object? arguments = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (TryValidateToolName(toolName) is { } denied)
        {
            return ValueTask.FromResult(ToolResult.Fail(denied, toolName));
        }

        ReadOnlyMemory<byte> utf8;
        if (arguments is null)
        {
            utf8 = ScriptJsonBuffer.EmptyObjectUtf8;
        }
        else
        {
            try
            {
                utf8 = ScriptJsonBuffer.WriteObject(toolName, arguments, JsonOptions);
            }
            catch (ToolCallException ex)
            {
                return ValueTask.FromResult(ToolResult.Fail(ex.Message, toolName));
            }
        }

        if (!ct.CanBeCanceled || ct == this.ct)
        {
            if (this.ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ToolResult>(this.ct);
            }

            if (scriptHost is not null && slots.Wait(0, this.ct))
            {
                var subject = arguments is null ? null : ToolCallSubject.OfUtf8(utf8.Span);
                return InvokeWithSlotAsync(toolName, subject, subjectNormalized: true, utf8);
            }
        }

        // Snapshot before awaiting the permit so caller-owned bytes (or the thread-local buffer) are not read on another
        // thread after this method returns.
        var owned = arguments is null ? ScriptJsonBuffer.EmptyObjectUtf8 : utf8.ToArray();
        var normalized = arguments is null ? null : ToolCallSubject.OfUtf8(owned.Span);
        return InvokeDynamicSlowAsync(toolName, owned, normalized, ct);
    }

    /// <summary>
    /// Awaits a batch of tool calls. Every call in the batch has already started when its <see cref="ValueTask"/> was
    /// created (that is how an inner call starts), so awaiting the items one after another still runs them concurrently;
    /// a ValueTask that was never started is the one case this awaits in turn. A failed item stays in the answer as its
    /// own <see cref="ToolResult"/>. The batch is a list rather than an array so a script's <c>res.Count</c> is the count:
    /// on an array that name binds to LINQ's method group and the script fails to compile.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public ValueTask<IReadOnlyList<ToolResult>> WhenAll(params ValueTask<ToolResult>[] calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        var allCompleted = true;
        for (var i = 0; i < calls.Length; i++)
        {
            if (!calls[i].IsCompletedSuccessfully)
            {
                allCompleted = false;
                break;
            }
        }

        if (allCompleted)
        {
            var results = new ToolResult[calls.Length];
            for (var i = 0; i < calls.Length; i++)
            {
                results[i] = calls[i].Result;
            }

            return ValueTask.FromResult<IReadOnlyList<ToolResult>>(results);
        }

        return AwaitAllArrayAsync(calls);
    }

    /// <summary>
    /// Awaits a sequence of tool calls, with the same "already started, so order of awaiting is not order of running"
    /// rule as the array overload; the sequence is materialized once.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public ValueTask<IReadOnlyList<ToolResult>> WhenAll(IEnumerable<ValueTask<ToolResult>> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return WhenAll(calls is ValueTask<ToolResult>[] array ? array : [.. calls]);
    }

    /// <summary>Releases the run's concurrency permits. The harness calls this once a normal run has ended; an abandoned
    /// run keeps its facade on purpose.</summary>
    internal void Release() => slots.Dispose();

    private static async ValueTask<IReadOnlyList<ToolResult>> AwaitAllArrayAsync(ValueTask<ToolResult>[] calls)
    {
        var results = new ToolResult[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            results[i] = await calls[i].ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>One already-started call on the synchronous fast path: the permit is held and the bytes are ready.</summary>
    private ValueTask<ToolResult> InvokeWithSlotAsync(
        string toolName,
        string? subject,
        bool subjectNormalized,
        ReadOnlyMemory<byte> utf8)
    {
        ValueTask<HostToolResult> callTask;
        try
        {
            callTask = scriptHost!.CallToolUtf8Async(toolName, utf8, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            slots.Release();
            throw;
        }
        catch (Exception ex)
        {
            slots.Release();
            return ValueTask.FromResult(ToolResult.Fail(HostFailureMessage(toolName, ex), toolName));
        }

        if (callTask.IsCompletedSuccessfully)
        {
            slots.Release();
            return ValueTask.FromResult(CompleteResult(toolName, subject, subjectNormalized, callTask.Result));
        }

        return AwaitCompletionAsync(callTask, toolName, subject, subjectNormalized);
    }

    private async ValueTask<ToolResult> AwaitCompletionAsync(
        ValueTask<HostToolResult> callTask,
        string toolName,
        string? subject,
        bool subjectNormalized)
    {
        HostToolResult result;
        try
        {
            result = await callTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail(HostFailureMessage(toolName, ex), toolName);
        }
        finally
        {
            slots.Release();
        }

        return CompleteResult(toolName, subject, subjectNormalized, result);
    }

    private async ValueTask<ToolResult> InvokeTypedSlowAsync<TRequest>(TRequest request, CancellationToken callerCt)
        where TRequest : struct, IScriptToolRequest
    {
        var link = callerCt.CanBeCanceled && callerCt != ct;
        var linked = link ? CancellationTokenSource.CreateLinkedTokenSource(ct, callerCt) : null;
        var token = linked?.Token ?? ct;
        try
        {
            token.ThrowIfCancellationRequested();
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var utf8 = ScriptJsonBuffer.Write(in request);
                return await CallHostAsync(TRequest.ToolName, request.Subject, subjectNormalized: false, utf8, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }
        finally
        {
            linked?.Dispose();
        }
    }

    private async ValueTask<ToolResult> InvokeDynamicSlowAsync(
        string toolName,
        ReadOnlyMemory<byte> utf8,
        string? normalizedSubject,
        CancellationToken callerCt)
    {
        var link = callerCt.CanBeCanceled && callerCt != ct;
        var linked = link ? CancellationTokenSource.CreateLinkedTokenSource(ct, callerCt) : null;
        var token = linked?.Token ?? ct;
        try
        {
            token.ThrowIfCancellationRequested();
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await CallHostAsync(toolName, normalizedSubject, subjectNormalized: true, utf8, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }
        finally
        {
            linked?.Dispose();
        }
    }

    /// <summary>The one host round trip both slow paths share; the caller holds the permit and releases it.</summary>
    private async ValueTask<ToolResult> CallHostAsync(
        string toolName,
        string? subject,
        bool subjectNormalized,
        ReadOnlyMemory<byte> utf8,
        CancellationToken token)
    {
        HostToolResult result;
        try
        {
            result = scriptHost is not null
                ? await scriptHost.CallToolUtf8Async(toolName, utf8, token).ConfigureAwait(false)
                : await host.CallToolAsync(toolName, ScriptJsonBuffer.ToElement(utf8), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail(HostFailureMessage(toolName, ex), toolName);
        }

        return CompleteResult(toolName, subject, subjectNormalized, result);
    }

    private ToolResult CompleteResult(string toolName, string? subject, bool subjectNormalized, HostToolResult result)
    {
        // The channel host (the script worker's control plane) owns the result bound and already cut every answer once;
        // cutting it again would trim the first note and append a second. An in-process host has no such boundary, so the
        // facade bounds its answers itself.
        var content = scriptHost is null
            ? TextBounds.Truncate(result.Content ?? string.Empty, maxResultBytes, "tool result")
            : result.Content ?? string.Empty;
        var callNumber = result.Index > 0 ? result.Index : 0;
        if (callNumber > 0)
        {
            var normalized = subjectNormalized || string.IsNullOrEmpty(subject)
                ? subject
                : ToolCallSubject.OneLine(subject);
            var call = new CallRef(callNumber, toolName, normalized);
            if (content.Length > 0)
            {
                calls.AddOrUpdate(content, call);
            }

            numberedCalls[callNumber] = call;
        }

        return result.IsError
            ? ToolResult.Fail(content, toolName, callNumber)
            : ToolResult.Ok(content, toolName, callNumber);
    }

    private bool IsCallable<TRequest>()
        where TRequest : struct, IScriptToolRequest
    {
        var slot = TRequest.BuiltInSlot;
        return slot >= 0
            ? (callableMask & (1UL << slot)) != 0
            : callable.ContainsKey(TRequest.ToolName);
    }

    private string? TryValidateToolName(string toolName)
    {
        if (string.Equals(toolName, ReservedToolName, StringComparison.Ordinal))
        {
            return $"{ReservedToolName} cannot call itself; call the underlying tools directly.";
        }

        return callable.ContainsKey(toolName) ? null : UnknownToolMessage(toolName);
    }

    private string UnknownToolMessage(string toolName) =>
        BuiltInToolSlots.GetSlot(toolName) >= 0
            ? $"Tool '{toolName}' is not available to this agent. Available here: {AvailableNames()}."
            : $"Unknown tool '{toolName}'. {NotCallable} Available here: {AvailableNames()}.";

    private static string HostFailureMessage(string toolName, Exception ex) =>
        $"The call to '{toolName}' failed in the host: {ex.GetType().Name}: {ex.Message}";

    /// <summary>The call a string value came from, as <c>call #4: read src/a.cs</c>, when that exact text is what a
    /// numbered call returned; null otherwise (a literal, a rewritten string, or an unnumbered call).</summary>
    internal string? CallLabel(object? value) =>
        value is not null && calls.TryGetValue(value, out var call) ? FormatCall(call) : null;

    /// <summary>The call a result came from: its ledger number when the host numbered it, else its text's call when that
    /// text is one a numbered call returned. Works for a failed result too, whose text is the error rather than a value.</summary>
    internal string? CallLabel(in ToolResult result) =>
        result.CallNumber > 0
            ? CallLabel(result.CallNumber)
            : (result.Value is { } text ? CallLabel(text) : null);

    private string? CallLabel(int callNumber) =>
        callNumber > 0 && numberedCalls.TryGetValue(callNumber, out var call) ? FormatCall(call) : null;

    // Labelled as a call, with a colon: a bare `#4 read src/a.cs` sat next to the log number as two unlabelled numerals.
    private static string FormatCall(CallRef call) =>
        string.IsNullOrEmpty(call.Subject)
            ? string.Create(CultureInfo.InvariantCulture, $"call #{call.Number}: {call.Tool}")
            : string.Create(CultureInfo.InvariantCulture, $"call #{call.Number}: {call.Tool} {call.Subject}");

    /// <summary>
    /// The one sentence an unknown name needs: a script cannot call the harness's own tools, and a model that reached for
    /// <c>git_diff</c> or <c>session_read</c> inside a script was not making a typo - it was using the tool it wanted in the
    /// wrong place. Naming the categories directly costs one line and saves the whole script it would otherwise re-send; the
    /// conditional tools stay unnamed so a session without them is not sent looking (`Tools.Names` is what lists the rest).
    /// </summary>
    private const string NotCallable =
        "Scripts cannot call `run_code`, `ask_user_question`, `mcp_tool_search`, or `extension` — call them directly instead.";

    private string AvailableNames()
    {
        var names = new StringBuilder(128);
        var shown = 0;
        foreach (var name in Names)
        {
            if (shown >= ListedNames)
            {
                names.Append(", ...");
                break;
            }

            if (shown > 0)
            {
                names.Append(", ");
            }

            names.Append(name);
            shown++;
        }

        return names.Length == 0 ? "(none)" : names.ToString();
    }

    private sealed record CallRef(int Number, string Tool, string? Subject);
}
