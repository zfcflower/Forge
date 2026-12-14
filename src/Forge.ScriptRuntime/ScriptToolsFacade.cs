using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Plugin.Sdk;
using Forge.Scripting.Tools;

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
/// the configured size.
/// <para>
/// The same metadata is what a script may read about itself: <see cref="List"/> and <see cref="Describe"/> report the
/// callable names and one tool's side effect, description and argument schema from this run's declarations. That is why
/// the <c>run_code</c> tool definition in the model prompt carries no per-tool schema list: a script looks a tool up by
/// name when it needs it, at no cost to every turn's prompt.
/// </para>
/// </summary>
public sealed class ToolsFacade : IDisposable
{
    /// <summary>The script's own tool on the main side; a script can never call it (no recursion).</summary>
    public const string ReservedToolName = "run_code";

    private const int ListedNames = 40;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly IHostFacade host;
    private readonly IScriptHostFacade? scriptHost;
    private readonly Dictionary<string, ToolDeclaration> callable;
    private readonly ulong callableMask;
    private readonly SemaphoreSlim slots;
    private readonly int maxResultChars;
    private readonly CancellationToken ct;

    /// <summary>
    /// Which call produced a value: its text, or the exception it threw, keyed by reference. Weak keys, so a result stays
    /// alive exactly as long as the script (or the log) still holds it, and there is no cap to tune. This is the only proof
    /// available that a value logged later belongs to a particular call - the alternative, guessing from the value, is what
    /// a header must not do.
    /// </summary>
    private readonly ConditionalWeakTable<object, CallRef> calls = new();

    internal static readonly JsonElement EmptyObjectElement = ParseEmptyObject();

    internal ToolsFacade(
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools,
        int maxConcurrency,
        int maxResultChars,
        CancellationToken ct)
    {
        this.host = host;
        scriptHost = host as IScriptHostFacade;
        this.maxResultChars = maxResultChars;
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
    }

