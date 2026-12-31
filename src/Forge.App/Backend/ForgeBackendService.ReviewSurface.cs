using Forge.Abstractions;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    /// <summary>
    /// Stores a draft written from a review surface on <paramref name="side"/>. A new-side draft clamps its lines to the
    /// working file and records a text anchor so later edits re-anchor it; a base-side draft keeps the base-commit line
    /// numbers it was written on and pins them to <paramref name="baseCommit"/>.
    /// </summary>
    public async Task<ReviewComment> AddReviewDraftOnSideAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        int lineStart,
        int lineEnd,
        string body,
        ReviewCommentSide side,
        string? baseCommit,
        bool clampToWorktree,
        DiffAnchor? anchor = null,
        CancellationToken ct = default)
    {
        var start = Math.Max(1, lineStart);
        var end = Math.Max(start, lineEnd);
        if (side == ReviewCommentSide.Base)
        {
            anchor = null;
            if (string.IsNullOrWhiteSpace(baseCommit))
            {
                throw new InvalidOperationException(Loc.Instance["backend.review.baselineRequired"]);
            }
        }
        else if (anchor is null && clampToWorktree)
        {
            var lines = ReadWorktreeLines(workspacePath, filePath);
            if (lines is { Length: > 0 })
            {
                end = Math.Min(end, lines.Length);
                start = Math.Min(start, end);
                anchor = ForgeReviewTextAnchors.Create(filePath, lines[(start - 1)..end], start);
            }
        }

        string? stepId = null;
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Status == TodoStatus.InProgress)
            {
                stepId = items[i].Id;
                break;
            }
        }

        return await RunReviewMutationAsync(
            workspacePath,
            () => _reviews.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = workspacePath,
                    SessionId = sessionId,
                    FilePath = filePath,
                    NewLineStart = start,
                    NewLineEnd = end,
                    Body = body,
                    Anchor = anchor,
                    StepId = stepId,
                    Side = side,
                    BaseCommit = side == ReviewCommentSide.Base ? baseCommit : null,
                },
                ct),
            ct).ConfigureAwait(false);
    }

    public async Task<ReviewComment> AddRegionReviewDraftAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        ReviewRegionAnchor region,
        string body,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(region);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new ArgumentException("A region comment needs a body.", nameof(body));
        }

        string? stepId = null;
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Status == TodoStatus.InProgress)
            {
                stepId = items[i].Id;
                break;
            }
        }

        return await RunReviewMutationAsync(
            workspacePath,
            () => _reviews.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = workspacePath,
                    SessionId = sessionId,
                    FilePath = filePath,
                    NewLineStart = 0,
                    Body = body.Trim(),
                    Region = region,
                    StepId = stepId,
                },
                ct),
            ct).ConfigureAwait(false);
    }

    public async Task<bool> UpdateReviewDraftBodyAsync(long id, string body, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspace, () => _reviews.UpdateDraftBodyAsync(id, body, ct), ct).ConfigureAwait(false);
    }

    public async Task<bool> UpdateReviewDraftLocationAsync(long id, int lineStart, int lineEnd, DiffAnchor? anchor, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(
            workspace,
            () => _reviews.UpdateLocationAsync(id, Math.Max(1, lineStart), Math.Max(Math.Max(1, lineStart), lineEnd), anchor, ct),
            ct).ConfigureAwait(false);
    }

    public async Task<StoredReviewGuide?> LoadLatestReviewGuideAsync(
        string workspacePath,
        string sessionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        try
        {
            return await _reviews.GetLatestGuideAsync(workspacePath, sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Forge.Logging.ForgeLog.Warn("review", $"loading the review guide failed: {ex.Message}");
            return null;
        }
    }
}
