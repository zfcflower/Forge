using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.IO;
using Forge.Mcp;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Encrypted MCP OAuth token persistence matching Forge.App's <c>mcp-secrets.json</c> + <c>mcp-secrets.key</c> sidecar.
/// </summary>
internal sealed class ForgeMcpTokenStore : IMcpTokenStore
{
    private const string SecretsFileName = "mcp-secrets.json";
    private const string KeyFileName = "mcp-secrets.key";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly string directory;
    private readonly Lock gate = new();

    public ForgeMcpTokenStore(string directory)
    {
        this.directory = directory;
    }

    public ValueTask<McpTokenSet?> LoadAsync(string serverKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(serverKey) || string.IsNullOrWhiteSpace(directory))
        {
            return ValueTask.FromResult<McpTokenSet?>(null);
        }

        lock (gate)
        {
            try
            {
                var entries = ReadEntries();
                if (entries is null || !entries.TryGetPropertyValue(serverKey, out var node) || node is not JsonObject entry)
                {
                    return ValueTask.FromResult<McpTokenSet?>(null);
                }

                var plain = DecryptEntry(entry);
                return ValueTask.FromResult(plain is null ? null : ParseToken(plain));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException)
            {
                return ValueTask.FromResult<McpTokenSet?>(null);
            }
        }
    }

    public ValueTask SaveAsync(string serverKey, McpTokenSet tokens, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentNullException.ThrowIfNull(tokens);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("MCP token store directory is not configured.");
        }

        lock (gate)
        {
            var entries = ReadEntries() ?? new JsonObject();
            entries[serverKey] = EncryptToken(WriteToken(tokens));
            Directory.CreateDirectory(directory);
            var envelope = new JsonObject
            {
                ["version"] = 1,
                ["entries"] = entries,
            };
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                envelope.WriteTo(writer);
            }

            var path = Path.Combine(directory, SecretsFileName);
            AtomicFile.WriteAllBytes(path, stream.ToArray(), null, cancellationToken);
            RestrictToOwner(path);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string serverKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(serverKey) || string.IsNullOrWhiteSpace(directory))
        {
            return ValueTask.CompletedTask;
        }

        lock (gate)
        {
            try
            {
                var entries = ReadEntries();
                if (entries is null || !entries.Remove(serverKey))
                {
                    return ValueTask.CompletedTask;
                }

                var envelope = new JsonObject
                {
                    ["version"] = 1,
                    ["entries"] = entries,
                };
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    envelope.WriteTo(writer);
                }

                var path = Path.Combine(directory, SecretsFileName);
                AtomicFile.WriteAllBytes(path, stream.ToArray(), null, cancellationToken);
                RestrictToOwner(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException)
            {
                throw new InvalidOperationException("MCP token store update failed: " + ex.Message, ex);
            }
        }

        return ValueTask.CompletedTask;
    }

    private JsonObject? ReadEntries()
    {
        var path = Path.Combine(directory, SecretsFileName);
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        var root = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject;
        return root?["entries"] as JsonObject;
    }

    private JsonObject EncryptToken(string plaintext)
    {
        var keyPath = Path.Combine(directory, KeyFileName);
        var key = LoadOrCreateKey(keyPath);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagLength];
        try
        {
            using (var aes = new AesGcm(key, TagLength))
            {
                aes.Encrypt(nonce, plainBytes, cipher, tag);
            }

            return new JsonObject
            {
                ["nonce"] = Convert.ToBase64String(nonce),
                ["tag"] = Convert.ToBase64String(tag),
                ["data"] = Convert.ToBase64String(cipher),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private string? DecryptEntry(JsonObject entry)
    {
        var keyPath = Path.Combine(directory, KeyFileName);
        if (!File.Exists(keyPath))
        {
            return null;
        }

        var key = File.ReadAllBytes(keyPath);
        if (key.Length != KeyLength)
        {
            CryptographicOperations.ZeroMemory(key);
            return null;
        }

        try
        {
            var nonce = Convert.FromBase64String(entry["nonce"]?.GetValue<string>() ?? string.Empty);
            var tag = Convert.FromBase64String(entry["tag"]?.GetValue<string>() ?? string.Empty);
            var cipher = Convert.FromBase64String(entry["data"]?.GetValue<string>() ?? string.Empty);
            if (nonce.Length != NonceLength || tag.Length != TagLength)
            {
                return null;
            }

            var plain = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(nonce, cipher, tag, plain);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] LoadOrCreateKey(string keyPath)
    {
        if (File.Exists(keyPath))
        {
            return File.ReadAllBytes(keyPath);
        }

        var created = RandomNumberGenerator.GetBytes(KeyLength);
        AtomicFile.WriteAllBytes(keyPath, created);
        RestrictToOwner(keyPath);
        return created;
    }

    private static string WriteToken(McpTokenSet tokens)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("AccessToken", tokens.AccessToken);
            if (tokens.RefreshToken is not null)
            {
                writer.WriteString("RefreshToken", tokens.RefreshToken);
            }

            if (tokens.ExpiresAt is { } expires)
            {
                writer.WriteString("ExpiresAt", expires.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (tokens.TokenType is not null)
            {
                writer.WriteString("TokenType", tokens.TokenType);
            }

            if (tokens.Scope is not null)
            {
                writer.WriteString("Scope", tokens.Scope);
            }

            if (tokens.Resource is not null)
            {
                writer.WriteString("Resource", tokens.Resource);
            }

            if (tokens.ClientId is not null)
            {
                writer.WriteString("ClientId", tokens.ClientId);
            }

            if (tokens.TokenEndpoint is not null)
            {
                writer.WriteString("TokenEndpoint", tokens.TokenEndpoint);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static McpTokenSet? ParseToken(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("AccessToken", out var access) || access.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        DateTimeOffset? expires = null;
        if (root.TryGetProperty("ExpiresAt", out var exp) && exp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(exp.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            expires = parsed;
        }

        return new McpTokenSet(
            access.GetString() ?? string.Empty,
            Str(root, "RefreshToken"),
            expires,
            Str(root, "TokenType"),
            Str(root, "Scope"),
            Str(root, "Resource"),
            Str(root, "ClientId"),
            Str(root, "TokenEndpoint"));
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class ForgeMcpOAuthUi : IMcpOAuthUi
{
    public void OpenBrowser(Uri authorizationUri)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        if (!authorizationUri.IsAbsoluteUri ||
            (!string.Equals(authorizationUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(authorizationUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("The OAuth authorization URI must be an absolute http/https URI.", nameof(authorizationUri));
        }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = authorizationUri.AbsoluteUri,
            UseShellExecute = true,
        });
    }
}
