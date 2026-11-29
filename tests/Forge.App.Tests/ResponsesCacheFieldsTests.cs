using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

// The degradation table is process-wide: these four classes add entries and clear the whole table in Dispose, so
// they must not run beside each other (xunit v3 interleaves them, and one class's Clear() erases another's entry
// mid-test). The collection serialises them; nothing else touches ProviderDegradations.
[Collection("provider-degradations")]
public sealed class ResponsesCacheFieldsTests : IDisposable
{
    private const string Completed =
        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n";

    private readonly string id = "resp-" + Guid.NewGuid().ToString("n");

    public void Dispose() => ProviderDegradations.Clear();

    private sealed class Handler(Func<int, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            return answer(Bodies.Count, body);
        }
    }

    private static HttpResponseMessage Ok() =>
        new(HttpStatusCode.OK) { Content = new StringContent(Completed, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage Refuse(string field) =>
        new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent($$$"""{"error":{"message":"Unknown parameter: '{{{field}}}'."}}""", Encoding.UTF8, "application/json"),
        };

    private OpenAiResponsesProvider Provider(Handler handler, string baseUrl, bool key, bool retention) =>
        new(
            new ProviderConfig(id, "openai-responses", baseUrl, "k"),
            new HttpClient(handler),
            options: new ProviderOptions { SendPromptCacheKey = key, SendPromptCacheRetention = retention });

    private static ChatRequest Request(string? ttl = null) =>
        new("sys", [], [ChatMessage.User("hi")], new ModelSettings("m"), ttl is null ? null : new CacheHint(true, Ttl: ttl))
        {
            CacheRoutingKey = "root-1",
        };

    private static async Task<List<ChatStreamEvent>> Drain(OpenAiResponsesProvider provider, ChatRequest request)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var evt in provider.StreamAsync(request, CancellationToken.None))
        {
            events.Add(evt);
        }

        return events;
    }

    [Fact]
    public async Task Key_and_retention_are_sent_only_when_the_options_allow_them()
    {
        var on = new Handler((_, _) => Ok());
        await Drain(Provider(on, "https://api.openai.com/v1", key: true, retention: true), Request("5m"));
        Assert.Contains("\"prompt_cache_key\":\"root-1\"", on.Bodies[0]);
        Assert.Contains("\"prompt_cache_retention\":\"in_memory\"", on.Bodies[0]);

        var off = new Handler((_, _) => Ok());
        await Drain(Provider(off, "https://api.openai.com/v1", key: false, retention: false), Request());
        Assert.DoesNotContain("prompt_cache", off.Bodies[0]);
    }

    [Fact]
    public async Task DeepSeek_gets_the_cache_fields_it_accepts()
    {
        // Measured 2026-11-27: api.deepseek.com answers 200 to both fields and ignores them (hit/miss unchanged), so there is
        // no reason to strip them - and no reason to treat its host specially either. A vendor that refuses one is handled by
        // the one-shot downgrade, not by a hard-coded host list.
        var handler = new Handler((_, _) => Ok());
        await Drain(Provider(handler, "https://api.deepseek.com", key: true, retention: true), Request());
        Assert.Contains("prompt_cache_key", handler.Bodies[0]);
        Assert.Contains("prompt_cache_retention", handler.Bodies[0]);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task A_gateway_that_refuses_the_cache_fields_gets_one_resend_without_them_and_is_remembered()
    {
        var handler = new Handler((n, _) => n == 1 ? Refuse("prompt_cache_key") : Ok());
        var provider = Provider(handler, "https://gateway.example/v1", key: true, retention: true);

        var events = await Drain(provider, Request());

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("prompt_cache_key", handler.Bodies[0]);
        Assert.DoesNotContain("prompt_cache", handler.Bodies[1]);
        Assert.Contains(events, e => e is MessageCompleted { Notice: not null });

        // A new provider for the same endpoint starts out without the fields: the refusal is remembered for the process.
        var next = new Handler((_, _) => Ok());
        await Drain(Provider(next, "https://gateway.example/v1", key: true, retention: true), Request());
        Assert.DoesNotContain("prompt_cache", next.Bodies[0]);
    }

    [Fact]
    public async Task A_gateway_that_names_one_cache_field_at_a_time_is_resent_twice_and_the_turn_survives()
    {
        var handler = new Handler((n, _) => n switch
        {
            1 => Refuse("prompt_cache_retention"),
            2 => Refuse("prompt_cache_key"),
            _ => Ok(),
        });
        var provider = Provider(handler, "https://gateway.example/v1", key: true, retention: true);

        await Drain(provider, Request());

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Contains("prompt_cache_key", handler.Bodies[1]);
        Assert.DoesNotContain("prompt_cache", handler.Bodies[2]);
    }

    [Fact]
    public async Task A_model_that_refuses_only_the_retention_keeps_the_cache_key()
    {
        // The field is named in `param` only: the refusal is read from the body as well as the sentence.
        var handler = new Handler((n, _) => n == 1
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"param":"prompt_cache_retention","message":"Unsupported value"}}""", Encoding.UTF8, "application/json"),
            }
            : Ok());
        var provider = Provider(handler, "https://gateway.example/v1", key: true, retention: true);

        var events = await Drain(provider, Request());

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains(events, e => e is MessageCompleted { Notice: { } notice } && notice.Contains("retention", StringComparison.Ordinal));
        Assert.Contains("\"prompt_cache_retention\":\"24h\"", handler.Bodies[0]);
        Assert.Contains("\"prompt_cache_key\":\"root-1\"", handler.Bodies[1]);
        Assert.DoesNotContain("prompt_cache_retention", handler.Bodies[1]);

        // Remembered for the endpoint: the next provider never sends the retention, and still sends the key.
        var next = new Handler((_, _) => Ok());
        await Drain(Provider(next, "https://gateway.example/v1", key: true, retention: true), Request());
        Assert.Contains("\"prompt_cache_key\":\"root-1\"", next.Bodies[0]);
        Assert.DoesNotContain("prompt_cache_retention", next.Bodies[0]);
    }

    [Fact]
    public async Task A_400_that_is_not_about_the_cache_fields_is_not_retried()
    {
        var handler = new Handler((_, _) => Refuse("temperature"));
        var provider = Provider(handler, "https://gateway.example/v1", key: true, retention: false);

        await Assert.ThrowsAsync<ProviderException>(() => Drain(provider, Request()));

        Assert.Single(handler.Bodies);
    }

    private sealed class Gate(int parties) : HttpMessageHandler
    {
        private readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;
        private int attempts;

        public int Resends => Volatile.Read(ref attempts) - parties;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Interlocked.Increment(ref attempts);
            if (!body.Contains("prompt_cache", StringComparison.Ordinal))
            {
                return Ok();
            }

            // Both requests are in flight with the fields before either one hears the refusal.
            if (Interlocked.Increment(ref count) == parties)
            {
                arrived.SetResult();
            }

            await arrived.Task.WaitAsync(cancellationToken);
            return Refuse("prompt_cache_key");
        }
    }

    [Fact]
    public async Task Two_requests_in_flight_when_the_gateway_refuses_each_get_their_own_resend()
    {
        var gate = new Gate(2);
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig(id, "openai-responses", "https://gateway.example/v1", "k"),
            new HttpClient(gate),
            options: new ProviderOptions { SendPromptCacheKey = true, SendPromptCacheRetention = true });

        var first = Drain(provider, Request());
        var second = Drain(provider, Request());
        await Task.WhenAll(first, second);

        Assert.Equal(2, gate.Resends);
    }
}
