using System.Diagnostics;
using System.Runtime.InteropServices;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Notifications;

/// <summary>Plays the notification sound; never throws and never blocks the caller.</summary>
internal interface INotificationSound
{
    /// <summary>
    /// Starts the alert sound. A missing file, a platform without a player or a player that fails is logged and skipped;
    /// only the process running out of memory escapes.
    /// </summary>
    void Play();
}

/// <summary>
/// Plays Forge's notification sound: OpenCode's semantic <c>done</c> tone (<c>bip-bop-01.mp3</c>, decoded to 16-bit PCM at
/// OpenCode's default 0.4 volume), through the platform's own player - WinMM <c>PlaySound</c> on Windows (asynchronous,
/// in-process, replacing whatever played before), <c>afplay</c> on macOS and <c>paplay</c> on Linux. The file sits beside the
/// executable (see the csproj and `THIRD_PARTY_NOTICES.md`), the same way the notification icon does.
/// </summary>
internal sealed class NotificationSound : INotificationSound
{
    /// <summary>How long a desktop player may run before it is abandoned, like the notifier's own bound.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;

    private readonly NotifyPlatform platform;
    private readonly string filePath;
    private readonly Func<string, bool> fileExists;
    private readonly Func<string, bool> playWindows;
    private readonly Action<string, string> startPlayer;

    /// <summary>The production wiring: the running OS's player, the shipped WAV and the real file check.</summary>
    public NotificationSound()
        : this(SystemNotifier.CurrentPlatform(), FilePath, File.Exists, PlayWindows, StartPlayer)
    {
    }

    /// <summary>The seams a test replaces (platform, file existence, platform player) instead of touching the machine.</summary>
    internal NotificationSound(
        NotifyPlatform platform,
        string filePath,
        Func<string, bool> fileExists,
        Func<string, bool> playWindows,
        Action<string, string> startPlayer)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(playWindows);
        ArgumentNullException.ThrowIfNull(startPlayer);
        this.platform = platform;
        this.filePath = filePath;
        this.fileExists = fileExists;
        this.playWindows = playWindows;
        this.startPlayer = startPlayer;
    }

    /// <summary>The shipped WAV beside the executable, wherever this process runs from.</summary>
    internal static string FilePath => Path.Combine(AppContext.BaseDirectory, "Assets", "notification-done.wav");

    /// <inheritdoc />
    public void Play()
    {
        try
        {
            var path = filePath;
            if (!fileExists(path))
            {
                AppLogs.Notify.ZLogWarning($"notification sound skipped: '{path}' is missing");
                return;
            }

            switch (platform)
            {
                case NotifyPlatform.Windows:
                    if (!playWindows(path))
                    {
                        AppLogs.Notify.ZLogWarning($"winmm refused to play the notification sound");
                    }

                    break;
                case NotifyPlatform.MacOS:
                    startPlayer("afplay", path);
                    break;
                case NotifyPlatform.Linux:
                    startPlayer("paplay", path);
                    break;
                default:
                    AppLogs.Notify.ZLogInformation($"notification sound skipped: no player for this platform");
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Notify.ZLogWarning($"the notification sound failed: {exception.Message}");
        }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);

    private static bool PlayWindows(string path) => PlaySound(path, IntPtr.Zero, SndFileName | SndNoDefault | SndAsync);

    /// <summary>Starts a desktop player over the WAV and reaps it off the calling thread; failure is traced, never thrown.</summary>
    private static void StartPlayer(string tool, string path)
    {
        Process process;
        try
        {
            var info = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add(path);
            process = Process.Start(info)
                ?? throw new InvalidOperationException("The process could not be started.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Notify.ZLogWarning($"{tool} could not play the notification sound: {exception.Message}");
            return;
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _ = ReapAsync(process, tool);
    }

    private static async Task ReapAsync(Process process, string tool)
    {
        try
        {
            using (process)
            using (var limit = new CancellationTokenSource(Timeout))
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            AppLogs.Notify.ZLogWarning($"{tool} did not finish within {Timeout.TotalSeconds} seconds");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Kill(process);
            AppLogs.Notify.ZLogWarning($"{tool} failed: {exception.Message}");
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
        {
            // Already gone, or not ours to kill any more: nothing left to clean up.
        }
    }
}