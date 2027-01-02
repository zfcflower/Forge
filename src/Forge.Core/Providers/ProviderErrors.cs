using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Core.Net;

namespace Forge.Core.Providers;

/// <summary>Status/retry classification shared by the built-in providers.</summary>
public static partial class ProviderErrors
{
    /// <summary>Key under which a provider records the server's Retry-After delay on <see cref="ProviderException.Data"/>.</summary>
    public const string RetryAfterKey = "Forge.RetryAfter";

    /// <summary>
    /// The server's own answer to "should this request be retried" (<c>x-should-retry</c>), when it gave one. It outranks the
    /// status code in both directions: a 500 with <c>false</c> is final, and a 400 with <c>true</c> is worth another attempt.
    /// </summary>
    public const string ShouldRetryKey = "Forge.ShouldRetry";

    /// <summary>
    /// The instant a failure body says the account's window comes back (<c>error.resets_at</c>, the shape OpenAI's plan
    /// endpoints send). Absolute, so it survives the retry layer and reaches the automation that waits for the window.
    /// </summary>
    public const string ResetAtKey = "Forge.QuotaResetAt";

    /// <summary>
    /// Key under which a rejected request keeps the body the server sent, verbatim. The exception's message is the readable
    /// sentence a user can act on, so anything that has to see the whole body — a phrase rule, a support follow-up, the wire
    /// recorder — reads it from here instead of guessing from the sentence.
    /// </summary>
    public const string ErrorBodyKey = "Forge.ErrorBody";

    /// <summary>Key of the flag a caller may set on <see cref="ProviderException.Data"/> to mark a context-overflow rejection.</summary>
    public const string ContextOverflowKey = "Forge.ContextOverflow";

    /// <summary>Key of the flag a provider sets on <see cref="ProviderException.Data"/> when its safety filter blocked the answer.</summary>
    public const string ContentFilterKey = "Forge.ContentFilter";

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

    /// <summary>
    /// Phrases the built-in wire formats and compatible servers write when they refuse a request because the model itself
    /// is not usable - retired, misspelled, unauthorized or served by no endpoint. Matched case-insensitively against
    /// <see cref="MatchText"/>, which carries both the readable sentence and the raw body.
    /// </summary>
    private static readonly string[] ModelUnavailablePhrases =
    [
        "model_not_found",
        "not_found_error",
        "does not exist",
        "not a valid model",
        "no endpoints found",
        "unknown model",
        "deprecated",
        "not available",
        "invalid model",
    ];

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode is 408 or 429 || statusCode is >= 500 and <= 599;

