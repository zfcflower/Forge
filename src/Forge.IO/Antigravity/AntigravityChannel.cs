using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.IO.Tools;

namespace Forge.IO.Antigravity;

/// <summary>
/// One Forge session's Antigravity conversation: a lazily started <c>agy acp</c> child, one ACP session inside it, and the
/// permission requests of that session answered through Forge's approval policy.
/// <para>
/// <b>Why a child per session.</b> ACP keeps the conversation on the agent's side; reusing one session measured 3.4 s and
/// 2,298 input tokens against 12,067 for a fresh one, because the conversation's prefix stays cached. The child therefore
/// outlives a turn and is killed with the Forge session (or on a crash, where the next call starts a new one).
/// </para>
/// <para>
/// <b>Why one prompt at a time.</b> An ACP session runs one prompt; a second call waits for the gate and says so in its
/// progress tail, rather than opening a second conversation the user did not ask for.
/// </para>
/// <para>
/// <b>What the boundary is.</b> The tool's own arguments are a task, not paths, so the call itself never asks. Every action
/// the agent wants to take arrives as <c>session/request_permission</c> and is judged there: its <c>kind</c> and the places it
/// names decide whether it stays inside the workspace, and the host's approval policy decides what happens at that line —
/// exactly the policy a <c>shell</c> or <c>write</c> call goes through. Nothing here reads Antigravity's credentials: the
/// official CLI owns them, and this class only speaks ACP to it.
/// </para>
/// </summary>
public sealed class AntigravityChannel : IAsyncDisposable
{
    private const int ProgressIntervalMilliseconds = 250;
    private const int ProgressTailChars = 400;
    private static readonly TimeSpan QuotaThrottle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(5);

    private readonly AntigravityOptions options;
    private readonly IProcessRunner runner;
    private readonly string workspace;
    private readonly Func<Action<AcpServerMessage>, string, CancellationToken, Task<AcpClient>>? connect;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim quotaGate = new(1, 1);
    private readonly Channel<AcpServerMessage> permissions = Channel.CreateUnbounded<AcpServerMessage>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task permissionPump;
    private readonly Lock stateGate = new();

    private AcpClient? client;
    private string? sessionId;
    private IReadOnlyList<AcpConfigOption> config = [];
    private StringBuilder? runText;
    private int runDenied;
    private Action<string>? runProgress;
    private Func<AntigravityPermissionRequest, CancellationToken, ValueTask<bool>>? runApprover;
    private CancellationTokenSource? runCancellation;
    private long lastProgressTicks;
    private AntigravityQuota? quota;
    private int disposed;

    public AntigravityChannel(AntigravityOptions options, IProcessRunner runner, string workspace)
        : this(options, runner, workspace, connect: null)
    {
    }

