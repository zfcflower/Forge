using System.Buffers;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// Reads the models.dev payload (<c>https://models.dev/api.json</c>) into the compact <see cref="ModelCatalogSnapshot"/>.
/// </summary>
/// <remarks>
/// <para>
/// The payload is <c>{providerId → {id, name, env[], models: {modelId → …}}}</c> — an object keyed by provider, not an
/// array. A model carries useful facts under <c>limit</c> (<c>context</c>, <c>output</c>), <c>cost</c> (<c>input</c>,
/// <c>output</c>, <c>cache_read</c>, <c>cache_write</c>, plus tiered shapes this build ignores), <c>modalities.input</c>
/// and <c>reasoning</c>/<c>reasoning_options</c>.
/// </para>
/// <para>
/// Parsing is deliberately forgiving: an entry missing everything the app uses is dropped, an unknown modality or reasoning
/// type is ignored, and a provider without a <c>models</c> object is skipped. The upstream schema is not ours to validate —
/// one odd entry must not cost the whole catalog, and a daily refresh is exactly the place where a new upstream field shows
/// up unannounced. Nothing depends on the order the properties come in.
/// </para>
/// <para>
/// Reading goes forward through a <see cref="Utf8JsonReader"/> (<see cref="CatalogReader"/>) with no reflection, so the
/// native AOT build needs no source-generated model for a document shape that belongs to someone else and changes without us.
/// </para>
/// </remarks>
public static class ModelCatalogParser
{
    /// <summary>Refuses anything larger than this: a corrupted or hostile response must not be turned into an in-memory tree.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>
    /// Parses one payload. Returns false with a message when the document is not the expected shape or holds no model at
    /// all; a partially odd payload still parses, minus the entries that said nothing usable.
    /// </summary>
    public static bool TryParse(
        ReadOnlySequence<byte> payload,
        string sourceUrl,
        DateTimeOffset fetchedAt,
        string? etag,
        out ModelCatalogSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;
        if (payload.IsEmpty)
        {
            error = "The catalog response was empty.";
            return false;
        }

        if (payload.Length > MaxBytes)
        {
            error = "The catalog response is larger than " + MaxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes.";
            return false;
        }

        var providers = new Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>>(64, StringComparer.Ordinal);
        try
        {
            var reader = new Utf8JsonReader(payload, CatalogReader.Options);
            CatalogReader.Root(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                CatalogReader.End(ref reader);
                error = "The catalog response must be a JSON object keyed by provider id.";
                return false;
            }

            while (CatalogReader.NextProperty(ref reader))
            {
                var providerId = reader.GetString()!;
                CatalogReader.Value(ref reader);
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                Dictionary<string, ModelCatalogModel>? entries = null;
                while (CatalogReader.NextProperty(ref reader))
                {
                    var isModels = reader.ValueTextEquals("models"u8);
                    CatalogReader.Value(ref reader);
                    if (isModels && reader.TokenType == JsonTokenType.StartObject)
                    {
                        entries = ReadModels(ref reader);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                if (entries is { Count: > 0 })
                {
                    providers[providerId] = entries;
                }
            }

            CatalogReader.End(ref reader);
        }
        catch (JsonException exception)
        {
            error = "The catalog response is not valid JSON: " + exception.Message;
            return false;
        }

        if (providers.Count == 0)
        {
            error = "The catalog response described no models.";
            return false;
        }

        snapshot = new ModelCatalogSnapshot(sourceUrl, etag, fetchedAt, providers);
        return true;
    }

    private static Dictionary<string, ModelCatalogModel> ReadModels(ref Utf8JsonReader reader)
    {
        var entries = new Dictionary<string, ModelCatalogModel>(16, StringComparer.Ordinal);
        while (CatalogReader.NextProperty(ref reader))
        {
            var modelId = reader.GetString()!;
            CatalogReader.Value(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            if (ReadModel(ref reader) is { } entry)
            {
                entries[modelId] = entry;
            }
        }

        return entries;
    }

    /// <summary>
    /// One model, or <c>null</c> when it says nothing this build uses. Whether the model reasons comes from <c>reasoning</c>;
    /// the steps only from an <c>effort</c> option, because a <c>toggle</c> or a token budget says "it thinks" without naming
    /// a level, and offering a step the model may reject is exactly what the reasoning dial must never do. A model the source
    /// marks as not reasoning accepts <see cref="ThinkingEffort.Off"/> alone; one that reasons with no effort list keeps its
    /// steps unknown (and the compiled table decides).
    /// </summary>
    private static ModelCatalogModel? ReadModel(ref Utf8JsonReader reader)
    {
        int? context = null;
        int? maxOutput = null;
        int? input = null;
        ModelPricing? pricing = null;
        ModelInputs? inputs = null;
        bool? reasoning = null;
        bool? systemUpdates = null;
        IReadOnlyList<ThinkingEffort>? effortSteps = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            int name;
            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
            {
                var span = reader.ValueSpan;
                name = span.Length switch
                {
                    4 => span.SequenceEqual("cost"u8) ? 2 : 0,
                    5 => span.SequenceEqual("limit"u8) ? 1 : 0,
                    9 => span.SequenceEqual("reasoning"u8) ? 4 : 0,
                    10 => span.SequenceEqual("modalities"u8) ? 3 : 0,
                    12 => span.SequenceEqual("capabilities"u8) ? 6 : 0,
                    17 => span.SequenceEqual("reasoning_options"u8) ? 5 : 0,
                    _ => 0,
                };
            }
            else
            {
                name = reader.ValueTextEquals("limit"u8) ? 1
                    : reader.ValueTextEquals("cost"u8) ? 2
                    : reader.ValueTextEquals("modalities"u8) ? 3
                    : reader.ValueTextEquals("reasoning"u8) ? 4
                    : reader.ValueTextEquals("reasoning_options"u8) ? 5
                    : reader.ValueTextEquals("capabilities"u8) ? 6
                    : 0;
            }

            CatalogReader.Value(ref reader);
            switch (name)
            {
                case 1:
                    (context, maxOutput, input) = ReadLimit(ref reader);
                    break;
                case 2:
                    pricing = ReadPricing(ref reader);
                    break;
                case 3:
                    inputs = ReadModalities(ref reader);
                    break;
                case 4:
                    reasoning = CatalogReader.Flag(ref reader);
                    break;
                case 5:
                    effortSteps = ReadEffortSteps(ref reader);
                    break;
                case 6:
                    systemUpdates = ReadSystemUpdates(ref reader);
                    break;
                default:
                    CatalogReader.SkipIfContainer(ref reader);
                    break;
            }
        }

        if (context is null && maxOutput is null && input is null && pricing is null && inputs is null && reasoning is null
            && systemUpdates is null)
        {
            return null;
        }

        IReadOnlyList<ThinkingEffort>? steps = reasoning switch
        {
            false => CatalogReader.Steps(1 << (int)ThinkingEffort.Off),
            true => effortSteps,
            null => null,
        };
        return new ModelCatalogModel(context, maxOutput, pricing, inputs, steps, input)
        {
            Reasoning = reasoning,
            SystemUpdates = systemUpdates,
        };
    }

    /// <summary>The <c>capabilities.systemUpdates</c> flag, or <c>null</c> when the object omits it.</summary>
    private static bool? ReadSystemUpdates(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            CatalogReader.SkipIfContainer(ref reader);
            return null;
        }

        bool? updates = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            var isUpdates = reader.ValueTextEquals("systemUpdates"u8);
            CatalogReader.Value(ref reader);
            if (isUpdates)
            {
                updates = CatalogReader.Flag(ref reader);
            }
            else
            {
                CatalogReader.SkipIfContainer(ref reader);
            }
        }

        return updates;
    }

