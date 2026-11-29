using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Which severity band the problems list shows; one band at a time, "all" included.</summary>
internal enum ProblemFilter
{
    All,
    Errors,
    Warnings,
    Information,
    Hints,
}

/// <summary>
/// The Problems tab: the diagnostics of the workspace the active session has open, as one severity-filtered list. The editor
/// already renders squiggles and end-of-line dots for the open file; this is the list you scan when you do not know which
/// file is wrong — and the place where a batch of them is handed to a Worker agent session.
/// <para>Nothing is polled. <see cref="WorkspaceDiagnostics"/> raises one change per publish, which is coalesced into one
/// UI-thread refresh, and the flattening plus sorting runs off the UI thread — the same shape the review panel uses for its
/// queries.</para>
/// </summary>
internal sealed class ProblemsPanelViewModel : ObservableObject, IDisposable
{
    /// <summary>Upper bound of rows built per refresh; a workspace with more is reported as truncated instead of stalling.</summary>
    internal const int MaxRows = 2_000;

    /// <summary>Upper bound of problems listed in the draft a Worker gets: a prompt is not a report.</summary>
    internal const int MaxDraftProblems = 40;

    private readonly IWorkspaceDiagnosticSource? source;
    private readonly Action<WorkspaceDiagnostic> open;
    private readonly Action<IReadOnlyList<WorkspaceDiagnostic>>? handOff;
    private readonly FrameCoalescer<bool>? coalescer;

    /// <summary>
    /// The row objects of the last pass, keyed by what a row displays. A publish that repeats the same diagnostics gets the
    /// same objects back, so the view does not re-template rows that did not change and a pick survives across publishes.
    /// </summary>
    private Dictionary<ProblemRowKey, ProblemRowViewModel> rowsByKey = [];

