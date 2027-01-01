using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Forge.IO.Tools;

namespace Forge.IO;

/// <summary>One line of a search result: a matching line, or a context line around one.</summary>
public readonly record struct GrepLine(string Path, int LineNumber, string Text, bool IsMatch);

/// <summary>One grep call: where to search, what for, and the bounds that keep the answer finite.</summary>
public sealed record GrepRequest
{
    /// <summary>
    /// The anchor every reported path is relative to: the workspace root, or the directory of a start outside the workspace
    /// (<c>GrepTool</c> passes <c>FileOps.ReadFrame</c>'s anchor and shows the paths absolute).
    /// </summary>
    public required string Root { get; init; }

    /// <summary>An absolute path inside <see cref="Root"/> to start from; a directory is walked, a file is searched alone. The
    /// engines reach it through <see cref="WorkspacePath.RelativeTo(string, string)"/>, so it must stay inside the anchor.</summary>
    public required string StartPath { get; init; }

    public required string Pattern { get; init; }

    /// <summary>
    /// An optional glob a file's workspace-relative path has to match; <see cref="GlobSet.IsPathMatch(string)"/> semantics, so
    /// <c>{a,b}</c> works here exactly as it does in <c>find</c>.
    /// </summary>
    public string? Glob { get; init; }

    /// <summary>
    /// Directory names never descended into (build output). The ignore rules and this list apply below
    /// <see cref="StartPath"/> and never to it: a search of the root and a search of <c>src</c> both prune what lies
    /// underneath, while naming <c>obj</c> still searches it. Both backends honour it, so their result sets stay equal.
    /// </summary>
    public IReadOnlyList<string> IgnoredDirectories { get; init; } = ToolOptions.DefaultIgnoredDirectories;

    /// <summary>
    /// Search what the project ignores: both <see cref="IgnoredDirectories"/> and every <c>.gitignore</c> rule stand down for
    /// this call (see <see cref="SearchFilter.ForSearch(string, string, IReadOnlyList{string}, bool)"/>). <c>.git</c> is still
    /// never entered and links are still not followed.
    /// </summary>
    public bool IncludeIgnored { get; init; }

    /// <summary>Treat <see cref="Pattern"/> as a .NET regular expression instead of a literal string.</summary>
    public bool Regex { get; init; }

    public bool CaseSensitive { get; init; } = true;

    /// <summary>Context lines reported before and after every match.</summary>
    public int ContextLines { get; init; }

    /// <summary>
    /// Maximum number of matching lines returned. The search does not stop there: it goes on counting (without keeping
    /// lines), so <see cref="GrepResult.TotalMatches"/> is the real number.
    /// </summary>
    public int Limit { get; init; } = ToolOptions.DefaultGrepMaxResults;

    /// <summary>A file larger than this is not read and produces no lines.</summary>
    public int MaxFileBytes { get; init; } = ToolOptions.DefaultGrepMaxFileBytes;

    /// <summary>Files read at once; clamped to <c>[1, 8]</c>.</summary>
    public int Concurrency { get; init; } = ToolOptions.DefaultSearchConcurrency;
}

/// <summary>What one grep call found and what it had to leave out.</summary>
public sealed record GrepResult
{
    /// <summary>Matching and context lines in completion order (the search runs files concurrently, so it is not sorted).</summary>
    public required IReadOnlyList<GrepLine> Lines { get; init; }

    /// <summary>Matching lines counted towards <see cref="GrepRequest.Limit"/>, never more than the limit.</summary>
    public required int MatchCount { get; init; }

    /// <summary>True when the limit stopped the search before it ran out of files or lines.</summary>
    public bool Truncated { get; init; }

    /// <summary>
    /// Every matching line the search found, past the limit too; null when the backend stopped at the limit and cannot
    /// say (then the true number is at least <see cref="MatchCount"/>).
    /// </summary>
    public int? TotalMatches { get; init; }

    public int FilesScanned { get; init; }

