#nullable enable
using Forge.Abstractions;
using Forge.App.ViewModels;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class AttachmentStrings
{
    public static LocText ModelRejects(string name, AttachmentKind kind) => SessionAttachmentsModelRejectsText(name, KindName(kind));

    public static LocText WireUnsupported(string name, AttachmentKind kind, string mediaType) =>
        SessionAttachmentsWireUnsupportedText(name, KindName(kind), mediaType);

    public static LocText TooLarge(string name, long limitBytes) => SessionAttachmentsTooLargeText(name, Size(limitBytes));

    // LocText, like TooLarge above: the same sentence is the inline reason under the input and the body of the warning toast.
    public static LocText TooMany => SessionAttachmentsTooManyText(TextFormat.Number(FileAttachmentRules.MaxFilesPerMessage));

    public static string Count(int count) => SessionAttachmentsCount(TextFormat.Number(count));

    /// <summary>The hint while attachments block sending: the kinds the current model or provider refuses.</summary>
    public static LocText Blocked(ModelInputs kinds) => SessionAttachmentsBlockedText(KindList(kinds));

    /// <summary>"PDF · 12 KB": the kind's short label and the size.</summary>
    public static string Caption(string label, long bytes) => SessionAttachmentsCaption(label, Size(bytes));

    /// <summary>A size for captions and limits: whole KB under one MB, whole MB from there (rounded up, never zero).</summary>
    public static string Size(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            var megabytes = (bytes + 1024 * 1024 - 1) / (1024 * 1024);
            return TextFormat.Number(megabytes) + " MB";
        }

        return TextFormat.Number(Math.Max(1, (bytes + 1023) / 1024)) + " KB";
    }

    /// <summary>The localized name of a kind, resolved when the enclosing text is resolved.</summary>
    public static LocText KindName(AttachmentKind kind) => new(kind switch
    {
        AttachmentKind.Image => Keys.SessionAttachmentsKindImage,
        AttachmentKind.Pdf => Keys.SessionAttachmentsKindPdf,
        AttachmentKind.Audio => Keys.SessionAttachmentsKindAudio,
        AttachmentKind.Video => Keys.SessionAttachmentsKindVideo,
        _ => Keys.SessionAttachmentsKindText,
    });

    private static LocText KindList(ModelInputs kinds)
    {
        var parts = new List<object?>(4);
        Add(ModelInputs.Image, AttachmentKind.Image);
        Add(ModelInputs.Pdf, AttachmentKind.Pdf);
        Add(ModelInputs.Audio, AttachmentKind.Audio);
        Add(ModelInputs.Video, AttachmentKind.Video);
        return parts.Count switch
        {
            0 => KindName(AttachmentKind.Text),
            1 => SessionAttachmentsKindJoin1Text(parts[0]),
            2 => SessionAttachmentsKindJoin2Text(parts[0], parts[1]),
            3 => SessionAttachmentsKindJoin3Text(parts[0], parts[1], parts[2]),
            _ => SessionAttachmentsKindJoin4Text(parts[0], parts[1], parts[2], parts[3]),
        };

        void Add(ModelInputs flag, AttachmentKind kind)
        {
            if ((kinds & flag) != 0)
            {
                parts.Add(KindName(kind));
            }
        }
    }

}