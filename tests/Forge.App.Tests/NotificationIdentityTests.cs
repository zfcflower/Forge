using System.Diagnostics;
using Forge.App.Notifications;
using Microsoft.Win32;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Which application a desktop notification belongs to: Windows attributes a toast
/// by the AppUserModelID it is raised with and resolves that id from the user's registry, which is what stops Forge's
/// banner from showing Windows PowerShell; Linux is told Forge's name and icon on the command line.
/// </summary>
public sealed class NotificationIdentityTests
{
    [Fact]
    public async Task A_windows_toast_registers_forge_and_is_raised_under_forges_own_app_id()
    {
        ProcessStartInfo? started = null;
        var registrations = 0;
        var registrationsAtSend = -1;
        var notifier = new SystemNotifier(
            run: (info, _) =>
            {
                registrationsAtSend = registrations;
                started = info;
                return Task.FromResult(0);
            },
            platform: NotifyPlatform.Windows,
            registerWindowsIdentity: () => registrations++);

        var taken = await notifier.TryNotifyAsync("Turn finished", "src/a.cs", TestContext.Current.CancellationToken);

        Assert.True(taken);
        Assert.Equal(1, registrationsAtSend);
        Assert.Equal(1, registrations);
        Assert.NotNull(started);
        Assert.Equal("powershell.exe", started.FileName);
        var script = started.ArgumentList[3];
        Assert.Equal("-Command", started.ArgumentList[2]);
        Assert.Contains("$appId = 'dev.forge.app';", script, StringComparison.Ordinal);
        Assert.DoesNotContain("1AC14E77", script, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Turn finished", started.Environment[SystemNotifier.TitleVariable]);
        Assert.Equal("src/a.cs", started.Environment[SystemNotifier.BodyVariable]);
    }

    [Fact]
    public async Task A_failed_identity_registration_still_hands_the_windows_toast_over()
    {
        var runs = 0;
        var notifier = new SystemNotifier(
            run: (_, _) =>
            {
                runs++;
                return Task.FromResult(0);
            },
            platform: NotifyPlatform.Windows,
            registerWindowsIdentity: () => throw new InvalidOperationException("the registry key is locked"));

        var taken = await notifier.TryNotifyAsync("Turn finished", "src/a.cs", TestContext.Current.CancellationToken);

        Assert.True(taken);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void The_windows_registration_names_forge_and_points_at_the_shipped_icon()
    {
        // Assert.SkipUnless does not tell the platform analyzer this host is Windows, so the guard stays a plain if.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The AppUserModelId key is part of the Windows registry.");
            return;
        }

        // A key of the test's own under HKCU\Software, so no shared ancestor is left behind or raced over.
        var scratch = $@"Software\Forge.App.Tests-{Guid.NewGuid():N}";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(scratch))
            {
                NotificationIdentity.RegisterWindows(root);

                using var registered = root.OpenSubKey(@"Software\Classes\AppUserModelId\dev.forge.app");
                Assert.NotNull(registered);
                Assert.Equal("Forge", registered.GetValue("DisplayName"));
                Assert.Equal(RegistryValueKind.String, registered.GetValueKind("DisplayName"));
                Assert.Equal(NotificationIdentity.IconPath, registered.GetValue("IconUri"));
                Assert.Equal(RegistryValueKind.String, registered.GetValueKind("IconUri"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(scratch, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void The_icon_registration_and_notify_send_point_at_is_published_beside_the_executable()
    {
        Assert.EndsWith(Path.Combine("Assets", "forge.png"), NotificationIdentity.IconPath, StringComparison.Ordinal);
        Assert.True(File.Exists(NotificationIdentity.IconPath), $"{NotificationIdentity.IconPath} is missing from the build output");
    }

    [Fact]
    public void The_windows_toast_is_raised_silent_so_forges_own_sound_is_the_only_alert()
    {
        var notifier = new SystemNotifier(platform: NotifyPlatform.Windows);

        var info = notifier.CreateStartInfo("Turn finished", "src/a.cs");

        Assert.NotNull(info);
        var script = info.ArgumentList[3];
        // The template carries no audio element, so Windows would play its own notification sound over Forge's.
        Assert.Contains("$audio.SetAttribute('silent', 'true')", script, StringComparison.Ordinal);
        Assert.Contains("[void]$xml.DocumentElement.AppendChild($audio);", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_linux_tool_is_given_forges_name_its_shipped_icon_and_no_sound_of_its_own()
    {
        var notifier = new SystemNotifier(platform: NotifyPlatform.Linux);

        var info = notifier.CreateStartInfo("Turn finished", "src/a.cs");

        Assert.NotNull(info);
        Assert.Equal("notify-send", info.FileName);
        Assert.Equal(
            new[]
            {
                "--app-name=Forge",
                "--icon=" + NotificationIdentity.IconPath,
                "--hint=boolean:suppress-sound:true",
                "--",
                "Turn finished",
                "src/a.cs",
            },
            info.ArgumentList);
    }
}
