using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.Terminal;
using Forge.App.Git;
using Forge.App.Workbench;
using Forge.App.Lifecycle;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>The shell's modal interactions, implemented by the view so the view models stay free of window types.</summary>
internal interface IDialogService
{
    Task<string?> PickFolderAsync(string title);

    Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText);

    /// <summary>
    /// The remove-workspace confirmation (7.3): the message the shell composed and the "delete the local branch as well"
    /// switch, off by default and greyed out with its reason when the branch must not go. Null means the user cancelled and
    /// nothing is removed; a host that cannot show the dialog answers null as well.
    /// </summary>
    Task<WorkspaceRemovalChoice?> ConfirmWorkspaceRemovalAsync(WorkspaceRemovalDialogRequest request, CancellationToken ct) =>
        Task.FromResult<WorkspaceRemovalChoice?>(null);

    Task<string?> PromptTextAsync(string title, string initial);

    /// <summary>Asks for the start point and the name of a new worktree branch; null means the user cancelled.</summary>
    Task<NewBranchChoice?> PickNewBranchAsync(NewBranchRequest request, CancellationToken ct);

    /// <summary>
    /// Asks for the pull request's title, body and draft flag, prefilled from <paramref name="draft"/>; null means the user
    /// cancelled and nothing is created. A host that cannot show it (a recording double) answers null, so
    /// the row reports "this host cannot show the dialog" instead of creating something nobody described.
    /// </summary>
    Task<Git.PullRequestDraft?> ComposePullRequestAsync(Git.PullRequestDraft draft, CancellationToken ct) =>
        Task.FromResult<Git.PullRequestDraft?>(null);

    /// <summary>
    /// An information message with a single OK button. The host builds it itself: a notice is not a question, so it must not
    /// borrow the confirm dialog and end up with two buttons carrying the same label.
    /// </summary>
    Task NotifyAsync(string title, string message);

    /// <summary>
    /// A question with several buttons; the last option is the cancel button. Returns the chosen index, -1 when the
    /// dialog was closed. The default offers the first and the last option only.
    /// </summary>
    async Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> options) =>
        await ConfirmAsync(title, message, options[0], options[^1]).ConfigureAwait(true) ? 0 : -1;

    /// <summary>
    /// The add-project dialog (wave W9): a clone or a brand-new repository, described and run by
    /// <paramref name="model"/>. Answers the created directory, or null when the user cancelled and nothing was created. A
    /// host that cannot show it (a recording double) answers null, so no project appears that nobody asked
    /// for.
    /// </summary>
    Task<string?> RunProjectCreationAsync(ProjectCreationViewModel model, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// The parallel fork dialog (lifecycle 6.5): true = forked, false = cancelled; null = this host cannot show it.
    /// </summary>
    Task<bool?> RunForkAsync(ForkDialogModel model, CancellationToken ct) => Task.FromResult<bool?>(null);

    /// <summary>
    /// A single choice from a list (7.10); entries with a <see cref="PickEntry.DisabledReason"/> are shown greyed out with
    /// that reason and cannot be chosen. Returns the chosen index, -1 when cancelled. The default offers the enabled
    /// entries as buttons of <see cref="ChooseAsync"/> (with the default <see cref="ChooseAsync"/> only the first of them),
    /// and with none enabled shows every entry's reason.
    /// </summary>
    async Task<int> PickAsync(string title, string message, IReadOnlyList<PickEntry> entries)
    {
        var enabled = new List<int>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].DisabledReason is null)
            {
                enabled.Add(i);
            }
        }

        if (enabled.Count == 0)
        {
            var reasons = entries.Select(static entry => "• " + entry.Label + "\n  " + entry.DisabledReason);
            await NotifyAsync(title, message + "\n" + string.Join("\n", reasons)).ConfigureAwait(true);
            return -1;
        }

        var options = enabled.Select(i => entries[i].Label).Append(ShellStrings.DialogCancel).ToArray();
        var choice = await ChooseAsync(title, message, options).ConfigureAwait(true);
        return choice >= 0 && choice < enabled.Count ? enabled[choice] : -1;
    }

    /// <summary>
    /// The same one choice, drawn as the capsule the appearance page's theme switch uses: the labels are the segments, nothing
    /// is chosen to begin with, and a footer's confirm button carries the answer. Returns the chosen index, -1 when cancelled.
    /// A host that cannot show it answers -1, so no mode is ever picked on the user's behalf.
    /// </summary>
    Task<int> PickSegmentAsync(string title, string question, IReadOnlyList<string> labels) => Task.FromResult(-1);
}
