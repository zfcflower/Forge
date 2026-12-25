using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

namespace Forge.App.Tests;

/// <summary>
/// A scripted ACP agent over two in-memory pipes. It answers <c>initialize</c>, <c>session/new</c>,
/// <c>session/set_config_option</c> and <c>session/close</c> the way <c>agy</c> 1.5.28 does, and runs whatever a test's
/// <see cref="PromptHandler"/> says for <c>session/prompt</c> — chunks, permission requests, a stop reason. No process, no
/// network, no clock: the same bytes every run.
/// </summary>
internal sealed class FakeAcpAgent : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly Pipe toClient = new();
    private readonly Pipe toAgent = new();
    private readonly Stream clientInput;
    private readonly Stream clientOutput;
    private readonly Stream agentInput;
    private readonly Stream agentOutput;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly List<(string Method, JsonElement Params)> received = [];
    private readonly Lock receivedGate = new();
    private readonly Task loop;
    private readonly TaskCompletionSource cancelObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, PendingPrompt> activePrompts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> sessionCancelObserved = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<Task> hookTasks = [];
    private readonly ConcurrentQueue<Exception> hookExceptions = new();
    private int requestIds;
    private int sessionIds;

    public FakeAcpAgent()
    {
        clientInput = toClient.Reader.AsStream();
        clientOutput = toAgent.Writer.AsStream();
        agentInput = toAgent.Reader.AsStream();
        agentOutput = toClient.Writer.AsStream();
        loop = Task.Run(RunAsync);
    }

    /// <summary>What the agent does for one <c>session/prompt</c>; the default answers one chunk and ends the turn.</summary>
    public Func<FakePrompt, Task>? PromptHandler { get; set; }

    /// <summary>Optional hook run before answering <c>session/new</c> (e.g., to pause deterministically mid-session creation).</summary>
    public Func<string, Task>? OnNewSessionAsync { get; set; }

    /// <summary>Optional hook run before answering <c>session/load</c> (e.g., to stream replayed history updates).</summary>
    public Func<string, Task>? OnLoadSessionAsync { get; set; }

    /// <summary>The model and thinking level a fresh session starts on; a session keeps its own once it exists.</summary>
    public string Model { get; set; } = "gemini-4-neon";

    public string? Thinking { get; set; } = "high";

    /// <summary>Optional custom <c>thought_level</c> wire values advertised by the scripted sessions.</summary>
    public string[]? ThinkingLevels { get; set; }

    /// <summary>
    /// Per-session model and thinking state: an agent serves several sessions at once and each one keeps its own model and
    /// thinking level. A session this agent never created (a <c>session/load</c> of a session that outlived a connection)
    /// starts on <see cref="Model"/>/<see cref="Thinking"/>. Each value is immutable, so a reader never sees a half-applied
    /// change.
    /// </summary>
    private readonly ConcurrentDictionary<string, FakeSessionState> sessions = new(StringComparer.Ordinal);

    /// <summary>Fails the next <c>session/load</c> by dropping the connection, as a transient agent crash would.</summary>
    public bool CrashOnNextLoad { get; set; }

    /// <summary>True once a <c>session/cancel</c> notification arrived.</summary>
    public bool CancelRequested { get; private set; }

    /// <summary>Completes when the <c>session/cancel</c> notification has been read; the client's write only reached the pipe.</summary>
    public Task WhenCancelObservedAsync() => cancelObserved.Task;

    /// <summary>Whether the connection is closed for further prompts (a crashed agent).</summary>
    public bool CrashOnNextPrompt { get; set; }

    /// <summary>False reproduces an agent that ignores <c>session/cancel</c>: the turn stays open, so the client must kill it.</summary>
    public bool HonorCancel { get; set; } = true;

    /// <summary>Specific ACP session ids that ignore <c>session/cancel</c> while other sessions still honor it.</summary>
    public HashSet<string> IgnoreCancelSessions { get; } = new(StringComparer.Ordinal);

    /// <summary>Completes when <c>session/cancel</c> for <paramref name="sessionId"/> arrives.</summary>
    public Task WhenSessionCancelObservedAsync(string sessionId) =>
        sessionCancelObserved.GetOrAdd(sessionId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Fails the next <c>session/new</c> with a JSON-RPC error, as a refused session creation would.</summary>
    public bool FailNextNewSession { get; set; }

    /// <summary>The error code and message of <see cref="FailNextNewSession"/>.</summary>
    public int NewSessionFailureCode { get; set; } = -32603;

    public string NewSessionFailureMessage { get; set; } = "the session could not be created";

    /// <summary>The <c>authMethods</c> the initialize answer advertises.</summary>
    public object[] AuthMethods { get; set; } = [];

    /// <summary>The result object the <c>authenticate</c> request answers with.</summary>
    public object? AuthenticateResult { get; set; } = new { };

    /// <summary>What the client's input produced, in order; the params are clones.</summary>
    public IReadOnlyList<(string Method, JsonElement Params)> Received
    {
        get
        {
            lock (receivedGate)
            {
                return [.. received];
            }
        }
    }

    public Stream ClientInput => clientInput;

    public Stream ClientOutput => clientOutput;

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await toAgent.Writer.CompleteAsync();
        await toClient.Writer.CompleteAsync();
        try
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
        }

        if (!hookTasks.IsEmpty)
        {
            try
            {
                await Task.WhenAll(hookTasks).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }
        }

        lifetime.Dispose();
        if (!hookExceptions.IsEmpty)
        {
            throw new AggregateException("One or more FakeAcpAgent session hooks threw an exception.", [.. hookExceptions]);
        }
    }

    /// <summary>Ends the connection as a crashed agent would: the client's next read sees the output end.</summary>
    public async Task CrashAsync()
    {
        await toClient.Writer.CompleteAsync();
        try
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
        }
    }

    private async Task RunAsync()
    {
        using var reader = new StreamReader(agentInput, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        try
        {
            while (await reader.ReadLineAsync(lifetime.Token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (document)
                {
                    var root = document.RootElement;
                    if (root.TryGetProperty("method", out var methodElement))
                    {
                        HandleRequest(methodElement.GetString() ?? string.Empty, root);
                    }
                    else if (root.TryGetProperty("id", out var idElement) && pending.TryRemove(idElement.GetString() ?? string.Empty, out var reply))
                    {
                        reply.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            foreach (var reply in pending.Values)
            {
                reply.TrySetException(new IOException("The fake agent stopped."));
            }
        }
    }

    private void HandleRequest(string method, JsonElement root)
    {
        var id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : (JsonElement?)null;
        var parameters = root.TryGetProperty("params", out var paramsElement) ? paramsElement.Clone() : default;
        lock (receivedGate)
        {
            received.Add((method, parameters));
        }

        switch (method)
        {
            case "initialize":
                Respond(id, new { protocolVersion = 1, agentCapabilities = new { }, authMethods = AuthMethods });
                return;
            case "session/new":
                if (FailNextNewSession)
                {
                    FailNextNewSession = false;
                    RespondError(id, NewSessionFailureCode, NewSessionFailureMessage);
                    return;
                }

                string createdSessionId;
                do
                {
                    createdSessionId = "s-" + Interlocked.Increment(ref sessionIds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                while (sessions.ContainsKey(createdSessionId));

                State(createdSessionId);
                var newResult = new { sessionId = createdSessionId, configOptions = ConfigOptions(createdSessionId) };
                if (OnNewSessionAsync is { } onNew)
                {
                    RunSessionHook(id, () => onNew(createdSessionId), newResult);
                }
                else
                {
                    Respond(id, newResult);
                }

                return;
            case "session/load":
                if (CrashOnNextLoad)
                {
                    CrashOnNextLoad = false;
                    _ = CrashAsync();
                    return;
                }

                var loadedSessionId = SessionIdOf(parameters);
                State(loadedSessionId);
                var loadResult = new { sessionId = loadedSessionId, configOptions = ConfigOptions(loadedSessionId) };
                if (OnLoadSessionAsync is { } onLoad)
                {
                    RunSessionHook(id, () => onLoad(loadedSessionId), loadResult);
                }
                else
                {
                    Respond(id, loadResult);
                }

                return;
            case "authenticate":
                Respond(id, AuthenticateResult ?? new { });
                return;
            case "session/set_config_option":
                if (!TryApplyOption(parameters, out var error))
                {
                    RespondError(id, -32602, error);
                    return;
                }

                Respond(id, new { configOptions = ConfigOptions(SessionIdOf(parameters)) });
                return;
            case "session/close":
                sessions.TryRemove(SessionIdOf(parameters), out _);
                Respond(id, new { });
                return;
            case "session/prompt":
                if (CrashOnNextPrompt)
                {
                    _ = CrashAsync();
                    return;
                }

                var promptSessionId = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("sessionId", out var session)
                    ? session.GetString() ?? "s-1"
                    : "s-1";
                var pendingPrompt = new PendingPrompt(id?.Clone(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                activePrompts[promptSessionId] = pendingPrompt;
                _ = Task.Run(() => RunPromptAsync(id, promptSessionId, pendingPrompt));
                return;
            case "session/cancel":
                CancelRequested = true;
                cancelObserved.TrySetResult();
                var cancelSession = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("sessionId", out var cancelSessionEl)
                    ? cancelSessionEl.GetString()
                    : null;
                if (cancelSession is not null)
                {
                    sessionCancelObserved.GetOrAdd(cancelSession, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    if (HonorCancel && !IgnoreCancelSessions.Contains(cancelSession) && activePrompts.TryRemove(cancelSession, out var active))
                    {
                        active.Signal.TrySetResult();
                        if (active.Id is { } activeId)
                        {
                            _ = FinishAsync(activeId, "cancelled", new { inputTokens = 1, outputTokens = 1 });
                        }
                    }
                }
                else if (HonorCancel)
                {
                    foreach (var key in activePrompts.Keys.ToArray())
                    {
                        if (!IgnoreCancelSessions.Contains(key) && activePrompts.TryRemove(key, out var active))
                        {
                            active.Signal.TrySetResult();
                            if (active.Id is { } activeId)
                            {
                                _ = FinishAsync(activeId, "cancelled", new { inputTokens = 1, outputTokens = 1 });
                            }
                        }
                    }
                }

                return;
            case "$/cancel_request":
                return;
            default:
                RespondError(id, -32601, $"The fake agent has no '{method}'.");
                return;
        }
    }

    private async Task RunPromptAsync(JsonElement? id, string sessionId, PendingPrompt pendingPrompt)
    {
        try
        {
            if (PromptHandler is { } handler)
            {
                await handler(new FakePrompt(this, id, sessionId, pendingPrompt.Signal)).ConfigureAwait(false);
                return;
            }

            await SendUpdateAsync(sessionId, new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "delegated work done" } }).ConfigureAwait(false);
            await FinishAsync(id, "end_turn", new { inputTokens = 120, outputTokens = 8, thoughtTokens = 2, cachedReadTokens = 40 }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            activePrompts.TryRemove(new KeyValuePair<string, PendingPrompt>(sessionId, pendingPrompt));
        }
    }

    private sealed class PendingPrompt(JsonElement? id, TaskCompletionSource signal)
    {
        public JsonElement? Id { get; } = id;

        public TaskCompletionSource Signal { get; } = signal;
    }

    private bool TryApplyOption(JsonElement parameters, out string error)
    {
        error = string.Empty;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        var id = parameters.TryGetProperty("configId", out var config) ? config.GetString() : null;
        var value = parameters.TryGetProperty("value", out var chosen) ? chosen.GetString() : null;
        var sessionId = SessionIdOf(parameters);
        var state = State(sessionId);
        if (string.Equals(id, "model", StringComparison.Ordinal))
        {
            if (value is null || !Models.Contains(value, StringComparer.Ordinal))
            {
                error = $"Unknown model '{value}'.";
                return false;
            }

            // agy offers no thinking level for the orchestrators; the fake reports the same shape so a test can rely on it.
            sessions.AddOrUpdate(
                sessionId,
                _ => new FakeSessionState(value, Levels(value).Length == 0 ? null : Thinking ?? "high"),
                (_, current) => new FakeSessionState(value, Levels(value).Length == 0 ? null : current.Thinking ?? "high"));
            return true;
        }

        if (string.Equals(id, "thought_level", StringComparison.Ordinal))
        {
            if (value is null || !Levels(state.Model).Contains(value, StringComparer.Ordinal))
            {
                error = $"Thinking level \"{value}\" is not offered for model \"{state.Model}\".";
                return false;
            }

            sessions.AddOrUpdate(
                sessionId,
                _ => new FakeSessionState(Model, value),
                (_, current) => current with { Thinking = value });
        }

        return true;
    }

    private static readonly string[] Models = ["gemini-4-neon", "gemini-4-carbon", "gemini-4-hydrogen", "gemini-pro-orchestrator-neon", "claude-opus-5-5"];

    private string[] Levels(string model) => ThinkingLevels ?? (model switch
    {
        "gemini-pro-orchestrator-neon" => [],
        "gemini-4-carbon" => ["low", "medium", "high"],
        _ => ["low", "medium", "high", "xhigh"],
    });

    private static string SessionIdOf(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("sessionId", out var session)
        && session.GetString() is { Length: > 0 } id
            ? id
            : "s-1";

    private FakeSessionState State(string sessionId) =>
        sessions.GetOrAdd(sessionId, _ => new FakeSessionState(Model, Thinking));

    private object[] ConfigOptions(string sessionId)
    {
        var state = State(sessionId);
        var models = Models.Select(value => new { value, name = value }).ToArray();
        var thoughts = Levels(state.Model).Select(value => new { value, name = value }).ToArray();

        if (state.Thinking is null)
        {
            return [new { id = "model", name = "Model", category = "model", type = "select", currentValue = state.Model, options = models }];
        }

        return
        [
            new { id = "model", name = "Model", category = "model", type = "select", currentValue = state.Model, options = models },
            new { id = "thought_level", name = "Thinking Level", category = "thought_level", type = "select", currentValue = state.Thinking, options = thoughts },
        ];
    }

    /// <summary>One session's model and thinking level; replaced whole on a change, so a reader never sees half of one.</summary>
    private sealed record FakeSessionState(string Model, string? Thinking);

    internal Task SendUpdateAsync(string sessionId, object update) =>
        SendAsync(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId, update } });

    internal async Task<string?> RequestPermissionAsync(string? sessionId, object toolCall, object[] options)
    {
        var id = "req-" + Interlocked.Increment(ref requestIds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        object payload = sessionId is null
            ? new { toolCall, options }
            : new { sessionId, toolCall, options };
        await SendAsync(new { jsonrpc = "2.0", id, method = "session/request_permission", @params = payload }).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var registration = timeout.Token.Register(() => reply.TrySetCanceled());
        var result = await reply.Task.ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("outcome", out var outcome)
            && outcome.ValueKind == JsonValueKind.Object
            && outcome.TryGetProperty("outcome", out var kind)
            && kind.GetString() == "selected"
            && outcome.TryGetProperty("optionId", out var option))
        {
            return option.GetString();
        }

        return null;
    }

    internal Task FinishAsync(JsonElement? id, string stopReason, object? usage) =>
        RespondAsync(id, new { stopReason, usage });

    private void Respond(JsonElement? id, object result) => _ = RespondAsync(id, result);

    private void RunSessionHook(JsonElement? id, Func<Task> hook, object successResult)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await hook().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                hookExceptions.Enqueue(exception);
                await SendAsync(new { jsonrpc = "2.0", id = id?.Clone(), error = new { code = -32603, message = exception.Message } }).ConfigureAwait(false);
                return;
            }

            await RespondAsync(id, successResult).ConfigureAwait(false);
        });
        hookTasks.Add(task);
    }

    private void RespondError(JsonElement? id, int code, string message) =>
        _ = SendAsync(new { jsonrpc = "2.0", id = id?.Clone(), error = new { code, message } });

    private async Task RespondAsync(JsonElement? id, object result)
    {
        if (id is not { } value)
        {
            return;
        }

        await SendAsync(new { jsonrpc = "2.0", id = value.Clone(), result }).ConfigureAwait(false);
    }

    private async Task SendAsync(object message)
    {
        var json = JsonSerializer.Serialize(message, Json) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);
        await writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await agentOutput.WriteAsync(bytes).ConfigureAwait(false);
            await agentOutput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client is gone.
        }
        finally
        {
            writeLock.Release();
        }
    }
}

/// <summary>One <c>session/prompt</c> a test scripts: what to stream, what to ask, how to end.</summary>
internal sealed class FakePrompt(FakeAcpAgent agent, JsonElement? id, string sessionId, TaskCompletionSource signal)
{
    public string SessionId => sessionId;

    /// <summary>Completes when the fake receives <c>session/cancel</c>; the turn is then already ending with <c>cancelled</c>.</summary>
    public Task WhenCancelledAsync() => signal.Task;

    public Task ChunkAsync(string text) =>
        agent.SendUpdateAsync(sessionId, new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });

    public Task ThoughtAsync(string text) =>
        agent.SendUpdateAsync(sessionId, new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text } });

    public Task ToolCallAsync(string toolCallId, string title, string kind, string status, object? locations = null, object? args = null) =>
        agent.SendUpdateAsync(sessionId, new
        {
            sessionUpdate = "tool_call",
            toolCallId,
            title,
            kind,
            status,
            locations,
            rawInput = args,
        });

    public Task<string?> AskAsync(string toolCallId, string title, string kind, object? locations = null, object? args = null) =>
        agent.RequestPermissionAsync(
            sessionId,
            new { toolCallId, title, kind, status = "pending", locations, rawInput = args },
            [
                new { optionId = "allow", name = "Allow", kind = "allow_once" },
                new { optionId = "deny", name = "Deny", kind = "reject_once" },
            ]);

    public Task FinishAsync(string stopReason = "end_turn", long input = 120, long output = 8, long cached = 40) =>
        agent.FinishAsync(id, stopReason, new { inputTokens = input, outputTokens = output, thoughtTokens = 2, cachedReadTokens = cached });
}
