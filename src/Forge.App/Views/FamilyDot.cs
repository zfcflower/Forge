using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Forge.App.Agents;

namespace Forge.App.Views;

/// <summary>
/// The 7px dot a step wears in the drawer's merged-run list: the family's fill, or the failure edge when the step failed —
/// the same rule the bar follows, so the dot and the segment it belongs to read as one thing.
/// </summary>
internal sealed class FamilyDot : Border
{
    public static readonly StyledProperty<StepFamily> FamilyProperty =
        AvaloniaProperty.Register<FamilyDot, StepFamily>(nameof(Family));

    public static readonly StyledProperty<bool> IsErrorProperty =
        AvaloniaProperty.Register<FamilyDot, bool>(nameof(IsError));

    private string key = string.Empty;

    /// <summary>Styles select by the base type; without this the subclass matches no Border style at all.</summary>
    protected override Type StyleKeyOverride => typeof(Border);

    static FamilyDot()
    {
        FamilyProperty.Changed.AddClassHandler<FamilyDot>((dot, _) => dot.Relink());
        IsErrorProperty.Changed.AddClassHandler<FamilyDot>((dot, _) => dot.Relink());
    }

    public FamilyDot()
    {
        Width = 7;
        Height = 7;
        CornerRadius = new CornerRadius(999);
    }

    public StepFamily Family
    {
        get => GetValue(FamilyProperty);
        set => SetValue(FamilyProperty, value);
    }

    public bool IsError
    {
        get => GetValue(IsErrorProperty);
        set => SetValue(IsErrorProperty, value);
    }

    /// <summary>
    /// A row template builds the dot before it reaches a window, where no theme dictionary can answer: the bind happens when
    /// the dot is attached (and again whenever the family changes while it is on screen).
    /// </summary>
    private void Relink()
    {
        if (TopLevel.GetTopLevel(this) is null)
        {
            return;
        }

        var wanted = IsError ? "SegmentErrorEdgeBrush" : SegmentFamilies.Fill(Family);
        if (!string.Equals(wanted, key, StringComparison.Ordinal) || !IsSet(BackgroundProperty))
        {
            key = wanted;
            this.Bind(BackgroundProperty, this.GetResourceObservable(key));
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        key = string.Empty;
        Relink();
    }
}