    /// <summary>The names this script may call, ordinal-sorted. Read-only: it reports this run's declarations and calls nothing.</summary>
    public IReadOnlyList<string> List()
    {
        var names = new string[callable.Count];
        var index = 0;
        foreach (var name in callable.Keys)
        {
            names[index++] = name;
        }

        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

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
    /// Strongly-typed, non-throwing tool call. Parameter names, types and required fields are checked at compile time;
    /// runtime parameter rules (<see cref="IScriptToolRequest.Validate"/>) and tool availability are checked with zero
    /// allocation before any IPC call.
    /// </summary>
    public ValueTask<ToolResult<string>> Call<TRequest>(in TRequest request, CancellationToken ct = default)
        where TRequest : struct, IScriptToolRequest
    {
        if (request.Validate() is { } validationError)
        {
            return ValueTask.FromResult(ToolResult<string>.Fail(validationError));
        }

        var toolName = TRequest.ToolName;
        if (!IsCallable<TRequest>())
        {
            return ValueTask.FromResult(ToolResult<string>.Fail(UnknownToolMessage(toolName)));
        }

        if (scriptHost is not null && (!ct.CanBeCanceled || ct == this.ct))
        {
            if (this.ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ToolResult<string>>(this.ct);
            }

            // Serialized before the permit is taken: a writer failure then costs this call, not one of the run's
            // concurrency permits, which no later call would ever get back.
            var utf8 = ScriptJsonBuffer.Write(in request);
            if (slots.Wait(0, this.ct))
            {
                ValueTask<HostToolResult> callTask;
                try
                {
                    callTask = scriptHost.CallToolUtf8Async(toolName, utf8, this.ct);
                }
                catch (OperationCanceledException) when (this.ct.IsCancellationRequested)
                {
                    slots.Release();
                    throw;
                }
                catch (Exception ex)
                {
                    slots.Release();
                    return ValueTask.FromResult(ToolResult<string>.Fail(HostFailureMessage(toolName, ex)));
                }

                if (callTask.IsCompletedSuccessfully)
                {
                    slots.Release();
                    return ValueTask.FromResult(CompleteTypedResult(toolName, request.Subject, callTask.Result));
                }

                return CompleteTypedAsync(callTask, toolName, request.Subject);
            }
        }

        return InvokeTypedSlowAsync(request, ct);
    }

    /// <summary>Non-throwing dynamic tool call with no arguments.</summary>
    public ValueTask<ToolResult<string>> TryCall(string toolName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (TryValidateToolName(toolName) is { } denied)
        {
            return ValueTask.FromResult(ToolResult<string>.Fail(denied));
        }

        return TryInvokeUtf8Async(toolName, ScriptJsonBuffer.EmptyObjectUtf8, null, ct);
    }

    /// <summary>Non-throwing dynamic tool call with an argument object or <see cref="JsonElement"/>.</summary>
    public ValueTask<ToolResult<string>> TryCall(string toolName, object? arguments, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (TryValidateToolName(toolName) is { } denied)
        {
            return ValueTask.FromResult(ToolResult<string>.Fail(denied));
        }

        ReadOnlyMemory<byte> utf8;
        try
        {
            utf8 = ScriptJsonBuffer.WriteObject(toolName, arguments, JsonOptions);
        }
        catch (ToolCallException ex)
        {
            return ValueTask.FromResult(ToolResult<string>.Fail(ex.Message));
        }

        if (!ct.CanBeCanceled || ct == this.ct)
        {
            if (this.ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ToolResult<string>>(this.ct);
            }

            if (scriptHost is not null && slots.Wait(0, this.ct))
            {
                var subject = ToolCallSubject.OfUtf8(utf8.Span);
                ValueTask<HostToolResult> callTask;
                try
                {
                    callTask = scriptHost.CallToolUtf8Async(toolName, utf8, this.ct);
                }
                catch (OperationCanceledException) when (this.ct.IsCancellationRequested)
                {
                    slots.Release();
                    throw;
                }
                catch (Exception ex)
                {
                    slots.Release();
                    return ValueTask.FromResult(ToolResult<string>.Fail(HostFailureMessage(toolName, ex)));
                }

                if (callTask.IsCompletedSuccessfully)
                {
                    slots.Release();
                    return ValueTask.FromResult(CompleteTypedResult(toolName, subject, callTask.Result, subjectNormalized: true));
                }

                return CompleteTypedAsync(callTask, toolName, subject, subjectNormalized: true);
            }
        }

        // Snapshot before awaiting semaphore so caller-owned JsonDocument/buffer can be disposed safely.
        var owned = utf8.Length == 0 ? utf8 : utf8.ToArray();
        return TryInvokeUtf8Async(toolName, owned, ToolCallSubject.OfUtf8(owned.Span), ct);
    }

    /// <summary>Non-throwing dynamic tool call deserializing the response into <typeparamref name="T"/>.</summary>
    public ValueTask<ToolResult<T>> TryCall<T>(string toolName, CancellationToken ct = default) =>
        DeserializeTryCallAsync<T>(toolName, TryCall(toolName, ct));

    /// <summary>Non-throwing dynamic tool call deserializing the response into <typeparamref name="T"/>.</summary>
    public ValueTask<ToolResult<T>> TryCall<T>(string toolName, object? arguments, CancellationToken ct = default) =>
        DeserializeTryCallAsync<T>(toolName, TryCall(toolName, arguments, ct));

    /// <summary>
    /// Awaits a batch of typed tool calls without throwing when individual items return
    /// <see cref="ToolResult{T}.IsSuccess"/> = <see langword="false"/>. Every call in the batch has already started when its
    /// <see cref="ValueTask{TResult}"/> was created (that is how an inner call starts), so awaiting the items one after
    /// another still runs them concurrently; a ValueTask that was never started is the one case this awaits in turn.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public ValueTask<ToolResult<T>[]> WhenAll<T>(params ValueTask<ToolResult<T>>[] calls)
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
            var results = new ToolResult<T>[calls.Length];
            for (var i = 0; i < calls.Length; i++)
            {
                results[i] = calls[i].Result;
            }

            return ValueTask.FromResult(results);
        }

