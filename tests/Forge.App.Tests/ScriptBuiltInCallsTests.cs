using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Forge.HostClient;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.ScriptRuntime;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one-line built-in calls a script makes (<c>await Edit(...)</c>, <c>await Sh(...)</c>): compiled through the real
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
        Assert.Equal("1|2|3", result.Content);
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
            var listed = await Sh("dotnet test", timeoutSeconds: 120);
            var found = await Grep("retryPolicy", path: "src", regex: true, totalChars: 4000);
            var positional = await Grep("Retry", "src", "*.cs", true, false, 2);
            var around = await Read("src/a.cs", pattern: "maxAttempts", context: 2, maxChars: 4000);
            var files = await Find("*.cs", "src", 3, 50);
            var built = await Sh("dotnet build", workdir: "src");
            var page = await WebFetch("https://example.com/docs", maxChars: 5000);
            var results = await WebSearch("script tool surface", count: 7);
            var entries = await Ls("src", 1);
            return edited + "|" + listed;
            """,
            host,
            [Declared("edit"), Declared("bash"), Declared("grep"), Declared("read"), Declared("find"), Declared("web_fetch"), Declared("web_search"), Declared("ls")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("edit ok|bash ok", result.Content);
        Assert.Equal(
            [
                ("edit", """{"path":"src/a.cs","old_string":"maxAttempts: 3","new_string":"maxAttempts: 5"}"""),
                ("edit", """{"path":"src/b.cs","old_string":"x","new_string":"y","replace_all":true}"""),
                ("bash", """{"command":"dotnet test","timeout_seconds":120}"""),
                ("grep", """{"pattern":"retryPolicy","path":"src","regex":true,"total_chars":4000}"""),
                // Positions follow the grep schema (pattern, path, glob, regex, case_sensitive, context, ...).
                ("grep", """{"pattern":"Retry","path":"src","glob":"*.cs","regex":true,"case_sensitive":false,"context":2}"""),
                ("read", """{"path":"src/a.cs","pattern":"maxAttempts","context":2,"max_chars":4000}"""),
                // The appended calls prove the new parameters travel under the tool's own names, and that the optionals
                // the script did not give (bash timeout_seconds here) are absent from the JSON.
                ("find", """{"pattern":"*.cs","path":"src","depth":3,"limit":50}"""),
                ("bash", """{"command":"dotnet build","workdir":"src"}"""),
                ("web_fetch", """{"url":"https://example.com/docs","maxChars":5000}"""),
                ("web_search", """{"query":"script tool surface","count":7}"""),
                ("ls", """{"path":"src","depth":1}"""),
            ],
            host.Calls);
    }

    // forge-script-runtime/R6: a parameter the description does not name is a call the model cannot write from the
    // schema it knows, so every public tool method and parameter of ScriptGlobals appears in the run_code description.
    [Fact]
    public void Every_one_line_call_and_its_parameters_are_documented_in_the_run_code_description()
    {
        var text = RunCodeDescription.Build(new RunCodeProxyOptions(), new CodeExecutionOptions());

        // The proof is per signature, not per whole text: short names like "path" or "to" appear all over the
        // prose, so a whole-text Contains stays green while a signature loses one - and the model writes the call from
        // that signature. One signature span "Name( ... )" must name every parameter; the row "Copy/Move(from, to,
        // overwrite?)" lets Copy share Move's span, and the least-documented span is what gets reported.
        var missing = new List<string>();
        foreach (var method in typeof(ScriptGlobals).GetMethods(
                     BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            // The compiler-generated property accessors (get_Tools, get_Cancellation) are not script-facing calls;
            // IsSpecialName is the cut. The properties themselves are listed as members in the description's table.
            if (method.IsSpecialName)
            {
                continue;
            }
            var documented = false;
            string? leastAbsent = null;
            var fewestAbsent = int.MaxValue;
            for (var at = text.IndexOf(method.Name, StringComparison.Ordinal); at >= 0;
                 at = text.IndexOf(method.Name, at + 1, StringComparison.Ordinal))
            {
                // Only a name followed by "(" - or "/" for the shared Copy/Move row - opens a signature.
                var after = at + method.Name.Length;
                if (after >= text.Length || (text[after] != '(' && text[after] != '/'))
                {
                    continue;
                }

                var close = text.IndexOf(')', at);
                if (close < 0)
                {
                    break;
                }

                documented = true;
                var absent = method.GetParameters()
                    .Select(parameter => parameter.Name ?? "")
                    .Where(name => !text[at..close].Contains(name, StringComparison.Ordinal))
                    .ToList();
                if (absent.Count == 0)
                {
                    leastAbsent = null;
                    break;
                }

                if (absent.Count < fewestAbsent)
                {
                    fewestAbsent = absent.Count;
                    leastAbsent = method.Name + "'s parameter(s) " + string.Join(", ", absent);
                }
            }

            if (!documented)
            {
                missing.Add(method.Name);
            }
            else if (leastAbsent is not null)
            {
                missing.Add(leastAbsent);
            }
        }

        Assert.True(missing.Count == 0, "not in the run_code description: " + string.Join(", ", missing));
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
        Assert.Equal("done\n[log]\n" + new string('a', 30_000) + "\ntail", result.Content);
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
        Assert.Equal("echo ok", valueResult.Content);
        Assert.Equal([("echo", """{"x":7}""")], host.Calls);

        var voidResult = await RunWithCompilerAsync(
            compiler,
            """Log("side-effect");""",
            host,
            []);
        Assert.False(voidResult.IsError, voidResult.Content);
        Assert.Equal("null\n[log]\nside-effect", voidResult.Content);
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
        Assert.Equal("{\"tag\":\"first\"}|{\"tag\":\"queued\"}", result.Content);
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
