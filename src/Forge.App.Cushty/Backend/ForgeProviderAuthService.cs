using System.Collections.Concurrent;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Cushty.Backend.Providers;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Runs the provider sign-in flows for the settings window and writes their credential bundles into the same encrypted
/// sidecar entries the old Avalonia app used (<c>copilot:</c>, <c>kimi:</c>, <c>xai:</c>, <c>meta:</c>, <c>chatgpt:</c>).
/// </summary>
internal static class ForgeProviderAuthService
{
    private static readonly HttpClient Http = ForgeNetworkRuntime.CreateMetadataClient();
    private static readonly ConcurrentDictionary<string, CopilotSession> CopilotSessions = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CopilotGates = new(StringComparer.Ordinal);

    public static async Task SignInCopilotAsync(
        string dataDirectory,
        string providerId,
        Action<string> showCode,
        Action<string> openUrl,
        CancellationToken ct)
    {
        var auth = new CopilotAuthentication(Http);
        var code = await auth.StartAsync(null, ct).ConfigureAwait(true);
        showCode(code.UserCode);
        if (!string.IsNullOrWhiteSpace(code.VerificationUri))
        {
            openUrl(code.VerificationUri);
        }

        var interval = Math.Clamp(code.IntervalSeconds, 1, 30);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(true);
            var token = await auth.PollAsync(code, null, ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            StoreSecret(dataDirectory, "copilot:" + providerId, token);
            var session = await auth.ExchangeAsync(token, ct).ConfigureAwait(true);
            CopilotSessions[providerId] = session;
            return;
        }
    }

