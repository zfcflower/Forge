using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Core.Tools;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Starts the host's own re-review of a step whose fix was just committed (<c>reviewAutoRereview</c>): the same runner a
    /// person's "review this step" starts, no turn and nothing asked of the agent, so a review that asked for changes is followed
    /// by a read of what changed since instead of waiting for somebody to notice.
    /// <para>The host decides whether a review is owed - it refuses when the step's last verdict was an approve and starts one
    /// review per verdict at most - so this only answers whether one started. A session whose tab is closed has no runtime here,
    /// which is not an error of the commit: the fix stands and the step stays reviewable from its plan.</para>
    /// </summary>
    internal async Task<bool> StartAutoRereviewAsync(string sessionId, string stepId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(stepId))
        {
            return false;
        }

        try
        {
            // An agent session's steps are reviewed from its root's plan, and the root's runtime is the one that holds the
            // reviewer; asking the child's own runtime would look the step up in the wrong checklist.
            var owner = await OwnerSessionOfAsync(sessionId, ct).ConfigureAwait(true);
            var runtime = await RuntimeOfAsync(owner).ConfigureAwait(true);
            return runtime is not null && await runtime.StartAutoRereviewAsync(stepId, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The commit already happened; a review that could not start is a warning, not a failed step.
            AppLogs.Review.ZLogWarning($"could not re-review step '{stepId}' after its committed fix: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// The session whose runtime answers for a step of this one: a session the user drives under another runs on its root's host,
    /// so its steps are reviewed and approved through the root. Every other session is its own owner. The row is read off the UI
    /// thread because the store is; a session that cannot be read is treated as its own owner, which is what a root is.
    /// </summary>
    private async Task<string> OwnerSessionOfAsync(string sessionId, CancellationToken ct)
    {
        SessionInfo? info;
        try
        {
            info = await BackgroundRead.RunAsync(token => composition.Sessions.GetSessionAsync(sessionId, token), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"session '{sessionId}' not read before its fix re-review: {exception.Message}");
            return sessionId;
        }

        return info is { ParentSessionId: { Length: > 0 } root } && string.Equals(info.ChildDriver, "user", StringComparison.Ordinal)
            ? root
            : sessionId;
    }
}
