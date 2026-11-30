using Forge.App.Input;
using Forge.App.Localization;

namespace Forge.App.Services;

/// <summary>
/// One command the palette offers: a stable id (what <c>MainWindowViewModel.RunCommand</c> switches on) and the keys of its
/// title and category. The gesture that also reaches it from the window is resolved from the keymap catalog, so a rebind
/// changes the badge and the source strip without touching this table.
/// </summary>
internal sealed record PaletteCommand(string Id, string TitleKey, string CategoryKey)
{
    public string Title => Loc.Instance[TitleKey];

    public string Category => Loc.Instance[CategoryKey];

    /// <summary>The opening gesture, or empty when the command has none.</summary>
    public string Gesture => Id switch
    {
        PaletteCommandIds.Files => KeymapApplier.DisplayGesture(KeymapActionIds.OpenFilePalette),
        PaletteCommandIds.Content => KeymapApplier.DisplayGesture(KeymapActionIds.OpenSearchPalette),
        PaletteCommandIds.Commands => KeymapApplier.DisplayGesture(KeymapActionIds.OpenCommandPalette),
        PaletteCommandIds.Terminal => KeymapApplier.DisplayGesture(KeymapActionIds.NewTerminal),
        _ => string.Empty,
    };
}

/// <summary>
/// The ids of the commands of <see cref="PaletteCommandCatalog"/>. They are the contract between the catalog and the
/// shell's switch, so a row can never name an action nothing implements.
/// </summary>
internal static class PaletteCommandIds
{
    public const string Files = "palette.files";
    public const string Content = "palette.content";
    public const string Sessions = "palette.sessions";
    public const string Symbols = "palette.symbols";
    public const string Commands = "palette.commands";

    public const string Changes = "view.changes";
    public const string Terminal = "view.terminal";
    public const string ToggleProjects = "view.projects";
    public const string ToggleFiles = "view.files";
    public const string TogglePreview = "view.preview";
    public const string TodoTab = "view.todo";
    public const string ReviewTab = "view.reviews";
    public const string SpecsTab = "view.specs";

    public const string AddProject = "project.add";
    public const string RevealGeneral = "project.revealGeneral";

    public const string OpenSettings = "settings.open";
    public const string ReloadSettings = "settings.reload";

    public const string GitFetch = "git.fetch";
    public const string GitPull = "git.pull";
    public const string GitPush = "git.push";
}

/// <summary>
/// Every command the palette can run, in the order the empty command list shows them: navigation first, then the view
/// toggles, the project and settings actions and finally git. The catalog is static data (no state, nothing to dispose),
/// so building it costs nothing and the shell only has to switch on <see cref="PaletteCommand.Id"/>.
/// </summary>
internal static class PaletteCommandCatalog
{
    private static readonly PaletteCommand[] Items =
    [
        new(PaletteCommandIds.Files, PaletteStrings.Keys.PaletteCommandFiles, PaletteStrings.Keys.PaletteCommandCategoryNavigate),
        new(PaletteCommandIds.Content, PaletteStrings.Keys.PaletteCommandContent, PaletteStrings.Keys.PaletteCommandCategoryNavigate),
        new(PaletteCommandIds.Sessions, PaletteStrings.Keys.PaletteCommandSessions, PaletteStrings.Keys.PaletteCommandCategoryNavigate),
        new(PaletteCommandIds.Symbols, PaletteStrings.Keys.PaletteCommandSymbols, PaletteStrings.Keys.PaletteCommandCategoryNavigate),
        new(PaletteCommandIds.Commands, PaletteStrings.Keys.PaletteCommandCommands, PaletteStrings.Keys.PaletteCommandCategoryNavigate),
        new(PaletteCommandIds.Changes, PaletteStrings.Keys.PaletteCommandChanges, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.Terminal, PaletteStrings.Keys.PaletteCommandTerminal, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.ToggleProjects, PaletteStrings.Keys.PaletteCommandToggleProjects, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.ToggleFiles, PaletteStrings.Keys.PaletteCommandToggleFiles, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.TogglePreview, PaletteStrings.Keys.PaletteCommandTogglePreview, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.TodoTab, PaletteStrings.Keys.PaletteCommandTodoTab, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.ReviewTab, PaletteStrings.Keys.PaletteCommandReviewsTab, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.SpecsTab, PaletteStrings.Keys.PaletteCommandSpecsTab, PaletteStrings.Keys.PaletteCommandCategoryView),
        new(PaletteCommandIds.AddProject, PaletteStrings.Keys.PaletteCommandAddProject, PaletteStrings.Keys.PaletteCommandCategoryProject),
        new(PaletteCommandIds.RevealGeneral, PaletteStrings.Keys.PaletteCommandRevealGeneral, PaletteStrings.Keys.PaletteCommandCategoryProject),
        new(PaletteCommandIds.OpenSettings, PaletteStrings.Keys.PaletteCommandOpenSettings, PaletteStrings.Keys.PaletteCommandCategorySettings),
        new(PaletteCommandIds.ReloadSettings, PaletteStrings.Keys.PaletteCommandReloadSettings, PaletteStrings.Keys.PaletteCommandCategorySettings),
        new(PaletteCommandIds.GitFetch, PaletteStrings.Keys.PaletteCommandGitFetch, PaletteStrings.Keys.PaletteCommandCategoryGit),
        new(PaletteCommandIds.GitPull, PaletteStrings.Keys.PaletteCommandGitPull, PaletteStrings.Keys.PaletteCommandCategoryGit),
        new(PaletteCommandIds.GitPush, PaletteStrings.Keys.PaletteCommandGitPush, PaletteStrings.Keys.PaletteCommandCategoryGit),
    ];

    /// <summary>The catalog in display order; a caller may hold the array (it is immutable).</summary>
    public static IReadOnlyList<PaletteCommand> All => Items;

    /// <summary>True when <paramref name="id"/> is a command of the catalog.</summary>
    public static bool Contains(string? id) => Items.Any(command => string.Equals(command.Id, id, StringComparison.Ordinal));
}
