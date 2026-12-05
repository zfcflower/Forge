namespace Forge.App.ViewModels;

/// <summary>What happened to a message a panel handed to the agent: the plan panel's step hand-off, or an item the user queued.</summary>
internal enum AgentHandoff
{
    /// <summary>The message became the session's next turn.</summary>
    Sent,

    /// <summary>A turn was running, so the message waits in the session's queue.</summary>
    Queued,

    /// <summary>The composer holds unsent text the panel must not overwrite; the message was not written anywhere.</summary>
    BlockedByDraft,

    /// <summary>No session, a read-only session, or one handing over; nothing was written.</summary>
    Unavailable,
}
