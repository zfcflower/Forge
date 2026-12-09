using Forge.App.Preferences;
using Forge.Core.Tools;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Live settings for the agent's git tools (<see cref="GitTools"/>), built from the same preference tokens and with the
/// same mapping as <see cref="GitPreferences.PanelSettings"/>: an operation reads the current value at its start, so a
/// change in the <c>git</c> settings section applies to the next call without a restart.
/// </summary>
internal static class GitToolPreferences
{
    public static GitToolSettings ToolSettings(AppPreferences preferences) =>
        new()
        {
            PullStrategy = () => GitPreferences.ParseStrategy(preferences.GitPullStrategy),
            NetworkTimeout = () => TimeSpan.FromSeconds(preferences.GitNetworkTimeoutSeconds),
            // The git tools have no budget of their own: a diff read shows what one tool answer holds.
            InlineChars = () => preferences.ChatArtifactSpillChars,
        };

    /// <summary>How much of a change set a review package carries, read per review from the live preferences.</summary>
    public static ReviewPackageLimits ReviewLimits(AppPreferences preferences) =>
        new()
        {
            DiffChars = preferences.GitReviewDiffMaxChars,
            CommitLines = preferences.GitReviewMaxCommits,
            FileLines = preferences.GitReviewMaxFiles,
            FieldChars = preferences.GitReviewFieldMaxChars,
        };
}
