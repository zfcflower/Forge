using System.Globalization;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Abstractions.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Room kept free below a model's input limit before automatic compaction starts: a share of the window from
/// <c>"1%"</c> to <c>"99%"</c> (decimals allowed) or an absolute token count.
/// </summary>
public readonly partial record struct CompactionBuffer
{
    public double? Percent { get; init; }

    public int? Tokens { get; init; }

    public bool IsValid =>
        Percent is not { } percent
            ? Tokens is not { } tokens || tokens >= 0
            : percent >= 1 && percent < 100 && double.IsFinite(percent);

    public int? Resolve(int window) =>
        Tokens ?? (Percent is { } percent
            ? (int)Math.Round(window * percent / 100d, MidpointRounding.AwayFromZero)
            : null);

    public static bool TryParse(string text, out CompactionBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (PercentPattern().IsMatch(text)
            && double.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent))
        {
            buffer = new CompactionBuffer { Percent = percent };
            return buffer.IsValid;
        }

        buffer = default;
        return false;
    }

    public string Format()
    {
        if (Tokens is { } tokens)
        {
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        if (Percent is { } percent)
        {
            return string.Concat(percent.ToString("0.##", CultureInfo.InvariantCulture), "%");
        }

        return string.Empty;
    }

    [GeneratedRegex(@"^[1-9]\d?(?:\.\d+)?%$", RegexOptions.CultureInvariant)]
    private static partial Regex PercentPattern();
}

/// <summary>
/// Context-compaction policy, matched to OpenCode's latest compaction settings and arithmetic: automatic compaction on by
/// default, background summary precomputation on by default, 15 000 recent tokens kept verbatim, and a 15% reserve of the
/// model's input window (at least 16 000 tokens when the window is large enough). The ceiling is the line the conversation
/// has to reach before automatic compaction starts; an unknown window never triggers automatic compaction.
/// </summary>
public sealed partial record CompactionPolicy
{
    public const bool DefaultAuto = true;
    public const bool DefaultBackground = true;
    public const int DefaultKeepTokens = 15_000;
    public const double ReserveShare = 0.15;
    public const int ReserveMin = 16_000;
    public const int UnknownWindow = 200_000;
    public const int DefaultOutputLimit = 32_000;
    public const int MaxOutputLimit = 256_000;
    public const int MinOutputLimit = 1_024;
    public const int SummaryOutputFloor = 32_000;
    public const double EstimateError = 0.15;
    public const int CacheLifetimeDefaultMs = 5 * 60_000;

    /// <summary>Whether <paramref name="ttl"/> is a prompt-cache lifetime such as <c>5m</c>, <c>30m</c>, <c>1h</c> or <c>12h</c>.</summary>
    public static bool IsCacheTtl(string? ttl) => ttl is not null && CacheTtlPattern().IsMatch(ttl);

