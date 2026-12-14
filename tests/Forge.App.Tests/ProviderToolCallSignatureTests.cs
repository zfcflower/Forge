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

    [Fact]
    public async Task Reasoning_content_is_preserved_across_interjections_on_tool_call_messages_and_omitted_without_calls()
    {
        var handler = new Capture(_ => Answer());
        var request = new ChatRequest(
            "sys",
            [],
            [
                ChatMessage.User("turn 1"),
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("open-tail thought"), new ToolCallBlock("c0", "read", "{}")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c0", "ok")]),
                ChatMessage.User("interjection"),
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("text-only thought"), new TextBlock("interim answer")]),
                ChatMessage.User("turn 2"),
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("current thought"), new ToolCallBlock("c1", "read", "{}")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok2")]),
                ChatMessage.Assistant(Forge.Core.Agents.AgentLoop.ContextCarrier),
                ChatMessage.User("<forge-context>\ndynamic\n</forge-context>"),
            ],
            new ModelSettings("m"),
            new CacheHint(true, CacheThroughMessageIndex: 7));

        await Ask(handler, Provider(handler, OtherUrl), request);

        using var doc = System.Text.Json.JsonDocument.Parse(handler.Bodies[0]);
        var messages = doc.RootElement.GetProperty("messages");
        // msg[0]=system, msg[1]=user turn1, msg[2]=assistant c0, msg[3]=tool, msg[4]=user interjection,
        // msg[5]=assistant text-only (no tool_calls), msg[6]=user turn2, msg[7]=assistant c1
        Assert.Equal("open-tail thought", messages[2].GetProperty("reasoning_content").GetString());
        Assert.False(messages[5].TryGetProperty("reasoning_content", out _));
        Assert.Equal("current thought", messages[7].GetProperty("reasoning_content").GetString());
    }

    [Fact]
    public async Task Missing_reasoning_content_400_does_not_degrade_or_poison_provider()
    {
        var attempts = 0;
        var handler = new Capture(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Missing reasoning_content field in assistant message at index 2"}}""", Encoding.UTF8, "application/json"),
                };
            }

            return Answer();
        });
        var provider = Provider(handler, OtherUrl);
        var withThinking = new ChatRequest(
            "sys",
            [],
            [
                ChatMessage.User("turn 1"),
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("step thought"), new ToolCallBlock("c1", "read", "{}")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok")]),
            ],
            new ModelSettings("m"));

        await Assert.ThrowsAsync<ProviderException>(() => Ask(handler, provider, withThinking));
        Assert.Equal(1, attempts);

        // Next provider instance for the same endpoint must NOT be degraded.
        await Ask(handler, Provider(handler, OtherUrl), withThinking);
        Assert.Equal(2, attempts);
        Assert.Contains("reasoning_content", handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Assistant_without_thinking_block_writes_no_reasoning_content()
    {
        var handler = new Capture(_ => Answer());
        await Ask(
            handler,
            Provider(handler, OtherUrl),
            Reply(new ToolCallBlock("c1", "read", """{"path":"a.cs"}""")));

        Assert.DoesNotContain("reasoning_content", handler.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reasoning_content_refusal_degrades_once_with_notice_and_is_remembered()
    {
        var attempts = 0;
        var handler = new Capture(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unknown parameter: reasoning_content","param":"messages[2].reasoning_content"}}""", Encoding.UTF8, "application/json"),
                };
            }

            return Answer();
        });
        var provider = Provider(handler, OtherUrl);
        var request = new ChatRequest(
            "sys",
            [],
            [
                ChatMessage.User("turn 1"),
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("step thought"), new ToolCallBlock("c1", "read", "{}")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok")]),
            ],
            new ModelSettings("m"));

        string? notice = null;
        await foreach (var evt in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
            if (evt is MessageCompleted done)
            {
                notice = done.Notice;
            }
        }

        Assert.Equal(2, attempts);
        Assert.Contains("reasoning_content", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning_content", handler.Bodies[1], StringComparison.Ordinal);
        Assert.NotNull(notice);

        await Ask(handler, Provider(handler, OtherUrl), request);
        Assert.Equal(3, attempts);
        Assert.DoesNotContain("reasoning_content", handler.Bodies[2], StringComparison.Ordinal);
    }
}