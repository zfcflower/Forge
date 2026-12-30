using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Forge.App.Cushty;

internal readonly record struct FakeUsage(int PromptTokens, int CompletionTokens, int CachedTokens)
{
    public string ChunkJson() =>
        "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
        + "\"choices\":[],\"usage\":{\"prompt_tokens\":"
        + PromptTokens.ToString(CultureInfo.InvariantCulture)
        + ",\"completion_tokens\":"
        + CompletionTokens.ToString(CultureInfo.InvariantCulture)
        + ",\"prompt_tokens_details\":{\"cached_tokens\":"
        + CachedTokens.ToString(CultureInfo.InvariantCulture)
        + "}}}\n\n";
}

internal sealed class FakeOpenAiServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly object gate = new();
    private readonly List<string> requests = [];
    private readonly List<string> errors = [];
    private readonly Dictionary<string, string> previousByCacheKey = new(StringComparer.Ordinal);
    private readonly Func<string, FakeUsage, string>? payloadFactory;
    private readonly Thread acceptThread;

    public FakeOpenAiServer(Func<string, FakeUsage, string>? payloadFactory = null)
    {
        this.payloadFactory = payloadFactory;
        var bound = false;
        for (var attempt = 0; attempt < 8 && !bound; attempt++)
        {
            var port = FreePort();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                Port = port;
                bound = true;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        if (!bound)
        {
            throw new InvalidOperationException("Could not bind the fake OpenAI loopback server.");
        }

        acceptThread = new Thread(AcceptLoop)
        {
            IsBackground = true,
            Name = "ForgeFakeOpenAiAccept",
        };
        acceptThread.Start();
    }

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

    public int RequestCount
    {
        get
        {
            lock (gate)
            {
                return requests.Count;
            }
        }
    }

    public IReadOnlyList<string> RequestBodies
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (gate)
            {
                return [.. errors];
            }
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        try
        {
            listener.Stop();
        }
        catch (HttpListenerException)
        {
        }

        listener.Close();
        if (!acceptThread.Join(TimeSpan.FromSeconds(2)))
        {
            lock (gate)
            {
                errors.Add("accept thread did not stop in time");
            }
        }

        cancellation.Dispose();
    }

    private void AcceptLoop()
    {
        var ct = cancellation.Token;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = listener.GetContext();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context, ct), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8, leaveOpen: true))
            {
                body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }

            var usage = MeasureUsage(body);
            var bytes = Encoding.UTF8.GetBytes(payloadFactory is null ? DefaultPayload(usage) : payloadFactory(body, usage));
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
        {
            lock (gate)
            {
                errors.Add(ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private static string DefaultPayload(FakeUsage usage)
    {
        var payload = new StringBuilder();
        payload.Append("data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"fake assistant reply marker\"},\"finish_reason\":null}]}\n\n");
        payload.Append("data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
        payload.Append(usage.ChunkJson());
        payload.Append("data: [DONE]\n\n");
        return payload.ToString();
    }

    /// <summary>
    /// Estimates prompt tokens from the body size and reports the bytes shared with the previous request under the same
    /// <c>prompt_cache_key</c> as cached prefix tokens. It is an approximation for tests, not a provider tokenizer.
    /// </summary>
    private FakeUsage MeasureUsage(string body)
    {
        var promptTokens = Math.Max(1, (body.Length + 3) / 4);
        var key = CacheKeyOf(body);
        string? previous;
        lock (gate)
        {
            requests.Add(body);
            previousByCacheKey.TryGetValue(key, out previous);
            if (previousByCacheKey.Count >= 64 && !previousByCacheKey.ContainsKey(key))
            {
                previousByCacheKey.Clear();
            }

            previousByCacheKey[key] = body;
        }

        var cachedTokens = previous is null ? 0 : Math.Min(promptTokens, CommonPrefixLength(previous, body) / 4);
        return new FakeUsage(promptTokens, 20, cachedTokens);
    }

    private static string CacheKeyOf(string body)
    {
        const string Marker = "\"prompt_cache_key\":\"";
        var start = body.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += Marker.Length;
        var end = body.IndexOf('"', start);
        return end < 0 ? string.Empty : body[start..end];
    }

    private static int CommonPrefixLength(string left, string right)
    {
        var limit = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < limit && left[index] == right[index])
        {
            index++;
        }

        return index;
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}