    /// <summary>The picked rows, by object identity: they are the objects the last pass handed out.</summary>
    private readonly HashSet<ProblemRowViewModel> picked = [];
    private IReadOnlyList<ProblemRowViewModel> items = [];
    private ProblemRowViewModel? anchor;
    private ProblemFilter filter = ProblemFilter.All;
    private string? workspace;
    private bool canHandOff;
    private int allCount;
    private int errorCount;
    private int warningCount;
    private int informationCount;
    private int hintCount;
    private bool isTruncated;
    private bool failed;
    private int refreshPending;
    private int refreshRequested;
    private bool disposed;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ProblemsPanelViewModel(
        IWorkspaceDiagnosticSource? source,
        Action<WorkspaceDiagnostic> open,
        Action<IReadOnlyList<WorkspaceDiagnostic>>? handOff = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        this.source = source;
        this.open = open;
        this.handOff = handOff;
        FixCommand = new RelayCommand(Fix, () => CanFix);
        ShowAllCommand = new RelayCommand(() => SelectFilter(ProblemFilter.All));
        ShowErrorsCommand = new RelayCommand(() => SelectFilter(ProblemFilter.Errors));
        ShowWarningsCommand = new RelayCommand(() => SelectFilter(ProblemFilter.Warnings));
        ShowInformationCommand = new RelayCommand(() => SelectFilter(ProblemFilter.Information));
        ShowHintsCommand = new RelayCommand(() => SelectFilter(ProblemFilter.Hints));
        if (source is not null)
        {
            source.Changed += OnSourceChanged;
            coalescer = new FrameCoalescer<bool>(_ => StartRefresh());
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The rows of the current refresh, already filtered by the selected band and started at the worst one.</summary>
    public IReadOnlyList<ProblemRowViewModel> Items
    {
        get => items;
        private set => Set(ref items, value);
    }

    /// <summary>True when <see cref="MaxRows"/> cut the list; shown so a truncated list never reads as the whole truth.</summary>
    public bool IsTruncated
    {
        get => isTruncated;
        private set
        {
            if (Set(ref isTruncated, value))
            {
                OnPropertyChanged(nameof(TruncatedNotice));
            }
        }
    }

    /// <summary>"只显示前 2,000 条" / "Only the first 2,000 are shown", resolved when read so a language switch re-translates it.</summary>
    public string TruncatedNotice => isTruncated ? InspectorStrings.ProblemsTruncatedRows(MaxRows).Resolve() : string.Empty;

    /// <summary>The list on screen holds nothing; <see cref="EmptyText"/> says why that is.</summary>
    public bool IsEmpty => items.Count == 0;

    /// <summary>What an empty list says: no session, no problems, or a read that failed.</summary>
    public string EmptyText => failed
        ? Loc.Instance[InspectorStrings.ProblemsFailed]
        : workspace is null || source is null
            ? Loc.Instance[InspectorStrings.ProblemsNoSession]
            : Loc.Instance[InspectorStrings.ProblemsNone];

    /// <summary>The tab badges: every severity of the workspace, counted before the band filter (a badge is a total).</summary>
    public int AllCount
    {
        get => allCount;
        private set => Set(ref allCount, value);
    }

    public int ErrorCount
    {
        get => errorCount;
        private set => Set(ref errorCount, value);
    }

    public int WarningCount
    {
        get => warningCount;
        private set => Set(ref warningCount, value);
    }

    public int InformationCount
    {
        get => informationCount;
        private set => Set(ref informationCount, value);
    }

    public int HintCount
    {
        get => hintCount;
        private set => Set(ref hintCount, value);
    }

    public bool IsAllFilter => filter == ProblemFilter.All;

    public bool IsErrorFilter => filter == ProblemFilter.Errors;

    public bool IsWarningFilter => filter == ProblemFilter.Warnings;

    public bool IsInformationFilter => filter == ProblemFilter.Information;

    public bool IsHintFilter => filter == ProblemFilter.Hints;

    public RelayCommand ShowAllCommand { get; }

    public RelayCommand ShowErrorsCommand { get; }

    public RelayCommand ShowWarningsCommand { get; }

    public RelayCommand ShowInformationCommand { get; }

    public RelayCommand ShowHintsCommand { get; }

    /// <summary>How many rows are picked: the scope of the hand-off button.</summary>
    public int PickedCount => picked.Count;

    public bool HasPicked => picked.Count > 0;

    /// <summary>"修复所选 3 条" / "修复所选": the hand-off button's own label.</summary>
    public string FixLabel => picked.Count == 0
        ? Loc.Instance[InspectorStrings.ProblemsFixSelected]
        : InspectorStrings.ProblemsFixSelectedCount(picked.Count).Resolve();

    /// <summary>Why the hand-off is unavailable, or what it will do, as the button's tooltip.</summary>
    public string FixHint => picked.Count == 0
        ? Loc.Instance[InspectorStrings.ProblemsFixPickFirst]
        : !canHandOff
            ? Loc.Instance[InspectorStrings.ProblemsFixNoSession]
            : InspectorStrings.ProblemsFixStart(picked.Count).Resolve();

    /// <summary>A pick with somewhere to go: at least one row, and a live root session in the same workspace.</summary>
    public bool CanFix => picked.Count > 0 && canHandOff && handOff is not null;

    public RelayCommand FixCommand { get; }

    /// <summary>
    /// The workspace the list follows, and whether that workspace has an active root session to hand a Worker to. Called by
    /// the shell whenever the active session changes; switching directories drops the pick (it belonged to the other one).
    /// </summary>
    public void SetWorkspace(string? path, bool hasActiveRoot)
    {
        var changed = !string.Equals(workspace, path, StringComparison.OrdinalIgnoreCase);
        workspace = path;
        canHandOff = hasActiveRoot;
        if (changed)
        {
            anchor = null;
            items = [];
            OnPropertyChanged(nameof(Items));
            SetPicked([]);
            RefreshPicked();
        }

        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanFix));
        OnPropertyChanged(nameof(FixHint));
        FixCommand.NotifyCanExecuteChanged();
        if (changed)
        {
            StartRefresh();
        }
    }

