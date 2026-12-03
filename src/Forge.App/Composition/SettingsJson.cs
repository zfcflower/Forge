using System.Text.Json;

namespace Forge.App.Composition;

/// <summary>
/// The writer options every <c>settings.json</c> section is serialized with. One instance for the process: a fresh
/// <see cref="JsonSerializerOptions"/> per save builds its own converters and metadata cache for a single write, which is
/// the allocation this type exists to stop (the shape itself is unchanged — indented, so a hand edit stays readable).
/// </summary>
internal static class SettingsJson
{
    /// <summary>Indented and otherwise default: each section writes the property names it declares.</summary>
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
