using Forge.Abstractions;

namespace Forge.App.ViewModels;

/// <summary>The shell half of the transcript's message actions: opening a fork made from a user message.</summary>
internal sealed partial class MainWindowViewModel
{
    private async Task OpenForkedSessionAsync(SessionInfo info, ComposerPrompt? prompt)
    {
        await OpenSessionAsync(info, CancellationToken.None).ConfigureAwait(true);
        if (sessions.TryGetValue(info.Id, out var view) && prompt is not null)
        {
            view.ApplyForkDraft(prompt);
        }

        await RefreshTreesAfterLifecycleAsync(gitChanged: false).ConfigureAwait(true);
    }

    /// <summary>
    /// Tree entry of an active root session row: opens the session's view when needed and forks its full stored history.
    /// The view owns the same guard the message-level fork and the remote endpoint share, so a busy or non-root row is
    /// refused rather than copied inconsistently.
    /// </summary>
    private async Task ForkSessionFullHistoryAsync(string sessionId, CancellationToken ct)
    {
        await OpenSessionByIdAsync(sessionId, activate: false, ct).ConfigureAwait(true);
        if (sessions.TryGetValue(sessionId, out var session))
        {
            await session.ForkFullHistoryAsync(ct).ConfigureAwait(true);
        }
    }
}
