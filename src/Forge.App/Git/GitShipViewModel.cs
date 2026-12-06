using System.Collections.ObjectModel;
using Forge.App.ViewModels;

using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>What the pull-request dialog hands back to the row: the three things the platform takes.</summary>
internal sealed record PullRequestDraft(string Title, string Body, bool Draft);

/// <summary>
/// One row of the dock's ▲ menu. Rows are never removed while the menu is built — an action that does not apply right now is
/// disabled and says why, so the menu keeps its shape between states.
/// </summary>
internal sealed class ShipActionViewModel(
    string key,
    RelayCommand command,
    Func<bool> enabled,
    Func<string> label,
    Func<string> hint)
{
    /// <summary>Stable identity, also used by the view's AutomationId (<c>git-ship-&lt;key&gt;</c>).</summary>
    public string Key { get; } = key;

    public RelayCommand Command { get; } = command;

    public string Label => label();

    public string Hint => hint();

    public bool IsEnabled => enabled();

    /// <summary>The reason shown under a disabled row; empty when the row is usable.</summary>
    public string DisabledReason => IsEnabled ? string.Empty : hint();

    /// <summary>
    /// The same reason for the row's hover, or null when there is nothing to say. The row stays enabled so the pointer can
    /// light it (that is how a row that explains itself reads), and an empty-string tooltip would open an empty box on every
    /// row that is usable.
    /// </summary>
    public string? DisabledTip => IsEnabled ? null : hint();
}
