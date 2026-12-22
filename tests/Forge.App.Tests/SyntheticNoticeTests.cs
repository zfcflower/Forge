using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using TextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Synthetic replies (background job results, sub-agent reports and session reply receipts) keep OpenCode's notice shape:
/// a compact actor/outcome line with the model-facing body on hover, never a user bubble carrying raw XML.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SyntheticNoticeTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_background_shell_result_reads_as_a_shell_notice_with_its_command_and_body()
    {
        const string text = """
            <background-result kind="shell" id="shell-1" state="completed" command="echo hi">
            hi
            </background-result>
            """;
        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Shell, "echo hi");

        Assert.NotNull(content);
        Assert.Equal(
            SessionStrings.SyntheticHeading("↳", SessionStrings.SyntheticShellActor(), SessionStrings.SyntheticStatusCompleted()).Resolve(),
            content.HeadingText.Resolve());
        Assert.Equal("echo hi", content.Detail);
        Assert.Equal("hi", content.Body);
        Assert.Equal(SyntheticNoticeTone.Completed, content.Tone);
    }

    [Fact]
    public void A_failed_script_result_uses_the_error_tone_and_the_job_id()
    {
        const string text = """
            <background-result kind="codemode" id="codemode-1" state="error">
            boom
            </background-result>
            """;
        var content = SyntheticNotice.TryCreate(text, SyntheticSources.CodeMode, "Code Mode script");

        Assert.NotNull(content);
        Assert.Equal(
            SessionStrings.SyntheticHeading("!", SessionStrings.SyntheticScriptActor(), SessionStrings.SyntheticStatusFailed()).Resolve(),
            content.HeadingText.Resolve());
        Assert.Equal("codemode-1", content.Detail);
        Assert.True(content.IsError);
        Assert.False(content.IsWarning);
    }

    [Fact]
    public void A_subagent_still_running_reports_the_running_state_and_keeps_the_outstanding_work_in_its_body()
    {
        const string text = """
            <background-result kind="subagent" sessionID="child-session" state="running" description="Worker">
            first report

            Background work still running:
            - shell (shell-1): sleep 10
            </background-result>
            """;
        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Subagent, "Worker");

        Assert.NotNull(content);
        Assert.Equal(
            SessionStrings.SyntheticHeading("!", LocText.Literal("Worker"), SessionStrings.SyntheticStatusRunning()).Resolve(),
            content.HeadingText.Resolve());
        Assert.Empty(content.Detail);
        Assert.Contains("Background work still running:", content.Body, StringComparison.Ordinal);
        Assert.Equal(SyntheticNoticeTone.Info, content.Tone);
    }

    [Fact]
    public void A_session_reply_receipt_reads_as_the_dispatch_and_sender_with_the_report_first_line()
    {
        var receipt = SessionReplies.Build(
            "7",
            "Agent会话",
            SessionReplyStatus.Failed,
            "turn stopped",
            promptSeq: 0,
            "已补上，构建通过。\n更多细节");

        var content = SyntheticNotice.TryCreate(receipt, SyntheticSources.Session, "Agent会话");

        Assert.NotNull(content);
        Assert.Equal(SessionStrings.SyntheticSessionReply("!", "7", "Agent会话").Resolve(), content.HeadingText.Resolve());
        Assert.Equal("已补上，构建通过。", content.Detail);
        Assert.Contains("更多细节", content.Body, StringComparison.Ordinal);
        Assert.True(content.IsError);
    }

    [Fact]
    public void A_child_report_with_own_background_work_uses_the_running_state()
    {
        var text = SessionReplies.BuildChildReport(
            "child-session",
            "Worker",
            SessionReplyStatus.Completed,
            reason: null,
            "partial\n\nBackground work still running:\n- shell (shell-1): sleep 10",
            running: true);

        Assert.Contains("<background-result kind=\"subagent\" sessionID=\"child-session\" state=\"running\" description=\"Worker\">", text, StringComparison.Ordinal);

        var failed = SessionReplies.BuildChildReport(
            "child-session",
            "Worker",
            SessionReplyStatus.Failed,
            "boom",
            "partial",
            running: true);
        Assert.Contains("<background-result kind=\"subagent\" sessionID=\"child-session\" state=\"running\" description=\"Worker\">", failed, StringComparison.Ordinal);
        Assert.Contains("stop reason: boom", failed, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_shell_command_is_kept_in_the_tooltip_with_the_result_body()
    {
        const string command = "dotnet test --project tests/Forge.App.Tests --filter-class Very.Long.Namespace.SomeTests";
        var text = $"<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"{command}\">\nall green\n</background-result>";

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Shell, command);

        Assert.NotNull(content);
        Assert.Equal(command, content.Detail);
        Assert.Contains(command, content.Tooltip, StringComparison.Ordinal);
        Assert.Contains("all green", content.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_reply_detail_decodes_entities_from_the_wire_text()
    {
        var receipt = SessionReplies.Build(
            "3",
            "Review agent",
            SessionReplyStatus.Completed,
            reason: null,
            promptSeq: 0,
            "a &amp; b\nsecond line");

        var content = SyntheticNotice.TryCreate(receipt, SyntheticSources.Session, "Review agent");

        Assert.NotNull(content);
        Assert.Equal("a & b", content.Detail);
        Assert.Contains("second line", content.Tooltip, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReviewVerdict.Approve, "verdict: approve")]
    [InlineData(ReviewVerdict.RequestChanges, "verdict: request changes")]
    [InlineData(ReviewVerdict.Unstructured, "verdict: unstructured")]
    public void A_reviewer_report_appends_its_verdict_status_to_the_notice_row(ReviewVerdict verdict, string verdictLine)
    {
        var text = SessionReplies.BuildChildReport(
            "child-review",
            BuiltInAgents.Reviewer.Name,
            SessionReplyStatus.Completed,
            reason: null,
            verdictLine + "\nreviewed: abc12345 · 1 file\n\nsummary");

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Subagent, BuiltInAgents.Reviewer.Name);

        Assert.NotNull(content);
        Assert.Equal(verdict, content.ReviewVerdict);
        Assert.Equal(PlanStrings.ReviewLine(verdict, 0), content.Detail);
        Assert.Equal(verdict == ReviewVerdict.Approve, content.IsReviewApproved);
        Assert.Equal(verdict == ReviewVerdict.RequestChanges, content.IsReviewChangesRequested);
        Assert.Equal(verdict == ReviewVerdict.Unstructured, content.IsReviewUnstructured);
        Assert.True(content.HasDetail);
    }

    [Fact]
    public void A_failed_reviewer_report_keeps_the_failure_state_and_reads_as_no_verdict()
    {
        var text = SessionReplies.BuildChildReport(
            "child-review",
            BuiltInAgents.Reviewer.Name,
            SessionReplyStatus.Failed,
            "boom",
            "The review could not be run to a verdict: boom");

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Subagent, BuiltInAgents.Reviewer.Name);

        Assert.NotNull(content);
        Assert.Equal(ReviewVerdict.Unstructured, content.ReviewVerdict);
        Assert.Equal(PlanStrings.ReviewLine(ReviewVerdict.Unstructured, 0), content.Detail);
        Assert.True(content.IsError);
    }

    [Fact]
    public void A_worker_report_is_not_mistaken_for_a_review_when_its_text_quotes_a_verdict()
    {
        var text = SessionReplies.BuildChildReport(
            "child-worker",
            BuiltInAgents.Worker.Name,
            SessionReplyStatus.Completed,
            reason: null,
            "verdict: approve\nnot a review");

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Subagent, BuiltInAgents.Worker.Name);

        Assert.NotNull(content);
        Assert.Null(content.ReviewVerdict);
        Assert.Empty(content.Detail);
    }

    [Fact]
    public Task A_notice_rows_left_rule_lines_up_with_the_guide_rail_below() => SharedUi.RunAsync(() =>
    {
        var receipt = SessionReplies.BuildChildReport(
            "child-1",
            BuiltInAgents.Worker.Name,
            SessionReplyStatus.Completed,
            reason: null,
            "done");
        var noticeContent = SyntheticNotice.TryCreate(receipt, SyntheticSources.Subagent, BuiltInAgents.Worker.Name);
        Assert.NotNull(noticeContent);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddSyntheticNotice(noticeContent);
        transcript.AddUserMessage("task", At);
        var card = transcript.BeginTurn(At.AddSeconds(1));
        card.AppendText("done");
        card.Finish(TimeSpan.FromSeconds(1), null);

        var list = new TranscriptListView
        {
            Padding = new Thickness(12),
            ItemsSource = transcript.Rows,
        };
        var window = new Window { Width = 900, Height = 480, Content = list };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var notice = Assert.Single(
                list.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("synthetic-notice"));
            var rail = list.GetVisualDescendants().OfType<Border>()
                .First(border => border.Classes.Contains("rail") && border.Bounds.Width > 0);
            var noticeLeft = notice.TranslatePoint(default, window)!.Value.X;
            var railLeft = rail.TranslatePoint(default, window)!.Value.X;
            Assert.True(
                Math.Abs(noticeLeft - railLeft) <= 0.5,
                $"the notice rule starts at {noticeLeft}, the guide rail at {railLeft}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public void Replaying_a_synthetic_result_draws_a_notice_round_and_not_a_user_bubble()
    {
        const string receipt = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"echo hi\">\nhi\n</background-result>";
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        StoredMessage[] messages =
        [
            new(1, ChatMessage.Synthetic(receipt, "echo hi", SyntheticSources.Shell), null, At),
            new(2, ChatMessage.Assistant("done"), null, At.AddSeconds(1)),
        ];

        TranscriptReplay.Apply(transcript, messages, []);

        var rows = transcript.Rounds.SelectMany(static round => round.Rows).ToList();
        var notice = Assert.Single(rows.OfType<SyntheticNoticeViewModel>());
        Assert.Equal(
            SessionStrings.SyntheticHeading("↳", SessionStrings.SyntheticShellActor(), SessionStrings.SyntheticStatusCompleted()).Resolve(),
            notice.Heading);
        Assert.Equal("echo hi", notice.Detail);
        Assert.Empty(rows.OfType<UserMessageViewModel>());
        Assert.Single(rows.OfType<TurnMetaViewModel>());
        Assert.Single(rows.OfType<TurnTextViewModel>());
    }

    [Fact]
    public void A_legacy_background_result_still_parses_its_kind_and_command()
    {
        const string text = """
            <background-result kind="shell" id="shell-7" state="completed" command="echo legacy">
            legacy
            </background-result>
            """;

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Background, "shell");

        Assert.NotNull(content);
        Assert.Equal(
            SessionStrings.SyntheticHeading("↳", SessionStrings.SyntheticShellActor(), SessionStrings.SyntheticStatusCompleted()).Resolve(),
            content.HeadingText.Resolve());
        Assert.Equal("echo legacy", content.Detail);
        Assert.Equal("legacy", content.Body);
        Assert.Equal(SyntheticNoticeTone.Completed, content.Tone);
    }

    [Fact]
    public void An_unknown_state_uses_the_info_tone_and_an_empty_result_has_no_tooltip()
    {
        const string text = """
            <background-result kind="shell" id="shell-3" state="queued" command="echo queued">
            soon
            </background-result>
            """;

        var queued = SyntheticNotice.TryCreate(text, SyntheticSources.Shell, "echo queued");
        Assert.NotNull(queued);
        Assert.Equal(SyntheticNoticeTone.Info, queued.Tone);
        Assert.Contains("echo queued", queued.Tooltip, StringComparison.Ordinal);
        Assert.Contains("soon", queued.Tooltip, StringComparison.Ordinal);

        var empty = SyntheticNotice.TryCreate(
            "<background-result kind=\"shell\" id=\"shell-4\" state=\"completed\"></background-result>",
            SyntheticSources.Shell,
            description: null);
        Assert.NotNull(empty);
        Assert.Null(empty.Tooltip);
    }

    [Fact]
    public void A_session_sourced_background_result_parses_as_a_background_result_not_a_reply()
    {
        const string text = """
            <background-result kind="shell" id="shell-5" state="completed" command="echo mixed">
            mixed
            </background-result>
            """;

        var content = SyntheticNotice.TryCreate(text, SyntheticSources.Session, "Review agent");

        Assert.NotNull(content);
        Assert.Equal(
            SessionStrings.SyntheticHeading("↳", SessionStrings.SyntheticShellActor(), SessionStrings.SyntheticStatusCompleted()).Resolve(),
            content.HeadingText.Resolve());
        Assert.Equal("echo mixed", content.Detail);
        Assert.Equal("mixed", content.Body);
    }

    [Fact]
    public void Replaying_a_synthetic_notice_inside_an_open_turn_stays_on_that_card()
    {
        const string receipt = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"echo hi\">\nhi\n</background-result>";
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        StoredMessage[] messages =
        [
            new(1, ChatMessage.User("task"), null, At),
            new(2, ChatMessage.Synthetic(receipt, "echo hi", SyntheticSources.Shell), null, At.AddSeconds(1)),
            new(3, ChatMessage.Assistant("done"), null, At.AddSeconds(2)),
        ];
        TurnMetric[] metrics =
        [
            new("session", 1, At, At.AddSeconds(2), TurnMetricStatus.Completed, "probe", "model", LastSeq: 3),
        ];

        TranscriptReplay.Apply(transcript, messages, metrics);

        var round = Assert.Single(transcript.Rounds);
        var notice = Assert.Single(round.Rows.OfType<TurnSyntheticNoticeViewModel>());
        Assert.Equal("echo hi", notice.Detail);
        Assert.Empty(round.Rows.OfType<SyntheticNoticeViewModel>());
        Assert.Single(round.Rows.OfType<UserMessageViewModel>());
        Assert.Single(round.Rows.OfType<TurnTextViewModel>());
    }

    [Fact]
    public void Replaying_a_session_reply_receipt_draws_the_sender_notice_and_its_report()
    {
        var receipt = SessionReplies.Build(
            "3",
            "Review agent",
            SessionReplyStatus.Completed,
            reason: null,
            promptSeq: 0,
            "review found nothing");
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        StoredMessage[] messages =
        [
            new(1, ChatMessage.Synthetic(receipt, "Review agent", SyntheticSources.Session), null, At),
        ];

        TranscriptReplay.Apply(transcript, messages, []);

        var row = Assert.Single(transcript.Rounds.SelectMany(static round => round.Rows).OfType<SyntheticNoticeViewModel>());
        Assert.Equal(SessionStrings.SyntheticSessionReply("↳", "3", "Review agent").Resolve(), row.Heading);
        Assert.Equal("review found nothing", row.Detail);
        Assert.Empty(transcript.Rounds.SelectMany(static round => round.Rows).OfType<UserMessageViewModel>());
        Assert.Empty(transcript.Rounds.SelectMany(static round => round.Rows).OfType<TurnMetaViewModel>());
        Assert.Null(transcript.Current);
    }

    [Fact]
    public Task Reviewer_verdict_status_texts_carry_their_status_colors() => SharedUi.RunAsync(() =>
    {
        static SyntheticNoticeContent Notice(string verdictLine)
        {
            var text = SessionReplies.BuildChildReport(
                "child-review",
                BuiltInAgents.Reviewer.Name,
                SessionReplyStatus.Completed,
                reason: null,
                verdictLine + "\nreviewed: abc12345 · 1 file\n\nsummary");
            return SyntheticNotice.TryCreate(text, SyntheticSources.Subagent, BuiltInAgents.Reviewer.Name)!;
        }

        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddSyntheticNotice(Notice("verdict: approve"));
        transcript.AddSyntheticNotice(Notice("verdict: request changes"));
        transcript.AddSyntheticNotice(Notice("verdict: unstructured"));
        var shell = SyntheticNotice.TryCreate(
            "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"echo hi\">\nhi\n</background-result>",
            SyntheticSources.Shell,
            "echo hi")!;
        transcript.AddSyntheticNotice(shell);

        var card = transcript.BeginTurn(At.AddSeconds(1));
        var approvedRow = card.AddSyntheticNotice(Notice("verdict: approve"));
        var changesRow = card.AddSyntheticNotice(Notice("verdict: request changes"));
        var unstructuredRow = card.AddSyntheticNotice(Notice("verdict: unstructured"));
        card.AppendText("done");
        card.Finish(TimeSpan.FromSeconds(1), null);

        Assert.True(approvedRow.IsReviewApproved);
        Assert.False(approvedRow.IsReviewChangesRequested);
        Assert.False(approvedRow.IsReviewUnstructured);
        Assert.True(changesRow.IsReviewChangesRequested);
        Assert.True(unstructuredRow.IsReviewUnstructured);

        var list = new TranscriptListView { Padding = new Thickness(12), ItemsSource = transcript.Rows };
        var window = new Window { Width = 900, Height = 1200, Content = list };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var details = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(static block => block.Classes.Contains("synthetic-detail") && block.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(7, details.Count);
            var expectations = new (ReviewVerdict Verdict, string BrushKey)[]
            {
                (ReviewVerdict.Approve, "StatusSuccessBrush"),
                (ReviewVerdict.RequestChanges, "StatusWarningBrush"),
                (ReviewVerdict.Unstructured, "TextSecondaryBrush"),
            };
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = variant;
                SharedUi.Settle(window);
                Assert.Equal(variant, window.ActualThemeVariant);
                foreach (var (verdict, brushKey) in expectations)
                {
                    var matches = details.Where(block => block.Text == PlanStrings.ReviewLine(verdict, 0)).ToList();
                    Assert.Equal(2, matches.Count);
                    Assert.True(window.TryFindResource(brushKey, variant, out var expected), "missing resource: " + brushKey);
                    Assert.All(matches, block => Assert.Same(expected, block.Foreground));
                }

                var shellDetail = details.Single(block => block.Text == "echo hi");
                Assert.True(window.TryFindResource("TextMutedBrush", variant, out var muted));
                Assert.Same(muted, shellDetail.Foreground);
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
