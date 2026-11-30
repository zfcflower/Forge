#nullable enable
using System.Runtime.CompilerServices;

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

}