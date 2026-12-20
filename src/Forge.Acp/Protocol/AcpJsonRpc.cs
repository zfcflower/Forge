using System.Text.Json;

namespace Forge.Acp.Protocol;

/// <summary>
/// One JSON-RPC id as the wire carries it: an integer for every request this client sends, and either an integer or a
/// string for the requests an agent sends (agents differ in which they use). The response has to echo the shape the
/// request used, so both forms are kept.
/// </summary>
internal readonly struct AcpRequestId(long number, string? text)
{
    /// <summary>The id of a request this client sent, and of a response to one.</summary>
    public long Number { get; } = number;

    /// <summary>The id of a request the agent sent as a string, or null for a numeric id.</summary>
    public string? Text { get; } = text;

    public static AcpRequestId FromNumber(long number) => new(number, null);

    public static AcpRequestId FromText(string text) => new(0, text);

    /// <summary>Reads an id property: a number or a string. Anything else is not an id this protocol knows.</summary>
    public static bool TryRead(JsonElement element, out AcpRequestId id)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number))
        {
            id = FromNumber(number);
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            id = FromText(element.GetString() ?? string.Empty);
            return true;
        }

        id = default;
        return false;
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        if (Text is null)
        {
            writer.WriteNumberValue(Number);
            return;
        }

        writer.WriteStringValue(Text);
    }
}

/// <summary>One notification or request the agent sent. <paramref name="Params"/> is only valid during the call that
/// receives it (the transport clones it before handing it over).</summary>
/// <param name="Method">The JSON-RPC method, such as <c>session/update</c>.</param>
/// <param name="Params">Its params object, or an undefined element when it has none.</param>
/// <param name="RequestId">The id to answer when the message is a request; null for a notification.</param>
internal sealed record AcpServerMessage(string Method, JsonElement Params, AcpRequestId? RequestId);

/// <summary>A JSON-RPC error the agent answered a request with.</summary>
internal sealed class AcpJsonRpcException(int code, string message, JsonElement? error = null) : Exception(message)
{
    /// <summary>The JSON-RPC error code, such as <see cref="AcpErrorCodes.MethodNotFound"/>.</summary>
    public int Code { get; } = code;

    /// <summary>The raw <c>error</c> object, for the fields a message does not carry.</summary>
    public JsonElement? Error { get; } = error;
}

/// <summary>
/// The exception of a request the agent can no longer answer: its output ended (it exited) or the client was disposed.
/// It is an <see cref="IOException"/> so a provider failure already answers the turn instead of unwinding unhandled.
/// </summary>
public sealed class AcpConnectionClosedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// The exception of a request the agent refused because the user must sign in first (<see cref="AcpErrorCodes.AuthRequired"/>).
/// It is public so the App can report the sign-in methods without depending on the client's JSON-RPC error type.
/// </summary>
public sealed class AcpAuthenticationRequiredException(string message) : Exception(message);

/// <summary>The JSON-RPC codes this client reads; the full set lives in the ACP schema.</summary>
internal static class AcpErrorCodes
{
    /// <summary>The method does not exist or is not supported (<c>-32601</c>).</summary>
    public const int MethodNotFound = -32601;

    /// <summary>The parameters of the request are not valid (<c>-32602</c>).</summary>
    public const int InvalidParams = -32602;

    /// <summary>The agent requires the client to authenticate first (<c>-32000</c>).</summary>
    public const int AuthRequired = -32000;
}
