using System.Text;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The contract between the reviewer's final text and everything the review pipeline does with it: the last ```json block is
/// the whole report - verdict, findings and guide - and it is validated as a whole (forge-core-sessions). A block with any
/// malformed part yields no verdict at all rather than a half-read report, and findings with no location are still valid
/// (the app writer records them as review-level comments).
/// </summary>
public sealed class ReviewFindingsParseTests
{
    private const string Text = """
        Findings summary.

        ```json
        {"verdict":"request_changes","summary":"It changes the sender grouping.","readingOrder":[{"path":"src\\Sender.cs","why":"the grouping decision"}],"findings":[
          {"severity":"blocking","path":"src/A.cs","startLine":12,"body":"the guard is gone"},
          {"severity":"minor","path":"src/C.cs","body":"a nit"},
          {"body":"no location at all"}
        ]}
        ```
        """;

    [Fact]
    public void A_valid_block_gives_verdict_findings_and_guide_from_one_read()
    {
        Assert.True(ReviewReportParser.TryParse(Text, out var report, out var error), error);

        Assert.Equal(ReviewVerdict.RequestChanges, report.Verdict);
        Assert.Equal("It changes the sender grouping.", report.Guide.Summary);
        var step = Assert.Single(report.Guide.ReadingOrder);
        Assert.Equal("src/Sender.cs", step.Path);
        Assert.Equal("the grouping decision", step.Why);
        Assert.Equal(3, report.Findings.Count);

        Assert.Equal("src/A.cs", report.Findings[0].Path);
        Assert.Equal(12, report.Findings[0].StartLine);
        Assert.Null(report.Findings[0].EndLine);
        Assert.Equal(ReviewFindingSeverity.Blocking, report.Findings[0].Severity);
        Assert.Equal("the guard is gone", report.Findings[0].Body);

        // A finding with no path or line is valid: the app writer turns it into a review-level comment rather than dropping it.
        Assert.Null(report.Findings[2].Path);
        Assert.Null(report.Findings[2].StartLine);
        Assert.Equal(ReviewFindingSeverity.Major, report.Findings[2].Severity);
        Assert.Equal("no location at all", report.Findings[2].Body);
    }

    [Fact]
    public void Missing_blocks_bad_json_and_non_objects_are_answers_not_exceptions()
    {
        Assert.False(ReviewReportParser.TryParse("verdict: approve", out var none, out var noBlock));
        Assert.Equal(ReviewVerdict.Unstructured, none.Verdict);
        Assert.Empty(none.Findings);
        Assert.Contains("no ```json", noBlock);

        Assert.False(ReviewReportParser.TryParse("```json\n{ not json\n```", out _, out var broken));
        Assert.Contains("not valid JSON", broken);

        Assert.False(ReviewReportParser.TryParse("```json\n[]\n```", out _, out var array));
        Assert.Contains("JSON object", array);
    }

    [Fact]
    public void A_bare_json_report_without_fences_is_accepted_but_prose_and_broken_json_are_not()
    {
        const string Bare = """{"verdict":"approve","summary":"Bare answer.","findings":[]}""";

        Assert.True(ReviewReportParser.TryParse(Bare, out var report, out var error), error);
        Assert.Equal(ReviewVerdict.Approve, report.Verdict);
        Assert.Equal("Bare answer.", report.Guide.Summary);
        Assert.Empty(report.Findings);

        // A fenced report with prose around it keeps working, while prose plus a bare object still needs the fence contract.
        Assert.False(ReviewReportParser.TryParse("Here is the report:\n" + Bare, out _, out var prose));
        Assert.Contains("no ```json", prose);

        Assert.False(ReviewReportParser.TryParse("{ not json }", out _, out var broken));
        Assert.Contains("not valid JSON", broken);
    }

    [Fact]
    public void An_approve_block_with_an_empty_findings_array_is_valid_and_a_request_for_changes_needs_a_finding()
    {
        const string Clean = """
            ```json
            {"verdict":"approve","summary":"A pure rename.","findings":[]}
            ```
            """;
        Assert.True(ReviewReportParser.TryParse(Clean, out var clean, out var error), error);
        Assert.Equal(ReviewVerdict.Approve, clean.Verdict);
        Assert.Equal("A pure rename.", clean.Guide.Summary);
        Assert.Empty(clean.Findings);

        const string EmptyRequest = """
            ```json
            {"verdict":"request_changes","findings":[]}
            ```
            """;
        Assert.False(ReviewReportParser.TryParse(EmptyRequest, out _, out var noFindings));
        Assert.Contains("without any finding", noFindings);
    }

