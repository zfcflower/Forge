using System.Collections.ObjectModel;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.IO;
using Forge.IO.Tools;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The snapshot half of the palette: it turns the source snapshots into rows, and it is the only place that starts
/// background work. Every refresh carries a generation, so an answer that arrives after the user switched source (or
/// closed the palette) is dropped instead of overwriting a newer one.
/// </summary>
internal sealed partial class PaletteViewModel
{
    /// <summary>
    /// Quiet period before a content search starts. This is UI responsiveness, not a user preference: without it every
    /// keystroke would launch a workspace-wide search, and the answers would race each other.
    /// </summary>
    private const int ContentDebounceMilliseconds = 180;

    /// <summary>Over-fetch of the content search while directories are excluded; see <see cref="ContentSearchBudget"/>.</summary>
    internal const int ExcludedSearchFactor = 4;

    private string? excludedRaw;
    private IReadOnlyList<string> excluded = [];

    /// <summary>
    /// The current source's rows for the current query; the one place every state change funnels into. A query or source
    /// change starts the selection at the best row; a rebuild that only refreshes the snapshot behind the same list (a
    /// landing refresh, a language switch) keeps the row the user had.
    /// </summary>
    private void Rebuild(bool keepSelection = false) =>
        Replace(Build(PaletteQuery.ClampLimit(preferences.PalettePerSourceLimit)), keepSelection);

    private IReadOnlyList<PaletteItem> Build(int limit) => source switch
    {
        PaletteSource.Files => BuildFiles(limit),
        PaletteSource.Content => BuildContent(limit),
        PaletteSource.Sessions => BuildSessions(limit),
        PaletteSource.History => BuildHistory(limit),
        PaletteSource.Commands => PaletteSources.Commands(host.Commands, effectiveQuery, limit),
        PaletteSource.Symbols => BuildSymbols(limit),
        _ => [],
    };

    private IReadOnlyList<PaletteItem> BuildFiles(int limit) =>
        string.IsNullOrEmpty(host.Workspace)
            ? [PaletteItem.Notice(PaletteSource.Files, PaletteStrings.PaletteNoticeNoWorkspace)]
            : PaletteSources.Files(files, effectiveQuery, limit);

    private IReadOnlyList<PaletteItem> BuildContent(int limit)
    {
        isTruncated = false;
        if (effectiveQuery.Length == 0)
        {
            return [];
        }

        if (contentProblem.Length > 0)
        {
            return [PaletteItem.Notice(PaletteSource.Content, contentProblem)];
        }

        if (!string.Equals(contentQuery, effectiveQuery, StringComparison.Ordinal))
        {
            // The answer on hand belongs to the previous query; the list stays empty until the new one lands.
            return [];
        }

        var items = PaletteSources.Content(contentResult, ExcludedDirectories(), limit, out var cut);
        isTruncated = contentResult.Truncated || cut;
        return items;
    }

    /// <summary>
    /// How many matching lines the content search asks the engine for. The engine takes no exclusion hook, so excluded
    /// directories are dropped from its answer afterwards; asking for <see cref="ExcludedSearchFactor"/> times the limit
    /// keeps a workspace whose matches mostly sit under an excluded directory from showing an empty list. Without an
    /// exclusion the budget is the limit itself.
    /// </summary>
    internal int ContentSearchBudget()
    {
        var limit = PaletteQuery.ClampLimit(preferences.PalettePerSourceLimit);
        return ExcludedDirectories().Count == 0 ? limit : limit * ExcludedSearchFactor;
    }

    private IReadOnlyList<PaletteItem> BuildSessions(int limit)
    {
        var rows = PaletteSources.Sessions(sessions, effectiveQuery, limit);
        return rows.Count == 0 && statusProblem.Length > 0
            ? [PaletteItem.Notice(PaletteSource.Sessions, statusProblem)]
            : rows;
    }

    private IReadOnlyList<PaletteItem> BuildHistory(int limit)
    {
        if (effectiveQuery.Length == 0)
        {
            return [];
        }

        if (historyProblem.Length > 0)
        {
            return [PaletteItem.Notice(PaletteSource.History, historyProblem)];
        }

        if (!string.Equals(historyQuery, effectiveQuery, StringComparison.Ordinal))
        {
            // The result on hand belongs to the previous query; keep the list empty until the new one lands.
            return [];
        }

        return PaletteSources.History(historyResult, limit);
    }

    private IReadOnlyList<PaletteItem> BuildSymbols(int limit)
    {
        if (symbols.Document.Length == 0)
        {
            return [PaletteItem.Notice(PaletteSource.Symbols, PaletteStrings.PaletteNoticeNoDocument)];
        }

        if (statusProblem.Length == 0 && symbols.Problem is { Length: > 0 } problem)
        {
            return [PaletteItem.Notice(PaletteSource.Symbols, problem)];
        }

        return statusProblem.Length > 0
            ? [PaletteItem.Notice(PaletteSource.Symbols, statusProblem)]
            : PaletteSources.Symbols(symbols, effectiveQuery, limit);
    }