    private static (int? Context, int? Output, int? Input) ReadLimit(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return (null, null, null);
        }

        int? context = null;
        int? output = null;
        int? input = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            var name = reader.ValueTextEquals("context"u8) ? 1
                : reader.ValueTextEquals("output"u8) ? 2
                : reader.ValueTextEquals("input"u8) ? 3
                : 0;
            CatalogReader.Value(ref reader);
            switch (name)
            {
                case 1:
                    context = CatalogReader.Positive(ref reader);
                    break;
                case 2:
                    output = CatalogReader.Positive(ref reader);
                    break;
                case 3:
                    input = CatalogReader.Positive(ref reader);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        return (context, output, input);
    }

    /// <summary>
    /// The four per-million prices, or <c>null</c> when input or output is missing: a half-priced model would show a $0.00
    /// input cost as if it were free, which is worse than showing no price. The cache paths the source omits are zero
    /// because zero is what the app already means by "this model does not bill cache tokens". Tiered shapes are skipped.
    /// </summary>
    private static ModelPricing? ReadPricing(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        double? input = null;
        double? output = null;
        double? cacheRead = null;
        double? cacheWrite = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            var name = reader.ValueTextEquals("input"u8) ? 1
                : reader.ValueTextEquals("output"u8) ? 2
                : reader.ValueTextEquals("cache_read"u8) ? 3
                : reader.ValueTextEquals("cache_write"u8) ? 4
                : 0;
            CatalogReader.Value(ref reader);
            switch (name)
            {
                case 1:
                    input = CatalogReader.NonNegative(ref reader);
                    break;
                case 2:
                    output = CatalogReader.NonNegative(ref reader);
                    break;
                case 3:
                    cacheRead = CatalogReader.NonNegative(ref reader);
                    break;
                case 4:
                    cacheWrite = CatalogReader.NonNegative(ref reader);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        return input is { } i && output is { } o ? new ModelPricing(i, o, cacheRead ?? 0, cacheWrite ?? 0) : null;
    }

    /// <summary>The accepted input kinds (<c>modalities.input</c>); <c>null</c> when the source listed none this build names.</summary>
    private static ModelInputs? ReadModalities(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        ModelInputs? inputs = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            var isInput = reader.ValueTextEquals("input"u8);
            CatalogReader.Value(ref reader);
            if (isInput)
            {
                inputs = CatalogReader.Inputs(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return inputs;
    }

    /// <summary>The steps of the first <c>effort</c> option that names a step beyond off; <c>null</c> without one.</summary>
    private static IReadOnlyList<ThinkingEffort>? ReadEffortSteps(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        IReadOnlyList<ThinkingEffort>? found = null;
        while (CatalogReader.NextItem(ref reader))
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            var isEffort = false;
            var steps = 0;
            while (CatalogReader.NextProperty(ref reader))
            {
                var isType = reader.ValueTextEquals("type"u8);
                var isValues = reader.ValueTextEquals("values"u8);
                CatalogReader.Value(ref reader);
                if (isType)
                {
                    isEffort = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("effort"u8);
                }
                else if (isValues)
                {
                    steps = CatalogReader.Efforts(ref reader);
                }

                reader.Skip();
            }

            // Off is always a step; the option counts only when it names another.
            steps |= 1 << (int)ThinkingEffort.Off;
            if (found is null && isEffort && System.Numerics.BitOperations.PopCount((uint)steps) > 1)
            {
                found = CatalogReader.Steps(steps);
            }
        }

        return found;
    }
}
