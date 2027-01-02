using System.Text;
using CushtyUI;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const float MainTitleBarHeight = 28f;

    private bool _mainDockMinimized;
    private readonly HashSet<string> _floatingMainTabIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _floatingMainTabLines = new(StringComparer.Ordinal);

    private bool IsMainGroupMinimizableNow() => IsBottomGroupVisibleForLayout();

    private bool IsMainGroupMinimizedNow() =>
        IsMainGroupMinimizableNow() && _mainDockMinimized;

    private void NormalizeMainGroupState()
    {
        if (!IsMainGroupMinimizableNow())
        {
            _mainDockMinimized = false;
        }
    }

    private void NormalizeActiveMainTab()
    {
        if (_homePageActive && _activeTabIndex < 0)
        {
            return;
        }

        if (_tabs.Count == 0)
        {
            _activeTabIndex = -1;
            return;
        }

        if (_activeTabIndex >= 0 &&
            _activeTabIndex < _tabs.Count &&
            !_floatingMainTabIds.Contains(_tabs[_activeTabIndex].Id))
        {
            _homePageActive = false;
            return;
        }

        var start = Math.Clamp(_activeTabIndex, 0, _tabs.Count - 1);
        var chosen = -1;
        for (var i = start; i < _tabs.Count; i++)
        {
            if (!_floatingMainTabIds.Contains(_tabs[i].Id))
            {
                chosen = i;
                break;
            }
        }

        if (chosen < 0)
        {
            for (var i = start - 1; i >= 0; i--)
            {
                if (!_floatingMainTabIds.Contains(_tabs[i].Id))
                {
                    chosen = i;
                    break;
                }
            }
        }

        _activeTabIndex = chosen;
        if (chosen >= 0)
        {
            _homePageActive = false;
        }
    }

    private WorkbenchTab? GetActiveMainTab()
    {
        NormalizeActiveMainTab();
        return _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex] : null;
    }

    private int FindMainTabIndexById(string tabId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (string.Equals(_tabs[i].Id, tabId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private int FindNeighbourDockedMainTab(int fromIndex)
    {
        for (var i = fromIndex + 1; i < _tabs.Count; i++)
        {
            if (!_floatingMainTabIds.Contains(_tabs[i].Id))
            {
                return i;
            }
        }

        for (var i = fromIndex - 1; i >= 0; i--)
        {
            if (!_floatingMainTabIds.Contains(_tabs[i].Id))
            {
                return i;
            }
        }

        return -1;
    }

    [Command]
    private void ToggleMainGroupMinimize()
    {
        if (!IsMainGroupMinimizableNow())
        {
            _mainDockMinimized = false;
            return;
        }

        _mainDockMinimized = !_mainDockMinimized;
    }

    [Command]
    private void FloatActiveMainTab()
    {
        NormalizeActiveMainTab();
        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
        {
            return;
        }

        FloatMainTabAt(_activeTabIndex);
    }

    [Command]
    private void FloatMainTabFromMenu(int index)
    {
        _contextMenuTabIndex = -1;
        FloatMainTabAt(index);
    }

    private void FloatMainTabAt(int index)
    {
        if (index < 0 || index >= _tabs.Count)
        {
            return;
        }

        var tab = _tabs[index];
        if (!_floatingMainTabIds.Add(tab.Id))
        {
            var existing = new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tab.Id);
            if (_floatingItemWindows.TryGetValue(existing, out var open))
            {
                open.Raise();
            }

            return;
        }

        if (tab.Kind != WorkbenchTabKind.Conversation)
        {
            _floatingMainTabLines[tab.Id] = BuildFloatingMainTabLines();
        }

        if (index == _activeTabIndex)
        {
            var next = FindNeighbourDockedMainTab(index);
            _activeTabIndex = next;
            if (next >= 0)
            {
                ActivateSessionForActiveMainTab();
                ScrollIntoView(_tabs[next].Id);
            }
        }

        if (!OpenFloatingItemWindow(new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tab.Id), 900f, 640f))
        {
            Invalidate();
            return;
        }

        _statusMessage = Loc.Instance.Format("workbench.bottom.tabFloated", tab.Title);
        Invalidate();
    }

    private List<string> BuildFloatingMainTabLines()
    {
        var lines = new List<string>();
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (string.IsNullOrEmpty(item.Text))
            {
                continue;
            }

            var builder = new StringBuilder(item.Text.Length + 6);
            if (item.Kind == ForgeTranscriptRowKind.UserMessage)
            {
                builder.Append("你: ");
            }
            else if (item.Kind != ForgeTranscriptRowKind.AssistantResponse &&
                     !string.IsNullOrEmpty(item.AuthorLabel))
            {
                builder.Append(item.AuthorLabel).Append(": ");
            }

            builder.Append(item.Text);
            lines.Add(builder.ToString());
        }

        return lines;
    }

    private void RenderFloatingMainTab(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item)
    {
        var mainIdx = FindMainTabIndexById(item.TabId);
        if (mainIdx >= 0 && _tabs[mainIdx].Kind == WorkbenchTabKind.Conversation)
        {
            RenderFloatingConversationTab(ui, p, item, _tabs[mainIdx]);
            return;
        }

        _floatingMainTabLines.TryGetValue(item.TabId, out var lines);
        using (ui.Column(id: "floating_main_tab_text")
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Pad(16f)
            .Gap(10f)
            .Fill(p.CardBg)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true)
            .Selectable(true)
            .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand("floating_main_tab_text")))
        {
            if (lines is null || lines.Count == 0)
            {
                ui.Text(Loc.Instance["workbench.bottom.emptyTab"])
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextMuted);
            }
            else
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    ui.Text(lines[i], id: i)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Wrap();
                }
            }
        }
    }

    private void DockFloatingMainTab(string tabId)
    {
        _floatingMainTabIds.Remove(tabId);
        _floatingMainTabLines.Remove(tabId);
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tabId);
        _floatingCommandContexts.Remove(item);
        _floatingComposerControls.Remove(item);
        _floatingComposerControlSessions.Remove(item);
        var index = FindMainTabIndexById(tabId);
        if (index >= 0)
        {
            _activeTabIndex = index;
            _previewPaneActive = false;
            ActivateSessionForActiveMainTab();
            ScrollIntoView(_tabs[index].Id);
        }

        _statusMessage = Loc.Instance["workbench.dockBack"];
        Invalidate();
    }

    private void ClearFloatingMainTabs()
    {
        _floatingMainTabIds.Clear();
        _floatingMainTabLines.Clear();
        _floatingCommandContexts.Clear();
        _floatingComposerControls.Clear();
        _floatingComposerControlSessions.Clear();
    }
}
