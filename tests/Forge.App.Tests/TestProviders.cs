using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Providers;

namespace Forge.App.Tests;

/// <summary>
/// Registers the connected probe provider on a test <see cref="ProviderServices"/>: sending a session turn now requires a
/// configured provider, so every harness that sends registers one the same way the app does (a settings write and a reload).
/// </summary>
internal static class TestProviders
{
    public const string Model = "test-model";

    public static ProviderServices Configure(ProviderServices providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = "probe",
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = [Model],
                    DefaultModel = Model,
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        return providers;
    }
}
