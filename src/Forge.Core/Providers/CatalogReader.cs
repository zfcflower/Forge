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

    /// <summary>Skips the current value only when it is a container; primitive tokens are already at their final token.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static void SkipIfContainer(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }
    }

    /// <summary>A positive whole number, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static int? Positive(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt32(out var value) && value > 0 ? value : null;
        }

        SkipIfContainer(ref reader);
        return null;
    }

    /// <summary>A number that is not negative, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static double? NonNegative(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetDouble(out var value) && value >= 0 ? value : null;
        }

        SkipIfContainer(ref reader);
        return null;
    }

    /// <summary><c>true</c>/<c>false</c>, or <c>null</c> for anything else (the value is consumed either way).</summary>
    public static bool? Flag(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.True)
        {
            return true;
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            return false;
        }

        SkipIfContainer(ref reader);
        return null;
    }

    /// <summary>The input kinds an array of names lists; <c>null</c> when it names none this build knows, or is no array.</summary>
    public static ModelInputs? Inputs(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            SkipIfContainer(ref reader);
            return null;
        }

        var inputs = ModelInputs.None;
        while (NextItem(ref reader))
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                {
                    var span = reader.ValueSpan;
                    inputs |= span.Length switch
                    {
                        3 => span.SequenceEqual("pdf"u8) ? ModelInputs.Pdf : ModelInputs.None,
                        4 => span.SequenceEqual("text"u8) ? ModelInputs.Text : ModelInputs.None,
                        5 => span[0] switch
                        {
                            (byte)'i' => span.SequenceEqual("image"u8) ? ModelInputs.Image : ModelInputs.None,
                            (byte)'a' => span.SequenceEqual("audio"u8) ? ModelInputs.Audio : ModelInputs.None,
                            (byte)'v' => span.SequenceEqual("video"u8) ? ModelInputs.Video : ModelInputs.None,
                            _ => ModelInputs.None,
                        },
                        _ => ModelInputs.None,
                    };
                }
                else
                {
                    inputs |= reader.ValueTextEquals("text"u8) ? ModelInputs.Text
                        : reader.ValueTextEquals("image"u8) ? ModelInputs.Image
                        : reader.ValueTextEquals("pdf"u8) ? ModelInputs.Pdf
                        : reader.ValueTextEquals("audio"u8) ? ModelInputs.Audio
                        : reader.ValueTextEquals("video"u8) ? ModelInputs.Video
                        : ModelInputs.None;
                }
            }
            else
            {
                SkipIfContainer(ref reader);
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
            SkipIfContainer(ref reader);
            return 0;
        }

        var steps = 0;
        while (NextItem(ref reader))
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                SkipIfContainer(ref reader);
                continue;
            }

            int bit;
            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
            {
                var span = reader.ValueSpan;
                bit = span.Length switch
                {
                    3 => span[0] switch
                    {
                        (byte)'o' => span.SequenceEqual("off"u8) ? 1 << (int)ThinkingEffort.Off : 0,
                        (byte)'l' => span.SequenceEqual("low"u8) ? 1 << (int)ThinkingEffort.Low : 0,
                        (byte)'m' => span.SequenceEqual("max"u8) ? 1 << (int)ThinkingEffort.Max : 0,
                        _ => 0,
                    },
                    4 => span[0] switch
                    {
                        (byte)'n' => span.SequenceEqual("none"u8) ? 1 << (int)ThinkingEffort.Off : 0,
                        (byte)'h' => span.SequenceEqual("high"u8) ? 1 << (int)ThinkingEffort.High : 0,
                        _ => 0,
                    },
                    5 => span.SequenceEqual("xhigh"u8) ? 1 << (int)ThinkingEffort.XHigh : 0,
                    6 => span.SequenceEqual("medium"u8) ? 1 << (int)ThinkingEffort.Medium : 0,
                    7 => span.SequenceEqual("minimal"u8) ? 1 << (int)ThinkingEffort.Minimal : 0,
                    _ => 0,
                };
            }
            else
            {
                bit = reader.ValueTextEquals("off"u8) || reader.ValueTextEquals("none"u8) ? 1 << (int)ThinkingEffort.Off
                    : reader.ValueTextEquals("minimal"u8) ? 1 << (int)ThinkingEffort.Minimal
                    : reader.ValueTextEquals("low"u8) ? 1 << (int)ThinkingEffort.Low
                    : reader.ValueTextEquals("medium"u8) ? 1 << (int)ThinkingEffort.Medium
                    : reader.ValueTextEquals("high"u8) ? 1 << (int)ThinkingEffort.High
                    : reader.ValueTextEquals("xhigh"u8) ? 1 << (int)ThinkingEffort.XHigh
                    : reader.ValueTextEquals("max"u8) ? 1 << (int)ThinkingEffort.Max
                    : 0;
            }

            steps |= bit;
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
