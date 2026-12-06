using System.Text;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The contract between the reviewer's text and the rows the step gate reads: one unreadable finding must not throw away the
/// readable ones (a whole review's findings are the work a reviewer did), and the error has to name what was skipped. The same
/// block also carries the guide - what the change does and the order that makes it readable - which fails the block as a whole
/// when it cannot be followed.
/// </summary>
public sealed class ReviewFindingsParseTests
{
    private const string Text = """
        Findings summary.

        ```json
        {"findings":[
          {"severity":"blocking","path":"src/A.cs","startLine":12,"body":"the guard is gone"},
          {"severity":"nope","path":"src/B.cs","body":"unreadable severity"},
          {"severity":"minor","path":"src/C.cs","body":"a nit"}
        ]}
        ```

        verdict: request changes
        """;

    [Fact]
    public void A_bad_finding_is_skipped_and_the_others_are_kept()
    {
        var parsed = ReviewFindings.TryParse(Text, out var findings, out var error);

        Assert.True(parsed);
        Assert.Equal(2, findings.Count);
        Assert.Equal("src/A.cs", findings[0].Path);
        Assert.Equal(ReviewFindingSeverity.Blocking, findings[0].Severity);
        Assert.Equal("src/C.cs", findings[1].Path);
        Assert.Contains("#2", error);
    }

    [Fact]
    public void No_block_and_a_bad_envelope_are_answers_not_exceptions()
    {
        Assert.False(ReviewFindings.TryParse("verdict: approve", out var none, out var noBlock));
        Assert.Empty(none);
        Assert.Contains("no ```json", noBlock);

        Assert.False(ReviewFindings.TryParse("```json\n{ not json\n```", out _, out var broken));
        Assert.Contains("not valid JSON", broken);
    }

    // forge-core-sessions — the block carries the guide beside the findings, and both come out of one read.
    [Fact]
    public void The_summary_and_the_reading_order_come_out_of_the_same_block()
    {
        var text = """
            ```json
            {"summary":"It moves the badge into its own view.","readingOrder":[
                {"path":"src/Badge.cs","why":"the state it reads"},
                {"path":"src\\BadgeView.axaml","why":"where it is drawn"}
            ],"findings":[]}
            ```

            verdict: approve
            """;

        Assert.True(ReviewFindings.TryParseReport(text, out var report, out _));

        Assert.Equal("It moves the badge into its own view.", report.Guide.Summary);
        Assert.Equal(2, report.Guide.ReadingOrder.Count);
        Assert.Equal("src/Badge.cs", report.Guide.ReadingOrder[0].Path);
        Assert.Equal("where it is drawn", report.Guide.ReadingOrder[1].Why);
        // A path written with backslashes is stored the way every other review path is.
        Assert.Equal("src/BadgeView.axaml", report.Guide.ReadingOrder[1].Path);
        Assert.Empty(report.Findings);
    }

    // forge-core-sessions — a clean review still says what the change does: guidance alone is a legal block.
    [Fact]
    public void A_block_with_only_a_summary_is_read_as_a_guide_with_no_findings()
    {
        var text = """
            ```json
            {"summary":"A pure rename."}
            ```
            """;

        Assert.True(ReviewFindings.TryParseReport(text, out var report, out var error), error);
        Assert.Equal("A pure rename.", report.Guide.Summary);
        Assert.Empty(report.Guide.ReadingOrder);
        Assert.Empty(report.Findings);
    }

    // forge-core-sessions — a reading order nobody can follow fails the block instead of being clamped: keeping its first
    // twelve entries would show an order the reviewer never wrote.
    [Fact]
    public void Too_many_reading_steps_or_a_step_without_a_why_fail_the_block()
    {
        var tooMany = new StringBuilder("{\"readingOrder\":[");
        for (var index = 0; index <= ReviewFindings.MaxReadingOrderSteps; index++)
        {
            tooMany.Append(index == 0 ? string.Empty : ",")
                .Append("{\"path\":\"src/F").Append(index).Append(".cs\",\"why\":\"w\"}");
        }

        tooMany.Append("],\"findings\":[]}");
        var block = "```json\n" + tooMany.ToString() + "\n```";

        Assert.False(ReviewFindings.TryParseReport(block, out var refused, out var tooLong));
        Assert.True(refused.Guide.IsEmpty);
        Assert.Contains("at most 12", tooLong);

        const string WithoutWhy = "```json\n{\"readingOrder\":[{\"path\":\"src/A.cs\"}],\"findings\":[]}\n```";
        Assert.False(ReviewFindings.TryParseReport(WithoutWhy, out _, out var noWhy));
        Assert.Contains("'why'", noWhy);
    }

    [Fact]
    public void Only_the_last_block_counts()
    {
        var text = """
            ```json
            {"findings":[{"path":"src/First.cs","body":"older"}]}
            ```

            ```json
            {"findings":[{"path":"src/Second.cs","body":"final"}]}
            ```
            """;

        Assert.True(ReviewFindings.TryParse(text, out var findings, out _));
        var only = Assert.Single(findings);
        Assert.Equal("src/Second.cs", only.Path);
    }
}
