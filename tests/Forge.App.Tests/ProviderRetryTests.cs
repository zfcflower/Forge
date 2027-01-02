using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Net;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

public sealed class ProviderRetryTests
{
    private static readonly Uri Endpoint = new("https://api.example.com/v1/models");

    [Fact]
    public void ProviderErrors_classifiers_unify_certificate_unreachable_timeout_and_retryability()
    {
        var ct = TestContext.Current.CancellationToken;
        var certEx = new ProviderException(
            "tls failed",
            retryable: true,
            statusCode: 500,
            inner: new AuthenticationException("certificate verify failed"));
        certEx.Data[ProviderErrors.ShouldRetryKey] = true;
        Assert.True(ProviderErrors.IsCertificateFailure(certEx));
        Assert.False(ProviderErrors.IsRetryable(certEx, ct));

        var certTextEx = new HttpRequestException("SSL certificate verification failed: SELF_SIGNED_CERT_IN_CHAIN");
        Assert.True(ProviderErrors.IsCertificateFailure(certTextEx));
        Assert.False(ProviderErrors.IsRetryableTransportFailure(certTextEx));
        Assert.False(ProviderErrors.IsRetryable(certTextEx, ct));

        var shouldRetryFalse = new ProviderException("fatal", retryable: true, statusCode: 503);
        shouldRetryFalse.Data[ProviderErrors.ShouldRetryKey] = false;
        Assert.False(ProviderErrors.IsRetryable(shouldRetryFalse, ct));

        var shouldRetryTrue = new ProviderException("transient", retryable: false, statusCode: 400);
        shouldRetryTrue.Data[ProviderErrors.ShouldRetryKey] = true;
        Assert.True(ProviderErrors.IsRetryable(shouldRetryTrue, ct));

        var refused = new HttpRequestException("blocked", new NetworkAddressRefusedException("127.0.0.1", IPAddress.Loopback));
        Assert.False(ProviderErrors.IsRetryableTransportFailure(refused));
        Assert.False(ProviderErrors.IsRetryable(refused, ct));

        var proxyAuth = new HttpRequestException(HttpRequestError.UserAuthenticationError, "407");
        Assert.False(ProviderErrors.IsRetryableTransportFailure(proxyAuth));

        var unreachable = new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound));
        Assert.True(ProviderErrors.IsUnreachable(unreachable));
        Assert.True(ProviderErrors.IsRetryable(unreachable, ct));

        var headerTimeout = new ProviderException("silent", retryable: true) { HeaderTimeout = true };
        Assert.True(ProviderErrors.IsTimeout(headerTimeout));

        var quota = new ProviderException("insufficient_quota", retryable: true, statusCode: 429);
        Assert.True(ProviderErrors.IsQuota(quota, new ModelSettings("m"), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task SendHttpAsync_retries_transient_503_and_response_ended_then_returns_200()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var attempts = 0;
        var handler = new ScriptedHandler(_ =>
        {
            var n = Interlocked.Increment(ref attempts);
            return n switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => throw new HttpIOException(HttpRequestError.ResponseEnded, "dropped"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json"),
                },
            };
        });
        using var http = new HttpClient(handler);

        var sendTask = ProviderRetry.SendHttpAsync(
            http,
            () => new HttpRequestMessage(HttpMethod.Get, Endpoint),
            ProviderRetry.HttpMetadata,
            TestContext.Current.CancellationToken,
            clock);

        // Advance deterministically for both retry waits (each <= 1.5s).
        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(2));

        using var response = await sendTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task SendHttpAsync_never_retries_client_errors_should_retry_false_or_certificate_errors()
    {
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound })
        {
            var calls = 0;
            var handler = new ScriptedHandler(_ =>
            {
                calls++;
                return new HttpResponseMessage(status);
            });
            using var http = new HttpClient(handler);
            using var response = await ProviderRetry.SendHttpAsync(
                http,
                () => new HttpRequestMessage(HttpMethod.Get, Endpoint),
                ProviderRetry.HttpMetadata,
                TestContext.Current.CancellationToken);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(1, calls);
        }

        var vetoCalls = 0;
        var vetoHandler = new ScriptedHandler(_ =>
        {
            vetoCalls++;
            var msg = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            msg.Headers.TryAddWithoutValidation("x-should-retry", "false");
            return msg;
        });
        using (var http = new HttpClient(vetoHandler))
        using (var response = await ProviderRetry.SendHttpAsync(
            http,
            () => new HttpRequestMessage(HttpMethod.Get, Endpoint),
            ProviderRetry.HttpMetadata,
            TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal(1, vetoCalls);
        }

        var certCalls = 0;
        var certHandler = new ScriptedHandler(_ =>
        {
            certCalls++;
            throw new HttpRequestException("tls", new AuthenticationException("bad cert"));
        });
        using (var http = new HttpClient(certHandler))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => ProviderRetry.SendHttpAsync(
                http,
                () => new HttpRequestMessage(HttpMethod.Get, Endpoint),
                ProviderRetry.HttpMetadata,
                TestContext.Current.CancellationToken));
            Assert.Equal(1, certCalls);
        }
    }

    [Fact]
    public async Task SendHttpAsync_returns_immediately_when_Retry_After_exceeds_profile_cap()
    {
        var calls = 0;
        var handler = new ScriptedHandler(_ =>
        {
            calls++;
            var msg = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            msg.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return msg;
        });
        using var http = new HttpClient(handler);

        using var response = await ProviderRetry.SendHttpAsync(
            http,
            () => new HttpRequestMessage(HttpMethod.Get, Endpoint),
            ProviderRetry.HttpMetadata,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ProviderModelListing_and_ModelCatalogFetcher_recover_after_transient_503()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var ct = TestContext.Current.CancellationToken;
        var fixedNow = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var listCalls = 0;
        var listHandler = new ScriptedHandler(_ => Interlocked.Increment(ref listCalls) == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"gpt-test"}]}""", Encoding.UTF8, "application/json"),
            });
        using (var listHttp = new HttpClient(listHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var listTask = ProviderModelListing.FetchAsync(
                "https://api.example.com/v1",
                headers: null,
                listHttp,
                ct,
                time: clock);
            await clock.WaitForTimerAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(1));

            var list = await listTask;
            Assert.Equal(2, listCalls);
            Assert.Equal(["gpt-test"], list.Ids);
        }

        var catalogCalls = 0;
        var catalogHandler = new ScriptedHandler(_ => Interlocked.Increment(ref catalogCalls) == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"demo":{"id":"demo","models":{"m1":{"id":"m1","name":"M1","limit":{"context":128000,"output":8192}}}}}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        using (var catalogHttp = new HttpClient(catalogHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var catalogTask = ModelCatalogFetcher.FetchAsync(
                catalogHttp,
                "https://models.example.com/api.json",
                etag: null,
                fixedNow,
                ct: ct,
                time: clock);
            await clock.WaitForTimerAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(1));

            var result = await catalogTask;
            Assert.Equal(2, catalogCalls);
            Assert.Equal(ModelCatalogFetchStatus.Updated, result.Status);
            Assert.NotNull(result.Snapshot);
        }
    }

    [Fact]
    public async Task ProviderDeviceCode_RefreshAsync_retries_transient_503_and_respects_should_retry_false_and_401()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var ct = TestContext.Current.CancellationToken;

        // Transient 503 then ResponseEnded then 200 OK.
        var calls = 0;
        var transientHandler = new ScriptedHandler(_ => Interlocked.Increment(ref calls) switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            2 => throw new HttpIOException(HttpRequestError.ResponseEnded, "dropped"),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"ok"}""", Encoding.UTF8, "application/json"),
            },
        });
        using (var http = new HttpClient(transientHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var refreshTask = Forge.App.Backend.Providers.ProviderDeviceCode.RefreshAsync(
                http,
                clock,
                "TestProvider",
                "https://auth.example.com/token",
                [new KeyValuePair<string, string>("grant_type", "refresh_token")],
                "rt-1",
                static (root, _, _) => root.GetProperty("access_token").GetString()!,
                ct);
            await clock.WaitForTimerAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(2));
            await clock.WaitForTimerAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(2));

            Assert.Equal("ok", await refreshTask);
            Assert.Equal(3, calls);
        }

        // x-should-retry: false on 500 stops immediately.
        var vetoCalls = 0;
        var vetoHandler = new ScriptedHandler(_ =>
        {
            vetoCalls++;
            var msg = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            msg.Headers.TryAddWithoutValidation("x-should-retry", "false");
            return msg;
        });
        using (var http = new HttpClient(vetoHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            await Assert.ThrowsAsync<ProviderException>(() => Forge.App.Backend.Providers.ProviderDeviceCode.RefreshAsync(
                http,
                clock,
                "TestProvider",
                "https://auth.example.com/token",
                [],
                "rt-1",
                static (_, _, _) => "unused",
                ct));
            Assert.Equal(1, vetoCalls);
        }

        // 401 fails immediately without retrying.
        var authCalls = 0;
        var authHandler = new ScriptedHandler(_ =>
        {
            authCalls++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        using (var http = new HttpClient(authHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var ex = await Assert.ThrowsAsync<ProviderException>(() => Forge.App.Backend.Providers.ProviderDeviceCode.RefreshAsync(
                http,
                clock,
                "TestProvider",
                "https://auth.example.com/token",
                [],
                "rt-1",
                static (_, _, _) => "unused",
                ct));
            Assert.Equal(401, ex.StatusCode);
            Assert.False(ex.Retryable);
            Assert.Equal(1, authCalls);
        }
    }

    [Fact]
    public void Hot_path_IsRetryable_and_TryComputeBudgetedDelay_allocate_zero_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new ProviderException("transient", retryable: true, statusCode: 503);
        _ = ProviderErrors.IsRetryable(failure, ct);
        _ = ProviderRetry.TryComputeBudgetedDelay(
            ProviderRetry.Interactive,
            retryIndex: 0,
            failure,
            TimeSpan.Zero,
            jitterOverride: null,
            ProviderRetry.Interactive.MaxRetryAfter,
            out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            _ = ProviderErrors.IsRetryable(failure, ct);
            _ = ProviderRetry.TryComputeBudgetedDelay(
                ProviderRetry.Interactive,
                retryIndex: i & 3,
                failure,
                TimeSpan.Zero,
                jitterOverride: null,
                ProviderRetry.Interactive.MaxRetryAfter,
                out _);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handle(request));
    }
}
