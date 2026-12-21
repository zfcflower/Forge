using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// The on-disk form of <see cref="ModelCatalogSnapshot"/> (<c>model-catalog.json</c>). Written by the refresh, read at
/// startup, and deliberately small: only the facts the app resolves (window, reply limit, four prices, input kinds,
/// reasoning steps) instead of the 6 MB upstream payload.
/// </summary>
/// <remarks>
/// Hand-written reader and writer rather than a source-generated document type: the shape is ours, it is a flat
/// provider→model map, and keeping it out of the settings schema is what lets it be deleted at any time. Reading is
/// tolerant — an unknown field is skipped, a damaged file is reported — because this file is a cache, and a cache that
/// cannot be read must degrade to "no catalog", never to a startup failure.
/// </remarks>
public static class ModelCatalogJson
{
    public const int Version = 1;

    /// <summary>The cache file's header and size, read without building the model rows (what a startup keeps in memory).</summary>
    public sealed record ModelCatalogHeader(
        string SourceUrl,
        string? ETag,
        DateTimeOffset FetchedAt,
        DateTimeOffset? CheckedAt,
        int ProviderCount,
        int ModelCount);

    /// <summary>The file's bytes, with no indentation: this is a cache, not something a user reads in a diff.</summary>
    public static byte[] Write(ModelCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var buffer = new MemoryStream(64 * 1024);
        Write(buffer, snapshot);
        return buffer.ToArray();
    }

