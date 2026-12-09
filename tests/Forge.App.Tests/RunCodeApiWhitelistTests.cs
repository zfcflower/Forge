using Forge.Plugin.Sdk;
using Forge.Scripting;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The API whitelist a script compiles against. <c>System.IO</c> stays a banned namespace, but a path is also just a string,
/// so the members that only split and join text are allowed while everything that reads the file system or the environment
/// stays out; a namespace name grants nothing by itself — neither a <c>using</c> directive nor the prefix of a qualified name —
/// so the ban lands on the type or member a script binds. These pin the line between "name a file" and "touch it", in both
/// spellings, because a widening that slipped either way would show up here and nowhere else.
/// </summary>
public sealed class RunCodeApiWhitelistTests
{
    private static async Task<ScriptCompilation> CompileAsync(string code)
    {
        var compiler = new ScriptCodeCompiler();
        return await compiler.CompileAsync(code, new CodeExecutionOptions(), CancellationToken.None);
    }

    /// <summary>Text of the failure, with the whole result on a null so the assertion names what actually happened.</summary>
    private static string Error(ScriptCompilation compilation) =>
        Assert.IsType<string>(compilation.Error);

    // forge-scripting/R7
    [Fact]
    public async Task Path_string_arithmetic_compiles_inside_the_banned_namespace()
    {
        var compilation = await CompileAsync(
            """
            using System.IO;
            return Path.GetFileName(Path.Combine("src/Forge.IO", "ReadTool.cs"));
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    [Fact]
    public async Task A_fully_qualified_path_call_compiles()
    {
        var compilation = await CompileAsync(
            """
            return System.IO.Path.GetFileName("src/Forge.IO/Tools/ReadTool.cs");
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    [Fact]
    public async Task A_path_call_that_reads_the_environment_is_refused()
    {
        var compilation = await CompileAsync(
            """
            using System.IO;
            return Path.GetFullPath("src");
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("banned API: System.IO.Path.GetFullPath", Error(compilation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_call_is_still_refused()
    {
        var compilation = await CompileAsync(
            """
            using System.IO;
            return File.ReadAllText("src/Forge.IO/Tools/ReadTool.cs");
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("banned API: System.IO.File.ReadAllText", Error(compilation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fully_qualified_file_call_is_still_refused()
    {
        var compilation = await CompileAsync(
            """
            return System.IO.File.ReadAllText("src/Forge.IO/Tools/ReadTool.cs");
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("banned API: System.IO.File.ReadAllText", Error(compilation), StringComparison.Ordinal);
    }

    // forge-scripting/R7
    [Fact]
    public async Task Stopwatch_compiles_inside_the_banned_diagnostics_namespace()
    {
        var compilation = await CompileAsync(
            """
            using System.Diagnostics;
            var sw = Stopwatch.StartNew();
            var start = Stopwatch.GetTimestamp();
            sw.Stop();
            var elapsed = Stopwatch.GetElapsedTime(start);
            return sw.ElapsedMilliseconds + elapsed.TotalMilliseconds;
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    [Fact]
    public async Task A_fully_qualified_stopwatch_constructor_compiles()
    {
        var compilation = await CompileAsync(
            """
            var sw = new System.Diagnostics.Stopwatch();
            sw.Start();
            sw.Restart();
            return sw.IsRunning;
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    // forge-scripting/R7
    [Fact]
    public async Task Non_stopwatch_types_in_system_diagnostics_remain_refused()
    {
        var process = await CompileAsync(
            """
            return System.Diagnostics.Process.GetCurrentProcess().Id;
            """);

        Assert.False(process.Ok);
        Assert.Contains("does not compile", Error(process), StringComparison.Ordinal);

        var stackTrace = await CompileAsync(
            """
            using System.Diagnostics;
            return new StackTrace().ToString();
            """);

        Assert.False(stackTrace.Ok);
        Assert.Contains("banned API: System.Diagnostics.StackTrace", Error(stackTrace), StringComparison.Ordinal);

        var debugger = await CompileAsync(
            """
            using System.Diagnostics;
            Debugger.Break();
            """);

        Assert.False(debugger.Ok);
        Assert.Contains("banned API: System.Diagnostics.Debugger.Break", Error(debugger), StringComparison.Ordinal);
    }

    // forge-scripting/R7
    [Fact]
    public async Task Path_uri_and_json_nodes_compile_without_a_using_of_their_own()
    {
        // The three natural spellings that used to fail with CS0103/CS1069: the import table carries System.IO and
        // System.Text.Json.Nodes, the reference set carries System.Private.Uri. The ban still lands on the File members above.
        var path = await CompileAsync("""return Path.Combine("src", "Forge.IO");""");
        Assert.True(path.Ok, path.Error);

        var uri = await CompileAsync("""return new Uri("https://example.invalid/a").Host;""");
        Assert.True(uri.Ok, uri.Error);

        var nodes = await CompileAsync("""return JsonNode.Parse("{\"a\":1}")!.ToJsonString();""");
        Assert.True(nodes.Ok, nodes.Error);
    }
}
