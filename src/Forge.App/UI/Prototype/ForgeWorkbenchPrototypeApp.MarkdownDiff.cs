using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Imaging;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private enum ChangesMarkdownItemKind : byte
    {
        Bar,
        Deleted,
        Block,
        Gap,
    }

    private sealed class ChangesMarkdownBlock
    {
        public required int StartLine { get; init; }
        public required int EndLine { get; init; }
        public required bool IsHeading { get; init; }
        public required string HeadingText { get; init; }
        public required MarkdownDocument? Document { get; init; }

        public bool Intersects(int firstLine, int lastLine) => StartLine <= lastLine && EndLine >= firstLine;
    }

    private sealed record ChangesMarkdownItem(
        ChangesMarkdownItemKind Kind,
        ChangesMarkdownBlock? Block = null,
        bool Changed = false,
        int BlockIndex = -1,
        string GapLabel = "");

    private sealed class ChangesMarkdownFoldInfo
    {
        public required string Label { get; init; }
        public required string Section { get; init; }
    }

    private sealed class ChangesMarkdownPlan
    {
        public required List<ChangesMarkdownItem> Items { get; init; }
        public required Dictionary<int, ChangesMarkdownFoldInfo> Folds { get; init; }
    }

    private static ChangesMarkdownPlan BuildChangesMarkdownPlan(FileDiff diff, IReadOnlyList<ChangeBlock> blocks)
    {
        var changes = new List<(ChangeBlock Block, int Index)>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++)
        {
            changes.Add((blocks[i], i));
        }

        var items = new List<ChangesMarkdownItem>();
        var consumed = new bool[changes.Count];
        var previousEnd = 0;
        var firstSegment = true;
        for (var h = 0; h < diff.Hunks.Count; h++)
        {
            var hunk = diff.Hunks[h];
            var newLines = new List<string>(hunk.Lines.Count);
            var startNew = hunk.NewCount == 0 ? hunk.NewStart + 1 : hunk.NewStart;
            var seenFirst = false;
            for (var l = 0; l < hunk.Lines.Count; l++)
            {
                var line = hunk.Lines[l];
                if (line.Kind == Forge.Workspace.DiffLineKind.Removed)
                {
                    continue;
                }

                if (!seenFirst)
                {
                    startNew = line.NewLineNumber;
                    seenFirst = true;
                }

                newLines.Add(line.Text);
            }

            if (!firstSegment && startNew - previousEnd - 1 > 0)
            {
                var gap = startNew - previousEnd - 1;
                items.Add(new ChangesMarkdownItem(
                    ChangesMarkdownItemKind.Gap,
                    GapLabel: string.Create(CultureInfo.InvariantCulture, $"{gap} 行未显示")));
            }

            firstSegment = false;
            previousEnd = startNew + newLines.Count - 1;

            var markdownBlocks = SplitChangesMarkdownBlocks(newLines, startNew);
            var changed = new bool[markdownBlocks.Count];
            var anchors = new List<(ChangeBlock Block, int Index)>?[markdownBlocks.Count + 1];
            for (var ci = 0; ci < changes.Count; ci++)
            {
                var (change, blockIndex) = changes[ci];
                if (consumed[ci] || !ChangeBlockBelongsToHunk(hunk, change))
                {
                    continue;
                }

                consumed[ci] = true;
                var anchor = -1;
                if (change.NewCount > 0)
                {
                    for (var k = 0; k < markdownBlocks.Count; k++)
                    {
                        if (markdownBlocks[k].Intersects(change.NewStart, change.NewEnd))
                        {
                            changed[k] = true;
                            if (anchor < 0)
                            {
                                anchor = k;
                            }
                        }
                    }
                }

                if (anchor < 0)
                {
                    var after = change.NewCount > 0 ? change.NewStart - 1 : change.NewStart;
                    anchor = markdownBlocks.Count;
                    for (var k = 0; k < markdownBlocks.Count; k++)
                    {
                        if (markdownBlocks[k].EndLine > after)
                        {
                            anchor = k;
                            if (change.OldCount > 0 && after >= 1 && markdownBlocks[k].StartLine <= after)
                            {
                                changed[k] = true;
                            }

                            break;
                        }
                    }
                }

                (anchors[anchor] ??= []).Add((change, blockIndex));
            }

            for (var k = 0; k <= markdownBlocks.Count; k++)
            {
                if (anchors[k] is { } list)
                {
                    for (var a = 0; a < list.Count; a++)
                    {
                        var (change, blockIndex) = list[a];
                        items.Add(new ChangesMarkdownItem(
                            ChangesMarkdownItemKind.Bar,
                            BlockIndex: blockIndex));
                        if (change.OldCount > 0)
                        {
                            var removedBlocks = SplitChangesMarkdownBlocks(change.OldLines, Math.Max(1, change.OldStart));
                            for (var r = 0; r < removedBlocks.Count; r++)
                            {
                                items.Add(new ChangesMarkdownItem(
                                    ChangesMarkdownItemKind.Deleted,
                                    Block: removedBlocks[r]));
                            }
                        }
                    }
                }

                if (k < markdownBlocks.Count)
                {
                    items.Add(new ChangesMarkdownItem(
                        ChangesMarkdownItemKind.Block,
                        Block: markdownBlocks[k],
                        Changed: changed[k]));
                }
            }
        }

        return new ChangesMarkdownPlan
        {
            Items = items,
            Folds = BuildChangesMarkdownFolds(items),
        };
    }

    private static bool ChangeBlockBelongsToHunk(DiffHunk hunk, ChangeBlock change)
    {
        if (change.NewCount > 0)
        {
            return change.NewStart >= hunk.NewStart && change.NewStart <= Math.Max(hunk.NewEnd, hunk.NewStart);
        }

        if (change.OldCount > 0)
        {
            return change.OldStart >= hunk.OldStart && change.OldStart <= Math.Max(hunk.OldEnd, hunk.OldStart);
        }

        return false;
    }

    private static Dictionary<int, ChangesMarkdownFoldInfo> BuildChangesMarkdownFolds(IReadOnlyList<ChangesMarkdownItem> items)
    {
        var folds = new Dictionary<int, ChangesMarkdownFoldInfo>();
        var heading = string.Empty;
        var i = 0;
        while (i < items.Count)
        {
            var item = items[i];
            if (item.Kind != ChangesMarkdownItemKind.Block || item.Changed)
            {
                TrackMarkdownHeading(item, ref heading);
                i++;
                continue;
            }

            var end = i;
            while (end < items.Count && items[end] is { Kind: ChangesMarkdownItemKind.Block, Changed: false })
            {
                end++;
            }

            var head = i > 0 ? 1 : 0;
            var tail = end < items.Count ? 1 : 0;
            var foldStart = i + head;
            var foldEnd = end - tail;
            if (foldEnd - foldStart < 2)
            {
                foldStart = foldEnd = end;
            }

            for (var k = i; k < foldStart; k++)
            {
                TrackMarkdownHeading(items[k], ref heading);
            }

            if (foldEnd > foldStart)
            {
                var hiddenCount = foldEnd - foldStart;
                folds[foldStart] = new ChangesMarkdownFoldInfo
                {
                    Label = string.Create(CultureInfo.InvariantCulture, $"↕ {hiddenCount} 个未改动块"),
                    Section = heading.Length > 0 ? "§ " + heading : string.Empty,
                };
                for (var k = foldStart; k < foldEnd; k++)
                {
                    TrackMarkdownHeading(items[k], ref heading);
                }
            }

            for (var k = Math.Max(foldEnd, foldStart); k < end; k++)
            {
                TrackMarkdownHeading(items[k], ref heading);
            }

            i = end;
        }

        return folds;
    }

    private static void TrackMarkdownHeading(ChangesMarkdownItem item, ref string heading)
    {
        if (item is { Kind: ChangesMarkdownItemKind.Block, Block.IsHeading: true, Block.HeadingText.Length: > 0 })
        {
            heading = item.Block.HeadingText;
        }
    }

    private static List<ChangesMarkdownBlock> SplitChangesMarkdownBlocks(IReadOnlyList<string> lines, int firstLineNumber)
    {
        var blocks = new List<ChangesMarkdownBlock>();
        var i = 0;
        while (i < lines.Count)
        {
            if (IsMarkdownBlank(lines[i]))
            {
                i++;
                continue;
            }

            var start = i;
            var end = i;
            var isHeading = false;
            var line = lines[i];
            var trimmedStart = line.AsSpan().TrimStart();

            if (firstLineNumber == 1 && start == 0 && IsMarkdownFrontMatterFence(trimmedStart))
            {
                var j = i + 1;
                while (j < lines.Count && !IsMarkdownFrontMatterFence(lines[j].AsSpan().TrimStart()))
                {
                    j++;
                }

                end = j < lines.Count ? j : lines.Count - 1;
            }
            else if (TryMarkdownFence(trimmedStart, out var fenceChar, out var fenceLength))
            {
                var j = i + 1;
                var closed = false;
                while (j < lines.Count)
                {
                    if (IsMarkdownClosingFence(lines[j].AsSpan().TrimStart(), fenceChar, fenceLength))
                    {
                        closed = true;
                        break;
                    }

                    j++;
                }

                end = closed ? j : lines.Count - 1;
            }
            else if (MarkdownIndent(line) >= 4)
            {
                var j = i + 1;
                while (j < lines.Count && (IsMarkdownBlank(lines[j]) || MarkdownIndent(lines[j]) >= 4))
                {
                    j++;
                }

                end = j - 1;
                while (end > start && IsMarkdownBlank(lines[end]))
                {
                    end--;
                }
            }
            else if (TryMarkdownAtxHeading(trimmedStart, out _))
            {
                isHeading = true;
            }
            else if (IsMarkdownRule(trimmedStart))
            {
                // Single-line rule.
            }
            else if (trimmedStart.Length > 0 && trimmedStart[0] == '>')
            {
                var j = i + 1;
                while (j < lines.Count)
                {
                    var next = lines[j];
                    if (IsMarkdownBlank(next))
                    {
                        var n = j + 1;
                        while (n < lines.Count && IsMarkdownBlank(lines[n]))
                        {
                            n++;
                        }

                        if (n < lines.Count && lines[n].AsSpan().TrimStart().StartsWith(">", StringComparison.Ordinal))
                        {
                            j = n;
                            continue;
                        }

                        break;
                    }

                    var nextTrimmed = next.AsSpan().TrimStart();
                    if (nextTrimmed.Length > 0 && nextTrimmed[0] == '>')
                    {
                        j++;
                        continue;
                    }

                    if (StartsMarkdownBlock(next))
                    {
                        break;
                    }

                    j++;
                }

                end = j - 1;
            }
            else if (TryMarkdownListMarker(line, out var listIndent, out _))
            {
                var j = i + 1;
                while (j < lines.Count)
                {
                    var next = lines[j];
                    if (IsMarkdownBlank(next))
                    {
                        var n = j + 1;
                        while (n < lines.Count && IsMarkdownBlank(lines[n]))
                        {
                            n++;
                        }

                        if (n >= lines.Count)
                        {
                            break;
                        }

                        var nextIndent = MarkdownIndent(lines[n]);
                        if (nextIndent > listIndent
                            || (TryMarkdownListMarker(lines[n], out var nextMarkerIndent, out _) && nextMarkerIndent <= listIndent + 1))
                        {
                            j = n;
                            continue;
                        }

                        break;
                    }

                    var indent = MarkdownIndent(next);
                    if (indent > listIndent)
                    {
                        j++;
                        continue;
                    }

                    if (TryMarkdownListMarker(next, out var markerIndent, out _) && markerIndent <= listIndent + 1)
                    {
                        j++;
                        continue;
                    }

                    break;
                }

                end = j - 1;
                while (end > start && IsMarkdownBlank(lines[end]))
                {
                    end--;
                }
            }
            else if (IsMarkdownTableStart(lines, i))
            {
                var j = i + 2;
                while (j < lines.Count && !IsMarkdownBlank(lines[j]) && lines[j].Contains('|'))
                {
                    j++;
                }

                end = j - 1;
            }
            else
            {
                var j = i;
                var setext = -1;
                while (j + 1 < lines.Count)
                {
                    var next = lines[j + 1];
                    if (IsMarkdownBlank(next))
                    {
                        break;
                    }

                    if (IsMarkdownSetextUnderline(next))
                    {
                        setext = j + 1;
                        break;
                    }

                    if (StartsMarkdownBlock(next))
                    {
                        break;
                    }

                    j++;
                }

                if (setext >= 0)
                {
                    end = setext;
                    isHeading = true;
                }
                else
                {
                    end = j;
                }
            }

            var raw = JoinMarkdownLines(lines, start, end);
            var headingText = isHeading ? ExtractMarkdownHeadingText(raw) : string.Empty;
            blocks.Add(new ChangesMarkdownBlock
            {
                StartLine = firstLineNumber + start,
                EndLine = firstLineNumber + end,
                IsHeading = isHeading,
                HeadingText = headingText,
                Document = ForgeMarkdownImages.Parse(ForgeMath.PreprocessMarkdownForMath(raw)),
            });
            i = end + 1;
        }

        return blocks;
    }

    private static string JoinMarkdownLines(IReadOnlyList<string> lines, int start, int end)
    {
        if (start == end)
        {
            return lines[start];
        }

        var builder = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            if (i > start)
            {
                builder.Append('\n');
            }

            builder.Append(lines[i]);
        }

        return builder.ToString();
    }

    private static bool IsMarkdownBlank(string line) => line.AsSpan().Trim().IsEmpty;

    private static int MarkdownIndent(string line)
    {
        var indent = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == ' ')
            {
                indent++;
            }
            else if (ch == '\t')
            {
                indent += 4 - (indent % 4);
            }
            else
            {
                break;
            }
        }

        return indent;
    }

    private static bool IsMarkdownFrontMatterFence(ReadOnlySpan<char> trimmedStart) =>
        trimmedStart.SequenceEqual("---") || trimmedStart.SequenceEqual("+++");

    private static bool TryMarkdownFence(ReadOnlySpan<char> trimmedStart, out char fenceChar, out int fenceLength)
    {
        fenceChar = '\0';
        fenceLength = 0;
        if (trimmedStart.Length < 3 || (trimmedStart[0] != '`' && trimmedStart[0] != '~'))
        {
            return false;
        }

        var ch = trimmedStart[0];
        var length = 0;
        while (length < trimmedStart.Length && trimmedStart[length] == ch)
        {
            length++;
        }

        if (length < 3)
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = length;
        return true;
    }

    private static bool IsMarkdownClosingFence(ReadOnlySpan<char> trimmedStart, char fenceChar, int fenceLength)
    {
        if (trimmedStart.Length < fenceLength || trimmedStart[0] != fenceChar)
        {
            return false;
        }

        var length = 0;
        while (length < trimmedStart.Length && trimmedStart[length] == fenceChar)
        {
            length++;
        }

        if (length < fenceLength)
        {
            return false;
        }

        for (var i = length; i < trimmedStart.Length; i++)
        {
            if (!char.IsWhiteSpace(trimmedStart[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryMarkdownAtxHeading(ReadOnlySpan<char> trimmedStart, out int level)
    {
        level = 0;
        while (level < trimmedStart.Length && level < 6 && trimmedStart[level] == '#')
        {
            level++;
        }

        if (level == 0 || level > 6)
        {
            return false;
        }

        return level == trimmedStart.Length || trimmedStart[level] == ' ' || trimmedStart[level] == '\t';
    }

    private static bool IsMarkdownRule(ReadOnlySpan<char> trimmedStart)
    {
        if (trimmedStart.Length < 3)
        {
            return false;
        }

        var marker = trimmedStart[0];
        if (marker != '*' && marker != '-' && marker != '_')
        {
            return false;
        }

        var count = 0;
        for (var i = 0; i < trimmedStart.Length; i++)
        {
            var ch = trimmedStart[i];
            if (ch == marker)
            {
                count++;
            }
            else if (ch != ' ' && ch != '\t')
            {
                return false;
            }
        }

        return count >= 3;
    }

    private static bool IsMarkdownSetextUnderline(string line)
    {
        var trimmed = line.AsSpan().Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var marker = trimmed[0];
        if (marker != '=' && marker != '-')
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] != marker)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryMarkdownListMarker(string line, out int indent, out int markerEnd)
    {
        indent = MarkdownIndent(line);
        markerEnd = -1;
        var p = 0;
        while (p < line.Length && (line[p] == ' ' || line[p] == '\t'))
        {
            p++;
        }

        if (p >= line.Length)
        {
            return false;
        }

        var ch = line[p];
        if (ch is '-' or '*' or '+')
        {
            if (p + 1 < line.Length && line[p + 1] != ' ' && line[p + 1] != '\t')
            {
                return false;
            }

            markerEnd = p + 1;
            return true;
        }

        var digits = 0;
        var q = p;
        while (q < line.Length && digits < 10 && char.IsAsciiDigit(line[q]))
        {
            q++;
            digits++;
        }

        if (digits == 0 || q >= line.Length || (line[q] != '.' && line[q] != ')'))
        {
            return false;
        }

        if (q + 1 < line.Length && line[q + 1] != ' ' && line[q + 1] != '\t')
        {
            return false;
        }

        markerEnd = q + 1;
        return true;
    }

    private static bool IsMarkdownTableStart(IReadOnlyList<string> lines, int index)
    {
        if (index + 1 >= lines.Count || !lines[index].Contains('|'))
        {
            return false;
        }

        var delimiter = lines[index + 1].AsSpan().Trim();
        if (!delimiter.Contains('|'))
        {
            return false;
        }

        return IsMarkdownTableDelimiter(delimiter);
    }

    private static bool IsMarkdownTableDelimiter(ReadOnlySpan<char> line)
    {
        if (line.Length > 0 && line[0] == '|')
        {
            line = line[1..];
        }

        if (line.Length > 0 && line[^1] == '|')
        {
            line = line[..^1];
        }

        var cells = 0;
        var start = 0;
        for (var i = 0; i <= line.Length; i++)
        {
            if (i < line.Length && line[i] != '|')
            {
                continue;
            }

            var cell = line[start..i].Trim();
            if (cell.Length == 0)
            {
                return false;
            }

            var c = 0;
            if (cell[c] == ':')
            {
                c++;
            }

            var dashes = 0;
            while (c < cell.Length && cell[c] == '-')
            {
                c++;
                dashes++;
            }

            if (dashes == 0)
            {
                return false;
            }

            if (c < cell.Length && cell[c] == ':')
            {
                c++;
            }

            if (c != cell.Length)
            {
                return false;
            }

            cells++;
            start = i + 1;
        }

        return cells > 0;
    }

    private static bool StartsMarkdownBlock(string line)
    {
        var trimmed = line.AsSpan().TrimStart();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (TryMarkdownFence(trimmed, out _, out _)
            || TryMarkdownAtxHeading(trimmed, out _)
            || IsMarkdownRule(trimmed)
            || trimmed[0] == '>'
            || TryMarkdownListMarker(line, out _, out _))
        {
            return true;
        }

        return false;
    }

    private static string ExtractMarkdownHeadingText(string raw)
    {
        var lineEnd = raw.IndexOf('\n');
        var first = lineEnd >= 0 ? raw[..lineEnd] : raw;
        var trimmedStart = first.AsSpan().TrimStart();
        if (!TryMarkdownAtxHeading(trimmedStart, out var level))
        {
            var lastBreak = raw.LastIndexOf('\n');
            if (lastBreak <= 0)
            {
                return StripMarkdownInline(raw.AsSpan());
            }

            var builder = new StringBuilder(lastBreak);
            for (var i = 0; i < lastBreak; i++)
            {
                builder.Append(raw[i] == '\n' ? ' ' : raw[i]);
            }

            return StripMarkdownInline(builder.ToString().AsSpan());
        }

        var content = trimmedStart[level..].Trim();
        var end = content.Length;
        while (end > 0 && content[end - 1] == '#')
        {
            end--;
        }

        if (end < content.Length && (end == 0 || content[end - 1] == ' ' || content[end - 1] == '\t'))
        {
            content = content[..end].TrimEnd();
        }

        return StripMarkdownInline(content);
    }

    private static string StripMarkdownInline(ReadOnlySpan<char> text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '*' or '_' or '~' or '`' or '[' or ']')
            {
                continue;
            }

            if (ch == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                continue;
            }

            if (ch == '(' && i > 0 && text[i - 1] == ']')
            {
                var close = text[(i + 1)..].IndexOf(')');
                if (close >= 0)
                {
                    i += 1 + close;
                    continue;
                }
            }

            builder.Append(ch);
        }

        return builder.ToString().Trim();
    }

    private Func<string, ImageSource?>? _changesMarkdownImageLoader;
    private string _changesMarkdownImageDirectory = string.Empty;
    private ChangesDocFile? _changesMarkdownImageFile;

    private static int ChangesMarkdownElementId(int rowIndex, int itemIndex) =>
        unchecked((rowIndex * 8191) + (itemIndex * 17) + 200_000);

    private static int ChangesMarkdownRenderScope(int rowIndex, int itemIndex) =>
        unchecked((rowIndex * 65521) + (itemIndex * 31) + 5000);

    private void RenderChangesDocMarkdown(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file)
    {
        if (!file.MarkdownLoaded && !file.MarkdownLoading)
        {
            StartLoadChangesDocMarkdown(state, fileIndex, file);
        }

        using (ui.Column(id: (rowIndex * 8) + 5).FillWidth())
        {
            if (file.MarkdownPlan is not { Items.Count: > 0 } plan)
            {
                ui.Text("没有可显示的 Markdown 内容。")
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Pad(new Edges(12f, 6f, 12f, 6f));
                return;
            }

            var previousDirectory = _changesMarkdownImageDirectory;
            var previousFile = _changesMarkdownImageFile;
            _changesMarkdownImageDirectory = file.MarkdownImageDirectory;
            _changesMarkdownImageFile = file;
            try
            {
                RenderChangesDocMarkdownItems(ui, p, state, rowIndex, fileIndex, file, plan);
            }
            finally
            {
                _changesMarkdownImageDirectory = previousDirectory;
                _changesMarkdownImageFile = previousFile;
            }
        }
    }

    private static string ChangesMarkdownImageDirectory(string workspacePath, string relativePath)
    {
        var fullPath = string.IsNullOrWhiteSpace(workspacePath)
            ? relativePath
            : Path.IsPathRooted(relativePath)
                ? relativePath
                : Path.Combine(workspacePath, relativePath);
        return Path.GetDirectoryName(fullPath) ?? string.Empty;
    }

    private const int MaxChangesMarkdownImages = 16;

    private long _changesMarkdownImageClock;

    private ImageSource? LoadChangesMarkdownImage(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        try
        {
            var candidate = address;
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
            {
                if (uri.IsFile)
                {
                    candidate = uri.LocalPath;
                }
                else
                {
                    return null;
                }
            }

            if (!Path.IsPathRooted(candidate))
            {
                if (_changesMarkdownImageDirectory.Length == 0)
                {
                    return null;
                }

                candidate = Path.Combine(_changesMarkdownImageDirectory, candidate);
            }

            if (!File.Exists(candidate))
            {
                return null;
            }

            if (_changesMarkdownImageFile is { } owner)
            {
                owner.MarkdownImages ??= new Dictionary<string, ChangesDocMarkdownImage>(OperatingSystem.IsWindows() ? (IEqualityComparer<string>)StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                if (owner.MarkdownImages.TryGetValue(candidate, out var cached))
                {
                    cached.LastUsed = ++_changesMarkdownImageClock;
                    return cached.Image;
                }

                var loaded = ImageSource.Load(candidate);
                owner.MarkdownImages[candidate] = new ChangesDocMarkdownImage(loaded) { LastUsed = ++_changesMarkdownImageClock };
                TrimChangesMarkdownImages(MaxChangesMarkdownImages, owner);
                return loaded;
            }

            return LoadTranscriptMarkdownImage(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
        {
            Forge.Logging.ForgeLog.Warn("changes", $"loading markdown image '{address}' failed: {ex.Message}");
            return null;
        }
    }

    private void TrimChangesMarkdownImagesForIdleCaches()
    {
        var visibleState = _previewPaneActive ? ActivePreviewTab?.Changes : null;
        if (visibleState is null)
        {
            foreach (var tab in _previewTabs)
            {
                if (!tab.IsFloating || tab.Changes is not { } floatingChanges)
                {
                    continue;
                }

                var item = new ForgeFloatingItem(ForgeFloatingItemKind.PreviewTab, -1, tab.Id);
                if (_floatingItemWindows.ContainsKey(item))
                {
                    visibleState = floatingChanges;
                    break;
                }
            }
        }

        HashSet<int>? visibleFiles = null;
        if (visibleState is not null &&
            _changesDocVisibleFirstRow >= 0 &&
            _changesDocVisibleEndRow >= _changesDocVisibleFirstRow)
        {
            visibleFiles = [];
            var end = Math.Min(_changesDocVisibleEndRow, visibleState.RowList.Count - 1);
            for (var row = Math.Max(0, _changesDocVisibleFirstRow); row <= end; row++)
            {
                var fileIndex = visibleState.RowList[row].FileIndex;
                if ((uint)fileIndex < (uint)visibleState.Files.Count)
                {
                    visibleFiles.Add(fileIndex);
                }
            }
        }

        for (var tabIndex = 0; tabIndex < _previewTabs.Count; tabIndex++)
        {
            if (_previewTabs[tabIndex].Changes is not { } state)
            {
                continue;
            }

            if (!ReferenceEquals(state, visibleState) || visibleFiles is null)
            {
                state.ReleaseMarkdownImages();
                continue;
            }

            for (var fileIndex = 0; fileIndex < state.Files.Count; fileIndex++)
            {
                if (!visibleFiles.Contains(fileIndex))
                {
                    state.Files[fileIndex].ReleaseMarkdownImages();
                }
            }
        }

        TrimChangesMarkdownImages(MaxChangesMarkdownImages, _changesMarkdownImageFile);
    }

    private void TrimChangesMarkdownImages(int maxEntries, ChangesDocFile? keep)
    {
        var limit = Math.Max(0, maxEntries);
        var protectedFiles = new HashSet<ChangesDocFile>(ReferenceEqualityComparer.Instance);
        if (_changesMarkdownImageFile is { } rendering)
        {
            protectedFiles.Add(rendering);
        }

        if (keep is not null)
        {
            protectedFiles.Add(keep);
        }

        var visibleState = _previewPaneActive ? ActivePreviewTab?.Changes : null;
        if (visibleState is not null
            && _changesDocVisibleFirstRow >= 0
            && _changesDocVisibleEndRow >= _changesDocVisibleFirstRow)
        {
            var end = Math.Min(_changesDocVisibleEndRow, visibleState.RowList.Count - 1);
            for (var row = Math.Max(0, _changesDocVisibleFirstRow); row <= end; row++)
            {
                var fileIndex = visibleState.RowList[row].FileIndex;
                if ((uint)fileIndex < (uint)visibleState.Files.Count)
                {
                    protectedFiles.Add(visibleState.Files[fileIndex]);
                }
            }
        }

        while (true)
        {
            var total = 0;
            ChangesDocFile? oldestFile = null;
            string? oldestKey = null;
            var oldestStamp = long.MaxValue;
            for (var tabIndex = 0; tabIndex < _previewTabs.Count; tabIndex++)
            {
                if (_previewTabs[tabIndex].Changes is not { } state)
                {
                    continue;
                }

                for (var fileIndex = 0; fileIndex < state.Files.Count; fileIndex++)
                {
                    var file = state.Files[fileIndex];
                    if (file.MarkdownImages is not { Count: > 0 } images)
                    {
                        continue;
                    }

                    var isProtected = protectedFiles.Contains(file);
                    foreach (var pair in images)
                    {
                        total++;
                        if (isProtected)
                        {
                            continue;
                        }

                        if (pair.Value.LastUsed < oldestStamp)
                        {
                            oldestStamp = pair.Value.LastUsed;
                            oldestFile = file;
                            oldestKey = pair.Key;
                        }
                    }
                }
            }

            if (total <= limit || oldestFile is null || oldestKey is null)
            {
                return;
            }

            var evicted = oldestFile.MarkdownImages![oldestKey].Image;
            oldestFile.MarkdownImages.Remove(oldestKey);
            // The evicted bitmap may still be referenced by the frame currently being built; dispose it on the UI queue
            // after this render pass instead of pulling it out under the renderer.
            EnqueueUiUpdate(evicted.Dispose);
        }
    }

    private void StartLoadChangesDocMarkdown(ChangesDocumentState state, int fileIndex, ChangesDocFile file)
    {
        file.MarkdownPlan ??= BuildChangesMarkdownPlan(file.Diff, file.Blocks);
        file.MarkdownImageDirectory = ChangesMarkdownImageDirectory(state.WorkspacePath, file.Path);
        file.MarkdownLoaded = true;
        if (!file.CanLoadContextNow || _backend is not { } backend)
        {
            file.MarkdownLoading = false;
            return;
        }

        var workspace = state.WorkspacePath;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var includeUntracked = _scopeIncludeUntracked;
        var ignoreWhitespace = state.IgnoreWhitespace;
        var sessionId = state.SessionId;
        var initial = file;
        file.MarkdownLoading = true;
        _ = Task.Run(async () =>
        {
            var loaded = await backend
                .LoadFullScopedDiffAsync(workspace, file.Path, fromRef, toRef, includeUntracked, ignoreWhitespace)
                .ConfigureAwait(false);
            ChangesMarkdownPlan? fullPlan = null;
            IReadOnlyList<ChangeBlock>? fullBlocks = null;
            if (loaded is not null)
            {
                fullBlocks = DiffBlocks.Split(loaded);
                if (string.Equals(DiffBlocks.Fingerprint(loaded, fullBlocks), initial.Fingerprint, StringComparison.Ordinal)
                    && fullBlocks.Count == initial.Blocks.Count)
                {
                    fullPlan = BuildChangesMarkdownPlan(loaded, fullBlocks);
                }
            }

            EnqueueUiUpdate(() =>
            {
                if (!IsTabStillOpen(state)
                    || !string.Equals(_activeLiveSession?.Id ?? string.Empty, sessionId, StringComparison.Ordinal)
                    || fileIndex < 0
                    || fileIndex >= state.Files.Count
                    || !ReferenceEquals(state.Files[fileIndex], file))
                {
                    return;
                }

                file.MarkdownLoading = false;
                if (loaded is null || fullBlocks is null || fullPlan is null)
                {
                    return;
                }

                file.Diff = loaded;
                file.Blocks = fullBlocks;
                file.HasFullContext = !loaded.IsBinary && !loaded.IsTruncated && loaded.Hunks.Count <= 1;
                file.Document = ForgeDiffDocument.FromFileDiff(loaded, file.Path);
                file.MarkdownPlan = fullPlan;
                ClearChangesDocTextSelection(state, clearReviewSelection: true);
                ResetChangesDocRowsPreservingTop(state);
            });
        });
    }

    private void RenderChangesDocMarkdownItems(
        Ui<Command> ui,
        ForgePalette p,
        ChangesDocumentState state,
        int rowIndex,
        int fileIndex,
        ChangesDocFile file,
        ChangesMarkdownPlan plan)
    {
        var items = plan.Items;
        var heading = string.Empty;
        var i = 0;
        while (i < items.Count)
        {
            var item = items[i];
            if (item.Kind != ChangesMarkdownItemKind.Block || item.Changed)
            {
                RenderChangesDocMarkdownItem(ui, p, state, rowIndex, fileIndex, file, item, i);
                TrackMarkdownHeading(item, ref heading);
                i++;
                continue;
            }

            var end = i;
            while (end < items.Count && items[end] is { Kind: ChangesMarkdownItemKind.Block, Changed: false })
            {
                end++;
            }

            var head = i > 0 ? 1 : 0;
            var tail = end < items.Count ? 1 : 0;
            var foldStart = i + head;
            var foldEnd = end - tail;
            if (foldEnd - foldStart < 2)
            {
                foldStart = foldEnd = end;
            }

            for (var k = i; k < foldStart; k++)
            {
                RenderChangesDocMarkdownItem(ui, p, state, rowIndex, fileIndex, file, items[k], k);
                TrackMarkdownHeading(items[k], ref heading);
            }

            if (foldEnd > foldStart)
            {
                if (file.ExpandedMarkdownFolds.Contains(foldStart))
                {
                    for (var k = foldStart; k < foldEnd; k++)
                    {
                        RenderChangesDocMarkdownItem(ui, p, state, rowIndex, fileIndex, file, items[k], k);
                        TrackMarkdownHeading(items[k], ref heading);
                    }
                }
                else if (plan.Folds.TryGetValue(foldStart, out var foldInfo))
                {
                    RenderChangesDocMarkdownFold(ui, p, rowIndex, fileIndex, foldStart, foldInfo);
                    for (var k = foldStart; k < foldEnd; k++)
                    {
                        TrackMarkdownHeading(items[k], ref heading);
                    }
                }
                else
                {
                    for (var k = foldStart; k < foldEnd; k++)
                    {
                        RenderChangesDocMarkdownItem(ui, p, state, rowIndex, fileIndex, file, items[k], k);
                        TrackMarkdownHeading(items[k], ref heading);
                    }
                }
            }

            for (var k = Math.Max(foldEnd, foldStart); k < end; k++)
            {
                RenderChangesDocMarkdownItem(ui, p, state, rowIndex, fileIndex, file, items[k], k);
                TrackMarkdownHeading(items[k], ref heading);
            }

            i = end;
        }
    }

    private void RenderChangesDocMarkdownItem(
        Ui<Command> ui,
        ForgePalette p,
        ChangesDocumentState state,
        int rowIndex,
        int fileIndex,
        ChangesDocFile file,
        ChangesMarkdownItem item,
        int itemIndex)
    {
        switch (item.Kind)
        {
            case ChangesMarkdownItemKind.Bar:
                RenderChangesDocMarkdownBar(ui, p, state, rowIndex, fileIndex, file, itemIndex, item.BlockIndex);
                break;
            case ChangesMarkdownItemKind.Deleted:
                if (item.Block is { } deleted)
                {
                    RenderChangesDocMarkdownBlock(ui, p, rowIndex, itemIndex, deleted, deleted: true, changed: false);
                }

                break;
            case ChangesMarkdownItemKind.Block:
                if (item.Block is { } block)
                {
                    RenderChangesDocMarkdownBlock(ui, p, rowIndex, itemIndex, block, deleted: false, changed: item.Changed);
                }

                break;
            case ChangesMarkdownItemKind.Gap:
                using (ui.Row(id: ChangesMarkdownElementId(rowIndex, itemIndex))
                    .FillWidth()
                    .Pad(new Edges(12f, 3f, 12f, 3f))
                    .Fill(p.SurfaceSubtle))
                {
                    ui.Text(item.GapLabel)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextMuted);
                }

                break;
        }
    }

    private void RenderChangesDocMarkdownBar(
        Ui<Command> ui,
        ForgePalette p,
        ChangesDocumentState state,
        int rowIndex,
        int fileIndex,
        ChangesDocFile file,
        int itemIndex,
        int blockIndex)
    {
        if ((uint)blockIndex >= (uint)file.Blocks.Count)
        {
            return;
        }

        var kept = IsChangesDocBlockKept(file, blockIndex);
        var canRevert = CanRevertChangesDocFile(state, file);
        var id = ChangesMarkdownElementId(rowIndex, itemIndex);
        using (ui.Row(id: id)
            .FillWidth()
            .Height(24f)
            .Pad(new Edges(4f, 0f, 8f, 0f))
            .Gap(ForgeMetrics.IconButtonGapSmall)
            .Justify(Justify.End)
            .ItemsCenter())
        {
            ui.ForgeIconButton(
                ForgeIcons.Check,
                kept ? Loc.Instance["changes.block.kept"] : Loc.Instance["changes.block.keep"],
                ChangesDocToggleBlockKeptCommand(fileIndex, blockIndex),
                size: ForgeIconButtonSize.Small,
                isAccent: true,
                tooltip: Loc.Instance["changes.block.keep.tip"],
                id: id + 2);
            ui.ForgeIconButton(
                ForgeIcons.Undo,
                Loc.Instance["changes.block.revert"],
                ChangesDocRevertBlockCommand(fileIndex, blockIndex),
                size: ForgeIconButtonSize.Small,
                isAccent: true,
                disabled: !canRevert || file.IsReverting,
                tooltip: Loc.Instance["changes.block.revert"],
                id: id + 3);
        }
    }

    private void RenderChangesDocMarkdownBlock(
        Ui<Command> ui,
        ForgePalette p,
        int rowIndex,
        int itemIndex,
        ChangesMarkdownBlock block,
        bool deleted,
        bool changed)
    {
        if (block.Document is null)
        {
            return;
        }

        var id = ChangesMarkdownElementId(rowIndex, itemIndex);
        var background = deleted ? p.DiffRemove : changed ? p.DiffAdd : ColorF.Transparent;
        var stripe = deleted ? p.StatusError : changed ? p.StatusSuccess : ColorF.Transparent;
        var loader = _changesMarkdownImageLoader ??= LoadChangesMarkdownImage;
        using (ui.Row(id: id).FillWidth().Fill(background))
        {
            ui.Box().Id(id + 1).Width(3f).FillHeight().Fill(stripe);
            using (ui.Column(id: id + 2).Grow().MinWidth(0f).Pad(new Edges(12f, 4f, 8f, 4f)))
            {
                ForgeTranscript.RenderMarkdownDocument(
                    ui,
                    p,
                    block.Document,
                    ForgeTranscript.GetRichTextStyle(p),
                    OpenChangesMarkdownLinkCommand(block.Document),
                    rowIndex: ChangesMarkdownRenderScope(rowIndex, itemIndex),
                    loadImage: loader);
            }
        }
    }

    private void RenderChangesDocMarkdownFold(
        Ui<Command> ui,
        ForgePalette p,
        int rowIndex,
        int fileIndex,
        int foldKey,
        ChangesMarkdownFoldInfo info)
    {
        using (ui.Row(id: ChangesMarkdownElementId(rowIndex, foldKey), role: Role.Button, label: info.Label)
            .FillWidth()
            .MinHeight(24f)
            .Pad(new Edges(12f, 3f, 12f, 3f))
            .Gap(16f)
            .Fill(p.SurfaceSubtle)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(ChangesDocToggleMarkdownFoldCommand(fileIndex, foldKey))
            .Tooltip(Loc.Instance["changes.markdown.folded.tip"]))
        {
            ui.Text(info.Label)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextMuted)
                .KeepSize();
            if (info.Section.Length > 0)
            {
                ui.Text(info.Section)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextMuted)
                    .Ellipsis()
                    .TextAlign(TextAlign.End)
                    .Grow()
                    .MinWidth(0f);
            }
        }
    }

    [Command]
    private void ChangesDocToggleMarkdownFold(int fileIndex, int foldKey)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count || foldKey < 0)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (file.IsMarkdown && file.MarkdownPlan is not null && file.ExpandedMarkdownFolds.Add(foldKey))
        {
            ResetChangesDocRowsPreservingTop(state);
        }
    }

    internal void SelectChangesDocumentPathForTest(string path)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return;
        }

        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                SelectChangesDocFile(state, i, scroll: true);
                return;
            }
        }
    }

    internal bool ChangesDocumentMarkdownLoadingForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count && state.Files[fileIndex].MarkdownLoading;
    }

    internal int ChangesDocumentMarkdownItemCountForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count && state.Files[fileIndex].MarkdownPlan is { } plan
            ? plan.Items.Count
            : 0;
    }

    private int CountChangesMarkdownItems(int fileIndex, ChangesMarkdownItemKind kind)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count || state.Files[fileIndex].MarkdownPlan is not { } plan)
        {
            return 0;
        }

        var count = 0;
        for (var i = 0; i < plan.Items.Count; i++)
        {
            if (plan.Items[i].Kind == kind)
            {
                count++;
            }
        }

        return count;
    }

    internal int ChangesDocumentMarkdownBarCountForTest(int fileIndex) => CountChangesMarkdownItems(fileIndex, ChangesMarkdownItemKind.Bar);

    internal int ChangesDocumentMarkdownDeletedCountForTest(int fileIndex) => CountChangesMarkdownItems(fileIndex, ChangesMarkdownItemKind.Deleted);

    internal int ChangesDocumentMarkdownBlockCountForTest(int fileIndex) => CountChangesMarkdownItems(fileIndex, ChangesMarkdownItemKind.Block);

    internal int ChangesDocumentMarkdownGapCountForTest(int fileIndex) => CountChangesMarkdownItems(fileIndex, ChangesMarkdownItemKind.Gap);

    internal int ChangesDocumentSelectedFileIndexForTest => ActiveChangesDocumentState()?.SelectedFileIndex ?? -1;

    internal IReadOnlyList<string> ChangesDocumentMarkdownFoldLabelsForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count || state.Files[fileIndex].MarkdownPlan is not { } plan)
        {
            return [];
        }

        var labels = new List<string>(plan.Folds.Count);
        foreach (var fold in plan.Folds.Values)
        {
            labels.Add(fold.Label);
        }

        return labels;
    }

    internal int ChangesDocumentMarkdownExpandedFoldCountForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count
            ? state.Files[fileIndex].ExpandedMarkdownFolds.Count
            : 0;
    }

    internal bool ChangesDocumentImageReadyForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count && state.Files[fileIndex] is { ImageLoaded: true };
    }

    internal bool ChangesDocumentImageHasBothSidesForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count
            && state.Files[fileIndex] is { ImageLoaded: true, ImageBefore: not null, ImageAfter: not null };
    }
}
