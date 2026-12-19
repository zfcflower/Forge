using System.Text.RegularExpressions;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Learned per-model media budgets: a provider count or payload rejection tightens the next request.</summary>
internal readonly record struct MediaWindow(int Trigger, int Target);

internal sealed record MediaLimitBounds(MediaWindow?[] Counts, MediaWindow? TotalBytes);

internal readonly record struct MediaCounts(int Image, int Pdf, int Video, int Audio)
{
    public int this[int kind] => kind switch
    {
        0 => Image,
        1 => Pdf,
        2 => Video,
        3 => Audio,
        _ => 0,
    };
}

/// <summary>
/// OpenCode's media-limit learning: when a provider rejects a request for too many media items or too large a
/// payload, the next request keeps only the newest media within a stricter count or byte budget. The bounds live on
/// the session's agent instance and are cleared when a compaction shrinks its history.
/// </summary>
internal sealed partial class MediaLimits
{
    private const int Image = 0;
    private const int Pdf = 1;
    private const int Video = 2;
    private const int Audio = 3;

    private sealed class RouteBounds
    {
        public MediaWindow?[] Counts { get; } = new MediaWindow?[4];

        public MediaWindow? TotalBytes { get; set; }
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, RouteBounds> routes = new(StringComparer.Ordinal);

    public MediaLimitBounds? Bounds(ModelSettings model)
    {
        lock (gate)
        {
            if (!routes.TryGetValue(RouteKey(model), out var bounds))
            {
                return null;
            }

            var counts = new MediaWindow?[4];
            Array.Copy(bounds.Counts, counts, counts.Length);
            return counts.Any(static window => window is not null) || bounds.TotalBytes is not null
                ? new MediaLimitBounds(counts, bounds.TotalBytes)
                : null;
        }
    }

    public bool RecordFailure(ModelSettings model, string detail, MediaCounts sent, long sentBytes)
    {
        var (kinds, max) = ParseMediaCountLimit(detail);
        if ((max is not null || ContainsCountLimitPhrase(detail)) && RecordCountFailure(model, kinds, max, sent))
        {
            return true;
        }

        return RecordPayloadFailure(model, sentBytes);
    }

    private bool RecordCountFailure(ModelSettings model, int[] kinds, int? max, MediaCounts sent)
    {
        lock (gate)
        {
            var bounds = GetOrCreate(model);
            var changed = false;
            foreach (var kind in kinds)
            {
                var count = sent[kind];
                if (count == 0)
                {
                    continue;
                }

                var previous = bounds.Counts[kind]?.Trigger ?? int.MaxValue;
                int? cap;
                if (max is { } explicitCap)
                {
                    if (explicitCap >= count || explicitCap >= previous)
                    {
                        continue;
                    }

                    cap = explicitCap;
                }
                else
                {
                    if (count <= 1)
                    {
                        continue;
                    }

                    cap = Math.Max(1, Math.Min(count, previous) / 2);
                    if (cap >= previous)
                    {
                        continue;
                    }
                }

                changed = true;
                var trigger = cap.Value;
                var target = trigger <= 1 ? trigger : Math.Max(1, (int)Math.Floor(trigger * 0.75));
                bounds.Counts[kind] = new MediaWindow(trigger, target);
            }

            return changed;
        }
    }

