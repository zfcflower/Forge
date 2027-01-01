using Forge.Abstractions;

namespace Forge.App.Backend;

/// <summary>The parsed <c>modelCatalog.defaultContextWindow</c>: an absolute token count, or a share of a model's own window.</summary>
internal readonly record struct ForgeWindowDefault(int Tokens, int Percent);

/// <summary>Who stated the context window the resolved metadata ended up with.</summary>
internal enum ForgeWindowOrigin
{
    /// <summary>Nobody stated one: the window is unknown and only <see cref="ForgeModelWindow.Usable"/> budgets a figure.</summary>
    Fallback,

    /// <summary>The model's own entry — the catalogue snapshot, else what the provider reported.</summary>
    Model,

    /// <summary>The global <c>modelCatalog.defaultContextWindow</c> setting.</summary>
    Global,

    /// <summary>The user's per-model override.</summary>
    Override,
}

/// <summary>Resolved model metadata together with where its context window came from.</summary>
internal readonly record struct ForgeEffectiveModel(ModelMetadata Metadata, ForgeWindowOrigin WindowOrigin);

/// <summary>
/// The one rule for the numbers a model's metadata really ends up with. Every surface — compaction, the composer gauge,
/// the sub-agent readout, the settings model table and the model picker — asks this class, so a window a user typed is
/// the window the app uses instead of a second number computed somewhere else.
/// </summary>
internal static class ForgeModelWindow
{
    /// <summary>
    /// The window a request is budgeted against when neither the catalogue, the provider nor the user names one: the
    /// figure the old <c>ForgeConfiguredModel.ContextWindowTokens</c> fell back to.
    /// </summary>
    public const int UnknownTokens = 200_000;

    public static ForgeWindowDefault Parse(string? text) =>
        ForgeSettingsStore.TryParseContextWindowDefaultText(text, out var tokens, out var percent)
            ? new ForgeWindowDefault(tokens, percent)
            : default;

    public static ForgeWindowDefault ReadDefault(string settingsPath) =>
        Parse(ForgeSettingsStore.LoadModelCatalogSettings(settingsPath).DefaultContextWindow);

    /// <summary>
    /// Applies the global default window to already-resolved metadata (catalogue → what the provider reported → the
    /// user's per-model override) and says where the window came from. A per-model override that names its own window
    /// wins and the global default leaves it alone; otherwise an absolute global count wins over a percentage, and a
    /// percentage scales whatever window was resolved. A window nobody stated stays <c>null</c> here — surfaces that
    /// show a number must not present the fallback as if it were known; only <see cref="Usable"/> budgets it.
    /// </summary>
    public static ForgeEffectiveModel Apply(ModelMetadata resolved, bool overrideNamesWindow, ForgeWindowDefault global)
    {
        if (overrideNamesWindow)
        {
            return new ForgeEffectiveModel(resolved, ForgeWindowOrigin.Override);
        }

        if (global.Tokens > 0)
        {
            return new ForgeEffectiveModel(WithWindow(resolved, global.Tokens), ForgeWindowOrigin.Global);
        }

        if (global.Percent > 0 && resolved.ContextWindow is { } own && own > 0)
        {
            return new ForgeEffectiveModel(WithWindow(resolved, Scale(own, global.Percent)), ForgeWindowOrigin.Global);
        }

        return resolved.ContextWindow is > 0
            ? new ForgeEffectiveModel(resolved, ForgeWindowOrigin.Model)
            : new ForgeEffectiveModel(resolved, ForgeWindowOrigin.Fallback);
    }

    /// <summary>
    /// The window a prompt is budgeted against: the model's input limit and its context window, whichever is smaller,
    /// and <see cref="UnknownTokens"/> when neither is known.
    /// </summary>
    public static int Usable(ModelMetadata metadata)
    {
        var input = metadata.InputLimit is > 0 ? metadata.InputLimit : null;
        var context = metadata.ContextWindow is > 0 ? metadata.ContextWindow : null;
        return input is { } limit && context is { } window ? Math.Min(limit, window) : input ?? context ?? UnknownTokens;
    }

    /// <summary>The user's per-model override as metadata, or null when the override says nothing about metadata.</summary>
    public static ModelMetadata? OverrideMetadata(ForgeModelMetaOverride? entry)
    {
        if (entry is null || entry.IsEmpty)
        {
            return null;
        }

        var pricing = entry.Input is not null || entry.Output is not null
            ? new ModelPricing(entry.Input ?? 0, entry.Output ?? 0, entry.CacheRead ?? 0, entry.CacheWrite ?? 0)
            : null;
        var metadata = new ModelMetadata(
            entry.ContextWindow is > 0 ? entry.ContextWindow : null,
            pricing,
            entry.MaxOutputTokens is > 0 ? entry.MaxOutputTokens : null)
        {
            Capabilities = entry.SystemUpdates is { } systemUpdates
                ? new ModelCapabilities(null, null) { SystemUpdates = systemUpdates }
                : null,
            NativeCompaction = entry.CompactionNative,
        };
        return metadata.IsKnown ? metadata : null;
    }

    private static ModelMetadata WithWindow(ModelMetadata metadata, int window) =>
        metadata.ContextWindow == window ? metadata : metadata with { ContextWindow = window };

    private static int Scale(int window, int percent)
    {
        var scaled = (long)window * percent / 100;
        return scaled < 1 ? 1 : (int)Math.Min(scaled, int.MaxValue);
    }
}
