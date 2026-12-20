namespace Forge.Abstractions;

/// <summary>
/// Who named a session's title (<c>sessions.title_source</c>). NULL means the title is still replaceable - the creation
/// default, or a placeholder carried over from a build before generated titles (see
/// <see cref="ISessionCatalog.TryTitleAsync"/>). A generated title (<see cref="Agent"/>) and a person's rename
/// (<see cref="User"/>) are settled and never replaced by a later generation.
/// </summary>
public static class SessionTitleSource
{
    /// <summary>A title generated for the session from its first user message by the summary model.</summary>
    public const string Agent = "agent";

    /// <summary>A name a person typed in the rename dialog, or one a host deliberately pinned.</summary>
    public const string User = "user";
}
