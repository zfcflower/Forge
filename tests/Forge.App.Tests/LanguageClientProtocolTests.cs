using System.Text.Json.Nodes;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the language client says to a server over the wire, observed from a scripted server on the other end of a pipe:
/// the settings it pushes and answers with, the completion context it sends, and when it names a C# workspace.
/// </summary>
public sealed class LanguageClientProtocolTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);

    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-wire-").FullName;
    private readonly ScriptedServer server = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private Task<LspClient> ConnectAsync(LspClientOptions? options = null) =>
        LspClient.ConnectAsync(new ScriptedProcess(server), options, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Settings_are_pushed_after_the_handshake_and_answer_configuration_requests_by_section()
    {
        var settings = JsonNode.Parse("""{"implicitProjectConfiguration":{"checkJs":true},"flat.key":3}""");
        await using var client = await ConnectAsync(new LspClientOptions { Settings = settings });

        var pushed = await server.Received("workspace/didChangeConfiguration").WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        var answer = await server.ConfigurationAnswer.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        Assert.True(pushed.GetProperty("settings").GetProperty("implicitProjectConfiguration").GetProperty("checkJs").GetBoolean());
        Assert.Equal("[true,3,null]", answer.GetRawText());
    }

    [Fact]
    public async Task A_typed_trigger_character_travels_as_the_completion_context_and_Ctrl_Space_is_an_invoked_request()
    {
        await using var client = await ConnectAsync();
        var document = new TextDocument("a", Path.Combine(root, "a.js"));

        await client.RequestCompletionAsync(document, 1, ".", TestContext.Current.CancellationToken);
        await client.RequestCompletionAsync(document, 1, null, TestContext.Current.CancellationToken);

        var contexts = server.All("textDocument/completion").Select(parameters => parameters.GetProperty("context")).ToArray();
        Assert.Equal(2, contexts[0].GetProperty("triggerKind").GetInt32());
        Assert.Equal(".", contexts[0].GetProperty("triggerCharacter").GetString());
        Assert.Equal(1, contexts[1].GetProperty("triggerKind").GetInt32());
        Assert.False(contexts[1].TryGetProperty("triggerCharacter", out _));
    }

    [Fact]
    public async Task A_completion_item_the_server_withheld_its_import_for_is_resolved_into_that_edit()
    {
        await using var client = await ConnectAsync();
        var document = new TextDocument("Fo", Path.Combine(root, "a.ts"));
        var completion = await client.RequestCompletionAsync(document, 2, null, TestContext.Current.CancellationToken);
        var item = Assert.Single(completion.Items);

        Assert.True(item.NeedsResolve);
        var resolved = await client.ResolveCompletionAsync(item, TestContext.Current.CancellationToken);

        var edit = Assert.Single(resolved!.AdditionalTextEdits!);
        Assert.Equal("import { Foo } from './foo';\n", edit.NewText);
        Assert.Equal(new LspRange(new LspPosition(0, 0), new LspPosition(0, 0)), edit.Range);
        Assert.Equal(7, server.All("completionItem/resolve").Single().GetProperty("data").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Signature_help_names_the_active_parameter_span_for_offset_and_text_labels()
    {
        await using var client = await ConnectAsync();
        Assert.Equal(["(", ","], client.Capabilities.SignatureTriggerCharacters);
        var document = new TextDocument("add(1, ", Path.Combine(root, "a.ts"));

        var help = await client.RequestSignatureHelpAsync(document, 7, "(", retrigger: false, TestContext.Current.CancellationToken);

        var signature = Assert.Single(help!.Signatures);
        Assert.Equal(1, help.ActiveParameter);
        Assert.Equal([new LspRange1D(4, 13), new LspRange1D(15, 24)], signature.Parameters);
        Assert.Equal("b: number", signature.Label[signature.Parameters[1].Start..signature.Parameters[1].End]);
        var context = server.All("textDocument/signatureHelp").Single().GetProperty("context");
        Assert.Equal(2, context.GetProperty("triggerKind").GetInt32());
        Assert.Equal("(", context.GetProperty("triggerCharacter").GetString());
    }

    [Fact]
    public async Task Formatting_sends_the_indentation_options_and_returns_the_servers_edits()
    {
        await using var client = await ConnectAsync();
        var document = new TextDocument("a", Path.Combine(root, "a.ts"));

        var edits = await client.RequestFormattingAsync(document, null, tabSize: 4, insertSpaces: true, TestContext.Current.CancellationToken);

        Assert.Equal("x", Assert.Single(edits!).NewText);
        var options = server.All("textDocument/formatting").Single().GetProperty("options");
        Assert.Equal(4, options.GetProperty("tabSize").GetInt32());
        Assert.True(options.GetProperty("insertSpaces").GetBoolean());
    }

    [Fact]
    public async Task Document_highlights_and_workspace_symbols_are_read_with_their_ranges()
    {
        await using var client = await ConnectAsync();
        var document = new TextDocument("let abc\nabc", Path.Combine(root, "a.ts"));

        var highlights = await client.RequestDocumentHighlightsAsync(document, 7, TestContext.Current.CancellationToken);
        var symbols = await client.RequestWorkspaceSymbolsAsync("Wid", TestContext.Current.CancellationToken);

        Assert.Equal(2, highlights.Count);
        Assert.Equal(new LspPosition(1, 3), highlights[1].Range.End);
        var symbol = Assert.Single(symbols);
        Assert.Equal(("Widget", SymbolKind.Class, "Ui"), (symbol.Name, symbol.Kind, symbol.ContainerName));
        Assert.Equal(new LspPosition(3, 4), symbol.Range!.Value.Start);
        Assert.Equal("Wid", server.All("workspace/symbol").Single().GetProperty("query").GetString());
    }

    [Fact]
    public async Task A_servers_file_watch_registration_is_handed_over_even_though_it_arrives_during_the_handshake()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The relative patterns here are rooted at a drive letter.");
        var registered = new TaskCompletionSource<(string Id, IReadOnlyList<WatchedGlob> Globs)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await ConnectAsync(new LspClientOptions { WatchersRegistered = (id, globs) => registered.TrySetResult((id, globs)) });

        var (id, globs) = await registered.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        Assert.Equal("w1", id);
        // Plain strings stay as written; a relative pattern (base as a URI or as a workspace folder) becomes the absolute glob it means.
        Assert.Equal(
            [
                new WatchedGlob("**/*.cs", 7),
                new WatchedGlob("C:/pkgs/**", 1),
                new WatchedGlob("c:/obj dir/**/*.json", 7),
                new WatchedGlob("c:/ws/*.sln", 7),
            ],
            globs);
    }

    [Fact]
    public async Task Roslyn_is_told_to_open_the_solution_at_the_workspace_root()
    {
        var solution = Path.Combine(root, "Forge.slnx");
        File.WriteAllText(solution, string.Empty);
        await using var session = Session("dotnet", [@"C:\x\.roslyn\Microsoft.CodeAnalysis.LanguageServer.dll", "--stdio"]);

        await session.StartAsync(TestContext.Current.CancellationToken);

        var opened = await server.Received("solution/open").WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        Assert.Equal(LspUri.FromPath(solution), opened.GetProperty("solution").GetString());
    }

    [Fact]
    public async Task Roslyn_without_a_solution_is_told_to_open_the_projects_instead()
    {
        var project = Path.Combine(root, "App", "App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, string.Empty);
        await using var session = Session("dotnet", [@"C:\x\.roslyn\Microsoft.CodeAnalysis.LanguageServer.dll", "--stdio"]);

        await session.StartAsync(TestContext.Current.CancellationToken);

        var opened = await server.Received("project/open").WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        Assert.Equal([LspUri.FromPath(project)], opened.GetProperty("projects").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public async Task Another_C_sharp_server_is_not_sent_a_Roslyn_only_notification()
    {
        File.WriteAllText(Path.Combine(root, "Forge.slnx"), string.Empty);
        await using var session = Session("csharp-ls", []);

        await session.StartAsync(TestContext.Current.CancellationToken);
        await session.OpenAsync(new TextDocument("class A;", Path.Combine(root, "A.cs")), TestContext.Current.CancellationToken);
        await server.Received("textDocument/didOpen").WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        // Messages arrive in order, so a solution/open sent during the handshake would already be recorded.
        Assert.DoesNotContain("solution/open", server.Methods);
        Assert.DoesNotContain("project/open", server.Methods);
    }

    [Fact]
    public async Task Inlay_hints_with_string_labels_preserve_plain_and_markup_tooltips()
    {
        var inlayServer = new ScriptedServer
        {
            InlayHintResult = """
                [
                  {"position":{"line":0,"character":4},"label":"x:","kind":2,"paddingRight":true,"tooltip":"Parameter x"},
                  {"position":{"line":1,"character":8},"label":": string","kind":1,"paddingLeft":true,"tooltip":{"kind":"markdown","value":"**Inferred** `string`"}}
                ]
                """,
        };
        await using var client = await LspClient.ConnectAsync(new ScriptedProcess(inlayServer), ct: TestContext.Current.CancellationToken);
        var document = new TextDocument("add(1)\nlet name = \"a\"", Path.Combine(root, "a.ts"));

        var hints = await client.RequestInlayHintsAsync(
            document,
            new LspRange(new LspPosition(0, 0), new LspPosition(1, 14)),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, hints.Count);
        Assert.Equal(new LspPosition(0, 4), hints[0].Position);
        Assert.Equal("x:", hints[0].Label);
        Assert.Equal(InlayHintKind.Parameter, hints[0].Kind);
        Assert.False(hints[0].PaddingLeft);
        Assert.True(hints[0].PaddingRight);
        Assert.Equal("Parameter x", hints[0].Tooltip);
        Assert.Null(hints[0].Parts);
        Assert.False(hints[0].NeedsResolve);

        Assert.Equal(new LspPosition(1, 8), hints[1].Position);
        Assert.Equal(": string", hints[1].Label);
        Assert.Equal(InlayHintKind.Type, hints[1].Kind);
        Assert.True(hints[1].PaddingLeft);
        Assert.False(hints[1].PaddingRight);
        Assert.Equal("**Inferred** `string`", hints[1].Tooltip);
        Assert.Null(hints[1].Parts);
        Assert.False(hints[1].NeedsResolve);
    }

    [Fact]
    public async Task Inlay_hint_label_parts_keep_tooltips_and_locations_and_ignore_commands()
    {
        var inlayServer = new ScriptedServer
        {
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":3},
                    "kind":1,
                    "label":[
                      {
                        "value":"Foo",
                        "tooltip":"Part tooltip",
                        "location":{"uri":"file:///c%3A/src/Foo.cs","range":{"start":{"line":2,"character":4},"end":{"line":2,"character":7}}},
                        "command":{"title":"Open","command":"ext.open","arguments":[1]}
                      },
                      {
                        "value":": ",
                        "tooltip":{"kind":"markdown","value":"`separator`"}
                      },
                      {
                        "value":"Bar",
                        "location":{"uri":"file:///c%3A/src/Bar.cs","range":{"start":{"line":5,"character":1},"end":{"line":5,"character":4}}}
                      }
                    ]
                  }
                ]
                """,
        };
        await using var client = await LspClient.ConnectAsync(new ScriptedProcess(inlayServer), ct: TestContext.Current.CancellationToken);
        var document = new TextDocument("var x = f();", Path.Combine(root, "a.cs"));

        var hints = await client.RequestInlayHintsAsync(
            document,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 12)),
            TestContext.Current.CancellationToken);

        var hint = Assert.Single(hints);
        Assert.Equal("Foo: Bar", hint.Label);
        Assert.Equal(InlayHintKind.Type, hint.Kind);
        Assert.False(hint.NeedsResolve);
        Assert.Equal(
            [
                new InlayHintLabelPart(
                    "Foo",
                    "Part tooltip",
                    new LspLocation("file:///c%3A/src/Foo.cs", new LspRange(new LspPosition(2, 4), new LspPosition(2, 7)))),
                new InlayHintLabelPart(": ", "`separator`", null),
                new InlayHintLabelPart(
                    "Bar",
                    null,
                    new LspLocation("file:///c%3A/src/Bar.cs", new LspRange(new LspPosition(5, 1), new LspPosition(5, 4)))),
            ],
            hint.Parts);
    }

    [Fact]
    public async Task Empty_inlay_hint_label_resolves_into_multi_part_label_with_tooltip_and_location()
    {
        var inlayServer = new ScriptedServer
        {
            InlayHintResult = """[{"position":{"line":0,"character":2},"label":"","kind":1,"data":{"id":42}}]""",
            InlayHintResolveResult = """
                {
                  "position":{"line":0,"character":2},
                  "kind":1,
                  "paddingLeft":true,
                  "data":{"id":42},
                  "label":[
                    {"value":": ","tooltip":"colon"},
                    {
                      "value":"Widget",
                      "tooltip":{"kind":"plaintext","value":"Type Widget"},
                      "location":{"uri":"file:///c%3A/src/Widget.cs","range":{"start":{"line":1,"character":6},"end":{"line":1,"character":12}}}
                    }
                  ]
                }
                """,
        };
        await using var client = await LspClient.ConnectAsync(new ScriptedProcess(inlayServer), ct: TestContext.Current.CancellationToken);
        var document = new TextDocument("var w = make();", Path.Combine(root, "a.cs"));

        var hints = await client.RequestInlayHintsAsync(
            document,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 15)),
            TestContext.Current.CancellationToken);

        var hint = Assert.Single(hints);
        Assert.True(hint.NeedsResolve);
        Assert.Equal(string.Empty, hint.Label);

        var resolved = await client.ResolveInlayHintAsync(hint, TestContext.Current.CancellationToken);

        Assert.NotNull(resolved);
        Assert.False(resolved!.NeedsResolve);
        Assert.Equal(": Widget", resolved.Label);
        Assert.Equal(InlayHintKind.Type, resolved.Kind);
        Assert.True(resolved.PaddingLeft);
        Assert.Equal(
            [
                new InlayHintLabelPart(": ", "colon", null),
                new InlayHintLabelPart(
                    "Widget",
                    "Type Widget",
                    new LspLocation("file:///c%3A/src/Widget.cs", new LspRange(new LspPosition(1, 6), new LspPosition(1, 12)))),
            ],
            resolved.Parts);
        Assert.Equal(42, inlayServer.All("inlayHint/resolve").Single().GetProperty("data").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Malformed_inlay_hint_part_locations_become_null_without_dropping_the_part()
    {
        var inlayServer = new ScriptedServer
        {
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":0},
                    "label":[
                      {"value":"a","tooltip":"missing range","location":{"uri":"file:///c%3A/a.cs"}},
                      {"value":"b","location":{"uri":"","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}}}},
                      {"value":"c","location":{"uri":"file:///c%3A/c.cs","range":{"start":{"line":3,"character":5},"end":{"line":3,"character":2}}}}
                    ]
                  }
                ]
                """,
        };
        await using var client = await LspClient.ConnectAsync(new ScriptedProcess(inlayServer), ct: TestContext.Current.CancellationToken);
        var document = new TextDocument("abc", Path.Combine(root, "a.cs"));

        var hints = await client.RequestInlayHintsAsync(
            document,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 3)),
            TestContext.Current.CancellationToken);

        var hint = Assert.Single(hints);
        Assert.Equal("abc", hint.Label);
        Assert.Equal(
            [
                new InlayHintLabelPart("a", "missing range", null),
                new InlayHintLabelPart("b", null, null),
                new InlayHintLabelPart("c", null, null),
            ],
            hint.Parts);
    }

    private LanguageSession Session(string command, string[] arguments) =>
        new(
            new LanguageServerLaunch(command, arguments),
            new LanguageSessionOptions
            {
                WorkspacePath = root,
                LanguageId = "csharp",
                ProcessFactory = (_, _) => new ScriptedProcess(server),
            });
}
