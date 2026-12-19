using Forge.Abstractions;

namespace Forge.App.ViewModels;

/// <summary>What an open tab has to do to show the row the store holds for it.</summary>
internal enum SessionRoleAction
{
    /// <summary>The view already matches the row's read-only state.</summary>
    Keep,

    /// <summary>The row left Active: the tab keeps its view as the read-only history view it now is.</summary>
    ReadOnly,

    /// <summary>The row became Active again: the tab is given a live view.</summary>
    Rebuild,
}

/// <summary>A tab's state against its stored row. Every session row is an independent main session now.</summary>
internal static class SessionRoleRules
{
    public static SessionRoleAction ActionFor(SessionInfo row, bool viewIsReadOnly)
    {
        ArgumentNullException.ThrowIfNull(row);
        var rowIsReadOnly = row.Status != SessionStatus.Active;
        if (viewIsReadOnly)
        {
            return rowIsReadOnly ? SessionRoleAction.Keep : SessionRoleAction.Rebuild;
        }

        return rowIsReadOnly ? SessionRoleAction.ReadOnly : SessionRoleAction.Keep;
    }
}
