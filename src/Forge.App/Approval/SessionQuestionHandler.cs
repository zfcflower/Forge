using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;

namespace Forge.App.Approval;

/// <summary>
/// One main session's <see cref="IUserQuestionHandler"/>. The question becomes a card in the shared
/// <see cref="ApprovalQueue"/> (so it shares the pending count and the notification with tool approvals) and the tool
/// waits for the user. Cancelling the wait withdraws the card and reports <see cref="UserQuestionOutcome.Abandoned"/>;
/// a composer message supersedes it as <see cref="UserQuestionOutcome.Deferred"/>; releasing the session withdraws it
/// through the queue (the approval handler's session release covers every card of the session, this handler's own
/// <see cref="Dispose"/> does the same for a session built without one).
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
            return UserQuestionResponse.Abandoned;
        }

        var (cardSessionId, cardTitle) = (SessionId, SessionTitle);

        // The same rule the tool cards follow: an automation turn has nobody to answer, so the question is declined instead
        // of queued - the automation reports a reason rather than stalling on a card nobody opens.
        if (isUnattended?.Invoke(cardSessionId) == true)
        {
            return UserQuestionResponse.Declined;
        }

        // The card binds localized text and is only ever driven on the UI thread; build it there so its language-changed
        // subscription names the UI thread instead of the agent loop's pool thread.
        var card = await queue.Dispatcher
            .InvokeAsync(() => new UserQuestionCardViewModel(request with { SessionId = cardSessionId }, cardTitle))
            .ConfigureAwait(false);
        try
        {
            await queue.EnqueueAsync(card, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            card.Dispose();
            return UserQuestionResponse.Abandoned;
        }

        notifications.Notify(
            NotificationLevel.Warning,
            QuestionsStrings.QuestionsNotifyTitleText(),
            QuestionsStrings.QuestionsNotifyBodyText(cardTitle, request.Questions.Count > 0 ? request.Questions[0].Question : string.Empty),
            "question:" + card.Id,
            sound: true);
        try
        {
            var outcome = await card.Decision.WaitAsync(ct).ConfigureAwait(false);
            return Map(card, outcome);
        }
        catch (OperationCanceledException)
        {
            // A Submit accepted before Stop wins over the cancellation (ThinkRail: the response persists, then Stop ends only
            // the continuation). The decision task is already complete in that case, even when WaitAsync observed the token.
            if (card.Decision.IsCompletedSuccessfully)
            {
                return Map(card, card.Decision.Result);
            }

            return UserQuestionResponse.Abandoned;
        }
        finally
        {
            await queue.WithdrawAsync(card).ConfigureAwait(false);
        }
    }

    private static UserQuestionResponse Map(UserQuestionCardViewModel card, ApprovalCardOutcome outcome) =>
        outcome.Decision switch
        {
            ApprovalCardDecision.Allow when card.Response is { } answered => answered,
            // The remote reply path declines a question with Deny; in the card itself no control produces it any more.
            ApprovalCardDecision.Deny => UserQuestionResponse.Declined,
            ApprovalCardDecision.Superseded => UserQuestionResponse.Deferred,
            _ => UserQuestionResponse.Abandoned,
        };

    /// <summary>
    /// Supersedes this session's waiting question cards on the UI thread: the tool returns the deferred acknowledgement and
    /// the turn ends so the user's own composer message starts the next turn. Returns how many cards were superseded.
    /// </summary>
    internal int SupersedeOnUiThread() => queue.SupersedeQuestionsOnUiThread(SessionId);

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
