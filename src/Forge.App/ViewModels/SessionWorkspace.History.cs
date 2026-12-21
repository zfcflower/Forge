using System.Globalization;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// A user bubble's hover actions: Copy, Fork from here and Undo / Revert to here. Fork creates a fresh session holding the
/// settled history strictly before the prompt and opens it with the prompt back in the composer. Rewind takes the prompt and
/// every later turn off the transcript, puts the prompt back into this session's composer and shows an Undo toast; sending a
/// new prompt commits the rewind to the store, while Undo restores the transcript, composer and queue.
/// </summary>
internal sealed partial class SessionWorkspaceViewModel
{
    private readonly ISessionHistoryStore? historyStore;
    private readonly ISessionCatalog? sessionCatalog;
    private readonly SessionRevertService? sessionReverts;
    private PendingRevert? pendingRevert;
    private bool forkInProgress;
    private bool revertInProgress;
    private bool revertSettling;
    private int revertSequence;

    /// <summary>
    /// Opens a freshly forked session with its draft restored. Installed by the shell; a standalone view leaves it null and
    /// the fork still exists in the store.
    /// </summary>
    internal Func<SessionInfo, ComposerPrompt?, Task>? OpenForkedSession { get; set; }

    /// <summary>A rewind is staged or being applied/undone: the shell treats the tab as busy.</summary>
    internal bool IsRewinding => revertInProgress || revertSettling || pendingRevert is not null;

    private sealed record PendingRevert(
        long FromSeq,
        int FromTurn,
        RemovedTranscriptRounds Removed,
        string PreviousDraft,
        IReadOnlyList<ContentBlock> PreviousAttachments,
        IReadOnlyList<PickedMention> PreviousMentions,
        IReadOnlyList<ComposerPrompt> PreviousQueued,
        bool PreviousQueuePaused,
        string ToastKey,
        bool RemoteOwned = false);

    private void WireUserActions()
    {
        Transcript.SupportsUserActions = true;
        Transcript.CanForkMessage = _ =>
            !disposed && !isReadOnlyView && !forkInProgress && runtime is not null
            && Info.ParentSessionId is null && historyStore is not null && sessionCatalog is not null;
        Transcript.CanRevertMessage = _ =>
            !disposed && !isReadOnlyView && !revertInProgress && !revertSettling && runtime is not null
            && Info.ParentSessionId is null && historyStore is not null && sessionReverts is not null;
        Transcript.ForkMessage = ForkFromMessageAsync;
        Transcript.RevertMessage = RevertToMessageAsync;
        Transcript.RefreshUserActions();
    }

    /// <summary>The title a fork gets: "Title (fork #1)", then "Title (fork #2)" and so on.</summary>
    internal static string ForkTitle(string? title)
    {
        var value = title?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            value = SessionStrings.SessionMessageUntitled;
        }

        const string marker = " (fork #";
        var at = value.LastIndexOf(marker, StringComparison.Ordinal);
        if (at >= 0 && value.EndsWith(')'))
        {
            var digits = value[(at + marker.Length)..^1];
            if (digits.Length > 0 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return string.Concat(
                    value.AsSpan(0, at),
                    marker,
                    (number + 1).ToString(CultureInfo.InvariantCulture),
                    ")");
            }
        }