    /// <summary>
    /// The directory names the content search skips: the tools page's one list, parsed with the same parser the tools use, so
    /// both searches treat the same text the same way. Re-parsed only when the setting's text changed.
    /// </summary>
    private IReadOnlyList<string> ExcludedDirectories()
    {
        var raw = preferences.ToolsIgnoredDirectories;
        if (!string.Equals(raw, excludedRaw, StringComparison.Ordinal))
        {
            excluded = ToolOptions.ParseIgnoredDirectories(raw);
            excludedRaw = raw;
        }

        return excluded;
    }

    /// <summary>
    /// Replaces the rows. With <paramref name="keepSelection"/> the old selection is carried over to the equal row of the
    /// new list (a landing refresh must not move the row under the user's finger); otherwise - and whenever the old row is
    /// gone - the first navigable row is selected, so Enter is always meaningful after a keystroke.
    /// </summary>
    private void Replace(IReadOnlyList<PaletteItem> next, bool keepSelection)
    {
        var previous = selectedItem;
        rows = next;
        itemsCollection.ReplaceAll(next);
        OnPropertyChanged(nameof(Items));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(StatusText));

        PaletteItem? kept = null;
        if (keepSelection && previous is not null)
        {
            for (var i = 0; i < next.Count; i++)
            {
                var item = next[i];
                if (item.IsNavigable && item == previous)
                {
                    kept = item;
                    break;
                }
            }
        }

        if (kept is null)
        {
            for (var i = 0; i < next.Count; i++)
            {
                var item = next[i];
                if (item.IsNavigable)
                {
                    kept = item;
                    break;
                }
            }
        }

