using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;
using Forge.IO.Tools;

namespace Forge.App.Providers;

/// <summary>
/// Lists the connected providers' models and the reasoning steps each one accepts, which is what <c>spawn_agent</c>'s
/// <c>model</c>, <c>provider</c> and <c>thinking</c> arguments need, and looks one model up by id or fragment so a caller who
/// already knows which model it wants does not have to read a gateway's whole list. Read-only and free of approval. Its
/// description is static bytes (the model list is never inlined into it, so the cached prefix cannot move with a catalogue
/// refresh) and the list is read from the live catalogue on every call, the same instance the settings page and the runtimes
/// read.
/// </summary>
internal sealed class ModelsTool(Func<ProviderCatalog> catalog, Func<string, bool>? isModelHidden)
    : ToolBase(Name, Description, SchemaJson, ToolSideEffect.ReadOnly)
{
    public const string Name = "models";

    /// <summary>Line budget for the whole answer; a hidden gateway can serve more models than a tool result should carry.</summary>
    private const int MaxModelLines = 400;

    private const string SchemaJson =
        """{"type":"object","properties":{"provider":{"type":"string","description":"Provider id or display name, to list one provider only."},"model":{"type":"string","description":"Model id or a fragment of one. Matched the way spawn_agent resolves a model: exact, normalised, snapshot or substring. Providers with no match are left out."}},"additionalProperties":false}""";

    // Four facts and nothing else: what comes back, which two arguments narrow it, and the one rule the caller must follow with
    // the ids (spawn_agent takes them exactly as printed). The old text spent a sentence on the hidden models and another on
    // "a gateway can serve hundreds" - the first is an edge case the caller never needs to reason about, the second is what
    // 'provider' and 'model' are for.
    private const string Description =
        "List the connected providers' models with the reasoning steps each accepts, for spawn_agent's model, provider and "
        + "thinking. 'provider' (id or display name) lists one provider; 'model' (id or fragment) finds specific models. Pass "
        + "ids to spawn_agent exactly as listed.";

    protected override ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        if (catalog() is not { } live)
        {
            return Refused("no provider is connected: connect one in Settings > Providers.");
        }

        var providers = new List<ProviderModels>(live.Providers.Count);
        foreach (var provider in live.Providers)
        {
            providers.Add(new ProviderModels(provider.Id, provider.DisplayName, provider.Models));
        }

        if (providers.Count == 0)
        {
            return Refused("no provider is connected: connect one in Settings > Providers.");
        }

        var filter = OptionalText(arguments, "provider");
        var scope = ModelResolver.MatchProviders(providers, filter);
        if (scope.Count == 0)
        {
            return Refused(
                $"unknown provider '{filter!}'; connected: "
                + string.Join(", ", providers.Select(static p => p.ProviderId + " (" + p.DisplayName + ")"))
                + ".");
        }

        // The model argument is a lookup, not a second list: it runs through the same matcher spawn_agent uses, so whatever
        // finds a model here is also what a caller may pass there (exact id, a normalised spelling, a snapshot, or a fragment).
        // A provider left with nothing drops out of the answer entirely, rather than printing an empty block.
        var query = OptionalText(arguments, "model");
        var visible = new List<(ProviderModels Provider, List<string> Models)>(scope.Count);
        var total = 0;
        foreach (var provider in scope)
        {
            var models = new List<string>(provider.Models.Count);
            foreach (var model in provider.Models)
            {
                if (isModelHidden?.Invoke(model) != true)
                {
                    models.Add(model);
                }
            }

            if (query is not null)
            {
                var matched = Matches(query, provider);
                models.RemoveAll(model => !matched.Contains(model));
                if (models.Count == 0)
                {
                    continue;
                }
            }

            total += models.Count;
            visible.Add((provider, models));
        }

        if (query is not null && total == 0)
        {
            return Refused(
                $"no model matching '{query}'" + (filter is null ? string.Empty : $" in '{filter}'") +
                "; call models with provider=<id> or without 'model' to see what is served.");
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
            if (models.Count == 0)
            {
                builder.Append("  (no visible models)\n");
                continue;
            }

            var width = models.Max(static model => model.Length);
            foreach (var model in models)
            {
                if (lines >= MaxModelLines)
                {
                    truncated = true;
                    break;
                }

                builder.Append("  ").Append(model.PadRight(width)).Append("  thinking: ")
                    .Append(string.Join(", ", Steps(live, provider.ProviderId, model))).Append('\n');
                lines++;
            }
        }

        if (truncated)
        {
            var hidden = total - lines;
            builder.Append("  ... ").Append(hidden).Append(hidden == 1 ? " more model" : " more models")
                .Append(" not shown; pass provider=<id> or model=<fragment> to narrow the list.\n");
        }

        return new(new ToolResult(builder.ToString().TrimEnd()));
    }

    /// <summary>
    /// The models of one provider that <paramref name="query"/> names, through the same matcher <c>spawn_agent</c> resolves a
    /// model with. Ambiguous text yields every candidate: the answer shows them all and the caller picks, instead of a tool
    /// guessing which of two matching ids was meant.
    /// </summary>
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

    private static IReadOnlyList<string> Steps(ProviderCatalog live, string providerId, string model)
    {
        var steps = live.Find(providerId)?.ThinkingStepsFor(model);
        return steps is { Count: > 0 } ? [.. steps.Select(ThinkingEfforts.Name)] : ["off"];
    }

    private static string? OptionalText(JsonElement arguments, string name) =>
        ToolJson.OptionalString(arguments, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static ValueTask<ToolResult> Refused(string message) => new(new ToolResult(message, IsError: true));
}
