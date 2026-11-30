#nullable enable
using Forge.App.ViewModels.Preview;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class PreviewStrings
{
    public static LocText OpenFailed(string name, string message) =>
        FilesPreviewOpenFailedText(LocText.Literal(name), LocText.Literal(message));

    public static LocText ImageCaptionText(string name, int width, int height, string size) =>
        FilesPreviewImageCaptionText(LocText.Literal(name), TextFormat.Id(width), TextFormat.Id(height), LocText.Literal(size));

    public static LocText ImageDecodeFailed(string name) => FilesPreviewImageDecodeFailedText(LocText.Literal(name));

    public static LocText ImageReadFailed(string name, string message) =>
        FilesPreviewImageReadFailedText(LocText.Literal(name), LocText.Literal(message));

    public static LocText ImageTooLargeReason(int limitMiB) => FilesPreviewImageTooLargeReasonText(TextFormat.Number(limitMiB));

    /// <summary>"1,000 行" / "1,000 rows", or "显示 50 行，跳过 950 行" when the row limit cut the file short.</summary>
    public static LocText TableSummary(int shown, int skipped) =>
        skipped == 0
            ? FilesPreviewTableRowsText(shown)
            : FilesPreviewTableRowsSkippedText(FilesPreviewTableRowsText(shown), TextFormat.Number(skipped));

    public static LocText TableReadFailed(string name, string message) =>
        FilesPreviewTableReadFailedText(LocText.Literal(name), LocText.Literal(message));

    public static LocText NotebookCaption(string name, int cells) =>
        FilesPreviewNotebookCaptionText(cells, LocText.Literal(name));

    public static LocText NotebookParseFailed(string name, string message) =>
        FilesPreviewNotebookParseFailedText(LocText.Literal(name), LocText.Literal(message));

    public static LocText NotebookReadFailed(string name, string message) =>
        FilesPreviewNotebookReadFailedText(LocText.Literal(name), LocText.Literal(message));

    /// <summary>"<file> is over <n> MB; the notebook preview does not open files that large."</summary>
    public static LocText NotebookTooLarge(string name, long limitMegabytes) => FilesPreviewNotebookTooLargeText(        LocText.Literal(name),         LocText.Literal(TextFormat.Number(limitMegabytes)));

    public static string NotebookCellKindLabel(NotebookCellKind kind) => Loc.Instance[CellKindKey(kind)];

    public static string NotebookOutputKindLabel(NotebookOutputKind kind) => Loc.Instance[OutputKindKey(kind)];

    private static string CellKindKey(NotebookCellKind kind) => kind switch
    {
        NotebookCellKind.Markdown => Keys.FilesPreviewNotebookCellMarkdown,
        NotebookCellKind.Code => Keys.FilesPreviewNotebookCellCode,
        _ => Keys.FilesPreviewNotebookCellRaw,
    };

    private static string OutputKindKey(NotebookOutputKind kind) => kind switch
    {
        NotebookOutputKind.Stream => Keys.FilesPreviewNotebookOutputStream,
        NotebookOutputKind.Error => Keys.FilesPreviewNotebookOutputError,
        _ => Keys.FilesPreviewNotebookOutputResult,
    };

}