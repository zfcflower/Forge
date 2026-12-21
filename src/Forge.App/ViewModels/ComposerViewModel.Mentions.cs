using System.Text;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.IO;

namespace Forge.App.ViewModels;

/// <summary>
/// Composer mention state and materialization: picked <c>@</c> tokens are tracked in the draft and turned into structured
/// content blocks only when the message leaves the composer. Materialized file bytes and skill text are kept by the blocks
/// so a queued, restarted, forked or reverted message never reads the workspace again at model-request time.
/// </summary>
internal sealed partial class ComposerViewModel
{
    /// <summary>Reconciles picked mentions with <paramref name="text"/> (the current draft text).</summary>
    private void ReconcileMentions(string text)
    {
        if (string.Equals(lastText, text, StringComparison.Ordinal))
        {
            return;
        }

        var before = pickedMentions.Count;
        ComposerMentions.Reconcile(pickedMentions, lastText, text);
        lastText = text;
        if (pickedMentions.Count != before)
        {
            NotifyPickedMentionsChanged();
        }
    }

    private void NotifyPickedMentionsChanged()
    {
        OnPropertyChanged(nameof(PickedMentionCount));
        OnPropertyChanged(nameof(HasPickedMentions));
        OnPropertyChanged(nameof(PickedMentionHint));
    }

    /// <summary>The picked mentions as they stand against <paramref name="text"/> (a snapshot for carry, revert and draft persistence).</summary>
    internal IReadOnlyList<PickedMention> SnapshotMentions(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReconcileMentions(text);
        return [.. pickedMentions];
    }

    /// <summary>Returns the picked mentions against <paramref name="text"/> and clears them from the composer.</summary>
    internal IReadOnlyList<PickedMention> TakePickedMentions(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReconcileMentions(text);
        var taken = new List<PickedMention>(pickedMentions);
        if (pickedMentions.Count > 0)
        {
            pickedMentions.Clear();
            NotifyPickedMentionsChanged();
        }

        return taken;
    }

    internal void ClearPickedMentions()
    {
        lastText = string.Empty;
        if (pickedMentions.Count == 0)
        {
            return;
        }

        pickedMentions.Clear();
        NotifyPickedMentionsChanged();
    }

    /// <summary>Replaces the picked state with a restored snapshot validated against <paramref name="text"/>.</summary>
    internal void RestorePickedMentions(IReadOnlyList<PickedMention>? mentions, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        pickedMentions.Clear();
        lastText = text;
        if (mentions is { Count: > 0 })
        {
            foreach (var mention in mentions)
            {
                if (ComposerMentions.IsValid(mention, text))
                {
                    pickedMentions.Add(mention);
                }
            }

            pickedMentions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        }

        NotifyPickedMentionsChanged();
    }

    /// <summary>Replaces the picked state from structured mention blocks restored with a draft.</summary>
    internal void RestoreMentionBlocks(IReadOnlyList<ContentBlock>? blocks, string text, int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        RestorePickedMentions(ComposerMentions.RestoreFromBlocks(blocks, text, offset), text);
    }

    /// <summary>Adds structured mention blocks after an appended message (withdrawing a queued chip).</summary>
    internal void AppendMentionBlocks(IReadOnlyList<ContentBlock>? blocks, string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        lastText = text;
        var restored = ComposerMentions.RestoreFromBlocks(blocks, text, offset);
        if (restored.Count == 0)
        {
            return;
        }

        pickedMentions.AddRange(restored);
        pickedMentions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        NotifyPickedMentionsChanged();
    }

