using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.App.Backend;

/// <summary>
/// Lists the connected providers' models and the reasoning steps each accepts, matching the old <c>models</c> tool:
/// the list is read live from the configured providers on every call, so the tool definition stays stable bytes.
/// </summary>
internal sealed class ForgeModelsTool(
    Func<IReadOnlyList<ForgeConfiguredModel>> loadModels,
    Func<IReadOnlyDictionary<string, string[]>?> loadHidden,
    Func<string?, string?, string?, bool, IReadOnlyList<ThinkingEffort>> resolveSteps) : ITool
{
    public const string Name = "models";

    private const int MaxModelLines = 400;

    private const string SchemaJson =
        """{"type":"object","properties":{"provider":{"type":"string","description":"Filter to one provider id or display name."},"model":{"type":"string","description":"Filter by model id or fragment (exact/normalised/snapshot/substring; omits unmatched providers)."}},"additionalProperties":false}""";

    private const string Description =
        "List connected providers' models and supported thinking steps for `spawn_agent` (pass returned ids verbatim).";

    public ToolDefinition Definition { get; } = new(Name, Description, SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        string? providerFilter;
        string? modelFilter;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Refused(ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)));
            }

            providerFilter = OptionalText(root, "provider");
            modelFilter = OptionalText(root, "model");
        }
        catch (JsonException exception)
        {
            return Refused(ToolArgumentError.NotJson(Name, exception.Message));
        }

        var configured = loadModels();
        var providers = ProjectProviders(configured);
        var acpProviders = ForgeConfiguredModels.AcpProviderIds(configured);
        if (providers.Count == 0)
        {
            return Refused("no provider is connected: connect one in Settings > Providers.");
        }

        var scope = ModelResolver.MatchProviders(providers, providerFilter);
        if (scope.Count == 0)
        {
            return Refused(ToolArgumentError.Refusal(
                Name,
                $"unknown provider '{providerFilter}'; connected: "
                + string.Join(", ", providers.Select(static p => p.ProviderId + " (" + p.DisplayName + ")"))
                + "."));
        }

        var hidden = loadHidden();
        var visible = new List<(ProviderModels Provider, List<string> Models)>(scope.Count);
        var total = 0;
        foreach (var provider in scope)
        {
            var models = new List<string>(provider.Models.Count);
            foreach (var model in provider.Models)
            {
                if (!ForgeHiddenModels.Contains(hidden, provider.ProviderId, model))
                {
                    models.Add(model);
                }
            }

            if (modelFilter is not null)
            {
                var matched = Matches(modelFilter, provider);
                models.RemoveAll(model => !matched.Contains(model));
                if (models.Count == 0)
                {
                    continue;
                }
            }

            total += models.Count;
            visible.Add((provider, models));
        }

        if (modelFilter is not null && total == 0)
        {
            return Refused(ToolArgumentError.Refusal(
                Name,
                $"no model matching '{modelFilter}'" + (providerFilter is null ? string.Empty : $" in '{providerFilter}'")
                + "; call models with provider=<id> or without 'model' to see what is served."));
        }

        var builder = new StringBuilder(1024);
        builder.Append("models: ").Append(visible.Count).Append(visible.Count == 1 ? " provider" : " providers")
            .Append(", ").Append(total).Append(total == 1 ? " model" : " models").Append('\n');
        var lines = 0;
        var truncated = false;
        foreach (var (provider, models) in visible)
        {
            if (lines >= MaxModelLines)
            {
                truncated = true;
                break;
            }

            builder.Append('\n').Append(provider.ProviderId).Append(" (").Append(provider.DisplayName).Append(")\n");
            var width = models.Count == 0 ? 0 : models.Max(static model => model.Length);
            foreach (var model in models)
            {
                if (lines >= MaxModelLines)
                {
                    truncated = true;
                    break;
                }

                var steps = resolveSteps(
                    model,
                    provider.ProviderId,
                    provider.DisplayName,
                    acpProviders.Contains(provider.ProviderId));
                builder.Append("  ").Append(model.PadRight(width)).Append("  thinking: ")
                    .Append(steps.Count > 0 ? string.Join(", ", steps.Select(StepName)) : "off").Append('\n');
                lines++;
            }
        }

        if (truncated)
        {
            var hiddenCount = total - lines;
            builder.Append("  ... ").Append(hiddenCount).Append(hiddenCount == 1 ? " more model" : " more models")
                .Append(" not shown; pass provider=<id> or model=<fragment> to narrow the list.\n");
        }

        return new ValueTask<ToolResult>(new ToolResult(builder.ToString().TrimEnd()));
    }

    private static List<ProviderModels> ProjectProviders(IReadOnlyList<ForgeConfiguredModel> models)
    {
        var map = new Dictionary<string, (string Label, List<string> Models)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var model in models)
        {
            if (!model.IsConfigured || string.IsNullOrWhiteSpace(model.ModelId))
            {
                continue;
            }

            if (!map.TryGetValue(model.ProviderId, out var entry))
            {
                entry = (string.IsNullOrWhiteSpace(model.ProviderLabel) ? model.ProviderId : model.ProviderLabel, []);
                map[model.ProviderId] = entry;
                order.Add(model.ProviderId);
            }

            if (!entry.Models.Contains(model.ModelId, StringComparer.OrdinalIgnoreCase))
            {
                entry.Models.Add(model.ModelId);
            }
        }

        var result = new List<ProviderModels>(order.Count);
        foreach (var id in order)
        {
            var entry = map[id];
            result.Add(new ProviderModels(id, entry.Label, entry.Models));
        }

        return result;
    }

    private static HashSet<string> Matches(string query, ProviderModels provider)
    {
        var resolution = ModelResolver.Resolve(query, [provider]);
        return resolution.Kind switch
        {
            ModelResolutionKind.Unique => [resolution.Match!.Model],
            ModelResolutionKind.Ambiguous => resolution.Candidates.Select(static candidate => candidate.Model)
                .ToHashSet(StringComparer.Ordinal),
            _ => [],
        };
    }

    internal static string StepName(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => "off",
    };

    private static string? OptionalText(JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static ValueTask<ToolResult> Refused(string message) =>
        new(new ToolResult(message, IsError: true));
}

