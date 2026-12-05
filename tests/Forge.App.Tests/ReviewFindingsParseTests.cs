using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The contract between the reviewer's text and the rows the step gate reads: one unreadable finding must not throw away the
/// readable ones (a whole review's findings are the work a reviewer did), and the error has to name what was skipped.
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