        return value + " (fork #1)";
    }

    /// <summary>Puts a fork's prompt back into the new tab's composer, attachments and picked mentions included.</summary>
    internal void ApplyForkDraft(ComposerPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        Composer.ClearSlotSession();
        Draft = prompt.Text;
        Composer.RestoreAttachments(prompt.Attachments);
        Composer.RestoreMentionBlocks(prompt.MentionBlocks, prompt.Text);
    }

    private Task ForkFromMessageAsync(UserMessageViewModel message)
    {
        if (disposed || forkInProgress || isReadOnlyView || runtime is null || message.Seq <= 0)
        {
            return Task.CompletedTask;
        }

        if (historyStore is null || sessionCatalog is null
            || Info.ParentSessionId is not null || !Transcript.ContainsUserMessage(message))
        {
            return Task.CompletedTask;
        }

        return ForkSessionCoreAsync(
            message.Seq,
            new ComposerPrompt(message.Text, message.Attachments) { MentionBlocks = message.Mentions },
            $"fork from message {message.Seq}",
            CancellationToken.None);
    }

    /// <summary>
    /// Forks the full stored conversation into a new session (#7). Only an idle active root session qualifies: a running
    /// turn, compaction or a staged rewind would leave the copy disagreeing with the live state; pending inbox rows are
    /// not part of the stored history, so a paused restart queue does not block it.
    /// </summary>
    internal Task ForkFullHistoryAsync(CancellationToken ct)
    {
        if (disposed || forkInProgress || isReadOnlyView || runtime is null || Info.ParentSessionId is not null
            || Info.Status != SessionStatus.Active || HasActiveTurn || IsCompacting || IsRewinding)
        {
            return Task.CompletedTask;
        }

        if (historyStore is null || sessionCatalog is null)
        {
            return Task.CompletedTask;
        }

        return ForkSessionCoreAsync(long.MaxValue, draft: null, "full history fork", ct);
    }

    private async Task ForkSessionCoreAsync(long boundarySeq, ComposerPrompt? draft, string description, CancellationToken ct)
    {
        if (historyStore is not { } history || sessionCatalog is not { } catalog)
        {
            return;
        }

        forkInProgress = true;
        string? createdId = null;
        var opened = false;
        Transcript.RefreshUserActions();
        try
        {
            var model = Info.Model is { Model.Length: > 0 } stored ? stored : Composer.SelectedModel;
            var title = ForkTitle(Info.Title);
            var create = new SessionCreate(Info.WorkspacePath, title)
            {
                ProjectId = Info.ProjectId,
                WorktreePath = Info.WorktreePath,
                Branch = Info.Branch,
                WorkingDirectory = Info.WorkingDirectory,
                Model = model.Model is { Length: > 0 } ? model : null,
                AgentKind = Info.AgentKind ?? Composer.ActiveAgentName,
                ForkSessionId = SessionId,
                ForkBoundarySeq = boundarySeq,
            };
            var created = await BackgroundRead
                .RunAsync(token => catalog.CreateAsync(create, token), ct)
                .ConfigureAwait(true);
            createdId = created.Id;
            var copied = await BackgroundRead
                .RunAsync(token => history.CopyHistoryBeforeAsync(SessionId, created.Id, boundarySeq, token), ct)
                .ConfigureAwait(true);
            if (!copied)
            {
                throw new InvalidOperationException("The source or target session could not be found for the fork.");
            }

            var renamed = await BackgroundRead
                .RunAsync(token => catalog.RenameAsync(created.Id, title, token), ct)
                .ConfigureAwait(true);
            if (!renamed)
            {
                throw new InvalidOperationException("The fork session could not be named.");
            }

            var forked = created with { Title = title, TitleSource = SessionTitleSource.User };
            if (OpenForkedSession is { } open)
            {
                await open(forked, draft).ConfigureAwait(true);
            }

            opened = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!opened && createdId is not null)
            {
                await DiscardFailedForkAsync(catalog, createdId).ConfigureAwait(true);
            }

            if (exception is OperationCanceledException)
            {
                throw;
            }

            AppLogs.Fork.ZLogWarning($"{description} failed: {exception.Message}");
            notifications?.Notify(
                NotificationLevel.Error,
                SessionStrings.SessionMessageForkFailedTitleText(),
                LocText.Literal(exception.Message),
                "fork-failed:" + SessionId);
        }
        finally
        {
            forkInProgress = false;
            if (!disposed)
            {
                Transcript.RefreshUserActions();
            }
        }
    }

    private static async Task DiscardFailedForkAsync(ISessionCatalog catalog, string sessionId)
    {
        if (catalog is not ISessionLifecycleStore lifecycle)
        {
            return;
        }

        try
        {
            await lifecycle.SoftDeleteAsync([sessionId], CancellationToken.None).ConfigureAwait(false);
            await lifecycle.PurgeAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Fork.ZLogWarning($"failed fork {sessionId} could not be removed: {exception.Message}");
        }
    }

    private async Task RevertToMessageAsync(UserMessageViewModel message)
    {
        if (disposed || isReadOnlyView || revertInProgress || revertSettling || runtime is null || historyStore is null
            || sessionReverts is null || message.Seq <= 0)
        {
            return;
        }

        if (Info.ParentSessionId is not null || !Transcript.ContainsUserMessage(message))
        {
            return;
        }

        revertInProgress = true;
        revertSettling = true;
        RefreshCanSend();
        PulseIdle();
        Transcript.RefreshUserActions();
        try
        {
            if (pendingRevert is not null)
            {
                await RestorePendingRevertAsync(dismissToast: true).ConfigureAwait(true);
                if (!Transcript.ContainsUserMessage(message))
                {
                    return;
                }
            }

            var previousQueuePaused = queuePaused;
            // Interjection chips may already have reached the restored round; only real waiting messages are carried here,
            // and the turn's own unwind adds the interjections it never delivered back to the queue afterwards.
            var previousQueued = queued
                .Where(static item => !item.IsInterjection)
                .Select(static item => item.Prompt)
                .ToList();
            ClearQueuedForRevert();
            // Stop this session's whole running family before taking its rows off the transcript. Keep its queue paused
            // until an unwinding turn's leftover interjections are collected so nothing starts behind the rewind.
            queuePaused = true;
            CancelAutoResume();
            Cancel(allowTakeBack: false);
            if (HasActiveTurn)
            {
                await WaitForTurnIdleAsync().ConfigureAwait(true);
                if (disposed)
                {
                    return;
                }

                previousQueued.AddRange(queued.Select(static item => item.Prompt));
                ClearQueuedForRevert();
            }

            queuePaused = false;

            try
            {
                await BackgroundRead.RunAsync(
                        token => sessionReverts.StageAsync(SessionId, message.Seq, message.Round ?? 0, token),
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The worktree was put back (or never changed) and the write-ahead row cleared: return the waiting messages.
                RestoreQueuedForRevert(previousQueued, previousQueuePaused);
                throw;
            }

            if (disposed)
            {
                await BackgroundRead.RunAsync(token => sessionReverts.UndoAsync(SessionId, token), CancellationToken.None)
                    .ConfigureAwait(true);
                return;
            }

            var previousDraft = Draft;
            var previousAttachments = Composer.TakeAttachments();
            var previousMentions = Composer.TakePickedMentions(previousDraft);
            var removed = Transcript.TakeRoundsFrom(message);
            if (removed is null)
            {
                try
                {
                    await BackgroundRead.RunAsync(token => sessionReverts.UndoAsync(SessionId, token), CancellationToken.None)
                        .ConfigureAwait(true);
                }
                finally
                {
                    Composer.ClearSlotSession();
                    Draft = previousDraft;
                    Composer.RestoreAttachments(previousAttachments);
                    Composer.RestorePickedMentions(previousMentions, previousDraft);
                    RestoreQueuedForRevert(previousQueued, previousQueuePaused);
                }

                return;
            }

            Composer.ClearSlotSession();
            Draft = message.Text;
            Composer.RestoreAttachments(message.Attachments);
            Composer.RestoreMentionBlocks(message.Mentions, message.Text);
            var toastKey = "revert:" + SessionId + "#" + (++revertSequence).ToString(CultureInfo.InvariantCulture);
            pendingRevert = new PendingRevert(
                message.Seq,
                message.Round ?? 0,
                removed,
                previousDraft,
                previousAttachments,
                previousMentions,
                previousQueued,
                previousQueuePaused,
                toastKey);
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
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"rewind to message {message.Seq} failed: {exception.Message}");
            notifications?.Notify(
                NotificationLevel.Error,
                SessionStrings.SessionMessageRevertFailedTitleText(),
                LocText.Literal(exception.Message),
                "revert-failed:" + SessionId);
        }
        finally
        {
            revertInProgress = false;
            revertSettling = false;
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                Transcript.RefreshUserActions();
            }
        }
    }

    private async Task UndoPendingRevertAsync(PendingRevert? expected = null)
    {
        if (disposed || pendingRevert is not { } revert || (expected is not null && !ReferenceEquals(revert, expected))
            || revertInProgress || revertSettling)
        {
            return;
        }

        revertInProgress = true;
        revertSettling = true;
        RefreshCanSend();
        PulseIdle();
        try
        {
            await RestorePendingRevertAsync(dismissToast: true, revert).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"undo rewind failed: {exception.Message}");
            notifications?.Notify(
                NotificationLevel.Error,
                SessionStrings.SessionMessageRevertFailedTitleText(),
                LocText.Literal(exception.Message),
                "revert-undo-failed:" + SessionId);
        }
        finally
        {
            revertInProgress = false;
            revertSettling = false;
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                Transcript.RefreshUserActions();
            }
        }
    }

    private async Task RestorePendingRevertAsync(bool dismissToast, PendingRevert? expected = null)
    {
        if (pendingRevert is not { } revert || (expected is not null && !ReferenceEquals(revert, expected)))
        {
            return;
        }

        if (sessionReverts is null)
        {
            throw new InvalidOperationException("The staged rewind store is not available.");
        }

        await BackgroundRead.RunAsync(token => sessionReverts.UndoAsync(SessionId, token), CancellationToken.None)
            .ConfigureAwait(true);
        if (disposed || !ReferenceEquals(pendingRevert, revert))
        {
            return;
        }

        RestorePendingRevertState(revert, dismissToast);
    }

    /// <summary>
    /// Closing the tab discards a locally staged rewind (its store tail was never deleted): put the files it restored back
    /// and clear the write-ahead row so the worktree matches the conversation that stays in the store. A rewind staged by
    /// the remote API belongs to that caller, so closing the desktop tab leaves the staged row and files in place.
    /// </summary>
    private void RollbackPendingRevertFiles()
    {
        if (revertSettling || pendingRevert is not { } pending)
        {
            return;
        }

        revertSettling = true;
        pendingRevert = null;
        try
        {
            if (pending.RemoteOwned)
            {
                notifications?.Dismiss(pending.ToastKey);
                return;
            }

            if (sessionReverts is null)
            {
                return;
            }

            sessionReverts.UndoAsync(SessionId, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"closing the tab could not put back reverted files: {exception.Message}");
        }
        finally
        {
            revertSettling = false;
        }
    }

    private void RestorePendingRevertState(PendingRevert revert, bool dismissToast)
    {
        pendingRevert = null;
        if (dismissToast)
        {
            notifications?.Dismiss(revert.ToastKey);
        }

        // The composer currently holds the rewound prompt; hand the pre-rewind draft back instead.
        Composer.TakeAttachments();
        Composer.ClearPickedMentions();
        Composer.ClearSlotSession();
        Draft = string.Empty;
        Transcript.RestoreRounds(revert.Removed);
        Draft = revert.PreviousDraft;
        Composer.RestoreAttachments(revert.PreviousAttachments);
        Composer.RestorePickedMentions(revert.PreviousMentions, revert.PreviousDraft);
        RestoreQueuedForRevert(revert.PreviousQueued, revert.PreviousQueuePaused);
        Transcript.RefreshUserActions();
    }

    private void RestoreQueuedForRevert(IReadOnlyList<ComposerPrompt> prompts, bool paused)
    {
        queued.Clear();
        reviewWithdrawn.Clear();
        foreach (var prompt in prompts)
        {
            var message = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            queued.Add(message);
            TrackNewInboxMessage(message, prompt, SessionInboxDelivery.Queue);
        }

        queuePaused = paused;
        OnQueueChanged();
    }

    private async Task CommitPendingRevertAsync()
    {
        if (pendingRevert is not { } revert)
        {
            return;
        }

        if (revertSettling)
        {
            throw new InvalidOperationException("The staged rewind is already being settled.");
        }

        revertSettling = true;
        try
        {
            await FlushInboxAsync().ConfigureAwait(true);
            if (sessionReverts is { } reverts)
            {
                var deleted = await BackgroundRead
                    .RunAsync(token => reverts.CommitAsync(SessionId, token), CancellationToken.None)
                    .ConfigureAwait(true);
                if (!deleted)
                {
                    throw new InvalidOperationException("The session no longer exists in the store.");
                }
            }

            if (runtime is not null)
            {
                if (!runtime.ReloadRootFromStore())
                {
                    throw new InvalidOperationException("The session context could not be reloaded after the rewind.");
                }

                rootRebuilt = true;
            }

            pendingRevert = null;
            notifications?.Dismiss(revert.ToastKey);
        }
        finally
        {
            revertSettling = false;
        }
    }

    private void ClearQueuedForRevert()
    {
        if (queued.Count == 0)
        {
            return;
        }

        foreach (var message in queued)
        {
            RemoveInboxForWithdrawn(message);
        }

        queued.Clear();
        reviewWithdrawn.Clear();
        OnQueueChanged();
    }
}