/// <summary>
/// Resolves <c>spawn_agent</c>'s per-spawn model override against the configured providers: exact/normalised/fragment
/// model lookup, provider narrowing, thinking-step clamping and actionable refusals.
/// </summary>
internal sealed class ForgeSpawnModelResolver(
    Func<IReadOnlyList<ForgeConfiguredModel>> loadModels,
    Func<string?, string?, string?, bool, IReadOnlyList<ThinkingEffort>> resolveSteps)
{
    private const int MaxCandidates = 20;

    public SpawnModelChoice Resolve(SpawnModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var configured = loadModels();
        var providers = Project(configured);
        var acpProviders = ForgeConfiguredModels.AcpProviderIds(configured);
        if (providers.Count == 0)
        {
            return SpawnModelChoice.Refused("no provider is connected: connect one in Settings > Providers before choosing a model.");
        }

        var modelText = Clean(request.Model);
        var providerText = Clean(request.Provider);
        var thinkingText = Clean(request.Thinking);

        if (providerText is not null && ModelResolver.MatchProviders(providers, providerText).Count == 0)
        {
            return SpawnModelChoice.Refused(UnknownProvider(providerText, providers));
        }

        var requested = ThinkingEffort.Off;
        if (thinkingText is not null && !TryParseThinking(thinkingText, out requested))
        {
            return SpawnModelChoice.Refused(
                $"unknown thinking '{thinkingText}'; valid steps are off, minimal, low, medium, high, xhigh, max.");
        }

        string model;
        string? providerId;
        if (modelText is null)
        {
            if (providerText is null)
            {
                model = request.Current.Model;
                providerId = request.Current.ProviderId;
            }
            else
            {
                var current = ModelResolver.Resolve(request.Current.Model, providers, providerText);
                if (current.Kind != ModelResolutionKind.Unique)
                {
                    return SpawnModelChoice.Refused(current.Kind == ModelResolutionKind.Ambiguous
                        ? Candidates(request.Current.Model, current.Candidates, request.ListsModels)
                        : $"provider '{providerText}' does not list the agent's current model '{request.Current.Model}'; "
                          + (request.ListsModels
                              ? "call models with provider=<id> to see what it serves."
                              : "pass an explicit 'model' instead."));
                }

                model = current.Match!.Model;
                providerId = current.Match.ProviderId;
            }

            if (model.Length == 0)
            {
                return SpawnModelChoice.Refused("this agent has no model configured to override; pass 'model' explicitly.");
            }
        }
        else
        {
            var match = ModelResolver.Resolve(modelText, providers, providerText);
            switch (match.Kind)
            {
                case ModelResolutionKind.Unique:
                    model = match.Match!.Model;
                    providerId = match.Match.ProviderId;
                    break;
                case ModelResolutionKind.Ambiguous:
                    return SpawnModelChoice.Refused(Candidates(modelText, match.Candidates, request.ListsModels));
                default:
                {
                    var suggestions = ModelResolver.Suggest(modelText, providers);
                    var closest = suggestions.Count == 0
                        ? string.Empty
                        : " Closest: " + string.Join(" | ", suggestions.Select(static c => c.ProviderId + " / " + c.Model)) + ".";
                    return SpawnModelChoice.Refused(
                        $"unknown model '{modelText}'.{closest} "
                        + (request.ListsModels ? "Call models to list the connected models" : "Use one of the ids above")
                        + (providerText is null ? string.Empty : $" of provider '{providerText}'")
                        + (request.ListsModels ? ", or pass provider to narrow the lookup." : "."));
                }
            }
        }

        var accepted = resolveSteps(
            model,
            providerId,
            ForgeConfiguredModels.ProviderLabel(configured, providerId),
            providerId is not null && acpProviders.Contains(providerId));
        var preferred = thinkingText is null ? request.Current.Thinking : requested;
        var thinking = ForgeUsageFormatter.ClampThinkingEffort(preferred, accepted);
        string? note = null;
        if (thinking != preferred)
        {
            var steps = accepted.Count > 0 ? string.Join(", ", accepted.Select(ForgeModelsTool.StepName)) : "off";
            note = thinkingText is not null
                ? $"requested {ForgeModelsTool.StepName(preferred)}; {model} accepts {steps}; runs at {ForgeModelsTool.StepName(thinking)}"
                : $"{ForgeModelsTool.StepName(preferred)} is not one of {model}'s steps ({steps}); runs at {ForgeModelsTool.StepName(thinking)}";
        }

        return SpawnModelChoice.Resolved(new ModelSettings(model, thinking, null, providerId), note);
    }

    private static List<ProviderModels> Project(IReadOnlyList<ForgeConfiguredModel> models)
    {
        var map = new Dictionary<string, (string Label, List<string> Models)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var model in models)
        {
            if (!model.IsConfigured || string.IsNullOrWhiteSpace(model.ModelId))
            {
                continue;
            }

            if (!map.TryGetValue(model.ProviderId, out var entry))
            {
                entry = (string.IsNullOrWhiteSpace(model.ProviderLabel) ? model.ProviderId : model.ProviderLabel, []);
                map[model.ProviderId] = entry;
                order.Add(model.ProviderId);
            }

            if (!entry.Models.Contains(model.ModelId, StringComparer.OrdinalIgnoreCase))
            {
                entry.Models.Add(model.ModelId);
            }
        }

        var providers = new List<ProviderModels>(order.Count);
        foreach (var id in order)
        {
            var entry = map[id];
            providers.Add(new ProviderModels(id, entry.Label, entry.Models));
        }

        return providers;
    }

    private static bool TryParseThinking(string text, out ThinkingEffort effort)
    {
        if (string.Equals(text, "xhigh", StringComparison.OrdinalIgnoreCase))
        {
            effort = ThinkingEffort.XHigh;
            return true;
        }

        return Enum.TryParse(text, ignoreCase: true, out effort);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Candidates(string text, IReadOnlyList<ResolvedModel> candidates, bool listsModels)
    {
        var hidden = Math.Max(0, candidates.Count - MaxCandidates);
        var shown = string.Join(" | ", candidates.Take(MaxCandidates).Select(static c => c.ProviderId + " / " + c.Model));
        return $"model '{text}' matches {candidates.Count} models: {shown}"
               + (hidden == 0 ? string.Empty : $" | and {hidden} more")
               + (listsModels
                   ? ". Pass provider to pick one, or call models for the full list."
                   : ". Pass provider to pick one.");
    }

    private static string UnknownProvider(string text, IReadOnlyList<ProviderModels> providers) =>
        $"unknown provider '{text}'; connected: {string.Join(", ", providers.Select(static p => p.ProviderId + " (" + p.DisplayName + ")"))}.";
}

/// <summary>
/// The facts the models tool and the spawn resolver both read off the configured models, kept in one place so the two cannot
/// disagree about which providers are ACP or what a provider is called.
/// </summary>
internal static class ForgeConfiguredModels
{
    /// <summary>The provider ids whose models run through an ACP agent: they report their own thinking levels.</summary>
    public static HashSet<string> AcpProviderIds(IReadOnlyList<ForgeConfiguredModel> models)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < models.Count; i++)
        {
            if (models[i].IsAcp && !string.IsNullOrWhiteSpace(models[i].ProviderId))
            {
                ids.Add(models[i].ProviderId);
            }
        }

        return ids;
    }

    /// <summary>The label a connected provider shows, or <c>null</c> when the id names no configured provider.</summary>
    public static string? ProviderLabel(IReadOnlyList<ForgeConfiguredModel> models, string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        for (var i = 0; i < models.Count; i++)
        {
            if (string.Equals(models[i].ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(models[i].ProviderLabel) ? models[i].ProviderId : models[i].ProviderLabel;
            }
        }

        return null;
    }
}