    /// <param name="connect">Where the ACP client comes from; null starts <c>agy acp</c> as a child. The tests pass a scripted
    /// peer here, which is the only reason a channel is constructible without the CLI.</param>
    internal AntigravityChannel(
        AntigravityOptions options,
        IProcessRunner runner,
        string workspace,
        Func<Action<AcpServerMessage>, string, CancellationToken, Task<AcpClient>>? connect)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        this.options = options;
        this.runner = runner;
        this.workspace = workspace;
        this.connect = connect;
        permissionPump = Task.Run(PumpPermissionsAsync);
    }

    /// <summary>The account's last quota reading, or null before the first one.</summary>
    public AntigravityQuota? Quota => Volatile.Read(ref quota);

    /// <summary>Raised after a new quota reading lands, on whichever thread read it.</summary>
    public event Action? QuotaChanged;

    /// <summary>
    /// Runs one delegated task and returns the agent's report. The gate serializes calls; cancellation cancels the ACP
    /// prompt, and a prompt the agent does not give up in time takes its process tree with it, so a stopped turn never keeps
    /// running behind the user's back.
    /// </summary>
    public async Task<AntigravityRunResult> RunAsync(
        AntigravityRunRequest request,
        Func<AntigravityPermissionRequest, CancellationToken, ValueTask<bool>>? approve,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Task);

        if (!gate.Wait(0, CancellationToken.None))
        {
            // Visible on the second card while it queues: a delegation can run for minutes, and a blank card says nothing.
            progress?.Invoke("Antigravity is waiting for this session's other delegation…");
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var promptAttempted = false;
        try
        {
            ThrowIfDisposed();
            var startedAt = Stopwatch.GetTimestamp();
            var started = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            if (request.Fresh || string.IsNullOrWhiteSpace(sessionId))
            {
                // A fresh call is the caller's choice; a missing session is what a failed fresh left behind — opening one
                // here is the only way the next ordinary delegation recovers on the same connection.
                await StartNewSessionAsync(started, cancellationToken).ConfigureAwait(false);
            }

            var session = sessionId;
            if (string.IsNullOrWhiteSpace(session))
            {
                throw new AntigravityRefusalException("The Antigravity session could not be started.");
            }

            var restore = await ApplyModelAsync(started, request.Model, request.Thinking, cancellationToken).ConfigureAwait(false);
            var (model, thinking) = ModelLabel();
            var text = BeginRun(approve, progress);
            JsonElement result;
            try
            {
                ReportProgress("Antigravity is starting…");
                promptAttempted = true;
                result = await PromptAsync(started, session, request.Task, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndRun();
                if (restore is { } previous)
                {
                    await RestoreModelAsync(started, previous).ConfigureAwait(false);
                }
            }

            return Complete(result, text, model, thinking, Stopwatch.GetElapsedTime(startedAt));
        }
        finally
        {
            gate.Release();
            if (promptAttempted && Volatile.Read(ref disposed) == 0)
            {
                // The reading takes seconds and is a network round trip: the turn's answer never waits for it.
                _ = RefreshQuotaAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Reads the account's quota in the background and remembers it, at most once a minute. Concurrent requests collapse
    /// into the one already running; a failure leaves the previous reading in place.
    /// </summary>
    public async Task RequestQuotaRefreshAsync(CancellationToken cancellationToken) => await RefreshQuotaAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Force one reading even inside the throttle: used on a failure whose cause the windows explain.</summary>
    public async Task<AntigravityQuota?> ReadQuotaNowAsync(CancellationToken cancellationToken) =>
        await ReadQuotaCoreAsync(force: true, cancellationToken).ConfigureAwait(false);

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
            ForgeLog.Warn("antigravity", $"the Antigravity channel was not released cleanly: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        permissions.Writer.TryComplete();
        var current = Interlocked.Exchange(ref client, null);
        sessionId = null;
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            await permissionPump.WaitAsync(DisposeGrace).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            // A permission answer that was waiting on approval dies with the session.
        }

        lock (stateGate)
        {
            runCancellation?.Cancel();
            runCancellation?.Dispose();
            runCancellation = null;
        }

        lifetime.Dispose();
    }

    private async Task<AcpClient> EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref client) is { IsClosed: false } existing)
        {
            return existing;
        }

        await KillAsync().ConfigureAwait(false);
        var started = await (connect is null
                ? AcpClient.StartAsync(options.Executable, workspace, options.ClientVersion, OnMessage, cancellationToken)
                : connect(OnMessage, workspace, cancellationToken))
            .ConfigureAwait(false);
        try
        {
            var created = await started.NewSessionAsync(workspace, cancellationToken).ConfigureAwait(false);
            AdoptSession(created);
        }
        catch
        {
            await started.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        Volatile.Write(ref client, started);
        if (Volatile.Read(ref disposed) != 0)
        {
            // The session was released while the child was starting: it must not outlive the channel.
            await KillAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(AntigravityChannel));
        }

        return started;
    }

    private async Task StartNewSessionAsync(AcpClient started, CancellationToken cancellationToken)
    {
        if (sessionId is { Length: > 0 } previous)
        {
            try
            {
                await started.CloseSessionAsync(previous, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or OperationCanceledException)
            {
                ForgeLog.Info("antigravity", $"the previous Antigravity session was not closed: {exception.Message}");
            }
        }

        // The old session is gone: a failure to open the new one must not leave its id (or its options) behind for the next call.
        sessionId = null;
        Volatile.Write(ref config, []);
        var created = await started.NewSessionAsync(workspace, cancellationToken).ConfigureAwait(false);
        AdoptSession(created);
    }

    private void AdoptSession(JsonElement created)
    {
        var id = AcpJson.GetString(created, "sessionId");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new AntigravityRefusalException("The Antigravity agent created a session without an id.");
        }

        sessionId = id;
        Volatile.Write(ref config, AcpSessionConfig.Parse(created.TryGetProperty("configOptions", out var reported) ? reported : default));
    }

    /// <summary>Sets the model and thinking level for this call; returns what to restore, or null when nothing changed.</summary>
    private async Task<ModelSnapshot?> ApplyModelAsync(
        AcpClient started,
        string? model,
        string? thinking,
        CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref config);
        if (!AcpSessionConfig.TryResolve(current, model, thinking, out var choice, out var error))
        {
            throw new AntigravityRefusalException(error ?? "The Antigravity model cannot be chosen.");
        }

        if (choice is null)
        {
            return null;
        }

        var previous = new ModelSnapshot(
            AcpSessionConfig.Find(current, "model")?.CurrentValue,
            AcpSessionConfig.Find(current, "thought_level")?.CurrentValue);
        var changed = false;
        try
        {
            if (choice.Model is { } chosen && !string.Equals(chosen, previous.Model, StringComparison.Ordinal))
            {
                await SetOptionAsync(started, "model", chosen, cancellationToken).ConfigureAwait(false);
                changed = true;
            }

            if (choice.Thinking is { } level)
            {
                var now = AcpSessionConfig.Find(Volatile.Read(ref config), "thought_level")?.CurrentValue;
                if (!string.Equals(now, level, StringComparison.Ordinal))
                {
                    await SetOptionAsync(started, "thought_level", level, cancellationToken).ConfigureAwait(false);
                    changed = true;
                }
            }
        }
        catch
        {
            if (changed)
            {
                await RestoreModelAsync(started, previous).ConfigureAwait(false);
            }

            throw;
        }

        return changed ? previous : null;
    }

    private async Task RestoreModelAsync(AcpClient started, ModelSnapshot previous)
    {
        try
        {
            if (previous.Model is { } model
                && AcpSessionConfig.Find(Volatile.Read(ref config), "model")?.CurrentValue is { } nowModel
                && !string.Equals(model, nowModel, StringComparison.Ordinal))
            {
                await SetOptionAsync(started, "model", model, CancellationToken.None).ConfigureAwait(false);
            }

            if (previous.Thinking is { } level
                && AcpSessionConfig.Find(Volatile.Read(ref config), "thought_level")?.CurrentValue is { } nowThinking
                && !string.Equals(level, nowThinking, StringComparison.Ordinal))
            {
                await SetOptionAsync(started, "thought_level", level, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is AcpJsonRpcException or AcpConnectionClosedException or AntigravityRefusalException or OperationCanceledException)
        {
            // The agent keeps the value it has; the next call sets what it needs anyway.
            ForgeLog.Info("antigravity", $"the Antigravity model was not restored: {exception.Message}");
        }
    }

    private async Task SetOptionAsync(AcpClient started, string configId, string value, CancellationToken cancellationToken)
    {
        JsonElement response;
        try
        {
            response = await started.SetConfigOptionAsync(sessionId ?? string.Empty, configId, value, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpJsonRpcException exception) when (exception.Code == AcpErrorCodes.InvalidParams)
        {
            throw new AntigravityRefusalException(exception.Message);
        }

        if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("configOptions", out var reported))
        {
            Volatile.Write(ref config, AcpSessionConfig.Parse(reported));
        }
    }

    private async Task<JsonElement> PromptAsync(
        AcpClient started,
        string session,
        string task,
        CancellationToken cancellationToken)
    {
        // The prompt request is NOT tied to the caller's token: its answer is how this client learns that the agent really
        // stopped the turn after session/cancel, so the request has to stay alive to receive the `cancelled` result.
        var pending = started.PromptAsync(session, Compose(task), CancellationToken.None);
        using var timeout = new CancellationTokenSource(options.TurnTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var stopped = Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        var winner = await Task.WhenAny(pending, stopped).ConfigureAwait(false);
        if (winner == pending)
        {
            return await pending.ConfigureAwait(false);
        }

        CancelRunApproval();
        await StopAsync(started, session, pending).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException(
            $"The delegated task did not finish within {options.TurnTimeout.TotalMinutes:0} minutes: Antigravity was cancelled and its process tree stopped.");
    }

    /// <summary>
    /// Asks the agent to stop the turn and waits for its answer; a turn it does not end within the grace period takes its
    /// process tree with it, so work nobody waits for cannot continue unowned.
    /// </summary>
    private async Task StopAsync(AcpClient started, string session, Task pending)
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

        try
        {
            await pending.WaitAsync(options.CancelGrace).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException)
        {
        }
        catch (Exception exception) when (exception is AcpConnectionClosedException or OperationCanceledException)
        {
            return;
        }

        ForgeLog.Warn("antigravity", "the Antigravity agent did not stop after session/cancel; its process tree is killed");
        await KillAsync().ConfigureAwait(false);
        try
        {
            await pending.WaitAsync(DisposeGrace).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or AcpConnectionClosedException or OperationCanceledException)
        {
            // Its request died with the process.
        }
    }

    private async Task KillAsync()
    {
        var current = Interlocked.Exchange(ref client, null);
        sessionId = null;
        Volatile.Write(ref config, []);
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
    }

    private StringBuilder BeginRun(
        Func<AntigravityPermissionRequest, CancellationToken, ValueTask<bool>>? approve,
        Action<string>? progress)
    {
        var text = new StringBuilder(4096);
        lock (stateGate)
        {
            runCancellation?.Dispose();
            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            runText = text;
            runDenied = 0;
        }

        Volatile.Write(ref runApprover, approve);
        Volatile.Write(ref runProgress, progress);
        Interlocked.Exchange(ref lastProgressTicks, 0);
        return text;
    }

    private void EndRun()
    {
        Volatile.Write(ref runProgress, null);
        Volatile.Write(ref runApprover, null);
        lock (stateGate)
        {
            runCancellation?.Cancel();
            runText = null;
        }
    }

    /// <summary>
    /// Withdraws an approval request this run is still waiting on: a stopped run's card must not outlive the process it was
    /// asking about, and the permission pump must not stay parked behind it for the next delegation.
    /// </summary>
    private void CancelRunApproval()
    {
        lock (stateGate)
        {
            runCancellation?.Cancel();
        }
    }

    /// <summary>The token a permission decision is bound to: this run's lifetime, so stopping the run withdraws the card.</summary>
    private CancellationToken RunToken()
    {
        lock (stateGate)
        {
            return runCancellation?.Token ?? lifetime.Token;
        }
    }

    private AntigravityRunResult Complete(
        JsonElement result,
        StringBuilder text,
        string model,
        string? thinking,
        TimeSpan elapsed)
    {
        var stopReason = AcpJson.GetString(result, "stopReason") ?? "end_turn";
        var usage = ReadUsage(result);
        int denied;
        string body;
        lock (stateGate)
        {
            denied = runDenied;
            body = text.ToString();
        }

        return new AntigravityRunResult(body.TrimEnd(), stopReason, model, thinking, usage, denied, elapsed);
    }

    private (string Model, string? Thinking) ModelLabel()
    {
        var current = Volatile.Read(ref config);
        return (
            AcpSessionConfig.Find(current, "model")?.CurrentValue ?? "default",
            AcpSessionConfig.Find(current, "thought_level")?.CurrentValue);
    }

    private static AntigravityTurnUsage ReadUsage(JsonElement result)
    {
        if (!AcpJson.TryGetObject(result, "usage", out var usage))
        {
            return new AntigravityTurnUsage(0, 0, 0, 0);
        }

        return new AntigravityTurnUsage(
            (long)(AcpJson.GetUInt64(usage, "inputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "outputTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "thoughtTokens") ?? 0),
            (long)(AcpJson.GetUInt64(usage, "cachedReadTokens") ?? 0));
    }

    private void OnMessage(AcpServerMessage message)
    {
        switch (message.Method)
        {
            case "session/update":
                OnUpdate(message.Params);
                return;
            case "session/request_permission":
                if (message.RequestId is not null)
                {
                    permissions.Writer.TryWrite(message);
                }

                return;
            default:
                if (message.RequestId is { } id)
                {
                    RespondUnsupported(message.Method, id);
                }

                return;
        }
    }

    private void OnUpdate(JsonElement parameters)
    {
        if (!AcpJson.TryGetObject(parameters, "update", out var update))
        {
            return;
        }

        switch (AcpJson.GetString(update, "sessionUpdate"))
        {
            case "agent_message_chunk":
                if (AcpJson.TryGetObject(update, "content", out var content)
                    && string.Equals(AcpJson.GetString(content, "type"), "text", StringComparison.Ordinal)
                    && AcpJson.GetString(content, "text") is { Length: > 0 } chunk)
                {
                    AppendText(chunk);
                }

                return;
            case "agent_thought_chunk":
                ReportProgress("thinking…");
                return;
            case "tool_call":
            case "tool_call_update":
                var title = AcpJson.GetString(update, "title") ?? AcpJson.GetString(update, "name") ?? "an action";
                var status = AcpJson.GetString(update, "status") ?? "running";
                ReportProgress($"{title} · {status}");
                return;
            case "config_option_update":
                if (update.TryGetProperty("configOptions", out var reported))
                {
                    Volatile.Write(ref config, AcpSessionConfig.Parse(reported));
                }

                return;
            default:
                return;
        }
    }

    private void AppendText(string chunk)
    {
        lock (stateGate)
        {
            if (runText is null)
            {
                return;
            }

            runText.Append(chunk);
        }

        ReportProgress(Tail(chunk));
    }

    private void ReportProgress(string tail)
    {
        var progress = Volatile.Read(ref runProgress);
        if (progress is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastProgressTicks);
        if (last != 0 && now - last < ProgressIntervalMilliseconds)
        {
            return;
        }

        Interlocked.Exchange(ref lastProgressTicks, now);
        progress(tail.Length > ProgressTailChars ? tail[^ProgressTailChars..] : tail);
    }

    private static string Tail(string text)
    {
        var trimmed = text.TrimEnd();
        return trimmed.Length > 160 ? "…" + trimmed[^160..] : trimmed;
    }

    private void RespondUnsupported(string method, AcpRequestId id)
    {
        if (Volatile.Read(ref client) is not { } started)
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

    private async Task PumpPermissionsAsync()
    {
        try
        {
            await foreach (var message in permissions.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                if (message.RequestId is not { } id)
                {
                    continue;
                }

                string? optionId = null;
                try
                {
                    optionId = await DecideAsync(message, RunToken()).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("antigravity", $"an Antigravity permission request could not be decided: {exception.Message}");
                }

                if (Volatile.Read(ref client) is not { } started)
                {
                    continue;
                }

                try
                {
                    await started.RespondPermissionAsync(id, optionId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is AcpConnectionClosedException or IOException or ObjectDisposedException)
                {
                    // The turn is gone with the process.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The session was released.
        }
    }

    private async ValueTask<string?> DecideAsync(AcpServerMessage message, CancellationToken cancellationToken)
    {
        var parameters = message.Params;
        var toolCall = AcpJson.TryGetObject(parameters, "toolCall", out var reported) ? reported : default;
        var kind = AcpJson.GetString(toolCall, "kind") ?? "other";
        var name = AcpJson.GetString(toolCall, "name") ?? AcpJson.GetString(toolCall, "title") ?? "action";
        var title = AcpJson.GetString(toolCall, "title") ?? name;
        var argsJson = AcpJson.GetRawStructured(toolCall, "args") ?? AcpJson.GetRawStructured(toolCall, "rawInput") ?? "{}";
        var scope = ScopeOf(toolCall, kind);
        var approver = Volatile.Read(ref runApprover);
        var allow = approver is not null
            && await approver(new AntigravityPermissionRequest(name, title, kind, argsJson, scope), cancellationToken).ConfigureAwait(false);
        var option = SelectOption(parameters, allow);
        if (!allow && option is not null)
        {
            Interlocked.Increment(ref runDenied);
        }

        return option;
    }

    /// <summary>
    /// The workspace boundary of one action: an execution is judged by the paths its command line names (the same reading
    /// <c>shell</c> uses), an edit by the places ACP reports for it, and anything without a readable target is outside —
    /// which asks rather than assumes.
    /// </summary>
    private ToolCallScope ScopeOf(JsonElement toolCall, string kind)
    {
        if (kind is "read" or "search" or "think" or "fetch")
        {
            return ToolCallScope.InsideWorkspace;
        }

        if (string.Equals(kind, "execute", StringComparison.Ordinal))
        {
            var argsJson = AcpJson.GetRawStructured(toolCall, "args") ?? AcpJson.GetRawStructured(toolCall, "rawInput");
            var command = CommandOf(argsJson);
            if (string.IsNullOrWhiteSpace(command))
            {
                return ToolCallScope.OutsideWorkspace;
            }

            var values = new List<string>(16);
            ToolScopes.AddShellFragments(command, values);
            return values.Count == 0 ? ToolCallScope.InsideWorkspace : CallScope.Of(workspace, values);
        }

        if (AcpJson.TryGetArray(toolCall, "locations", out var locations))
        {
            var paths = new List<string>(4);
            foreach (var location in locations.EnumerateArray())
            {
                if (AcpJson.GetString(location, "path") is { Length: > 0 } path)
                {
                    paths.Add(path);
                }
            }

            if (paths.Count > 0)
            {
                return CallScope.Of(workspace, paths);
            }
        }

        return ToolCallScope.OutsideWorkspace;
    }

    private static string? CommandOf(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argsJson);
            var root = document.RootElement;
            return AcpJson.GetString(root, "CommandLine")
                ?? AcpJson.GetString(root, "command")
                ?? AcpJson.GetString(root, "Command")
                ?? AcpJson.GetString(root, "cmd");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Picks the option that answers a permission request: an allow option for yes (a reject or deny option for no). An
    /// allow with no allow option is not turned into "any option" — the request is cancelled instead, which the protocol also
    /// knows how to read.
    /// </summary>
    private static string? SelectOption(JsonElement parameters, bool allow)
    {
        if (!AcpJson.TryGetArray(parameters, "options", out var options))
        {
            return null;
        }

        string? first = null;
        string? preferred = null;
        string? matching = null;
        var kindsSeen = false;
        foreach (var option in options.EnumerateArray())
        {
            var id = AcpJson.GetString(option, "optionId");
            if (id is null)
            {
                continue;
            }

            first ??= id;
            var optionKind = AcpJson.GetString(option, "kind");
            if (optionKind is null)
            {
                continue;
            }

            kindsSeen = true;
            if (string.Equals(optionKind, allow ? "allow_once" : "reject_once", StringComparison.Ordinal))
            {
                preferred ??= id;
            }

            if (allow ? optionKind.StartsWith("allow", StringComparison.Ordinal) : optionKind.StartsWith("reject", StringComparison.Ordinal))
            {
                matching ??= id;
            }
        }

        return allow ? preferred ?? matching ?? (kindsSeen ? null : first) : preferred ?? matching;
    }

    private async Task<AntigravityQuota?> RefreshQuotaAsync(CancellationToken cancellationToken = default) =>
        await ReadQuotaCoreAsync(force: false, cancellationToken).ConfigureAwait(false);

    private async Task<AntigravityQuota?> ReadQuotaCoreAsync(bool force, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return null;
        }

        if (!await quotaGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return Quota;
        }

        try
        {
            var previous = Quota;
            if (!force && previous is not null && DateTimeOffset.UtcNow - previous.ReadAt < QuotaThrottle)
            {
                return previous;
            }

            var reading = await AntigravityUsage.ReadAsync(
                    options.Executable,
                    runner,
                    workspace,
                    options.QuotaTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            if (reading is null)
            {
                return previous;
            }

            Volatile.Write(ref quota, reading);
            QuotaChanged?.Invoke();
            return reading;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("antigravity", $"the Antigravity usage reading failed: {exception.Message}");
            return Quota;
        }
        finally
        {
            quotaGate.Release();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static string Compose(string task) =>
        "You are running as a delegated agent inside Forge. Complete this task in the current workspace, then reply with a concise report: what you changed, the commands you ran and their results, and anything left undone or risky. Do not ask questions — decide, and state any assumption you made."
        + Environment.NewLine
        + Environment.NewLine
        + "Task:"
        + Environment.NewLine
        + task;

    private sealed record ModelSnapshot(string? Model, string? Thinking);
}
