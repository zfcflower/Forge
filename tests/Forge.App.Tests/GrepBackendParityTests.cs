using Forge.IO;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two search backends (forge-io "Rules" R10): the managed engine and ripgrep apply the same ignore decisions, so
/// the same query over the same tree finds the same lines. The test skips itself where ripgrep is not installed rather
/// than pretending parity was checked.
/// </summary>
public sealed class GrepBackendParityTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-grep-parity-");

    public void Dispose() => TempDirectories.Delete(dir);

    // forge-io/R10
    [Fact]
    public async Task The_managed_engine_and_ripgrep_find_the_same_lines()
    {
        var ripgrep = FindRipgrep();
        if (ripgrep is null)
        {
            Assert.Skip("ripgrep is not on PATH");
        }

        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\nneedle here\n");
        File.WriteAllText(Path.Combine(dir, "sub", "b.txt"), "needle again\n");
        File.WriteAllText(Path.Combine(dir, "ignored.txt"), "needle ignored\n");
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "ignored.txt\n");

        var request = new GrepRequest
        {
            Root = dir,
            StartPath = ".",
            Pattern = "needle",
            Limit = 100,
            MaxFileBytes = 1024 * 1024,
        };

        var managed = await GrepEngine.SearchAsync(request, TestContext.Current.CancellationToken);
        var outcome = await RipgrepBackend.SearchAsync(
            request,
            ripgrep!,
            new ProcessRunner(),
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        Assert.Equal(Shape(managed), Shape(outcome.Result!));
    }

    private static string[] Shape(GrepResult result) =>
        [.. result.Lines
            .Select(line => $"{line.Path}:{line.LineNumber}:{line.Text}")
            .Order(StringComparer.Ordinal)];

    private static string? FindRipgrep()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "rg.exe", "rg.cmd", "rg.bat" } : ["rg"])
            {
                var candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
