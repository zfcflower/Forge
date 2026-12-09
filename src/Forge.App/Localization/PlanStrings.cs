using Forge.Core.Tools;

namespace Forge.App.Localization;

internal static partial class PlanStrings
{
    /// <summary>"{0}/{1} done" of the whole plan.</summary>
    public static LocText Progress(long done, long total) => PlanProgressText(TextFormat.Number(done), TextFormat.Number(total));

    /// <summary>"1 version" / "{0} versions".</summary>
    public static LocText RevisionCount(long count) => PlanRevisionsCountText(count);

    /// <summary>
    /// The message the panel hands to the agent for one step: the step's id and group so the agent can find it in the
    /// checklist, plus the reminder that finishing the step means marking it done with its summary and verification.
    /// The step's own text is data, never translated.
    /// </summary>
    public static string HandoffPrompt(string title, string id, string? groupTitle, string? note)
    {
        var text = $"Finish step \"{title}\" (todo id {id}";
        text += groupTitle is { Length: > 0 } ? $", group \"{groupTitle}\"): " : "): ";
        text += "do the work it describes, then mark it done with the todo tool and record its summary and verification.";
        if (note is { Length: > 0 })
        {
            text += $" The step's note: {note}";
        }

        return text;
    }

    /// <summary>What the agent reads when the user approves the plan: model-facing English, never translated.</summary>
    public const string ApprovedPrompt =
        "The user approved the plan: the plan summary and its steps exactly as they are now. Continue with the plan.";

    /// <summary>What the agent reads when the user revokes the approval.</summary>
    public const string RevokedPrompt =
        "The user revoked the approval of the plan. Do not start or finish another step until the plan is approved again; wait for the user's next message.";

    /// <summary>What the agent reads when the user sends the plan back: the reason is the user's own words.</summary>
    public static string RejectedPrompt(string reason) =>
        $"The user sent the plan back and removed its approval. Their reason: {reason}\n"
        + "Revise the plan summary and steps accordingly (todo update with plan_summary, add and remove), then tell the user the plan awaits approval and end your turn.";

    /// <summary>
    /// "Review: approved" or "Review: changes requested · 2 rounds of changes so far" for a step row, plus how many blocking
    /// findings the step still has: "Review: approved · 2 open findings". A step nobody reviewed but a reviewer commented on
    /// reads "Review: not reviewed · 2 open findings" rather than showing the findings alone - the count is about the review,
    /// so it comes after the review's own word. Empty while there is neither a verdict nor an open finding.
    /// </summary>
    public static string ReviewLine(ReviewVerdict? verdict, int rounds, int open = 0)
    {
        if (verdict is not { } value)
        {
            return open > 0 ? PlanReviewPlain(PlanReviewUnreviewed) + OpenFindings(open) : string.Empty;
        }

        var label = value switch
        {
            ReviewVerdict.Approve => PlanReviewApprove,
            ReviewVerdict.RequestChanges => PlanReviewRequestChanges,
            _ => PlanReviewUnstructured,
        };
        var line = rounds > 0 ? PlanReviewRounds(rounds, label) : PlanReviewPlain(label);
        return open > 0 ? line + OpenFindings(open) : line;
    }

    /// <summary>" · 2 open findings", the tail a step's review line carries while comments still hold the step back.</summary>
    private static string OpenFindings(int open) => " · " + PlanReviewOpen(open);
}