        SetSelection(kept);
    }

    /// <summary>
    /// Selects <paramref name="item"/>. A rebuild recreates every row, so the preview is only reloaded when the new
    /// selection points somewhere else - otherwise typing would restart a file preview on every keystroke.
    /// </summary>
    private void SetSelection(PaletteItem? item)
    {
        if (ReferenceEquals(selectedItem, item))
        {
            return;
        }

        if (SameTarget(selectedItem, item))
        {
            // The same target in a row instance of the new list: point at that instance, because the old one is no longer
            // in Items and the list would then highlight nothing. The preview already shows this target, so it is not
            // reloaded.
            selectedItem = item;
            OnPropertyChanged(nameof(SelectedItem));
            return;
        }

        SelectedItem = item;
    }

    private static bool SameTarget(PaletteItem? left, PaletteItem? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Source == right.Source && left.Kind == right.Kind && left.Line == right.Line &&
            string.Equals(left.Path, right.Path, StringComparison.Ordinal) &&
            string.Equals(left.CommandId, right.CommandId, StringComparison.Ordinal) &&
            string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal) &&
            string.Equals(left.Title, right.Title, StringComparison.Ordinal);
    }

    /// <summary>Starts the snapshot refresh of <paramref name="target"/>; the cached snapshot is shown meanwhile.</summary>
    private void Refresh(PaletteSource target)
    {
        var generation = ++refreshGeneration;
        Cancel(ref refreshCts);
        statusProblem = string.Empty;
        switch (target)
        {
            case PaletteSource.Files:
                files = host.CachedFiles;
                isLoadingSnapshot = true;
                Rebuild();
                StartRefresh(
                    generation,
                    ct => host.RefreshFilesAsync(ct),
                    list => files = list,
                    static exception => PaletteStrings.PaletteNoticeFilesFailed(exception.Message));
                break;
            case PaletteSource.Sessions:
                sessions = host.CachedSessions;
                isLoadingSnapshot = true;
                Rebuild();
                StartRefresh(
                    generation,
                    ct => host.RefreshSessionsAsync(ct),
                    list => sessions = list,
                    static exception => PaletteStrings.PaletteNoticeSessionsFailed(exception.Message));
                break;
            case PaletteSource.Symbols:
                symbols = host.CachedSymbols;
                isLoadingSnapshot = true;
                Rebuild();
                StartRefresh(
                    generation,
                    ct => host.RefreshSymbolsAsync(ct),
                    snapshot => symbols = snapshot,
                    static exception =>
                    {
                        AppLogs.Editor.ZLogWarning($"palette symbols failed: {exception.Message}");
                        return PaletteStrings.PaletteNoticeSymbolsUnavailable;
                    });
                break;
            case PaletteSource.Content:
                isLoadingSnapshot = false;
                ScheduleContentSearch();
                break;
            case PaletteSource.History:
                isLoadingSnapshot = false;
                ScheduleHistorySearch();
                break;
            default:
                isLoadingSnapshot = false;
                Rebuild();
                break;
        }
    }

    private void StartRefresh<T>(
        int generation,
        Func<CancellationToken, Task<T>> fetch,
        Action<T> apply,
        Func<Exception, string> describeFailure)
    {
        var cts = new CancellationTokenSource();
        refreshCts = cts;
        _ = RefreshAsync(generation, cts, fetch, apply, describeFailure);
    }

    private async Task RefreshAsync<T>(
        int generation,
        CancellationTokenSource cts,
        Func<CancellationToken, Task<T>> fetch,
        Action<T> apply,
        Func<Exception, string> describeFailure)
    {
        try
        {
            var value = await fetch(cts.Token).ConfigureAwait(true);
            if (IsCurrent(generation, cts))
            {
                apply(value);
                statusProblem = string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // Same rule as the content search: a failure that escaped would leave the list saying "reading" forever.
            LogUnexpected("snapshot refresh", exception);
            if (IsCurrent(generation, cts))
            {
                statusProblem = describeFailure(exception);
            }
        }
        finally
        {
            if (ReferenceEquals(refreshCts, cts))
            {
                refreshCts = null;
            }

            cts.Dispose();
        }

        if (generation != refreshGeneration)
        {
            return;
        }

        isLoadingSnapshot = false;
        Rebuild(keepSelection: true);
    }

    /// <summary>Starts the debounced content search for the current query, cancelling the previous one.</summary>
    private void ScheduleContentSearch()
    {
        Cancel(ref contentCts);
        if (effectiveQuery.Length == 0)
        {
            contentResult = GrepResult.Empty;
            contentQuery = string.Empty;
            contentProblem = string.Empty;
            isTruncated = false;
            IsSearching = false;
            Rebuild();
            return;
        }

        var cts = new CancellationTokenSource();
        contentCts = cts;
        IsSearching = true;
        Rebuild();
        _ = RunContentSearchAsync(effectiveQuery, ContentSearchBudget(), cts);
    }

    private async Task RunContentSearchAsync(string query, int budget, CancellationTokenSource cts)
    {
        var completed = false;
        try
        {
            await Task.Delay(ContentDebounceMilliseconds, cts.Token).ConfigureAwait(true);
            var result = await host.SearchContentAsync(query, budget, cts.Token).ConfigureAwait(true);
            if (!cts.IsCancellationRequested)
            {
                contentResult = result;
                contentQuery = query;
                contentProblem = string.Empty;
                isTruncated = result.Truncated;
                completed = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // A fire-and-forget task: whatever escapes here is lost, so every failure - expected or not - becomes the
            // list's notice and the unexpected ones also reach the log.
            LogUnexpected("content search", exception);
            if (!cts.IsCancellationRequested)
            {
                contentResult = GrepResult.Empty;
                contentQuery = query;
                contentProblem = PaletteStrings.PaletteNoticeSearchFailed(exception.Message);
                isTruncated = false;
                completed = true;
            }
        }
        finally
        {
            var current = ReferenceEquals(contentCts, cts);
            if (current)
            {
                contentCts = null;
                IsSearching = false;
            }

            cts.Dispose();
            if (completed && current)
            {
                Rebuild();
            }
        }
    }

    /// <summary>Starts the debounced history search for the current query, cancelling the previous one.</summary>
    private void ScheduleHistorySearch()
    {
        Cancel(ref historyCts);
        if (effectiveQuery.Length == 0)
        {
            historyResult = new SessionSearchResult(Results: []);
            historyQuery = string.Empty;
            historyProblem = string.Empty;
            IsSearching = false;
            Rebuild();
            return;
        }

        var cts = new CancellationTokenSource();
        historyCts = cts;
        IsSearching = true;
        Rebuild();
        _ = RunHistorySearchAsync(effectiveQuery, PaletteQuery.ClampLimit(preferences.PalettePerSourceLimit), cts);
    }

    private async Task RunHistorySearchAsync(string query, int limit, CancellationTokenSource cts)
    {
        var completed = false;
        try
        {
            await Task.Delay(ContentDebounceMilliseconds, cts.Token).ConfigureAwait(true);
            var result = await host.SearchHistoryAsync(query, limit, cts.Token).ConfigureAwait(true);
            if (!cts.IsCancellationRequested)
            {
                historyResult = result;
                historyQuery = query;
                historyProblem = string.Empty;
                completed = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            LogUnexpected("history search", exception);
            if (!cts.IsCancellationRequested)
            {
                historyResult = new SessionSearchResult(Results: []);
                historyQuery = query;
                historyProblem = PaletteStrings.PaletteNoticeHistoryFailed(exception.Message);
                completed = true;
            }
        }
        finally
        {
            var current = ReferenceEquals(historyCts, cts);
            if (current)
            {
                historyCts = null;
                IsSearching = false;
            }

            cts.Dispose();
            if (completed && current)
            {
                Rebuild();
            }
        }
    }

    private bool IsCurrent(int generation, CancellationTokenSource cts) =>
        generation == refreshGeneration && !cts.IsCancellationRequested;

    /// <summary>The failures a search may report as a matter of course: a missing directory, a hostile file, a stopped server.</summary>
    private static bool IsExpected(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            TimeoutException or NotSupportedException;

    /// <summary>Logs a failure that is not one of the <see cref="IsExpected"/> kinds: it is shown, but it is also a bug report.</summary>
    private static void LogUnexpected(string operation, Exception exception)
    {
        if (!IsExpected(exception))
        {
            AppLogs.Shell.ZLogWarning(exception, $"palette {operation} failed unexpectedly");
        }
    }
}
