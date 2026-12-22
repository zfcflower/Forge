using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>One commit on the current branch no plan step owns, as the plan panel and Review All see it.</summary>
public sealed record AdoptedCommit(string Sha, string Subject, DateTimeOffset AuthoredAt);

/// <summary>
/// The app's read of commits outside the plan: commits in the branch's base..HEAD range that no checklist step claims, and
/// the synthetic step for one of them so a review can cover a commit the plan never stored. Core has no git, so the app
/// answers this over its git layer.
/// </summary>
public interface IAdoptedCommitSource
{
    /// <summary>Everyone else's commits on the branch, newest first, capped at the commit-list limit.</summary>
    Task<IReadOnlyList<AdoptedCommit>> ListAsync(string sessionId, string workingDirectory, CancellationToken ct);

    /// <summary>The commit behind a full sha when it is in that range and no step owns it; null otherwise.</summary>
    Task<AdoptedCommit?> FindAsync(string sessionId, string workingDirectory, string sha, CancellationToken ct);
}

public static class AdoptedCommitItem
{
    public const string IdPrefix = "commit:";

    public static bool TryParseId(string id, out string sha)
    {
        if (id.StartsWith(IdPrefix, StringComparison.Ordinal))
        {
            sha = id[IdPrefix.Length..];
            return sha.Length is >= 40 and <= 64 && sha.All(static c => char.IsAsciiHexDigit(c));
        }

        sha = string.Empty;
        return false;
    }

    public static TodoItem Create(string sessionId, AdoptedCommit commit)
    {
        var title = string.IsNullOrWhiteSpace(commit.Subject) ? ShortSha(commit.Sha) : commit.Subject.Trim();
        return new TodoItem(
            IdPrefix + commit.Sha,
            sessionId,
            title,
            TodoStatus.Done,
            Note: null,
            Order: int.MaxValue,
            UpdatedAt: commit.AuthoredAt,
            CommitSubject: title,
            CommitId: commit.Sha,
            Origin: TodoOrigin.Agent,
            Artifacts: [new TodoArtifact(TodoArtifactKind.Commit, commit.Sha)]);
    }

    public static string ShortSha(string sha) => sha.Length > 12 ? sha[..12] : sha;
}
