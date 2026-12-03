using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Logging;
using Forge.App.Services;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>
/// The live titles of the sessions that own approval work. A tool call card carries the session it came from; a plugin
/// card is built from a <see cref="ToolContext"/> that only carries the session id, so the title is looked up here. The
/// directory keeps a title after a session is released: a late host event should still name the session it belongs to.
/// The newest <see cref="Capacity"/> registrations are kept; past that the oldest one falls back to its id.
/// </summary>
internal sealed class ApprovalSessionDirectory
{
    /// <summary>How many titles are remembered: an entry is two short strings, so a few dozen KB bounds what a long-running app keeps.</summary>
    internal const int Capacity = 1024;

    private readonly Dictionary<string, string> titles = new(StringComparer.Ordinal);
    private readonly KeyOrder order = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    /// <summary>How many titles the directory remembers (a measurement the retention tests read).</summary>
    internal int Count
    {
        get
        {
            lock (gate)
            {
                return titles.Count;
            }
        }
    }

    /// <summary>Remembers the title of a session; the newest title wins (a rename is reflected on the next card).</summary>
    public void Register(string sessionId, string? title)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (gate)
        {
            if (!titles.ContainsKey(sessionId))
            {
                // Every session the process ever saw would otherwise stay named: drop the oldest registration first, which is
                // far behind anything a card still refers to.
                while (titles.Count >= Capacity && order.TryTakeOldest(out var oldest))
                {
                    titles.Remove(oldest);
                }

                order.Add(sessionId);
            }

            titles[sessionId] = string.IsNullOrWhiteSpace(title) ? sessionId : title;
        }
    }

    /// <summary>The title of a session, or the id itself when the session was never seen.</summary>
    public string TitleOf(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        lock (gate)
        {
            return titles.TryGetValue(sessionId, out var title) ? title : sessionId;
        }
    }
}

/// <summary>
/// One main session's approval handler (<see cref="IApprovalHandler"/>). The agent loop asks it before a side-effecting
/// tool runs: the policy has already allowed every call that stays inside the workspace, so what reaches this handler is a
/// call that leaves the workspace and becomes a card the user answers. Cancelling the waiting call withdraws the card (a
/// late click then cannot revive it) and reports cancellation; releasing the session withdraws every card of that session
/// as a denial.
/// <para>A card names the session that asked: the root's own calls and a model-spawned child's stay on the root, while a
/// user-driven child session (forge-app "Agent 会话的界面与接线") keeps its own id and its tab's title. The tool set and the
/// policy stay the root's either way: a child run shares this host.</para>
/// <para>Several requests of one session can be open at once: Core's approval gate serializes the agent loop's own calls, but
/// plugin and workflow <c>host.tool_call</c> steps reach this handler through <see cref="SessionToolCallRouter"/> without it.
/// Each request owns its card and its own wait, so decisions and cancellations never touch another request's card.</para>
/// <para>A call that leaves the workspace is the one thing that repeats: a rule names a tool, not the places it touches, so
/// remembering one would hand out that tool everywhere. What the user can allow instead is a directory - the card lists the
/// places the call names, and every later outside call whose places all lie inside an allowed directory runs without a card
/// (<see cref="OutsideDirectoryGrants"/>). Such a grant lives in this handler only: memory, ended with the session.</para>
/// </summary>
internal sealed class SessionApprovalHandler : IApprovalHandler, IDisposable
{
    private readonly ApprovalQueue queue;
    private readonly OutsideDirectoryGrants directoryGrants = new();

    /// <summary>
    /// The user-driven child sessions of this root, so a card of one of them names that session instead of the root; null
    /// for a handler built without a runtime (a card then always names the root).
    /// </summary>
    private readonly IAgentSessionScope? childSessions;

    /// <summary>
    /// Whether the turn of one session was started by an automation: nobody is in front of the window, so a card there would
    /// wait for a person who is not there. Asked with the session the card belongs to, never with the runtime alone, because
    /// one runtime serves the root's tab and every agent tab of it. Null (a handler built without a runtime) is "someone is
    /// looking".
    /// </summary>
    private readonly Func<string, bool>? isUnattended;

    private bool disposed;

    public SessionApprovalHandler(
        ApprovalQueue queue,
        SessionInfo session,
        INotifications? notifications = null,
        Func<string, McpApprovalServer?>? mcpToolInfo = null,
        IAgentSessionScope? childSessions = null,
        Func<string, bool>? isUnattended = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.mcpToolInfo = mcpToolInfo;
        this.childSessions = childSessions;
        this.isUnattended = isUnattended;
        SessionId = session.Id;
        SessionTitle = string.IsNullOrWhiteSpace(session.Title) ? session.Id : session.Title;
        this.notifications = notifications;
    }

