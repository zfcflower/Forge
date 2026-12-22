using System.Globalization;
using System.Text.Json;

namespace Forge.Core.Tools;

/// <summary>
/// Reads the one machine-readable report a reviewer ends with: the last <c>```json</c> block of its final text is the whole
/// contract - it carries the verdict beside the findings and the guide
/// (<c>{"verdict":"approve|request_changes","findings":[...],"summary":"...","readingOrder":[...]}</c>). The block is
/// validated as a whole: a block that is missing, is not JSON, lacks a valid verdict or a findings array, approves while
/// carrying a blocking/major finding, requests changes without a blocking/major finding, or holds any malformed finding or
/// reading-order step fails everything - the review then has no verdict and is not an approval. Unknown properties are
/// ignored. Never throws.
/// </summary>
public static class ReviewReportParser
{
    private const string Fence = "```";
    private const string JsonInfo = "json";

    /// <summary>How many reading-order steps a reviewer may suggest; past this the whole block is refused rather than clamped.</summary>
    public const int MaxReadingOrderSteps = 12;

    /// <summary>
    /// Reads the last <c>```json</c> block of <paramref name="reviewerText"/> (the fence and its <c>json</c> info string are
    /// matched case-insensitively, and the last block wins because a reviewer that sums up first still ends with the real one).
    /// </summary>
    /// <param name="reviewerText">The reviewer's final text; null or blank has no block.</param>
    /// <param name="report">The parsed report on success, <see cref="ReviewReport.Empty"/> otherwise.</param>
    /// <param name="error">One model-readable sentence saying what is wrong with the block; null on success.</param>
    /// <returns>True when the block parsed as a whole; false otherwise, never an exception.</returns>
    public static bool TryParse(string? reviewerText, out ReviewReport report, out string? error)
    {
        report = ReviewReport.Empty;
        if (string.IsNullOrWhiteSpace(reviewerText))
        {
            error = "The reviewer's text is empty, so it carries no report block.";
            return false;
        }

        if (!TryReadBlock(reviewerText, out var block))
        {
            // ThinkRail also accepts a bare JSON object as the whole final answer; keep the same fallback while still
            // rejecting ordinary prose or a malformed fenced block.
            var trimmed = reviewerText.Trim();
            if (trimmed.Length > 2 && trimmed[0] == '{' && trimmed[^1] == '}')
            {
                return TryRead(trimmed, out report, out error);
            }

            error = "The reviewer's text carries no ```json report block.";
            return false;
        }

        return TryRead(block, out report, out error);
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

                // A reviewer that forgot the closing fence still wrote the block: it ends at the last closing brace.
                var rest = text[bodyStart..];
                var lastBrace = rest.LastIndexOf('}');
                block = lastBrace < 0 ? rest : rest[..(lastBrace + 1)];
                return true;
            }

            search = open;
        }

        return false;
    }

    private static bool TryRead(string block, out ReviewReport report, out string? error)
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
            error = "The reviewer's report block is not valid JSON: " + exception.Message;
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The reviewer's report block must be a JSON object.";
                return false;
            }

            if (!TryReadVerdict(root, out var verdict, out error)
                || !TryReadSummary(root, out var summary, out error)
                || !TryReadReadingOrder(root, out var readingOrder, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                error = "The reviewer's report block must carry a \"findings\" array.";
                return false;
            }

            var findings = new List<ReviewFinding>(items.GetArrayLength());
            var index = 0;
            foreach (var item in items.EnumerateArray())
            {
                index++;
                var parsed = ReadFinding(item, index, out error);
                if (parsed is null)
                {
                    return false;
                }

                findings.Add(parsed);
            }

            if (verdict == ReviewVerdict.RequestChanges && findings.Count == 0)
            {
                error = "The reviewer's report requests changes without any finding; a request for changes names at least one finding.";
                return false;
            }

            var hasBlockingOrMajor = false;
            for (var findingIndex = 0; findingIndex < findings.Count; findingIndex++)
            {
                if (findings[findingIndex].Severity is ReviewFindingSeverity.Blocking or ReviewFindingSeverity.Major)
                {
                    hasBlockingOrMajor = true;
                    break;
                }
            }

            if (verdict == ReviewVerdict.Approve && hasBlockingOrMajor)
            {
                error = "The reviewer's report approves while carrying a blocking or major finding; an approving report may carry only minor or note findings.";
                return false;
            }

            if (verdict == ReviewVerdict.RequestChanges && !hasBlockingOrMajor)
            {
                error = "The reviewer's report requests changes without any blocking or major finding; request changes names at least one blocking or major finding.";
                return false;
            }

            report = new ReviewReport(verdict, findings, new ReviewGuide(summary, readingOrder));
            return true;
        }
    }

    /// <summary>The required <c>verdict</c>: exactly <c>approve</c> or <c>request_changes</c>.</summary>
    private static bool TryReadVerdict(JsonElement root, out ReviewVerdict verdict, out string? error)
    {
        verdict = ReviewVerdict.Unstructured;
        error = null;
        if (!root.TryGetProperty("verdict", out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = "The reviewer's report block must carry a \"verdict\" of \"approve\" or \"request_changes\".";
            return false;
        }

        var value = element.GetString();
        if (string.Equals(value, "approve", StringComparison.Ordinal))
        {
            verdict = ReviewVerdict.Approve;
            return true;
        }

        if (string.Equals(value, "request_changes", StringComparison.Ordinal))
        {
            verdict = ReviewVerdict.RequestChanges;
            return true;
        }

        error = "The reviewer's \"verdict\" must be \"approve\" or \"request_changes\".";
        return false;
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
    /// The block's optional <c>readingOrder</c>: one entry per step, each with a non-empty <c>path</c> and <c>why</c>. More
    /// than <see cref="MaxReadingOrderSteps"/> of them fails the block rather than being clamped: a reviewer that lists twenty
    /// files is not offering an order a person can follow, and silently keeping the first twelve would show an order nobody wrote.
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

    /// <summary>
    /// One finding of the block, or null with <paramref name="error"/> saying what is wrong with it. Every finding is
    /// validated: one malformed finding fails the whole report rather than being skipped.
    /// </summary>
    private static ReviewFinding? ReadFinding(JsonElement element, int index, out string? error)
    {
        error = null;
        var where = "Finding #" + index.ToString(CultureInfo.InvariantCulture) + " of the reviewer's report block";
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

        if (startLine is not null && path is null)
        {
            error = where + " names a 'startLine' without a 'path'; a line number needs the file it belongs to.";
            return null;
        }

        if (endLine is not null && startLine is null)
        {
            error = where + " names an 'endLine' without a 'startLine'.";
            return null;
        }

        if (endLine is { } last && startLine is { } first && last < first)
        {
            error = where + " ends at line " + last.ToString(CultureInfo.InvariantCulture)
                + " but starts at line " + first.ToString(CultureInfo.InvariantCulture)
                + "; endLine is never before startLine.";
            return null;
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
