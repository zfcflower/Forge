using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// Replaces an exact string in a workspace text file. The read, the replacement and the atomic write back run under one
/// <see cref="PathGate"/> lease, so a concurrent write of the same path cannot be lost in between. Matching runs in the LF
/// space read hands out (<see cref="LineEndings"/>). A match count other
/// than one is reported instead of guessed, unless <c>replaceAll</c> asks for every occurrence. The call is not subject
/// to the overwrite check - an exact match is its own optimistic check - but it moves the agent's read record forward only
/// when the file still matched that record (see <see cref="IFileVersionLedger"/>).
/// </summary>
public sealed class EditTool : ToolBase, IToolCallScope, IToolCallRefusal
{
    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File to edit."},"oldString":{"type":"string","description":"Exact text to match (must be unique unless `replaceAll: true`)."},"newString":{"type":"string","description":"Replacement text (empty string deletes match)."},"replaceAll":{"type":"boolean","description":"Replace all occurrences (default false)."}},"required":["path","oldString","newString"],"additionalProperties":false}""";

    private const string Description =
        "Atomically replace an exact string in a text file. Fails untouched if `oldString` is absent or matches multiple times (unless `replaceAll: true`). "
        + "A target inside the OS temp folder is refused.";

    private readonly Func<ToolOptions> options;

    public EditTool()
        : this(static () => ToolOptions.Default)
    {
    }

