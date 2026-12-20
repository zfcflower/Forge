using System.IO.Pipes;
using Forge.Worker.Contracts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>Two <see cref="WorkerChannel"/> endpoints over one named pipe pair, with the host accepting hello.</summary>
internal sealed class WorkerChannelTestPair : IAsyncDisposable
{
    private readonly WorkerChannel host;
    private readonly WorkerChannel worker;

    private WorkerChannelTestPair(WorkerChannel host, WorkerChannel worker)
    {
        this.host = host;
        this.worker = worker;
    }

    public WorkerChannel Host => host;

    public WorkerChannel Worker => worker;

    public static async Task<WorkerChannelTestPair> ConnectAsync(
        Func<string, WorkerPayload, CancellationToken, Task<WorkerPayload>> handler)
    {
        var name = "forge-worker-test-" + Guid.NewGuid().ToString("N")[..16];
        var server = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        var connect = client.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(accept, connect);

        var host = new WorkerChannel(server, ownsStream: true, new WorkerChannelOptions { Name = name });
        var worker = new WorkerChannel(client, ownsStream: true, new WorkerChannelOptions { Name = name });
        host.SetRequestHandler((type, payload, ct) =>
        {
            if (string.Equals(type, WorkerProtocol.OperationHello, StringComparison.Ordinal))
            {
                return Task.FromResult(WorkerPayload.From(
                    new WorkerHelloResponse { Accepted = true },
                    WorkerJsonContext.Default.WorkerHelloResponse));
            }

            return handler(type, payload, ct);
        });
        return new WorkerChannelTestPair(host, worker);
    }

    public async Task StartAsync()
    {
        await host.StartAsync(TestContext.Current.CancellationToken);
        await worker.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await host.DisposeAsync();
        await worker.DisposeAsync();
    }
}
