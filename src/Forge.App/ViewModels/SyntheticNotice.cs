using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Core.Prompts;
using Forge.Core.Tools;

namespace Forge.App.ViewModels;

internal enum SyntheticNoticeTone
{
    Completed,
    Info,
    Warning,
    Error,
}

/// <summary>
/// One synthetic completion notice in the form OpenCode's transcript draws it: a compact notice row with a heading naming
/// the actor and outcome (for example <c>↳ Shell finished · echo hi</c> or <c>! Worker running</c>) and the full body kept
/// for its tooltip. The model-facing text stays untouched; only the reader's view is summarized.
/// </summary>
internal sealed class SyntheticNoticeContent(
    LocText heading,
    string detail,
    string body,
    SyntheticNoticeTone tone,
    ReviewVerdict? reviewVerdict = null)
{
    public LocText HeadingText { get; } = heading;

    /// <summary>What the row prints after its heading: a review's verdict status, or the detail a report carries (a
    /// command, a reply's first line). The reviewer's own report has no separate detail, so its verdict takes the slot.</summary>
    public string Detail => ReviewStatus.Length > 0 ? ReviewStatus : detail;

    public ReviewVerdict? ReviewVerdict { get; } = reviewVerdict;

    /// <summary>Whether the review approved the change, so the row draws its verdict in the success colour.</summary>
    public bool IsReviewApproved => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.Approve;

    /// <summary>Whether the review asked for changes, so the row draws its verdict in the warning colour.</summary>
    public bool IsReviewChangesRequested => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.RequestChanges;

    /// <summary>Whether the review gave no verdict, which keeps its status a neutral grey.</summary>
    public bool IsReviewUnstructured => ReviewVerdict == Forge.Core.Tools.ReviewVerdict.Unstructured;

    private string ReviewStatus => ReviewVerdict is { } verdict ? PlanStrings.ReviewLine(verdict, 0) : string.Empty;

    public bool HasDetail => Detail.Length > 0;

    public string Body { get; } = body;

    public SyntheticNoticeTone Tone { get; } = tone;

    public bool IsError => Tone == SyntheticNoticeTone.Error;

    public bool IsWarning => Tone == SyntheticNoticeTone.Warning;

    /// <summary>The full hover text: the body, with the detail line kept when the body does not already hold it.</summary>
    public string? Tooltip => Detail.Length == 0
        ? Body.Length > 0 ? Body : null
        : Body.Length == 0
            ? Detail
            : Body.Contains(Detail, StringComparison.Ordinal)
                ? Body
                : string.Concat(Detail, "\n\n", Body);
}

internal static class SyntheticNotice
{
    public static SyntheticNoticeContent? TryCreate(ChatMessage? message)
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

    public static SyntheticNoticeContent? TryCreate(string? text, string? source, string? description)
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

    private static SyntheticNoticeContent BackgroundResult(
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
            SyntheticSources.Shell => SessionStrings.SyntheticShellActor(),
            SyntheticSources.CodeMode => SessionStrings.SyntheticScriptActor(),
            SyntheticSources.Subagent => description is { Length: > 0 }
                ? LocText.Literal(description)
                : SessionStrings.SyntheticSubagentActor(),
            _ => description is { Length: > 0 }
                ? LocText.Literal(description)
                : SessionStrings.SyntheticNoticeActor(),
        };
        var heading = SessionStrings.SyntheticHeading(mark, actor, status);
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
        return new SyntheticNoticeContent(heading, detail, body, tone, reviewVerdict);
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

    private static SyntheticNoticeContent SessionReply(string text, string? description = null)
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
            if (value.StartsWith("失败", StringComparison.Ordinal))
            {
                status = SessionReplyStatus.Failed;
            }
            else if (value.StartsWith("已停止", StringComparison.Ordinal))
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
            ? SessionStrings.SyntheticSessionReply(mark, dispatch, from)
            : SessionStrings.SyntheticHeading(
                mark,
                from.Length > 0 ? LocText.Literal(from) : SessionStrings.SyntheticNoticeActor(),
                StateText(state));
        var summary = FirstLine(WebUtility.HtmlDecode(report));
        return new SyntheticNoticeContent(heading, summary, TrimBody(report.Length > 0 ? report : text), tone);
    }

    private static LocText StateText(string state) => state switch
    {
        "completed" => SessionStrings.SyntheticStatusCompleted(),
        "error" => SessionStrings.SyntheticStatusFailed(),
        "cancelled" => SessionStrings.SyntheticStatusCancelled(),
        "running" => SessionStrings.SyntheticStatusRunning(),
        _ => LocText.Literal(state),
    };

    private static string StateMark(string state) => state == "completed" ? "↳" : "!";

    private static SyntheticNoticeTone StateTone(string state) => state switch
    {
        "error" => SyntheticNoticeTone.Error,
        "cancelled" => SyntheticNoticeTone.Warning,
        "running" => SyntheticNoticeTone.Info,
        "completed" => SyntheticNoticeTone.Completed,
        _ => SyntheticNoticeTone.Info,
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

/// <summary>A standalone synthetic completion notice row in the transcript.</summary>
internal sealed class SyntheticNoticeViewModel(SyntheticNoticeContent content) : TranscriptItemViewModel
{
    public SyntheticNoticeContent Content { get; } = content;

    public string Heading => Content.HeadingText.Resolve();

    public string Detail => Content.Detail;

    public bool HasDetail => Content.HasDetail;

    public string Body => Content.Body;

    public string? Tooltip => Content.Tooltip;

    public bool IsError => Content.IsError;

    public bool IsWarning => Content.IsWarning;

    public bool IsReviewApproved => Content.IsReviewApproved;

    public bool IsReviewChangesRequested => Content.IsReviewChangesRequested;

    public bool IsReviewUnstructured => Content.IsReviewUnstructured;

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(Tooltip));
    }
}

/// <summary>A synthetic completion notice delivered into a running turn at a tool-batch boundary.</summary>
internal sealed class TurnSyntheticNoticeViewModel(SyntheticNoticeContent content) : TurnBlockViewModel
{
    public SyntheticNoticeContent Content { get; } = content;

    public string Heading => Content.HeadingText.Resolve();

    public string Detail => Content.Detail;

    public bool HasDetail => Content.HasDetail;

    public string Body => Content.Body;

    public string? Tooltip => Content.Tooltip;

    public bool IsError => Content.IsError;

    public bool IsWarning => Content.IsWarning;

    public bool IsReviewApproved => Content.IsReviewApproved;

    public bool IsReviewChangesRequested => Content.IsReviewChangesRequested;

    public bool IsReviewUnstructured => Content.IsReviewUnstructured;

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(Tooltip));
    }
}
