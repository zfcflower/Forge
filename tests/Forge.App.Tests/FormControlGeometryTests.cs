using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.App.Approval;
using UserQuestion = Forge.Abstractions.UserQuestion;
using UserQuestionOption = Forge.Abstractions.UserQuestionOption;
using UserQuestionRequest = Forge.Abstractions.UserQuestionRequest;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two geometry tables of the module SPEC's 「控件形态」: every field is 28 px high on a 3 px radius, every button is
/// 32 px (medium) or 26 px (small) on a 5 px radius, and a state change swaps the fill or the line - never the size. The
/// checks below pin the numbers the prototypes draw, so a hand-written `Padding` or a reordered style block cannot move a
/// control a pixel without this failing.
/// </summary>
[Collection("forge-app-ui")]
public sealed class FormControlGeometryTests
{
    private static readonly string[] ComboChoices = ["a", "b"];
    private static readonly string[] SingleChoice = ["a"];
    private static readonly string[] AllTierNames = ["ghost", "outline", "flat", "tinted", "primary", "icon"];
    private static readonly string[] TallTierNames = ["ghost", "primary"];
    private static readonly string[] FlatTierNames = ["outline", "flat", "tinted"];
    private static readonly string[] LabelledTierNames = ["ghost", "outline", "flat", "tinted", "primary"];

