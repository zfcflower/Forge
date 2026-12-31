using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private bool _mermaidViewerOpen;
    private string _mermaidViewerSource = string.Empty;
    private bool _mermaidViewerShowSource;
    private float _mermaidViewerZoom = 1f;
    private float _mermaidViewerPanX;
    private float _mermaidViewerPanY;
    private float _mermaidViewerDragStartPanX;
    private float _mermaidViewerDragStartPanY;
    private readonly PointerDrag _mermaidViewerDrag = new();
    private readonly WheelState _mermaidViewerWheel = new(static w => MathF.Abs(w.Delta.Y) > 0.01f);

    [Command]
    private void OpenMermaidViewerBlock(long blockId) => OpenMermaidViewerFromItems(_transcriptItems, blockId);

    [Command]
    private void SubAgentOpenMermaidViewerBlock(long blockId)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            OpenMermaidViewerFromItems(sub.Items, blockId);
        }
        else
        {
            _statusMessage = "没有可用的 Mermaid 预览会话";
        }
    }

    private void OpenMermaidViewerFromItems(IReadOnlyList<ForgeTranscriptItem> items, long blockId)
    {
        if (!TryFindMermaidBlockSource(items, blockId, out var source))
        {
            _statusMessage = "找不到对应的 Mermaid 图表";
            return;
        }

        OpenMermaidViewerSource(source);
    }

    private void OpenMermaidViewerSource(string source)
    {
        _mermaidViewerSource = source;
        _mermaidViewerOpen = true;
        _mermaidViewerShowSource = false;
        _mermaidViewerZoom = 1f;
        _mermaidViewerPanX = 0f;
        _mermaidViewerPanY = 0f;
    }

    internal void OpenMermaidViewerSampleForTest()
    {
        _mermaidViewerSource = "flowchart TD\n    A[开始] --> B[渲染图表] --> C[完成]";
        _mermaidViewerOpen = true;
        _mermaidViewerShowSource = false;
        _mermaidViewerZoom = 1f;
        _mermaidViewerPanX = 0f;
        _mermaidViewerPanY = 0f;
        Invalidate();
    }

    private bool TryFindMermaidBlockSource(IReadOnlyList<ForgeTranscriptItem> items, long blockId, out string source)
    {
        source = string.Empty;
        var rowIndex = (int)((ulong)blockId >> 32) - 1;
        if (rowIndex < 0 || rowIndex >= items.Count ||
            ForgeMarkdownCache.GetOrParse(items[rowIndex], isCompaction: false, TranscriptWorkspaceRoot) is not { } doc)
        {
            return false;
        }

        return TryFindMermaidBlockSource(doc, blockId, out source);
    }

    private static bool TryFindMermaidBlockSource(MarkdownDocument doc, long blockId, out string source)
    {
        source = string.Empty;
        var low = (uint)blockId;
        string? firstMermaid = null;
        for (var i = 0; i < doc.Parts.Count; i++)
        {
            var part = doc.Parts[i];
            if (part.Kind != MarkdownPartKind.Code ||
                !string.Equals(part.Language, "mermaid", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            firstMermaid ??= part.Code;
            if ((uint)part.GetHashCode() == low)
            {
                source = part.Code;
                return true;
            }
        }

        if (firstMermaid is null)
        {
            return false;
        }

        source = firstMermaid;
        return true;
    }

    [Command]
    private void CloseMermaidViewer()
    {
        _mermaidViewerOpen = false;
        _mermaidViewerSource = string.Empty;
    }

    [Command]
    private void ToggleMermaidViewerSource() => _mermaidViewerShowSource = !_mermaidViewerShowSource;

    [Command]
    private void ZoomMermaidViewerIn() =>
        _mermaidViewerZoom = MathF.Min(3f, _mermaidViewerZoom + 0.25f);

    [Command]
    private void ZoomMermaidViewerOut() =>
        _mermaidViewerZoom = MathF.Max(0.5f, _mermaidViewerZoom - 0.25f);

    [Command]
    private void ResetMermaidViewerView()
    {
        _mermaidViewerZoom = 1f;
        _mermaidViewerPanX = 0f;
        _mermaidViewerPanY = 0f;
    }

    [Command]
    private void MermaidViewerWheel()
    {
        if (_mermaidViewerWheel.Delta.Y < 0f)
        {
            ZoomMermaidViewerIn();
        }
        else if (_mermaidViewerWheel.Delta.Y > 0f)
        {
            ZoomMermaidViewerOut();
        }
    }

    [Command]
    private void MermaidViewerDrag()
    {
        if (_mermaidViewerDrag.Phase == DragPhase.Down)
        {
            _mermaidViewerDragStartPanX = _mermaidViewerPanX;
            _mermaidViewerDragStartPanY = _mermaidViewerPanY;
        }
        else if (_mermaidViewerDrag.Phase == DragPhase.Move)
        {
            _mermaidViewerPanX = _mermaidViewerDragStartPanX + (_mermaidViewerDrag.WindowPoint.X - _mermaidViewerDrag.StartWindowPoint.X);
            _mermaidViewerPanY = _mermaidViewerDragStartPanY + (_mermaidViewerDrag.WindowPoint.Y - _mermaidViewerDrag.StartWindowPoint.Y);
        }
    }

    private void RenderMermaidViewerModal(Ui<Command> ui, ForgePalette p)
    {
        if (!_mermaidViewerOpen || _mermaidViewerSource.Length == 0)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            Loc.Instance["mermaid.diagram"],
            CloseMermaidViewerCommand,
            ForgeIcons.Close,
            subtitle: "滚轮缩放 · 拖动平移",
            width: 980f,
            id: "forge_mermaid_viewer_dialog"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 660f))
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.ForgeIconButton(
                        ForgeIcons.ZoomOut,
                        Loc.Instance["workbench.minimizePanel"],
                        ZoomMermaidViewerOutCommand,
                        size: ForgeIconButtonSize.Large,
                        tooltip: Loc.Instance["workbench.minimizePanel"],
                        disabled: _mermaidViewerZoom <= 0.5f);
                    ui.Text($"{_mermaidViewerZoom * 100f:0}%")
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextSecondary)
                        .Width(44f);
                    ui.ForgeIconButton(
                        ForgeIcons.ZoomIn,
                        Loc.Instance["viewer.zoomIn"],
                        ZoomMermaidViewerInCommand,
                        size: ForgeIconButtonSize.Large,
                        tooltip: Loc.Instance["viewer.zoomIn"],
                        disabled: _mermaidViewerZoom >= 3f);
                    ui.ForgeButton(
                        Loc.Instance["keymap.reset"],
                        ResetMermaidViewerViewCommand,
                        tier: ForgeButtonTier.Outlined,
                        size: ForgeButtonSize.Compact,
                        tooltip: "恢复 100% 并回到中心");
                    ui.Spacer();
                    ui.ForgeIconButton(
                        _mermaidViewerShowSource ? ForgeIcons.Eye : ForgeIcons.Code,
                        _mermaidViewerShowSource ? Loc.Instance["mermaid.showDiagram"] : Loc.Instance["mermaid.showSource"],
                        ToggleMermaidViewerSourceCommand,
                        size: ForgeIconButtonSize.Large,
                        tooltip: _mermaidViewerShowSource ? Loc.Instance["mermaid.showDiagram"] : Loc.Instance["mermaid.showSource"]);
                }

                if (_mermaidViewerShowSource)
                {
                    using (ui.Column()
                        .FillWidth()
                        .Height(540f)
                        .Scroll()
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        ui.CodeBlock(_mermaidViewerSource, "mermaid", ForgeTranscript.GetRichTextStyle(p));
                    }
                }
                else
                {
                    var stage = ui.Column(id: "mermaid_viewer_stage", role: Role.Group, label: "Mermaid 图表预览")
                        .FillWidth()
                        .Height(540f)
                        .Fill(p.SurfaceSubtle)
                        .Border(1f, p.Border)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Clip()
                        .Cursor(PointerCursor.Grab)
                        .OnDrag(_mermaidViewerDrag, MermaidViewerDragCommand);
                    stage.OnWheel(_mermaidViewerWheel, MermaidViewerWheelCommand);
                    using (stage)
                    {
                        using (ui.Column()
                            .FillWidth()
                            .FillHeight()
                            .ItemsCenter()
                            .Justify(Justify.Center)
                            .Translate(_mermaidViewerPanX, _mermaidViewerPanY)
                            .Scale(_mermaidViewerZoom)
                            .TransformOrigin(0.5f, 0.5f))
                        {
                            if (!ForgeMermaid.RenderViewerDiagram(ui, p, _mermaidViewerSource, 12_000_000L))
                            {
                                ui.Text(Loc.Instance["mermaid.renderFailed"])
                                    .FontSize(ForgeMetrics.FontSizeSm)
                                    .TextColor(p.TextMuted);
                            }
                        }
                    }
                }
            }
        }
    }
}