    /// <summary>The framework's own classification of a transport failure, walking the inner chain, or null when none carries one.</summary>
    public static HttpRequestError? TransportError(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpIOException io when io.HttpRequestError != HttpRequestError.Unknown:
                    return io.HttpRequestError;
                case HttpRequestException request when request.HttpRequestError != HttpRequestError.Unknown:
                    return request.HttpRequestError;
            }
        }

        return exception switch
        {
            HttpIOException io => io.HttpRequestError,
            HttpRequestException request => request.HttpRequestError,
            _ => null,
        };
    }

    /// <summary>True when the failure chain indicates a TLS certificate verification or authentication error.</summary>
    public static bool IsCertificateFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return true;
            }

            if (current is HttpRequestException or ProviderException or IOException
                && CertificateFailurePattern().IsMatch(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the failure chain indicates DNS or network-level unreachability.</summary>
    public static bool IsUnreachable(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket
                && socket.SocketErrorCode is SocketError.HostNotFound
                    or SocketError.TryAgain
                    or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable
                    or SocketError.NetworkDown)
            {
                return true;
            }

            if (current is HttpRequestException http && http.HttpRequestError == HttpRequestError.NameResolutionError)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the failure chain indicates a timeout (explicit <see cref="TimeoutException"/>, header silence, or stateless timeout wording).</summary>
    public static bool IsTimeout(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }

            if (current is ProviderException provider
                && (provider.HeaderTimeout
                    || (provider.StatusCode is null
                        && (provider.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                            || provider.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a send-phase transport failure is worth retrying. Permanent configuration, TLS authentication/certificate,
    /// proxy auth, and address-filter refusals fail immediately instead of spending the retry ladder.
    /// </summary>
    public static bool IsRetryableTransportFailure(Exception exception)
    {
        if (NetworkAddressRefusedException.Find(exception) is not null)
        {
            return false;
        }

        if (TransportError(exception) is HttpRequestError.UserAuthenticationError or HttpRequestError.ExtendedConnectNotSupported)
        {
            return false;
        }

        return !IsCertificateFailure(exception);
    }

    /// <summary>
    /// Canonical retryability decision shared by chat streaming, compaction, and HTTP helpers.
    /// Certificate failures always veto retry; otherwise the server's own <c>x-should-retry</c> verdict outranks the status.
    /// </summary>
    public static bool IsRetryable(Exception failure, CancellationToken ct = default)
    {
        if (IsCertificateFailure(failure))
        {
            return false;
        }

        return failure switch
        {
            ProviderException provider when TryGetShouldRetry(provider, out var shouldRetry) => shouldRetry,
            ProviderException provider => provider.Retryable,
            OperationCanceledException => false,
            HttpRequestException or IOException => !ct.IsCancellationRequested && IsRetryableTransportFailure(failure),
            TimeoutException => !ct.IsCancellationRequested,
            _ => false,
        };
    }

    /// <summary>True when any <see cref="ProviderException"/> in the chain classifies as an exhausted quota or balance.</summary>
    public static bool IsQuota(Exception failure, ModelSettings model, DateTimeOffset now)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (current is ProviderException provider && ProviderQuota.Classify(provider, model, now) is not null)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(
        "ERR_CERT_|ERR_TLS_CERT_|DEPTH_ZERO_SELF_SIGNED_CERT|SELF_SIGNED_CERT_IN_CHAIN|UNABLE_TO_VERIFY_LEAF_SIGNATURE|"
        + "UNABLE_TO_GET_ISSUER_CERT|CERT_HAS_EXPIRED|CERT_NOT_YET_VALID|CERT_SIGNATURE_FAILURE|CERT_REVOKED|"
        + "HOSTNAME_MISMATCH|UNKNOWN_CA|certificate verify failed|self[ -]signed certificate|remote certificate|"
        + "SSL certificate|certificate (?:has )?(?:expired|invalid)|certificate is not valid",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CertificateFailurePattern();

    private static readonly string[] MediaLimitPhrases =
    [
        "image exceeds",
        "image is too large",
        "media exceeds",
        "media too large",
        "attachment too large",
        "unsupported media",
        "invalid image",
        "image too large",
        "too many images",
        "too many pdfs",
        "too many videos",
        "too many audios",
        "too many attachments",
        "too many media",
        "maximum number of images",
        "maximum number of pdfs",
        "maximum number of videos",
        "maximum number of audios",
        "max number of images",
        "max allowed images",
        "image count",
    ];

    /// <summary>True when the provider's own safety filter stopped the request or the answer.</summary>
    public static bool IsContentFilter(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ProviderException provider && provider.Data[ContentFilterKey] is true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the provider refused a media attachment (an image or file) rather than the text context.</summary>
    public static bool IsMediaLimit(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not ProviderException provider)
            {
                continue;
            }

            if (provider.MediaLimit)
            {
                return true;
            }

            var text = MatchText(provider);
            foreach (var phrase in MediaLimitPhrases)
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
    /// True when <paramref name="exception"/> is a provider refusing the request because the model itself is unavailable -
    /// the case the agent loop answers with one model fallback and one resend (forge-core-loop「轮内模型回退」). Rate limits
    /// (429) and retryable failures never count; a 410 always does; a 400/404 or an in-stream error (no status) only when the
    /// text says so. It answers "could another model rescue this request", not why the model was refused.
    /// </summary>
    public static bool IsModelUnavailable(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not ProviderException provider)
            {
                continue;
            }

            if (provider.Retryable || provider.StatusCode is 429)
            {
                return false;
            }

            if (provider.StatusCode is 410)
            {
                return true;
            }

            if (provider.StatusCode is not null and not 400 and not 404)
            {
                return false;
            }

            var text = MatchText(provider);
            foreach (var phrase in ModelUnavailablePhrases)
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
        ProviderRateLimit? rateLimit = null,
        bool? shouldRetry = null)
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
        if (shouldRetry is { } decision)
        {
            exception.Data[ShouldRetryKey] = decision;
        }

        if (BodyResetAt(body) is { } reset)
        {
            exception.Data[ResetAtKey] = reset;
        }

        if (retryAfter is null && BodyRetryDelay(body) is { } stated)
        {
            // Google states the wait inside the failure body rather than in a header: "retryDelay":"37s" in the details of a
            // 429. Reading it is what lets the retry layer tell an exhausted quota from a short throttle, so it earns the
            // same slot the header would have filled.
            exception.Data[RetryAfterKey] = stated;
        }

        return exception;
    }

    /// <summary>
    /// The wait a failure body states, when it states one in Google's <c>"retryDelay":"37s"</c> form. Null when the body
    /// carries none — which is every other provider's body, and a Google body whose refusal names no delay.
    /// </summary>
    private static TimeSpan? BodyRetryDelay(string body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        var match = RetryDelayRegex().Match(body);
        if (!match.Success)
        {
            return null;
        }

        // The figure is read as a decimal rather than a double: a body is untrusted, and a wait stated at the boundary of
        // what a TimeSpan holds has to be judged exactly rather than after a rounding step.
        if (!decimal.TryParse(
                match.Groups[1].Value,
                System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,
                out var number))
        {
            // A figure with more digits than a decimal holds is a wait no clock can represent; it is dropped rather than
            // allowed to abort the failure it arrived in.
            return null;
        }

        var unit = match.Groups[2].Value;

        // The bound is applied in the unit the body stated, before anything is scaled: a figure can be far past what a
        // TimeSpan holds and still fit a decimal, and multiplying it first would overflow on the way to the very check meant
        // to reject it. The divisors are exact, so this compares the same instants the scaled form would.
        var limit = unit switch
        {
            "m" => MaxDelayMinutes,
            "ms" => MaxDelayMilliseconds,
            _ => MaxDelaySeconds,
        };

        if (number > limit)
        {
            return null;
        }

        // Ticks rather than seconds-as-double: near the maximum a double cannot resolve one tick, so a rounding step there
        // would turn the value just accepted into an unrepresentable TimeSpan. Sub-tick precision is dropped rather than
        // rounded, since the wait only ever becomes a delay.
        var ticks = unit switch
        {
            "m" => number * TimeSpan.TicksPerMinute,
            "ms" => number * TimeSpan.TicksPerMillisecond,
            _ => number * TimeSpan.TicksPerSecond,
        };

        // A tick past the last representable instant is the same refusal as a figure past it, judged after the one conversion
        // that could have rounded.
        return ticks <= TimeSpan.MaxValue.Ticks ? new TimeSpan(decimal.ToInt64(decimal.Truncate(ticks))) : null;
    }

    /// <summary>
    /// The window's return from a failure body, in OpenAI's plan-endpoint shape (<c>"resets_at":1765432100</c>, seconds or
    /// milliseconds). Floor and ceiling are deliberately narrow: an instant in the past or more than a year out is not a window
    /// anyone can wait for, so it is dropped rather than turned into a wait that never ends.
    /// </summary>
    private static DateTimeOffset? BodyResetAt(string body)
    {
        if (!body.Contains("resets_at", StringComparison.Ordinal))
        {
            return null;
        }

        var match = BodyResetAtRegex().Match(body);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        try
        {
            var instant = match.Groups[1].Value.Length >= 13
                ? DateTimeOffset.FromUnixTimeMilliseconds(number)
                : DateTimeOffset.FromUnixTimeSeconds(number);
            var now = DateTimeOffset.UtcNow;
            return instant > now && instant <= now.AddYears(1) ? instant : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>The longest wait a <see cref="TimeSpan"/> holds, to the tick, so the bound it is compared against is exact.</summary>
    private const decimal MaxDelaySeconds = 922_337_203_685.4775807m;

    /// <summary>The same instant in <c>m</c> and <c>ms</c>, divided and multiplied exactly so no rounding enters the bound.</summary>
    private const decimal MaxDelayMinutes = MaxDelaySeconds / 60;

    private const decimal MaxDelayMilliseconds = MaxDelaySeconds * 1_000;

    /// <summary>An instant written as <c>"resets_at": 1765432100</c> (seconds) or <c>...123</c> (milliseconds).</summary>
    [GeneratedRegex(@"""resets_at""\s*:\s*(\d{10,13})", RegexOptions.CultureInvariant)]
    private static partial Regex BodyResetAtRegex();

    /// <summary>A duration written the way Google writes it: a number and one unit letter, e.g. <c>37s</c> or <c>1.5s</c>.</summary>
    [GeneratedRegex("\"retryDelay\"\\s*:\\s*\"(\\d+(?:\\.\\d+)?)(ms|s|m)\"", RegexOptions.CultureInvariant)]
    private static partial Regex RetryDelayRegex();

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

    /// <summary>
    /// The server's retry verdict (<c>x-should-retry: true|false</c>), when the response carried one. Anything but those two
    /// spellings is not a verdict and is ignored.
    /// </summary>
    /// <param name="headers">The response headers, or null.</param>
    /// <returns>The verdict, or null when the response gave none.</returns>
    public static bool? ReadShouldRetry(HttpResponseHeaders? headers)
    {
        if (headers is null || !headers.TryGetValues("x-should-retry", out var values))
        {
            return null;
        }

        return values.FirstOrDefault()?.Trim().ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => null,
        };
    }

    /// <summary>The server's retry verdict attached to a failure, when it had one.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="shouldRetry">True/false as the server stated it.</param>
    /// <returns>True when the failure carries a verdict.</returns>
    public static bool TryGetShouldRetry(ProviderException exception, out bool shouldRetry)
    {
        if (exception.Data[ShouldRetryKey] is bool value)
        {
            shouldRetry = value;
            return true;
        }

        shouldRetry = false;
        return false;
    }

    /// <summary>The instant a failure body names as the window's return (<c>error.resets_at</c>), when it named one in the future.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="resetAt">The instant, in UTC.</param>
    /// <returns>True when the body stated one.</returns>
    public static bool TryGetResetAt(ProviderException exception, out DateTimeOffset resetAt)
    {
        if (exception.Data[ResetAtKey] is DateTimeOffset value)
        {
            resetAt = value;
            return true;
        }

        resetAt = default;
        return false;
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
