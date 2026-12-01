using Forge.Abstractions;
using Forge.App.Git;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// forge-workspace 「PR 托管平台契约」 and forge-app 「托管平台绑定与设置」: which remotes get an adapter, how the neutral
/// readiness becomes a verdict, and how a capability the platform lacks reaches the agent as data instead of a failed call.
/// </summary>
public sealed class PrPlatformContractTests
{
    private const string Workspace = "D:/work/repo";
    private const string ThreadId = "T1";

    [Theory]
    [InlineData("https://github.com/o/r.git", true)]
    [InlineData("git@github.com:o/r.git", true)]
    [InlineData("https://ghe.example.test/o/r", true)]
    [InlineData("https://gitlab.com/o/r.git", false)]
    [InlineData("git@bitbucket.org:o/r.git", false)]
    [InlineData("git@ssh.dev.azure.com:v3/o/p/r", false)]
    [InlineData("https://CODEBERG.org/o/r", false)]
    [InlineData("D:/repos/bare.git", false)]
    [InlineData("../sibling", false)]
    [InlineData(null, false)]
    public void Only_a_remote_whose_platform_has_an_adapter_is_bound(string? remoteUrl, bool bound)
    {
        Assert.Equal(bound, PrPlatformBinding.IsBound(remoteUrl));
    }

    /// <summary>
    /// The GitHub adapter builds a compare page only for github.com itself, decided by the parsed host and never by the text:
    /// a look-alike host, a path that carries the name or a subdomain with other pages would open a 404 or someone else's site.
    /// </summary>
    [Theory]
    [InlineData("https://github.com/o/r.git", "https://github.com/o/r/compare/main...feat%2Fx?expand=1")]
    [InlineData("git@github.com:o/r.git", "https://github.com/o/r/compare/main...feat%2Fx?expand=1")]
    [InlineData("ssh://git@github.com/o/r", "https://github.com/o/r/compare/main...feat%2Fx?expand=1")]
    [InlineData("https://notgithub.com/o/r", null)]
    [InlineData("https://evil.test/github.com/o/r", null)]
    [InlineData("https://gist.github.com/o/r", null)]
    [InlineData("https://github.com/group/sub/r", null)]
    public void The_compare_page_is_only_built_for_github_com(string remoteUrl, string? expected)
    {
        var github = new GitHubPlatform(new GhCli(null, new GitCli()));

        Assert.Equal(expected, github.GetCompareUrl(remoteUrl, "main", "feat/x"));
    }

    [Theory]
    [InlineData("https://ghe.example.test/o/r.git", "https://ghe.example.test/o/r/blob/abc123/a%20b.png?raw=true")]
    [InlineData("git@github.com:o/r", "https://github.com/o/r/blob/abc123/a%20b.png?raw=true")]
    [InlineData("D:/repos/r.git", null)]
    [InlineData("file:///srv/r.git", null)]
    public void Image_links_name_the_commit_on_any_github_host(string remoteUrl, string? expected)
    {
        var github = new GitHubPlatform(new GhCli(null, new GitCli()));

        Assert.Equal(expected, github.GetFileUrl(remoteUrl, "abc123", "a b.png"));
    }

    /// <summary>A draft is never read as mergeable, and a conflict outranks the draft flag because it is the thing to fix.</summary>
    [Theory]
    [InlineData(PrMergeReadiness.Ready, false, PrWaitOutcome.Ready)]
    [InlineData(PrMergeReadiness.Blocked, true, PrWaitOutcome.Draft)]
    [InlineData(PrMergeReadiness.Conflicting, true, PrWaitOutcome.Conflicting)]
    [InlineData(PrMergeReadiness.Behind, false, PrWaitOutcome.Behind)]
    [InlineData(PrMergeReadiness.Blocked, false, PrWaitOutcome.Blocked)]
    [InlineData(PrMergeReadiness.Unknown, false, null)]
    public void The_verdict_follows_the_neutral_readiness(PrMergeReadiness readiness, bool draft, PrWaitOutcome? expected)
    {
        var passed = new PrCheck("build", "ci", "SUCCESS", PrCheckBucket.Pass, string.Empty, null, null, null, null);
        var observation = new PrChecksObservation(
            new PrChecksSnapshot([passed]),
            new PrMergeState(PrState.Open, draft, readiness, PrReviewDecision.None),
            DateTimeOffset.UnixEpoch);

        Assert.Equal(expected, PrChecksPoller.Verdict(observation));
    }

    [Fact]
    public async Task A_thread_the_account_may_not_resolve_stays_open_without_asking_the_platform()
    {
        var platform = AnsweredThread(canResolve: false);

        var result = await Resolve(platform);

        // The platform's own answer would be its not-supported refusal; this sentence means it was never asked.
        Assert.True(result.IsError);
        Assert.Contains($"Thread {ThreadId} cannot be resolved by the account the tools act as", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("cannot resolve review threads", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_platform_without_thread_resolution_answers_not_supported_in_forge_words()
    {
        var platform = AnsweredThread(canResolve: true);

        var result = await Resolve(platform);

        Assert.True(result.IsError);
        Assert.Contains("The hosting platform of this project cannot resolve review threads.", result.Content, StringComparison.Ordinal);
        Assert.Contains("This hosting platform has no such capability; report it to the user instead of retrying.", result.Content, StringComparison.Ordinal);
    }

    private static Task<ToolResult> Resolve(FakePrPlatform platform)
    {
        var tools = new PrCommentTools(new GitCli(), platform, new GitToolSettings(), new PrReplyLedger(), null);
        return tools.Resolve.InvokeAsync(
            new ToolCall("c", PrCommentTools.ResolveName, $$"""{"thread_id":"{{ThreadId}}"}"""),
            new ToolContext("s1", Workspace),
            TestContext.Current.CancellationToken).AsTask();
    }

    /// <summary>
    /// One pull request with one thread the agent already answered with push_back. The fake leaves thread resolution to the
    /// interface's default, so a resolve gets the answer of a platform without it.
    /// </summary>
    private static FakePrPlatform AnsweredThread(bool canResolve)
    {
        const string Agent = "forge-agent";
        IReadOnlyList<PrReviewComment> comments =
        [
            new("C1", "reviewer", "Rename this.", DateTimeOffset.UnixEpoch, null),
            new("C2", Agent, PrReplyLedger.FormatReply(PrReplyVerdict.PushBack, null, "The name is required by the protocol."), DateTimeOffset.UnixEpoch, null),
        ];
        return new FakePrPlatform
        {
            CurrentUser = () => Agent,
            PullRequest = new PullRequestInfo(
                7, "https://host.test/pr/7", PrState.Open, "t", "b", "feature", "main", new string('a', 40), false,
                PrMergeReadiness.Ready, PrReviewDecision.None),
            Threads = [new(ThreadId, false, false, "a.cs", 3, null, 3, PrDiffSide.New, null, comments, canResolve)],
        };
    }
}
