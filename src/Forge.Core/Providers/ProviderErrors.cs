using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>Status/retry classification shared by the built-in providers.</summary>
public static partial class ProviderErrors
{
    /// <summary>Key under which a provider records the server's Retry-After delay on <see cref="ProviderException.Data"/>.</summary>
    public const string RetryAfterKey = "Forge.RetryAfter";

    /// <summary>
    /// Key under which a rejected request keeps the body the server sent, verbatim. The exception's message is the readable
    /// sentence a user can act on, so anything that has to see the whole body — a phrase rule, a support follow-up, the wire
    /// recorder — reads it from here instead of guessing from the sentence.
    /// </summary>
    public const string ErrorBodyKey = "Forge.ErrorBody";

    /// <summary>Key of the flag a caller may set on <see cref="ProviderException.Data"/> to mark a context-overflow rejection.</summary>
    public const string ContextOverflowKey = "Forge.ContextOverflow";

    /// <summary>
    /// Phrases the built-in wire formats use when the prompt does not fit the model's window (Anthropic
    /// <c>prompt is too long</c>, OpenAI <c>context_length_exceeded</c>/<c>maximum context length</c>, and the variants
    /// other compatible servers send). Matched case-insensitively against the error text, which every adapter includes
    /// for both HTTP errors and in-stream error events.
    /// </summary>
    private static readonly string[] ContextOverflowPhrases =
    [
        "prompt is too long",
        "context_length_exceeded",
        "maximum context length",
        "context window exceeded",
        "context_window_exceeded",
        "exceeds the context window",
        "exceeds the maximum context",
        "input is too long",
        "too many input tokens",
        "reduce the length of the messages",
    ];

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode is 408 or 429 || statusCode is >= 500 and <= 599;

    /// <summary>
    /// True when <paramref name="exception"/> is a provider rejecting the request because the prompt exceeds the model's
    /// context window, the case the agent loop answers with one forced compaction and one resend. Rate limits (429) and
    /// retryable failures never count, even when their text mentions tokens.
    /// </summary>
    public static bool IsContextOverflow(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not ProviderException provider)
            {
                continue;
            }

            if (provider.Data[ContextOverflowKey] is true)
            {
                return true;
            }

            if (provider.Retryable || provider.StatusCode is 429)
            {
                return false;
            }

            if (provider.StatusCode is 413)
            {
                return true;
            }

            var text = MatchText(provider);
            foreach (var phrase in ContextOverflowPhrases)
            {
                if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// The window a context-overflow refusal states, and the size it counted the refused prompt at (0 when it does not say) -
    /// OpenAI-compatible servers write <c>maximum context length is L tokens ... (P in the messages ...)</c> or <c>resulted in
    /// P tokens</c>, Anthropic <c>prompt is too long: P tokens &gt; L maximum</c> - with or without thousands separators, which
    /// read as one number, never as the digits before the first comma. False when the text names no window: the
    /// phrases <see cref="IsContextOverflow"/> matches do not all carry numbers.
    /// </summary>
    internal static bool TryReadContextLimit(Exception? exception, out int limit, out int prompt)
    {
        limit = 0;
        prompt = 0;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not ProviderException provider)
            {
                continue;
            }

            var text = MatchText(provider);
            if (Number(LimitRegex().Match(text)) is not { } stated)
            {
                return false;
            }

            limit = stated;
            prompt = Number(MessagesRegex().Match(text)) ?? Number(PromptRegex().Match(text)) ?? 0;
            return true;
        }

        return false;
    }

    private static int? Number(Match match)
    {
        // Group 0 is the whole match; the alternation's one matched number is the group that succeeded.
        for (var index = 1; index < match.Groups.Count; index++)
        {
            var group = match.Groups[index];
            if (group.Success
                && int.TryParse(group.ValueSpan, System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value > 0)
            {
                return value;
            }
        }

        return null;
    }

    [GeneratedRegex(@"maximum context length is (\d{1,3}(?:,\d{3})+|\d+)|(\d{1,3}(?:,\d{3})+|\d+) maximum", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitRegex();

    /// <summary>The prompt's own share when a server splits what was requested into messages and completion.</summary>
    [GeneratedRegex(@"(\d{1,3}(?:,\d{3})+|\d+) in the messages", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MessagesRegex();

    [GeneratedRegex(@"prompt is too long: (\d{1,3}(?:,\d{3})+|\d+)|resulted in (\d{1,3}(?:,\d{3})+|\d+)|requested (\d{1,3}(?:,\d{3})+|\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PromptRegex();

    internal static ProviderException FromStatus(
        string providerId,
        HttpStatusCode status,
        string body,
        RetryConditionHeaderValue? retryAfter,
        ProviderRateLimit? rateLimit = null)
    {
        var code = (int)status;
        var exception = new ProviderException(
            $"{providerId} returned {code} {status}: {ProviderErrorBody.Describe(body)}",
            IsRetryableStatus(code),
            code)
        {
            RateLimit = rateLimit,
        };
        exception.Data[ErrorBodyKey] = body;
        AttachRetryAfter(exception, retryAfter);
        return exception;
    }

    /// <summary>
    /// The text a phrase rule matches against: the readable sentence followed by the body it was derived from. Both halves earn
    /// their place — a server names the offending field in <c>error.param</c> (only in the body) as often as it names it inside
    /// the sentence, and a rule that matched only the sentence would stop recognizing requests it used to recover.
    /// </summary>
    internal static string MatchText(ProviderException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Data[ErrorBodyKey] is string body && body.Length > 0
            ? string.Concat(exception.Message, "\n", body)
            : exception.Message;
    }

    internal static void AttachRetryAfter(ProviderException exception, RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            exception.Data[RetryAfterKey] = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            exception.Data[RetryAfterKey] = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    public static bool TryGetRetryAfter(ProviderException exception, out TimeSpan delay)
    {
        if (exception.Data[RetryAfterKey] is TimeSpan value)
        {
            delay = value;
            return true;
        }

        delay = default;
        return false;
    }
}
