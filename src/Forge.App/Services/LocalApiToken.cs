using System.Security.Cryptography;
using System.Text;
using Forge.App.Logging;
using Forge.IO;
using ZLogger;

namespace Forge.App.Services;

/// <summary>
/// The per-install bearer token of the loopback HTTP API. It is generated once under the user data directory and reused on
/// later starts, so an external client can read the file and authenticate without the app ever logging the secret itself.
/// </summary>
internal static class LocalApiToken
{
    public const string FileName = "local-api-token";

    private const int TokenBytes = 32;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string PathFor(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return System.IO.Path.Combine(dataDirectory, FileName);
    }

    /// <summary>The existing token, or a freshly created one written atomically with owner-only permissions.</summary>
    public static string LoadOrCreate(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (File.Exists(path))
        {
            RestrictToOwner(path);
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length == TokenBytes * 2 && existing.All(char.IsAsciiHexDigitLower))
            {
                return existing;
            }

            AppLogs.Shell.ZLogWarning($"local API token file '{path}' is invalid; generating a new token");
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenBytes)).ToLowerInvariant();
        WriteToken(path, Encoding.UTF8.GetBytes(token + "\n"));
        return token;
    }

    private static void WriteToken(string path, ReadOnlySpan<byte> content)
    {
        var directory = System.IO.Path.GetDirectoryName(path)
                        ?? throw new InvalidOperationException($"The local API token path '{path}' has no directory.");
        Directory.CreateDirectory(directory);
        var temporary = System.IO.Path.Combine(
            directory,
            "." + System.IO.Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
            };
            if (!OperatingSystem.IsWindows())
            {
                // Create the temporary file owner-only from the start, so there is no readable window before the rename.
                options.UnixCreateMode = OwnerOnly;
            }

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            AtomicFile.ReplaceFile(temporary, path);
            RestrictToOwner(path);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Shell.ZLogWarning($"could not remove temporary local API token file '{temporary}': {exception.Message}");
            }

            throw;
        }
    }

    /// <summary>
    /// Owner-only where the platform has the mode bit; a failure is propagated so the API does not start with a token
    /// other local accounts can read. Windows has no per-file equivalent without P/Invoke; the file sits inside the user's
    /// profile, the same protection the secret sidecar files rely on.
    /// </summary>
    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(path, OwnerOnly);
    }
}
