using System.Buffers;
using System.Globalization;
using System.Text;

namespace Forge.App.ViewModels.Preview;

/// <summary>What one parse produced: the rows kept (up to the limit) and how many more the file held.</summary>
internal readonly record struct TablePreviewParse(int TotalRows, IReadOnlyList<IReadOnlyList<string>> Rows, int SkippedRows);

/// <summary>
/// A real RFC 4180 reader for table previews: quoted fields, doubled quotes, CRLF and LF line endings, embedded
/// newlines inside quotes, and ragged rows padded to the widest row. TSV is tab-separated without quoting. The parser
/// stores at most <c>maxRows</c> rows, keeps streaming to count the rest (without building their strings), and reports
/// them as skipped. A kept field holds at most <see cref="MaxFieldChars"/> characters and a kept row at most
/// <see cref="MaxColumns"/> fields — safety bounds, not display ones: a binary file named <c>.csv</c> or a one-line dump
/// must not become a multi-gigabyte string. The stream is cancellable throughout. Runs off the UI thread; pure logic
/// over a <see cref="TextReader"/>, so a caller can feed it strings.
/// </summary>
internal static class TablePreviewReader
{
    /// <summary>Characters kept from one field; the rest of the field is read and dropped.</summary>
    internal const int MaxFieldChars = 4096;

    /// <summary>Fields kept from one row; further fields are read and dropped.</summary>
    internal const int MaxColumns = 1024;

    /// <summary>How many characters are read between two cancellation checks.</summary>
    private const int CancellationStride = 64 * 1024;

    private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");
    private static readonly SearchValues<char> TsvSpecialChars = SearchValues.Create("\t\r\n");