    public EditTool(Func<ToolOptions> options)
        : base("edit", Description, Schema, ToolSideEffect.Write)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) =>
        CallScope.Of(workingDirectory, call, "path");

    /// <summary>See <see cref="RefusalPreflight"/>: the same temp-folder refusal, before the card instead of after.</summary>
    public string? RefusalOf(ToolCall call, ToolContext context)
    {
        var root = Root(context);
        var target = RefusalPreflight.Resolve(
            call.ArgumentsJson,
            arguments => WorkspacePath.Resolve(
                root,
                ToolJson.RequiredString(arguments, "path"),
                rootIsReal: false,
                allowOutside: true));
        return RefusalPreflight.TempTarget(Definition.Name, root, target);
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        var requested = ToolJson.RequiredString(arguments, "path");
        if (ToolJson.OptionalString(arguments, "oldString") is not { Length: > 0 } oldText)
        {
            throw new ToolArgumentException("'oldString' must be a non-empty string.");
        }

        if (ToolJson.OptionalString(arguments, "newString") is not { } newString)
        {
            throw ToolArgumentException.Missing("newString");
        }

        var oldString = LineEndings.Normalize(oldText);

        var replaceAll = ToolJson.OptionalBool(arguments, "replaceAll", false);
        var limit = Math.Clamp(options().EditMaxFileBytes, 1, ToolOptions.MaxEditMaxFileBytes);
        var root = Root(context);
        var path = WorkspacePath.Resolve(root, requested, rootIsReal: false, context.OutOfWorkspaceAllowed);
        // A temporary target is refused here as well: editing a file there loses the edit with the process.
        if (TemporaryFolders.Swallows(path, root))
        {
            return new ToolResult(TemporaryRefusal.Text(Definition.Name, FileOps.Display(root, path)), IsError: true);
        }
        var display = FileOps.Display(root, path);
        if (Directory.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' is a directory.", IsError: true);
        }

        if (!File.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' does not exist.", IsError: true);
        }

        using (await PathGate.Shared.AcquireAsync(path, ct).ConfigureAwait(false))
        {
            var info = new FileInfo(path);
            var length = info.Length;

            // The state this call writes over, read under the same lease: it is what decides whether the record follows
            // the edit or has to stand (see the record step below).
            var before = new FileVersion(length, info.LastWriteTimeUtc.Ticks);
            if (length > limit)
            {
                return new ToolResult(
                    $"{Definition.Name}: '{display}' is {length} bytes, over the {limit}-byte edit limit; " +
                    "use read and write on parts of it instead.",
                    IsError: true);
            }

            TextFileContent content;
            try
            {
                content = await TextFileReader.ReadAllTextWithBomAsync(path, limit, ct).ConfigureAwait(false);
            }
            catch (NotTextFileException exception)
            {
                return new ToolResult(
                    $"{Definition.Name}: '{display}' looks binary or is not text in UTF-8, UTF-16, GBK or Windows-1252 "
                    + $"({exception.ByteLength} bytes).",
                    IsError: true);
            }

            // Matching runs in the LF view (a payload may use either spelling), but the file is edited in its own space: the
            // bytes before and after the match stay byte-identical and newString lands exactly as given. FORGE's own LF rule is
            // a rule for this repository, not something the tools may impose on the project they are pointed at.
            var text = LineEndings.Normalize(content.Text);
            var origin = LineEndings.MapToOriginal(content.Text, text);
            var occurrences = CountOccurrences(text, oldString, out var first, out var second);
            if (occurrences == 0)
            {
                // The most common reason a payload that was right stops matching: somebody else wrote the file between the
                // agent's read and this call. The ledger holds what that read saw, so the difference is already known —
                // saying it turns "your text is wrong" into "read it again", which is the only actionable advice there is.
                var changed = string.Empty;
                if (context.FileVersions is { } versions
                    && versions.TryGet(path, out var read)
                    && !read.SameFileAs(before))
                {
                    // Somebody else wrote the file between the read and this call: that is a state notice the model must
                    // act on, so it is a reminder at the end of the result - never a sentence spliced into the tool's
                    // own answer, where it would read as part of the failure description.
                    changed = "\n" + HarnessMarkers.Reminder(
                        $"the file changed after your read ({read.Length} → {before.Length} bytes) · "
                        + "read it again and edit against what is there now");
                }

                return new ToolResult(
                    $"{Definition.Name}: no match for oldString in '{display}' ({CountLines(text)} lines); nothing changed."
                    + Diagnose(text, oldString, display)
                    + changed,
                    IsError: true);
            }

            if (occurrences > 1 && !replaceAll)
            {
                var lines = $"{LineOf(text, first)}, {LineOf(text, second)}";
                return new ToolResult(
                    $"{Definition.Name}: oldString occurs {occurrences} times in '{display}' (first at lines {lines}); " +
                    "make it unique or pass replaceAll=true.",
                    IsError: true);
            }

            var line = LineOf(text, first);
            // newString is the only text this call introduces; the rest of the file came out of its own encoding and
            // encodes back. Checking it here names the character by its place in what the model wrote.
            try
            {
                TextCodecs.Of(content.Encoding).GetByteCount(newString);
            }
            catch (EncoderFallbackException failure)
            {
                var notEncodable = TextNotEncodableException.From(content.Encoding, failure);
                return new ToolResult(
                    $"{Definition.Name}: '{display}' was not changed: newString {notEncodable.Message}.",
                    IsError: true);
            }

            var replaced = Splice(content.Text, text, origin, oldString, newString, replaceAll);
            await TextFileWriter.WriteAsync(path, replaced, content.Encoding, content.HasUtf8Bom, ct).ConfigureAwait(false);

            // Only a write over the state the agent itself had read adopts the new state. Editing over somebody else's
            // change leaves the old record in place: the agent's context still holds the text before that change, and a
            // later whole-file write with it has to be refused rather than allowed through a laundered record.
            if (context.FileVersions is { } ledger && FileVersionCheck.Matches(ledger, path, before))
            {
                FileVersionCheck.Record(ledger, path);
            }

            var replacedCount = replaceAll ? occurrences : 1;
            var unit = replacedCount == 1 ? "occurrence" : "occurrences";
            return new ToolResult($"replaced {replacedCount} {unit} in {display} (line {line})");
        }
    }

    /// <summary>
    /// Why a literal match missed, in at most two lines: which line of <c>oldString</c> the file does not have there and
    /// what the file has instead, and the call that reads that part of the file. A payload line the file repeats (a bare
    /// <c>/// &lt;summary&gt;</c> in a file full of them) proves nothing about its neighbours, so only a line the file
    /// holds exactly once may be quoted as evidence. Empty when there is nothing to add; one pass over the file's lines per
    /// question asked.
    /// </summary>
    private static string Diagnose(string text, string oldString, string display)
    {
        // A payload that spells its own line breaks is not aligned to the file at all: every "line" of it is wrong by
        // construction, so naming a nearby file line would only bury the one sentence that fixes it.
        if (HasLiteralEscape(oldString))
        {
            return "\n" + "oldString contains '\\' followed by 'r' or 'n': those are two literal characters, not a line break; matching runs on LF text, so no \\r is needed.";
        }

        if (Closest(text, oldString) is not { } hint)
        {
            return string.Empty;
        }

        // The file line the hint is about, read with room on both sides: the model copies the call instead of guessing an
        // offset (see Continuation).
        var offset = Math.Max(1, hint.FileLine - 3);
        var limit = Math.Min(10, Math.Max(1, CountLines(text) - offset + 1));
        return "\n" + hint.Text + "\n" + HarnessMarkers.Fact(Continuation.Next("read", Continuation.Arguments(
            Continuation.Json("path", display),
            Continuation.Json("offset", offset),
            Continuation.Json("limit", limit))));
    }

    /// <summary>One diagnostic sentence, and the file line it is about (the pointer reads around it).</summary>
    private readonly record struct Hint(string Text, int FileLine);

    /// <summary>
    /// The one sentence worth adding: which line of <c>oldString</c> the file does not have and what the file has instead,
    /// in the order that costs the model least — a line the file has nowhere, then a line whose words are there under other
    /// whitespace, then a line the file holds exactly once (so its neighbours are what differs). Every line quoted back is
    /// one the file holds exactly once: a line it repeats (a bare <c>/// &lt;summary&gt;</c>) says nothing about what differs.
    /// </summary>
    private static Hint? Closest(string text, string oldString)
    {
        var payload = PayloadLines(oldString);
        // Counted the way a reader counts them: a trailing newline opens no line, so "line 3 of 5" is what was sent.
        var total = payload.Length;
        while (total > 1 && payload[total - 1].Text.Length == 0)
        {
            total--;
        }

        var occurrences = new byte[payload.Length]; // 0, 1, 2 (2 = more than once)
        var firstAny = new int[payload.Length]; // first file line carrying the same text after trimming
        var exact = new int[payload.Length]; // first file line carrying the same text under the same indentation
        var fileIndent = new string[payload.Length];
        Array.Fill(fileIndent, string.Empty);

        // One pass over the file counts every usable payload line at once: candidates are bucketed by length, so a file
        // line is compared with the payload lines that could possibly equal it and nothing else.
        var byLength = new Dictionary<int, List<int>>();
        for (var index = 0; index < payload.Length; index++)
        {
            if (!payload[index].Usable)
            {
                continue;
            }

            if (!byLength.TryGetValue(payload[index].Text.Length, out var same))
            {
                same = [];
                byLength[payload[index].Text.Length] = same;
            }

            same.Add(index);
        }

        var number = 0;
        var remaining = text.AsSpan();
        while (remaining.Length > 0)
        {
            number++;
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            var trimmed = line.Trim();
            if (byLength.TryGetValue(trimmed.Length, out var candidates))
            {
                var indent = IndentOf(line);
                foreach (var index in candidates)
                {
                    if (!trimmed.SequenceEqual(payload[index].Text))
                    {
                        continue;
                    }

                    if (occurrences[index] < 2)
                    {
                        occurrences[index]++;
                    }

                    if (firstAny[index] == 0)
                    {
                        firstAny[index] = number;
                        fileIndent[index] = indent;
                    }

                    if (exact[index] == 0 && string.Equals(indent, payload[index].Indent, StringComparison.Ordinal))
                    {
                        exact[index] = number;
                    }
                }
            }

            if (newline < 0)
            {
                break;
            }

            remaining = remaining[(newline + 1)..];
        }

        // A payload line the file has nowhere can never match, and the file line it comes closest to says how it drifted.
        // Only the first few missing payload lines are compared and only the best few file lines are kept: a payload that
        // is stale throughout diverges at its first lines, and both bounds keep this second pass cheap on a large file.
        var missing = new List<int>();
        for (var index = 0; index < payload.Length && missing.Count < MissingCandidates; index++)
        {
            if (payload[index].Usable && occurrences[index] == 0)
            {
                missing.Add(index);
            }
        }

        if (missing.Count > 0)
        {
            // Unicode normalization (NFC against NFD) is the one way a payload line can name the file's own text and
            // still miss: the words are there, the code points are not. Said before the closest-line layer because it
            // names the exact line to copy; matching itself stays exact, the model copies the file's own characters.
            if (NormalizationHint(text, payload, missing, total) is { } normalization)
            {
                return normalization;
            }

            var ranked = new List<ClosestCandidate>();
            number = 0;
            remaining = text.AsSpan();
            while (remaining.Length > 0)
            {
                number++;
                var newline = remaining.IndexOf('\n');
                var line = newline < 0 ? remaining : remaining[..newline];
                var trimmed = line.Trim();
                foreach (var index in missing)
                {
                    var shared = CommonPrefix(payload[index].Text, trimmed);
                    // Four shared characters is enough to recognize a line; the best few are verified below.
                    if (shared >= 4)
                    {
                        Offer(ranked, new ClosestCandidate(shared, index, number, trimmed.ToString()));
                    }
                }

                if (newline < 0)
                {
                    break;
                }

                remaining = remaining[(newline + 1)..];
            }

            // A file line the file itself repeats is as weak evidence as a repeated payload line: a bare `/// <summary>`
            // in a file full of them shares more characters with a stale comment line than the one line that really
            // drifted, and names nothing. Only a line the file holds exactly once may be quoted, so the ranked list is
            // walked in order until one qualifies.
            foreach (var candidate in ranked)
            {
                if (!IsUniqueLine(text, candidate.Line))
                {
                    continue;
                }

                var sent = payload[candidate.PayloadIndex].Text;
                return candidate.Shared == sent.Length
                    ? new Hint(
                        $"oldString line {candidate.PayloadIndex + 1} of {total} ends at character {candidate.Shared}; "
                        + $"file line {candidate.FileLine} continues \"{Clip(candidate.Line.AsSpan(candidate.Shared))}\".",
                        candidate.FileLine)
                    : new Hint(
                        $"oldString line {candidate.PayloadIndex + 1} of {total} differs from closest file line "
                        + $"{candidate.FileLine} at character {candidate.Shared + 1}: "
                        + $"\"{Clip(sent)}\" vs \"{Clip(candidate.Line)}\".",
                        candidate.FileLine);
            }
        }

        // The same words under other whitespace: the cheapest match miss there is, and the one a hint pays for best. It
        // only shows up here because the comparison itself runs on trimmed text. A payload line the file carries more than
        // once names no single place to copy the whitespace from, so it is not evidence either.
        for (var index = 0; index < payload.Length; index++)
        {
            if (!payload[index].Usable || occurrences[index] != 1 || exact[index] != 0)
            {
                continue;
            }

            return new Hint(
                $"oldString line {index + 1} of {total} has the same text as file line {firstAny[index]} but different "
                + $"indentation (file: {DescribeIndent(fileIndent[index])}, oldString: {DescribeIndent(payload[index].Indent)}); "
                + "copy the file's own leading whitespace.",
                firstAny[index]);
        }

        // Every line exists in the file, just not as this block. A line the file holds exactly once is named as the part
        // that is still there; a line it repeats proves nothing about its neighbours and is never quoted.
        for (var index = 0; index < payload.Length; index++)
        {
            if (!payload[index].Usable || occurrences[index] != 1 || exact[index] == 0)
            {
                continue;
            }

            return new Hint(
                $"oldString line {index + 1} of {total} matches file line {exact[index]} on its own; "
                + "the surrounding lines are what differ.",
                exact[index]);
        }

        return null;
    }

    /// <summary>True when the payload carries a backslash before <c>r</c> or <c>n</c> — the escape a model writes when it
    /// thinks it has to spell a line break itself.</summary>
    private static bool HasLiteralEscape(string text)
    {
        var span = text.AsSpan();
        for (var index = 0; index < span.Length - 1; index++)
        {
            if (span[index] == '\\' && span[index + 1] is 'r' or 'n')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// At most this many payload lines the file lacks are compared against the file: a payload that is stale throughout
    /// diverges at its first lines, and the count is what keeps that pass bounded on a large file.
    /// </summary>
    private const int MissingCandidates = 8;

    /// <summary>
    /// At most this many distinct file lines are kept as closest-match candidates: the best one is usually the line that
    /// drifted, and the few kept behind it are what a generic line the file repeats leaves over.
    /// </summary>
    private const int ClosestCandidates = 4;

    /// <summary>One file line that comes close to a payload line the file lacks, ranked by how many characters they share.</summary>
    private readonly record struct ClosestCandidate(int Shared, int PayloadIndex, int FileLine, string Line);

    /// <summary>
    /// Keeps <paramref name="ranked"/> the best few distinct file lines by shared prefix, best first — one entry per line
    /// text, because the same text on several file lines is the same generic line whatever line number it is quoted with.
    /// </summary>
    private static void Offer(List<ClosestCandidate> ranked, ClosestCandidate candidate)
    {
        for (var position = 0; position < ranked.Count; position++)
        {
            if (!string.Equals(ranked[position].Line, candidate.Line, StringComparison.Ordinal))
            {
                continue;
            }

            if (ranked[position].Shared >= candidate.Shared)
            {
                return;
            }

            ranked.RemoveAt(position);
            break;
        }

        var at = 0;
        while (at < ranked.Count && ranked[at].Shared >= candidate.Shared)
        {
            at++;
        }

        if (at == ClosestCandidates)
        {
            return;
        }

        ranked.Insert(at, candidate);
        if (ranked.Count > ClosestCandidates)
        {
            ranked.RemoveAt(ClosestCandidates);
        }
    }

    /// <summary>True when the file holds <paramref name="wanted"/> (a trimmed line) exactly once, and so may be quoted
    /// as evidence.</summary>
    private static bool IsUniqueLine(string text, string wanted)
    {
        var found = 0;
        var remaining = text.AsSpan();
        while (remaining.Length > 0)
        {
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            if (line.Trim().SequenceEqual(wanted) && ++found > 1)
            {
                return false;
            }

            if (newline < 0)
            {
                break;
            }

            remaining = remaining[(newline + 1)..];
        }

        return found == 1;
    }

    /// <summary>
    /// A payload line the file holds in the other Unicode normalization (NFC against NFD): a precomposed character on one
    /// side, its base letter followed by combining marks on the other, the rest of the line identical — so no exact match
    /// can ever find it. Recognized by that shape rather than by composing both sides: the host runs in invariant
    /// globalization, where <see cref="string.Normalize(NormalizationForm)"/> is a no-op. Quoted only when the file holds
    /// that line exactly once — the same rule as every other hint — and matching itself is not relaxed: the model copies
    /// the file's own characters.
    /// </summary>
    private static Hint? NormalizationHint(string text, PayloadLine[] payload, List<int> missing, int total)
    {
        var number = 0;
        var remaining = text.AsSpan();
        while (remaining.Length > 0)
        {
            number++;
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            var trimmed = line.Trim();
            // An ASCII-only line carries no combining marks, so it cannot be the decomposed half of a twin.
            if (!Ascii.IsValid(trimmed))
            {
                var written = trimmed.ToString();
                for (var position = 0; position < missing.Count; position++)
                {
                    var sent = payload[missing[position]].Text;
                    if (!IsNormalizationTwin(sent, written, out var at) || !IsUniqueLine(text, written))
                    {
                        continue;
                    }

                    return new Hint(
                        $"oldString line {missing[position] + 1} of {total} has the same characters as file line {number} "
                        + $"in another Unicode normalization (NFC/NFD): first difference at character {at + 1}, "
                        + $"{DescribeCluster(sent, at)} vs {DescribeCluster(written, at)}. "
                        + "Matching is exact: copy the file's own characters.",
                        number);
                }
            }

            if (newline < 0)
            {
                break;
            }

            remaining = remaining[(newline + 1)..];
        }

        return null;
    }

    /// <summary>
    /// True when two trimmed lines differ in one place only, and that place is a letter on both sides: one side carries
    /// the precomposed character, the other its base letter with combining marks — the shape NFC against NFD takes. The
    /// text after that cluster must be identical. <paramref name="at"/> is where the difference starts.
    /// </summary>
    private static bool IsNormalizationTwin(string sent, string written, out int at)
    {
        at = FirstDifference(sent, written);
        if (at >= sent.Length || at >= written.Length || !char.IsLetter(sent[at]) || !char.IsLetter(written[at]))
        {
            return false;
        }

        var sentMarks = MarksAfter(sent, at);
        var writtenMarks = MarksAfter(written, at);
        // Exactly one side carries the combining marks: the composed side has none, its single character is the cluster.
        if ((sentMarks > 0) == (writtenMarks > 0))
        {
            return false;
        }

        return sent.AsSpan(at + 1 + sentMarks).SequenceEqual(written.AsSpan(at + 1 + writtenMarks));
    }

    /// <summary>How many combining marks follow the character at <paramref name="index"/>.</summary>
    private static int MarksAfter(string text, int index)
    {
        var marks = 0;
        while (index + 1 + marks < text.Length && IsCombining(text[index + 1 + marks]))
        {
            marks++;
        }

        return marks;
    }

    /// <summary>True for a Unicode combining mark: the decomposed half of a normalization difference.</summary>
    private static bool IsCombining(char value) =>
        CharUnicodeInfo.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    /// <summary>Where two lines first differ, counted in UTF-16 units like every other character position in a hint.</summary>
    private static int FirstDifference(string left, string right)
    {
        var limit = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < limit && left[index] == right[index])
        {
            index++;
        }

        return index;
    }

    /// <summary>
    /// The character at <paramref name="index"/> with any combining marks that follow it, as <c>U+XXXX</c> code points: the
    /// cluster a normalization difference shows, on either side. <c>end of line</c> past the text.
    /// </summary>
    private static string DescribeCluster(string text, int index)
    {
        if (index >= text.Length)
        {
            return "end of line";
        }

        var builder = new StringBuilder(CodePointAt(text, index));
        for (var next = index + 1; next < text.Length && IsCombining(text[next]); next++)
        {
            builder.Append(' ').Append(CodePointAt(text, next));
        }

        return builder.ToString();
    }

    /// <summary>The code point at <paramref name="index"/> as <c>U+XXXX</c>, or <c>end of line</c> past the text.</summary>
    private static string CodePointAt(string text, int index)
    {
        if (index >= text.Length)
        {
            return "end of line";
        }

        var codePoint = char.IsHighSurrogate(text[index])
            && index + 1 < text.Length
            && char.IsLowSurrogate(text[index + 1])
            ? char.ConvertToUtf32(text[index], text[index + 1])
            : text[index];
        return $"U+{codePoint:X4}";
    }

    /// <summary>One line of <c>oldString</c>: its text without surrounding whitespace, and the indentation it carried.</summary>
    private readonly record struct PayloadLine(string Text, string Indent)
    {
        /// <summary>A line shorter than four characters matches half the file; it is never evidence for anything.</summary>
        public bool Usable => Text.Length >= 4;
    }

    /// <summary>The payload's lines, numbered the way <c>oldString</c> splits on <c>\n</c> (index + 1 is the line number).</summary>
    private static PayloadLine[] PayloadLines(string oldString)
    {
        var lines = oldString.Split('\n');
        var payload = new PayloadLine[lines.Length];
        for (var index = 0; index < lines.Length; index++)
        {
            payload[index] = new PayloadLine(lines[index].Trim(), IndentOf(lines[index]));
        }

        return payload;
    }

    /// <summary>The leading whitespace of a line, as written.</summary>
    private static string IndentOf(ReadOnlySpan<char> line)
    {
        var end = 0;
        while (end < line.Length && line[end] is ' ' or '\t')
        {
            end++;
        }

        return line[..end].ToString();
    }

    /// <summary>How many tabs and spaces an indentation is, for a hint that can be acted on.</summary>
    private static string DescribeIndent(string indent)
    {
        if (indent.Length == 0)
        {
            return "no indentation";
        }

        var tabs = indent.AsSpan().Count('\t');
        var spaces = indent.Length - tabs;
        return (spaces, tabs) switch
        {
            (0, _) => $"{tabs} tab(s)",
            (_, 0) => $"{spaces} space(s)",
            _ => $"{spaces} space(s) and {tabs} tab(s)",
        };
    }


    /// <summary>How many leading characters two lines share.</summary>
    private static int CommonPrefix(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var limit = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < limit && left[index] == right[index])
        {
            index++;
        }

        return index;
    }

    /// <summary>One short excerpt for a hint: enough to recognize the line, never a whole one.</summary>
    private static string Clip(ReadOnlySpan<char> text) =>
        text.Length <= 60 ? text.ToString() : string.Concat(text[..60], "…");


    /// <summary>Counts the occurrences of <paramref name="value"/> and remembers the 0-based index of the first two.</summary>
    private static int CountOccurrences(string text, string value, out int first, out int second)
    {
        first = -1;
        second = -1;
        var count = 0;
        var index = 0;
        var haystack = text.AsSpan();
        while (index <= haystack.Length - value.Length)
        {
            var found = haystack[index..].IndexOf(value.AsSpan(), StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            index += found;
            if (count == 0)
            {
                first = index;
            }
            else if (count == 1)
            {
                second = index;
            }

            count++;
            index += value.Length;
        }

        return count;
    }

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    private static int CountLines(string text) =>
        text.AsSpan().Count('\n') + (text.Length > 0 && text[^1] != '\n' ? 1 : 0);

    /// <summary>
    /// <paramref name="original"/> with the match(es) of <paramref name="oldString"/> found in <paramref name="normalized"/>
    /// replaced by <paramref name="newString"/>. <paramref name="origin"/> maps each normalized character back to the original
    /// one, so everything outside the match - carriage returns included - is copied through untouched and the replacement is
    /// never rewritten.
    /// </summary>
    private static string Splice(string original, string normalized, int[]? origin, string oldString, string newString, bool all)
    {
        var offsets = origin ?? Identity(original.Length);
        var builder = new StringBuilder(original.Length + newString.Length);
        var copied = 0;
        var start = normalized.IndexOf(oldString, StringComparison.Ordinal);
        while (start >= 0)
        {
            var from = offsets[start];
            // The original span the match covers runs to the end of the last matched character, and the end of a line break is
            // past both of its bytes: taking the CR for the whole break would leave the LF behind and gain a blank line.
            var to = LineEndings.EndOfBreak(original, offsets[start + oldString.Length - 1]);
            builder.Append(original, copied, from - copied).Append(newString);
            copied = to;
            if (!all)
            {
                break;
            }

            var next = start + oldString.Length;
            start = next >= normalized.Length ? -1 : normalized.IndexOf(oldString, next, StringComparison.Ordinal);
        }

        return builder.Append(original, copied, original.Length - copied).ToString();
    }

    /// <summary>The trivial map for a file with no carriage returns: each character came from where it stands.</summary>
    private static int[] Identity(int length)
    {
        var map = new int[length];
        for (var index = 0; index < length; index++)
        {
            map[index] = index;
        }

        return map;
    }
}
