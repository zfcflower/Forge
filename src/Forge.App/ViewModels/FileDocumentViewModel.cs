using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.Editor.Highlighting;
using Forge.Editor.TextMate;
using Forge.Workspace;

namespace Forge.App.ViewModels;

/// <summary>
/// File view model: the native editor renders and highlights the text. The file's content and path are data
/// and are never translated; only the tab title's leading mark and the placeholder before a file is loaded come from the
/// string table, and both are read when the property is read.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Every disposable this view model creates is tied to the open document, not to the view model's own death: the mirror is disposed at each transition (FileDocumentViewModel.Editing attaches or releases it), and the owner already ends the view model's life with ReleaseDocumentAsync (MainWindowViewModel.OnTabClosed and the open-failure path), which drops the mirror and cancels the LSP source. An IDisposable would duplicate that path and invite disposing a mirror a re-opened editor still uses.")]
internal sealed partial class FileDocumentViewModel : NotifyingObject
{
    private readonly GrammarRegistry? grammars;
    private string path = string.Empty;
    private string? fileName;
    private LocText error;
    private bool isLoading;

    private FileDocumentViewModel(GrammarRegistry? grammars)
    {
        this.grammars = grammars;
        LoadCommand = new AsyncRelayCommand(
            ct => LoadAsync(path, ct),
            () => path.Length > 0,
            exception => SetError(LocText.Literal(exception.Message)));
    }

    public AsyncRelayCommand LoadCommand { get; }

    public string Path
    {
        get => path;
        private set => SetAndNotify(ref path, value, nameof(PathDisplay));
    }

    public string PathDisplay => path;

    /// <summary>The file name, or the generic word until a file is loaded; the tab's leading mark is its icon, not a glyph.</summary>
    public string TabTitle => InspectorStrings.FilesTabTitle((fileName ?? InspectorStrings.FilesName) + (IsDirty ? " *" : string.Empty));

    public bool IsLoading
    {
        get => isLoading;
        private set => Set(ref isLoading, value);
    }

    /// <summary>The read problem (missing file, too large, truncated, an OS error), in the language of the moment it is read.</summary>
    public string? Error => error.IsEmpty ? null : error.Resolve();

    public bool HasError => !error.IsEmpty;

    private void SetError(LocText value)
    {
        error = value;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

}
