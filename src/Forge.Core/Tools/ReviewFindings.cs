using System.Globalization;
using System.Text.Json;

namespace Forge.Core.Tools;

/// <summary>
/// How serious one reviewer finding is. The numbers are the stored form of the <c>severity</c> column in <c>reviews.db</c>
/// (the same object the review panel shows, with <c>author=reviewer</c>): blocking findings hold a step back, note findings
/// are remarks. Never renumber, only append.
/// </summary>
public enum ReviewFindingSeverity
{
    /// <summary>A remark, nothing to fix.</summary>
    Note = 0,

    /// <summary>A small improvement or an uncertainty worth knowing.</summary>
    Minor = 1,

    /// <summary>A real defect worth fixing before the work ships.</summary>
    Major = 2,

    /// <summary>A defect that must not be merged; the step cannot be marked done while one is open.</summary>
    Blocking = 3,
}

/// <summary>
/// One finding a reviewer reported in its <c>```json</c> block: where it applies (<see cref="Path"/> and the
/// <see cref="StartLine"/>/<see cref="EndLine"/> range, either of which can be absent when the finding is not about a line)
/// and what is wrong (<see cref="Body"/>).
/// </summary>
public sealed record ReviewFinding(
    string? Path,
    int? StartLine,
    int? EndLine,
    ReviewFindingSeverity Severity,
    string Body);

/// <summary>
/// One step of a review's suggested reading order: a changed file and the one line saying why a reader should start there.
/// </summary>
public sealed record ReviewReadingStep(string Path, string Why);

/// <summary>
/// What a reviewer's machine-read block holds beside its findings: the one-paragraph <see cref="Summary"/> of what the change
/// does and the order that makes it readable (<see cref="ReadingOrder"/>). Both are guidance for a person reopening the review,
/// not evidence, so nothing gates on them and a reviewer that leaves them out loses only the guidance.
/// </summary>
public sealed record ReviewGuide(string? Summary, IReadOnlyList<ReviewReadingStep> ReadingOrder)
{
    /// <summary>No summary and no reading order: what a reviewer that reports findings only leaves behind.</summary>
    public static ReviewGuide Empty { get; } = new(null, []);

    /// <summary>Whether this carries anything worth storing or showing.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Summary) && ReadingOrder.Count == 0;
}

/// <summary>
/// One reviewer's machine-read block: the findings it reported, the summary it wrote and the order it suggests. Produced
/// from the reviewer's text by <see cref="ReviewFindings.TryParseReport"/>.
/// </summary>
public sealed record ReviewReport(
    IReadOnlyList<ReviewFinding> Findings,
    ReviewGuide Guide)
{
    /// <summary>A block with neither findings nor guidance, which is what an empty review reads back as.</summary>
    public static ReviewReport Empty { get; } = new([], ReviewGuide.Empty);
}

/// <summary>
/// Reads the structured findings a reviewer reports beside its verdict line. The verdict line stays the only contract the
/// reviewer must keep for a review to count (<see cref="RequestReviewVerdict"/>); this block is the machine-readable copy of
/// the same findings, and a text without a readable one is not a failed review - it is a review whose findings are not
/// stored, which the caller says in its report.
/// </summary>
public static class ReviewFindings
{
    private const string Fence = "```";
    private const string JsonInfo = "json";

    /// <summary>How many reading-order steps a reviewer may suggest; past this the whole block is refused rather than clamped.</summary>
    public const int MaxReadingOrderSteps = 12;