    public static TablePreviewParse Parse(TextReader reader, int maxRows, char separator, CancellationToken ct = default)
    {
        var rows = new List<IReadOnlyList<string>>(Math.Min(Math.Max(maxRows, 1), 256));
        var row = new List<string>(8);
        var field = new StringBuilder();
        var skipped = 0;
        var rowCount = 0;
        var inQuotes = false;
        var afterQuote = false;
        var sawAny = false;
        var pendingCr = false;
        var quoting = separator == ',';
        var fieldsInRow = 0;
        var specialChars = quoting
            ? (separator == ',' ? CsvSpecialChars : SearchValues.Create([separator, '"', '\r', '\n']))
            : (separator == '\t' ? TsvSpecialChars : SearchValues.Create([separator, '\r', '\n']));

        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var span = buffer.AsSpan(0, read);
                var i = 0;
                while (i < read)
                {
                    if (pendingCr)
                    {
                        pendingCr = false;
                        if (span[i] == '\n')
                        {
                            i++;
                            continue;
                        }
                    }

                    if (inQuotes)
                    {
                        var nextQuote = span[i..].IndexOf('"');
                        if (nextQuote < 0)
                        {
                            KeepSpan(span[i..]);
                            sawAny = true;
                            break;
                        }

                        if (nextQuote > 0)
                        {
                            KeepSpan(span.Slice(i, nextQuote));
                            sawAny = true;
                            i += nextQuote;
                        }

                        inQuotes = false;
                        afterQuote = true;
                        sawAny = true;
                        i++;
                        continue;
                    }

                    if (afterQuote)
                    {
                        var c = span[i++];
                        afterQuote = false;
                        if (c == '"')
                        {
                            // A doubled quote: one literal quote, and the field is still quoted.
                            Keep('"');
                            inQuotes = true;
                        }
                        else if (c == separator)
                        {
                            // The field ended and the next starts fresh, so a quote right after the separator opens it.
                            EndField();
                        }
                        else if (c is '\r' or '\n')
                        {
                            // The row ended and nothing of the next one was seen, so a trailing newline adds no row.
                            EndField();
                            EndRow();
                            pendingCr = c == '\r';
                        }
                        else
                        {
                            // A quote followed by other characters: liberal fallback, keep the character.
                            Keep(c);
                        }

                        continue;
                    }

                    if (rowCount >= maxRows)
                    {
                        var nextSkip = span[i..].IndexOfAny(specialChars);
                        if (nextSkip < 0)
                        {
                            sawAny = true;
                            break;
                        }

                        if (nextSkip > 0)
                        {
                            sawAny = true;
                            i += nextSkip;
                        }

                        var skipSpecial = span[i++];
                        if (quoting && skipSpecial == '"' && !sawAny)
                        {
                            inQuotes = true;
                            sawAny = true;
                        }
                        else if (skipSpecial == separator)
                        {
                            fieldsInRow++;
                            sawAny = false;
                        }
                        else if (skipSpecial is '\r' or '\n')
                        {
                            EndRow();
                            sawAny = false;
                            pendingCr = skipSpecial == '\r';
                        }
                        else
                        {
                            sawAny = true;
                        }

                        continue;
                    }

                    var nextSpecial = span[i..].IndexOfAny(specialChars);
                    if (nextSpecial < 0)
                    {
                        KeepSpan(span[i..]);
                        sawAny = true;
                        break;
                    }

                    if (nextSpecial > 0 && nextSpecial <= MaxFieldChars && field.Length == 0 && !sawAny && i + nextSpecial < read)
                    {
                        var delim = span[i + nextSpecial];
                        if (delim == separator || delim is '\r' or '\n')
                        {
                            if (row.Count < MaxColumns)
                            {
                                row.Add(span.Slice(i, nextSpecial).ToString());
                            }

                            fieldsInRow++;
                            i += nextSpecial + 1;
                            if (delim != separator)
                            {
                                EndRow();
                                pendingCr = delim == '\r';
                            }

                            continue;
                        }
                    }

                    if (nextSpecial > 0)
                    {
                        KeepSpan(span.Slice(i, nextSpecial));
                        sawAny = true;
                        i += nextSpecial;
                    }

                    var special = span[i++];
                    if (quoting && special == '"' && !sawAny)
                    {
                        inQuotes = true;
                        sawAny = true;
                    }
                    else if (special == separator)
                    {
                        EndField();
                    }
                    else if (special is '\r' or '\n')
                    {
                        EndField();
                        EndRow();
                        pendingCr = special == '\r';
                    }
                    else
                    {
                        Keep(special);
                        sawAny = true;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }

        // A trailing CR already ended its row; a pending field completes a final row without a line break.
        if (sawAny || fieldsInRow > 0)
        {
            EndField();
            EndRow();
        }

        var width = 0;
        foreach (var parsed in rows)
        {
            width = Math.Max(width, parsed.Count);
        }

        if (width > 0)
        {
            for (var r = 0; r < rows.Count; r++)
            {
                if (rows[r].Count == width)
                {
                    continue;
                }

                var padded = new string[width];
                for (var c = 0; c < width; c++)
                {
                    padded[c] = c < rows[r].Count ? rows[r][c] : string.Empty;
                }

                rows[r] = padded;
            }
        }

        return new TablePreviewParse(rowCount, rows, skipped);

        void KeepSpan(ReadOnlySpan<char> text)
        {
            if (rowCount >= maxRows || row.Count >= MaxColumns || text.IsEmpty)
            {
                return;
            }

            var remaining = MaxFieldChars - field.Length;
            if (remaining > 0)
            {
                var take = Math.Min(remaining, text.Length);
                field.Append(text[..take]);
                if (take < text.Length && field.Length == MaxFieldChars && char.IsLowSurrogate(text[take]) && char.IsHighSurrogate(field[^1]))
                {
                    field.Append(text[take]);
                }
            }
            else if (field.Length == MaxFieldChars && char.IsLowSurrogate(text[0]) && char.IsHighSurrogate(field[^1]))
            {
                field.Append(text[0]);
            }
        }

        // Only a row that is kept builds strings; a skipped row is parsed for its boundaries and counted.
        void Keep(char c)
        {
            if (rowCount >= maxRows || row.Count >= MaxColumns)
            {
                return;
            }

            // The cap never splits a surrogate pair: the low half of a pair whose high half made it in is kept too.
            if (field.Length < MaxFieldChars || (field.Length == MaxFieldChars && char.IsLowSurrogate(c) && char.IsHighSurrogate(field[^1])))
            {
                field.Append(c);
            }
        }

        void EndField()
        {
            if (rowCount < maxRows && row.Count < MaxColumns)
            {
                row.Add(field.ToString());
            }

            fieldsInRow++;
            field.Clear();
            sawAny = false;
        }

        void EndRow()
        {
            if (rowCount < maxRows)
            {
                // An empty line is one record with a single empty field; a trailing newline adds none.
                if (row.Count == 0)
                {
                    row.Add(string.Empty);
                }

                rows.Add(row.ToArray());
            }
            else
            {
                skipped++;
            }

            rowCount++;
            fieldsInRow = 0;
            row.Clear();
            if ((rowCount & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    /// The header heuristic: the first row is a header when one of its cells is text while the cell below it is a
    /// number (a named column over data). A file of all numbers, all text or a single row has no header.
    /// </summary>
    public static bool HasHeaderRow(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count < 2)
        {
            return false;
        }

        var header = rows[0];
        var data = rows[1];
        for (var column = 0; column < Math.Min(header.Count, data.Count); column++)
        {
            if (!IsNumber(header[column]) && IsNumber(data[column]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Display width in monospace columns: wide East Asian characters count two, everything else one.</summary>
    public static int DisplayWidth(string text)
    {
        if (System.Text.Ascii.IsValid(text))
        {
            return text.Length;
        }

        var width = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            width += IsWide(rune.Value) ? 2 : 1;
        }

        return width;
    }

    private static bool IsNumber(string cell) =>
        cell.Length > 0 && double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    /// <summary>East Asian wide and fullwidth code points (and the common emoji blocks), which take two monospace columns.</summary>
    private static bool IsWide(int codePoint) =>
        codePoint is
            >= 0x1100 and <= 0x115F or
            >= 0x2E80 and <= 0x303E or
            >= 0x3041 and <= 0x33FF or
            >= 0x3400 and <= 0x4DBF or
            >= 0x4E00 and <= 0x9FFF or
            >= 0xA000 and <= 0xA4CF or
            >= 0xAC00 and <= 0xD7A3 or
            >= 0xF900 and <= 0xFAFF or
            >= 0xFE10 and <= 0xFE19 or
            >= 0xFE30 and <= 0xFE4F or
            >= 0xFF00 and <= 0xFF60 or
            >= 0xFFE0 and <= 0xFFE6 or
            >= 0x1F300 and <= 0x1F64F or
            >= 0x1F900 and <= 0x1F9FF or
            >= 0x20000 and <= 0x2FFFD or
            >= 0x30000 and <= 0x3FFFD;
}
