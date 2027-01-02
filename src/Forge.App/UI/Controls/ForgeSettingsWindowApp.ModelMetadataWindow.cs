using System.Globalization;
using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Backend;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private const string ModelMetaEditorId = "model_meta_cell_editor";
    private const float MetaWindowVisibilityWidth = 84f;
    private const float MetaWindowCapabilitiesWidth = 124f;
    private const float MetaWindowReasoningWidth = 158f;
    private const float MetaWindowContextWidth = 120f;
    private const float MetaWindowMaxOutputWidth = 94f;
    private const float MetaWindowPriceWidth = 94f;
    private const int MetaColumnVisibility = 0;
    private const int MetaColumnModel = 1;
    private const int MetaColumnCapabilities = 2;
    private const int MetaColumnReasoning = 3;
    private const int MetaColumnContext = 4;
    private const int MetaColumnMaxOutput = 5;
    private const int MetaColumnInput = 6;
    private const int MetaColumnOutput = 7;
    private const int MetaColumnCacheRead = 8;
    private const int MetaColumnCacheWrite = 9;
    private const int MetaColumnCount = 10;

    private readonly Dictionary<string, (ForgeModelMetadataWindowApp App, AppWindow Window)> _modelMetadataWindows =
        new(StringComparer.OrdinalIgnoreCase);

    private bool TryOpenModelMetadataWindow(string providerId)
    {
        var provider = FindEditableProvider(providerId);
        if (provider is null)
        {
            return false;
        }

        if (_modelMetadataWindows.TryGetValue(provider.Id, out var existing))
        {
            if (existing.Window.IsOpen)
            {
                existing.Window.Raise();
                return true;
            }

            _modelMetadataWindows.Remove(provider.Id);
        }

        var app = new ForgeModelMetadataWindowApp(this, provider);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = app.Title,
                Width = 1134,
                Height = 620,
                MinWidth = 1014,
                MinHeight = 400,
                Frame = WindowFrame.Custom,
            });
            _modelMetadataWindows[provider.Id] = (app, window);
            return true;
        }
        catch
        {
            app.Dispose();
            return false;
        }
    }

    private void SyncModelMetadataWindowThemes()
    {
        foreach (var pair in _modelMetadataWindows.Values)
        {
            pair.App.SyncTheme(Theme);
        }

        _automationEditorWindowApp?.SyncTheme(Theme);
        _providerEditorWindowApp?.SyncTheme(Theme);
        _acpCatalogWindowApp?.SyncTheme(Theme);
        _skillsAddWindowApp?.SyncTheme(Theme);
    }

    private void SyncModelMetadataWindowTextScale(float scale)
    {
        foreach (var pair in _modelMetadataWindows.Values)
        {
            pair.App.SyncTextScale(scale);
        }

        _automationEditorWindowApp?.SyncTextScale(scale);
        _providerEditorWindowApp?.SyncTextScale(scale);
        _acpCatalogWindowApp?.SyncTextScale(scale);
        _skillsAddWindowApp?.SyncTextScale(scale);
    }

    private void SyncModelMetadataWindowVisibility()
    {
        foreach (var pair in _modelMetadataWindows.Values)
        {
            pair.App.SyncVisibility(_prefs.ModelsHidden);
        }
    }

    private void CloseModelMetadataWindows()
    {
        var windows = new List<(ForgeModelMetadataWindowApp App, AppWindow Window)>(_modelMetadataWindows.Values);
        _modelMetadataWindows.Clear();
        foreach (var pair in windows)
        {
            pair.App.Dispose();
            pair.Window.Close();
        }
    }

    private sealed partial class ForgeModelMetadataWindowApp : CushtyUI.App, IDisposable
    {
        private const string TableId = "model_metadata_rows";

        private readonly ForgeSettingsWindowApp _owner;
        private readonly string _providerId;
        private readonly List<ModelMetaRowState> _rows = [];
        private readonly TextEditor _cellEditor = new() { Multiline = false };
        private readonly KeyState _keyState = new();
        private TableState _table;
        private float _lastTableViewportWidth = -1f;
        private float _cacheWriteWidth = MetaWindowPriceWidth;
        private bool _showCacheWrite;
        private string _status = string.Empty;
        private bool _statusError;
        private bool _busy;
        private int _editRow = -1;
        private int _editField = -1;
        private int _currentRow = -1;
        private int _currentField;
        private bool _disposed;

        private readonly string _providerDisplayName;
        private string _title;

        public ForgeModelMetadataWindowApp(ForgeSettingsWindowApp owner, ForgeEditableProvider provider)
        {
            _owner = owner;
            _providerId = provider.Id;
            _providerDisplayName = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name;
            _title = string.Format(Loc.Instance["providers.meta.title"], _providerDisplayName);
            Title = _title;
            Theme = owner.Theme;
            _showCacheWrite = owner.BuildModelMetaRowsInto(_rows, provider, ignoreOverrides: false);
            _table = CreateTableState(previous: null);
        }

        public string Title { get; private set; }

        public string ProviderId => _providerId;

        public void SyncLanguage(string tag)
        {
            Language = tag;
            _title = string.Format(Loc.Instance["providers.meta.title"], _providerDisplayName);
            Title = _title;
            RefreshTableColumnTexts();
            Invalidate();
        }

        public void SyncTheme(global::CushtyUI.Theme theme)
        {
            if (!ReferenceEquals(Theme, theme))
            {
                Theme = theme;
                Invalidate();
            }
        }

        public void SyncTextScale(float scale)
        {
            Context.TextScale = scale;
            Invalidate();
        }

        public void SyncVisibility(IReadOnlyDictionary<string, string[]>? hidden)
        {
            var changed = false;
            for (var i = 0; i < _rows.Count; i++)
            {
                var visible = !ForgeHiddenModels.Contains(hidden, _providerId, _rows[i].Model);
                if (_rows[i].Visible != visible)
                {
                    _rows[i].Visible = visible;
                    changed = true;
                }
            }

            if (changed)
            {
                Invalidate();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            ForgeFonts.UnregisterWindow(this);
            _owner._modelMetadataWindows.Remove(_providerId);
        }

        public override void OnClosed(UiContext ui)
        {
            _disposed = true;
            ForgeFonts.UnregisterWindow(this);
            _owner._modelMetadataWindows.Remove(_providerId);
            Forge.App.Backend.ForgeNotificationWindowTracker.Untrack(Window);
            base.OnClosed(ui);
        }

        public override void OnWindowChanged(UiContext ui, WindowChanges changes)
        {
            base.OnWindowChanged(ui, changes);
            Forge.App.Backend.ForgeNotificationWindowTracker.Update(Window);
        }

        protected override void Started(UiContext ui)
        {
            base.Started(ui);
            ForgeWindowShell.SuppressTaskbarButtonForOwnedWindow(Window);
            ForgeWindowShell.ApplyWindowIcon(Window);
            ForgeFonts.RegisterWindow(this);
            Forge.App.Backend.ForgeNotificationWindowTracker.Track(Window);
            ui.TextScale = _owner.UiTextScale;
            Focus(TableId);
        }

        private int EditableFieldCount => _showCacheWrite ? 6 : 5;

        private int VisibleCount()
        {
            var visible = 0;
            for (var i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Visible)
                {
                    visible++;
                }
            }

            return visible;
        }

        [Command]
        private void ToggleVisibleCell(int rowIndex)
        {
            if (rowIndex >= 0 && rowIndex < _rows.Count)
            {
                _rows[rowIndex].Visible = !_rows[rowIndex].Visible;
            }
        }

        [Command]
        private void ToggleAllVisible()
        {
            var show = VisibleCount() < _rows.Count;
            for (var i = 0; i < _rows.Count; i++)
            {
                _rows[i].Visible = show;
            }
        }

        [Command]
        private void ModelMetaTableChanged() => Focus(TableId);

        [Command]
        private void EditCell(int packed)
        {
            var rowIndex = packed / 8;
            var field = packed % 8;
            if (rowIndex < 0 || rowIndex >= _rows.Count || field < 0 || field >= EditableFieldCount)
            {
                return;
            }

            if (_editRow >= 0 && _editRow < _rows.Count)
            {
                ValidateModelMetaRow(_rows[_editRow]);
                RefreshModelMetaRowPresentation(_rows[_editRow]);
            }

            _currentRow = rowIndex;
            _currentField = field;
            _editRow = rowIndex;
            _editField = field;
            _cellEditor.SetText(ModelMetaCellRawText(_rows[rowIndex], field));
            Focus(ModelMetaEditorId);
        }

        [Command]
        private void CellChanged()
        {
            if (_editRow < 0 || _editRow >= _rows.Count || _editField < 0 || _editField >= EditableFieldCount)
            {
                return;
            }

            var row = _rows[_editRow];
            var text = _cellEditor.Text.ToString().Trim();
            var field = _editField;
            if (field is 0 or 1)
            {
                if (text.Length == 0)
                {
                    row.Override = field == 0
                        ? row.Override with { ContextWindow = null }
                        : row.Override with { MaxOutputTokens = null };
                    if (field == 0)
                    {
                        row.ContextInvalid = false;
                    }
                    else
                    {
                        row.MaxOutputInvalid = false;
                    }
                }
                else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                {
                    row.Override = field == 0
                        ? row.Override with { ContextWindow = value }
                        : row.Override with { MaxOutputTokens = value };
                    if (field == 0)
                    {
                        row.ContextInvalid = false;
                    }
                    else
                    {
                        row.MaxOutputInvalid = false;
                    }
                }
                else if (field == 0)
                {
                    row.ContextInvalid = true;
                }
                else
                {
                    row.MaxOutputInvalid = true;
                }
            }
            else
            {
                double? parsed = null;
                var valid = text.Length == 0;
                if (!valid && TryParseModelMetaPrice(text, out var price))
                {
                    valid = true;
                    parsed = price;
                }

                switch (field)
                {
                    case 2:
                        row.InputInvalid = !valid;
                        if (valid)
                        {
                            row.Override = row.Override with { Input = parsed };
                        }

                        break;
                    case 3:
                        row.OutputInvalid = !valid;
                        if (valid)
                        {
                            row.Override = row.Override with { Output = parsed };
                        }

                        break;
                    case 4:
                        row.CacheReadInvalid = !valid;
                        if (valid)
                        {
                            row.Override = row.Override with { CacheRead = parsed };
                        }

                        break;
                    default:
                        row.CacheWriteInvalid = !valid;
                        if (valid)
                        {
                            row.Override = row.Override with { CacheWrite = parsed };
                        }

                        break;
                }
            }

            ValidateModelMetaRow(row);
            RefreshModelMetaRowPresentation(row);
        }

        private void CloseEditor(bool focusTable)
        {
            if (_editRow >= 0 && _editRow < _rows.Count)
            {
                ValidateModelMetaRow(_rows[_editRow]);
                RefreshModelMetaRowPresentation(_rows[_editRow]);
            }

            _editRow = -1;
            _editField = -1;
            if (focusTable)
            {
                Focus(TableId);
            }
        }

        [Command]
        private void CommitCellAndMoveDown()
        {
            if (_editRow < 0 || _editRow >= _rows.Count)
            {
                CloseEditor(focusTable: true);
                return;
            }

            CellChanged();
            var field = _editField;
            var nextRow = _editRow + 1;
            if (nextRow >= 0 && nextRow < _rows.Count && field >= 0 && field < EditableFieldCount)
            {
                _currentRow = nextRow;
                _currentField = field;
                _editRow = nextRow;
                _editField = field;
                _cellEditor.SetText(ModelMetaCellRawText(_rows[nextRow], field));
                Focus(ModelMetaEditorId);
                return;
            }

            CloseEditor(focusTable: true);
        }

        [Command]
        private void EditorFocusChanged()
        {
            if (FocusIsIn(ModelMetaEditorId))
            {
                return;
            }

            if (_editRow >= 0)
            {
                CloseEditor(focusTable: false);
            }
        }

        [Command]
        private void HandleKey()
        {
            if (_disposed)
            {
                return;
            }

            var key = _keyState.Key;
            var modifiers = _keyState.Modifiers;
            if (_editRow >= 0)
            {
                if (key == Keys.Escape)
                {
                    CloseEditor(focusTable: true);
                }
                else if (key == Keys.Enter)
                {
                    CommitCellAndMoveDown();
                }
                else if (key == Keys.Tab)
                {
                    CellChanged();
                    MoveSelection(0, modifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1, startEditing: true);
                }
                else if (key is Keys.Up or Keys.Down)
                {
                    CellChanged();
                    MoveSelection(key == Keys.Up ? -1 : 1, 0, startEditing: true);
                }
                else if (key is Keys.Left or Keys.Right && CaretAtEdge(key == Keys.Left))
                {
                    CellChanged();
                    MoveSelection(0, key == Keys.Left ? -1 : 1, startEditing: true);
                }

                return;
            }

            if (_rows.Count == 0)
            {
                return;
            }

            if (key is Keys.Enter or Keys.F2)
            {
                var row = _currentRow < 0 ? 0 : Math.Clamp(_currentRow, 0, _rows.Count - 1);
                var field = _currentField < 0 || _currentField >= EditableFieldCount ? 0 : _currentField;
                EditCell((row * 8) + field);
                return;
            }

            switch (key)
            {
                case Keys.Left:
                    MoveSelection(0, -1, startEditing: false);
                    break;
                case Keys.Right:
                    MoveSelection(0, 1, startEditing: false);
                    break;
                case Keys.Up:
                    MoveSelection(-1, 0, startEditing: false);
                    break;
                case Keys.Down:
                    MoveSelection(1, 0, startEditing: false);
                    break;
                case Keys.Escape:
                    _currentRow = -1;
                    break;
            }
        }

        private bool CaretAtEdge(bool left)
        {
            var start = _cellEditor.SelectionStart;
            var end = _cellEditor.SelectionEnd;
            if (start != end)
            {
                return false;
            }

            var caret = _cellEditor.Caret;
            return left ? caret <= 0 : caret >= _cellEditor.Text.Length;
        }

        private bool MoveSelection(int rowDelta, int columnDelta, bool startEditing)
        {
            if (_rows.Count == 0)
            {
                return false;
            }

            var columns = EditableFieldCount;
            if (columns <= 0)
            {
                return false;
            }

            var previousRow = _currentRow;
            var previousField = _currentField;
            var rowIndex = _currentRow < 0 ? 0 : Math.Clamp(_currentRow, 0, _rows.Count - 1);
            var columnIndex = Math.Clamp(_currentField, 0, columns - 1);
            if (_currentRow < 0 && rowDelta == 0 && columnDelta == 0)
            {
                rowIndex = 0;
                columnIndex = 0;
            }
            else
            {
                columnIndex += columnDelta;
                rowIndex += rowDelta;
                if (columnIndex >= columns)
                {
                    columnIndex = 0;
                    rowIndex++;
                }
                else if (columnIndex < 0)
                {
                    columnIndex = columns - 1;
                    rowIndex--;
                }
            }

            rowIndex = Math.Clamp(rowIndex, 0, _rows.Count - 1);
            if (previousRow == rowIndex && previousField == columnIndex && previousRow >= 0)
            {
                return false;
            }

            _currentRow = rowIndex;
            _currentField = columnIndex;
            if (startEditing)
            {
                ScrollToRow(TableId, rowIndex);
                _editRow = rowIndex;
                _editField = columnIndex;
                _cellEditor.SetText(ModelMetaCellRawText(_rows[rowIndex], columnIndex));
                Focus(ModelMetaEditorId);
            }
            else
            {
                ScrollToRow(TableId, rowIndex);
                Focus(TableId);
            }

            return true;
        }

        [Command]
        private void ResetToDefaults()
        {
            if (_busy)
            {
                return;
            }

            var provider = _owner.FindEditableProvider(_providerId);
            if (provider is null)
            {
                return;
            }

            _editRow = -1;
            _editField = -1;
            var previousShowCacheWrite = _showCacheWrite;
            _showCacheWrite = _owner.BuildModelMetaRowsInto(_rows, provider, ignoreOverrides: true);
            if (_showCacheWrite != previousShowCacheWrite)
            {
                _table = CreateTableState(_table);
            }

            _currentRow = _rows.Count > 0 ? 0 : -1;
            _currentField = 0;
            _status = Loc.Instance["providers.meta.reset"];
            _statusError = false;
        }

        [Command]
        private async void RefreshFromServer()
        {
            if (_busy)
            {
                return;
            }

            var provider = _owner.FindEditableProvider(_providerId);
            if (provider is null)
            {
                return;
            }

            _busy = true;
            _status = string.Empty;
            _statusError = false;
            Invalidate();
            try
            {
                var list = await ForgeProviderProbe.FetchModelsAsync(_owner.DataDir, provider, null, CancellationToken.None)
                    .ConfigureAwait(true);
                if (_disposed)
                {
                    return;
                }

                ForgeProviderProbe.WriteCachedModels(_owner.DataDir, provider.Id, list);
                var current = _owner.FindEditableProvider(_providerId) ?? provider;
                _editRow = -1;
                _editField = -1;
                var previousShowCacheWrite = _showCacheWrite;
                _showCacheWrite = _owner.BuildModelMetaRowsInto(_rows, current, ignoreOverrides: false);
                if (_showCacheWrite != previousShowCacheWrite)
                {
                    _table = CreateTableState(_table);
                }

                _currentRow = _rows.Count > 0 ? 0 : -1;
                _currentField = 0;
                _status = string.Format(Loc.Instance["providers.editor.modelsFetched"], TextFormat.Number(list.Ids.Count));
                _statusError = false;
                _owner._host?.OnSettingsRefreshRequested();
                _owner.RecalculateProviderModelStats();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_disposed)
                {
                    _status = ex.Message;
                    _statusError = true;
                }
            }
            finally
            {
                _busy = false;
                if (!_disposed)
                {
                    Invalidate();
                }
            }
        }

        [Command]
        private async void Save()
        {
            if (_busy)
            {
                return;
            }

            if (_editRow >= 0 && _editRow < _rows.Count)
            {
                CellChanged();
            }

            for (var i = 0; i < _rows.Count; i++)
            {
                ValidateModelMetaRow(_rows[i]);
                RefreshModelMetaRowPresentation(_rows[i]);
            }

            var invalid = 0;
            for (var i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].HasErrors)
                {
                    invalid++;
                }
            }

            if (invalid > 0)
            {
                _status = string.Format(Loc.Instance["validation.saveBlocked"], invalid.ToString(CultureInfo.InvariantCulture));
                _statusError = true;
                return;
            }

            _editRow = -1;
            _editField = -1;
            _busy = true;
            Invalidate();
            try
            {
                var (ok, message) = await _owner.PersistModelMetadataRowsAsync(_providerId, _rows).ConfigureAwait(true);
                if (!_disposed)
                {
                    _status = message;
                    _statusError = !ok;
                }
            }
            finally
            {
                _busy = false;
                if (!_disposed)
                {
                    Invalidate();
                }
            }
        }

        private static float MinColumnWidth(int column) => column switch
        {
            MetaColumnVisibility => 48f,
            MetaColumnModel => 80f,
            MetaColumnCapabilities => 88f,
            MetaColumnReasoning => 124f,
            MetaColumnContext => 72f,
            MetaColumnMaxOutput => 64f,
            MetaColumnInput or MetaColumnOutput => 56f,
            MetaColumnCacheRead or MetaColumnCacheWrite => 60f,
            _ => 0f,
        };

        private TableState CreateTableState(TableState? previous)
        {
            var columns = new List<TableColumn>(MetaColumnCount)
            {
                new(
                    Loc.Instance["providers.meta.visibility"],
                    MetaWindowVisibilityWidth,
                    MinColumnWidth(MetaColumnVisibility),
                    Sortable: false,
                    Tooltip: Loc.Instance["providers.meta.visibilityTooltip"]),
                new(
                    Loc.Instance["providers.meta.model"],
                    MinColumnWidth(MetaColumnModel),
                    MinColumnWidth(MetaColumnModel),
                    Sortable: false),
                new(
                    Loc.Instance["providers.metadata.capabilities"],
                    MetaWindowCapabilitiesWidth,
                    MinColumnWidth(MetaColumnCapabilities),
                    Sortable: false),
                new(
                    Loc.Instance["providers.metadata.reasoning"],
                    MetaWindowReasoningWidth,
                    MinColumnWidth(MetaColumnReasoning),
                    Sortable: false),
                new(
                    Loc.Instance["providers.meta.context"],
                    MetaWindowContextWidth,
                    MinColumnWidth(MetaColumnContext),
                    Sortable: false),
                new(
                    Loc.Instance["providers.meta.maxOutput"],
                    MetaWindowMaxOutputWidth,
                    MinColumnWidth(MetaColumnMaxOutput),
                    Sortable: false),
                new(
                    Loc.Instance["providers.meta.input"],
                    MetaWindowPriceWidth,
                    MinColumnWidth(MetaColumnInput),
                    Sortable: false),
                new(
                    Loc.Instance["providers.meta.output"],
                    MetaWindowPriceWidth,
                    MinColumnWidth(MetaColumnOutput),
                    Sortable: false),
                new(
                    Loc.Instance["providers.meta.cacheRead"],
                    MetaWindowPriceWidth,
                    MinColumnWidth(MetaColumnCacheRead),
                    Sortable: false),
            };
            if (_showCacheWrite)
            {
                columns.Add(new TableColumn(
                    Loc.Instance["providers.meta.cacheWrite"],
                    MetaWindowPriceWidth,
                    MinColumnWidth(MetaColumnCacheWrite),
                    Sortable: false));
            }

            var state = new TableState([.. columns])
            {
                ScrollSideways = true,
                Selectable = false,
                CellSelection = false,
                Striped = false,
                FitRows = false,
                Density = TableDensity.Standard,
                RowHeight = 30f,
            };
            if (previous is not null)
            {
                if (previous.Columns.Length > MetaColumnCacheWrite)
                {
                    _cacheWriteWidth = previous.Widths[MetaColumnCacheWrite];
                }

                Array.Copy(previous.Widths, state.Widths, Math.Min(previous.Widths.Length, state.Widths.Length));
                if (_showCacheWrite && previous.Columns.Length <= MetaColumnCacheWrite)
                {
                    state.Widths[MetaColumnCacheWrite] = _cacheWriteWidth;
                }
            }

            _lastTableViewportWidth = -1f;
            return state;
        }

        private void FitModelColumnToViewport()
        {
            var width = Context.Width > 0f ? Context.Width : Window.Bounds.Width;
            if (width <= 0f)
            {
                return;
            }

            // The table pads 4 px on each side of its header and rows; the outer border and body padding account for the rest.
            var viewport = MathF.Max(1f, width - 42f);
            if (MathF.Abs(viewport - _lastTableViewportWidth) < 0.5f)
            {
                return;
            }

            _lastTableViewportWidth = viewport;
            var fixedWidth = 0f;
            for (var i = 0; i < _table.Widths.Length; i++)
            {
                if (i != MetaColumnModel)
                {
                    fixedWidth += _table.Widths[i];
                }
            }

            _table.Widths[MetaColumnModel] = MathF.Max(MinColumnWidth(MetaColumnModel), viewport - fixedWidth);
        }

        private void RefreshTableColumnTexts()
        {
            if (_table.Columns.Length <= MetaColumnCacheRead)
            {
                return;
            }

            _table.Columns[MetaColumnVisibility] = _table.Columns[MetaColumnVisibility] with
            {
                Header = Loc.Instance["providers.meta.visibility"],
                Tooltip = Loc.Instance["providers.meta.visibilityTooltip"],
            };
            _table.Columns[MetaColumnModel] = _table.Columns[MetaColumnModel] with { Header = Loc.Instance["providers.meta.model"] };
            _table.Columns[MetaColumnCapabilities] = _table.Columns[MetaColumnCapabilities] with { Header = Loc.Instance["providers.metadata.capabilities"] };
            _table.Columns[MetaColumnReasoning] = _table.Columns[MetaColumnReasoning] with { Header = Loc.Instance["providers.metadata.reasoning"] };
            _table.Columns[MetaColumnContext] = _table.Columns[MetaColumnContext] with { Header = Loc.Instance["providers.meta.context"] };
            _table.Columns[MetaColumnMaxOutput] = _table.Columns[MetaColumnMaxOutput] with { Header = Loc.Instance["providers.meta.maxOutput"] };
            _table.Columns[MetaColumnInput] = _table.Columns[MetaColumnInput] with { Header = Loc.Instance["providers.meta.input"] };
            _table.Columns[MetaColumnOutput] = _table.Columns[MetaColumnOutput] with { Header = Loc.Instance["providers.meta.output"] };
            _table.Columns[MetaColumnCacheRead] = _table.Columns[MetaColumnCacheRead] with { Header = Loc.Instance["providers.meta.cacheRead"] };
            if (_table.Columns.Length > MetaColumnCacheWrite)
            {
                _table.Columns[MetaColumnCacheWrite] = _table.Columns[MetaColumnCacheWrite] with { Header = Loc.Instance["providers.meta.cacheWrite"] };
            }
        }

        private void RenderVisibilityToolbar(Ui<Command> ui, ForgePalette p, int visibleCount)
        {
            var total = _rows.Count;
            var allVisible = total > 0 && visibleCount == total;
            var anyVisible = visibleCount > 0;
            var stateText = allVisible
                ? Loc.Instance["providers.meta.visibilityAll"]
                : anyVisible
                    ? Loc.Instance["providers.meta.visibilityPartial"]
                    : Loc.Instance["providers.meta.visibilityNone"];
            var countText = string.Format(
                CultureInfo.InvariantCulture,
                Loc.Instance["providers.meta.visibilityCount"],
                visibleCount,
                total);
            var descriptionText = string.Concat(stateText, " · ", countText);
            bool? checkedState = !anyVisible ? false : allVisible ? true : null;
            using (ui.Row(id: "model_meta_toolbar").FillWidth().Margin(new Edges(0f, 12f, 0f, 0f)).ItemsCenter())
            {
                using (ui.Row(id: "model_meta_all_shown", label: Loc.Instance["providers.meta.visibilityMaster"])
                    .MinHeight(24f)
                    .PadX(6f)
                    .PadY(2f)
                    .Gap(6f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .Role(Role.Checkbox)
                    .Checked(checkedState)
                    .Description(descriptionText)
                    .Tooltip(Loc.Instance["providers.meta.visibilityTooltip"])
                    .OnClick(ToggleAllVisibleCommand)
                    .OnKey(Keys.Space, ToggleAllVisibleCommand)
                    .OnKey(Keys.Enter, ToggleAllVisibleCommand)
                    .ItemsCenter())
                {
                    using (ui.Row()
                        .Size(16f)
                        .Radius(3f)
                        .Fill(anyVisible ? p.BrandAction : p.SurfaceInput)
                        .Border(1f, anyVisible ? p.BrandAction : p.BorderStrong)
                        .ItemsCenter()
                        .JustifyCenter()
                        .Decorative())
                    {
                        if (allVisible)
                        {
                            ui.Icon(ForgeIcons.Check).Size(11f).TextColor(p.TextOnBrand).Decorative();
                        }
                        else if (anyVisible)
                        {
                            ui.Box().Width(8f).Height(2f).Radius(1f).Fill(p.TextOnBrand).Decorative();
                        }
                    }

                    ui.Text(Loc.Instance["providers.meta.visibilityMaster"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextPrimary);
                    ui.Text(countText)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted);
                }
            }
        }

        protected override void Render()
        {
            ForgeTextContextMenu.BeginRender(this);
            var ui = CurrentUi;
            var p = ui.Palette();
            FitModelColumnToViewport();
            WindowTitle(Title);
            Root.Font(ForgeFonts.UiRegular);
            using (Content(Title).Fill(p.WindowBg))
            {
                using (ui.BeginForgeTitleBar())
                {
                    ui.Text(Title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                }

                using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg).Direction(Axis.Column))
                {
                    using (ui.Column(id: "model_meta_body").FillWidth().Grow().MinHeight(0f).Pad(new Edges(16f, 16f, 16f, 16f)).Gap(0f))
                    {
                    ui.Text(Loc.Instance["providers.meta.intro"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap();

                    if (_rows.Count == 0)
                    {
                        using (ui.Column().FillWidth().Grow().Pad(new Edges(0f, 8f, 0f, 0f)))
                        {
                            ui.Text(Loc.Instance["providers.meta.empty"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted)
                                .Wrap();
                        }
                    }
                    else
                    {
                        RenderVisibilityToolbar(ui, p, VisibleCount());
                        using (ui.Column(id: "model_meta_table")
                            .FillWidth()
                            .Grow()
                            .MinHeight(0f)
                            .Margin(new Edges(0f, 8f, 0f, 0f))
                            .Gap(0f)
                            .Radius(4f)
                            .Fill(p.CardBg)
                            .Border(1f, p.Border)
                            .Clip())
                        {
                            using (Container<Command> table = ui.Table(
                                _table,
                                _rows.Count,
                                ModelMetaTableChangedCommand,
                                id: TableId,
                                label: _title)
                                .Focusable(true)
                                .FocusRing(false)
                                .OnKey(_keyState, HandleKeyCommand))
                            {
                                foreach (int rowIndex in table.RowsOnScreen)
                                {
                                    if ((uint)rowIndex < (uint)_rows.Count)
                                    {
                                        RenderRow(ui, p, rowIndex);
                                    }
                                }
                            }
                        }
                    }
                    }

                    using (ui.Row(id: "model_meta_footer").FillWidth().Fill(p.CardBg).BorderTop(1f, p.Border).Pad(new Edges(16f, 12f, 16f, 12f)).Gap(8f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["providers.meta.perMillion"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                        if (_status.Length > 0)
                        {
                            ui.Text(_status)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(_statusError ? p.StatusError : p.StatusSuccess);
                        }

                        ui.Spacer();
                        ui.ForgeButton(Loc.Instance["providers.meta.refresh"], RefreshFromServerCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: _busy, id: "model_meta_refresh");
                        ui.ForgeButton(Loc.Instance["providers.meta.reset"], ResetToDefaultsCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "model_meta_reset");
                        ui.ForgeButton(Loc.Instance["providers.meta.save"], SaveCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _busy, id: "model_meta_save");
                    }
                }

                ForgeTextContextMenu.Render(ui, this);
            }
        }

        private void RenderRow(Ui<Command> ui, ForgePalette p, int rowIndex)
        {
            var row = _rows[rowIndex];
            var bandFill = (rowIndex & 1) == 1 ? p.SurfaceSubtle : ColorF.Transparent;
            var cellBorder = new Edges(0f, 0f, 1f, 1f);
            using (ui.TableRow(_table, rowIndex, id: 5000 + rowIndex))
            {
                using (ui.Row(id: 6300 + rowIndex)
                    .Height(30f)
                    .PadX(4f)
                    .Fill(bandFill)
                    .Border(cellBorder, p.Border)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .Tooltip(row.Model))
                {
                    ui.Checkbox(row.Visible, ToggleVisibleCellCommand(rowIndex), id: 6400 + rowIndex, label: row.Model);
                }

                using (ui.Row(id: 5500 + rowIndex)
                    .Height(30f)
                    .PadX(8f)
                    .Fill(bandFill)
                    .Border(cellBorder, p.Border)
                    .ItemsCenter()
                    .Tooltip(row.Model))
                {
                    ui.Text(row.Model).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Ellipsis();
                }

                var capCell = ui.Row(id: 5600 + rowIndex)
                    .Height(30f)
                    .PadX(8f)
                    .Fill(bandFill)
                    .Border(cellBorder, p.Border)
                    .Gap(4f)
                    .ItemsCenter();
                if (row.CapabilitiesText.Length > 0)
                {
                    capCell.Tooltip(row.CapabilitiesText);
                }

                using (capCell)
                {
                    if (row.HasTextInput)
                    {
                        ui.Icon(ForgeIcons.Text).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }

                    if (row.HasImageInput)
                    {
                        ui.Icon(ForgeIcons.Image).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }

                    if (row.HasPdfInput)
                    {
                        ui.Icon(ForgeIcons.Pdf).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }

                    if (row.HasAudioInput)
                    {
                        ui.Icon(ForgeIcons.Audio).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }

                    if (row.HasVideoInput)
                    {
                        ui.Icon(ForgeIcons.Video).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }
                }

                var reasoningCell = ui.Row(id: 5800 + rowIndex)
                    .Height(30f)
                    .PadX(8f)
                    .Fill(bandFill)
                    .Border(cellBorder, p.Border)
                    .Gap(2f)
                    .ItemsCenter();
                if (row.ReasoningLabel.Length > 0)
                {
                    reasoningCell.Tooltip(row.ReasoningLabel);
                }

                using (reasoningCell)
                {
                    if (row.HasReasoning)
                    {
                        ui.Icon(ForgeIcons.Reasoning).Size(14f).TextColor(p.TextSecondary).Decorative();
                    }

                    if (row.HasReasoningText)
                    {
                        ui.Text(row.ReasoningText).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary).Ellipsis();
                    }
                }

                RenderNumberCell(ui, p, rowIndex, 0, row.ContextText, row.ContextTooltip, row.ContextOwn, row.ContextInherited, row.WindowError is not null);
                RenderNumberCell(ui, p, rowIndex, 1, row.MaxOutputText, row.MaxOutputTooltip, row.MaxOutputOwn, row.MaxOutputInherited, row.MaxOutputError is not null);
                RenderNumberCell(ui, p, rowIndex, 2, row.InputText, row.InputTooltip, row.InputOwn, row.InputInherited, row.InputError is not null || row.PriceSetError is not null);
                RenderNumberCell(ui, p, rowIndex, 3, row.OutputText, row.OutputTooltip, row.OutputOwn, row.OutputInherited, row.OutputError is not null || row.PriceSetError is not null);
                RenderNumberCell(ui, p, rowIndex, 4, row.CacheReadText, row.CacheReadTooltip, row.CacheReadOwn, row.CacheReadInherited, row.CacheReadError is not null || row.PriceSetError is not null);
                if (_showCacheWrite)
                {
                    RenderNumberCell(ui, p, rowIndex, 5, row.CacheWriteText, row.CacheWriteTooltip, row.CacheWriteOwn, row.CacheWriteInherited, row.CacheWriteError is not null || row.PriceSetError is not null);
                }
            }
        }

        private void RenderNumberCell(
            Ui<Command> ui,
            ForgePalette p,
            int rowIndex,
            int field,
            string text,
            string tooltip,
            bool own,
            bool inherited,
            bool invalid)
        {
            if (_editRow == rowIndex && _editField == field)
            {
                using (ui.Column(id: 6900 + field)
                    .Height(30f)
                    .PadX(2f)
                    .Justify(Justify.Center)
                    .OnKey(_keyState, HandleKeyCommand))
                {
                    ui.ForgeTextField(
                        _cellEditor,
                        string.Empty,
                        onSubmit: CommitCellAndMoveDownCommand,
                        onChange: CellChangedCommand,
                        onFocusChange: EditorFocusChangedCommand,
                        id: ModelMetaEditorId);
                }

                return;
            }

            var isCurrent = _currentRow == rowIndex && _currentField == field;
            var fill = isCurrent ? p.SurfaceSelected : own ? p.BrandTintStrong : p.BrandTint;
            var borderColor = invalid ? p.StatusError : isCurrent ? p.BrandAction : p.Border;
            var borderEdges = isCurrent || invalid ? new Edges(1f, 1f, 1f, 1f) : new Edges(0f, 0f, 1f, 1f);
            var textColor = invalid ? p.StatusError : inherited ? p.TextSecondary : p.TextPrimary;
            var cell = ui.Row(id: 6000 + rowIndex * 8 + field)
                .Height(30f)
                .PadX(6f)
                .Fill(fill)
                .Border(borderEdges, borderColor)
                .HoverFill(isCurrent ? p.SurfaceSelectedStrong : p.BrandTintHover)
                .Cursor(PointerCursor.Pointer)
                .Label(text.Length > 0 ? text : Loc.Instance["providers.agents.notSet"])
                .OnClick(EditCellCommand(rowIndex * 8 + field))
                .ItemsCenter();
            if (tooltip.Length > 0)
            {
                cell.Tooltip(tooltip);
            }

            using (cell)
            {
                if (text.Length > 0)
                {
                    ui.Text(text).FontSize(ForgeMetrics.FontSizeBase).TextColor(textColor).Ellipsis();
                }
            }
        }
    }
}
