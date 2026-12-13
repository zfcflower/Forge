using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The transcript's round UI: the user-message subtitle, the divider line rules and the replay seeding that fills in
/// what the stored messages cannot reconstruct. Structural assertions only (no hard-coded language): they hold in both
/// UI languages.
/// </summary>
public sealed class TurnDividerTests
{
    private static readonly DateTimeOffset At0 = new(2026, 11, 18, 8, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset At1 = At0.AddMinutes(12);

    private static TranscriptViewModel MainTranscript() => new(collapseOlderTurns: false);

    // ---------------------------------------------------------------- subtitle

    [Fact]
    public void The_first_round_s_meta_line_omits_the_gap_segment()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        transcript.BeginTurn(At0);

        var message = Assert.IsType<UserMessageViewModel>(transcript.FlatRows()[0]);
        // The round marker and the clock ride the process block's one meta line; nothing preceded the first round, so no gap
        // sits between them.
        var meta = Assert.IsType<TurnMetaViewModel>(transcript.Rounds[0].Rows[1]);
        Assert.StartsWith(message.RoundText + " · " + message.Time, meta.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_second_round_s_meta_line_names_its_round_and_the_gap()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        transcript.BeginTurn(At0);
        transcript.EndTurn(TimeSpan.FromSeconds(3), null);
        transcript.AddUserMessage("again", At1);
        transcript.BeginTurn(At1);

        var message = Assert.IsType<UserMessageViewModel>(transcript.Rounds[^1].Rows[0]);
        Assert.Equal(2, message.Round);
        Assert.StartsWith(
            message.RoundText + " · " + SessionStrings.TurnUserGap(TextFormat.Elapsed(At1 - At0)) + " · " + message.Time,
            Assert.IsType<TurnMetaViewModel>(transcript.Rounds[^1].Rows[1]).Text,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The meta line counts the round's steps and stages and times it with the round's own wall clock. It must not print the
    /// sum of the steps: a round also spends time queueing, waiting for approvals and between steps, so the two numbers differ in
    /// exactly the rounds a reader cares about. The clock is also the number the session's one-second tick re-raises.
    /// </summary>
    // forge-app-sessions/R22
    [Fact]
    public void The_meta_line_counts_the_round_and_times_it_with_its_wall_clock()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        var call = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(call, At0);
        card.CompleteTool(call, new ToolResult([new TextBlock("ok")]), At0.AddSeconds(2));
        transcript.EndTurn(TimeSpan.FromSeconds(95), null);

        var meta = Assert.IsType<TurnMetaViewModel>(transcript.Rounds[0].Rows[1]);
        Assert.EndsWith(
            TurnBarText.Steps(1) + " · " + TurnBarText.Stages(1) + " · " + TextFormat.Duration(TimeSpan.FromSeconds(95)),
            meta.Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_sub_agent_transcript_shows_no_turn_row_and_folds_from_the_round_end_row()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: true);
        transcript.AddUserMessage("hi", At0);
        var first = transcript.BeginTurn(At0);
        first.AppendText("first");
        transcript.EndTurn(TimeSpan.FromSeconds(2), null);

        // No transcript keeps a header row of its own: the numbers live on the rule that closes the turn, and a sub-agent
        // keeps no round number on its task line.
        Assert.False(((UserMessageViewModel)transcript.FlatRows()[0]).HasRound);
        Assert.DoesNotContain(transcript.FlatRows(), row => ReferenceEquals(row, first));

        // The next turn folds the previous one, and the fold handle is that rule.
        transcript.AddUserMessage("again", At1);
        transcript.BeginTurn(At1, closePrevious: true);
        var divider = Assert.IsType<TurnDividerViewModel>(
            transcript.FlatRows().First(row => row is TurnDividerViewModel));
        Assert.False(first.IsExpanded);
        Assert.False(divider.IsExpanded);
        Assert.True(divider.CanCollapse);
        Assert.DoesNotContain(transcript.FlatRows(), row => ReferenceEquals(row, first.Blocks[0]));

        // Clicking it brings the blocks back, above the rule.
        divider.ToggleCommand.Execute(null);
        Assert.True(first.IsExpanded);
        Assert.True(divider.IsExpanded);
        var rows = transcript.FlatRows();
        Assert.Contains(first.Blocks[0], rows);
        Assert.True(rows.IndexOf(first.Blocks[0]) < rows.IndexOf(divider));
    }

    [Fact]
    public void A_main_session_turn_draws_no_fold_handle()
    {
        // Main-session turns are always whole: the round-end row shows the numbers and nothing else.
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        transcript.BeginTurn(At0).AppendText("hello");
        transcript.EndTurn(TimeSpan.FromSeconds(2), null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.False(divider.CanCollapse);
    }

    // ---------------------------------------------------------------- line rules

    [Fact]
    public void The_wall_clock_never_moves_the_rate()
    {
        // Queueing, an approval and a slow git snapshot lengthen the turn without changing what the model streamed, so the
        // rate reads the same at 2 s and at 30 min of wall clock, and the same as the two-argument function.
        const int output = 2_000;
        var streamed = TimeSpan.FromSeconds(40);
        Assert.Equal(50d, TurnDividerText.OutputRate(output, streamed));

        var quick = TurnDividerText.Line(TurnEndStatus.Completed, TimeSpan.FromSeconds(2), streamed, 1_000, output, 0, null);
        var slow = TurnDividerText.Line(TurnEndStatus.Completed, TimeSpan.FromMinutes(30), streamed, 1_000, output, 0, null);
        Assert.Contains(TurnDividerText.FormatRate(50d), quick);
        Assert.Contains(TurnDividerText.FormatRate(50d), slow);
        // The wall clock still times the turn, so only the 耗时 segment differs.
        Assert.NotEqual(quick, slow);
    }

    [Fact]
    public void A_zero_stream_time_reads_unknown_instead_of_dividing_by_zero()
    {
        // A turn that streamed nothing has no denominator; it reads "—" even though its wall clock is known and positive.
        var line = TurnDividerText.Line(
            TurnEndStatus.Completed, TimeSpan.FromSeconds(46.2), TimeSpan.Zero, 1_000, 2_500, 1, null);
        Assert.Contains("—", line);
        Assert.DoesNotContain("tok/s", line);
    }

    [Fact]
    public void An_unreported_completed_turn_reads_unknown_instead_of_zero()
    {
        var line = TurnDividerText.Line(TurnEndStatus.Completed, null, TimeSpan.Zero, null, null, 0, null);
        Assert.Contains("—", line);
        Assert.DoesNotContain("0 tok/s", line);
    }

    // ---------------------------------------------------------------- live rows

    [Fact]
    public void A_finished_main_session_turn_leaves_a_divider_and_no_header_row()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AddUsage(new TokenUsage(1000, 200, 5000, 142, 42), StopReason.EndTurn);
        card.NoteStream(TimeSpan.FromSeconds(40));
        card.AppendText("done");
        transcript.EndTurn(TimeSpan.FromSeconds(46.2), null);

        Assert.DoesNotContain(transcript.FlatRows(), row => row is TurnCardViewModel);
        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.Same(card, divider.Card);
        Assert.Contains("tok/s", divider.Line);
        Assert.DoesNotContain("—", divider.Line);
    }

    [Fact]
    public void The_hover_carries_the_five_lines_the_row_leaves_out()
    {
        // The row itself is one line; everything else rides the hover, one line per question: outcome+clock, the two tokens
        // with the priced cost, the read cache with the hit rate, the write cache with its hour-long share, and the model.
        var transcript = MainTranscript();
        transcript.ResolveCost = (_, _, _) => "$0.0123";
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.NoteModel("openai", "gpt-5.4");
        card.AddUsage(new TokenUsage(3_322, 222, 3_222, 142, 42), StopReason.EndTurn);
        transcript.EndTurn(TimeSpan.FromSeconds(31), null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        var lines = divider.Tooltip.Split('\n');

        Assert.Equal(5, lines.Length);
        Assert.DoesNotContain("—", divider.Tooltip);
        // Status and the wall clock.
        Assert.Contains(SessionStrings.TurnStatusText(TurnEndStatus.Completed), lines[0], StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(31)), lines[0], StringComparison.Ordinal);
        // The two token counts and the cost priced for them.
        Assert.Contains("3,322", lines[1], StringComparison.Ordinal);
        Assert.Contains("222", lines[1], StringComparison.Ordinal);
        Assert.Contains("$0.0123", lines[1], StringComparison.Ordinal);
        // The read cache, then its ratio to the input — 3,222 of 3,322.
        Assert.Contains("3,222", lines[2], StringComparison.Ordinal);
        Assert.Contains("97.0%", lines[2], StringComparison.Ordinal);
        // The write cache, then the hour-long share of it, in that order.
        Assert.Contains("142", lines[3], StringComparison.Ordinal);
        Assert.EndsWith("42", lines[3].TrimEnd(), StringComparison.Ordinal);
        // The model with its provider, the reference the composer picked.
        Assert.EndsWith("openai/gpt-5.4", lines[4].TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_running_turn_shows_no_divider_row()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        transcript.BeginTurn(At0);

        Assert.DoesNotContain(transcript.FlatRows(), row => row is TurnDividerViewModel);
    }

    [Fact]
    public void A_cancelled_turn_keeps_its_status_and_shows_the_tokens_it_spent()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AddUsage(new TokenUsage(100, 50), StopReason.EndTurn);
        transcript.EndTurn(TimeSpan.FromSeconds(4), Stopped());

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.Same(card, divider.Card);
        Assert.True(divider.HasFailed);
        // A stopped turn's spend is still a spend: the status is Stopped, the tokens are the ones it burned first.
        Assert.Contains(TextFormat.Number(100), divider.Line);
        Assert.Contains(TextFormat.Number(50), divider.Line);
        // No stream time was recorded, so the rate stays unknown rather than falling back to the wall clock.
        Assert.DoesNotContain("tok/s", divider.Line);
    }

    [Fact]
    public void The_card_stream_time_drives_the_line_and_refreshes_it()
    {
        // Stream time can land after the finish exactly like the usage can (the coalescer's Background flush trails the
        // turn's continuation): the divider recomputes its rate as soon as the card is told, and until then it reads "—".
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AddUsage(new TokenUsage(1_000, 500), StopReason.EndTurn);
        card.AppendText("hello");
        transcript.EndTurn(TimeSpan.FromSeconds(46.2), null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.DoesNotContain("tok/s", divider.Line);

        card.NoteStream(TimeSpan.FromSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(10), card.StreamElapsed);
        Assert.Contains(TurnDividerText.FormatRate(50d), divider.Line);

        // Every completion of the turn adds its own share; the card keeps the total, the line follows.
        card.NoteStream(TimeSpan.FromSeconds(10));
        Assert.Contains(TurnDividerText.FormatRate(25d), divider.Line);
    }

    private static Forge.App.Localization.LocText Stopped() =>
        SessionStrings.SessionStoppedText();

    // ---------------------------------------------------------------- replay seeding

    [Fact]
    public void Replay_seeding_fills_the_clock_the_tools_and_the_outcome_by_round()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AppendText("hello");
        transcript.EndTurn(null, null);

        var dividerBefore = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.Contains("—", dividerBefore.Line);

        card.SeedReplayMetrics(
            new TurnMetric(
                "s", card.Round, At0.ToUniversalTime(), At0.AddSeconds(46.2).ToUniversalTime(),
                TurnMetricStatus.Failed, "p", "m", "boom",
                null, null, null, null, null, 6));

        Assert.Equal(TurnEndStatus.Failed, card.EndStatus);
        Assert.Equal(6, card.ToolCount);
        Assert.Equal("p/m", card.DividerModelText);
        Assert.Contains("—", dividerBefore.Line);
        Assert.DoesNotContain("tok/s", dividerBefore.Line);
        Assert.Contains("boom", dividerBefore.Line + dividerBefore.Tooltip);
    }

    [Fact]
    public void A_failed_turns_row_seeds_the_tokens_the_messages_could_not_carry()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AppendText("partial");
        transcript.EndTurn(TimeSpan.FromSeconds(4.2), SessionStrings.SessionStoppedText());

        // No stored message carries this turn's usage (its requests never completed), so the metrics row is the only record
        // of what it spent. A reopened divider shows it instead of "—".
        card.SeedReplayMetrics(new TurnMetric(
            "s",
            card.Round,
            At0,
            At0.AddSeconds(4.2),
            TurnMetricStatus.Stopped,
            InputTokens: 12_000,
            OutputTokens: 400));

        Assert.Equal(12_000, card.ReportedUsage?.InputTokens);
        Assert.Equal(400, card.ReportedUsage?.OutputTokens);
        var divider = Assert.Single(transcript.FlatRows().OfType<TurnDividerViewModel>());
        Assert.Contains(TextFormat.Number(12_000), divider.Line);
    }

    [Fact]
    public void A_completed_turn_keeps_the_usage_its_messages_already_replayed()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AppendText("done");
        card.AddUsage(new TokenUsage(1_000, 200), StopReason.EndTurn);
        transcript.EndTurn(null, null);

        // The completed turn's messages already summed the same spend; seeding the row again would double it.
        card.SeedReplayMetrics(new TurnMetric(
            "s",
            card.Round,
            At0,
            At0.AddSeconds(4),
            TurnMetricStatus.Completed,
            InputTokens: 999,
            OutputTokens: 99));

        Assert.Equal(1_000, card.ReportedUsage?.InputTokens);
        Assert.Equal(200, card.ReportedUsage?.OutputTokens);
    }

