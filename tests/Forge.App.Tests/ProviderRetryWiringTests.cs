using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The app builds every model provider through <see cref="ForgeProviderConfigReader.CreateProvider"/>. A retry left only
/// in a decorator constructed by unit tests does not protect real turns: after the UI rewrite the app returned the raw
/// HTTP provider and silently stopped retrying 429/5xx failures. This pins the wiring through the real construction path.
/// </summary>
public sealed class ProviderRetryWiringTests
{
    private static readonly ChatRequest Request = new("system", [], [ChatMessage.User("hi")], new ModelSettings("model"));

    [Theory]
    [InlineData(429, "model provider is temporarily rate limited; please retry", RetryReason.RateLimited)]
    [InlineData(500, "internal error", RetryReason.Server)]
    public async Task A_provider_built_by_the_app_retries_a_failure_before_any_event(
        int statusCode,
        string message,
        RetryReason reason)
    {
        var handler = new FakeSse.Handler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(message, Encoding.UTF8, "text/plain"),
        });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var model = new ForgeConfiguredModel(
            "retry-wiring",
            "Retry wiring",
            ProviderFactory.OpenAiCompatibleKind,
            "https://api.example/v1",
            "model",
            "model",
            "test-key",
            null,
            ThinkingEffort.Off,
            IsConfigured: true);

        var provider = ForgeProviderConfigReader.CreateProvider(model, http);

        RetryWait? wait = null;
        await foreach (var chunk in provider.StreamAsync(Request, TestContext.Current.CancellationToken))
        {
            wait = Assert.IsType<RetryWait>(chunk);
            break;
        }

        Assert.NotNull(wait);
        Assert.Equal(2, wait.Attempt);
        Assert.Equal(5, wait.Total);
        Assert.Equal(reason, wait.Reason);
        Assert.Equal(1, handler.Attempts);
    }
}
