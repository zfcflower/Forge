namespace Forge.Abstractions;

/// <summary>How a session's own delivered or answer turn ended; the reply receipt's status is always one of these, never absent.
/// A cancelled turn maps to <see cref="Stopped"/> at the call site; adding a member here means teaching
/// <see cref="SessionReplies.StatusText"/> about it (the switch throws instead of guessing).</summary>
public enum SessionReplyStatus
{
    Completed,
    Failed,
    Stopped,
}

/// <summary>
/// Session-to-session messaging between Active main sessions of one workspace and the background-result receipt shape: the one
/// delivery tool name, the reply receipt's fixed two-line shape, and the caps that bound what a receipt costs in context. Kept
/// in one place so the producer (Core) and the transcript card (App) cannot drift; the receipt text is also what the model
/// reads next turn.
/// </summary>
public static class SessionReplies
{
    /// <summary>The delivery tool. Pure async: it returns as soon as the message is queued, never a reply.</summary>
    public const string ToolName = "message_session";

    /// <summary>
    /// The tool's parameter schema, kept here so Core (the tool) and App (the `@` picker and the receipt card) cannot drift:
    /// <c>target</c> is another active main session's name in the same workspace (or its session id), and <c>message</c> is
    /// what the target reads as its next user message.
    /// </summary>
    public const string InputSchemaJson =
        """{"type":"object","properties":{"target":{"type":"string","description":"Target session name from the tree or `@` picker (or its session id); must be unique among active main sessions in this workspace."},"message":{"type":"string","description":"Next user message for the target session."}},"required":["target","message"],"additionalProperties":false}""";

    /// <summary>The report is cut at this many characters, or <see cref="ReportLineLimit"/> lines, whichever comes first.</summary>
    public const int ReportCharLimit = 4000;

    public const int ReportLineLimit = 250;

    /// <summary>
    /// Every session-to-session reply receipt starts with this; the transcript recognises a reply receipt by it instead of
    /// guessing from the text. It is the reminder's own opening followed by the word, so a reply receipt is a high-priority
    /// notice by shape as well as by name. Background results use their own <c>&lt;background-result&gt;</c> wrapper.
    /// </summary>
    public const string Marker = HarnessMarkers.ReminderStart + "会话回复";

    /// <summary>
    /// The note a cut report ends with, so a reader knows the rest did not fit. A fact, not a parenthesized sentence: the
    /// receipt's second line is the target's own text, and everything the harness adds after it has to be one of the two
    /// shapes a reader can tell from that text.
    /// </summary>
    public static string CutNote { get; } =
        "\n" + HarnessMarkers.Fact(
            $"report cut at {ReportCharLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters / "
            + $"{ReportLineLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)} lines · the rest is not in this receipt");

    /// <summary>
    /// Cuts a report to what a receipt can carry <b>with the note that says it was cut</b>: the note's line and length are
    /// reserved first, so the result always passes the caps that <see cref="Build"/> and <see cref="BuildChildReport"/> enforce.
    /// The one caller that needs it is the receipt built when the full report could not be stored as an artifact - every other
    /// receipt either fits or carries a pointer to the stored copy.
    /// </summary>
    public static string Cut(string report)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Escaped before cutting: the caps measure what is actually sent, and escaping grows the text. Cutting first
        // would hand Build a report that fits as written and exceeds the cap once a tag became an entity, so the one
        // receipt that has no artifact to point at would throw - the exact loss Cut exists to prevent.
        report = Defused(report);
        var budget = ReportCharLimit - CutNote.Length;
        var builder = new System.Text.StringBuilder(Math.Min(report.Length, budget) + CutNote.Length);
        var used = 0;
        var lines = 0;
        foreach (var line in report.AsSpan().EnumerateLines())
        {
            if (lines == ReportLineLimit - 1)
            {
                break;
            }

            var separator = lines > 0 ? 1 : 0;
            if (used + separator + line.Length > budget)
            {
                break;
            }

            if (separator == 1)
            {
                builder.Append('\n');
                used++;
            }

            builder.Append(line);
            used += line.Length;
            lines++;
        }

