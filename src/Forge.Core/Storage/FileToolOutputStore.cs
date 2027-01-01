using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Storage;

public sealed partial class FileToolOutputStore : IToolOutputStore, IToolOutputTextStore
{
    public const string FolderName = "tool-output";

    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    private readonly string directory;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private DateTimeOffset nextSweep = DateTimeOffset.MinValue;

    public FileToolOutputStore(string directory, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        this.directory = Path.GetFullPath(directory);
        this.clock = clock ?? TimeProvider.System;
    }

    public string DirectoryPath => directory;

    public string CreatePath()
    {
        Directory.CreateDirectory(directory);
        SweepIfDue();

        string path;
        do
        {
            path = Path.Combine(directory, "tool_" + RandomNumberGenerator.GetHexString(12).ToLowerInvariant());
        }
        while (File.Exists(path));

        return path;
    }

    public async Task<string> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var path = CreatePath();
        try
        {
            await using var stream = OpenWrite(path);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DeletePartial(path);
            throw;
        }

        return path;
    }

    private const int SaveTextChunkChars = 256 * 1024;

    public SavedToolOutput SaveText(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        var path = CreatePath();
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            var chunkChars = Math.Min(SaveTextChunkChars, Math.Max(1, text.Length));
            var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(chunkChars));
            long lineBreaks = 0;
            try
            {
                for (var offset = 0; offset < text.Length;)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = Math.Min(chunkChars, text.Length - offset);
                    if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
                    {
                        count--;
                    }

                    var written = Encoding.UTF8.GetBytes(text.AsSpan(offset, count), buffer);
                    var last = offset + count >= text.Length;
                    lineBreaks += (last && written > 0 ? buffer.AsSpan(0, written - 1) : buffer.AsSpan(0, written)).Count((byte)'\n');
                    stream.Write(buffer.AsSpan(0, written));
                    offset += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return new SavedToolOutput(path, text.Length == 0 ? 0 : (int)Math.Min(int.MaxValue, lineBreaks + 1));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DeletePartial(path);
            throw;
        }
    }

    private static FileStream OpenWrite(string path) => new(
        path,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.Read,
        bufferSize: 4096,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void DeletePartial(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("tool-output", $"partial output '{Path.GetFileName(path)}' could not be removed: {cleanup.Message}", cleanup);
        }
    }

    /// <summary>Deletes retained output files past <see cref="Retention"/>; safe to call at startup and in tests.</summary>
    public void SweepExpired()
    {
        lock (gate)
        {
            SweepExpiredCore();
            nextSweep = clock.GetUtcNow() + SweepInterval;
        }
    }

    private void SweepIfDue()
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (now < nextSweep)
            {
                return;
            }

            SweepExpiredCore();
            nextSweep = now + SweepInterval;
        }
    }

    private void SweepExpiredCore()
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var cutoff = clock.GetUtcNow().UtcDateTime - Retention;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                if (!ToolFileName().IsMatch(name))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) <= cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("tool-output", $"expired output '{name}' could not be removed: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("tool-output", $"output directory '{directory}' could not be swept: {exception.Message}");
        }
    }

    [GeneratedRegex("^tool_[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolFileName();
}
