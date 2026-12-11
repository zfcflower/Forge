using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a <c>run_code</c> row shows: its calls counted on the card, and when opened the calls merged per tool, the changed
/// files, the script and what it returned. The result text is produced by the real writers (the host client's call ledger, the loop's changed-files block), so
/// a change to either format that the row would no longer read fails here instead of falling back to raw text unnoticed.
/// </summary>
public sealed class ScriptReportTests
{
    /// <summary>What the loop stores: the tool's own text with the harness footer after it (the loop appends the footer after
    /// any spill, so the stored text - which is what a reopened session parses - carries both).</summary>
    private static ToolResult Stored(ToolResult result) =>
        result.Footer is { Length: > 0 } footer ? new ToolResult(result.Content + "\n\n" + footer) : result;

    [Fact]
    public void A_finished_script_row_counts_its_calls_on_the_card_and_lists_them_merged_per_tool_with_files_to_open()
    {
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("edit", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "replaced 1 occurrence"));
        ledger.Add(new InnerToolCall("write", """{"path":"secret.txt"}""", InnerCallOutcome.Denied, "The main program denied 'write'.\nmore"));
        ledger.Add(new InnerToolCall("shell", """{"command":"dotnet build"}""", InnerCallOutcome.Failed, "exit 1"));
        ledger.Add(new InnerToolCall("shell", """{"command":"dotnet test\n--no-build"}""", InnerCallOutcome.Ok, "passed"));
        ledger.Add(new InnerToolCall("read", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "1→x"));
        ledger.Add(new InnerToolCall("read", """{"path":"src/b.cs"}""", InnerCallOutcome.Ok, "1→y"));
        ledger.Add(new InnerToolCall("read", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "1→x"));
        ledger.Add(new InnerToolCall("delete", """{"path":"old.txt"}""", InnerCallOutcome.Ok, "deleted"));
        var result = AgentLoop.WithChangedFiles(
            new ToolResult("built with 1 error") { Footer = ledger.Footer() },
            ["src/a.cs", "obj/gen.cs"]);
        var row = new ToolRowViewModel("run_code", """{"code":"await Edit(\"src/a.cs\", \"3\", \"5\");\nreturn 1;"}""");

        row.Complete(Stored(result));

        // The card: every call counted, the two that did not succeed first; two distinct files read, two commands, two changed.
        Assert.True(row.HasScriptStats);
        Assert.Equal(SessionStrings.TurnScriptStatFailed("2") + " · ", row.ScriptFailedStat);
        Assert.Equal(
            string.Join(" · ", SessionStrings.TurnScriptStatCalls("8"), SessionStrings.TurnScriptStatReads("2"),
                SessionStrings.TurnScriptStatCommands("2"), SessionStrings.TurnScriptStatChanged("2")),
            row.CardBody);

        // The panel: the failures on their own rows, the rest merged per tool (most frequent first), files as links except
        // what a delete removed.
        Assert.Equal(
            [new ScriptCallRow("write", "denied", "The main program denied 'write'."), new ScriptCallRow("shell", "failed", "exit 1")],
            row.ScriptFailedCalls);
        Assert.Equal(
            [
                ("read", 3, "a.cs|src/a.cs, b.cs|src/b.cs"),
                ("edit", 1, "a.cs|src/a.cs"),
                ("shell", 1, "dotnet test --no-build|"),
                ("delete", 1, "old.txt|"),
            ],
            row.ScriptCallGroups.Select(static group =>
                (group.Tool, group.Count, string.Join(", ", group.Targets.Select(static target => target.Text + "|" + target.Path)))));
        Assert.Equal([new ScriptTarget("src/a.cs", "src/a.cs"), new ScriptTarget("obj/gen.cs", "obj/gen.cs")], row.ReportChanged);
        Assert.False(row.HasUnlistedCalls);

        // The script and what it returned are folded; the source is built only once its fold opens.
        Assert.Equal("await Edit(\"src/a.cs\", \"3\", \"5\");\nreturn 1;", row.ScriptCode);
        Assert.Equal("built with 1 error", row.ScriptReturn);
        Assert.Null(row.ScriptBody);
        Assert.Null(row.ReturnBody);
        row.ToggleScriptCommand.Execute(null);
        Assert.Same(row, row.ScriptBody);
    }

    [Fact]
    public void A_ledger_longer_than_its_listed_lines_keeps_every_failure_and_counts_the_rest()
    {
        var ledger = new RunLedger();
        for (var index = 0; index < RunLedger.MaxLines; index++)
        {
            ledger.Add(new InnerToolCall("read", $$"""{"path":"f{{index}}.cs"}""", InnerCallOutcome.Ok, "1→x"));
        }

        for (var index = 0; index < 10; index++)
        {
            ledger.Add(new InnerToolCall("shell", """{"command":"x"}""", InnerCallOutcome.Failed, "exit 1"));
        }

        var row = new ToolRowViewModel("run_code", """{"code":"x"}""");

        row.Complete(Stored(new ToolResult("done") { Footer = ledger.Footer() }));

        // Sixty calls, fifty lines: the ten failures are all listed and all ten are counted in the header, so a failure is
        // never the number a long ledger drops - only successful noise is.
        Assert.StartsWith(SessionStrings.TurnScriptStatCalls(TextFormat.Number(RunLedger.MaxLines + 10)), row.CardBody, StringComparison.Ordinal);
        Assert.Equal(10, row.ScriptFailedCalls.Count);
        Assert.Equal(("read", RunLedger.MaxLines - 10), (row.ScriptCallGroups.Single().Tool, row.ScriptCallGroups.Single().Count));
        Assert.StartsWith(SessionStrings.TurnScriptStatFailed(TextFormat.Number(10)), row.ScriptFailedStat, StringComparison.Ordinal);
        Assert.True(row.HasUnlistedCalls);
        Assert.Equal(SessionStrings.TurnScriptUnlisted("10"), row.UnlistedCallsText);

        // A long result, but the open row of a script offers no "show all": the returned text scrolls in its own fold.
        Assert.False(row.CanExpandResult);
    }

    [Fact]
    public void Text_that_only_looks_like_a_ledger_stays_the_tools_own_answer()
    {
        var row = new ToolRowViewModel("shell", """{"command":"cat notes"}""");

        row.Complete(new ToolResult("notes:\n[calls 2 total]\nthis is prose, not a ledger"));

        Assert.False(row.HasReport);
        Assert.True(row.IsPlainResult);
    }

    [Fact]
    public void A_running_script_lists_each_call_as_it_ends_and_hands_over_to_the_ledger_when_it_returns()
    {
        var call = new ToolCall("c1", "run_code", """{"code":"x"}""");
        var live = new LiveToolViewModel("root", () => null, call, DateTimeOffset.UnixEpoch, stopCall: null);
        var row = new ToolRowViewModel("run_code", call.ArgumentsJson);
        row.AttachLive(live);

        live.RecordInnerCall(new InnerToolCall("read", """{"path":"a.cs"}""", InnerCallOutcome.Ok, "1→x"));
        live.RecordInnerCall(new InnerToolCall("grep", """{"pattern":"y"}""", InnerCallOutcome.Failed, "bad pattern"));
        live.RefreshTail(maxLines: 10);

        Assert.Equal([new ScriptCallRow("read", "ok", "a.cs"), new ScriptCallRow("grep", "failed", "bad pattern")], row.LiveCalls);

        live.Finish();
        Assert.False(row.HasLiveCalls);
    }
}
