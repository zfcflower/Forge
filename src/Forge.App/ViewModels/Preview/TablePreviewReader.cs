using System.Buffers;
using System.Globalization;
using System.Text;

namespace Forge.App.ViewModels.Preview;

/// <summary>Compact rectangular cell table backed by one string and a flat end-offset array.</summary>
internal sealed class TablePreviewGrid
{
    public static readonly TablePreviewGrid Empty = new(string.Empty, [], 0, 0);

    private readonly string text;
    private readonly int[] cellEnds;

    internal TablePreviewGrid(string text, int[] cellEnds, int rowCount, int columnCount)
    {
        this.text = text;
        this.cellEnds = cellEnds;
        RowCount = rowCount;
        ColumnCount = columnCount;
    }

    public int RowCount { get; }

    public int ColumnCount { get; }

    public ReadOnlySpan<char> GetCellSpan(int row, int column)
    {
        if ((uint)row >= (uint)RowCount || (uint)column >= (uint)ColumnCount)
        {
            return [];
        }

        var idx = (row * ColumnCount) + column;
        var start = idx == 0 ? 0 : cellEnds[idx - 1];
        return text.AsSpan(start, cellEnds[idx] - start);
    }

    public string GetCellText(int row, int column)
    {
        if ((uint)row >= (uint)RowCount || (uint)column >= (uint)ColumnCount)
        {
            return string.Empty;
        }

        var idx = (row * ColumnCount) + column;
        var start = idx == 0 ? 0 : cellEnds[idx - 1];
        var end = cellEnds[idx];
        return end == start ? string.Empty : text.Substring(start, end - start);
    }
}

/// <summary>What one parse produced: the rows kept (up to the limit) and how many more the file held.</summary>
internal readonly record struct TablePreviewParse(int TotalRows, TablePreviewGrid Grid, int SkippedRows);

/// <summary>
/// A real RFC 4180 reader for table previews: quoted fields, doubled quotes, CRLF and LF line endings, embedded
/// newlines inside quotes, and ragged rows padded to the widest row. TSV is tab-separated without quoting. The parser
/// stores at most <c>maxRows</c> rows in a single packed <see cref="TablePreviewGrid"/>, keeps streaming to count the rest
/// (without building their strings), and reports them as skipped. A kept field holds at most <see cref="MaxFieldChars"/>
/// characters and a kept row at most <see cref="MaxColumns"/> fields — safety bounds, not display ones: a binary file named
/// <c>.csv</c> or a one-line dump must not become a multi-gigabyte string. The stream is cancellable throughout. Runs off
/// the UI thread; pure logic over a <see cref="TextReader"/>, so a caller can feed it strings.
/// </summary>
internal static class TablePreviewReader
{
    /// <summary>Characters kept from one field; the rest of the field is read and dropped.</summary>
    internal const int MaxFieldChars = 4096;

    /// <summary>Fields kept from one row; further fields are read and dropped.</summary>
    internal const int MaxColumns = 1024;

    private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");
    private static readonly SearchValues<char> TsvSpecialChars = SearchValues.Create("\t\r\n");

