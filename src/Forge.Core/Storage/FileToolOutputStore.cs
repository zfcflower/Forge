using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Abstractions.Logging;

namespace Forge.Core.Storage;

/// <summary>
/// Retained files of oversized tool results: <c>&lt;data&gt;/tool-output/tool_&lt;12 hex&gt;</c>, swept when older than
/// <see cref="Retention"/> (seven days, like OpenCode's tool-output directory). The full text is written before the loop
/// builds its head+tail preview, so the path in the cut note always names a complete file.
/// </summary>
public sealed partial class FileToolOutputStore : IToolOutputStore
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
            await using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("tool-output", $"partial output '{Path.GetFileName(path)}' could not be removed: {cleanup.Message}", cleanup);
            }

            throw;
        }

        return path;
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
