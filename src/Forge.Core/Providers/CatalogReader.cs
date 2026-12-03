using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// The forward-only reading both catalog readers share (<see cref="ModelCatalogParser"/> for the upstream payload,
/// <see cref="ModelCatalogJson"/> for the cache). Both read straight off a <see cref="Utf8JsonReader"/>: a document tree of
/// the 6 MB upstream payload cost several times its size in metadata tables, all of it garbage the moment the models were
/// copied out (<c>tools/Forge.Bench -- catalog.</c>). Every helper leaves the reader on the last token of the value it read.
/// </summary>
internal static class CatalogReader
{
    public static readonly JsonReaderOptions Options = new() { MaxDepth = 32 };

    /// <summary>Moves onto the document's root value, failing on an empty document.</summary>
    public static void Root(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("The document is empty.");
        }
    }

    /// <summary>Checks that nothing but whitespace follows the root value the reader has just finished.</summary>
    public static void End(ref Utf8JsonReader reader)
    {
        if (reader.Read())
        {
            throw new JsonException("The document goes on after its root value.");
        }
    }

    /// <summary>Moves onto the value of the property the reader is on, failing on a truncated document.</summary>
    public static void Value(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("The document ends inside a property.");
        }
    }

    /// <summary>
    /// Moves to the next property of the object the reader is inside: true on its name, false on the object's end.
    /// </summary>
    public static bool NextProperty(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("The document ends inside an object.");
        }

        return reader.TokenType == JsonTokenType.PropertyName;
    }

    /// <summary>Moves to the next item of the array the reader is inside: false on the array's end.</summary>
    public static bool NextItem(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("The document ends inside an array.");
        }

        return reader.TokenType != JsonTokenType.EndArray;
    }

    /// <summary>A positive whole number, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static int? Positive(ref Utf8JsonReader reader)
    {
        var number = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value) && value > 0 ? value : (int?)null;
        reader.Skip();
        return number;
    }

    /// <summary>A number that is not negative, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static double? NonNegative(ref Utf8JsonReader reader)
    {
        var number = reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value) && value >= 0 ? value : (double?)null;
        reader.Skip();
        return number;
    }

    /// <summary><c>true</c>/<c>false</c>, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static bool? Flag(ref Utf8JsonReader reader)
    {
        var flag = reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            _ => (bool?)null,
        };
        reader.Skip();
        return flag;
    }

    /// <summary>The input kinds an array of names lists; <c>null</c> when it names none this build knows, or is no array.</summary>
    public static ModelInputs? Inputs(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        var inputs = ModelInputs.None;
        while (NextItem(ref reader))
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                inputs |= reader.ValueTextEquals("text") ? ModelInputs.Text
                    : reader.ValueTextEquals("image") ? ModelInputs.Image
                    : reader.ValueTextEquals("pdf") ? ModelInputs.Pdf
                    : reader.ValueTextEquals("audio") ? ModelInputs.Audio
                    : reader.ValueTextEquals("video") ? ModelInputs.Video
                    : ModelInputs.None;
            }
            else
            {
                reader.Skip();
            }
        }

        return inputs == ModelInputs.None ? null : inputs;
    }

    /// <summary>
    /// The reasoning steps an array of names lists, as a set of bits (bit <c>n</c> is <see cref="ThinkingEffort"/> <c>n</c>;
    /// "none" and "off" are the same step). Names this build does not know are ignored.
    /// </summary>
    public static int Efforts(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return 0;
        }

        var steps = 0;
        while (NextItem(ref reader))
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                reader.Skip();
                continue;
            }

            ThinkingEffort? step = reader.ValueTextEquals("off") || reader.ValueTextEquals("none") ? ThinkingEffort.Off
                : reader.ValueTextEquals("minimal") ? ThinkingEffort.Minimal
                : reader.ValueTextEquals("low") ? ThinkingEffort.Low
                : reader.ValueTextEquals("medium") ? ThinkingEffort.Medium
                : reader.ValueTextEquals("high") ? ThinkingEffort.High
                : reader.ValueTextEquals("xhigh") ? ThinkingEffort.XHigh
                : reader.ValueTextEquals("max") ? ThinkingEffort.Max
                : null;
            if (step is { } known)
            {
                steps |= 1 << (int)known;
            }
        }

        return steps;
    }

    /// <summary>
    /// The steps a set of bits names, in the dial's order. One shared list per distinct set: thousands of models name the
    /// same few, and the lists are never written to.
    /// </summary>
    public static IReadOnlyList<ThinkingEffort> Steps(int steps)
    {
        var lists = StepLists;
        if (lists[steps] is { } known)
        {
            return known;
        }

        var list = new List<ThinkingEffort>();
        for (var step = ThinkingEffort.Off; step <= ThinkingEffort.Max; step++)
        {
            if ((steps & (1 << (int)step)) != 0)
            {
                list.Add(step);
            }
        }

        return lists[steps] = list.ToArray();
    }

    private static readonly IReadOnlyList<ThinkingEffort>?[] StepLists = new IReadOnlyList<ThinkingEffort>?[1 << ((int)ThinkingEffort.Max + 1)];
}
