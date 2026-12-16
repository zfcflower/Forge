using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a command's answer must not do: repeat the same warning a hundred times (MSBuild's locked-file retry does), start
/// a build that cannot finish because its own output is open, fail a line only the shell can start, or run a command twice.
/// All are pinned here end to end through the tool.
/// </summary>
public sealed class ShellOutputTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-shell-output-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>Answers the n-th start with the n-th result (the last one repeats).</summary>
    private sealed class RecordingRunner(ProcessResult[] results) : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(results[Math.Min(Requests.Count, results.Length) - 1]);
        }
    }

    private static ToolCall Call(string command) =>
        new("call", "shell", JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command }));

    private static ProcessResult Result(string stdout) =>
        new(0, stdout, string.Empty, stdout.Length, 0, false, false, ProcessEndReason.Exited, TimeSpan.FromMilliseconds(5));

    private static ProcessResult NotStarted(string program) =>
        new(ProcessRunner.StartFailedExitCode, string.Empty, $"Could not start '{program}': not found", 0, 0, false, false,
            ProcessEndReason.NotStarted, TimeSpan.Zero);

    private async Task<(ToolResult Result, RecordingRunner Runner)> RunAsync(string command, params ProcessResult[] results)
    {
        var runner = new RecordingRunner(results);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var context = new ToolContext("session", workspace);
        return (await shell.InvokeAsync(Call(command), context, CancellationToken.None), runner);
    }

    /// <summary>A runner that answers from the request: the full-output file it reports is the one the tool asked for.</summary>
    private sealed class FullOutputRunner(long bytes, bool complete, bool truncated = true) : IProcessRunner
    {
        public ProcessRequest? Request { get; private set; }

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            var path = Path.Combine(request.FullOutputDirectory!, "stdout.log");
            return Task.FromResult(Result("hello") with
            {
                StdoutFile = new FullOutputFile(path, bytes, complete),
                StdoutTruncated = truncated,
            });
        }
    }

    [Fact]
    public async Task A_long_run_of_lines_that_differ_only_in_digits_folds_to_one_line_and_a_count_on_the_header()
    {
        var warnings = string.Join('\n', Enumerable.Range(1, 12).Select(retry => $"warning MSB3026: retry {retry} for Forge.IO.dll"));

        var (result, _) = await RunAsync("dotnet build Demo.csproj", Result(warnings + "\n"));

        var content = result.Content;

        // The count is a note about the stream, so it rides the header: a fact standing between the command's own lines is
        // exactly what the prompt teaches the model to read as that command's output, and to copy back into a file unchanged.
        Assert.Contains(
            $"[--- stdout · {warnings.Length + 1} bytes · 11 identical lines folded ---]\nwarning MSB3026: retry 1 for Forge.IO.dll",
            content);
        Assert.Single(content.Split('\n'), line => line.Contains("identical lines folded", StringComparison.Ordinal));
        Assert.DoesNotContain("retry 2", content);
    }

    [Fact]
    public async Task A_short_run_and_a_different_line_stay_verbatim()
    {
        var text = "warning MSB3026: retry 1\nwarning MSB3026: retry 1\nwarning MSB3026: retry 1\nwarning MSB3026: retry 1\nbuild failed\n";

        var (result, _) = await RunAsync("dotnet build Demo.csproj", Result(text));

        Assert.Contains(
            $"[--- stdout · {text.Length} bytes ---]\n"
            + "warning MSB3026: retry 1\nwarning MSB3026: retry 1\nwarning MSB3026: retry 1\nwarning MSB3026: retry 1\nbuild failed\n",
            result.Content);
        Assert.DoesNotContain("folded", result.Content);
    }

    [Fact]
    public async Task A_stream_that_stopped_on_a_read_error_is_not_reported_as_the_whole_output()
    {
        // forge-io/R13: a pump that ended on a read error (a killed grandchild holding the pipe, a closed handle) captured less
        // than the child wrote. The header has to say so, or a short capture reads exactly like a complete one.
        var (result, _) = await RunAsync("cat build.log", Result("first line\n") with { StdoutIncomplete = true });

        Assert.False(result.IsError, result.Content);
        Assert.Contains("[--- stdout · 11 bytes · cut by a read error ---]\nfirst line\n", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("truncated", result.Content);
    }

    [Fact]
    public async Task A_held_output_assembly_fails_the_build_before_anything_runs()
    {
        // File sharing locks are a Windows behaviour: elsewhere the assembly is readable while it is held, so the probe
        // that stops this build cannot fire and the case says so instead of passing on nothing.
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "holding an assembly open is a Windows file-sharing rule");

        var project = Path.Combine(workspace, "Demo.csproj");
        File.WriteAllText(project, "<Project />");
        var assembly = Path.Combine(workspace, "bin", "Debug", "net11.0", "Demo.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        File.WriteAllText(assembly, "x");

        using var held = new FileStream(assembly, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (result, runner) = await RunAsync("dotnet build Demo.csproj", Result("should not run\n"));

        Assert.True(result.IsError);
        Assert.Equal(
            $"shell: not started: '{assembly}' is held open by another process (a running build output is the usual cause); "
            + "close it or build a copy.",
            result.Content);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_held_output_of_a_referenced_project_fails_the_build_before_anything_runs()
    {
        // The report's production failure: a test project builds Forge.App first, and the running app's lock is on
        // Forge.App.dll, not on the test project's own bin. The reference graph (with a cycle) is probed too.
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "holding an assembly open is a Windows file-sharing rule");

        Directory.CreateDirectory(Path.Combine(workspace, "Lib"));
        File.WriteAllText(
            Path.Combine(workspace, "Demo.csproj"),
            """<Project><ItemGroup><ProjectReference Include="Lib/Lib.csproj" /></ItemGroup></Project>""");
        File.WriteAllText(
            Path.Combine(workspace, "Lib", "Lib.csproj"),
            """<Project><ItemGroup><ProjectReference Include="../Demo.csproj" /></ItemGroup></Project>""");
        var assembly = Path.Combine(workspace, "Lib", "bin", "Debug", "net11.0", "Lib.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        File.WriteAllText(assembly, "x");

        using var held = new FileStream(assembly, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (result, runner) = await RunAsync("dotnet build Demo.csproj", Result("should not run\n"));

        Assert.True(result.IsError);
        Assert.Equal(
            $"shell: not started: '{assembly}' is held open by another process (a running build output is the usual cause); "
            + "close it or build a copy.",
            result.Content);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_conditional_reference_does_not_block_a_build()
    {
        // MSBuild evaluates a Condition on the ItemGroup or an ancestor too: a reference that would not be built must not
        // let a lock on its output stop the build.
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "holding an assembly open is a Windows file-sharing rule");

        Directory.CreateDirectory(Path.Combine(workspace, "Lib"));
        File.WriteAllText(
            Path.Combine(workspace, "Demo.csproj"),
            """<Project><ItemGroup Condition="'$(TargetFramework)' == 'net11.0'"><ProjectReference Include="Lib/Lib.csproj" /></ItemGroup></Project>""");
        File.WriteAllText(Path.Combine(workspace, "Lib", "Lib.csproj"), "<Project />");
        var assembly = Path.Combine(workspace, "Lib", "bin", "Debug", "net11.0", "Lib.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        File.WriteAllText(assembly, "x");

        using var held = new FileStream(assembly, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (result, runner) = await RunAsync("dotnet build Demo.csproj", Result("done\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task A_build_whose_output_is_free_still_runs()
    {
        var project = Path.Combine(workspace, "Demo.csproj");
        File.WriteAllText(project, "<Project />");
        var assembly = Path.Combine(workspace, "bin", "Debug", "net11.0", "Demo.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        File.WriteAllText(assembly, "x");

        var (result, runner) = await RunAsync("dotnet build Demo.csproj", Result("done\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task A_bare_word_the_system_cannot_start_runs_once_more_through_the_shell()
    {
        // `true`, `echo` and `dir` are shell builtins on Windows and `npm` is a .cmd shim: direct mode cannot start them.
        var shell = ShellResolver.Resolve(ToolOptions.Default.ShellPath);

        var (result, runner) = await RunAsync("true", NotStarted("true"), Result("ok\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal("true", runner.Requests[0].FileName);
        Assert.Equal(shell.FileName, runner.Requests[1].FileName);
        Assert.Equal(shell.ArgumentsForScript("true"), runner.Requests[1].Arguments);
        Assert.Contains($"[--- mode: script ({shell.DialectName}) ---]\n", result.Content);
    }

    [Fact]
    public async Task A_glob_goes_through_the_shell_even_though_the_read_only_judgment_accepts_one()
    {
        // The read-only line judgment reads a glob as a literal argument (`-Include *.axaml`); running the command may not:
        // only a shell expands a glob, so direct mode must still refuse the vector for the line.
        var shell = ShellResolver.Resolve(ToolOptions.Default.ShellPath);

        var (result, runner) = await RunAsync("cat *.txt", Result("a\n"));

        Assert.False(result.IsError, result.Content);
        Assert.Equal(shell.FileName, Assert.Single(runner.Requests).FileName);
        Assert.Contains($"[--- mode: script ({shell.DialectName}) ---]", result.Content);
    }

    [Fact]
    public async Task A_direct_command_that_exited_with_minus_one_is_reported_and_never_run_again()
    {
        var exited = new ProcessResult(-1, "half done\n", string.Empty, 10, 0, false, false, ProcessEndReason.Exited, TimeSpan.Zero);

        var (result, runner) = await RunAsync("dotnet tool run migrate", exited);

        Assert.False(result.IsError, result.Content);
        Assert.Single(runner.Requests);
        Assert.Contains("exit: -1", result.Content);
        Assert.Contains("half done", result.Content);
    }

    [Fact]
    public async Task A_timeout_above_the_ceiling_is_capped_and_the_run_says_which_value_applied()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["command"] = "dotnet tool run migrate",
            ["timeoutSeconds"] = 9_999,
        });
        var runner = new RecordingRunner([Result("ok\n")]);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(
            new ToolCall("call", "shell", json),
            new ToolContext("session", workspace),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        var lines = result.Content.Split('\n');
        Assert.Equal("[--- command: dotnet tool run migrate ---]", lines[0]);
        Assert.Equal("[--- mode: direct ---]", lines[1]);

        // The command got the longest allowed run, not the one it asked for; the line sits next to `mode:` because it is the
        // other half of how this run was set up.
        Assert.Equal("[--- timeoutSeconds 9999 requested · capped at 600 ---]", lines[2]);
    }

    [Fact]
    public async Task A_timeout_below_one_second_is_an_argument_error_and_the_command_never_starts()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["command"] = "dotnet tool run migrate",
            ["timeoutSeconds"] = 0,
        });
        var runner = new RecordingRunner([Result("ok\n")]);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(
            new ToolCall("call", "shell", json),
            new ToolContext("session", workspace),
            CancellationToken.None);

        // Zero seconds is not a shorter run, it is no command at all, so it is refused instead of being raised to one second.
        Assert.True(result.IsError);
        Assert.Equal("shell: 'timeoutSeconds' is 0; it must be at least 1.", result.Content);
        Assert.Empty(runner.Requests);
    }
    [Fact]
    public void A_stream_past_the_cap_keeps_its_head_and_its_end()
    {
        // 100 bytes of budget split 50/50: the head keeps the start, the ring keeps the newest bytes, and the marker says how
        // much of the middle went missing - the whole point of the change, since a build's error lines are at the end.
        var collector = new ProcessOutputCollector(100);
        collector.Append(Enumerable.Repeat((byte)'A', 50).ToArray());
        collector.Append(Enumerable.Repeat((byte)'B', 10).ToArray());
        collector.Append(Enumerable.Repeat((byte)'C', 100).ToArray());

        var captured = collector.Capture();
        collector.Release();

        Assert.Equal(160, captured.TotalBytes);
        Assert.True(captured.Truncated);
        Assert.Equal(
            new string('A', 50) + "\n[--- 60 bytes cut ---]\n" + new string('C', 50),
            captured.Text);
    }

    [Fact]
    public async Task A_cut_stream_names_the_file_that_still_holds_all_of_it()
    {
        var runner = new FullOutputRunner(123_456, complete: true);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var context = new ToolContext("session", workspace)
        {
            ScratchDirectory = Path.Combine(workspace, ".forge", "context", "_work", "session"),
        };

        var result = await shell.InvokeAsync(Call("dotnet build"), context, CancellationToken.None);

        var lines = result.Content.Split('\n');
        Assert.StartsWith("[--- full output: .forge/context/_work/session/shell/", lines[^2]);
        Assert.EndsWith("/stdout.log ---]", lines[^2]);
        Assert.StartsWith(
            Path.Combine(workspace, ".forge", "context", "_work", "session", "shell"),
            runner.Request!.FullOutputDirectory,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stream_that_arrived_whole_names_no_file_for_a_copy_of_itself()
    {
        // The answer already carries every byte, so a path to a second copy is noise the reader has to skip past.
        var runner = new FullOutputRunner(6, complete: true, truncated: false);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var context = new ToolContext("session", workspace)
        {
            ScratchDirectory = Path.Combine(workspace, ".forge", "context", "_work", "session"),
        };

        var result = await shell.InvokeAsync(Call("echo hello"), context, CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.DoesNotContain("full output", result.Content);
    }

    [Fact]
    public async Task A_file_the_disk_ceiling_cut_is_named_as_partial_with_the_count_it_kept()
    {
        var runner = new FullOutputRunner(4_096, complete: false);
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var context = new ToolContext("session", workspace)
        {
            ScratchDirectory = Path.Combine(workspace, ".forge", "context", "_work", "session"),
        };

        var result = await shell.InvokeAsync(Call("dotnet build"), context, CancellationToken.None);

        var lines = result.Content.Split('\n');
        Assert.StartsWith("[--- full output: .forge/context/_work/session/shell/", lines[^2]);
        Assert.Contains("/stdout.log", lines[^2]);
        Assert.EndsWith(" · partial · 4096 bytes kept ---]", lines[^2]);
    }
}
