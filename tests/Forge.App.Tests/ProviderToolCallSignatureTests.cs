using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Gemini's tool-call receipt (<c>extra_content.google.thought_signature</c>) on the Chat Completions wire: it is read off
/// the stream however late it arrives, replayed verbatim to the endpoint that issued it, replaced by the documented
/// placeholder when a call has none, and never written to an endpoint that does not check it — an unknown field there is
/// a 400. See forge-core-providers「工具调用签名」.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderToolCallSignatureTests : IDisposable
{
    private const string GoogleUrl = "https://generativelanguage.googleapis.com/v1beta/openai/";
    private const string OtherUrl = "https://gateway.example/v1";
    private const string Sentinel = "skip_thought_signature_validator";

    private readonly string id = "sig-" + Guid.NewGuid().ToString("n");

    public void Dispose() => ProviderDegradations.Clear();

    private sealed class Capture(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return answer(Bodies.Count);
        }
    }

    private OpenAiCompatibleProvider Provider(Capture handler, string baseUrl) =>
        new(new ProviderConfig(id, "openai-compatible", baseUrl, "k"), new HttpClient(handler));

    private static IReadOnlyList<string> CallStream(string? signature, bool late) =>
        [
            late
                ? FakeSse.Frame("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"read","arguments":"{\"path\":\"a.cs\"}"}}]}}]}""")
                : FakeSse.Frame("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"read","arguments":"{\"path\":\"a.cs\"}"},"extra_content":{"google":{"thought_signature":"sig-1"}}}]}}]}"""),
            late && signature is not null
                ? FakeSse.Frame("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"extra_content\":{\"google\":{\"thought_signature\":\"__SIG__\"}}}]}}]}".Replace("__SIG__", signature, StringComparison.Ordinal))
                : FakeSse.Frame("""{"choices":[{"delta":{}}]}"""),
            FakeSse.Frame("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""),
            FakeSse.Done,
        ];

    private static ChatRequest Reply(ToolCallBlock call) =>
        new("sys", [], [ChatMessage.User("hi"), new ChatMessage(MessageRole.Assistant, [call])], new ModelSettings("m"));

    private static async Task<ChatMessage> Ask(Capture handler, OpenAiCompatibleProvider provider, ChatRequest request)
    {
        ChatMessage? answer = null;
        await foreach (var evt in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
            if (evt is MessageCompleted done)
            {
                answer = done.Message;
            }
        }

        Assert.NotNull(answer);
        return answer;
    }

    private static HttpResponseMessage Answer() =>
        FakeSse.Ok(FakeSse.Body(CallStream(null, late: false)));

    // forge-core-providers/R5
    [Fact]
    public async Task A_signature_on_the_opening_chunk_lands_on_the_call()
    {
        var handler = new Capture(_ => Answer());
        var answer = await Ask(handler, Provider(handler, GoogleUrl), Reply(new ToolCallBlock("c0", "noop", "{}")));

        var call = Assert.IsType<ToolCallBlock>(answer.Content[0]);
        Assert.Equal("sig-1", call.Signature);
    }

    [Fact]
    public async Task A_signature_that_arrives_after_the_arguments_still_lands_on_the_call()
    {
        var handler = new Capture(_ => FakeSse.Ok(FakeSse.Body(CallStream("sig-late", late: true))));
        var answer = await Ask(handler, Provider(handler, GoogleUrl), Reply(new ToolCallBlock("c0", "noop", "{}")));

        Assert.Equal("sig-late", Assert.IsType<ToolCallBlock>(answer.Content[0]).Signature);
    }

    [Fact]
    public async Task The_google_endpoint_gets_the_signature_back_verbatim()
    {
        var handler = new Capture(_ => Answer());
        await Ask(
            handler,
            Provider(handler, GoogleUrl),
            Reply(new ToolCallBlock("c1", "read", """{"path":"a.cs"}""", "sig-1")));

        var sent = handler.Bodies[0];
        Assert.Contains("\"extra_content\":{\"google\":{\"thought_signature\":\"sig-1\"}}", sent, StringComparison.Ordinal);
        Assert.DoesNotContain(Sentinel, sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_without_a_signature_gets_the_placeholder_on_the_google_endpoint()
    {
        var handler = new Capture(_ => Answer());
        await Ask(
            handler,
            Provider(handler, GoogleUrl),
            Reply(new ToolCallBlock("c1", "read", """{"path":"a.cs"}""")));

        Assert.Contains(
            "\"extra_content\":{\"google\":{\"thought_signature\":\"" + Sentinel + "\"}}",
            handler.Bodies[0],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_signature_replays_as_the_placeholder_not_as_an_empty_receipt()
    {
        var handler = new Capture(_ => Answer());
        await Ask(
            handler,
            Provider(handler, GoogleUrl),
            Reply(new ToolCallBlock("c1", "read", "{\"path\":\"a.cs\"}") { Signature = "" }));

        var sent = handler.Bodies[0];
        Assert.Contains(Sentinel, sent, StringComparison.Ordinal);
        Assert.DoesNotContain("thought_signature\":\"\"", sent, StringComparison.Ordinal);
    }

    // forge-core-providers/R5
    [Fact]
    public async Task Another_endpoint_gets_no_signature_field_even_when_the_call_has_one()
    {
        var handler = new Capture(_ => Answer());
        await Ask(
            handler,
            Provider(handler, OtherUrl),
            Reply(new ToolCallBlock("c1", "read", """{"path":"a.cs"}""", "sig-1")));

        var sent = handler.Bodies[0];
        Assert.DoesNotContain("extra_content", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("sig-1", sent, StringComparison.Ordinal);
        Assert.DoesNotContain(Sentinel, sent, StringComparison.Ordinal);
    }
}