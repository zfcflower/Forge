using System.Collections.ObjectModel;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.Core.Agents;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// Server-side control and persistent inbox projection (#5/#11/#18/#19/#20/#41) living beside the desktop tab logic:
/// the remote API calls the same UI-thread methods the desktop uses, so state, stop, queue and turn execution stay
/// authoritative in one place. The lifetime of the pending queue is owned by the store; this class binds each queued
/// projection item to its inbox row and hydrates a reopened tab as a paused queue.
/// </summary>
internal sealed partial class SessionWorkspaceViewModel
{
    private readonly Dictionary<QueuedMessageViewModel, InboxBinding> inboxBindings = [];
    private readonly Dictionary<string, QueuedMessageViewModel> inboxByItemId = new(StringComparer.Ordinal);
    private readonly Lock inboxWriteGate = new();
    private Task inboxWrites = Task.CompletedTask;

    private sealed record InboxBinding(string ItemId, SessionInboxKind Kind, string? FromSessionId);

    /// <summary>Event funnel installed by the shell while the remote API is attached (#17); called on the producer thread.</summary>
    internal Action<string, AgentEvent>? RemoteAgentEventSink { get; set; }

    /// <summary>Raised after the live inbox projection of this tab changed, so the remote event bridge can notify clients.</summary>
    internal Action<string>? RemoteInboxChanged { get; set; }

    internal sealed record RemoteSessionSnapshot(
        bool Running,
        bool Compacting,
        bool Rewinding,
        bool QueuePaused,
        int Queued,
        bool HasActiveTurn,
        bool ReadOnly,
        string? Draft,
        string? Model,
        string? ProviderId,
        string? Agent,
        double Thinking);

    internal RemoteSessionSnapshot RemoteSnapshot() => new(
        isRunning,
        IsCompacting,
        IsRewinding,
        queuePaused,
        queued.Count,
        HasActiveTurn,
        isReadOnlyView,
        draft,
        Composer.SelectedModel.Model,
        Composer.SelectedModel.ProviderId,
        Composer.ActiveAgentName,
        (int)Composer.SelectedModel.Thinking);

    // ---------------------------------------------------------------- inbox projection

    private static string MessageText(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Where(static block => !TextAttachment.IsAttachment(block)).Select(static block => block.Text));

    private static IReadOnlyList<ContentBlock> MessageAttachments(ChatMessage message) =>
        [.. message.Content.Where(static block =>
            block is ImageBlock or FileBlock
            || (block is TextBlock text && TextAttachment.IsAttachment(text)))];