    /// <summary>Starts a refresh without awaiting it; the list updates when the pass publishes.</summary>
    public void StartRefresh() => _ = RefreshAsync(CancellationToken.None);

    /// <summary>Opens the file a row points at, with the caret on the diagnostic.</summary>
    public void Open(ProblemRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        open(row.Diagnostic);
    }

    /// <summary>
    /// A plain click or Enter: the row becomes the anchor of a later Shift+click, it is the pick on its own, and its file is
    /// opened at the diagnostic — reading a problem and saying "this is the one" are one gesture here.
    /// </summary>
    public void Click(ProblemRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        anchor = row;
        SetPicked([row]);
        open(row.Diagnostic);
    }

    /// <summary>Ctrl/Cmd+click: puts the row in the pick, or takes it out when it is in already.</summary>
    public void Toggle(ProblemRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var next = new HashSet<ProblemRowViewModel>(picked);
        if (!next.Remove(row))
        {
            next.Add(row);
        }

        anchor = row;
        SetPicked(next);
    }

    /// <summary>Shift+click: picks every row from the anchor to this one, along the list as it is filtered and sorted.</summary>
    public void Extend(ProblemRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var from = anchor is null ? -1 : IndexOf(anchor);
        var to = IndexOf(row);
        if (to < 0)
        {
            return;
        }

        if (from < 0)
        {
            from = to;
        }

        var next = new HashSet<ProblemRowViewModel>();
        for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
        {
            next.Add(items[index]);
        }

        SetPicked(next);
    }

    private int IndexOf(ProblemRowViewModel row)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (ReferenceEquals(items[index], row))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>The picked rows' diagnostics, in list order: what the hand-off writes into the Worker's prompt.</summary>
    public IReadOnlyList<WorkspaceDiagnostic> PickedDiagnostics() =>
        [.. items.Where(picked.Contains).Select(static row => row.Diagnostic)];

