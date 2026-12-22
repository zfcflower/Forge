using System.Collections.ObjectModel;
using System.Diagnostics;
using Forge.App.ViewModels;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>
/// The non-modal approval queue. It belongs to the UI thread: <see cref="Items"/> is only ever touched there, and every
/// entry point marshals through <see cref="IApprovalDispatcher"/> so an agent loop (a pool thread) can enqueue a card and
/// the session release path can withdraw one. Each card carries its own decision task, so several sessions' cards can wait
/// side by side without blocking anything else.
/// </summary>
internal sealed class ApprovalQueue
{
    private readonly RangeObservableCollection<ApprovalCardViewModel> items = [];

    // Question cards are shown one at a time per session, in the workbench's bottom group and not in the approval overlay:
    // the shown ones live in questions, the others wait here (FIFO, UI thread only) until promoted. Approval cards are
    // independent of questions and are never held back.
    private readonly ObservableCollection<UserQuestionCardViewModel> questions = [];
    private readonly List<UserQuestionCardViewModel> waitingQuestions = [];

    public ApprovalQueue(IApprovalDispatcher? dispatcher = null) => Dispatcher = dispatcher ?? UiThreadDispatcher.Instance;

    /// <summary>Raised on the UI thread right after a card was added; the overlay expands itself on it.</summary>
    public event Action<ApprovalCardViewModel>? CardAdded;

    /// <summary>Raised on the UI thread after a card was added or removed.</summary>
    public event Action? Changed;

    public IApprovalDispatcher Dispatcher { get; }

    /// <summary>The queued cards; UI thread only.</summary>
    public RangeObservableCollection<ApprovalCardViewModel> Items => items;

    /// <summary>The question cards being shown (at most one per session); UI thread only. The workbench docks one tab per card.</summary>
    public ObservableCollection<UserQuestionCardViewModel> Questions => questions;

