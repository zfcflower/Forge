using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests for provider timeout enforcement, error-body bounding, credential caching,
/// singleflight exchange gates, and proactive token refresh without wasted 401 calls.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderCredentialAndTimeoutTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "forge-tests-" + Guid.NewGuid().ToString("n"));

    public ProviderCredentialAndTimeoutTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        ProviderDegradations.Clear();
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort temp cleanup
        }
    }

    #region 1. HttpChatProvider header timeout & error-body timeout

    [Fact]
    public async Task HttpChatProvider_stalled_SendAsync_hits_idle_timeout_and_throws_retryable_ProviderException()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var timeout = TimeSpan.FromSeconds(20);
        var stallGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CapturingHandler(async (req, ct) =>
        {
            await stallGate.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
            new HttpClient(handler),
            idleTimeout: timeout,
            time: clock);

        var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
        var streamTask = Task.Run(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
            {
            }
        }, TestContext.Current.CancellationToken);

        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(timeout);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => streamTask);
        Assert.True(failure.Retryable);
        Assert.Contains("timed out", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpChatProvider_stalled_error_body_hits_timeout_and_throws_status_code_without_hanging()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var timeout = TimeSpan.FromSeconds(30);
        var stallGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CapturingHandler((req, ct) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StreamContent(new StalledReadStream(stallGate.Task, streamEntered)),
            };
            return Task.FromResult(response);
        });

        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
            new HttpClient(handler),
            idleTimeout: timeout,
            time: clock);

        var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
        var streamTask = Task.Run(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
            {
            }
        }, TestContext.Current.CancellationToken);

        // Wait until StalledReadStream.ReadAsync is entered inside ReadErrorBodyAsync (so timer #2 is armed)
        await streamEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        // Advance past body timeout (capped at MaxErrorBodyTimeout = 15s)
        clock.Advance(TimeSpan.FromSeconds(15));

        var failure = await Assert.ThrowsAsync<ProviderException>(() => streamTask);
        Assert.Equal(500, failure.StatusCode);
        Assert.Contains("500", failure.Message, StringComparison.Ordinal);
        Assert.Contains("<unreadable body>", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpChatProvider_stream_failure_includes_elapsed_silence_bytes_and_premature_close_label()
    {
        const string firstSseChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n";
        var chunkBytes = Encoding.UTF8.GetBytes(firstSseChunk);

        // Case 1: ResponseEnded after partial streaming -> labels premature close with elapsed, silence, and byte count.
        {
            var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
            var readIndex = 0;
            var bodyStream = new ScriptedReadStream((buffer, ct) =>
            {
                if (readIndex++ == 0)
                {
                    clock.Advance(TimeSpan.FromSeconds(12.5));
                    chunkBytes.CopyTo(buffer);
                    return ValueTask.FromResult(chunkBytes.Length);
                }

                clock.Advance(TimeSpan.FromSeconds(4.2));
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            });

            var handler = new CapturingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(bodyStream),
            }));
            using var http = new HttpClient(handler);
            var provider = new OpenAiCompatibleProvider(
                new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
                http,
                idleTimeout: TimeSpan.FromSeconds(30),
                time: clock);

            var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
            var failure = await Assert.ThrowsAsync<ProviderException>(async () =>
            {
                await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
                {
                }
            });

            Assert.True(failure.Retryable);
            Assert.IsType<HttpIOException>(failure.InnerException);
            Assert.Equal(
                $"test-p: response stream failed (upstream closed prematurely after 16.7s, 4.2s since last chunk, {chunkBytes.Length} bytes): The response ended prematurely. (ResponseEnded)",
                failure.Message);
        }

        // Case 2: Transport failure before any bytes arrived -> omits silence interval, reports 0 bytes.
        {
            var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
            var bodyStream = new ScriptedReadStream((_, _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(3.0));
                throw new IOException("connection reset");
            });

            var handler = new CapturingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(bodyStream),
            }));
            using var http = new HttpClient(handler);
            var provider = new OpenAiCompatibleProvider(
                new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
                http,
                idleTimeout: TimeSpan.FromSeconds(30),
                time: clock);

            var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
            var failure = await Assert.ThrowsAsync<ProviderException>(async () =>
            {
                await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
                {
                }
            });

            Assert.True(failure.Retryable);
            Assert.Equal("test-p: response stream failed (after 3.0s, 0 bytes): connection reset", failure.Message);
        }

        // Case 3: Stream idle timeout after receiving a chunk -> includes total elapsed, silence duration, and bytes read.
        {
            var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
            var timeout = TimeSpan.FromSeconds(20);
            var stallGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readIndex = 0;

            var bodyStream = new ScriptedReadStream(async (buffer, ct) =>
            {
                if (readIndex++ == 0)
                {
                    clock.Advance(TimeSpan.FromSeconds(1.5));
                    chunkBytes.CopyTo(buffer);
                    return chunkBytes.Length;
                }

                secondReadEntered.TrySetResult();
                await stallGate.Task.WaitAsync(ct);
                return 0;
            });

            var handler = new CapturingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(bodyStream),
            }));
            using var http = new HttpClient(handler);
            var provider = new OpenAiCompatibleProvider(
                new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
                http,
                idleTimeout: timeout,
                time: clock);

            var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
            var streamTask = Task.Run(async () =>
            {
                await foreach (var _ in provider.StreamAsync(request, TestContext.Current.CancellationToken))
                {
                }
            }, TestContext.Current.CancellationToken);

            await secondReadEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            clock.Advance(timeout);

            var failure = await Assert.ThrowsAsync<ProviderException>(() => streamTask);
            Assert.True(failure.Retryable);
            Assert.IsType<TimeoutException>(failure.InnerException);
            Assert.Equal(
                $"test-p: stream idle timeout (after 21.5s, 20.0s since last chunk, {chunkBytes.Length} bytes).",
                failure.Message);
        }
    }

    [Fact]
    public async Task HttpChatProvider_stream_ending_without_a_terminal_event_reports_elapsed_silence_and_bytes()
    {
        // What the opencode-go incident left behind: a 200 stream that had already produced its first chunk and then ended
        // cleanly (read returns 0) with neither a finish_reason nor [DONE]. The error has to say how much arrived and how
        // long it had been quiet, or the transcript cannot tell a hung-up endpoint from one that closed before saying anything.
        const string partialChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n";
        var chunkBytes = Encoding.UTF8.GetBytes(partialChunk);
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var readIndex = 0;
        var bodyStream = new ScriptedReadStream((buffer, ct) =>
        {
            if (readIndex++ == 0)
            {
                clock.Advance(TimeSpan.FromSeconds(12.5));
                chunkBytes.CopyTo(buffer);
                return ValueTask.FromResult(chunkBytes.Length);
            }

            clock.Advance(TimeSpan.FromSeconds(4.2));
            return ValueTask.FromResult(0);
        });

        var handler = new CapturingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(bodyStream),
        }));
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatibleProvider(
            new ProviderConfig("test-p", "openai-compatible", "https://api.example/v1", "test-key"),
            http,
            idleTimeout: TimeSpan.FromSeconds(30),
            time: clock);

        var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));
        var events = new List<ChatStreamEvent>();
        var failure = await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var evt in provider.StreamAsync(request, TestContext.Current.CancellationToken))
            {
                events.Add(evt);
            }
        });

        Assert.True(failure.Retryable);
        // The partial answer had already been handed to the caller before the stream ended.
        Assert.Equal("hi", Assert.IsType<TextDelta>(Assert.Single(events)).Text);
        Assert.Equal(
            $"test-p: response stream ended before the turn completed (after 16.7s, 4.2s since last chunk, {chunkBytes.Length} bytes).",
            failure.Message);
    }

    #endregion

    #region 7. CopilotAuthentication timeout & bounded error body

    [Fact]
    public async Task CopilotAuthentication_stalled_exchange_hits_30s_timeout_and_throws_retryable_ProviderException()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var stallGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CapturingHandler(async (req, ct) =>
        {
            await stallGate.Task.WaitAsync(ct);
            throw new InvalidOperationException("unreachable");
        });

        var auth = new CopilotAuthentication(new HttpClient(handler), clock);
        var exchangeTask = auth.ExchangeAsync("ghu_test_token", TestContext.Current.CancellationToken);

        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(30));

        var failure = await Assert.ThrowsAsync<ProviderException>(() => exchangeTask);
        Assert.True(failure.Retryable);
        Assert.Contains("timed out", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CopilotAuthentication_large_non_2xx_error_body_is_bounded()
    {
        // 20,000 bytes error body, exceeding MaxErrorBodyLength (1024 chars) and MaxErrorBodyBytes (4096 bytes)
        var largeBody = new string('x', 20_000);
        var handler = new CapturingHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(largeBody, Encoding.UTF8, "text/plain"),
        }));

        var auth = new CopilotAuthentication(new HttpClient(handler));
        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => auth.StartAsync(null, TestContext.Current.CancellationToken));

        Assert.Equal(502, failure.StatusCode);
        var storedBody = (string)failure.Data[ProviderErrors.ErrorBodyKey]!;
        Assert.NotNull(storedBody);
        Assert.Equal(1024, storedBody.Length);
    }

    #endregion

    #region 8. Credentials caching, refresh gate, and proactive refresh

    [Fact]
    public async Task ProviderCredentials_coalesces_concurrent_copilot_exchanges_into_single_http_request()
    {
        var secretsDir = Path.Combine(tempDir, "secrets");
        var secrets = new ProviderSecretStore(secretsDir);
        const string providerId = "copilot-test";
        secrets.Set(ProviderCredentials.CopilotUserTokenReference(providerId), "ghu_valid_user_token");

        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var exchangeCount = 0;
        var enteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchangeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new CapturingHandler(async (req, ct) =>
        {
            Interlocked.Increment(ref exchangeCount);
            enteredGate.TrySetResult();
            await exchangeGate.Task.WaitAsync(ct);

            var expiresAt = clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds();
            var json = $"{{\"token\":\"session-token-abc\",\"expires_at\":{expiresAt}}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var credentials = new ProviderCredentials(new HttpClient(handler), secrets, time: clock);

        // Start first request
        var task1 = credentials.GetCopilotSessionAsync(providerId, TestContext.Current.CancellationToken);

        // Wait until task1 has entered SendAsync (holding the provider refresh gate)
        await enteredGate.Task.WaitAsync(TestContext.Current.CancellationToken);

        // Start second request while first is still inside the exchange gate
        var task2 = credentials.GetCopilotSessionAsync(providerId, TestContext.Current.CancellationToken);

        // Release exchangeGate to let the single exchange complete
        exchangeGate.SetResult();

        var session1 = await task1;
        var session2 = await task2;

        Assert.Equal("session-token-abc", session1.Token);
        Assert.Equal("session-token-abc", session2.Token);
        Assert.Equal(1, exchangeCount);
    }

    [Fact]
    public async Task CredentialedChatProvider_proactively_refreshes_expired_credential_without_wasted_401()
    {
        var secretsDir = Path.Combine(tempDir, "secrets2");
        var secrets = new ProviderSecretStore(secretsDir);
        const string providerId = "copilot-p";
        secrets.Set(ProviderCredentials.CopilotUserTokenReference(providerId), "ghu_test_token");

        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var exchangeCount = 0;

        var handler = new CapturingHandler((req, ct) =>
        {
            var count = Interlocked.Increment(ref exchangeCount);
            // Token 1 or Token 2, each valid for 30 minutes from current clock time
            var expiresAt = clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds();
            var json = $"{{\"token\":\"session-token-{count}\",\"expires_at\":{expiresAt}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        });

        var credentials = new ProviderCredentials(new HttpClient(handler), secrets, time: clock);

        var tokensUsed = new List<string>();
        var chatProvider = new CredentialedChatProvider(
            providerId,
            ProviderCredentialKind.GitHubCopilot,
            "https://api.example/v1",
            credentials,
            (token, baseUrl, authStyle, headers) =>
            {
                return new StubChatProvider(providerId, req =>
                {
                    tokensUsed.Add(token);
                    return SingleTextStream("ok");
                });
            });

        var request = new ChatRequest("system", [], [ChatMessage.User("hi")], new ModelSettings("model-1"));

        // Turn 1: uses initial session (session-token-1)
        await foreach (var _ in chatProvider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
        }

        Assert.Single(tokensUsed);
        Assert.Equal("session-token-1", tokensUsed[0]);
        Assert.Equal(1, exchangeCount);

        // Advance clock past 30 minute expiry (35 minutes)
        clock.Advance(TimeSpan.FromMinutes(35));

        // Turn 2: proactive refresh detects expired session, gets session-token-2 without sending HTTP 401
        await foreach (var _ in chatProvider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(2, tokensUsed.Count);
        Assert.Equal("session-token-2", tokensUsed[1]);
        Assert.Equal(2, exchangeCount);
    }

    #endregion

    #region Helpers

    private static async IAsyncEnumerable<ChatStreamEvent> SingleTextStream(string text)
    {
        yield return new TextDelta(text);
        yield return new MessageCompleted(ChatMessage.Assistant(text), new TokenUsage(1, 1), StopReason.EndTurn);
    }

    private sealed class StubChatProvider(string id, Func<ChatRequest, IAsyncEnumerable<ChatStreamEvent>> stream) : IChatProvider
    {
        public string Id => id;

        public IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct) => stream(request);
    }

    private sealed class ScriptedReadStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            read(buffer, cancellationToken);
    }

    private sealed class StalledReadStream(Task gate, TaskCompletionSource? entered = null) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered?.TrySetResult();
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, cancellationToken);
    }

    #endregion
}
