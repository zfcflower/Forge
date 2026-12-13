using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions.Logging;

namespace Forge.App.Prerequisites;

/// <summary>
/// Where the installable payloads come from: the snapshot embedded in this build, overridden entry by entry by the remote
/// <c>deps.json</c> when it is reachable. The snapshot exists so the very first release can install before any release tag
/// is published; the remote file is what carries security patches without shipping a new app.
/// </summary>
internal static class DependencySource
{
    /// <summary>Overrides the remote manifest address (tests and enterprise mirrors use it).</summary>
    public const string ManifestEnvironmentVariable = "FORGE_DEPS_MANIFEST";

    /// <summary>The rolling tag the release pipeline keeps both manifests on.</summary>
    public const string DefaultManifestUrl = "https://github.com/zfcflower/Forge/releases/download/manifest/deps.json";

    /// <summary>
    /// The key <c>deps.json</c> must be signed with (SubjectPublicKeyInfo, ECDSA P-256, base64). Empty until the signing key
    /// is provisioned for releases: an empty key verifies nothing, so until then only the embedded snapshot is used.
    /// </summary>
    public const string SigningPublicKey = "";

    private const string SnapshotSuffix = "deps.snapshot.json";

    private const long MaxManifestBytes = 1024 * 1024;

    /// <summary>The catalog compiled into this build.</summary>
    public static DependencyCatalog Snapshot()
    {
        var assembly = typeof(DependencySource).Assembly;
        var name = Array.Find(assembly.GetManifestResourceNames(), static n => n.EndsWith(SnapshotSuffix, StringComparison.Ordinal));
        if (name is null)
        {
            // A build that forgot to embed the file offers no installable dependency at all, and the caller can only see an
            // empty catalog (the remote manifest may still fill it in). The log line is what makes the build defect visible.
            ForgeLog.Warn("prerequisites.snapshot", "this build embedded no " + SnapshotSuffix + ": no installable dependency is offered.");
            return DependencyCatalog.Empty;
        }

        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            ForgeLog.Warn(
                "prerequisites.snapshot",
                "the embedded dependency snapshot '" + name + "' could not be opened: no installable dependency is offered.");
            return DependencyCatalog.Empty;
        }

        using var reader = new StreamReader(stream);
        if (DependencyCatalog.Parse(reader.ReadToEnd()) is { } catalog)
        {
            return catalog;
        }

        // The file is a build input, not user data: a malformed one is a defect in the build and leaves a trace here even
        // though the caller only sees an empty catalog.
        ForgeLog.Warn(
            "prerequisites.snapshot",
            "the embedded dependency snapshot '" + name + "' is not a schema-1 catalog: no installable dependency is offered.");
        return DependencyCatalog.Empty;
    }

    /// <summary>
    /// Snapshot overlaid with the remote manifest. The remote file is only believed when <c>&lt;address&gt;.sig</c> verifies
    /// against <see cref="SigningPublicKey"/>: its SHA-256 values are what every downloaded byte is checked against, so a
    /// manifest anyone with write access to the release assets could swap must not be able to name its own payload. An
    /// unreachable, unsigned, tampered or malformed remote file keeps the snapshot and is never an error on screen.
    /// </summary>
    public static Task<DependencyCatalog> LoadAsync(HttpClient http, CancellationToken ct)
    {
        var address = Environment.GetEnvironmentVariable(ManifestEnvironmentVariable);
        return LoadAsync(
            http,
            string.IsNullOrWhiteSpace(address) ? DefaultManifestUrl : address,
            Convert.FromBase64String(SigningPublicKey),
            ct);
    }

    /// <summary><see cref="LoadAsync(HttpClient, CancellationToken)"/> with the address and the verifying key spelled out.</summary>
    internal static async Task<DependencyCatalog> LoadAsync(
        HttpClient http,
        string address,
        byte[] publicKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(publicKey);

        var snapshot = Snapshot();
        if (publicKey.Length == 0 ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return snapshot;
        }

        try
        {
            var manifest = await ReadAsync(http, uri, ct).ConfigureAwait(false);
            var signature = await ReadAsync(http, new Uri(uri.AbsoluteUri + ".sig"), ct).ConfigureAwait(false);
            if (manifest is null || signature is null || !Verify(manifest, signature, publicKey))
            {
                return snapshot;
            }

            var remote = DependencyCatalog.Parse(Encoding.UTF8.GetString(manifest));
            return remote is null ? snapshot : snapshot.Over(remote);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
            or InvalidOperationException or NotSupportedException)
        {
            // A missing manifest is "nothing newer to install", never an error on screen.
            return snapshot;
        }
    }

    /// <summary>
    /// ECDSA P-256 over SHA-256, the signature in IEEE P1363 form (r‖s) and base64 — what the release workflow writes with
    /// <c>ECDsa.SignData</c>. Anything that does not decode or verify is simply "not signed".
    /// </summary>
    private static bool Verify(byte[] manifest, byte[] signatureText, byte[] publicKey)
    {
        Span<byte> signature = stackalloc byte[128];
        if (!Convert.TryFromBase64String(Encoding.ASCII.GetString(signatureText).Trim(), signature, out var length))
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(manifest, signature[..length], HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The body of one small file, or null when it is missing or larger than a manifest can be.</summary>
    private static async Task<byte[]?> ReadAsync(HttpClient http, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxManifestBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            // Bounded while reading, not after: a body without a declared length must not grow without limit.
            if (buffer.Length + read > MaxManifestBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