    /// <summary>
    /// Reads the last <c>```json</c> block of <paramref name="reviewerText"/> (the fence and its <c>json</c> info string are
    /// matched case-insensitively, and the last block wins because a reviewer that sums up first still ends with the real
    /// one). The block holds either <c>{"findings":[...]}</c> or the findings array itself:
    /// <c>{"severity":"blocking|major|minor|note","path":"src/Foo.cs","startLine":12,"endLine":14,"body":"..."}</c>. A
    /// missing <c>severity</c> counts as <see cref="ReviewFindingSeverity.Major"/>; <c>path</c> and the line numbers may be
    /// left out, an empty <c>path</c> counts as none, and an <c>endLine</c> without a <c>startLine</c> is read as the single
    /// line it names. <c>body</c> is required and must not be blank. Unknown properties are ignored.
    /// </summary>
    /// <param name="reviewerText">The reviewer's final text; null or blank has no block.</param>
    /// <param name="findings">The findings in the order the reviewer wrote them, empty when the answer is false.</param>
    /// <param name="error">One model-readable sentence saying what is wrong with the block; null when the answer is true.</param>
    /// <returns>True when a block was found and every finding in it parsed; false otherwise, never an exception.</returns>
    public static bool TryParse(string? reviewerText, out IReadOnlyList<ReviewFinding> findings, out string? error)
    {
        var parsed = TryParseReport(reviewerText, out var report, out error);
        findings = report.Findings;
        return parsed;
    }

    /// <summary>
    /// The same block, read whole: its findings plus the summary and reading order the reviewer wrote beside them. A block
    /// whose guidance is malformed fails the whole parse (its error names which part): a reviewer that writes a reading order
    /// naming no file wrote something nobody can follow, and storing half of it would show a person a step that opens nothing.
    /// A text with no block leaves <see cref="ReviewReport.Empty"/> and answers false.
    /// </summary>
    public static bool TryParseReport(string? reviewerText, out ReviewReport report, out string? error)
    {
        report = ReviewReport.Empty;
        if (string.IsNullOrWhiteSpace(reviewerText))
        {
            error = "The reviewer's text is empty, so it carries no findings block.";
            return false;
        }

        if (!TryReadBlock(reviewerText, out var block))
        {
            error = "The reviewer's text carries no ```json findings block.";
            return false;
        }

        return TryReadReport(block, out report, out error);
    }

    /// <summary>
    /// The body of the last <c>```json</c> fence of <paramref name="text"/>. The fence is found by scanning backwards with
    /// <see cref="StringComparison.Ordinal"/> and its info string is compared with <see cref="StringComparison.OrdinalIgnoreCase"/>,
    /// so <c>```JSON</c> counts. The first fence met from the end is normally the closing one, whose info string is not
    /// <c>json</c>, so the scan walks on to its opening fence and reads up to the next fence - or, for a reviewer that forgot
    /// to close the block, up to the last closing brace of what follows.
    /// </summary>
    private static bool TryReadBlock(string text, out string block)
    {
        block = string.Empty;
        var search = text.Length;
        while (search > 0)
        {
            var open = text.LastIndexOf(Fence, search - 1, StringComparison.Ordinal);
            if (open < 0)
            {
                return false;
            }

            var infoStart = open + Fence.Length;
            var lineBreak = text.AsSpan(infoStart).IndexOfAny('\r', '\n');
            var infoEnd = lineBreak < 0 ? -1 : infoStart + lineBreak;
            var info = (infoEnd < 0 ? text.AsSpan(infoStart) : text.AsSpan(infoStart, infoEnd - infoStart)).Trim();
            if (info.Equals(JsonInfo, StringComparison.OrdinalIgnoreCase))
            {
                var bodyStart = infoEnd < 0 ? text.Length : infoEnd;
                if (bodyStart < text.Length && text[bodyStart] == '\r')
                {
                    bodyStart++;
                }

                if (bodyStart < text.Length && text[bodyStart] == '\n')
                {
                    bodyStart++;
                }

                var close = text.IndexOf(Fence, bodyStart, StringComparison.Ordinal);
                if (close >= 0)
                {
                    block = text[bodyStart..close];
                    return true;
                }

                // A reviewer that forgot the closing fence still wrote the block: it ends at the last closing brace, and what
                // follows is its verdict line and its prose.
                var rest = text[bodyStart..];
                var lastBrace = rest.LastIndexOf('}');
                block = lastBrace < 0 ? rest : rest[..(lastBrace + 1)];
                return true;
            }

            search = open;
        }

        return false;
    }