    /// <summary>The shell's notification entry; null in a handler built on its own.</summary>
    private readonly INotifications? notifications;

    /// <summary>Maps a tool name to what the card may show about its MCP server; null when no MCP information exists.</summary>
    private readonly Func<string, McpApprovalServer?>? mcpToolInfo;

    public string SessionId { get; }

    public string SessionTitle { get; }

    public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct) =>
        RequestAsync(request, requesterSessionId: null, ct);

    /// <summary>
    /// Same ask, for a caller that already knows which session made it: the plugin and workflow route names the calling
    /// session, whose id a user-driven child session's flow does not carry (an agent loop's own request has no session id
    /// at all, so that path reads <see cref="IAgentSessionScope.CurrentChildSessionId"/> meanwhile).
    /// </summary>
    internal async ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, string? requesterSessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (disposed)
        {
            return ApprovalDecision.Deny;
        }

        // A directory the user allowed for this session answers an outside call whose every outside place is inside one;
        // anything else outside asks. A call the policy already allowed never reaches this handler.
        if (request.Scope == ToolCallScope.OutsideWorkspace && directoryGrants.Covers(request))
        {
            return ApprovalDecision.Allow;
        }

        // An automation turn has nobody in front of the window: a card there would wait until someone happened to notice it,
        // and the automation would report a stall instead of a reason. It is refused instead - after a directory the user
        // allowed for this session, which is a human answer the automation can still benefit from. Claude Code takes the same
        // position (`permissions.denyInsteadOfPrompting`, `dontAsk`): an unattended run does not wait on a prompt.
        // The question is asked about the session the card belongs to, so a user working in another tab of the same runtime is
        // still asked.
        var owner = AgentSessionCardOwner.Resolve(
            childSessions,
            requesterSessionId ?? childSessions?.CurrentChildSessionId,
            SessionId,
            SessionTitle);
        if (isUnattended?.Invoke(owner.SessionId) == true)
        {
            AppLogs.Approval.ZLogInformation(
                $"{owner.SessionId}: '{request.ToolName}' was refused because an automation turn has nobody to ask");
            return ApprovalDecision.Deny;
        }

        return await AskAsync(request, owner, ct).ConfigureAwait(false);
    }

    /// <summary>Withdraws this session's cards as a denial; the waiting agent loops then report an ordinary denial.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        _ = WithdrawAsync();
    }

    /// <summary>
    /// Withdraws the root's cards and the cards of the user-driven child sessions that ran under it: a released runtime
    /// leaves no live card behind, wherever its session ran.
    /// </summary>
    private async Task WithdrawAsync()
    {
        await queue.WithdrawSessionAsync(SessionId).ConfigureAwait(false);
        foreach (var childSessionId in childSessions?.ChildSessionIds ?? [])
        {
            await queue.WithdrawSessionAsync(childSessionId).ConfigureAwait(false);
        }
    }

    private async Task<ApprovalDecision> AskAsync(
        ApprovalRequest request, (string SessionId, string Title) owner, CancellationToken ct)
    {
        var outside = request.Scope == ToolCallScope.OutsideWorkspace;
        var offeredDirectories = outside ? OutsideDirectoryGrants.Offer(request) : null;

        // The card names the session that asked - a user-driven child session when the request came from one - while the
        // policy stays the root's (this handler's).
        var (cardSessionId, cardTitle) = owner;
        var card = new ToolApprovalCardViewModel(
            new ToolApprovalCardRequest(
                cardSessionId,
                cardTitle,
                request.ToolName,
                request.SideEffect,
                request.WorkingDirectory,
                request.ArgumentsJson,
                mcpToolInfo?.Invoke(request.ToolName),
                OutsideWorkspace: outside,
                OutsideDirectories: offeredDirectories),
            queue.Dispatcher);

        await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleApprovalText(),
            NotificationsStrings.NotificationsBodyApprovalText(cardTitle, request.ToolName),
            "approval:" + card.Id);
        try
        {
            var outcome = await card.Decision.WaitAsync(ct).ConfigureAwait(false);
            if (outcome is { IsAllowed: true, AllowDirectories: true } && offeredDirectories is not null)
            {
                directoryGrants.Allow(offeredDirectories);
            }

            return outcome.IsAllowed ? ApprovalDecision.Allow : ApprovalDecision.Deny;
        }
        finally
        {
            // Whatever happened - a decision, a cancellation or a session release - the card leaves the queue here.
            await queue.WithdrawAsync(card).ConfigureAwait(false);
        }
    }
}
