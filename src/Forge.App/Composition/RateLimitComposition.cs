using System.ComponentModel;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.Core.Providers;

namespace Forge.App.Composition;

/// <summary>
/// The local per-provider budget: publishing the user's numbers into <see cref="ProviderRateLimiter.Shared"/>, which every
/// model request is acquired from (the retry middleware already defaults to it).
/// <para>
/// The switches and the global numbers are edited on the provider page (they are properties of this connection set, not a
/// page of their own), and a provider's own ceilings live in its <c>providers.items[]</c> entry, so the policy is built from
/// two sources: the preferences for the global numbers, the live catalogue for the overrides. Publishing therefore happens
/// at four moments: here, so a session that starts before the preferences have been read is not given the loose defaults
/// as its policy; from <see cref="AppComposition.InitializeWorkbenchAsync"/> once the file has been read, because
/// <see cref="AppPreferences.ApplyLoaded"/> deliberately raises no change notification (the same pattern the appearance
/// feature uses); on every change of one of the four global values; and whenever the provider catalogue changes, because a
/// provider's own ceilings are part of its definition.
/// </para>
/// </summary>
internal static class RateLimitComposition
{
    /// <summary>The catalogue to read the per-provider ceilings from; null until the composition has registered.</summary>
    private static ProviderServices? providers;

    /// <summary>The live preferences the global numbers come from; null until the composition has registered.</summary>
    private static AppPreferences? preferences;

    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        providers = composition.Providers;
        preferences = composition.Preferences;
        providers.Changed += OnProvidersChanged;
        preferences.PropertyChanged += OnPreferenceChanged;
        Publish(preferences, providers.Catalog);
    }

    /// <summary>
    /// Publishes the policy the limiter should enforce. <see cref="ProviderRateLimiter.Publish"/> reconfigures the buckets that
    /// already exist in place, so a lowered ceiling takes effect on the next request without rebuilding a provider; a policy
    /// change can therefore arrive from any thread and needs no dispatcher.
    /// </summary>
    public static void Publish(AppPreferences preferences, ProviderCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ProviderRateLimiter.Shared.Publish(new ProviderRateLimitPolicy
        {
            Enabled = preferences.RateLimitEnabled,
            RequestsPerMinute = preferences.RateLimitRequestsPerMinute,
            TokensPerMinute = preferences.RateLimitTokensPerMinute,
            AutomationGap = TimeSpan.FromSeconds(preferences.RateLimitAutomationGapSeconds),
            Overrides = Overrides(catalog ?? providers?.Catalog),
        });
    }

    /// <summary>
    /// The per-provider ceilings the provider entries carry, keyed by provider id. Built on every publish from the live
    /// catalogue, so an entry added, changed or cleared reaches the provider that is already running.
    /// </summary>
    private static IReadOnlyDictionary<string, ProviderRateLimitLimits> Overrides(ProviderCatalog? catalog)
    {
        if (catalog is null || catalog.Providers.Count == 0)
        {
            return ProviderRateLimitPolicy.NoOverrides;
        }

        var overrides = new Dictionary<string, ProviderRateLimitLimits>(StringComparer.Ordinal);
        foreach (var provider in catalog.Providers)
        {
            var definition = provider.Definition;
            if (definition.RequestsPerMinute is null && definition.TokensPerMinute is null)
            {
                continue;
            }

            overrides[definition.Id] = new ProviderRateLimitLimits(definition.RequestsPerMinute, definition.TokensPerMinute);
        }

        return overrides.Count == 0 ? ProviderRateLimitPolicy.NoOverrides : overrides;
    }

    private static void OnPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is AppPreferences preferences && IsRateLimitProperty(e.PropertyName))
        {
            Publish(preferences, providers?.Catalog);
        }
    }

    private static void OnProvidersChanged(object? sender, EventArgs e)
    {
        if (providers is { } services && preferences is { } current)
        {
            Publish(current, services.Catalog);
        }
    }

    private static bool IsRateLimitProperty(string? name) => name switch
    {
        nameof(AppPreferences.RateLimitEnabled) => true,
        nameof(AppPreferences.RateLimitRequestsPerMinute) => true,
        nameof(AppPreferences.RateLimitTokensPerMinute) => true,
        nameof(AppPreferences.RateLimitAutomationGapSeconds) => true,
        _ => false,
    };
}
