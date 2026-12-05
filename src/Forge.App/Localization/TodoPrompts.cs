namespace Forge.App.Localization;

/// <summary>
/// What a panel writes to the agent when it hands it work. Model-facing English, never translated: the message becomes a turn
/// of the session and is read by the model, so it follows the language every tool description and refusal uses.
/// </summary>
internal static class TodoPrompts
{
    /// <summary>
    /// The message the TODO panel sends when the user queued an item while the agent had nothing to do. It names the item's id
    /// so the agent's <c>todo</c> call finds it, and says how the item is taken on: a loose item has to be promoted first.
    /// </summary>
    public static string WorkItemPrompt(string title, string id) =>
        $"The user added a todo item: \"{title}\" (todo id {id}).\n"
        + "Work on it now: read the checklist with the todo tool, take the item on (promote it first when it is a loose item "
        + "and lay out its steps), do the work, and mark each step done with its summary and verification.";
}
