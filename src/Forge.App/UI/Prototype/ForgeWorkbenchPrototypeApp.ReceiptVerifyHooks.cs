using Forge.Abstractions;
using Forge.App.UI.Controls;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    /// <summary>Hands one receipt to the window the way the messenger does, so a verify can deliver it to a session.</summary>
    internal Task<bool> DeliverReceiptForTestAsync(string sessionId, ChatMessage message) =>
        DeliverReceiptAsync(sessionId, message, null);

    /// <summary>
    /// The last round a session's parked view shows, as <c>opening kind|opening title|divider line</c>: the opening row
    /// is the receipt's notice (the line naming the background agent or job that started the round) and the divider is
    /// the round-end usage row.
    /// </summary>
    internal string ParkedRoundProbeForTest(string sessionId)
    {
        if (!EnterParkedSessionView(sessionId))
        {
            return "none||";
        }

        try
        {
            return LastRoundOpeningAndDivider();
        }
        finally
        {
            ExitParkedSessionView();
        }
    }

    private string LastRoundOpeningAndDivider()
    {
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (_transcriptItems[i].Kind != ForgeTranscriptRowKind.TurnMeta)
            {
                continue;
            }

            var opening = i > 0 ? _transcriptItems[i - 1] : null;
            var divider = string.Empty;
            for (var j = _transcriptItems.Count - 1; j > i; j--)
            {
                var row = _transcriptItems[j];
                if (row.Kind == ForgeTranscriptRowKind.SystemDivider)
                {
                    divider = row.DividerLine;
                    break;
                }
            }

            return (opening?.Kind.ToString() ?? "none") + "|" +
                   (opening?.NoticeTitle ?? string.Empty) + "|" + divider;
        }

        return "none||";
    }
}
