using System.ComponentModel;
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
/// forge-app 「托管平台绑定与设置」: the hosting platform rows of the Git settings page. The rows and their words are Forge's;
/// what they show comes from the adapter, nothing is asked of a platform the remote is not bound to, a failing check is
/// a status line rather than a stuck spinner, and the sign-in runs the adapter's program as given and checks again when
/// it ends.
/// </summary>
[Collection("forge-app-ui")]
public sealed class HostingPlatformSettingsTests : IDisposable
{
    private static readonly IReadOnlyList<string> SignInProgram = ["gh", "auth", "login", "--hostname", "a;calc", "--web"];

    private readonly string project = TempDirectories.Create("forge-platform-");

    public void Dispose() => TempDirectories.Delete(project);

    private void WithRemote(string? url)
    {
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        File.WriteAllText(
            Path.Combine(project, ".git", "config"),
            url is null ? "[core]\n\tbare = false\n" : $"[core]\n\tbare = false\n[remote \"origin\"]\n\turl = {url}\n");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("D:/repos/bare.git")]
    [InlineData("https://gitlab.com/o/r.git")]
    public async Task A_project_without_a_bound_remote_says_why_and_asks_no_platform(string? url)
    {
        WithRemote(url);
        var platform = new FakePrPlatform();
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(platform, "tool", () => project, static (_, _) => true);

        await section.CheckPlatformAsync();

        var expected = url is { } address && address.StartsWith("https://", StringComparison.Ordinal)
            ? GitStrings.GitShipPlatformUnsupported
            : GitStrings.GitSettingsPlatformNoRemote;
        Assert.Equal(expected, section.PlatformStatusText);
        Assert.Empty(platform.Calls);
        Assert.False(section.CanSignIn);
    }

    [Fact]
    public async Task A_check_that_throws_becomes_the_status_line_and_can_be_repeated()
    {
        WithRemote("https://github.com/o/r.git");
        var platform = new FakePrPlatform { Availability = static () => throw new IOException("the disk went away") };
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(platform, "tool", () => project, static (_, _) => true);

        await section.CheckPlatformAsync();

        Assert.Equal(GitStrings.GitSettingsPlatformCheckFailed("the disk went away"), section.PlatformStatusText);
        Assert.True(section.CanCheckPlatform);
        Assert.False(section.CanSignIn);
    }

    [Fact]
    public Task The_section_shows_the_adapter_state_and_signs_in_through_its_program() => SharedUi.RunAsync(async () =>
    {
        WithRemote("https://ghe.example.test/o/r.git");
        var platform = new FakePrPlatform
        {
            Availability = static () => new PrPlatformAvailability(PrPlatformState.NotAuthenticated, "The adapter's own words.")
            {
                LoginCommand = SignInProgram,
            },
        };
        IReadOnlyList<string>? started = null;
        Action? ended = null;
        using var section = new GitSettingsSectionViewModel(new AppPreferences());
        section.AttachPlatform(platform, "the-tool", () => project, (program, onEnded) =>
        {
            started = program;
            ended = onEnded;
            return true;
        });

        // Showing the section is what checks the platform.
        var window = new Window { Width = 640, Height = 900, Content = new GitSettingsSectionView { DataContext = section } };
        window.Show();
        await UntilAsync(section, () => section.PlatformStatusText == GitStrings.GitSettingsPlatformNotSignedIn);
        SharedUi.Settle(window);

        Assert.Equal(GitStrings.GitSettingsPlatformNotSignedIn, Find<TextBlock>(window, "git-platform-status").Text);
        var detail = Find<TextBlock>(window, "git-platform-detail");
        Assert.True(detail.IsVisible);
        Assert.Equal("The adapter's own words.", detail.Text);
        var signIn = Find<Button>(window, "git-platform-sign-in");
        Assert.True(signIn.IsVisible);
        Assert.False(Find<Button>(window, "git-platform-setup").IsVisible);
        Assert.Equal("the-tool", Find<TextBox>(window, "git-platform-tool-path").PlaceholderText);

        // The program reaches the terminal as the adapter gave it: one argument per entry, nothing for a shell to read.
        signIn.Command!.Execute(null);
        Assert.Equal(SignInProgram, started);
        Assert.Equal(GitStrings.GitSettingsPlatformSigningIn, section.PlatformStatusText);

        platform.Availability = static () => new PrPlatformAvailability(PrPlatformState.Ready, "Logged in.\n  - Token: gho_****");
        platform.CurrentUser = static () => "octo";
        ended!();
        await UntilAsync(section, () => section.PlatformStatusText == GitStrings.GitSettingsPlatformSignedInAs("octo"));
        SharedUi.Settle(window);

        Assert.False(signIn.IsVisible);
        Assert.False(detail.IsVisible);
        Assert.Equal(["GetAvailabilityAsync", "GetAvailabilityAsync", "GetCurrentUserAsync"], platform.Calls);
        window.Close();
    });

    private static T Find<T>(Window window, string automationId)
        where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    /// <summary>
    /// Waits until <paramref name="done"/> holds. The continuation runs after the notifying setter has finished, so the
    /// test never observes a view model half way through raising a batch of changes.
    /// </summary>
    private static async Task UntilAsync(INotifyPropertyChanged source, Func<bool> done)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (done())
            {
                reached.TrySetResult();
            }
        }

        source.PropertyChanged += OnChanged;
        try
        {
            if (!done())
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            source.PropertyChanged -= OnChanged;
        }
    }
}
