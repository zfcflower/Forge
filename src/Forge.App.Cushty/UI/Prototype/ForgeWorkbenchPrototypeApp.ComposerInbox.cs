using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.Logging;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly Lock _composerInboxGate = new();
    private Task _composerInboxWrites = Task.CompletedTask;
    private readonly HashSet<string> _composerInboxRemovedWhileHydrating = new(StringComparer.Ordinal);
    private int _composerInboxHydrations;

    /// <summary>
    /// Persists a queued or interjected prompt into <c>session_inbox</c> so a pending queue survives an app restart.
    /// The row is bound to <see cref="ComposerQueueEntry.InboxItemId"/> and removed once the prompt runs or is withdrawn.
    /// </summary>
    private void PersistComposerQueueInbox(ComposerQueueEntry entry, SessionInboxDelivery delivery)
    {
        if (_backend is null || entry.InboxItemId is not null)
        {
            return;
        }

        var sessionId = entry.InboxSessionId ?? _activeLiveSession?.Id ?? _composerDraftSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        entry.InboxSessionId = sessionId;
        var id = Guid.NewGuid().ToString("n");
        entry.InboxItemId = id;
        var synthetic = entry.SyntheticSource is not null || entry.Receipt;
        var item = new SessionInboxItem(
            id,
            sessionId,
            synthetic ? SessionInboxKind.Synthetic : SessionInboxKind.User,
            delivery,
            entry.Text,
            entry.Attachments.Count > 0 ? entry.Attachments : null,
            synthetic ? entry.SyntheticSource ?? SyntheticSources.Background : null,
            synthetic ? entry.SyntheticDescription : null,
            entry.Receipt,
            EnqueuedAt: DateTimeOffset.UtcNow)
        {
            Mentions = entry.MentionBlocks.Count > 0 ? entry.MentionBlocks : null,
        };
        var backend = _backend;
        QueueComposerInboxWrite(
            () => backend.EnqueueInboxAsync(item, CancellationToken.None),
            $"inbox item '{id}' could not be persisted");
    }

    private void RemoveComposerQueueInbox(ComposerQueueEntry entry)
    {
        var id = entry.InboxItemId;
        entry.InboxItemId = null;
        if (id is null || _backend is not { } backend)
        {
            return;
        }

        lock (_composerInboxGate)
        {
            if (_composerInboxHydrations > 0)
            {
                _composerInboxRemovedWhileHydrating.Add(id);
            }
        }

        QueueComposerInboxWrite(
            () => backend.RemoveInboxAsync(id, CancellationToken.None),
            $"inbox item '{id}' could not be removed");
    }

    private void ChangeComposerQueueInboxDelivery(ComposerQueueEntry entry, SessionInboxDelivery delivery)
    {
        var id = entry.InboxItemId;
        var sessionId = entry.InboxSessionId ?? _activeLiveSession?.Id ?? _composerDraftSessionId;
        if (id is null || string.IsNullOrWhiteSpace(sessionId) || _backend is not { } backend)
        {
            return;
        }

        QueueComposerInboxWrite(
            () => backend.ChangeInboxDeliveryAsync(sessionId, id, delivery, CancellationToken.None),
            $"inbox item '{id}' delivery could not be updated");
    }

    private void QueueComposerInboxWrite(Func<Task> write, string failure)
    {
        lock (_composerInboxGate)
        {
            _composerInboxWrites = RunComposerInboxWriteAsync(_composerInboxWrites, write, failure);
        }
    }

    private static async Task RunComposerInboxWriteAsync(Task previous, Func<Task> write, string failure)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("composer", $"{failure}: {exception.Message}", exception);
        }
    }

    private Task CurrentComposerInboxWrites()
    {
        lock (_composerInboxGate)
        {
            return _composerInboxWrites;
        }
    }

    private async Task FlushComposerInboxWritesAsync()
    {
        try
        {
            await CurrentComposerInboxWrites().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("composer", $"pending inbox writes did not finish before shutdown: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Reloads persisted pending inputs of a freshly opened session as a paused queue: pending rows come back when the
    /// session is reopened but never start running on their own.
    /// </summary>
    private async Task HydrateComposerInboxAsync(string sessionId)
    {
        if (_backend is not { } backend || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_composerInboxGate)
        {
            _composerInboxHydrations++;
        }

        try
        {
            await CurrentComposerInboxWrites().ConfigureAwait(false);
            var items = await backend.LoadInboxAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (items.Count == 0)
            {
                EndComposerInboxHydration();
                return;
            }

            EnqueueUiUpdate(() =>
            {
                try
                {
                    if (_composerDisposed ||
                        !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) ||
                        !string.Equals(_composerHydratedSessionId, sessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var known = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < _composerQueue.Count; i++)
                    {
                        if (_composerQueue[i].InboxItemId is { Length: > 0 } existing)
                        {
                            known.Add(existing);
                        }
                    }

                    var removed = new HashSet<string>(StringComparer.Ordinal);
                    lock (_composerInboxGate)
                    {
                        foreach (var id in _composerInboxRemovedWhileHydrating)
                        {
                            removed.Add(id);
                        }
                    }

                    var added = false;
                    for (var i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        if (removed.Contains(item.Id) || !known.Add(item.Id))
                        {
                            continue;
                        }

                        var entry = CreateComposerQueueEntry(PromptFromInboxItem(item), [], isInterjection: false, handle: null);
                        entry.InboxItemId = item.Id;
                        entry.InboxSessionId = item.SessionId;
                        _composerQueue.Add(entry);
                        added = true;
                    }

                    if (added)
                    {
                        _composerQueuePaused = 1;
                        RebuildComposerQueueChips();
                        Invalidate();
                    }
                }
                finally
                {
                    EndComposerInboxHydration();
                }
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EndComposerInboxHydration();
            ForgeLog.Warn("composer", $"pending inbox of '{sessionId}' could not be read: {exception.Message}", exception);
        }
    }

    private void EndComposerInboxHydration()
    {
        lock (_composerInboxGate)
        {
            if (--_composerInboxHydrations <= 0)
            {
                _composerInboxHydrations = 0;
                _composerInboxRemovedWhileHydrating.Clear();
            }
        }
    }

    /// <summary>
    /// Turns one persisted prompt back into a composer prompt, re-expanding a command or skill invocation recorded as
    /// raw text so a queued <c>/skill args</c> arrives as the same skill message after a restart.
    /// </summary>
    private ComposerPromptState PromptFromInboxItem(SessionInboxItem item)
    {
        if (item.Kind == SessionInboxKind.Synthetic)
        {
            return new ComposerPromptState(
                item.Text,
                item.Attachments ?? [],
                item.Mentions ?? [],
                ForgeOrchestrationChoice.Auto,
                null,
                null,
                null,
                null,
                item.SyntheticSource ?? SyntheticSources.Background,
                item.SyntheticDescription,
                item.Receipt);
        }

        var text = item.Text;
        var mentions = item.Mentions ?? [];
        ComposerSkillInvocation? skill = null;
        if (item.Attachments is not { Count: > 0 } && text.StartsWith('/'))
        {
            skill = MatchComposerSkillInvocation(text);
            if (skill is null)
            {
                text = ExpandComposerCommand(text);
            }
        }

        return new ComposerPromptState(
            text,
            item.Attachments ?? [],
            mentions,
            ForgeOrchestrationChoice.Auto,
            skill?.Name,
            skill?.Body,
            skill?.Arguments,
            skill?.DisplayText,
            null,
            null,
            item.Receipt);
    }

    internal void ForgetComposerSessionStateForTest(string sessionId)
    {
        RemoveCachedComposerSessionState(sessionId);
        if (string.Equals(_composerHydratedSessionId, sessionId, StringComparison.Ordinal) &&
            !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
        {
            _composerHydratedSessionId = null;
        }
    }

    internal bool ComposerQueuePausedForTest => _composerQueuePaused != 0;

    internal Task FlushComposerInboxWritesForTestAsync() => CurrentComposerInboxWrites();

    internal string ComposerFirstQueuedTextForTest => _composerQueue.Count > 0 ? _composerQueue[0].Text : string.Empty;

    internal string? ComposerFirstQueuedSyntheticSourceForTest =>
        _composerQueue.Count > 0 ? _composerQueue[0].SyntheticSource : null;

    internal async Task SeedInboxItemForTestAsync(SessionInboxItem item)
    {
        if (_backend is not null)
        {
            await _backend.EnqueueInboxAsync(item, CancellationToken.None).ConfigureAwait(true);
        }
    }

    internal void ClearComposerQueueForTest()
    {
        ClearComposerQueueWithWithdrawals();
        _composerQueuePaused = 0;
        RebuildComposerQueueChips();
    }

    internal void WithdrawComposerQueueForTest(int index) => WithdrawComposerQueuedCore(index);
}
