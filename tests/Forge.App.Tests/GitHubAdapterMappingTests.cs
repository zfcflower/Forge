using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// forge-workspace 「GitHub 适配器」: what gh prints, mapped onto the neutral model. These are the only places GitHub's
/// raw values may appear, so a mapping that drifts (a draft read as ready, a conflict hidden behind a status) turns red here
/// rather than in a dock that silently offers a merge.
/// </summary>
public sealed class GitHubAdapterMappingTests
{
    [Theory]
    [InlineData("CLEAN", "MERGEABLE", false, PrMergeReadiness.Ready)]
    [InlineData("HAS_HOOKS", "MERGEABLE", false, PrMergeReadiness.Ready)]
    [InlineData("UNSTABLE", "MERGEABLE", false, PrMergeReadiness.Ready)]
    [InlineData("BEHIND", "MERGEABLE", false, PrMergeReadiness.Behind)]
    [InlineData("DIRTY", "UNKNOWN", false, PrMergeReadiness.Conflicting)]
    [InlineData("BLOCKED", "CONFLICTING", false, PrMergeReadiness.Conflicting)]
    [InlineData("BLOCKED", "MERGEABLE", false, PrMergeReadiness.Blocked)]
    [InlineData("DRAFT", "MERGEABLE", true, PrMergeReadiness.Blocked)]
    [InlineData("CLEAN", "MERGEABLE", true, PrMergeReadiness.Blocked)]
    [InlineData("DRAFT", "CONFLICTING", true, PrMergeReadiness.Conflicting)]
    [InlineData("UNKNOWN", "UNKNOWN", false, PrMergeReadiness.Unknown)]
    [InlineData("SOMETHING_NEW", "MERGEABLE", false, PrMergeReadiness.Unknown)]
    public void Merge_readiness_comes_from_status_conflict_and_draft_together(string status, string mergeable, bool draft, PrMergeReadiness expected)
    {
        var json = $$"""{"state":"OPEN","isDraft":{{(draft ? "true" : "false")}},"mergeStateStatus":"{{status}}","mergeable":"{{mergeable}}","reviewDecision":""}""";

        var merge = GhParsers.ParseMergeState(json);
        var view = GhParsers.ParsePullRequest(
            $$"""{"number":7,"url":"https://github.com/o/r/pull/7","isDraft":{{(draft ? "true" : "false")}},"mergeStateStatus":"{{status}}","mergeable":"{{mergeable}}"}""");

        Assert.Equal(new PrMergeState(PrState.Open, draft, expected, PrReviewDecision.None), merge);
        Assert.Equal(expected, view!.Readiness);
        Assert.Equal(draft, view.IsDraft);
    }

    /// <summary>A failed job gets a handle that leads back to its log; a run link or an external status gets none.</summary>
    [Fact]
    public void Only_a_workflow_job_gets_a_log_handle_and_the_handle_reads_back()
    {
        var checks = GhParsers.ParseChecks("""
            [
              {"name":"build","state":"FAILURE","bucket":"fail","link":"https://github.com/o/r/actions/runs/11/job/22"},
              {"name":"run only","state":"FAILURE","bucket":"fail","link":"https://github.com/o/r/actions/runs/11"},
              {"name":"external","state":"ERROR","bucket":"fail","link":"https://ci.example.test/build/5"}
            ]
            """);

        Assert.Equal(["11/22", null, null], checks!.Select(static check => check.LogRef));
        Assert.Equal((11L, 22L), GhParsers.ParseLogRef("11/22"));
    }

    [Theory]
    [InlineData("22")]
    [InlineData("/22")]
    [InlineData("11/")]
    [InlineData("11/-2")]
    [InlineData("0/22")]
    [InlineData("a/22")]
    [InlineData("11/22/33")]
    [InlineData(" 11/22")]
    [InlineData(null)]
    public void A_handle_this_adapter_did_not_hand_out_is_refused(string? logRef)
    {
        Assert.Null(GhParsers.ParseLogRef(logRef));
    }

    [Theory]
    [InlineData("LEFT", PrDiffSide.Old)]
    [InlineData("RIGHT", PrDiffSide.New)]
    [InlineData(null, PrDiffSide.New)]
    public void A_thread_keeps_its_diff_side_and_whether_this_account_may_resolve_it(string? side, PrDiffSide expected)
    {
        var sideJson = side is null ? "null" : $"\"{side}\"";
        var page = GhParsers.ParseThreadsPage("""
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[
              {"id":"T1","isResolved":false,"isOutdated":false,"path":"a.cs","line":3,"diffSide":SIDE,"viewerCanResolve":true,
               "comments":{"pageInfo":{"hasNextPage":false},"nodes":[{"id":"C1","author":{"login":"rev"},"body":"x"}]}},
              {"id":"T2","isResolved":true,"isOutdated":false,"path":"b.cs","line":1,"diffSide":"RIGHT",
               "comments":{"pageInfo":{"hasNextPage":false},"nodes":[]}}
            ]}}}}}
            """.Replace("SIDE", sideJson, StringComparison.Ordinal));

        var threads = page!.Threads.Select(static item => item.Thread).ToArray();
        Assert.Equal([("T1", expected, true), ("T2", PrDiffSide.New, false)], threads.Select(static thread => (thread.Id, thread.DiffSide, thread.CanResolve)));
    }
}
