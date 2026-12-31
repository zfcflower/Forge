using System.Runtime.CompilerServices;
using System.Text;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Standalone Markdown images are drawn as rounded, bordered thumbnails. CushtyUI's Markdown renderer has no image
/// styling hook, so a paragraph made only of images is rewritten into a private code block before parsing and drawn
/// here with the regular image element; every other Markdown construct is left untouched.
/// </summary>
internal static class ForgeMarkdownImages
{
    internal const string FenceLanguage = "forge-image-thumbnails";

    internal readonly record struct Thumbnail(string Alt, string Source, string Target);

    private static readonly ConditionalWeakTable<MarkdownPart, Thumbnail[]> Parsed = new();

    internal static MarkdownDocument Parse(
        string markdown,
        MarkdownDocument? previous = null,
        bool streaming = false,
        bool linkInlineImages = false) =>
        MarkdownDocument.Parse(Transform(markdown, streaming, linkInlineImages), previous, streaming);

    internal static bool Render<TMessage>(
        Ui<TMessage> ui,
        MarkdownPart part,
        long baseId,
        Func<string, ImageSource?>? loadImage,
        Func<string, TMessage>? onOpenImageLink)
        where TMessage : struct
    {
        var images = Parsed.GetValue(part, static value => Decode(value.Code));
        if (images.Length == 0)
        {
            return false;
        }

        var palette = ui.Palette();
        using (ui.Row(id: baseId).FillWidth().WrapItems().Gap(8f).ItemsStart())
        {
            for (var i = 0; i < images.Length; i++)
            {
                var item = images[i];
                var label = item.Alt.Length > 0 ? item.Alt : item.Source;
                var target = item.Target.Length > 0 ? item.Target : item.Source;
                var clickable = onOpenImageLink is not null && target.Length > 0;
                var imageId = baseId + 1 + (i * 2);
                var textId = baseId + 2 + (i * 2);
                var image = loadImage?.Invoke(item.Source);
                if (image is not null)
                {
                    var element = ui.Image(image, id: imageId, label: label)
                        .MaxWidthOfParent(1f)
                        .Fit(ImageFit.Contain)
                        .Radius(6f)
                        .Border(1f, palette.Border)
                        .Fill(palette.SurfaceSubtle);
                    if (item.Alt.Length > 0)
                    {
                        element.Tooltip(item.Alt);
                    }

                    if (clickable)
                    {
                        element.Role(Role.Link)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .OnClick(onOpenImageLink!(target));
                    }
                }
                else if (clickable)
                {
                    using (ui.Row(id: imageId, role: Role.Link, label: label)
                        .SelfStart()
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnClick(onOpenImageLink!(target)))
                    {
                        ui.Text(label)
                            .Id(textId)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(palette.BrandAction)
                            .Wrap();
                    }
                }
                else
                {
                    ui.Text(label)
                        .Id(textId)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(palette.TextSecondary)
                        .Wrap()
                        .MaxWidthOfParent(1f);
                }
            }
        }

        return true;
    }

