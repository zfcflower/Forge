using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Forge.App.Localization;
using Forge.App.Prerequisites;
using Forge.IO;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The environment report the startup probe produces: which runtime the host would use, whether git needs adopting onto the
/// process PATH, and the report rows the settings page shows. Every test builds a real temporary tree — the probe reads
/// files, so faking the file system would test the fake.
/// <para>The version policy is pinned here on purpose: it mirrors <c>RollForward=Major</c> on the three JIT components, and
/// a probe that picked a different version than the runtime would report a healthy environment and then fail the host
/// handshake.</para>
/// </summary>
public sealed class PrerequisiteProbeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-prerequisites-").FullName;

    private static Architecture HostArchitecture => RuntimeInformation.ProcessArchitecture;

    private static string MuxerName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    private static string GitName => OperatingSystem.IsWindows() ? "git.exe" : "git";

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void An_11_runtime_below_the_required_major_is_reported_missing()
    {
        var runtime = Runtime("net10", "10.0.15");

        var report = Probe(runtimeRoots: [runtime], pathValue: runtime);

        var item = Assert.IsType<PrerequisiteItem>(report.Find(PrerequisiteKind.DotNetRuntime));
        Assert.Equal(PrerequisiteState.NotInstalled, item.State);
        Assert.Equal(PrerequisiteLevel.Blocking, item.Level);
        Assert.Null(report.RuntimeMuxer);
        Assert.Contains(runtime, item.Searched);
    }

    [Fact]
    public void A_newer_major_is_accepted_and_reported_with_the_version_it_will_run()
    {
        var runtime = Runtime("net12", "12.0.1");

        var report = Probe(runtimeRoots: [runtime], pathValue: runtime);

        var item = Assert.IsType<PrerequisiteItem>(report.Find(PrerequisiteKind.DotNetRuntime));
        Assert.Equal(PrerequisiteState.Ready, item.State);
        Assert.Equal("12.0.1", item.Version);
        Assert.Equal(Path.Combine(runtime, MuxerName), report.RuntimeMuxer);
    }

    [Fact]
    public void When_11_and_12_are_both_installed_the_11_root_wins()
    {
        var eleven = Runtime("net11", "11.0.1");
        var twelve = Runtime("net12", "12.0.1");

        var report = Probe(runtimeRoots: [twelve, eleven], pathValue: string.Empty);

        Assert.Equal(Path.Combine(eleven, MuxerName), report.RuntimeMuxer);
        Assert.Equal("11.0.1", report.Find(PrerequisiteKind.DotNetRuntime)!.Version);
    }

    [Fact]
    public void A_runtime_of_another_architecture_is_not_used()
    {
        var other = HostArchitecture == Architecture.Arm64 ? Architecture.X64 : Architecture.Arm64;
        var runtime = Runtime("net11", "11.0.1", other);

        var report = Probe(runtimeRoots: [runtime], pathValue: string.Empty);

        Assert.Null(report.RuntimeMuxer);
        Assert.Equal(PrerequisiteState.NotInstalled, report.Find(PrerequisiteKind.DotNetRuntime)!.State);
    }

    [Fact]
    public void A_root_without_a_host_fxr_is_not_a_runtime()
    {
        var runtime = Runtime("net11", "11.0.1");
        Directory.Delete(Path.Combine(runtime, "host"), recursive: true);

        var report = Probe(runtimeRoots: [runtime], pathValue: string.Empty);

        Assert.Null(report.RuntimeMuxer);
    }

    [Fact]
    public void The_version_policy_prefers_11_and_otherwise_takes_the_next_major()
    {
        Assert.Equal(new Version(11, 0, 5), RuntimeLocator.Best([new Version(10, 0, 15), new Version(11, 0, 1), new Version(11, 0, 5), new Version(12, 0, 1)]));
        Assert.Equal(new Version(12, 0, 4), RuntimeLocator.Best([new Version(12, 0, 1), new Version(12, 0, 4), new Version(13, 0, 1)]));
        Assert.Null(RuntimeLocator.Best([new Version(8, 0, 0), new Version(10, 0, 15)]));
    }

    [Fact]
    public void Git_that_is_not_on_PATH_is_adopted_by_directory()
    {
        var git = Git("deps-git", "2.56.1");

        var report = Probe(pathValue: "/usr/bin:/bin", gitDirectories: [git]);

        var item = report.Find(PrerequisiteKind.Git)!;
        Assert.Equal(PrerequisiteState.NotOnPath, item.State);
        Assert.Equal("2.56.1", item.Version);
        Assert.Equal(git, report.GitDirectory);
    }

    [Fact]
    public void Adoption_does_not_hide_that_git_was_missing_from_the_users_PATH()
    {
        var git = Git("adopted-git", "2.56.1");

        // The live PATH already contains it (adoption ran), but the report describes the PATH the process started with.
        var report = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture, git, [], [git], string.Empty, true, default, "--pwsh", "--gh", null,
            static _ => "git version 2.56.1"));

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
    public void A_pe_header_names_x64_and_arm64()
    {
        var x64 = Path.Combine(root, "pe-x64.exe");
        WritePe(x64, 0x8664);
        var arm64 = Path.Combine(root, "pe-arm64.exe");
        WritePe(arm64, 0xAA64);

        Assert.Equal([Architecture.X64], ExecutableArchitecture.Read(x64));
        Assert.Equal([Architecture.Arm64], ExecutableArchitecture.Read(arm64));
    }

    [Fact]
    public void A_mach_o_fat_header_names_every_slice()
    {
        var path = Path.Combine(root, "fat");
        var bytes = new byte[128];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0), 0xCAFE_BABE);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 0x0100_0007);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(28), 0x0100_000C);
        File.WriteAllBytes(path, bytes);

        Assert.Equal([Architecture.X64, Architecture.Arm64], ExecutableArchitecture.Read(path));
    }

    [Fact]
    public void An_elf_header_names_x64()
    {
        var path = Path.Combine(root, "elf-x64");
        var bytes = new byte[64];
        bytes[0] = 0x7F;
        bytes[1] = (byte)'E';
        bytes[2] = (byte)'L';
        bytes[3] = (byte)'F';
        bytes[4] = 2;
        bytes[5] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 0x3E);
        File.WriteAllBytes(path, bytes);

        Assert.Equal([Architecture.X64], ExecutableArchitecture.Read(path));
    }

    [Fact]
    public void An_unreadable_header_is_unknown_rather_than_matching()
    {
        var path = Path.Combine(root, "garbage");
        File.WriteAllBytes(path, "not an executable"u8.ToArray());

        Assert.Empty(ExecutableArchitecture.Read(path));
        Assert.False(ExecutableArchitecture.RunsHere(path, HostArchitecture));
    }

    [Fact]
    public void An_already_present_git_directory_is_recognized_regardless_of_trailing_separator()
    {
        var git = Git("path-git", "2.56.1");

        Assert.True(GitLocator.OnPath(git, "  " + git + Path.DirectorySeparatorChar + Path.PathSeparator + " /bin"));
        Assert.False(GitLocator.OnPath(git, "/bin"));
    }

    [Fact]
    public void A_shared_framework_path_that_is_not_a_directory_yields_no_versions()
    {
        var file = Path.Combine(root, "not-a-directory");
        File.WriteAllText(file, "x");

        Assert.Empty(RuntimeLocator.InstalledVersions(file));
        Assert.Empty(RuntimeLocator.InstalledVersions(Path.Combine(root, "missing")));
    }

    [Fact]
    public void Missing_jit_components_make_the_report_blocking()
    {
        var report = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture,
            string.Empty,
            [],
            [],
            string.Empty,
            JitReady: false,
            JitDetail: LocText.Literal("jit missing in /opt/forge"),
            PowerShellPath: null,
            GitHubCliPath: null,
            CjkFontReady: null,
            ReadGitVersion: static _ => null));

        Assert.True(report.HasBlocking);
        var jit = report.Find(PrerequisiteKind.ExtensionHostComponents)!;
        Assert.Equal(PrerequisiteState.Unusable, jit.State);
        Assert.Equal("jit missing in /opt/forge", jit.Detail.Resolve());
        Assert.Equal(PrerequisiteState.Unknown, report.Find(PrerequisiteKind.CjkFonts)!.State);
    }

    [Fact]
    public void A_full_environment_has_no_blocking_row()
    {
        var runtime = Runtime("net11", "11.0.1");
        var git = Git("path-git", "2.56.1");

        var report = Probe(runtimeRoots: [runtime], pathValue: runtime + Path.PathSeparator + git, gitDirectories: [git], jitReady: true);

        Assert.False(report.HasBlocking);
        Assert.All(report.Items, static item => Assert.True(
            item.Level != PrerequisiteLevel.Blocking || item.State == PrerequisiteState.Ready,
            item.Kind + " is blocking and not ready"));
    }

    [Fact]
    public void What_the_app_resolves_off_PATH_by_itself_leaves_nothing_to_act_on()
    {
        // A deps/ runtime is never on PATH and is launched by full path; an off-PATH git is adopted. Neither may keep the
        // chip lit or the wizard's environment step on screen.
        var runtime = Runtime("deps-dotnet", "11.0.1");
        var git = Git("deps-git", "2.56.1");

        var report = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture, "/usr/bin", [runtime], [git], "/usr/bin", true, default, "--pwsh", null, true,
            static _ => "git version 2.56.1"));

        Assert.Equal(PrerequisiteState.Ready, report.Find(PrerequisiteKind.DotNetRuntime)!.State);
        Assert.Equal(PrerequisiteState.NotOnPath, report.Find(PrerequisiteKind.Git)!.State);
        Assert.Equal(0, report.ProblemCount);
    }

    [Fact]
    public void An_unchecked_font_row_is_not_a_problem_but_a_missing_one_is()
    {
        var runtime = Runtime("net11", "11.0.1");
        var git = Git("path-git", "2.56.1");
        var path = runtime + Path.PathSeparator + git;

        var unchecked_ = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture, path, [runtime], [git], path, true, default, "--pwsh", "--gh", null, static _ => "git version 2.56.1"));
        var missing = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture, path, [runtime], [git], path, true, default, "--pwsh", "--gh", false, static _ => "git version 2.56.1"));

        Assert.False(unchecked_.HasProblems);
        Assert.True(missing.HasProblems);
        Assert.Equal(PrerequisiteState.Unknown, unchecked_.Find(PrerequisiteKind.CjkFonts)!.State);
        Assert.Equal(PrerequisiteState.NotInstalled, missing.Find(PrerequisiteKind.CjkFonts)!.State);
    }

    [Fact]
    public void A_missing_cjk_font_is_not_a_problem_for_a_ui_that_draws_no_cjk()
    {
        var runtime = Runtime("net11", "11.0.1");
        var git = Git("path-git", "2.56.1");
        var path = runtime + Path.PathSeparator + git;

        var report = EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture, path, [runtime], [git], path, true, default, "--pwsh", "--gh", false,
            static _ => "git version 2.56.1", CjkFontsMatter: false));

        var fonts = report.Find(PrerequisiteKind.CjkFonts)!;
        Assert.Equal((PrerequisiteLevel.Optional, PrerequisiteState.NotInstalled), (fonts.Level, fonts.State));
        Assert.Equal(0, report.ProblemCount);
    }

    private static EnvironmentReport Probe(
        IReadOnlyList<string>? runtimeRoots = null,
        string pathValue = "",
        IReadOnlyList<string>? gitDirectories = null,
        bool jitReady = true) =>
        EnvironmentProbe.Probe(new ProbeInputs(
            HostArchitecture,
            pathValue,
            runtimeRoots ?? [],
            gitDirectories ?? [],
            pathValue,
            jitReady,
            default(LocText),
            PowerShellPath: null,
            GitHubCliPath: null,
            CjkFontReady: null,
            ReadGitVersion: static path => File.Exists(path) ? File.ReadAllText(path) : null));

    /// <summary>A complete runtime tree for this machine's architecture.</summary>
    private string Runtime(string name, string version, Architecture? architecture = null)
    {
        var runtime = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(runtime, "host", "fxr", version));
        Directory.CreateDirectory(Path.Combine(runtime, "shared", "Microsoft.NETCore.App", version));
        WriteExecutable(Path.Combine(runtime, MuxerName), architecture ?? HostArchitecture);
        return runtime;
    }

    private string Git(string name, string version)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, GitName), "git version " + version);
        return directory;
    }

    private static void WriteExecutable(string path, Architecture architecture)
    {
        if (OperatingSystem.IsWindows())
        {
            WritePe(path, architecture == Architecture.Arm64 ? (ushort)0xAA64 : (ushort)0x8664);
            return;
        }

        var bytes = new byte[64];
        bytes[0] = 0x7F;
        bytes[1] = (byte)'E';
        bytes[2] = (byte)'L';
        bytes[3] = (byte)'F';
        bytes[4] = 2;
        bytes[5] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), architecture == Architecture.Arm64 ? (ushort)0xB7 : (ushort)0x3E);
        File.WriteAllBytes(path, bytes);
    }

    private static void WritePe(string path, ushort machine)
    {
        var bytes = new byte[0x100];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), 0x80);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x84), machine);
        File.WriteAllBytes(path, bytes);
    }
}
