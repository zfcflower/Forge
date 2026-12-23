using Forge.App.Notifications;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The platform dispatch of the notification sound: each OS gets its own player over the shipped WAV, and a missing file
/// or a refusal stays silent instead of surfacing as an error.
/// </summary>
public sealed class NotificationSoundTests
{
    [Fact]
    public void Each_platform_routes_the_shipped_file_to_its_own_player()
    {
        var calls = new List<string>();

        var windows = new NotificationSound(
            NotifyPlatform.Windows,
            "/sounds/done.wav",
            static _ => true,
            path =>
            {
                calls.Add("winmm:" + path);
                return true;
            },
            (_, _) => throw new Xunit.Sdk.XunitException("a Windows play must not start a player process"));
        windows.Play();
        Assert.Equal(["winmm:/sounds/done.wav"], calls);

        calls.Clear();
        var mac = new NotificationSound(
            NotifyPlatform.MacOS,
            "/sounds/done.wav",
            static _ => true,
            _ => throw new Xunit.Sdk.XunitException("a macOS play must use afplay"),
            (tool, path) => calls.Add(tool + ":" + path));
        mac.Play();
        Assert.Equal(["afplay:/sounds/done.wav"], calls);

        calls.Clear();
        var linux = new NotificationSound(
            NotifyPlatform.Linux,
            "/sounds/done.wav",
            static _ => true,
            _ => throw new Xunit.Sdk.XunitException("a Linux play must use paplay"),
            (tool, path) => calls.Add(tool + ":" + path));
        linux.Play();
        Assert.Equal(["paplay:/sounds/done.wav"], calls);
    }

    [Fact]
    public void A_missing_file_or_refused_play_stays_silent()
    {
        var calls = new List<string>();

        var missing = new NotificationSound(
            NotifyPlatform.Windows,
            "/sounds/missing.wav",
            static _ => false,
            path =>
            {
                calls.Add("winmm:" + path);
                return true;
            },
            (tool, path) => calls.Add(tool + ":" + path));
        missing.Play();
        Assert.Empty(calls);

        var refused = new NotificationSound(
            NotifyPlatform.Windows,
            "/sounds/done.wav",
            static _ => true,
            _ => false,
            (tool, path) => calls.Add(tool + ":" + path));
        refused.Play();
        Assert.Empty(calls);

        var unsupported = new NotificationSound(
            NotifyPlatform.Unsupported,
            "/sounds/done.wav",
            static _ => true,
            _ => true,
            (tool, path) => calls.Add(tool + ":" + path));
        unsupported.Play();
        Assert.Empty(calls);
    }

    [Fact]
    public void The_shipped_sound_sits_in_the_output_assets()
    {
        Assert.EndsWith(Path.Combine("Assets", "notification-done.wav"), NotificationSound.FilePath, StringComparison.Ordinal);
        Assert.True(File.Exists(NotificationSound.FilePath), $"missing {NotificationSound.FilePath}");
    }
}