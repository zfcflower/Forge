using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// The <c>gh</c> command line tool as the settings currently configure it: the one place the app resolves the executable
/// and asks whether it can be used. <see cref="GhCli"/> is immutable (its executable is fixed at construction), but the
/// <c>gitGhPath</c> preference is loaded after the composition root has built its graph and can change while the app runs;
/// so every consumer goes through this object, which re-reads the path on each use and builds a new <see cref="GhCli"/>
/// only when the path differs from the one it last built with. An edit in the settings therefore applies to the next call
/// without a restart. Thread-safe: the binding is swapped as one immutable object.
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
        PullRequests = new GhPullRequests(this);
        GitLab = new GlabCli(git: git) { NetworkTimeout = networkTimeout() };
    }

    /// <summary>The <see cref="GhCli"/> for the path configured right now (repository creation when pairing a project).</summary>
    public GhCli Cli => Resolve().Cli;

    /// <summary>The command line tool's own name: what is looked up on PATH while no path is configured.</summary>
    public string ToolName => GhCli.DefaultExecutable;

    /// <summary>The pull request commands of the one-shot surface, over the path configured right now.</summary>
    public GhPullRequests PullRequests { get; }

    /// <summary>
    /// The <c>glab</c> one-shot surface, for the one action GitHub's CLI cannot do: opening a merge request on GitLab. It is
    /// resolved once, from PATH, because a GitLab remote is the only thing that uses it and Forge does not bind a platform.
    /// </summary>
    public GlabCli GitLab { get; }

    /// <summary>
    /// Whether the tool is installed and logged in for the repository's host. Never throws except for cancellation; not being
    /// installed is <see cref="GhAvailability.NotInstalled"/>, not an exception.
    /// </summary>
    public Task<GhAvailabilityResult> GetAvailabilityAsync(string workingDirectory, CancellationToken ct = default) =>
        Resolve().Cli.GetAvailabilityAsync(workingDirectory, ct);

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
        binding = new Binding(normalized, cli);
        Volatile.Write(ref current, binding);
        return binding;
    }

    private sealed record Binding(string? Path, GhCli Cli);
}
