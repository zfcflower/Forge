using System.Globalization;
using System.Threading.Channels;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.Remote;

/// <summary>
/// Routes the loopback/LAN HTTP API (#11-#32): authentication and device pairing, sessions, messages, prompts, inbox,
/// approvals/questions, projects/models, forms, media, events and search. Every state-mutating session call marshals onto
/// the window's UI thread through <see cref="MainWindowViewModel"/>'s remote authority methods; pure reads hit the store.
/// </summary>
internal sealed partial class RemoteApiRouter : IDisposable
{
    private readonly MainWindowViewModel viewModel;
    private readonly SqliteSessionStore store;
    private readonly string dataRoot;
    private readonly RemoteAuthService auth;
    private readonly ApiEventHub hub = new();
    private readonly RemoteMediaService media;
    private readonly PushNotificationService push;
    private readonly Task bridgeTask;
    private LocalApiServer? server;
    private bool disposed;

    public RemoteApiRouter(MainWindowViewModel viewModel, string localToken, string dataRoot, LocalApiServer? server = null)
    {
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        ArgumentException.ThrowIfNullOrWhiteSpace(localToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        this.dataRoot = Path.GetFullPath(dataRoot);
        this.server = server;
        store = viewModel.RemoteComposition.Store;
        auth = new RemoteAuthService(store, localToken);
        media = new RemoteMediaService(store, this.dataRoot);
        push = new PushNotificationService(store, store, hub);
        bridgeTask = viewModel.AttachRemoteBridgeAsync(hub, push);
    }

    public ApiEventHub EventHub => hub;

    public RemoteMediaService Media => media;

    internal Task<RemotePrincipal?> AuthenticateAsync(string token, CancellationToken ct) => auth.AuthenticateAsync(token, ct);

    internal async Task<RemoteHttpResponse> HandleAsync(RemoteApiRequest request)
    {
        try
        {
            await bridgeTask.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A bridge failure only loses push/event fan-out; the request itself can still be answered.
            AppLogs.Session.ZLogWarning($"remote event bridge could not attach: {exception.Message}");
        }

        try
        {
            return await RouteAsync(request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SessionInputConflictException exception)
        {
            return RemoteJson.Conflict(exception.Resource, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return RemoteJson.Invalid(exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            return RemoteJson.Conflict(request.Path, exception.Message);
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            AppLogs.Session.ZLogError(exception, $"remote API store failure on {request.Method} {request.Path}");
            return RemoteJson.ServiceUnavailable("The database operation failed.");
        }
        catch (IOException exception)
        {
            AppLogs.Session.ZLogError(exception, $"remote API I/O failure on {request.Method} {request.Path}");
            return RemoteJson.ServiceUnavailable("The operation could not access its files.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogError(exception, $"remote API request failed: {request.Method} {request.Path}");
            return RemoteJson.Error(500, "InternalError", "The request failed.");
        }
    }

    private async Task<RemoteHttpResponse> RouteAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;

        if (method == "GET" && segments.Count == 2 && segments[0] == "api" && segments[1] == "health")
        {
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("name", "forge");
                writer.WriteBoolean("ready", true);
                writer.WriteNumber("time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            });
        }

        if (method == "POST" && segments.Count == 2 && segments[0] == "api" && segments[1] == "pair")
        {
            return await PairAsync(request).ConfigureAwait(false);
        }

        if (segments.Count < 2 || segments[0] != "api")
        {
            return RemoteJson.NotFound();
        }

        var resource = segments[1];
        if (resource == "session")
        {
            return await RouteSessionAsync(request).ConfigureAwait(false);
        }

        return resource switch
        {
            "search" when method == "GET" && segments.Count == 2 => await SearchAsync(request).ConfigureAwait(false),
            "projects" when method == "GET" && segments.Count == 2 => await ProjectsAsync(request).ConfigureAwait(false),
            "models" when method == "GET" && segments.Count == 2 => Models(request),
            "agents" when method == "GET" && segments.Count == 2 => await AgentsAsync(request).ConfigureAwait(false),
            "devices" => await RouteDevicesAsync(request).ConfigureAwait(false),
            "push" => await RoutePushAsync(request).ConfigureAwait(false),
            "notifications" => await RouteNotificationsAsync(request).ConfigureAwait(false),
            "events" when method == "GET" && segments.Count == 2 => Events(request),
            "media" => await RouteMediaAsync(request).ConfigureAwait(false),
            "form" => await RouteFormsAsync(request).ConfigureAwait(false),
            "approvals" => await RouteApprovalsAsync(request).ConfigureAwait(false),
            "questions" => await RouteQuestionsAsync(request).ConfigureAwait(false),
            _ => RemoteJson.NotFound(),
        };
    }

    private static bool TryReadScopes(JsonElement root, bool required, out RemoteDeviceScopes scopes, out string error)
    {
        scopes = RemoteDeviceScopes.Read | RemoteDeviceScopes.Chat | RemoteDeviceScopes.Approve;
        error = string.Empty;
        if (!root.TryGetProperty("scopes", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = "'scopes' is required.";
                return false;
            }

            return true;
        }

        var list = new List<string>();
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "'scopes' must be an array of scope names.";
                    return false;
                }

                list.Add(item.GetString() ?? string.Empty);
            }
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            list.AddRange((element.GetString() ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries));
        }
        else
        {
            error = "'scopes' must be an array of scope names.";
            return false;
        }

        if (list.Count == 0)
        {
            error = "'scopes' must not be empty.";
            return false;
        }

        scopes = RemoteDeviceScopes.None;
        foreach (var name in list)
        {
            var normalized = name.Trim().ToLowerInvariant();
            var parsed = normalized switch
            {
                "read" or "readonly" => RemoteDeviceScopes.Read,
                "chat" => RemoteDeviceScopes.Chat,
                "manage" => RemoteDeviceScopes.Manage,
                "approve" => RemoteDeviceScopes.Approve,
                "all" or "*" => RemoteDeviceScopes.All,
                _ => RemoteDeviceScopes.None,
            };
            if (parsed == RemoteDeviceScopes.None)
            {
                error = $"Unknown scope '{name}'. Use read, chat, manage, approve or all.";
                return false;
            }

            scopes |= parsed;
        }

        return true;
    }

    internal static void WriteScopes(Utf8JsonWriter writer, RemoteDeviceScopes scopes)
    {
        writer.WriteStartArray("scopes");
        if ((scopes & RemoteDeviceScopes.Read) != 0)
        {
            writer.WriteStringValue("read");
        }

        if ((scopes & RemoteDeviceScopes.Chat) != 0)
        {
            writer.WriteStringValue("chat");
        }

        if ((scopes & RemoteDeviceScopes.Manage) != 0)
        {
            writer.WriteStringValue("manage");
        }

        if ((scopes & RemoteDeviceScopes.Approve) != 0)
        {
            writer.WriteStringValue("approve");
        }

        writer.WriteEndArray();
    }

    internal static long Ms(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    internal static long? Ms(DateTimeOffset? value) => value?.ToUnixTimeMilliseconds();

    // ---------------------------------------------------------------- pairing and devices (#12)

    private async Task<RemoteHttpResponse> PairAsync(RemoteApiRequest request)
    {
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        using (document)
        {
            var root = document!.RootElement;
            if (!root.TryGetProperty("code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String)
            {
                return RemoteJson.Invalid("'code' must be the pairing code shown on the desktop.");
            }

            var code = codeElement.GetString() ?? string.Empty;
            var name = root.TryGetProperty("deviceName", out var deviceName) && deviceName.ValueKind == JsonValueKind.String ? deviceName.GetString() : null;
            var pushToken = root.TryGetProperty("pushToken", out var pushElement) && pushElement.ValueKind == JsonValueKind.String ? pushElement.GetString() : null;
            var platform = root.TryGetProperty("platform", out var platformElement) && platformElement.ValueKind == JsonValueKind.String ? platformElement.GetString() : null;
            var paired = await auth.PairAsync(code, name, pushToken, platform, request.Source, request.CancellationToken).ConfigureAwait(false);
            if (paired is null)
            {
                return RemoteJson.Error(401, "InvalidPairingCodeError", "The pairing code is invalid or expired.");
            }

            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("deviceId", paired.Device.Id);
                writer.WriteString("token", paired.Token);
                writer.WriteString("name", paired.Device.Name);
                WriteScopes(writer, paired.Device.Scopes);
                writer.WriteNumber("createdAt", Ms(paired.Device.CreatedAt));
            });
        }
    }

    private async Task<RemoteHttpResponse> RouteDevicesAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        if (segments.Count == 3 && method == "POST" && segments[2] == "pairing-code")
        {
            if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } authResponse)
            {
                return authResponse;
            }

            _ = denied;
            string? suggested = null;
            var scopes = RemoteDeviceScopes.Read | RemoteDeviceScopes.Chat | RemoteDeviceScopes.Approve;
            if (request.Body.Length > 0)
            {
                if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
                {
                    return RemoteJson.Invalid(error);
                }

                using (document)
                {
                    var root = document!.RootElement;
                    if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    {
                        suggested = name.GetString();
                    }

                    if (!TryReadScopes(root, required: false, out scopes, out var scopeError))
                    {
                        return RemoteJson.Invalid(scopeError);
                    }
                }
            }

            var code = auth.CreatePairingCode(suggested ?? "Phone", scopes);
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("code", code.Code);
                writer.WriteNumber("expiresAt", Ms(code.ExpiresAt));
                WriteScopes(writer, code.Scopes);
                if (server?.BaseUri is { } baseUri)
                {
                    var host = baseUri.Host;
                    var tls = string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
                    var fingerprint = tls && server.TlsFingerprint is { } fp ? "&fingerprint=" + Uri.EscapeDataString(fp) : string.Empty;
                    var uri = "forge://pair?host=" + Uri.EscapeDataString(host)
                              + "&port=" + baseUri.Port.ToString(CultureInfo.InvariantCulture)
                              + "&tls=" + (tls ? "true" : "false")
                              + "&code=" + Uri.EscapeDataString(code.Code)
                              + fingerprint;
                    writer.WriteString("pairingUri", uri);
                    if (tls && server.TlsFingerprint is { } cert)
                    {
                        writer.WriteString("tlsFingerprint", cert);
                    }
                }
            });
        }

        if (Auth(request, RemoteDeviceScopes.Manage, out var forbidden) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = forbidden;
        if (segments.Count == 2 && method == "GET")
        {
            var devices = await store.ListDevicesAsync(request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.List(200, writer =>
            {
                foreach (var device in devices)
                {
                    WriteDevice(writer, device);
                }
            });
        }

        if (segments.Count == 3 && method == "DELETE")
        {
            var id = segments[2];
            var existing = await store.GetDeviceAsync(id, request.CancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return RemoteJson.NotFound($"Device not found: {id}");
            }

            var revoked = await store.RevokeAsync(id, DateTimeOffset.UtcNow, request.CancellationToken).ConfigureAwait(false);
            return revoked
                ? RemoteJson.Data(200, writer =>
                {
                    writer.WriteString("id", id);
                    writer.WriteBoolean("revoked", true);
                })
                : RemoteJson.NotFound($"Device not found: {id}");
        }

        if (segments.Count == 3 && method == "PATCH")
        {
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                if (!TryReadScopes(document!.RootElement, required: true, out var scopes, out var scopeError))
                {
                    return RemoteJson.Invalid(scopeError);
                }

                var id = segments[2];
                var updated = await store.SetScopesAsync(id, scopes, request.CancellationToken).ConfigureAwait(false);
                if (!updated)
                {
                    return RemoteJson.NotFound($"Device not found: {id}");
                }

                var device = await store.GetDeviceAsync(id, request.CancellationToken).ConfigureAwait(false);
                return device is null ? RemoteJson.NotFound() : RemoteJson.Data(200, writer => WriteDevice(writer, device));
            }
        }

        if (segments.Count == 4 && method == "POST" && segments[3] == "push")
        {
            return await RegisterDevicePushAsync(request, segments[2]).ConfigureAwait(false);
        }

        return RemoteJson.NotFound();
    }

    private static void WriteDevice(Utf8JsonWriter writer, RemoteDevice device)
    {
        writer.WriteStartObject();
        writer.WriteString("id", device.Id);
        writer.WriteString("name", device.Name);
        WriteScopes(writer, device.Scopes);
        writer.WriteNumber("createdAt", Ms(device.CreatedAt));
        if (device.LastSeenAt is { } seen)
        {
            writer.WriteNumber("lastSeenAt", Ms(seen));
        }

        if (device.RevokedAt is { } revoked)
        {
            writer.WriteNumber("revokedAt", Ms(revoked));
        }

        writer.WriteBoolean("active", device.IsActive);
        if (device.PushToken is { } token)
        {
            writer.WriteBoolean("pushRegistered", true);
            writer.WriteString("pushPlatform", device.PushPlatform ?? string.Empty);
            _ = token;
        }
        else
        {
            writer.WriteBoolean("pushRegistered", false);
        }

        if (device.MutedUntil is { } muted)
        {
            writer.WriteNumber("mutedUntil", Ms(muted));
        }

        writer.WriteEndObject();
    }

    private RemoteHttpResponse? Auth(RemoteApiRequest request, RemoteDeviceScopes required, out RemoteHttpResponse? denied)
    {
        denied = null;
        if (request.Principal.Allows(required))
        {
            return null;
        }

        denied = RemoteJson.Forbidden($"This endpoint requires the '{required}' device scope.");
        return denied;
    }

    private async Task<RemoteHttpResponse> RoutePushAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        if (request.Method != "POST" || segments.Count != 3 || segments[2] != "register")
        {
            return RemoteJson.NotFound();
        }

        if (Auth(request, RemoteDeviceScopes.Read, out _) is { } denied)
        {
            return denied;
        }

        if (request.Principal.IsLocalToken)
        {
            return RemoteJson.Invalid("Only a paired device can register a push token.");
        }

        return await RegisterDevicePushAsync(request, request.Principal.Id).ConfigureAwait(false);
    }

    private async Task<RemoteHttpResponse> RegisterDevicePushAsync(RemoteApiRequest request, string deviceId)
    {
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        using (document)
        {
            var root = document!.RootElement;
            if (!root.TryGetProperty("token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(tokenElement.GetString()))
            {
                return RemoteJson.Invalid("'token' must be a non-empty push token string.");
            }

            var platform = root.TryGetProperty("platform", out var platformElement) && platformElement.ValueKind == JsonValueKind.String
                ? platformElement.GetString()
                : null;
            DateTimeOffset? mutedUntil = null;
            if (root.TryGetProperty("mutedUntil", out var muteElement) && muteElement.ValueKind == JsonValueKind.Number && muteElement.TryGetInt64(out var muteMs))
            {
                mutedUntil = DateTimeOffset.FromUnixTimeMilliseconds(muteMs);
            }

            var updated = await store.SetPushAsync(deviceId, tokenElement.GetString()!.Trim(), platform, mutedUntil, request.CancellationToken).ConfigureAwait(false);
            return updated
                ? RemoteJson.Data(200, writer =>
                {
                    writer.WriteString("deviceId", deviceId);
                    writer.WriteBoolean("registered", true);
                })
                : RemoteJson.NotFound($"Device not found: {deviceId}");
        }
    }

    private async Task<RemoteHttpResponse> RouteNotificationsAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var segments = request.Segments;
        var method = request.Method;
        if (segments.Count == 2 && method == "GET")
        {
            var limit = request.QueryInt("limit", 50, 1, 200);
            var unreadOnly = string.Equals(request.QueryValue("unread"), "true", StringComparison.OrdinalIgnoreCase);
            var rows = await store.ListNotificationsAsync(limit, unreadOnly, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.List(200, writer =>
            {
                foreach (var row in rows)
                {
                    WriteNotification(writer, row);
                }
            });
        }

        if (segments.Count == 3 && method == "POST" && segments[2] == "read-all")
        {
            var count = await store.MarkAllReadAsync(DateTimeOffset.UtcNow, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.Data(200, writer => writer.WriteNumber("count", count));
        }

        if (segments.Count == 4 && method == "POST" && segments[3] == "read"
            && long.TryParse(segments[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var marked = await store.MarkReadAsync(id, DateTimeOffset.UtcNow, request.CancellationToken).ConfigureAwait(false);
            return marked
                ? RemoteJson.Data(200, writer =>
                {
                    writer.WriteNumber("id", id);
                    writer.WriteBoolean("read", true);
                })
                : RemoteJson.NotFound($"Notification not found: {id}");
        }

        return RemoteJson.NotFound();
    }

    private static void WriteNotification(Utf8JsonWriter writer, RemoteNotification row)
    {
        writer.WriteStartObject();
        writer.WriteNumber("id", row.Id);
        if (row.SessionId is not null)
        {
            writer.WriteString("sessionID", row.SessionId);
        }

        writer.WriteString("kind", row.Kind);
        writer.WriteString("title", row.Title);
        writer.WriteString("body", row.Body);
        writer.WriteNumber("createdAt", Ms(row.CreatedAt));
        if (row.ReadAt is { } read)
        {
            writer.WriteNumber("readAt", Ms(read));
        }

        if (row.DedupeKey is not null)
        {
            writer.WriteString("dedupeKey", row.DedupeKey);
        }

        writer.WriteEndObject();
    }

    // ---------------------------------------------------------------- SSE events (#13/#17)

    private RemoteHttpResponse Events(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        long? after = null;
        if (long.TryParse(request.QueryValue("after") ?? request.QueryValue("since"), NumberStyles.None, CultureInfo.InvariantCulture, out var querySeq))
        {
            after = querySeq;
        }
        else if (long.TryParse(request.HeaderValue("Last-Event-ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var headerSeq))
        {
            after = headerSeq;
        }

        return new RemoteHttpResponse(
            200,
            [],
            "text/event-stream; charset=utf-8",
            new Dictionary<string, string>
            {
                ["Cache-Control"] = "no-cache",
                ["X-Accel-Buffering"] = "no",
            },
            async (stream, ct) =>
            {
                var subscription = hub.Subscribe(after);
                using var registration = subscription.Registration;
                try
                {
                    var hello = System.Text.Encoding.UTF8.GetBytes(": connected\n\n");
                    await stream.WriteAsync(hello, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    if (subscription.NeedsResync)
                    {
                        await stream.WriteAsync(ApiEventHub.FormatSseResync(hub.LatestSeq), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }

                    foreach (var item in subscription.Backlog)
                    {
                        await stream.WriteAsync(ApiEventHub.FormatSse(item), ct).ConfigureAwait(false);
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    await foreach (var item in subscription.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        await stream.WriteAsync(ApiEventHub.FormatSse(item), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (IOException)
                {
                    // The client closed the SSE stream.
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    subscription.Registration.Dispose();
                }
            });
    }

    // ---------------------------------------------------------------- media (#27)

    private async Task<RemoteHttpResponse> RouteMediaAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        if (segments.Count == 2 && method == "POST")
        {
            if (Auth(request, RemoteDeviceScopes.Chat, out var deniedChat) is { } unauthorizedChat)
            {
                return unauthorizedChat;
            }

            _ = deniedChat;
            if (request.Body.Length == 0)
            {
                return RemoteJson.Invalid("The upload body is empty.");
            }

            var sessionId = request.QueryValue("sessionId");
            if (sessionId is not null)
            {
                if (sessionId.Length == 0)
                {
                    return RemoteJson.Invalid("'sessionId' must not be blank.");
                }

                if (await store.GetSessionAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
                {
                    return RemoteJson.SessionNotFound(sessionId);
                }
            }

            var fileName = request.HeaderValue("X-Forge-Filename") ?? request.QueryValue("name");
            var contentType = request.HeaderValue("Content-Type") ?? "application/octet-stream";
            var blob = await media.SaveAsync(sessionId, fileName, contentType, request.Body, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.Data(200, writer => RemoteMediaService.WriteBlob(writer, blob));
        }

        if (segments.Count == 3 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
            {
                return unauthorized;
            }

            _ = denied;
            var id = segments[2];
            var found = await media.FindFileAsync(id, request.CancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return RemoteJson.NotFound($"Media not found: {id}");
            }

            var (blob, path) = found.Value;
            return new RemoteHttpResponse(
                200,
                [],
                blob.ContentType,
                new Dictionary<string, string>
                {
                    ["Content-Length"] = blob.SizeBytes.ToString(CultureInfo.InvariantCulture),
                    ["Content-Disposition"] = "inline; filename=\"" + blob.FileName.Replace("\"", string.Empty, StringComparison.Ordinal) + "\"",
                    ["X-Content-Type-Options"] = "nosniff",
                    ["Cache-Control"] = "private, max-age=3600",
                },
                async (stream, ct) =>
                {
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                    await file.CopyToAsync(stream, ct).ConfigureAwait(false);
                });
        }

        if (segments.Count == 3 && method == "DELETE")
        {
            if (Auth(request, RemoteDeviceScopes.Manage, out var deniedManage) is { } unauthorizedManage)
            {
                return unauthorizedManage;
            }

            _ = deniedManage;
            var id = segments[2];
            var deleted = await media.DeleteAsync(id, request.CancellationToken).ConfigureAwait(false);
            return deleted
                ? RemoteJson.Data(200, writer => writer.WriteBoolean("deleted", true))
                : RemoteJson.NotFound($"Media not found: {id}");
        }

        return RemoteJson.NotFound();
    }

    // ---------------------------------------------------------------- generic typed forms (#28)

    private async Task<RemoteHttpResponse> RouteFormsAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        if (segments.Count == 2 && method == "POST")
        {
            if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
            {
                return unauthorized;
            }

            _ = denied;
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                if (!root.TryGetProperty("fields", out var fields))
                {
                    return RemoteJson.Invalid("'fields' is required.");
                }

                if (!TypedForms.TryValidateSchema(fields, out var schemaJson, out var schemaError))
                {
                    return RemoteJson.Invalid(schemaError);
                }

                var title = root.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
                    ? titleElement.GetString()?.Trim() ?? string.Empty
                    : string.Empty;
                if (title.Length == 0 || title.Length > 200)
                {
                    return RemoteJson.Invalid("'title' must be a non-empty string of at most 200 characters.");
                }

                string? sessionId = null;
                if (root.TryGetProperty("sessionId", out var sessionElement) && sessionElement.ValueKind is not JsonValueKind.Null)
                {
                    if (sessionElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sessionElement.GetString()))
                    {
                        return RemoteJson.Invalid("'sessionId' must be a non-empty string.");
                    }

                    sessionId = sessionElement.GetString()!.Trim();
                    if (await store.GetSessionAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
                    {
                        return RemoteJson.SessionNotFound(sessionId);
                    }
                }

                var now = DateTimeOffset.UtcNow;
                var record = await store.AddAsync(
                    new TypedFormRecord(Guid.NewGuid().ToString("n"), sessionId, title, schemaJson, null, TypedForms.StatusPending, now, now),
                    request.CancellationToken).ConfigureAwait(false);
                return RemoteJson.Data(200, writer => TypedForms.WriteForm(writer, record));
            }
        }

        if (segments.Count == 2 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var deniedRead) is { } unauthorizedRead)
            {
                return unauthorizedRead;
            }

            _ = deniedRead;
            var rows = await store.ListFormsAsync(request.QueryValue("sessionId"), request.QueryValue("status"), request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.List(200, writer =>
            {
                foreach (var row in rows)
                {
                    TypedForms.WriteForm(writer, row);
                }
            });
        }

        if (segments.Count == 3 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var deniedGet) is { } unauthorizedGet)
            {
                return unauthorizedGet;
            }

            _ = deniedGet;
            var record = await store.GetFormAsync(segments[2], request.CancellationToken).ConfigureAwait(false);
            return record is null ? RemoteJson.NotFound($"Form not found: {segments[2]}") : RemoteJson.Data(200, writer => TypedForms.WriteForm(writer, record));
        }

        if (segments.Count == 4 && method == "POST" && segments[3] == "cancel")
        {
            if (Auth(request, RemoteDeviceScopes.Chat, out var deniedCancel) is { } unauthorizedCancel)
            {
                return unauthorizedCancel;
            }

            _ = deniedCancel;
            var id = segments[2];
            var form = await store.GetFormAsync(id, request.CancellationToken).ConfigureAwait(false);
            if (form is null)
            {
                return RemoteJson.NotFound($"Form not found: {id}");
            }

            var now = DateTimeOffset.UtcNow;
            var completed = await store.CompleteFormAsync(id, TypedForms.StatusCancelled, null, now, now, request.CancellationToken).ConfigureAwait(false);
            if (!completed)
            {
                return RemoteJson.Conflict(id, "Form is not pending.");
            }

            var updated = await store.GetFormAsync(id, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.Data(200, writer => TypedForms.WriteForm(writer, updated ?? form));
        }

        if (segments.Count == 4 && method == "POST" && segments[3] == "reply")
        {
            if (Auth(request, RemoteDeviceScopes.Chat, out var deniedReply) is { } unauthorizedReply)
            {
                return unauthorizedReply;
            }

            _ = deniedReply;
            var id = segments[2];
            var form = await store.GetFormAsync(id, request.CancellationToken).ConfigureAwait(false);
            if (form is null)
            {
                return RemoteJson.NotFound($"Form not found: {id}");
            }

            if (!string.Equals(form.Status, TypedForms.StatusPending, StringComparison.Ordinal))
            {
                return RemoteJson.Conflict(id, "Form is not pending.");
            }

            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                if (!root.TryGetProperty("values", out var values))
                {
                    return RemoteJson.Invalid("'values' must be an object of field values.");
                }

                if (!TypedForms.TryValidateValues(form.SchemaJson, values, out var responseJson, out var validationError))
                {
                    return RemoteJson.Invalid(validationError);
                }

                var now = DateTimeOffset.UtcNow;
                var completed = await store.CompleteFormAsync(id, TypedForms.StatusAnswered, responseJson, now, null, request.CancellationToken).ConfigureAwait(false);
                if (!completed)
                {
                    return RemoteJson.Conflict(id, "Form is not pending.");
                }

                var updated = await store.GetFormAsync(id, request.CancellationToken).ConfigureAwait(false);
                return RemoteJson.Data(200, writer => TypedForms.WriteForm(writer, updated ?? form));
            }
        }

        return RemoteJson.NotFound();
    }

    // ---------------------------------------------------------------- approvals / questions (#21/#22)

    private async Task<RemoteHttpResponse> RouteApprovalsAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        var sessionFilter = request.QueryValue("sessionId");
        if (segments.Count == 2 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
            {
                return unauthorized;
            }

            _ = denied;
            var cards = await viewModel.RemoteListApprovalsAsync(sessionFilter, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.List(200, writer =>
            {
                foreach (var card in cards)
                {
                    WritePendingApproval(writer, card);
                }
            });
        }

        if (segments.Count == 3 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var deniedGet) is { } unauthorizedGet)
            {
                return unauthorizedGet;
            }

            _ = deniedGet;
            var cards = await viewModel.RemoteListApprovalsAsync(sessionFilter, request.CancellationToken).ConfigureAwait(false);
            var card = cards.FirstOrDefault(item => string.Equals(item.Id, segments[2], StringComparison.Ordinal));
            return card is null ? RemoteJson.NotFound($"Approval card not found: {segments[2]}") : RemoteJson.Data(200, writer => WritePendingApproval(writer, card));
        }

        if (segments.Count == 4 && method == "POST" && segments[3] == "reply")
        {
            if (Auth(request, RemoteDeviceScopes.Approve, out var deniedApprove) is { } unauthorizedApprove)
            {
                return unauthorizedApprove;
            }

            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                var decision = root.TryGetProperty("decision", out var decisionElement) && decisionElement.ValueKind == JsonValueKind.String
                    ? decisionElement.GetString()
                    : null;
                var (found, applied, resultError) = await viewModel.RemoteDecideApprovalAsync(segments[2], decision, null, request.CancellationToken)
                    .ConfigureAwait(false);
                return ApprovalReplyResponse(segments[2], found, applied, resultError, decision);
            }
        }

        return RemoteJson.NotFound();
    }

    private static RemoteHttpResponse ApprovalReplyResponse(string id, bool found, bool applied, string? error, string? decision)
    {
        if (!found)
        {
            return RemoteJson.NotFound($"Approval card not found: {id}");
        }

        if (!applied)
        {
            return error is not null && error.Contains("decision", StringComparison.OrdinalIgnoreCase)
                ? RemoteJson.Invalid(error)
                : RemoteJson.Conflict(id, error ?? "The approval could not be resolved.");
        }

        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", id);
            writer.WriteString("decision", decision ?? "once");
            writer.WriteBoolean("resolved", true);
        });
    }

    private static void WritePendingApproval(Utf8JsonWriter writer, RemotePendingApproval card)
    {
        writer.WriteStartObject();
        writer.WriteString("id", card.Id);
        writer.WriteString("sessionID", card.SessionId);
        writer.WriteString("sessionTitle", card.SessionTitle);
        writer.WriteString("kind", card.Kind);
        writer.WriteNumber("createdAt", Ms(card.CreatedAt));
        writer.WriteString("title", card.Title);
        if (card.ToolName is not null)
        {
            writer.WriteString("toolName", card.ToolName);
        }

        if (card.SideEffect is not null)
        {
            writer.WriteString("sideEffect", card.SideEffect);
        }

        if (card.WorkingDirectory is not null)
        {
            writer.WriteString("workingDirectory", card.WorkingDirectory);
        }

        if (card.ArgumentsJson is not null)
        {
            writer.WriteString("arguments", card.ArgumentsJson);
        }

        writer.WriteBoolean("outsideWorkspace", card.OutsideWorkspace);
        if (card.Directories.Count > 0)
        {
            writer.WriteStartArray("directories");
            foreach (var directory in card.Directories)
            {
                writer.WriteStringValue(directory);
            }

            writer.WriteEndArray();
        }

        writer.WriteBoolean("canAllowDirectories", card.CanAllowDirectories);
        if (card.PluginId is not null)
        {
            writer.WriteString("pluginId", card.PluginId);
        }

        writer.WriteEndObject();
    }

    private async Task<RemoteHttpResponse> RouteQuestionsAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        var sessionFilter = request.QueryValue("sessionId");
        if (segments.Count == 2 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
            {
                return unauthorized;
            }

            _ = denied;
            var cards = await viewModel.RemoteListQuestionsAsync(sessionFilter, request.CancellationToken).ConfigureAwait(false);
            return RemoteJson.List(200, writer =>
            {
                foreach (var card in cards)
                {
                    WritePendingQuestion(writer, card);
                }
            });
        }

        if (segments.Count == 3 && method == "GET")
        {
            if (Auth(request, RemoteDeviceScopes.Read, out var deniedGet) is { } unauthorizedGet)
            {
                return unauthorizedGet;
            }

            _ = deniedGet;
            var cards = await viewModel.RemoteListQuestionsAsync(sessionFilter, request.CancellationToken).ConfigureAwait(false);
            var card = cards.FirstOrDefault(item => string.Equals(item.Id, segments[2], StringComparison.Ordinal));
            return card is null ? RemoteJson.NotFound($"Question card not found: {segments[2]}") : RemoteJson.Data(200, writer => WritePendingQuestion(writer, card));
        }

        if (segments.Count == 4 && method == "POST" && (segments[3] == "reply" || segments[3] == "cancel"))
        {
            if (Auth(request, RemoteDeviceScopes.Approve, out var deniedApprove) is { } unauthorizedApprove)
            {
                return unauthorizedApprove;
            }

            string? outcome = segments[3] == "cancel" ? "cancelled" : null;
            List<UserQuestionAnswer>? answers = null;
            if (segments[3] == "reply")
            {
                if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
                {
                    return RemoteJson.Invalid(error);
                }

                using (document)
                {
                    var root = document!.RootElement;
                    if (root.TryGetProperty("outcome", out var outcomeElement) && outcomeElement.ValueKind == JsonValueKind.String)
                    {
                        outcome = outcomeElement.GetString();
                    }

                    if (!TryReadAnswers(root, out answers, out var answerError))
                    {
                        return RemoteJson.Invalid(answerError);
                    }
                }
            }

            var (found, applied, resultError) = await viewModel
                .RemoteReplyQuestionAsync(segments[2], outcome, answers, null, request.CancellationToken)
                .ConfigureAwait(false);
            if (!found)
            {
                return RemoteJson.NotFound($"Question card not found: {segments[2]}");
            }

            if (!applied)
            {
                return RemoteJson.Conflict(segments[2], resultError ?? "The question could not be resolved.");
            }

            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("id", segments[2]);
                writer.WriteString("outcome", outcome ?? "answered");
                writer.WriteBoolean("resolved", true);
            });
        }

        return RemoteJson.NotFound();
    }

    private static bool TryReadAnswers(JsonElement root, out List<UserQuestionAnswer>? answers, out string error)
    {
        answers = null;
        error = string.Empty;
        if (!root.TryGetProperty("answers", out var array))
        {
            return true;
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            error = "'answers' must be an array.";
            return false;
        }

        var list = new List<UserQuestionAnswer>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                error = "Every answer must be an object.";
                return false;
            }

            if (!element.TryGetProperty("questionIndex", out var indexElement) || indexElement.ValueKind != JsonValueKind.Number || !indexElement.TryGetInt32(out var questionIndex))
            {
                error = "Every answer needs an integer 'questionIndex'.";
                return false;
            }

            if (!element.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
            {
                error = "Every answer needs a 'kind' string (option, custom, multi or discuss).";
                return false;
            }

            var kindText = (kindElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            UserQuestionAnswerKind kind;
            switch (kindText)
            {
                case "option":
                    kind = UserQuestionAnswerKind.Option;
                    break;
                case "custom":
                    kind = UserQuestionAnswerKind.Custom;
                    break;
                case "multi":
                    kind = UserQuestionAnswerKind.Multi;
                    break;
                case "discuss":
                    kind = UserQuestionAnswerKind.Discuss;
                    break;
                default:
                    error = "'kind' must be option, custom, multi or discuss.";
                    return false;
            }

            string? answer = null;
            if (element.TryGetProperty("answer", out var answerElement) && answerElement.ValueKind is not JsonValueKind.Null)
            {
                if (answerElement.ValueKind != JsonValueKind.String)
                {
                    error = "'answer' must be a string or null.";
                    return false;
                }

                answer = answerElement.GetString();
            }

            List<string>? selected = null;
            if (element.TryGetProperty("selected", out var selectedElement) && selectedElement.ValueKind is not JsonValueKind.Null)
            {
                if (selectedElement.ValueKind != JsonValueKind.Array)
                {
                    error = "'selected' must be an array of option labels.";
                    return false;
                }

                selected = [];
                foreach (var pick in selectedElement.EnumerateArray())
                {
                    if (pick.ValueKind != JsonValueKind.String)
                    {
                        error = "'selected' picks must be strings.";
                        return false;
                    }

                    selected.Add(pick.GetString()!);
                }
            }

            string? notes = null;
            if (element.TryGetProperty("notes", out var notesElement) && notesElement.ValueKind is not JsonValueKind.Null)
            {
                if (notesElement.ValueKind != JsonValueKind.String)
                {
                    error = "'notes' must be a string or null.";
                    return false;
                }

                notes = notesElement.GetString();
            }

            UserQuestionDiscussReason? reason = null;
            if (element.TryGetProperty("reason", out var reasonElement) && reasonElement.ValueKind is not JsonValueKind.Null)
            {
                if (reasonElement.ValueKind != JsonValueKind.String)
                {
                    error = "'reason' must be a string.";
                    return false;
                }

                var reasonText = (reasonElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                reason = reasonText switch
                {
                    "unclear" => UserQuestionDiscussReason.Unclear,
                    "irrelevant" => UserQuestionDiscussReason.Irrelevant,
                    "context" => UserQuestionDiscussReason.Context,
                    _ => null,
                };
                if (reason is null)
                {
                    error = "'reason' must be unclear, irrelevant or context.";
                    return false;
                }
            }

            var question = element.TryGetProperty("question", out var questionElement) && questionElement.ValueKind == JsonValueKind.String
                ? questionElement.GetString() ?? string.Empty
                : string.Empty;
            list.Add(new UserQuestionAnswer(questionIndex, question, kind, answer, selected, notes, Reason: reason));
        }

        answers = list;
        return true;
    }

    private static void WritePendingQuestion(Utf8JsonWriter writer, RemotePendingQuestion card)
    {
        writer.WriteStartObject();
        writer.WriteString("id", card.Id);
        writer.WriteString("sessionID", card.SessionId);
        writer.WriteString("sessionTitle", card.SessionTitle);
        writer.WriteString("agentName", card.AgentName);
        writer.WriteNumber("createdAt", Ms(card.CreatedAt));
        writer.WriteBoolean("waiting", card.Waiting);
        writer.WriteStartArray("questions");
        foreach (var field in card.Questions)
        {
            writer.WriteStartObject();
            writer.WriteNumber("index", field.Index);
            writer.WriteString("header", field.Header);
            writer.WriteString("question", field.Question);
            WriteOptionalString(writer, "preview", field.Preview);
            WriteOptionalString(writer, "previewFile", field.PreviewFile);
            WriteOptionalString(writer, "previewBefore", field.PreviewBefore);
            writer.WriteBoolean("multiSelect", field.MultiSelect);
            writer.WriteStartArray("options");
            foreach (var option in field.Options)
            {
                writer.WriteStartObject();
                writer.WriteString("label", option.Label);
                writer.WriteString("description", option.Description);
                WriteOptionalString(writer, "preview", option.Preview);
                WriteOptionalString(writer, "previewFile", option.PreviewFile);
                WriteOptionalString(writer, "previewBefore", option.PreviewBefore);
                WriteOptionalString(writer, "recommendedReason", option.RecommendedReason);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();

        static void WriteOptionalString(Utf8JsonWriter target, string name, string? value)
        {
            if (value is not null)
            {
                target.WriteString(name, value);
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        try
        {
            viewModel.DetachRemoteBridge(hub);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"remote bridge detach failed: {exception.Message}");
        }

        _ = push.DisposeAsync().AsTask();
    }
}
