using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Acp.Protocol;

/// <summary>One value a session configuration option offers, with the name the agent shows for it.</summary>
public sealed record AcpConfigValue(string Value, string Name);

/// <summary>One configuration option of a session (<c>model</c>, <c>thought_level</c>, <c>mode</c>, …).</summary>
public sealed record AcpConfigOption(
    string Id,
    string Name,
    string? Category,
    string? Type,
    string? CurrentValue,
    IReadOnlyList<AcpConfigValue> Values);

/// <summary>What one call asks the session to run: a model value and, when the model offers one, a thinking level.</summary>
public sealed record AcpModelChoice(string? Model, string? Thinking);

/// <summary>
/// Reads the <c>configOptions</c> a session reports and resolves the values a caller names against them.
/// <para>
/// The agent decides which values exist and which of them change with the model, so nothing here is a list written down in
/// Forge: every decision is made against the options the session last reported. A value the agent does not offer is refused
/// with the values it does offer.
/// </para>
/// </summary>
public static class AcpSessionConfig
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

    /// <summary>
    /// Parses a session response (<c>session/new</c>, <c>session/load</c>, or <c>session/set_config_option</c>).
    /// Reads <c>configOptions</c>, and if no <c>model</c> option was reported there, synthesizes one from the legacy
    /// <c>models</c> object (<c>availableModels</c> / <c>currentModelId</c>) used by agents such as GitHub Copilot CLI.
    /// </summary>
    public static IReadOnlyList<AcpConfigOption> ParseSessionResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        List<AcpConfigOption>? options = null;
        if (result.TryGetProperty("configOptions", out var reported))
        {
            var parsed = Parse(reported);
            options = parsed is List<AcpConfigOption> list ? list : [.. parsed];
        }

        if ((options is null || Find(options, "model") is null)
            && TryParseModelsFallback(result, out var fallbackModel))
        {
            options ??= [];
            options.Insert(0, fallbackModel);
        }

        return options ?? [];
    }

    private static bool TryParseModelsFallback(JsonElement result, out AcpConfigOption option)
    {
        option = null!;
        if (!AcpJson.TryGetObject(result, "models", out var models)
            || !AcpJson.TryGetArray(models, "availableModels", out var available))
        {
            return false;
        }

        var values = new List<AcpConfigValue>(8);
        foreach (var entry in available.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = AcpJson.GetString(entry, "modelId") ?? AcpJson.GetString(entry, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            values.Add(new AcpConfigValue(id, AcpJson.GetString(entry, "name") ?? id));
        }

        if (values.Count == 0)
        {
            return false;
        }

        var current = AcpJson.GetString(models, "currentModelId");
        option = new AcpConfigOption("model", "Model", "model", "select", current, values);
        return true;
    }

    /// <summary>Finds an option by its category (<c>model</c>, <c>thought_level</c>), by its id, or by a known thinking-level alias.</summary>
    public static AcpConfigOption? Find(IReadOnlyList<AcpConfigOption> options, string category)
    {
        ArgumentNullException.ThrowIfNull(options);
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

        if (string.Equals(category, "thought_level", StringComparison.Ordinal))
        {
            foreach (var option in options)
            {
                if (IsThinkingAlias(option.Id) || IsThinkingAlias(option.Category))
                {
                    return option;
                }
            }
        }

        return null;
    }

    private static bool IsThinkingAlias(string? name) =>
        name is not null
        && (string.Equals(name, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "thinking_level", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "reasoning", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "effort", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Turns what a caller named into the two values to set, or into a refusal that lists what the session offers.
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
                error = "The ACP agent does not report a model list, so no model can be chosen.";
                return false;
            }

            modelValue = model;
            if (!HasValue(modelOption, model))
            {
                error = $"Unknown model '{model}'. Available: {ListValues(modelOption)}.";
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(thinking))
        {
            if (thinkingOption is null)
            {
                error = $"The current ACP model offers no thinking level, so '{thinking}' cannot be set. Available models: {ListValues(modelOption)}.";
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

/// <summary>
/// How a session's thinking-level option maps onto <see cref="ThinkingEffort"/>. The agent offers values by name
/// (<c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>, …); only a name that IS one of the seven steps is
/// selectable here, and <see cref="ThinkingEffort.Off"/> is never sent (it means "leave the option alone"). A value outside
/// the enum is reported as unmapped with its name, so the caller can say why it cannot be chosen instead of silently dropping it.
/// </summary>
public static class AcpThinking
{
    /// <summary>Maps one config value to a step, or null when the name is not one of the seven.</summary>
    public static ThinkingEffort? Map(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "minimal" => ThinkingEffort.Minimal,
            "low" => ThinkingEffort.Low,
            "medium" => ThinkingEffort.Medium,
            "high" => ThinkingEffort.High,
            "xhigh" or "x-high" or "extra-high" => ThinkingEffort.XHigh,
            "max" or "maximum" => ThinkingEffort.Max,
            _ => null,
        };

    /// <summary>The config value for a step, or null for <see cref="ThinkingEffort.Off"/> (which sends nothing).</summary>
    public static string? ValueOf(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => null,
    };

    /// <summary>
    /// Finds the exact wire value the agent advertised for <paramref name="effort"/> (so aliases like <c>x-high</c>,
    /// <c>extra-high</c>, <c>maximum</c>, or mixed-case names round-trip cleanly), or null when not offered or Off.
    /// </summary>
    public static string? ResolveValue(AcpConfigOption? option, ThinkingEffort effort)
    {
        if (option is null || effort == ThinkingEffort.Off)
        {
            return null;
        }

        foreach (var candidate in option.Values)
        {
            if (Map(candidate.Value) == effort)
            {
                return candidate.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// The steps an option offers, in the agent's own order with <see cref="ThinkingEffort.Off"/> leading; plus the values it
    /// offered that this enum cannot express (unselectable, with the reason the caller shows).
    /// </summary>
    public static (IReadOnlyList<ThinkingEffort> Steps, IReadOnlyList<string> Unmapped) Steps(AcpConfigOption? option)
    {
        if (option is null || option.Values.Count == 0)
        {
            return ([ThinkingEffort.Off], []);
        }

        var steps = new List<ThinkingEffort>(8) { ThinkingEffort.Off };
        var unmapped = new List<string>();
        foreach (var value in option.Values)
        {
            if (Map(value.Value) is { } mapped)
            {
                if (!steps.Contains(mapped))
                {
                    steps.Add(mapped);
                }
            }
            else if (!unmapped.Contains(value.Value, StringComparer.Ordinal))
            {
                unmapped.Add(value.Value);
            }
        }

        steps.Sort(static (left, right) => left.CompareTo(right));
        return (steps, unmapped);
    }
}
