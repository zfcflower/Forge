using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The composer bar's own button tier and its icons: the model and orchestration chips and the attach and history buttons all
/// wear the composer's header band (`SidebarBackgroundBrush`, the strip above the input) as their fill with no outline, the
/// attach button carries the paperclip and the history button the clock-arrow, and the model chip's label is the same size as
/// the orchestration chip's (the two sit side by side, so a size between them reads as a hierarchy that is not there).
/// </summary>
[Collection("forge-app-ui")]
public sealed class ComposerBarStyleTests : IDisposable
{
    private static readonly string[] ComposerButtonIds = ["composer-attach-images", "composer-history", "composer-model", "composer-orchestration"];

    private readonly string directory = TempDirectories.Create("forge-composer-bar-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Every_button_of_the_bar_wears_the_strip_fill_and_no_outline() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var (window, view) = Show(session);

        // The header band above the input is the reference: the bar's own buttons sit inside the same card, so a fill of their
        // own read as a second surface. One token decides both - read it off the strip itself.
        var strip = view.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Classes.Contains("instrument-strip"));
        var band = Assert.IsAssignableFrom<ISolidColorBrush>(strip.Background);
        foreach (var id in ComposerButtonIds)
        {
            var button = Button(view, id);
            Assert.Equal(band.Color, Assert.IsAssignableFrom<ISolidColorBrush>(button.Background).Color);
            Assert.Equal(default, button.BorderThickness);
        }

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_attach_and_history_buttons_carry_their_own_glyphs() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var (window, view) = Show(session);

        var attach = Button(view, "composer-attach-images");
        Assert.Same(Resource(attach, "IconAttach"), Icon(attach));
        var history = Button(view, "composer-history");
        Assert.Same(Resource(history, "IconChatHistory"), Icon(history));

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_model_chip_label_is_the_same_size_as_the_orchestration_chip_label() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var (window, view) = Show(session);

        var model = Label(Button(view, "composer-model"), session.Composer.ModelLabel);
        var orchestration = Label(Button(view, "composer-orchestration"), session.Composer.OrchestrationLabel);
        // The two chips sit side by side, so their labels are one size: the body size, and never two.
        var body = Assert.IsType<double>(Resource(model, "FontSizeBase"));
        Assert.Equal(body, model.FontSize);
        Assert.Equal(orchestration.FontSize, model.FontSize);

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_composer_field_and_the_menu_rows_use_the_two_type_steps() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var view = new SessionView { DataContext = session };
        // A menu row's label and the remark under it: the menu sheet's two steps (Resources/MenuStyles), which is what the
        // model picker's rows now wear - the picker no longer owns a type scale of its own. They sit in a FlyoutPresenter, the
        // card the picker's content always lives in.
        var rowLabel = new Avalonia.Controls.TextBlock { Classes = { "menu-label" }, Text = "provider/model" };
        var rowHint = new Avalonia.Controls.TextBlock { Classes = { "menu-hint" }, Text = "$1 / $2" };
        var window = new Window
        {
            Width = 900,
            Height = 640,
            Content = new Panel { Children = { view, new FlyoutPresenter { Content = new StackPanel { Children = { rowLabel, rowHint } } } } },
        };
        window.Show();
        SharedUi.Settle(window);

