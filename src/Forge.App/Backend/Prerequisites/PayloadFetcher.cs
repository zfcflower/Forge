using System.Security.Cryptography;

namespace Forge.App.Backend.Prerequisites;

/// <summary>Progress of a payload download; <paramref name="Total"/> is null when the source declares no length.</summary>
internal sealed record PayloadProgress(long Bytes, long? Total);

/// <summary>
/// Streams a payload to disk while hashing it: bounded chunks, a size cap, cancellation, a declared-size check and the
/// SHA-256 comparison, all before the file is handed on. Callers are the dependency installer and the ACP installer; an
/// empty expected hash is passed only for an ACP target whose unverified download the user explicitly confirmed, and the
/// dependency catalog never yields an entry without a 64-hex hash (see <see cref="DependencyEntry.IsUsable"/>).
/// </summary>
internal static class PayloadFetcher
{
    private const int BufferSize = 64 * 1024;

    /// <summary>Nothing a prerequisite needs is larger than this; a larger body is treated as a broken source.</summary>
    public const long MaxBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// Downloads <paramref name="payload"/> into <paramref name="targetPath"/>, reporting progress. Throws
    /// <see cref="PayloadFetchException"/> with a stable <see cref="PayloadFailure"/> instead of leaking transport errors.
    /// </summary>
    public static async Task<long> FetchAsync(
        HttpClient http,
        DependencyEntry payload,
        string targetPath,
        Action<PayloadProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, payload.Url);
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new PayloadFetchException(PayloadFailure.Http, (int)response.StatusCode, null);
            }

            var declared = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
            await using var destination = new FileStream(
                targetPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];
            long downloaded = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                downloaded += read;
                if (downloaded > MaxBytes || (payload.SizeBytes > 0 && downloaded > payload.SizeBytes))
                {
                    throw new PayloadFetchException(PayloadFailure.TooLarge, 0, null);
                }

                hash.AppendData(buffer.AsSpan(0, read));
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                progress?.Invoke(new PayloadProgress(downloaded, payload.SizeBytes > 0 ? payload.SizeBytes : declared));
            }

            await destination.FlushAsync(ct).ConfigureAwait(false);

            if (downloaded == 0)
            {
                throw new PayloadFetchException(PayloadFailure.Empty, 0, null);
            }

            if (payload.SizeBytes > 0 && downloaded != payload.SizeBytes)
            {
                throw new PayloadFetchException(PayloadFailure.SizeMismatch, 0, downloaded);
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            // An empty hash is only passed by the ACP installer for an unverified target the caller explicitly confirmed.
            if (payload.Sha256.Length > 0 && !string.Equals(actual, payload.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new PayloadFetchException(PayloadFailure.HashMismatch, 0, downloaded);
            }

            return downloaded;
        }
        catch (PayloadFetchException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException)
        {
            throw new PayloadFetchException(PayloadFailure.Transport, 0, null, exception.Message);
        }
    }
}

/// <summary>Why a payload download failed; the settings section turns each into one localized sentence.</summary>
internal enum PayloadFailure
{
    Http,
    Transport,
    TooLarge,
    Empty,
    SizeMismatch,
    HashMismatch,
}

internal sealed class PayloadFetchException(
    PayloadFailure failure,
    int statusCode,
    long? bytes,
    string? detail = null) : Exception(detail ?? failure.ToString())
{
    public PayloadFailure Failure { get; } = failure;

    public int StatusCode { get; } = statusCode;

    public long? Bytes { get; } = bytes;
}
