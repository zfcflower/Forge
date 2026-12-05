using Forge.App.Localization;
using Forge.App.Notifications;

namespace Forge.App.ViewModels;

/// <summary>
/// The hot reload of the active session's prompt snapshot. A session's agent host reads templates, agents, skills and
/// <c>AGENTS.md</c> once and keeps that snapshot (the cached prompt prefix must not move under a running conversation), so an
/// edit on disk reaches a running session only through a reload: one click in the resource window is a hot reload (the next
/// message runs on a fresh host; the prompt cache is lost once). There is no choice dialog: the toast after the click says what
/// it cost and suggests opening a new session by hand, and the toast that announces a change says where the button is. The
/// composer's resource chip wears a dot when a watched file changed after the snapshot, and the same dot sits on the menu row
/// and on the reload button this action belongs to.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Reloads the active session's prompts and tells the user how it went. This is the resource window's reload button
    /// (<see cref="OpenInspector"/>, which passes it down), so the snapshot is refreshed from the very page that describes
    /// what it contains; the window owns the button's enabled state, because it is the one that says why a reload is refused.
    /// </summary>
    private void HotReloadPrompts()
    {
        if (activeSession is not { CanReloadPrompts: true } session)
        {
            return;
        }

        if (!session.HotReloadPrompts())
        {
            composition.Notifications.Notify(
                NotificationLevel.Info,
                SessionStrings.SessionPromptsReloadSkippedTitleText(),
                SessionStrings.SessionPromptsReloadSkippedText(),
                "prompts-reload-skipped:" + session.SessionId);
            return;
        }

        composition.Notifications.Notify(
            NotificationLevel.Success,
            SessionStrings.SessionPromptsReloadedTitleText(),
            SessionStrings.SessionPromptsReloadedText(),
            "prompts-reloaded:" + session.SessionId);
    }
}
