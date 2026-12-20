using System.Text;
using System.Text.Json;

namespace Forge.Abstractions;

/// <summary>
/// One tool's declared argument surface, read once from the tool's own input schema: the argument names it declares and the
/// refusal for an argument it does not. One rule from one place, so every built-in tool answers a misspelled optional
/// parameter with the same sentence instead of running on with the default the caller meant to replace - the argument a tool
/// silently ignores is the one that changes what the answer means, not the one that fails.
/// <para>
/// Build it once per tool instance (the schemas are constants, so the answer never changes) and keep it: a check then costs one
/// pass over the call's own argument names, compared as UTF-8 without materializing a string for any of them and without
/// allocating.</para>
/// </summary>
public sealed class ToolArguments
{
    private static readonly ToolArguments Empty = new([]);

    private readonly string[] names;
    private readonly byte[][] utf8Names;

    private ToolArguments(string[] names)
    {
        this.names = names;
        utf8Names = new byte[names.Length][];
        for (var index = 0; index < names.Length; index++)
        {
            utf8Names[index] = Encoding.UTF8.GetBytes(names[index]);
        }
    }

    /// <summary>
    /// The arguments <paramref name="inputSchemaJson"/> declares, in schema order; none for a schema that declares no
    /// properties (a tool taking no arguments).
    /// </summary>
    public static ToolArguments FromSchema(string inputSchemaJson)
    {
        if (string.IsNullOrWhiteSpace(inputSchemaJson))
        {
            return Empty;
        }

        using var document = JsonDocument.Parse(inputSchemaJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return Empty;
        }

        var declared = new List<string>();
        foreach (var property in properties.EnumerateObject())
        {
            declared.Add(property.Name);
        }

        return new ToolArguments([.. declared]);
    }

    /// <summary>
    /// The refusal for the first argument <paramref name="arguments"/> carries that this schema does not declare, or null
    /// when every argument is declared (or the arguments are not a JSON object, which is the caller's own check).
    /// </summary>
    public string? UnknownProperty(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in arguments.EnumerateObject())
        {
            if (!IsDeclared(property))
            {
                return names.Length == 0
                    ? $"Unknown property '{property.Name}'; this tool takes no arguments."
                    : $"Unknown property '{property.Name}'; allowed properties: {string.Join(", ", names)}.";
            }
        }

        return null;
    }

    private bool IsDeclared(JsonProperty property)
    {
        foreach (var declared in utf8Names)
        {
            if (property.NameEquals(declared))
            {
                return true;
            }
        }

        return false;
    }
}
