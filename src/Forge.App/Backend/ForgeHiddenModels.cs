namespace Forge.App.Backend;

/// <summary>
/// Which models the user hid from the pickers. Hiding is per provider: one model id served by two providers is two
/// models, so hiding it on one gateway leaves it visible on the other.
/// </summary>
internal static class ForgeHiddenModels
{
    public static bool Contains(IReadOnlyDictionary<string, string[]>? hidden, string? providerId, string? modelId)
    {
        if (hidden is null || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        if (!hidden.TryGetValue(providerId, out var models))
        {
            return false;
        }

        for (var i = 0; i < models.Length; i++)
        {
            if (string.Equals(models[i], modelId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The models hidden on one provider, empty when that provider hides nothing.</summary>
    public static string[] ForProvider(IReadOnlyDictionary<string, string[]>? hidden, string? providerId) =>
        hidden is not null && !string.IsNullOrWhiteSpace(providerId) && hidden.TryGetValue(providerId, out var models)
            ? models
            : [];

    /// <summary>Replaces one provider's hidden list, dropping the provider when it hides nothing.</summary>
    public static IReadOnlyDictionary<string, string[]> WithProvider(
        IReadOnlyDictionary<string, string[]>? hidden,
        string providerId,
        IEnumerable<string> models)
    {
        var next = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (hidden is not null)
        {
            foreach (var (id, names) in hidden)
            {
                next[id] = names;
            }
        }

        var kept = models
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        if (kept.Length == 0)
        {
            next.Remove(providerId);
        }
        else
        {
            next[providerId] = kept;
        }

        return next;
    }
}
