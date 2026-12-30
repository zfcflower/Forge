using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

internal enum ForgeNotificationLevel
{
    Info,
    Success,
    Warning,
    Error,
}

internal enum ForgeNotificationPermissionState
{
    Unknown,
    Granted,
    Denied,
    NotApplicable,
}

/// <summary>The one button a notification can offer; it runs once and closes the notification.</summary>
internal sealed record ForgeNotificationAction(LocText Label, Action Invoke, bool Persistent = false);

/// <summary>One notification as the renderer sees it: texts are resolved in the current UI language on every copy.</summary>
internal readonly record struct ForgeNotificationView(
    string Key,
    ForgeNotificationLevel Level,
    string Title,
    string Body,
    int Count,
    string ActionLabel,
    bool HasAction,
    bool IsSticky,
    bool IsLeaving)
{
    public bool IsInteractive => IsSticky || HasAction;
}

/// <summary>
/// The global notification seam: every feature raises user-facing notifications through one implementation, so the
/// master switch, foreground/background routing, de-duplication, sound and desktop delivery stay in one place.
/// </summary>
internal interface IForgeNotifications
{
    bool IsEnabled { get; }

    bool Notify(
        ForgeNotificationLevel level,
        LocText title,
        LocText body,
        string? key = null,
        ForgeNotificationAction? action = null,
        bool sound = false);

    bool Dismiss(string key);

    bool InvokeAction(string key);
}
