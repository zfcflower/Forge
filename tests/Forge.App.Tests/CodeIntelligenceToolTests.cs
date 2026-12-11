using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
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
        // forge-app-agents/R7: the five tools read ToolOptions.ReadMaxChars - the one number the settings page edits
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
        Assert.Matches(@"… \(\d+ more not shown; narrow the question\)$", cut.Content.ReplaceLineEndings("\n"));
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
        // forge-app-agents/R8: the server returns references in its own order, and a lexical sort of the rendered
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
    public async Task Diagnostics_reports_errors_and_warnings_at_the_default_threshold_and_drops_hints()
    {
        Make("broken.cs", "class C\n{\n    void M( { }\n}\n");
        using var server = new FakeLspServer
        {
            Diagnostics = """
                {"kind":"full","resultId":"r1","items":[
                  {"range":{"start":{"line":2,"character":4},"end":{"line":2,"character":12}},"severity":2,"code":"CS1003","source":"csharp","message":"Syntax error, ',' expected"},
                  {"range":{"start":{"line":2,"character":9},"end":{"line":2,"character":10}},"severity":1,"code":"CS1026","source":"csharp","message":") expected"},
                  {"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":5}},"severity":4,"code":"IDE0005","message":"Using directive is unnecessary."}
                ]}
                """,
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "diagnostics").InvokeAsync(
            new ToolCall("call", "diagnostics", """{"path":"broken.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        // Errors before warnings, each one line with its code, and the hint left out: the default threshold is `warning`.
        Assert.Equal(
            [
                "broken.cs:3:10 error ) expected [CS1026]",
                "broken.cs:3:5 warning Syntax error, ',' expected [CS1003]",
            ],
            result.Content.Split('\n'));
    }

    [Fact]
    public async Task Diagnostics_with_no_finding_states_the_threshold_it_checked()
    {
        Make("clean.cs", "class C { }\n");
        using var server = new FakeLspServer();
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "diagnostics").InvokeAsync(
            new ToolCall("call", "diagnostics", """{"path":"clean.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        // "clean" and "checked nothing" must not read the same, so the answer says which severity it looked for.
        Assert.Equal("clean.cs: no errors or warnings.", result.Content);
    }

    [Fact]
    public async Task Diagnostics_answers_a_failed_pull_with_the_failure_rather_than_a_stale_push_record()
    {
        // forge-app-agents/R4: a pull that did not happen is not an empty answer. The server pushes a record when the document
        // opens and then fails the pull request, which is what a crash or a lost lease looks like; serving that push record
        // would report an error the edit may already have fixed, and would do it with the confidence of a fresh answer.
        Make("clean.cs", "class C { }\n");
        using var server = new FakeLspServer
        {
            DeclaresDiagnosticPull = true,
            DiagnosticsError = "server crashed",
            PushOnOpenItems = """[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":5}},"severity":1,"code":"CS9999","message":"fixed an hour ago"}]""",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "diagnostics").InvokeAsync(
            new ToolCall("call", "diagnostics", """{"path":"clean.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError, result.Content);
        Assert.StartsWith("diagnostics: the language server did not answer for 'clean.cs'", result.Content, StringComparison.Ordinal);
        Assert.Contains("server crashed", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("fixed an hour ago", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostics_reports_a_pull_servers_empty_answer_as_clean_even_with_a_push_record()
    {
        // The other half of R4: an empty pull answer is the answer ("clean"), so a push record left over from before the edit
        // must not surface through it. The two records stay disjoint in this direction too.
        Make("clean.cs", "class C { }\n");
        using var server = new FakeLspServer
        {
            DeclaresDiagnosticPull = true,
            Diagnostics = """{"kind":"full","items":[]}""",
            PushOnOpenItems = """[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":5}},"severity":1,"code":"CS9999","message":"fixed an hour ago"}]""",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "diagnostics").InvokeAsync(
            new ToolCall("call", "diagnostics", """{"path":"clean.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("clean.cs: no errors or warnings.", result.Content);
        Assert.Contains(server.Requests, request => request.Method == "textDocument/diagnostic");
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
    public async Task Diagnostics_reads_the_push_records_of_a_server_that_declares_no_pull_provider()
    {
        // forge-app-agents/R4: the two records are disjoint. A server that never declared `diagnosticProvider` keeps no pull
        // answer, so the pushes are all there is - and the request must not be sent at all, which is what makes the answer
        // "clean" honest rather than an empty reply standing in for a real one.
        Make("clean.cs", "class C { }\n");
        using var server = new FakeLspServer
        {
            DeclaresDiagnosticPull = false,
            Diagnostics = """{"kind":"full","items":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":5}},"severity":1,"code":"CS0000","message":"from pull"}]}""",
        };
        var (tools, _, pool) = await StartAsync(server);
        await using var _ = pool;

        var result = await Tool(tools, "diagnostics").InvokeAsync(
            new ToolCall("call", "diagnostics", """{"path":"clean.cs"}"""),
            Context(workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("clean.cs: no errors or warnings.", result.Content);
        Assert.DoesNotContain(server.Requests, request => request.Method == "textDocument/diagnostic");
    }

    [Fact]
    public void Every_built_in_kind_holds_the_five_tools()
    {
        // forge-app-agents/R5: a kind whose whitelist omits one of them silently loses it, and the loss is invisible - the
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
        // forge-app-agents/R6: listed in the catalog and not in `Required`, so a stored switch takes effect. A tool the user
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
            ["file_outline", "find_symbol", "goto_definition", "find_references", "diagnostics"],
            tools.Select(tool => tool.Definition.Name));
        Assert.All(tools, tool => Assert.Equal(ToolSideEffect.ReadOnly, tool.SideEffect));

        // The two position tools share one schema and it demands all three parts; the other three do not take a position at
        // all, so filling the wrong one is not expressible.
        foreach (var name in new[] { "goto_definition", "find_references" })
        {
            var schema = Tool(tools, name).Definition.InputSchemaJson;
            Assert.Contains("\"required\":[\"path\",\"line\",\"symbol\"]", schema, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("\"line\"", Tool(tools, "file_outline").Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"line\"", Tool(tools, "find_symbol").Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"line\"", Tool(tools, "diagnostics").Definition.InputSchemaJson, StringComparison.Ordinal);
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

        public string DocumentSymbols { get; init; } = "[]";

        public string WorkspaceSymbols { get; init; } = "[]";

        /// <summary>The <c>textDocument/references</c> result, in whatever order the server chose.</summary>
        public string References { get; init; } = "[]";

        public string Diagnostics { get; init; } = """{"kind":"full","items":[]}""";

        /// <summary>
        /// When set, <c>textDocument/diagnostic</c> is answered with a JSON-RPC error carrying this message instead of a
        /// result: the same shape a server that crashed or lost its lease produces, which is not an empty answer.
        /// </summary>
        public string? DiagnosticsError { get; init; }

        /// <summary>
        /// A diagnostics payload the server pushes (as a notification) when a document is opened, i.e. the push record a
        /// pull-capable server leaves in the store. Used to prove that record is never served as a pull answer.
        /// </summary>
        public string? PushOnOpenItems { get; init; }

        /// <summary>Whether the initialization result declares <c>diagnosticProvider</c> (LSP 3.17 pull support).</summary>
        public bool DeclaresDiagnosticPull { get; init; } = true;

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
                            // A notification: the only one this fake answers is the open, which is when a server publishes
                            // the push record some tools must not mistake for a pull answer.
                            if (method == "textDocument/didOpen" && PushOnOpenItems is { Length: > 0 } pushed)
                            {
                                using var opened = JsonDocument.Parse(parameters);
                                var uri = opened.RootElement.GetProperty("textDocument").GetProperty("uri").GetString();
                                await WriteAsync($$$"""{"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":{{{JsonSerializer.Serialize(uri)}}},"diagnostics":{{{pushed}}}}}""");
                            }

                            continue;
                        }

                        if (method == "textDocument/diagnostic" && DiagnosticsError is { Length: > 0 } failure)
                        {
                            await WriteAsync($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32603,"message":{{{JsonSerializer.Serialize(failure)}}}}}""");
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
                {
                    // forge-app-agents/R4: the pull capability is declared or not, and the tool branches on it alone.
                    const string head =
                        """{"capabilities":{"positionEncoding":"utf-16","textDocumentSync":2,"documentSymbolProvider":true,"definitionProvider":true,"referencesProvider":true,"workspaceSymbolProvider":true""";
                    return DeclaresDiagnosticPull
                        ? head + ""","diagnosticProvider":{"interFileDependencies":false,"workspaceDiagnostics":false}}}"""
                        : head + "}}";
                }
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
                case "textDocument/diagnostic":
                    return Diagnostics;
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
