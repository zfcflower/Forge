#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ImageStrings
{
    // The four refusal bodies are LocText, not resolved strings: the same text is the inline reason under the input and the
    // body of the warning toast, and the toast re-renders on a language switch.
    public static LocText TooMany => SessionImagesTooManyText(ImagesMax());

    public static LocText TooLarge(string name) => SessionImagesTooLargeText(name, ImagesMaxMegabytes());

    public static string Count(int count) => SessionImagesCount(TextFormat.Number(count));

    /// <summary>"PNG · 123 KB": the format's short name and the encoded size.</summary>
    public static string Caption(string mediaType, long kilobytes)
    {
        var slash = mediaType.IndexOf('/');
        var name = (slash < 0 ? mediaType : mediaType[(slash + 1)..]).ToUpperInvariant();
        return SessionImagesCaption(name, TextFormat.Number(kilobytes));
    }

    private static string ImagesMax() => TextFormat.Number(Forge.App.ViewModels.ImageAttachmentRules.MaxImagesPerMessage);

    private static string ImagesMaxMegabytes() =>
        TextFormat.Number(Forge.App.ViewModels.ImageAttachmentRules.MaxEncodedBytes / (1024 * 1024));

}