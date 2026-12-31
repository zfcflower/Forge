using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private sealed record ComposerSkillInvocation(string Name, string Body, string Arguments, string DisplayText);

    private sealed record ComposerDraftWrite(
        string Key,
        string Text,
        IReadOnlyList<ContentBlock> Attachments,
        IReadOnlyList<ForgePickedMention> Mentions);

    private sealed record RestoredComposerDraft(
        string Text,
        IReadOnlyList<ContentBlock> Attachments,
        IReadOnlyList<ForgePickedMention> Mentions,
        IReadOnlyList<ForgeDecodedThumbnail?> Thumbnails);

    private ComposerPromptState? _composerRedirectPrompt;
    private bool _revertCommitStarting;
    private bool _composerLocalCommandRunning;
    private CancellationTokenSource? _composerLocalCommandCancellation;
    private int _composerDraftSaveGeneration;
    private bool _composerRestoringDraft;
    private string _composerDraftSessionId = string.Empty;
    private readonly Lock _composerDraftGate = new();
    private readonly List<(string Key, long DueAt, ComposerDraftWrite Work)> _composerDraftPending = [];
    private readonly SemaphoreSlim _composerDraftWake = new(0, 1);
    private Task? _composerDraftWriterTask;
    private bool _composerDisposed;

    // ─── Draft composition ────────────────────────────────────────────────

    private bool ComposerHasDraft =>
        !string.IsNullOrWhiteSpace(_composerEditor.Value) || HasMaterializableComposerAttachments();

    private bool HasMaterializableComposerAttachments()
    {
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].Block is not null)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryStripComposerPickedAgentToken()
    {
        if (_composerPickedAgentToken is not { } token)
        {
            return false;
        }

        var current = _composerEditor.Value;
        _composerPickedAgentToken = null;
        if (token.End > current.Length || !string.Equals(current[token.Start..token.End], token.Text, StringComparison.Ordinal))
        {
            return false;
        }

        ClearComposerSlotSession();
        var remaining = current[..token.Start] + current[token.End..];
        if (string.IsNullOrWhiteSpace(remaining))
        {
            ClearComposerDraftCompletely();
            return true;
        }

        SetComposerEditorText(remaining, remaining.Length, remaining.Length);
        return false;
    }

    private void ClearComposerDraftCompletely()
    {
        _composerPickedMentions.Clear();
        _composerPickedAgentToken = null;
        ClearComposerSlotSession();
        if (!_composerEditor.Text.IsEmpty)
        {
            _composerEditor.SetText(string.Empty);
        }

        ResetComposerInputTracking();
        CloseComposerSuggestionPopup(clearEntries: true);
        ScheduleComposerDraftSave();
    }

    private void ClearComposerDraftAttachments()
    {
        if (_attachments.Count > 0)
        {
            for (var i = 0; i < _attachments.Count; i++)
            {
                _attachments[i].Thumbnail?.Dispose();
            }

            _attachments.Clear();
        }

        _attachmentError = null;
        for (var j = imageIndex; j < imageViews.Count; j++)
        {
            imageViews[j].Thumbnail?.Dispose();
        }

        RefreshComposerAttachmentGate();
    }

    private bool ComposerOperationInProgress()
    {
        if (!IsRevertNavigationBlocked && !_forkOperationRunning)
        {
            return false;
        }

        _statusMessage = Loc.Instance[IsRevertNavigationBlocked
            ? "session.message.revertInProgress"
            : "session.localCommandBusy"];
        return true;
    }

    private bool TryHandleComposerLocalCommand()
    {
        if (_attachments.Count > 0)
        {
            return false;
        }

        if (ComposerOperationInProgress())
        {
            return true;
        }

        var raw = _composerEditor.Value.Trim();
        if (!ForgeComposerMentionsAndTokens.TryReadCommand(raw, out var name, out var argument))
        {
            return false;
        }

        var isShell = string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase);
        var isCd = string.Equals(name, "cd", StringComparison.OrdinalIgnoreCase);
        if (!isShell && !isCd)
        {
            return false;
        }

        if (_pendingRevert is not null)
        {
            _statusMessage = Loc.Instance["session.message.pendingRevert"];
            return true;
        }

        if (_activeLiveSession is null)
        {
            return false;
        }

        if (_isRunning
            || _composerCompacting
            || _composerLocalCommandRunning
            || (_backend?.HasLiveSubAgents(_activeLiveSession.Id) ?? false))
        {
            _statusMessage = Loc.Instance["session.localCommandBusy"];
            return true;
        }

        if (argument.Length == 0)
        {
            _statusMessage = Loc.Instance["session.localCommandMissingArgument"];
            return true;
        }

        ClearComposerDraftCompletely();
        _composerQueuePaused = 0;
        _composerLocalCommandRunning = true;
        var cancellation = new CancellationTokenSource();
        _composerLocalCommandCancellation = cancellation;
        _statusMessage = isShell ? "正在运行 Shell 命令…" : "正在切换工作目录…";
        _ = RunComposerLocalCommandAsync(isShell, argument, cancellation);
        return true;
    }

    private async Task RunComposerLocalCommandAsync(bool isShell, string argument, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        var session = _activeLiveSession;
        if (_backend is null || session is null)
        {
            _composerLocalCommandRunning = false;
            if (ReferenceEquals(_composerLocalCommandCancellation, cancellation))
            {
                _composerLocalCommandCancellation = null;
            }

            cancellation.Dispose();
            if (session is not null)
            {
                SignalSessionIdle(session.Id);
            }

            return;
        }

        var sessionId = session.Id;
        try
        {
            if (isShell)
            {
                var result = await _backend.RunUserShellCommandAsync(session, argument, ct).ConfigureAwait(true);
                if (_composerDisposed ||
                    !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    return;
                }

                var compact = CompactComposerText(result.Output, 600);
                _statusMessage = "Shell：\n" + compact;
                AddComposerNoticeRow("Shell：" + argument + "\n" + compact, result.IsError);
            }
            else
            {
                var resolved = await _backend.MoveSessionWorkingDirectoryAsync(session, argument, ct).ConfigureAwait(true);
                if (_composerDisposed)
                {
                    return;
                }

                var stored = WorkspacePath.SamePath(resolved, session.WorkspacePath) ? null : resolved;
                UpdateLiveSessionRecord(session with { WorkingDirectory = stored });
                if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    return;
                }

                _composerTemplates = null;
                _composerFilesWorkspace = null;
                _composerWorkspaceFiles = [];
                _composerWorkspaceDirectories = [];
                _composerFilesLoaded = false;
                ClearComposerSlotSession();
                CloseComposerSuggestionPopup(clearEntries: true);
                _suggestionToken = ForgeComposerToken.None;
                _suggestionDismissed = ForgeComposerToken.None;
                RefreshOrchestrationAndResources(resolved);
                _statusMessage = "工作目录已切换到 " + resolved;
                AddComposerNoticeRow("工作目录已切换到 " + resolved, false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_composerDisposed &&
                string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
            {
                _statusMessage = Loc.Instance["settings.mcp.row.stopped"];
                AddComposerNoticeRow(Loc.Instance["settings.mcp.row.stopped"], false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("composer", "local command failed: " + ex.Message, ex);
            if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
            {
                _statusMessage = ex.Message;
                AddComposerNoticeRow(ex.Message, true);
            }
        }
        finally
        {
            if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
            {
                _composerLocalCommandRunning = false;
                if (ReferenceEquals(_composerLocalCommandCancellation, cancellation))
                {
                    _composerLocalCommandCancellation = null;
                }
            }
            else if (_composerSessionStates.TryGetValue(sessionId, out var cached) &&
                     ReferenceEquals(cached.LocalCommandCancellation, cancellation))
            {
                cached.LocalCommandRunning = false;
                cached.LocalCommandCancellation = null;
            }

            cancellation.Dispose();
            SignalSessionIdle(sessionId);
            if (!_composerDisposed)
            {
                if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    ScheduleComposerNextPromptIfIdle();
                }
                else
                {
                    TryDispatchBackgroundQueuedPrompt(sessionId);
                }
            }
        }
    }

    private bool CancelComposerAuxiliaryActivities()
    {
        var cancelled = false;
        if (_composerLocalCommandCancellation is { } local)
        {
            TryCancel(local);
            cancelled = true;
        }

        if (_composerCompactionCancellation is { } compaction)
        {
            TryCancel(compaction);
            cancelled = true;
        }

        return cancelled;

        static void TryCancel(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The operation settled before this Stop reached its token.
            }
        }
    }

    private void AddComposerNoticeRow(string text, bool isError)
    {
        _transcriptItems.Add(new ForgeTranscriptItem
        {
            Id = "composer_notice_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.Notice,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Text = text,
            IsError = isError,
        });
        _transcriptRows.Add(1);
        ScrollToRow(TranscriptListId, _transcriptItems.Count - 1);
        RefreshTelemetryText();
    }

    private ComposerSkillInvocation? MatchComposerSkillInvocation(string text)
    {
        if (!ForgeComposerMentionsAndTokens.TryReadCommand(text, out var name, out var arguments))
        {
            return null;
        }

        var templates = ResolveComposerTemplates();
        var hiddenNames = new HashSet<string>(StringComparer.Ordinal) { "compact", "cd", "shell", "main" };
        for (var i = 0; i < templates.Commands.Count; i++)
        {
            hiddenNames.Add(templates.Commands[i].Name);
        }

        for (var i = 0; i < templates.Agents.Count; i++)
        {
            hiddenNames.Add(templates.Agents[i].Name);
        }

        ForgeDiscoveredSkill? skill = null;
        for (var i = 0; i < _discoveredSkills.Count; i++)
        {
            var candidate = _discoveredSkills[i];
            if (hiddenNames.Contains(candidate.Name))
            {
                continue;
            }

            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                skill = candidate;
                break;
            }
        }

        if (skill is null || string.IsNullOrWhiteSpace(skill.FilePath))
        {
            return null;
        }

        string body;
        try
        {
            body = File.ReadAllText(skill.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("composer", $"skill '{skill.Name}' could not be read; sending as ordinary text: {ex.Message}", ex);
            return null;
        }

        return new ComposerSkillInvocation(skill.Name, body, arguments, text.Trim());
    }

    private string ExpandComposerCommand(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return ResolveComposerTemplates().TryExpandCommand(text, out var expanded) ? expanded : text;
    }

    private IReadOnlyList<ContentBlock> TakeComposerAttachments(bool keepThumbnails)
    {
        _composerDraftRestoreVersion++;
        if (_attachments.Count == 0)
        {
            return [];
        }

        var images = new List<ContentBlock>(_attachments.Count);
        var files = new List<ContentBlock>(_attachments.Count);
        for (var i = 0; i < _attachments.Count; i++)
        {
            var att = _attachments[i];
            if (att.Block is null)
            {
                continue;
            }

            if (att.IsImage)
            {
                images.Add(att.Block);
            }
            else
            {
                files.Add(att.Block);
            }
        }

        var taken = new ContentBlock[images.Count + files.Count];
        images.CopyTo(taken, 0);
        files.CopyTo(taken, images.Count);
        if (!keepThumbnails)
        {
            for (var i = 0; i < _attachments.Count; i++)
            {
                _attachments[i].Thumbnail?.Dispose();
            }
        }

        _attachments.Clear();
        _attachmentError = null;
        for (var j = imageIndex; j < imageViews.Count; j++)
        {
            imageViews[j].Thumbnail?.Dispose();
        }

        RefreshComposerAttachmentGate();
        return taken;
    }

    private ComposerPromptState? TakeComposerDraft()
    {
        var raw = _composerEditor.Value;
        var hasAttachments = HasMaterializableComposerAttachments();
        if (string.IsNullOrWhiteSpace(raw) && !hasAttachments)
        {
            return null;
        }

        var finalized = FinalizeComposerSlotText(raw);
        var text = finalized.Trim();
        var skill = hasAttachments ? null : MatchComposerSkillInvocation(text);
        var expanded = skill is null ? ExpandComposerCommand(text) : text;
        if (string.IsNullOrWhiteSpace(expanded) && !hasAttachments)
        {
            return null;
        }

        var mentionBlocks = TryTakeComposerMentionBlocks(raw, expanded);
        if (mentionBlocks is null)
        {
            return null;
        }

        var orchestration = ConsumeSelectedOrchestrationChoice();
        var attachments = TakeComposerAttachments(keepThumbnails: false);
        EndComposerSlotSession(finalized);
        ClearComposerEditorAfterTake();
        var displayText = skill?.DisplayText ?? text;
        return new ComposerPromptState(
            expanded,
            attachments,
            mentionBlocks,
            orchestration,
            skill?.Name,
            skill?.Body,
            skill?.Arguments,
            skill is null ? null : displayText);
    }

    private ComposerPromptState? TakeComposerDraftWithViews(List<ForgeComposerAttachment> views)
    {
        var raw = _composerEditor.Value;
        var hasAttachments = HasMaterializableComposerAttachments();
        if (string.IsNullOrWhiteSpace(raw) && !hasAttachments)
        {
            return null;
        }

        var finalized = FinalizeComposerSlotText(raw);
        var text = finalized.Trim();
        var skill = hasAttachments ? null : MatchComposerSkillInvocation(text);
        var expanded = skill is null ? ExpandComposerCommand(text) : text;
        if (string.IsNullOrWhiteSpace(expanded) && !hasAttachments)
        {
            return null;
        }

        var mentionBlocks = TryTakeComposerMentionBlocks(raw, expanded);
        if (mentionBlocks is null)
        {
            return null;
        }

        var orchestration = ConsumeSelectedOrchestrationChoice();
        var orderedViews = new List<ForgeComposerAttachment>(_attachments.Count);
        var blocks = new List<ContentBlock>(_attachments.Count);
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].IsImage && _attachments[i].Block is not null)
            {
                orderedViews.Add(_attachments[i] with { Id = _attachments[i].Id });
                blocks.Add(_attachments[i].Block!);
            }
        }

        for (var i = 0; i < _attachments.Count; i++)
        {
            if (!_attachments[i].IsImage && _attachments[i].Block is not null)
            {
                orderedViews.Add(_attachments[i] with { Id = _attachments[i].Id });
                blocks.Add(_attachments[i].Block!);
            }
        }

        views.AddRange(orderedViews);
        _attachments.Clear();
        _attachmentError = null;
        for (var j = imageIndex; j < imageViews.Count; j++)
        {
            imageViews[j].Thumbnail?.Dispose();
        }

        RefreshComposerAttachmentGate();
        EndComposerSlotSession(finalized);
        ClearComposerEditorAfterTake();
        var displayText = skill?.DisplayText ?? text;
        return new ComposerPromptState(
            expanded,
            blocks,
            mentionBlocks,
            orchestration,
            skill?.Name,
            skill?.Body,
            skill?.Arguments,
            skill is null ? null : displayText);
    }

    private void ClearComposerEditorAfterTake()
    {
        if (!_composerEditor.Text.IsEmpty)
        {
            _composerEditor.SetText(string.Empty);
        }

        _composerPickedMentions.Clear();
        _composerPickedAgentToken = null;
        _lastComposerText = string.Empty;
        _lastComposerCaret = 0;
        _suggestionToken = ForgeComposerToken.None;
        _suggestionDismissed = ForgeComposerToken.None;
        _selectedSuggestionIndex = -1;
        if (_composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            _composerPopup = ForgeComposerPopupKind.None;
        }

        _composerSuggestionEntries.Clear();
        _composerSuggestionModels.Clear();
        ScheduleComposerDraftSave();
    }

    private bool ComposerAttachmentsBlockSend()
    {
        if (_blockedAttachmentKinds == ModelInputs.None)
        {
            return false;
        }

        _statusMessage = ComposerBlockedHint() ?? "当前模型或提供商不接受已添加的附件，移除后才能发送";
        return true;
    }

    private void ComposerSendCore()
    {
        if (ComposerOperationInProgress())
        {
            return;
        }

        if (_composerLocalCommandRunning || (_composerCompacting && !_isRunning))
        {
            return;
        }

        if (_isRunning)
        {
            if (TrySupersedeActiveQuestion())
            {
                ComposerQueueSendCore();
                return;
            }

            ComposerInterjectCore();
            return;
        }

        if (ComposerAttachmentsBlockSend())
        {
            return;
        }

        if (SidebarComposerWorkspaceBlock(out var workspaceBlock))
        {
            _statusMessage = workspaceBlock;
            return;
        }

        if (TryHandleUndoRevertCommand(_composerEditor.Value.Trim()))
        {
            ClearComposerDraftCompletely();
            return;
        }

        if (TryStripComposerPickedAgentToken() || TryHandleComposerLocalCommand())
        {
            return;
        }

        if (!ComposerHasModel())
        {
            OpenOrFocusSettingsWindow("provider");
            _statusMessage = Loc.Instance["backend.providerConfig.noModels"];
            return;
        }

        var draftText = _composerEditor.Value.Trim();
        if (string.Equals(draftText, "/compact", StringComparison.OrdinalIgnoreCase) && _attachments.Count == 0)
        {
            ClearComposerDraftCompletely();
            _composerQueuePaused = 0;
            ComposerCompactContextCore();
            return;
        }

        if (TryHandlePrototypeComposerCommand(draftText))
        {
            return;
        }

        _composerQueuePaused = 0;
        var prompt = TakeComposerDraft();
        if (prompt is null)
        {
            if (!ComposerHasDraft && TryDequeueFirstComposerPrompt(out var queued))
            {
                StartComposerPrompt(queued);
            }

            return;
        }

        StartComposerPrompt(prompt);
    }

    private bool TryHandlePrototypeComposerCommand(string content)
    {
        if (content.Length == 0)
        {
            return false;
        }

        var isBench = string.Equals(content, "/bench", StringComparison.OrdinalIgnoreCase);
        var isClear = string.Equals(content, "/clear", StringComparison.OrdinalIgnoreCase);
        var isSettings = string.Equals(content, "/settings", StringComparison.OrdinalIgnoreCase);
        if (!isBench && !isClear && !isSettings)
        {
            return false;
        }

        // A prototype command edits the transcript or window state, which would drop the staged revert's banner and row
        // while the backend revert stays staged; the pending revert has to be finished or undone first.
        if (_pendingRevert is not null)
        {
            _statusMessage = Loc.Instance["session.message.pendingRevert"];
            return true;
        }

        if (isBench)
        {
            ClearComposerDraftCompletely();
            InjectStressRows(100_000);
            return true;
        }

        if (isClear)
        {
            ClearComposerDraftCompletely();
            ApplyTranscriptRows([], _activeLiveSession);
            _statusMessage = "已清空当前会话显示";
            return true;
        }

        ClearComposerDraftCompletely();
        OpenOrFocusSettingsWindow("appearance");
        return true;
    }

    private void ComposerQueueSendCore()
    {
        if (ComposerOperationInProgress())
        {
            return;
        }

        if (!_isRunning)
        {
            ComposerSendCore();
            return;
        }

        if (ComposerAttachmentsBlockSend())
        {
            return;
        }

        if (TryStripComposerPickedAgentToken() || TryHandleComposerLocalCommand())
        {
            return;
        }

        if (string.Equals(_composerEditor.Value.Trim(), "/compact", StringComparison.OrdinalIgnoreCase) &&
            _attachments.Count == 0)
        {
            ClearComposerDraftCompletely();
            ComposerCompactContextCore();
            return;
        }

        var views = new List<ForgeComposerAttachment>();
        var prompt = TakeComposerDraftWithViews(views);
        if (prompt is null)
        {
            return;
        }

        var entry = CreateComposerQueueEntry(prompt, views, isInterjection: false, handle: null);
        PersistComposerQueueInbox(entry, SessionInboxDelivery.Queue);
        _composerQueue.Add(entry);
        RebuildComposerQueueChips();
        if (_isRunning)
        {
            TrySupersedeActiveQuestion();
        }

        ScheduleComposerNextPromptIfIdle();
    }

    private void ComposerSteerSendCore()
    {
        if (ComposerOperationInProgress())
        {
            return;
        }

        if (!_isRunning)
        {
            ComposerSendCore();
            return;
        }

        if (ComposerAttachmentsBlockSend())
        {
            return;
        }

        if (TryStripComposerPickedAgentToken() || TryHandleComposerLocalCommand())
        {
            return;
        }

        if (string.Equals(_composerEditor.Value.Trim(), "/compact", StringComparison.OrdinalIgnoreCase) &&
            _attachments.Count == 0)
        {
            ClearComposerDraftCompletely();
            ComposerCompactContextCore();
            return;
        }

        var views = new List<ForgeComposerAttachment>();
        var prompt = TakeComposerDraftWithViews(views);
        if (prompt is null)
        {
            return;
        }

        if (_activeLiveSession is not null)
        {
            PersistComposerAttachmentsInBackground(prompt.Attachments);
        }

        _composerRedirectPrompt = prompt;
        _statusMessage = "正在转向，当前生成停止后将发送新指令";
        CancelLiveTurnUi();
        _backend?.CancelActiveTurn(_activeLiveSession?.Id);
    }

    private void ComposerInterjectCore()
    {
        if (ComposerOperationInProgress())
        {
            return;
        }

        if (ComposerAttachmentsBlockSend())
        {
            return;
        }

        if (TryStripComposerPickedAgentToken() || TryHandleComposerLocalCommand())
        {
            return;
        }

        if (string.Equals(_composerEditor.Value.Trim(), "/compact", StringComparison.OrdinalIgnoreCase) &&
            _attachments.Count == 0)
        {
            ClearComposerDraftCompletely();
            ComposerCompactContextCore();
            return;
        }

        var views = new List<ForgeComposerAttachment>();
        var prompt = TakeComposerDraftWithViews(views);
        if (prompt is null)
        {
            return;
        }

        if (prompt.SkillName is not null)
        {
            // A skill activation runs in its own turn; an interjection would lose the skill kind.
            var skillEntry = CreateComposerQueueEntry(prompt, views, isInterjection: false, handle: null);
            PersistComposerQueueInbox(skillEntry, SessionInboxDelivery.Queue);
            _composerQueue.Add(skillEntry);
            RebuildComposerQueueChips();
            return;
        }

        PersistComposerAttachmentsInBackground(prompt.Attachments);
        object? handle = null;
        if (_isRunning && _activeLiveSession is { } session && _backend is not null)
        {
            var content = PromptMentions.BuildUserContent(prompt.Text, prompt.Attachments, prompt.MentionBlocks);
            handle = _backend.TryInterject(session.Id, content);
        }

        var interjection = CreateComposerQueueEntry(prompt, views, isInterjection: handle is not null, handle: handle);
        PersistComposerQueueInbox(interjection, handle is not null ? SessionInboxDelivery.Steer : SessionInboxDelivery.Queue);
        if (handle is not null)
        {
            var front = 0;
            while (front < _composerQueue.Count && _composerQueue[front].IsInterjection)
            {
                front++;
            }

            _composerQueue.Insert(Math.Min(front, _composerQueue.Count), interjection);
        }
        else
        {
            _composerQueue.Insert(0, interjection);
        }

        RebuildComposerQueueChips();
        ScheduleComposerNextPromptIfIdle();
    }

    private ComposerQueueEntry CreateComposerQueueEntry(
        ComposerPromptState prompt,
        IReadOnlyList<ForgeComposerAttachment> views,
        bool isInterjection,
        object? handle)
    {
        var id = "composer_q_" + (++_composerQueueSequence).ToString(CultureInfo.InvariantCulture);
        return new ComposerQueueEntry
        {
            Id = id,
            Text = prompt.Text,
            Attachments = prompt.Attachments,
            Views = views,
            MentionBlocks = prompt.MentionBlocks,
            Orchestration = prompt.Orchestration,
            SkillName = prompt.SkillName,
            SkillBody = prompt.SkillBody,
            SkillArguments = prompt.SkillArguments,
            DisplayText = prompt.DisplayText,
            SyntheticSource = prompt.SyntheticSource,
            SyntheticDescription = prompt.SyntheticDescription,
            Receipt = prompt.Receipt,
            InterjectionHandle = handle,
            IsInterjection = isInterjection,
            Preview = CompactComposerText(prompt.DisplayText ?? prompt.Text, 120),
        };
    }

    private static string CompactComposerText(string text, int limit)
    {
        if (text.Length == 0 || limit <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, limit + 1));
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (builder.Length + (pendingSpace ? 1 : 0) >= limit)
            {
                if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
                {
                    builder.Length--;
                }

                builder.Append('…');
                return builder.ToString();
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private void RebuildComposerQueueChips()
    {
        _composerQueuedChipModels.Clear();
        _composerQueuedAttachmentModels.Clear();
        _composerHasQueuedNonInterjection = false;
        for (var i = 0; i < _composerQueue.Count; i++)
        {
            var entry = _composerQueue[i];
            if (!entry.IsInterjection)
            {
                _composerHasQueuedNonInterjection = true;
            }

            var chipAttachments = entry.Views.Count > 0 ? entry.Views : BuildComposerViewsFromBlocks(entry.Attachments, entry.Id);
            if (chipAttachments.Count > 0)
            {
                for (var a = 0; a < chipAttachments.Count; a++)
                {
                    _composerQueuedAttachmentModels.Add(chipAttachments[a]);
                }
            }

            var chip = new ForgeComposerQueuedChip
            {
                Id = entry.Id,
                Label = entry.IsInterjection ? Loc.Instance["session.composer.interject"] : Loc.Instance["session.composer.queue"],
                Preview = entry.Preview,
                Tooltip = entry.Text,
                IsInterjection = entry.IsInterjection,
                CanWithdraw = !entry.IsInterjection || entry.InterjectionHandle is not null,
                Attachments = chipAttachments.Count > 0 ? chipAttachments : null,
            };
            entry.Chip = chip;
            _composerQueuedChipModels.Add(chip);
        }

        SignalSessionIdle(_activeLiveSession?.Id);
    }

    private static IReadOnlyList<ForgeComposerAttachment> BuildComposerViewsFromBlocks(IReadOnlyList<ContentBlock> blocks, string ownerId)
    {
        if (blocks.Count == 0)
        {
            return [];
        }

        var result = new List<ForgeComposerAttachment>(blocks.Count);
        var images = new List<ContentBlock>();
        var files = new List<ContentBlock>();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is ImageBlock)
            {
                images.Add(blocks[i]);
            }
            else
            {
                files.Add(blocks[i]);
            }
        }

        AppendViews(images);
        AppendViews(files);
        return result;

        void AppendViews(List<ContentBlock> source)
        {
            for (var i = 0; i < source.Count; i++)
            {
                var block = source[i];
                var index = result.Count;
                switch (block)
                {
                    case ImageBlock image:
                        result.Add(new ForgeComposerAttachment(
                            ownerId + ":img:" + index.ToString(CultureInfo.InvariantCulture),
                            string.IsNullOrWhiteSpace(image.Name) ? Loc.Instance["session.attachments.kind.image"] : image.Name,
                            Loc.Instance["session.attachments.kind.image"],
                            ForgeIcons.Image,
                            IsImage: true,
                            Thumbnail: null,
                            Caption: ForgeAttachmentRules.Label(string.Empty, image.MediaType) + " · " +
                                     ForgeAttachmentRules.Kilobytes(ForgeAttachmentRules.Base64Length(ContentBlockBytes(image))) + " KB",
                            Tooltip: string.IsNullOrWhiteSpace(image.Name) ? Loc.Instance["session.attachments.kind.image"] : image.Name,
                            Block: image,
                            MediaType: image.MediaType,
                            Bytes: ContentBlockBytes(image)));
                        break;
                    case FileBlock file:
                        var bytes = ContentBlockBytes(file);
                        result.Add(new ForgeComposerAttachment(
                            ownerId + ":file:" + index.ToString(CultureInfo.InvariantCulture),
                            string.IsNullOrWhiteSpace(file.Name) ? file.MediaType : file.Name!,
                            ForgeAttachmentRules.Label(file.Name, file.MediaType),
                            ForgeIcons.Document,
                            Caption: ForgeAttachmentRules.Label(file.Name, file.MediaType) + " · " + FormatComposerAttachmentSize(bytes),
                            Tooltip: string.IsNullOrWhiteSpace(file.Name) ? file.MediaType : file.Name,
                            Block: file,
                            MediaType: file.MediaType,
                            Bytes: bytes));
                        break;
                    case TextBlock text when Forge.Core.Storage.TextAttachment.TryParse(text.Text, out var name, out var textBytes):
                        result.Add(new ForgeComposerAttachment(
                            ownerId + ":text:" + index.ToString(CultureInfo.InvariantCulture),
                            name,
                            ForgeAttachmentRules.Label(name, "text/plain"),
                            ForgeIcons.Document,
                            Caption: ForgeAttachmentRules.Label(name, "text/plain") + " · " + FormatComposerAttachmentSize(textBytes),
                            Tooltip: name,
                            Block: text,
                            MediaType: "text/plain",
                            Bytes: textBytes));
                        break;
                }
            }
        }
    }

    private static long ContentBlockBytes(ContentBlock block)
    {
        var base64Length = block switch
        {
            ImageBlock image => image.Data.Length,
            FileBlock file => file.Data.Length,
            _ => 0,
        };
        return (long)base64Length * 3 / 4;
    }

    private static string FormatComposerAttachmentSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            var megabytes = (bytes + 1024 * 1024 - 1) / (1024 * 1024);
            return megabytes.ToString(CultureInfo.InvariantCulture) + " MB";
        }

        return Math.Max(1, (bytes + 1023) / 1024).ToString(CultureInfo.InvariantCulture) + " KB";
    }

    private static void DisposeComposerQueueViews(ComposerQueueEntry entry)
    {
        for (var i = 0; i < entry.Views.Count; i++)
        {
            if (entry.Views[i].IsImage)
            {
                entry.Views[i].Thumbnail?.Dispose();
            }
        }
    }

    private void WithdrawComposerQueuedCore(int index)
    {
        if (index < 0 || index >= _composerQueue.Count)
        {
            return;
        }

        var entry = _composerQueue[index];
        if (entry.InterjectionHandle is Forge.Core.Agents.Interjection interjection)
        {
            if (_activeLiveSession is not { } interjectionSession || _backend is null ||
                !_backend.TryWithdrawInterjection(interjectionSession.Id, interjection))
            {
                _statusMessage = Loc.Instance["session.composer.interjectDelivered"];
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Warning,
                    new LocText("notifications.title.withdrawRefused"),
                    new LocText("session.composer.interjectDelivered"),
                    "interject-delivered:" + (_activeLiveSession?.Id ?? string.Empty));
                return;
            }
        }

        var images = 0;
        var files = 0;
        for (var i = 0; i < entry.Attachments.Count; i++)
        {
            if (entry.Attachments[i] is ImageBlock)
            {
                images++;
            }
            else
            {
                files++;
            }
        }

        if (CountComposerImageAttachments() + images > ForgeAttachmentRules.MaxImagesPerMessage ||
            CountComposerFileAttachments() + files > ForgeAttachmentRules.MaxFilesPerMessage)
        {
            _statusMessage = Loc.Instance["session.composer.withdrawAttachmentsFull"];
            ForgeNotificationCenter.Current.Notify(
                ForgeNotificationLevel.Warning,
                new LocText("notifications.title.withdrawRefused"),
                new LocText("session.composer.withdrawAttachmentsFull"),
                "withdraw-attachments:" + (_activeLiveSession?.Id ?? string.Empty));
            return;
        }

        RemoveComposerQueueInbox(entry);
        _composerQueue.RemoveAt(index);
        RebuildComposerQueueChips();
        var onWithdrawn = entry.OnWithdrawn;
        entry.OnWithdrawn = null;
        onWithdrawn?.Invoke();
        RestoreComposerAttachments(entry.Attachments, entry.Views);
        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            ClearComposerSlotSession();
            var before = _composerEditor.Value;
            var newText = string.IsNullOrWhiteSpace(before) ? entry.Text : before.TrimEnd() + "\n\n" + entry.Text;
            var offset = string.IsNullOrWhiteSpace(before) ? 0 : newText.Length - entry.Text.Length;
            SetComposerEditorText(newText, newText.Length, newText.Length);
            if (entry.MentionBlocks.Count > 0)
            {
                var restored = ForgeComposerMentionsAndTokens.RestoreFromBlocks(entry.MentionBlocks, newText, offset);
                for (var i = 0; i < restored.Count; i++)
                {
                    _composerPickedMentions.Add(restored[i]);
                }

                _composerPickedMentions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }
        }

        UpdateComposerSuggestionsCore();
        Focus(ComposerEditorId);
        ScheduleComposerDraftSave();
        TryAnnouncePendingTurnDone(_activeLiveSession?.Id);
    }

    private void RestoreComposerAttachments(
        IReadOnlyList<ContentBlock> blocks,
        IReadOnlyList<ForgeComposerAttachment> views,
        IReadOnlyList<ForgeDecodedThumbnail?>? decodedThumbnails = null)
    {
        if (blocks.Count == 0)
        {
            return;
        }

        var imageIndex = 0;
        var fileIndex = 0;
        var imageViews = new List<ForgeComposerAttachment>();
        var fileViews = new List<ForgeComposerAttachment>();
        for (var i = 0; i < views.Count; i++)
        {
            if (views[i].IsImage)
            {
                imageViews.Add(views[i]);
            }
            else
            {
                fileViews.Add(views[i]);
            }
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block is ImageBlock image)
            {
                if (CountComposerImageAttachments() >= ForgeAttachmentRules.MaxImagesPerMessage)
                {
                    continue;
                }

                ImageSource? thumbnail = null;
                if (imageIndex < imageViews.Count)
                {
                    thumbnail = imageViews[imageIndex].Thumbnail;
                }
                else if (decodedThumbnails is not null && imageIndex < decodedThumbnails.Count &&
                         decodedThumbnails[imageIndex] is { } decoded)
                {
                    thumbnail = ImageSource.FromPixels(decoded.Width, decoded.Height, decoded.Rgba, 1f);
                }

                imageIndex++;
                var bytes = ContentBlockBytes(image);
                _attachments.Add(new ForgeComposerAttachment(
                    "att_img:" + image.Name + "#" + (++_attachCounter).ToString(CultureInfo.InvariantCulture),
                    string.IsNullOrWhiteSpace(image.Name) ? Loc.Instance["session.attachments.kind.image"] : image.Name,
                    Loc.Instance["session.attachments.kind.image"],
                    ForgeIcons.Image,
                    IsImage: true,
                    Thumbnail: thumbnail,
                    Caption: ForgeAttachmentRules.Label(string.Empty, image.MediaType) + " · " +
                             ForgeAttachmentRules.Kilobytes(ForgeAttachmentRules.Base64Length(bytes)) + " KB",
                    Tooltip: image.Name ?? Loc.Instance["session.attachments.kind.image"],
                    Block: image,
                    MediaType: image.MediaType,
                    Bytes: bytes));
                continue;
            }

            if (CountComposerFileAttachments() >= ForgeAttachmentRules.MaxFilesPerMessage)
            {
                continue;
            }

            var fileView = fileIndex < fileViews.Count ? fileViews[fileIndex] : default;
            fileIndex++;
            switch (block)
            {
                case FileBlock file:
                    var fileBytes = ContentBlockBytes(file);
                    _attachments.Add(new ForgeComposerAttachment(
                        "att_file:" + (file.Name ?? "file") + "#" + (++_attachCounter).ToString(CultureInfo.InvariantCulture),
                        string.IsNullOrWhiteSpace(file.Name) ? file.MediaType : file.Name!,
                        ForgeAttachmentRules.Label(file.Name, file.MediaType),
                        ForgeIcons.Document,
                        Caption: ForgeAttachmentRules.Label(file.Name, file.MediaType) + " · " + FormatComposerAttachmentSize(fileBytes),
                        Tooltip: file.Name ?? file.MediaType,
                        Block: file,
                        MediaType: file.MediaType,
                        Bytes: fileBytes));
                    break;
                case TextBlock text when Forge.Core.Storage.TextAttachment.TryParse(text.Text, out var name, out var textBytes):
                    _attachments.Add(new ForgeComposerAttachment(
                        "att_file:" + name + "#" + (++_attachCounter).ToString(CultureInfo.InvariantCulture),
                        name,
                        ForgeAttachmentRules.Label(name, "text/plain"),
                        ForgeIcons.Document,
                        Caption: ForgeAttachmentRules.Label(name, "text/plain") + " · " + FormatComposerAttachmentSize(textBytes),
                        Tooltip: name,
                        Block: text,
                        MediaType: "text/plain",
                        Bytes: textBytes));
                    break;
            }
        }

        for (var j = imageIndex; j < imageViews.Count; j++)
        {
            imageViews[j].Thumbnail?.Dispose();
        }

        RefreshComposerAttachmentGate();
    }

    private bool TryDequeueFirstComposerPrompt(out ComposerPromptState prompt)
    {
        prompt = null!;
        for (var i = 0; i < _composerQueue.Count; i++)
        {
            if (_composerQueue[i].IsInterjection)
            {
                continue;
            }

            var entry = _composerQueue[i];
            entry.OnWithdrawn = null;
            RemoveComposerQueueInbox(entry);
            _composerQueue.RemoveAt(i);
            RebuildComposerQueueChips();
            prompt = PromptFromQueueEntry(entry);
            return true;
        }

        return false;
    }

    private static ComposerPromptState PromptFromQueueEntry(ComposerQueueEntry entry) =>
        new(
            entry.Text,
            entry.Attachments,
            entry.MentionBlocks,
            entry.Orchestration,
            entry.SkillName,
            entry.SkillBody,
            entry.SkillArguments,
            entry.DisplayText,
            entry.SyntheticSource,
            entry.SyntheticDescription,
            entry.Receipt);

    private void TryDispatchNextQueuedPromptCore()
    {
        if (_isRunning || _composerCompacting || _composerLocalCommandRunning || _revertOperationRunning || _forkOperationRunning)
        {
            return;
        }

        // Undelivered interjections go back to the front of the queue as ordinary messages.
        if (_isRunning == false)
        {
            List<ComposerQueueEntry>? leftover = null;
            for (var i = 0; i < _composerQueue.Count; i++)
            {
                if (_composerQueue[i].IsInterjection)
                {
                    (leftover ??= []).Add(_composerQueue[i]);
                }
            }

            if (leftover is { Count: > 0 })
            {
                for (var i = 0; i < leftover.Count; i++)
                {
                    _composerQueue.Remove(leftover[i]);
                }

                for (var i = leftover.Count - 1; i >= 0; i--)
                {
                    var entry = leftover[i];
                    entry.IsInterjection = false;
                    entry.InterjectionHandle = null;
                    ChangeComposerQueueInboxDelivery(entry, SessionInboxDelivery.Queue);
                    _composerQueue.Insert(0, entry);
                }

                RebuildComposerQueueChips();
            }
        }

        if (_composerRedirectPrompt is { } redirect)
        {
            _composerRedirectPrompt = null;
            _composerQueuePaused = 0;
            StartComposerPrompt(redirect);
            return;
        }

        if (_composerQueuePaused != 0 || !_composerHasQueuedNonInterjection)
        {
            return;
        }

        if (SidebarComposerWorkspaceBlock(out var workspaceBlock))
        {
            _statusMessage = workspaceBlock;
            return;
        }

        if (TryDequeueFirstComposerPrompt(out var prompt))
        {
            _composerQueuePaused = 0;
            StartComposerPrompt(prompt);
        }
    }

    private void ScheduleComposerNextPromptIfIdle()
    {
        if (!_isRunning && !_composerCompacting && !_composerLocalCommandRunning && !_revertOperationRunning && !_forkOperationRunning)
        {
            TryDispatchNextQueuedPromptCore();
        }
    }

    private void StartComposerPrompt(ComposerPromptState prompt) => StartComposerLivePrompt(prompt);

    private static string GetComposerRowDisplayText(ComposerPromptState prompt) =>
        prompt.SkillName is not null ? prompt.DisplayText ?? prompt.Text : prompt.Text;

    private static ChatMessage BuildComposerChatMessage(ComposerPromptState prompt)
    {
        if (prompt.SkillName is { Length: > 0 } skillName)
        {
            var body = prompt.SkillBody ?? string.Empty;
            var args = prompt.SkillArguments ?? string.Empty;
            var messageText = args.Length == 0 ? body : body + "\n\n" + args;
            var content = PromptMentions.BuildUserContent(messageText, prompt.Attachments, prompt.MentionBlocks);
            return ChatMessage.Skill(skillName, messageText, prompt.DisplayText ?? prompt.Text) with { Content = content };
        }

        if (prompt.SyntheticSource is not null || prompt.Receipt)
        {
            var syntheticContent = PromptMentions.BuildUserContent(prompt.Text, prompt.Attachments, prompt.MentionBlocks);
            return new ChatMessage(MessageRole.User, syntheticContent)
            {
                Kind = MessageKind.Synthetic,
                Source = prompt.SyntheticSource ?? SyntheticSources.Background,
                Description = prompt.SyntheticDescription,
            };
        }

        var text = ForgeOrchestrationDirective.Apply(prompt.Orchestration, prompt.Text);
        return new ChatMessage(MessageRole.User, PromptMentions.BuildUserContent(text, prompt.Attachments, prompt.MentionBlocks));
    }

    private void PersistComposerAttachmentsInBackground(IReadOnlyList<ContentBlock> attachments)
    {
        if (attachments.Count == 0)
        {
            return;
        }

        var workspace = GetComposerWorkingDirectory();
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                ForgeAttachmentFiles.Persist(attachments, workspace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ForgeLog.Warn("composer", "attachments could not be persisted: " + ex.Message, ex);
            }
        });
    }

    private void StartComposerLivePrompt(ComposerPromptState prompt)
    {
        if (_backend is null || _activeLiveSession is null)
        {
            return;
        }

        if (_revertOperationRunning || _forkOperationRunning)
        {
            RestoreComposerPromptAfterFailedStart(prompt);
            return;
        }

        if (_pendingRevert is { } pending &&
            string.Equals(pending.SessionId, _activeLiveSession.Id, StringComparison.Ordinal))
        {
            if (_revertCommitStarting)
            {
                RestoreComposerPromptAfterFailedStart(prompt);
                return;
            }

            _revertCommitStarting = true;
            _ = CommitPendingRevertThenStartPromptAsync(prompt, pending);
            return;
        }

        StartComposerLivePromptCore(prompt);
    }

    private async Task CommitPendingRevertThenStartPromptAsync(ComposerPromptState prompt, ForgePendingRevert pending)
    {
        var startAfterCommit = false;
        try
        {
            if (!await CommitPendingRevertForSessionAsync(pending).ConfigureAwait(true))
            {
                if (string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
                {
                    RestoreComposerPromptAfterFailedStart(prompt);
                }

                return;
            }

            startAfterCommit = true;
        }
        finally
        {
            _revertCommitStarting = false;
            if (!startAfterCommit)
            {
                TryExitDeferredFloatingSwap();
            }
        }

        if (_composerDisposed || !string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
        {
            TryExitDeferredFloatingSwap();
            return;
        }

        StartComposerLivePromptCore(prompt);
        TryExitDeferredFloatingSwap();
    }

    private async Task<bool> CommitPendingRevertForSessionAsync(ForgePendingRevert pending)
    {
        if (_backend is not { } backend || !ReferenceEquals(_pendingRevert, pending))
        {
            return false;
        }

        bool committed;
        try
        {
            committed = await backend.CommitRevertAsync(pending.SessionId).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_composerDisposed &&
                string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
            {
                _statusMessage = Loc.Instance.Format("session.message.commitRevertFailed", ex.Message);
            }

            return false;
        }

        if (!committed)
        {
            if (!_composerDisposed &&
                string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
            {
                _statusMessage = Loc.Instance.Format(
                    "session.message.commitRevertFailed",
                    "the staged rewind is no longer available");
            }

            return false;
        }

        if (!ReferenceEquals(_pendingRevert, pending))
        {
            if (_sessionUiStates.TryGetValue(pending.SessionId, out var cached) &&
                ReferenceEquals(cached.PendingRevert, pending))
            {
                TrimTranscriptItemListForCache(pending.Removed);
                cached.PendingRevert = null;
            }

            SignalSessionIdle(pending.SessionId);
            return false;
        }

        TrimTranscriptItemListForCache(pending.Removed);
        _pendingRevert = null;
        SignalSessionIdle(pending.SessionId);
        return true;
    }

    private void RestoreComposerPromptAfterFailedStart(ComposerPromptState prompt)
    {
        if (_composerDisposed)
        {
            return;
        }

        if (string.IsNullOrEmpty(_composerEditor.Value) && !string.IsNullOrWhiteSpace(prompt.Text))
        {
            SetComposerEditorText(prompt.Text, prompt.Text.Length, prompt.Text.Length);
            UpdateComposerSuggestionsCore();
        }

        if (_attachments.Count == 0 && prompt.Attachments.Count > 0)
        {
            RestoreComposerAttachments(prompt.Attachments, []);
        }

        ScheduleComposerDraftSave();
    }

    private void StartComposerLivePromptCore(ComposerPromptState prompt)
    {
        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        if (SidebarComposerWorkspaceBlock(out var workspaceBlock))
        {
            _statusMessage = workspaceBlock;
            return;
        }

        var selectedModel = GetComposerCurrentConfiguredModel();
        if (selectedModel is null || !selectedModel.IsConfigured)
        {
            OpenOrFocusSettingsWindow("provider");
            _statusMessage = Loc.Instance["backend.providerConfig.noModels"];
            ForgeNotificationCenter.Current.Notify(
                ForgeNotificationLevel.Error,
                new LocText("notifications.title.providerMissing"),
                new LocText("backend.providerConfig.noModels"),
                "provider-missing:" + session.Id);
            return;
        }

        var displayText = GetComposerRowDisplayText(prompt);
        var message = BuildComposerChatMessage(prompt);
        var synthetic = ForgeSyntheticNotice.TryCreate(message);
        var effort = _selectedThinkingEffort;
        var rootDefinition = BuildLiveRootDefinition(selectedModel, effort);
        var turnGen = NextTurnGeneration();
        Interlocked.Exchange(ref _turnGeneration, turnGen);
        backend.Runtime.EnsureAutomationRuntime().OnUserTurnStarted(session.Id);
        _isRunning = true;
        _runningLiveSessionId = session.Id;
        PersistComposerAttachmentsInBackground(prompt.Attachments);
        StartLiveTurn(
            session.Id,
            selectedModel,
            displayText,
            prompt.Attachments.Count > 0 ? prompt.Attachments : null,
            null,
            prompt.MentionBlocks.Count > 0 ? prompt.MentionBlocks : null,
            synthetic);
        RecordPromptHistory(prompt.Text);
        _statusMessage = "正在调用 " + selectedModel.DisplayName + "…";
        LaunchLiveTurnBackend(
            session,
            selectedModel,
            effort,
            message,
            turnGen,
            rootDefinition,
            generateTitle: !prompt.Receipt,
            receiptTurn: prompt.Receipt);
    }

    // ─── Attachment entry points ───────────────────────────────────────────

    private static FileFilter[] BuildComposerAttachmentFilters()
    {
        static string Join(string[] extensions)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < extensions.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(';');
                }

                builder.Append(extensions[i].TrimStart('.'));
            }

            return builder.ToString();
        }

        var images = ForgeAttachmentRules.ImageExtensions;
        var pdf = ForgeAttachmentRules.PdfExtensions;
        var audio = ForgeAttachmentRules.AudioExtensions;
        var video = ForgeAttachmentRules.VideoExtensions;
        var text = ForgeAttachmentRules.TextExtensions;
        return
        [
            new FileFilter(Loc.Instance["session.attachments.fileType.all"], Join([.. images, .. pdf, .. audio, .. video, .. text])),
            new FileFilter(Loc.Instance["session.attachments.kind.image"], Join(images)),
            new FileFilter(Loc.Instance["session.attachments.fileType.pdf"], Join(pdf)),
            new FileFilter(Loc.Instance["session.attachments.fileType.audio"], Join(audio)),
            new FileFilter(Loc.Instance["session.attachments.fileType.video"], Join(video)),
            new FileFilter(Loc.Instance["session.attachments.fileType.text"], Join(text)),
        ];
    }

    private async Task PickAttachmentsFromDialogCoreAsync()
    {
        var location = GetComposerWorkingDirectory();
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Open,
            Title = Loc.Instance["session.attachments.pickerTitle"],
            AllowMany = true,
            Location = location,
            Filters = BuildComposerAttachmentFilters(),
        });
        if (answer.Paths is not { Length: > 0 })
        {
            return;
        }

        await AttachComposerFilesAsync(answer.Paths).ConfigureAwait(true);
        Focus(ComposerEditorId);
    }

    private void ComposerAttachCore() => _ = PickAttachmentsFromDialogCoreAsync();

    private void ComposerPasteCore()
    {
        _composerContextMenuOpen = false;
        _ = ComposerPasteAsync();
    }

    private async Task ComposerPasteAsync()
    {
        var files = ClipboardFiles();
        if (files.Count > 0)
        {
            await AttachComposerFilesAsync(files).ConfigureAwait(true);
            return;
        }

        var image = ClipboardImage();
        if (image is { Length: > 0 })
        {
            await AddComposerImageBytesAsync(image, Loc.Instance["session.images.clipboardName"]).ConfigureAwait(true);
            return;
        }

        var text = ClipboardText();
        if (text.Length > 0)
        {
            _composerEditor.Paste(text);
            ComposerTextChanged();
        }
    }

    private void ComposerFileDropCore()
    {
        var files = Drag.Files;
        if (files.Count == 0)
        {
            return;
        }

        var paths = new List<string>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(files[i]))
            {
                paths.Add(files[i]);
            }
        }

        if (paths.Count > 0)
        {
            _ = AttachComposerFilesAsync(paths);
        }
    }

    // ─── Draft persistence ─────────────────────────────────────────────────

    private bool CanPersistComposerDraft =>
        _backend is not null && !_composerDisposed && !_activeLiveSessionReadOnly &&
        _activeLiveSession is not null && !string.IsNullOrWhiteSpace(_activeLiveSession.Id);

    private void ScheduleComposerDraftSave()
    {
        if (_composerRestoringDraft || !CanPersistComposerDraft)
        {
            return;
        }

        var sessionId = _activeLiveSession!.Id;
        _composerDraftSessionId = sessionId;
        var text = _composerEditor.Value;
        var attachments = SnapshotComposerDraftAttachments();
        var mentions = SnapshotComposerDraftMentions(text);
        var hasContent = !string.IsNullOrWhiteSpace(text) || attachments.Count > 0 || mentions.Count > 0;
        // Old: an emptied composer clears its stored draft at once so a sent message cannot come back after a restart;
        // typing waits out the 500 ms debounce timer.
        QueueComposerDraftWrite(
            new ComposerDraftWrite("draft:" + sessionId, text, attachments, mentions),
            delayMs: hasContent ? 500 : 0);
    }

    private void PersistComposerDraftSnapshot(string sessionId)
    {
        if (_backend is null || _composerDisposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var text = _composerEditor.Value;
        var attachments = SnapshotComposerDraftAttachments();
        var mentions = SnapshotComposerDraftMentions(text);
        QueueComposerDraftWrite(
            new ComposerDraftWrite("draft:" + sessionId, text, attachments, mentions),
            delayMs: 0);
    }

    private void QueueComposerDraftWrite(ComposerDraftWrite work, long delayMs)
    {
        lock (_composerDraftGate)
        {
            var dueAt = Environment.TickCount64 + delayMs;
            var replaced = false;
            for (var i = 0; i < _composerDraftPending.Count; i++)
            {
                if (string.Equals(_composerDraftPending[i].Key, work.Key, StringComparison.Ordinal))
                {
                    _composerDraftPending[i] = (work.Key, dueAt, work);
                    replaced = true;
                    break;
                }
            }

            if (!replaced)
            {
                _composerDraftPending.Add((work.Key, dueAt, work));
            }

            if (_composerDraftWriterTask is null || _composerDraftWriterTask.IsCompleted)
            {
                _composerDraftWriterTask = Task.Run(ComposerDraftWriterLoopAsync);
            }

            if (_composerDraftWake.CurrentCount == 0)
            {
                _composerDraftWake.Release();
            }
        }
    }

    /// <summary>Single writer: coalesces per key, serialises writes/deletes in due order (old SaveDraftLoopAsync).</summary>
    private async Task ComposerDraftWriterLoopAsync()
    {
        var dataDirectory = _backend?.Paths.UserDataDirectory;
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            lock (_composerDraftGate)
            {
                _composerDraftWriterTask = null;
            }

            return;
        }

        while (true)
        {
            ComposerDraftWrite? work = null;
            long waitMs = 0;
            lock (_composerDraftGate)
            {
                if (_composerDraftPending.Count == 0)
                {
                    _composerDraftWriterTask = null;
                    return;
                }

                var earliest = 0;
                var earliestDue = _composerDraftPending[0].DueAt;
                for (var i = 1; i < _composerDraftPending.Count; i++)
                {
                    if (_composerDraftPending[i].DueAt < earliestDue)
                    {
                        earliest = i;
                        earliestDue = _composerDraftPending[i].DueAt;
                    }
                }

                var now = Environment.TickCount64;
                if (earliestDue <= now)
                {
                    work = _composerDraftPending[earliest].Work;
                    _composerDraftPending.RemoveAt(earliest);
                }
                else
                {
                    waitMs = Math.Min(earliestDue - now, int.MaxValue);
                }
            }

            if (work is null)
            {
                await _composerDraftWake.WaitAsync(TimeSpan.FromMilliseconds(waitMs)).ConfigureAwait(false);
                continue;
            }

            try
            {
                var hasContent = !string.IsNullOrWhiteSpace(work.Text) || work.Attachments.Count > 0 || work.Mentions.Count > 0;
                using var store = new Forge.Core.Storage.SqliteUiStateStore(dataDirectory);
                if (!hasContent)
                {
                    await store.DeleteAsync(work.Key, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    var json = SerializeComposerDraft(work.Text, work.Attachments, work.Mentions);
                    await store.PutAsync(work.Key, 1, json, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidOperationException or System.Text.Json.JsonException)
            {
                ForgeLog.Warn("composer", "composer draft could not be saved: " + ex.Message, ex);
            }
        }
    }

    private void FlushComposerDraftsOnDispose()
    {
        if (CanPersistComposerDraft)
        {
            var sessionId = _activeLiveSession!.Id;
            var text = _composerEditor.Value;
            QueueComposerDraftWrite(
                new ComposerDraftWrite(
                    "draft:" + sessionId,
                    text,
                    SnapshotComposerDraftAttachments(),
                    SnapshotComposerDraftMentions(text)),
                delayMs: 0);
        }

        _composerDisposed = true;
        Task? writer;
        lock (_composerDraftGate)
        {
            writer = _composerDraftWriterTask;
        }

        if (writer is { IsCompleted: false })
        {
            if (!SpinWait.SpinUntil(() => writer.IsCompleted, TimeSpan.FromSeconds(2)))
            {
                ForgeLog.Warn("composer", "composer draft flush timed out after 2s");
            }
            else if (writer.IsFaulted && writer.Exception?.GetBaseException() is { } error)
            {
                ForgeLog.Warn("composer", "composer draft flush skipped: " + error.Message, error);
            }
        }
    }

    private List<ContentBlock> SnapshotComposerDraftAttachments()
    {
        var blocks = new List<ContentBlock>(_attachments.Count);
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].IsImage && _attachments[i].Block is { } block)
            {
                blocks.Add(block);
            }
        }

        for (var i = 0; i < _attachments.Count; i++)
        {
            if (!_attachments[i].IsImage && _attachments[i].Block is { } block)
            {
                blocks.Add(block);
            }
        }

        return blocks;
    }

    private List<ForgePickedMention> SnapshotComposerDraftMentions(string text)
    {
        var result = new List<ForgePickedMention>(_composerPickedMentions.Count);
        for (var i = 0; i < _composerPickedMentions.Count; i++)
        {
            if (ForgeComposerMentionsAndTokens.IsValid(
                    new ForgeComposerMentionsAndTokens.PickedMentionLike(
                        _composerPickedMentions[i].Start, _composerPickedMentions[i].End, _composerPickedMentions[i].Token),
                    text))
            {
                result.Add(_composerPickedMentions[i]);
            }
        }

        return result;
    }

    private static string SerializeComposerDraft(
        string text,
        IReadOnlyList<ContentBlock> attachments,
        IReadOnlyList<ForgePickedMention> mentions)
    {
        using var stream = new MemoryStream(256);
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("text", text);
            if (attachments.Count > 0)
            {
                writer.WritePropertyName("attachments");
                Forge.Core.Storage.MessageJson.WriteMessage(writer, new ChatMessage(MessageRole.User, attachments));
            }

            if (mentions.Count > 0)
            {
                writer.WriteStartArray("mentions");
                for (var i = 0; i < mentions.Count; i++)
                {
                    var m = mentions[i];
                    writer.WriteStartObject();
                    writer.WriteString("kind", m.Kind switch
                    {
                        ForgePickedMentionKind.Session => "session",
                        ForgePickedMentionKind.File => "file",
                        ForgePickedMentionKind.Skill => "skill",
                        _ => "agent",
                    });
                    writer.WriteNumber("start", m.Start);
                    writer.WriteNumber("end", m.End);
                    writer.WriteString("token", m.Token);
                    writer.WriteString("id", m.Id);
                    writer.WriteString("name", m.Name);
                    if (m.LineStart > 0)
                    {
                        writer.WriteNumber("lineStart", m.LineStart);
                        writer.WriteNumber("lineEnd", m.LineEnd);
                    }

                    if (m.Path is not null)
                    {
                        writer.WriteString("path", m.Path);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private void RestoreComposerDraftForSession(string sessionId)
    {
        if (_backend is null || _composerDisposed || _activeLiveSessionReadOnly ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var generation = ++_composerDraftSaveGeneration;
        var dataDirectory = _backend.Paths.UserDataDirectory;
        var key = "draft:" + sessionId;
        _ = Task.Run(async () =>
        {
            string? json = null;
            try
            {
                using var store = new Forge.Core.Storage.SqliteUiStateStore(dataDirectory);
                var entry = await store.GetAsync(key, CancellationToken.None).ConfigureAwait(false);
                if (entry is { Version: 1 })
                {
                    json = entry.Json;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidOperationException or System.Text.Json.JsonException)
            {
                ForgeLog.Warn("composer", "composer draft could not be read: " + ex.Message, ex);
                return;
            }

            if (json is null)
            {
                return;
            }

            RestoredComposerDraft? restored;
            try
            {
                restored = ParseStoredComposerDraft(json);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
            {
                ForgeLog.Warn("composer", "ignored stored composer draft: " + ex.Message, ex);
                return;
            }

            if (restored is null)
            {
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (generation == _composerDraftSaveGeneration &&
                    string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) &&
                    _composerEditor.Text.IsEmpty &&
                    _attachments.Count == 0 &&
                    _composerPickedMentions.Count == 0)
                {
                    ApplyRestoredComposerDraft(restored);
                }
            });
        });
    }

    private static RestoredComposerDraft? ParseStoredComposerDraft(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        var text = root.TryGetProperty("text", out var textEl) && textEl.ValueKind == System.Text.Json.JsonValueKind.String
            ? textEl.GetString() ?? string.Empty
            : string.Empty;
        IReadOnlyList<ContentBlock> attachments = [];
        if (root.TryGetProperty("attachments", out var attEl))
        {
            attachments = Forge.Core.Storage.MessageJson.Deserialize(attEl.GetRawText()).Content;
        }

        List<ForgePickedMention>? mentions = null;
        if (root.TryGetProperty("mentions", out var mentionsEl))
        {
            if (mentionsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                throw new System.Text.Json.JsonException("Property 'mentions' is not an array.");
            }

            foreach (var item in mentionsEl.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    throw new System.Text.Json.JsonException("A draft mention must be an object.");
                }

                var kind = DraftMentionKindFromName(OptionalDraftString(item, "kind"));
                var token = OptionalDraftString(item, "token");
                var id = OptionalDraftString(item, "id");
                var name = OptionalDraftString(item, "name");
                if (token is null || id is null || name is null)
                {
                    throw new System.Text.Json.JsonException("A draft mention is missing its token, id or name.");
                }

                (mentions ??= []).Add(new ForgePickedMention(
                    kind,
                    OptionalDraftInt(item, "start"),
                    OptionalDraftInt(item, "end"),
                    token,
                    id,
                    name,
                    OptionalDraftInt(item, "lineStart"),
                    OptionalDraftInt(item, "lineEnd"),
                    OptionalDraftString(item, "path")));
            }
        }

        if (text.Length == 0 && attachments.Count == 0 && (mentions is null || mentions.Count == 0))
        {
            return null;
        }

        List<ForgeDecodedThumbnail?>? thumbnails = null;
        for (var i = 0; i < attachments.Count; i++)
        {
            if (attachments[i] is ImageBlock image)
            {
                thumbnails ??= [];
                thumbnails.Add(ForgeAttachmentRules.DecodeThumbnailFromEncoded(image.Data));
            }
        }

        return new RestoredComposerDraft(text, attachments, mentions ?? [], thumbnails ?? []);
    }

    private static ForgePickedMentionKind DraftMentionKindFromName(string? name) => name switch
    {
        "session" => ForgePickedMentionKind.Session,
        "file" => ForgePickedMentionKind.File,
        "skill" => ForgePickedMentionKind.Skill,
        "agent" => ForgePickedMentionKind.Agent,
        _ => throw new System.Text.Json.JsonException($"Unknown draft mention kind '{name}'."),
    };

    private static string? OptionalDraftString(System.Text.Json.JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;

    private static int OptionalDraftInt(System.Text.Json.JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : 0;

    private void ApplyRestoredComposerDraft(RestoredComposerDraft draft)
    {
        _composerRestoringDraft = true;
        try
        {
            ClearComposerDraftCompletely();
            if (draft.Text.Length > 0)
            {
                SetComposerEditorText(draft.Text, draft.Text.Length, draft.Text.Length);
            }

            RestoreComposerAttachments(draft.Attachments, [], draft.Thumbnails);
            var restoredMentions = new List<ForgePickedMention>(draft.Mentions.Count);
            for (var i = 0; i < draft.Mentions.Count; i++)
            {
                if (ForgeComposerMentionsAndTokens.IsValid(
                        new ForgeComposerMentionsAndTokens.PickedMentionLike(
                            draft.Mentions[i].Start, draft.Mentions[i].End, draft.Mentions[i].Token),
                        draft.Text))
                {
                    restoredMentions.Add(draft.Mentions[i]);
                }
            }

            _composerPickedMentions.Clear();
            _composerPickedMentions.AddRange(restoredMentions);
            _composerPickedMentions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            UpdateComposerSuggestionsCore();
        }
        finally
        {
            _composerRestoringDraft = false;
        }
    }

    private void EnqueueComposerPromptFromPanel(ComposerPromptState prompt, Action? onWithdrawn)
    {
        var entry = CreateComposerQueueEntry(prompt, [], isInterjection: false, handle: null);
        entry.OnWithdrawn = onWithdrawn;
        PersistComposerQueueInbox(entry, SessionInboxDelivery.Queue);
        _composerQueue.Add(entry);
        RebuildComposerQueueChips();
        if (!_isRunning && !_composerCompacting && !_composerLocalCommandRunning)
        {
            TryDispatchNextQueuedPromptCore();
        }
    }

    private void ClearComposerQueueWithWithdrawals()
    {
        for (var i = 0; i < _composerQueue.Count; i++)
        {
            var entry = _composerQueue[i];
            RemoveComposerQueueInbox(entry);
            var onWithdrawn = entry.OnWithdrawn;
            entry.OnWithdrawn = null;
            onWithdrawn?.Invoke();
        }

        _composerQueue.Clear();
        SignalSessionIdle(_activeLiveSession?.Id);
        TryAnnouncePendingTurnDone(_activeLiveSession?.Id);
    }

    private void OnComposerSessionChanged()
    {
        if (_activeLiveSession is not { } session)
        {
            _composerRedirectPrompt = null;
            _composerStateSessionId = null;
            _composerHydratedSessionId = null;
            return;
        }

        var sessionId = session.Id;
        _backend?.MarkSessionOpenInUi(sessionId);
        _composerDraftSessionId = sessionId;
        _composerStateSessionId = sessionId;
        if (string.Equals(_composerHydratedSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        _composerRedirectPrompt = null;
        _composerHydratedSessionId = sessionId;
        _ = HydrateComposerInboxAsync(sessionId);
        if (!_composerEditor.Text.IsEmpty || _attachments.Count > 0 || _composerPickedMentions.Count > 0)
        {
            _sessionHistoryEntries.Clear();
            _promptHistory.Clear();
            _promptHistoryLabels.Clear();
            return;
        }

        ClearComposerQueueForSessionSwitch();
        ClearComposerDraftAttachments();
        _composerRestoringDraft = true;
        try
        {
            ClearComposerDraftCompletely();
        }
        finally
        {
            _composerRestoringDraft = false;
        }

        _sessionHistoryEntries.Clear();
        _promptHistory.Clear();
        _promptHistoryLabels.Clear();
        if (!TryRestoreComposerSessionCache(sessionId))
        {
            RestoreComposerDraftForSession(sessionId);
        }
    }
}
