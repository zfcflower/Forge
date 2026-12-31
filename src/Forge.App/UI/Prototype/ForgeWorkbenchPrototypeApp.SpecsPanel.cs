using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly List<ForgeSpecTreeNode> _specTreeNodes = [];
    private readonly List<ForgeSpecTreeNode> _allSpecNodes = [];
    private readonly List<ForgeSpecTreeNode> _specRootNodes = [];
    private readonly Dictionary<string, List<ForgeSpecTreeNode>> _specChildrenById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSpecIds = new(StringComparer.Ordinal);
    private string _specSummaryText = string.Empty;
    private string? _specProjectRoot;
    private int _specSummaryCount = -1;
    private long _specLoadGeneration;

    private static string FormatSpecSummary(int count) => InspectorStrings.SpecCount(count);

    private void RefreshSpecSummaryText()
    {
        if (_specSummaryCount >= 0)
        {
            _specSummaryText = FormatSpecSummary(_specSummaryCount);
        }
        else if (_specProjectRoot is null && _specSummaryText.Length > 0)
        {
            _specSummaryText = Loc.Instance["spec.noProject"];
        }
    }

    private void RebuildVisibleSpecNodes()
    {
        _specTreeNodes.Clear();
        for (var i = 0; i < _specRootNodes.Count; i++)
        {
            AppendVisibleSpecNode(_specRootNodes[i], 0);
        }
    }

    private void AppendVisibleSpecNode(ForgeSpecTreeNode node, int depth)
    {
        node.Depth = depth;
        _specTreeNodes.Add(node);
        if (!node.IsGroup || !node.IsExpanded)
        {
            return;
        }

        if (_specChildrenById.TryGetValue(node.Id, out var children))
        {
            for (var i = 0; i < children.Count; i++)
            {
                AppendVisibleSpecNode(children[i], depth + 1);
            }
        }
    }

    private string? ActiveProjectRootPath()
    {
        if (_activeLiveSession is not { } session || string.IsNullOrWhiteSpace(session.WorkspacePath))
        {
            return null;
        }

        var sessionPath = Path.GetFullPath(session.WorkspacePath);
        string? best = null;
        var bestLength = -1;
        for (var i = 0; i < _liveProjects.Count; i++)
        {
            var root = _liveProjects[i].RootPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!sessionPath.StartsWith(fullRoot, comparison))
            {
                continue;
            }

            if (sessionPath.Length != fullRoot.Length
                && sessionPath[fullRoot.Length] != Path.DirectorySeparatorChar
                && sessionPath[fullRoot.Length] != Path.AltDirectorySeparatorChar)
            {
                continue;
            }

            if (fullRoot.Length > bestLength)
            {
                bestLength = fullRoot.Length;
                best = root;
            }
        }

        if (best is not null)
        {
            return best;
        }

        if (_selectedSessionIndex >= 0 && _selectedSessionIndex < _sessions.Count)
        {
            var sessionId = _sessions[_selectedSessionIndex].Id;
            for (var i = 0; i < _liveSessions.Count; i++)
            {
                if (!string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                var projectId = _liveSessions[i].ProjectId;
                for (var p = 0; p < _liveProjects.Count; p++)
                {
                    if (string.Equals(_liveProjects[p].Id, projectId, StringComparison.Ordinal))
                    {
                        return _liveProjects[p].RootPath;
                    }
                }
            }
        }

        return null;
    }

    private void LoadLiveSpecTreeForActiveSession()
    {
        var root = ActiveProjectRootPath();
        var sameRoot = root is { Length: > 0 } && string.Equals(
            _specProjectRoot,
            root,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (!sameRoot)
        {
            Interlocked.Increment(ref _specLoadGeneration);
            _collapsedSpecIds.Clear();
            _allSpecNodes.Clear();
            _specRootNodes.Clear();
            _specChildrenById.Clear();
            _specTreeNodes.Clear();
            _specSummaryText = string.Empty;
            _specSummaryCount = -1;
        }

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            Interlocked.Increment(ref _specLoadGeneration);
            _specProjectRoot = string.IsNullOrWhiteSpace(root) ? null : root;
            _allSpecNodes.Clear();
            _specRootNodes.Clear();
            _specChildrenById.Clear();
            _specTreeNodes.Clear();
            _specSummaryCount = -1;
            _specSummaryText = Loc.Instance["spec.noProject"];
            return;
        }

        var gen = Interlocked.Increment(ref _specLoadGeneration);
        _specProjectRoot = root;
        BeginBackgroundLoad();
        _ = Task.Run(async () =>
        {
            var scheduled = false;
            try
            {
                var graph = new SpecGraph(root);
                var summaries = await graph.ListAllAsync().ConfigureAwait(false);
                var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
                for (var i = 0; i < summaries.Count; i++)
                {
                    var view = await graph.GetAsync(summaries[i].Id).ConfigureAwait(false);
                    parents[summaries[i].Id] = view?.Frontmatter.Parent;
                }

                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (gen != Interlocked.Read(ref _specLoadGeneration))
                    {
                        return;
                    }

                    ApplyLiveSpecTree(root, summaries, parents);
                });
                scheduled = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (gen != Interlocked.Read(ref _specLoadGeneration))
                    {
                        return;
                    }

                    _allSpecNodes.Clear();
                    _specRootNodes.Clear();
                    _specChildrenById.Clear();
                    _specTreeNodes.Clear();
                    _specSummaryCount = -1;
                    _specSummaryText = ex.Message;
                });
                scheduled = true;
            }
            finally
            {
                if (!scheduled)
                {
                    EndBackgroundLoad();
                }
            }
        });
    }

    private void ApplyLiveSpecTree(
        string root,
        IReadOnlyList<SpecNodeSummary> summaries,
        Dictionary<string, string?> parents)
    {
        _allSpecNodes.Clear();
        _specRootNodes.Clear();
        _specChildrenById.Clear();
        _specTreeNodes.Clear();

        var byId = new Dictionary<string, ForgeSpecTreeNode>(StringComparer.Ordinal);
        var childCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < summaries.Count; i++)
        {
            var summary = summaries[i];
            if (parents.TryGetValue(summary.Id, out var parent) && !string.IsNullOrEmpty(parent))
            {
                childCounts[parent] = childCounts.TryGetValue(parent, out var count) ? count + 1 : 1;
            }
        }

        for (var i = 0; i < summaries.Count; i++)
        {
            var summary = summaries[i];
            var hasChildren = childCounts.TryGetValue(summary.Id, out var count) && count > 0;
            var isExpanded = hasChildren && !_collapsedSpecIds.Contains(summary.Id);
            var node = new ForgeSpecTreeNode
            {
                Id = summary.Id,
                Title = string.IsNullOrWhiteSpace(summary.Title) ? summary.Id : summary.Title,
                StatusBadge = summary.Status == SpecStatus.Active ? string.Empty : SpecStatuses.Name(summary.Status),
                Depth = 0,
                IsGroup = hasChildren,
                IsExpanded = isExpanded,
                FullPath = Path.Combine(root, summary.Path.Replace('/', Path.DirectorySeparatorChar)),
                RelativePath = summary.Path,
            };
            byId[summary.Id] = node;
            _allSpecNodes.Add(node);
        }

        for (var i = 0; i < summaries.Count; i++)
        {
            var node = byId[summaries[i].Id];
            if (parents.TryGetValue(node.Id, out var parentId)
                && !string.IsNullOrEmpty(parentId)
                && byId.TryGetValue(parentId, out var parentNode))
            {
                if (!_specChildrenById.TryGetValue(parentNode.Id, out var children))
                {
                    children = [];
                    _specChildrenById[parentNode.Id] = children;
                }

                children.Add(node);
            }
            else
            {
                _specRootNodes.Add(node);
            }
        }

        _specSummaryCount = summaries.Count;
        _specSummaryText = FormatSpecSummary(summaries.Count);
        RebuildVisibleSpecNodes();
    }

    [Command]
    private void RefreshSpecs() => LoadLiveSpecTreeForActiveSession();

    [Command]
    private void ToggleSpecNode(int index)
    {
        if (index < 0 || index >= _specTreeNodes.Count)
        {
            return;
        }

        var node = _specTreeNodes[index];
        if (!node.IsGroup)
        {
            return;
        }

        node.IsExpanded = !node.IsExpanded;
        if (node.IsExpanded)
        {
            _collapsedSpecIds.Remove(node.Id);
        }
        else
        {
            _collapsedSpecIds.Add(node.Id);
        }

        RebuildVisibleSpecNodes();
    }

    [Command]
    private void OpenSpecNode(int index)
    {
        if (index < 0 || index >= _specTreeNodes.Count)
        {
            return;
        }

        var node = _specTreeNodes[index];
        if (node.FullPath is { Length: > 0 } fullPath && node.RelativePath is { Length: > 0 } relativePath)
        {
            OpenCodeFileTab(fullPath, relativePath);
            return;
        }

        _selectedSpecNodeId = node.Id;
        var fallbackRel = "docs/specs/" + node.Title;
        var rootDir = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var fallbackFull = string.IsNullOrEmpty(rootDir) ? fallbackRel : Path.Combine(rootDir, fallbackRel);
        if (!File.Exists(fallbackFull))
        {
            _statusMessage = "规格文件尚未创建：" + fallbackRel;
            return;
        }

        OpenCodeFileTab(fallbackFull, fallbackRel);
    }

    [Command]
    private void CollapseAllSpecTree()
    {
        var anyExpanded = false;
        for (var i = 0; i < _allSpecNodes.Count; i++)
        {
            var node = _allSpecNodes[i];
            if (node.IsGroup && node.IsExpanded)
            {
                anyExpanded = true;
                break;
            }
        }

        for (var i = 0; i < _allSpecNodes.Count; i++)
        {
            var node = _allSpecNodes[i];
            if (!node.IsGroup)
            {
                continue;
            }

            node.IsExpanded = !anyExpanded;
            if (node.IsExpanded)
            {
                _collapsedSpecIds.Remove(node.Id);
            }
            else
            {
                _collapsedSpecIds.Add(node.Id);
            }
        }

        RebuildVisibleSpecNodes();
        _statusMessage = anyExpanded ? "已折叠全部规格分组" : "已展开全部规格分组";
    }

    private void RenderSpecsPanelContent(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f).Pad(new Edges(8f, 8f, 8f, 8f)))
        {
            using (ui.Row().FillWidth().Height(28f).Gap(6f).ItemsCenter())
            {
                ui.Text(_specSummaryText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                var canRefresh = _specProjectRoot is { Length: > 0 };
                ui.ForgeIconButton(ForgeIcons.Refresh, Loc.Instance["spec.refresh.name"], RefreshSpecsCommand, size: ForgeIconButtonSize.Large, disabled: !canRefresh, tooltip: Loc.Instance["extensions.settings.refresh"], id: "refresh-specs");
            }

            if (_specTreeNodes.Count == 0)
            {
                return;
            }

            using (var list = ui.Column()
                .Grow()
                .MinHeight(0f)
                .Virtualize(_specTreeNodes.Count, 26f)
                .Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                var window = list.RowsOnScreen;
                for (var i = window.First; i < window.End; i++)
                {
                    var node = _specTreeNodes[i];
                    ui.RenderForgeSpecTreeRow(
                        node.Id,
                        node,
                        OpenSpecNodeCommand(i),
                        ToggleSpecNodeCommand(i));
                }
            }
        }
    }
}
