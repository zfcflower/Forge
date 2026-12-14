using System.Text.RegularExpressions;
using Forge.App.Localization;
using Mermaider;
using Mermaider.Models;
using SkiaSharp;
using Svg.Skia;
using MermaidKinds = Mermaider.Models.DiagramTypes;

namespace Forge.App.Services;

/// <summary>Why a Mermaid diagram could not be drawn; the view turns each into one localized line.</summary>
internal enum MermaidRenderFailure
{
    /// <summary>A syntax or header error, or a type Mermaider rejects; <see cref="MermaidRenderResult.Error"/> carries its text.</summary>
    Parse,

    /// <summary>The render did not finish inside the configured timeout.</summary>
    Timeout,

    /// <summary>The source (or the diagram it declares) exceeded a hard bound, so it was not rendered at all.</summary>
    TooLarge,

    /// <summary>Anything else: an SVG the rasterizer could not read, an unresolved colour, an unexpected exception.</summary>
    Internal,

    /// <summary>
    /// Mermaider rejected the diagram's type as outside the whitelist (a header the local sniffing does not know, such as a
    /// flowchart variant): a display decision like any other disabled type, so the block stays an ordinary code block.
    /// </summary>
    Disabled,

    /// <summary>
    /// The diagram rendered, but its picture was released by the cache before the row could take it (the cache is bounded and
    /// the picture was evicted). Nothing is wrong with the source, so the block offers another render and no model hand-off.
    /// </summary>
    Evicted,
}

/// <summary>What one render produced: a drawable picture, or the failure the block shows next to its source.</summary>
internal sealed record MermaidRenderResult(
    MermaidRenderOutcome Outcome,
    MermaidPicture? Picture = null,
    MermaidRenderFailure Failure = MermaidRenderFailure.Internal,
    string? Error = null,
    int? ErrorLine = null)
{
    internal static MermaidRenderResult Rendered(MermaidPicture picture) => new(MermaidRenderOutcome.Rendered, picture);

    internal static MermaidRenderResult Failed(MermaidRenderFailure failure, string? error = null, int? line = null) =>
        new(MermaidRenderOutcome.Failed, Failure: failure, Error: error, ErrorLine: line);
}

internal enum MermaidRenderOutcome
{
    Rendered,
    Failed,
}

/// <summary>One render request. The palette is part of it because the same diagram is painted differently per theme.</summary>
internal readonly record struct MermaidRenderRequest(
    string Source,
    MermaidPalette Palette,
    MermaidKinds AllowedTypes,
    TimeSpan Timeout);

/// <summary>
/// A parsed, drawable diagram. Holds the <see cref="SKSvg"/> that owns the <see cref="SKPicture"/> - taking the picture and
/// disposing the SKSvg leaves a dangling handle (a native access violation on the next draw), so both stay together.
/// <para>Reference counted, because disposal must not race the render thread, which may still be replaying the picture of a
/// frame queued before the UI replaced it: the creator holds the first reference, every drawing operation takes one for as
/// long as it lives (<see cref="TryRetain"/> / <see cref="Release"/>), and the native picture is disposed when the last is
/// released. The render cache holds the creator's reference while a picture is cached and hands it back on eviction or
/// purge (<c>MermaidRenderService.Release</c>); every viewer holds one of its own for as long as it shows the picture, so a
/// picture lives exactly as long as something can still draw it. SVG pictures of the chat are released by
/// <see cref="ChatPicture"/>.</para>
/// </summary>
internal sealed class MermaidPicture
{
    /// <summary>The object that owns the picture's native handle; kept alive so the handle outlives every replay of it.</summary>
    private readonly SKSvg owner;
    private int references = 1;

