using System.Text.Json;

namespace Forge.IO.Antigravity;

/// <summary>One value a session configuration option offers, with the name the agent shows for it.</summary>
internal sealed record AcpConfigValue(string Value, string Name);

/// <summary>One configuration option of a session (<c>model</c>, <c>thought_level</c>, <c>mode</c>).</summary>
internal sealed record AcpConfigOption(
    string Id,
    string Name,
    string? Category,
    string? Type,
    string? CurrentValue,
    IReadOnlyList<AcpConfigValue> Values);

/// <summary>What one call asks the session to run: a model value and, when the model offers one, a thinking level.</summary>
internal sealed record AcpModelChoice(string? Model, string? Thinking);

/// <summary>
/// Reads the <c>configOptions</c> a session reports and resolves the values a caller names against them.
/// <para>
/// The agent decides which values exist and which of them change with the model (agy offers <c>thought_level</c> only for the
/// Gemini 4 models, and only some of them offer <c>xhigh</c>), so nothing here is a list written down in Forge: every
/// decision is made against the options the session last reported. A value the agent does not offer is refused with the
/// values it does offer, the same way <c>spawn_agent</c> refuses an unknown model.
/// </para>
/// </summary>
internal static class AcpSessionConfig
{
    public static IReadOnlyList<AcpConfigOption> Parse(JsonElement configOptions)
    {
        if (configOptions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<AcpConfigOption>(3);
        foreach (var element in configOptions.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object || AcpJson.GetString(element, "id") is not { Length: > 0 } id)
            {
                continue;
            }

            var values = new List<AcpConfigValue>(8);
            if (AcpJson.TryGetArray(element, "options", out var choices))
            {
                CollectValues(choices, values);
            }

            options.Add(new AcpConfigOption(
                id,
                AcpJson.GetString(element, "name") ?? id,
                AcpJson.GetString(element, "category"),
                AcpJson.GetString(element, "type"),
                AcpJson.GetString(element, "currentValue"),
                values));
        }

        return options;
    }

    /// <summary>Finds an option by its category (<c>model</c>, <c>thought_level</c>) or, failing that, by its id.</summary>
    public static AcpConfigOption? Find(IReadOnlyList<AcpConfigOption> options, string category)
    {
        foreach (var option in options)
        {
            if (string.Equals(option.Category, category, StringComparison.Ordinal))
            {
                return option;
            }
        }

        foreach (var option in options)
        {
            if (string.Equals(option.Id, category, StringComparison.Ordinal))
            {
                return option;
            }
        }

        return null;
    }

    /// <summary>
    /// Turns what a caller named into the two values to set, or into a refusal that lists what the session offers.
    /// <paramref name="model"/> may be a value the agent lists (<c>gemini-4-carbon</c>) or a combined id from <c>agy models</c>
    /// (<c>gemini-4-carbon-high</c>): the longest listed value that prefixes it is the model and the rest is the level.
    /// </summary>
    public static bool TryResolve(
        IReadOnlyList<AcpConfigOption> options,
        string? model,
        string? thinking,
        out AcpModelChoice? choice,
        out string? error)
    {
        choice = null;
        error = null;
        if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(thinking))
        {
            return true;
        }

        var modelOption = Find(options, "model");
        var thinkingOption = Find(options, "thought_level");
        string? modelValue = null;

        if (!string.IsNullOrWhiteSpace(model))
        {
            if (modelOption is null)
            {
                error = "The Antigravity agent does not report a model list, so no model can be chosen.";
                return false;
            }

            modelValue = model;
            if (!HasValue(modelOption, model))
            {
                var prefix = modelOption.Values
                    .Select(static value => value.Value)
                    .Where(value => model.StartsWith(value + "-", StringComparison.Ordinal))
                    .OrderByDescending(static value => value.Length)
                    .FirstOrDefault();
                if (prefix is null)
                {
                    error = $"Unknown model '{model}'. Available: {ListValues(modelOption)}.";
                    return false;
                }

                var suffix = model[(prefix.Length + 1)..];
                if (thinkingOption is null || !HasValue(thinkingOption, suffix))
                {
                    error = $"Unknown model '{model}'. Available: {ListValues(modelOption)}.";
                    return false;
                }

                modelValue = prefix;
                // An explicit thinking level wins over the one a combined id carries (the tool's schema promises it).
                thinking = string.IsNullOrWhiteSpace(thinking) ? suffix : thinking;
            }
        }

        if (!string.IsNullOrWhiteSpace(thinking))
        {
            if (thinkingOption is null)
            {
                error = $"The current Antigravity model offers no thinking level, so '{thinking}' cannot be set. Available models: {ListValues(modelOption)}.";
                return false;
            }

            if (!HasValue(thinkingOption, thinking))
            {
                error = $"Unknown thinking level '{thinking}'. Available: {ListValues(thinkingOption)}.";
                return false;
            }
        }

        choice = new AcpModelChoice(modelValue, string.IsNullOrWhiteSpace(thinking) ? null : thinking);
        return true;
    }

    private static void CollectValues(JsonElement options, List<AcpConfigValue> into)
    {
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (AcpJson.GetString(option, "value") is { Length: > 0 } value)
            {
                into.Add(new AcpConfigValue(value, AcpJson.GetString(option, "name") ?? value));
                continue;
            }

            // A grouped select nests its choices one level down.
            if (AcpJson.TryGetArray(option, "options", out var nested))
            {
                CollectValues(nested, into);
            }
        }
    }

    private static bool HasValue(AcpConfigOption option, string value)
    {
        foreach (var candidate in option.Values)
        {
            if (string.Equals(candidate.Value, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ListValues(AcpConfigOption? option) =>
        option is { Values.Count: > 0 } ? string.Join(", ", option.Values.Select(static value => value.Value)) : "none";
}
