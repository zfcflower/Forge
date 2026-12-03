using Forge.Workspace;

namespace Forge.App.Tests;

/// <summary>
/// A hand-written <see cref="IPrPlatform"/> for tests. Every call is recorded by member name in <see cref="Calls"/>; a call
/// whose answer the test did not set throws, so an unexpected platform call fails the test instead of passing quietly.
/// Merging, marking ready and resolving threads are left to the interface's default "not supported" answers, which is
/// what a platform without them gives.
/// </summary>
internal sealed class FakePrPlatform : IPrPlatform
{
    private readonly List<string> calls = [];

    /// <summary>The members called so far, in order. Read after the calls finished.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (calls)
            {
                return [.. calls];
            }
        }
    }

    public Func<PrPlatformAvailability>? Availability { get; set; }

    public Func<string?>? CurrentUser { get; set; }

    /// <summary>Overrides <see cref="CreatePullRequestAsync"/>; null keeps the default: a call the test did not expect.</summary>
    public Func<PrResult<PrReference>>? CreateAnswer { get; init; }

    public PullRequestInfo? PullRequest { get; init; }

    /// <summary>
    /// Overrides the pull request read: lets a test answer "no pull request for this branch" (which a null
    /// <see cref="PullRequest"/> cannot express) and do something in between the callers' two reads. Null keeps the
    /// default: the pull request set on <see cref="PullRequest"/>, or a call the test did not expect.
    /// </summary>
    public Func<Task<PrResult<PullRequestInfo>>>? ViewAnswer { get; init; }

    public IReadOnlyList<PrReviewThread>? Threads { get; init; }

    public int MaxBodyLength => 1000;

    public Task<PrPlatformAvailability> GetAvailabilityAsync(string workingDirectory, CancellationToken ct = default) =>
        Task.FromResult(Answer(nameof(GetAvailabilityAsync), Availability));

    public Task<string?> GetCurrentUserAsync(string workingDirectory, CancellationToken ct = default) =>
        Task.FromResult(Answer(nameof(GetCurrentUserAsync), CurrentUser));

    public string? GetCompareUrl(string remoteUrl, string baseBranch, string branch) => Answer<string?>(nameof(GetCompareUrl), null);

    public string? GetFileUrl(string remoteUrl, string commit, string path) => Answer<string?>(nameof(GetFileUrl), null);

    public Task<PrResult<PullRequestInfo>> ViewPullRequestAsync(string workingDirectory, string? selector = null, CancellationToken ct = default) =>
        ViewAnswer is { } answer
            ? AnswerAsync(nameof(ViewPullRequestAsync), answer())
            : Task.FromResult(Answer<PrResult<PullRequestInfo>>(nameof(ViewPullRequestAsync), PullRequest is { } info ? () => PrResult.Ok<PullRequestInfo>(info) : null));

    public Task<PrResult<IReadOnlyList<PrReviewThread>>> GetReviewThreadsAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<IReadOnlyList<PrReviewThread>>>(nameof(GetReviewThreadsAsync), Threads is { } threads ? () => PrResult.Ok<IReadOnlyList<PrReviewThread>>(threads) : null));

    public Task<PrResult<PrReference>> CreatePullRequestAsync(string workingDirectory, string title, string body, string baseBranch, string headBranch, bool draft = false, CancellationToken ct = default) =>
        Task.FromResult(Answer(nameof(CreatePullRequestAsync), CreateAnswer));

    public Task<PrResult<PrReference>> EditPullRequestAsync(string workingDirectory, int number, string? title = null, string? body = null, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrReference>>(nameof(EditPullRequestAsync), null));

    public Task<PrResult<PrChecksSnapshot>> GetChecksAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrChecksSnapshot>>(nameof(GetChecksAsync), null));

    public Task<PrResult<PrMergeState>> GetMergeStateAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrMergeState>>(nameof(GetMergeStateAsync), null));

    public Task<PrResult<PrText>> GetCheckLogAsync(string workingDirectory, string logRef, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrText>>(nameof(GetCheckLogAsync), null));

    public Task<PrResult<PrText>> GetPullRequestDiffAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrText>>(nameof(GetPullRequestDiffAsync), null));

    public Task<PrResult<PrReviewComment>> ReplyToReviewThreadAsync(string workingDirectory, string threadId, string body, CancellationToken ct = default) =>
        Task.FromResult(Answer<PrResult<PrReviewComment>>(nameof(ReplyToReviewThreadAsync), null));

    private T Answer<T>(string member, Func<T>? answer)
    {
        lock (calls)
        {
            calls.Add(member);
        }

        return answer is null ? throw new NotSupportedException($"The test did not expect {member}.") : answer();
    }

    private Task<T> AnswerAsync<T>(string member, Task<T> answer)
    {
        lock (calls)
        {
            calls.Add(member);
        }

        return answer;
    }
}