        return builder.Append(CutNote).ToString();
    }

    /// <summary>The status word used on the wire; a failure or stop always carries its reason, flattened to one line so the receipt's header stays one line. An unmapped status throws rather than reading as success.</summary>
    public static string StatusText(SessionReplyStatus status, string? reason = null) => status switch
    {
        SessionReplyStatus.Completed => "完成",
        SessionReplyStatus.Failed => $"失败({Reason(reason)})",
        SessionReplyStatus.Stopped => $"已停止({Reason(reason)})",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A reply status added to the enum must be mapped here explicitly."),
    };

    /// <summary>
    /// Builds the receipt the initiator's transcript gets once the target's turn ended — completed, failed or stopped alike.
    /// Header line, then the report. The header names the sender and the dispatch number the initiator's own
    /// <c>message_session</c> answer carried, and it names the message it answers by <paramref name="promptSeq"/> - the seq of
    /// the initiator's own dispatch call, printed as the <c>session_read</c> call that reads it back. Delivery is asynchronous,
    /// so those two are what tie this receipt to the one message it answers; the receipt never quotes the prompt, because a
    /// shortened copy is neither the words that were sent nor a way to fetch them (0 means no dispatch message exists to point
    /// at, and the field is left out). Pass the <em>full</em> report: this method applies the caps, and a report that
    /// does not fit <b>requires</b> an <paramref name="artifactId"/> (throwing otherwise) so the part that was cut is never lost
    /// without a way to read it back. With an id the pointer is always appended, whether or not the cut lost anything.
    /// </summary>
    /// <exception cref="ArgumentException">The report exceeds the caps and <paramref name="artifactId"/> is null.</exception>
    /// <summary>The receipt header's separators, one definition for the producer and every reader of the wire text.</summary>
    public const string FromMark = " · 来自 ";

    public const string StatusMark = " · 状态:";

    /// <summary>What the receipt calls the message it answers: the <c>session_read</c> call that reads it back.</summary>
    public const string AboutMark = " · 回你投递的: ";

    /// <summary>What the receipt's second line starts with before the report itself.</summary>
    public const string ReportPrefix = "报告: ";

    /// <summary>One definition of the origin frame OpenCode puts before a prompt another session delivered.</summary>
    public static string OriginNote(string sessionId) =>
        $"[From session {sessionId} — respond normally here, do not reply back unless asked]";

    public static string Build(
        string dispatchId,
        string fromSession,
        SessionReplyStatus status,
        string? reason,
        long promptSeq,
        string report,
        string? artifactId = null)
    {
        report = Defused(report);
        var text = new System.Text.StringBuilder(128 + Math.Min(report.Length, ReportCharLimit));
        text.Append(Marker).Append(" #").Append(Label(dispatchId, 24))
            .Append(FromMark).Append(Label(Defused(fromSession)))
            .Append(StatusMark).Append(StatusText(status, reason));
        AppendPrompt(text, AboutMark, promptSeq);
        text.Append(HarnessMarkers.ReminderEnd).Append('\n').Append(ReportPrefix);
        var store = string.IsNullOrWhiteSpace(artifactId) ? null : Label(artifactId, 80);
        var fitted = AppendCapped(text, report);
        if (!fitted && store is null)
        {
            throw new ArgumentException("A report past the caps must be stored as an artifact first; pass its id.", nameof(artifactId));
        }

        if (!fitted || store is not null)
        {
            AppendFullReport(text, store!);
        }

        return text.ToString();
    }

    /// <summary>
    /// The pointer line plus the call that reads the stored report back: the id alone names a tool nobody told the model to
    /// use, and the tool description is a different message from this receipt.
    /// </summary>
    private static void AppendFullReport(System.Text.StringBuilder text, string artifactId) =>
        text.Append('\n').Append(HarnessMarkers.FactJoin(
            "full report: artifact '" + artifactId + "'",
            "next: read_artifact {\"artifactId\":\"" + artifactId + "\"}"));

    /// <summary>
    /// Names the message a receipt answers: one call the model can copy as it stands, reading exactly that message. Nothing is
    /// quoted - the field is a way back to the reader's own words, not a shortened copy of them - so a dispatch with no
    /// message of its own (seq 0) leaves the field out entirely rather than printing a call that reads nothing.
    /// </summary>
    private static void AppendPrompt(System.Text.StringBuilder text, string mark, long promptSeq)
    {
        if (promptSeq <= 0)
        {
            return;
        }

        text.Append(mark)
            .Append("session_read {\"messageID\":\"")
            .Append(SessionMessageIds.ForMessage(promptSeq))
            .Append("\",\"full\":true}");
    }

    /// <summary>
    /// Builds the background result one background sub-agent leaves in its parent session when it ends. It has the same
    /// <c>&lt;background-result&gt;</c> shape as a background shell or script result, with the child's session id, state and
    /// kind in its attributes and its report as the body; a synthetic user-role message, never a system reminder.
    /// </summary>
    /// <exception cref="ArgumentException">The report exceeds the caps and <paramref name="artifactId"/> is null.</exception>
    public static string BuildChildReport(
        string childSessionId,
        string kind,
        SessionReplyStatus status,
        string? reason,
        string report,
        string? artifactId = null,
        bool running = false)
    {
        report = Defused(report);
        var text = new System.Text.StringBuilder(160 + Math.Min(report.Length, ReportCharLimit));
        text.Append("<background-result kind=\"subagent\" sessionID=\"").Append(EscapeAttribute(childSessionId))
            .Append("\" state=\"").Append(StateName(status, running))
            .Append("\" description=\"").Append(EscapeAttribute(kind)).Append("\">");
        if (!string.IsNullOrWhiteSpace(reason) && status != SessionReplyStatus.Completed)
        {
            text.Append("\nstop reason: ").Append(Label(Defused(reason.Trim()), 120));
        }

        text.Append('\n');
        var store = string.IsNullOrWhiteSpace(artifactId) ? null : Label(artifactId, 80);
        var fitted = AppendCapped(text, report);
        if (!fitted && store is null)
        {
            throw new ArgumentException("A report past the caps must be stored as an artifact first; pass its id.", nameof(artifactId));
        }

        if (!fitted || store is not null)
        {
            AppendFullReport(text, store!);
        }

        text.Append("\n</background-result>");
        return text.ToString();
    }

    private static string StateName(SessionReplyStatus status, bool running) =>
        running
            ? "running"
            : status switch
            {
                SessionReplyStatus.Completed => "completed",
                SessionReplyStatus.Failed => "error",
                SessionReplyStatus.Stopped => "cancelled",
                _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A reply status added to the enum must be mapped here explicitly."),
            };

    private static string EscapeAttribute(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\r' or '\n' => ' ',
                _ => c,
            });
        }

        return builder.ToString();
    }

    /// <summary>
    /// Appends the report up to the caps and says whether <em>all</em> of it fit — the caller hangs the artifact pointer on that
    /// answer instead of comparing lengths, which a multi-line report (CRLF separators) would mis-report as truncated.
    /// </summary>
    private static bool AppendCapped(System.Text.StringBuilder text, string report)
    {
        var used = 0;
        var lines = 0;
        foreach (var line in report.AsSpan().EnumerateLines())
        {
            if (lines == ReportLineLimit)
            {
                return false;
            }

            var separator = lines > 0 ? 1 : 0;
            if (used + separator + line.Length <= ReportCharLimit)
            {
                if (separator == 1)
                {
                    text.Append('\n');
                    used++;
                }

                text.Append(line);
                used += line.Length;
                lines++;
                continue;
            }

            // What still fits is kept (a first line can be longer than the whole cap), the rest goes to the artifact.
            var room = ReportCharLimit - used - separator;
            if (room > 0 && room < line.Length && char.IsLowSurrogate(line[room]))
            {
                room--;
            }

            if (room > 0)
            {
                if (separator == 1)
                {
                    text.Append('\n');
                }

                text.Append(line[..room]);
            }

            return false;
        }

        return true;
    }

    private static string Reason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "原因未知" : Label(Defused(reason.Trim()), 120);

    /// <summary>
    /// The target's own words, neutralized: the report and the stop reason arrive inside a receipt that the harness and the
    /// model read as a structural shape, so a reminder or background-result tag inside them would ride a shape the caller
    /// obeys. Same rule as every tool result (<see cref="HarnessMarkers.Defuse"/>), applied here because a receipt is not a tool
    /// result and never passes through the loop's single entry.
    /// </summary>
    private static string Defused(string text) => HarnessMarkers.Defuse(text);

    /// <summary>One line, no runs of whitespace, optionally capped at <paramref name="limit"/> characters with trailing “…”.</summary>
    private static string Label(string value, int? limit = 60)
    {
        var text = new System.Text.StringBuilder(limit is { } max ? Math.Min(value.Length, max) + 1 : value.Length);
        var pendingSpace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = text.Length > 0;
                continue;
            }

            if (limit is { } cap && text.Length >= cap)
            {
                return text.Append('…').ToString();
            }

            if (pendingSpace)
            {
                text.Append(' ');
                pendingSpace = false;
            }

            text.Append(c);
        }

        return text.ToString();
    }
}
