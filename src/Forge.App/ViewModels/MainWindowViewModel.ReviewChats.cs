using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Logging;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>The agent kind a file's review chat runs as; one kind, so its prompt and tool list are one place.</summary>
    private const string ReviewChatKind = "ReviewChat";

    /// <summary>
    /// The definition of a review chat: it reads the change, may edit the files it is about, and holds no other tool. Commit,
    /// pull-request, plan and question tools are deliberately absent - a comment thread about one file is not the place that
    /// finishes steps or ships a branch, and the one thing it must be able to do is act on what the review found.
    /// </summary>
    private static readonly string[] ReviewChatTools =
        ["read", "grep", "find", "ls", "edit", "write", "copy", "move", "delete", "bash", "git_status", "git_diff", "spec_get", "spec_graph"];

    /// <summary>
    /// The review chat of one file: the session its comments are sent to. One chat per file, stored in <c>reviews.db</c>, so a
    /// reopened review finds the conversation it already had; a session whose row is gone (archived, removed, or a database
    /// restored from another machine) is rebuilt and the mapping replaced, with one log line saying so - a silently new
    /// conversation would look like the old one lost its history.
    /// <para>The chat is opened under the root session that owns the comments, with its own <c>child_driver</c>: archiving that
    /// root promotes its user-driven children, and a review chat promoted to root would put a whole workspace behind a comment
    /// thread about one file.</para>
    /// </summary>
    private async Task<string?> ReviewFileSessionAsync(string ownerSessionId, string filePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ownerSessionId) || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var owner = await OwnerSessionOfAsync(ownerSessionId, ct).ConfigureAwait(true);
        var workspace = OwnerWorkspaceOf(owner) ?? ActiveReviewOwner()?.WorkspacePath;
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return null;
        }

        var mapped = await ReadFileSessionAsync(workspace, owner, filePath, ct).ConfigureAwait(true);
        if (mapped is { } existing && await OpenChatAsync(existing, filePath, ct).ConfigureAwait(true))
        {
            return existing;
        }

        return await CreateReviewFileSessionAsync(owner, workspace, filePath, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// The stored chat of that file, when its session is still usable. A row whose session is no longer Active - archived with
    /// its root, removed, or simply missing - is not a conversation anything can be delivered to, so it is reported as lost and
    /// the caller opens a new one.
    /// </summary>
    private async Task<string?> ReadFileSessionAsync(string workspace, string ownerSessionId, string filePath, CancellationToken ct)
    {
        string? id;
        try
        {
            id = await BackgroundRead
                .RunAsync(token => reviews.GetFileSessionAsync(workspace, ownerSessionId, filePath, token), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"review chat of '{filePath}' not read: {exception.Message}");
            return null;
        }

        if (id is null)
        {
            return null;
        }

        SessionInfo? session;
        try
        {
            session = await BackgroundRead.RunAsync(token => composition.Sessions.GetSessionAsync(id, token), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"review chat session '{id}' of '{filePath}' not read: {exception.Message}");
            return null;
        }

        if (session is { Status: SessionStatus.Active })
        {
            return session.Id;
        }

        // Deliberate: the conversation is gone and a new one is opened, which a person has to be able to find in the log - the
        // alternative (an error in the panel) would leave the file with no chat for the rest of the workspace's life.
        AppLogs.Review.ZLogInformation(
            $"review chat '{id}' of '{filePath}' is no longer active; opening a new one for session '{ownerSessionId}'");
        return null;
    }

    /// <summary>
    /// Opens the file's review chat and records the mapping. A session that cannot be created - no runtime for the owner, a
    /// closing window - answers null, and the send falls back to the owner session rather than losing the comment.
    /// </summary>
    private async Task<string?> CreateReviewFileSessionAsync(string ownerSessionId, string workspace, string filePath, CancellationToken ct)
    {
        SessionRuntime? runtime;
        try
        {
            runtime = await RuntimeOfAsync(ownerSessionId).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Review.ZLogWarning($"review chat of '{filePath}' not opened: {exception.Message}");
            return null;
        }

        if (runtime is null)
        {
            return null;
        }

        var definition = ReviewChatDefinition(ReviewChatModel());

        string? created;
        try
        {
            var start = await runtime.StartReviewChatAsync(
                definition,
                ReviewChatPrompt(filePath),
                TitleOf(filePath),
                ct).ConfigureAwait(true);
            created = start.SessionId;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or IOException)
        {
            AppLogs.Review.ZLogWarning($"review chat of '{filePath}' not opened: {exception.Message}");
            return null;
        }

        if (string.IsNullOrWhiteSpace(created))
        {
            return null;
        }

        if (!await OpenChatAsync(created, filePath, ct).ConfigureAwait(true))
        {
            // The chat exists but the window cannot hold it (the root is no longer active, the window is closing). The comments
            // fall back to the owner session, so this is a warning and not a failed send.
            AppLogs.Review.ZLogWarning($"review chat '{created}' of '{filePath}' could not be opened; comments go to the owner session");
        }

        try
        {
            await reviews.SetFileSessionAsync(workspace, ownerSessionId, filePath, created, CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The chat exists, so the comments go there for this round; the mapping is what a later round needs. Losing it means
            // one more conversation next time, which the log names.
            AppLogs.Review.ZLogWarning($"review chat '{created}' of '{filePath}' not recorded: {exception.Message}");
        }

        return created;
    }

    /// <summary>
    /// Opens a file's review chat as a live tab, which is what makes it able to take a message: the send goes through the
    /// window's own sessions, and a session no tab holds cannot receive one. False when the window cannot hold it (the chat's
    /// root is no longer active, its tab is read-only, the window is closing) - the caller then treats the chat as lost and
    /// opens a new one, so a stored mapping never outlives the conversation it points at.
    /// </summary>
    private async Task<bool> OpenChatAsync(string chatSessionId, string filePath, CancellationToken ct)
    {
        try
        {
            await OpenAgentSessionByIdAsync(chatSessionId, activate: false, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or IOException)
        {
            AppLogs.Review.ZLogWarning($"review chat '{chatSessionId}' of '{filePath}' could not be opened: {exception.Message}");
            return false;
        }

        return sessions.TryGetValue(chatSessionId, out var tab) && !tab.IsReadOnlyView;
    }

    /// <summary>
    /// The kind a file's review chat runs as. It is not in the agent catalogue, because it is not a kind the user picks: the
    /// window names it when it opens the chat, and <see cref="MainWindowViewModel.ResolveAgentKind"/> names it again when the
    /// chat's tab is reopened. Without that second half a reopened chat would run the default kind - a Worker, with `run_code`,
    /// the web tools and the write tools a review chat deliberately does not hold.
    /// </summary>
    internal static AgentDefinition ReviewChatDefinition(ModelSettings model) => new(
        ReviewChatKind,
        "Answers review comments about one file.",
        """
        You answer the review comments about one file of this workspace. You are given the comments a person or a reviewer
        left on it, with what each one asks for.

        Judge every comment before you change anything: act on the ones that are right, say why when one is wrong, and ask
        when you cannot tell. Change only what the comments are about - the rest of the workspace is not your business, and
        you do not commit, ship or finish checklist steps.
        """,
        model,
        ReviewChatTools)
    {
        // No `todo`, `ask_user`, `set_title` or `git_commit`: a comment thread about one file changes what the comment reported
        // and finishes no checklist step.
        HoldsUserSessionTools = false,
    };

    /// <summary>The model a review chat runs on: the same one the tab on screen runs, so it costs what the workspace costs.</summary>
    private ModelSettings ReviewChatModel()
    {
        return activeSession?.Composer.SelectedModel ?? Forge.Core.Prompts.BuiltInAgents.Worker.Model;
    }

    /// <summary>The file's name, which is what a review chat's session row is labelled with.</summary>
    private static string TitleOf(string filePath) =>
        System.IO.Path.GetFileName(filePath) is { Length: > 0 } name ? "Review: " + name : "Review";

    /// <summary>
    /// What the chat's first turn is: which file it is about and that it answers the comments arriving after it. The comments
    /// themselves are sent as later messages, so a chat that was opened once keeps the conversation when another round of
    /// comments arrives.
    /// </summary>
    private static ChatMessage ReviewChatPrompt(string filePath) =>
        ChatMessage.User("You are the review chat of " + filePath + ": the review comments about this file are sent to you, one round at a time.");

    /// <summary>The worktree a session's review comments belong to, read from the row the store holds; null when it has none.</summary>
    private string? OwnerWorkspaceOf(string sessionId) =>
        ActiveReviewOwner() is { } owner && string.Equals(owner.SessionId, sessionId, StringComparison.Ordinal)
            ? owner.WorkspacePath
            : null;
}