    private static string Transform(string markdown, bool streaming, bool linkInlineImages)
    {
        if (!markdown.Contains("![", StringComparison.Ordinal))
        {
            return markdown;
        }

        StringBuilder? output = null;
        var index = 0;
        var inFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var canStartBlock = true;
        var candidateActive = false;
        var candidateStandalone = false;
        var candidateStart = 0;
        var candidateEnd = 0;
        var candidateImages = new List<Thumbnail>();
        var lineImages = new List<Thumbnail>();

        while (index < markdown.Length)
        {
            var lineEnd = markdown.IndexOf('\n', index);
            var nextIndex = lineEnd < 0 ? markdown.Length : lineEnd + 1;
            var contentEnd = lineEnd < 0 ? markdown.Length : lineEnd;
            if (contentEnd > index && markdown[contentEnd - 1] == '\r')
            {
                contentEnd--;
            }

            var line = markdown.AsSpan(index, contentEnd - index);
            if (inFence)
            {
                output ??= new StringBuilder(markdown.Length);
                output.Append(markdown, index, nextIndex - index);
                if (TryReadFenceLine(line, out var closeChar, out var closeLength, out var isClosing) &&
                    isClosing &&
                    closeChar == fenceChar &&
                    closeLength >= fenceLength)
                {
                    inFence = false;
                    canStartBlock = true;
                }

                index = nextIndex;
                continue;
            }

            if (TryReadFenceLine(line, out var openChar, out var openLength, out _))
            {
                output ??= new StringBuilder(markdown.Length);
                if (candidateActive)
                {
                    FlushCandidate(output, markdown, candidateStart, candidateEnd, candidateImages, transform: candidateStandalone, linkInlineImages);
                    candidateActive = false;
                    candidateImages.Clear();
                }

                output.Append(markdown, index, nextIndex - index);
                inFence = true;
                fenceChar = openChar;
                fenceLength = openLength;
                canStartBlock = false;
                index = nextIndex;
                continue;
            }

            if (line.Trim().IsEmpty)
            {
                output ??= new StringBuilder(markdown.Length);
                if (candidateActive)
                {
                    FlushCandidate(output, markdown, candidateStart, candidateEnd, candidateImages, transform: candidateStandalone, linkInlineImages);
                    candidateActive = false;
                    candidateImages.Clear();
                }

                output.Append(markdown, index, nextIndex - index);
                canStartBlock = true;
                index = nextIndex;
                continue;
            }

            lineImages.Clear();
            if (TryParseImageOnlyLine(line, lineImages))
            {
                if (candidateActive)
                {
                    candidateImages.AddRange(lineImages);
                    candidateEnd = nextIndex;
                }
                else if (canStartBlock)
                {
                    candidateActive = true;
                    candidateStandalone = true;
                    candidateStart = index;
                    candidateEnd = nextIndex;
                    candidateImages.Clear();
                    candidateImages.AddRange(lineImages);
                }
                else
                {
                    output ??= new StringBuilder(markdown.Length);
                    AppendLine(output, markdown, index, nextIndex, linkInlineImages);
                    canStartBlock = false;
                }

                index = nextIndex;
                continue;
            }

            if (candidateActive)
            {
                output ??= new StringBuilder(markdown.Length);
                FlushCandidate(
                    output,
                    markdown,
                    candidateStart,
                    candidateEnd,
                    candidateImages,
                    transform: candidateStandalone && IsInterruptingBlockLine(line),
                    linkInlineImages);
                candidateActive = false;
                candidateImages.Clear();
            }

            output ??= new StringBuilder(markdown.Length);
            AppendLine(output, markdown, index, nextIndex, linkInlineImages);
            canStartBlock = IsAtxHeading(line);
            index = nextIndex;
        }

        if (candidateActive)
        {
            output ??= new StringBuilder(markdown.Length);
            FlushCandidate(output, markdown, candidateStart, candidateEnd, candidateImages, transform: candidateStandalone && !streaming, linkInlineImages);
        }

        return output?.ToString() ?? markdown;
    }

