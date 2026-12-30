using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.IO.Tools;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Turns the editable preferences into the bounds the file and shell tools run with, matching
/// <c>Forge.App.Composition.ToolPreferences</c>. Everything the model can send is still clamped by
/// <see cref="ToolOptions"/>' own hard limits; these values only move the defaults inside them.
/// </summary>
internal static class ForgeToolPreferences
{
    private static readonly FrozenSet<string> RequiredTools = FrozenSet.Create(
        StringComparer.Ordinal,
        [
            SessionReadTool.Name, SessionSearchTool.Name,
            SubAgentControlTool.Name, "skill",
            SessionReplies.ToolName,
        ]);

    public static ToolOptions From(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var defaults = ToolOptions.Default;
        return defaults with
        {
            ShellTimeoutSeconds = Math.Clamp(
                preferences.ToolsBashTimeoutSeconds,
                ToolOptions.MinShellTimeoutSeconds,
                ToolOptions.MaxShellTimeoutSeconds),
            ReadMaxBytes = ReadMaxBytes(preferences),
            IgnoredDirectories = ToolOptions.ParseIgnoredDirectories(preferences.ToolsIgnoredDirectories),
            ShellPath = Empty(preferences.ToolsShellPath),
            RipgrepPath = Empty(preferences.ToolsRipgrepPath),
        };
    }

    public static int ReadMaxBytes(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return Math.Clamp(
            preferences.ChatArtifactSpillBytes,
            ToolOptions.MinReadMaxBytes,
            ToolOptions.MaxReadMaxBytes);
    }

    /// <summary>The stored switches minus the tools another feature cannot run without.</summary>
    public static string[] EffectiveDisabled(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var stored = preferences.ToolsDisabled ?? [];
        if (stored.Length == 0)
        {
            return [];
        }

        var result = new List<string>(stored.Length);
        foreach (var name in stored)
        {
            if (!RequiredTools.Contains(name))
            {
                result.Add(name);
            }
        }

        return [.. result];
    }

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

internal static class ForgeGitToolPreferences
{
    public static Forge.Workspace.GitToolSettings From(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var snapshot = preferences;
        return new Forge.Workspace.GitToolSettings
        {
            PullStrategy = () => ParsePullStrategy(snapshot.GitPullStrategy),
            NetworkTimeout = () => TimeSpan.FromSeconds(Math.Clamp(snapshot.GitNetworkTimeoutSeconds, 10, 600)),
            InlineBytes = () => Math.Clamp(snapshot.ChatArtifactSpillBytes, ToolOptions.MinReadMaxBytes, ToolOptions.MaxReadMaxBytes),
        };
    }

    private static Forge.Workspace.GitPullStrategy ParsePullStrategy(string? token) => token switch
    {
        "rebase" => Forge.Workspace.GitPullStrategy.Rebase,
        "merge" => Forge.Workspace.GitPullStrategy.Merge,
        _ => Forge.Workspace.GitPullStrategy.FastForwardOnly,
    };
}
