using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Acp.Protocol;
using Forge.Acp.Segments;

namespace Forge.Acp;

/// <summary>What one ACP provider channel needs: the process, the identity the session state belongs to, and the two bounds.</summary>
public sealed record AcpSessionOptions
{
    /// <summary>The executable to start (an installed agent path, <c>npx</c> or <c>uvx</c>).</summary>
    public required string Command { get; init; }

    /// <summary>Arguments passed after the executable.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Extra environment variables for the child; a null value removes one the parent had.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>The provider's data directory: injected as the agent's own configuration variable (or under XDG_* for an
    /// unknown agent), not part of the stored session identity.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>The ACP registry entry the provider was installed from, or null for a hand-filled command.</summary>
    public string? AgentId { get; init; }

    /// <summary>The installed version of the agent, or null when unknown.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>The Forge version sent as <c>clientInfo.version</c> in <c>initialize</c>.</summary>
    public string ClientVersion { get; init; } = "0.0.0";

    /// <summary>The Forge session this channel belongs to.</summary>
    public required string SessionId { get; init; }

    /// <summary>The connected provider this channel speaks for.</summary>
    public required string ProviderId { get; init; }

    /// <summary>The session's working directory (the agent's cwd; the ACP session is continued only in the same one).</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>The workspace branch the session is on; a different branch invalidates the agent session.</summary>
    public string? Branch { get; init; }

    /// <summary>How long a cancelled prompt has to answer <c>session/cancel</c> before the process tree is killed.</summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>The token usage one ACP prompt reported, as the agent named it; zeroes when it reported none.</summary>
public sealed record AcpPromptUsage(long InputTokens, long OutputTokens, long ThoughtTokens, long CachedReadTokens)
{
    public static AcpPromptUsage None { get; } = new(0, 0, 0, 0);

    /// <summary>The prompt's usage in Forge's own counters: thought tokens are output, cached reads are cache reads.</summary>
    public TokenUsage ToTokenUsage() =>
        new((int)Math.Min(int.MaxValue, InputTokens), (int)Math.Min(int.MaxValue, OutputTokens + ThoughtTokens), (int)Math.Min(int.MaxValue, CachedReadTokens));
}

/// <summary>The assistant text and reported usage of one standalone ACP prompt (the session title call).</summary>
public sealed record AcpCompletion(string Text, AcpPromptUsage Usage);

/// <summary>
/// One Forge session's ACP conversation: a lazily started agent child, one ACP session inside it, the segment mapper of the
/// prompt in flight, and the permission requests of that session answered through the delegate the agent loop bound.
/// <para>
/// The channel owns the whole conversation state (see <c>forge-acp</c> R2-R5): it resumes a stored agent session with
/// <c>session/resume</c> or <c>session/load</c> and falls back to <c>session/new</c> only when that is impossible; a prompt is
/// serialized; a cancel sends <c>session/cancel</c> and kills the process tree when the grace runs out; a dropped connection
/// fails every wait instead of parking the loop. There is no wall-clock bound on a turn.
/// </para>
/// </summary>
public sealed class AcpChannel : IAsyncDisposable
{
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(5);

    private readonly AcpSessionOptions options;
    private readonly IProviderSessionStore? store;
    private readonly Func<CancellationToken, Task<string?>>? transcriptSummary;
    private readonly Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>? connect;
    private readonly AcpSegmentMapper mapper = new();
    private readonly Channel<AcpDelivery> deliveries = Channel.CreateUnbounded<AcpDelivery>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock stateGate = new();
    private readonly SemaphoreSlim promptGate = new(1, 1);
    private readonly SemaphoreSlim clientGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TemporarySession> temporarySessions = new(StringComparer.Ordinal);

    private AcpClient? client;
    private IReadOnlyList<AcpAuthMethod> authMethods = [];
    private string? agentSessionId;
    private IReadOnlyList<AcpConfigOption> config = [];
    private ApprovalJudge? approval;
    private CancellationTokenSource? turnCancellation;
    private Task<JsonElement>? promptTask;
    private long promptGeneration;
    private AcpPromptUsage promptUsage = AcpPromptUsage.None;
    private string promptStopReason = "end_turn";
    private string? primer;
    private bool claimed;
    private int disposed;

    /// <param name="options">The process, identity and bounds of this channel.</param>
    /// <param name="store">Where the agent session state lives (<c>provider_sessions</c>); null keeps it in memory only.</param>
    /// <param name="transcriptSummary">Bounded summary of Forge's own transcript, prefixed to the first prompt when a fresh
    /// agent session replaces a continuation that failed; null means no summary is available.</param>
    public AcpChannel(
        AcpSessionOptions options,
        IProviderSessionStore? store = null,
        Func<CancellationToken, Task<string?>>? transcriptSummary = null)
        : this(options, store, transcriptSummary, connect: null)
    {
    }