    [Fact]
    public Task A_field_is_one_geometry_with_forge_fills() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "abc", PlaceholderText = "输入…" };
        var multi = new TextBox { AcceptsReturn = true, Classes = { "multiline" } };
        var combo = new ComboBox { ItemsSource = ComboChoices, SelectedIndex = 0 };
        var spinner = new NumericUpDown { Value = 1 };
        var window = Pane(new StackPanel { Children = { box, multi, combo, spinner } });

        Assert.Equal(28, box.Bounds.Height);
        Assert.Equal(new Thickness(10, 4), box.Padding);
        Assert.Equal(new CornerRadius(3), box.CornerRadius);
        Assert.Equal(13, box.FontSize);
        Assert.Same(Resource(window, "SurfaceInputBrush"), box.Background);
        Assert.Same(Resource(window, "TextPrimaryBrush"), box.Foreground);
        Assert.Same(Resource(window, "TextMutedBrush"), box.PlaceholderForeground);
        Assert.Same(Resource(window, "BorderBrush"), box.BorderBrush);

        // The multi-line field trades the one-line padding for the textarea's, and starts at 64 px.
        Assert.Equal(64, multi.Bounds.Height);
        Assert.Equal(new Thickness(8, 10), multi.Padding);

        Assert.Equal(28, combo.Bounds.Height);
        Assert.Equal(new Thickness(12, 4, 0, 4), combo.Padding);
        Assert.Equal(new CornerRadius(3), combo.CornerRadius);
        Assert.Same(Resource(window, "TextPrimaryBrush"), combo.Foreground);

        Assert.Equal(28, spinner.Bounds.Height);
        Assert.Same(Resource(window, "SurfaceInputBrush"), spinner.Background);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_field_keeps_its_line_through_hover_focus_and_error() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "abc" };
        var invalid = new TextBox { Text = "x", Classes = { "invalid" } };
        var window = Pane(new StackPanel { Children = { box, invalid } });
        var frame = Frame(box);
        var edge = Edge(box);

        // The frame is a hairline on three sides; the fourth side is the edge element, set apart from the field's bottom.
        Assert.Equal(new Thickness(1, 1, 1, 0), frame.BorderThickness);
        Assert.Same(Resource(window, "BorderBrush"), frame.BorderBrush);
        Assert.Same(Resource(window, "FieldEdgeBrush"), edge.Background);
        Assert.Equal(1, edge.Bounds.Height);
        Assert.Equal(new CornerRadius(0, 0, 3, 3), edge.CornerRadius);
        // The field is 28 px high and the 1 px edge is its bottom pixel: both are the spec's numbers, not a sum of the
        // layout's own parts.
        Assert.Equal(28, frame.Bounds.Height);
        Assert.Equal(27, edge.Bounds.Y);

        ((IPseudoClasses)box.Classes).Set(":pointerover", true);
        SharedUi.Settle(window);
        Assert.Same(Resource(window, "BorderStrongBrush"), frame.BorderBrush);

        ((IPseudoClasses)box.Classes).Set(":pointerover", false);
        box.Focus();
        SharedUi.Settle(window);
        // Focus thickens only the bottom edge; the top and the sides stay on the divider's colour.
        Assert.Same(Resource(window, "BorderBrush"), frame.BorderBrush);
        Assert.Same(Resource(window, "BrandActionBrush"), edge.Background);
        Assert.Equal(2, edge.Bounds.Height);

        // An error paints both parts red, focused or not.
        Assert.Same(Resource(window, "StatusErrorBrush"), Frame(invalid).BorderBrush);
        Assert.Same(Resource(window, "StatusErrorBrush"), Edge(invalid).Background);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// One geometry means the height is 28 whatever sits beside the field. `MinHeight` alone is not that promise: a field's
    /// default <c>VerticalAlignment</c> is <c>Stretch</c>, so the moment a row also holds something taller than a field - the
    /// 32 px button tier, most often - a `Grid` row grows to 32 and the box grows with it. That is exactly how the model
    /// catalogue's URL box and the default-context-window box ended up standing taller than every field around them while
    /// every attribute in the view stayed legal.
    /// </summary>
    [Fact]
    public Task A_field_is_28_high_even_beside_a_taller_sibling() => SharedUi.RunAsync(() =>
    {
        Control Row(Control field) => new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                field,
                new Button { Content = "x", Classes = { "ghost" }, [Grid.ColumnProperty] = 1 },
            },
        };

        // A horizontal StackPanel arranges its children at their own height, so it is the other container type a field can land
        // in beside a taller sibling - and the one where `VerticalAlignment` cannot help, because nothing is stretched.
        Control Inline(Control field) => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { field, new Button { Content = "x", Classes = { "ghost" } } },
        };

        var box = new TextBox { Text = "x" };
        var combo = new ComboBox { ItemsSource = SingleChoice, SelectedIndex = 0 };
        var number = new NumericUpDown { Value = 1 };
        var inlineBox = new TextBox { Text = "y" };
        var window = Pane(new StackPanel
        {
            Children = { Row(box), Row(combo), Row(number), Inline(inlineBox) },
        });

        // The sibling really is the taller one: without that the check below would prove nothing.
        var button = window.GetVisualDescendants().OfType<Button>().First();
        Assert.Equal(32, button.Bounds.Height);

        Assert.Equal(28, box.Bounds.Height);
        Assert.Equal(28, combo.Bounds.Height);
        Assert.Equal(28, number.Bounds.Height);
        Assert.Equal(28, inlineBox.Bounds.Height);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_field_still_edits_text_through_the_forge_template() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Width = 200, PlaceholderText = "输入…" };
        var secret = new TextBox { Width = 200, PasswordChar = '•' };
        var multi = new TextBox { Width = 200, AcceptsReturn = true, Classes = { "multiline" } };
        var window = Pane(new StackPanel { Children = { box, secret, multi } });

        // The presenter is the editor surface: it has to see the text, the caret, the selection and the mask.
        box.Text = "abc";
        box.CaretIndex = 2;
        box.SelectionStart = 1;
        box.SelectionEnd = 3;
        SharedUi.Settle(window);
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().Single(p => p.Name == "PART_TextPresenter");
        Assert.Equal("abc", presenter.Text);
        Assert.Equal(2, presenter.CaretIndex);
        Assert.Equal(1, presenter.SelectionStart);
        Assert.Equal(3, presenter.SelectionEnd);
        Assert.Equal('•', secret.GetVisualDescendants().OfType<TextPresenter>().Single(p => p.Name == "PART_TextPresenter").PasswordChar);

        // Typed text hides the placeholder, an empty box shows it again.
        var placeholder = box.GetVisualDescendants().OfType<TextBlock>().Single(p => p.Name == "PART_Placeholder");
        Assert.False(placeholder.IsVisible);
        box.Text = string.Empty;
        SharedUi.Settle(window);
        Assert.True(placeholder.IsVisible);

        // The scrolling host carries the control's padding, and a multi-line box keeps its own height.
        var scroller = box.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "PART_ScrollViewer");
        Assert.True(ScrollViewer.GetVerticalScrollBarVisibility(scroller) == Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        Assert.Equal(64, multi.Bounds.Height);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_dropdown_and_a_number_field_share_the_same_frame() => SharedUi.RunAsync(() =>
    {
        var combo = new ComboBox { ItemsSource = ComboChoices, SelectedIndex = 0, Width = 200 };
        var spinner = new NumericUpDown { Value = 10, Width = 200 };
        var window = Pane(new StackPanel { Children = { combo, spinner } });

        var comboTarget = combo.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
        var comboEdge = combo.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_EdgeLine");
        Assert.Equal(new Thickness(1, 1, 1, 0), comboTarget.BorderThickness);
        Assert.Same(Resource(window, "FieldEdgeBrush"), comboEdge.Background);
        Assert.Equal(1, comboEdge.Bounds.Height);

        // Focus is the same 2 px bottom edge every other shape draws - not a second frame element carrying Fluent's brand
        // ring. One activation language across the field, the textarea, the dropdown and the number field.
        ((IPseudoClasses)combo.Classes).Set(":focus", true);
        SharedUi.Settle(window);
        Assert.True(comboEdge.IsVisible);
        Assert.Same(Resource(window, "BrandActionBrush"), comboEdge.Background);
        Assert.Equal(2, comboEdge.Bounds.Height);
        Assert.Same(Resource(window, "BorderBrush"), comboTarget.BorderBrush);
        ((IPseudoClasses)combo.Classes).Set(":focus", false);
        SharedUi.Settle(window);
        Assert.Equal(1, comboEdge.Bounds.Height);

        // The number field: its own text box draws no frame, the stepper's edge carries the state.
        var spinnerEdge = spinner.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_EdgeLine");
        Assert.Same(Resource(window, "FieldEdgeBrush"), spinnerEdge.Background);
        var inner = spinner.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_TextBox");
        Assert.False(inner.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_EdgeLine").IsVisible);
        // The inner box draws no frame of its own, so the stepper's frame and edge are the whole field - one control.
        Assert.False(inner.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement").IsVisible);

        // (the stepper's focus edge rides on :focus-within, which a headless window does not raise; the plain field
        // above covers the focused band.)

        // The dropdown still opens, and the frame stays out of its way.
        combo.IsDropDownOpen = true;
        SharedUi.Settle(window);
        Assert.True(combo.IsDropDownOpen);
        Assert.Equal("a", combo.SelectedItem);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_button_has_two_geometries_and_four_palettes() => SharedUi.RunAsync(() =>
    {
        var buttons = new Dictionary<string, Button>();
        foreach (var name in AllTierNames)
        {
            // The icon tier carries a glyph, not a label: its box is the small tier's square (28), level with a text button.
            Control content = name == "icon" ? new Border { Width = 14, Height = 14 } : new TextBlock { Text = "按钮" };
            var button = new Button { Content = content };
            button.Classes.Add(name);
            buttons[name] = button;
        }

        var stack = new StackPanel();
        foreach (var button in buttons.Values)
        {
            stack.Children.Add(button);
        }

        var window = Pane(stack);

        foreach (var name in TallTierNames)
        {
            Assert.Equal(32, buttons[name].Bounds.Height);
            Assert.Equal(new Thickness(12, 4), buttons[name].Padding);
            Assert.Equal(14, buttons[name].FontSize);
            Assert.Equal(new CornerRadius(5), buttons[name].CornerRadius);
        }

        foreach (var name in FlatTierNames)
        {
            Assert.Equal(28, buttons[name].Bounds.Height);
            Assert.Equal(new Thickness(8, 2), buttons[name].Padding);
            Assert.Equal(13, buttons[name].FontSize);
            Assert.Equal(new CornerRadius(5), buttons[name].CornerRadius);
        }

        // The icon button is its own shape: a small-tier square (the floor both axes share) with the small radius and no
        // frame. The floor is what makes two icon buttons in a row line up; a stretched container may still widen one.
        Assert.Equal(28, buttons["icon"].MinWidth);
        Assert.Equal(28, buttons["icon"].MinHeight);
        Assert.Equal(28, buttons["icon"].Bounds.Height);
        Assert.Equal(new CornerRadius(4), buttons["icon"].CornerRadius);
        Assert.Equal(new Thickness(0), buttons["icon"].BorderThickness);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_button_state_changes_only_its_fill() => SharedUi.RunAsync(() =>
    {
        var buttons = new Dictionary<string, Button>();
        foreach (var name in LabelledTierNames)
        {
            var button = new Button { Content = "按钮" };
            button.Classes.Add(name);
            buttons[name] = button;
        }

        var stack = new StackPanel();
        foreach (var button in buttons.Values)
        {
            stack.Children.Add(button);
        }

        var window = Pane(stack);

        void AssertStates(string name, string hover, string pressed)
        {
            var presenter = buttons[name].GetVisualDescendants().OfType<ContentPresenter>()
                .First(p => p.Name == "PART_Face");
            ((IPseudoClasses)buttons[name].Classes).Set(":pointerover", true);
            SharedUi.Settle(window);
            Assert.Same(Resource(window, hover), presenter.Background);
            ((IPseudoClasses)buttons[name].Classes).Set(":pointerover", false);
            ((IPseudoClasses)buttons[name].Classes).Set(":pressed", true);
            SharedUi.Settle(window);
            Assert.Same(Resource(window, pressed), presenter.Background);
            ((IPseudoClasses)buttons[name].Classes).Set(":pressed", false);
            SharedUi.Settle(window);
        }

        // The two neutral tiers borrow the two greys, the brand tier its own three stops, the tinted tier its own tint.
        AssertStates("ghost", "SurfaceHoverBrush", "IconButtonHoverBrush");
        AssertStates("outline", "SurfaceHoverBrush", "IconButtonHoverBrush");
        AssertStates("flat", "SurfaceHoverBrush", "IconButtonHoverBrush");
        AssertStates("primary", "BrandFillHoverBrush", "BrandFillPressedBrush");
        AssertStates("tinted", "BrandTintHoverBrush", "BrandTintHoverBrush");

        window.Close();
        return Task.CompletedTask;
    });


    [Fact]
    public Task A_disabled_button_keeps_its_own_fill_edge_and_ink() => SharedUi.RunAsync(() =>
    {
        var buttons = new Dictionary<string, Button>();
        foreach (var name in LabelledTierNames)
        {
            var button = new Button { Content = "按钮" };
            button.Classes.Add(name);
            buttons[name] = button;
        }

        var stack = new StackPanel();
        foreach (var button in buttons.Values)
        {
            stack.Children.Add(button);
        }

        var window = Pane(stack);

        // Disabled is each tier at 45 %, not a fifth "disabled grey" tier: Fluent's own :disabled rule repaints the content
        // presenter - fill, edge and ink - on top of the template binding, so every tier has to name its own again. A null
        // fill or edge is the frameless value the tier draws (transparent).
        var expected = new (string Name, string? Fill, string? Ink, string? Edge)[]
        {
            ("ghost", "CardBackgroundBrush", "TextPrimaryBrush", "BorderBrush"),
            ("outline", "CardBackgroundBrush", "TextPrimaryBrush", "BorderBrush"),
            ("flat", null, "TextSecondaryBrush", null),
            ("tinted", "BrandTintBrush", "BrandActionBrush", "BrandInteractiveBrush"),
            ("primary", "BrandFillBrush", "TextOnBrandFillBrush", null),
        };

        foreach (var (name, fill, ink, edge) in expected)
        {
            var button = buttons[name];
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                .First(p => p.Name == "PART_Face");

            button.IsEnabled = false;
            SharedUi.Settle(window);

            Assert.Equal(0.45, button.Opacity);
            Assert.Equal(Colour(window, fill), Colour(presenter.Background));
            Assert.Equal(Colour(window, ink), Colour(presenter.Foreground));
            if (edge is not null)
            {
                Assert.Equal(Colour(window, edge), Colour(presenter.BorderBrush));
            }
        }

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_number_field_stacks_its_chevrons_and_still_spins() => SharedUi.RunAsync(() =>
    {
        var spinner = new NumericUpDown { Value = 10, Width = 220 };
        var window = Pane(new StackPanel { Children = { spinner } });

        var increase = spinner.GetVisualDescendants().OfType<RepeatButton>().Single(b => b.Name == "PART_IncreaseButton");
        var decrease = spinner.GetVisualDescendants().OfType<RepeatButton>().Single(b => b.Name == "PART_DecreaseButton");

        // Stacked at the trailing edge, level with the field's height, with no rule and no fill of their own.
        Assert.Equal(16, increase.Bounds.Width);
        Assert.Equal(16, decrease.Bounds.Width);
        Assert.Equal(12, increase.Bounds.Height);
        // Stacked with a 2 px gap: 12 px tall each, so the second starts one box and one gap below the first.
        Assert.Equal(increase.Bounds.Y + increase.Bounds.Height + 2, decrease.Bounds.Y);
        Assert.Same(Resource(window, "TextMutedBrush"), increase.GetVisualDescendants().OfType<PathIcon>().Single().Foreground);
        Assert.Equal(new Size(10, 6), increase.GetVisualDescendants().OfType<PathIcon>().Single().Bounds.Size);
        Assert.Equal(new Thickness(0), increase.BorderThickness);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(increase.Background).Color);

        // The theme draws the buttons itself, so the spinner has to find them by name and wire the clicks up.
        increase.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(11m, spinner.Value);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The docked question sheet keeps every action in the header: question tabs, Previous/Next and Submit all sit on the
    /// title row beside the collapse toggle at the 28 px small-button tier, while the prompt's discuss toggle stays in the
    /// body and the footer holds only the keyboard legend.
    /// </summary>
    [Fact]
    public Task A_question_sheet_shows_tabs_discuss_and_next_in_their_own_zones() => SharedUi.RunAsync(() =>
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("问题一", "要哪种做法？", [new UserQuestionOption("甲", ""), new UserQuestionOption("乙", "")]),
            new UserQuestion("问题二", "还要别的吗？", [new UserQuestionOption("丙", "")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "会话");
        var view = new QuestionPanelView { DataContext = card };
        var window = Pane(view);

        var buttons = view.GetVisualDescendants().OfType<Button>().ToArray();
        var chips = buttons.Where(button => AutomationProperties.GetAutomationId(button) == "question-chip").ToArray();
        var discuss = buttons.Single(button => AutomationProperties.GetAutomationId(button) == "question-discuss" && button.IsEffectivelyVisible);
        var next = buttons.Single(button => AutomationProperties.GetAutomationId(button) == "question-next");
        var collapse = buttons.Single(button => AutomationProperties.GetAutomationId(button) == "question-collapse");

        // The round has no skip action: no button in the sheet carries the dismiss id the card once had.
        Assert.DoesNotContain(buttons, button => AutomationProperties.GetAutomationId(button) == "question-dismiss");
        Assert.Equal(2, chips.Length);
        Assert.All(chips, chip => Assert.Equal(new Thickness(8, 3), chip.Padding));
        Assert.Equal(28, discuss.Bounds.Height);
        Assert.Equal(28, next.Bounds.Height);
        Assert.InRange(Math.Abs(CentreY(window, chips[0]) - CentreY(window, collapse)), 0, 1);
        Assert.InRange(Math.Abs(CentreY(window, next) - CentreY(window, collapse)), 0, 1);
        Assert.True(CentreY(window, collapse) < CentreY(window, discuss));
        Assert.True(LeftX(window, chips[0]) < LeftX(window, next));
        Assert.True(LeftX(window, next) < LeftX(window, collapse));
        // Only the choice rows (a ToggleButton, so a Button too) sit below the header; no action button stays at the bottom.
        Assert.All(
            buttons.Where(button => button.IsEffectivelyVisible && button is not ToggleButton),
            button => Assert.True(CentreY(window, button) <= CentreY(window, discuss), "every action button lives in the header"));

        // The last question's Submit takes Next's seat on the same row, never the footer.
        card.SelectPage(1);
        SharedUi.Settle(window);
        var submit = view.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "question-submit");
        Assert.Equal(28, submit.Bounds.Height);
        Assert.InRange(Math.Abs(CentreY(window, submit) - CentreY(window, collapse)), 0, 1);
        Assert.True(LeftX(window, submit) < LeftX(window, collapse));
        // The second page takes the Previous button left of Submit, on the same row and at the same tier.
        var previous = view.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "question-previous");
        Assert.True(previous.IsEffectivelyVisible);
        Assert.Equal(28, previous.Bounds.Height);
        Assert.InRange(Math.Abs(CentreY(window, previous) - CentreY(window, collapse)), 0, 1);
        Assert.True(LeftX(window, previous) < LeftX(window, submit));

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The docked question sheet is a card like the composer below it: a 1px outline on all four edges, rounded at RadiusMd
    /// (8), with the 2px brand line riding over the top edge and following the same arcs.
    /// </summary>
    [Fact]
    public Task The_question_sheet_is_a_rounded_bordered_card_with_a_brand_top_line() => SharedUi.RunAsync(() =>
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("问题一", "要哪种做法？", [new UserQuestionOption("甲", "")]),
        ]);
        var view = new QuestionPanelView { DataContext = new UserQuestionCardViewModel(request, "会话") };
        var window = Pane(view);

        var sheet = view.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("question-sheet"));
        var accent = view.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("question-accent"));

        Assert.Equal(new Thickness(1), sheet.BorderThickness);
        Assert.Same(Resource(sheet, "BorderBrush"), sheet.BorderBrush);
        Assert.Same(Resource(sheet, "CardBackgroundBrush"), sheet.Background);
        Assert.Equal(new CornerRadius(8), sheet.CornerRadius);

        // The brand line covers the sheet's own 1px top edge: same width, same top, same top arcs, 2px thick.
        Assert.Equal(new Thickness(0, 2, 0, 0), accent.BorderThickness);
        Assert.Same(Resource(accent, "BrandActionBrush"), accent.BorderBrush);
        Assert.Equal(new CornerRadius(8, 8, 0, 0), accent.CornerRadius);
        Assert.Equal(sheet.Bounds.Width, accent.Bounds.Width);
        Assert.Equal(2, accent.Bounds.Height);
        Assert.Equal(TopY(window, sheet), TopY(window, accent));
        Assert.Equal(LeftX(window, sheet), LeftX(window, accent));
        Assert.False(accent.IsHitTestVisible);

        window.Close();
        return Task.CompletedTask;
    });
    private static double CentreY(Window window, Control control) => TopY(window, control) + control.Bounds.Height / 2;

    private static double TopY(Window window, Control control) =>
        control.TranslatePoint(new Point(0, 0), window)?.Y ?? throw new InvalidOperationException("control is not in the window");

    private static double LeftX(Window window, Control control) =>
        control.TranslatePoint(new Point(0, 0), window)?.X ?? throw new InvalidOperationException("control is not in the window");

    /// <summary>A shown window carrying the same chrome sheet a settings page gets. The field sheet itself is application-wide
    /// sheet, so a window in this suite already has it.</summary>
    private static Window Pane(Control content)
    {
        var window = new Window { Width = 640, Height = 480, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    /// <summary>The template's frame: the matched style rules land on it, not on the TextBox's own properties.</summary>
    private static Border Frame(TextBox box) =>
        box.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement");

    /// <summary>The field's bottom edge: its own element, because one Border cannot paint four edges in two colours.</summary>
    private static Border Edge(TextBox box) =>
        box.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_EdgeLine");

    private static Color? Colour(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    /// <summary>The named resource of the window's current theme; a missing key fails here instead of comparing two nulls.</summary>
    private static object Resource(Visual anchor, string key)
    {
        Assert.True(anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value), "missing resource: " + key);
        Assert.NotNull(value);
        return value;
    }

    /// <summary>A tier's brush as a colour; a null key is the frameless value (transparent).</summary>
    private static Color? Colour(Window window, string? key) =>
        key is null ? Colors.Transparent : Colour(Resource(window, key) as IBrush);
}
