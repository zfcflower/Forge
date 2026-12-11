using System.Net.Http.Headers;
using Forge.Abstractions;
using Forge.App.Automations;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The signals a failure can carry beyond its status: the server's own retry verdict (<c>x-should-retry</c>), the window's
/// return in the body (<c>error.resets_at</c>), and whether the quota is a window that refills or a balance only the user can
/// refill (forge-core-providers「按提供商限速」「提供商认证与端点」; forge-app-sessions「自动化」). Each one changes what happens
/// next — an attempt, a wait, or a message — so each is pinned here.
/// </summary>
public sealed class QuotaSignalsTests
{
    // The body parser judges an instant against the real clock (an untrusted body cannot pick its own "now"), so the cases
    // are anchored on it too: only a fixed offset would make them depend on when the suite runs.
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void A_failure_body_names_the_window_and_the_classification_uses_it()
    {
        var reset = Now.AddHours(3).ToUnixTimeSeconds();
        var failure = ProviderErrors.FromStatus(
            "openai",
            System.Net.HttpStatusCode.TooManyRequests,
            $$$"""{"error":{"code":"usage_limit_reached","resets_at":{{{reset}}}}}""",
            retryAfter: null);

        Assert.True(ProviderErrors.TryGetResetAt(failure, out var stated));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), stated);

        // The instant outranks the wording's own guess: the server measured the window, the text only describes it.
        var quota = ProviderQuota.Classify(failure, new ModelSettings("gpt-5.5", ProviderId: "openai"), Now);
        Assert.NotNull(quota);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), quota!.ResetAt);
        Assert.True(quota.RecoversByWaiting);
    }

    [Fact]
    public void A_resets_at_in_the_past_or_far_away_is_not_a_wait_anyone_can_make()
    {
        var past = ProviderErrors.FromStatus(
            "openai",
            System.Net.HttpStatusCode.TooManyRequests,
            $$$"""{"error":{"code":"usage_limit_reached","resets_at":{{{Now.AddMinutes(-5).ToUnixTimeSeconds()}}}}}""",
            retryAfter: null);
        Assert.False(ProviderErrors.TryGetResetAt(past, out _));

        var far = ProviderErrors.FromStatus(
            "openai",
            System.Net.HttpStatusCode.TooManyRequests,
            $$$"""{"error":{"code":"usage_limit_reached","resets_at":{{{Now.AddYears(2).ToUnixTimeSeconds()}}}}}""",
            retryAfter: null);
        Assert.False(ProviderErrors.TryGetResetAt(far, out _));
    }

    [Theory]
    [InlineData("insufficient_quota: You exceeded your current quota.")]
    [InlineData("Your credit balance is too low to access the API.")]
    [InlineData("余额不足，请充值后重试")]
    [InlineData("402 payment required: out of budget")]
    public void A_spent_balance_is_reported_as_not_recoverable_by_waiting(string message)
    {
        var failure = ProviderErrors.FromStatus(
            "gateway",
            System.Net.HttpStatusCode.PaymentRequired,
            message,
            retryAfter: null);

        var quota = ProviderQuota.Classify(failure, new ModelSettings("m", ProviderId: "gateway"), Now);

        Assert.NotNull(quota);
        Assert.False(quota!.RecoversByWaiting, "only the user's next step brings a balance back");
    }

    [Theory]
    [InlineData("usage_limit_reached: try again later")]
    [InlineData("go usage limit error")]
    [InlineData("GoUsageLimitError")]
    [InlineData("""{"error":{"code":"FreeUsageLimitError"}}""")]
    [InlineData("subscription_sharing_usage_limit_exceeded")]
    public void A_plan_window_is_recoverable_even_when_its_code_is_new(string message)
    {
        var failure = ProviderErrors.FromStatus(
            "gateway",
            System.Net.HttpStatusCode.TooManyRequests,
            message,
            retryAfter: null);

        var quota = ProviderQuota.Classify(failure, new ModelSettings("m", ProviderId: "gateway"), Now);

        Assert.NotNull(quota);
        Assert.True(quota!.RecoversByWaiting, "a window refills on its own");
    }

    [Fact]
    public void The_servers_retry_verdict_is_read_only_from_its_two_spellings()
    {
        Assert.True(ProviderErrors.ReadShouldRetry(Headers("true")));
        Assert.False(ProviderErrors.ReadShouldRetry(Headers("FALSE")));
        Assert.Null(ProviderErrors.ReadShouldRetry(Headers("yes")));
        Assert.Null(ProviderErrors.ReadShouldRetry(new HttpResponseMessage().Headers));
        Assert.Null(ProviderErrors.ReadShouldRetry(headers: null));

        static HttpResponseHeaders? Headers(string value)
        {
            var response = new HttpResponseMessage();
            response.Headers.TryAddWithoutValidation("x-should-retry", value);
            return response.Headers;
        }
    }

    [Fact]
    public void The_note_keeps_whether_waiting_can_help_across_a_restart()
    {
        var note = new QuotaNote("gateway", "m", Now.AddHours(1), Now, "title", "insufficient_quota")
        {
            RecoversByWaiting = false,
        };

        var parsed = QuotaNote.Parse(note.Serialize());

        Assert.NotNull(parsed);
        Assert.False(parsed!.RecoversByWaiting);

        // A note written before this field existed reads as the old behaviour: probe for it.
        var legacy = QuotaNote.Parse(string.Join('\n', "gateway", "m", string.Empty, Now.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture), "title", "spent"));
        Assert.NotNull(legacy);
        Assert.True(legacy!.RecoversByWaiting);
    }
}