    [Fact]
    public void The_verdict_and_findings_array_are_required()
    {
        Assert.False(ReviewReportParser.TryParse("```json\n{\"findings\":[]}\n```", out _, out var missingVerdict));
        Assert.Contains("verdict", missingVerdict);

        Assert.False(ReviewReportParser.TryParse("```json\n{\"verdict\":\"lgtm\",\"findings\":[]}\n```", out _, out var badVerdict));
        Assert.Contains("must be", badVerdict);

        Assert.False(ReviewReportParser.TryParse("```json\n{\"verdict\":\"approve\"}\n```", out _, out var missingFindings));
        Assert.Contains("findings", missingFindings);

        Assert.False(ReviewReportParser.TryParse("```json\n{\"verdict\":\"approve\",\"findings\":{}}\n```", out _, out var objectFindings));
        Assert.Contains("findings", objectFindings);
    }

    [Fact]
    public void The_verdict_must_agree_with_the_finding_severities()
    {
        Assert.False(ReviewReportParser.TryParse(
            "```json\n{\"verdict\":\"approve\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```",
            out _, out var approveMajor));
        Assert.Contains("approving report may carry only minor or note findings", approveMajor);

        Assert.False(ReviewReportParser.TryParse(
            "```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"minor\",\"body\":\"a nit\"}]}\n```",
            out _, out var changesMinor));
        Assert.Contains("without any blocking or major finding", changesMinor);

        const string ApproveMinor = """
            ```json
            {"verdict":"approve","summary":"A nit only.","findings":[{"severity":"minor","body":"could be shorter"},{"severity":"note","body":"observation"}]}
            ```
            """;
        Assert.True(ReviewReportParser.TryParse(ApproveMinor, out var minorReport, out var error), error);
        Assert.Equal(ReviewVerdict.Approve, minorReport.Verdict);
        Assert.Equal(2, minorReport.Findings.Count);
    }

    [Fact]
    public void One_malformed_finding_fails_the_whole_block()
    {
        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"path":"src/A.cs","body":"ok"},{"severity":"nope","path":"src/B.cs","body":"bad"}]}
            ```
            """, out _, out var badSeverity));
        Assert.Contains("#2", badSeverity);
        Assert.Contains("severity", badSeverity);

        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"path":"src/A.cs","body":""}]}
            ```
            """, out _, out var emptyBody));
        Assert.Contains("body", emptyBody);

        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"startLine":4,"body":"line without a file"}]}
            ```
            """, out _, out var lineWithoutPath));
        Assert.Contains("without a 'path'", lineWithoutPath);

        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"path":"src/A.cs","endLine":4,"body":"end without start"}]}
            ```
            """, out _, out var endWithoutStart));
        Assert.Contains("without a 'startLine'", endWithoutStart);

        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"path":"src/A.cs","startLine":8,"endLine":4,"body":"backwards"}]}
            ```
            """, out _, out var backwards));
        Assert.Contains("endLine", backwards);

        Assert.False(ReviewReportParser.TryParse("""
            ```json
            {"verdict":"request_changes","findings":[{"path":"src/A.cs","startLine":0,"body":"zero"}]}
            ```
            """, out _, out var zeroLine));
        Assert.Contains("positive whole line", zeroLine);
    }

    // forge-core-sessions — a reading order nobody can follow fails the block instead of being clamped: keeping its first
    // twelve entries would show an order the reviewer never wrote.
    [Fact]
    public void Too_many_reading_steps_or_a_step_without_a_why_fail_the_block()
    {
        var tooMany = new StringBuilder("{\"verdict\":\"approve\",\"readingOrder\":[");
        for (var index = 0; index <= ReviewReportParser.MaxReadingOrderSteps; index++)
        {
            tooMany.Append(index == 0 ? string.Empty : ",")
                .Append("{\"path\":\"src/F").Append(index).Append(".cs\",\"why\":\"w\"}");
        }

        tooMany.Append("],\"findings\":[]}");
        var block = "```json\n" + tooMany.ToString() + "\n```";

        Assert.False(ReviewReportParser.TryParse(block, out var refused, out var tooLong));
        Assert.Equal(ReviewVerdict.Unstructured, refused.Verdict);
        Assert.Contains("at most 12", tooLong);

        const string WithoutWhy = "```json\n{\"verdict\":\"approve\",\"readingOrder\":[{\"path\":\"src/A.cs\"}],\"findings\":[]}\n```";
        Assert.False(ReviewReportParser.TryParse(WithoutWhy, out _, out var noWhy));
        Assert.Contains("'why'", noWhy);
    }

    [Fact]
    public void Only_the_last_block_counts()
    {
        var text = """
            ```json
            {"verdict":"approve","findings":[]}
            ```

            Summary in prose.

            ```json
            {"verdict":"request_changes","findings":[{"path":"src/Second.cs","body":"final"}]}
            ```
            """;

        Assert.True(ReviewReportParser.TryParse(text, out var report, out var error), error);
        Assert.Equal(ReviewVerdict.RequestChanges, report.Verdict);
        Assert.Equal("src/Second.cs", Assert.Single(report.Findings).Path);
    }
}