    /// <summary>Turns the block's JSON into findings and guidance; any shape problem fails the whole block, naming what is in it.</summary>
    private static bool TryReadReport(string block, out ReviewReport report, out string? error)
    {
        report = ReviewReport.Empty;
        error = null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(block);
        }
        catch (JsonException exception)
        {
            error = "The reviewer's findings block is not valid JSON: " + exception.Message;
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            JsonElement items;
            string? summary = null;
            IReadOnlyList<ReviewReadingStep> readingOrder = [];
            if (root.ValueKind == JsonValueKind.Array)
            {
                items = root;
            }
            else if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("findings", out var array)
                && array.ValueKind == JsonValueKind.Array)
            {
                items = array;
            }
            else if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("findings", out _))
            {
                // Guidance alone is a legal block: a review with nothing to report still says what the change does and where
                // to read it, and refusing that would throw away the one thing a clean review can tell a person.
                items = default;
            }
            else
            {
                error = "The reviewer's findings block must be a JSON array of findings or an object whose \"findings\" is an array.";
                return false;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!TryReadSummary(root, out summary, out error)
                    || !TryReadReadingOrder(root, out readingOrder, out error))
                {
                    return false;
                }
            }

            var parsed = new List<ReviewFinding>(items.ValueKind == JsonValueKind.Array ? items.GetArrayLength() : 0);
            var skipped = new List<string>();
            if (items.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in items.EnumerateArray())
                {
                    index++;
                    if (ReadFinding(item, index, out var itemError) is { } finding)
                    {
                        parsed.Add(finding);
                    }
                    else if (itemError is { } reason)
                    {
                        // One unreadable finding must not throw away the readable ones: the review's findings are the work a
                        // reviewer did, and losing all of them over one bad line is worse than storing the rest and naming it.
                        skipped.Add(reason);
                    }
                }
            }

            report = new ReviewReport(parsed, new ReviewGuide(summary, readingOrder));
            if (skipped.Count == 0)
            {
                return true;
            }

            error = string.Join(" ", skipped.Take(3))
                + (skipped.Count > 3 ? $" (+{skipped.Count - 3} more)" : string.Empty);
            return true;
        }
    }

    /// <summary>The block's optional <c>summary</c>: a string when present, and blank is the same as absent.</summary>
    private static bool TryReadSummary(JsonElement root, out string? summary, out string? error)
    {
        summary = null;
        error = null;
        if (!root.TryGetProperty("summary", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = "The reviewer's block has a 'summary' that is not a string.";
            return false;
        }

        var value = element.GetString()?.Trim();
        summary = string.IsNullOrEmpty(value) ? null : value;
        return true;
    }

    /// <summary>
    /// The block's optional <c>readingOrder</c>: one entry per step, each with a <c>path</c> and a <c>why</c>. Every entry has to
    /// name both, and more than <see cref="MaxReadingOrderSteps"/> of them fails the block rather than being clamped: a reviewer
    /// that lists twenty files is not offering an order a person can follow, and silently keeping the first twelve would show an
    /// order nobody wrote.
    /// </summary>
    private static bool TryReadReadingOrder(JsonElement root, out IReadOnlyList<ReviewReadingStep> steps, out string? error)
    {
        steps = [];
        error = null;
        if (!root.TryGetProperty("readingOrder", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = "The reviewer's block has a 'readingOrder' that is not an array.";
            return false;
        }

        if (element.GetArrayLength() > MaxReadingOrderSteps)
        {
            error = "The reviewer's 'readingOrder' lists " + element.GetArrayLength().ToString(CultureInfo.InvariantCulture)
                + " steps; at most " + MaxReadingOrderSteps.ToString(CultureInfo.InvariantCulture) + " are a reading order.";
            return false;
        }

        var parsed = new List<ReviewReadingStep>(element.GetArrayLength());
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            index++;
            var where = "Reading-order step #" + index.ToString(CultureInfo.InvariantCulture) + " of the reviewer's block";
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = where + " is not a JSON object.";
                return false;
            }

            var path = ReadRequiredString(item, "path");
            var why = ReadRequiredString(item, "why");
            if (path is null || why is null)
            {
                error = where + " needs a non-empty 'path' and a non-empty 'why' (one line: why a reader should start there).";
                return false;
            }

            parsed.Add(new ReviewReadingStep(path.Replace('\\', '/'), why));
        }

        steps = parsed;
        return true;
    }

    private static string? ReadRequiredString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>One finding of the block, or null with <paramref name="error"/> saying which one is wrong and how.</summary>
    private static ReviewFinding? ReadFinding(JsonElement element, int index, out string? error)
    {
        error = null;
        var where = "Finding #" + index.ToString(CultureInfo.InvariantCulture) + " of the reviewer's findings block";
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = where + " is not a JSON object.";
            return null;
        }

        if (!element.TryGetProperty("body", out var bodyElement) || bodyElement.ValueKind != JsonValueKind.String)
        {
            error = where + " has no 'body' string.";
            return null;
        }

        var body = bodyElement.GetString()?.Trim();
        if (string.IsNullOrEmpty(body))
        {
            error = where + " has an empty 'body'; a finding says what is wrong and how to fix it.";
            return null;
        }

        var severity = ReviewFindingSeverity.Major;
        if (element.TryGetProperty("severity", out var severityElement) && severityElement.ValueKind != JsonValueKind.Null)
        {
            if (severityElement.ValueKind != JsonValueKind.String || !TryReadSeverity(severityElement.GetString(), out severity))
            {
                error = where + " names a severity that is not one of blocking, major, minor or note.";
                return null;
            }
        }

        string? path = null;
        if (element.TryGetProperty("path", out var pathElement) && pathElement.ValueKind != JsonValueKind.Null)
        {
            if (pathElement.ValueKind != JsonValueKind.String)
            {
                error = where + " has a 'path' that is not a string.";
                return null;
            }

            path = pathElement.GetString()?.Trim();
            if (string.IsNullOrEmpty(path))
            {
                path = null;
            }
        }

        if (!TryReadLine(element, "startLine", where, out var startLine, out error)
            || !TryReadLine(element, "endLine", where, out var endLine, out error))
        {
            return null;
        }

        if (endLine is { } last)
        {
            var first = startLine ?? last;
            if (last < first)
            {
                error = where + " ends at line " + last.ToString(CultureInfo.InvariantCulture)
                    + " but starts at line " + first.ToString(CultureInfo.InvariantCulture)
                    + "; endLine is never before startLine.";
                return null;
            }

            startLine = first;
        }

        return new ReviewFinding(path, startLine, endLine, severity, body);
    }

    /// <summary>One optional line number of a finding: absent is fine, a non-positive or fractional value is not.</summary>
    private static bool TryReadLine(JsonElement element, string name, string where, out int? line, out string? error)
    {
        line = null;
        error = null;
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 1)
        {
            error = where + " has a '" + name + "' that is not a positive whole line number.";
            return false;
        }

        line = number;
        return true;
    }

    /// <summary>The reviewer's severity word; anything outside the four words the block allows is not read.</summary>
    private static bool TryReadSeverity(string? value, out ReviewFindingSeverity severity)
    {
        severity = ReviewFindingSeverity.Major;
        switch (value?.Trim().ToLowerInvariant())
        {
            case "note":
                severity = ReviewFindingSeverity.Note;
                return true;
            case "minor":
                severity = ReviewFindingSeverity.Minor;
                return true;
            case "major":
                severity = ReviewFindingSeverity.Major;
                return true;
            case "blocking":
                severity = ReviewFindingSeverity.Blocking;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// One unresolved review finding that holds a step back, as the gate reads it: <see cref="Id"/> is the review comment id in
/// <c>review_comments</c>, and <see cref="Path"/> with the <see cref="StartLine"/>/<see cref="EndLine"/> range says where it
/// points, null when it points nowhere.
/// </summary>
public sealed record BlockingReviewFinding(long Id, string? Path, int? StartLine, int? EndLine);

/// <summary>
/// The step gate's only database capability: the blocking findings a step still has open. Core has no database, so the app
/// answers this over <c>reviews.db</c> and hands it to <c>AgentHostOptions.ReviewFindings</c>. Null means the condition does
/// not exist, which is what a host without the store (a script, a test) gets.
/// <para>The implementation may throw: the gate treats a failure as "this condition cannot be judged" and refuses the step,
/// naming what broke - failing over would silently drop the only condition that reads a review's findings. Cancellation is the
/// one exception it passes on. A host that has no store at all passes null instead, and then the condition simply does not
/// exist.</para>
/// </summary>
public interface IReviewFindings
{
    /// <summary>
    /// The step's findings that are still open and heavy enough to block it (blocking and major; note and minor never
    /// block), oldest first. An empty list lets the step be marked done.
    /// </summary>
    /// <param name="sessionId">The session whose checklist holds the step.</param>
    /// <param name="stepId">The checklist step the reviewer reported against.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct);
}

/// <summary>
/// One reviewer finding to store, shaped for the store rather than for the parser: what the review panel shows as a comment
/// written by the reviewer (<c>author=reviewer</c>) and what <see cref="IReviewFindings"/> reads back for the gate.
/// </summary>
public sealed record NewReviewFinding(
    string? Path,
    int? StartLine,
    int? EndLine,
    ReviewFindingSeverity Severity,
    string Body);

/// <summary>
/// Where <c>request_review</c> writes the reviewer's structured findings, so a finding exists as an ordinary review comment
/// of the session before the verdict that reports it is recorded (<c>AgentHostOptions.ReviewFindingWriter</c>). Null means
/// findings are not stored: the verdict is still recorded and the report says the findings were not.
/// <para>The implementation may throw: the tool treats a failure as "not recorded" and still delivers the review, because
/// losing a row must never lose the review a turn is waiting for.</para>
/// </summary>
public interface IReviewFindingWriter
{
    /// <summary>Stores one review's findings under the step it was asked about; an empty list stores nothing.</summary>
    /// <param name="sessionId">The session whose review reported them.</param>
    /// <param name="stepId">The checklist step the review covered.</param>
    /// <param name="findings">The findings, in the order the reviewer wrote them.</param>
    /// <param name="ct">Cancels the write.</param>
    Task RecordAsync(string sessionId, string stepId, IReadOnlyList<NewReviewFinding> findings, CancellationToken ct);
}

/// <summary>
/// Where <c>request_review</c> stores the reviewer's guide (its summary and suggested reading order) for a step, so the next
/// person who opens the review sees what the change does and where to start instead of a bare list of findings. Null means
/// no guide is kept - the review itself is unaffected.
/// <para>The implementation may throw: a failure is reported back into the tool result and never fails the review.</para>
/// </summary>
public interface IReviewGuideWriter
{
    /// <summary>Stores one review's guide under the step it covers, replacing an earlier one for the same step.</summary>
    /// <param name="sessionId">The session whose review wrote it.</param>
    /// <param name="stepId">The checklist step the review covered, or null for a review of the branch.</param>
    /// <param name="workedDirectory">The worktree the review read, which is the workspace the guide belongs to.</param>
    /// <param name="guide">What the reviewer said; an <see cref="ReviewGuide.IsEmpty"/> guide stores nothing.</param>
    /// <param name="headCommit">The HEAD commit the review inspected, when known.</param>
    /// <param name="ct">Cancels the write.</param>
    Task RecordAsync(string sessionId, string? stepId, string workedDirectory, ReviewGuide guide, string? headCommit, CancellationToken ct);
}
