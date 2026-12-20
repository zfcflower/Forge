using System.Text;
using Forge.TerminalHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The terminal host service's externally observable contract: invalid start requests are refused before any terminal
/// exists, a shell's PTY output is relayed before its exit event, stopping a live terminal completes only after its
/// single exit event, and disposal kills live terminals without delivering listener callbacks.
/// </summary>
public sealed class TerminalHostServiceTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-terminal-host");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task Start_refuses_invalid_working_directory_and_geometry_with_invalid_request()
    {
        var listener = new RecordingListener();
        await using var host = new TerminalHostService(listener);
        TerminalStartOptions[] invalid =
        [
            new("relative/path", 80, 24),
            new(string.Empty, 80, 24),
            new(Path.Combine(workspace, "missing"), 80, 24),
            new(workspace, 0, 24),
            new(workspace, TerminalHostService.MaxColumns + 1, 24),
            new(workspace, 80, 0),
            new(workspace, 80, TerminalHostService.MaxRows + 1),
        ];

        foreach (var options in invalid)
        {
            var error = Assert.Throws<TerminalHostException>(() => { _ = host.Start(options); });
            Assert.Equal("invalid_request", error.Code);
        }

        Assert.Empty(listener.OutputsSnapshot());
        Assert.Empty(listener.ExitsSnapshot());
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_short_lived_shell_delivers_its_output_then_exits_with_code_zero_before_stop_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var listener = new RecordingListener();
        await using var host = new TerminalHostService(listener);
        var marker = "forge-terminal-" + Guid.NewGuid().ToString("N")[..8];
        var (shell, arguments) = ShellCommand($"echo {marker}");

        var started = host.Start(new TerminalStartOptions(workspace, 80, 24, shell, arguments));
        Assert.True(started.ProcessId > 0);
        Assert.Equal(shell, started.Shell);

        var exit = await listener.WaitForExitAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(started.TerminalId, exit.TerminalId);
        Assert.Equal(0, exit.ExitCode);
        var outputs = listener.OutputsFor(started.TerminalId);
        Assert.NotEmpty(outputs);
        Assert.Equal(
            Enumerable.Range(0, outputs.Length).Select(static index => (long)index),
            outputs.Select(static output => output.Sequence));
        var text = Encoding.UTF8.GetString(outputs.SelectMany(static output => output.Data).ToArray());
        Assert.Contains(marker, text, StringComparison.Ordinal);

        await host.StopAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);
        await host.StopAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Single(listener.ExitsSnapshot());
        await host.DisposeAsync();
    }

    [Fact]
    public async Task Stopping_a_live_terminal_delivers_its_exit_event_once_and_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var listener = new RecordingListener();
        await using var host = new TerminalHostService(listener);
        var (shell, arguments) = HangAfterReadyCommand();

        var started = host.Start(new TerminalStartOptions(workspace, 80, 24, shell, arguments));
        await listener.WaitForOutputAsync(started.TerminalId, "ready").WaitAsync(TimeSpan.FromSeconds(30), ct);
        await host.StopAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);

        var exit = await listener.WaitForExitAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(started.TerminalId, exit.TerminalId);
        Assert.NotEqual(0, exit.ExitCode);
        Assert.Single(listener.ExitsSnapshot());

        await host.StopAsync(started.TerminalId).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Single(listener.ExitsSnapshot());
        await host.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_kills_live_terminals_without_callbacks_and_refuses_new_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        var listener = new RecordingListener();
        await using var host = new TerminalHostService(listener);
        var (shell, arguments) = HangAfterReadyCommand();

        var started = host.Start(new TerminalStartOptions(workspace, 80, 24, shell, arguments));
        await listener.WaitForOutputAsync(started.TerminalId, "ready").WaitAsync(TimeSpan.FromSeconds(30), ct);

        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.DoesNotContain(listener.ExitsSnapshot(), exit => exit.TerminalId == started.TerminalId);
        var refused = Assert.Throws<TerminalHostException>(() =>
        {
            _ = host.Start(new TerminalStartOptions(workspace, 80, 24, shell, arguments));
        });
        Assert.Equal("host_stopping", refused.Code);
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    private static (string Shell, string[] Arguments) HangAfterReadyCommand() =>
        ShellCommand(OperatingSystem.IsWindows()
            ? "echo ready & ping -n 300 127.0.0.1 >nul"
            : "echo ready; sleep 300");

    private static (string Shell, string[] Arguments) ShellCommand(string command) =>
        OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", command])
            : ("/bin/sh", ["-c", command]);

    private sealed class RecordingListener : ITerminalHostListener
    {
        private readonly Lock gate = new();
        private readonly List<RecordedOutput> outputs = [];
        private readonly List<TerminalExit> exits = [];
        private readonly Dictionary<string, StringBuilder> text = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource<TerminalExit>> exitWaiters = new(StringComparer.Ordinal);
        private readonly List<(string TerminalId, string Marker, TaskCompletionSource Completion)> outputWaiters = [];

        public RecordedOutput[] OutputsSnapshot()
        {
            lock (gate)
            {
                return [.. outputs];
            }
        }

        public TerminalExit[] ExitsSnapshot()
        {
            lock (gate)
            {
                return [.. exits];
            }
        }

        public RecordedOutput[] OutputsFor(string terminalId)
        {
            lock (gate)
            {
                return [.. outputs.Where(output => string.Equals(output.TerminalId, terminalId, StringComparison.Ordinal))];
            }
        }

        public Task WaitForOutputAsync(string terminalId, string marker)
        {
            lock (gate)
            {
                if (text.TryGetValue(terminalId, out var builder) &&
                    builder.ToString().Contains(marker, StringComparison.Ordinal))
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                outputWaiters.Add((terminalId, marker, completion));
                return completion.Task;
            }
        }

        public Task<TerminalExit> WaitForExitAsync(string terminalId)
        {
            lock (gate)
            {
                foreach (var exit in exits)
                {
                    if (string.Equals(exit.TerminalId, terminalId, StringComparison.Ordinal))
                    {
                        return Task.FromResult(exit);
                    }
                }

                if (!exitWaiters.TryGetValue(terminalId, out var waiter))
                {
                    waiter = new TaskCompletionSource<TerminalExit>(TaskCreationOptions.RunContinuationsAsynchronously);
                    exitWaiters[terminalId] = waiter;
                }

                return waiter.Task;
            }
        }

        public ValueTask OnOutputAsync(TerminalOutput output, CancellationToken ct)
        {
            var bytes = output.Data.ToArray();
            lock (gate)
            {
                outputs.Add(new RecordedOutput(output.TerminalId, output.Sequence, bytes));
                if (!text.TryGetValue(output.TerminalId, out var builder))
                {
                    builder = new StringBuilder();
                    text[output.TerminalId] = builder;
                }

                builder.Append(Encoding.UTF8.GetString(bytes));
                for (var index = outputWaiters.Count - 1; index >= 0; index--)
                {
                    var (terminalId, marker, completion) = outputWaiters[index];
                    if (string.Equals(terminalId, output.TerminalId, StringComparison.Ordinal) &&
                        builder.ToString().Contains(marker, StringComparison.Ordinal))
                    {
                        outputWaiters.RemoveAt(index);
                        completion.TrySetResult();
                    }
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnExitAsync(TerminalExit exit, CancellationToken ct)
        {
            lock (gate)
            {
                exits.Add(exit);
                if (exitWaiters.Remove(exit.TerminalId, out var waiter))
                {
                    waiter.TrySetResult(exit);
                }
            }

            return ValueTask.CompletedTask;
        }

        public sealed record RecordedOutput(string TerminalId, long Sequence, byte[] Data);
    }
}