    /// <summary>Files whose regular expression did not finish within the two second match timeout; their lines are dropped.</summary>
    public IReadOnlyList<string> RegexTimeoutFiles { get; init; } = [];

    public static GrepResult Empty { get; } = new() { Lines = [], MatchCount = 0 };
}

/// <summary>
/// The managed search engine. Files are enumerated lazily by <see cref="FileWalker"/> through a
/// <see cref="GitIgnore"/> filter and handed to a bounded channel (two entries per reader) that a fixed number of
/// readers drain, so neither the queue nor the task count grows with the size of the tree. Literal patterns are found
/// with <see cref="MemoryExtensions.IndexOf(ReadOnlySpan{char}, ReadOnlySpan{char}, StringComparison)"/> and never build
/// a <see cref="Regex"/>; regular expressions run with a two second match timeout and a file that times out is dropped
/// and reported.
/// </summary>
public static class GrepEngine
{
    private const int MaxConcurrency = ToolOptions.DefaultSearchConcurrency;

    /// <summary>Bytes of a file inspected for a NUL before it is treated as binary.</summary>
    private const int BinarySniffBytes = 8 * 1024;

    /// <summary>Files whose timeout is reported before the report cuts off.</summary>
    private const int MaxTimeoutReports = 20;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    public static async Task<GrepResult> SearchAsync(GrepRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Root);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StartPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Pattern);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxFileBytes, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ContextLines);
        ct.ThrowIfCancellationRequested();

        var search = new Search(request, Math.Clamp(request.Concurrency, 1, MaxConcurrency), ct);
        return await search.RunAsync(ct).ConfigureAwait(false);
    }

    private sealed class Search
    {
        private readonly GrepRequest request;
        private readonly int concurrency;
        private readonly CancellationToken external;
        private readonly Regex? regex;
        private readonly StringComparison comparison;
        private readonly GlobSet? glob;
        private readonly bool singleFile;
        private readonly byte[]? literalBytes;
        private readonly bool useByteScan;
        private readonly List<GrepLine> lines = [];
        private readonly List<string> timeouts = [];
        private readonly Lock gate = new();
        private int matches;
        private int scanned;

        public Search(GrepRequest request, int concurrency, CancellationToken external)
        {
            this.request = request;
            this.concurrency = concurrency;
            this.external = external;

            // A regex pattern that carries no regex syntax matches exactly its own text, so its search runs the literal
            // path (the UTF-8 byte scan) instead of compiling a Regex and inspecting every line: `grep` defaults to regex,
            // and the ordinary word query has to stay on the fast path it had while the default was literal.
            var literal = !request.Regex
                || request.CaseSensitive && !HasRegexSyntax(request.Pattern);
            regex = literal
                ? null
                : new Regex(
                    request.Pattern,
                    request.CaseSensitive ? RegexOptions.CultureInvariant : RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
                    MatchTimeout);
            comparison = request.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            glob = string.IsNullOrEmpty(request.Glob) ? null : GlobSet.Compile(request.Glob, dotNames: true);
            singleFile = File.Exists(request.StartPath);

            // A case-sensitive literal with no line break is searched directly on UTF-8 bytes (when ContextLines == 0), or
            // used as a fast byte-level prefilter before UTF-8 decoding when ContextLines > 0.
            if (literal && request.CaseSensitive
                && request.Pattern.AsSpan().IndexOfAny((char)10, (char)13) < 0)
            {
                literalBytes = Encoding.UTF8.GetBytes(request.Pattern);
                useByteScan = request.ContextLines == 0;
            }
        }

        /// <summary>
        /// Whether the pattern carries any regular-expression syntax. A pattern without one is a literal string to a
        /// regex engine, so the caller's <c>Regex</c> flag gains nothing from compiling it.
        /// </summary>
        private static bool HasRegexSyntax(ReadOnlySpan<char> pattern) =>
            pattern.IndexOfAny(RegexSyntax) >= 0;

        private static readonly SearchValues<char> RegexSyntax = SearchValues.Create("\\.^$|?*+()[]{}");

        public async Task<GrepResult> RunAsync(CancellationToken ct)
        {
            // 64 entries per worker (~12 KiB max for 8 workers) stays strictly bounded while avoiding lock-step
            // producer/consumer channel suspensions on large directory trees.
            var channel = Channel.CreateBounded<WalkEntry>(new BoundedChannelOptions(concurrency * 64)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

            var token = ct;

            var producer = Task.Run(() => ProduceAsync(channel.Writer, token), CancellationToken.None);
            var consumers = new Task[concurrency];
            for (var index = 0; index < consumers.Length; index++)
            {
                consumers[index] = Task.Run(() => ConsumeAsync(channel.Reader, token), CancellationToken.None);
            }

            Task[] all = [producer, .. consumers];
            try
            {
                await Task.WhenAll(all).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!external.IsCancellationRequested)
            {
                // The limit stopped the search; what was collected so far is the answer.
            }

            return Build();
        }

        private async Task ProduceAsync(ChannelWriter<WalkEntry> writer, CancellationToken token)
        {
            try
            {
                if (singleFile)
                {
                    var relative = WorkspacePath.RelativeTo(request.Root, request.StartPath);
                    if (glob is null || glob.IsPathMatch(relative))
                    {
                        var single = new WalkEntry(request.StartPath, relative, IsDirectory: false);
                        if (!writer.TryWrite(single))
                        {
                            await writer.WriteAsync(single, token).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    var filter = SearchFilter.ForSearch(
                        request.Root,
                        request.StartPath,
                        request.IgnoredDirectories,
                        request.IncludeIgnored);
                    foreach (var entry in FileWalker.Walk(request.Root, request.StartPath, int.MaxValue, filter, external))
                    {
                        // A link is not followed: ripgrep does not follow links either, and following one could read content
                        // from outside the workspace through a file the repository happens to contain.
                        if (entry.IsDirectory || entry.IsLink)
                        {
                            continue;
                        }

                        if (glob is not null && !glob.IsPathMatch(entry.RelativePath))
                        {
                            continue;
                        }

                        if (!writer.TryWrite(entry))
                        {
                            await writer.WriteAsync(entry, token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!external.IsCancellationRequested)
            {
                writer.TryComplete();
                return;
            }
            catch (Exception exception)
            {
                writer.TryComplete(exception);
                return;
            }

            writer.TryComplete();
        }

        private async Task ConsumeAsync(ChannelReader<WalkEntry> reader, CancellationToken token)
        {
            // Rent one reusable 64 KiB read buffer per worker task to avoid per-file ArrayPool rent/return churn and
            // per-file GetLength syscalls on typical source files.
            const int WorkerBufferCap = 64 * 1024;
            var probeSize = request.MaxFileBytes >= WorkerBufferCap ? WorkerBufferCap : request.MaxFileBytes + 1;
            var workerBuffer = ArrayPool<byte>.Shared.Rent(probeSize);
            int localScanned = 0;
            try
            {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var entry))
                    {
                        token.ThrowIfCancellationRequested();
                        Scan(entry, workerBuffer, probeSize, ref localScanned);
                    }
                }
            }
            catch (OperationCanceledException) when (!external.IsCancellationRequested)
            {
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(workerBuffer);
                if (localScanned != 0)
                {
                    Interlocked.Add(ref scanned, localScanned);
                }

            }
        }

        private void Scan(WalkEntry entry, byte[] workerBuffer, int probeSize, ref int localScanned)
        {
            byte[]? largeBuffer = null;
            try
            {
                // A synchronous read on the reader's own thread: the files are small and mostly in the page cache, where an
                // asynchronous FileStream costs more in state machines than the read itself.
                using var handle = File.OpenHandle(
                    entry.FullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.SequentialScan);

                var read = RandomAccess.Read(handle, workerBuffer.AsSpan(0, probeSize), 0);
                if (read == 0)
                {
                    localScanned++;
                    return;
                }

                ReadOnlySpan<byte> bytes;
                if (read < probeSize)
                {
                    // Entire file fit in one synchronous read without a separate GetLength syscall.
                    localScanned++;
                    bytes = workerBuffer.AsSpan(0, read);
                }
                else if (probeSize > request.MaxFileBytes)
                {
                    return;
                }
                else
                {
                    var length = RandomAccess.GetLength(handle);
                    if (length > request.MaxFileBytes)
                    {
                        return;
                    }

                    localScanned++;
                    if (length <= read)
                    {
                        bytes = workerBuffer.AsSpan(0, read);
                    }
                    else
                    {
                        var targetLength = (int)length;
                        largeBuffer = ArrayPool<byte>.Shared.Rent(targetLength);
                        workerBuffer.AsSpan(0, read).CopyTo(largeBuffer);
                        while (read < targetLength)
                        {
                            var got = RandomAccess.Read(handle, largeBuffer.AsSpan(read, targetLength - read), read);
                            if (got == 0)
                            {
                                break;
                            }

                            read += got;
                        }

                        bytes = largeBuffer.AsSpan(0, read);
                    }
                }

                var probe = bytes[..Math.Min(read, BinarySniffBytes)];
                if (probe.IndexOf((byte)0) >= 0)
                {
                    return;
                }

                // A NUL past the probe window ends the scan there, which is where ripgrep stops reporting a file too: the
                // hits before it are kept, the ones after it are not. Without this the two backends disagree on any file
                // whose first NUL is beyond the probe.
                var beyond = probe.Length < bytes.Length ? bytes[probe.Length..].IndexOf((byte)0) : -1;
                if (beyond >= 0)
                {
                    bytes = bytes[..(probe.Length + beyond)];
                }

                var scan = new FileScan();
                try
                {
                    if (useByteScan)
                    {
                        ScanBytes(entry.RelativePath, bytes, ref scan);
                    }
                    else if (literalBytes is null || bytes.IndexOf(literalBytes) >= 0)
                    {
                        ScanText(entry.RelativePath, Encoding.UTF8.GetString(bytes), ref scan);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // The lines found before the timeout are dropped: the file is reported instead of half-searched.
                    Interlocked.Add(ref matches, -scan.Reserved);
                    lock (gate)
                    {
                        if (timeouts.Count < MaxTimeoutReports)
                        {
                            timeouts.Add(entry.RelativePath);
                        }
                    }

                    return;
                }

                if (scan.Lines is not { Count: > 0 } found)
                {
                    return;
                }

                lock (gate)
                {
                    lines.AddRange(found);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A file that vanished or cannot be read is skipped: one bad file must not fail the whole search.
            }
            finally
            {
                if (largeBuffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(largeBuffer);
                }
            }
        }

        /// <summary>The byte-level literal search; same results as <see cref="ScanText"/> for a literal without context.</summary>
        private void ScanBytes(string path, ReadOnlySpan<byte> bytes, ref FileScan scan)
        {
            var needle = literalBytes!;
            int position = 0, counted = 0, lineNumber = 1;
            while (position < bytes.Length)
            {
                var found = bytes[position..].IndexOf(needle);
                if (found < 0)
                {
                    break;
                }

                var hit = position + found;
                var lineStart = bytes[..hit].LastIndexOf((byte)10) + 1;
                var toEnd = bytes[hit..].IndexOf((byte)10);
                var lineEnd = toEnd < 0 ? bytes.Length : hit + toEnd;
                position = lineEnd + 1;
                scan.Reserved++;
                if (!TakeSlot())
                {
                    continue;
                }

                lineNumber += bytes[counted..lineStart].Count((byte)10);
                counted = lineStart;
                var textEnd = lineEnd > lineStart && bytes[lineEnd - 1] == 13 ? lineEnd - 1 : lineEnd;
                scan.Lines ??= new List<GrepLine>();
                scan.Lines.Add(new GrepLine(path, lineNumber, Encoding.UTF8.GetString(bytes[lineStart..textEnd]), IsMatch: true));
            }
        }

        private void ScanText(string path, string text, ref FileScan scan)
        {
            var context = request.ContextLines;
            Span<ContextSlot> slots = context is > 0 and <= 8
                ? stackalloc ContextSlot[8]
                : context > 8 ? new ContextSlot[context] : default;

            int lineNumber = 1, lastEmitted = 0, contextUntil = 0, slotCount = 0, index = 0;
            while (index < text.Length)
            {
                var newline = text.IndexOf('\n', index);
                var start = index;
                var length = newline < 0 ? text.Length - index : newline - index;
                var next = newline < 0 ? text.Length : newline + 1;
                if (length > 0 && text[start + length - 1] == '\r')
                {
                    length--;
                }

                var line = text.AsSpan(start, length);
                if (IsMatch(line))
                {
                    scan.Reserved++;
                    if (!TakeSlot())
                    {
                        // Past the limit a match is only counted: no line is kept, no context is looked up.
                        if (context > 0)
                        {
                            slots[slotCount % context] = new ContextSlot(lineNumber, start, length);
                            slotCount++;
                        }

                        lineNumber++;
                        index = next;
                        continue;
                    }

                    scan.Lines ??= new List<GrepLine>();
                    if (context > 0)
                    {
                        // Only lines after the last one reported are missing, so two close matches never repeat a line.
                        var first = Math.Max(0, slotCount - context);
                        for (var ordinal = first; ordinal < slotCount; ordinal++)
                        {
                            ref readonly var slot = ref slots[ordinal % context];
                            if (slot.Line <= lastEmitted)
                            {
                                continue;
                            }

                            scan.Lines.Add(new GrepLine(
                                path,
                                slot.Line,
                                text.Substring(slot.Start, slot.Length),
                                IsMatch: false));
                            lastEmitted = slot.Line;
                        }
                    }

                    scan.Lines.Add(new GrepLine(path, lineNumber, line.ToString(), IsMatch: true));
                    lastEmitted = lineNumber;
                    contextUntil = lineNumber + context;
                }
                else if (lineNumber <= contextUntil && lineNumber > lastEmitted)
                {
                    scan.Lines ??= new List<GrepLine>();
                    scan.Lines.Add(new GrepLine(path, lineNumber, line.ToString(), IsMatch: false));
                    lastEmitted = lineNumber;
                }

                if (context > 0)
                {
                    // A slot holds offsets into the decoded file, so remembering context lines costs no copy.
                    slots[slotCount % context] = new ContextSlot(lineNumber, start, length);
                    slotCount++;
                }

                lineNumber++;
                index = next;
            }
        }

        private bool IsMatch(ReadOnlySpan<char> line) =>
            regex is { } compiled
                ? compiled.IsMatch(line)
                : line.IndexOf(request.Pattern.AsSpan(), comparison) >= 0;

        /// <summary>Counts one more match; true while it still fits under <see cref="GrepRequest.Limit"/> and its line is kept.</summary>
        private bool TakeSlot() => Interlocked.Increment(ref matches) <= request.Limit;

        private GrepResult Build() => new()
        {
            Lines = lines,
            MatchCount = Math.Min(matches, request.Limit),
            Truncated = matches > request.Limit,
            TotalMatches = matches,
            FilesScanned = scanned,
            RegexTimeoutFiles = timeouts,
        };
    }

    private struct FileScan
    {
        public List<GrepLine>? Lines;

        /// <summary>Result slots this file took, refunded when a regular expression times out.</summary>
        public int Reserved;
    }

    private readonly struct ContextSlot(int line, int start, int length)
    {
        public int Line { get; } = line;

        public int Start { get; } = start;

        public int Length { get; } = length;
    }
}