    private static void FlushCandidate(
        StringBuilder output,
        string markdown,
        int start,
        int end,
        List<Thumbnail> images,
        bool transform,
        bool linkInlineImages)
    {
        if (!transform || images.Count == 0)
        {
            var cursor = start;
            while (cursor < end)
            {
                var lineEnd = markdown.IndexOf('\n', cursor);
                var next = lineEnd < 0 || lineEnd >= end ? end : lineEnd + 1;
                AppendLine(output, markdown, cursor, next, linkInlineImages);
                cursor = next;
            }

            return;
        }

        output.Append("```").Append(FenceLanguage).Append('\n');
        for (var i = 0; i < images.Count; i++)
        {
            var item = images[i];
            output.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Alt)))
                .Append('|')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Source)))
                .Append('|')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Target)))
                .Append('\n');
        }

        output.Append("```");
        if (end > start && markdown[end - 1] == '\n')
        {
            output.Append('\n');
        }
    }

    private static void AppendLine(StringBuilder output, string markdown, int start, int end, bool linkInlineImages)
    {
        if (!linkInlineImages)
        {
            output.Append(markdown, start, end - start);
            return;
        }

        var contentEnd = end;
        if (contentEnd > start && markdown[contentEnd - 1] == '\n')
        {
            contentEnd--;
        }

        if (contentEnd > start && markdown[contentEnd - 1] == '\r')
        {
            contentEnd--;
        }

        AppendLineWithImageLinks(output, markdown.AsSpan(start, contentEnd - start));
        output.Append(markdown, contentEnd, end - contentEnd);
    }

    /// <summary>
    /// Wraps inline images of one text line in links to their own destination so clicking them is reported as a link
    /// click. Escaped characters, inline code and existing links are left as they are.
    /// </summary>
    private static void AppendLineWithImageLinks(StringBuilder output, ReadOnlySpan<char> line)
    {
        var index = 0;
        while (index < line.Length)
        {
            var c = line[index];
            if (c == '\\' && index + 1 < line.Length)
            {
                output.Append(line.Slice(index, 2));
                index += 2;
                continue;
            }

            if (c == '`')
            {
                var run = 1;
                while (index + run < line.Length && line[index + run] == '`')
                {
                    run++;
                }

                var close = FindBacktickRun(line, index + run, run);
                if (close < 0)
                {
                    output.Append(line.Slice(index, run));
                    index += run;
                    continue;
                }

                var end = close + run;
                output.Append(line.Slice(index, end - index));
                index = end;
                continue;
            }

            if (c == '[' && TryCopyWholeLink(line, index, output, out var afterLink))
            {
                index = afterLink;
                continue;
            }

            if (c == '!' && TryParseBareImage(line, index, line.Length, out var imageEnd, out _, out var destination))
            {
                output.Append('[');
                output.Append(line.Slice(index, imageEnd - index));
                output.Append("](");
                if (destination.IndexOfAny([' ', '\t', '(', ')']) >= 0)
                {
                    output.Append('<').Append(destination).Append('>');
                }
                else
                {
                    output.Append(destination);
                }

                output.Append(')');
                index = imageEnd;
                continue;
            }

            output.Append(c);
            index++;
        }
    }

    private static int FindBacktickRun(ReadOnlySpan<char> line, int start, int runLength)
    {
        for (var i = start; i < line.Length;)
        {
            if (line[i] != '`')
            {
                i++;
                continue;
            }

            var run = 1;
            while (i + run < line.Length && line[i + run] == '`')
            {
                run++;
            }

            if (run == runLength)
            {
                return i;
            }

            i += run;
        }

        return -1;
    }

    private static bool TryCopyWholeLink(ReadOnlySpan<char> line, int start, StringBuilder output, out int after)
    {
        after = start;
        var close = FindClosingBracket(line, start, line.Length);
        if (close < 0 || close + 1 >= line.Length || line[close + 1] != '(' ||
            !TryReadDestination(line, close + 1, line.Length, out _, out after))
        {
            return false;
        }

        output.Append(line.Slice(start, after - start));
        return true;
    }

    private static Thumbnail[] Decode(string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return [];
        }

        var lines = code.Split(['\n'], StringSplitOptions.RemoveEmptyEntries);
        var images = new List<Thumbnail>(lines.Length);
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            var first = line.IndexOf('|');
            if (first < 0)
            {
                continue;
            }

            var second = line.IndexOf('|', first + 1);
            if (second < 0)
            {
                continue;
            }

            if (TryDecodeField(line[..first], out var alt) &&
                TryDecodeField(line[(first + 1)..second], out var source) &&
                TryDecodeField(line[(second + 1)..], out var target) &&
                source.Length > 0)
            {
                images.Add(new Thumbnail(alt, source, target));
            }
        }

        return images.Count == 0 ? [] : [.. images];
    }

    private static bool TryDecodeField(string encoded, out string value)
    {
        if (encoded.Length == 0)
        {
            value = string.Empty;
            return true;
        }

        try
        {
            value = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return true;
        }
        catch (FormatException)
        {
            value = string.Empty;
            return false;
        }
    }

    private static bool TryParseImageOnlyLine(ReadOnlySpan<char> line, List<Thumbnail> images)
    {
        // The rewritten fence is emitted unindented, so an indented line (for example a list item's paragraph) is left
        // to the Markdown renderer instead of being hoisted out of its container.
        if (line.IsEmpty || line[0] is ' ' or '\t')
        {
            return false;
        }

        var index = 0;
        var before = images.Count;
        while (index < line.Length)
        {
            while (index < line.Length && char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (index >= line.Length)
            {
                break;
            }

            if (line[index] == '[')
            {
                if (!TryParseLinkedImage(line, index, images, out index))
                {
                    images.RemoveRange(before, images.Count - before);
                    return false;
                }

                continue;
            }

            if (!TryParseBareImage(line, index, line.Length, out var next, out var alt, out var source))
            {
                images.RemoveRange(before, images.Count - before);
                return false;
            }

            images.Add(new Thumbnail(alt, source, source));
            index = next;
        }

        return images.Count > before;
    }

    private static bool TryParseLinkedImage(ReadOnlySpan<char> line, int start, List<Thumbnail> images, out int end)
    {
        end = start;
        var closeBracket = FindClosingBracket(line, start, line.Length);
        if (closeBracket < 0 || closeBracket + 1 >= line.Length || line[closeBracket + 1] != '(')
        {
            return false;
        }

        var before = images.Count;
        var inner = start + 1;
        while (inner < closeBracket && char.IsWhiteSpace(line[inner]))
        {
            inner++;
        }

        while (inner < closeBracket)
        {
            if (line[inner] != '!' || !TryParseBareImage(line, inner, closeBracket, out var next, out var alt, out var source))
            {
                images.RemoveRange(before, images.Count - before);
                return false;
            }

            images.Add(new Thumbnail(alt, source, string.Empty));
            inner = next;
            while (inner < closeBracket && char.IsWhiteSpace(line[inner]))
            {
                inner++;
            }
        }

        if (images.Count == before || !TryReadDestination(line, closeBracket + 1, line.Length, out var target, out end))
        {
            images.RemoveRange(before, images.Count - before);
            return false;
        }

        for (var i = before; i < images.Count; i++)
        {
            images[i] = images[i] with { Target = target };
        }

        return true;
    }

    private static bool TryParseBareImage(
        ReadOnlySpan<char> line,
        int start,
        int limit,
        out int end,
        out string alt,
        out string source)
    {
        end = start;
        alt = string.Empty;
        source = string.Empty;
        if (start + 1 >= limit || line[start] != '!' || line[start + 1] != '[')
        {
            return false;
        }

        var closeBracket = FindClosingBracket(line, start + 1, limit);
        if (closeBracket < 0 || closeBracket + 1 >= limit || line[closeBracket + 1] != '(')
        {
            return false;
        }

        if (!TryReadDestination(line, closeBracket + 1, limit, out source, out end))
        {
            return false;
        }

        alt = line.Slice(start + 2, closeBracket - start - 2).ToString();
        return true;
    }

    private static int FindClosingBracket(ReadOnlySpan<char> line, int open, int limit)
    {
        var depth = 0;
        for (var index = open; index < limit; index++)
        {
            var c = line[index];
            if (c == '\\' && index + 1 < limit)
            {
                index++;
                continue;
            }

            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static bool TryReadDestination(ReadOnlySpan<char> line, int openParen, int limit, out string destination, out int after)
    {
        destination = string.Empty;
        after = openParen;
        var close = FindClosingParen(line, openParen, limit);
        if (close < 0)
        {
            return false;
        }

        var inner = line.Slice(openParen + 1, close - openParen - 1).Trim();
        if (inner.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<char> target;
        if (inner[0] == '<')
        {
            var greater = inner.IndexOf('>');
            if (greater <= 1)
            {
                return false;
            }

            target = inner[1..greater];
        }
        else
        {
            var destinationEnd = 0;
            var parenDepth = 0;
            while (destinationEnd < inner.Length)
            {
                var c = inner[destinationEnd];
                if (c == '\\' && destinationEnd + 1 < inner.Length)
                {
                    destinationEnd += 2;
                    continue;
                }

                if (c == '(')
                {
                    parenDepth++;
                }
                else if (c == ')')
                {
                    if (parenDepth == 0)
                    {
                        break;
                    }

                    parenDepth--;
                }
                else if (char.IsWhiteSpace(c) && parenDepth == 0)
                {
                    break;
                }

                destinationEnd++;
            }

            target = inner[..destinationEnd];
        }

        if (target.IsEmpty)
        {
            return false;
        }

        destination = target.ToString();
        after = close + 1;
        return true;
    }

    private static int FindClosingParen(ReadOnlySpan<char> line, int openParen, int limit)
    {
        var depth = 1;
        var inAngle = false;
        for (var index = openParen + 1; index < limit; index++)
        {
            var c = line[index];
            if (c == '\\' && index + 1 < limit)
            {
                index++;
                continue;
            }

            if (c == '<')
            {
                inAngle = true;
                continue;
            }

            if (c == '>' && inAngle)
            {
                inAngle = false;
                continue;
            }

            if (inAngle)
            {
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static bool TryReadFenceLine(ReadOnlySpan<char> line, out char fenceChar, out int fenceLength, out bool isClosing)
    {
        fenceChar = '\0';
        fenceLength = 0;
        isClosing = false;
        var offset = 0;
        while (offset < line.Length && offset < 3 && line[offset] == ' ')
        {
            offset++;
        }

        if (offset >= line.Length || line[offset] is not ('`' or '~'))
        {
            return false;
        }

        var c = line[offset];
        var start = offset;
        while (offset < line.Length && line[offset] == c)
        {
            offset++;
        }

        var count = offset - start;
        if (count < 3)
        {
            return false;
        }

        fenceChar = c;
        fenceLength = count;
        isClosing = line[offset..].Trim().IsEmpty;
        return true;
    }

    private static bool IsInterruptingBlockLine(ReadOnlySpan<char> line)
    {
        var index = 0;
        while (index < line.Length && index < 3 && line[index] == ' ')
        {
            index++;
        }

        if (index >= line.Length)
        {
            return false;
        }

        var c = line[index];
        if (c == '#')
        {
            return IsAtxHeading(line);
        }

        if (c == '>')
        {
            return true;
        }

        if (c is '-' or '+' or '*')
        {
            return index + 1 < line.Length && char.IsWhiteSpace(line[index + 1]);
        }

        if (char.IsAsciiDigit(c))
        {
            var digitEnd = index;
            while (digitEnd < line.Length && digitEnd - index < 9 && char.IsAsciiDigit(line[digitEnd]))
            {
                digitEnd++;
            }

            return digitEnd < line.Length &&
                   (line[digitEnd] == '.' || line[digitEnd] == ')') &&
                   digitEnd + 1 < line.Length &&
                   char.IsWhiteSpace(line[digitEnd + 1]);
        }

        return false;
    }

    private static bool IsAtxHeading(ReadOnlySpan<char> line)
    {
        var index = 0;
        while (index < line.Length && index < 3 && line[index] == ' ')
        {
            index++;
        }

        var hashes = 0;
        while (index < line.Length && line[index] == '#' && hashes < 7)
        {
            hashes++;
            index++;
        }

        return hashes is >= 1 and <= 6 && (index >= line.Length || char.IsWhiteSpace(line[index]));
    }
}
