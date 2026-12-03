using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A server's own read-only declaration decides how its tool is approved (forge-mcp "只读"): the client must carry
/// <c>annotations.readOnlyHint</c> from <c>tools/list</c>, and only a literal <c>true</c> counts.
/// </summary>
public sealed class McpToolAnnotationTests
{
    // forge-mcp/R2
    [Fact]
    public async Task A_tool_the_server_declares_read_only_is_listed_as_read_only_and_no_other_is()
    {
        await using var client = new McpClient(new FakeMcpServer("""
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
}
