using System.Text;
using System.Text.Json;
using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A server's own read-only declaration decides how its tool is approved (forge-mcp "只读"): the client must carry
/// <c>annotations.readOnlyHint</c> from <c>tools/list</c>, and only a literal <c>true</c> counts.
/// </summary>
public sealed class McpToolAnnotationTests
{
    [Fact]
    public async Task A_tool_the_server_declares_read_only_is_listed_as_read_only_and_no_other_is()
    {
        await using var client = new McpClient(new ScriptedServer("""
            [
              {"name":"read_file","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"write_file","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":false,"destructiveHint":true}},
              {"name":"search","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":"true"}},
              {"name":"plain","inputSchema":{"type":"object"}}
            ]
            """));

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var tools = await client.ListToolsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [("read_file", true), ("write_file", false), ("search", false), ("plain", false)],
            tools.Select(static tool => (tool.Name, tool.ReadOnlyHint)));
    }

    /// <summary>An in-memory MCP server: answers <c>initialize</c> and <c>tools/list</c> on the call that sends the request.</summary>
    private sealed class ScriptedServer(string toolsJson) : IMcpTransport
    {
        public string Name => "scripted";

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
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"t","version":"1"}}""",
                "tools/list" => $$"""{"tools":{{toolsJson}}}""",
                var method => throw new InvalidOperationException($"unexpected {method}"),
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
}
