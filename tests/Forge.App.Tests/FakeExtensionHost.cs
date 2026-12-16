using System.Text;
using Forge.Abstractions;
using Forge.HostClient;
using Forge.Ipc;
using Forge.Ipc.Protocol;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// The Extension Host's side of the pipe, in process: answers <c>code.execute</c> with a test-written body that calls
/// main-program tools back through <c>host.tool_call</c>, exactly as the script executor does through the real host. No
/// process starts and nothing waits on time, so a test drives the real <see cref="ExtensionHostClient"/> (run binding,
/// resolution, approval, result shaping) deterministically. Every other request is refused, as an unknown operation.
/// </summary>
internal sealed class FakeExtensionHost : IAsyncDisposable
{
    private readonly NamedPipeServerTransport transport;
    private readonly IpcPeer peer;
    private readonly Func<FakeScriptRun, Task<Sdk.CodeExecutionResult>> script;

    private FakeExtensionHost(string pipeName, Func<FakeScriptRun, Task<Sdk.CodeExecutionResult>> script)
    {
        PipeName = pipeName;
        this.script = script;
        transport = new NamedPipeServerTransport(pipeName);
        peer = new IpcPeer(transport, new IpcPeerOptions { DefaultTimeout = Timeout.InfiniteTimeSpan });
        peer.RequestReceived += OnRequestAsync;
    }

    public string PipeName { get; }

    /// <summary>The <c>code.execute</c> requests received, in order.</summary>
    public List<Sdk.CodeExecutionRequest> Requests { get; } = [];

    /// <summary>
    /// Opens the pipe, connects a client with <paramref name="approval"/> as its approval path, and returns both once the
    /// connection is up. <paramref name="script"/> plays the script for every <c>code.execute</c>.
    /// </summary>
    public static async Task<(FakeExtensionHost Host, ExtensionHostClient Client)> ConnectAsync(
        Func<FakeScriptRun, Task<Sdk.CodeExecutionResult>> script,
        Func<ApprovalRequest, CancellationToken, ValueTask<ApprovalDecision>> approval)
    {
        var host = new FakeExtensionHost("forge-test-" + Guid.NewGuid().ToString("N")[..16], script);
        var accepted = host.peer.StartAsync(CancellationToken.None);
        var client = new ExtensionHostClient(
            new HostConnection { PipeName = host.PipeName },
            toolResolver: null,
            approval,
            new ExtensionHostClientOptions { StopRequestTimeout = TimeSpan.FromSeconds(1) });
        await client.StartAsync(CancellationToken.None);
        await accepted;
        return (host, client);
    }

    /// <summary>
    /// A client that is still starting: it retries the pipe until <c>Accept</c> opens it, so a test can act while the client
    /// reports <see cref="HostStatus.Starting"/> and then let it connect.
    /// </summary>
    public static (ExtensionHostClient Client, Func<Task<FakeExtensionHost>> Accept) StartPending(
        Func<FakeScriptRun, Task<Sdk.CodeExecutionResult>> script)
    {
        var pipeName = "forge-test-" + Guid.NewGuid().ToString("N")[..16];
        var client = new ExtensionHostClient(
            new HostConnection { PipeName = pipeName },
            toolResolver: null,
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow),
            new ExtensionHostClientOptions { StopRequestTimeout = TimeSpan.FromSeconds(1) });
        var started = client.StartAsync(CancellationToken.None);
        return (client, async () =>
        {
            var host = new FakeExtensionHost(pipeName, script);
            await host.peer.StartAsync(CancellationToken.None);
            await started;
            return host;
        });
    }

    private async Task OnRequestAsync(IpcMessage message, CancellationToken ct)
    {
        if (!string.Equals(message.Operation, Sdk.ExtensionProtocol.CodeExecute, StringComparison.Ordinal))
        {
            await peer.RespondErrorAsync(message.Id, new IpcError("unsupported", message.Operation), ct);
            return;
        }

        var request = message.Read<Sdk.CodeExecutionRequest>();
        lock (Requests)
        {
            Requests.Add(request);
        }

        var result = await script(new FakeScriptRun(peer, request));
        await peer.RespondAsync(message.Id, result, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await peer.DisposeAsync();
        await transport.DisposeAsync();
    }
}

/// <summary>One <c>code.execute</c> as the fake host plays it: the request, and the inner call a script would make.</summary>
internal sealed class FakeScriptRun(IpcPeer peer, Sdk.CodeExecutionRequest request)
{
    public Sdk.CodeExecutionRequest Request { get; } = request;

    /// <summary>Calls a main-program tool for this run, the way the executor's <c>Tools.CallAsync</c> does through the host.</summary>
    public Task<Sdk.ToolResult> CallAsync(string name, string argumentsJson) =>
        peer.RequestAsync<HostToolCallForward, Sdk.ToolResult>(
            Sdk.ExtensionProtocol.HostToolCall,
            new HostToolCallForward(Request.Context.RunId, "$run_code", name, Encoding.UTF8.GetBytes(argumentsJson)),
            CancellationToken.None);
}
