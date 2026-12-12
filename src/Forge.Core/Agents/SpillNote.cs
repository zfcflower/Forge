using System.Globalization;
using Forge.Abstractions;
using System.Text;

namespace Forge.Core.Agents;

/// <summary>
/// The one line a spilled tool result closes with: what was kept of what, where the whole text is, and the call that
/// continues it. Rendered and read back through this pair, because the transcript only ever holds the text - the app
/// offers the stored full output by parsing this line rather than by carrying a second copy of the same facts through a
/// new event field (a parse that fails only costs the button, while the model keeps the same text either way).
/// <para>Every number is the real one: a cut that does not say how much it cut, or how to get the rest, is the shape this
/// contract exists to rule out.</para>
/// </summary>
public static class SpillNote
{
    /// <summary>The fact marker's own opening, so render and parse cannot drift: <c>[--- truncated · kept </c>. It is this
    /// pair of first parts, not the bare word <c>truncated</c>, that names a spill receipt: a nested answer's own cut note
    /// inside a command's output opens with the same word, and only this full prefix tells the two apart.</summary>
    internal const string Prefix = HarnessMarkers.FactStart + "truncated" + HarnessMarkers.FactSeparator + "kept ";
    private const string ArtifactMarker = "full text: artifact '";
    private const string OfMarker = " of ";

    /// <summary>
    /// How many characters were dropped are reported in characters (the unit the spill threshold is set in), not in bytes:
    /// the same text is up to three times as many bytes in Chinese, and a model comparing two units is being misled.
    /// </summary>
    public static string Render(string artifactId, int keptHead, int keptTail, int totalChars, int totalLines, int nextOffset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactId);
        // The five parts go through the one renderer rather than being concatenated here: the marker's own brackets and
        // separators have a single spelling, and the content is folded to one line like any other fact's.
        return HarnessMarkers.FactJoin(
            "truncated",
            "kept " + Number(keptHead) + " + " + Number(keptTail) + OfMarker + Number(totalChars) + " characters",
            Number(totalLines) + " lines",
            ArtifactMarker + artifactId + "'",
            "next: " + NextCall(artifactId, nextOffset));
    }

    /// <summary>The call the note tells the model to send; printed verbatim so it can be copied instead of reasoned out.</summary>
    private static string NextCall(string artifactId, int offset) => string.Concat(
        "read_artifact {\"artifactId\":\"",
        artifactId,
        "\",\"offset\":",
        offset.ToString(CultureInfo.InvariantCulture),
        "}");

    /// <summary>Lines as the artifact reader counts them: a trailing newline does not open a further empty line.</summary>
    public static int LineCount(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return 0;
        }

        var breaks = 0;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                breaks++;
            }
        }

        return text[^1] == '\n' ? breaks : breaks + 1;
    }

    /// <summary>
    /// Reads the artifact id and the stored size back out of a result. The whole note has to match its own leading marker:
    /// tool output that merely quotes this shape stays ordinary text.
    /// </summary>
    public static bool TryParse(string? text, out string artifactId, out int storedChars)
    {
        artifactId = string.Empty;
        storedChars = 0;
        if (text is null || !text.Contains(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var artifact = text.IndexOf(ArtifactMarker, StringComparison.Ordinal);
        if (artifact < 0)
        {
            return false;
        }

        var start = artifact + ArtifactMarker.Length;
        var end = text.IndexOf('\'', start);
        if (end <= start)
        {
            return false;
        }

        var id = text[start..end];
        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        var sizeStart = text.IndexOf(OfMarker, text.IndexOf(Prefix, StringComparison.Ordinal), StringComparison.Ordinal);
        if (sizeStart < 0)
        {
            return false;
        }

        sizeStart += OfMarker.Length;
        var sizeEnd = sizeStart;
        while (sizeEnd < text.Length && (char.IsAsciiDigit(text[sizeEnd]) || text[sizeEnd] == ','))
        {
            sizeEnd++;
        }

        if (!int.TryParse(text[sizeStart..sizeEnd], NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out storedChars))
        {
            return false;
        }

        artifactId = id;
        return true;
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}