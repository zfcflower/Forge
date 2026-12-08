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
            StartPath = dir,
            Pattern = "needle",
            Limit = 100,
            MaxFileBytes = 1024 * 1024,
        };

        var managed = await GrepEngine.SearchAsync(request, TestContext.Current.CancellationToken);
        using var runner = new ProcessRunner();
        var outcome = await RipgrepBackend.SearchAsync(
            request,
            ripgrep!,
            runner,
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        Assert.Equal(Shape(managed), Shape(outcome.Result!));
    }

    // forge-io/R10
    [Theory]
    [InlineData(".forge/context")]
    [InlineData("src/obj")]
    [InlineData("secret")]
    [InlineData("ignored.txt")]
    public async Task Both_backends_find_the_same_lines_when_naming_an_ignored_target(string startRelative)
    {
        var ripgrep = FindRipgrep();
        if (ripgrep is null)
        {
            Assert.Skip("ripgrep is not on PATH");
        }

        Directory.CreateDirectory(Path.Combine(dir, ".forge", "context", "reports"));
        Directory.CreateDirectory(Path.Combine(dir, "src", "obj"));
        Directory.CreateDirectory(Path.Combine(dir, "secret"));
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "secret/\nignored.txt\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", ".gitignore"), "*\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", "reports", "a.md"), "needle context\n");
        File.WriteAllText(Path.Combine(dir, "src", "obj", "b.cs"), "needle obj\n");
        File.WriteAllText(Path.Combine(dir, "secret", "c.txt"), "needle secret\n");
        File.WriteAllText(Path.Combine(dir, "ignored.txt"), "needle file\n");

        var request = new GrepRequest
        {
            Root = dir,
            StartPath = Path.Combine(dir, startRelative.Replace('/', Path.DirectorySeparatorChar)),
            Pattern = "needle",
            Limit = 100,
            MaxFileBytes = 1024 * 1024,
        };

        var managed = await GrepEngine.SearchAsync(request, TestContext.Current.CancellationToken);
        using var runner = new ProcessRunner();
        var outcome = await RipgrepBackend.SearchAsync(
            request,
            ripgrep!,
            runner,
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        Assert.NotEmpty(managed.Lines);
        Assert.Equal(Shape(managed), Shape(outcome.Result!));
    }

    // forge-io/R10
    [Theory]
    [InlineData("artifacts")]
    [InlineData("bundle")]
    [InlineData(".forge/context")]
    public async Task Both_backends_bypass_blanket_rules_for_target_while_still_filtering_deeper_rules(string startRelative)
    {
        var ripgrep = FindRipgrep();
        if (ripgrep is null)
        {
            Assert.Skip("ripgrep is not on PATH");
        }

        Directory.CreateDirectory(Path.Combine(dir, "artifacts", "obj"));
        Directory.CreateDirectory(Path.Combine(dir, "artifacts", "sub"));
        Directory.CreateDirectory(Path.Combine(dir, "bundle"));
        Directory.CreateDirectory(Path.Combine(dir, ".forge", "context", "obj"));
        Directory.CreateDirectory(Path.Combine(dir, ".forge", "context", "reports"));
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "artifacts/**\n!/docs/keep.md\n*.tmp\n");
        File.WriteAllText(Path.Combine(dir, "artifacts", "keep.txt"), "needle keep\n");
        File.WriteAllText(Path.Combine(dir, "artifacts", "obj", "gen.cs"), "needle ignored obj\n");
        File.WriteAllText(Path.Combine(dir, "artifacts", "sub", ".gitignore"), "*.log\n");
        File.WriteAllText(Path.Combine(dir, "artifacts", "sub", "drop.log"), "needle ignored log\n");
        File.WriteAllText(Path.Combine(dir, "bundle", ".gitignore"), "**/*\n");
        File.WriteAllText(Path.Combine(dir, "bundle", "found.txt"), "needle bundle\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", ".gitignore"), "*\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", "reports", "note.md"), "needle report\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", "reports", "scratch.tmp"), "needle tmp\n");
        File.WriteAllText(Path.Combine(dir, ".forge", "context", "obj", "gen.cs"), "needle ctx obj\n");

        var request = new GrepRequest
        {
            Root = dir,
            StartPath = Path.Combine(dir, startRelative.Replace('/', Path.DirectorySeparatorChar)),
            Pattern = "needle",
            Limit = 100,
            MaxFileBytes = 1024 * 1024,
        };

        var managed = await GrepEngine.SearchAsync(request, TestContext.Current.CancellationToken);
        using var runner = new ProcessRunner();
        var outcome = await RipgrepBackend.SearchAsync(
            request,
            ripgrep!,
            runner,
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Succeeded, outcome.FailureReason);
        Assert.NotEmpty(managed.Lines);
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
