namespace Forge.App.Localization;

/// <summary>
/// What a panel writes to the agent when it hands it work. Model-facing English, never translated: the message becomes a turn
/// of the session and is read by the model, so it follows the language every tool description and refusal uses.
/// </summary>
internal static class TodoPrompts
{
    /// <summary>
    /// The message the TODO panel sends when the user queued an item while the agent had nothing to do. It names the item's id
    /// so the agent's <c>todo_list</c>/<c>todo_promote</c> calls find it, and says how the item is taken on: a loose item has
    /// to be promoted first.
    /// </summary>
    public static string WorkItemPrompt(string title, string id) =>
        $"The user queued a todo item: \"{title}\" (id `{id}`).\n"
        + "Read the plan with `todo_list`, then promote this item with `todo_promote` (if loose) and add its steps with `todo_add` (via `run_code` when active); complete the work and mark each step `done` with `todo_update` including its summary and verification.";
}
