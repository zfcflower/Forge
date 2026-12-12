using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Forge.HostClient;
using Forge.IO.Tools;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.ScriptRuntime;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one-line built-in calls a script makes (<c>await Edit(...)</c>, <c>await Shell(...)</c>): compiled through the real
/// whitelist and run through the real harness, they must reach the host as the tool's own name and argument names - a
/// wrong argument name would be a call the tool rejects, and an omitted default must not be sent at all.
/// </summary>
public sealed class ScriptBuiltInCallsTests
{
    private sealed class RecordingHost : IHostFacade
    {
        public List<(string Name, string Arguments)> Calls { get; } = [];

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add((name, arguments.GetRawText()));
            }

            return Task.FromResult(new HostToolResult(name + " ok"));
        }
    }

    private static ToolDeclaration Declared(string name) => new(name, name, "{}", Forge.Plugin.Sdk.ToolSideEffect.Write);

    /// <summary>A host that numbers its answers the way the main program numbers calls, so a header can name one.</summary>
    private sealed class NumberedHost : IHostFacade
    {
        private int count;

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref count);
            return Task.FromResult(new HostToolResult("answer " + number, Index: number));
        }
    }

    /// <summary>A host whose answer is as long as a tool's own budget allows, so the script-side cut is what shows.</summary>
    private sealed class LongAnswerHost(int length) : IHostFacade
    {
        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct) =>
            Task.FromResult(new HostToolResult(new string('r', length)));
    }

    /// <summary>
    /// The inner result cap is the same number the file tools cap themselves with. A smaller one cuts a `read` the tool's own
    /// schema promised 32000 characters for, and the script pays a second request for text it had already asked for.
    /// </summary>
    [Fact]
    public async Task An_inner_answer_is_cut_at_the_same_budget_its_tool_promises()
    {
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            var text = await Tools.Call("echo", new { });
            return text.Contains("kept 32000 of 40000") ? "cut at 32000" : "not cut at 32000";
            """,
            new LongAnswerHost(40_000),
            [Declared("echo")],
            new CodeExecutionOptions());

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\ncut at 32000", result.Content);
    }

    // forge-script-runtime/R6: the facade's JSON helpers are reached as `Tools.Json<T>(...)`, i.e. through an *instance*
    // property (`ScriptGlobals.Tools`). A static member there would be CS0176 for every script that follows the tool
    // description, so this compiles and runs one of those scripts.
    [Fact]
    public async Task The_facades_json_helpers_are_reachable_as_Tools_Json_from_a_script()
    {
        var result = await RunAsync(
            """
            var parsed = Tools.Json<Dictionary<string, int>>("{\"a\":1,\"b\":2}");
            var element = Tools.Json("{\"c\":3}");
            return parsed["a"] + "|" + parsed["b"] + "|" + element.GetProperty("c").GetInt32();
            """,
            new RecordingHost(),
            []);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\n1|2|3", result.Content);
    }

    // forge-script-runtime/R6
    [Fact]
    public async Task Built_in_calls_reach_the_host_with_the_tools_own_argument_names()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var edited = await Edit("src/a.cs", "maxAttempts: 3", "maxAttempts: 5");
            var all = await Edit("src/b.cs", "x", "y", replaceAll: true);
            var listed = await Shell("dotnet test", timeoutSeconds: 120);
            var found = await Grep("retryPolicy", path: "src", regex: true, totalChars: 4000);
            var positional = await Grep("Retry", "src", "*.cs", true, false, 2);
            var around = await Read("src/a.cs", offset: 3, limit: 40);
            var files = await Find("*.cs", "src", 3, 4000);
            var built = await Shell("dotnet build", workdir: "src");
            var page = await WebFetch("https://example.com/docs", maxChars: 5000);
            var results = await WebSearch("script tool surface", limit: 7);
            var entries = await Ls("src", 2000);
            return edited + "|" + listed;
            """,
            host,
            [Declared("edit"), Declared("shell"), Declared("grep"), Declared("read"), Declared("find"), Declared("web_fetch"), Declared("web_search"), Declared("ls")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nedit ok|shell ok", result.Content);
        Assert.Equal(
            [
                ("edit", """{"path":"src/a.cs","oldString":"maxAttempts: 3","newString":"maxAttempts: 5"}"""),
                ("edit", """{"path":"src/b.cs","oldString":"x","newString":"y","replaceAll":true}"""),
                ("shell", """{"command":"dotnet test","timeoutSeconds":120}"""),
                ("grep", """{"pattern":"retryPolicy","path":"src","regex":true,"totalChars":4000}"""),
                // Positions follow the grep schema (pattern, path, glob, regex, caseSensitive, context, ...).
                ("grep", """{"pattern":"Retry","path":"src","glob":"*.cs","regex":true,"caseSensitive":false,"context":2}"""),
                ("read", """{"path":"src/a.cs","offset":3,"limit":40}"""),
                // The appended calls prove the new parameters travel under the tool's own names, and that the optionals
                // the script did not give (shell timeoutSeconds here) are absent from the JSON.
                ("find", """{"glob":"*.cs","path":"src","depth":3,"totalChars":4000}"""),
                ("shell", """{"command":"dotnet build","workdir":"src"}"""),
                ("web_fetch", """{"url":"https://example.com/docs","maxChars":5000}"""),
                ("web_search", """{"query":"script tool surface","limit":7}"""),
                ("ls", """{"path":"src","totalChars":2000}"""),
            ],
            host.Calls);
    }

    // forge-script-runtime/R6: a one-line call the description does not name is a call the model cannot know exists. The
    // description no longer repeats each signature: every helper takes the tool's own schema argument names, so
    // `Tools.Describe` is the one source and a second copy here would only drift.
    [Fact]
    public void Every_one_line_call_is_named_in_the_run_code_description()
    {
        var text = RunCodeDescription.Build(new RunCodeProxyOptions(), new CodeExecutionOptions());

        var missing = typeof(ScriptGlobals)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static method => !method.IsSpecialName)
            .Select(static method => method.Name)
            .Where(name => !text.Contains(name, StringComparison.Ordinal))
            .ToList();

        Assert.True(missing.Count == 0, "not in the run_code description: " + string.Join(", ", missing));
        // The hand-written-JSON entry point is the trap that cost a real session 25 compile failures.
        Assert.DoesNotContain("Tools.CallJson", text, StringComparison.Ordinal);
        // forge-script-runtime/R6: an MCP or plugin schema may use snake_case, so the description must not promise camelCase -
        // it sends the model to the schema itself, which is the only source that is right for every tool.
        Assert.DoesNotContain("(camelCase)", text, StringComparison.Ordinal);
        Assert.Contains("never assume a casing", text, StringComparison.Ordinal);
    }

    // forge-script-runtime/R6: one vocabulary, in the same order. Every helper parameter is its tool's schema property name
    // verbatim at the same position; a renamed parameter or a swapped pair turns this red.
    [Fact]
    public void Every_one_line_call_takes_the_schema_names_of_its_tool()
    {
        var tools = RunCodeToolSurface
            .Snapshot(new FileTools().All)
            .ToDictionary(static entry => entry.Name, StringComparer.Ordinal);
        var gaps = new List<string>();

        foreach (var (name, tool) in tools)
        {
            var methodName = char.ToUpperInvariant(name[0]) + name[1..];
            var method = typeof(ScriptGlobals).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
            if (method is null)
            {
                gaps.Add($"{name}: no one-line call {methodName}");
                continue;
            }

            using var schema = JsonDocument.Parse(tool.SchemaJson);
            var properties = schema.RootElement.GetProperty("properties").EnumerateObject()
                .Select(static property => property.Name)
                .ToArray();
            var parameters = method.GetParameters()
                .Select(static parameter => parameter.Name!)
                .ToArray();

            if (!parameters.SequenceEqual(properties, StringComparer.Ordinal))
            {
                gaps.Add(
                    $"{methodName}: parameters [{string.Join(", ", parameters)}] vs schema [{string.Join(", ", properties)}]");
            }
        }

        Assert.True(gaps.Count == 0, string.Join("; ", gaps));
    }

    // forge-script-runtime/R6: a model that reached for a harness tool inside a script was using the tool it wanted in the
    // wrong place, not making a typo, and the bare "Unknown tool" cost a real session six turns. Both refusal sites - Call
    // and Describe - have to name that, so the script re-sent for the right reason is one the model already knows.
    [Fact]
    public async Task An_undeclared_name_says_the_harness_tools_are_called_directly()
    {
        var result = await RunAsync(
            """
            string called;
            try
            {
                await Tools.Call("git_diff", new { });
                called = "no refusal";
            }
            catch (ToolCallException refusal)
            {
                called = refusal.Message;
            }

            string described;
            try
            {
                Tools.Describe("read_session");
                described = "no refusal";
            }
            catch (ToolCallException refusal)
            {
                described = refusal.Message;
            }

            return called + "\n---\n" + described;
            """,
            new RecordingHost(),
            [Declared("echo")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\n"
            + "Unknown tool 'git_diff'. Scripts cannot call the harness's own tools (session, agent tree, code mode itself, retrieval, `git_diff`, git write tools, review comments, extension authoring): call those directly instead. Available here: echo.\n"
            + "---\n"
            + "Unknown tool 'read_session'. Scripts cannot call the harness's own tools (session, agent tree, code mode itself, retrieval, `git_diff`, git write tools, review comments, extension authoring): call those directly instead. Available here: echo.",
            result.Content);
    }

    /// <summary>
    /// A script's log is part of its result and is bounded only by the result's own transport bound: a log cut far below it
    /// is text the model can never read back, so it re-runs the same search in smaller pieces - one wasted request per cut.
    /// </summary>
    // forge-script-runtime/R5
    [Fact]
    public async Task A_long_log_reaches_the_result_whole()
    {
        var result = await RunAsync(
            """
            Log(new string('a', 30_000));
            Log("tail");
            return "done";
            """,
            new RecordingHost(),
            []);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\ndone\n\n[--- log 1 · expression: new string('a', 30_000) ---]\n" + new string('a', 30_000)
            + "\n\n[--- log 2 · expression: \"tail\" ---]\ntail",
            result.Content);
    }

    /// <summary>
    /// One bound for the value and the log together. They used to get one each, twice the transport bound, and the proxy's
    /// guard then cut the log off the tail - so the reader lost both the answer and what the script said about it.
    /// </summary>
    // forge-script-runtime/R5
    [Fact]
    public async Task A_value_and_a_log_share_one_transport_bound()
    {
        // The budget has to leave room for both log headers (each one now carries a label) plus the truncation note, or the
        // log alone fills the bound and the case being pinned - the value giving way - never happens.
        var options = new CodeExecutionOptions { MaxResultChars = 260 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Log("first line");
            Log("tail");
            return new string('v', 5_000);
            """,
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.Content.Length <= options.MaxResultChars, result.Content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("result truncated", result.Content, StringComparison.Ordinal);
        Assert.StartsWith("[--- result ---]\n", result.Content, StringComparison.Ordinal);
        Assert.EndsWith(
            "\n[--- log 1 · expression: \"first line\" ---]\nfirst line\n\n[--- log 2 · expression: \"tail\" ---]\ntail",
            result.Content,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A logged tool result names the call that returned it - the same number the run's call ledger prints - so two similar
    /// results stay apart; a value that is no longer that exact text (or was never a tool result) falls back to the argument as
    /// the script wrote it, which is the only other fact there is.
    /// </summary>
    // forge-script-runtime/R7
    [Fact]
    public async Task A_logged_tool_result_names_its_call_and_anything_else_names_the_expression()
    {
        var result = await RunAsync(
            """
            var first = await Tools.Call("read", new { path = "src/a.cs" });
            Log(first);
            var second = await Tools.Call("read", new { path = "src/b.cs" });
            Log(second + "!");
            Log("step done");
            return "ok";
            """,
            new NumberedHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n"
            + "[--- log 1 · call #1: read src/a.cs ---]\nanswer 1\n\n"
            + "[--- log 2 · expression: second + \"!\" ---]\nanswer 2!\n\n"
            + "[--- log 3 · expression: \"step done\" ---]\nstep done",
            result.Content);
    }

    /// <summary>
    /// A header stays one line whatever the argument looked like in the source: newlines and runs of spaces fold to one space
    /// and a long expression is cut, because a header names a block and must not become a second copy of the script.
    /// </summary>
    // forge-script-runtime/R7
    [Fact]
    public async Task A_block_header_folds_and_cuts_the_expression_it_names()
    {
        var folded = await RunAsync(
            """
            Log("first" +
                "second");
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(folded.IsError, folded.Content);
        Assert.Equal("[--- result ---]\nok\n\n[--- log 1 · expression: \"first\" + \"second\" ---]\nfirstsecond", folded.Content);

        var literal = new string('a', 130);
        var cut = await RunAsync("Log(\"" + literal + "\");\nreturn \"ok\";", new RecordingHost(), []);

        Assert.False(cut.IsError, cut.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: \"" + new string('a', 119) + "… ---]\n" + literal,
            cut.Content);
    }

    /// <summary>
    /// A runtime error names the frames the script wrote. The wrapper's own entry frame carries <c>script.csx</c> only because
    /// the body is line-mapped into it, and its fixed line number is a line no script has.
    /// </summary>
    [Fact]
    public async Task A_runtime_error_drops_the_wrapper_frame_and_names_the_script_line()
    {
        var result = await RunAsync(
            """
            throw new InvalidOperationException("boom");
            """,
            new RecordingHost(),
            []);

        Assert.True(result.IsError);
        Assert.Contains("script.csx:line 1", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("ForgeScriptEntry.Run(", result.Content, StringComparison.Ordinal);
    }

    // forge-scripting/R6
    [Fact]
    public async Task Trailing_statement_expression_compiles_with_replaced_syntax_tree_after_warmup()
    {
        var compiler = new ScriptCodeCompiler();
        await compiler.WarmUpAsync(CancellationToken.None);

        var host = new RecordingHost();
        var valueResult = await RunWithCompilerAsync(
            compiler,
            """await Tools.Call("echo", new { x = 7 });""",
            host,
            [Declared("echo")]);
        Assert.False(valueResult.IsError, valueResult.Content);
        Assert.Equal("[--- result ---]\necho ok", valueResult.Content);
        Assert.Equal([("echo", """{"x":7}""")], host.Calls);

        var voidResult = await RunWithCompilerAsync(
            compiler,
            """Log("side-effect");""",
            host,
            []);
        Assert.False(voidResult.IsError, voidResult.Content);
        // No `return` means no answer at all: the head and a `null` line under it read as an answer the script gave.
        Assert.Equal("[--- log 1 · expression: \"side-effect\" ---]\nside-effect", voidResult.Content);
    }

    // forge-script-runtime/R6
    [Fact]
    public async Task Tools_Call_with_JsonElement_survives_disposing_its_JsonDocument_while_queued_on_concurrency_limit()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new GatedHost(firstEntered, releaseFirst);

        var options = new CodeExecutionOptions { MaxConcurrentToolCalls = 1 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Task<string> CallFromTransientDoc(string tag)
            {
                using var doc = System.Text.Json.JsonDocument.Parse("{\"tag\":\"" + tag + "\"}");
                return Tools.Call("echo", doc.RootElement);
            }

            var first = CallFromTransientDoc("first");
            var second = CallFromTransientDoc("queued");
            var answers = await Task.WhenAll(first, second);
            return answers[0] + "|" + answers[1];
            """,
            host,
            [Declared("echo")],
            options,
            onAfterStart: async () =>
            {
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseFirst.SetResult();
            });

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\n{\"tag\":\"first\"}|{\"tag\":\"queued\"}", result.Content);
    }

    private sealed class GatedHost(TaskCompletionSource firstEntered, TaskCompletionSource releaseFirst) : IHostFacade
    {
        private int count;

        public async Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var raw = arguments.GetRawText();
            if (Interlocked.Increment(ref count) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }

            return new HostToolResult(raw);
        }
    }

    /// <summary>
    /// A logged sequence is read only up to the item cap, and an iterator that never ends still answers: the serializer has no
    /// item limit of its own, so without the cap <c>Log(Ticks())</c> would enumerate until the run's budget killed it, and a
    /// long projection would be materialized to be then cut to the log's character bound.
    /// </summary>
    // forge-script-runtime/R7
    [Fact]
    public async Task A_logged_sequence_is_read_up_to_the_item_cap_and_says_so()
    {
        var capped = await RunAsync(
            """
            var numbers = System.Linq.Enumerable.Range(0, 250).Select(n => n * 2);
            Log(numbers);
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(capped.IsError, capped.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: numbers ---]\n[" +
            string.Join(",", System.Linq.Enumerable.Range(0, 200).Select(n => n * 2)) +
            "]\n[--- first 200 items · more not read: log a count, or Take(n) for the ones you want ---]",
            capped.Content);

        var endless = await RunAsync(
            """
            System.Collections.Generic.IEnumerable<int> Ticks()
            {
                for (var i = 0; ; i++)
                {
                    yield return i;
                }
            }

            Log(Ticks());
            return "done";
            """,
            new RecordingHost(),
            []);

        Assert.False(endless.IsError, endless.Content);
        Assert.Equal(
            "[--- result ---]\ndone\n\n[--- log 1 · expression: Ticks() ---]\n[" +
            string.Join(",", System.Linq.Enumerable.Range(0, 200)) +
            "]\n[--- first 200 items · more not read: log a count, or Take(n) for the ones you want ---]",
            endless.Content);
    }

    /// <summary>The cap bounds sequences, not the shapes a sequence-like value must keep: a dictionary stays an object and a
    /// JSON value keeps its serialized text, because bounding those would change what the block says the value was.</summary>
    // forge-script-runtime/R7
    [Fact]
    public async Task A_logged_dictionary_keeps_its_serialized_shape_under_the_cap()
    {
        var result = await RunAsync(
            """
            var counts = new System.Collections.Generic.Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
            Log(counts);
            Log(Tools.Json("{\"c\":3}").GetProperty("c"));
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: counts ---]\n{\"a\":1,\"b\":2}" +
            "\n\n[--- log 2 · expression: Tools.Json(\"{\\\"c\\\":3}\").GetProperty(\"c\") ---]\n3",
            result.Content);
    }

    private static Task<CodeExecutionResult> RunAsync(string code, IHostFacade host, IReadOnlyList<ToolDeclaration> tools) =>
        RunWithCompilerAsync(new ScriptCodeCompiler(), code, host, tools);

    private static Task<CodeExecutionResult> RunWithCompilerAsync(
        ScriptCodeCompiler compiler,
        string code,
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools) =>
        RunWithOptionsAsync(compiler, code, host, tools, new CodeExecutionOptions());

    private static async Task<CodeExecutionResult> RunWithOptionsAsync(
        ScriptCodeCompiler compiler,
        string code,
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools,
        CodeExecutionOptions options,
        Func<Task>? onAfterStart = null)
    {
        var compilation = await compiler.CompileAsync(code, options, CancellationToken.None);
        Assert.True(compilation.Ok, compilation.Error);

        var context = new AssemblyLoadContext("script-built-ins", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(compilation.Image!));
            var entry = assembly.GetType(ScriptArtifact.DefaultEntryPointType)!
                .GetMethod(ScriptArtifact.DefaultEntryPointMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .CreateDelegate<ScriptEntryPoint>();
            var runTask = ScriptHarness.RunAsync(
                entry, host, new ScriptRunSettings(tools, options, 30_000), CancellationToken.None);
            if (onAfterStart is not null)
            {
                await onAfterStart();
            }

            return await runTask;
        }
        finally
        {
            context.Unload();
        }
    }
}