    /// <summary>
    /// Adds a card on the UI thread and reports whether it was added; a card whose id is already queued is not added
    /// twice, so the caller can withdraw the older one instead of leaving two cards for one decision.
    /// </summary>
    public async Task<bool> EnqueueAsync(ApprovalCardViewModel card, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        ct.ThrowIfCancellationRequested();
        return await Dispatcher.InvokeAsync(
                () =>
                {
                    if (IndexOf(card.Id) >= 0)
                    {
                        return false;
                    }

                    if (card is UserQuestionCardViewModel question)
                    {
                        if (waitingQuestions.Exists(other => string.Equals(other.Id, card.Id, StringComparison.Ordinal))
                            || IndexOfQuestion(card.Id) >= 0)
                        {
                            return false;
                        }

                        if (HasShownQuestion(question.SessionId))
                        {
                            waitingQuestions.Add(question);
                            RefreshWaiting(question.SessionId);
                            return true;
                        }

                        questions.Add(question);
                        RefreshWaiting(question.SessionId);
                        RaiseChanged();
                        return true;
                    }

                    items.Add(card);
                    RaiseCardAdded(card);
                    RaiseChanged();
                    return true;
                })
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a card and completes it, by default as a denial (a cancelled or released waiter never leaves a live card
    /// behind). A superseded card completes with <see cref="ApprovalCardDecision.Superseded"/> so its waiter knows it must
    /// not act on the decision at all.
    /// </summary>
    public Task WithdrawAsync(ApprovalCardViewModel card, ApprovalCardOutcome? outcome = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        return Dispatcher.InvokeAsync(
            () =>
            {
                if (card is UserQuestionCardViewModel waiting && waitingQuestions.Remove(waiting))
                {
                    // Never shown: complete it right away, without touching what is on screen.
                    waiting.TryComplete(outcome ?? waiting.WithdrawnOutcome);
                    waiting.Dispose();
                    RefreshWaiting(waiting.SessionId);
                    return;
                }

                if (card is UserQuestionCardViewModel shown)
                {
                    var shownIndex = IndexOfQuestion(shown.Id);
                    if (shownIndex < 0 || !ReferenceEquals(questions[shownIndex], shown))
                    {
                        card.Dispose();
                        return;
                    }

                    questions.RemoveAt(shownIndex);
                    shown.TryComplete(outcome ?? shown.WithdrawnOutcome);
                    shown.Dispose();
                    PromoteNextQuestion(shown.SessionId);
                    RaiseChanged();
                    return;
                }

                var index = IndexOf(card.Id);
                if (index < 0 || !ReferenceEquals(items[index], card))
                {
                    card.Dispose();
                    return;
                }

                items.RemoveAt(index);
                card.TryComplete(outcome ?? card.WithdrawnOutcome);
                card.Dispose();
                RaiseChanged();
            });
    }

    /// <summary>
    /// Supersedes this session's waiting question cards (the user replied in chat instead of answering): each completes as
    /// <see cref="ApprovalCardDecision.Superseded"/> so its tool returns the deferred acknowledgement and ends the turn.
    /// UI thread only, because the composer send that triggers it runs there.
    /// </summary>
    internal int SupersedeQuestionsOnUiThread(string sessionId)
    {
        if (!Dispatcher.CheckAccess())
        {
            throw new InvalidOperationException("Superseding question cards must run on the UI thread.");
        }

        var removed = 0;
        for (var index = waitingQuestions.Count - 1; index >= 0; index--)
        {
            var queued = waitingQuestions[index];
            if (!string.Equals(queued.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            waitingQuestions.RemoveAt(index);
            queued.TryComplete(new ApprovalCardOutcome(ApprovalCardDecision.Superseded));
            queued.Dispose();
            removed++;
        }

        for (var index = questions.Count - 1; index >= 0; index--)
        {
            var shown = questions[index];
            if (!string.Equals(shown.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            questions.RemoveAt(index);
            shown.TryComplete(new ApprovalCardOutcome(ApprovalCardDecision.Superseded));
            shown.Dispose();
            removed++;
        }

        if (removed > 0)
        {
            RefreshWaiting(sessionId);
            RaiseChanged();
        }

        return removed;
    }

    /// <summary>Withdraws every card of one session, as a denial; used when the session runtime is released.</summary>
    public Task<int> WithdrawSessionAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return Dispatcher.InvokeAsync(
            () =>
            {
                var removed = 0;
                for (var index = waitingQuestions.Count - 1; index >= 0; index--)
                {
                    if (!string.Equals(waitingQuestions[index].SessionId, sessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var queued = waitingQuestions[index];
                    waitingQuestions.RemoveAt(index);
                    queued.TryComplete(queued.WithdrawnOutcome);
                    queued.Dispose();
                }

                for (var index = questions.Count - 1; index >= 0; index--)
                {
                    if (!string.Equals(questions[index].SessionId, sessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var shown = questions[index];
                    questions.RemoveAt(index);
                    shown.TryComplete(shown.WithdrawnOutcome);
                    shown.Dispose();
                    removed++;
                }

                for (var index = items.Count - 1; index >= 0; index--)
                {
                    if (!string.Equals(items[index].SessionId, sessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var card = items[index];
                    items.RemoveAt(index);
                    card.TryComplete(card.WithdrawnOutcome);
                    card.Dispose();
                    removed++;
                }

                if (removed > 0)
                {
                    RaiseChanged();
                }

                return removed;
            });
    }

    /// <summary>Withdraws every card (shutdown); each waiter sees a denial instead of hanging.</summary>
    public Task WithdrawAllAsync() =>
        Dispatcher.InvokeAsync(
            () =>
            {
                var held = waitingQuestions.ToArray();
                waitingQuestions.Clear();
                foreach (var card in held)
                {
                    card.TryComplete(card.WithdrawnOutcome);
                    card.Dispose();
                }

                var shownQuestions = questions.ToArray();
                questions.Clear();
                foreach (var card in shownQuestions)
                {
                    card.TryComplete(card.WithdrawnOutcome);
                    card.Dispose();
                }

                if (items.Count == 0)
                {
                    if (shownQuestions.Length > 0)
                    {
                        RaiseChanged();
                    }

                    return;
                }

                var queued = items.ToArray();
                items.Clear();
                foreach (var card in queued)
                {
                    card.TryComplete(card.WithdrawnOutcome);
                    card.Dispose();
                }

                RaiseChanged();
            });

    /// <summary>Whether a card with this id is queued; marshals to the UI thread because the list belongs to it.</summary>
    public Task<bool> ContainsAsync(string id) =>
        Dispatcher.InvokeAsync(() => IndexOf(id) >= 0);

    /// <summary>Number of queued cards, read on the UI thread.</summary>
    public Task<int> CountAsync() => Dispatcher.InvokeAsync(() => items.Count);

    /// <summary>Finds a queued card by id on the UI thread; used by the settings section to open an existing card.</summary>
    public Task<ApprovalCardViewModel?> FindAsync(string id) =>
        Dispatcher.InvokeAsync(
            () =>
            {
                var index = IndexOf(id);
                return index < 0 ? null : items[index];
            });

    /// <summary>Finds any pending card by id, approval cards and questions (shown or waiting) alike.</summary>
    public Task<ApprovalCardViewModel?> FindAnyAsync(string id) =>
        Dispatcher.InvokeAsync(
            () =>
            {
                var index = IndexOf(id);
                if (index >= 0)
                {
                    return items[index];
                }

                var questionIndex = IndexOfQuestion(id);
                if (questionIndex >= 0)
                {
                    return questions[questionIndex];
                }

                foreach (var waiting in waitingQuestions)
                {
                    if (string.Equals(waiting.Id, id, StringComparison.Ordinal))
                    {
                        return waiting;
                    }
                }

                return null;
            });

    /// <summary>Snapshot of every pending approval card and question card (shown and waiting) on the UI thread.</summary>
    public Task<IReadOnlyList<ApprovalCardViewModel>> SnapshotAsync() =>
        Dispatcher.InvokeAsync<IReadOnlyList<ApprovalCardViewModel>>(
            () =>
            {
                var all = new List<ApprovalCardViewModel>(items.Count + questions.Count + waitingQuestions.Count);
                all.AddRange(items);
                all.AddRange(questions);
                all.AddRange(waitingQuestions);
                return all;
            });

    /// <summary>Withdraws every pending approval card of one session with <paramref name="outcome"/> (reject-all).</summary>
    public Task<int> WithdrawApprovalsAsync(string sessionId, ApprovalCardOutcome? outcome = null) =>
        Dispatcher.InvokeAsync(
            () =>
            {
                var removed = 0;
                for (var index = items.Count - 1; index >= 0; index--)
                {
                    if (!string.Equals(items[index].SessionId, sessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var card = items[index];
                    items.RemoveAt(index);
                    card.TryComplete(outcome ?? card.WithdrawnOutcome);
                    card.Dispose();
                    removed++;
                }

                if (removed > 0)
                {
                    RaiseChanged();
                }

                return removed;
            });

    private bool HasShownQuestion(string sessionId)
    {
        foreach (var question in questions)
        {
            if (string.Equals(question.SessionId, sessionId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Shows the session's oldest waiting question once its previous card left the list.</summary>
    private void PromoteNextQuestion(string sessionId)
    {
        for (var index = 0; index < waitingQuestions.Count; index++)
        {
            var next = waitingQuestions[index];
            if (!string.Equals(next.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            waitingQuestions.RemoveAt(index);
            questions.Add(next);
            RefreshWaiting(sessionId);
            return;
        }

        RefreshWaiting(sessionId);
    }

    /// <summary>Tells the shown question card of a session how many more wait behind it.</summary>
    private void RefreshWaiting(string sessionId)
    {
        var count = 0;
        foreach (var waiting in waitingQuestions)
        {
            if (string.Equals(waiting.SessionId, sessionId, StringComparison.Ordinal))
            {
                count++;
            }
        }

        foreach (var question in questions)
        {
            if (string.Equals(question.SessionId, sessionId, StringComparison.Ordinal))
            {
                question.WaitingCount = count;
            }
        }
    }

    private int IndexOf(string id)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (string.Equals(items[index].Id, id, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private int IndexOfQuestion(string id)
    {
        for (var index = 0; index < questions.Count; index++)
        {
            if (string.Equals(questions[index].Id, id, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private void RaiseCardAdded(ApprovalCardViewModel card)
    {
        try
        {
            CardAdded?.Invoke(card);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"a card-added subscriber failed: {exception.Message}");
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"a queue subscriber failed: {exception.Message}");
        }
    }
}
