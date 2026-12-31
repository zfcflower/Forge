using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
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
    private enum ComposerSuggestionKind
    {
        SlashCommand,
        SlashSkill,
        SlashAgent,
        Session,
        File,
        Skill,
        Agent,
    }

    private sealed class ComposerSuggestionEntry
    {
        public required ComposerSuggestionKind Kind { get; init; }
        public required string Value { get; init; }
        public required string Title { get; init; }
        public string Detail { get; init; } = string.Empty;
        public string Badge { get; init; } = string.Empty;
        public bool IsAvailable { get; init; } = true;
        public string? UnavailableReason { get; init; }
        public bool IsAgent { get; init; }
        public string? AgentName { get; init; }
        public bool IsTemplateCommand { get; init; }
        public string? TemplateBody { get; init; }
        public string? ArgumentHint { get; init; }
        public ForgePickedMentionKind? MentionKind { get; init; }
        public string? FilePath { get; init; }
        public int LineStart { get; init; }
        public int LineEnd { get; init; }
        public string? SkillId { get; init; }
        public string? SkillName { get; init; }
        public string? SkillPath { get; init; }
        public string? SessionId { get; init; }
    }

    private sealed class ComposerQueueEntry
    {
        public required string Id { get; init; }
        public required string Text { get; init; }
        public string? InboxItemId { get; set; }
        public string? InboxSessionId { get; set; }
        public IReadOnlyList<ContentBlock> Attachments { get; init; } = [];
        public IReadOnlyList<ForgeComposerAttachment> Views { get; init; } = [];
        public IReadOnlyList<ContentBlock> MentionBlocks { get; init; } = [];
        public ForgeOrchestrationChoice Orchestration { get; init; }
        public string? SkillName { get; init; }
        public string? SkillBody { get; init; }
        public string? SkillArguments { get; init; }
        public string? DisplayText { get; init; }
        public string? SyntheticSource { get; init; }
        public string? SyntheticDescription { get; init; }
        public bool Receipt { get; init; }
        public object? InterjectionHandle { get; set; }
        public bool IsInterjection { get; set; }
        public Action? OnWithdrawn { get; set; }
        public ForgeComposerQueuedChip Chip { get; set; } = null!;
        public string Preview { get; init; } = string.Empty;
    }

    private sealed class ForgeModelInfo
    {
        public required string ProviderId { get; init; }
        public required string ProviderName { get; init; }
        public required string ModelId { get; init; }
        public required string MetaText { get; init; }
        public bool IsConfigured { get; init; } = true;
    }

    private sealed record ComposerPromptState(
        string Text,
        IReadOnlyList<ContentBlock> Attachments,
        IReadOnlyList<ContentBlock> MentionBlocks,
        ForgeOrchestrationChoice Orchestration,
        string? SkillName,
        string? SkillBody,
        string? SkillArguments,
        string? DisplayText,
        string? SyntheticSource = null,
        string? SyntheticDescription = null,
        bool Receipt = false);

    private List<ComposerSuggestionEntry> _composerSuggestionEntries = [];
    private List<ForgeComposerSuggestion> _composerSuggestionModels = [];
    private ForgeComposerToken _suggestionToken = ForgeComposerToken.None;
    private ForgeComposerToken _suggestionDismissed = ForgeComposerToken.None;
    private int _selectedSuggestionIndex = -1;
    private string _lastComposerText = string.Empty;
    private int _lastComposerCaret;
    private List<ForgePickedMention> _composerPickedMentions = [];
    private (int Start, int End, string Text)? _composerPickedAgentToken;
    private TemplateSlotSession? _composerSlotSession;
    private int _composerSlotHintIndex = -1;
    private int _composerSlotHintCount = -1;
    private string _composerSlotHintText = string.Empty;
    private int _composerPickedMentionsHintCount = -1;
    private string _composerPickedMentionsHint = string.Empty;
    private PromptTemplateSet? _composerTemplates;
    private string? _composerTemplatesWorkspace;
    private string[] _composerWorkspaceFiles = [];
    private string[] _composerWorkspaceDirectories = [];
    private string? _composerFilesWorkspace;
    private bool _composerFilesLoaded;
    private bool _composerFilesLoading;
    private int _composerFilesGeneration;

    private List<ForgeComposerModelRow> _composerModelRows = [];
    private readonly List<ForgeModelInfo> _composerModelInfos = [];
    private readonly HashSet<string> _expandedModelGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hiddenComposerModels = new(StringComparer.OrdinalIgnoreCase);
    private string _lastModelSearchText = "\0";
    private string _composerModelStatus = string.Empty;

    private string? _attachmentError;
    private bool _acceptsComposerImages = true;
    private ModelInputs _blockedAttachmentKinds = ModelInputs.None;
    private string? _blockedAttachmentHint;
    private int _composerSubAgentLabelCount = -1;
    private string _composerSubAgentCountText = "0";
    private string _composerSubAgentAccessibleName = Loc.Instance["subagent.toggleName"];
    private ImageSource? _composerImagePreview;
    private long _composerImagePreviewVersion;
    private long _composerDraftRestoreVersion;
    private string _composerImagePreviewCaption = string.Empty;
    private bool _isComposerImagePreviewOpen;

    private List<ComposerQueueEntry> _composerQueue = [];
    private readonly List<ForgeComposerQueuedChip> _composerQueuedChipModels = [];
    private readonly List<ForgeComposerAttachment> _composerQueuedAttachmentModels = [];
    private int _composerQueueSequence;
    private int _composerQueuePaused;
    private bool _composerHasQueuedNonInterjection;

    private ProviderRateLimit? _composerRateLimit;
    private string? _composerRateLimitProviderId;
    private DateTimeOffset _composerRateLimitObservedAt;
    private bool _composerCacheTtlMeasured;
    private bool _composerHasContextMeasure;
    private int _composerContextTokens;
    private int? _composerUsableTokens;
    private int? _composerTriggerTokens;

    private void InitializeComposerParity()
    {
        RebuildComposerModelInfos(resetGroups: true);
        RebuildComposerModelRows();
        RefreshComposerAttachmentGate();
    }

    private string GetComposerActiveWorkspaceDirectory() => GetComposerWorkingDirectory();

    private static string? GetComposerUserDataDirectory() => ForgeSettingsStore.UserForgeDirectory;

    // ─── Model catalog rows and metadata ────────────────────────────────────

    private void RebuildComposerModelInfos(bool resetGroups)
    {
        _composerModelInfos.Clear();
        if (_configuredModels.Count > 0)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var m = _configuredModels[i];
                var meta = _backend?.GetModelMetadata(m);
                var metaText = FormatComposerModelMeta(meta);
                if (!m.IsConfigured)
                {
                    metaText = metaText.Length == 0 ? "未配置Key" : metaText + " · 未配置Key";
                }
                _composerModelInfos.Add(new ForgeModelInfo
                {
                    ProviderId = m.ProviderId,
                    ProviderName = string.IsNullOrWhiteSpace(m.ProviderLabel) ? m.ProviderId : m.ProviderLabel,
                    ModelId = m.ModelId,
                    MetaText = metaText,
                    IsConfigured = m.IsConfigured,
                });
            }
        }
        // Keep unlisted pinned models visible (old RebuildModels kept them so a pin is not lost).
        foreach (var pinned in _pinnedModels)
        {
            if (string.IsNullOrWhiteSpace(pinned))
            {
                continue;
            }

            var listed = false;
            for (var i = 0; i < _composerModelInfos.Count; i++)
            {
                if (string.Equals(_composerModelInfos[i].ModelId, pinned, StringComparison.Ordinal))
                {
                    listed = true;
                    break;
                }
            }

            if (!listed)
            {
                _composerModelInfos.Add(new ForgeModelInfo
                {
                    ProviderId = string.Empty,
                    ProviderName = string.Empty,
                    ModelId = pinned,
                    MetaText = string.Empty,
                });
            }
        }

        if (_composerModelInfos.Count == 0)
        {
            _selectedModelIndex = 0;
        }
        else
        {
            _selectedModelIndex = Math.Clamp(_selectedModelIndex, 0, _composerModelInfos.Count - 1);
        }

        if (resetGroups)
        {
            _expandedModelGroups.Clear();
            if (_selectedModelIndex >= 0 && _selectedModelIndex < _composerModelInfos.Count)
            {
                var selected = _composerModelInfos[_selectedModelIndex];
                if (!string.IsNullOrEmpty(selected.ProviderName))
                {
                    _expandedModelGroups.Add(selected.ProviderName);
                }
            }
        }

        var opts = new ForgeComposerOption[_composerModelInfos.Count];
        for (var i = 0; i < _composerModelInfos.Count; i++)
        {
            var m = _composerModelInfos[i];
            var pinned = _pinnedModels.Contains(m.ModelId);
            var label = pinned && m.ProviderName.Length > 0 ? m.ProviderName + "/" + m.ModelId : m.ModelId;
            opts[i] = new ForgeComposerOption(
                m.ProviderId.Length > 0 ? m.ProviderId + ":" + m.ModelId : m.ModelId,
                label,
                m.MetaText,
                m.ProviderName,
                pinned);
        }

        _activeModelOptions = opts;
        var hidden = LoadComposerHiddenModels();
        _hiddenComposerModels.Clear();
        foreach (var model in hidden)
        {
            _hiddenComposerModels.Add(model);
        }
    }

    private HashSet<string> LoadComposerHiddenModels()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_backend is null)
        {
            return result;
        }

        try
        {
            var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(_backend.Paths.SettingsPath);
            if (prefs.ModelsHidden is { Length: > 0 } hidden)
            {
                foreach (var name in hidden)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        result.Add(name);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("composer", "hidden model preferences could not be read: " + ex.Message, ex);
        }

        return result;
    }

    private static string FormatComposerModelMeta(ModelMetadata? metadata)
    {
        if (metadata is null)
        {
            return string.Empty;
        }

        var price = string.Empty;
        if (metadata.Pricing is { } pricing && (pricing.Input > 0 || pricing.Output > 0))
        {
            price = "每百万 $" + pricing.Input.ToString("0.###", CultureInfo.InvariantCulture) + " / $" +
                pricing.Output.ToString("0.###", CultureInfo.InvariantCulture);
        }

        var window = string.Empty;
        if (metadata.ContextWindow is { } tokens && tokens > 0)
        {
            window = tokens switch
            {
                >= 1_000_000 => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
                >= 1_000 => (tokens / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
                _ => tokens.ToString(CultureInfo.InvariantCulture),
            };
        }

        return price.Length == 0 ? window : window.Length == 0 ? price : price + " · " + window;
    }

    private void RebuildComposerModelRows()
    {
        _composerModelRows.Clear();
        var searchText = _modelSearchEditor.Text;
        if (searchText.Length != _lastModelSearchText.Length || !searchText.SequenceEqual(_lastModelSearchText.AsSpan()))
        {
            _lastModelSearchText = searchText.ToString();
        }

        var query = _lastModelSearchText.Trim();
        var searching = query.Length > 0;
        var visiblePinned = new List<int>();
        for (var i = 0; i < _composerModelInfos.Count; i++)
        {
            if (IsComposerModelPinned(i) && ShowsComposerModel(i, query))
            {
                visiblePinned.Add(i);
            }
        }

        if (visiblePinned.Count > 0)
        {
            _composerModelRows.Add(new ForgeComposerModelRow(
                ForgeComposerModelRowKind.Section,
                "composer_model_section_pinned",
                Loc.Instance["session.composer.pinnedSection"],
                null,
                -1,
                false,
                false,
                true,
                visiblePinned.Count));
            for (var k = 0; k < visiblePinned.Count; k++)
            {
                AddComposerModelRow(visiblePinned[k]);
            }
        }

        // Provider groups in catalogue order, excluding pinned models (listed once in the pinned section).
        var groupOrder = new List<(string ProviderName, string ProviderId)>();
        var groupItems = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < _composerModelInfos.Count; i++)
        {
            var info = _composerModelInfos[i];
            if (IsComposerModelPinned(i))
            {
                continue;
            }

            if (!ShowsComposerModel(i, query))
            {
                continue;
            }

            var groupName = string.IsNullOrWhiteSpace(info.ProviderName) ? "默认供应商" : info.ProviderName;
            if (!groupItems.TryGetValue(groupName, out var list))
            {
                list = [];
                groupItems[groupName] = list;
                groupOrder.Add((groupName, info.ProviderId));
            }

            list.Add(i);
        }

        for (var g = 0; g < groupOrder.Count; g++)
        {
            var groupName = groupOrder[g].ProviderName;
            var items = groupItems[groupName];
            if (items.Count == 0)
            {
                continue;
            }

            var expanded = searching || _expandedModelGroups.Contains(groupName);
            _composerModelRows.Add(new ForgeComposerModelRow(
                ForgeComposerModelRowKind.Group,
                "composer_model_group:" + groupName,
                groupName,
                null,
                -1,
                false,
                false,
                expanded,
                items.Count)
            {
                SeparatorKey = "composer_model_group_sep:" + groupName,
            });
            if (expanded)
            {
                for (var k = 0; k < items.Count; k++)
                {
                    AddComposerModelRow(items[k]);
                }
            }
        }
    }

    private void AddComposerModelRow(int modelIndex)
    {
        var info = _composerModelInfos[modelIndex];
        var selected = IsComposerCurrentModel(modelIndex);
        var pinned = IsComposerModelPinned(modelIndex);
        var label = pinned && info.ProviderName.Length > 0 ? info.ProviderName + "/" + info.ModelId : info.ModelId;
        _composerModelRows.Add(new ForgeComposerModelRow(
            ForgeComposerModelRowKind.Model,
            "composer_model_row:" + modelIndex.ToString(CultureInfo.InvariantCulture) + ":" + info.ModelId,
            label,
            info.MetaText,
            modelIndex,
            selected,
            pinned,
            false,
            0));
    }

    private bool IsComposerCurrentModel(int index)
    {
        if (index < 0 || index >= _composerModelInfos.Count || _selectedModelIndex < 0 || _selectedModelIndex >= _composerModelInfos.Count)
        {
            return false;
        }

        var a = _composerModelInfos[index];
        var b = _composerModelInfos[_selectedModelIndex];
        return string.Equals(a.ModelId, b.ModelId, StringComparison.Ordinal) &&
               (a.ProviderId.Length == 0 || b.ProviderId.Length == 0 || string.Equals(a.ProviderId, b.ProviderId, StringComparison.Ordinal));
    }

    private bool IsComposerModelPinned(int index) =>
        index >= 0 && index < _composerModelInfos.Count && _pinnedModels.Contains(_composerModelInfos[index].ModelId);

    private bool ShowsComposerModel(int index, string query)
    {
        if (index < 0 || index >= _composerModelInfos.Count)
        {
            return false;
        }

        var info = _composerModelInfos[index];
        var pinned = _pinnedModels.Contains(info.ModelId);
        if (_hiddenComposerModels.Contains(info.ModelId) && !IsComposerCurrentModel(index) && !pinned)
        {
            return false;
        }

        return query.Length == 0 ||
               info.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               info.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    [Command]
    private void ComposerModelSearchChanged() => ComposerModelSearchChangedCore();

    private bool ComposerHasModel()
    {
        if (_backend is null)
        {
            return _composerModelInfos.Count > 0;
        }

        return _configuredModels.Count > 0 && _configuredModels.Any(static m => m.IsConfigured);
    }

    private string GetComposerSelectedModelLabel()
    {
        if (_selectedModelIndex < 0 || _selectedModelIndex >= _composerModelInfos.Count)
        {
            return "—";
        }

        return _composerModelInfos[_selectedModelIndex].ModelId;
    }

    private string GetComposerSelectedModelId()
    {
        if (_selectedModelIndex >= 0 && _selectedModelIndex < _composerModelInfos.Count)
        {
            return _composerModelInfos[_selectedModelIndex].ModelId;
        }

        return string.Empty;
    }

    private string GetComposerCopyModelText(int index)
    {
        if (index < 0 || index >= _composerModelInfos.Count)
        {
            return string.Empty;
        }

        var info = _composerModelInfos[index];
        return info.ProviderName.Length > 0
            ? "provider: " + info.ProviderId + " → model: " + info.ModelId
            : "model: " + info.ModelId;
    }

    private ModelInputs? GetComposerCurrentInputs()
    {
        if (_backend is null)
        {
            return null;
        }

        var model = GetComposerCurrentConfiguredModel();
        if (model is null)
        {
            return null;
        }

        return _backend.GetModelMetadata(model).Capabilities?.Inputs;
    }

    private bool ComposerWireCarries(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType))
        {
            return false;
        }

        var model = GetComposerCurrentConfiguredModel();
        if (model is null)
        {
            return true;
        }

        return ProviderAttachments.CanCarry(model.ProviderKind, mediaType);
    }

    // ─── Attachment ingestion and gating ───────────────────────────────────

    private void RefreshComposerAttachmentGate()
    {
        var inputs = GetComposerCurrentInputs();
        var accepts = inputs is not { } known || (known & ModelInputs.Image) != 0;
        _acceptsComposerImages = accepts;

        var blocked = ModelInputs.None;
        if (_attachments.Count > 0)
        {
            for (var i = 0; i < _attachments.Count; i++)
            {
                var att = _attachments[i];
                var type = att.MediaType;
                if (type is null)
                {
                    continue;
                }

                if (att.IsImage)
                {
                    if (!ComposerAllowed(ForgeAttachmentKind.Image, type, inputs))
                    {
                        blocked |= ModelInputs.Image;
                    }
                }
                else if (att.Block is FileBlock)
                {
                    var kind = ForgeAttachmentRules.KindOf((FileBlock)att.Block);
                    if (!ComposerAllowed(kind, type, inputs))
                    {
                        blocked |= ForgeAttachmentRules.Flag(kind);
                    }
                }
            }
        }

        _blockedAttachmentKinds = blocked;
        _blockedAttachmentHint = BuildComposerBlockedHint(blocked);
    }

    private bool ComposerAllowed(ForgeAttachmentKind kind, string mediaType, ModelInputs? inputs) =>
        (inputs is not { } known || (known & ForgeAttachmentRules.Flag(kind)) != 0) && ComposerWireCarries(mediaType);

    private string? ComposerBlockedHint() => _blockedAttachmentHint;

    private static string? BuildComposerBlockedHint(ModelInputs blocked)
    {
        if (blocked == ModelInputs.None)
        {
            return null;
        }

        var kinds = new List<string>(4);
        if ((blocked & ModelInputs.Image) != 0)
        {
            kinds.Add(Loc.Instance["session.attachments.kind.image"]);
        }

        if ((blocked & ModelInputs.Pdf) != 0)
        {
            kinds.Add(Loc.Instance["session.attachments.kind.pdf"]);
        }

        if ((blocked & ModelInputs.Audio) != 0)
        {
            kinds.Add(Loc.Instance["session.attachments.fileType.audio"]);
        }

        if ((blocked & ModelInputs.Video) != 0)
        {
            kinds.Add(Loc.Instance["session.attachments.fileType.video"]);
        }

        return "当前模型或提供商不接受已添加的" + string.Join("、", kinds) + "，移除后才能发送";
    }

    private string? ComposerImageGateHint() => _acceptsComposerImages ? null : Loc.Instance["session.images.modelRejects"];

    private (string CountText, string AccessibleName) GetComposerSubAgentLabels(int count)
    {
        if (count != _composerSubAgentLabelCount)
        {
            _composerSubAgentLabelCount = count;
            _composerSubAgentCountText = count.ToString(CultureInfo.InvariantCulture);
            _composerSubAgentAccessibleName = count > 0
                ? _composerSubAgentCountText + " 个后台任务正在运行"
                : Loc.Instance["subagent.toggleName"];
        }

        return (_composerSubAgentCountText, _composerSubAgentAccessibleName);
    }

    private void DismissComposerAttachmentError() => _attachmentError = null;

    private ForgeAttachmentRejection RefuseComposerAttachment(ForgeAttachmentRejection reason, string message)
    {
        _attachmentError = message;
        _statusMessage = message;
        return reason;
    }

    private static string ComposerAttachmentPathKey(string fullPath)
    {
        try
        {
            return Path.GetFullPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return fullPath;
        }
    }

    private async Task<ForgeAttachmentRejection> AddComposerFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ForgeAttachmentRejection.Unsupported;
        }

        var name = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = path;
        }

        var claimed = ForgeAttachmentRules.KindFromExtension(path);
        if (claimed == ForgeAttachmentKind.Image)
        {
            return await AddComposerImageFileAsync(path).ConfigureAwait(true);
        }

        if (claimed is { } known && known != ForgeAttachmentKind.Text)
        {
            var inputs = GetComposerCurrentInputs();
            if (inputs is { } inputFlags && (inputFlags & ForgeAttachmentRules.Flag(known)) == 0)
            {
                return RefuseComposerAttachment(
                    ForgeAttachmentRejection.ModelRejects,
                    $"{name}：当前模型不接受{AttachmentKindLabel(known)}输入，未添加");
            }
        }

        if (CountComposerFileAttachments() + _composerPreparingFiles >= ForgeAttachmentRules.MaxFilesPerMessage)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.TooMany, $"每条消息最多 {ForgeAttachmentRules.MaxFilesPerMessage} 个文件附件");
        }

        byte[] data;
        _composerPreparingFiles++;
        try
        {
            var limit = ForgeAttachmentRules.ReadLimit(path);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > limit)
            {
                return RefuseComposerAttachment(ForgeAttachmentRejection.TooLarge, $"{name} 超过 {FormatComposerAttachmentSize(limit)} 的上限，未添加");
            }

            data = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.Unsupported, $"无法读取 {name}：{ex.Message}");
        }
        finally
        {
            _composerPreparingFiles--;
        }

        return await AddComposerFileBytesAsync(data, name, path).ConfigureAwait(true);
    }

    private async Task<ForgeAttachmentRejection> AddComposerFileBytesAsync(byte[] data, string name, string? sourcePath)
    {
        var result = await Task.Run(() => PrepareComposerFile(data, name, sourcePath)).ConfigureAwait(true);
        if (result.Rejection != ForgeAttachmentRejection.None)
        {
            return RefuseComposerAttachment(result.Rejection, result.Message ?? (name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）"));
        }

        if (result.Block is null)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.Unsupported, name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）");
        }

        var kind = result.Kind;
        if (kind == ForgeAttachmentKind.Image)
        {
            return await AddComposerPreparedImageAsync(result, name, sourcePath).ConfigureAwait(true);
        }

        var inputs = GetComposerCurrentInputs();
        if (inputs is { } inputFlags && (inputFlags & ForgeAttachmentRules.Flag(kind)) == 0)
        {
            return RefuseComposerAttachment(
                ForgeAttachmentRejection.ModelRejects,
                $"{name}：当前模型不接受{AttachmentKindLabel(kind)}输入，未添加");
        }

        var mediaType = result.MediaType ?? "application/octet-stream";
        if (kind != ForgeAttachmentKind.Text && !ComposerWireCarries(mediaType))
        {
            return RefuseComposerAttachment(
                ForgeAttachmentRejection.WireUnsupported,
                $"{name}：当前提供商的接口无法发送这种{AttachmentKindLabel(kind)}（{mediaType}），未添加");
        }

        var id = "att_file:" + (sourcePath is { Length: > 0 } p ? ComposerAttachmentPathKey(p) : name) + "#" +
                 (++_attachCounter).ToString(CultureInfo.InvariantCulture);

        var caption = ForgeAttachmentRules.Label(name, mediaType) + " · " + FormatComposerAttachmentSize(data.LongLength);
        var icon = kind switch
        {
            ForgeAttachmentKind.Pdf => ForgeIcons.Document,
            ForgeAttachmentKind.Audio => ForgeIcons.Document,
            ForgeAttachmentKind.Video => ForgeIcons.Document,
            _ => ForgeIcons.Document,
        };
        var attachment = new ForgeComposerAttachment(
            id,
            name,
            ForgeAttachmentRules.Label(name, mediaType),
            icon,
            IsImage: false,
            Thumbnail: null,
            Caption: caption,
            Tooltip: name,
            Block: result.Block,
            MediaType: mediaType,
            SourcePath: sourcePath,
            Bytes: data.LongLength);
        _attachments.Add(attachment);
        _attachmentError = null;
        RefreshComposerAttachmentGate();
        ScheduleComposerDraftSave();
        return ForgeAttachmentRejection.None;
    }

    private readonly record struct PreparedComposerFile(
        ForgeAttachmentRejection Rejection,
        string? Message,
        ContentBlock? Block,
        ForgeAttachmentKind Kind,
        string? MediaType,
        ForgePreparedImage? Image);

    private static PreparedComposerFile PrepareComposerFile(byte[] data, string name, string? sourcePath)
    {
        _ = sourcePath;
        var classified = ForgeAttachmentRules.Classify(data, name);
        if (classified is null)
        {
            var claimed = ForgeAttachmentRules.KindFromExtension(name);
            return claimed == ForgeAttachmentKind.Text
                ? new(ForgeAttachmentRejection.NotText, name + " 不是 UTF-8 文本，未添加", null, ForgeAttachmentKind.Text, null, null)
                : new(ForgeAttachmentRejection.Unsupported, name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）", null, ForgeAttachmentKind.Text, null, null);
        }

        var (kind, mediaType) = classified.Value;
        if (kind == ForgeAttachmentKind.Image)
        {
            var imageError = ForgeAttachmentRules.PrepareImage(data, mediaType, out var prepared);
            if (imageError == "tooLarge")
            {
                return new(ForgeAttachmentRejection.TooLarge, name + " 缩放后仍超过 5 MB，未添加", null, kind, mediaType, null);
            }

            if (imageError is not null || prepared is null)
            {
                return new(ForgeAttachmentRejection.Unsupported, name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片", null, kind, mediaType, null);
            }

            var imageBlock = new ImageBlock(prepared.MediaType, Convert.ToBase64String(prepared.Bytes)) { Name = name };
            return new(ForgeAttachmentRejection.None, null, imageBlock, kind, prepared.MediaType, prepared);
        }

        var limit = ForgeAttachmentRules.MaxBytes(kind);
        if (data.LongLength > limit)
        {
            return new(ForgeAttachmentRejection.TooLarge, $"{name} 超过 {FormatComposerAttachmentSize(limit)} 的上限，未添加", null, kind, mediaType, null);
        }

        if (kind == ForgeAttachmentKind.Text)
        {
            if (!ForgeAttachmentRules.TryDecodeText(data, out var text))
            {
                return new(ForgeAttachmentRejection.NotText, name + " 不是 UTF-8 文本，未添加", null, kind, mediaType, null);
            }

            return new(ForgeAttachmentRejection.None, null, Forge.Core.Storage.TextAttachment.Create(name, text), kind, mediaType, null);
        }

        return new(ForgeAttachmentRejection.None, null, new FileBlock(mediaType, Convert.ToBase64String(data), name), kind, mediaType, null);
    }

    private async Task<ForgeAttachmentRejection> AddComposerPreparedImageAsync(PreparedComposerFile result, string name, string? sourcePath)
    {
        if (!_acceptsComposerImages)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.ModelRejects, Loc.Instance["session.images.modelRejects"]);
        }

        if (CountComposerImageAttachments() >= ForgeAttachmentRules.MaxImagesPerMessage)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.TooMany, $"每条消息最多 {ForgeAttachmentRules.MaxImagesPerMessage} 张图片");
        }

        var prepared = result.Image;
        var mediaType = result.MediaType ?? ForgeAttachmentRules.Png;
        if (prepared is null)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.Unsupported, name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片");
        }

        if (!ComposerWireCarries(mediaType))
        {
            return RefuseComposerAttachment(
                ForgeAttachmentRejection.WireUnsupported,
                $"{name}：当前提供商的接口无法发送这种图片（{mediaType}），未添加");
        }

        var id = "att_img:" + (sourcePath is { Length: > 0 } p ? ComposerAttachmentPathKey(p) : name) + "#" +
                 (++_attachCounter).ToString(CultureInfo.InvariantCulture);
        var thumbnail = prepared.ThumbnailRgba is { Length: > 0 } rgba && prepared.ThumbnailWidth > 0 && prepared.ThumbnailHeight > 0
            ? ImageSource.FromPixels(prepared.ThumbnailWidth, prepared.ThumbnailHeight, rgba, 1f)
            : null;
        var bytes = prepared.Bytes;
        var block = result.Block!;
        var attachment = new ForgeComposerAttachment(
            id,
            name,
            Loc.Instance["session.attachments.kind.image"],
            ForgeIcons.Image,
            IsImage: true,
            Thumbnail: thumbnail,
            Caption: ForgeAttachmentRules.Label(string.Empty, mediaType) + " · " + ForgeAttachmentRules.Kilobytes(bytes.LongLength) + " KB",
            Tooltip: name,
            Block: block,
            MediaType: mediaType,
            SourcePath: sourcePath,
            Bytes: bytes.LongLength);
        _attachments.Add(attachment);
        _attachmentError = null;
        RefreshComposerAttachmentGate();
        ScheduleComposerDraftSave();
        return ForgeAttachmentRejection.None;
    }

    private async Task<ForgeAttachmentRejection> AddComposerImageBytesAsync(byte[] data, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Loc.Instance["session.images.clipboardName"];
        }

        if (!_acceptsComposerImages)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.ModelRejects, Loc.Instance["session.images.modelRejects"]);
        }

        if (CountComposerImageAttachments() + _composerPreparingImages >= ForgeAttachmentRules.MaxImagesPerMessage)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.TooMany, $"每条消息最多 {ForgeAttachmentRules.MaxImagesPerMessage} 张图片");
        }

        _composerPreparingImages++;
        PreparedComposerFile result;
        try
        {
            result = await Task.Run(() => PrepareComposerFile(data, name, null)).ConfigureAwait(true);
        }
        finally
        {
            _composerPreparingImages--;
        }

        if (result.Kind != ForgeAttachmentKind.Image || result.Image is null)
        {
            return RefuseComposerAttachment(
                result.Rejection != ForgeAttachmentRejection.None ? result.Rejection : ForgeAttachmentRejection.Unsupported,
                result.Message ?? (name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片"));
        }

        return await AddComposerPreparedImageAsync(result, name, null).ConfigureAwait(true);
    }

    private async Task<ForgeAttachmentRejection> AddComposerImageFileAsync(string path)
    {
        var name = Path.GetFileName(path);
        if (!_acceptsComposerImages)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.ModelRejects, Loc.Instance["session.images.modelRejects"]);
        }

        if (!ForgeAttachmentRules.HasImageExtension(path))
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.Unsupported, name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片");
        }

        if (CountComposerImageAttachments() + _composerPreparingImages >= ForgeAttachmentRules.MaxImagesPerMessage)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.TooMany, $"每条消息最多 {ForgeAttachmentRules.MaxImagesPerMessage} 张图片");
        }

        byte[] data;
        _composerPreparingImages++;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > ForgeAttachmentRules.MaxBytes(ForgeAttachmentKind.Image))
            {
                return RefuseComposerAttachment(ForgeAttachmentRejection.TooLarge, name + " 缩放后仍超过 5 MB，未添加");
            }

            data = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return RefuseComposerAttachment(ForgeAttachmentRejection.Unsupported, $"无法读取 {name}：{ex.Message}");
        }
        finally
        {
            _composerPreparingImages--;
        }

        _composerPreparingImages++;
        PreparedComposerFile result;
        try
        {
            result = await Task.Run(() => PrepareComposerFile(data, name, path)).ConfigureAwait(true);
        }
        finally
        {
            _composerPreparingImages--;
        }
        if (result.Kind != ForgeAttachmentKind.Image || result.Image is null)
        {
            return RefuseComposerAttachment(
                result.Rejection != ForgeAttachmentRejection.None ? result.Rejection : ForgeAttachmentRejection.Unsupported,
                result.Message ?? (name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片"));
        }

        return await AddComposerPreparedImageAsync(result, name, path).ConfigureAwait(true);
    }

    private int CountComposerImageAttachments()
    {
        var count = 0;
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].IsImage)
            {
                count++;
            }
        }

        return count;
    }

    private int CountComposerFileAttachments()
    {
        var count = 0;
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (!_attachments[i].IsImage)
            {
                count++;
            }
        }

        return count;
    }

    private async Task AttachComposerFilesAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (await AddComposerFileAsync(path).ConfigureAwait(true) is ForgeAttachmentRejection.TooMany)
            {
                break;
            }
        }
    }

    private static string AttachmentKindLabel(ForgeAttachmentKind kind) => kind switch
    {
        ForgeAttachmentKind.Pdf => Loc.Instance["session.attachments.kind.pdf"],
        ForgeAttachmentKind.Audio => Loc.Instance["session.attachments.fileType.audio"],
        ForgeAttachmentKind.Video => Loc.Instance["session.attachments.fileType.video"],
        ForgeAttachmentKind.Text => Loc.Instance["session.attachments.kind.text"],
        _ => Loc.Instance["session.attachments.kind.image"],
    };

    private void RemoveComposerAttachment(int index)
    {
        if (index < 0 || index >= _attachments.Count)
        {
            return;
        }

        var att = _attachments[index];
        _attachments.RemoveAt(index);
        if (att.IsImage)
        {
            att.Thumbnail?.Dispose();
        }

        _attachmentError = null;
        RefreshComposerAttachmentGate();
    }

    private async Task OpenComposerAttachmentAsync(int index)
    {
        if (index < 0 || index >= _attachments.Count)
        {
            return;
        }

        await OpenComposerAttachmentBlockAsync(_attachments[index].Block, _attachments[index].Name).ConfigureAwait(true);
    }

    private async Task OpenComposerQueuedAttachmentAsync(int flatIndex)
    {
        if (flatIndex < 0 || flatIndex >= _composerQueuedAttachmentModels.Count)
        {
            return;
        }

        var att = _composerQueuedAttachmentModels[flatIndex];
        await OpenComposerAttachmentBlockAsync(att.Block, att.Name).ConfigureAwait(true);
    }

    private async Task OpenComposerAttachmentBlockAsync(ContentBlock? block, string name)
    {
        if (block is null)
        {
            return;
        }

        if (block is ImageBlock image)
        {
            try
            {
                var source = ImageSource.FromEncoded(Convert.FromBase64String(image.Data));
                _composerImagePreviewVersion++;
                _composerImagePreview?.Dispose();
                _composerImagePreview = source;
                _composerImagePreviewCaption = string.IsNullOrWhiteSpace(image.Name) ? name : image.Name;
                _isComposerImagePreviewOpen = true;
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or NotSupportedException)
            {
                ForgeLog.Warn("composer", "attachment image could not be decoded: " + ex.Message, ex);
                _statusMessage = "无法打开图片：" + ex.Message;
            }

            return;
        }

        string? path;
        try
        {
            var workspace = GetComposerActiveWorkspaceDirectory();
            path = await Task.Run(() => ForgeAttachmentFiles.TryMaterialize(block, workspace)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                                       or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            ForgeLog.Warn("composer", "attachment could not be materialized: " + ex.Message, ex);
            _statusMessage = "无法打开附件：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (block is TextBlock)
        {
            OpenCodeFileTab(path, name);
            return;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            ForgeLog.Warn("composer", "attachment could not be opened: " + ex.Message, ex);
            _statusMessage = "无法打开附件：" + ex.Message;
        }
    }
}
