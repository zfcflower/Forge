using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Acp.Protocol;

/// <summary>
/// The ACP client of one agent process: starts it, performs <c>initialize</c> and carries the session calls a provider needs.
/// The shape follows CodeAlta's <c>AcpClient</c> (BSD-2-Clause; see <c>THIRD_PARTY_NOTICES.md</c>) with the calls the provider
/// uses added: <c>session/load</c>/<c>session/resume</c> for continuation and the <c>loadSession</c> client capability.
/// </summary>
internal sealed class AcpClient : IAsyncDisposable
{
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NewSessionTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LoadSessionTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AuthenticateTimeout = TimeSpan.FromMinutes(5);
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

    /// <summary>Whether the process ended or its output closed; the next turn then starts a new one.</summary>
    public bool IsClosed => transport.IsClosed || process is { HasExited: true };

    /// <summary>Ends when the transport faults or closes (unexpected agent exit or explicit disposal).</summary>
    public Task Completion => transport.Completion;

    /// <summary>The error that ended the connection, or null while open.</summary>
    public Exception? ClosedError => transport.ClosedError;

    /// <summary>The agent's capabilities as its <c>initialize</c> answer reported them (empty when it sent none).</summary>
    public JsonElement Capabilities { get; private set; }

    /// <summary>The whole <c>initialize</c> answer, cloned so callers may read it after later traffic.</summary>
    public JsonElement InitializeResult { get; private set; }

    /// <summary>The sign-in methods the agent advertised in <c>initialize</c>.</summary>
    public IReadOnlyList<AcpAuthMethod> AuthMethods { get; private set; } = [];

    /// <summary>
    /// Starts the agent process in <paramref name="workingDirectory"/> and initializes the connection. The client declares
    /// <c>loadSession</c> (it can continue an agent session with a replayed history) and serves no <c>fs/*</c> or
    /// <c>terminal/*</c>: the agent runs its tools itself and only asks for permission.
    /// </summary>
    public static async Task<AcpClient> StartAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        string clientVersion,
        Action<AcpServerMessage> onMessage,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(onMessage);

