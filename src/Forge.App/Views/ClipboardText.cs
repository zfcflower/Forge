using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// Puts a path on the clipboard, the way both inspector trees' row menus do it. Copying is a side effect of a menu click, so a
/// platform that refuses it is logged rather than surfaced: nothing the user asked for is lost by it.
/// </summary>
internal static class ClipboardText
{
    public static void Copy(Control origin, string text) => _ = CopyAsync(origin, text);

    /// <summary>Copies <paramref name="text"/> and answers true only when the platform accepted it.</summary>
    public static async Task<bool> CopyAsync(Control origin, string text)
    {
        if (text.Length == 0 || TopLevel.GetTopLevel(origin)?.Clipboard is not { } clipboard)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"copy failed: {exception.Message}");
            return false;
        }
    }
}