    /// <summary>
    /// The prompt a Worker session starts with: one line per problem, capped, in the workspace's own relative paths. A draft,
    /// not a sent message — the user reads it and sends it (the shell sets it into the new session's composer).
    /// </summary>
    public string BuildDraft(IReadOnlyList<WorkspaceDiagnostic> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var lines = new List<string>(Math.Min(problems.Count, MaxDraftProblems) + 3)
        {
            InspectorStrings.ProblemsDraftIntro(problems.Count).Resolve(),
        };

        foreach (var diagnostic in problems.Take(MaxDraftProblems))
        {
            lines.Add(InspectorStrings.ProblemsDraftLine(
                SeverityWord(diagnostic.Severity),
                Relative(diagnostic.Path),
                diagnostic.Line,
                diagnostic.Column,
                CodeOf(diagnostic),
                diagnostic.Message).Resolve());
        }

        if (problems.Count > MaxDraftProblems)
        {
            lines.Add(InspectorStrings.ProblemsDraftOmitted(problems.Count - MaxDraftProblems).Resolve());
        }

        lines.Add(string.Empty);
        lines.Add(Loc.Instance[InspectorStrings.ProblemsDraftTail]);
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Rebuilds the rows from the sessions' stores. Concurrent refreshes collapse: a call that arrives while a pass is
    /// running only marks the result for one more pass, which the running call then performs — a storm of publishes cannot
    /// stack up unbounded work on the UI thread.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (source is null || workspace is null || disposed)
        {
            rowsByKey = [];
            items = [];
            OnPropertyChanged(nameof(Items));
            IsTruncated = false;
            failed = false;
            SetCounts(default);
            Prune();
            NotifyEmpty();
            return;
        }

        if (Interlocked.Exchange(ref refreshPending, 1) != 0)
        {
            Volatile.Write(ref refreshRequested, 1);
            return;
        }

        try
        {
            do
            {
                Volatile.Write(ref refreshRequested, 0);
                var currentWorkspace = workspace;
                var currentFilter = filter;
                var previous = rowsByKey;
                // The snapshot is taken on the worker too: reconciling the sessions and flattening every store is the work this
                // pass moves off the UI thread (the aggregator is thread-safe).
                var rows = await Task.Run(
                    () => BuildRows(source.Snapshot(), currentWorkspace, currentFilter, previous),
                    ct).ConfigureAwait(true);

                if (disposed
                    || ct.IsCancellationRequested
                    || !string.Equals(workspace, currentWorkspace, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                rowsByKey = rows.ByKey;
                failed = false;
                SetCounts(rows.Counts);
                if (!items.SequenceEqual(rows.Rows))
                {
                    Items = rows.Rows;
                }

                IsTruncated = rows.Truncated;
                Prune();
                NotifyEmpty();
            }
            while (Volatile.Read(ref refreshRequested) == 1 && !ct.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            AppLogs.File.ZLogError(exception, $"listing problems failed");
            failed = true;
            NotifyEmpty();
        }
        finally
        {
            Volatile.Write(ref refreshPending, 0);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (source is not null)
        {
            source.Changed -= OnSourceChanged;
        }

        coalescer?.Dispose();
    }

    /// <summary>
    /// The list-building pass, off the UI thread: keep the workspace's diagnostics, count all four severities (the tabs show
    /// totals, so counting happens before the band filter), filter by the selected band, stop at the row cap, and resolve the
    /// display strings in the language of the moment. Rows the previous pass already built are reused by key, which is what
    /// keeps a pick alive across publishes; only the single pass in flight touches these dictionaries.
    /// </summary>
    private static (ProblemRowViewModel[] Rows, Dictionary<ProblemRowKey, ProblemRowViewModel> ByKey, ProblemCounts Counts, bool Truncated) BuildRows(
        IReadOnlyList<WorkspaceDiagnostic> diagnostics,
        string workspace,
        ProblemFilter filter,
        Dictionary<ProblemRowKey, ProblemRowViewModel> previous)
    {
        var byKey = new Dictionary<ProblemRowKey, ProblemRowViewModel>(previous.Count);
        var rows = new List<ProblemRowViewModel>(Math.Min(diagnostics.Count, MaxRows));
        var errors = 0;
        var warnings = 0;
        var information = 0;
        var hints = 0;
        var truncated = false;
        foreach (var diagnostic in diagnostics)
        {
            if (!string.Equals(diagnostic.Workspace, workspace, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            switch (diagnostic.Severity)
            {
                case DiagnosticSeverity.Error:
                    errors++;
                    break;
                case DiagnosticSeverity.Warning:
                    warnings++;
                    break;
                case DiagnosticSeverity.Information:
                    information++;
                    break;
                case DiagnosticSeverity.Hint:
                    hints++;
                    break;
            }

            if (!Accepts(filter, diagnostic.Severity))
            {
                continue;
            }

            if (rows.Count >= MaxRows)
            {
                truncated = true;
                continue;
            }

            var key = new ProblemRowKey(diagnostic);
            var row = previous.TryGetValue(key, out var existing) ? existing : new ProblemRowViewModel(diagnostic);
            byKey[key] = row;
            rows.Add(row);
        }

        return ([.. rows], byKey, new ProblemCounts(errors, warnings, information, hints), truncated);
    }

    private static bool Accepts(ProblemFilter filter, DiagnosticSeverity severity) => filter switch
    {
        ProblemFilter.Errors => severity == DiagnosticSeverity.Error,
        ProblemFilter.Warnings => severity == DiagnosticSeverity.Warning,
        ProblemFilter.Information => severity == DiagnosticSeverity.Information,
        ProblemFilter.Hints => severity == DiagnosticSeverity.Hint,
        _ => true,
    };

    private void SelectFilter(ProblemFilter next)
    {
        if (filter == next)
        {
            return;
        }

        filter = next;
        OnPropertyChanged(nameof(IsAllFilter));
        OnPropertyChanged(nameof(IsErrorFilter));
        OnPropertyChanged(nameof(IsWarningFilter));
        OnPropertyChanged(nameof(IsInformationFilter));
        OnPropertyChanged(nameof(IsHintFilter));
        StartRefresh();
    }

    private void SetCounts(ProblemCounts counts)
    {
        ErrorCount = counts.Errors;
        WarningCount = counts.Warnings;
        InformationCount = counts.Information;
        HintCount = counts.Hints;
        AllCount = counts.Errors + counts.Warnings + counts.Information + counts.Hints;
    }

    private void SetPicked(IEnumerable<ProblemRowViewModel> source)
    {
        var next = source.ToHashSet();
        if (picked.SetEquals(next))
        {
            RefreshPicked();
            return;
        }

        picked.Clear();
        picked.UnionWith(next);
        RefreshPicked();
        OnPropertyChanged(nameof(PickedCount));
        OnPropertyChanged(nameof(HasPicked));
        OnPropertyChanged(nameof(FixLabel));
        OnPropertyChanged(nameof(FixHint));
        OnPropertyChanged(nameof(CanFix));
        FixCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Rows that left the list (fixed, filtered away, another workspace) leave the pick with them.</summary>
    private void Prune()
    {
        picked.RemoveWhere(row => !items.Contains(row));
        if (anchor is not null && !items.Contains(anchor))
        {
            anchor = null;
        }

        RefreshPicked();
        OnPropertyChanged(nameof(PickedCount));
        OnPropertyChanged(nameof(HasPicked));
        OnPropertyChanged(nameof(FixLabel));
        OnPropertyChanged(nameof(FixHint));
        OnPropertyChanged(nameof(CanFix));
        FixCommand.NotifyCanExecuteChanged();
    }

    private void RefreshPicked()
    {
        foreach (var row in items)
        {
            row.IsPicked = picked.Contains(row);
        }
    }

    private void Fix()
    {
        if (!CanFix)
        {
            return;
        }

        handOff?.Invoke(PickedDiagnostics());
    }

    private string Relative(string path)
    {
        if (workspace is not { Length: > 0 } root)
        {
            return path;
        }

        try
        {
            return System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static string SeverityWord(DiagnosticSeverity severity) => Loc.Instance[severity switch
    {
        DiagnosticSeverity.Error => InspectorStrings.EditorLspSeverityError,
        DiagnosticSeverity.Warning => InspectorStrings.EditorLspSeverityWarning,
        DiagnosticSeverity.Information => InspectorStrings.EditorLspSeverityInformation,
        _ => InspectorStrings.EditorLspSeverityHint,
    }];

    private static string CodeOf(WorkspaceDiagnostic diagnostic) =>
        diagnostic.Code is { Length: > 0 } code ? InspectorStrings.ProblemsRowCode(diagnostic.Source, code) : string.Empty;

    private void NotifyEmpty()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void OnSourceChanged(object? sender, EventArgs e) => coalescer?.Enqueue(true);

    /// <summary>
    /// Rows cache their display text because the row key has no language in it: a switch has to drop them, or the visible rows
    /// would keep the old wording while the tabs translated themselves.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the row cache is read on the
        // thread that built the panel, so dropping it from anywhere else would race that thread's own refresh.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        rowsByKey = [];
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(FixLabel));
        OnPropertyChanged(nameof(FixHint));
        OnPropertyChanged(nameof(TruncatedNotice));
        coalescer?.Enqueue(true);
    }

    private readonly record struct ProblemCounts(int Errors, int Warnings, int Information, int Hints);

    /// <summary>
    /// Everything a row displays *and* everything opening it uses: two diagnostics with the same key produce the same row, so
    /// the workspace and the position encoding belong in it — reusing a row whose owner workspace differs would open the right
    /// file at the wrong place and key a review comment to another conversation.
    /// </summary>
    private readonly record struct ProblemRowKey(
        string Path,
        string Workspace,
        PositionEncoding Encoding,
        int Line,
        int Column,
        DiagnosticSeverity Severity,
        string Message,
        string? Code,
        string? Source)
    {
        public ProblemRowKey(WorkspaceDiagnostic diagnostic)
            : this(
                diagnostic.Path,
                diagnostic.Workspace,
                diagnostic.Encoding,
                diagnostic.Line,
                diagnostic.Column,
                diagnostic.Severity,
                diagnostic.Message,
                diagnostic.Code,
                diagnostic.Source)
        {
        }
    }
}

/// <summary>One row of the problems list: where it is, how bad it is, and what it says — all resolved once per refresh.</summary>
internal sealed class ProblemRowViewModel(WorkspaceDiagnostic diagnostic) : ObservableObject
{
    private bool isPicked;

    public WorkspaceDiagnostic Diagnostic { get; } = diagnostic;

    /// <summary>Whether this row is in the hand-off pick (Shift/Ctrl+click, or a plain click on its own).</summary>
    public bool IsPicked
    {
        get => isPicked;
        set
        {
            if (Set(ref isPicked, value))
            {
                OnPropertyChanged(nameof(PickedStatus));
            }
        }
    }

    /// <summary>"已选中" / "Selected": what a screen reader says about a picked row.</summary>
    public string PickedStatus => isPicked ? Loc.Instance[GitStrings.RowPicked] : string.Empty;

    /// <summary>The file name only; the directory rides beside it, the tooltip carries the full path.</summary>
    public string FileName => System.IO.Path.GetFileName(Diagnostic.Path);

    /// <summary>The directory the file sits in, relative to the workspace root; empty when it has none to show.</summary>
    public string Directory
    {
        get
        {
            var directory = System.IO.Path.GetDirectoryName(Diagnostic.Path);
            if (directory is not { Length: > 0 })
            {
                return string.Empty;
            }

            if (Diagnostic.Workspace is { Length: > 0 } root
                && directory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                directory = directory[root.Length..]
                    .TrimStart(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            }

            return directory.Replace('\\', '/');
        }
    }

    public string Location => InspectorStrings.EditorLspReferenceLocation(Diagnostic.Line, Diagnostic.Column);

    /// <summary>"L12:5 — src/Forge.App/Foo.cs", the row's accessible name.</summary>
    public string Description =>
        Loc.Instance.Format(InspectorStrings.ProblemsRowDescriptionPattern, Location, Diagnostic.Path);

    /// <summary>The message, unwrapped: the row shows one line of it, this is what the tooltip carries.</summary>
    public string Message => Diagnostic.Message;

    /// <summary>The rule that produced it (<c>CS0168</c>, <c>no-unused-vars</c>), or empty when the server names none.</summary>
    public string Code => Diagnostic.Code is { Length: > 0 } code
        ? InspectorStrings.ProblemsRowCode(Diagnostic.Source, code)
        : string.Empty;

    public string SeverityText => Loc.Instance[Diagnostic.Severity switch
    {
        DiagnosticSeverity.Error => InspectorStrings.EditorLspSeverityError,
        DiagnosticSeverity.Warning => InspectorStrings.EditorLspSeverityWarning,
        DiagnosticSeverity.Information => InspectorStrings.EditorLspSeverityInformation,
        _ => InspectorStrings.EditorLspSeverityHint,
    }];

    public bool IsError => Diagnostic.Severity == DiagnosticSeverity.Error;

    public bool IsWarning => Diagnostic.Severity == DiagnosticSeverity.Warning;

    public bool IsInformation => Diagnostic.Severity == DiagnosticSeverity.Information;

    public bool IsHint => Diagnostic.Severity == DiagnosticSeverity.Hint;

    /// <summary>True while the row's directory has something to print beside the file name.</summary>
    public bool HasDirectory => Directory.Length > 0;
}
