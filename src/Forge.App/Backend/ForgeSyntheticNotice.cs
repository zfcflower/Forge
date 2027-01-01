using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Prompts;
using Forge.Core.Tools;

using Forge.App.Localization;

namespace Forge.App.Backend;

internal enum ForgeSyntheticTone
{
    Completed,
    Info,
    Warning,
    Error,
}

internal sealed record ForgeSyntheticNoticeContent(
    string Heading,
    string Detail,
    string Body,
    ForgeSyntheticTone Tone,
    ReviewVerdict? ReviewVerdict = null)
{
    public bool IsError => Tone == ForgeSyntheticTone.Error;

    public bool IsWarning => Tone == ForgeSyntheticTone.Warning;

    public bool IsReviewApproved => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.Approve;

    public bool IsReviewChangesRequested => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.RequestChanges;

    public bool IsReviewUnstructured => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.Unstructured;

    public string TargetId { get; init; } = string.Empty;

    public bool TargetIsSubAgent { get; init; }

    public bool HasDetail => Detail.Length > 0;

    public string? Tooltip => Detail.Length == 0
        ? Body.Length > 0 ? Body : null
        : Body.Length == 0
            ? Detail
            : Body.Contains(Detail, StringComparison.Ordinal)
                ? Body
                : string.Concat(Detail, "\n\n", Body);
}

