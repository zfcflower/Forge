using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The spec ids the evidence collection reads out of a <c>read</c> result, driven against the answer the production
/// <see cref="ReadTool"/> actually produces: a header line, then every line prefixed with its right-aligned number and
/// the arrow. The old scan looked for a raw frontmatter file head and never matched a single production result - these
/// tests are the proof it now reads the shape that really reaches the loop, and still pins nothing when the result is a
/// window, a gap, or a file with no frontmatter at all.
/// </summary>
public sealed class TurnLedgerEvidenceTests : IDisposable
{
    private const string SpecId = "forge-evidence-test-spec";

    private readonly string workspace = TempDirectories.Create("forge-turn-ledger-evidence-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>The real tool's answer for one file, the way the loop's tool batch would hand it over.</summary>
    private async Task<string> ReadResultAsync(string relative, int? offset = null)
    {
        var arguments = new Dictionary<string, object> { ["path"] = relative };
        if (offset is { } first)
        {
            arguments["offset"] = first;
        }

        var result = await new ReadTool().InvokeAsync(
            new ToolCall("call", "read", JsonSerializer.Serialize(arguments)),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    private static IReadOnlyList<string> SpecsOf(string result)
    {
        var evidence = new TurnLedgerEvidence();
        evidence.Collect(
            [new ToolCallBlock("c1", "read", """{"path":"spec.md"}""")],
            [new ToolResultBlock("c1", result, IsError: false)]);
        return evidence.Specs;
    }

    [Fact]
    public void A_file_read_and_then_changed_is_reported_once_as_changed_whatever_its_separators()
    {
        var evidence = new TurnLedgerEvidence();
        evidence.Collect(
            [
                new ToolCallBlock("c1", "read", """{"path":"src\\a.cs"}"""),
                new ToolCallBlock("c2", "read", """{"path":"src/b.cs"}"""),
                new ToolCallBlock("c3", "edit", """{"path":"./src/a.cs"}"""),
            ],
            [
                new ToolResultBlock("c1", "x", IsError: false),
                new ToolResultBlock("c2", "x", IsError: false),
                new ToolResultBlock("c3", "x", IsError: false),
            ]);

        Assert.Equal(["src/b.cs"], evidence.ReadFiles);
        Assert.Equal(["src/a.cs"], evidence.ChangedFiles);
    }

    [Fact]
    public void A_moved_file_is_changed_at_both_ends()
    {
        var evidence = new TurnLedgerEvidence();
        evidence.Collect(
            [new ToolCallBlock("c1", "move", """{"from":"old/a.cs","to":"new/a.cs"}""")],
            [new ToolResultBlock("c1", "moved", IsError: false)]);

        Assert.Equal(["new/a.cs", "old/a.cs"], evidence.ChangedFiles);
    }

    [Fact]
    public void A_message_preview_is_one_line_cut_at_eighty_characters_and_the_opening_message_is_left_out()
    {
        var steer = "use the\n  other parser " + new string('x', 200);
        var held = new List<AgentMessage>
        {
            new(ChatMessage.User("the task that opened the turn"), 20),
            new(ChatMessage.User(steer), 21),
            new(ChatMessage.Assistant("not a user message"), 22),
            new(ChatMessage.User("before the range"), 3),
        };

        var messages = TurnLedgerEvidence.UserMessages(held, fromSeq: 11, openingSeq: 20);

        var only = Assert.Single(messages);
        Assert.Equal(21, only.Seq);
        Assert.Equal("use the other parser " + new string('x', 59) + "…", only.Text);
    }

    [Fact]
    public void User_messages_include_ask_user_summaries_in_chronological_order_and_skip_cancelled_or_declined()
    {
        var discussionBody =
            "Auth: JWT\n"
            + "  note JWT: use RS256\tkey\n"
            + "Scope: (discussion requested, reason: the user needs more context) explain rotation"
            + AskUserTool.DiscussionInstruction;
        var longAnswer = "Mode: Custom\nDetails: " + new string('a', 560);
        var declinedWithNote = new ToolResultBlock(
            "q3",
            [new TextBlock(AskUserTool.DeclinedText), new TextBlock(HarnessMarkers.Reminder("10m elapsed"))]);
        var answeredWithNote = new ToolResultBlock(
            "q6",
            [new TextBlock("Confirm: Yes"), new TextBlock(HarnessMarkers.Reminder("10m elapsed"))]);
        var held = new List<AgentMessage>
        {
            new(ChatMessage.User("open task"), 10),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("r1", "read", "{}")]), 11),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r1", "read result should be ignored")]), 12),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q1", AskUserTool.Name, "{}")]), 13),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", discussionBody)]), 14),
            new(ChatMessage.User("keep both routes"), 15),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q2", AskUserTool.Name, "{}")]), 16),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q2", "cancelled")]), 17),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q3", AskUserTool.Name, "{}")]), 18),
            new(new ChatMessage(MessageRole.Tool, [declinedWithNote]), 19),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q4", AskUserTool.Name, "{}")]), 20),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q4", "Auth: OAuth", IsError: true)]), 21),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q5", AskUserTool.Name, "{}")]), 22),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q5", longAnswer)]), 23),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q6", AskUserTool.Name, "{}")]), 24),
            new(new ChatMessage(MessageRole.Tool, [answeredWithNote]), 25),
        };

        var messages = TurnLedgerEvidence.UserMessages(held, fromSeq: 10, openingSeq: 10);

        Assert.Equal(4, messages.Count);
        Assert.Equal(
            new TurnMessage(
                14,
                "ask_user: Auth: JWT; note JWT: use RS256 key; Scope: (discussion requested, reason: the user needs more context) explain rotation"),
            messages[0]);
        Assert.Equal(new TurnMessage(15, "keep both routes"), messages[1]);
        Assert.Equal(
            new TurnMessage(23, "ask_user: Mode: Custom; Details: " + new string('a', 467) + "…"),
            messages[2]);
        Assert.Equal(new TurnMessage(25, "ask_user: Confirm: Yes"), messages[3]);
    }

    [Fact]
    public async Task A_read_result_from_the_real_tool_yields_the_spec_id_its_frontmatter_carries()
    {
        File.WriteAllText(
            Path.Combine(workspace, "spec.md"),
            $"""
            ---
            id: {SpecId}
            type: module-design
            title: The spec under test
            ---

            body text
            """);

        // The result the real tool produced: the file's own text, frontmatter first, with no header and no line numbers.
        var result = await ReadResultAsync("spec.md");
        Assert.StartsWith("---\nid: " + SpecId, result, StringComparison.Ordinal);

        Assert.Equal([SpecId], SpecsOf(result));
    }

    [Fact]
    public async Task A_window_that_starts_past_the_frontmatter_pins_nothing()
    {
        File.WriteAllText(Path.Combine(workspace, "spec.md"), $"---\nid: {SpecId}\n---\n\nbody\n");

        var result = await ReadResultAsync("spec.md", offset: 2);

        Assert.Equal([], SpecsOf(result));
    }

    [Fact]
    public async Task A_file_without_frontmatter_pins_nothing()
    {
        File.WriteAllText(Path.Combine(workspace, "plain.md"), "just prose\nnothing to pin\n");

        var result = await ReadResultAsync("plain.md");

        Assert.Equal([], SpecsOf(result));
    }

    [Fact]
    public void Session_receipt_previews_strip_system_reminder_boilerplate_and_keep_report_text()
    {
        var childReport = SessionReplies.BuildChildReport(
            "Scout",
            "Scout-1",
            SessionReplyStatus.Completed,
            reason: null,
            promptSeq: 12,
            report: "Found 5 spec files with valid ids.");
        var sessionReply = SessionReplies.Build(
            dispatchId: "4",
            fromSession: "WorkerTab",
            status: SessionReplyStatus.Completed,
            reason: null,
            promptSeq: 18,
            report: "All unit tests passed without warnings.");

        var held = new List<AgentMessage>
        {
            new(ChatMessage.User("opening prompt"), 10),
            new(ChatMessage.User(childReport), 11),
            new(ChatMessage.User(sessionReply), 12),
        };

        var messages = TurnLedgerEvidence.UserMessages(held, fromSeq: 10, openingSeq: 10);

        Assert.Equal(2, messages.Count);
        Assert.Equal("子 Agent Scout (Scout-1) · 状态:完成: Found 5 spec files with valid ids.", messages[0].Text);
        Assert.Equal("#4 · 来自 WorkerTab · 状态:完成: All unit tests passed without warnings.", messages[1].Text);
        Assert.DoesNotContain("<system-reminder>", messages[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("read_session", messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Ask_user_summary_pairs_question_text_and_chosen_option_descriptions_with_answers()
    {
        const string askArgs = """
            {"questions":[
              {"id":"q1","header":"Auth","question":"Which authentication scheme?","about":"Decides login flow","options":[
                {"label":"JWT","description":"Stateless signed tokens"},
                {"label":"Session","description":"Server-side cookie store"}
              ]},
              {"id":"q2","header":"Targets","question":"Which clients to support?","about":"Decides SDK packaging","multiSelect":true,"options":[
                {"label":"Web","description":"Browser SPA"},
                {"label":"CLI","description":"Terminal binary"}
              ]},
              {"id":"q3","header":"Notes","question":"Any extra constraints?","about":"Checks roll-out rules","options":[
                {"label":"None","description":"No special constraints"},
                {"label":"Strict"}
              ]}
            ]}
            """;
        const string askResult =
            "Auth: JWT\n"
            + "  note JWT: use RS256\n"
            + "Targets: Web, CLI; other: Mobile\n"
            + "Notes: (discussion requested, reason: the user needs more context) clarify SLA"
            + AskUserTool.DiscussionInstruction;

        var held = new List<AgentMessage>
        {
            new(ChatMessage.User("configure auth and packaging"), 10),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q1", AskUserTool.Name, askArgs)]), 11),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", askResult)]), 12),
        };

        var messages = TurnLedgerEvidence.UserMessages(held, fromSeq: 10, openingSeq: 10);

        var only = Assert.Single(messages);
        Assert.Equal(12, only.Seq);
        Assert.Equal(
            "ask_user: Auth (Which authentication scheme?): JWT (Stateless signed tokens); "
            + "note JWT: use RS256; "
            + "Targets (Which clients to support?): Web (Browser SPA), CLI (Terminal binary); other: Mobile; "
            + "Notes (Any extra constraints?): (discussion requested, reason: the user needs more context) clarify SLA",
            only.Text);
    }

    [Fact]
    public void Preview_strips_reusable_suffix_when_prompt_seq_is_absent_and_ask_user_handles_colons_and_commas()
    {
        var receiptText = SessionReplies.BuildChildReport("Worker", "Worker-3", SessionReplyStatus.Completed, null, 0, "actual finding body", reusable: true);
        var previewMsg = Assert.Single(TurnLedgerEvidence.UserMessages(
            [new(ChatMessage.User("start"), 1), new(ChatMessage.User(receiptText), 2)],
            fromSeq: 1,
            openingSeq: 1));
        Assert.Contains("actual finding body", previewMsg.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("可复用", previewMsg.Text, StringComparison.Ordinal);

        const string askArgs = """
            {"questions":[
              {"id":"q1","header":"API: Auth","question":"Which protocol?","about":"Protocol choice","multiSelect":true,"options":[
                {"label":"Fast, Local","description":"In-process IPC"},
                {"label":"Slow, Remote","description":"HTTP over TLS"}
              ]}
            ]}
            """;
        const string askResult = "API: Auth: Fast, Local, Slow, Remote";
        var held = new List<AgentMessage>
        {
            new(ChatMessage.User("pick protocol"), 1),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q1", AskUserTool.Name, askArgs)]), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", askResult)]), 3),
        };

        var only = Assert.Single(TurnLedgerEvidence.UserMessages(held, fromSeq: 1, openingSeq: 1));
        Assert.Equal(
            "ask_user: API: Auth (Which protocol?): Fast, Local (In-process IPC), Slow, Remote (HTTP over TLS)",
            only.Text);
    }
}
