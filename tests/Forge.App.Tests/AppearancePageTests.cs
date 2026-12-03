using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Appearance;
using Forge.App.Preferences;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The appearance page as the user sees it: the theme choice is one capsule on the pale brand tint with the brand's own
/// hairline round it, its chosen segment filled with the brand action colour at the same weight as the other two; the font
/// field holds the chain as tags; and the motion group that used to sit under them is gone.
/// </summary>
[Collection("forge-app-ui")]
public sealed class AppearancePageTests
{

    private static readonly string[] PickedFamilies = ["Consolas", "Segoe UI"];
    private static readonly string[] KeptFamily = ["Consolas"];
    private static readonly string[] FilteredFamilyOptions = ["Segoe UI"];

    [Fact]
    public Task The_theme_choice_is_one_capsule_with_a_brand_filled_segment() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences();
        using var section = Section(preferences);
        var view = new AppearanceSettingsView { DataContext = section };
        var window = Pane(view);

        var track = view.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("capsule"));
        Assert.Same(Resource(window, "BrandTintBrush"), track.Background);
        Assert.Same(Resource(window, "BrandTintBorderBrush"), track.BorderBrush);
        Assert.Equal(new Thickness(1), track.BorderThickness);
        Assert.Equal(999, track.CornerRadius.TopLeft);

        // One pixel inside the hairline, and one pixel between neighbouring segments: the chosen pill sits on the track's edge
        // rather than floating in a pale gutter, which is what makes the capsule 28 px high instead of 30.
        Assert.Equal(new Thickness(1), track.Padding);
        var row = track.GetVisualDescendants().OfType<StackPanel>().First();
        Assert.Equal(1, row.Spacing);
        Assert.Equal(28, track.Bounds.Height);

        var segments = view.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("capsule-segment"))
            .ToArray();
        Assert.Equal(3, segments.Length);
        Assert.All(segments, segment => Assert.Equal(999, segment.CornerRadius.TopLeft));
        Assert.All(segments, segment => Assert.Equal(FontWeight.Normal, segment.FontWeight));
        Assert.All(segments, segment => Assert.Equal(24, segment.Bounds.Height));

        // The default theme is the system one, so the left segment is the filled one - and the fill is its only emphasis.
        var chosen = segments[0];
        Assert.Contains("selected", chosen.Classes);
        Assert.Equal(FontWeight.Normal, chosen.FontWeight);

        var face = chosen.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name is "PART_Face" or "PART_ContentPresenter");
        Assert.Same(Resource(window, "BrandActionBrush"), face.Background);
        Assert.Same(Resource(window, "TextOnBrandBrush"), face.Foreground);

        // The ink has to sit on the presenter: Fluent's own hover and pressed rules paint that element, and a colour set on the
        // button would only be the inherited one they override - which is how a dark label once landed on the brand fill.
        window.MouseMove(Centre(window, chosen));
        SharedUi.Settle(window);
        Assert.Same(Resource(window, "TextOnBrandBrush"), face.Foreground);
        Assert.Same(Resource(window, "BrandActionBrush"), face.Background);

        window.MouseDown(Centre(window, chosen), MouseButton.Left);
        SharedUi.Settle(window);
        Assert.Same(Resource(window, "TextOnBrandBrush"), face.Foreground);
        window.MouseUp(Centre(window, chosen), MouseButton.Left);

        // An unselected segment keeps the secondary ink through hover, and only gains the tint behind it.
        var other = segments[1];
        var otherFace = other.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name is "PART_Face" or "PART_ContentPresenter");
        window.MouseMove(Centre(window, other));
        SharedUi.Settle(window);
        Assert.Same(Resource(window, "TextSecondaryBrush"), otherFace.Foreground);

        // And the switch still writes the preference: the three commands per segment are gone, so the segment's own index
        // travels back through the binding now - a page that painted a choice without storing it would forget on reopen.
        segments[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SharedUi.Settle(window);
        Assert.Equal(ThemeMode.Dark, preferences.Theme);
        Assert.Equal(2, section.ThemeIndex);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_page_has_no_motion_group_and_the_font_field_stands_empty_until_a_family_is_picked() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences { UiFontFamily = string.Empty, CodeFontFamily = string.Empty };
        using var section = Section(preferences);
        var view = new AppearanceSettingsView { DataContext = section };
        var window = Pane(view);

        // The reduce-motion switch went with the preference behind it; nothing on the page toggles it any more.
        Assert.Empty(view.GetVisualDescendants().OfType<CheckBox>());

        var field = view.GetVisualDescendants().OfType<TagField>().First();
        var frame = field.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("font-field"));
        Assert.Equal(30, frame.Bounds.Height);

        // No family in the chain: the field says how to fill it, and the line below says the system default draws the text.
        var placeholder = field.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => text.Classes.Contains("font-placeholder"));
        Assert.True(placeholder.IsVisible);
        Assert.False(string.IsNullOrWhiteSpace(placeholder.Text));

        // The dropdown arrow is the ComboBox's own chevron at 12x12, with the field's 8 px right padding as its gap.
        var caret = frame.GetVisualDescendants().OfType<PathIcon>().Single();
        Assert.Equal(new Size(12, 12), caret.Bounds.Size);
        Assert.Equal(new Thickness(5, 4, 8, 4), frame.Padding);
        Assert.Same(Resource(window, "TextMutedBrush"), caret.Foreground);

        var effective = view.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == "appearance-ui-family-effective");
        Assert.True(effective.IsVisible);
        Assert.False(string.IsNullOrWhiteSpace(effective.Text));

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_field_opens_its_picker_and_a_row_click_adds_or_drops_a_family() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences { UiFontFamily = string.Empty, CodeFontFamily = string.Empty };
        using var section = Section(preferences);
        var view = new AppearanceSettingsView { DataContext = section };
        var window = Pane(view);

        // The catalogue out of the way: the picker's wiring is what this checks, not the enumeration.
        section.Ui.SetFamilies(["Consolas", "Segoe UI"]);
        SharedUi.Settle(window);

        var field = view.GetVisualDescendants().OfType<TagField>().First();
        var frame = field.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("font-field"));
        var popup = field.GetLogicalDescendants().OfType<Popup>().Single();

        Click(window, frame);
        Assert.Contains("open", frame.Classes);
        Assert.True(popup.IsOpen);

        // The picker wears the app's one popup card: white surface, grey hairline, the button radius - not Fluent's dropdown keys.
        var card = Assert.IsType<Border>(popup.Child);
        Assert.Contains("menu-card", card.Classes);
        Assert.Same(Resource(window, "CardBackgroundBrush"), card.Background);
        Assert.Same(Resource(window, "BorderBrush"), card.BorderBrush);
        Assert.Equal(new Thickness(1), card.BorderThickness);
        Assert.Equal(new CornerRadius(5), card.CornerRadius);

        var rows = ((Control)popup.Child!).GetVisualDescendants().OfType<MenuRow>().ToArray();
        Assert.Equal(PickedFamilies, rows.Select(row => ((FontFamilyItem)row.DataContext!).Name).ToArray());

        // Picking appends the family to the chain; the row the control was built for is the one that got added.
        rows[0].RaiseEvent(new RoutedEventArgs(MenuRow.ClickEvent));
        Assert.Equal("Consolas", preferences.UiFontFamily);
        Assert.Equal(KeptFamily, section.Ui.Tags.Select(tag => tag.Name).ToArray());

        // The same row is the way back: a tag field's picker toggles (Views/TagField), so a chosen family is dropped by the
        // gesture that added it instead of only by the tag's ✕.
        SharedUi.Settle(window);
        var chosen = ((Control)popup.Child!).GetVisualDescendants().OfType<MenuRow>()
            .Single(row => ((FontFamilyItem)row.DataContext!).Name == "Consolas");
        Assert.Contains("selected", chosen.Classes);
        chosen.RaiseEvent(new RoutedEventArgs(MenuRow.ClickEvent));
        SharedUi.Settle(window);
        Assert.Equal(string.Empty, preferences.UiFontFamily);
        Assert.Empty(section.Ui.Tags);

        // The search box filters the rows without touching the chain.
        section.Ui.Filter = "sego";
        SharedUi.Settle(window);
        Assert.Equal(FilteredFamilyOptions, section.Ui.Options.Select(option => option.Name).ToArray());
        Assert.Single(((Control)popup.Child!).GetVisualDescendants().OfType<MenuRow>());

        // Closing (a light dismiss in the app) drops the open state and the plate's filter.
        popup.IsOpen = false;
        SharedUi.Settle(window);
        Assert.DoesNotContain("open", frame.Classes);
        Assert.Equal(string.Empty, section.Ui.Filter);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_picker_builds_only_the_rows_a_long_catalogue_shows() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences { UiFontFamily = string.Empty, CodeFontFamily = string.Empty };
        using var section = Section(preferences);
        var view = new AppearanceSettingsView { DataContext = section };
        var window = Pane(view);

        // A catalogue the size of a real machine's: before the list was virtualized, opening the picker materialized all of
        // it (400 rows ≈ 280 MB allocated, ~60 MB live) instead of the screenful the popup shows.
        section.Ui.SetFamilies([.. Enumerable.Range(0, 400).Select(index => $"Family {index:000}")]);
        SharedUi.Settle(window);

        var field = view.GetVisualDescendants().OfType<TagField>().First();
        var frame = field.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("font-field"));
        var popup = field.GetLogicalDescendants().OfType<Popup>().Single();
        Click(window, frame);
        SharedUi.Settle(window);

        // The list is capped as well: a scrolled catalogue holds a container per row it has shown, so the tail is reached
        // through the search box (and the footer says so).
        Assert.Equal(FontGroupViewModel.MaxOptions, section.Ui.Options.Count);
        var rows = ((Control)popup.Child!).GetVisualDescendants().OfType<MenuRow>().Count();
        Assert.InRange(rows, 1, 20);

        popup.IsOpen = false;
        window.Close();
        return Task.CompletedTask;
    });

    private static void Click(Window window, Control control)
    {
        var centre = Centre(window, control);
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
    }

    /// <summary>The control's centre in window coordinates, the space the headless input helpers navigate in.</summary>
    private static Point Centre(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        return centre!.Value;
    }

    /// <summary>A section whose font catalogue is empty: the page must stand on its own before (and without) a system list.</summary>
    private static AppearanceSettingsViewModel Section(AppPreferences preferences) =>
        new(preferences, new SystemFontCatalog(() => []));

    private static Window Pane(Control content)
    {
        var window = new Window { Width = 900, Height = 700, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    /// <summary>The named resource of the window's current theme; a missing key fails here instead of comparing two nulls.</summary>
    private static object Resource(Visual anchor, string key)
    {
        Assert.True(anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value), "missing resource: " + key);
        return value!;
    }
}
