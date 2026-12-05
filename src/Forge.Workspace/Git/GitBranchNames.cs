namespace Forge.Workspace;

/// <summary>
/// The branch-name rules the tree and the removal flow share. <see cref="GitCli.GetDefaultBranchAsync"/> answers what a fresh
/// clone would follow, so a repository reports <c>origin/main</c> where the checkout has <c>main</c>; both spellings are the
/// same branch and must compare equal wherever a rule protects the default branch.
/// </summary>
public static class GitBranchNames
{
    /// <summary>True when <paramref name="branch"/> is <paramref name="defaultBranch"/>, with or without its remote prefix.</summary>
    public static bool IsDefault(string? branch, string? defaultBranch)
    {
        if (string.IsNullOrEmpty(branch) || string.IsNullOrEmpty(defaultBranch))
        {
            return false;
        }

        if (string.Equals(branch, defaultBranch, StringComparison.Ordinal))
        {
            return true;
        }

        var slash = defaultBranch.IndexOf('/');
        return slash > 0 && string.Equals(branch, defaultBranch[(slash + 1)..], StringComparison.Ordinal);
    }
}
