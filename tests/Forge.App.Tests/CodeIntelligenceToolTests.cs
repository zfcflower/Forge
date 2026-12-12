using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The five code-intelligence tools (forge-app-agents). What they promise is the routing a lexical search cannot do — an exact
/// symbol, its container and its kind — and the position contract that makes that possible from what a model actually has:
/// it names the file, the line and the identifier, never a column. The column is therefore the tool's own arithmetic, and a
/// wrong one silently asks the server about a different token, so it is pinned here against the request the server receives.
/// </summary>
public sealed class CodeIntelligenceToolTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-code-intel-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string Make(string relative, string content)
    {
        var path = Path.Combine(workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<(IReadOnlyList<ITool> Tools, FakeLspServer Server, LanguageSessionPool Pool)> StartAsync(
        FakeLspServer server)
    {
        var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FakeProcess(server),
        });
        return (CodeIntelligenceTools.Create(pool, () => ToolOptions.Default), server, pool);
    }

    private static ITool Tool(IReadOnlyList<ITool> tools, string name) =>
        tools.Single(tool => tool.Definition.Name == name);

    private static ToolContext Context(string workspace) => new("session", workspace);

    [Fact]
    public async Task Goto_definition_asks_about_the_column_the_identifier_occupies()
    {
        Make("caller.cs", "class C\n{\n    void M() { var v = Compute(1); }\n}\nclass D { }\n");
        var implUri = LspUri.FromPath(Make("impl.cs", "\n    int Compute(int x) => x;\n"));

        using var server = new FakeLspServer
        {
            DefinitionResult = _ => "[{\"uri\":\"" + implUri
                + "\",\"range\":{\"start\":{\"line\":1,\"character\":4},\"end\":{\"line\":1,\"character\":10}}}]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":3,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        // A workspace-relative location, 1-based on both axes, exactly where impl.cs declares it.
        Assert.Equal("impl.cs:2:5", result.Content);

        // And the request carried the identifier's own offset: "    void M() { var v = " is 23 characters, so Compute
        // starts at character 23 of line 2 (0-based), which the server would otherwise have had to guess.
        var asked = Assert.Single(server.Requests, request => request.Method == "textDocument/definition");
        using var parameters = JsonDocument.Parse(asked.ParamsJson);
        var position = parameters.RootElement.GetProperty("position");
        Assert.Equal(2, position.GetProperty("line").GetInt32());
        Assert.Equal(23, position.GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task Goto_definition_refuses_a_line_without_the_identifier_instead_of_asking_about_another_token()
    {
        // forge-app-agents/R3
        Make("caller.cs", "class C\n{\n    void M() { var v = Compute(1); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":2,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("goto_definition: 'Compute' is not on line 2 of 'caller.cs': {", result.Content);
        // Nothing was asked: a position on a line that does not hold the identifier would be a different question.
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/definition");
    }

    [Fact]
    public async Task Goto_definition_reports_a_line_past_the_end_rather_than_a_missing_symbol()
    {
        Make("caller.cs", "class C\n{\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":99,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("goto_definition: line 99 is past the end of 'caller.cs' (4 lines).", result.Content);
    }

    [Fact]
    public async Task File_outline_prints_nesting_and_one_based_lines()
    {
        Make("shape.cs", "namespace N\n{\n    class Outer\n    {\n        void Inner() { }\n    }\n}\n");
        using var server = new FakeLspServer
        {
            DocumentSymbols = """
                [
                  {"name":"N","kind":3,"range":{"start":{"line":0,"character":0},"end":{"line":7,"character":0}},
                   "selectionRange":{"start":{"line":0,"character":10},"end":{"line":0,"character":11}},
                   "children":[
                     {"name":"Outer","kind":5,"detail":"class Outer",
                      "range":{"start":{"line":2,"character":4},"end":{"line":6,"character":5}},
                      "selectionRange":{"start":{"line":2,"character":10},"end":{"line":2,"character":15}},
                      "children":[
                        {"name":"Inner","kind":6,"detail":"void Inner()",
                         "range":{"start":{"line":4,"character":8},"end":{"line":4,"character":24}},
                         "selectionRange":{"start":{"line":4,"character":13},"end":{"line":4,"character":18}},"children":[]}
                      ]}
                   ]}
                ]
                """,
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "file_outline").InvokeAsync(
            new ToolCall("call", "file_outline", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            [
                "    1  N  [namespace]",
                "    3    Outer  [class]  class Outer",
                "    5      Inner  [method]  void Inner()",
            ],
            result.Content.Split('\n'));
    }

    [Fact]
    public async Task The_answer_budget_is_the_inline_budget_the_user_edits()
    {
        // forge-app-agents/R6: the five tools read ToolOptions.ReadMaxChars - the one number the settings page edits
        // (chatArtifactSpillChars) and the loop spills at - instead of a constant of their own, and a cut answer says how many
        // were left out. A private cap would cut an answer the user had already paid for, and the two numbers would disagree
        // with nothing to notice.
        var (_, server, pool) = await StartAsync(new FakeLspServer
        {
            WorkspaceSymbols = "["
                + string.Join(
                    ',',
                    Enumerable.Range(0, 40).Select(index =>
                        "{\"name\":\"Member" + index + "\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\""
                        + LspUri.FromPath(Path.Combine(workspace, "shape.cs"))
                        + "\",\"range\":{\"start\":{\"line\":0,\"character\":0},\"end\":{\"line\":0,\"character\":5}}}}"))
                + "]",
        });
        await using var _ = pool;

        // Two readings of one budget, over one server: a second pool would start a second process on the same pipes.
        var call = new ToolCall("call", "find_symbol", """{"query":"Member"}""");
        ITool Tight() => Tool(
            CodeIntelligenceTools.Create(pool, () => ToolOptions.Default with { ReadMaxChars = 1_000 }),
            "find_symbol");
        ITool Roomy() => Tool(
            CodeIntelligenceTools.Create(pool, () => ToolOptions.Default with { ReadMaxChars = 100_000 }),
            "find_symbol");

        var cut = await Tight().InvokeAsync(call, Context(workspace), TestContext.Current.CancellationToken);
        var whole = await Roomy().InvokeAsync(call, Context(workspace), TestContext.Current.CancellationToken);

        Assert.False(cut.IsError, cut.Content);
        Assert.False(whole.IsError, whole.Content);
        Assert.Matches(@"\[--- \d+ more not shown · narrow the question ---\]$", cut.Content.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("more not shown", whole.Content, StringComparison.Ordinal);
        Assert.False(server.Requests.Count == 0);
    }

    [Fact]
    public async Task Find_symbol_reports_the_container_and_keeps_the_full_first_answer()
    {
        var file = Make("src/symbols.cs", "class Holder { void Member() { } }\n");
        var symbolUri = LspUri.FromPath(file);
        using var server = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\""
                + symbolUri
                + "\",\"range\":{\"start\":{\"line\":0,\"character\":20},\"end\":{\"line\":0,\"character\":26}}}}]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("src/symbols.cs:1:21 method Member (in Holder)", result.Content);
    }

    [Fact]
    public async Task Find_references_orders_by_line_number_not_by_the_rendered_text()
    {
        // forge-app-agents/R7: the server returns references in its own order, and a lexical sort of the rendered
        // "path:line:col" puts line 10 before line 2. References are ordered by path, then by line and column numerically.
        var file = Make("caller.cs", "class C\n{\n    void M() { Use(); Use(); }\n}\n");
        var uri = LspUri.FromPath(file);
        string At(int line, int character) =>
            "{\"uri\":\"" + uri + "\",\"range\":{\"start\":{\"line\":" + line + ",\"character\":" + character
            + "},\"end\":{\"line\":" + line + ",\"character\":" + (character + 3) + "}}}";

        using var server = new FakeLspServer
        {
            // Deliberately out of order, and with line 10 before line 2 as a lexical sort would leave them.
            References = "[" + At(9, 4) + "," + At(2, 24) + "," + At(2, 5) + "]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Use"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            ["caller.cs:3:6", "caller.cs:3:25", "caller.cs:10:5"],
            result.Content.Split('\n'));
    }

    [Fact]
    public async Task Hover_prints_the_servers_markup_trimmed_of_blank_lines()
    {
        // forge-app-agents: hover is the one-line answer to "what does this take" that used to cost a whole file read.
        Make("caller.cs", "class C\n{\n    void M() { Compute(1); }\n}\n");
        using var server = new FakeLspServer
        {
            HoverResult = """{"contents":{"kind":"markdown","value":"\n```csharp\nint Compute(int x)\n```\n\nAdds one thing to another.\n\n"},"range":{"start":{"line":1,"character":4},"end":{"line":1,"character":11}}}""",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "hover").InvokeAsync(
            new ToolCall("call", "hover", """{"path":"caller.cs","line":3,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        // The markup as the server wrote it, minus the blank lines at either end: markdown structure is what makes it read.
        Assert.Equal(
            [
                "```csharp",
                "int Compute(int x)",
                "```",
                "",
                "Adds one thing to another.",
            ],
            result.Content.Split('\n'));

        // The request carried the identifier's own offset, like the other position tools: "    void M() { " is 15 characters,
        // so Compute starts at character 15 of line 2 (0-based).
        var asked = Assert.Single(server.Requests, request => request.Method == "textDocument/hover");
        using var parameters = JsonDocument.Parse(asked.ParamsJson);
        Assert.Equal(15, parameters.RootElement.GetProperty("position").GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task Hover_reports_an_empty_answer_as_what_it_is()
    {
        // A null hover is not an empty string: the server resolved the place but has nothing to say, and the model must not
        // read that as "this symbol is blank".
        Make("caller.cs", "class C\n{\n    void M() { Compute(1); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "hover").InvokeAsync(
            new ToolCall("call", "hover", """{"path":"caller.cs","line":3,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "no hover information for 'Compute' at caller.cs:3:16. The server answers only for a symbol it has resolved; "
            + "`goto_definition` may still find the declaration.",
            result.Content);
    }

    [Fact]
    public async Task An_optional_column_picks_the_second_occurrence_of_a_name_on_one_line()
    {
        // forge-app-agents/R3: `x = x + 1` is the case the first-occurrence rule cannot answer, and the column is what the
        // caller adds to say "the second one".
        Make("caller.cs", "class C\n{\n    void M() { this.Value = Value; }\n}\n");
        using var server = new FakeLspServer
        {
            DefinitionResult = _ => "[]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        // Without a column: the first Value, which is the field assignment target.
        await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":3,"symbol":"Value"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        // With one: the second Value, whose 1-based column on that line is 29.
        await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":3,"symbol":"Value","column":29}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        var asked = server.Requests
            .Where(request => request.Method == "textDocument/definition")
            .Select(request => JsonElement.Parse(request.ParamsJson).GetProperty("position").GetProperty("character").GetInt32())
            .ToArray();
        Assert.Equal([20, 28], asked);
    }

    [Fact]
    public async Task A_column_that_holds_no_such_identifier_is_an_argument_error()
    {
        // The column narrows a line, it does not override it: a typo must not turn into a question about a neighbour token.
        Make("caller.cs", "class C\n{\n    void M() { Compute(1); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "goto_definition").InvokeAsync(
            new ToolCall("call", "goto_definition", """{"path":"caller.cs","line":3,"symbol":"Compute","column":5}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("goto_definition: 'Compute' does not occur at column 5 on line 3 of 'caller.cs'.", result.Content);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/definition");
    }

    [Fact]
    public async Task A_document_left_open_by_an_earlier_call_is_refreshed_when_the_file_changed()
    {
        // forge-app-agents/R2: a document the session already holds carries the text it was opened with. Reusing it without
        // comparing would answer about text the file no longer contains - the staleness this family cuts at the root.
        // The outline call leaves nothing behind (it closes what it opened), so the second call is given a hand-made document
        // for the same path: the state an editor tab leaves in the session.
        var path = Make("shape.cs", "class Before { }\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var (session, reason) = await SessionForTestAsync(pool, workspace, path);
        Assert.Null(reason);
        var held = new TextDocument("class Before { }\n", path);
        await session!.OpenAsync(held, TestContext.Current.CancellationToken);

        // The file changes on disk, and the session's copy is what a stale answer would be computed from.
        await File.WriteAllTextAsync(path, "class After { }\n", TestContext.Current.CancellationToken);

        await Tool(tools, "file_outline").InvokeAsync(
            new ToolCall("call", "file_outline", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        // The server was told about the new text, and the session's document is what is on disk afterwards - not a dirty tab.
        Assert.Equal("class After { }\n", held.Snapshot.GetText());
        Assert.False(held.IsDirty);
        Assert.Contains(
            server.Requests,
            request => request.Method == "textDocument/didChange" && request.ParamsJson.Contains("class After", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_document_with_unsaved_edits_is_asked_about_as_it_stands()
    {
        // The one case where the disk is not the truth: the person editing has text the file does not have yet, and the
        // server has been told about that text. Overwriting it would answer about a file the user is not looking at.
        var path = Make("shape.cs", "class Saved { }\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var (session, reason) = await SessionForTestAsync(pool, workspace, path);
        Assert.Null(reason);
        var held = new TextDocument("class Saved { }\n", path);
        await session!.OpenAsync(held, TestContext.Current.CancellationToken);
        held.Replace(0, held.Snapshot.Length, "class Edited { }\n");
        Assert.True(held.IsDirty);

        await Tool(tools, "file_outline").InvokeAsync(
            new ToolCall("call", "file_outline", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.Equal("class Edited { }\n", held.Snapshot.GetText());
    }

    [Fact]
    public async Task A_query_opens_the_document_it_asks_about_and_closes_it_again()
    {
        // forge-app-agents/R2: a server only answers for documents it was told about, so the tool opens the file, asks, and
        // closes the one it opened. Leaving it open would pin a second copy of a file the editor may also hold, and skipping
        // the open makes the whole family answer "no symbols" on a workspace whose server has indexed nothing yet.
        Make("shape.cs", "class C { }\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        await Tool(tools, "file_outline").InvokeAsync(
            new ToolCall("call", "file_outline", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        // The reader loop records what the server received on the thread pool, so the close is awaited by its arrival rather
        // than assumed to have landed by the time the call returned. One reader records every message in order, so once the
        // close is in, the open and the ask are too. The wait is bounded: a message that never arrives must fail this test,
        // not hold the run open.
        await server.ArrivedAsync("textDocument/didClose").WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        var methods = server.Requests.Select(request => request.Method).ToArray();
        var opened = Array.IndexOf(methods, "textDocument/didOpen");
        var asked = Array.IndexOf(methods, "textDocument/documentSymbol");
        var closed = Array.IndexOf(methods, "textDocument/didClose");
        Assert.True(opened >= 0, string.Join(", ", methods));
        Assert.True(opened < asked, string.Join(", ", methods));
        Assert.True(closed > asked, string.Join(", ", methods));
    }

    [Fact]
    public void Every_built_in_kind_holds_the_five_tools()
    {
        // forge-app-agents/R4: a kind whose whitelist omits one of them silently loses it, and the loss is invisible - the
        // model simply never sees the tool.
        foreach (var kind in Forge.Core.Prompts.BuiltInAgents.All)
        {
            var tools = kind.ToolNames;
            Assert.NotNull(tools);
            Assert.All(CodeToolNames.All, name => Assert.Contains(name, tools));
        }
    }

    [Fact]
    public void The_five_tools_are_switchable_in_the_tools_page()
    {
        // forge-app-agents/R5: listed in the catalog and not in `Required`, so a stored switch takes effect. A tool the user
        // cannot switch off is one the settings page shows a toggle for that does nothing.
        Assert.All(CodeToolNames.All, name => Assert.True(ToolCatalog.CanDisable(name), name));
    }

    [Fact]
    public async Task A_language_table_without_a_server_gets_no_such_tool()
    {
        // The conditional registration (forge-app-agents/R1): languages.json can disable every language with a server, and five
        // tools that could only report that would cost prefix bytes for nothing.
        var home = TempDirectories.Create("forge-code-intel-home-");
        try
        {
            var config = Path.Combine(home, "languages.json");
            await File.WriteAllTextAsync(
                config,
                """{"csharp":{"disabled":true}}""",
                TestContext.Current.CancellationToken);
            var registry = await LanguageRegistry.LoadAsync(workspacePath: null, userConfigPath: config, TestContext.Current.CancellationToken);
            await using var pool = new LanguageSessionPool(registry);

            Assert.False(CodeIntelligenceTools.Available(pool, workspace));
        }
        finally
        {
            TempDirectories.Delete(home);
        }
    }

    [Fact]
    public async Task A_configured_server_makes_the_tools_available_even_before_it_starts()
    {
        // Whether a server binary happens to be installed is the first call's business, not the registration's: hiding the
        // tools would take away the sentence that names the missing command.
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);

        Assert.True(CodeIntelligenceTools.Available(pool, workspace));
    }

    [Fact]
    public void The_five_tools_are_read_only_and_take_distinct_inputs()
    {
        var tools = CodeIntelligenceTools.Create(
            new LanguageSessionPool(LanguageRegistry.Default),
            () => ToolOptions.Default);

        Assert.Equal(
            ["file_outline", "find_symbol", "hover", "goto_definition", "find_references"],
            tools.Select(tool => tool.Definition.Name));
        Assert.All(tools, tool => Assert.Equal(ToolSideEffect.ReadOnly, tool.SideEffect));

        // The three position tools share one schema and it demands all three parts; the other two do not take a position at
        // all, so filling the wrong one is not expressible.
        foreach (var name in new[] { "hover", "goto_definition", "find_references" })
        {
            var schema = Tool(tools, name).Definition.InputSchemaJson;
            Assert.Contains("\"required\":[\"path\",\"line\",\"symbol\"]", schema, StringComparison.Ordinal);

            // The column is offered to all three and required by none: it is only needed when one line holds the name twice.
            Assert.Contains("\"column\"", schema, StringComparison.Ordinal);
            Assert.DoesNotContain("\"column\"", Tool(tools, "file_outline").Definition.InputSchemaJson, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("\"line\"", Tool(tools, "file_outline").Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"line\"", Tool(tools, "find_symbol").Definition.InputSchemaJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// The session a tool would use for <paramref name="path"/>, so a test can put a document into it the way an editor tab
    /// does and check what the tool does with one it did not open itself.
    /// </summary>
    private static async Task<(LanguageSession? Session, string? Reason)> SessionForTestAsync(
        LanguageSessionPool pool,
        string workspace,
        string path)
    {
        var registry = await pool.GetRegistryAsync(workspace, TestContext.Current.CancellationToken);
        var language = registry.DetectByPath(path);
        Assert.NotNull(language);
        return (await pool.GetSessionAsync(language, workspace, TestContext.Current.CancellationToken), null);
    }

    /// <summary>
    /// One LSP server over pipes, answering the five requests these tools send and recording every message it received, so a
    /// test can assert what was asked (a position, a document) and not only what came back.
    /// </summary>
    private sealed class FakeLspServer : IDisposable
    {
        private readonly Pipe toServer = new();
        private readonly Pipe toClient = new();
        private readonly ConcurrentQueue<(string Method, string ParamsJson)> requests = [];
        private readonly Dictionary<string, TaskCompletionSource> arrivals = new(StringComparer.Ordinal);
        private readonly HashSet<string> recorded = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim writeLock = new(1, 1);

        public FakeLspServer()
        {
            _ = Task.Run(RunAsync);
        }

        public Func<string, string>? DefinitionResult { get; init; }

        /// <summary>The <c>textDocument/hover</c> result, as the server would send it; null means "nothing to say here".</summary>
        public string? HoverResult { get; init; }

        public string DocumentSymbols { get; init; } = "[]";

        public string WorkspaceSymbols { get; init; } = "[]";

        /// <summary>The <c>textDocument/references</c> result, in whatever order the server chose.</summary>
        public string References { get; init; } = "[]";

        public IReadOnlyList<(string Method, string ParamsJson)> Requests => [.. requests];

        /// <summary>
        /// A task that completes once the server has recorded <paramref name="method"/>. The reader loop runs on the thread
        /// pool, so a message the tool has already written may land after the call returned; waiting for the arrival is what
        /// makes an ordering assertion about the wire deterministic instead of a race the machine's load decides.
        /// <para>A message that arrived before this was called completes it immediately - checking the recorded set first is
        /// what keeps the wait from outliving a message that is already in: the usual case, since the tool writes the close
        /// before it returns.</para>
        /// </summary>
        public Task ArrivedAsync(string method)
        {
            lock (arrivals)
            {
                if (recorded.Contains(method))
                {
                    return Task.CompletedTask;
                }

                if (!arrivals.TryGetValue(method, out var arrived))
                {
                    arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    arrivals[method] = arrived;
                }

                return arrived.Task;
            }
        }

        /// <summary>
        /// Ends the reader loop: completing the pipe's writer makes the blocked frame read see end-of-stream, so
        /// <see cref="RunAsync"/> returns instead of waiting on a pipe nobody will close until the process exits.
        /// </summary>
        public void Dispose()
        {
            try
            {
                toServer.Writer.Complete();
                toClient.Writer.Complete();
            }
            catch (InvalidOperationException)
            {
                // Already completed by a test that closed it itself; the reader is on its way out either way.
            }

            writeLock.Dispose();
        }

        public ProcessStreams Connect() => new(toServer.Writer.AsStream(), toClient.Reader.AsStream());

        private async Task RunAsync()
        {
            var input = toServer.Reader.AsStream();
            try
            {
                while (await ReadFrameAsync(input) is { } document)
                {
                    using (document)
                    {
                        var message = document.RootElement;
                        if (!message.TryGetProperty("method", out var methodElement))
                        {
                            continue;
                        }

                        var method = methodElement.GetString()!;
                        var parameters = message.TryGetProperty("params", out var p) ? p.GetRawText() : "null";
                        requests.Enqueue((method, parameters));
                        lock (arrivals)
                        {
                            recorded.Add(method);
                            if (arrivals.TryGetValue(method, out var arrived))
                            {
                                arrived.TrySetResult();
                            }
                        }
                        if (!message.TryGetProperty("id", out var id))
                        {
                            // A notification: these tools send opens, changes and closes, and none of them is answered.
                            continue;
                        }

                        var result = ResultFor(method, parameters);
                        if (result is not null)
                        {
                            await WriteAsync($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Pipe closed at test teardown.
            }
        }

        private string? ResultFor(string method, string parameters)
        {
            switch (method)
            {
                case "initialize":
                    return """{"capabilities":{"positionEncoding":"utf-16","textDocumentSync":2,"hoverProvider":true,"documentSymbolProvider":true,"definitionProvider":true,"referencesProvider":true,"workspaceSymbolProvider":true}}""";
                case "textDocument/documentSymbol":
                    return DocumentSymbols;
                case "workspace/symbol":
                    return WorkspaceSymbols;
                case "textDocument/definition":
                {
                    using var parsed = JsonDocument.Parse(parameters);
                    var uri = parsed.RootElement.GetProperty("textDocument").GetProperty("uri").GetString()!;
                    return DefinitionResult?.Invoke(LspUri.ToPath(uri)!) ?? "[]";
                }

                case "textDocument/references":
                    return References;
                case "textDocument/hover":
                    // A server with nothing to say answers `null`, which is what HoverResult being unset means.
                    return HoverResult ?? "null";
                case "shutdown":
                    return "null";
                default:
                    return null;
            }
        }

        private async Task WriteAsync(string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var output = toClient.Writer.AsStream();
            await writeLock.WaitAsync();
            try
            {
                await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
                await output.WriteAsync(body);
                await output.FlushAsync();
            }
            finally
            {
                writeLock.Release();
            }
        }

        private static async Task<JsonDocument?> ReadFrameAsync(Stream input)
        {
            var header = new StringBuilder();
            var single = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await input.ReadAsync(single) == 0)
                {
                    return null;
                }

                header.Append((char)single[0]);
            }

            var text = header.ToString();
            var lengthAt = text.IndexOf("Content-Length:", StringComparison.Ordinal) + "Content-Length:".Length;
            var length = int.Parse(
                text[lengthAt..].Split("\r\n")[0].Trim(),
                System.Globalization.CultureInfo.InvariantCulture);
            var body = new byte[length];
            await input.ReadExactlyAsync(body);
            return JsonDocument.Parse(body);
        }
    }

    /// <summary>The server processes of these tests never run: the fake above stands in for the stream pair.</summary>
    private sealed class FakeProcess(FakeLspServer server) : LanguageServerProcess(new LanguageServerLaunch("scripted"))
    {
        private bool running;

        public override bool IsRunning => running;

        public override ProcessStreams Start()
        {
            running = true;
            return server.Connect();
        }

        public override Task<ProcessStreams> RestartAsync(CancellationToken ct = default) => Task.FromResult(Start());

        public override ValueTask StopAsync(CancellationToken ct = default)
        {
            running = false;
            return ValueTask.CompletedTask;
        }
    }
}
