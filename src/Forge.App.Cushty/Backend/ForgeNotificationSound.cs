using System.Diagnostics;
using System.Runtime.InteropServices;
using Forge.Logging;

namespace Forge.App.Cushty.Backend;

internal interface IForgeNotificationSound
{
    void Play();
}

/// <summary>
/// Plays Forge's own alert sound; never throws and never blocks the caller. The shipped WAV is preferred; when it is
/// missing each platform falls back to its own short system alert instead of leaving the user with no signal at all.
/// </summary>
internal sealed class ForgeNotificationSound : IForgeNotificationSound
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const string NotifyArea = "notify";
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;
    private const uint BeepInfo = 0x00000040;

    private readonly ForgeNotifyPlatform _platform;
    private readonly string _filePath;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _playWindows;
    private readonly Action<string, string[]> _startPlayer;

    public ForgeNotificationSound()
        : this(ForgeSystemNotifier.CurrentPlatform(), FilePath, File.Exists, PlayWindows, StartPlayer)
    {
    }

    internal ForgeNotificationSound(
        ForgeNotifyPlatform platform,
        string filePath,
        Func<string, bool> fileExists,
        Func<string, bool> playWindows,
        Action<string, string[]> startPlayer)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(playWindows);
        ArgumentNullException.ThrowIfNull(startPlayer);
        _platform = platform;
        _filePath = filePath;
        _fileExists = fileExists;
        _playWindows = playWindows;
        _startPlayer = startPlayer;
    }

    internal static string FilePath => Path.Combine(AppContext.BaseDirectory, "Assets", "notification-done.wav");

    public void Play()
    {
        try
        {
            var path = _filePath;
            var hasFile = _fileExists(path);
            switch (_platform)
            {
                case ForgeNotifyPlatform.Windows:
                    if (hasFile)
                    {
                        if (!_playWindows(path))
                        {
                            ForgeLog.Warn(NotifyArea, "winmm refused to play the notification sound");
                        }

                        return;
                    }

                    ForgeLog.Warn(NotifyArea, $"notification sound skipped: '{path}' is missing; using the system beep");
                    MessageBeep(BeepInfo);
                    return;
                case ForgeNotifyPlatform.MacOS:
                    if (hasFile)
                    {
                        _startPlayer("afplay", [path]);
                    }
                    else
                    {
                        ForgeLog.Warn(NotifyArea, $"notification sound skipped: '{path}' is missing; using the system beep");
                        _startPlayer("osascript", ["-e", "beep"]);
                    }

                    return;
                case ForgeNotifyPlatform.Linux:
                    if (hasFile)
                    {
                        _startPlayer("paplay", [path]);
                        return;
                    }

                    ForgeLog.Warn(NotifyArea, $"notification sound skipped: '{path}' is missing; trying the system bell");
                    const string systemBell = "/usr/share/sounds/freedesktop/stereo/bell.oga";
                    if (_fileExists(systemBell))
                    {
                        _startPlayer("paplay", [systemBell]);
                    }
                    else
                    {
                        ForgeLog.Warn(NotifyArea, "no notification sound player or system bell file is available");
                    }

                    return;
                default:
                    ForgeLog.Debug(NotifyArea, "notification sound skipped: no player for this platform");
                    return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, "the notification sound failed: " + exception.Message, exception);
        }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint type);

    private static bool PlayWindows(string path) => PlaySound(path, IntPtr.Zero, SndFileName | SndNoDefault | SndAsync);

    private static void StartPlayer(string tool, string[] args)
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
            for (var i = 0; i < args.Length; i++)
            {
                info.ArgumentList.Add(args[i]);
            }

            process = Process.Start(info)
                ?? throw new InvalidOperationException("The process could not be started.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, $"{tool} could not play the notification sound: {exception.Message}", exception);
            return;
        }

        try
        {
            process.StandardInput.Close();
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Kill(process);
            process.Dispose();
            ForgeLog.Warn(NotifyArea, $"{tool} could not play the notification sound: {exception.Message}", exception);
            return;
        }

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
            ForgeLog.Warn(NotifyArea, $"{tool} did not finish within {Timeout.TotalSeconds:0} seconds");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Kill(process);
            ForgeLog.Warn(NotifyArea, $"{tool} failed: {exception.Message}", exception);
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
            ForgeLog.Debug(NotifyArea, "could not stop the notification sound process: " + exception.Message);
        }
    }
}