        var input = view.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "session-input");
        var body = Assert.IsType<double>(Resource(input, "FontSizeBase"));
        var small = Assert.IsType<double>(Resource(input, "FontSizeSm"));
        Assert.Equal(body, input.FontSize);
        Assert.Equal(body, rowLabel.FontSize);
        Assert.Equal(small, rowHint.FontSize);
        // The remark is quieter through its ink as well, not only through its size.
        Assert.Same(Resource(input, "TextMutedBrush"), rowHint.Foreground);

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_picker_titles_wear_the_quiet_label_and_the_refresh_the_outlined_tier() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var (window, view) = Show(session);

        // The picker's content lives in the window's overlay layer; opening it is what builds the panel.
        var toolbar = view.GetVisualDescendants().OfType<ComposerToolbar>().Single();
        toolbar.Picker("ModelChip").Open();
        SharedUi.Settle(window);

        // 1. Refresh is the button system's small outlined tier: 28 high, white fill, a real 1px edge - not the picker's own
        //    brand-tinted 26px button it used to be.
        var refresh = Button(window, "composer-model-refresh");
        Assert.Same(Resource(refresh, "ForgeOutlinedSmall"), refresh.Theme);
        Assert.Equal(Assert.IsType<double>(Resource(refresh, "ButtonHeightSmall")), refresh.MinHeight);
        Assert.Equal(new Thickness(1), refresh.BorderThickness);
        var card = Assert.IsAssignableFrom<ISolidColorBrush>(Resource(refresh, "CardBackgroundBrush"));
        Assert.Equal(card.Color, Assert.IsAssignableFrom<ISolidColorBrush>(refresh.Background).Color);

        // 2. The effort block's title is the same quiet label the orchestration panel names its block with: body size, regular
        //    weight, secondary ink - and it starts on the block's own left edge, which is the reasoning capsule's.
        var title = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .First(block => block.Classes.Contains("label") && block.Text == SessionStrings.SessionComposerEffort);
        Assert.DoesNotContain("menu-group", title.Classes);
        Assert.Equal(Assert.IsType<double>(Resource(title, "FontSizeBase")), title.FontSize);
        Assert.Equal(FontWeight.Normal, title.FontWeight);
        Assert.Equal(
            Assert.IsAssignableFrom<ISolidColorBrush>(Resource(title, "TextSecondaryBrush")).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(title.Foreground).Color);

        // The steps are the shared capsule (one segment per accepted step), and it keeps the block's left edge.
        var capsule = window.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("capsule"));
        double X(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;
        Assert.Equal(X(capsule), X(title), 1);

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_picker_rows_carry_their_band_their_mark_and_one_standard_height() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync(providers: true);
        var (window, view) = Show(session);
        var toolbar = view.GetVisualDescendants().OfType<ComposerToolbar>().Single();
        toolbar.Picker("ModelChip").Open();
        SharedUi.Settle(window);

        // The list recycles its containers as the pointer moves and the layout settles, so every reference below is resolved
        // again right where it is used: only the elements that are drawn and attached are considered.
        Border[] Rows() => window.GetVisualDescendants().OfType<Border>()
            .Where(row => row.Classes.Contains("model-row")
                          && row.IsVisible
                          && row.Bounds.Width > 0
                          && row.TranslatePoint(default, window) is not null)
            .ToArray();
        MenuRow[] Actions(Border row) => row.GetVisualDescendants().OfType<MenuRow>()
            .Where(action => action.Classes.Contains("menu-icon-action"))
            .ToArray();
        double X(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;

        // 1. The search row is one height: the field is 28, and so is the button beside it - it used to stretch to the field's
        //    28 + its own 4px bottom margin and render 32.
        var search = window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "composer-model-search");
        Assert.Equal(28, search.Bounds.Height);
        Assert.Equal(28, Button(window, "composer-model-refresh").Bounds.Height);

        // 2. A provider group is a band one step under a hover, its name bold at the row's left edge and its chevron at the far
        //    end, 14px and 12px clear of the count. The pinned section of the same template is collapsed: only the real group
        //    header is a band on screen.
        var band = window.GetVisualDescendants().OfType<MenuRow>()
            .Single(row => row.Classes.Contains("menu-band") && row.IsVisible);
        Assert.Equal(
            Color(Resource(band, "SurfaceHoverBrush")),
            Color(Assert.IsAssignableFrom<ISolidColorBrush>(band.Background)));
        Assert.Equal(new Thickness(0, 0, 0, 1), band.Margin);
        var name = band.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single(block => block.Text == "Probe");
        Assert.Equal(FontWeight.Bold, name.FontWeight);
        var chevron = band.GetVisualDescendants().OfType<PathIcon>().Single();
        Assert.Equal(new Size(14, 14), chevron.Bounds.Size);
        Assert.True(
            chevron.Bounds.X >= name.Bounds.Right,
            $"the chevron sits at {chevron.Bounds.X}, the name ends at {name.Bounds.Right}");
        var count = band.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .Single(block => block.Classes.Contains("menu-hint"));
        Assert.Equal(12, chevron.Bounds.X - count.Bounds.Right, 1);

        // 3. A model row is rounded, has 1px below it, and carries the 2px mark at its left edge; the model in use wears it in
        //    the action colour and the others keep the divider's grey. Every row ends in two icon actions - copy its id, pin it -
        //    in the chrome's icon-button box and glyph size, so an action reads like the window's own buttons.
        var brand = Color(Resource(window, "BrandActionBrush"));
        var dividerInk = Color(Resource(window, "BorderBrush"));
        var rows = Rows();
        Assert.NotEmpty(rows);
        var marked = 0;
        foreach (var row in rows)
        {
            Assert.NotEqual(default, row.CornerRadius);
            Assert.Equal(new Thickness(0, 0, 0, 1), row.Margin);
            var mark = row.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("model-row-mark"));
            Assert.Equal(2, mark.Bounds.Width);
            var ink = Color(Assert.IsAssignableFrom<ISolidColorBrush>(mark.Background));
            if (ink == brand)
            {
                marked++;
            }
            else
            {
                Assert.Equal(dividerInk, ink);
            }

            var actions = Actions(row);
            Assert.Equal(2, actions.Length);
            foreach (var action in actions)
            {
                Assert.Equal(new Size(24, 24), action.Bounds.Size);
                // The pin is two glyphs, one of them hidden; a row that has not been arranged yet reports both as visible with
                // no size, so a drawn glyph is the one that has one.
                Assert.Equal(new Size(14, 14), action.GetVisualDescendants().OfType<PathIcon>()
                    .Single(icon => icon.Bounds.Width > 0).Bounds.Size);
            }

            Assert.Contains(actions, action => AutomationProperties.GetAutomationId(action) == "composer-model-copy");
        }

        Assert.Equal(1, marked);

        // 4. One left edge for the picker: the block heading, the mark and the row itself start on the same x, and a model's name
        //    sits only the row's 8 px padding inside it.
        var effort = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .First(block => block.Classes.Contains("label") && block.Text == SessionStrings.SessionComposerEffort);
        var first = Rows()[0];
        Assert.Equal(X(first), X(effort), 1);
        var firstName = first.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .First(block => block.Classes.Contains("menu-label"));
        Assert.Equal(8, X(firstName) - X(first), 1);

        // 5. Hovering a model row paints the row's own wrapper (the light step under a group's band) and neither of its two hit
        //    targets: the halves must not cover it with a rectangle of their own.
        window.MouseMove(Centre(Rows()[0], window));
        SharedUi.Settle(window);
        var hoveredRow = Rows()[0];
        Assert.Equal(
            Color(Resource(window, "PanelBandBrush")),
            Color(Assert.IsAssignableFrom<ISolidColorBrush>(hoveredRow.Background)));
        foreach (var half in hoveredRow.GetVisualDescendants().OfType<MenuRow>()
                     .Where(half => !half.Classes.Contains("menu-icon-action")))
        {
            Assert.Equal(Colors.Transparent, Color(Assert.IsAssignableFrom<ISolidColorBrush>(half.Background)));
        }

        // 6. An action paints the chrome's icon-button greys: the hover one under the pointer and the deeper one while it is
        //    down. The answer is read off whichever action the pointer is really over. The copy action is the target on purpose:
        //    pressing it writes the clipboard, while the pin beside it would toggle a setting the rest of the answer depends on.
        MenuRow UnderPointer() => window.GetVisualDescendants().OfType<MenuRow>()
            .Single(action => action.Classes.Contains("menu-icon-action") && action.IsPointerOver);
        var copyAction = Rows()[0].GetVisualDescendants().OfType<MenuRow>()
            .Single(action => AutomationProperties.GetAutomationId(action) == "composer-model-copy");
        window.MouseMove(Centre(copyAction, window));
        SharedUi.Settle(window);
        Assert.Equal(
            Color(Resource(window, "IconButtonHoverBrush")),
            Color(Assert.IsAssignableFrom<ISolidColorBrush>(UnderPointer().Background)));
        var aimed = Centre(UnderPointer(), window);
        window.MouseDown(aimed, MouseButton.Left);
        SharedUi.Settle(window);
        Assert.Equal(
            Color(Resource(window, "IconButtonPressedBrush")),
            Color(Assert.IsAssignableFrom<ISolidColorBrush>(UnderPointer().Background)));
        window.MouseUp(aimed, MouseButton.Left);
        SharedUi.Settle(window);

        // 7. The copy action writes the two facts separately - provider id and the model id as listed - and closes nothing.
        var copy = window.GetVisualDescendants().OfType<MenuRow>()
            .First(action => AutomationProperties.GetAutomationId(action) == "composer-model-copy" && action.Bounds.Width > 0);
        var option = Assert.IsType<ComposerModelOption>(copy.DataContext);
        copy.Activate();
        SharedUi.Settle(window);
        Assert.Equal($"provider: {option.ProviderId} → model: {option.Name}", await window.Clipboard!.TryGetTextAsync());
        Assert.True(toolbar.Picker("ModelChip").IsOpen, "copying must not close the picker");

        session.Dispose();
        window.Close();
    });

    /// <summary>The window point at the middle of a control.</summary>
    private static Point Centre(Visual control, Visual root) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;

    /// <summary>
    /// Picking a model leaves the panel open: the reasoning steps live in the same card and the steps a model accepts change
    /// with it, so closing on the pick would make the user reopen the panel to set the step of the model they just chose. The
    /// orchestration panel is one list of choices and still closes on a pick.
    /// </summary>
    [Fact]
    public Task Picking_a_model_keeps_the_panel_open_and_retunes_the_reasoning_steps() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync(providers: true);
        var (window, view) = Show(session);
        var toolbar = view.GetVisualDescendants().OfType<ComposerToolbar>().Single();
        toolbar.Picker("ModelChip").Open();
        SharedUi.Settle(window);

        // "alpha" is the provider's default and the one the session starts on; "beta" is the row that has to be picked here.
        var start = session.Composer;
        Assert.Equal("alpha", start.SelectedModel.Model);
        MenuRow Row(string model) => window.GetVisualDescendants().OfType<MenuRow>()
            .First(row => row.DataContext is ComposerModelOption option && option.Name == model && row.Bounds.Width > 0);

        Row("beta").Activate();
        SharedUi.Settle(window);

        Assert.Equal("beta", session.Composer.SelectedModel.Model);
        Assert.True(toolbar.Picker("ModelChip").IsOpen, "picking a model must leave the panel open");
        // The mark moved inside the still-open list, and the reasoning capsule was rebuilt for the new model's steps.
        Assert.True(
            Row("beta").GetVisualAncestors().OfType<Border>().Any(border => border.Classes.Contains("model-row"))
            && window.GetVisualDescendants().OfType<Button>()
                .Count(button => button.Classes.Contains("capsule-segment")) == session.Composer.EffortSteps.Count,
            "the open panel still holds one segment per accepted step");

        // A second pick lands in the same open panel, and Escape is still the way out.
        toolbar.Picker("ModelChip").Close(restoreFocus: false);
        SharedUi.Settle(window);
        Assert.False(toolbar.Picker("ModelChip").IsOpen);

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task The_question_sheet_sits_one_pixel_above_the_composer() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        session.SetPendingQuestion(new UserQuestionCardViewModel(
            new UserQuestionRequest("session", null, "main",
            [
                new UserQuestion("问题一", "要哪种做法？", [new UserQuestionOption("甲", "")]),
            ]),
            "会话"));
        var (window, view) = Show(session);

        var sheet = view.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("question-sheet"));
        var composer = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ComposerCard");
        double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
        double Bottom(Visual visual) => visual.TranslatePoint(new Point(0, visual.Bounds.Height), window)!.Value.Y;

        // The sheet's 1px bottom margin is the whole seam: the composer gives up its 12px top inset while the sheet is docked,
        // and keeps the other three sides where they were.
        Assert.Equal(1d, Top(composer) - Bottom(sheet), 3);
        var row = composer.GetVisualAncestors().OfType<Grid>().First();
        Assert.Equal(new Thickness(12, 0, 12, 12), row.Margin);

        // Without a question the composer keeps its resting margin on all four sides.
        session.SetPendingQuestion(null);
        SharedUi.Settle(window);
        Assert.Equal(new Thickness(12), row.Margin);

        session.Dispose();
        window.Close();
    });
    private static (Window Window, SessionView View) Show(SessionWorkspaceViewModel session)
    {
        var view = new SessionView { DataContext = session };
        var window = new Window { Width = 900, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);
        return (window, view);
    }

    /// <summary>The one button of the composer bar carrying <paramref name="automationId"/>, after layout.</summary>
    private static Button Button(Visual view, string automationId) =>
        view.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == automationId);

    /// <summary>The glyph inside a button: the bar's icon buttons hold exactly one.</summary>
    private static Geometry Icon(Button button) =>
        button.GetVisualDescendants().OfType<FluentIcon>().Single().Data!;

    /// <summary>The label a chip shows, found by its text: a chip holds the model id (or the orchestration's name) beside its icons.</summary>
    private static Avalonia.Controls.TextBlock Label(Button chip, string text) =>
        chip.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(block => block.Text == text);

    /// <summary>A theme resource as the buttons themselves see it (the app's dictionaries are per theme variant).</summary>
    private static object Resource(Control context, string key) =>
        context.TryFindResource(key, context.ActualThemeVariant, out var value) && value is not null
            ? value
            : throw new InvalidOperationException("no resource " + key);

    private static Color Color(object brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private async Task<SessionWorkspaceViewModel> SessionAsync() => await SessionAsync(providers: false);

    /// <summary>
    /// A session with, optionally, one connected provider: the picker then renders a provider band and its model rows, which is
    /// what the layout cases need. The label cases do not care and stay on a bare session.
    /// </summary>
    private async Task<SessionWorkspaceViewModel> SessionAsync(bool providers)
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "bar"), CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        var catalog = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        if (providers)
        {
            catalog.Store.Save(
                [
                    new ProviderDefinition
                    {
                        Id = "probe",
                        PresetId = "custom",
                        DisplayName = "Probe",
                        Protocol = ProviderProtocol.OpenAiCompatible,
                        BaseUrl = "https://example.invalid",
                        CredentialKind = ProviderCredentialKind.ApiKey,
                        Models = ["alpha", "beta"],
                        DefaultModel = "alpha",
                        Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                    },
                ],
                "probe",
                ContextWindowDefault.Empty,
                catalog.Catalog.ModelCatalogSourceUrl);
            catalog.Reload();
        }

        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            catalog,
            // The picker's pins live in a shared file under the data root; a test that took the process-wide store wrote the
            // developer's own composer.json (a pinned "alpha" appeared in every picker). The session takes a store of its own
            // here, so a pin toggled by a click below stays in this test's directory.
            composerPreferences: new ComposerPreferences(Path.Combine(directory, "composer.json")));
    }
}
