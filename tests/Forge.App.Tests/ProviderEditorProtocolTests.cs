using Forge.App.Providers;
using Forge.App.Settings;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The protocol picker in the add/edit dialog is the only way to reach a gateway that speaks Anthropic Messages or OpenAI
/// Responses, so what it decides is the whole of that feature: the definition it hands back names the wire protocol, the
/// stored entry (<c>providers[].protocol</c>) keeps it, and from there the request path, the model-list path and the cache
/// knobs follow (see forge-app「组合根 · 模型提供商」). These tests drive the dialog's own view model instead of the window:
/// the choice and the definition it produces are its contract, and the window binds to nothing else.
/// </summary>
public sealed class ProviderEditorProtocolTests
{
    private const string BaseUrl = "https://gateway.example/api/anthropic";
    private readonly string directory = TempDirectories.Create("forge-provider-editor-protocol-");

    private ProviderServices Services() =>
        new(Path.Combine(directory, "settings.json"), directory, new HttpClient());

    private static ProviderProtocolChoice Choice(ProviderEditorViewModel editor, ProviderProtocol protocol) =>
        editor.ProtocolChoices.Single(choice => choice.Protocol == protocol);

    private static ProviderEditorViewModel Custom(ProviderServices services, string name)
    {
        var editor = new ProviderEditorViewModel(services, definition: null, startPreset: ProviderPresets.Custom);
        editor.Name = name;
        editor.BaseUrl = BaseUrl;
        return editor;
    }

    [Fact]
    public void A_custom_provider_saves_the_protocol_it_picks()
    {
        var services = Services();
        using var editor = Custom(services, "anthropic-gateway");
        Assert.True(editor.CanChooseProtocol);

        editor.SelectedProtocol = Choice(editor, ProviderProtocol.Anthropic);
        var definition = editor.TryBuild();

        Assert.NotNull(definition);
        Assert.Equal(ProviderProtocol.Anthropic, definition!.Protocol);
        // The stored field is the same one hand-edited settings have always used, so nothing migrates.
        Assert.Equal(ProviderFactory.AnthropicKind, definition.ToDocument().Protocol);
        // Anthropic lists under the version segment its message path carries, and its cache knob is the one this build knows.
        Assert.Equal((BaseUrl + "/v1", "limit=1000"), ProviderModelListing.ListRequest(definition.Protocol, definition.BaseUrl));
        Assert.True(definition.SupportsPromptCacheTtl);
    }

    [Fact]
    public void An_edited_custom_provider_keeps_the_protocol_it_was_saved_with()
    {
        var services = Services();
        var stored = ProviderDefinition
            .FromPreset(ProviderPresets.Custom, "custom-openai-gateway", credentialKind: ProviderCredentialKind.ApiKey) with
        {
            DisplayName = "responses-gateway",
            Protocol = ProviderProtocol.OpenAiResponses,
            BaseUrl = BaseUrl,
        };

        using var editor = new ProviderEditorViewModel(services, stored);
        // Opening on the preset's protocol instead would silently re-point a working entry on the next save.
        Assert.Equal(ProviderProtocol.OpenAiResponses, editor.SelectedProtocol.Protocol);

        editor.Name = "responses-gateway-2";
        var definition = editor.TryBuild();

        Assert.NotNull(definition);
        Assert.Equal(ProviderProtocol.OpenAiResponses, definition!.Protocol);
        Assert.Equal("responses-gateway-2", definition.DisplayName);
    }

    [Fact]
    public void Changing_the_protocol_takes_back_a_passed_test()
    {
        var services = Services();
        var stored = ProviderDefinition
            .FromPreset(ProviderPresets.Custom, "custom-openai-gateway", credentialKind: ProviderCredentialKind.ApiKey) with
        {
            DisplayName = "gateway",
            BaseUrl = BaseUrl,
        };

        using var editor = new ProviderEditorViewModel(services, stored);
        // An entry that already works opens with its last test's verdict, so only a real endpoint change takes it back.
        Assert.Equal(ProviderTestState.Passed, editor.TestState);

        editor.SelectedProtocol = Choice(editor, ProviderProtocol.Anthropic);

        // Saving without testing would re-point a working entry at a different wire protocol on the strength of a test the
        // old endpoint passed.
        Assert.Equal(ProviderTestState.Untested, editor.TestState);
    }

    [Fact]
    public void A_built_in_vendor_has_no_protocol_choice()
    {
        var services = Services();
        var vendor = ProviderPresets.Find(ProviderPresets.OpenAiId)!;
        using var editor = new ProviderEditorViewModel(services, definition: null, startPreset: vendor);

        Assert.False(editor.CanChooseProtocol);
        var definition = editor.TryBuild();

        Assert.NotNull(definition);
        Assert.Equal(vendor.Protocol, definition!.Protocol);
    }
}
