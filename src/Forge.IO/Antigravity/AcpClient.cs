using System.Text.Json;

namespace Forge.IO.Antigravity;

/// <summary>
/// The ACP client of one agent process: starts it, performs <c>initialize</c> and carries the session calls this tool needs.
/// The shape follows CodeAlta's <c>AcpClient</c> (BSD-2-Clause; see <c>THIRD_PARTY_NOTICES.md</c>) without the installer,
/// registry, sandbox and agent-server halves it also ships.
/// </summary>
internal sealed class AcpClient : IAsyncDisposable
{
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NewSessionTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PumpGrace = TimeSpan.FromSeconds(5);

    private readonly AcpProcess? process;
    private readonly AcpJsonRpcTransport transport;
    private readonly CancellationTokenSource pumpCancellation = new();
    private Task? pumps;
    private int disposed;

    private AcpClient(AcpProcess? process, AcpJsonRpcTransport transport, Task? pumps)
    {
        this.process = process;
        this.transport = transport;
        this.pumps = pumps;
    }

    /// <summary>Whether the process ended or its output closed; the next run then starts a new one.</summary>
    public bool IsClosed => transport.IsClosed || process is { HasExited: true };

    /// <summary>
    /// Starts <c>agy acp</c> in <paramref name="workingDirectory"/> and initializes the connection with no client
    /// capabilities: this client cannot serve <c>fs/*</c> or <c>terminal/*</c>, so the agent runs its tools itself and only
    /// asks for permission, which is the one call it routes back.
    /// </summary>
    public static async Task<AcpClient> StartAsync(
        string executable,
        string workingDirectory,
        string clientVersion,
        Action<AcpServerMessage> onMessage,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(onMessage);

        var process = AcpProcess.Start(executable, ["acp"], workingDirectory);
        var transport = new AcpJsonRpcTransport(process.StandardInput) { Message = onMessage };
        var cancellation = new CancellationTokenSource();
        var pumps = process.PumpAsync(
            transport.Accept,
            error =>
            {
                var (exitCode, tail) = process.DescribeExit(TimeSpan.FromSeconds(2));
                var ending = exitCode is { } code
                    ? $"The Antigravity agent exited with code {code}."
                    : "The Antigravity agent closed its output.";
                var message = tail.Length == 0 ? ending : $"{ending}{Environment.NewLine}{tail}";
                transport.Fault(new AcpConnectionClosedException(message, error));
            },
            cancellation.Token);
        var client = new AcpClient(process, transport, pumps);
        try
        {
            await transport.RequestAsync(
                    "initialize",
                    writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("protocolVersion", 1);
                        writer.WriteStartObject("clientCapabilities");
                        writer.WriteEndObject();
                        writer.WriteStartObject("clientInfo");
                        writer.WriteString("name", "forge");
                        writer.WriteString("version", clientVersion);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    },
                    InitializeTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Connects to a peer this client did not start, over two streams: the agent's output is <paramref name="input"/>, the
    /// agent's input is <paramref name="output"/>. This is the seam the tests drive a scripted peer through; a real run uses
    /// <see cref="StartAsync"/> and owns the process.
    /// </summary>
    public static async Task<AcpClient> ConnectAsync(
        Stream input,
        Stream output,
        string clientVersion,
        Action<AcpServerMessage> onMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(onMessage);

        var transport = new AcpJsonRpcTransport(output) { Message = onMessage };
        var client = new AcpClient(process: null, transport, pumps: null);
        client.pumps = Task.Run(async () =>
        {
            try
            {
                await AcpLinePump.ReadAsync(input, transport.Accept, client.pumpCancellation.Token).ConfigureAwait(false);
                transport.Fault(new AcpConnectionClosedException("The ACP agent closed its output."));
            }
            catch (OperationCanceledException) when (client.pumpCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or AcpProtocolException)
            {
                transport.Fault(new AcpConnectionClosedException($"The ACP output ended: {exception.Message}", exception));
            }
        }, CancellationToken.None);
        try
        {
            await transport.RequestAsync(
                    "initialize",
                    writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("protocolVersion", 1);
                        writer.WriteStartObject("clientCapabilities");
                        writer.WriteEndObject();
                        writer.WriteStartObject("clientInfo");
                        writer.WriteString("name", "forge");
                        writer.WriteString("version", clientVersion);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    },
                    InitializeTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<JsonElement> NewSessionAsync(string workingDirectory, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/new",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("cwd", workingDirectory);
                writer.WriteStartArray("mcpServers");
                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            NewSessionTimeout,
            cancellationToken);

    /// <summary>Sends one user prompt and waits for the turn to end. The answer's text arrives as <c>session/update</c>
    /// notifications while this waits; the result carries only the stop reason and the usage.</summary>
    public Task<JsonElement> PromptAsync(string sessionId, string text, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/prompt",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteStartArray("prompt");
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", text);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            Timeout.InfiniteTimeSpan,
            cancellationToken);

    public Task CancelAsync(string sessionId, CancellationToken cancellationToken) =>
        transport.NotifyAsync(
            "session/cancel",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteEndObject();
            },
            cancellationToken);

    /// <summary>Changes one session configuration option; the answer is the whole option set as it now stands.</summary>
    public Task<JsonElement> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/set_config_option",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("configId", configId);
                writer.WriteString("value", value);
                writer.WriteEndObject();
            },
            ConfigTimeout,
            cancellationToken);

    public Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/close",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteEndObject();
            },
            CloseTimeout,
            cancellationToken);

    /// <summary>Answers a <c>session/request_permission</c>: the chosen option, or <c>cancelled</c> when it has none.</summary>
    public Task RespondPermissionAsync(AcpRequestId requestId, string? optionId, CancellationToken cancellationToken) =>
        transport.RespondAsync(
            requestId,
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartObject("outcome");
                if (optionId is null)
                {
                    writer.WriteString("outcome", "cancelled");
                }
                else
                {
                    writer.WriteString("outcome", "selected");
                    writer.WriteString("optionId", optionId);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            cancellationToken);

    /// <summary>Answers a request this client cannot serve, so the agent is not left waiting for it.</summary>
    public Task RespondUnsupportedAsync(AcpRequestId requestId, string method, CancellationToken cancellationToken) =>
        transport.RespondErrorAsync(requestId, AcpErrorCodes.MethodNotFound, $"The ACP client does not implement '{method}'.", cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        pumpCancellation.Cancel();
        if (process is not null)
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            if (pumps is { } running)
            {
                await running.WaitAsync(PumpGrace).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException or AcpProtocolException)
        {
            // The connection is gone; its pump has nothing left to do.
        }

        await transport.DisposeAsync().ConfigureAwait(false);
        pumpCancellation.Dispose();
    }
}
