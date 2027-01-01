using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The three code-intelligence tools (forge-app-agents). What they promise is the routing a lexical search cannot do — an exact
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
        FakeLspServer server,
        TestTime? time = null,
        Func<TimeSpan, Task>? onWait = null)
    {
        time ??= new TestTime();
        var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            TimeProvider = time,
            ProcessFactory = (launch, _) => new FakeProcess(server, launch.Command),
        });
        return (CodeIntelligenceTools.Create(pool, () => ToolOptions.Default, async (span, ct) =>
        {
            if (onWait is not null)
            {
                await onWait(span).ConfigureAwait(false);
            }

            await time.WaitAsync(span, ct).ConfigureAwait(false);
        }), server, pool);
    }

    private static ITool Tool(IReadOnlyList<ITool> tools, string name) =>
        tools.Single(tool => tool.Definition.Name == name);

    /// <summary>
    /// Two languages with a server each, resolved through the same <c>languages.json</c> loader the app uses, with one fake
    /// server per language so a test can tell which session a request came from. An optional third language is appended to
    /// the config last but sorts first by id (<c>bash</c> before <c>csharp</c>), which is what lets an ordering test tell "the
    /// smallest id with a server" apart from "the first one the dictionary happens to enumerate" — the loader seeds
    /// <c>csharp</c> first, so pairing only those two would make both orders agree.
    /// <para><paramref name="notInstalled"/> names the commands whose process fails to start, the way a machine without that
    /// executable does; every other command starts its fake server.</para>
    /// </summary>
    private static async Task<(IReadOnlyList<ITool> Tools, LanguageSessionPool Pool)> StartTwoLanguagesAsync(
        FakeLspServer csharp,
        FakeLspServer typeScript,
        FakeLspServer? bash = null,
        IReadOnlyCollection<string>? notInstalled = null)
    {
        var home = TempDirectories.Create("forge-code-intel-langs-");
        try
        {
            var config = Path.Combine(home, LanguageRegistry.ConfigFileName);
            var bashEntry = bash is null ? string.Empty : ",\"bash\":{\"server\":{\"command\":\"fake-bash\",\"args\":[\"--stdio\"]}}";
            await File.WriteAllTextAsync(
                config,
                """{"csharp":{"server":{"command":"fake-csharp","args":["--stdio"]}},"typescript":{"server":{"command":"fake-ts","args":["--stdio"]}}"""
                + bashEntry + "}",
                TestContext.Current.CancellationToken);
            var registry = await LanguageRegistry.LoadAsync(
                workspacePath: null,
                userConfigPath: config,
                TestContext.Current.CancellationToken);
            var missing = notInstalled ?? [];
            var time = new TestTime();
            var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
            {
                TimeProvider = time,
                ProcessFactory = (launch, _) => launch.Command switch
                {
                    "fake-ts" => new FakeProcess(typeScript, launch.Command, !missing.Contains(launch.Command)),
                    "fake-bash" => new FakeProcess(bash!, launch.Command, !missing.Contains(launch.Command)),
                    _ => new FakeProcess(csharp, launch.Command, !missing.Contains(launch.Command)),
                },
            });
            return (CodeIntelligenceTools.Create(pool, () => ToolOptions.Default, (span, ct) => time.WaitAsync(span, ct)), pool);
        }
        finally
        {
            TempDirectories.Delete(home);
        }
    }

    private static ToolContext Context(string workspace) => new("session", workspace);

    /// <summary>
    /// A clock the test drives: every retry wait advances it by exactly the delay it was asked for, so no test sleeps and
    /// the readiness window moves the same way production's does.
    /// </summary>
    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly List<TimeSpan> waits = [];

        public IReadOnlyList<TimeSpan> Waits => waits;

        public override DateTimeOffset GetUtcNow() => now;

        public Task WaitAsync(TimeSpan delay, CancellationToken ct)
        {
            waits.Add(delay);
            now += delay;
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The argument error a code-intelligence tool answers with: the request type over <paramref name="sentence"/>, then the
    /// request's structure from <see cref="ToolStructures"/> — short enough to sit on one line. The sentence
    /// carries no closing period, the way Roslyn's own diagnostics have none.
    /// </summary>
    private static string ArgumentError(string tool, string sentence) =>
        $"{ToolArgumentError.Request(tool)}: {sentence}\nCorrect structure: {ToolStructures.Of(tool)}";

    [Fact]
    public async Task Find_references_asks_about_the_column_the_identifier_occupies()
    {
        Make("caller.cs", "class C\n{\n    void M() { var v = Compute(1); }\n}\n");
        var implUri = LspUri.FromPath(Make("impl.cs", "\n    int Compute(int x) => x;\n"));
        using var server = new FakeLspServer
        {
            References = "[{\"uri\":\"" + implUri
                + "\",\"range\":{\"start\":{\"line\":1,\"character\":4},\"end\":{\"line\":1,\"character\":10}}}]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        // A workspace-relative location, 1-based on both axes, exactly where impl.cs declares it.
        Assert.Equal("impl.cs:2:5", result.Content);

        // And the request carried the identifier's own offset: "    void M() { var v = " is 23 characters, so Compute
        // starts at character 23 of line 2 (0-based), which the server would otherwise have had to guess.
        var asked = Assert.Single(server.Requests, request => request.Method == "textDocument/references");
        using var parameters = JsonDocument.Parse(asked.ParamsJson);
        var position = parameters.RootElement.GetProperty("position");
        Assert.Equal(2, position.GetProperty("line").GetInt32());
        Assert.Equal(23, position.GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task Locate_snaps_to_a_unique_match_within_three_lines_and_refuses_ambiguous_nearby_matches()
    {
        Make("snap.cs", "class C\n{\n    void M() { var v = Compute(1); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var snapped = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"snap.cs","line":1,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);
        Assert.False(snapped.IsError, snapped.Content);
        var asked = Assert.Single(server.Requests, request => request.Method == "textDocument/references");
        using var parameters = JsonDocument.Parse(asked.ParamsJson);
        Assert.Equal(2, parameters.RootElement.GetProperty("position").GetProperty("line").GetInt32());

        Make("ambiguous.cs", "class C\n{\n    void M() { Compute(1); }\n    void N() { Compute(2); }\n}\n");
        var ambiguous = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call2", "find_references", """{"path":"ambiguous.cs","line":2,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);
        Assert.True(ambiguous.IsError);
        Assert.Equal(
            ArgumentError(
                "find_references",
                "'Compute' is not on line 2 of 'ambiguous.cs' (found nearby on lines 3, 4); pass the exact line"),
            ambiguous.Content);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/references"));

        Make("boundary.cs", "class C\n{\n    // Identity only\n}\n");
        var substring = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call3", "find_references", """{"path":"boundary.cs","line":2,"symbol":"Id"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);
        Assert.True(substring.IsError);
        Assert.Equal(
            ArgumentError("find_references", "'Id' is not on line 2 of 'boundary.cs': {"),
            substring.Content);

        var withColumn = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call4", "find_references", """{"path":"snap.cs","line":1,"symbol":"Compute","column":24}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);
        Assert.True(withColumn.IsError);
        Assert.Equal(
            ArgumentError(
                "find_references",
                "'Compute' is not on line 1 of 'snap.cs' (found nearby on line 3); pass the exact line"),
            withColumn.Content);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/references"));
    }

    [Fact]
    public async Task Find_references_reports_a_line_past_the_end_rather_than_a_missing_symbol()
    {
        Make("caller.cs", "class C\n{\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":99,"symbol":"Compute"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            ArgumentError("find_references", "line 99 is past the end of 'caller.cs' (4 lines)"),
            result.Content);
    }

    [Fact]
    public async Task File_symbols_prints_nesting_and_one_based_lines()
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

        var result = await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call", "file_symbols", """{"path":"shape.cs"}"""),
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
        // the code-intelligence tools read ToolOptions.ReadMaxBytes - the one number the settings page edits
        // (chatArtifactSpillBytes) and the loop spills at - instead of a constant of their own, and a cut answer says how many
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
            CodeIntelligenceTools.Create(pool, () => ToolOptions.Default with { ReadMaxBytes = 1_000 }),
            "find_symbol");
        ITool Roomy() => Tool(
            CodeIntelligenceTools.Create(pool, () => ToolOptions.Default with { ReadMaxBytes = 100_000 }),
            "find_symbol");

        var cut = await Tight().InvokeAsync(call, Context(workspace), TestContext.Current.CancellationToken);
        var whole = await Roomy().InvokeAsync(call, Context(workspace), TestContext.Current.CancellationToken);
        var loopCut = await Tool(
                CodeIntelligenceTools.Create(pool, static () => ToolOptions.Default),
                "find_symbol")
            .InvokeAsync(
                call,
                Context(workspace) with { Budget = OutputBudget.Create(1_000, OutputBudget.DefaultMaxLines) },
                TestContext.Current.CancellationToken);

        Assert.False(cut.IsError, cut.Content);
        Assert.False(whole.IsError, whole.Content);
        Assert.False(loopCut.IsError, loopCut.Content);
        Assert.True(cut.SelfBounded);
        Assert.True(whole.SelfBounded);
        Assert.True(loopCut.SelfBounded);
        Assert.Matches(@"\[--- \d+ more not shown · narrow the question ---\]$", cut.Content.ReplaceLineEndings("\n"));
        Assert.True(OutputText.ByteCount(cut.Content) <= 1_000, $"bytes {OutputText.ByteCount(cut.Content)}");
        Assert.True(OutputText.LineCount(cut.Content) <= OutputBudget.DefaultMaxLines);
        Assert.Equal(cut.Content, loopCut.Content);
        Assert.DoesNotContain("more not shown", whole.Content, StringComparison.Ordinal);
        Assert.False(server.Requests.Count == 0);
    }

    [Fact]
    public async Task Find_references_reports_a_server_without_references_provider_instead_of_no_references()
    {
        // an undeclared capability comes back from the client as an empty list, and rendering that as
        // "no references" states something false about the code. The answer must name the missing capability.
        Make("caller.cs", "class C\n{\n    void M() { Use(); }\n}\n");
        using var server = new FakeLspServer { WithoutCapabilities = ["referencesProvider"] };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Use"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "find_references: the csharp language server does not implement textDocument/references, "
            + "so it cannot list what uses 'Use'.",
            result.Content);
        Assert.DoesNotContain("no references", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/references");
    }

    [Fact]
    public async Task File_symbols_reports_a_server_without_document_symbol_provider_instead_of_no_symbols()
    {
        // an outline of "no symbols" is a claim about the file; a server without
        // textDocument/documentSymbol never made one.
        Make("shape.cs", "class C { }\n");
        using var server = new FakeLspServer { WithoutCapabilities = ["documentSymbolProvider"] };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call", "file_symbols", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "file_symbols: the csharp language server does not implement textDocument/documentSymbol, "
            + "so it cannot list the symbols of 'shape.cs'.",
            result.Content);
        Assert.DoesNotContain("no symbols", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/documentSymbol");
    }

    [Fact]
    public async Task Find_symbol_with_an_explicit_language_asks_that_languages_server()
    {
        // one language answers per call, and `language` is what picks it. Both servers are real fakes, so
        // the assertion is about which process received the request, not about the answer's wording.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"file:///p/symbols.ts\","
                + "\"range\":{\"start\":{\"line\":3,\"character\":2},\"end\":{\"line\":3,\"character\":8}}}}]",
        };
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member","language":"typescript"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);

        // The request went out exactly once, to the typescript server, and the other server was never started.
        Assert.Contains(typeScript.Requests, request => request.Method == "workspace/symbol");
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "workspace/symbol");
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task Find_symbol_defaults_to_the_first_language_id_that_has_a_server()
    {
        // the omitted `language` picks the smallest id among the languages with a server - an ordering
        // fact, not whatever order the registry's dictionary happened to enumerate in. `bash` is configured last but sorts
        // before `csharp`, so an implementation that skipped the ordering would ask csharp and fail this test.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer();
        using var bash = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript, bash);
        await using var _ = pool;

        await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.Contains(bash.Requests, request => request.Method == "workspace/symbol");
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "initialize");
        Assert.DoesNotContain(typeScript.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task Find_symbol_does_not_offer_a_language_whose_server_it_just_failed_to_start()
    {
        // The default walked past csharp because its server would not start; naming it under "Also served here" would send
        // the caller on a round trip that returns the sentence the default already ruled it out with.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript, notInstalled: ["fake-csharp"]);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Missing"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "no declaration of 'Missing' in this workspace, as the typescript language server sees it: it may index only the "
            + "projects it loaded; `grep` for the name as a fallback.\n"
            + "[--- from typescript ---]",
            result.Content.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Find_symbol_without_a_language_falls_through_to_the_next_server_that_starts()
    {
        // which executables this machine has is not something the caller can know, so the default walks
        // the candidates in id order instead of stopping at the first one that is merely configured. On a machine that only
        // has the TypeScript server installed, answering "the C# server did not start" would hide the server that would have
        // answered the question.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"file:///p/symbols.ts\","
                + "\"range\":{\"start\":{\"line\":3,\"character\":2},\"end\":{\"line\":3,\"character\":8}}}}]",
        };
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript, notInstalled: ["fake-csharp"]);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "/p/symbols.ts:4:3 method Member (in Holder)\n[--- from typescript ---]",
            result.Content.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Find_symbol_says_every_server_it_tried_when_none_of_them_starts()
    {
        // The default walked several candidates and none came up: the answer names each command, because "a language server
        // could not be started" without them leaves the caller unable to tell which executable is missing.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript, notInstalled: ["fake-csharp", "fake-ts"]);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "no language server in this workspace could be started, so a symbol cannot be found by name. "
            + "Tried: csharp (fake-csharp), typescript (fake-ts). `grep` for the name, or install one and check .forge/languages.json.",
            result.Content);
    }

    [Fact]
    public async Task Find_symbol_reads_a_blank_language_as_not_given()
    {
        // and: a model that fills an unused optional string with "" or "   " is saying
        // nothing. OptionalString only answers null for an absent key or JSON null, so a blank must take the same default
        // path as an omitted property instead of the argument error - otherwise the one mistake this repo already ruled on
        // turns the call into an error that names ids the model never meant to pass.
        using var csharp = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"file:///p/symbols.cs\","
                + "\"range\":{\"start\":{\"line\":1,\"character\":20},\"end\":{\"line\":1,\"character\":26}}}}]",
        };
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        // The answer the omitted form gives: the csharp server's match, attributed because two languages have a server.
        const string Expected = "/p/symbols.cs:2:21 method Member (in Holder)\n[--- from csharp ---]";

        foreach (var arguments in new[]
                 {
                     """{"query":"Member"}""",
                     """{"query":"Member","language":""}""",
                     """{"query":"Member","language":"   "}""",
                 })
        {
            var result = await Tool(tools, "find_symbol").InvokeAsync(
                new ToolCall("call", "find_symbol", arguments),
                Context(workspace),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, $"{arguments} → {result.Content}");
            Assert.Equal(Expected, result.Content.ReplaceLineEndings("\n"));
        }

        // Every one of the three asked the default language, and none of them was turned into an argument error.
        Assert.Equal(3, csharp.Requests.Count(request => request.Method == "workspace/symbol"));
        Assert.DoesNotContain(typeScript.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task Find_symbol_trims_the_language_id_the_way_it_trims_the_query()
    {
        // a value the model padded with whitespace names the same language. Comparing it untrimmed would
        // answer "not a language with a server" for an id that is right there - an error about formatting, not about the
        // workspace.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"file:///p/symbols.ts\","
                + "\"range\":{\"start\":{\"line\":3,\"character\":2},\"end\":{\"line\":3,\"character\":8}}}}]",
        };
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member","language":" typescript "}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "/p/symbols.ts:4:3 method Member (in Holder)\n[--- from typescript ---]",
            result.Content.ReplaceLineEndings("\n"));
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task Find_symbol_with_an_unknown_language_is_an_argument_error_listing_the_ids_that_have_a_server()
    {
        // the error is how the model learns the values the property takes, so it lists them.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member","language":"cobol"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            ArgumentError(
                "find_symbol",
                "'cobol' is not a language with a server in this workspace; the ids that have one are "
                + "csharp, typescript. Omit 'language' to ask the first of them"),
            result.Content);
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "initialize");
        Assert.DoesNotContain(typeScript.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task Find_symbol_names_the_language_that_answered_when_the_workspace_has_several_servers()
    {
        // with more than one server in the workspace, a result the model cannot attribute reads as the
        // workspace's answer; the trailing fact says whose it is. The single-server case asserts the opposite in
        // Find_symbol_reports_the_container_and_keeps_the_full_first_answer, whose exact content has no such line.
        using var csharp = new FakeLspServer
        {
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"file:///p/symbols.cs\","
                + "\"range\":{\"start\":{\"line\":1,\"character\":20},\"end\":{\"line\":1,\"character\":26}}}}]",
        };
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member","language":"csharp"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            [
                "/p/symbols.cs:2:21 method Member (in Holder)",
                "[--- from csharp ---]",
            ],
            result.Content.ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public async Task Find_symbol_names_the_missing_capability_and_offers_the_other_languages()
    {
        // a server that never declared workspace/symbol has not looked for anything, so the answer
        // says so and points at the servers that might - passing `language` is the only way to ask them.
        using var csharp = new FakeLspServer { WithoutCapabilities = ["workspaceSymbolProvider"] };
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "find_symbol: the csharp language server does not implement workspace/symbol, so it cannot find a symbol by name. "
            + "Also served here: typescript; pass `language` to ask one of them.",
            result.Content);
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "workspace/symbol");
    }

    [Fact]
    public async Task Find_symbol_an_empty_answer_names_the_server_that_gave_it_and_the_ones_left_to_ask()
    {
        // silence from one server is not silence from the workspace, and the grep fallback stays.
        using var csharp = new FakeLspServer();
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Missing"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "no declaration of 'Missing' in this workspace, as the csharp language server sees it: it may index only the "
            + "projects it loaded; `grep` for the name as a fallback. Also served here: typescript; pass `language` to ask one of them.\n"
            + "[--- from csharp ---]",
            result.Content.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Find_symbol_strips_node_stack_traces_and_guides_when_no_project_is_loaded()
    {
        using var noProjectServer = new FakeLspServer
        {
            WorkspaceSymbolsError =
                "Error processing request. No Project.\n"
                + "Error: No Project.\n"
                + "    at IpcIOSession.getFileAndProjectWorker (/node_modules/typescript/lib/tsserver.js:123:45)",
        };
        var (noProjectTools, _, noProjectPool) = await StartAsync(noProjectServer);
        await using var _ = noProjectPool;

        var noProject = await Tool(noProjectTools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Foo"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(noProject.IsError);
        Assert.Contains("has no loaded project for 'Foo'", noProject.Content, StringComparison.Ordinal);
        Assert.Contains("file_symbols", noProject.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("IpcIOSession", noProject.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("tsserver.js", noProject.Content, StringComparison.Ordinal);

        // Error: TypeScript/Node servers prepend `<syntax>` and a generic wrapper header before the real diagnostic line.
        using var tsWrapperNoProjectServer = new FakeLspServer
        {
            WorkspaceSymbolsError =
                "<syntax> TypeScript Server Error (6.0.3)\n"
                + "No Project.\n"
                + "    at IpcIOSession.getFileAndProjectWorker (/node_modules/typescript/lib/tsserver.js:123:45)",
        };
        var (tsNoProjTools, _, tsNoProjPool) = await StartAsync(tsWrapperNoProjectServer);
        await using var ___ = tsNoProjPool;

        var tsNoProj = await Tool(tsNoProjTools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Baz"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(tsNoProj.IsError);
        Assert.Contains("has no loaded project for 'Baz'", tsNoProj.Content, StringComparison.Ordinal);
        Assert.Contains("`grep`", tsNoProj.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("<syntax>", tsNoProj.Content, StringComparison.Ordinal);

        using var genericErrorServer = new FakeLspServer
        {
            WorkspaceSymbolsError =
                "<syntax> TypeScript Server Error (6.0.3)\n"
                + "Cannot resolve symbol at line 12  at Handler.handle (/app/server.js:9:1)\n"
                + "    at Server.onRequest (/app/server.js:42:3)",
        };
        var (genericTools, _, genericPool) = await StartAsync(genericErrorServer);
        await using var __ = genericPool;

        var generic = await Tool(genericTools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Bar"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(generic.IsError);
        Assert.Equal("the language server did not answer for 'Bar': Cannot resolve symbol at line 12", generic.Content);
    }

    [Fact]
    public async Task Find_symbol_prefers_active_session_or_workspace_manifest_before_id_order()
    {
        // Active session takes priority over lexicographically earlier `csharp` even with an empty workspace.
        using var csharpActiveTest = new FakeLspServer();
        using var tsActiveTest = new FakeLspServer();
        var (tools1, pool1) = await StartTwoLanguagesAsync(csharpActiveTest, tsActiveTest);
        await using (pool1)
        {
            var registry = await pool1.GetRegistryAsync(workspace, TestContext.Current.CancellationToken);
            var tsLang = registry.Languages.First(l => l.Id == "typescript");
            Assert.NotNull(await pool1.GetSessionAsync(tsLang, workspace, TestContext.Current.CancellationToken));

            var res1 = await Tool(tools1, "find_symbol").InvokeAsync(
                new ToolCall("call", "find_symbol", """{"query":"Sym"}"""),
                Context(workspace),
                TestContext.Current.CancellationToken);

            Assert.False(res1.IsError, res1.Content);
            Assert.Contains(tsActiveTest.Requests, r => r.Method == "workspace/symbol");
            Assert.DoesNotContain(csharpActiveTest.Requests, r => r.Method == "initialize");
        }

        // In a fresh JS-only workspace (`package.json` + `.js`, no `.csproj`), `javascript` is picked ahead of `csharp` and `typescript`.
        Make("package.json", """{"name":"sample"}""");
        Make("_export.js", "function sayHi() {}\n");
        var home = TempDirectories.Create("forge-code-intel-js-");
        try
        {
            var config = Path.Combine(home, LanguageRegistry.ConfigFileName);
            await File.WriteAllTextAsync(
                config,
                """{"csharp":{"server":{"command":"fake-csharp","args":["--stdio"]}},"javascript":{"server":{"command":"fake-js","args":["--stdio"]}},"typescript":{"server":{"command":"fake-ts","args":["--stdio"]}}}""",
                TestContext.Current.CancellationToken);
            var jsRegistry = await LanguageRegistry.LoadAsync(null, config, TestContext.Current.CancellationToken);
            using var csharp = new FakeLspServer();
            using var js = new FakeLspServer();
            using var ts = new FakeLspServer();
            await using var pool2 = new LanguageSessionPool(jsRegistry, new LanguageSessionPoolOptions
            {
                ProcessFactory = (launch, _) => launch.Command switch
                {
                    "fake-js" => new FakeProcess(js, launch.Command),
                    "fake-ts" => new FakeProcess(ts, launch.Command),
                    _ => new FakeProcess(csharp, launch.Command),
                },
            });
            var tools2 = CodeIntelligenceTools.Create(pool2, () => ToolOptions.Default);

            var res2 = await Tool(tools2, "find_symbol").InvokeAsync(
                new ToolCall("call", "find_symbol", """{"query":"sayHi"}"""),
                Context(workspace),
                TestContext.Current.CancellationToken);

            Assert.False(res2.IsError, res2.Content);
            Assert.Contains(js.Requests, r => r.Method == "workspace/symbol");
            Assert.DoesNotContain(csharp.Requests, r => r.Method == "initialize");
            Assert.DoesNotContain(ts.Requests, r => r.Method == "initialize");

            // Adding `tsconfig.base.json` (no tsconfig.json or root .ts) switches priority to `typescript`.
            Make("tsconfig.base.json", "{}");
            using var ts2Server = new FakeLspServer();
            using var js2Server = new FakeLspServer();
            using var cs2Server = new FakeLspServer();
            await using var pool3 = new LanguageSessionPool(jsRegistry, new LanguageSessionPoolOptions
            {
                ProcessFactory = (launch, _) => launch.Command switch
                {
                    "fake-js" => new FakeProcess(js2Server, launch.Command),
                    "fake-ts" => new FakeProcess(ts2Server, launch.Command),
                    _ => new FakeProcess(cs2Server, launch.Command),
                },
            });
            var tools3 = CodeIntelligenceTools.Create(pool3, () => ToolOptions.Default);

            var res3 = await Tool(tools3, "find_symbol").InvokeAsync(
                new ToolCall("call", "find_symbol", """{"query":"sayHi"}"""),
                Context(workspace),
                TestContext.Current.CancellationToken);

            Assert.False(res3.IsError, res3.Content);
            Assert.Contains(ts2Server.Requests, r => r.Method == "workspace/symbol");
            Assert.DoesNotContain(js2Server.Requests, r => r.Method == "initialize");
            Assert.DoesNotContain(cs2Server.Requests, r => r.Method == "initialize");
        }
        finally
        {
            TempDirectories.Delete(home);
        }
    }

    [Fact]
    public async Task Find_references_says_the_declaration_was_included_when_the_answer_is_empty()
    {
        // The request carries includeDeclaration: true, so an empty answer must not claim that "a symbol that is only declared
        // has none" - the declaration was asked for and included. The description says the same, so a model does not read the
        // list as uses only and miss the declaration in its own line count.
        Make("caller.cs", "class C\n{\n    void M() { Use(); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Use"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "no references to 'Use' at caller.cs:3:16, and the declaration itself was included in the request. "
            + "The server answers only for a symbol it has bound; `find_symbol` or `grep` may still locate it.",
            result.Content);

        var description = Tool(tools, "find_references").Definition.Description;
        Assert.Contains("includeDeclaration: true", description, StringComparison.Ordinal);
        Assert.DoesNotContain("A symbol that is only declared has none.", description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_tool_description_promises_find_symbol_a_workspace_wide_search()
    {
        // find_symbol asks one language server, so a description promising "for a name across the workspace" sent the model
        // to a tool that answers for another language with an empty list it would read as "no such symbol".
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        Assert.All(
            tools,
            tool => Assert.DoesNotContain("across the workspace", tool.Definition.Description, StringComparison.Ordinal));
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
        // the server returns references in its own order, and a lexical sort of the rendered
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
    public async Task An_optional_column_picks_the_second_occurrence_of_a_name_on_one_line()
    {
        // `x = x + 1` is the case the first-occurrence rule cannot answer, and the column is what the
        // caller adds to say "the second one".
        Make("caller.cs", "class C\n{\n    void M() { this.Value = Value; }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        // Without a column: the first Value, which is the field assignment target.
        await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Value"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        // With one: the second Value, whose 1-based column on that line is 29.
        await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Value","column":29}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        var asked = server.Requests
            .Where(request => request.Method == "textDocument/references")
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

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Compute","column":5}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            ArgumentError("find_references", "'Compute' does not occur at column 5 on line 3 of 'caller.cs'"),
            result.Content);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/references");
    }

    [Fact]
    public async Task Find_references_accepts_a_column_without_a_symbol_and_reads_the_token_under_it()
    {
        // The caller copies `path:line:col` from find_symbol or a grep-like position and lets the tool name the identifier:
        // guessing a token when only path+line are given was refused, but a column points at exactly one token.
        Make("caller.cs", "class C\n{\n    void M() { this.Value = Value; }\n}\n");
        var fileUri = LspUri.FromPath(Path.Combine(workspace, "caller.cs"));
        using var server = new FakeLspServer
        {
            References = "[{\"uri\":\"" + fileUri
                + "\",\"range\":{\"start\":{\"line\":2,\"character\":28},\"end\":{\"line\":2,\"character\":33}}}]",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"column":29}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("caller.cs:3:29", result.Content);
        var asked = Assert.Single(server.Requests, request => request.Method == "textDocument/references");
        using var parameters = JsonDocument.Parse(asked.ParamsJson);
        Assert.Equal(2, parameters.RootElement.GetProperty("position").GetProperty("line").GetInt32());
        Assert.Equal(28, parameters.RootElement.GetProperty("position").GetProperty("character").GetInt32());

        // A blank symbol reads as omitted, the same way the other optional strings do.
        var blank = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("blank", "find_references", """{"path":"caller.cs","line":3,"symbol":"  ","column":29}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);
        Assert.False(blank.IsError, blank.Content);
        Assert.Equal("caller.cs:3:29", blank.Content);
    }

    [Fact]
    public async Task Find_references_names_the_whole_identifier_for_a_column_inside_or_right_after_it()
    {
        // A column copied from a path:line:col hit may point anywhere inside the token (or just after its last character);
        // the tool must still ask about the whole identifier from its first character, never a truncated suffix.
        Make("caller.cs", "class C\n{\n    void M() { this.Value = Value; }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        foreach (var column in new[] { 31, 34 })
        {
            var result = await Tool(tools, "find_references").InvokeAsync(
                new ToolCall($"call{column}", "find_references", $$"""{"path":"caller.cs","line":3,"column":{{column}}}"""),
                Context(workspace),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Content);
            Assert.Equal(
                "no references to 'Value' at caller.cs:3:29, and the declaration itself was included in the request. "
                + "The server answers only for a symbol it has bound; `find_symbol` or `grep` may still locate it.",
                result.Content);
        }

        Assert.Equal(
            [28, 28],
            server.Requests
                .Where(request => request.Method == "textDocument/references")
                .Select(request => JsonElement.Parse(request.ParamsJson).GetProperty("position").GetProperty("character").GetInt32())
                .ToArray());
    }

    [Fact]
    public async Task Find_references_without_symbol_or_column_is_an_argument_error()
    {
        // Neither names the identifier: picking the first token on the line could silently answer about another symbol.
        Make("caller.cs", "class C\n{\n    void M() { this.Value = Value; }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            ArgumentError("find_references", "either 'symbol' or 'column' is required to pick the identifier on that line"),
            result.Content);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/references");
    }

    [Fact]
    public async Task Find_references_refuses_a_column_that_is_not_on_an_identifier()
    {
        Make("caller.cs", "class C\n{\n    void M() { Compute(1); }\n}\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"column":1}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            ArgumentError("find_references", "column 1 is not on an identifier on line 3 of 'caller.cs':     void M() { Compute(1); }"),
            result.Content);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/references");
    }

    [Fact]
    public async Task A_document_left_open_by_an_earlier_call_is_refreshed_when_the_file_changed()
    {
        // a document the session already holds carries the text it was opened with. Reusing it without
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

        await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call", "file_symbols", """{"path":"shape.cs"}"""),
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

        await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call", "file_symbols", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.Equal("class Edited { }\n", held.Snapshot.GetText());
    }

    [Fact]
    public async Task Consecutive_queries_reuse_an_ephemeral_document_until_evicted_or_opened_by_editor()
    {
        var ct = TestContext.Current.CancellationToken;
        Make("shape.cs", "class C { }\n");
        Make("temp.cs", "class T { }\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call1", "file_symbols", """{"path":"shape.cs"}"""),
            Context(workspace),
            ct);
        await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call2", "file_symbols", """{"path":"shape.cs"}"""),
            Context(workspace),
            ct);

        var session = Assert.Single(pool.Sessions);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/didOpen"));
        Assert.Equal(2, server.Requests.Count(request => request.Method == "textDocument/documentSymbol"));
        Assert.Equal(0, server.Requests.Count(request => request.Method == "textDocument/didClose"));
        Assert.Equal(0, session.EditorOpenDocumentCount);

        // Editor opening the same file supersedes and closes the ephemeral copy, and survives TTL eviction.
        var editorDoc = new TextDocument("class Editor { }\n", Path.Combine(workspace, "shape.cs"));
        await session.OpenAsync(editorDoc, ct);
        await server.ArrivedAsync("textDocument/didClose").WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/didClose"));
        Assert.Equal(2, server.Requests.Count(request => request.Method == "textDocument/didOpen"));
        Assert.Equal(1, session.EditorOpenDocumentCount);

        await session.EvictExpiredEphemeralAsync(TimeSpan.Zero, ct);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/didClose"));
        Assert.Equal([editorDoc], session.OpenDocuments);

        // Un-superseded ephemeral documents are evicted by TTL.
        await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call3", "file_symbols", """{"path":"temp.cs"}"""),
            Context(workspace),
            ct);
        Assert.Equal(3, server.Requests.Count(request => request.Method == "textDocument/didOpen"));
        await session.EvictExpiredEphemeralAsync(TimeSpan.Zero, ct);
        await server.ArrivedCountAsync("textDocument/didClose", 2).WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert.Equal(2, server.Requests.Count(request => request.Method == "textDocument/didClose"));
        Assert.Equal([editorDoc], session.OpenDocuments);
    }

    [Fact]
    public async Task Ephemeral_document_cache_evicts_oldest_entries_beyond_max_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        Make("a.cs", "class A { }\n");
        Make("b.cs", "class B { }\n");
        Make("c.cs", "class C { }\n");
        using var server = new FakeLspServer();
        var (_, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var session = await pool.GetSessionAsync("csharp", workspace, ct);
        Assert.NotNull(session);
        var a = await session.OpenOrReuseEphemeralAsync(Path.Combine(workspace, "a.cs"), "class A { }\n", maxCached: 2, ct);
        var b = await session.OpenOrReuseEphemeralAsync(Path.Combine(workspace, "b.cs"), "class B { }\n", maxCached: 2, ct);
        var c = await session.OpenOrReuseEphemeralAsync(Path.Combine(workspace, "c.cs"), "class C { }\n", maxCached: 2, ct);
        await server.ArrivedAsync("textDocument/didClose").WaitAsync(TimeSpan.FromSeconds(20), ct);

        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.NotNull(c);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "textDocument/didClose"));
        Assert.Equal(2, session.OpenDocuments.Count);
        Assert.DoesNotContain(a, session.OpenDocuments);
    }

    [Fact]
    public async Task Find_symbol_waits_out_a_loading_server_and_answers_once_it_settles()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Make("src/symbols.cs", "class Holder { void Member() { } }\n");
        var symbolUri = LspUri.FromPath(file);
        using var server = new FakeLspServer
        {
            Progress = FakeLspServer.ProgressMode.HeldOpen,
            WorkspaceSymbols = "[{\"name\":\"Member\",\"kind\":6,\"containerName\":\"Holder\",\"location\":{\"uri\":\"" + symbolUri
                + "\",\"range\":{\"start\":{\"line\":0,\"character\":20},\"end\":{\"line\":0,\"character\":26}}}}]",
        };
        var time = new TestTime();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (tools, _, pool) = await StartAsync(server, time, async _ =>
        {
            await server.EndProgressAsync().ConfigureAwait(false);
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        });
        await using var _ = pool;

        var session = await pool.GetSessionAsync("csharp", workspace, ct);
        Assert.NotNull(session);
        session!.Client!.BusyChanged += busy =>
        {
            if (!busy)
            {
                settled.TrySetResult();
            }
        };
        if (!session.Client.IsBusy)
        {
            settled.TrySetResult();
        }

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            ct);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("src/symbols.cs:1:21 method Member (in Holder)", result.Content);
        // The loading window skipped the request instead of asking into it, waited the first retry interval, then asked once.
        Assert.Equal([TimeSpan.FromSeconds(5)], time.Waits);
        Assert.Equal(1, server.Requests.Count(request => request.Method == "workspace/symbol"));
    }

    [Fact]
    public async Task Find_symbol_exhausts_retries_and_reports_a_loading_server_instead_of_no_declaration()
    {
        Make("src/symbols.cs", "class Holder { void Member() { } }\n");
        using var server = new FakeLspServer { Progress = FakeLspServer.ProgressMode.HeldOpen };
        var time = new TestTime();
        var (tools, _, pool) = await StartAsync(server, time);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "find_symbol: the csharp language server is still loading this workspace's projects after 3 retries (5s, 10s, 20s), "
            + "so it could not answer workspace/symbol.",
            result.Content);
        Assert.DoesNotContain("no declaration", result.Content, StringComparison.Ordinal);
        Assert.Equal(
            [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
            time.Waits);
        Assert.DoesNotContain(server.Requests, request => request.Method == "workspace/symbol");
    }

    [Fact]
    public async Task File_symbols_reports_a_loading_server_as_loading_rather_than_no_symbols()
    {
        Make("shape.cs", "class C { }\n");
        using var server = new FakeLspServer { Progress = FakeLspServer.ProgressMode.HeldOpen };
        var time = new TestTime();
        var (tools, _, pool) = await StartAsync(server, time);
        await using var _ = pool;

        var result = await Tool(tools, "file_symbols").InvokeAsync(
            new ToolCall("call", "file_symbols", """{"path":"shape.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "file_symbols: the csharp language server is still loading this workspace's projects after 3 retries (5s, 10s, 20s), "
            + "so it could not answer textDocument/documentSymbol.",
            result.Content);
        Assert.Equal(
            [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
            time.Waits);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/documentSymbol");
    }

    [Fact]
    public async Task Find_symbol_names_the_other_servers_when_the_default_server_never_settles()
    {
        using var csharp = new FakeLspServer { Progress = FakeLspServer.ProgressMode.HeldOpen };
        using var typeScript = new FakeLspServer();
        var (tools, pool) = await StartTwoLanguagesAsync(csharp, typeScript);
        await using var _ = pool;

        var result = await Tool(tools, "find_symbol").InvokeAsync(
            new ToolCall("call", "find_symbol", """{"query":"Member"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "find_symbol: the csharp language server is still loading this workspace's projects after 3 retries (5s, 10s, 20s), "
            + "so it could not answer workspace/symbol. Also served here: typescript; pass `language` to ask one of them.",
            result.Content);
        Assert.DoesNotContain(csharp.Requests, request => request.Method == "workspace/symbol");
    }

    [Fact]
    public async Task Find_references_retries_an_empty_answer_until_a_silent_server_settles()
    {
        // The server never sends $/progress: an empty answer inside the settle window could still be indexing, so the tool
        // asks again after 5s and 10s and takes the third empty answer (now past the window) as the real one.
        Make("caller.cs", "class C\n{\n    void M() { Use(); }\n}\n");
        using var server = new FakeLspServer { Progress = FakeLspServer.ProgressMode.Silent };
        var time = new TestTime();
        var (tools, _, pool) = await StartAsync(server, time);
        await using var _ = pool;

        var result = await Tool(tools, "find_references").InvokeAsync(
            new ToolCall("call", "find_references", """{"path":"caller.cs","line":3,"symbol":"Use"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "no references to 'Use' at caller.cs:3:16, and the declaration itself was included in the request. "
            + "The server answers only for a symbol it has bound; `find_symbol` or `grep` may still locate it.",
            result.Content);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], time.Waits);
        Assert.Equal(3, server.Requests.Count(request => request.Method == "textDocument/references"));
    }

    [Fact]
    public void Every_built_in_kind_holds_the_three_tools()
    {
        // a kind whose whitelist omits one of them silently loses it, and the loss is invisible - the
        // model simply never sees the tool.
        foreach (var kind in Forge.Core.Prompts.BuiltInAgents.All)
        {
            var tools = kind.Permissions?.AllowList;
            Assert.NotNull(tools);
            Assert.All(CodeToolNames.All, name => Assert.Contains(name, tools));
        }
    }

    [Fact]
    public void The_three_tools_are_switchable_in_the_tools_page()
    {
        // A stored switch takes effect: none of the three is one of the tools another feature cannot run without, so the
        // toggle the settings page shows for each is a switch and not a decoration.
        foreach (var name in CodeToolNames.All)
        {
            var disabled = ForgeToolPreferences.EffectiveDisabled(new ForgePreferencesSnapshot(ToolsDisabled: [name]));
            Assert.Equal(new[] { name }, disabled);
        }
    }

    [Fact]
    public async Task A_language_table_without_a_server_gets_no_such_tool()
    {
        // The conditional registration: languages.json can disable every language with a server, and tools
        // that could only report that would cost prefix bytes for nothing.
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
    public async Task A_configured_server_makes_the_tools_available_only_when_matching_files_exist()
    {
        // Whether a server binary happens to be installed is the first call's business, not the registration's —
        // but an empty or docs-only workspace has nothing for any configured server to answer about.
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);

        Make("README.md", "# docs only\n");
        Assert.False(CodeIntelligenceTools.Available(pool, workspace));

        Make("Program.cs", "class Program { }\n");
        Assert.True(CodeIntelligenceTools.Available(pool, workspace));
    }

    [Fact]
    public async Task Available_prioritizes_source_directories_and_scans_depth_three()
    {
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);

        // Many docs files must not starve src/ under the scan budget.
        for (var i = 0; i < 300; i++)
        {
            Make($"docs/page{i:000}.md", "# doc\n");
        }

        Make("src/Program.cs", "class Program { }\n");
        Assert.True(CodeIntelligenceTools.Available(pool, workspace));

        var monorepo = TempDirectories.Create("forge-code-intel-mono-");
        try
        {
            var file = Path.Combine(monorepo, "packages", "web", "src", "index.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "class Web { }\n", TestContext.Current.CancellationToken);
            Assert.True(CodeIntelligenceTools.Available(pool, monorepo));
        }
        finally
        {
            TempDirectories.Delete(monorepo);
        }
    }

    [Fact]
    public void The_three_tools_are_read_only_and_take_distinct_inputs()
    {
        var tools = CodeIntelligenceTools.Create(
            new LanguageSessionPool(LanguageRegistry.Default),
            () => ToolOptions.Default);

        Assert.Equal(
            ["file_symbols", "find_symbol", "find_references"],
            tools.Select(tool => tool.Definition.Name));
        Assert.All(tools, tool => Assert.Equal(ToolSideEffect.ReadOnly, tool.SideEffect));

        // The position-taking tool demands the place only; the other two do not take one at all, so filling the wrong one is
        // not expressible.
        var schema = Tool(tools, "find_references").Definition.InputSchemaJson;
        Assert.Contains("\"required\":[\"path\",\"line\"]", schema, StringComparison.Ordinal);
        Assert.Contains("\"symbol\":{\"type\":\"string\"", schema, StringComparison.Ordinal);

        // The column is offered and required by nobody: it picks the occurrence on the line, or the identifier when `symbol`
        // is omitted.
        Assert.Contains("\"column\"", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("as `read`", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("\"column\"", Tool(tools, "file_symbols").Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"line\"", Tool(tools, "file_symbols").Definition.InputSchemaJson, StringComparison.Ordinal);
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
    /// One LSP server over pipes, answering the requests these tools send and recording every message it received, so a
    /// test can assert what was asked (a position, a document) and not only what came back.
    /// </summary>
    private sealed class FakeLspServer : IDisposable
    {
        /// <summary>How the fake reports its loading work on <c>$/progress</c>.</summary>
        public enum ProgressMode
        {
            /// <summary>Reports one work-done token that begins and ends before the <c>initialize</c> answer: settled at once.</summary>
            Settled,

            /// <summary>Begins a work-done token and never ends it until <see cref="EndProgressAsync"/> is called.</summary>
            HeldOpen,

            /// <summary>Never reports progress, like a server that does not implement it: settles only after the window.</summary>
            Silent,
        }

        private const string ProgressBegin = """{"jsonrpc":"2.0","method":"$/progress","params":{"token":"loading","value":{"kind":"begin"}}}""";

        private const string ProgressEnd = """{"jsonrpc":"2.0","method":"$/progress","params":{"token":"loading","value":{"kind":"end"}}}""";

        private readonly Pipe toServer = new();
        private readonly Pipe toClient = new();
        private readonly ConcurrentQueue<(string Method, string ParamsJson)> requests = [];
        private readonly Dictionary<string, TaskCompletionSource> arrivals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
        private readonly List<(string Method, int Count, TaskCompletionSource Source)> countWaiters = [];
        private readonly HashSet<string> recorded = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private bool progressStarted;

        public FakeLspServer()
        {
            _ = Task.Run(RunAsync);
        }

        /// <summary>
        /// The capability names this server leaves out of its <c>initialize</c> answer, so a test can pin what a tool says when
        /// the request it was about to send is one the server never implemented.
        /// </summary>
        public IReadOnlyList<string> WithoutCapabilities { get; init; } = [];

        public string DocumentSymbols { get; init; } = "[]";

        public string WorkspaceSymbols { get; init; } = "[]";

        public string? WorkspaceSymbolsError { get; init; }

        /// <summary>How this server reports loading work; the default settles before it answers <c>initialize</c>.</summary>
        public ProgressMode Progress { get; init; } = ProgressMode.Settled;

        /// <summary>Ends a held work-done token (<see cref="ProgressMode.HeldOpen"/>), the way a server does once loaded.</summary>
        public Task EndProgressAsync() => WriteAsync(ProgressEnd);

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
        public Task ArrivedCountAsync(string method, int expectedCount)
        {
            lock (arrivals)
            {
                if (counts.GetValueOrDefault(method) >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                countWaiters.Add((method, expectedCount, source));
                return source.Task;
            }
        }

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
                            var current = counts.GetValueOrDefault(method) + 1;
                            counts[method] = current;
                            if (arrivals.TryGetValue(method, out var arrived))
                            {
                                arrived.TrySetResult();
                            }

                            for (var i = countWaiters.Count - 1; i >= 0; i--)
                            {
                                var waiter = countWaiters[i];
                                if (string.Equals(waiter.Method, method, StringComparison.Ordinal) && current >= waiter.Count)
                                {
                                    waiter.Source.TrySetResult();
                                    countWaiters.RemoveAt(i);
                                }
                            }
                        }
                        if (!message.TryGetProperty("id", out var id))
                        {
                            // A notification: these tools send opens, changes and closes, and none of them is answered.
                            continue;
                        }

                        if (method == "workspace/symbol" && WorkspaceSymbolsError is { } symbolError)
                        {
                            var encoded = JsonSerializer.Serialize(symbolError);
                            await WriteAsync($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32603,"message":{{{encoded}}}}}""");
                            continue;
                        }

                        // Sent before the initialize answer, so the client's stream order guarantees the work-done token is
                        // observed by the time the handshake completes.
                        if (method == "initialize" && Progress is not ProgressMode.Silent && !progressStarted)
                        {
                            progressStarted = true;
                            await WriteAsync(ProgressBegin);
                            if (Progress is ProgressMode.Settled)
                            {
                                await WriteAsync(ProgressEnd);
                            }
                        }

                        var result = ResultFor(method);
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

        private string? ResultFor(string method)
        {
            switch (method)
            {
                case "initialize":
                {
                    // The full set, minus whatever the test withheld: a server that never declared a capability is exactly the
                    // one whose requests come back empty, so withholding is how a test says "this server cannot do it".
                    var capabilities = new (string Name, string Json)[]
                    {
                        ("positionEncoding", "\"positionEncoding\":\"utf-16\""),
                        ("textDocumentSync", "\"textDocumentSync\":2"),
                        ("documentSymbolProvider", "\"documentSymbolProvider\":true"),
                        ("referencesProvider", "\"referencesProvider\":true"),
                        ("workspaceSymbolProvider", "\"workspaceSymbolProvider\":true"),
                    };
                    return "{\"capabilities\":{"
                        + string.Join(
                            ',',
                            capabilities
                                .Where(capability => !WithoutCapabilities.Contains(capability.Name, StringComparer.Ordinal))
                                .Select(capability => capability.Json))
                        + "}}";
                }
                case "textDocument/documentSymbol":
                    return DocumentSymbols;
                case "workspace/symbol":
                    return WorkspaceSymbols;
                case "textDocument/references":
                    return References;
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
    /// <param name="installed">False makes the start fail the way a machine without that executable does.</param>
    private sealed class FakeProcess(FakeLspServer server, string command, bool installed = true)
        : LanguageServerProcess(new LanguageServerLaunch(command))
    {
        private bool running;

        public override bool IsRunning => running;

        public override ProcessStreams Start()
        {
            if (!installed)
            {
                throw new LanguageServerNotFoundException(command);
            }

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
