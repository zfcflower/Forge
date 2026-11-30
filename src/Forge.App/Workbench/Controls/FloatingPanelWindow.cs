using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Forge.App.Localization;

namespace Forge.App.Workbench.Controls;

/// <summary>
/// A window of its own for one <see cref="FloatingItem"/>: a tab, or one page of the inspector's files/artifacts group with the
/// preview group on its left. The window owns only geometry and the dock button — content comes from the same view models and
/// data templates.
/// </summary>
internal sealed class FloatingPanelWindow : Window
{
    private readonly WorkbenchLayout layout;
    private readonly FloatingItem item;
    private ContentControl? tabContent;
    private ContentControl? previewContent;
    private Border? previewColumn;
    private PanelSplitter? previewSplitter;
    private PanelIconButton? dockButton;
    private TextBlock? titleLabel;
    private TabGroupModel? watchedPreview;
    private TabModel? watchedTab;
    private readonly List<TabModel> watchedPreviewTabs = [];
    private bool geometryReady;
    private int uiThread;

    public FloatingPanelWindow(WorkbenchLayout layout, FloatingItem item)
    {
        this.layout = layout;
        this.item = item;
        Title = WindowTitle;
        WindowDecorations = WindowDecorations.BorderOnly;
        // Same as the main window: without the extend hints Windows keeps a system-frame-high white band at the top.
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = -1;
        ShowInTaskbar = false;
        CanResize = true;
        MinWidth = 240;
        MinHeight = 160;
        AutomationProperties.SetAutomationId(this, "floating-" + item.Id);
        AutomationProperties.SetName(this, Title);
        WorkbenchResources.Link(this, BackgroundProperty, "WindowBackgroundBrush");

        var geometry = item.Geometry;
        Width = geometry.Width > 0 ? geometry.Width : WorkbenchMetrics.FloatingTabWidth;
        Height = geometry.Height > 0 ? geometry.Height : WorkbenchMetrics.FloatingTabHeight;
        WindowStartupLocation = geometry.IsUnplaced ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual;
        Content = BuildContent();
        PositionChanged += OnPositionChanged;
        SizeChanged += OnSizeChanged;
        layout.PropertyChanged += OnLayoutPropertyChanged;
    }

    /// <summary>True from the moment the user closes the window: the host then only drops its tracking entry.</summary>
    public bool IsClosingSelf { get; private set; }

    /// <summary>Starts closing without docking the item back; used when the workbench host goes away.</summary>
    public void CloseWithoutDocking()
    {
        IsClosingSelf = true;
        Close();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!item.Geometry.IsUnplaced)
        {
            PlaceAt(item.Geometry.X, item.Geometry.Y);
        }

        EnsureOnScreen();
        if (item.Geometry.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        geometryReady = true;
        uiThread = Environment.CurrentManagedThreadId;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        layout.PropertyChanged -= OnLayoutPropertyChanged;
        SizeChanged -= OnSizeChanged;

        if (watchedTab is not null)
        {
            watchedTab.PropertyChanged -= OnTabChanged;
            watchedTab = null;
        }

        if (watchedPreview is not null)
        {
            watchedPreview.PropertyChanged -= OnPreviewChanged;
            watchedPreview.Tabs.CollectionChanged -= OnPreviewTabsChanged;
            UnsubscribePreviewTabs();
            watchedPreview = null;
        }

        base.OnClosed(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
        {
            return;
        }

        IsClosingSelf = true;
        if (!layout.IsShuttingDown)
        {
            layout.Dock(item);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!geometryReady)
        {
            return;
        }

        if (change.Property == BoundsProperty || change.Property == WindowStateProperty)
        {
            CaptureGeometry();
        }
    }

    private Control BuildContent()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions($"{PanelChrome.TitleBarHeight},*") };
        grid.Children.Add(BuildTitleBar());
        var body = BuildPageBody();
        Grid.SetRow(body, 1);
        grid.Children.Add(body);

