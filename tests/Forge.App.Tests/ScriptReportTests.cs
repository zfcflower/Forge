using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What an opened <c>run_code</c> row shows: the script as written, the tool's own answer, and the harness's two blocks as
/// rows. The result text is produced by the real writers (the host client's call ledger, the loop's changed-files block), so
/// a change to either format that the row would no longer read fails here instead of falling back to raw text unnoticed.
/// </summary>
public sealed class ScriptReportTests
{
    [Fact]
    public void A_finished_script_row_shows_its_code_its_answer_its_calls_and_the_files_it_changed()
    {
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("edit", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "replaced 1 occurrence"));
        ledger.Add(new InnerToolCall("write", """{"path":"secret.txt"}""", InnerCallOutcome.Denied, "The main program denied 'write'.\nmore"));
        ledger.Add(new InnerToolCall("bash", """{"command":"dotnet build"}""", InnerCallOutcome.Failed, "exit 1"));
        ledger.Add(new InnerToolCall("bash", """{"command":"dotnet test\n--no-build"}""", InnerCallOutcome.Ok, "passed"));
        var result = AgentLoop.WithChangedFiles(new ToolResult(ledger.AppendTo("built with 1 error")), ["src/a.cs", "obj/gen.cs"]);
        var row = new ToolRowViewModel("run_code", """{"code":"await Edit(\"src/a.cs\", \"3\", \"5\");\nreturn 1;"}""");

        row.Complete(result);

        Assert.True(row.IsScript);
        Assert.Equal("await Edit(\"src/a.cs\", \"3\", \"5\");\nreturn 1;", row.ScriptCode);
        Assert.True(row.HasReport);
        Assert.False(row.IsPlainResult);
        Assert.Equal("built with 1 error", row.ReportBody);
        Assert.Equal(
            [
                new ScriptCallRow("edit", "ok", "src/a.cs"),
                new ScriptCallRow("write", "denied", "The main program denied 'write'."),
                new ScriptCallRow("bash", "failed", "exit 1"),
                new ScriptCallRow("bash", "ok", "dotnet test"),
            ],
            row.ReportCalls);
        Assert.Equal("4 · 2 ok · 1 denied · 1 failed", row.ReportCallsSummary);
        Assert.Equal(["src/a.cs", "obj/gen.cs"], row.ReportChanged);
    }

    [Fact]
    public void A_ledger_longer_than_its_listed_lines_counts_the_unlisted_calls_so_the_summary_adds_up()
    {
        var ledger = new RunLedger();
        for (var index = 0; index < RunLedger.MaxLines; index++)
        {
            ledger.Add(new InnerToolCall("read", $$"""{"path":"f{{index}}.cs"}""", InnerCallOutcome.Ok, "1→x"));
        }

        for (var index = 0; index < 10; index++)
        {
            ledger.Add(new InnerToolCall("bash", """{"command":"x"}""", InnerCallOutcome.Failed, "exit 1"));
        }

        var row = new ToolRowViewModel("run_code", """{"code":"x"}""");

        row.Complete(new ToolResult(ledger.AppendTo("done")));

        Assert.Equal(RunLedger.MaxLines, row.ReportCalls.Count);
        Assert.Equal($"{RunLedger.MaxLines + 10} · {RunLedger.MaxLines} ok · 10 more", row.ReportCallsSummary);
    }

    [Fact]
    public void Text_that_only_looks_like_a_ledger_stays_the_tools_own_answer()
    {
        var row = new ToolRowViewModel("bash", """{"command":"cat notes"}""");

        row.Complete(new ToolResult("notes:\n[calls] 2\nthis is prose, not a ledger"));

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