        return AwaitAllArrayAsync(calls);
    }

    /// <summary>
    /// Awaits a sequence of typed tool calls, with the same "already started, so order of awaiting is not order of running"
    /// rule as the array overload; the sequence is materialized once.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public ValueTask<ToolResult<T>[]> WhenAll<T>(IEnumerable<ValueTask<ToolResult<T>>> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return WhenAll(calls is ValueTask<ToolResult<T>>[] array ? array : [.. calls]);
    }

    /// <summary>Awaits a batch of throwing <see cref="Task{T}"/> calls (such as built-in helpers or dynamic <see cref="Call(string, object?)"/>).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public Task<T[]> WhenAll<T>(params Task<T>[] calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return Task.WhenAll(calls);
    }

    /// <summary>Awaits a sequence of throwing <see cref="Task{T}"/> calls (such as built-in helpers or dynamic <see cref="Call(string, object?)"/>).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts reach this through the Tools instance property (ScriptGlobals.Tools).")]
    public Task<T[]> WhenAll<T>(IEnumerable<Task<T>> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return Task.WhenAll(calls);
    }

    private static async ValueTask<ToolResult<T>[]> AwaitAllArrayAsync<T>(ValueTask<ToolResult<T>>[] calls)
    {
        var results = new ToolResult<T>[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            results[i] = await calls[i].ConfigureAwait(false);
        }

        return results;
    }

    public Task<string> Call(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ValidateToolName(toolName);
        if (scriptHost is not null && slots.Wait(0))
        {
            // Nothing to serialize: the empty object is a fixed buffer, so the fast path has no failure before the call.
            return InvokeDynamicWithSlotAsync(toolName, ScriptJsonBuffer.EmptyObjectUtf8, null);
        }

        return InvokeUtf8ThrowingAsync(toolName, ScriptJsonBuffer.EmptyObjectUtf8, null);
    }

    public Task<string> Call(string toolName, object? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ValidateToolName(toolName);
        var utf8 = ScriptJsonBuffer.WriteObject(toolName, arguments, JsonOptions);
        if (scriptHost is not null && slots.Wait(0))
        {
            var subject = ToolCallSubject.OfUtf8(utf8.Span);
            return InvokeDynamicWithSlotAsync(toolName, utf8, subject);
        }

        var owned = utf8.Length == 0 ? utf8 : utf8.ToArray();
        return InvokeUtf8ThrowingAsync(toolName, owned, ToolCallSubject.OfUtf8(owned.Span));
    }

    public Task<T> Call<T>(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        return DeserializeCallAsync<T>(toolName, Call(toolName));
    }

    public Task<T> Call<T>(string toolName, object? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        return DeserializeCallAsync<T>(toolName, Call(toolName, arguments));
    }

    /// <summary>
    /// Shared built-in helper path used by <see cref="ScriptGlobals"/> one-line calls: validates parameters locally,
    /// checks availability via the 64-bit bitmask, serializes directly to UTF-8, and throws <see cref="ToolCallException"/>
    /// on failure to preserve one-line helper ergonomics.
    /// </summary>
    internal Task<string> InvokeBuiltInAsync<TRequest>(in TRequest request)
        where TRequest : struct, IScriptToolRequest
    {
        if (request.Validate() is { } validationError)
        {
            return Task.FromException<string>(new ToolCallException(TRequest.ToolName, validationError));
        }

        if (!IsCallable<TRequest>())
        {
            return Task.FromException<string>(new ToolCallException(TRequest.ToolName, UnknownToolMessage(TRequest.ToolName)));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(ct);
        }

        // Serialized before the permit (see Call<TRequest>): a writer failure must not cost the run a concurrency permit.
        // The slow path serializes again on the thread it lands on, which is why it gets the request rather than these bytes.
        var utf8 = ScriptJsonBuffer.Write(in request);
        if (scriptHost is not null && slots.Wait(0))
        {
            return InvokeBuiltInWithSlotAsync(TRequest.ToolName, request.Subject, utf8);
        }

        return InvokeBuiltInSlowAsync(request);
    }

    private Task<string> InvokeBuiltInWithSlotAsync(string toolName, string? rawSubject, ReadOnlyMemory<byte> utf8)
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
            return Task.FromException<string>(new ToolCallException(toolName, HostFailureMessage(toolName, ex)));
        }

        if (callTask.IsCompletedSuccessfully)
        {
            slots.Release();
            try
            {
                return Task.FromResult(CompleteThrowingResult(toolName, rawSubject, subjectNormalized: false, callTask.Result));
            }
            catch (ToolCallException ex)
            {
                return Task.FromException<string>(ex);
            }
        }

        return AwaitThrowingResultAsync(callTask, toolName, rawSubject, subjectNormalized: false);
    }

    private Task<string> InvokeDynamicWithSlotAsync(string toolName, ReadOnlyMemory<byte> utf8, string? normalizedSubject)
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
            return Task.FromException<string>(new ToolCallException(toolName, HostFailureMessage(toolName, ex)));
        }

        if (callTask.IsCompletedSuccessfully)
        {
            slots.Release();
            try
            {
                return Task.FromResult(CompleteThrowingResult(toolName, normalizedSubject, subjectNormalized: true, callTask.Result));
            }
            catch (ToolCallException ex)
            {
                return Task.FromException<string>(ex);
            }
        }

        return AwaitThrowingResultAsync(callTask, toolName, normalizedSubject, subjectNormalized: true);
    }

    private async Task<string> AwaitThrowingResultAsync(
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ToolCallException(toolName, HostFailureMessage(toolName, ex));
        }
        finally
        {
            slots.Release();
        }

        return CompleteThrowingResult(toolName, subject, subjectNormalized, result);
    }

    private async Task<string> InvokeBuiltInSlowAsync<TRequest>(TRequest request)
        where TRequest : struct, IScriptToolRequest
    {
        ct.ThrowIfCancellationRequested();
        await slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var utf8 = ScriptJsonBuffer.Write(in request);
            HostToolResult result;
            try
            {
                result = scriptHost is not null
                    ? await scriptHost.CallToolUtf8Async(TRequest.ToolName, utf8, ct).ConfigureAwait(false)
                    : await host.CallToolAsync(TRequest.ToolName, ScriptJsonBuffer.ToElement(utf8), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ToolCallException(TRequest.ToolName, HostFailureMessage(TRequest.ToolName, ex));
            }

            return CompleteThrowingResult(TRequest.ToolName, request.Subject, subjectNormalized: false, result);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task<string> InvokeUtf8ThrowingAsync(string toolName, ReadOnlyMemory<byte> utf8, string? normalizedSubject)
    {
        ct.ThrowIfCancellationRequested();
        await slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            HostToolResult result;
            try
            {
                result = scriptHost is not null
                    ? await scriptHost.CallToolUtf8Async(toolName, utf8, ct).ConfigureAwait(false)
                    : await host.CallToolAsync(toolName, ScriptJsonBuffer.ToElement(utf8), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ToolCallException(toolName, HostFailureMessage(toolName, ex));
            }

            return CompleteThrowingResult(toolName, normalizedSubject, subjectNormalized: true, result);
        }
        finally
        {
            slots.Release();
        }
    }

    private async ValueTask<ToolResult<string>> InvokeTypedSlowAsync<TRequest>(TRequest request, CancellationToken callerCt)
        where TRequest : struct, IScriptToolRequest
    {
        var link = callerCt.CanBeCanceled && callerCt != ct;
        CancellationTokenSource? linked = link ? CancellationTokenSource.CreateLinkedTokenSource(ct, callerCt) : null;
        var token = linked?.Token ?? ct;
        try
        {
            token.ThrowIfCancellationRequested();
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var utf8 = ScriptJsonBuffer.Write(in request);
                HostToolResult result;
                try
                {
                    result = scriptHost is not null
                        ? await scriptHost.CallToolUtf8Async(TRequest.ToolName, utf8, token).ConfigureAwait(false)
                        : await host.CallToolAsync(TRequest.ToolName, ScriptJsonBuffer.ToElement(utf8), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return ToolResult<string>.Fail(HostFailureMessage(TRequest.ToolName, ex));
                }

                return CompleteTypedResult(TRequest.ToolName, request.Subject, result);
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

    private async ValueTask<ToolResult<string>> TryInvokeUtf8Async(
        string toolName,
        ReadOnlyMemory<byte> utf8,
        string? normalizedSubject,
        CancellationToken callerCt)
    {
        var link = callerCt.CanBeCanceled && callerCt != ct;
        CancellationTokenSource? linked = link ? CancellationTokenSource.CreateLinkedTokenSource(ct, callerCt) : null;
        var token = linked?.Token ?? ct;
        try
        {
            token.ThrowIfCancellationRequested();
            await slots.WaitAsync(token).ConfigureAwait(false);
            try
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
                    return ToolResult<string>.Fail(HostFailureMessage(toolName, ex));
                }

                return CompleteTypedResult(toolName, normalizedSubject, result, subjectNormalized: true);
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

    private async ValueTask<ToolResult<string>> CompleteTypedAsync(
        ValueTask<HostToolResult> callTask,
        string toolName,
        string? subject,
        bool subjectNormalized = false)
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
            return ToolResult<string>.Fail(HostFailureMessage(toolName, ex));
        }
        finally
        {
            slots.Release();
        }

        return CompleteTypedResult(toolName, subject, result, subjectNormalized);
    }

    private ToolResult<string> CompleteTypedResult(
        string toolName,
        string? subject,
        HostToolResult result,
        bool subjectNormalized = false)
    {
        var content = TextBounds.Truncate(result.Content ?? string.Empty, maxResultChars, "tool result");
        if (result.Index > 0 && content.Length > 0)
        {
            var normalized = subjectNormalized || string.IsNullOrEmpty(subject)
                ? subject
                : ToolCallSubject.OneLine(subject);
            calls.AddOrUpdate(content, new CallRef(result.Index, toolName, normalized));
        }

        return result.IsError ? ToolResult<string>.Fail(content) : ToolResult<string>.Ok(content);
    }

    private string CompleteThrowingResult(
        string toolName,
        string? subject,
        bool subjectNormalized,
        HostToolResult result)
    {
        var content = TextBounds.Truncate(result.Content ?? string.Empty, maxResultChars, "tool result");
        if (result.Index > 0 && content.Length > 0)
        {
            var normalized = subjectNormalized || string.IsNullOrEmpty(subject)
                ? subject
                : ToolCallSubject.OneLine(subject);
            var call = new CallRef(result.Index, toolName, normalized);
            calls.AddOrUpdate(content, call);
            if (result.IsError)
            {
                var failure = new ToolCallException(toolName, content);
                calls.AddOrUpdate(failure, call);
                throw failure;
            }

            return content;
        }

        if (result.IsError)
        {
            throw new ToolCallException(toolName, content);
        }

        return content;
    }

    private bool IsCallable<TRequest>()
        where TRequest : struct, IScriptToolRequest
    {
        var slot = TRequest.BuiltInSlot;
        return slot >= 0
            ? (callableMask & (1UL << slot)) != 0
            : callable.ContainsKey(TRequest.ToolName);
    }

    private void ValidateToolName(string toolName)
    {
        if (string.Equals(toolName, ReservedToolName, StringComparison.Ordinal))
        {
            throw new ToolCallException(
                toolName,
                $"{ReservedToolName} cannot call itself; call the underlying tools directly.",
                denied: true);
        }

        if (!callable.ContainsKey(toolName))
        {
            throw new ToolCallException(toolName, UnknownToolMessage(toolName));
        }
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

    /// <summary>The call a value came from, as <c>call #4: read src/a.cs</c>; null when the value is not one a numbered call
    /// returned (a literal, a rewritten string, or a call the caller does not number).</summary>
    internal string? CallLabel(object? value)
    {
        if (value is null || !calls.TryGetValue(value, out var call))
        {
            return null;
        }

        // Labelled as a call, with a colon: a bare `#4 read src/a.cs` sat next to the log number as two unlabelled numerals.
        return string.IsNullOrEmpty(call.Subject)
            ? string.Create(CultureInfo.InvariantCulture, $"call #{call.Number}: {call.Tool}")
            : string.Create(CultureInfo.InvariantCulture, $"call #{call.Number}: {call.Tool} {call.Subject}");
    }

    private static async Task<T> DeserializeCallAsync<T>(string toolName, Task<string> callTask)
    {
        var text = await callTask.ConfigureAwait(false);
        if (typeof(T) == typeof(string))
        {
            return (T)(object)text;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException(
                toolName,
                $"The result of '{toolName}' is not JSON that fits {typeof(T).Name}: {ex.Message}. Parse it yourself with Tools.Json<T>.");
        }
    }

    private static async ValueTask<ToolResult<T>> DeserializeTryCallAsync<T>(string toolName, ValueTask<ToolResult<string>> callTask)
    {
        var raw = await callTask.ConfigureAwait(false);
        if (!raw.IsSuccess)
        {
            return ToolResult<T>.Fail(raw.Error ?? "Tool call failed.");
        }

        var text = raw.Value ?? string.Empty;
        if (typeof(T) == typeof(string))
        {
            return ToolResult<T>.Ok((T)(object)text);
        }

        try
        {
            return ToolResult<T>.Ok(JsonSerializer.Deserialize<T>(text, JsonOptions)!);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return ToolResult<T>.Fail(
                $"The result of '{toolName}' is not JSON that fits {typeof(T).Name}: {ex.Message}. Parse it yourself with Tools.Json<T>.");
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts call it as Tools.Json(...), where Tools is an instance property; static would not compile.")]
    public JsonElement Json(string json) => Json<JsonElement>(json);

    /// <summary>
    /// Parses JSON text into <typeparamref name="T"/>, exactly as <c>Tools.Json&lt;T&gt;(text)</c> in the tool description and
    /// the built-in skills promise. It stays an instance member (CA1822 suppressed below): a script reaches the facade through
    /// <see cref="ScriptGlobals.Tools"/>, so a static member would be CS0176 for every script that calls it the documented way.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts call it as Tools.Json<T>(...), where Tools is an instance property; static would not compile.")]
    public T Json<T>(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            if (typeof(T) == typeof(JsonElement))
            {
                using var document = JsonDocument.Parse(json);
                return (T)(object)document.RootElement.Clone();
            }

            return JsonSerializer.Deserialize<T>(json, JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException("json", $"Text is not JSON that fits {typeof(T).Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The one sentence an unknown name needs: a script cannot call the harness's own tools, and a model that reached for
    /// <c>git_diff</c> or <c>read_session</c> inside a script was not making a typo - it was using the tool it wanted in the
    /// wrong place. Naming that directly costs one line and saves the whole script it would otherwise re-send.
    /// </summary>
    private const string NotCallable =
        "Scripts cannot call the harness's own tools (session, agent tree, code mode itself, retrieval, `git_diff`, git write "
        + "tools, review comments, extension authoring): call those directly instead.";

    private string AvailableNames()
    {
        var names = new StringBuilder(128);
        var sorted = List();
        var shown = 0;
        foreach (var name in sorted)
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

    /// <summary>Releases the tool-call concurrency slots. The harness owns one facade per run and disposes it once the
    /// run has settled; a run abandoned to a still-running script is deliberately not disposed, exactly like its token
    /// source, because that script still calls tools through this facade.</summary>
    public void Dispose() => slots.Dispose();

    /// <summary>One inner call as a log block header names it.</summary>
    private sealed record CallRef(int Number, string Tool, string? Subject);
}