    /// <summary>Streams the cache's JSON bytes directly into <paramref name="destination"/> without a whole-file LOH copy.</summary>
    public static void Write(Stream destination, ModelCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();
        writer.WriteNumber("version"u8, Version);
        writer.WriteString("sourceUrl"u8, snapshot.SourceUrl);
        if (string.IsNullOrEmpty(snapshot.ETag))
        {
            writer.WriteNull("etag"u8);
        }
        else
        {
            writer.WriteString("etag"u8, snapshot.ETag);
        }

        writer.WriteString("fetchedAt"u8, snapshot.FetchedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (snapshot.CheckedAt is { } checkedAt)
        {
            writer.WriteString("checkedAt"u8, checkedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }

        writer.WriteStartObject("providers"u8);
        foreach (var (providerId, models) in snapshot.Providers)
        {
            writer.WriteStartObject(providerId);
            foreach (var (modelId, model) in models)
            {
                // An entry that knows nothing is not written at all: it would cost bytes and read back as nothing.
                if (model.ContextWindow is null && model.MaxOutputTokens is null && model.Pricing is null
                    && model.Inputs is null && model.Reasoning is null && model.ReasoningSteps is null && model.InputLimit is null
                    && model.SystemUpdates is null)
                {
                    continue;
                }

                writer.WriteStartObject(modelId);
                if (model.ContextWindow is { } context)
                {
                    writer.WriteNumber("context"u8, context);
                }

                if (model.InputLimit is { } inputLimit)
                {
                    writer.WriteNumber("inputLimit"u8, inputLimit);
                }

                if (model.MaxOutputTokens is { } maxOutput)
                {
                    writer.WriteNumber("maxOutput"u8, maxOutput);
                }

                if (model.Pricing is { } pricing)
                {
                    writer.WriteStartArray("cost"u8);
                    writer.WriteNumberValue(pricing.Input);
                    writer.WriteNumberValue(pricing.Output);
                    writer.WriteNumberValue(pricing.CacheRead);
                    writer.WriteNumberValue(pricing.CacheWrite);
                    writer.WriteEndArray();
                }

                if (model.Inputs is { } inputs)
                {
                    writer.WriteStartArray("inputs"u8);
                    if ((inputs & ModelInputs.Text) != 0) { writer.WriteStringValue("text"u8); }
                    if ((inputs & ModelInputs.Image) != 0) { writer.WriteStringValue("image"u8); }
                    if ((inputs & ModelInputs.Pdf) != 0) { writer.WriteStringValue("pdf"u8); }
                    if ((inputs & ModelInputs.Audio) != 0) { writer.WriteStringValue("audio"u8); }
                    if ((inputs & ModelInputs.Video) != 0) { writer.WriteStringValue("video"u8); }
                    writer.WriteEndArray();
                }

                if (model.Reasoning is { } reasons)
                {
                    writer.WriteBoolean("reasoning"u8, reasons);
                }

                if (model.SystemUpdates is { } updates)
                {
                    writer.WriteBoolean("systemUpdates"u8, updates);
                }

                if (model.ReasoningSteps is { } steps)
                {
                    writer.WriteStartArray("efforts"u8);
                    for (var i = 0; i < steps.Count; i++)
                    {
                        writer.WriteStringValue(EffortNameUtf8(steps[i]));
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a snapshot. False with a message when the file is damaged or written by a build that knows a different shape;
    /// the caller then behaves as if no catalog were cached, which costs one fetch and nothing else.
    /// </summary>
    public static bool TryRead(byte[] payload, out ModelCatalogSnapshot? snapshot, out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);
        snapshot = null;
        error = null;

        int? version = null;
        DateTimeOffset? fetchedAt = null;
        DateTimeOffset? checkedAt = null;
        var sourceUrl = string.Empty;
        string? etag = null;
        Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>>? map = null;
        try
        {
            var reader = new Utf8JsonReader(payload, CatalogReader.Options);
            CatalogReader.Root(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                CatalogReader.End(ref reader);
                error = "model-catalog.json must be an object.";
                return false;
            }

            while (CatalogReader.NextProperty(ref reader))
            {
                var name = reader.ValueTextEquals("version"u8) ? 1
                    : reader.ValueTextEquals("fetchedAt"u8) ? 2
                    : reader.ValueTextEquals("checkedAt"u8) ? 3
                    : reader.ValueTextEquals("sourceUrl"u8) ? 4
                    : reader.ValueTextEquals("etag"u8) ? 5
                    : reader.ValueTextEquals("providers"u8) ? 6
                    : 0;
                CatalogReader.Value(ref reader);
                switch (name)
                {
                    case 1:
                        version = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number) ? number : null;
                        break;
                    case 2:
                        fetchedAt = Time(ref reader);
                        break;
                    case 3:
                        checkedAt = Time(ref reader);
                        break;
                    case 4:
                        sourceUrl = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? string.Empty : string.Empty;
                        break;
                    case 5:
                        etag = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    case 6:
                        map = reader.TokenType == JsonTokenType.StartObject ? ReadProviders(ref reader) : null;
                        break;
                }

                reader.Skip();
            }

            CatalogReader.End(ref reader);
        }
        catch (JsonException exception)
        {
            error = "model-catalog.json is not valid JSON: " + exception.Message;
            return false;
        }

        if (version != Version)
        {
            error = "model-catalog.json was written by a different version.";
            return false;
        }

        if (fetchedAt is not { } fetched)
        {
            error = "model-catalog.json has no readable fetchedAt.";
            return false;
        }

        if (map is null)
        {
            error = "model-catalog.json has no providers section.";
            return false;
        }

        snapshot = new ModelCatalogSnapshot(sourceUrl, etag, fetched, map) { CheckedAt = checkedAt };
        return true;
    }

    /// <summary>
    /// Reads only the header fields and the provider/model counts of a cache file: what a startup keeps in memory instead of
    /// the model rows. Validates the same shape rules as <see cref="TryRead"/> and scans the providers without allocating the
    /// entries (a model counts when its object carries a field the reader recognises).
    /// </summary>
    public static bool TryReadHeader(byte[] payload, out ModelCatalogHeader? header, out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);
        header = null;
        error = null;

        int? version = null;
        DateTimeOffset? fetchedAt = null;
        DateTimeOffset? checkedAt = null;
        var sourceUrl = string.Empty;
        string? etag = null;
        var hasProviders = false;
        var providerCount = 0;
        var modelCount = 0;
        try
        {
            var reader = new Utf8JsonReader(payload, CatalogReader.Options);
            CatalogReader.Root(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                CatalogReader.End(ref reader);
                error = "model-catalog.json must be an object.";
                return false;
            }

            while (CatalogReader.NextProperty(ref reader))
            {
                var name = reader.ValueTextEquals("version"u8) ? 1
                    : reader.ValueTextEquals("fetchedAt"u8) ? 2
                    : reader.ValueTextEquals("checkedAt"u8) ? 3
                    : reader.ValueTextEquals("sourceUrl"u8) ? 4
                    : reader.ValueTextEquals("etag"u8) ? 5
                    : reader.ValueTextEquals("providers"u8) ? 6
                    : 0;
                CatalogReader.Value(ref reader);
                switch (name)
                {
                    case 1:
                        version = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number) ? number : null;
                        break;
                    case 2:
                        fetchedAt = Time(ref reader);
                        break;
                    case 3:
                        checkedAt = Time(ref reader);
                        break;
                    case 4:
                        sourceUrl = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? string.Empty : string.Empty;
                        break;
                    case 5:
                        etag = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    case 6:
                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            hasProviders = true;
                            CountProviders(ref reader, ref providerCount, ref modelCount);
                        }

                        break;
                }

                reader.Skip();
            }

            CatalogReader.End(ref reader);
        }
        catch (JsonException exception)
        {
            error = "model-catalog.json is not valid JSON: " + exception.Message;
            return false;
        }

        if (version != Version)
        {
            error = "model-catalog.json was written by a different version.";
            return false;
        }

        if (fetchedAt is not { } fetched)
        {
            error = "model-catalog.json has no readable fetchedAt.";
            return false;
        }

        if (!hasProviders)
        {
            error = "model-catalog.json has no providers section.";
            return false;
        }

        header = new ModelCatalogHeader(sourceUrl, etag, fetched, checkedAt, providerCount, modelCount);
        return true;
    }

    private static void CountProviders(ref Utf8JsonReader reader, ref int providerCount, ref int modelCount)
    {
        while (CatalogReader.NextProperty(ref reader))
        {
            CatalogReader.Value(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            var models = 0;
            while (CatalogReader.NextProperty(ref reader))
            {
                CatalogReader.Value(ref reader);
                if (reader.TokenType == JsonTokenType.StartObject && HasModelField(ref reader))
                {
                    models++;
                }
                else
                {
                    reader.Skip();
                }
            }

            if (models > 0)
            {
                providerCount++;
                modelCount += models;
            }
        }
    }

    private static bool HasModelField(ref Utf8JsonReader reader)
    {
        var recognised = false;
        while (CatalogReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("context"u8) || reader.ValueTextEquals("inputLimit"u8) || reader.ValueTextEquals("maxOutput"u8)
                || reader.ValueTextEquals("cost"u8) || reader.ValueTextEquals("inputs"u8) || reader.ValueTextEquals("reasoning"u8)
                || reader.ValueTextEquals("efforts"u8) || reader.ValueTextEquals("systemUpdates"u8))
            {
                recognised = true;
            }

            CatalogReader.Value(ref reader);
            reader.Skip();
        }

        return recognised;
    }

    private static DateTimeOffset? Time(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String
        && DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

    private static Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>> ReadProviders(ref Utf8JsonReader reader)
    {
        var map = new Dictionary<string, IReadOnlyDictionary<string, ModelCatalogModel>>(64, StringComparer.Ordinal);
        while (CatalogReader.NextProperty(ref reader))
        {
            var providerId = reader.GetString()!;
            CatalogReader.Value(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            var models = new Dictionary<string, ModelCatalogModel>(16, StringComparer.Ordinal);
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
                    models[modelId] = entry;
                }
            }

            if (models.Count > 0)
            {
                map[providerId] = models;
            }
        }

        return map;
    }

    private static ModelCatalogModel? ReadModel(ref Utf8JsonReader reader)
    {
        int? context = null;
        int? inputLimit = null;
        int? maxOutput = null;
        ModelPricing? pricing = null;
        ModelInputs? inputs = null;
        bool? reasoning = null;
        bool? systemUpdates = null;
        IReadOnlyList<ThinkingEffort>? steps = null;
        while (CatalogReader.NextProperty(ref reader))
        {
            int name;
            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
            {
                var span = reader.ValueSpan;
                name = span.Length switch
                {
                    4 => span.SequenceEqual("cost"u8) ? 4 : 0,
                    6 => span.SequenceEqual("inputs"u8) ? 5 : 0,
                    7 => span[0] switch
                    {
                        (byte)'c' => span.SequenceEqual("context"u8) ? 1 : 0,
                        (byte)'e' => span.SequenceEqual("efforts"u8) ? 7 : 0,
                        _ => 0,
                    },
                    9 => span[0] switch
                    {
                        (byte)'m' => span.SequenceEqual("maxOutput"u8) ? 3 : 0,
                        (byte)'r' => span.SequenceEqual("reasoning"u8) ? 6 : 0,
                        _ => 0,
                    },
                    10 => span.SequenceEqual("inputLimit"u8) ? 2 : 0,
                    13 => span.SequenceEqual("systemUpdates"u8) ? 8 : 0,
                    _ => 0,
                };
            }
            else
            {
                name = reader.ValueTextEquals("context"u8) ? 1
                    : reader.ValueTextEquals("inputLimit"u8) ? 2
                    : reader.ValueTextEquals("maxOutput"u8) ? 3
                    : reader.ValueTextEquals("cost"u8) ? 4
                    : reader.ValueTextEquals("inputs"u8) ? 5
                    : reader.ValueTextEquals("reasoning"u8) ? 6
                    : reader.ValueTextEquals("efforts"u8) ? 7
                    : reader.ValueTextEquals("systemUpdates"u8) ? 8
                    : 0;
            }

            CatalogReader.Value(ref reader);
            switch (name)
            {
                case 1:
                    context = CatalogReader.Positive(ref reader);
                    break;
                case 2:
                    inputLimit = CatalogReader.Positive(ref reader);
                    break;
                case 3:
                    maxOutput = CatalogReader.Positive(ref reader);
                    break;
                case 4:
                    pricing = ReadCost(ref reader);
                    break;
                case 5:
                    inputs = CatalogReader.Inputs(ref reader);
                    break;
                case 6:
                    reasoning = CatalogReader.Flag(ref reader);
                    break;
                case 7:
                    var named = CatalogReader.Efforts(ref reader);
                    steps = named == 0 ? null : CatalogReader.Steps(named);
                    break;
                case 8:
                    systemUpdates = CatalogReader.Flag(ref reader);
                    break;
                default:
                    CatalogReader.SkipIfContainer(ref reader);
                    break;
            }
        }

        return context is null && inputLimit is null && maxOutput is null && pricing is null && inputs is null
               && steps is null && reasoning is null && systemUpdates is null
            ? null
            : new ModelCatalogModel(context, maxOutput, pricing, inputs, steps, inputLimit)
            {
                Reasoning = reasoning,
                SystemUpdates = systemUpdates,
            };
    }

    /// <summary>The four prices in their written order; anything but an array of four reads as no price.</summary>
    private static ModelPricing? ReadCost(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            CatalogReader.SkipIfContainer(ref reader);
            return null;
        }

        Span<double> values = stackalloc double[4];
        var count = 0;
        while (CatalogReader.NextItem(ref reader))
        {
            double value;
            if (reader.TokenType == JsonTokenType.Number)
            {
                value = reader.TryGetDouble(out var number) ? number : 0;
            }
            else
            {
                value = 0;
                CatalogReader.SkipIfContainer(ref reader);
            }

            if (count < 4)
            {
                values[count] = value;
            }

            count++;
        }

        return count == 4 ? new ModelPricing(values[0], values[1], values[2], values[3]) : null;
    }

    private static ReadOnlySpan<byte> EffortNameUtf8(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal"u8,
        ThinkingEffort.Low => "low"u8,
        ThinkingEffort.Medium => "medium"u8,
        ThinkingEffort.High => "high"u8,
        ThinkingEffort.XHigh => "xhigh"u8,
        ThinkingEffort.Max => "max"u8,
        _ => "off"u8,
    };
}
