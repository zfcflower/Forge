using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Forge.App.Remote;

/// <summary>
/// Self-signed HTTPS certificate for LAN phone access (#13). The certificate is generated once under the user data
/// directory and reused; clients pin its SHA-256 fingerprint from the pairing URI instead of relying on a public CA.
/// </summary>
internal static class RemoteTlsCertificate
{
    public const string FileName = "remote-api.pfx";
    private const string Password = "forge-remote-api";

    public static string PathFor(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, FileName);
    }

    public static X509Certificate2 LoadOrCreate(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        try
        {
            if (File.Exists(path))
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(path, Password);
                if (existing.NotAfter > DateTimeOffset.UtcNow.AddDays(7) && existing.HasPrivateKey)
                {
                    return existing;
                }

                existing.Dispose();
            }
        }
        catch (CryptographicException)
        {
            // A corrupt/unreadable certificate file is replaced below; nothing else can use it.
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Forge Remote API",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        san.AddIpAddress(IPAddress.Any);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            critical: false));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        var pfx = generated.Export(X509ContentType.Pkcs12, Password);
        var directory = Path.GetDirectoryName(path)
                        ?? throw new InvalidOperationException($"The TLS certificate path '{path}' has no directory.");
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, pfx);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return X509CertificateLoader.LoadPkcs12(pfx, Password);
    }

    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
}
