namespace Forge.App.ViewModels;

/// <summary>
/// The shell's side of the TODO panel: everything that needs a window, a session or the plan overlay lives behind this seam, so
/// <see cref="TodoListViewModel"/> stays a projection of the store with no shell dependency. The panel adds items, deletes the
/// ones the user added, and - because a todo the user queued while the agent sat idle is work nobody would start otherwise -
/// tells the agent to pick it up.
/// </summary>
internal interface ITodoPanelHost
{
    /// <summary>Opens the plan overlay of the panel's session (the plan button in the panel's input row).</summary>
    void OpenPlan();

    /// <summary>True while the active session's plan waits for the user's approval; the plan button then shows its dot.</summary>
    bool PlanAwaitsApproval { get; }

    /// <summary>True while a turn runs in the active session.</summary>
    bool IsRunning { get; }

    /// <summary>True while messages already wait for the agent (the composer's queue).</summary>
    bool HasQueuedWork { get; }

    /// <summary>
    /// Hands <paramref name="prompt"/> to the agent: sent now, or queued behind the running turn. A composer holding unsent
    /// text is left alone - the panel reports that instead of overwriting what the user typed.
    /// </summary>
    AgentHandoff HandoffToAgent(string prompt);

    /// <summary>Stops the running turn; the work already on disk stays where it is.</summary>
    void StopTurn();
}
