#nullable enable
using Forge.Abstractions;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class RateLimitStrings
{
    /// <summary>
    /// The line a running turn shows while its next request waits on the provider's local budget: {0} is the provider id,
    /// {1} the whole seconds of the wait, rounded up so the notice never understates it.
    /// </summary>
    public static LocText Waiting(string providerId, TimeSpan wait) =>
        RateLimitWaitingText(providerId, (int)Math.Ceiling(wait.TotalSeconds));

    /// <summary>
    /// The line a running turn shows while an attempt is being sent again: which attempt of how many, how long until the
    /// next one, and why — without the count a retried turn and a hung one look the same, which is exactly what made an
    /// overloaded endpoint look like a turn that simply stopped.
    /// </summary>
    public static LocText Retrying(string providerId, int attempt, int total, TimeSpan delay, RetryReason reason) =>
        RateLimitRetryingText(providerId, attempt, total, (int)Math.Ceiling(delay.TotalSeconds), Reason(reason));

    /// <summary>The reason as its own text, so a language switch re-renders it with the line it belongs to.</summary>
    public static LocText Reason(RetryReason reason) => new(reason switch
    {
        RetryReason.Overloaded => Keys.RateLimitReasonOverloaded,
        RetryReason.RateLimited => Keys.RateLimitReasonRateLimited,
        RetryReason.Server => Keys.RateLimitReasonServer,
        _ => Keys.RateLimitReasonTransport,
    });

}