    public static TablePreviewParse Parse(TextReader reader, int maxRows, char separator, CancellationToken ct = default)
    {
        var initialRows = Math.Min(Math.Max(maxRows, 1), 256);
        var rawEnds = new List<int>(initialRows * 8);
        var rowLengths = new List<int>(initialRows);
        var skipped = 0;
        var rowCount = 0;
        var inQuotes = false;
        var afterQuote = false;
        var sawAny = false;
        var pendingCr = false;
        var quoting = separator == ',';
        var fieldsInRow = 0;
        var colsInRow = 0;
        var maxWidth = 0;
        var ragged = false;
        var fieldChars = 0;
        var textLength = 0;
        var specialChars = quoting
            ? (separator == ',' ? CsvSpecialChars : SearchValues.Create([separator, '"', '\r', '\n']))
            : (separator == '\t' ? TsvSpecialChars : SearchValues.Create([separator, '\r', '\n']));

        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        var charBuf = ArrayPool<char>.Shared.Rent(16 * 1024);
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

                    if (nextSpecial > 0 && nextSpecial <= MaxFieldChars && fieldChars == 0 && !sawAny && i + nextSpecial < read)
                    {
                        var delim = span[i + nextSpecial];
                        if (delim == separator || delim is '\r' or '\n')
                        {
                            if (colsInRow < MaxColumns)
                            {
                                AppendRaw(span.Slice(i, nextSpecial));
                                rawEnds.Add(textLength);
                                colsInRow++;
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

            // A trailing CR already ended its row; a pending field completes a final row without a line break.
            if (sawAny || fieldsInRow > 0)
            {
                EndField();
                EndRow();
            }

            if (rowLengths.Count == 0 || maxWidth == 0)
            {
                return new TablePreviewParse(rowCount, TablePreviewGrid.Empty, skipped);
            }

            var packedText = textLength == 0 ? string.Empty : new string(charBuf, 0, textLength);
            int[] cellEnds;
            if (!ragged)
            {
                cellEnds = rawEnds.ToArray();
            }
            else
            {
                cellEnds = new int[rowLengths.Count * maxWidth];
                var src = 0;
                for (var r = 0; r < rowLengths.Count; r++)
                {
                    var len = rowLengths[r];
                    var dst = r * maxWidth;
                    for (var c = 0; c < len; c++)
                    {
                        cellEnds[dst + c] = rawEnds[src + c];
                    }

                    var rowEnd = len > 0 ? rawEnds[src + len - 1] : (r > 0 ? cellEnds[dst - 1] : 0);
                    for (var c = len; c < maxWidth; c++)
                    {
                        cellEnds[dst + c] = rowEnd;
                    }

                    src += len;
                }
            }

            return new TablePreviewParse(rowCount, new TablePreviewGrid(packedText, cellEnds, rowLengths.Count, maxWidth), skipped);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(charBuf);
            ArrayPool<char>.Shared.Return(buffer);
        }

        void EnsureCharCapacity(int extra)
        {
            var needed = textLength + extra;
            if (needed <= charBuf.Length)
            {
                return;
            }

            var grown = ArrayPool<char>.Shared.Rent(Math.Max(charBuf.Length * 2, needed));
            charBuf.AsSpan(0, textLength).CopyTo(grown);
            ArrayPool<char>.Shared.Return(charBuf);
            charBuf = grown;
        }

        void AppendRaw(ReadOnlySpan<char> text)
        {
            EnsureCharCapacity(text.Length);
            text.CopyTo(charBuf.AsSpan(textLength));
            textLength += text.Length;
        }

        void KeepSpan(ReadOnlySpan<char> text)
        {
            if (rowCount >= maxRows || colsInRow >= MaxColumns || text.IsEmpty)
            {
                return;
            }

            var remaining = MaxFieldChars - fieldChars;
            if (remaining > 0)
            {
                var take = Math.Min(remaining, text.Length);
                var addLowSurrogate = take < text.Length
                    && fieldChars + take == MaxFieldChars
                    && char.IsLowSurrogate(text[take])
                    && char.IsHighSurrogate(text[take - 1]);
                var copyLen = addLowSurrogate ? take + 1 : take;
                AppendRaw(text[..copyLen]);
                fieldChars += copyLen;
            }
            else if (fieldChars == MaxFieldChars
                && char.IsLowSurrogate(text[0])
                && textLength > 0
                && char.IsHighSurrogate(charBuf[textLength - 1]))
            {
                EnsureCharCapacity(1);
                charBuf[textLength++] = text[0];
                fieldChars++;
            }
        }

        // Only a row that is kept writes characters; a skipped row is parsed for its boundaries and counted.
        void Keep(char c)
        {
            if (rowCount >= maxRows || colsInRow >= MaxColumns)
            {
                return;
            }

            // The cap never splits a surrogate pair: the low half of a pair whose high half made it in is kept too.
            if (fieldChars < MaxFieldChars
                || (fieldChars == MaxFieldChars && char.IsLowSurrogate(c) && textLength > 0 && char.IsHighSurrogate(charBuf[textLength - 1])))
            {
                EnsureCharCapacity(1);
                charBuf[textLength++] = c;
                fieldChars++;
            }
        }

        void EndField()
        {
            if (rowCount < maxRows && colsInRow < MaxColumns)
            {
                rawEnds.Add(textLength);
                colsInRow++;
            }

            fieldsInRow++;
            fieldChars = 0;
            sawAny = false;
        }

        void EndRow()
        {
            if (rowCount < maxRows)
            {
                // An empty line is one record with a single empty field; a trailing newline adds none.
                if (colsInRow == 0)
                {
                    rawEnds.Add(textLength);
                    colsInRow = 1;
                }

                if (rowLengths.Count > 0 && colsInRow != maxWidth)
                {
                    ragged = true;
                }

                if (colsInRow > maxWidth)
                {
                    maxWidth = colsInRow;
                }

                rowLengths.Add(colsInRow);
            }
            else
            {
                skipped++;
            }

            rowCount++;
            fieldsInRow = 0;
            colsInRow = 0;
            fieldChars = 0;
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
    public static bool HasHeaderRow(TablePreviewGrid grid)
    {
        if (grid.RowCount < 2)
        {
            return false;
        }

        for (var column = 0; column < grid.ColumnCount; column++)
        {
            if (!IsNumber(grid.GetCellSpan(0, column)) && IsNumber(grid.GetCellSpan(1, column)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Display width in monospace columns: wide East Asian characters count two, everything else one.</summary>
    public static int DisplayWidth(ReadOnlySpan<char> text)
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

    private static bool IsNumber(ReadOnlySpan<char> cell) =>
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
