using System.Text;

namespace Forge.IO.Tools;

/// <summary>
/// Collapses the noise of a captured stream: a run of <see cref="MinRun"/> or more consecutive lines whose text differs
/// only in digits becomes its first line alone, and how many lines that removed is returned to the caller.
/// MSBuild's locked-file warning is exactly that shape — one line per retry, ten retries per file, a hundred in all — and
/// the model pays for every one of them.
/// <para>Nothing else is touched: lines that are not consecutive, runs shorter than five, and every non-numeric difference
/// stay verbatim. The count never enters the text: a fact standing between the command's own lines is what the prompt
/// teaches the model to read as that command's output, so the caller puts it on the stream's header line. The byte count
/// and truncation flag keep describing what the command actually wrote, so a folded stream still reports the real amount.</para>
/// </summary>
internal static class OutputFold
{
    /// <summary>The shortest run worth replacing with a count; below it the count costs more than the copies.</summary>
    internal const int MinRun = 5;

    /// <summary>
    /// The stream with long digit-only runs of lines folded, and how many lines that removed. Returns the input instance
    /// with a zero count when nothing was folded, which is every stream that is not a warning storm.
    /// </summary>
    public static (string Text, int Lines) Squeeze(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text.AsSpan().Count('\n') < MinRun - 1)
        {
            return (text, 0);
        }

        var lines = text.Split('\n');
        var builder = new StringBuilder(text.Length);
        var folded = 0;
        var first = true;
        var index = 0;
        while (index < lines.Length)
        {
            var run = 1;
            var shape = Shape(lines[index]);
            while (index + run < lines.Length && Shape(lines[index + run]) == shape)
            {
                run++;
            }

            if (!first)
            {
                builder.Append('\n');
            }

            first = false;
            builder.Append(lines[index]);
            if (run >= MinRun)
            {
                folded += run - 1;
            }
            else
            {
                for (var extra = 1; extra < run; extra++)
                {
                    builder.Append('\n').Append(lines[index + extra]);
                }
            }

            index += run;
        }

        return folded > 0 ? (builder.ToString(), folded) : (text, 0);
    }

    /// <summary>The line with every run of digits replaced by one <c>#</c>: two retry lines share a shape.</summary>
    private static string Shape(string line)
    {
        var builder = new StringBuilder(line.Length);
        var inDigits = false;
        foreach (var character in line)
        {
            if (char.IsAsciiDigit(character))
            {
                if (!inDigits)
                {
                    builder.Append('#');
                    inDigits = true;
                }

                continue;
            }

            inDigits = false;
            builder.Append(character);
        }

        return builder.ToString();
    }
}