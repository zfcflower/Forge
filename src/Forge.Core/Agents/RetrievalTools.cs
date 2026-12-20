using System.Text.Json;

namespace Forge.Core.Agents;

internal static class JsonArguments
{
    public static long Integer(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
            ? element.GetInt64()
            : fallback;

    public static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    /// <summary>
    /// An optional string that is absent when it is blank. Every schema names a default for these ("omit to start fresh",
    /// "default appends"), and a model that fills an unused optional field with <c>""</c> instead of omitting it is asking
    /// for that default - handing the blank on made the tool answer "no sub-agent with id ''" instead.
    /// </summary>
    public static string? OptionalText(JsonElement root, string name) =>
        OptionalString(root, name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