    /// <summary>
    /// Reconciles the picked mentions against <paramref name="text"/>, materializes them into structured mention blocks,
    /// and clears the picked state on success. When a file or skill cannot be materialized the refusal is reported and the
    /// picked state is kept, returning null so the caller can keep the draft.
    /// </summary>
    internal IReadOnlyList<ContentBlock>? TryTakeMentionBlocks(string text, string? expandedText = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReconcileMentions(text);
        var finalText = expandedText ?? text;
        if (pickedMentions.Count == 0)
        {
            lastText = finalText;
            return [];
        }

        var mentions = string.Equals(finalText, text, StringComparison.Ordinal)
            ? pickedMentions
            : ComposerMentions.RemapToText(pickedMentions, text, finalText);
        var blocks = new List<ContentBlock>(mentions.Count + 1);
        List<SessionMentionRef>? sessionRefs = null;
        HashSet<string>? preparedSkills = null;
        foreach (var mention in mentions)
        {
            switch (mention.Kind)
            {
                case PickedMentionKind.Session:
                    (sessionRefs ??= []).Add(new SessionMentionRef(
                        mention.Id,
                        mention.Name,
                        mention.Token,
                        mention.ToPromptMention()));
                    break;
                case PickedMentionKind.Agent:
                    blocks.Add(new AgentMentionBlock(mention.Name) { Mention = mention.ToPromptMention() });
                    break;
                case PickedMentionKind.Skill:
                    if (!TryBuildSkillBlock(mention, preparedSkills ??= new(StringComparer.OrdinalIgnoreCase), out var skillBlock))
                    {
                        return null;
                    }

                    blocks.Add(skillBlock);
                    break;
                case PickedMentionKind.File:
                    if (!TryBuildFileBlock(mention, out var fileBlock))
                    {
                        return null;
                    }

                    blocks.Add(fileBlock);
                    break;
            }
        }

        if (sessionRefs is { Count: > 0 })
        {
            blocks.Add(new SessionMentionBlock(sessionRefs));
        }

        pickedMentions.Clear();
        lastText = finalText;
        NotifyPickedMentionsChanged();
        return blocks;
    }

    private bool TryBuildSkillBlock(
        PickedMention mention,
        HashSet<string> prepared,
        out SkillMentionBlock block)
    {
        block = null!;
        var promptMention = mention.ToPromptMention();
        string text;
        if (prepared.Add(mention.Id))
        {
            if (mention.Materialized is SkillMentionBlock existing && existing.Text.Length > 0)
            {
                text = existing.Text;
            }
            else if (TryPrepareSkillText(mention, out var preparedText))
            {
                text = preparedText;
            }
            else
            {
                return false;
            }
        }
        else
        {
            text = string.Empty;
        }

        block = mention.Materialized is SkillMentionBlock materialized && string.Equals(materialized.Text, text, StringComparison.Ordinal)
            ? materialized with { Mention = promptMention }
            : new SkillMentionBlock(mention.Id, mention.Name, text) { Mention = promptMention };
        return true;
    }

