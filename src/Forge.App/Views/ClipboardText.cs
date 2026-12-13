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
    public static void Copy(Control origin, string text)
    {
        if (text.Length > 0 && TopLevel.GetTopLevel(origin)?.Clipboard is { } clipboard)
        {
            _ = CopyAsync(clipboard, text);
        }
    }

    private static async Task CopyAsync(IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"copy failed: {exception.Message}");
        }
    }
}
