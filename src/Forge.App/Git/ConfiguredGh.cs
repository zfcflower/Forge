using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// The GitHub adapter as the settings currently configure it: the one place outside <c>Forge.Workspace</c>'s adapter files
/// that knows the hosting platform is GitHub (Workspace SPEC "PR 托管平台契约"). <see cref="GhCli"/> is immutable (its
/// executable is fixed at construction), but the <c>gitGhPath</c> preference is loaded after the composition root has built
/// its graph and can change while the app runs; so every consumer goes through this object, which re-reads the path on each
/// use and builds a new <see cref="GhCli"/> and <see cref="GitHubPlatform"/> only when the path differs from the one it last
/// built with. An edit in the settings therefore applies to the next call without a restart. Thread-safe: the pair is
/// swapped as one immutable object.
/// </summary>
internal sealed class ConfiguredGh
{
    private readonly Func<string?> path;
    private readonly GitCli git;
    private readonly Func<TimeSpan> networkTimeout;
    private Binding? current;

    /// <param name="path">The configured executable; null, empty or whitespace means <c>gh</c> from PATH. Read on every use.</param>
    /// <param name="git">The git wrapper gh's repository-host lookup shares.</param>
    /// <param name="networkTimeout">Per-call timeout of gh, read on every call like the git preferences.</param>
    public ConfiguredGh(Func<string?> path, GitCli git, Func<TimeSpan> networkTimeout)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(networkTimeout);
        this.path = path;
        this.git = git;
        this.networkTimeout = networkTimeout;
        Platform = new ConfiguredPrPlatform(this);
    }

    /// <summary>The <see cref="GhCli"/> for the path configured right now (repository creation when pairing a project).</summary>
    public GhCli Cli => Resolve().Cli;

    /// <summary>The command line tool's own name: what is looked up on PATH while no path is configured.</summary>
    public string ToolName => GhCli.DefaultExecutable;

    /// <summary>The pull request platform that follows the configured path; what the tools, the dock and the settings talk to.</summary>
    public IPrPlatform Platform { get; }

    /// <summary>The adapter for the path configured right now.</summary>
    internal IPrPlatform Current => Resolve().Platform;

    private Binding Resolve()
    {
        var wanted = path();
        var normalized = string.IsNullOrWhiteSpace(wanted) ? null : wanted.Trim();
        var binding = Volatile.Read(ref current);
        if (binding is not null && string.Equals(binding.Path, normalized, StringComparison.Ordinal))
        {
            return binding;
        }

        var cli = new GhCli(normalized, git) { NetworkTimeout = networkTimeout };
        binding = new Binding(normalized, cli, new GitHubPlatform(cli));
        Volatile.Write(ref current, binding);
        return binding;
    }

    private sealed record Binding(string? Path, GhCli Cli, GitHubPlatform Platform);
}

/// <summary>
/// Which adapter a project's remote belongs to (App SPEC "托管平台绑定与设置"): a pure function of the remote's
/// address, read from the git configuration without starting a process. A host of another public platform is not bound
/// (adding one is one more entry in <see cref="OtherPlatformHosts"/>); every other host goes to the GitHub adapter, because
/// a host name alone cannot tell a GitHub Enterprise server from a self-hosted other platform – the adapter's availability
/// detail says both when it cannot log in. An address without a host (a local path) has no platform at all.
/// </summary>
internal static class PrPlatformBinding
{
    private static readonly HashSet<string> OtherPlatformHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "gitlab.com",
        "bitbucket.org",
        "codeberg.org",
        "gitea.com",
        "dev.azure.com",
        "ssh.dev.azure.com",
    };

    /// <summary>Whether <paramref name="remoteUrl"/> has an adapter; false for null, a local path and another public platform.</summary>
    public static bool IsBound(string? remoteUrl) =>
        GitRemoteAddress.Host(remoteUrl) is { } host && !OtherPlatformHosts.Contains(host);
}