    /// <summary>Takes one more reference; false when the picture was already disposed.</summary>
    internal bool TryRetain()
    {
        while (true)
        {
            var current = Volatile.Read(ref references);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref references, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Gives one reference back; the last one disposes the native picture.</summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref references) == 0)
        {
            owner.Dispose();
        }
    }

    /// <summary>The SVG text the picture was parsed from; the preview opens a copy of it as a file, so it stays vector.</summary>
    internal string? Svg { get; }

    internal MermaidPicture(SKSvg owner, string? svg = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        this.owner = owner;
        Svg = svg;
        if (owner.Picture is null)
        {
            throw new InvalidOperationException(MermaidStrings.MermaidEmptyPicture);
        }
    }

    /// <summary>Read through the owner, so the handle and its owner can never be separated.</summary>
    internal SKPicture Picture => owner.Picture!;

    /// <summary>The diagram's natural size in device-independent pixels, as Mermaider laid it out.</summary>
    internal SKSize Size => new(Picture.CullRect.Width, Picture.CullRect.Height);
}

/// <summary>
/// Renders Mermaid sources off the UI thread and caches the pictures (wave W11). The same reply is rebuilt once when it
/// completes and every block asks again, so a render is keyed by source + palette + whitelist and shared between callers -
/// including two blocks that ask before the first one finished. At most <see cref="MaxCacheEntries"/> pictures are kept and at
/// most <see cref="MaxConcurrentRenders"/> renders run at once: one reply can carry ten diagrams, and they must not all
/// compile together on the thread pool.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The service is reached through the process-wide static Current, which views use without a composition edge and which outlives the composition teardown — disposing it there would leave straggller views calling a disposed service, and no other owner exists before process death. The gate is waited on asynchronously only (it never allocates a kernel handle) and the cached pictures are reference-counted, released by Release/ClearCache on eviction and theme purge.")]
internal sealed partial class MermaidRenderService
{
    /// <summary>Sources longer than this are not rendered: they are a wall of text, not a diagram, and the timeout would be spent parsing it.</summary>
    internal const int MaxSourceLength = 64 * 1024;

    internal const int MaxCacheEntries = 24;

    internal const int MaxConcurrentRenders = 2;

    /// <summary>The service the views use.</summary>
    internal static MermaidRenderService Current { get; set; } = new();

    private readonly Lock cacheLock = new();
    private readonly Dictionary<CacheKey, Lazy<Task<MermaidRenderResult>>> cache = [];

    /// <summary>Insertion order with O(1) removal, so a forgotten (failed) key does not leave a stale slot behind.</summary>
    private readonly LinkedList<CacheKey> order = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheKey>> positions = [];
    private readonly SemaphoreSlim gate = new(MaxConcurrentRenders, MaxConcurrentRenders);