    /// <summary>Milliseconds an OpenCode cache lifetime such as <c>"5m"</c> or <c>"1h"</c> lives; default five minutes when absent or malformed.</summary>
    public static long CacheLifetimeMs(string? ttl)
    {
        if (ttl is null || !CacheTtlPattern().IsMatch(ttl))
        {
            return CacheLifetimeDefaultMs;
        }

        var unitStart = ttl.Length - 1;
        while (unitStart > 0 && char.IsLetter(ttl[unitStart - 1]))
        {
            unitStart--;
        }

        if (!long.TryParse(ttl[..unitStart], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return CacheLifetimeDefaultMs;
        }

        var multiplier = ttl[unitStart..] switch
        {
            "ms" => 1L,
            "s" => 1_000L,
            "m" => 60_000L,
            "h" => 3_600_000L,
            _ => 86_400_000L,
        };
        return value > long.MaxValue / multiplier ? long.MaxValue : value * multiplier;
    }

    [GeneratedRegex(@"^[0-9]+(?:ms|s|m|h|d)$", RegexOptions.CultureInvariant)]
    private static partial Regex CacheTtlPattern();

    public bool Auto { get; init; } = DefaultAuto;

    public bool Background { get; init; } = DefaultBackground;

    public int KeepTokens { get; init; } = DefaultKeepTokens;

    public CompactionBuffer? Buffer { get; init; }

    /// <summary>The model's input window in tokens; null or non-positive when unknown.</summary>
    public Func<ModelSettings, int?>? ContextWindow { get; init; }

    /// <summary>
    /// The model's raw context window (<c>limit.context</c>) used to fit a summary request's output limit; null falls back to
    /// <see cref="InputWindow"/>. OpenCode's output fitting reads <c>limit.context</c> while its ceiling reads <c>inputWindow</c>.
    /// </summary>
    public Func<ModelSettings, int?>? ContextLimit { get; init; }

    /// <summary>The model's catalogue output limit in tokens; null uses the 32k fallback.</summary>
    public Func<ModelSettings, int?>? OutputLimit { get; init; }

    /// <summary>The model that writes summaries (the <c>compaction</c> agent's model); null uses the session's model.</summary>
    public Func<ModelSettings, ModelSettings?>? SummaryModel { get; init; }

    /// <summary>The model's prompt-cache lifetime, such as <c>"5m"</c> or <c>"1h"</c>; null uses the five-minute default.</summary>
    public Func<ModelSettings, string?>? CacheTtl { get; init; }

    /// <summary>The <c>idle_compaction</c> setting: prepare a summary for an idle large session before its prompt cache expires.</summary>
    public bool IdleCompaction { get; init; }

    /// <summary>The <c>compaction_jobs</c> setting: list direct subagents and background jobs in the checkpoint itself.</summary>
    public bool CompactionJobs { get; init; }

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public void Validate()
    {
        if (KeepTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(KeepTokens), KeepTokens, "keep.tokens must be a non-negative integer.");
        }

        if (Buffer is { } buffer && !buffer.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(Buffer), "buffer must be from 1% to below 100%, or a non-negative token count.");
        }
    }

    public int? InputWindow(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            var window = ContextWindow?.Invoke(model);
            return window is > 0 ? window : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"context window resolver failed: {exception.Message}");
            return null;
        }
    }

    public int? ContextLimitFor(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            var window = ContextLimit is null ? InputWindow(model) : ContextLimit.Invoke(model);
            return window is > 0 ? window : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"context limit resolver failed: {exception.Message}");
            return null;
        }
    }

    public int? OutputLimitFor(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            var output = OutputLimit?.Invoke(model);
            return output is > 0 ? output : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"output limit resolver failed: {exception.Message}");
            return null;
        }
    }

    public string? CacheTtlFor(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            return CacheTtl?.Invoke(model);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"cache ttl resolver failed: {exception.Message}");
            return null;
        }
    }


    public ModelSettings? SummaryModelFor(ModelSettings model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            return SummaryModel?.Invoke(model);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("compaction", $"summary model resolver failed: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The largest request the model takes while leaving room for its reply: the configured buffer, or <c>ReserveShare</c>
    /// of the window with <see cref="ReserveMin"/> free when the window can spare it. Positive infinity for an unknown window.
    /// </summary>
    public static double Ceiling(int? window, CompactionBuffer? buffer)
    {
        if (window is not { } w || w <= 0)
        {
            return double.PositiveInfinity;
        }

        var tokens = buffer?.Resolve(w);
        if (tokens is { } configured && configured < w)
        {
            return w - configured;
        }

        return w - Math.Max(Math.Floor(w * ReserveShare), w >= 2 * ReserveMin ? ReserveMin : 0);
    }

    public double Ceiling(ModelSettings model) => Ceiling(InputWindow(model), Buffer);

    /// <summary>The largest summary request that leaves <see cref="ReserveMin"/> of the window for the summary, or less.</summary>
    public static double SummaryRoom(int? window, int output = ReserveMin) =>
        window is > 0 ? Math.Max(0, window.Value - Math.Min(ReserveMin, output)) : 0;

    /// <summary>The default output limit fitted to the room the prompt leaves in the model's window.</summary>
    public static int FitOutputLimit(int? window, int? modelOutput, int measured, int estimated, double headroom = 0)
    {
        var requested = Math.Min(modelOutput is > 0 ? modelOutput.Value : DefaultOutputLimit, MaxOutputLimit);
        if (window is not > 0)
        {
            return requested;
        }

        var room = (int)Math.Floor(window.Value * (1 - headroom))
                   - measured
                   - (int)Math.Ceiling(estimated * (1 + EstimateError));
        return Math.Min(requested, Math.Max(MinOutputLimit, room));
    }
}

/// <summary>
/// The context size of an instance as automatic compaction sees it (the last measured request plus an estimate of what
/// was appended since), reported after model requests and compactions. <see cref="UsableTokens"/> is the model's input
/// window and <see cref="TriggerTokens"/> is its automatic-compaction ceiling; both null when the window is unknown.
/// </summary>
public sealed record AgentContextMeasured(string AgentId, int ContextTokens, int? UsableTokens, int? TriggerTokens)
    : AgentEvent(AgentId)
{
    public string? CacheTtl { get; init; }

    public TokenUsage Usage { get; init; } = TokenUsage.Empty;
}