/// <summary>
/// Parses a stored synthetic user message into the
/// completion/receipt notice shape shown in the transcript (background-result XML, session reply marker,
/// shell/code/subagent/background sources) without UI dependencies.
/// </summary>
internal static class ForgeSyntheticNotice
{
    public static ForgeSyntheticNoticeContent? TryCreate(ChatMessage? message)
    {
        if (message is not { Kind: MessageKind.Synthetic })
        {
            return null;
        }

        var body = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text)
            {
                if (body.Length > 0)
                {
                    body.Append('\n');
                }

                body.Append(text.Text);
            }
        }

        return TryCreate(body.ToString(), message.Source, message.Description);
    }

    public static ForgeSyntheticNoticeContent? TryCreate(string? text, string? source, string? description)
    {
        text ??= string.Empty;
        if (text.StartsWith("<background-result", StringComparison.Ordinal))
        {
            var attributes = ParseOpeningTag(text, out var element);
            if (IsKnownBackgroundKind(attributes.GetValueOrDefault("kind"), source, description))
            {
                return BackgroundResult(text, source, description, attributes, element);
            }
        }

        if (text.StartsWith(SessionReplies.Marker, StringComparison.Ordinal))
        {
            return SessionReply(text);
        }

        return source switch
        {
            SyntheticSources.Shell => BackgroundResult(text, source, description, [], 0),
            SyntheticSources.CodeMode => BackgroundResult(text, source, description, [], 0),
            SyntheticSources.Subagent => BackgroundResult(text, source, description, [], 0),
            SyntheticSources.Background => BackgroundResult(text, source, description, [], 0),
            SyntheticSources.Session => SessionReply(text, description),
            SyntheticSources.Resume => new ForgeSyntheticNoticeContent(
                Loc.Instance["session.message.resumeNotice"],
                string.Empty,
                text,
                ForgeSyntheticTone.Info),
            SyntheticSources.Fork => new ForgeSyntheticNoticeContent(
                Loc.Instance["session.message.forkNotice"],
                string.Empty,
                text,
                ForgeSyntheticTone.Info),
            _ => null,
        };
    }

    private static bool IsKnownBackgroundKind(string? kind, string? source, string? description)
    {
        var resolved = kind is { Length: > 0 } ? kind : source is { Length: > 0 } && source != SyntheticSources.Background
            ? source
            : description;
        return resolved is SyntheticSources.Shell or SyntheticSources.CodeMode or SyntheticSources.Subagent
            || (resolved is { Length: > 0 }
                && (source is SyntheticSources.Shell or SyntheticSources.CodeMode or SyntheticSources.Subagent
                    or SyntheticSources.Background));
    }

    private static ForgeSyntheticNoticeContent BackgroundResult(
        string text,
        string? source,
        string? description,
        Dictionary<string, string> attributes,
        int element)
    {
        var kind = attributes.GetValueOrDefault("kind");
        if (string.IsNullOrEmpty(kind))
        {
            kind = source is SyntheticSources.Shell or SyntheticSources.CodeMode or SyntheticSources.Subagent
                ? source
                : description is SyntheticSources.Shell or SyntheticSources.CodeMode or SyntheticSources.Subagent
                    ? description
                    : source == SyntheticSources.Background ? "background" : source ?? "notice";
        }

        var state = attributes.GetValueOrDefault("state");
        if (string.IsNullOrEmpty(state))
        {
            state = "completed";
        }

        var status = StateText(state);
        var tone = StateTone(state);
        var mark = StateMark(state);
        var actor = kind switch
        {
            SyntheticSources.Shell => Loc.Instance["session.synthetic.actor.shell"],
            SyntheticSources.CodeMode => Loc.Instance["session.synthetic.actor.script"],
            // A sub-agent report names the child by the internal id its receipt carries (Worker-1); a report without one
            // still names it by the kind the message description holds.
            SyntheticSources.Subagent => attributes.GetValueOrDefault("agent") is { Length: > 0 } agentId
                ? agentId
                : description is { Length: > 0 } ? description : Loc.Instance["session.synthetic.actor.subagent"],
            _ => description is { Length: > 0 } ? description : Loc.Instance["session.synthetic.actor.notice"],
        };
        var heading = Loc.Instance.Format("session.synthetic.heading", mark, actor, status);
        var detail = kind switch
        {
            SyntheticSources.Shell => attributes.GetValueOrDefault("command") ?? description ?? string.Empty,
            SyntheticSources.CodeMode => attributes.GetValueOrDefault("id") ?? string.Empty,
            SyntheticSources.Subagent => attributes.GetValueOrDefault("description") is { Length: > 0 } subagent
                && !string.Equals(subagent, description, StringComparison.Ordinal)
                    ? subagent
                    : string.Empty,
            _ => description ?? string.Empty,
        };
        var body = element > 0 ? ResultBody(text, element) : text;
        var reviewVerdict = IsReviewerReport(kind, description, attributes)
            ? ParseReviewVerdict(body) ?? (state == "running" ? null : ReviewVerdict.Unstructured)
            : (ReviewVerdict?)null;
        var targetIsSubAgent = string.Equals(kind, SyntheticSources.Subagent, StringComparison.Ordinal);
        var targetId = string.Empty;
        if (targetIsSubAgent)
        {
            if (!attributes.TryGetValue("sessionID", out targetId) || string.IsNullOrEmpty(targetId))
            {
                attributes.TryGetValue("sessionId", out targetId);
                targetId ??= string.Empty;
            }
        }
        else
        {
            targetId = attributes.GetValueOrDefault("id") ?? string.Empty;
        }

        return new ForgeSyntheticNoticeContent(heading, detail, body, tone, reviewVerdict)
        {
            TargetId = targetId,
            TargetIsSubAgent = targetIsSubAgent,
        };
    }

    private static bool IsReviewerReport(string? kind, string? description, Dictionary<string, string> attributes) =>
        string.Equals(kind, SyntheticSources.Subagent, StringComparison.Ordinal)
        && (string.Equals(description, BuiltInAgents.Reviewer.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(attributes.GetValueOrDefault("description"), BuiltInAgents.Reviewer.Name, StringComparison.OrdinalIgnoreCase));

    private static ReviewVerdict? ParseReviewVerdict(string body)
    {
        var end = body.IndexOf('\n');
        var first = (end < 0 ? body : body[..end]).Trim();
        if (first == ReviewReportText.VerdictLine(ReviewVerdict.Approve))
        {
            return ReviewVerdict.Approve;
        }

        if (first == ReviewReportText.VerdictLine(ReviewVerdict.RequestChanges))
        {
            return ReviewVerdict.RequestChanges;
        }

        return first == ReviewReportText.VerdictLine(ReviewVerdict.Unstructured) ? ReviewVerdict.Unstructured : null;
    }

    private static ForgeSyntheticNoticeContent SessionReply(string text, string? description = null)
    {
        var lineEnd = text.IndexOf('\n');
        var header = lineEnd < 0 ? text : text[..lineEnd];
        var report = lineEnd < 0 ? string.Empty : text[(lineEnd + 1)..];
        if (report.StartsWith(SessionReplies.ReportPrefix, StringComparison.Ordinal))
        {
            report = report[SessionReplies.ReportPrefix.Length..];
        }

        var dispatch = string.Empty;
        var hash = header.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            var end = hash + 1;
            while (end < header.Length && char.IsAsciiDigit(header[end]))
            {
                end++;
            }

            if (end > hash + 1)
            {
                dispatch = header[(hash + 1)..end];
            }
        }

        var from = description ?? string.Empty;
        var fromAt = header.IndexOf(SessionReplies.FromMark, StringComparison.Ordinal);
        if (fromAt >= 0)
        {
            var start = fromAt + SessionReplies.FromMark.Length;
            var end = header.IndexOf(SessionReplies.StatusMark, start, StringComparison.Ordinal);
            if (end < 0)
            {
                end = header.IndexOf(HarnessMarkers.ReminderEnd, start, StringComparison.Ordinal);
            }

            if (end > start)
            {
                from = WebUtility.HtmlDecode(header[start..end]).Trim();
            }
        }

        var status = SessionReplyStatus.Completed;
        var statusAt = header.LastIndexOf(SessionReplies.StatusMark, StringComparison.Ordinal);
        if (statusAt >= 0)
        {
            var start = statusAt + SessionReplies.StatusMark.Length;
            var end = header.IndexOf(HarnessMarkers.ReminderEnd, start, StringComparison.Ordinal);
            var value = (end < 0 ? header[start..] : header[start..end]).Trim();
            if (value.StartsWith("失败", StringComparison.Ordinal) || value.StartsWith("Failed", StringComparison.Ordinal))
            {
                status = SessionReplyStatus.Failed;
            }
            else if (value.StartsWith("已停止", StringComparison.Ordinal) || value.StartsWith("Stopped", StringComparison.Ordinal))
            {
                status = SessionReplyStatus.Stopped;
            }
        }

        var state = status switch
        {
            SessionReplyStatus.Failed => "error",
            SessionReplyStatus.Stopped => "cancelled",
            _ => "completed",
        };
        var tone = StateTone(state);
        var mark = StateMark(state);
        var heading = dispatch.Length > 0 && from.Length > 0
            ? Loc.Instance.Format("session.synthetic.sessionReply", mark, dispatch, from)
            : Loc.Instance.Format(
                "session.synthetic.heading",
                mark,
                from.Length > 0 ? from : Loc.Instance["session.synthetic.actor.notice"],
                StateText(state));
        var summary = FirstLine(WebUtility.HtmlDecode(report));
        return new ForgeSyntheticNoticeContent(heading, summary, TrimBody(report.Length > 0 ? report : text), tone);
    }

    private static string StateText(string state) => state switch
    {
        "completed" => Loc.Instance["session.backgroundJobs.status.completed"],
        "error" => Loc.Instance["automations.settings.status.failed"],
        "cancelled" => Loc.Instance["questions.transcript.cancelled"],
        "running" => Loc.Instance["session.backgroundJobs.status.running"],
        _ => state,
    };

    private static string StateMark(string state) => state == "completed" ? "↳" : "!";

    private static ForgeSyntheticTone StateTone(string state) => state switch
    {
        "error" => ForgeSyntheticTone.Error,
        "cancelled" => ForgeSyntheticTone.Warning,
        "running" => ForgeSyntheticTone.Info,
        "completed" => ForgeSyntheticTone.Completed,
        _ => ForgeSyntheticTone.Info,
    };

    private static Dictionary<string, string> ParseOpeningTag(string text, out int end)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        end = 0;
        var close = text.IndexOf('>');
        if (close < 0)
        {
            return attributes;
        }

        end = close;
        var start = text.IndexOf(' ');
        if (start < 0 || start > close)
        {
            return attributes;
        }

        var index = start;
        while (index < close)
        {
            while (index < close && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            var nameStart = index;
            while (index < close && text[index] is not ('=' or ' ' or '\t' or '\r' or '\n'))
            {
                index++;
            }

            if (index == nameStart || index >= close || text[index] != '=')
            {
                break;
            }

            var name = text[nameStart..index];
            index++;
            if (index >= close || text[index] is not ('"' or '\''))
            {
                break;
            }

            var quote = text[index++];
            var valueStart = index;
            while (index < close && text[index] != quote)
            {
                index++;
            }

            if (index >= close)
            {
                break;
            }

            attributes[name] = WebUtility.HtmlDecode(text[valueStart..index]);
            index++;
        }

        return attributes;
    }

    private static string ResultBody(string text, int openingTagEnd)
    {
        var start = openingTagEnd + 1;
        if (start < text.Length && text[start] == '\n')
        {
            start++;
        }

        const string closing = "</background-result>";
        var end = text.LastIndexOf(closing, StringComparison.Ordinal);
        if (end < start)
        {
            end = text.Length;
        }

        return TrimBody(text[start..end]);
    }

    private static string TrimBody(string text)
    {
        var value = text.Trim();
        return value.Length == 0 ? string.Empty : WebUtility.HtmlDecode(value);
    }

    private static string FirstLine(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            if (c is '\r' or '\n')
            {
                if (builder.Length > 0)
                {
                    break;
                }

                continue;
            }

            if (!char.IsWhiteSpace(c) || builder.Length > 0)
            {
                builder.Append(c);
            }
        }

        var line = builder.ToString().Trim();
        return line.Length <= 80
            ? line
            : string.Concat(line.AsSpan(0, 80), "…");
    }
}