    /// <summary>
    /// The picture for <paramref name="request"/>, produced in the background. Never throws for a render problem - those come
    /// back as <see cref="MermaidRenderOutcome.Failed"/> - and only cancels when <paramref name="cancellation"/> does, which
    /// stops the wait, not the shared render (another block may be waiting for it).
    /// </summary>
    internal async Task<MermaidRenderResult> RenderAsync(MermaidRenderRequest request, CancellationToken cancellation)
    {
        if (request.Source.Length > MaxSourceLength)
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.TooLarge);
        }

        var key = new CacheKey(request.Source, request.Palette.CacheKey, request.AllowedTypes);
        var entry = Entry(key, request);
        var result = await entry.Value.WaitAsync(cancellation).ConfigureAwait(false);
        if (result.Outcome == MermaidRenderOutcome.Failed)
        {
            // A failure is cheap to compute and may be transient (a timeout); cache only what a retry would reproduce.
            Forget(key, entry);
        }

        return result;
    }

    /// <summary>Drops every cached picture (a full purge); renders that are still running finish into an empty cache.</summary>
    internal void ClearCache()
    {
        Lazy<Task<MermaidRenderResult>>[] dropped;
        lock (cacheLock)
        {
            dropped = [.. cache.Values];
            cache.Clear();
            order.Clear();
            positions.Clear();
        }

        // Outside the lock: a picture disposed here may be the last reference to native memory, and a render still running
        // releases its own picture through the continuation in Release.
        foreach (var entry in dropped)
        {
            Release(entry);
        }
    }

    /// <summary>
    /// Gives back the cache's reference on an entry it no longer holds. The creator's reference (count 1) is the cache's, so
    /// an evicted picture is disposed here - or as soon as the render it belongs to finishes - instead of staying alive in
    /// native memory until a finalizer runs. A view still showing the picture holds a reference of its own.
    /// </summary>
    internal static void Release(Lazy<Task<MermaidRenderResult>> entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.IsValueCreated)
        {
            // Never rendered: there is no picture, and nothing will be produced for this entry now that it is gone.
            return;
        }

        var render = entry.Value;
        if (render.IsCompletedSuccessfully)
        {
            render.Result.Picture?.Release();
            return;
        }

        _ = render.ContinueWith(
            static finished =>
            {
                if (finished.IsCompletedSuccessfully)
                {
                    finished.Result.Picture?.Release();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Lazy<Task<MermaidRenderResult>> Entry(CacheKey key, MermaidRenderRequest request)
    {
        List<Lazy<Task<MermaidRenderResult>>> evicted;
        Lazy<Task<MermaidRenderResult>> entry;
        lock (cacheLock)
        {
            if (cache.TryGetValue(key, out var existing))
            {
                return existing;
            }

            entry = new Lazy<Task<MermaidRenderResult>>(() => ProduceAsync(request));
            cache[key] = entry;
            positions[key] = order.AddLast(key);
            evicted = [];
            while (order.Count > MaxCacheEntries)
            {
                var oldest = order.First!.Value;
                order.RemoveFirst();
                positions.Remove(oldest);
                if (cache.Remove(oldest, out var dropped))
                {
                    evicted.Add(dropped);
                }
            }
        }

        foreach (var dropped in evicted)
        {
            Release(dropped);
        }

        return entry;
    }

    private void Forget(CacheKey key, Lazy<Task<MermaidRenderResult>> entry)
    {
        lock (cacheLock)
        {
            if (cache.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                cache.Remove(key);
                if (positions.Remove(key, out var node))
                {
                    order.Remove(node);
                }
            }
        }
    }

    /// <summary>Runs one render with the concurrency gate and the wall-clock timeout; the gate is held only for the render it bounds.</summary>
    private async Task<MermaidRenderResult> ProduceAsync(MermaidRenderRequest request)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // RenderCore catches its own failures, so this task cannot fault and a timeout leaves nothing unobserved.
            var work = Task.Run(() => RenderCore(request));
            try
            {
                return await work.WaitAsync(request.Timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The abandoned render keeps the pool busy until Mermaider's own deadline stops it; release its native
                // picture if it still completes later so native SKSvg memory does not leak.
                _ = work.ContinueWith(
                    static completed =>
                    {
                        if (completed.IsCompletedSuccessfully)
                        {
                            completed.Result.Picture?.Release();
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return MermaidRenderResult.Failed(MermaidRenderFailure.Timeout);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Nothing between the gate and RenderCore is expected to throw; a failure here must still be a result the
                // block can show, not a faulted cache entry every retry would rethrow.
                return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, exception.Message);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Everything after Mermaider: colour resolution, the external-reference refusal and the Svg.Skia parse. Separate so a
    /// crafted SVG (which Mermaider's own sanitizer would never hand over) can be fed to the second line of defence.
    /// </summary>
    internal static MermaidRenderResult FromSvg(string svg, MermaidPalette palette)
    {
        if (!MermaidSvgColors.TryResolve(svg, palette, out var concrete, out var problem))
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, problem);
        }

        // The block never touches the network: a reference to anything but an element of the SVG itself is not handed to
        // Svg.Skia (whose loaders could resolve it), and the diagram fails instead of fetching.
        if (HasExternalReference(concrete))
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, MermaidStrings.MermaidExternalReference);
        }

        var skSvg = SKSvg.CreateFromSvg(concrete);
        if (skSvg.Picture is not { } picture || !(picture.CullRect.Width > 0) || !(picture.CullRect.Height > 0))
        {
            skSvg.Dispose();
            return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, MermaidStrings.MermaidEmptyPicture);
        }

        return MermaidRenderResult.Rendered(new MermaidPicture(skSvg, concrete));
    }

    internal static MermaidRenderResult RenderCore(MermaidRenderRequest request)
    {
        try
        {
            var svg = MermaidRenderer.RenderSvg(request.Source, new RenderOptions
            {
                Bg = request.Palette.Background,
                Fg = request.Palette.Foreground,
                Accent = request.Palette.Accent,
                Muted = request.Palette.Muted,
                Surface = request.Palette.Surface,
                Border = request.Palette.Border,
                Line = request.Palette.Line,
                // px, not Mermaider's default rem: the four text steps then land as 12/14/16/18, which Svg.Skia can read
                // (forge-app-sessions/R8).
                FontSize = "16px",
                // The chat surface is the background; painting it again would square off the block's rounded corner.
                Transparent = true,
                // Flat fills keep the SVG free of the gradient stops whose color-mix() Svg.Skia cannot resolve; the shapes
                // still carry the palette's tints (see MermaidSvgColors).
                Gradient = false,
                Elevation = 0,
                AllowedDiagrams = request.AllowedTypes,
                Limits = ResourceLimits.Default with { RenderDeadline = request.Timeout },
            });

            return FromSvg(svg, request.Palette);
        }
        catch (MermaidResourceLimitException limit)
        {
            return limit.LimitName.Contains("deadline", StringComparison.OrdinalIgnoreCase)
                ? MermaidRenderResult.Failed(MermaidRenderFailure.Timeout)
                : MermaidRenderResult.Failed(MermaidRenderFailure.TooLarge, limit.Message);
        }
        catch (MermaidParseException parse) when (parse.Message.Contains(NotAllowedMarker, StringComparison.Ordinal))
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Disabled);
        }
        catch (MermaidParseException parse)
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Parse, parse.Message, ErrorLine(parse.Message));
        }
        catch (MermaidSvgException sanitized)
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, sanitized.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return MermaidRenderResult.Failed(MermaidRenderFailure.Internal, exception.Message);
        }
    }

    /// <summary>The fragment of Mermaider's "type is not in the allowed set" message (its only wording for a disabled type).</summary>
    private const string NotAllowedMarker = "is not in the allowed set";

    /// <summary>
    /// True when the SVG points at anything outside itself: an <c>href</c>/<c>xlink:href</c> that is not a same-document
    /// <c>#fragment</c>, a <c>url(...)</c> that is not one, or an <c>@import</c>. Mermaider's own sanitizer is the first line;
    /// this is the second, so what reaches Svg.Skia can never resolve a network or file reference.
    /// </summary>
    internal static bool HasExternalReference(string svg) => ExternalReferencePattern().IsMatch(svg);

    [GeneratedRegex(
        @"(?:\bhref\s*=\s*[""'](?>\s*)(?!#)|\burl\((?>\s*)(?>[""']?)(?>\s*)(?!#)|@import\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalReferencePattern();

    /// <summary>
    /// The source line an error points at, when the message names one. Mermaider 0.15 has no line numbers in its exceptions,
    /// so a header error (the only failure it reports for ordinary Mermaid) is line 1 and everything else is left unguessed.
    /// </summary>
    internal static int? ErrorLine(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        var line = LinePattern().Match(message);
        if (line.Success && int.TryParse(line.Groups[1].Value, out var numbered) && numbered > 0)
        {
            return numbered;
        }

        var position = PositionPattern().Match(message);
        if (position.Success && int.TryParse(position.Groups[1].Value, out var row) && row > 0)
        {
            return row;
        }

        return message.Contains("header", StringComparison.OrdinalIgnoreCase) ? 1 : null;
    }

    [GeneratedRegex(@"\bline\s+(\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"\b(\d+):\d+\b")]
    private static partial Regex PositionPattern();

    private readonly record struct CacheKey(string Source, string Palette, MermaidKinds AllowedTypes);
}