    public static async Task SignInKimiAsync(
        string dataDirectory,
        string providerId,
        Action<string> showCode,
        Action<string> openUrl,
        CancellationToken ct)
    {
        var auth = new KimiAuthentication(Http);
        var code = await auth.StartAsync(ct).ConfigureAwait(true);
        showCode(code.UserCode);
        openUrl(code.VerificationUriComplete);
        var interval = code.IntervalSeconds;
        var now = TimeProvider.System;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(true);
            if (now.GetUtcNow() >= code.ExpiresAt)
            {
                throw new ProviderException("Kimi: the device authorization expired. Please restart the login.", retryable: false);
            }

            var result = await auth.PollAsync(code, interval, ct).ConfigureAwait(true);
            interval = result.IntervalSeconds;
            if (result.Bundle is { } bundle)
            {
                StoreSecret(dataDirectory, "kimi:" + providerId, BuildTokenBundleJson(bundle.AccessToken, bundle.RefreshToken, bundle.ExpiresAt));
                return;
            }
        }
    }

    public static async Task SignInXAiAsync(
        string dataDirectory,
        string providerId,
        Action<string> showCode,
        Action<string> openUrl,
        CancellationToken ct)
    {
        var auth = new XAiAuthentication(Http);
        var code = await auth.StartAsync(ct).ConfigureAwait(true);
        showCode(code.UserCode);
        openUrl(code.VerificationUriComplete);
        var interval = code.IntervalSeconds;
        var now = TimeProvider.System;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(true);
            if (now.GetUtcNow() >= code.ExpiresAt)
            {
                throw new ProviderException("xAI: the device authorization expired. Please restart the login.", retryable: false);
            }

            var result = await auth.PollAsync(code, interval, ct).ConfigureAwait(true);
            interval = result.IntervalSeconds;
            if (result.Bundle is { } bundle)
            {
                StoreSecret(dataDirectory, "xai:" + providerId, BuildTokenBundleJson(bundle.AccessToken, bundle.RefreshToken, bundle.ExpiresAt));
                return;
            }
        }
    }

    public static async Task SignInMetaAsync(
        string dataDirectory,
        string providerId,
        Action<string> showCode,
        Action<string?> openUrl,
        Action minting,
        CancellationToken ct)
    {
        var auth = new MetaAuthentication(Http);
        var code = await auth.StartAsync(ct).ConfigureAwait(true);
        showCode(code.UserCode);
        if (code.VerificationUriComplete is { Length: > 0 } page)
        {
            openUrl(page);
        }

        var interval = code.IntervalSeconds;
        var now = TimeProvider.System;
        string? identityToken = null;
        while (identityToken is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(true);
            if (now.GetUtcNow() >= code.ExpiresAt)
            {
                throw new ProviderException("Meta: the device authorization expired. Please restart the login.", retryable: false);
            }

            var result = await auth.PollAsync(code, interval, ct).ConfigureAwait(true);
            interval = result.IntervalSeconds;
            identityToken = result.IdentityToken;
        }

        minting();
        var bundle = await auth.MintAsync(identityToken, ct).ConfigureAwait(true);
        StoreSecret(dataDirectory, "meta:" + providerId, BuildMetaBundleJson(bundle.ApiKey, bundle.IdentityToken, bundle.ExpiresAt));
    }

    public static async Task SignInChatGptAsync(
        string dataDirectory,
        string providerId,
        Action<string> showCode,
        Action<string> openUrl,
        CancellationToken ct)
    {
        var auth = new ChatGptAuthentication(Http);
        var code = await auth.StartAsync(ct).ConfigureAwait(true);
        showCode(code.UserCode);
        openUrl(ChatGptAuthentication.VerificationUrl);
        var interval = code.IntervalSeconds;
        var now = TimeProvider.System;
        ChatGptPollResult? approval = null;
        while (approval is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(true);
            if (now.GetUtcNow() >= code.ExpiresAt)
            {
                throw new ProviderException("ChatGPT: the device authorization expired. Please restart the login.", retryable: false);
            }

            var result = await auth.PollAsync(code, interval, ct).ConfigureAwait(true);
            interval = result.IntervalSeconds;
            if (!result.IsPending)
            {
                approval = result;
            }
        }

        var bundle = await auth
            .ExchangeAsync(approval.AuthorizationCode!, approval.CodeVerifier!, ct)
            .ConfigureAwait(true);
        StoreSecret(dataDirectory, "chatgpt:" + providerId, BuildChatGptBundleJson(bundle));
    }

    public static Task<string> SignInOpenRouterAsync(Action<string> openUrl, CancellationToken ct)
    {
        var auth = new OpenRouterAuthentication(Http);
        return auth.SignInAsync(uri => openUrl(uri.AbsoluteUri), ct);
    }

    public static async Task<CopilotSession> ResolveCopilotSessionAsync(
        string dataDirectory,
        string providerId,
        CancellationToken ct)
    {
        if (CopilotSessions.TryGetValue(providerId, out var cached) && cached.IsValidAt(DateTimeOffset.UtcNow))
        {
            return cached;
        }

        var gate = CopilotGates.GetOrAdd(providerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CopilotSessions.TryGetValue(providerId, out cached) && cached.IsValidAt(DateTimeOffset.UtcNow))
            {
                return cached;
            }

            var (token, _) = await ResolveSubscriptionTokenAsync(dataDirectory, "github-copilot", providerId, ct).ConfigureAwait(false);
            var session = await new CopilotAuthentication(Http).ExchangeAsync(token, ct).ConfigureAwait(false);
            CopilotSessions[providerId] = session;
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<(string Token, string? AccountId)> ResolveSubscriptionTokenAsync(
        string dataDirectory,
        string authKind,
        string providerId,
        CancellationToken ct)
    {
        var prefix = authKind switch
        {
            "github-copilot" => "copilot:",
            "kimi-code" => "kimi:",
            "xai-subscription" => "xai:",
            "meta-subscription" => "meta:",
            "chatgpt-subscription" => "chatgpt:",
            _ => string.Empty,
        };
        if (prefix.Length == 0)
        {
            throw new InvalidOperationException(Loc.Instance["backend.provider.authMethodRequired"]);
        }

        var secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(dataDirectory);
        if (!secrets.TryGetValue(prefix + providerId, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(authKind switch
            {
                "github-copilot" => Loc.Instance["providers.status.copilotSignIn"],
                "kimi-code" => Loc.Instance["providers.status.kimiSignIn"],
                "xai-subscription" => Loc.Instance["providers.status.xaiSignIn"],
                "meta-subscription" => Loc.Instance["providers.status.metaSignIn"],
                "chatgpt-subscription" => Loc.Instance["providers.status.chatGptSignIn"],
                _ => Loc.Instance["providers.status.needsKey"],
            });
        }

        if (string.Equals(authKind, "github-copilot", StringComparison.Ordinal))
        {
            return (raw, null);
        }

        if (!TryReadBundle(raw, out var token, out var refreshToken, out var identityToken, out var accountId, out var expiresAt))
        {
            throw new InvalidOperationException(Loc.Instance["backend.provider.missingKey"]);
        }

        var margin = string.Equals(authKind, "kimi-code", StringComparison.Ordinal)
            ? TimeSpan.FromSeconds(60)
            : TimeSpan.FromMinutes(5);
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(token) && expiresAt is { } expiry && now + margin < expiry)
        {
            return (token, accountId);
        }

        switch (authKind)
        {
            case "kimi-code" when !string.IsNullOrWhiteSpace(refreshToken):
            {
                var bundle = await new KimiAuthentication(Http).RefreshAsync(refreshToken, ct).ConfigureAwait(false);
                StoreSecret(dataDirectory, "kimi:" + providerId, BuildTokenBundleJson(bundle.AccessToken, bundle.RefreshToken, bundle.ExpiresAt));
                return (bundle.AccessToken, null);
            }
            case "xai-subscription" when !string.IsNullOrWhiteSpace(refreshToken):
            {
                var bundle = await new XAiAuthentication(Http).RefreshAsync(refreshToken, ct).ConfigureAwait(false);
                StoreSecret(dataDirectory, "xai:" + providerId, BuildTokenBundleJson(bundle.AccessToken, bundle.RefreshToken, bundle.ExpiresAt));
                return (bundle.AccessToken, null);
            }
            case "meta-subscription" when !string.IsNullOrWhiteSpace(identityToken):
            {
                var bundle = await new MetaAuthentication(Http).MintAsync(identityToken, ct).ConfigureAwait(false);
                StoreSecret(dataDirectory, "meta:" + providerId, BuildMetaBundleJson(bundle.ApiKey, bundle.IdentityToken, bundle.ExpiresAt));
                return (bundle.ApiKey, null);
            }
            case "chatgpt-subscription" when !string.IsNullOrWhiteSpace(refreshToken):
            {
                var bundle = await new ChatGptAuthentication(Http).RefreshAsync(refreshToken, ct).ConfigureAwait(false);
                StoreSecret(dataDirectory, "chatgpt:" + providerId, BuildChatGptBundleJson(bundle));
                return (bundle.AccessToken, bundle.AccountId);
            }
            default:
                if (!string.IsNullOrWhiteSpace(token))
                {
                    return (token, accountId);
                }

                throw new InvalidOperationException(Loc.Instance["backend.provider.missingKey"]);
        }
    }

    private static bool TryReadBundle(
        string raw,
        out string? token,
        out string? refreshToken,
        out string? identityToken,
        out string? accountId,
        out DateTimeOffset? expiresAt)
    {
        token = null;
        refreshToken = null;
        identityToken = null;
        accountId = null;
        expiresAt = null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var root = doc.RootElement;
            token = ReadString(root, "accessToken") ?? ReadString(root, "apiKey") ?? ReadString(root, "token");
            refreshToken = ReadString(root, "refreshToken");
            identityToken = ReadString(root, "identityToken");
            accountId = ReadString(root, "accountId");
            if (ReadString(root, "expiresAt") is { Length: > 0 } expiryText &&
                DateTimeOffset.TryParse(expiryText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
            {
                expiresAt = parsed;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void StoreSecret(string dataDirectory, string reference, string value)
    {
        var res = ForgeSettingsStore.UpsertEncryptedSecret(dataDirectory, reference, value);
        if (!res.Ok)
        {
            throw new InvalidOperationException(res.Message);
        }
    }

    private static string BuildTokenBundleJson(string accessToken, string refreshToken, DateTimeOffset expiresAt)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("accessToken", accessToken);
            writer.WriteString("refreshToken", refreshToken);
            writer.WriteString("expiresAt", expiresAt);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildMetaBundleJson(string apiKey, string identityToken, DateTimeOffset expiresAt)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("apiKey", apiKey);
            writer.WriteString("identityToken", identityToken);
            writer.WriteString("expiresAt", expiresAt);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildChatGptBundleJson(ChatGptTokenBundle bundle)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("accessToken", bundle.AccessToken);
            writer.WriteString("refreshToken", bundle.RefreshToken);
            writer.WriteString("accountId", bundle.AccountId);
            writer.WriteString("expiresAt", bundle.ExpiresAt);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
