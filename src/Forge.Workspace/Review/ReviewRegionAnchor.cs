namespace Forge.Workspace;

/// <summary>What a <see cref="ReviewRegionAnchor"/> points at, and therefore which geometry it carries.</summary>
public enum ReviewRegionKind
{
    /// <summary>A rectangle drawn on an image: fractions of the rendered picture.</summary>
    Image = 0,

    /// <summary>A block of a CSV/TSV table: zero-based row and column indexes.</summary>
    Table = 1,

    /// <summary>One cell of a notebook: the zero-based index of the cell in the file.</summary>
    Notebook = 2,
}

/// <summary>
/// A comment on a part of a file that has no lines: a rectangle of an image, a block of a table, a cell of a notebook. It
/// carries the geometry and the hash of the bytes it was drawn on, and nothing else - there is no re-anchoring, because a
/// picture's pixels and a table's cells move for reasons a hash cannot describe. When the file's bytes change the comment is
/// <see cref="IsOutdatedAgainst"/>: a person reopening it sees the region it was about and knows the file moved on.
/// </summary>
/// <param name="Kind">What the geometry means.</param>
/// <param name="Left">Images only: the region's left edge, 0..1 of the rendered width.</param>
/// <param name="Top">Images only: the region's top edge, 0..1 of the rendered height.</param>
/// <param name="Width">Images only: the region's width, 0..1, always positive.</param>
/// <param name="Height">Images only: the region's height, 0..1, always positive.</param>
/// <param name="FirstRow">Tables and notebooks: the first row (a table's block) or the cell index (a notebook).</param>
/// <param name="LastRow">Tables: the last row of the block, never before <paramref name="FirstRow"/>.</param>
/// <param name="FirstColumn">Tables only: the first column of the block, zero-based.</param>
/// <param name="LastColumn">Tables only: the last column of the block, never before <paramref name="FirstColumn"/>.</param>
/// <param name="ContentHash">The hash of the file's bytes when the comment was written.</param>
public sealed record ReviewRegionAnchor(
    ReviewRegionKind Kind,
    double Left,
    double Top,
    double Width,
    double Height,
    int FirstRow,
    int LastRow,
    int FirstColumn,
    int LastColumn,
    string ContentHash)
{
    /// <summary>A rectangle of an image, in fractions of the rendered picture; both extents must be positive and inside it.</summary>
    public static ReviewRegionAnchor Image(double left, double top, double width, double height, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (!IsFraction(left) || !IsFraction(top) || !(width > 0) || !(height > 0)
            || left + width > 1.0001 || top + height > 1.0001)
        {
            throw new ArgumentOutOfRangeException(
                nameof(left),
                "An image region is four fractions of the rendered picture: left and top in [0,1], a positive width and height, and the region fits inside it.");
        }

        return new ReviewRegionAnchor(ReviewRegionKind.Image, left, top, width, height, 0, 0, 0, 0, contentHash);
    }

    /// <summary>A block of a table: zero-based row and column indexes, inclusive on both ends.</summary>
    public static ReviewRegionAnchor Table(int firstRow, int lastRow, int firstColumn, int lastColumn, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfLessThan(lastRow, firstRow);
        ArgumentOutOfRangeException.ThrowIfNegative(firstColumn);
        ArgumentOutOfRangeException.ThrowIfLessThan(lastColumn, firstColumn);
        return new ReviewRegionAnchor(ReviewRegionKind.Table, 0, 0, 0, 0, firstRow, lastRow, firstColumn, lastColumn, contentHash);
    }

    /// <summary>One cell of a notebook, by its zero-based index in the file.</summary>
    public static ReviewRegionAnchor Notebook(int cell, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentOutOfRangeException.ThrowIfNegative(cell);
        return new ReviewRegionAnchor(ReviewRegionKind.Notebook, 0, 0, 0, 0, cell, cell, 0, 0, contentHash);
    }

    /// <summary>Whether the file this region was drawn on is no longer the file on disk.</summary>
    public bool IsOutdatedAgainst(string? currentHash) =>
        string.IsNullOrWhiteSpace(currentHash) || !string.Equals(ContentHash, currentHash, StringComparison.Ordinal);

    /// <summary>
    /// The one line that says where the comment points, for a panel row and for the message the agent reads: "an image region
    /// 12–40% × …", "a table block rows 2–4, columns 1–3", "notebook cell 7". Never throws - a region read back from an older
    /// row may carry zeroes, and the text then says what it can.
    /// </summary>
    public string Describe() => Kind switch
    {
        ReviewRegionKind.Image => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"image region {Percent(Left)}-{Percent(Left + Width)}, {Percent(Top)}-{Percent(Top + Height)}"),
        ReviewRegionKind.Table => FirstRow == LastRow && FirstColumn == LastColumn
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"table cell row {FirstRow}, column {FirstColumn}")
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"table block rows {FirstRow}-{LastRow}, columns {FirstColumn}-{LastColumn}"),
        ReviewRegionKind.Notebook => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"notebook cell {FirstRow}"),
        _ => "a region of this file",
    };

    private static string Percent(double value) =>
        ((int)Math.Round(value * 100, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static bool IsFraction(double value) => value is >= 0 and <= 1;
}