/// <summary>
/// <see cref="IPrPlatform"/> that forwards every call to the adapter of a <see cref="ConfiguredGh"/>, so a tool or the
/// poller built once keeps working after the gh path setting changes. No behaviour of its own.
/// </summary>
internal sealed class ConfiguredPrPlatform(ConfiguredGh gh) : IPrPlatform
{
    private IPrPlatform Inner => gh.Current;

    public int MaxBodyLength => Inner.MaxBodyLength;

    public Task<PrPlatformAvailability> GetAvailabilityAsync(string workingDirectory, CancellationToken ct = default) =>
        Inner.GetAvailabilityAsync(workingDirectory, ct);

    public Task<string?> GetCurrentUserAsync(string workingDirectory, CancellationToken ct = default) =>
        Inner.GetCurrentUserAsync(workingDirectory, ct);

    public string? GetCompareUrl(string remoteUrl, string baseBranch, string branch) =>
        Inner.GetCompareUrl(remoteUrl, baseBranch, branch);

    public string? GetFileUrl(string remoteUrl, string commit, string path) =>
        Inner.GetFileUrl(remoteUrl, commit, path);

    public Task<PrResult<PullRequestInfo>> ViewPullRequestAsync(
        string workingDirectory,
        string? selector = null,
        CancellationToken ct = default) =>
        Inner.ViewPullRequestAsync(workingDirectory, selector, ct);

    public Task<PrResult<PrReference>> CreatePullRequestAsync(
        string workingDirectory,
        string title,
        string body,
        string baseBranch,
        string headBranch,
        bool draft = false,
        CancellationToken ct = default) =>
        Inner.CreatePullRequestAsync(workingDirectory, title, body, baseBranch, headBranch, draft, ct);

    public Task<PrResult<PrReference>> EditPullRequestAsync(
        string workingDirectory,
        int number,
        string? title = null,
        string? body = null,
        CancellationToken ct = default) =>
        Inner.EditPullRequestAsync(workingDirectory, number, title, body, ct);

    public Task<PrResult<PrChecksSnapshot>> GetChecksAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Inner.GetChecksAsync(workingDirectory, number, ct);

    public Task<PrResult<PrReference>> MergePullRequestAsync(
        string workingDirectory,
        int number,
        PrMergeMethod method,
        bool deleteBranch = false,
        CancellationToken ct = default) =>
        Inner.MergePullRequestAsync(workingDirectory, number, method, deleteBranch, ct);

    public Task<PrResult<PrReference>> MarkPullRequestReadyAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default) =>
        Inner.MarkPullRequestReadyAsync(workingDirectory, number, ct);

    public Task<PrResult<PrMergeState>> GetMergeStateAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Inner.GetMergeStateAsync(workingDirectory, number, ct);

    public Task<PrResult<PrText>> GetCheckLogAsync(string workingDirectory, string logRef, CancellationToken ct = default) =>
        Inner.GetCheckLogAsync(workingDirectory, logRef, ct);

    public Task<PrResult<IReadOnlyList<PrReviewThread>>> GetReviewThreadsAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default) =>
        Inner.GetReviewThreadsAsync(workingDirectory, number, ct);

    public Task<PrResult<PrText>> GetPullRequestDiffAsync(string workingDirectory, int number, CancellationToken ct = default) =>
        Inner.GetPullRequestDiffAsync(workingDirectory, number, ct);

    public Task<PrResult<PrReviewComment>> ReplyToReviewThreadAsync(
        string workingDirectory,
        string threadId,
        string body,
        CancellationToken ct = default) =>
        Inner.ReplyToReviewThreadAsync(workingDirectory, threadId, body, ct);

    public Task<PrResult<PrThreadResolution>> ResolveReviewThreadAsync(
        string workingDirectory,
        string threadId,
        CancellationToken ct = default) =>
        Inner.ResolveReviewThreadAsync(workingDirectory, threadId, ct);
}
