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

    [Fact]
    public async Task Built_in_calls_reach_the_host_with_the_tools_own_argument_names()
    {
        var compilation = await new ScriptCodeCompiler().CompileAsync(
            """
            var edited = await Edit("src/a.cs", "maxAttempts: 3", "maxAttempts: 5");
            var all = await Edit("src/b.cs", "x", "y", replaceAll: true);
            var listed = await Sh("dotnet test", timeoutSeconds: 120);
            var found = await Grep("retryPolicy", path: "src", regex: true, totalChars: 4000);
            return edited + "|" + listed;
            """,
            new CodeExecutionOptions(),
            CancellationToken.None);
        Assert.True(compilation.Ok, compilation.Error);

        var context = new AssemblyLoadContext("script-built-ins", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(compilation.Image!));
            var entry = assembly.GetType(ScriptArtifact.DefaultEntryPointType)!
                .GetMethod(ScriptArtifact.DefaultEntryPointMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .CreateDelegate<ScriptEntryPoint>();
            var host = new RecordingHost();

            var result = await ScriptHarness.RunAsync(
                entry,
                host,
                new ScriptRunSettings([Declared("edit"), Declared("bash"), Declared("grep")], new CodeExecutionOptions(), 30_000),
                CancellationToken.None);

            Assert.False(result.IsError, result.Content);
            Assert.Equal("edit ok|bash ok", result.Content);
            Assert.Equal(
                [
                    ("edit", """{"path":"src/a.cs","old_string":"maxAttempts: 3","new_string":"maxAttempts: 5"}"""),
                    ("edit", """{"path":"src/b.cs","old_string":"x","new_string":"y","replace_all":true}"""),
                    ("bash", """{"command":"dotnet test","timeout_seconds":120}"""),
                    ("grep", """{"pattern":"retryPolicy","path":"src","regex":true,"total_chars":4000}"""),
                ],
                host.Calls);
        }
        finally
        {
            context.Unload();
        }
    }
}
