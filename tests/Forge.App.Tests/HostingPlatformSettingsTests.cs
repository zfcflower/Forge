using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The hosting platform rows of the Git settings page. The rows are Forge's; what they show comes from the <c>gh</c> the
/// settings configure. A project without a remote is answered without running anything, a missing command line tool is a
/// status line with its install page rather than a stuck spinner.
/// </summary>
[Collection("forge-app-ui")]
public sealed class HostingPlatformSettingsTests : IDisposable
{
    /// <summary>A path no executable sits at, so the probe reports "not installed" on every machine.</summary>
    private const string MissingTool = "no-such-tool/gh";

    private readonly string project = TempDirectories.Create("forge-platform-");

    private readonly GitCli git = new();

    public void Dispose() => TempDirectories.Delete(project);

    private void WithRemote(string? url)
    {
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        File.WriteAllText(
            Path.Combine(project, ".git", "config"),
            url is null ? "[core]\n\tbare = false\n" : $"[core]\n\tbare = false\n[remote \"origin\"]\n\turl = {url}\n");
    }

    private ConfiguredGh Gh(string? executable = MissingTool) =>
        new(() => executable, git, () => TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData(null)]
    [InlineData("D:/repos/bare.git")]
    public async Task A_project_without_a_remote_says_why_and_runs_nothing(string? url)
    {
        WithRemote(url);
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(Gh(), () => project, static (_, _) => true);

        await section.CheckPlatformAsync();

        Assert.Equal(GitStrings.GitSettingsPlatformNoRemote, section.PlatformStatusText);
        Assert.False(section.CanSignIn);
        Assert.False(section.HasSetupUrl);
    }

    [Fact]
    public async Task Without_a_session_the_rows_say_there_is_nothing_to_check()
    {
        WithRemote("https://github.com/o/r.git");
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(Gh(), static () => null, static (_, _) => true);

        await section.CheckPlatformAsync();

        Assert.Equal(GitStrings.GitSettingsPlatformNoProject, section.PlatformStatusText);
        Assert.False(section.CanSignIn);
        Assert.False(section.HasSetupUrl);
    }

    [Fact]
    public Task A_missing_tool_is_reported_with_its_install_page() => SharedUi.RunAsync(async () =>
    {
        WithRemote("https://github.com/o/r.git");
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(Gh(), () => project, static (_, _) => true);

        var window = new Window { Width = 640, Height = 900, Content = new GitSettingsSectionView { DataContext = section } };
        window.Show();
        await section.CheckPlatformAsync();
        await UntilAsync(section, () => section.PlatformStatusText == GitStrings.GitSettingsPlatformNotInstalled);
        SharedUi.Settle(window);

        Assert.Equal(GitStrings.GitSettingsPlatformNotInstalled, Find<TextBlock>(window, "git-platform-status").Text);
        Assert.True(section.HasSetupUrl);
        Assert.False(section.CanSignIn);
        Assert.True(section.PlatformDetail.Length > 0);
        Assert.Equal(GhCli.DefaultExecutable, Find<TextBox>(window, "git-platform-tool-path").PlaceholderText);
        window.Close();
    });

    private static T Find<T>(Window window, string automationId)
        where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    private static async Task UntilAsync(GitSettingsSectionViewModel section, Func<bool> done)
    {
        var reached = new TaskCompletionSource();
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (done())
            {
                reached.TrySetResult();
            }
        }

        section.PropertyChanged += OnChanged;
        try
        {
            if (!done())
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            section.PropertyChanged -= OnChanged;
        }
    }
}
