using System.Text;
using System.Text.Json;

namespace Forge.App.Remote;

/// <summary>An authenticated caller of the remote API: the local install token or one paired device.</summary>
internal sealed record RemotePrincipal(string Id, string Name, Forge.Abstractions.RemoteDeviceScopes Scopes, bool IsLocalToken)
{
    public bool Allows(Forge.Abstractions.RemoteDeviceScopes required) =>
        IsLocalToken || (Scopes & required) == required;
}

/// <summary>One parsed remote API request. <see cref="Body"/> is the complete request body.</summary>
internal sealed class RemoteApiRequest(
    string method,
    string path,
    IReadOnlyList<string> segments,
    IReadOnlyDictionary<string, string> query,
    IReadOnlyDictionary<string, string> headers,
    byte[] body,
    RemotePrincipal principal,
    string source,
    CancellationToken ct)
{
    public string Method { get; } = method;

    public string Path { get; } = path;

    public IReadOnlyList<string> Segments { get; } = segments;

    public IReadOnlyDictionary<string, string> Query { get; } = query;

    public IReadOnlyDictionary<string, string> Headers { get; } = headers;

    public byte[] Body { get; } = body;

    public RemotePrincipal Principal { get; } = principal;

    /// <summary>The peer address of the connection, used to throttle pairing guesses per client.</summary>
    public string Source { get; } = source;

    public CancellationToken CancellationToken { get; } = ct;

    public string? QueryValue(string name) => Query.TryGetValue(name, out var value) ? value : null;

    public string? HeaderValue(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public int QueryInt(string name, int fallback, int min, int max) =>
        int.TryParse(QueryValue(name), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
}

/// <summary>One reply written by the remote API. A streaming reply writes its own body after the headers.</summary>
internal sealed record RemoteHttpResponse(
    int Status,
    byte[] Body,
    string ContentType = "application/json; charset=utf-8",
    IReadOnlyDictionary<string, string>? Headers = null,
    Func<Stream, CancellationToken, Task>? StreamBody = null)
{
    public static RemoteHttpResponse Json(int status, string json) =>
        new(status, Encoding.UTF8.GetBytes(json));
}

/// <summary>Hand-written JSON replies of the remote API (Native AOT safe: no reflection serializers).</summary>
internal static class RemoteJson
{
    public static RemoteHttpResponse Data(int status, Action<Utf8JsonWriter> writeData)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("data");
            writeData(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(status, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    public static RemoteHttpResponse List(int status, Action<Utf8JsonWriter> writeArray, string? next = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("data");
            writeArray(writer);
            writer.WriteEndArray();
            if (next is not null)
            {
                writer.WriteString("next", next);
            }

            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(status, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    public static RemoteHttpResponse Error(int status, string tag, string message, Action<Utf8JsonWriter>? extra = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("_tag", tag);
            extra?.Invoke(writer);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(status, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)) is { } json
            ? json with { Headers = status == 401 ? new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" } : null }
            : throw new InvalidOperationException();
    }

    public static RemoteHttpResponse Invalid(string message) => Error(400, "InvalidRequestError", message);

    public static RemoteHttpResponse Unauthorized(string message) => Error(401, "UnauthorizedError", message);

    public static RemoteHttpResponse Forbidden(string message) => Error(403, "ForbiddenError", message);

    public static RemoteHttpResponse NotFound(string message = "Not found.") => Error(404, "NotFoundError", message);

    public static RemoteHttpResponse Conflict(string resource, string message) =>
        Error(409, "ConflictError", message, writer => writer.WriteString("resource", resource));

    public static RemoteHttpResponse ServiceUnavailable(string message) => Error(503, "ServiceUnavailableError", message);

    public static RemoteHttpResponse SessionNotFound(string sessionId) =>
        Error(404, "SessionNotFoundError", $"Session not found: {sessionId}", writer => writer.WriteString("sessionID", sessionId));

    public static bool TryParseJsonObject(byte[] body, out JsonDocument? document, out string error)
    {
        document = null;
        error = string.Empty;
        if (body.Length == 0)
        {
            document = JsonDocument.Parse("{}");
            return true;
        }

        try
        {
            var parsed = JsonDocument.Parse(body);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                parsed.Dispose();
                error = "The request body must be a JSON object.";
                return false;
            }

            document = parsed;
            return true;
        }
        catch (JsonException exception)
        {
            error = $"The request body is not valid JSON: {exception.Message}";
            return false;
        }
    }
}
