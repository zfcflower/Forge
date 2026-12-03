using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.App.ViewModels.Settings;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The skills page as the user sees it. It is the reference use of the shared grouped-card standard (Resources/GroupedCards.axaml,
/// SPEC「分组卡片」): the source title sits outside the card at its top left, the rows are separated inside the card, and the
/// page owns no card style of its own. The collection chips on a row are independent switches: the two root conversation types
/// and every agent kind each keep their own set.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SkillsSettingsViewTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-skills-page-");
    private readonly string workspace;

    public SkillsSettingsViewTests()
    {
        workspace = Path.Combine(root, "ws");
        Skill(Path.Combine(workspace, ".forge", "skills"), "alpha");
        Skill(Path.Combine(workspace, ".forge", "skills"), "beta");
        Skill(Path.Combine(workspace, "vendor"), "gamma");
    }

    public void Dispose() => TempDirectories.Delete(root);

    private static void Skill(string parent, string name)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: {name} does a thing\n---\nbody\n");
    }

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

    private static ItemsControl GroupList(Visual view) =>
        view.GetVisualDescendants().OfType<ItemsControl>().Single(list => AutomationProperties.GetAutomationId(list) == "skills-groups");

    private static IReadOnlyList<Border> Cards(Visual view) =>
        [.. GroupList(view).GetVisualDescendants().OfType<Border>().Where(card => card.Classes.Contains("group-card"))];

    [Fact]
    public Task Every_source_is_one_card_with_its_title_outside_and_a_switch_per_skill() => SharedUi.RunAsync(async () =>
    {
        var preferences = new AppPreferences();
        preferences.AddSkillImports([SkillSources.StorePath(Path.Combine(workspace, "vendor", "gamma"), workspace)]);
        using var model = new SkillsSettingsSectionViewModel(preferences, () => workspace);
        await model.ReloadAsync();
        var view = new SkillsSettingsSectionView { DataContext = model };
        var window = Pane(view);

        // Two sources hold skills: the project's own and the added folder. Each is one card.
        Assert.Equal(2, model.Groups.Count);
        var cards = Cards(view);
        Assert.Equal(2, cards.Count);

        // The group title is outside its card, above it, and aligned with its left edge - the whole point of the standard.
        var titles = GroupList(view).GetVisualDescendants().OfType<TextBlock>().Where(title => title.Classes.Contains("group-title")).ToArray();
        Assert.Equal(2, titles.Length);
        foreach (var title in titles)
        {
            Assert.DoesNotContain(cards, card => title.GetVisualAncestors().Contains(card));
        }

        // Rows inside the card are divided by one hairline each; the project card holds two, the added one a single row.
        Assert.Equal([false, true], model.Groups[0].Rows.Select(row => row.IsLast).ToArray());
        var project = cards[0];
        Assert.Equal(2, project.GetVisualDescendants().OfType<Border>().Count(row => row.Classes.Contains("group-row")));
        Assert.Single(project.GetVisualDescendants().OfType<Border>(), divider => divider.Classes.Contains("group-divider") && divider.IsVisible);
        var added = cards[1];
        Assert.Single(added.GetVisualDescendants().OfType<Border>(), row => row.Classes.Contains("group-row"));
        Assert.DoesNotContain(added.GetVisualDescendants().OfType<Border>(), divider => divider.Classes.Contains("group-divider") && divider.IsVisible);

        // One master switch per skill; switching one writes exactly that name and nothing else.
        var switches = view.GetVisualDescendants().OfType<CheckBox>()
            .Where(toggle => AutomationProperties.GetAutomationId(toggle) == "skills-row-switch")
            .ToArray();
        Assert.Equal(3, switches.Length);
        switches[0].IsChecked = false;
        SharedUi.Settle(window);
        Assert.Equal([model.Groups[0].Rows[0].Name], preferences.SkillsDisabled);

        // Every readable row carries one chip per collection: the two root types plus the built-in kinds.
        var chips = view.GetVisualDescendants().OfType<ToggleButton>()
            .Where(chip => AutomationProperties.GetAutomationId(chip) == "skills-set-chip")
            .ToArray();
        Assert.Equal(3 * (2 + Forge.Core.Prompts.BuiltInAgents.All.Count), chips.Length);
        Assert.Contains(chips, chip => Equals(chip.Content, SkillsStrings.SkillsRootRegular));

        // The source line names the sources the product knows; a repository's .github/skills is not one of them.
        var sources = view.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == "skills-sources");
        Assert.DoesNotContain(".github", sources.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(SkillsStrings.SkillsGroupProject, sources.Text, StringComparison.Ordinal);

        window.Close();
    });

    [Fact]
    public Task A_collection_chip_moves_only_that_skill_in_that_set() => SharedUi.RunAsync(async () =>
    {
        var preferences = new AppPreferences();
        using var model = new SkillsSettingsSectionViewModel(preferences, () => workspace);
        await model.ReloadAsync();
        var row = model.Groups[0].Rows[0];

        var regular = row.Sets.Single(chip => chip.Key == SkillSettings.RegularSet);
        var main = row.Sets.Single(chip => chip.Key == SkillSettings.MainSet);
        Assert.True(regular.IsOn);
        Assert.True(main.IsOn);

        // The root sets default to every enabled skill; unticking one materializes the set without it.
        regular.IsOn = false;
        Assert.Equal(
            ["beta"],
            (SkillSettings.SetEntries(preferences.SkillSets, SkillSettings.RegularSet) ?? []).Order(StringComparer.Ordinal).ToArray());
        Assert.Null(SkillSettings.SetEntries(preferences.SkillSets, SkillSettings.MainSet));
        Assert.True(main.IsOn);

        // The same skill leaves the main set independently, and the two entries do not overwrite each other.
        main.IsOn = false;
        Assert.Equal(["beta"], (SkillSettings.SetEntries(preferences.SkillSets, SkillSettings.RegularSet) ?? []).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["beta"], (SkillSettings.SetEntries(preferences.SkillSets, SkillSettings.MainSet) ?? []).Order(StringComparer.Ordinal).ToArray());

        // Putting everything back equals the default, so the entry is dropped instead of storing the default.
        regular.IsOn = true;
        main.IsOn = true;
        Assert.Empty(preferences.SkillSets);
    });

    [Fact]
    public Task Adding_a_batch_skips_same_names_and_remove_drops_one_entry() => SharedUi.RunAsync(async () =>
    {
        var preferences = new AppPreferences();
        using var model = new SkillsSettingsSectionViewModel(preferences, () => workspace);
        await model.ReloadAsync();

        // Three folders picked at once, one of them named like a project skill: it is offered but not selectable.
        var picks = Path.Combine(workspace, "picks");
        Skill(picks, "delta");
        Skill(picks, "epsilon");
        Skill(picks, "alpha");
        var candidates = await model.ScanAsync(picks);

        Assert.Equal(3, candidates.Count);
        var refused = candidates.Single(candidate => candidate.Name == "alpha");
        Assert.Equal(SkillAddState.NameTaken, refused.State);
        Assert.False(refused.IsSelected);
        Assert.False(refused.CanAdd);

        await model.AddPickedAsync(candidates);
        Assert.Equal(["picks/delta", "picks/epsilon"], preferences.SkillImports.ToArray());

        // Adding the same batch again writes nothing new: both folders are already in the list.
        var again = await model.ScanAsync(picks);
        Assert.Equal(SkillAddState.AlreadyAdded, again.Single(candidate => candidate.Name == "delta").State);
        Assert.Equal(SkillAddState.AlreadyAdded, again.Single(candidate => candidate.Name == "epsilon").State);
        // The refused one is still refused: it was never added, so it cannot become "already added".
        Assert.Equal(SkillAddState.NameTaken, again.Single(candidate => candidate.Name == "alpha").State);
        await model.AddPickedAsync(again);
        Assert.Equal(2, preferences.SkillImports.Count);

        // Removing the row takes its entry out and the card's row count follows the read.
        var removed = preferences.SkillImports[0];
        model.Remove(removed);
        await model.ReloadAsync();
        Assert.Single(preferences.SkillImports);
        Assert.DoesNotContain(model.Groups.SelectMany(group => group.Rows), row => row.ImportEntry == removed);
    });

    [Fact]
    public Task The_add_window_lists_the_candidates_with_one_confirm_that_follows_the_ticks() => SharedUi.RunAsync(() =>
    {
        var candidates = new[]
        {
            new SkillAddCandidate("picks/delta", "delta", "delta does a thing", SkillAddState.Addable),
            new SkillAddCandidate("picks/legacy", "legacy", "already here", SkillAddState.AlreadyAdded),
            new SkillAddCandidate("picks/alpha", "alpha", "taken", SkillAddState.NameTaken, "alpha"),
        };
        var dialog = new SkillsAddDialog(
            "Add skills",
            "D:/picks",
            candidates,
            "The text becomes part of the prompt.",
            "No SKILL.md there.",
            SkillsSettingsSectionViewModel.ConfirmAddText,
            "Cancel");
        var window = dialog.Dialog;
        window.Show();
        SharedUi.Settle(window);

        var boxes = window.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.Equal(3, boxes.Length);
        Assert.True(boxes[0].IsChecked);
        Assert.False(boxes[1].IsChecked);
        Assert.False(boxes[2].IsChecked);
        Assert.Equal(SkillsSettingsSectionViewModel.ConfirmAddText(1), (string)dialog.Confirm.Content!);
        Assert.True(dialog.Confirm.IsEnabled);

        // Ticking nothing leaves the confirm dead; a row that may not be added never enters the selection.
        boxes[0].IsChecked = false;
        SharedUi.Settle(window);
        Assert.False(dialog.Confirm.IsEnabled);
        Assert.Empty(dialog.Selection());

        boxes[1].IsChecked = true;
        SharedUi.Settle(window);
        Assert.False(dialog.Confirm.IsEnabled);
        Assert.Empty(dialog.Selection());
        Assert.Equal(SkillsSettingsSectionViewModel.ConfirmAddText(0), (string)dialog.Confirm.Content!);

        window.Close();
        return Task.CompletedTask;
    });
}
