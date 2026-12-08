using System.Text.Json.Nodes;
using Forge.Abstractions;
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
        Assert.Equal(
            (BaseUrl + "/v1", "limit=1000", ModelListingShape.OpenAi),
            ProviderModelListing.ListRequest(definition.Protocol, definition.BaseUrl));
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

/// <summary>
/// A Vertex AI entry carries two settings no other provider has. They decide the host every request goes to, so a missing
/// one is refused at save time rather than discovered as a 404 on a guessed address, and the stored pair has to survive a
/// write and a read unchanged.
/// </summary>
public sealed class ProviderVertexSettingsTests
{
    private readonly string directory = TempDirectories.Create("forge-provider-vertex-");

    private ProviderServices Services() =>
        new(Path.Combine(directory, "settings.json"), directory, new HttpClient());

    private static ProviderEditorViewModel Vertex(ProviderServices services)
    {
        var editor = new ProviderEditorViewModel(
            services,
            definition: null,
            startPreset: ProviderPresets.Find(ProviderPresets.VertexId));
        Assert.True(editor.ShowsVertex);
        return editor;
    }

    [Fact]
    public void A_vertex_entry_without_a_project_or_a_location_cannot_be_saved()
    {
        var services = Services();
        using var editor = Vertex(services);

        Assert.Null(editor.TryBuild());
        Assert.True(editor.HasVertexError);

        editor.Project = "acme-prod";
        // One of the two is not enough: the host carries the location and the path carries both.
        Assert.Null(editor.TryBuild());
        Assert.True(editor.HasVertexError);

        editor.Location = "us-central1";
        var definition = editor.TryBuild();

        Assert.NotNull(definition);
        Assert.False(editor.HasVertexError);
        Assert.Equal(("acme-prod", "us-central1"), (definition!.Project, definition.Location));
        Assert.Equal(ProviderProtocol.GoogleGemini, definition.Protocol);
        // The stored kind is the protocol every Google entry speaks; Vertex is the preset, not a second wire format.
        Assert.Equal(ProviderFactory.GoogleGeminiKind, definition.ToDocument().Protocol);
        Assert.True(definition.IsVertex);
        Assert.Equal(new GoogleWire("acme-prod", "us-central1"), definition.Google);
    }

    [Fact]
    public void The_project_and_the_location_survive_a_write_and_a_read()
    {
        var services = Services();
        using var editor = Vertex(services);
        editor.Project = "acme-prod";
        editor.Location = "europe-west4";
        var saved = editor.TryBuild()!;

        var document = saved.ToDocument();
        Assert.Equal(("acme-prod", "europe-west4"), (document.Project, document.Location));

        var reloaded = ProviderDefinition.FromDocument(document, saved.Id);

        Assert.Equal(ProviderProtocol.GoogleGemini, reloaded.Protocol);
        Assert.Equal(("acme-prod", "europe-west4"), (reloaded.Project, reloaded.Location));
        Assert.Equal(new GoogleWire("acme-prod", "europe-west4"), reloaded.Google);

        // Editing an existing entry opens on what was stored, and saving it again does not drop the pair.
        using var reopened = new ProviderEditorViewModel(services, reloaded);
        Assert.Equal(("acme-prod", "europe-west4"), (reopened.Project, reopened.Location));
        Assert.Equal(("acme-prod", "europe-west4"), (reopened.TryBuild()!.Project, reopened.TryBuild()!.Location));
    }

    [Fact]
    public void An_entry_that_is_not_vertex_stores_neither_field()
    {
        var services = Services();
        using var editor = new ProviderEditorViewModel(
            services,
            definition: null,
            startPreset: ProviderPresets.Find(ProviderPresets.GoogleGeminiId));

        Assert.False(editor.ShowsVertex);
        var definition = editor.TryBuild();

        Assert.NotNull(definition);
        Assert.Null(definition!.Project);
        Assert.Null(definition.Location);
        Assert.Null(definition.Google);
        // A field that was never set is not written, so an old settings.json keeps its shape.
        Assert.Null(definition.ToDocument().Project);
        Assert.Null(definition.ToDocument().Location);
        // The Gemini API's own address: the model path hangs below it and no host is derived.
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta",
            GoogleEndpoints.ListingRoot(definition.BaseUrl, definition.Google));
    }

    [Fact]
    public void The_two_fields_reach_settings_json_and_come_back_and_are_absent_for_every_other_provider()
    {
        var settings = Path.Combine(directory, "settings.json");
        var services = new ProviderServices(settings, directory, new HttpClient());
        var vertex = Vertex(services);
        vertex.Name = "vertex";
        vertex.Project = "acme-prod";
        vertex.Location = "us-central1";
        var saved = vertex.TryBuild()!;
        vertex.Dispose();

        // The plain Google entry written beside it: its row must not gain the two keys.
        var plain = ProviderDefinition
            .FromPreset(ProviderPresets.Find(ProviderPresets.GoogleGeminiId)!, "gemini", credentialKind: ProviderCredentialKind.ApiKey) with
        {
            DisplayName = "gemini",
        };
        services.Store.Save([saved, plain], saved.Id, ContextWindowDefault.Empty);

        var root = JsonNode.Parse(File.ReadAllText(settings))!.AsObject();
        var items = root["providers"]!["items"]!.AsArray();
        var vertexRow = items.Single(item => (string?)item!["id"] == saved.Id)!.AsObject();
        Assert.Equal(("acme-prod", "us-central1"), ((string?)vertexRow["project"], (string?)vertexRow["location"]));
        var plainRow = items.Single(item => (string?)item!["id"] == "gemini")!.AsObject();
        Assert.False(plainRow.ContainsKey("project"));
        Assert.False(plainRow.ContainsKey("location"));

        // Reading the file back is what the next launch does; both halves have to arrive intact or the requests go elsewhere.
        var reloaded = services.Reload().Find(saved.Id)!.Definition;
        Assert.Equal(("acme-prod", "us-central1"), (reloaded.Project, reloaded.Location));
        Assert.Equal(new GoogleWire("acme-prod", "us-central1"), reloaded.Google);
        Assert.Equal(ProviderProtocol.GoogleGemini, reloaded.Protocol);
        Assert.Null(services.Catalog.Find("gemini")!.Definition.Google);
    }
}
