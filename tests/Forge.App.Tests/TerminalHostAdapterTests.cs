using System.Text;
using Forge.Abstractions;
using Forge.App.Terminal;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The app's <see cref="TerminalHostAdapter"/> over a real <see cref="Forge.TerminalHost.TerminalHostService"/>: a started
/// terminal's PTY bytes reach the output channel, the process exit completes the exit task after the last chunk, and
/// disposing the adapter ends the session. A one-shot shell command keeps the test deterministic without a pty-dependent
/// interactive prompt.
/// </summary>
public sealed class TerminalHostAdapterTests
{
    [Fact]
    public async Task A_terminal_runs_relays_its_output_and_reports_the_process_exit_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = TempDirectories.Create("forge-terminal-adapter");
        try
        {
            await using var host = new TerminalHostAdapter();
            var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
            var arguments = OperatingSystem.IsWindows()
                ? new[] { "/c", "echo adapter-ok" }
                : new[] { "-c", "echo adapter-ok" };
            var session = await host.StartAsync(
                new TerminalStartRequest("session", workspace, new TerminalSize(80, 24), shell, arguments),
                ct);

            using var output = new MemoryStream();
            await foreach (var chunk in session.Output.ReadAllAsync(ct))
            {
                output.Write(chunk.Span);
            }

            var exitCode = await session.Exited.WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Equal(0, exitCode);
            Assert.Contains("adapter-ok", Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
            Assert.False(await session.HasForegroundProcessAsync(ct));
            await session.DisposeAsync();
        }
        finally
        {
            TempDirectories.Delete(workspace);
        }
    }
}
