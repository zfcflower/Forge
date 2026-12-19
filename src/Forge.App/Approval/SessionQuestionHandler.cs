using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;

namespace Forge.App.Approval;

/// <summary>
/// One main session's <see cref="IUserQuestionHandler"/>. The question becomes a card in the shared
/// <see cref="ApprovalQueue"/> (so it shares the pending count and the notification with tool approvals) and the tool
/// waits for the user. Cancelling the wait withdraws the card and reports <see cref="UserQuestionOutcome.Cancelled"/>;
/// releasing the session withdraws it through the queue (the approval handler's session release covers every card of the
/// session, this handler's own <see cref="Dispose"/> does the same for a session built without one).
/// <para>A card belongs to the main session that asked; sub-agent calls share that session's host.</para>
/// </summary>
internal sealed class SessionQuestionHandler : IUserQuestionHandler, IDisposable
{
    private readonly ApprovalQueue queue;
    private readonly INotifications? notifications;

    /// <summary>
    /// Whether the turn was started by an automation: nobody is in front of the window, so a question card
    /// would wait for a person who is not there. Null (a handler built without a runtime) is "someone is looking".
    /// </summary>
    private readonly Func<string, bool>? isUnattended;

    private bool disposed;

    public SessionQuestionHandler(
        ApprovalQueue queue,
        SessionInfo session,
        INotifications? notifications = null,
        Func<string, bool>? isUnattended = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.notifications = notifications;
        this.isUnattended = isUnattended;
        SessionId = session.Id;
        SessionTitle = string.IsNullOrWhiteSpace(session.Title) ? session.Id : session.Title;
    }

    public string SessionId { get; }

    public string SessionTitle { get; }

    public async ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (disposed || ct.IsCancellationRequested)
        {
            return UserQuestionResponse.Cancelled;
        }

        var (cardSessionId, cardTitle) = (SessionId, SessionTitle);

        // The same rule the tool cards follow: an automation turn has nobody to answer, so the question is declined instead
        // of queued - the automation reports a reason rather than stalling on a card nobody opens.
        if (isUnattended?.Invoke(cardSessionId) == true)
        {
            return UserQuestionResponse.Declined;
        }

        var card = new UserQuestionCardViewModel(request with { SessionId = cardSessionId }, cardTitle);
        try
        {
            await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            card.Dispose();
            return UserQuestionResponse.Cancelled;
        }

        notifications.Notify(
            NotificationLevel.Warning,
            QuestionsStrings.QuestionsNotifyTitleText(),
            QuestionsStrings.QuestionsNotifyBodyText(cardTitle, request.Questions.Count > 0 ? request.Questions[0].Prompt : string.Empty),
            "question:" + card.Id);
        try
        {
            var outcome = await card.Decision.WaitAsync(ct).ConfigureAwait(false);
            return outcome.Decision switch
            {
                ApprovalCardDecision.Allow when card.Response is { } answered => answered,
                ApprovalCardDecision.Deny => UserQuestionResponse.Declined,
                _ => UserQuestionResponse.Cancelled,
            };
        }
        catch (OperationCanceledException)
        {
            return UserQuestionResponse.Cancelled;
        }
        finally
        {
            await queue.WithdrawAsync(card).ConfigureAwait(false);
        }
    }

    /// <summary>Withdraws this session's cards; the waiting tool calls then report "cancelled".</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        _ = WithdrawAsync();
    }

    /// <summary>Withdraws this session's cards; the waiting tool calls then report "cancelled".</summary>
    private Task WithdrawAsync() => queue.WithdrawSessionAsync(SessionId);
}
