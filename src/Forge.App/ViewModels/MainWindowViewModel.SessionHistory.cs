using Forge.Abstractions;

namespace Forge.App.ViewModels;

/// <summary>The shell half of the transcript's message actions: opening a fork made from a user message.</summary>
internal sealed partial class MainWindowViewModel
{
    private async Task OpenForkedSessionAsync(SessionInfo info, ComposerPrompt prompt)
    {
        await OpenSessionAsync(info, CancellationToken.None).ConfigureAwait(true);
        if (sessions.TryGetValue(info.Id, out var view))
        {
            view.ApplyForkDraft(prompt);
        }

        await RefreshTreesAfterLifecycleAsync(gitChanged: false).ConfigureAwait(true);
    }
}
