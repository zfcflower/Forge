using System.Text;
using System.Text.Json;
using Forge.Mcp;

namespace Forge.App.Tests;

/// <summary>
/// An MCP server in memory: answers <c>initialize</c> (tools, plus <paramref name="instructions"/> when given) and
/// <c>tools/list</c> with the given tools on the call that sends the request, and any other request with an empty result.
/// No process, no timing.
/// </summary>
internal sealed class FakeMcpServer(string toolsJson, string? instructions = null) : IMcpTransport
{
    public string Name => "fake";

    public bool IsConnected { get; private set; }

    public event Action<ReadOnlyMemory<byte>>? MessageReceived;

    public event Action<Exception?>? Closed;

    public Task StartAsync(CancellationToken ct)
    {
        IsConnected = true;
        return Task.CompletedTask;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
    {
        using var request = JsonDocument.Parse(payload);
        if (!request.RootElement.TryGetProperty("id", out var id))
        {
            return ValueTask.CompletedTask;
        }

        var result = request.RootElement.GetProperty("method").GetString() switch
        {
            "initialize" => instructions is null
                ? """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"fake","version":"1"}}"""
                : """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"instructions":"""
                    + JsonSerializer.Serialize(instructions)
                    + ""","serverInfo":{"name":"fake","version":"1"}}""",
            "tools/list" => $$"""{"tools":{{toolsJson}}}""",
            _ => "{}",
        };
        MessageReceived?.Invoke(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}"""));
        return ValueTask.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        IsConnected = false;
        Closed?.Invoke(null);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
