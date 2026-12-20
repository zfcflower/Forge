using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// The loop's view of OpenCode's oversized-output shape: <see cref="OutputSpill"/> owns the head/tail view, cut note and
/// retained-file write; this type reads the saved path back out of a tool result for the transcript and stats.
/// </summary>
public static partial class SpillNote
{
    internal const string SavedMarker = OutputSpill.SavedMarker;
    internal const string SaveFailedMarker = OutputSpill.SaveFailedMarker;

    /// <summary>Lines in <paramref name="text"/>: a trailing newline does not open a further empty line.</summary>
    public static int LineCount(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return OutputText.LineCount(text);
    }

    /// <summary>
    /// Reads the first retained file path and the total bytes stored in the distinct retained files named by a spilled result.
    /// Each path must point at one of the generated <c>tool_&lt;12 hex&gt;</c> files and exist; an unsaved cut or tool text
    /// quoting the shape does not match. A shell result can name a stdout and a stderr file; the first path is the one to open
    /// and the byte total counts both.
    /// </summary>
    public static bool TryParse(string? text, out string path, out int storedBytes)
    {
        path = string.Empty;
        storedBytes = 0;
        if (text is null)
        {
            return false;
        }

        var found = false;
        var totalBytes = 0L;
        var paths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var search = 0;
        while (true)
        {
            var marker = text.IndexOf(SavedMarker, search, StringComparison.Ordinal);
            if (marker < 0)
            {
                break;
            }

            search = marker + SavedMarker.Length;

            // Both shapes name the path inside one bracketed fact on one line: the loop's cut note
            // (`[... cut; full output saved to path]`) and a shell fact line
            // (`[--- full output saved to path ---]`, optionally followed by ` · partial · N bytes kept`). The path is read
            // to the line's closing bracket, so brackets or ` · ` inside a directory name do not truncate it.
            var lineStart = marker == 0
                ? 0
                : Math.Max(text.LastIndexOf('\n', marker - 1), text.LastIndexOf('\r', marker - 1)) + 1;
            var start = marker + SavedMarker.Length;
            var lineEnd = text.IndexOfAny(['\r', '\n'], start);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }

            int candidateEnd;
            if (marker == lineStart + HarnessMarkers.FactStart.Length
                && string.CompareOrdinal(text, lineStart, HarnessMarkers.FactStart, 0, HarnessMarkers.FactStart.Length) == 0)
            {
                if (lineEnd <= start
                    || !text.AsSpan(lineStart, lineEnd - lineStart).EndsWith(HarnessMarkers.FactEnd, StringComparison.Ordinal))
                {
                    continue;
                }

                candidateEnd = lineEnd - HarnessMarkers.FactEnd.Length;
                if (TryStripPartialSuffix(text.AsSpan(start, candidateEnd - start), out var pathLength))
                {
                    candidateEnd = start + pathLength;
                }
            }
            else
            {
                if (marker == lineStart
                    || text.LastIndexOf('[', marker - 1, marker - lineStart) < lineStart
                    || lineEnd <= start
                    || text[lineEnd - 1] != ']')
                {
                    continue;
                }

                candidateEnd = lineEnd - 1;
            }

            var candidate = text[start..candidateEnd];
            try
            {
                if (candidate.Length == 0
                    || !Path.IsPathFullyQualified(candidate)
                    || !IsRetainedOutputPath(candidate)
                    || !GeneratedName().IsMatch(Path.GetFileName(candidate)))
                {
                    continue;
                }

                var info = new FileInfo(candidate);
                if (!info.Exists || info.Length > int.MaxValue)
                {
                    continue;
                }

                if (!found)
                {
                    path = candidate;
                    found = true;
                }

                if (paths.Add(candidate))
                {
                    totalBytes += info.Length;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }
        }

        storedBytes = (int)Math.Min(totalBytes, int.MaxValue);
        return found;
    }

    /// <summary>
    /// Saves <paramref name="text"/> to <paramref name="outputs"/> when it exceeds the inline budget in UTF-8 bytes or lines,
    /// and returns the bounded head+tail view with the cut note. A text within the budget is returned unchanged. A missing
    /// or failing store still returns the bounded view, with the failure named in the cut note.
    /// </summary>
    internal static Task<string> SpillTextAsync(
        string text,
        OutputBudget budget,
        IToolOutputStore? outputs,
        CancellationToken ct) =>
        OutputSpill.SaveAndPreviewAsync(
            text,
            budget,
            outputs,
            ct,
            static exception => ForgeLog.Warn("tool-output", $"the full output could not be saved: {exception.Message}", exception));

    private static bool TryStripPartialSuffix(ReadOnlySpan<char> content, out int pathLength)
    {
        const string Partial = " · partial · ";
        const string Kept = " bytes kept";
        pathLength = content.Length;
        var marker = content.LastIndexOf(Partial.AsSpan(), StringComparison.Ordinal);
        if (marker < 0)
        {
            return false;
        }

        var tail = content[(marker + Partial.Length)..];
        if (!tail.EndsWith(Kept.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }

        var digits = tail[..^Kept.Length];
        if (digits.IsEmpty)
        {
            return false;
        }

        foreach (var character in digits)
        {
            if (!char.IsAsciiDigit(character))
            {
                return false;
            }
        }

        pathLength = marker;
        return true;
    }

    private static bool IsRetainedOutputPath(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        var runDirectory = Path.GetFileName(directory);
        if (string.Equals(runDirectory, "tool-output", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var shellDirectory = Path.GetDirectoryName(directory);
        return !string.IsNullOrEmpty(shellDirectory)
            && string.Equals(Path.GetFileName(shellDirectory), "shell", StringComparison.OrdinalIgnoreCase)
            && runDirectory is not null
            && ScratchRunName().IsMatch(runDirectory);
    }

    [GeneratedRegex("^tool_[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedName();

    [GeneratedRegex(@"^\d{8}-\d{6}-\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex ScratchRunName();
}
