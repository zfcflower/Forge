using System.Text.Json;

namespace Forge.Acp.Protocol;

/// <summary>
/// Reads the parts of ACP messages that this client leaves as JSON: a field a newer agent adds is not an error, and a
/// shape that does not match reads as missing instead of throwing on the reading thread.
/// </summary>
internal static class AcpJson
{
    public static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static string? GetString(JsonElement element, ReadOnlySpan<byte> utf8Name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(utf8Name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static double? GetDouble(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
            ? number
            : null;

    public static ulong? GetUInt64(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetUInt64(out var number)
            ? number
            : null;

    public static ulong? GetUInt64(JsonElement element, ReadOnlySpan<byte> utf8Name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(utf8Name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetUInt64(out var number)
            ? number
            : null;

    public static bool GetBoolean(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    public static bool TryGetObject(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var found) || found.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        value = found;
        return true;
    }

    public static bool TryGetObject(JsonElement element, ReadOnlySpan<byte> utf8Name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(utf8Name, out var found) || found.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        value = found;
        return true;
    }

    public static bool TryGetArray(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var found) || found.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        value = found;
        return true;
    }

    public static bool TryGetArray(JsonElement element, ReadOnlySpan<byte> utf8Name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(utf8Name, out var found) || found.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        value = found;
        return true;
    }

    /// <summary>The raw JSON of a property (an object or array), or null when it is missing or a scalar.</summary>
    public static string? GetRawStructured(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? value.GetRawText()
            : null;

    public static string? GetRawStructured(JsonElement element, ReadOnlySpan<byte> utf8Name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(utf8Name, out var value)
        && value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? value.GetRawText()
            : null;

    /// <summary>Whether a property is present and not JSON null.</summary>
    public static bool Has(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind != JsonValueKind.Null;
}