    internal static SessionInboxItem InboxItemFromMessage(
        string sessionId,
        ChatMessage message,
        SessionInboxDelivery delivery,
        bool receipt,
        string? fromSessionId,
        string? inputId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);
        var text = MessageText(message);
        var attachments = MessageAttachments(message);
        var mentions = ComposerMentions.ExtractBlocks(message.Content);
        var synthetic = message.Kind == MessageKind.Synthetic;
        return new SessionInboxItem(
            Guid.NewGuid().ToString("n"),
            sessionId,
            synthetic ? SessionInboxKind.Synthetic : SessionInboxKind.User,
            delivery,
            text,
            attachments,
            synthetic ? message.Source ?? SyntheticSources.Background : null,
            synthetic ? message.Description : null,
            receipt,
            inputId,
            DateTimeOffset.UtcNow)
        {
            FromSessionId = fromSessionId,
            Mentions = mentions.Count > 0 ? mentions : null,
        };
    }

    private ISessionInboxStore? InboxStore => store as ISessionInboxStore;

    /// <summary>Hydrates persisted pending inputs into this fresh tab as a paused queue (no automatic turn on restart).</summary>
    internal async Task HydrateInboxFromStoreAsync(CancellationToken ct)
    {
        if (disposed || isReadOnlyView || InboxStore is not { } inbox || string.IsNullOrWhiteSpace(SessionId))
        {
            return;
        }

        IReadOnlyList<SessionInboxItem> items;
        try
        {
            items = await inbox.ListInboxAsync(SessionId, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            AppLogs.Session.ZLogWarning($"pending inbox of '{SessionId}' could not be read: {exception.Message}");
            return;
        }

        if (disposed || items.Count == 0)
        {
            return;
        }

        var added = false;
        foreach (var item in items)
        {
            if (inboxByItemId.ContainsKey(item.Id))
            {
                continue;
            }

            var prompt = PromptFromInboxItem(item, expand: true);
            var message = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            queued.Add(message);
            BindInbox(message, item.Id, item.Kind, item.FromSessionId);
            added = true;
        }

        if (added)
        {
            queuePaused = true;
            OnQueueChanged();
        }
    }

    private ComposerPrompt PromptFromInboxItem(SessionInboxItem item, bool expand)
    {
        var text = item.Text;
        IReadOnlyList<ContentBlock> mentions = item.Mentions ?? [];
        SkillInvocation? skill = null;
        if (expand && item.Kind == SessionInboxKind.User && item.Attachments is not { Count: > 0 } && text.StartsWith('/'))
        {
            skill = Composer.MatchSkillInvocation(text);
            if (skill is null)
            {
                var expanded = Composer.ExpandCommand(text);
                if (!string.Equals(expanded, text, StringComparison.Ordinal))
                {
                    mentions = ComposerMentions.RemapBlocks(mentions, text, expanded);
                    text = expanded;
                }
            }
        }

        return new ComposerPrompt(text, item.Attachments ?? [])
        {
            MentionBlocks = mentions,
            Receipt = item.Receipt,
            Skill = skill,
            SyntheticSource = item.Kind == SessionInboxKind.Synthetic ? item.SyntheticSource ?? SyntheticSources.Background : null,
            SyntheticDescription = item.Kind == SessionInboxKind.Synthetic ? item.SyntheticDescription : null,
        };
    }

    private void BindInbox(QueuedMessageViewModel message, string itemId, SessionInboxKind kind, string? fromSessionId)
    {
        inboxBindings[message] = new InboxBinding(itemId, kind, fromSessionId);
        inboxByItemId[itemId] = message;
    }

    private void UnbindInbox(QueuedMessageViewModel message, bool removeFromStore)
    {
        if (!inboxBindings.Remove(message, out var binding))
        {
            return;
        }

        if (inboxByItemId.TryGetValue(binding.ItemId, out var current) && ReferenceEquals(current, message))
        {
            inboxByItemId.Remove(binding.ItemId);
        }

        if (removeFromStore && InboxStore is { } inbox)
        {
            QueueInboxWrite(
                () => inbox.RemoveAsync(binding.ItemId, CancellationToken.None),
                $"inbox item '{binding.ItemId}' could not be removed");
        }
    }

    /// <summary>
    /// Chains one store mutation behind the previous one so a withdraw/cancel issued right after a queue write cannot race
    /// past its enqueue and leave an orphaned row. UI-thread calls only; each chain step logs its own failure.
    /// </summary>
    private void QueueInboxWrite(Func<Task> write, string failure)
    {
        lock (inboxWriteGate)
        {
            inboxWrites = RunInboxWriteAsync(inboxWrites, write, failure);
        }
    }

    private static async Task RunInboxWriteAsync(Task previous, Func<Task> write, string failure)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"{failure}: {exception.Message}");
        }
    }

    /// <summary>The newest queued inbox store write; awaits deterministic persistence in tests and before a rewind commit.</summary>
    internal Task FlushInboxAsync()
    {
        lock (inboxWriteGate)
        {
            return inboxWrites;
        }
    }

    /// <summary>Detaches the binding without deleting the row (the chip moved to a new view or became another chip).</summary>
    internal string? DetachInboxBinding(QueuedMessageViewModel message)
    {
        if (!inboxBindings.Remove(message, out var binding))
        {
            return null;
        }

        if (inboxByItemId.TryGetValue(binding.ItemId, out var current) && ReferenceEquals(current, message))
        {
            inboxByItemId.Remove(binding.ItemId);
        }

        return binding.ItemId;
    }

    internal IReadOnlyList<string?> DetachInboxBindingsForCarry()
    {
        var ids = new List<string?>(queued.Count);
        foreach (var message in queued)
        {
            ids.Add(DetachInboxBinding(message));
        }

        return ids;
    }

    internal void RebindCarriedInbox(QueuedMessageViewModel message, string? itemId, SessionInboxDelivery delivery)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            return;
        }

        var synthetic = IsSyntheticPrompt(message.Prompt);
        BindInbox(message, itemId, synthetic ? SessionInboxKind.Synthetic : SessionInboxKind.User, null);
        if (InboxStore is { } inbox)
        {
            QueueInboxWrite(
                () => inbox.ChangeDeliveryAsync(SessionId, itemId, delivery, CancellationToken.None),
                $"inbox item '{itemId}' delivery could not be updated");
        }
    }

    private static bool IsSyntheticPrompt(ComposerPrompt prompt) =>
        prompt.Receipt || prompt.SyntheticSource is not null;

    /// <summary>Persists a newly queued/interjected desktop message and binds its projection chip to the stored row.</summary>
    internal void TrackNewInboxMessage(QueuedMessageViewModel message, ComposerPrompt prompt, SessionInboxDelivery delivery)
    {
        if (InboxStore is not { } inbox || string.IsNullOrWhiteSpace(SessionId))
        {
            return;
        }

        var synthetic = IsSyntheticPrompt(prompt);
        var kind = synthetic ? SessionInboxKind.Synthetic : SessionInboxKind.User;
        var item = new SessionInboxItem(
            Guid.NewGuid().ToString("n"),
            SessionId,
            kind,
            delivery,
            prompt.Text,
            prompt.Attachments,
            synthetic ? prompt.SyntheticSource ?? SyntheticSources.Background : null,
            synthetic ? prompt.SyntheticDescription : null,
            prompt.Receipt,
            null,
            DateTimeOffset.UtcNow)
        {
            Mentions = prompt.MentionBlocks is { Count: > 0 } ? prompt.MentionBlocks : null,
        };
        BindInbox(message, item.Id, kind, null);
        QueueInboxWrite(
            () => inbox.EnqueueAsync(item, CancellationToken.None),
            $"inbox item for '{item.SessionId}' could not be persisted");
    }

    /// <summary>Cancels a queue chip's stored row (withdraw path). A closing tab keeps its pending rows instead.</summary>
    internal void RemoveInboxForWithdrawn(QueuedMessageViewModel message) => UnbindInbox(message, removeFromStore: true);

    /// <summary>The queued item was taken to run (or an interjection landed): its pending row is now delivered.</summary>
    internal void MarkInboxDelivered(QueuedMessageViewModel message) => UnbindInbox(message, removeFromStore: true);

    /// <summary>The tab closed: rows stay in the store, only the in-memory binding goes.</summary>
    internal void ReleaseInboxBindings()
    {
        inboxBindings.Clear();
        inboxByItemId.Clear();
    }

    /// <summary>Accepts an already-persisted inbox item from the remote API or the receipt seam (#18/#41).</summary>
    internal bool AcceptRemoteInboxItem(SessionInboxItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (disposed || isReadOnlyView || runtime is null || pendingRevert is not null)
        {
            return false;
        }

        if (inboxByItemId.TryGetValue(item.Id, out var existing))
        {
            // The tab opened after the row was persisted and hydrated it as part of a paused restart queue. Accepting it
            // now is the explicit activation that turns that pending row into this session's next work.
            return ActivateInboxChip(existing, item);
        }

        return AddInboxChip(item, PromptFromInboxItem(item, expand: true));
    }

    private bool ActivateInboxChip(QueuedMessageViewModel existing, SessionInboxItem item)
    {
        if (!existing.IsInterjection && item.Delivery == SessionInboxDelivery.Steer && isRunning)
        {
            if (PromoteToInterjection(existing, item.Id, item.Kind, item.FromSessionId))
            {
                return true;
            }
        }

        queuePaused = false;
        if (!isRunning)
        {
            ScheduleNext();
        }

        return true;
    }

    private bool AddInboxChip(SessionInboxItem item, ComposerPrompt prompt)
    {
        if (item.Delivery == SessionInboxDelivery.Steer && isRunning)
        {
            if (TryInterject(prompt, item.Kind, item.FromSessionId) is { } delivered)
            {
                var chip = new QueuedMessageViewModel(prompt, isInterjection: true, WithdrawQueued, delivered, workspace: WorkDir);
                BindInbox(chip, item.Id, item.Kind, item.FromSessionId);
                var front = queued.TakeWhile(static message => message.IsInterjection).Count();
                AddQueued(chip, front);
                return true;
            }

            // The running turn did not take the steer (it ended or cannot accept one): the fallback is a queued task, so
            // the persisted delivery follows the projection instead of claiming a steer that was never delivered.
            if (InboxStore is { } inbox)
            {
                QueueInboxWrite(
                    () => inbox.ChangeDeliveryAsync(SessionId, item.Id, SessionInboxDelivery.Queue, CancellationToken.None),
                    $"inbox item '{item.Id}' delivery could not be updated");
            }
        }

        queuePaused = false;
        var queuedChip = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
        BindInbox(queuedChip, item.Id, item.Kind, item.FromSessionId);
        AddQueued(queuedChip, queued.Count);
        if (!isRunning)
        {
            ScheduleNext();
        }

        return true;
    }

    private bool PromoteToInterjection(QueuedMessageViewModel message, string itemId, SessionInboxKind kind, string? fromSessionId)
    {
        var prompt = message.Prompt;
        if (TryInterject(prompt, kind, fromSessionId) is not { } delivered)
        {
            return false;
        }

        queued.Remove(message);
        inboxBindings.Remove(message);
        var chip = new QueuedMessageViewModel(prompt, isInterjection: true, WithdrawQueued, delivered, workspace: WorkDir);
        BindInbox(chip, itemId, kind, fromSessionId);
        var front = queued.TakeWhile(static item => item.IsInterjection).Count();
        AddQueued(chip, front);
        return true;
    }

    private Interjection? TryInterject(ComposerPrompt prompt, SessionInboxKind kind, string? fromSessionId)
    {
        if (runtime is not { } live)
        {
            return null;
        }

        if (kind == SessionInboxKind.Synthetic)
        {
            var blocks = PromptMentions.BuildUserContent(prompt.Text, prompt.Attachments, prompt.MentionBlocks);
            var message = new ChatMessage(MessageRole.User, blocks)
            {
                Kind = MessageKind.Synthetic,
                Source = prompt.SyntheticSource ?? SyntheticSources.Background,
                Description = prompt.SyntheticDescription,
            };
            return live.TryInterjectReply(message, fromSessionId);
        }

        return live.TryInterject(prompt.Text, prompt.Attachments, prompt.MentionBlocks);
    }

    /// <summary>Removes the projection chip of a cancelled inbox item (the row was deleted by the caller).</summary>
    internal bool CancelRemoteInboxItem(string itemId)
    {
        if (!inboxByItemId.TryGetValue(itemId, out var message))
        {
            return false;
        }

        if (message.Interjection is { } interjection)
        {
            runtime?.TryWithdraw(interjection);
        }

        queued.Remove(message);
        inboxBindings.Remove(message);
        inboxByItemId.Remove(itemId);
        NotifyWithdrawn(message);
        OnQueueChanged();
        return true;
    }

    /// <summary>Applies a pending item's delivery change (queue → steer promotes it into the running turn when possible).</summary>
    internal bool ChangeRemoteInboxDelivery(string itemId, SessionInboxDelivery delivery)
    {
        if (!inboxByItemId.TryGetValue(itemId, out var message))
        {
            // Not hydrated (closed session): the store row carries the new delivery; nothing live to move.
            return true;
        }

        var binding = inboxBindings.GetValueOrDefault(message);
        if (delivery == SessionInboxDelivery.Queue)
        {
            if (!message.IsInterjection)
            {
                return true;
            }

            if (message.Interjection is { } interjection && runtime?.TryWithdraw(interjection) != true)
            {
                return false;
            }

            var index = queued.IndexOf(message);
            queued.Remove(message);
            inboxBindings.Remove(message);
            var queuedMessage = new QueuedMessageViewModel(message.Prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            BindInbox(
                queuedMessage,
                itemId,
                binding?.Kind ?? (IsSyntheticPrompt(message.Prompt) ? SessionInboxKind.Synthetic : SessionInboxKind.User),
                binding?.FromSessionId);
            queued.Insert(Math.Clamp(index < 0 ? 0 : index, 0, queued.Count), queuedMessage);
            OnQueueChanged();
            return true;
        }

        if (message.IsInterjection || !isRunning)
        {
            return true;
        }

        return PromoteToInterjection(
            message,
            itemId,
            binding?.Kind ?? (IsSyntheticPrompt(message.Prompt) ? SessionInboxKind.Synthetic : SessionInboxKind.User),
            binding?.FromSessionId);
    }

    internal void ResumeRemoteQueue()
    {
        if (disposed || isReadOnlyView)
        {
            return;
        }

        queuePaused = false;
        OnQueueChanged();
        if (!isRunning)
        {
            ScheduleNext();
        }
    }

    internal void PauseRemoteQueue()
    {
        if (disposed || isReadOnlyView || queuePaused)
        {
            return;
        }

        queuePaused = true;
        OnQueueChanged();
    }

    // ---------------------------------------------------------------- stop / selection

    internal (bool Interrupted, int Subagents, int Background, bool Compaction) StopFromRemote(string? scope)
    {
        if (disposed || isReadOnlyView)
        {
            return (false, 0, 0, false);
        }

        var reason = SessionStrings.SubagentStoppedByUser;
        var hadTurn = HasActiveTurn || localCommandRunning;
        switch (scope)
        {
            case "turn":
            {
                var turnActive = HasActiveTurn;
                if (turnActive)
                {
                    CancelTurn();
                }

                return (turnActive, 0, 0, false);
            }
            case "compaction":
            {
                var was = IsCompacting;
                CancelCompaction();
                runtime?.CancelCompaction();
                return (false, 0, 0, was);
            }
            case "subagents":
            {
                var running = subAgents.Where(static agent => CountsAsRunning(agent)).Select(static agent => agent.AgentId).ToList();
                foreach (var agentId in running)
                {
                    StopSubAgent(agentId);
                }

                return (false, running.Count, 0, false);
            }
            case "background":
                return (false, 0, runtime?.StopBackgroundJobs(null, reason) ?? 0, false);
            default:
            {
                var subagents = subAgents.Count(static agent => CountsAsRunning(agent));
                var background = runtime?.StopBackgroundJobs(null, reason) ?? 0;
                var compaction = IsCompacting;
                Cancel(allowTakeBack: false);
                return (hadTurn, subagents, background, compaction);
            }
        }
    }

    /// <summary>Applies a remote model/agent switch to this open tab without a second persistence write.</summary>
    internal void ApplyRemoteSelection(ModelSettings? model, string? agentKind)
    {
        restoringComposer = true;
        try
        {
            if (model is { Model.Length: > 0 } selected)
            {
                Composer.Picker.Initialize(selected.Model, selected.ProviderId ?? Composer.ProviderId, selected.Thinking);
            }

            if (agentKind is not null)
            {
                var normalized = string.IsNullOrWhiteSpace(agentKind) ? null : agentKind;
                if (!string.Equals(Composer.ActiveAgentName, normalized, StringComparison.Ordinal))
                {
                    Composer.RestoreAgentKind(normalized);
                }
            }

            ApplyRootDefinition(Composer.CurrentDefinition(), Composer.SelectedModel);
            Info = Info with
            {
                Model = model ?? Info.Model,
                AgentKind = agentKind is null ? Info.AgentKind : string.IsNullOrWhiteSpace(agentKind) ? null : agentKind.Trim(),
            };
        }
        finally
        {
            restoringComposer = false;
        }
    }

    // ---------------------------------------------------------------- remote staged revert sync

    /// <summary>Opens the staged-rewind wait for a tab built after the API already staged a rewind.</summary>
    internal async Task AdoptStagedRevertAsync(CancellationToken ct)
    {
        if (disposed || isReadOnlyView || sessionReverts is not { } reverts || pendingRevert is not null)
        {
            return;
        }

        SessionRevertRecord? staged;
        try
        {
            staged = await BackgroundRead.RunAsync(token => reverts.GetStagedAsync(SessionId, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            AppLogs.Session.ZLogWarning($"staged rewind of '{SessionId}' could not be read: {exception.Message}");
            return;
        }

        if (staged is not null && !disposed && pendingRevert is null)
        {
            ApplyExternalRevertOnUi(staged.FromSeq);
        }
    }

    /// <summary>
    /// Adopts a rewind staged by the remote API into this tab's normal pending-rewind state: the tail hides, the source
    /// prompt returns to the composer with an Undo toast, and the next send commits it through the same guarded path.
    /// </summary>
    internal void ApplyExternalRevertOnUi(long fromSeq)
    {
        if (disposed || isReadOnlyView || pendingRevert is not null)
        {
            return;
        }

        var message = FindRemoteUserMessage(fromSeq);
        if (message is null)
        {
            return;
        }

        var removed = Transcript.TakeRoundsFrom(message);
        if (removed is null)
        {
            return;
        }

        var previousDraft = Draft;
        var previousAttachments = Composer.TakeAttachments();
        var previousMentions = Composer.TakePickedMentions(previousDraft);
        var previousQueuePaused = queuePaused;
        var previousQueued = queued.Where(static item => !item.IsInterjection).Select(static item => item.Prompt).ToList();
        ClearQueuedForRevert();
        Composer.ClearSlotSession();
        Draft = message.Text;
        Composer.RestoreAttachments(message.Attachments);
        Composer.RestoreMentionBlocks(message.Mentions, message.Text);
        var toastKey = "revert:" + SessionId + "#" + (++revertSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        pendingRevert = new PendingRevert(
            fromSeq,
            message.Round ?? 0,
            removed,
            previousDraft,
            previousAttachments,
            previousMentions,
            previousQueued,
            previousQueuePaused,
            toastKey,
            RemoteOwned: true);
        var staged = pendingRevert;
        notifications?.Notify(
            NotificationLevel.Success,
            SessionStrings.SessionMessageRevertedText(),
            default,
            toastKey,
            new NotificationAction(
                new LocText(SessionStrings.Keys.SessionMessageUndo),
                () => _ = UndoPendingRevertAsync(staged))
            {
                Persistent = true,
            });
        RefreshCanSend();
        PulseIdle();
        Transcript.RefreshUserActions();
    }

    internal void UndoExternalRevertOnUi()
    {
        if (disposed || pendingRevert is not { } revert)
        {
            return;
        }

        RestorePendingRevertState(revert, dismissToast: true);
    }

    internal void ApplyCommittedRevertOnUi(long fromSeq)
    {
        if (disposed)
        {
            return;
        }

        if (pendingRevert is { } revert && revert.FromSeq == fromSeq)
        {
            pendingRevert = null;
            notifications?.Dismiss(revert.ToastKey);
        }
        else if (!isReadOnlyView && FindRemoteUserMessage(fromSeq) is { } message)
        {
            _ = Transcript.TakeRoundsFrom(message);
        }

        if (runtime is not null)
        {
            if (!runtime.ReloadRootFromStore())
            {
                AppLogs.Session.ZLogWarning($"session '{SessionId}' context could not be reloaded after a remote revert commit");
            }
            else
            {
                rootRebuilt = true;
            }
        }

        Transcript.RefreshUserActions();
        // Clearing the staged rewind is a busy source going away; a remote commit can be the last thing holding the tab.
        PulseIdle();
    }

    private UserMessageViewModel? FindRemoteUserMessage(long seq) =>
        Transcript.Rounds.SelectMany(static round => round.Rows).OfType<UserMessageViewModel>().FirstOrDefault(message => message.Seq == seq);

    internal bool CancelSubAgentFromRemote(string agentIdOrChildId)
    {
        if (disposed || isReadOnlyView)
        {
            return false;
        }

        foreach (var agent in subAgents)
        {
            if (!string.Equals(agent.AgentId, agentIdOrChildId, StringComparison.Ordinal)
                && !string.Equals(agent.ChildSessionId, agentIdOrChildId, StringComparison.Ordinal))
            {
                continue;
            }

            StopSubAgent(agent.AgentId);
            return true;
        }

        return false;
    }

    internal BackgroundJobCancelOutcome CancelBackgroundJobFromRemote(string rootSessionId, string jobId) =>
        runtime?.CancelBackgroundJob(rootSessionId, jobId) ?? BackgroundJobCancelOutcome.Missing;
}
