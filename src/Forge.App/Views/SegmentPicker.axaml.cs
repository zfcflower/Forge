using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;

namespace Forge.App.Views;

/// <summary>
/// The capsule: one row of mutually exclusive segments on the pale brand tint (the appearance page's theme switch and the
/// add-project flow's mode choice are this same control). The look travels with the control - its styles are in its own
/// XAML - so a caller only sets <see cref="Labels"/> and binds <see cref="SelectedIndex"/>.
/// <para>A click moves the selection and raises <see cref="SelectionChanged"/>; nothing outside ever has to compare the
/// labels or keep a flag per segment.</para>
/// </summary>
public sealed partial class SegmentPicker : UserControl
{
    /// <summary>The segment labels, left to right. A new list rebuilds the row and keeps the selection by index, which is what a
    /// language switch needs: the words change, the chosen segment does not.</summary>
    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<SegmentPicker, IReadOnlyList<string>?>(nameof(Labels));

    /// <summary>Which segment is chosen; -1 means none. Two-way by default, so a caller's binding writes the click back.</summary>
    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SegmentPicker, int>(nameof(SelectedIndex), -1, defaultBindingMode: BindingMode.TwoWay);

    private readonly StackPanel row;

    public SegmentPicker()
    {
        InitializeComponent();
        row = this.FindControl<StackPanel>("Row")!;
    }

    /// <summary>The user picked a segment: fired after <see cref="SelectedIndex"/> moved, never for a programmatic change.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>The segment labels, left to right.</summary>
    public IReadOnlyList<string>? Labels
    {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    /// <summary>Which segment is chosen; -1 means none.</summary>
    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);

        if (change.Property == LabelsProperty)
        {
            Rebuild();
        }
        else if (change.Property == SelectedIndexProperty)
        {
            MarkChosen();
        }
    }

    /// <summary>One button per label; the row is rebuilt rather than diffed because a capsule holds two or three segments.</summary>
    private void Rebuild()
    {
        row.Children.Clear();
        var labels = Labels;
        if (labels is null)
        {
            return;
        }

        for (var index = 0; index < labels.Count; index++)
        {
            var chosen = index;
            var segment = new Button { Content = labels[index], Classes = { "capsule-segment" } };
            AutomationProperties.SetAutomationId(segment, "capsule-segment-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            segment.Click += (_, _) => Pick(chosen);
            row.Children.Add(segment);
        }

        MarkChosen();
    }

    /// <summary>Marks the class the styles paint the brand fill from; a value out of range simply marks nothing.</summary>
    private void MarkChosen()
    {
        for (var index = 0; index < row.Children.Count; index++)
        {
            row.Children[index].Classes.Set("selected", index == SelectedIndex);
        }
    }

    private void Pick(int index)
    {
        if (SelectedIndex == index)
        {
            return;
        }

        SelectedIndex = index;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
