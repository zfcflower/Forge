using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.Core.Prompts.Templates;
using Forge.UI.Cushty;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const int ComposerSessionStateLimit = 16;

    private sealed class CachedComposerQueue(List<ComposerQueueEntry> entries, int paused)
    {
        public List<ComposerQueueEntry> Entries { get; } = entries;
        public int Paused { get; set; } = paused;
    }

    private sealed class CachedComposerState
    {
        public ForgeComposerDocument? Document { get; set; }
        public List<ForgeComposerAttachment>? Attachments { get; set; }
        public List<ForgePickedMention>? PickedMentions { get; set; }
        public List<ComposerSuggestionEntry>? SuggestionEntries { get; set; }
        public List<ForgeComposerSuggestion>? SuggestionModels { get; set; }
        public List<ForgeComposerModelRow>? ModelRows { get; set; }
        public IReadOnlyList<TemplateSlotSegment>? SlotSegments { get; set; }
        public CachedComposerQueue? Queue { get; set; }
        public ComposerPromptState? RedirectPrompt { get; set; }
        public TemplateSlotSession? SlotSession { get; set; }
        public (int Start, int End, string Text)? PickedAgentToken { get; set; }
        public string SelectedModelId { get; set; } = string.Empty;
        public string SelectedProviderId { get; set; } = string.Empty;
        public int SelectedModelIndex { get; set; }
        public ThinkingEffort SelectedEffort { get; set; }
        public int SelectedModeIndex { get; set; }
        public AgentDefinition? AgentKind { get; set; }
        public IReadOnlyList<ForgeDiscoveredSkill> DiscoveredSkills { get; set; } = [];
        public ForgeComposerPopupKind Popup { get; set; }
        public bool ContextMenuOpen { get; set; }
        public bool ContextMenuCanPaste { get; set; }
        public ForgeComposerToken SuggestionToken { get; set; }
        public ForgeComposerToken SuggestionDismissed { get; set; }
        public int SelectedSuggestionIndex { get; set; } = -1;
        public string LastComposerText { get; set; } = string.Empty;
        public int LastComposerCaret { get; set; }
        public int LastNotifiedComposerTextVersion { get; set; }
        public string? AttachmentError { get; set; }
        public string ModelStatus { get; set; } = string.Empty;
        public bool Compacting { get; set; }
        public CancellationTokenSource? CompactionCancellation { get; set; }
        public int PreparingImages { get; set; }
        public int PreparingFiles { get; set; }
        public bool LocalCommandRunning { get; set; }
        public CancellationTokenSource? LocalCommandCancellation { get; set; }
    }

    // Per-session in-memory Composer/queue state so switching sessions does not wait for the async draft
    // store or lose unsaved attachments/mentions/queued prompts.
    private readonly Dictionary<string, CachedComposerState> _composerSessionStates = new(StringComparer.Ordinal);
    private readonly List<string> _composerSessionStateOrder = [];
    private string? _composerStateSessionId;
    private string? _composerHydratedSessionId;

    private ForgeComposerDocument CreateComposerDocument()
    {
        var document = new ForgeComposerDocument();
        document.TypedOverSelection = MarkComposerSlotTyped;
        return document;
    }

    private CachedComposerState CaptureComposerState()
    {
        var state = new CachedComposerState
        {
            Document = _composerEditor,
            Attachments = _attachments,
            PickedMentions = _composerPickedMentions,
            SuggestionEntries = _composerSuggestionEntries,
            SuggestionModels = _composerSuggestionModels,
            ModelRows = _composerModelRows,
            SlotSegments = _composerSlotSegments,
            RedirectPrompt = _composerRedirectPrompt,
            SlotSession = _composerSlotSession,
            PickedAgentToken = _composerPickedAgentToken,
            SelectedModelIndex = _selectedModelIndex,
            SelectedEffort = _selectedThinkingEffort,
            SelectedModeIndex = _selectedModeIndex,
            AgentKind = _composerAgentKind,
            DiscoveredSkills = _discoveredSkills,
            Popup = _composerPopup,
            ContextMenuOpen = _composerContextMenuOpen,
            ContextMenuCanPaste = _composerContextCanPaste,
            SuggestionToken = _suggestionToken,
            SuggestionDismissed = _suggestionDismissed,
            SelectedSuggestionIndex = _selectedSuggestionIndex,
            LastComposerText = _lastComposerText,
            LastComposerCaret = _lastComposerCaret,
            LastNotifiedComposerTextVersion = _lastNotifiedComposerTextVersion,
            AttachmentError = _attachmentError,
            ModelStatus = _composerModelStatus,
            Compacting = _composerCompacting,
            CompactionCancellation = _composerCompactionCancellation,
            PreparingImages = _composerPreparingImages,
            PreparingFiles = _composerPreparingFiles,
            LocalCommandRunning = _composerLocalCommandRunning,
            LocalCommandCancellation = _composerLocalCommandCancellation,
        };

        if (_selectedModelIndex >= 0 && _selectedModelIndex < _composerModelInfos.Count)
        {
            var info = _composerModelInfos[_selectedModelIndex];
            state.SelectedModelId = info.ModelId;
            state.SelectedProviderId = info.ProviderId;
        }

        if (_composerQueue.Count > 0 || _composerQueuePaused != 0)
        {
            state.Queue = new CachedComposerQueue(_composerQueue, _composerQueuePaused);
        }

        return state;
    }

    private void SaveComposerSessionStateForSwitch(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        StoreComposerSessionState(sessionId, CaptureComposerState());
    }

    private void StoreComposerSessionState(string sessionId, CachedComposerState state)
    {
        _composerSessionStates[sessionId] = state;
        _composerSessionStateOrder.Remove(sessionId);
        _composerSessionStateOrder.Add(sessionId);
        while (_composerSessionStates.Count > ComposerSessionStateLimit)
        {
            var evictId = FindEvictableComposerSessionState();
            if (evictId is null)
            {
                break;
            }

            _composerSessionStateOrder.Remove(evictId);
            if (_composerSessionStates.Remove(evictId, out var evicted))
            {
                DisposeCachedComposerState(evicted);
            }
        }
    }

    private string? FindEvictableComposerSessionState()
    {
        for (var i = 0; i < _composerSessionStateOrder.Count; i++)
        {
            var id = _composerSessionStateOrder[i];
            if (string.Equals(id, _composerStateSessionId, StringComparison.Ordinal) ||
                IsFloatingConversationTab(id))
            {
                continue;
            }

            if (_composerSessionStates.ContainsKey(id))
            {
                return id;
            }
        }

        return null;
    }

    private CachedComposerState? TakeComposerSessionStateForSwap(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) ||
            !_composerSessionStates.Remove(sessionId, out var state))
        {
            return null;
        }

        _composerSessionStateOrder.Remove(sessionId);
        return state;
    }

    private void RemoveCachedComposerSessionState(string sessionId)
    {
        _composerSessionStateOrder.Remove(sessionId);
        if (_composerSessionStates.Remove(sessionId, out var evicted))
        {
            DisposeCachedComposerState(evicted);
        }
    }

    private static void DisposeCachedComposerState(CachedComposerState state)
    {
        if (state.Queue is { } queue)
        {
            DisposeCachedComposerQueue(queue);
        }

        if (state.Attachments is { } attachments)
        {
            for (var i = 0; i < attachments.Count; i++)
            {
                attachments[i].Thumbnail?.Dispose();
            }
        }
    }

    private static void DisposeCachedComposerQueue(CachedComposerQueue queue)
    {
        for (var i = 0; i < queue.Entries.Count; i++)
        {
            DisposeComposerQueueViews(queue.Entries[i]);
        }
    }

    private void ClearComposerQueueForSessionSwitch()
    {
        _composerQueue.Clear();
        _composerQueuePaused = 0;
        _composerQueuedChipModels.Clear();
        _composerQueuedAttachmentModels.Clear();
        _composerHasQueuedNonInterjection = false;
    }

    private void DisposeCurrentComposerResources()
    {
        for (var i = 0; i < _attachments.Count; i++)
        {
            _attachments[i].Thumbnail?.Dispose();
        }

        for (var i = 0; i < _composerQueue.Count; i++)
        {
            DisposeComposerQueueViews(_composerQueue[i]);
        }
    }

    private void ResetComposerGlobalsToEmpty()
    {
        _composerEditor = CreateComposerDocument();
        _attachments = [];
        _composerPickedMentions = [];
        _composerSuggestionEntries = [];
        _composerSuggestionModels = [];
        _composerModelRows = [];
        _composerQueue = [];
        _composerQueuedChipModels.Clear();
        _composerQueuedAttachmentModels.Clear();
        _composerQueuePaused = 0;
        _composerHasQueuedNonInterjection = false;
        _composerPopup = ForgeComposerPopupKind.None;
        _composerContextMenuOpen = false;
        _composerContextCanPaste = false;
        _composerRedirectPrompt = null;
        _composerSlotSession = null;
        _composerSlotSegments = EmptyComposerSlotSegments;
        _composerSlotHintIndex = -1;
        _composerSlotHintCount = -1;
        _composerSlotHintText = string.Empty;
        _composerPickedMentionsHintCount = -1;
        _composerPickedMentionsHint = string.Empty;
        _composerPickedAgentToken = null;
        _composerAgentKind = null;
        _discoveredSkills = [];
        _selectedSuggestionIndex = -1;
        _suggestionToken = ForgeComposerToken.None;
        _suggestionDismissed = ForgeComposerToken.None;
        _lastComposerText = string.Empty;
        _lastComposerCaret = 0;
        _lastNotifiedComposerTextVersion = _composerEditor.TextVersion;
        _attachmentError = null;
        _acceptsComposerImages = true;
        _blockedAttachmentKinds = ModelInputs.None;
        _blockedAttachmentHint = null;
        _composerModelStatus = string.Empty;
        _isResourceInspectorOpen = false;
        _resourceSnapshot = null;
        _composerCompacting = false;
        _composerCompactionCancellation = null;
        _composerPreparingImages = 0;
        _composerPreparingFiles = 0;
        _composerLocalCommandRunning = false;
        _composerLocalCommandCancellation = null;
    }

    private int ResolveComposerModelIndex(string providerId, string modelId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return -1;
        }

        var fallback = -1;
        for (var i = 0; i < _composerModelInfos.Count; i++)
        {
            var info = _composerModelInfos[i];
            if (!string.Equals(info.ModelId, modelId, StringComparison.Ordinal))
            {
                continue;
            }

            if (providerId.Length == 0 || string.Equals(info.ProviderId, providerId, StringComparison.Ordinal))
            {
                return i;
            }

            if (fallback < 0)
            {
                fallback = i;
            }
        }

        return fallback;
    }

    private void InstallComposerState(CachedComposerState state, string sessionId)
    {
        _composerEditor = state.Document ?? CreateComposerDocument();
        _composerEditor.TypedOverSelection = MarkComposerSlotTyped;
        _attachments = state.Attachments ?? [];
        _composerPickedMentions = state.PickedMentions ?? [];
        _composerSuggestionEntries = state.SuggestionEntries ?? [];
        _composerSuggestionModels = state.SuggestionModels ?? [];
        _composerModelRows = state.ModelRows ?? [];
        _composerSlotSegments = state.SlotSegments ?? EmptyComposerSlotSegments;
        if (state.Queue is { } queue)
        {
            _composerQueue = queue.Entries;
            _composerQueuePaused = queue.Paused;
        }
        else
        {
            _composerQueue = [];
            _composerQueuePaused = 0;
        }

        _composerRedirectPrompt = state.RedirectPrompt;
        _composerSlotSession = state.SlotSession;
        _composerPickedAgentToken = state.PickedAgentToken;
        _composerAgentKind = state.AgentKind;
        _discoveredSkills = state.DiscoveredSkills;
        _selectedThinkingEffort = state.SelectedEffort;
        var modelIndex = ResolveComposerModelIndex(state.SelectedProviderId, state.SelectedModelId);
        _selectedModelIndex = modelIndex >= 0
            ? modelIndex
            : _composerModelInfos.Count == 0
                ? 0
                : Math.Clamp(state.SelectedModelIndex, 0, _composerModelInfos.Count - 1);
        RefreshOrchestrationOptions();
        _selectedModeIndex = _orchestrationOptions.Length == 0
            ? 0
            : Math.Clamp(state.SelectedModeIndex, 0, _orchestrationOptions.Length - 1);
        RefreshEffortOptionsForSelectedModel();
        _composerPopup = state.Popup;
        _composerContextMenuOpen = state.ContextMenuOpen;
        _composerContextCanPaste = state.ContextMenuCanPaste;
        _suggestionToken = state.SuggestionToken;
        _suggestionDismissed = state.SuggestionDismissed;
        _selectedSuggestionIndex = state.SelectedSuggestionIndex;
        _lastComposerText = state.LastComposerText;
        _lastComposerCaret = state.LastComposerCaret;
        _lastNotifiedComposerTextVersion = state.LastNotifiedComposerTextVersion;
        _attachmentError = state.AttachmentError;
        _composerModelStatus = state.ModelStatus;
        _composerCompacting = state.Compacting;
        _composerCompactionCancellation = state.CompactionCancellation;
        _composerPreparingImages = state.PreparingImages;
        _composerPreparingFiles = state.PreparingFiles;
        _composerLocalCommandRunning = state.LocalCommandRunning;
        _composerLocalCommandCancellation = state.LocalCommandCancellation;
        RefreshComposerAttachmentGate();
        RebuildComposerQueueChips();
        _composerSlotHintIndex = -1;
        _composerSlotHintCount = -1;
        _composerPickedMentionsHintCount = -1;
        _composerDraftSessionId = sessionId;
        _composerStateSessionId = sessionId;
        _composerHydratedSessionId = sessionId;
    }

    private bool TryRestoreComposerSessionCache(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) ||
            !_composerSessionStates.Remove(sessionId, out var state))
        {
            return false;
        }

        _composerSessionStateOrder.Remove(sessionId);
        InstallComposerState(state, sessionId);
        return true;
    }

    internal void EnqueueComposerQueueDraftForTest(string text)
    {
        var prompt = new ComposerPromptState(
            text,
            [],
            [],
            ForgeOrchestrationChoice.Auto,
            null,
            null,
            null,
            null);
        var entry = CreateComposerQueueEntry(prompt, [], isInterjection: false, handle: null);
        PersistComposerQueueInbox(entry, SessionInboxDelivery.Queue);
        _composerQueue.Add(entry);
        RebuildComposerQueueChips();
        Invalidate();
    }

    internal int ComposerQueueCountForTest => _composerQueue.Count;

    internal int ComposerAttachmentCountForTest => _attachments.Count;
}
