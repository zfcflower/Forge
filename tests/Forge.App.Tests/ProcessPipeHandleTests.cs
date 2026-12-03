using System.Diagnostics;
using Forge.IO;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

[CollectionDefinition("process-handles", DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class ProcessHandlesCollection;

/// <summary>
/// Running a child must not cost the app handles it keeps. Process.Dispose leaves a redirected stream the caller has read
/// open, and on Windows (.NET 11) those streams are overlapped pipes whose handle roots itself once read, so a run that left
/// them to the process leaked two pipe handles for good - several thousand over a working session of git polling. The
/// count is process-wide, so these run alone (the collection is not parallelised) and compare against a budget well under
/// the two-per-run a leak costs.
/// </summary>
[Collection("process-handles")]
public sealed class ProcessPipeHandleTests : IDisposable
{
    private const int Runs = 32;

    private readonly string workspace = TempDirectories.Create("forge-pipe-handles-");

    public void Dispose() => TempDirectories.Delete(workspace);

    // forge-io/R9
    [Fact]
    public async Task Git_runs_do_not_keep_their_pipe_handles()
    {
        var git = new GitCli();
        await AssertHandlesReturnedAsync(() => git.IsRepositoryAsync(workspace, CancellationToken.None));
    }

    // forge-io/R9
    [Fact]
    public async Task Process_runner_runs_do_not_keep_their_pipe_handles()
    {
        var runner = new ProcessRunner();
        var request = new ProcessRequest
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? ["/c", "echo out & echo err 1>&2"] : ["-c", "echo out; echo err >&2"],
            WorkingDirectory = workspace,
            Timeout = TimeSpan.FromSeconds(30),
        };

        await AssertHandlesReturnedAsync(async () =>
        {
            var result = await runner.ExecuteAsync(request, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
        });
    }

    private static async Task AssertHandlesReturnedAsync(Func<Task> run)
    {
        // One run first, so the lazily created pieces every later run shares (thread-pool I/O threads, cached encodings) are
        // not counted as the cost of the measured runs.
        await run();
        var before = SettledHandleCount();

        for (var index = 0; index < Runs; index++)
        {
            await run();
        }

        var after = SettledHandleCount();
        Assert.True(
            after - before < Runs,
            $"{Runs} runs grew the process by {after - before} handles ({before} -> {after}); a leak of the two output pipes costs {2 * Runs}.");
    }

    /// <summary>The handle count after every unreachable object that owns a handle has been finalized.</summary>
    private static int SettledHandleCount()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var self = Process.GetCurrentProcess();
        return self.HandleCount;
    }
}
