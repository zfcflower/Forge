using System.Text;
using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

public sealed class McpSseEventStreamTests
{
    [Fact]
    public async Task Consecutive_empty_data_lines_preserve_newlines()
    {
        const string payload = "data:\ndata:\n\ndata:\ndata: foo\n\ndata: a\ndata: b\n\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        using var sse = new SseEventStream(stream);

        var first = await sse.ReadAsync(CancellationToken.None);
        var second = await sse.ReadAsync(CancellationToken.None);
        var third = await sse.ReadAsync(CancellationToken.None);
        var end = await sse.ReadAsync(CancellationToken.None);

        Assert.Equal("\n", first?.Data);
        Assert.Equal("\nfoo", second?.Data);
        Assert.Equal("a\nb", third?.Data);
        Assert.Null(end);
    }

    [Fact]
    public async Task CrLf_split_across_8192_byte_buffer_boundary_does_not_dispatch_early()
    {
        // Place '\r' at index 8191 (last byte of first buffer) and '\n' at index 8192 (first byte of second buffer).
        var prefix = "data: " + new string('a', 8191 - "data: ".Length);
        var payload = prefix + "\r\ndata: tail\r\n\r\n";
        Assert.Equal(8191, Encoding.UTF8.GetByteCount(prefix));

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        using var sse = new SseEventStream(stream);

        var evt = await sse.ReadAsync(CancellationToken.None);
        var end = await sse.ReadAsync(CancellationToken.None);

        Assert.NotNull(evt);
        Assert.Equal(new string('a', 8191 - "data: ".Length) + "\ntail", evt.Value.Data);
        Assert.Null(end);
    }

    [Fact]
    public async Task Multibyte_utf8_split_across_8192_byte_buffer_boundary_decodes_intact()
    {
        // 8190 ASCII bytes + 3-byte UTF-8 char '中' (bytes 8190, 8191, 8192) crosses the 8192-byte boundary.
        const string header = "event: message\nid: 42\ndata: ";
        var padding = new string('x', 8190 - header.Length);
        Assert.Equal(8190, Encoding.UTF8.GetByteCount(header + padding));

        var body = padding + "中文🚀";
        var payload = $"{header}{body}\n\n";

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        using var sse = new SseEventStream(stream);

        var evt = await sse.ReadAsync(CancellationToken.None);
        Assert.NotNull(evt);
        Assert.Equal("42", evt.Value.Id);
        Assert.Equal("message", evt.Value.Name);
        Assert.Equal(body, evt.Value.Data);
    }

    [Fact]
    public async Task ReadAsync_after_dispose_returns_null_and_canceled_token_throws()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("data: hello\n\n"));
        var sse = new SseEventStream(stream);
        sse.Dispose();
        sse.Dispose();

        Assert.Null(await sse.ReadAsync(CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sse.ReadAsync(cts.Token));
    }
}