    /// <param name="connect">Where the ACP client comes from; null starts the configured command as a child. The tests pass a
    /// scripted in-memory peer here, which is the only reason a channel is constructible without a process.</param>
    internal AcpChannel(
        AcpSessionOptions options,
        IProviderSessionStore? store,
        Func<CancellationToken, Task<string?>>? transcriptSummary,
        Func<Action<AcpServerMessage>, CancellationToken, Task<AcpClient>>? connect)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.WorkingDirectory);
        this.options = options;
        this.store = store;
        this.transcriptSummary = transcriptSummary;
        this.connect = connect;
        mapper.SegmentReady = segment => deliveries.Writer.TryWrite(new AcpDelivery(Volatile.Read(ref promptGeneration), segment, null));
        mapper.UsageUpdated = update => UsageUpdated?.Invoke(update);
        mapper.ConfigUpdated = updated => SetConfig(updated);
    }

    /// <summary>Raised when the agent reports a context occupancy through <c>usage_update</c>, on whichever thread read it.</summary>
    public event Action<AcpUsageUpdate>? UsageUpdated;

    /// <summary>Raised when the session's configuration options changed (a new model, a mode switch), on whichever thread read it.</summary>
    public event Action<IReadOnlyList<AcpConfigOption>>? ConfigChanged;

    /// <summary>The configuration options the session last reported (empty before the session exists).</summary>
    public IReadOnlyList<AcpConfigOption> Config => Volatile.Read(ref config);

    /// <summary>Raised when the agent asks for a permission this client cannot map (never: permission requests are answered).</summary>
    public Action<string>? Progress { get; set; }

    /// <summary>The usage the prompt that just ended reported.</summary>
    public AcpPromptUsage LastPromptUsage => promptUsage;

    /// <summary>The stop reason the prompt that just ended reported, as the agent spelled it.</summary>
    public string LastPromptStopReason => promptStopReason;

    /// <summary>Whether a prompt is currently in flight on this channel.</summary>
    public bool HasActivePrompt
    {
        get
        {
            lock (stateGate)
            {
                return promptTask is not null;
            }
        }
    }

    /// <summary>Where an agent process would be started (diagnostics and tests).</summary>
    public string Command => options.Command;

    /// <summary>The sign-in methods the agent reported in <c>initialize</c>; available once the client has started.</summary>
    public IReadOnlyList<AcpAuthMethod> AuthMethods => Volatile.Read(ref authMethods);

    /// <summary>The ACP session id inside the agent, or null before the first prompt started one.</summary>
    public string? AgentSessionId => Volatile.Read(ref agentSessionId);

    /// <summary>
    /// Binds the approval delegate one turn uses; disposing the result unbinds it and cancels a permission ask still waiting
    /// on a card, so a card never outlives the turn that asked it.
    /// </summary>
    public IDisposable BindApproval(ApprovalJudge approve)
    {
        ArgumentNullException.ThrowIfNull(approve);
        Volatile.Write(ref approval, approve);
        return new ApprovalBinding(this, approve);
    }

    /// <summary>
    /// Starts the agent and one fresh ACP session only, reads the <c>configOptions</c> it reports (the model list and the
    /// thinking steps of the current model) and closes the session again. This is what 「测试/刷新模型」 calls: no prompt is
    /// sent and no model is probed one by one. The session id is not stored: a probe never becomes the
    /// conversation a turn continues.
    /// </summary>
    public async Task<IReadOnlyList<AcpConfigOption>> ProbeAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        Claim();
        var started = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
        var created = await started.NewSessionAsync(options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        var id = AcpJson.GetString(created, "sessionId");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new AcpRefusalException("The ACP agent created a session without an id.");
        }

        AdoptConfig(created);
        try
        {
            await started.CloseSessionAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException)
        {
            ForgeLog.Info("acp", $"the probe session was not closed: {exception.Message}");
        }

        return Volatile.Read(ref config);
    }

    /// <summary>
    /// Sends the agent's own <c>authenticate</c> request for one advertised method. No session is needed; the caller disposes
    /// the channel when the sign-in flow ends.
    /// </summary>
    public async Task<JsonElement> AuthenticateAsync(string methodId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        ThrowIfDisposed();
        var started = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
        return await started.AuthenticateAsync(methodId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one standalone text prompt on a fresh temporary ACP session of this channel's agent (the hidden session-title
    /// call). The temporary session never uses or changes the conversation's agent session id, continuation state or
    /// segment mapper; its updates are routed by session id, any permission request it makes is rejected without a card,
    /// and the temporary session is closed when the prompt settles. An explicit model choice is applied to the temporary
    /// session only.
    /// </summary>
    public async Task<AcpCompletion> CompleteAsync(ModelSettings model, string promptText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(promptText);
        ThrowIfDisposed();
        Claim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var ct = linked.Token;
        var started = await EnsureClientAsync(ct).ConfigureAwait(false);
        var created = await started.NewSessionAsync(options.WorkingDirectory, ct).ConfigureAwait(false);
        var session = AcpJson.GetString(created, "sessionId");
        if (string.IsNullOrWhiteSpace(session))
        {
            throw new AcpRefusalException("The ACP agent created a session without an id.");
        }

        var temporary = new TemporarySession();
        temporarySessions[session] = temporary;
        try
        {
            try
            {
                await ApplyModelAsync(started, session, model, ReadConfig(created, []), ct).ConfigureAwait(false);
            }
            catch (AcpRefusalException exception)
            {
                // The temporary session keeps the agent's default model when the requested one is refused.
                ForgeLog.Info("acp", $"the temporary ACP session keeps its default model: {exception.Message}");
            }

            JsonElement result;
            try
            {
                result = await started.PromptAsync(session, promptText, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await TryCancelTemporaryAsync(started, session).ConfigureAwait(false);
                throw;
            }

            return new AcpCompletion(temporary.Text, ReadUsage(result));
        }
        finally
        {
            temporarySessions.TryRemove(session, out _);
            try
            {
                await started.CloseSessionAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                ForgeLog.Info("acp", $"the temporary ACP session was not closed: {exception.Message}");
            }
        }
    }

    private async Task TryCancelTemporaryAsync(AcpClient started, string session)
    {
        using var timeout = new CancellationTokenSource(options.CancelGrace);
        try
        {
            await started.CancelAsync(session, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The temporary session's connection is already gone.
        }
    }

    /// <summary>
    /// Starts one prompt (<c>session/prompt</c>) in the background: makes sure the process and the agent session exist,
    /// applies the model and thinking choice, and returns once the request is on the wire. Segments arrive through
    /// <see cref="NextSegmentAsync"/>; the prompt's end is what commits the final segment (see <see cref="AcpSegmentMapper"/>).
    /// A second prompt waits on the serial gate.
    /// </summary>
    public async Task StartPromptAsync(ModelSettings model, string promptText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(promptText);
        ThrowIfDisposed();
        await promptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            Claim();
            // Every prompt has its own generation: a delivery an earlier prompt left in the queue (a refused start, an
            // abandoned turn whose agent answered late) is never part of this turn's stream.
            var generation = Interlocked.Increment(ref promptGeneration);
            while (deliveries.Reader.TryRead(out _))
            {
            }

            var started = await EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSessionAsync(started, cancellationToken).ConfigureAwait(false);
            var session = agentSessionId ?? throw new AcpRefusalException("The ACP agent did not create a session.");
            await ApplyModelAsync(started, session, model, cancellationToken).ConfigureAwait(false);

            var body = promptText;
            if (Volatile.Read(ref primer) is { Length: > 0 } summary)
            {
                body = summary + "\n\n" + promptText;
                Volatile.Write(ref primer, null);
            }

            lock (stateGate)
            {
                promptUsage = AcpPromptUsage.None;
                promptStopReason = "end_turn";
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            lock (stateGate)
            {
                turnCancellation?.Dispose();
                turnCancellation = cancellation;
            }

            // The prompt request is NOT tied to the caller's token: its answer is how this client learns that the agent really
            // stopped the turn after session/cancel (or ended it on its own), so it stays alive to receive the result.
            var pending = started.PromptAsync(session, body, CancellationToken.None);
            lock (stateGate)
            {
                promptTask = pending;
            }

            _ = ObservePromptAsync(pending, generation);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The caller reads the failure from this method's own exception; nothing enters the delivery queue, so the next
            // prompt cannot read a stale error.
            promptGate.Release();
            throw;
        }
    }

    /// <summary>
    /// Waits for the next segment of the prompt in flight. The final segment (the one the prompt's end committed) ends the
    /// prompt; a prompt failure surfaces here as an exception. Deliveries of an earlier prompt's generation are skipped.
    /// </summary>
    public async Task<AcpSegment> NextSegmentAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var delivery = await deliveries.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (delivery.Generation != Volatile.Read(ref promptGeneration))
            {
                continue;
            }

            if (delivery.Error is { } error)
            {
                throw error is AcpRefusalException ? error : new AcpRefusalException(error.Message);
            }

            return delivery.Segment!;
        }
    }

    /// <summary>Releases the prompt gate once the turn consumed the final segment (or the loop abandoned the turn).</summary>
    public void EndPrompt()
    {
        lock (stateGate)
        {
            promptTask = null;
            turnCancellation?.Dispose();
            turnCancellation = null;
        }

        try
        {
            promptGate.Release();
        }
        catch (SemaphoreFullException)
        {
            // The turn already ended the prompt through its failure path.
        }
    }

    /// <summary>
    /// Waits for the call's result the agent reports. A call whose result already arrived resolves at once; a connection that
    /// drops fails the wait through <see cref="AcpSegmentMapper.FailPending"/>, so the loop never parks on a dead agent.
    /// </summary>
    public async ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = await mapper.WhenResultAsync(call.Id, ct).ConfigureAwait(false);
        return new ToolResult(result.Text, result.IsError);
    }

    /// <summary>
    /// Stops the prompt in flight the way the contract says: <c>session/cancel</c> first, and when the agent does not end the
    /// turn inside <see cref="AcpSessionOptions.CancelGrace"/> its process tree is killed. The next prompt restarts the process
    /// and continues the stored agent session if the agent still has it.
    /// </summary>
    public async Task CancelAsync()
    {
        AcpClient? started;
        Task<JsonElement>? pending;
        CancellationTokenSource? turn;
        lock (stateGate)
        {
            started = client;
            pending = promptTask;
            turn = turnCancellation;
        }

        turn?.Cancel();
        mapper.FailPending("The turn was cancelled.");
        if (started is not null && agentSessionId is { Length: > 0 } session)
        {
            try
            {
                using var cancel = new CancellationTokenSource(options.CancelGrace);
                await started.CancelAsync(session, cancel.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Already gone.
            }
        }

        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(options.CancelGrace).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
            catch (Exception exception) when (exception is AcpConnectionClosedException or AcpJsonRpcException or OperationCanceledException or IOException)
            {
                return;
            }

            ForgeLog.Warn("acp", "the ACP agent did not stop after session/cancel; its process tree is killed");
            await KillClientAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases the channel without blocking the caller: the session that owns it disposes synchronously on the UI thread,
    /// and waiting there for a child to be killed would freeze the window.
    /// </summary>
    public void Shutdown() => _ = ShutdownAsync();

    private async Task ShutdownAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"the ACP channel was not released cleanly: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        // The turn's token goes first, so a card waiting on an approval is withdrawn before its pending call fails.
        CancellationTokenSource? turn;
        lock (stateGate)
        {
            turn = turnCancellation;
            turnCancellation = null;
        }

        turn?.Cancel();
        turn?.Dispose();
        mapper.SegmentReady = null;
        mapper.FailPending("The ACP channel was released.");
        deliveries.Writer.TryComplete();
        try
        {
            // The kill is bounded: a child that ignores the close must not hold the release past the grace.
            await KillClientAsync().WaitAsync(DisposeGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ForgeLog.Warn("acp", "the ACP agent did not exit within the grace; its process tree is killed in the background");
        }

        Release();
        promptGate.Dispose();
        clientGate.Dispose();
        lifetime.Dispose();
    }

    private async Task ObservePromptAsync(Task<JsonElement> pending, long generation)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            if (Volatile.Read(ref promptGeneration) != generation)
            {
                // The turn was abandoned and a newer prompt owns the channel: the agent's late answer is history.
                return;
            }

            lock (stateGate)
            {
                promptUsage = ReadUsage(result);
                promptStopReason = AcpJson.GetString(result, "stopReason") ?? "end_turn";
            }

            mapper.OnPromptEnded();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (Volatile.Read(ref promptGeneration) != generation)
            {
                return;
            }

            // A failed prompt is reported by the agent's error or by the connection dropping; either way every call still
            // waiting fails and the loop's next segment read surfaces why.
            var reason = exception is AcpJsonRpcException rpc
                ? $"The ACP agent refused the prompt ({rpc.Code}): {rpc.Message}"
                : exception.Message;
            ForgeLog.Warn("acp", $"{reason}");
            mapper.FailPending(reason);
            deliveries.Writer.TryWrite(new AcpDelivery(generation, null, exception));
        }
    }

    private async Task<AcpClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        await clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateGate)
            {
                if (client is { IsClosed: false } existing)
                {
                    return existing;
                }
            }

            await KillClientAsync().ConfigureAwait(false);
            var environment = ChildEnvironment();
            var started = await (connect is null
                    ? AcpClient.StartAsync(
                        options.Command,
                        options.Arguments,
                        options.WorkingDirectory,
                        environment,
                        options.ClientVersion,
                        OnMessage,
                        cancellationToken)
                    : connect(OnMessage, cancellationToken))
                .ConfigureAwait(false);
            Volatile.Write(ref authMethods, started.AuthMethods);
            var dispose = false;
            lock (stateGate)
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    dispose = true;
                }
                else
                {
                    client = started;
                }
            }

            if (dispose)
            {
                await started.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(AcpChannel));
            }

            return started;
        }
        finally
        {
            clientGate.Release();
        }
    }

    private Dictionary<string, string?> ChildEnvironment() => ChildEnvironment(options);

    /// <summary>
    /// The environment one agent child inherits: the provider's own variables plus the data-directory isolation for the
    /// agent. A known agent gets its own configuration variable; every other agent gets the four XDG base directories under
    /// <c>config</c>, <c>data</c>, <c>cache</c> and <c>state</c> subfolders of the data directory. Injected variables win over
    /// an explicit variable of the same name, as before.
    /// </summary>
    internal static Dictionary<string, string?> ChildEnvironment(AcpSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in options.Environment)
        {
            environment[name] = value;
        }

        foreach (var (name, value) in DataDirectoryEnvironment(options.DataDirectory, options.AgentId, options.Command))
        {
            environment[name] = value;
        }

        return environment;
    }

    /// <summary>
    /// The variables that isolate an agent's configuration under a data directory: the agent's own configuration variable
    /// when the agent or executable is known, otherwise the four XDG base directories. Empty when no data directory is set.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> DataDirectoryEnvironment(string? dataDirectory, string? agentId, string command)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return environment;
        }

        var directory = dataDirectory;
        switch (KnownAgentOf(agentId, command))
        {
            case AcpAgentIds.ClaudeCode:
                environment["CLAUDE_CONFIG_DIR"] = directory;
                break;
            case AcpAgentIds.Codex:
                environment["CODEX_HOME"] = directory;
                break;
            case AcpAgentIds.Gemini:
                environment["GEMINI_CLI_HOME"] = directory;
                break;
            case AcpAgentIds.GitHubCopilot:
                environment["COPILOT_HOME"] = directory;
                break;
            case AcpAgentIds.Cursor:
                environment["CURSOR_CONFIG_DIR"] = directory;
                break;
            default:
                environment["XDG_CONFIG_HOME"] = Path.Combine(directory, "config");
                environment["XDG_DATA_HOME"] = Path.Combine(directory, "data");
                environment["XDG_CACHE_HOME"] = Path.Combine(directory, "cache");
                environment["XDG_STATE_HOME"] = Path.Combine(directory, "state");
                break;
        }

        return environment;
    }

    private static string? KnownAgentOf(string? agentId, string command)
    {
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            return agentId.Trim().ToLowerInvariant() switch
            {
                AcpAgentIds.ClaudeCode => AcpAgentIds.ClaudeCode,
                AcpAgentIds.Codex => AcpAgentIds.Codex,
                AcpAgentIds.Gemini => AcpAgentIds.Gemini,
                AcpAgentIds.GitHubCopilot => AcpAgentIds.GitHubCopilot,
                AcpAgentIds.Cursor => AcpAgentIds.Cursor,
                _ => null,
            };
        }

        var name = Path.GetFileNameWithoutExtension(command.Trim()).ToLowerInvariant();
        return name switch
        {
            "claude" or "claude-acp" or "claude-agent-acp" or "claude-code-acp" or "claude-code" => AcpAgentIds.ClaudeCode,
            "codex" or "codex-acp" => AcpAgentIds.Codex,
            "gemini" or "gemini-cli" or "gemini-acp" => AcpAgentIds.Gemini,
            "copilot" or "copilot-cli" or "github-copilot-cli" => AcpAgentIds.GitHubCopilot,
            "cursor" or "cursor-agent" => AcpAgentIds.Cursor,
            _ => null,
        };
    }

    private async Task EnsureSessionAsync(AcpClient started, CancellationToken cancellationToken)
    {
        if (agentSessionId is { Length: > 0 })
        {
            return;
        }

        ProviderSession? stored = null;
        if (store is not null)
        {
            try
            {
                stored = await store.GetAsync(options.SessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("acp", $"the stored ACP session state could not be read: {exception.Message}");
            }
        }

        if (stored is not null && Matches(stored) && !string.IsNullOrWhiteSpace(stored.AgentSessionId))
        {
            if (await TryContinueAsync(started, stored.AgentSessionId, cancellationToken).ConfigureAwait(false))
            {
                Volatile.Write(ref agentSessionId, stored.AgentSessionId);
                await SaveStateAsync(started).ConfigureAwait(false);
                return;
            }

            ForgeLog.Info("acp", "the stored ACP session could not be continued; a new agent session replaces it");
        }

        if (stored is not null)
        {
            // A stored state that no longer matches (another directory, branch or agent build) or that the agent refused
            // is void: it is dropped before the fresh session replaces it.
            await ForgetAsync(cancellationToken).ConfigureAwait(false);
        }

        await StartNewSessionAsync(started, cancellationToken).ConfigureAwait(false);
    }

    private async Task ForgetAsync(CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            await store.DeleteAsync(options.SessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            ForgeLog.Warn("acp", $"the void ACP session state could not be dropped: {exception.Message}");
        }
    }

    /// <summary>
    /// A fresh agent session on a session that already has a transcript gets Forge's bounded summary as the first prompt's
    /// prefix: the agent's own context copy is gone, and Forge's transcript is the only record of what came before. A brand-new
    /// Forge session has nothing to summarize and stays unprefixed.
    /// </summary>
    private async Task LoadPrimerAsync(CancellationToken cancellationToken)
    {
        if (transcriptSummary is null)
        {
            return;
        }

        try
        {
            var summary = await transcriptSummary(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                Volatile.Write(ref primer, summary.Trim());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            ForgeLog.Warn("acp", $"the transcript summary for the new agent session could not be built: {exception.Message}");
        }
    }

    private async Task StartNewSessionAsync(AcpClient started, CancellationToken cancellationToken)
    {
        if (agentSessionId is { Length: > 0 } previous)
        {
            try
            {
                await started.CloseSessionAsync(previous, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException)
            {
                ForgeLog.Info("acp", $"the previous ACP session was not closed: {exception.Message}");
            }
        }

        Volatile.Write(ref agentSessionId, null);
        SetConfig([]);
        var created = await started.NewSessionAsync(options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        var id = AcpJson.GetString(created, "sessionId");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new AcpRefusalException("The ACP agent created a session without an id.");
        }

        Volatile.Write(ref agentSessionId, id);
        AdoptConfig(created);
        await SaveStateAsync(started).ConfigureAwait(false);
        await LoadPrimerAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool Matches(ProviderSession state)
    {
        if (!string.Equals(state.ProviderId, options.ProviderId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.Cwd, AcpPaths.Normalize(options.WorkingDirectory), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.Branch ?? string.Empty, options.Branch ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(state.AgentId ?? string.Empty, options.AgentId ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(state.AgentVersion ?? string.Empty, options.AgentVersion ?? string.Empty, StringComparison.Ordinal);
    }

    private async Task<bool> TryContinueAsync(AcpClient started, string session, CancellationToken cancellationToken)
    {
        if (started.SupportsResume)
        {
            try
            {
                var result = await started.ResumeSessionAsync(session, options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
                AdoptConfig(result);
                return true;
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or TimeoutException)
            {
                ForgeLog.Info("acp", $"session/resume was refused ({exception.Message}); trying session/load");
            }
        }

        if (!started.SupportsLoad)
        {
            return false;
        }

        // Everything the agent replays before answering session/load is the stored conversation being restored; none of it
        // may enter Forge's transcript (Forge's own messages are the record), so the mapper drops updates while this runs.
        mapper.Discard = true;
        try
        {
            var result = await started.LoadSessionAsync(session, options.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            AdoptConfig(result);
            return true;
        }
        catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or TimeoutException)
        {
            ForgeLog.Info("acp", $"session/load was refused: {exception.Message}");
            return false;
        }
        finally
        {
            mapper.Discard = false;
        }
    }

    private async Task SaveStateAsync(AcpClient started)
    {
        if (store is null || agentSessionId is not { Length: > 0 } session)
        {
            return;
        }

        try
        {
            await store.SaveAsync(
                    new ProviderSession(
                        options.SessionId,
                        options.ProviderId,
                        session,
                        AcpPaths.Normalize(options.WorkingDirectory),
                        options.Branch,
                        options.AgentId,
                        options.AgentVersion,
                        DateTimeOffset.UtcNow),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"the ACP session state could not be stored: {exception.Message}");
        }

        _ = started;
    }

    private void AdoptConfig(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object
            && (result.TryGetProperty("configOptions", out _) || result.TryGetProperty("models", out _)))
        {
            SetConfig(AcpSessionConfig.ParseSessionResult(result));
        }
    }

    private void SetConfig(IReadOnlyList<AcpConfigOption> updated)
    {
        Volatile.Write(ref config, updated);
        ConfigChanged?.Invoke(updated);
    }

    private async Task ApplyModelAsync(AcpClient started, string session, ModelSettings model, CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref config);
        var updated = await ApplyModelAsync(started, session, model, current, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(updated, current))
        {
            SetConfig(updated);
        }
    }

    private static async Task<IReadOnlyList<AcpConfigOption>> ApplyModelAsync(
        AcpClient started,
        string session,
        ModelSettings model,
        IReadOnlyList<AcpConfigOption> current,
        CancellationToken cancellationToken)
    {
        var options = current;
        var modelOption = AcpSessionConfig.Find(options, "model");
        if (modelOption is null)
        {
            // An agent that reports no model option has nothing to choose; its own default stands.
            return options;
        }

        if (!string.IsNullOrWhiteSpace(model.Model))
        {
            if (!HasValue(modelOption, model.Model))
            {
                throw new AcpRefusalException(
                    $"Unknown model '{model.Model}'. Available: {ListValues(modelOption)}.");
            }

            if (!string.Equals(modelOption.CurrentValue, model.Model, StringComparison.Ordinal))
            {
                options = await SetOptionAsync(started, session, modelOption.Id, model.Model, options, cancellationToken).ConfigureAwait(false);
            }
        }

        // Off means "do not send the option": the agent keeps whatever level it has.
        if (AcpThinking.ValueOf(model.Thinking) is { } thinking)
        {
            var now = AcpSessionConfig.Find(options, "thought_level");
            if (now is null || !HasValue(now, thinking))
            {
                throw new AcpRefusalException(
                    $"Unknown thinking level '{thinking}'. Available: {(now is null ? "none" : ListValues(now))}.");
            }

            if (!string.Equals(now.CurrentValue, thinking, StringComparison.Ordinal))
            {
                options = await SetOptionAsync(started, session, now.Id, thinking, options, cancellationToken).ConfigureAwait(false);
            }
        }

        return options;
    }

    private static async Task<IReadOnlyList<AcpConfigOption>> SetOptionAsync(
        AcpClient started,
        string session,
        string configId,
        string value,
        IReadOnlyList<AcpConfigOption> current,
        CancellationToken cancellationToken)
    {
        JsonElement response;
        try
        {
            response = await started.SetConfigOptionAsync(session, configId, value, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpJsonRpcException exception) when (exception.Code == AcpErrorCodes.InvalidParams)
        {
            throw new AcpRefusalException(exception.Message);
        }

        return ReadConfig(response, current);
    }

    private static IReadOnlyList<AcpConfigOption> ReadConfig(JsonElement result, IReadOnlyList<AcpConfigOption> fallback) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var reported)
            ? AcpSessionConfig.Parse(reported)
            : fallback;

    private void OnMessage(AcpServerMessage message)
    {
        switch (message.Method)
        {
            case "session/update":
                if (message.Params.ValueKind == JsonValueKind.Object
                    && message.Params.TryGetProperty("sessionId"u8, out var sessionElement)
                    && sessionElement.ValueKind == JsonValueKind.String)
                {
                    if (!temporarySessions.IsEmpty)
                    {
                        var sessionId = sessionElement.GetString();
                        if (sessionId is not null && temporarySessions.TryGetValue(sessionId, out var temporary))
                        {
                            temporary.OnUpdate(message.Params);
                            return;
                        }
                    }

                    if (Volatile.Read(ref agentSessionId) is { Length: > 0 } conversation
                        && sessionElement.ValueEquals(conversation))
                    {
                        mapper.OnUpdate(message.Params);
                    }

                    return;
                }

                mapper.OnUpdate(message.Params);
                return;
            case "session/request_permission":
                if (message.RequestId is { } id)
                {
                    var permissionSession = AcpJson.GetString(message.Params, "sessionId");
                    if (permissionSession is not null && temporarySessions.ContainsKey(permissionSession))
                    {
                        _ = AnswerTemporaryPermissionAsync(message, id);
                    }
                    else
                    {
                        _ = AnswerPermissionAsync(message, id);
                    }
                }

                return;
            default:
                if (message.RequestId is { } requestId)
                {
                    RespondUnsupported(message.Method, requestId);
                }

                return;
        }
    }

    /// <summary>
    /// Answers a permission request from a temporary session (the hidden title call): always rejected, with no approval
    /// card, so a title prompt can never act in the workspace.
    /// </summary>
    private async Task AnswerTemporaryPermissionAsync(AcpServerMessage message, AcpRequestId requestId)
    {
        AcpClient? started;
        lock (stateGate)
        {
            started = client;
        }

        if (started is null)
        {
            return;
        }

        try
        {
            var option = AcpPermissions.SelectOption(message.Params, allow: false);
            await started.RespondPermissionAsync(requestId, option, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
            // The temporary session is gone with the connection.
        }
    }

    /// <summary>
    /// Answers one <c>session/request_permission</c>: the action becomes an <see cref="ApprovalRequest"/> judged by the
    /// delegate the loop bound (<c>Policy.Evaluate</c> + the gated card), and the option picked is one the agent offered -
    /// <c>allow_once</c> for a yes, <c>reject_once</c> for a no, and a cancelled outcome when the agent offers neither.
    /// The wait is tied to the turn's token, so a turn that ends withdraws its card.
    /// </summary>
    private async Task AnswerPermissionAsync(AcpServerMessage message, AcpRequestId requestId)
    {
        string? optionId = null;
        try
        {
            optionId = await DecideAsync(message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"an ACP permission request could not be decided: {exception.Message}");
        }

        AcpClient? started;
        lock (stateGate)
        {
            started = client;
        }

        if (started is null)
        {
            return;
        }

        try
        {
            await started.RespondPermissionAsync(requestId, optionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
            // The turn is gone with the process.
        }
    }

    private async ValueTask<string?> DecideAsync(AcpServerMessage message)
    {
        var parameters = message.Params;
        var toolCall = AcpJson.TryGetObject(parameters, "toolCall", out var reported) ? reported : default;
        var kind = AcpJson.GetString(toolCall, "kind") ?? "other";
        var name = AcpJson.GetString(toolCall, "name") ?? AcpJson.GetString(toolCall, "title") ?? "action";
        var argsJson = AcpJson.GetRawStructured(toolCall, "args") ?? AcpJson.GetRawStructured(toolCall, "rawInput") ?? "{}";
        var scope = AcpPermissions.ScopeOf(options.WorkingDirectory, toolCall, kind);
        var sideEffect = string.Equals(kind, "execute", StringComparison.Ordinal) ? ToolSideEffect.Execute : ToolSideEffect.Write;
        // ApprovalRequest carries ToolName only, which the card shows: the agent's own name for the action (or its title when
        // the agent gave no name).
        var request = new ApprovalRequest(name, argsJson, sideEffect, options.WorkingDirectory, scope)
        {
            Source = ToolCallSource.ProviderOwned,
        };

        var approve = Volatile.Read(ref approval);
        var allow = approve is not null
            && await approve(request, TurnToken()).ConfigureAwait(false) == ApprovalDecision.Allow;
        return AcpPermissions.SelectOption(parameters, allow);
    }

    private CancellationToken TurnToken()
    {
        lock (stateGate)
        {
            return turnCancellation?.Token ?? lifetime.Token;
        }
    }

    private void RespondUnsupported(string method, AcpRequestId id)
    {
        AcpClient? started;
        lock (stateGate)
        {
            started = client;
        }

        if (started is null)
        {
            return;
        }

        _ = RespondUnsupportedAsync(started, method, id);
    }

    private static async Task RespondUnsupportedAsync(AcpClient started, string method, AcpRequestId id)
    {
        try
        {
            await started.RespondUnsupportedAsync(id, method, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
        {
            // The agent is gone.
        }
    }

    private async Task KillClientAsync()
    {
        AcpClient? current;
        lock (stateGate)
        {
            current = client;
            client = null;
        }

        // The process carries the ACP session: once it is gone the session id means nothing to the next process, so the next
        // prompt continues it from the stored state (session/resume or session/load) instead of assuming it is live.
        Volatile.Write(ref agentSessionId, null);
        SetConfig([]);
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Claim()
    {
        if (claimed)
        {
            return;
        }

        if (!AcpOccupancy.TryClaim(options.ProviderId, options.SessionId))
        {
            throw new AcpRefusalException(
                $"The ACP provider is already serving another session ({options.ProviderId}). Close that session or use another provider.");
        }

        claimed = true;
    }

    private void Release()
    {
        if (!claimed)
        {
            return;
        }

        claimed = false;
        AcpOccupancy.Release(options.ProviderId, options.SessionId);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static AcpPromptUsage ReadUsage(JsonElement result)
    {
        if (!AcpJson.TryGetObject(result, "usage", out var usage))
        {
            return AcpPromptUsage.None;
        }

        return new AcpPromptUsage(
            (long)(AcpJson.GetUInt64(usage, "inputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "outputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "thoughtTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "cachedReadTokens") ?? 0));
    }

    private static bool HasValue(AcpConfigOption option, string value)
    {
        foreach (var candidate in option.Values)
        {
            if (string.Equals(candidate.Value, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ListValues(AcpConfigOption option) =>
        option.Values.Count > 0 ? string.Join(", ", option.Values.Select(static value => value.Value)) : "none";

    private sealed class ApprovalBinding(AcpChannel channel, ApprovalJudge bound) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            if (ReferenceEquals(Volatile.Read(ref channel.approval), bound))
            {
                Volatile.Write(ref channel.approval, null);
            }

            lock (channel.stateGate)
            {
                channel.turnCancellation?.Cancel();
            }
        }
    }

    private readonly record struct AcpDelivery(long Generation, AcpSegment? Segment, Exception? Error);

    /// <summary>Collects the assistant text chunks of one temporary session; other update kinds are ignored.</summary>
    private sealed class TemporarySession
    {
        private readonly Lock gate = new();
        private readonly StringBuilder text = new();

        public string Text
        {
            get
            {
                lock (gate)
                {
                    return text.ToString();
                }
            }
        }

        public void OnUpdate(JsonElement parameters)
        {
            if (!AcpJson.TryGetObject(parameters, "update"u8, out var update)
                || !update.TryGetProperty("sessionUpdate"u8, out var updateKind)
                || updateKind.ValueKind != JsonValueKind.String
                || !updateKind.ValueEquals("agent_message_chunk"u8)
                || !AcpJson.TryGetObject(update, "content"u8, out var content)
                || !content.TryGetProperty("type"u8, out var contentType)
                || contentType.ValueKind != JsonValueKind.String
                || !contentType.ValueEquals("text"u8)
                || AcpJson.GetString(content, "text"u8) is not { Length: > 0 } chunk)
            {
                return;
            }

            lock (gate)
            {
                text.Append(chunk);
            }
        }
    }
}

/// <summary>The ACP registry ids this project knows by name for per-agent environment isolation.</summary>
public static class AcpAgentIds
{
    /// <summary>The official Claude Agent SDK adapter, <c>agentclientprotocol/claude-agent-acp</c>.</summary>
    public const string ClaudeCode = "claude-acp";

    /// <summary>The OpenAI Codex adapter, <c>agentclientprotocol/codex-acp</c>.</summary>
    public const string Codex = "codex-acp";

    /// <summary>Google's Gemini CLI agent.</summary>
    public const string Gemini = "gemini";

    /// <summary>GitHub Copilot CLI.</summary>
    public const string GitHubCopilot = "github-copilot-cli";

    /// <summary>Cursor's agent.</summary>
    public const string Cursor = "cursor";
}

/// <summary>The path normalization the stored session state compares with.</summary>
public static class AcpPaths
{
    /// <summary>
    /// The same normalization <c>OccupancyKey.Compute</c> applies: trimmed, full, without a trailing separator, upper-cased on
    /// Windows. A directory spelled two ways is one directory, and a session continued in another is a different conversation.
    /// </summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }
}

/// <summary>
/// The permission mapping of an ACP action, one implementation shared by the channel and the tests:
/// side effects are <c>execute</c> → Execute and everything else (an unknown kind, <c>switch_mode</c>) → Write; the boundary
/// reads an execution's command line with the shared shell-fragment rules and an edit's <c>locations</c>, and anything whose
/// target cannot be read is outside; the option answered is one the agent itself offered, preferring <c>allow_once</c> and
/// <c>reject_once</c>, and never remembered across calls.
/// </summary>
public static class AcpPermissions
{
    public static ToolCallScope ScopeOf(string workspace, JsonElement toolCall, string kind)
    {
        if (string.Equals(kind, "execute", StringComparison.Ordinal))
        {
            var command = CommandOf(toolCall);
            if (string.IsNullOrWhiteSpace(command))
            {
                return ToolCallScope.OutsideWorkspace;
            }

            var values = new List<string>(16);
            ToolScopes.AddShellFragments(command, values);
            return values.Count == 0 ? ToolCallScope.InsideWorkspace : CallScope.Of(workspace, values);
        }

        if (AcpJson.TryGetArray(toolCall, "locations"u8, out var locations))
        {
            var paths = new List<string>(4);
            foreach (var location in locations.EnumerateArray())
            {
                if (AcpJson.GetString(location, "path"u8) is { Length: > 0 } path)
                {
                    paths.Add(path);
                }
            }

            if (paths.Count > 0)
            {
                return CallScope.Of(workspace, paths);
            }
        }

        // No readable target: outside, so the user is asked instead of a silent allow.
        return ToolCallScope.OutsideWorkspace;
    }

    /// <summary>
    /// Picks the option that answers a permission request: <c>allow_once</c> for yes, an option that rejects for no
    /// (preferring <c>reject_once</c>). An allow with no <c>allow_once</c> is cancelled instead - <c>allow_always</c> is
    /// never answered, because the permission is decided call by call.
    /// </summary>
    public static string? SelectOption(JsonElement parameters, bool allow)
    {
        if (!AcpJson.TryGetArray(parameters, "options"u8, out var options))
        {
            return null;
        }

        string? preferred = null;
        string? rejecting = null;
        foreach (var option in options.EnumerateArray())
        {
            var id = AcpJson.GetString(option, "optionId"u8);
            var optionKind = AcpJson.GetString(option, "kind"u8);
            if (id is null || optionKind is null)
            {
                continue;
            }

            if (string.Equals(optionKind, allow ? "allow_once" : "reject_once", StringComparison.Ordinal))
            {
                preferred ??= id;
            }

            if (!allow && optionKind.StartsWith("reject", StringComparison.Ordinal))
            {
                rejecting ??= id;
            }
        }

        return allow ? preferred : preferred ?? rejecting;
    }

    private static string? CommandOf(JsonElement toolCall)
    {
        if (TryGetCommandObject(toolCall, "args"u8, out var args)
            || TryGetCommandObject(toolCall, "rawInput"u8, out args))
        {
            return AcpJson.GetString(args, "CommandLine"u8)
                ?? AcpJson.GetString(args, "command"u8)
                ?? AcpJson.GetString(args, "Command"u8)
                ?? AcpJson.GetString(args, "cmd"u8);
        }

        return null;
    }

    private static bool TryGetCommandObject(JsonElement toolCall, ReadOnlySpan<byte> propertyName, out JsonElement args)
    {
        if (toolCall.ValueKind == JsonValueKind.Object
            && toolCall.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.Object)
        {
            args = element;
            return true;
        }

        args = default;
        return false;
    }
}