    private static bool ContainsCountLimitPhrase(string message) =>
        message.Contains("too many", StringComparison.OrdinalIgnoreCase)
        || message.Contains("maximum number", StringComparison.OrdinalIgnoreCase)
        || message.Contains("max number", StringComparison.OrdinalIgnoreCase)
        || message.Contains("maximum allowed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("max allowed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("at most", StringComparison.OrdinalIgnoreCase)
        || message.Contains("image count", StringComparison.OrdinalIgnoreCase)
        || message.Contains("media count", StringComparison.OrdinalIgnoreCase);

    private bool RecordPayloadFailure(ModelSettings model, long sentBytes)
    {
        if (sentBytes <= 0)
        {
            return false;
        }

        lock (gate)
        {
            var bounds = GetOrCreate(model);
            var previous = bounds.TotalBytes?.Trigger;
            var trigger = previous is { } prior ? Math.Min(prior - 1, sentBytes - 1) : sentBytes - 1;
            if (trigger < 0)
            {
                return false;
            }

            bounds.TotalBytes = new MediaWindow((int)Math.Min(int.MaxValue, trigger), (int)Math.Min(int.MaxValue, trigger / 2));
            return true;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            routes.Clear();
        }
    }

    public static (MediaCounts Counts, long Bytes) Measure(IReadOnlyList<ChatMessage> messages)
    {
        var counts = new int[4];
        long bytes = 0;
        foreach (var message in messages)
        {
            foreach (var block in message.Content)
            {
                if (block is ToolResultBlock result)
                {
                    foreach (var inner in result.Blocks)
                    {
                        MeasureBlock(inner, counts, ref bytes);
                    }
                }
                else
                {
                    MeasureBlock(block, counts, ref bytes);
                }
            }
        }

        return (new MediaCounts(counts[Image], counts[Pdf], counts[Video], counts[Audio]), bytes);
    }

    private static void MeasureBlock(ContentBlock block, int[] counts, ref long bytes)
    {
        switch (block)
        {
            case ImageBlock image:
                counts[Image]++;
                bytes += image.Data.Length;
                break;
            case FileBlock file:
                if (KindOf(file.MediaType) is var kind and >= 0)
                {
                    counts[kind]++;
                    bytes += file.Data.Length;
                }

                break;
        }
    }

    private RouteBounds GetOrCreate(ModelSettings model)
    {
        var key = RouteKey(model);
        if (!routes.TryGetValue(key, out var bounds))
        {
            bounds = new RouteBounds();
            routes[key] = bounds;
        }

        return bounds;
    }

    private static string RouteKey(ModelSettings model) =>
        string.Concat(model.ProviderId ?? string.Empty, "/", model.Model);

    private static int KindOf(string mediaType)
    {
        var separator = mediaType.IndexOf(';');
        var essence = (separator < 0 ? mediaType : mediaType[..separator]).Trim().ToLowerInvariant();
        if (essence.StartsWith("image/", StringComparison.Ordinal))
        {
            return Image;
        }

        if (essence == "application/pdf")
        {
            return Pdf;
        }

        if (essence.StartsWith("video/", StringComparison.Ordinal))
        {
            return Video;
        }

        return essence.StartsWith("audio/", StringComparison.Ordinal) ? Audio : -1;
    }

    private static (int[] Kinds, int? Max) ParseMediaCountLimit(string message)
    {
        var kinds = new List<int>(4);
        if (PdfPattern().IsMatch(message))
        {
            kinds.Add(Pdf);
        }

        if (VideoPattern().IsMatch(message))
        {
            kinds.Add(Video);
        }

        if (AudioPattern().IsMatch(message))
        {
            kinds.Add(Audio);
        }

        if (ImagePattern().IsMatch(message))
        {
            kinds.Add(Image);
        }

        if (kinds.Count == 0)
        {
            kinds.AddRange([Image, Pdf, Video, Audio]);
        }

        int? max = null;
        foreach (var pattern in MaxPatterns())
        {
            var match = pattern.Match(message);
            if (!match.Success)
            {
                continue;
            }

            var raw = match.Groups[1].Value;
            max = string.Equals(raw, "one", StringComparison.OrdinalIgnoreCase)
                ? 1
                : int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
                    ? value
                    : null;
            break;
        }

        return ([.. kinds], max);
    }

    [GeneratedRegex(@"\bpdfs?\b|\bdocuments?\b|\btoo_many_pdfs\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PdfPattern();

    [GeneratedRegex(@"\bvideos?\b|\btoo_many_videos\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VideoPattern();

    [GeneratedRegex(@"\baudios?\b|\btoo_many_audios\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AudioPattern();

    [GeneratedRegex(@"\bimages?\b|\btoo_many_images\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImagePattern();

    private static Regex[] MaxPatterns() =>
    [
        MaxCountPattern(),
        AtMostPattern(),
        GreaterThanPattern(),
        LimitPattern(),
        MayIncludePattern(),
    ];

    [GeneratedRegex(@"\bmax(?:imum)?(?:\s+allowed)?(?:\s+(?:number\s+of\s+)?(?:images?|pdfs?|documents?|videos?|audios?))?(?:\s+for\s+model\s+\S+)?(?:\s+(?:of|is))?(?:\s*:\s*|\s*\(\s*|\s+)(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MaxCountPattern();

    [GeneratedRegex(@"\bat most (\d+) (?:new )?(?:image|pdf|document|video|audio)(?:s|\(s\))?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtMostPattern();

    [GeneratedRegex(@"\b(?:\d+|images?|pdfs?|documents?|pages?|videos?|audios?)\s*>\s*(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GreaterThanPattern();

    [GeneratedRegex(@"\blimit\s*(?:of\s+|\(\s*)(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitPattern();

    [GeneratedRegex(@"\bmay include (one|\d+) (?:images?|pdfs?|documents?|videos?|audios?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MayIncludePattern();
}