    private bool TryPrepareSkillText(PickedMention mention, out string text)
    {
        text = string.Empty;
        var path = mention.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            skills ??= LoadSkills();
            foreach (var skill in skills)
            {
                if (skill.IsSkill && string.Equals(skill.Id, mention.Id, StringComparison.OrdinalIgnoreCase))
                {
                    path = skill.Path;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return RefuseMention(
                AttachmentRejection.Unsupported,
                AttachmentStrings.SessionAttachmentsUnsupportedText(mention.Name));
        }

        string body;
        try
        {
            body = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return RefuseMention(
                AttachmentRejection.Unsupported,
                ImageStrings.SessionImagesReadFailedText(mention.Name, exception.Message));
        }

        text = ComposerMentions.BuildSkillText(mention.Name, body, path);
        return true;
    }

    private bool TryBuildFileBlock(PickedMention mention, out FileMentionBlock block)
    {
        block = null!;
        var promptMention = mention.ToPromptMention();
        if (mention.Materialized is FileMentionBlock cached)
        {
            block = cached with { Mention = promptMention };
            return true;
        }

        var relative = mention.Path ?? mention.Id;
        if (string.IsNullOrWhiteSpace(relative))
        {
            return RefuseMention(
                AttachmentRejection.Unsupported,
                AttachmentStrings.SessionAttachmentsUnsupportedText(mention.Name));
        }

        string full;
        try
        {
            full = WorkspacePath.Resolve(workspace, relative);
        }
        catch (WorkspacePathException exception)
        {
            return RefuseMention(
                AttachmentRejection.Unsupported,
                ImageStrings.SessionImagesReadFailedText(mention.Name, exception.Message));
        }

        try
        {
            if (Directory.Exists(full))
            {
                var directories = new List<string>();
                foreach (var directory in Directory.GetDirectories(full))
                {
                    directories.Add(Path.GetFileName(directory) + "/");
                }

                var files = new List<string>();
                foreach (var file in Directory.GetFiles(full))
                {
                    files.Add(Path.GetFileName(file));
                }

                directories.Sort(StringComparer.OrdinalIgnoreCase);
                files.Sort(StringComparer.OrdinalIgnoreCase);
                var entries = new List<string>(directories.Count + files.Count);
                entries.AddRange(directories);
                entries.AddRange(files);
                var directoryBytes = Encoding.UTF8.GetBytes(string.Join('\n', entries));
                block = new FileMentionBlock(
                    mention.Name,
                    ComposerMentions.DirectoryMime,
                    Convert.ToBase64String(directoryBytes),
                    mention.Id)
                {
                    Mention = promptMention,
                };
                return true;
            }

            if (!File.Exists(full))
            {
                return RefuseMention(
                    AttachmentRejection.Unsupported,
                    AttachmentStrings.SessionAttachmentsUnsupportedText(mention.Name));
            }

            var info = new FileInfo(full);
            if (info.Length > ComposerMentions.MaxMentionFileBytes)
            {
                return RefuseMention(
                    AttachmentRejection.TooLarge,
                    AttachmentStrings.TooLarge(mention.Name, ComposerMentions.MaxMentionFileBytes));
            }

            var data = File.ReadAllBytes(full);
            if (FileAttachmentRules.Classify(data, full) is not { } classified)
            {
                return RefuseMention(
                    AttachmentRejection.Unsupported,
                    AttachmentStrings.SessionAttachmentsUnsupportedText(mention.Name));
            }

            var (kind, mediaType) = classified;
            if (kind == AttachmentKind.Text)
            {
                if (!FileAttachmentRules.TryDecodeText(data, out var text))
                {
                    return RefuseMention(
                        AttachmentRejection.NotText,
                        AttachmentStrings.SessionAttachmentsNotTextText(mention.Name));
                }

                if (mention.LineStart > 0)
                {
                    text = ComposerMentions.SliceLines(text, mention.LineStart, mention.LineEnd);
                }

                var bytes = Encoding.UTF8.GetBytes(text);
                block = new FileMentionBlock(
                    mention.Name,
                    "text/plain",
                    Convert.ToBase64String(bytes),
                    mention.Id)
                {
                    Mention = promptMention,
                };
                return true;
            }

            if (GateByModel(kind, mention.Name) is not null)
            {
                return false;
            }

            if (!WireCarries(mediaType))
            {
                return RefuseMention(
                    AttachmentRejection.WireUnsupported,
                    AttachmentStrings.WireUnsupported(mention.Name, kind, mediaType));
            }

            var max = Math.Min(FileAttachmentRules.MaxBytes(kind), ComposerMentions.MaxMentionFileBytes);
            if (data.LongLength > max)
            {
                return RefuseMention(AttachmentRejection.TooLarge, AttachmentStrings.TooLarge(mention.Name, max));
            }

            if (kind == AttachmentKind.Image)
            {
                try
                {
                    var prepared = imageCodec.Prepare(data, mediaType);
                    block = new FileMentionBlock(
                        mention.Name,
                        prepared.MediaType,
                        Convert.ToBase64String(prepared.Bytes),
                        mention.Id)
                    {
                        Mention = promptMention,
                    };
                    return true;
                }
                catch (ImageTooLargeException)
                {
                    return RefuseMention(AttachmentRejection.TooLarge, ImageStrings.TooLarge(mention.Name));
                }
                catch (InvalidDataException)
                {
                    return RefuseMention(
                        AttachmentRejection.Unsupported,
                        ImageStrings.SessionImagesUnsupportedText(mention.Name));
                }
            }

            block = new FileMentionBlock(mention.Name, mediaType, Convert.ToBase64String(data), mention.Id)
            {
                Mention = promptMention,
            };
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return RefuseMention(
                AttachmentRejection.Unsupported,
                ImageStrings.SessionImagesReadFailedText(mention.Name, exception.Message));
        }
    }

    private bool RefuseMention(AttachmentRejection reason, LocText message)
    {
        RefuseWithToast(reason, message);
        return false;
    }
}
