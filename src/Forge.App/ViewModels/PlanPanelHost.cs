using Forge.Core.Tools;

namespace Forge.App.ViewModels;

/// <summary>
/// The session the plan panel reads, as the shell sees it. The panel never holds a session view model: it needs the id the
/// checklist lives under, the title in its header, and whether the session still accepts a message at all.
/// <paramref name="IsReadOnly"/> is true for an archived or deleted session, whose plan is shown but whose agent cannot be
/// sent anything.
/// </summary>
internal sealed record PlanPanelSession(string Id, string Title, bool IsReadOnly);

/// <summary>
/// The shell's side of the plan panel: everything that needs a window, a session or the git row lives behind this seam, so
/// <see cref="PlanPanelViewModel"/> stays a read-only projection of the store with no shell dependency.
/// </summary>
internal interface IPlanPanelHost
{
    /// <summary>The active session the panel shows, or null when the window has none (the panel then only says so).</summary>
    PlanPanelSession? PlanSession { get; }

    /// <summary>True when the user asked for plan approval (<c>preferences.planApprovalRequired</c>); the panel then draws its approval block.</summary>
    bool PlanApprovalRequired { get; }

    /// <summary>True while the git row offers "open a pull request" for this session's branch.</summary>
    bool CanOpenPlanPullRequest { get; }

    /// <summary>Runs the shell's compose-pull-request flow; its body already starts with the plan.</summary>
    void OpenPlanPullRequest();

    /// <summary>
    /// Writes <paramref name="prompt"/> into the session's composer and sends it, or queues it while a turn runs. A
    /// composer holding unsent text is left alone: the panel reports that instead of overwriting the user's typing.
    /// </summary>
    AgentHandoff HandoffToAgent(string prompt);

    /// <summary>
    /// How many files the step's commit changed, read once per commit and then cached by the shell. Null when there is
    /// nothing to read: no worktree, a commit this repository does not hold, or git failing - the row then shows no count.
    /// </summary>
    Task<int?> StepCommitFileCountAsync(string commitId, CancellationToken ct);

    /// <summary>
    /// Starts one review of a checklist step of the session the panel shows, without a turn (Core
    /// <c>AgentHost.StartReviewAsync</c>): the reviewer reads the step's change set in the background and its report lands in
    /// the session. The three answers are the panel's whole vocabulary for the press - started, busy in this working
    /// directory, or refused with a reason in English. The default body serves a host that has no runtime behind it (a plan
    /// panel on its own, an alternate implementation): such a host cannot start a review at all.
    /// </summary>
    Task<ReviewStartResult> StartStepReviewAsync(string stepId, CancellationToken ct) =>
        Task.FromResult(ReviewStartResult.Refused("This window has no session runtime, so no reviewer can be started."));

    /// <summary>Closes the overlay (its close button, Escape, or a session switch).</summary>
    void ClosePlan();
}