    [Fact]
    public void A_failed_rows_position_pairs_the_card_and_shows_its_tokens_after_reopen()
    {
        // A failed run has no AgentTurnCompleted, so its position comes from the terminal event and the metrics row is the
        // only record of its spend; the row must pair with the card by that position, not be skipped as positionless.
        var at = At0;
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("task"), null, at),
            new(2, ChatMessage.Assistant("partial"), null, at.AddSeconds(1)),
        };

        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        TranscriptReplay.Apply(
            transcript,
            messages,
            [new TurnMetric(
                "s",
                1,
                at,
                at.AddSeconds(4),
                TurnMetricStatus.Failed,
                Error: "boom",
                InputTokens: 100,
                OutputTokens: 20,
                LastSeq: 2)]);

        var divider = Assert.Single(transcript.FlatRows().OfType<TurnDividerViewModel>());
        Assert.Equal(TurnEndStatus.Failed, divider.Card.EndStatus);
        Assert.Equal(100, divider.Card.ReportedUsage?.InputTokens);
        Assert.Equal(20, divider.Card.ReportedUsage?.OutputTokens);
    }

    [Fact]
    public void A_row_that_names_a_position_no_card_consumed_keeps_the_round_reading_unknown()
    {
        var at = At0;
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("hi"), null, at),
            new(2, ChatMessage.Assistant("hello"), null, at.AddSeconds(1)),
        };

        // The row names seq 99, a position this session never reached: pairing is exact or nothing, never a guess.
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        TranscriptReplay.Apply(
            transcript,
            messages,
            [new TurnMetric("s", 1, at, at.AddSeconds(1), TurnMetricStatus.Completed, LastSeq: 99)]);

        var card = Assert.Single(transcript.FlatRows().OfType<TurnDividerViewModel>()).Card;
        Assert.Equal(TurnEndStatus.Completed, card.EndStatus);
        Assert.Null(card.Elapsed);
        var divider = Assert.Single(transcript.FlatRows().OfType<TurnDividerViewModel>(), row => row.Card == card);
        Assert.Contains("—", divider.Line);
    }

    [Fact]
    public void A_failed_turn_shows_its_tokens_before_the_tool_count_slots()
    {
        var failed = TurnDividerText.Line(
            TurnEndStatus.Failed, TimeSpan.FromSeconds(12.8), TimeSpan.FromSeconds(9), 100, 50, 7, "glm-5.3");

        // The failed template puts the token slots before the tool slot, so a swapped argument order — the tool count
        // landing in the token slots — fails this.
        Assert.Contains(TextFormat.Number(100), failed);
        Assert.Contains(TextFormat.Number(50), failed);
        Assert.Contains(TextFormat.Number(7), failed);
        Assert.True(
            failed.IndexOf(TextFormat.Number(100), StringComparison.Ordinal) < failed.IndexOf(TextFormat.Number(7), StringComparison.Ordinal),
            $"the input token must come before the tool count: {failed}");
        Assert.True(
            failed.IndexOf(TextFormat.Number(50), StringComparison.Ordinal) < failed.IndexOf(TextFormat.Number(7), StringComparison.Ordinal),
            $"the output token must come before the tool count: {failed}");
        Assert.True(
            failed.IndexOf(TextFormat.Number(100), StringComparison.Ordinal)
            < failed.IndexOf(TextFormat.Number(50), StringComparison.Ordinal),
            $"the input token must come before the output token: {failed}");

        // A turn whose provider reported nothing still reads unknown on both sides, never zero.
        var unknown = TurnDividerText.Line(
            TurnEndStatus.Failed, TimeSpan.FromSeconds(12.8), TimeSpan.FromSeconds(9), null, null, 7, null);
        Assert.Contains(TextFormat.None, unknown);
    }

    [Fact]
    public void Replay_seeding_brings_the_stream_denominator()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AppendText("hello");
        // What the replay restores from the stored messages: the tokens, but not the stream time.
        card.AddUsage(new TokenUsage(1_000, 2_000), StopReason.EndTurn);
        transcript.EndTurn(null, null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.DoesNotContain("tok/s", divider.Line);

        var row = new TurnMetric(
            "s", card.Round, At0.ToUniversalTime(), At0.AddSeconds(46.2).ToUniversalTime(),
            TurnMetricStatus.Completed, "p", "m", null,
            null, null, null, null, null, null, TimeSpan.FromSeconds(40));
        card.SeedReplayMetrics(row);

        Assert.Equal(TimeSpan.FromSeconds(40), card.StreamElapsed);
        Assert.Contains(TurnDividerText.FormatRate(50d), divider.Line);

        // Seeding the same row twice keeps the row's total instead of doubling it — the stamp assigns, it never adds.
        card.SeedReplayMetrics(row);
        Assert.Equal(TimeSpan.FromSeconds(40), card.StreamElapsed);
    }

    [Fact]
    public void A_rolled_back_clock_does_not_inflate_the_next_interval()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("one", At0);
        transcript.AddUserMessage("two", At0.AddMinutes(10));
        transcript.AddUserMessage("three", At0.AddMinutes(9)); // the clock rolled back: no interval is shown
        transcript.AddUserMessage("four", At0.AddMinutes(20));

        var messages = transcript.FlatRows().OfType<UserMessageViewModel>().ToArray();
        Assert.Null(messages[0].GapSincePrevious);
        Assert.Equal(TimeSpan.FromMinutes(10), messages[1].GapSincePrevious);
        Assert.Null(messages[2].GapSincePrevious);

        // Measured against the last forward time (At0+10), not the rolled-back At0+9 — otherwise this would read 11.
        Assert.Equal(TimeSpan.FromMinutes(10), messages[3].GapSincePrevious);
    }

    [Fact]
    public void The_model_stamped_at_the_turn_start_rides_at_the_end_of_the_line()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.NoteModel("anthropic", "claude-sonnet-4-5");
        card.AppendText("hello");
        transcript.EndTurn(TimeSpan.FromSeconds(46.2), null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.EndsWith("claude-sonnet-4-5", divider.Line, StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-4-5", divider.Line, StringComparison.Ordinal);

        // A turn nobody stamped (a replay whose metrics row had no model) omits the segment entirely.
        card.NoteModel(null, null);
        var bare = TurnDividerText.Line(
            TurnEndStatus.Completed, TimeSpan.FromSeconds(46.2), TimeSpan.FromSeconds(40), 37_000, 2_500, 6, null);
        Assert.DoesNotContain(" · ·", bare, StringComparison.Ordinal);
    }

    [Fact]
    public void Usage_arriving_after_the_finish_refreshes_the_divider()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("hi", At0);
        var card = transcript.BeginTurn(At0);
        card.AppendText("hello");
        card.NoteStream(TimeSpan.FromSeconds(40));
        transcript.EndTurn(TimeSpan.FromSeconds(46.2), null);

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        Assert.Contains("—", divider.Line);

        // The Background flush can trail the turn's Normal-priority continuation: the usage lands after the finish and
        // the divider must pick it up instead of keeping "—" until some later refresh.
        card.AddUsage(new TokenUsage(37_000, 2_500, 31_500, 2_100, 900), StopReason.EndTurn);

        Assert.DoesNotContain("—", divider.Line);
        Assert.Contains("tok/s", divider.Line);
    }
}
