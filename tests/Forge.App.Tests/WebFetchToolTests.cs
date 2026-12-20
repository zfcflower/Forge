using System.Net;
using Forge.Abstractions;
using Forge.Core.Tools.Web;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>web_fetch</c>'s `maxBytes` follows the numeric rule: 0 or omitted means the whole page (the schema's floor), a negative
/// value is a malformed call rather than a second spelling of "no limit", and it is rejected before any request leaves.
/// </summary>
public sealed class WebFetchToolTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-web-fetch-");

    public void Dispose() => TempDirectories.Delete(root);

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>ok</body></html>", System.Text.Encoding.UTF8, "text/html"),
            });
        }
    }

    private sealed class TextHandler(string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, System.Text.Encoding.UTF8, "text/plain"),
            });
    }

    private static WebFetchTool Tool(HttpClient http) =>
        new(http, static (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]));

    [Fact]
    public async Task A_negative_maxBytes_is_an_argument_error_and_sends_nothing()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var tool = Tool(http);

        var result = await tool.InvokeAsync(
            new ToolCall("call", "web_fetch", """{"url":"https://example.com/","maxBytes":-1}"""),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("must be at least 0", result.Content, StringComparison.Ordinal);
        Assert.Equal(0, handler.Attempts);
    }

    [Fact]
    public async Task Zero_maxBytes_still_fetches_the_whole_page()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var tool = Tool(http);

        var result = await tool.InvokeAsync(
            new ToolCall("call", "web_fetch", """{"url":"https://example.com/","maxBytes":0}"""),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(1, handler.Attempts);
        Assert.Contains("ok", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxBytes_cuts_utf8_on_a_character_boundary_and_reports_byte_counts()
    {
        const string body = "中文内容测试";
        using var http = new HttpClient(new TextHandler(body));
        var tool = Tool(http);

        var result = await tool.InvokeAsync(
            new ToolCall("call", "web_fetch", """{"url":"https://example.com/","maxBytes":8}"""),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        // Each CJK character is three UTF-8 bytes: an 8-byte cap keeps two characters (6 bytes), never half a character.
        Assert.False(result.IsError, result.Content);
        Assert.Contains("中文", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("中文字", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', result.Content);
        Assert.Contains("showing 6 of 18 bytes", result.Content, StringComparison.Ordinal);
    }
}
