using Forge.App.Localization;
using Forge.Workspace;

namespace Forge.App.ViewModels.Preview;

/// <summary>
/// A CSV/TSV table preview: the parsed rows (up to the configured limit), the header row when the heuristic found one,
/// and precomputed column widths (widest cell of the first <see cref="WidthSampleRows"/> rows, capped). The parse runs
/// off the UI thread; the view feeds the rows to a <c>TableView</c>, which lays out the columns and virtualizes the rows.
/// </summary>
internal sealed class TableFilePreviewViewModel : FilePreviewViewModel
{
    /// <summary>Column widths are computed over this many rows at most.</summary>
    internal const int WidthSampleRows = 200;

    /// <summary>Horizontal room a cell adds around its text (the cell's own padding plus the grid line).</summary>
    internal const double CellPadding = 14;

    /// <summary>The columns of the table: one per CSV field, carrying the content width the view sizes them by.</summary>
    public IReadOnlyList<TableColumnViewModel> Columns { get; private init; } = [];

    /// <summary>Longest cell shown before trimming, in monospace columns.</summary>
    internal const int MaxCellChars = 40;

    private TableFilePreviewViewModel(
        string path,
        string name,
        long byteSize,
        TablePreviewRowViewModel? header,
        IReadOnlyList<TablePreviewRowViewModel> rows,
        int shownRows,
        int skippedRows,
        string format)
        : base(path, name, byteSize)
    {
        Header = header;
        Rows = rows;
        ShownRows = shownRows;
        SkippedRows = skippedRows;
        Format = format;
        UseRegionReview(ReviewRegionKind.Table, ContentHashOf(path), services: null, owner: null);
    }

    /// <summary>The first row when the heuristic found a header; null when the first row is data.</summary>
    public TablePreviewRowViewModel? Header { get; }

    /// <summary>Data rows only (the header row is excluded from this list).</summary>
    public IReadOnlyList<TablePreviewRowViewModel> Rows { get; }

    /// <summary>Data rows shown, header excluded.</summary>
    public int ShownRows { get; }

    /// <summary>Rows beyond the limit, counted but not kept.</summary>
    public int SkippedRows { get; }

    /// <summary><c>CSV</c> or <c>TSV</c>, for the caption.</summary>
    public string Format { get; }

    public override string Caption =>
        PreviewStrings.FilesPreviewTableCaption(Name, Format, PreviewStrings.TableSummary(ShownRows, SkippedRows));

    /// <summary>The row summary under the caption: "1,000 rows" or "showing 50, 950 skipped".</summary>
    public string Summary => PreviewStrings.TableSummary(ShownRows, SkippedRows).Resolve();

    public override void RefreshText()
    {
        base.RefreshText();
        OnPropertyChanged(nameof(Summary));
    }

    public static TableFilePreviewViewModel Build(
        string path, long byteSize, int maxRows, char separator, double charWidth, CancellationToken ct = default)
    {
        var name = System.IO.Path.GetFileName(path);
        var format = separator == '\t' ? "TSV" : "CSV";
        try
        {
            using var reader = new StreamReader(path);
            // Cancellable while it streams: counting the rows past the limit of a large file is the slow part.
            var parsed = TablePreviewReader.Parse(reader, maxRows, separator, ct);

            var widths = ColumnWidths(parsed.Grid);
            var columns = new TableColumnViewModel[widths.Length];
            for (var column = 0; column < columns.Length; column++)
            {
                columns[column] = new TableColumnViewModel(widths[column] * charWidth + CellPadding);
            }

            var hasHeader = TablePreviewReader.HasHeaderRow(parsed.Grid);
            // The header is row -1 in the file's own terms: it is not a data row, so a comment on it stores no row of the region.
            var header = hasHeader ? new TablePreviewRowViewModel(-1, parsed.Grid, 0) : null;

            var dataStart = hasHeader ? 1 : 0;
            var rows = new TablePreviewRowViewModel[parsed.Grid.RowCount - dataStart];
            for (var r = 0; r < rows.Length; r++)
            {
                rows[r] = new TablePreviewRowViewModel(r, parsed.Grid, r + dataStart);
            }

            return new TableFilePreviewViewModel(path, name, byteSize, header, rows, rows.Length, parsed.SkippedRows, format) { Columns = columns };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var viewModel = new TableFilePreviewViewModel(path, name, byteSize, null, [], 0, 0, format);
            viewModel.SetNotice(PreviewStrings.TableReadFailed(name, exception.Message));
            return viewModel;
        }
    }

    private static int[] ColumnWidths(TablePreviewGrid grid)
    {
        if (grid.RowCount == 0 || grid.ColumnCount == 0)
        {
            return [];
        }

        var widths = new int[grid.ColumnCount];
        var sample = Math.Min(grid.RowCount, WidthSampleRows);
        for (var r = 0; r < sample; r++)
        {
            for (var column = 0; column < grid.ColumnCount; column++)
            {
                widths[column] = Math.Max(widths[column], Math.Min(TablePreviewReader.DisplayWidth(grid.GetCellSpan(r, column)), MaxCellChars));
            }
        }

        return widths;
    }
}

/// <summary>One table row backed directly by a slice into the parsed <see cref="TablePreviewGrid"/>.</summary>
internal sealed class TablePreviewRowViewModel
{
    private readonly TablePreviewGrid grid;
    private readonly int gridRow;

    public TablePreviewRowViewModel(int index, TablePreviewGrid grid, int gridRow)
    {
        Index = index;
        this.grid = grid;
        this.gridRow = gridRow;
    }

    /// <summary>The row's zero-based position among the data rows, which is the coordinate a region comment stores.</summary>
    public int Index { get; }

    public int ColumnCount => grid.ColumnCount;

    public string CellText(int column) => grid.GetCellText(gridRow, column);
}

/// <summary>One table column: the content width the view starts the column at (a pixel width, scaled up to fill the view until the user drags a separator).</summary>
internal sealed class TableColumnViewModel
{
    public TableColumnViewModel(double baseWidth) => BaseWidth = baseWidth;

    /// <summary>The width the content needs.</summary>
    public double BaseWidth { get; }
}
