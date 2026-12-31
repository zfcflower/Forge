using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Forge.Logging;
using Microsoft.Win32;

namespace Forge.App.Backend;

internal enum ForgeNotifyPlatform
{
    Unsupported,
    Windows,
    MacOS,
    Linux,
}

internal interface IForgeDesktopNotifier
{
    bool Supported { get; }

    ForgeNotifyPlatform Platform { get; }

    /// <summary>
    /// Raises one desktop notification. Only <paramref name="ct"/> being cancelled throws; every other failure is
    /// logged and reported as false.
    /// </summary>
    Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct);
}

/// <summary>
/// Desktop notification through the platform's own tool, run as a bounded child process. The toast itself is silent on
/// every platform because the alert sound is Forge's own; text never becomes part of a command line or script.
/// </summary>
internal sealed class ForgeSystemNotifier : IForgeDesktopNotifier
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal const string TitleVariable = "FORGE_NOTIFY_TITLE";
    internal const string BodyVariable = "FORGE_NOTIFY_BODY";
    internal const string LogoVariable = "FORGE_NOTIFY_LOGO";

    // The toast carries its own logo: the shell's per-AUMID identity icon comes from a cache that keeps a
    // stale or empty icon even after the AppUserModelId registration is corrected.
    internal const string WindowsScript =
        "$ErrorActionPreference = 'Stop'; " +
        "[void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]; " +
        "[void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]; " +
        "$xml = New-Object Windows.Data.Xml.Dom.XmlDocument; " +
        "$xml.LoadXml('<toast><visual><binding template=\"ToastGeneric\"><text id=\"1\"></text><text id=\"2\"></text><image placement=\"appLogoOverride\"/></binding></visual><audio silent=\"true\"/></toast>'); " +
        "$nodes = $xml.GetElementsByTagName('text'); " +
        "[void]$nodes.Item(0).AppendChild($xml.CreateTextNode($env:" + TitleVariable + ")); " +
        "[void]$nodes.Item(1).AppendChild($xml.CreateTextNode($env:" + BodyVariable + ")); " +
        "$image = $xml.GetElementsByTagName('image').Item(0); " +
        "$image.SetAttribute('src', ([System.Uri]::new($env:" + LogoVariable + ")).AbsoluteUri); " +
        "$toast = [Windows.UI.Notifications.ToastNotification]::new($xml); " +
        "$appId = '" + ForgeNotificationIdentity.AppUserModelId + "'; " +
        "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast)";

    private const int MaxCapturedErrorCharacters = 1024;
    private const string NotifyArea = "notify";

    private readonly Func<ProcessStartInfo, CancellationToken, Task<int>> _run;
    private readonly ForgeNotifyPlatform _platform;
    private readonly TimeProvider _time;
    private readonly Action _registerWindowsIdentity;

    public ForgeSystemNotifier(
        Func<ProcessStartInfo, CancellationToken, Task<int>>? run = null,
        ForgeNotifyPlatform? platform = null,
        TimeProvider? time = null,
        Action? registerWindowsIdentity = null)
    {
        _run = run ?? RunProcessAsync;
        _platform = platform ?? CurrentPlatform();
        _time = time ?? TimeProvider.System;
        _registerWindowsIdentity = registerWindowsIdentity ?? ForgeNotificationIdentity.RegisterWindows;
    }

    public bool Supported => _platform != ForgeNotifyPlatform.Unsupported;

    public ForgeNotifyPlatform Platform => _platform;

    public async Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);
        ct.ThrowIfCancellationRequested();

        var info = CreateStartInfo(title, body);
        if (info is null)
        {
            ForgeLog.Debug(NotifyArea, "skipped: no notification tool for this platform");
            return false;
        }

        if (_platform == ForgeNotifyPlatform.Windows)
        {
            RegisterWindowsIdentity();
        }

        using var limit = new CancellationTokenSource(Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            var exitCode = await _run(info, linked.Token).ConfigureAwait(false);
            if (exitCode != 0)
            {
                ForgeLog.Warn(NotifyArea, $"{info.FileName} exited with code {exitCode}");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ForgeLog.Warn(NotifyArea, $"{info.FileName} did not finish within {Timeout.TotalSeconds:0} seconds");
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, $"{info.FileName} failed: {exception.Message}");
            return false;
        }
    }

    internal ProcessStartInfo? CreateStartInfo(string title, string body)
    {
        ProcessStartInfo info;
        switch (_platform)
        {
            case ForgeNotifyPlatform.Windows:
                info = new ProcessStartInfo("powershell.exe");
                info.ArgumentList.Add("-NoProfile");
                info.ArgumentList.Add("-NonInteractive");
                info.ArgumentList.Add("-Command");
                info.ArgumentList.Add(WindowsScript);
                info.Environment[TitleVariable] = title;
                info.Environment[BodyVariable] = body;
                info.Environment[LogoVariable] = ForgeNotificationIdentity.IconPath;
                break;
            case ForgeNotifyPlatform.MacOS:
                info = new ProcessStartInfo("osascript");
                info.ArgumentList.Add("-e");
                info.ArgumentList.Add("on run argv");
                info.ArgumentList.Add("-e");
                info.ArgumentList.Add("display notification (item 2 of argv) with title (item 1 of argv)");
                info.ArgumentList.Add("-e");
                info.ArgumentList.Add("end run");
                info.ArgumentList.Add(title);
                info.ArgumentList.Add(body);
                break;
            case ForgeNotifyPlatform.Linux:
                info = new ProcessStartInfo("notify-send");
                info.ArgumentList.Add("--app-name=" + ForgeNotificationIdentity.DisplayName);
                info.ArgumentList.Add("--icon=" + ForgeNotificationIdentity.IconPath);
                info.ArgumentList.Add("--hint=boolean:suppress-sound:true");
                info.ArgumentList.Add("--");
                info.ArgumentList.Add(title);
                info.ArgumentList.Add(body);
                break;
            default:
                return null;
        }

        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return info;
    }

    internal static ForgeNotifyPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return ForgeNotifyPlatform.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return ForgeNotifyPlatform.MacOS;
        }

        return OperatingSystem.IsLinux() ? ForgeNotifyPlatform.Linux : ForgeNotifyPlatform.Unsupported;
    }

    private void RegisterWindowsIdentity()
    {
        try
        {
            _registerWindowsIdentity();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, $"registering the Windows notification identity failed: {exception.Message}");
        }
    }

    private static async Task<int> RunProcessAsync(ProcessStartInfo info, CancellationToken ct)
    {
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("The process could not be started.");
        var error = new StringBuilder();
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null || error.Length >= MaxCapturedErrorCharacters)
            {
                return;
            }

            lock (error)
            {
                if (error.Length < MaxCapturedErrorCharacters)
                {
                    error.AppendLine(e.Data);
                }
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }

        if (process.ExitCode != 0)
        {
            string captured;
            lock (error)
            {
                captured = error.ToString().Trim();
            }

            if (captured.Length > 0)
            {
                // The tool may echo the notification text, so only its size goes into the log.
                ForgeLog.Debug(NotifyArea, $"exit {process.ExitCode}, {captured.Length} chars on stderr");
            }
        }

        return process.ExitCode;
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
            ForgeLog.Debug(NotifyArea, "could not stop the desktop notification process: " + exception.Message);
        }
    }
}

internal static class ForgeNotificationIdentity
{
    internal const string AppUserModelId = "dev.forge.app";
    internal const string DisplayName = "Forge";
    internal const string AppUserModelIdKey = @"Software\Classes\AppUserModelId\" + AppUserModelId;

    internal static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "forge.png");

    internal static void RegisterWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RegisterWindows(Registry.CurrentUser);
    }

    [SupportedOSPlatform("windows")]
    internal static void RegisterWindows(RegistryKey userRoot)
    {
        using var key = userRoot.CreateSubKey(AppUserModelIdKey)
            ?? throw new InvalidOperationException("The notification identity registry key could not be created.");
        key.SetValue("DisplayName", DisplayName);
        key.SetValue("IconUri", IconPath);
    }
}
