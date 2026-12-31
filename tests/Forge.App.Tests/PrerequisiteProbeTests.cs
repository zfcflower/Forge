using Forge.App.Backend.Prerequisites;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The environment report the startup probe produces: whether git needs adopting onto the process PATH, which optional
/// tools are present, the CJK font state, and the report rows the settings page shows. Every test builds a real temporary
/// tree — the probe reads files, so faking the file system would test the fake.
/// </summary>
public sealed class PrerequisiteProbeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-prerequisites-").FullName;

    private static string GitName => OperatingSystem.IsWindows() ? "git.exe" : "git";

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Git_that_is_not_on_PATH_is_adopted_by_directory()
    {
        var git = Git("deps-git", "2.56.1");

        var report = Probe(pathValue: "/usr/bin:/bin", gitDirectories: [git]);

        var item = report.Find(PrerequisiteKind.Git)!;
        Assert.Equal(PrerequisiteState.NotOnPath, item.State);
        Assert.Equal("2.56.1", item.Version);
        Assert.Equal(git, report.GitDirectory);
        Assert.True(report.HasBlocking == false);
    }

    [Fact]
    public void Adoption_does_not_hide_that_git_was_missing_from_the_users_PATH()
    {
        var git = Git("adopted-git", "2.56.1");

        // The live PATH already contains it (adoption ran), but the report describes the PATH the process started with.
        var report = EnvironmentProbe.Probe(new ProbeInputs(
            [git],
            string.Empty,
            PowerShellPath: "--pwsh",
            GitHubCliPath: "--gh",
            CjkFontReady: null,
            ReadGitVersion: static _ => "git version 2.56.1"));

        Assert.Equal(PrerequisiteState.NotOnPath, report.Find(PrerequisiteKind.Git)!.State);
        Assert.Equal(git, report.GitDirectory);
    }

    [Fact]
    public void Git_that_is_already_on_PATH_is_left_alone()
    {
        var git = Git("path-git", "2.56.1");

        var report = Probe(pathValue: git, gitDirectories: [git]);

        Assert.Equal(PrerequisiteState.Ready, report.Find(PrerequisiteKind.Git)!.State);
        Assert.Null(report.GitDirectory);
    }

    [Fact]
    public void Git_below_the_floor_is_reported_too_old_and_not_adopted()
    {
        var git = Git("old-git", "2.20.1");

        var report = Probe(pathValue: string.Empty, gitDirectories: [git]);

        var item = report.Find(PrerequisiteKind.Git)!;
        Assert.Equal(PrerequisiteState.TooOld, item.State);
        Assert.Equal("2.20.1", item.Version);
        Assert.Null(report.GitDirectory);
        Assert.True(report.HasBlocking);
    }

    [Fact]
    public void Missing_git_is_blocking_and_keeps_the_problem_count()
    {
        var report = Probe(powerShellPath: "--pwsh", gitHubCliPath: "--gh", cjkFontReady: true);

        var item = report.Find(PrerequisiteKind.Git)!;
        Assert.Equal(PrerequisiteState.NotInstalled, item.State);
        Assert.Equal(PrerequisiteLevel.Blocking, item.Level);
        Assert.True(report.HasBlocking);
        Assert.Equal(1, report.ProblemCount);
    }

    [Theory]
    [InlineData("git version 2.56.1.windows.1", 2, 56, 1)]
    [InlineData("git version 2.25.0", 2, 25, 0)]
    [InlineData(" git version 2.39.3 (Apple Git-146) ", 2, 39, 3)]
    public void The_version_line_is_parsed_from_gits_output(string text, int major, int minor, int build)
    {
        Assert.Equal(new Version(major, minor, build), GitLocator.ParseVersion(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("command not found")]
    [InlineData("git version")]
    public void Unparseable_version_text_is_not_a_git(string text)
    {
        Assert.Null(GitLocator.ParseVersion(text));
    }

    [Fact]
    public void An_already_present_git_directory_is_recognized_regardless_of_trailing_separator()
    {
        var git = Git("path-git", "2.56.1");

        Assert.True(GitLocator.OnPath(git, "  " + git + Path.DirectorySeparatorChar + Path.PathSeparator + " /bin"));
        Assert.False(GitLocator.OnPath(git, "/bin"));
    }

    [Fact]
    public void A_full_environment_has_no_blocking_row()
    {
        var git = Git("path-git", "2.56.1");

        var report = Probe(pathValue: git, gitDirectories: [git], powerShellPath: "--pwsh", gitHubCliPath: "--gh", cjkFontReady: true);

        Assert.False(report.HasBlocking);
        Assert.All(report.Items, static item => Assert.True(
            item.Level != PrerequisiteLevel.Blocking || item.State == PrerequisiteState.Ready,
            item.Kind + " is blocking and not ready"));
        Assert.Equal(0, report.ProblemCount);
    }

    [Fact]
    public void What_the_app_resolves_off_PATH_by_itself_leaves_nothing_to_act_on()
    {
        // An off-PATH git is adopted; that must not keep the chip lit or the wizard's environment step on screen.
        var git = Git("deps-git", "2.56.1");

        var report = Probe(
            pathValue: "/usr/bin",
            gitDirectories: [git],
            powerShellPath: "--pwsh",
            gitHubCliPath: "--gh",
            cjkFontReady: null);

        Assert.Equal(PrerequisiteState.NotOnPath, report.Find(PrerequisiteKind.Git)!.State);
        Assert.Equal(0, report.ProblemCount);
    }

    [Fact]
    public void A_missing_optional_github_cli_does_not_raise_the_problem_count()
    {
        var git = Git("path-git", "2.56.1");

        var report = Probe(pathValue: git, gitDirectories: [git], powerShellPath: "--pwsh", cjkFontReady: true);

        var gh = report.Find(PrerequisiteKind.GitHubCli)!;
        Assert.Equal((PrerequisiteLevel.Optional, PrerequisiteState.NotInstalled), (gh.Level, gh.State));
        Assert.Equal(0, report.ProblemCount);
    }

    [Fact]
    public void An_unchecked_font_row_is_not_a_problem_but_a_missing_one_is()
    {
        var git = Git("path-git", "2.56.1");
        var path = git;

        var unchecked_ = Probe(pathValue: path, gitDirectories: [git], powerShellPath: "--pwsh", gitHubCliPath: "--gh", cjkFontReady: null);
        var missing = Probe(pathValue: path, gitDirectories: [git], powerShellPath: "--pwsh", gitHubCliPath: "--gh", cjkFontReady: false);

        Assert.False(unchecked_.HasProblems);
        Assert.True(missing.HasProblems);
        Assert.Equal(PrerequisiteState.Unknown, unchecked_.Find(PrerequisiteKind.CjkFonts)!.State);
        Assert.Equal(PrerequisiteState.NotInstalled, missing.Find(PrerequisiteKind.CjkFonts)!.State);
    }

    [Fact]
    public void A_missing_cjk_font_is_not_a_problem_for_a_ui_that_draws_no_cjk()
    {
        var git = Git("path-git", "2.56.1");

        var report = Probe(
            pathValue: git,
            gitDirectories: [git],
            powerShellPath: "--pwsh",
            gitHubCliPath: "--gh",
            cjkFontReady: false,
            cjkFontsMatter: false);

        var fonts = report.Find(PrerequisiteKind.CjkFonts)!;
        Assert.Equal((PrerequisiteLevel.Optional, PrerequisiteState.NotInstalled), (fonts.Level, fonts.State));
        Assert.Equal(0, report.ProblemCount);
    }

    private static EnvironmentReport Probe(
        IReadOnlyList<string>? gitDirectories = null,
        string pathValue = "",
        string? powerShellPath = null,
        string? gitHubCliPath = null,
        bool? cjkFontReady = null,
        bool cjkFontsMatter = true) =>
        EnvironmentProbe.Probe(new ProbeInputs(
            gitDirectories ?? [],
            pathValue,
            powerShellPath,
            gitHubCliPath,
            cjkFontReady,
            static path => File.Exists(path) ? File.ReadAllText(path) : null,
            cjkFontsMatter));

    private string Git(string name, string version)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, GitName), "git version " + version);
        return directory;
    }
}