        // A 1 px frame around the whole floating window: with BorderOnly decorations the OS chrome is barely
        // visible, so the frame is what separates the floating panel from whatever is behind it.
        var frame = new Border { Child = grid, BorderThickness = new Thickness(1) };
        WorkbenchResources.Link(frame, Border.BorderBrushProperty, "BorderBrush");
        return frame;
    }

    private Control BuildTitleBar()
    {
        var bar = new Border
        {
            Height = PanelChrome.TitleBarHeight,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 0, 4, 0),
        };
        WorkbenchResources.Link(bar, Border.BackgroundProperty, "PanelTitleBarBrush");
        WorkbenchResources.Link(bar, Border.BorderBrushProperty, "BorderBrush");

        var label = new TextBlock
        {
            Name = "PART_Title",
            Text = Title,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        WorkbenchResources.Link(label, TextBlock.FontSizeProperty, "FontSizeBase");
        WorkbenchResources.Link(label, TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var dock = new PanelIconButton
        {
            Icon = WorkbenchIcons.Find(Application.Current, "IconDockBack"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(dock, ShellStrings.WorkbenchDockBack);
        AutomationProperties.SetAutomationId(dock, "floating-" + item.Id + "-dock");
        AutomationProperties.SetName(dock, ShellStrings.WorkbenchDockBack);
        dock.Click += OnDockClick;
        dockButton = dock;

        // A page window keeps the title row the files panel had before the group existed: the page's name, the group's tools,
        // the dock button - the preview column beside it already says which page this is.
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        content.Children.Add(label);
        titleLabel = label;
        if (item.Tab.Group is { } owner)
        {
            var tools = new ItemsControl
            {
                ItemsSource = owner.HeaderTools,
                ItemTemplate = new HeaderToolTemplate(),
                Margin = new Thickness(0, 0, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 2,
                }),
            };
            Grid.SetColumn(tools, 1);
            content.Children.Add(tools);
        }

        Grid.SetColumn(dock, 2);
        content.Children.Add(dock);
        bar.Child = content;

        // The window drops the system title bar, so this bar is what drags it and what a double click maximizes.
        bar.PointerPressed += OnTitleBarPointerPressed;
        return bar;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e) => WindowCaption.Handle(this, e);

    /// <summary>
    /// The window's body: the page on the right and, when it rode along, the preview column on the left. A tab that did not take
    /// the preview column fills the window on its own, with no empty gap where that column would be.
    /// </summary>
    private Control BuildPageBody()
    {
        tabContent = new ContentControl
        {
            Content = item.Tab.Content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        item.Tab.PropertyChanged += OnTabChanged;
        watchedTab = item.Tab;

        if (item.PreviewTabs is not { } preview)
        {
            return tabContent;
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"Auto,{WorkbenchMetrics.PanelSplitterWidth},*") };

        previewContent = new ContentControl
        {
            Content = preview.ActiveTab?.Content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        var strip = new PanelTabStrip { Layout = layout, Group = preview, Height = PanelChrome.TitleBarHeight };
        var column = new Grid { RowDefinitions = new RowDefinitions($"{PanelChrome.TitleBarHeight},*") };
        column.Children.Add(strip);
        Grid.SetRow(previewContent, 1);
        column.Children.Add(previewContent);

        previewColumn = new Border
        {
            Child = column,
            IsVisible = preview.HasDockedTab,
        };
        grid.Children.Add(previewColumn);

        preview.PropertyChanged += OnPreviewChanged;
        preview.Tabs.CollectionChanged += OnPreviewTabsChanged;
        watchedPreview = preview;
        SubscribePreviewTabs(preview.Tabs);
        RefreshPreviewWidth();

        Grid.SetColumn(tabContent, 2);
        grid.Children.Add(tabContent);

        // The line between the preview and the page is the same splitter the docked inspector uses: it draws the 1 px line
        // itself and the drag writes the shared PreviewWidth, so both hosts agree on that width. It stays the last child and is
        // centred in the 1 px column, so its 6 px hit band lies over both neighbours and takes the press as the docked one does,
        // without pushing the columns apart.
        previewSplitter = new PanelSplitter
        {
            Layout = layout,
            Kind = PanelSplitterKind.Preview,
            PreviewOnLeft = true,
            IsVisible = preview.HasDockedTab,
            Width = WorkbenchMetrics.SplitterHitWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(previewSplitter, 1);
        grid.Children.Add(previewSplitter);

        return grid;
    }

    /// <summary>
    /// Width of the preview column, clamped the way the docked inspector clamps it but against this window's own width; the
    /// splitter next to it is fed the same length, so a drag in this window moves the column the same way it does in the
    /// inspector.
    /// </summary>
    private void RefreshPreviewWidth()
    {
        if (previewColumn is null)
        {
            return;
        }

        var track = ClientSize.Width > 0 ? ClientSize.Width : Width;
        previewColumn.Width = RegionPresenter.PreviewColumnWidth(layout, track, filesColumnVisible: true);
        if (previewSplitter is not null)
        {
            previewSplitter.TrackLength = track;
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => RefreshPreviewWidth();

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkbenchLayout.PreviewWidth))
        {
            RefreshPreviewWidth();
        }
    }

    private void OnDockClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        layout.Dock(item);
    }

    /// <summary>
    /// The dock button's text and the window's own title are built in code, so this window reads them again on a language
    /// switch; a tab's title is content and is left as it is.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        Title = WindowTitle;
        AutomationProperties.SetName(this, WindowTitle);

        if (dockButton is { } button)
        {
            ToolTip.SetTip(button, ShellStrings.WorkbenchDockBack);
            AutomationProperties.SetName(button, ShellStrings.WorkbenchDockBack);
        }

        if (titleLabel is not null)
        {
            titleLabel.Text = WindowTitle;
        }
    }

    private string WindowTitle => item.Tab.Title;

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(TabModel.Title))
        {
            Title = tab.Title;
            AutomationProperties.SetName(this, tab.Title);
            if (titleLabel is not null)
            {
                // The row's own label is what the user reads: a language switch retitles the tab and this window has to follow.
                titleLabel.Text = tab.Title;
            }
        }

        if (tabContent is not null && e.PropertyName == nameof(TabModel.Content))
        {
            tabContent.Content = tab.Content;
        }
    }

    private void OnPreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (previewContent is not null && watchedPreview is not null && e.PropertyName == nameof(TabGroupModel.ActiveTab))
        {
            previewContent.Content = watchedPreview.ActiveTab?.Content;
        }
    }

    private void OnPreviewTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                SubscribePreviewTabs(e.NewItems);
                break;
            case NotifyCollectionChangedAction.Remove:
                UnsubscribePreviewTabs(e.OldItems);
                break;
            case NotifyCollectionChangedAction.Replace:
                UnsubscribePreviewTabs(e.OldItems);
                SubscribePreviewTabs(e.NewItems);
                break;
            case NotifyCollectionChangedAction.Reset:
                UnsubscribePreviewTabs();
                SubscribePreviewTabs(watchedPreview?.Tabs);
                break;
        }

        RefreshPreviewVisibility();
    }

    private void OnPreviewTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabModel.IsFloating))
        {
            RefreshPreviewVisibility();
        }
    }

    private void RefreshPreviewVisibility()
    {
        if (previewColumn is not null && watchedPreview is not null)
        {
            previewColumn.IsVisible = watchedPreview.HasDockedTab;
            if (previewSplitter is not null)
            {
                previewSplitter.IsVisible = previewColumn.IsVisible;
            }
        }
    }

    private void SubscribePreviewTabs(IList? tabs)
    {
        if (tabs is null)
        {
            return;
        }

        for (var i = 0; i < tabs.Count; i++)
        {
            if (tabs[i] is TabModel tab)
            {
                tab.PropertyChanged += OnPreviewTabChanged;
                watchedPreviewTabs.Add(tab);
            }
        }
    }

    private void UnsubscribePreviewTabs(IList? tabs)
    {
        if (tabs is null)
        {
            return;
        }

        for (var i = 0; i < tabs.Count; i++)
        {
            if (tabs[i] is TabModel tab)
            {
                tab.PropertyChanged -= OnPreviewTabChanged;
                watchedPreviewTabs.Remove(tab);
            }
        }
    }

    private void UnsubscribePreviewTabs()
    {
        for (var i = 0; i < watchedPreviewTabs.Count; i++)
        {
            watchedPreviewTabs[i].PropertyChanged -= OnPreviewTabChanged;
        }

        watchedPreviewTabs.Clear();
    }

    private void OnPositionChanged(object? sender, PixelPointEventArgs e) => CaptureGeometry();

    private void PlaceAt(double x, double y)
    {
        var scaling = ScreenScalingAt(x, y);
        Position = new PixelPoint((int)Math.Round(x * scaling), (int)Math.Round(y * scaling));
    }

    private double ScreenScalingAt(double x, double y)
    {
        var screens = Screens;
        if (screens is null)
        {
            return 1;
        }

        var current = RenderScaling > 0 ? RenderScaling : 1;
        var point = new PixelPoint((int)Math.Round(x * current), (int)Math.Round(y * current));
        var screen = screens.ScreenFromPoint(point) ?? screens.Primary;
        return screen is { Scaling: > 0 } ? screen.Scaling : 1;
    }

    /// <summary>Moves the window onto the owner's screen when its rectangle misses every working area.</summary>
    private void EnsureOnScreen()
    {
        if (Screens is not { } screens)
        {
            return;
        }

        var geometry = item.Geometry;
        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        var rect = new Rect(
            double.IsNaN(geometry.X) ? Position.X / scaling : geometry.X,
            double.IsNaN(geometry.Y) ? Position.Y / scaling : geometry.Y,
            Width,
            Height);
        for (var i = 0; i < screens.All.Count; i++)
        {
            if (WorkingAreaOf(screens.All[i]).Intersects(rect))
            {
                return;
            }
        }

        var ownerScreen = Owner is { } owner ? screens.ScreenFromWindow(owner) : null;
        var target = ownerScreen ?? screens.Primary;
        if (target is null)
        {
            return;
        }

        var area = WorkingAreaOf(target);
        var targetScaling = target.Scaling > 0 ? target.Scaling : 1;
        var x = area.X + ((area.Width - Width) / 2);
        var y = area.Y + ((area.Height - Height) / 2);
        Position = new PixelPoint((int)Math.Round(x * targetScaling), (int)Math.Round(y * targetScaling));
        item.Geometry = new FloatGeometry(x, y, geometry.Width, geometry.Height, geometry.IsMaximized);
    }

    private static Rect WorkingAreaOf(Screen screen)
    {
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1;
        var area = screen.WorkingArea;
        return new Rect(area.X / scaling, area.Y / scaling, area.Width / scaling, area.Height / scaling);
    }

    private void CaptureGeometry()
    {
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        var geometry = item.Geometry;
        var maximized = WindowState == WindowState.Maximized;
        var scaling = RenderScaling > 0 ? RenderScaling : 1;
        var x = geometry.X;
        var y = geometry.Y;
        var width = geometry.Width;
        var height = geometry.Height;
        if (!maximized)
        {
            var position = Position;
            x = position.X / scaling;
            y = position.Y / scaling;
            if (Bounds.Width > 0)
            {
                width = Bounds.Width;
            }

            if (Bounds.Height > 0)
            {
                height = Bounds.Height;
            }
        }

        var next = new FloatGeometry(x, y, width, height, maximized);
        if (next != geometry)
        {
            item.Geometry = next;
        }
    }
}