        var process = AcpProcess.Start(executable, arguments, workingDirectory, environment, executable);
        var transport = new AcpJsonRpcTransport(process.StandardInput) { Message = onMessage };
        var client = new AcpClient(process, transport, pumps: null);
        client.pumps = process.PumpAsync(
            transport.Accept,
            error =>
            {
                var (exitCode, tail) = process.DescribeExit(TimeSpan.FromSeconds(2));
                var ending = exitCode is { } code
                    ? $"The ACP agent exited with code {code}."
                    : "The ACP agent closed its output.";
                var message = tail.Length == 0 ? ending : $"{ending}{Environment.NewLine}{tail}";
                transport.Fault(new AcpConnectionClosedException(message, error));
            },
            client.pumpCancellation.Token);
        try
        {
            await client.InitializeAsync(clientVersion, cancellationToken).ConfigureAwait(false);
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
            await client.InitializeAsync(clientVersion, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(string clientVersion, CancellationToken cancellationToken)
    {
        var result = await transport.RequestAsync(
                "initialize",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("protocolVersion", 1);
                    writer.WriteStartObject("clientCapabilities");
                    writer.WriteBoolean("loadSession", true);
                    writer.WriteStartObject("auth");
                    writer.WriteBoolean("terminal", true);
                    writer.WriteEndObject();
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
        InitializeResult = result.ValueKind == JsonValueKind.Undefined ? default : result.Clone();
        Capabilities = InitializeResult.ValueKind == JsonValueKind.Object && InitializeResult.TryGetProperty("agentCapabilities", out var capabilities)
            ? capabilities.Clone()
            : default;
        AuthMethods = AcpAuth.ParseMethods(InitializeResult);
    }

    /// <summary>Whether the agent reported the <c>session/resume</c> capability (an unstable ACP surface).</summary>
    public bool SupportsResume
    {
        get
        {
            if (Capabilities.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (Capabilities.TryGetProperty("sessionCapabilities", out var sessionCapabilities)
                && sessionCapabilities.ValueKind == JsonValueKind.Object
                && sessionCapabilities.TryGetProperty("resume", out var resume)
                && resume.ValueKind is JsonValueKind.Object or JsonValueKind.True)
            {
                return true;
            }

            return Capabilities.TryGetProperty("resume", out var direct) && direct.ValueKind is JsonValueKind.True or JsonValueKind.Object;
        }
    }

    /// <summary>Whether the agent reported that it can replay a session from <c>session/load</c>; true when it said nothing.</summary>
    public bool SupportsLoad
    {
        get
        {
            if (Capabilities.ValueKind != JsonValueKind.Object
                || !Capabilities.TryGetProperty("loadSession", out var load))
            {
                // ACP v1: loadSession is required of agents unless they say otherwise.
                return true;
            }

            return load.ValueKind == JsonValueKind.True;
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

    /// <summary>Sends <c>authenticate</c> for one method the agent advertised; a browser sign-in may take minutes.</summary>
    public Task<JsonElement> AuthenticateAsync(string methodId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        return transport.RequestAsync(
            "authenticate",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("methodId", methodId);
                writer.WriteEndObject();
            },
            AuthenticateTimeout,
            cancellationToken);
    }

    /// <summary>Continues a stored session with <c>session/load</c>; the answer may carry the replayed session's options.</summary>
    public Task<JsonElement> LoadSessionAsync(string sessionId, string workingDirectory, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/load",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("cwd", workingDirectory);
                writer.WriteStartArray("mcpServers");
                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            LoadSessionTimeout,
            cancellationToken);

    /// <summary>Continues a stored session with <c>session/resume</c> (no history replay); preferred when the agent reports it.</summary>
    public Task<JsonElement> ResumeSessionAsync(string sessionId, string workingDirectory, CancellationToken cancellationToken) =>
        transport.RequestAsync(
            "session/resume",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("cwd", workingDirectory);
                writer.WriteStartArray("mcpServers");
                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            LoadSessionTimeout,
            cancellationToken);

    /// <summary>Sends one user prompt (text, images and file attachments) and waits for the turn to end. The answer's text
    /// arrives as <c>session/update</c> notifications while this waits; the result carries only the stop reason and the usage.</summary>
    public Task<JsonElement> PromptAsync(string sessionId, string text, CancellationToken cancellationToken) =>
        PromptAsync(sessionId, [new TextBlock(text)], cancellationToken);

    /// <summary>Sends one multi-block user prompt and waits for the turn to end.</summary>
    public Task<JsonElement> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> blocks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        return transport.RequestAsync(
            "session/prompt",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteStartArray("prompt");
                var wroteAny = false;
                foreach (var block in blocks)
                {
                    if (WritePromptBlock(writer, block))
                    {
                        wroteAny = true;
                    }
                }

                if (!wroteAny)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", string.Empty);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            Timeout.InfiniteTimeSpan,
            cancellationToken);
    }

    private static bool WritePromptBlock(Utf8JsonWriter writer, ContentBlock block)
    {
        switch (block)
        {
            case TextBlock text:
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", text.Text);
                writer.WriteEndObject();
                return true;

            case ImageBlock image:
                writer.WriteStartObject();
                writer.WriteString("type", "image");
                writer.WriteString("mimeType", image.MediaType);
                writer.WriteString("data", image.Data);
                writer.WriteEndObject();
                return true;

            case FileBlock file when file.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase):
                writer.WriteStartObject();
                writer.WriteString("type", "audio");
                writer.WriteString("mimeType", file.MediaType);
                writer.WriteString("data", file.Data);
                writer.WriteEndObject();
                return true;

            case FileBlock file:
                var name = string.IsNullOrWhiteSpace(file.Name) ? "attachment" : file.Name.Trim();
                writer.WriteStartObject();
                writer.WriteString("type", "resource");
                writer.WriteStartObject("resource");
                writer.WriteString("uri", "forge://attachment/" + Uri.EscapeDataString(name));
                writer.WriteString("mimeType", file.MediaType);
                writer.WriteString("blob", file.Data);
                writer.WriteEndObject();
                writer.WriteEndObject();
                return true;

            default:
                return false;
        }
    }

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

        try
        {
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
        }
        finally
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            pumpCancellation.Dispose();
        }
    }
}
