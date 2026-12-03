using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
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
            return edited + "|" + listed;
            """,
            host,
            [Declared("edit"), Declared("bash"), Declared("grep"), Declared("read")]);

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
            ],
            host.Calls);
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

    private static async Task<CodeExecutionResult> RunAsync(string code, IHostFacade host, IReadOnlyList<ToolDeclaration> tools)
    {
        var compilation = await new ScriptCodeCompiler().CompileAsync(code, new CodeExecutionOptions(), CancellationToken.None);
        Assert.True(compilation.Ok, compilation.Error);

        var context = new AssemblyLoadContext("script-built-ins", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(compilation.Image!));
            var entry = assembly.GetType(ScriptArtifact.DefaultEntryPointType)!
                .GetMethod(ScriptArtifact.DefaultEntryPointMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .CreateDelegate<ScriptEntryPoint>();
            return await ScriptHarness.RunAsync(
                entry, host, new ScriptRunSettings(tools, new CodeExecutionOptions(), 30_000), CancellationToken.None);
        }
        finally
        {
            context.Unload();
        }
    }
}
