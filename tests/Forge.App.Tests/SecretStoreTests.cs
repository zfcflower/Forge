using System.Text;
using Forge.App.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The credential store's at-rest contract (forge-app "Rules" R11): a secret is encrypted in a file of its own, the key
/// lives beside it rather than in settings, and a damaged store reads as unreadable rather than as "no secrets" — the
/// difference is what keeps a later save from overwriting what is left.
/// </summary>
public sealed class SecretStoreTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-secret-store-");

    public void Dispose() => TempDirectories.Delete(dir);

    // forge-app/R11
    [Fact]
    public void A_secret_is_encrypted_at_rest_and_a_damaged_store_reads_as_unreadable()
    {
        var file = new EncryptedSidecarFile(dir, "secrets.json", "secrets.key", "test store", NullLogger.Instance);

        file.Write(new Dictionary<string, byte[]> { ["reference"] = Encoding.UTF8.GetBytes("sk-plaintext-secret") });

        Assert.DoesNotContain("sk-plaintext-secret", File.ReadAllText(file.SecretsPath), StringComparison.Ordinal);
        Assert.DoesNotContain("sk-plaintext-secret", File.ReadAllText(file.KeyPath), StringComparison.Ordinal);
        Assert.Equal("sk-plaintext-secret", Encoding.UTF8.GetString(file.Read()!["reference"]));

        File.WriteAllText(file.SecretsPath, "{ not json");

        Assert.Null(file.Read());
        Assert.Empty(Directory.GetFiles(dir, "settings.json"));
    }
}
