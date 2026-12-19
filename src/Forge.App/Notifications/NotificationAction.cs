using Forge.App.Localization;

namespace Forge.App.Notifications;

/// <summary>
/// The one thing a toast can offer besides being read: a labelled button that runs once and closes the toast. It exists for the
/// actions that undo what the notification reports - a revert, for instance - where the alternative is a permanent piece of
/// chrome for an operation the user performs once.
/// </summary>
/// <param name="Label">The button's text, resolved when drawn so a language switch re-renders it.</param>
/// <param name="Invoke">What the click does. Runs on the UI thread; it must not block it.</param>
internal sealed record NotificationAction(LocText Label, Action Invoke)
{
    /// <summary>The toast stays until its action or close button is pressed, even when the app goes to the background.</summary>
    public bool Persistent { get; init; }
}
