#nullable enable
using Forge.App.Providers;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ModelCatalogStrings
{
    /// <summary>"Updated 2026-11-12 05:00" — the local time of the fetch.</summary>
    public static string UpdatedAt(DateTimeOffset moment) =>
        ModelCatalogUpdated(moment.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

    /// <summary>"235 providers · 8 993 models".</summary>
    public static string Counts(int providers, int models) => ModelCatalogCounts(        providers.ToString(CultureInfo.InvariantCulture),         models.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The one sentence a refresh reports to the run history or the settings row: what happened, what the catalog holds
    /// now, and — when some provider's own list call failed — how many did.
    /// </summary>
    public static string Summary(ModelCatalogRefreshResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var head = result.Outcome switch
        {
            ModelCatalogRefreshOutcome.Updated => ModelCatalogUpdatedSummary(                result.ProviderCount.ToString(CultureInfo.InvariantCulture),                 result.ModelCount.ToString(CultureInfo.InvariantCulture)),
            ModelCatalogRefreshOutcome.NotModified => ModelCatalogUnchanged,
            ModelCatalogRefreshOutcome.Skipped => ModelCatalogSkippedToday,
            _ => ModelCatalogFailed(result.Failure ?? string.Empty),
        };

        if (result.ProviderLists > 0)
        {
            head += ModelCatalogProviderLists(result.ProviderLists.ToString(CultureInfo.InvariantCulture));
        }

        if (result.ProviderProblems is { Count: > 0 } problems)
        {
            head += ModelCatalogProviderProblem(                problems.Count.ToString(CultureInfo.InvariantCulture),                 problems[0]);
        }

        return head;
    }

}