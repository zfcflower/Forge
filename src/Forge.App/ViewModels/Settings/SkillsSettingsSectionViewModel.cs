using System.Collections.ObjectModel;
using System.Diagnostics;
using Forge.Abstractions;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Preferences;
using Forge.App.Prompts;
using Forge.App.Services;
using Forge.App.Skills;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using ZLogger;

namespace Forge.App.ViewModels.Settings;

/// <summary>How a folder offered by the add-skills dialog stands: addable, already in the list, or refused because of a name.</summary>
internal enum SkillAddState
{
    Addable,
    AlreadyAdded,
    NameTaken,
}

/// <summary>One folder the add-skills dialog offers, with the skill it holds and why it cannot be added.</summary>
internal sealed record SkillAddCandidate(
    string Directory,
    string Name,
    string Description,
    SkillAddState State,
    string TakenBy = "")
{
    public bool CanAdd => State == SkillAddState.Addable;

    public bool IsSelected { get; set; } = State == SkillAddState.Addable;

    /// <summary>The state word beside the candidate: addable, already in the list, or refused for a name it would collide with.</summary>
    public string StateText => State switch
    {
        SkillAddState.AlreadyAdded => SkillsStrings.SkillsAddAdded,
        SkillAddState.NameTaken => SkillsStrings.SkillsAddTaken(TakenBy),
        _ => SkillsStrings.SkillsAddAddable,
    };
}

/// <summary>
/// One collection chip on a skill's row: 常规会话, 主 Agent, or an agent kind's name. Ticking it puts the skill in that
/// collection's set; the collections are independent, so one chip never moves another.
/// </summary>
internal sealed class SkillSetChipViewModel : NotifyingObject
{
    private readonly SkillsSettingsSectionViewModel owner;
    private readonly string skill;
    private bool isOn;

    public SkillSetChipViewModel(SkillsSettingsSectionViewModel owner, string skill, string key, string label, bool isOn)
    {
        this.owner = owner;
        this.skill = skill;
        Key = key;
        Label = label;
        this.isOn = isOn;
    }

    public string Key { get; }

    public string Label { get; }

    /// <summary>Whether the skill is in this collection; the setter writes the collection's entry straight away.</summary>
    public bool IsOn
    {
        get => isOn;
        set
        {
            if (!Set(ref isOn, value))
            {
                return;
            }

            owner.SetMembership(skill, Key, value);
        }
    }
}

/// <summary>
/// One skill row of the settings page, whatever source it came from. A row that is the effective copy of its name carries the
/// master switch and one chip per collection; an added folder that lost its name to a project skill, or whose path is gone, is
/// still listed (so it can be removed) with a problem line and no switch.
/// </summary>
internal sealed class SkillRowViewModel : NotifyingObject
{
    private readonly SkillsSettingsSectionViewModel owner;
    private readonly AppPreferences preferences;
    private bool isEnabled;

    internal SkillRowViewModel(
        SkillsSettingsSectionViewModel owner,
        AppPreferences preferences,
        string skillId,
        string name,
        string description,
        string path,
        SkillScope scope,
        bool isWorkflow,
        bool isEffective,
        string importEntry,
        string problem,
        IReadOnlyList<SkillSetChipViewModel> sets)
    {
        this.owner = owner;
        this.preferences = preferences;
        SkillId = skillId;
        Name = name;
        Description = description;
        Path = path;
        Scope = scope;
        IsWorkflow = isWorkflow;
        IsEffective = isEffective;
        ImportEntry = importEntry;
        Problem = problem;
        HasProblem = problem.Length > 0;
        Sets = sets;
        isEnabled = preferences.IsSkillEnabled(skillId) && preferences.IsSkillEnabled(name);
        // A shadowed or missing copy is not what a session would read, so it has nothing to switch.
        CanToggle = isEffective;
        CanReveal = isEffective && path.Length > 0;
        CanRemove = importEntry.Length > 0;
        RevealCommand = new RelayCommand(() => SkillsSettingsSectionViewModel.Reveal(path));
        // The path is a link: it opens the file itself, in the editor's reused preview tab (the page never owns an editor).
        OpenCommand = new RelayCommand(() => owner.OpenFile(path), () => path.Length > 0);
        RemoveCommand = new RelayCommand(() => owner.Remove(importEntry));
    }

    public string Name { get; }

    /// <summary>
    /// The skill's folder id: what the switch and the chips write, so rewording the front matter's display name never
    /// drops a skill's switches.
    /// </summary>
    public string SkillId { get; }

    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    /// <summary>The skill's <c>SKILL.md</c>; empty for a missing added folder, whose problem line carries the path instead.</summary>
    public string Path { get; }

    public bool HasPath => Path.Length > 0;

    public SkillScope Scope { get; }

    public bool IsWorkflow { get; }

    public string WorkflowText => SkillsStrings.SkillsWorkflow;

    /// <summary>Whether this row is the copy a session would actually read (the winner of its name, and present on disk).</summary>
    public bool IsEffective { get; }

    /// <summary>The <c>skillImports</c> entry this row removes; empty for a row that was not added by hand.</summary>
    public string ImportEntry { get; }

    /// <summary>A conflict or a missing path, already localized; empty when the row is fine.</summary>
    public string Problem { get; }

    public bool HasProblem { get; }

    public string ScopeText => Scope switch
    {
        SkillScope.Project => SkillsStrings.SkillsGroupProject,
        SkillScope.Imported => SkillsStrings.SkillsGroupImported,
        SkillScope.Global => SkillsStrings.SkillsGroupGlobal,
        SkillScope.BuiltIn => SkillsStrings.SkillsGroupBuiltin,
        _ => string.Empty,
    };

    public bool HasScope => Scope != SkillScope.None;

    public bool CanToggle { get; }

    public bool CanReveal { get; }

    /// <summary>The path as a link: opens the <c>SKILL.md</c> itself in the editor's preview tab.</summary>
    public RelayCommand OpenCommand { get; }

    /// <summary>The link's accessible name and tooltip: what clicking the path does.</summary>
    public string OpenText => SkillsStrings.SkillsOpen;

    public bool CanRemove { get; }

    /// <summary>One chip per collection, in the page's collection order; empty for a row no session reads.</summary>
    public IReadOnlyList<SkillSetChipViewModel> Sets { get; }

    public bool CanEditSets => CanToggle;

    /// <summary>Whether the row is the last of its card, so it draws no divider below itself.</summary>
    public bool IsLast { get; internal set; }

    /// <summary>
    /// The master switch: writes <c>skillsDisabled</c> by folder id, clearing a row an older version saved under the display
    /// name too, so switching a skill back on always takes. A switched-off skill keeps its place and its chips, but the
    /// chips are disabled: the switch is the only way back in.
    /// </summary>
    public bool IsEnabled
    {
        get => isEnabled;
        set
        {
            if (!CanToggle || !Set(ref isEnabled, value))
            {
                return;
            }

            preferences.SetSkillEnabled(SkillId, value);
            if (value && !string.Equals(SkillId, Name, StringComparison.Ordinal))
            {
                preferences.SetSkillEnabled(Name, true);
            }
            OnPropertyChanged(nameof(CanEditSets));
            owner.RefreshSummary();
        }
    }

    public string RevealText => SkillsStrings.SkillsReveal;

    public string RemoveText => SkillsStrings.SkillsRemove;

    public string EnabledHint => SkillsStrings.SkillsRowEnabledHint;

    public RelayCommand RevealCommand { get; }

    public RelayCommand RemoveCommand { get; }
}

/// <summary>One card of the skills page: a group title and its rows, in discovery order.</summary>
internal sealed class SkillGroupViewModel
{
    public SkillGroupViewModel(string title, IReadOnlyList<SkillRowViewModel> rows)
    {
        Title = title;
        Rows = rows;
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].IsLast = i == rows.Count - 1;
        }
    }

    public string Title { get; }

    public IReadOnlyList<SkillRowViewModel> Rows { get; }
}

/// <summary>
/// The <c>skills</c> section: every skill the product can find, grouped by the source it came from into the one card shape the
/// app uses for grouped lists (<c>Border.group-card</c>, see <c>Resources/GroupedCards.axaml</c> and the module SPEC
/// 「分组卡片」). Each row carries the master switch, the path, the open-in-file-manager icon, and one chip per collection -
/// the two root conversation types and every agent kind - so the membership of every set is edited on the skill itself.
/// <para>The page is the only writer of the three skill preferences; discovery and the gates themselves live in
/// <see cref="SkillCatalog"/> and <see cref="SkillSnapshot"/>, so what this page shows and what a session host injects cannot
/// disagree. Reads run on the pool; the page only reports "takes effect on the next host or a prompt reload".</para>
/// </summary>
internal sealed class SkillsSettingsSectionViewModel : NotifyingObject, IDisposable, IReloadableSettingsSection
{
    private readonly AppPreferences preferences;
    private readonly Func<string?> workspace;
    private readonly PromptTemplateService? templates;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private readonly ObservableCollection<SkillGroupViewModel> groups = [];
    private bool disposed;
    private SkillDiscovery discovery = SkillDiscovery.Empty;
    private IReadOnlyList<ImportReading> importReadings = [];
    private IReadOnlyList<string> kinds = [];
    private string summaryText = string.Empty;
    private string sourcesText = string.Empty;

    /// <summary>The composition root's registration: the live preferences, the workspace the page lists, and the template store.</summary>
    public SkillsSettingsSectionViewModel(AppComposition composition)
        : this(
            composition.Preferences,
            () => composition.ActiveSessionWorkspace() is { Length: > 0 } active ? active : composition.WorkspaceDirectory,
            composition.PromptTemplates)
    {
    }

    /// <param name="preferences">The skill preferences this page is the only writer of.</param>
    /// <param name="workspace">The workspace whose <c>.forge/skills</c> and relative added folders the page reads.</param>
    /// <param name="templates">The agent template store, for the kinds beyond the built-in four; null lists only those four.</param>
    public SkillsSettingsSectionViewModel(AppPreferences preferences, Func<string?> workspace, PromptTemplateService? templates = null)
    {
        this.preferences = preferences;
        this.workspace = workspace;
        this.templates = templates;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        RequestAddCommand = new RelayCommand(RequestAdd);
    }

    public string Hint => InstrumentsStrings.SettingsSkillsHint;

    public string EmptyText => InstrumentsStrings.SettingsSkillsEmpty;

    /// <summary>Every group card, in source order: project, added, global, built-in. Empty when nothing was discovered.</summary>
    public ObservableCollection<SkillGroupViewModel> Groups => groups;

    public bool HasGroups => groups.Count > 0;

    /// <summary>"11 skills · 8 enabled · 3 added", re-read after every switch.</summary>
    public string SummaryText
    {
        get => summaryText;
        private set => Set(ref summaryText, value);
    }

    /// <summary>"Project 5 · Added 3 · Global 2 · Built-in 8 · read-only", the source bar's own line.</summary>
    public string SourcesText
    {
        get => sourcesText;
        private set => Set(ref sourcesText, value);
    }

    public string AddText => SkillsStrings.SkillsAdd;

    /// <summary>The add dialog's title, also the page button's accessible name.</summary>
    public static string AddHeading => SkillsStrings.SkillsAddHeading;

    public static string AddHintText => SkillsStrings.SkillsAddHint;

    public static string AddNoneText => SkillsStrings.SkillsAddNone;

    public static string CancelAddText => SkillsStrings.SkillsAddCancel;

    /// <summary>The dialog's main action, with the number ticked: "确认加入（2）".</summary>
    public static string ConfirmAddText(int count) => SkillsStrings.SkillsAddConfirmCount(TextFormat.Number(count));

    /// <summary>The "add skills…" button: asks the view for a folder (the picker needs a window).</summary>
    public RelayCommand RequestAddCommand { get; }

    /// <summary>Raised when the view should open a folder picker; the view answers with <see cref="ScanAsync"/>.</summary>
    public event EventHandler? BrowseRequested;

    /// <summary>
    /// Raised when a row's path was clicked: the view opens the file in the main window's editor (the reused preview tab) and
    /// closes the settings window. The page cannot do either itself - it knows neither the editor nor the window it sits in.
    /// </summary>
    public event Action<string>? OpenFileRequested;

    /// <summary>Asks the view to open a skill's file in the editor; see <see cref="OpenFileRequested"/>.</summary>
    public void OpenFile(string path)
    {
        if (path.Length == 0 || disposed)
        {
            return;
        }

        OpenFileRequested?.Invoke(path);
    }

    public void RequestAdd() => BrowseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Re-reads the discovered skills and the agent kinds; called when the section is shown and after any edit.</summary>
    public void Reload() => _ = ReloadAsync();

    /// <summary>The same read in awaitable form, for a caller that needs the page settled (and for the headless page tests).</summary>
    public Task ReloadAsync() => LoadAsync();

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        BrowseRequested = null;
        OpenFileRequested = null;
    }

    /// <summary>
    /// Reads the candidates of the picked folder on the pool; the view shows them in the add dialog and nothing is written
    /// until <see cref="AddPicked"/>.
    /// </summary>
    public async Task<IReadOnlyList<SkillAddCandidate>> ScanAsync(string? directory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return [];
        }

        var workspaceDirectory = Workspace();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reading in importReadings)
        {
            existing.Add(Path.TrimEndingDirectorySeparator(reading.Import.Path));
        }

        // Folder name -> the file already holding that folder, so a refused candidate can say which copy it collides with.
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in discovery.Skills)
        {
            taken.TryAdd(entry.Id, entry.Path);
        }

        try
        {
            return await BackgroundRead.RunAsync(
                _ => Task.FromResult(Scan(directory, workspaceDirectory, existing, taken)),
                ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Settings.ZLogWarning($"the skill folder could not be scanned: {exception.Message}");
            return [];
        }
    }

    /// <summary>Writes the picked candidates into <c>skillImports</c> and re-reads the page.</summary>
    public async Task AddPickedAsync(IEnumerable<SkillAddCandidate> picked)
    {
        ArgumentNullException.ThrowIfNull(picked);
        var entries = new List<string>();
        foreach (var candidate in picked)
        {
            if (candidate.CanAdd)
            {
                entries.Add(candidate.Directory);
            }
        }

        if (entries.Count == 0)
        {
            return;
        }

        preferences.AddSkillImports(entries);
        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Removes one added folder from <c>skillImports</c>; a project, user or built-in skill has no such action.</summary>
    public void Remove(string importEntry)
    {
        if (importEntry.Length == 0)
        {
            return;
        }

        preferences.RemoveSkillImport(importEntry);
        Reload();
    }

    /// <summary>Opens a skill's folder in the platform's file manager; failures are logged, never surfaced as a dialog.</summary>
    public static void Reveal(string path)
    {
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + directory + "\"", UseShellExecute = true }
            : OperatingSystem.IsMacOS()
                ? new ProcessStartInfo { FileName = "open", Arguments = "\"" + directory + "\"", UseShellExecute = true }
                : new ProcessStartInfo { FileName = "xdg-open", Arguments = "\"" + directory + "\"", UseShellExecute = true };
        try
        {
            using var process = Process.Start(start);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            AppLogs.Settings.ZLogWarning($"revealing a skill folder failed: {exception.Message}");
        }
    }

    /// <summary>
    /// The effective membership of one collection: its stored entry when it has one, otherwise its default (every enabled
    /// skill for a root, <see cref="AgentSkillPlan.Default"/> for a kind).
    /// </summary>
    internal IReadOnlyList<string> EffectiveSet(string key)
    {
        var stored = SkillSettings.SetEntries(preferences.SkillSets, key);
        if (stored is not null)
        {
            return stored;
        }

        return IsRootSet(key) ? EnabledNames() : AgentSkillPlan.Default(key);
    }

    /// <summary>
    /// Puts one skill in or out of one collection and writes the table. A collection whose result equals its default drops its
    /// entry instead of storing the default, so "restore default" and an untouched collection mean the same thing on disk.
    /// </summary>
    internal void SetMembership(string skill, string key, bool on)
    {
        var names = new List<string>(EffectiveSet(key).Count + 1);
        foreach (var name in EffectiveSet(key))
        {
            if (!string.Equals(name, skill, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        if (on)
        {
            names.Add(skill);
        }

        var fallback = IsRootSet(key) ? EnabledNames() : AgentSkillPlan.Default(key);
        if (SameSet(names, fallback))
        {
            preferences.ResetSkillSet(key);
        }
        else
        {
            preferences.SetSkillSet(key, names);
        }

        RefreshSummary();
    }

    /// <summary>Recomputes the two count lines from the live preferences and the last discovery.</summary>
    internal void RefreshSummary()
    {
        var enabled = 0;
        foreach (var entry in discovery.Skills)
        {
            if (preferences.IsSkillEnabled(entry.Id) && preferences.IsSkillEnabled(entry.Name))
            {
                enabled++;
            }
        }

        SummaryText = SkillsStrings.SkillsSummary(
            TextFormat.Number(discovery.Skills.Count),
            TextFormat.Number(enabled),
            TextFormat.Number(preferences.SkillImports.Count));

        var project = 0;
        var global = 0;
        var builtIn = 0;
        foreach (var entry in discovery.Skills)
        {
            switch (entry.Scope)
            {
                case SkillScope.Project:
                    project++;
                    break;
                case SkillScope.Global:
                    global++;
                    break;
                case SkillScope.BuiltIn:
                    builtIn++;
                    break;
            }
        }

        SourcesText = SkillsStrings.SkillsSources(
                           TextFormat.Number(project),
                           TextFormat.Number(preferences.SkillImports.Count),
                           TextFormat.Number(global),
                           TextFormat.Number(builtIn))
                       + " · " + SkillsStrings.SkillsSourcesReadOnly;
    }

    private string? Workspace() => workspace();

    private async Task LoadAsync()
    {
        var workspaceDirectory = Workspace();
        var userDirectory = Agents.AgentRuntimeServices.UserDirectory();
        var productDirectory = Agents.AgentRuntimeServices.ProductSkillsDirectory;
        var preferenceSnapshot = SkillPreferences.From(preferences);
        ReadResult result;
        try
        {
            result = await BackgroundRead.RunAsync(
                _ => Task.FromResult(Read(workspaceDirectory, userDirectory, productDirectory, preferenceSnapshot)),
                CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Settings.ZLogWarning($"skills list failed: {exception.Message}");
            result = new ReadResult(SkillDiscovery.Empty, [], KindNames(workspaceDirectory, preferences.SkillSets));
        }

        if (!CanApply)
        {
            return;
        }

        discovery = result.Discovery;
        importReadings = result.Imports;
        kinds = result.KindNames;
        BuildGroups();
        RefreshSummary();
    }

    private ReadResult Read(
        string? workspaceDirectory,
        string? userDirectory,
        string? productDirectory,
        SkillPreferences preferenceSnapshot)
    {
        var discovery = SkillCatalog.Discover(SkillSources.Resolve(workspaceDirectory, userDirectory, productDirectory, preferenceSnapshot.Imports));
        var shadowedByPath = new Dictionary<string, ShadowedSkill>(StringComparer.OrdinalIgnoreCase);
        foreach (var shadowed in discovery.Shadowed)
        {
            shadowedByPath[shadowed.Path] = shadowed;
        }

        var imports = SkillSources.Imports(preferenceSnapshot.Imports, workspaceDirectory);
        var readings = new List<ImportReading>(imports.Count);
        foreach (var import in imports)
        {
            if (import.IsUnavailable)
            {
                continue;
            }

            var name = Path.GetFileName(import.Path);
            var description = string.Empty;
            var isWorkflow = false;
            var readFailed = false;
            var winner = string.Empty;
            if (import.Exists)
            {
                var file = Path.Combine(import.Path, SkillSources.SkillFileName);
                try
                {
                    var text = File.ReadAllText(file);
                    var (parsedName, parsedDescription) = SkillCatalog.ParseFrontMatter(text);
                    name = string.IsNullOrWhiteSpace(parsedName) ? name : parsedName;
                    description = parsedDescription ?? string.Empty;
                    isWorkflow = SkillCatalog.HasWorkflowFlag(text);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    readFailed = true;
                }

                winner = shadowedByPath.GetValueOrDefault(file)?.WinnerPath ?? string.Empty;
            }

            readings.Add(new ImportReading(import, name, description, isWorkflow, readFailed, winner));
        }

        return new ReadResult(discovery, readings, KindNames(workspaceDirectory, preferenceSnapshot.Sets));
    }

    /// <summary>
    /// The agent kinds the page offers a chip for: the built-in four, then any kind a template file or an existing
    /// <c>skillSets</c> entry names. Reading the templates is file IO, so this runs with the discovery on the pool.
    /// </summary>
    private IReadOnlyList<string> KindNames(string? workspaceDirectory, IReadOnlyList<string>? sets)
    {
        var names = new List<string>(BuiltInAgents.All.Count + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in BuiltInAgents.All)
        {
            if (seen.Add(kind.Name))
            {
                names.Add(kind.Name);
            }
        }

        try
        {
            if (workspaceDirectory is { Length: > 0 } && templates is not null)
            {
                foreach (var kind in templates.Resolve(workspaceDirectory).Agents)
                {
                    if (seen.Add(kind.Name))
                    {
                        names.Add(kind.Name);
                    }
                }
            }

            // A hand-written entry for a kind whose file is gone must still be editable.
            foreach (var entry in sets ?? [])
            {
                var separator = entry.IndexOf('|', StringComparison.Ordinal);
                var key = separator < 0 ? entry.Trim() : entry[..separator].Trim();
                if (key.Length > 0 && !IsRootSet(key) && seen.Add(key))
                {
                    names.Add(key);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.Settings.ZLogWarning($"agent kinds could not be read for the skills page: {exception.Message}");
        }

        return names;
    }

    private void BuildGroups()
    {
        groups.Clear();
        // Keyed by the winner's own file: discovery shadows a copy by the folder that owns a skill, so the copy belongs to
        // whichever row took that folder, whatever either copy calls itself.
        var shadowedByWinner = new Dictionary<string, List<ShadowedSkill>>(StringComparer.OrdinalIgnoreCase);
        foreach (var shadowed in discovery.Shadowed)
        {
            if (!shadowedByWinner.TryGetValue(shadowed.WinnerPath, out var copies))
            {
                copies = [];
                shadowedByWinner[shadowed.WinnerPath] = copies;
            }

            copies.Add(shadowed);
        }

        // The stored entry of each added folder, so the winning row's remove action writes back the same string that was added.
        var importByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reading in importReadings)
        {
            if (reading.Import.Exists)
            {
                importByFile[Path.Combine(reading.Import.Path, SkillSources.SkillFileName)] = reading.Import.Entry;
            }
        }

        var collections = new List<(string Key, string Label)>(kinds.Count + 2)
        {
            (SkillSettings.RegularSet, SkillsStrings.SkillsRootRegular),
            (SkillSettings.MainSet, SkillsStrings.SkillsRootMain),
        };
        foreach (var kind in kinds)
        {
            collections.Add((kind, kind));
        }

        var project = new List<SkillRowViewModel>();
        var added = new List<SkillRowViewModel>();
        var global = new List<SkillRowViewModel>();
        var builtIn = new List<SkillRowViewModel>();
        var usedByImport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in discovery.Skills)
        {
            var row = Row(
                entry,
                shadowedByWinner.GetValueOrDefault(entry.Path) ?? [],
                importByFile.GetValueOrDefault(entry.Path, string.Empty),
                problem: string.Empty,
                collections);
            switch (entry.Scope)
            {
                case SkillScope.Project:
                    project.Add(row);
                    break;
                case SkillScope.Imported:
                    added.Add(row);
                    usedByImport.Add(entry.Path);
                    break;
                case SkillScope.Global:
                    global.Add(row);
                    break;
                case SkillScope.BuiltIn:
                    builtIn.Add(row);
                    break;
            }
        }

        // Added folders that are not the effective copy: a name a project skill took, or a path that is gone. Both stay on the
        // page so they can be removed; neither can be switched, because no session reads them. Everything here was read on the
        // pool already, so building the page does no file IO.
        foreach (var reading in importReadings)
        {
            var import = reading.Import;
            var file = Path.Combine(import.Path, SkillSources.SkillFileName);
            if (import.Exists && usedByImport.Contains(file))
            {
                continue;
            }

            var problem = !import.Exists
                ? SkillsStrings.SkillsMissing(import.Path)
                : reading.ReadFailed
                    ? SkillsStrings.SkillsMissing(file)
                    : reading.ShadowedWinner.Length > 0
                        ? SkillsStrings.SkillsShadowed(reading.ShadowedWinner)
                        : string.Empty;
            added.Add(new SkillRowViewModel(
                this,
                preferences,
                Path.GetFileName(Path.TrimEndingDirectorySeparator(import.Path)),
                reading.Name,
                reading.Description,
                import.Exists ? file : string.Empty,
                SkillScope.Imported,
                reading.IsWorkflow,
                isEffective: false,
                importEntry: import.Entry,
                problem,
                sets: []));
        }

        Add(SkillsStrings.SkillsGroupProject, project);
        Add(SkillsStrings.SkillsGroupImported, added);
        Add(SkillsStrings.SkillsGroupGlobal, global);
        Add(SkillsStrings.SkillsGroupBuiltin, builtIn);
        OnPropertyChanged(nameof(HasGroups));

        void Add(string title, List<SkillRowViewModel> rows)
        {
            if (rows.Count > 0)
            {
                groups.Add(new SkillGroupViewModel(title, rows));
            }
        }
    }

    private SkillRowViewModel Row(
        SlashEntry entry,
        IReadOnlyList<ShadowedSkill> shadowed,
        string importEntry,
        string problem,
        IReadOnlyList<(string Key, string Label)> collections)
    {
        var conflict = problem;
        if (conflict.Length == 0 && shadowed.Count > 0)
        {
            var paths = new List<string>(shadowed.Count);
            foreach (var copy in shadowed)
            {
                paths.Add(copy.Path);
            }

            conflict = SkillsStrings.SkillsShadowed(string.Join(", ", paths));
        }

        var chips = new List<SkillSetChipViewModel>(collections.Count);
        foreach (var (key, label) in collections)
        {
            var set = EffectiveSet(key);
            chips.Add(new SkillSetChipViewModel(
                this,
                entry.Id,
                key,
                label,
                Contains(set, entry.Id) || Contains(set, entry.Name)));
        }

        return new SkillRowViewModel(
            this,
            preferences,
            entry.Id,
            entry.Name,
            entry.Description,
            entry.Path,
            entry.Scope,
            entry.IsWorkflow,
            isEffective: true,
            importEntry,
            conflict,
            chips);
    }

    /// <summary>
    /// The folders a pick offers: the picked folder itself when it holds a <c>SKILL.md</c> (it is one skill), otherwise every
    /// direct subfolder that does. A folder name already discovered, or claimed by an earlier candidate, makes the rest
    /// unselectable so the stored list never holds two copies of one folder; a folder already in the list says so.
    /// </summary>
    private static IReadOnlyList<SkillAddCandidate> Scan(
        string directory,
        string? workspaceDirectory,
        HashSet<string> existing,
        Dictionary<string, string> taken)
    {
        var folders = new List<string>(8);
        if (File.Exists(Path.Combine(directory, SkillSources.SkillFileName)))
        {
            folders.Add(directory);
        }
        else if (Directory.Exists(directory))
        {
            var children = Directory.GetDirectories(directory);
            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                if (File.Exists(Path.Combine(child, SkillSources.SkillFileName)))
                {
                    folders.Add(child);
                }
            }
        }

        var found = new List<SkillAddCandidate>(folders.Count);
        foreach (var folder in folders)
        {
            var file = Path.Combine(folder, SkillSources.SkillFileName);
            string name = Path.GetFileName(folder);
            var description = string.Empty;
            try
            {
                var (parsedName, parsedDescription) = SkillCatalog.ParseFrontMatter(File.ReadAllText(file));
                name = string.IsNullOrWhiteSpace(parsedName) ? name : parsedName;
                description = parsedDescription ?? string.Empty;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (existing.Contains(Path.TrimEndingDirectorySeparator(folder)))
            {
                found.Add(new SkillAddCandidate(SkillSources.StorePath(folder, workspaceDirectory), name, description, SkillAddState.AlreadyAdded));
                continue;
            }

            var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            if (taken.TryGetValue(id, out var takenBy))
            {
                found.Add(new SkillAddCandidate(SkillSources.StorePath(folder, workspaceDirectory), name, description, SkillAddState.NameTaken, takenBy));
                continue;
            }

            taken[id] = folder;
            found.Add(new SkillAddCandidate(SkillSources.StorePath(folder, workspaceDirectory), name, description, SkillAddState.Addable));
        }

        return found;
    }

    private IReadOnlyList<string> EnabledNames()
    {
        var ids = new List<string>(discovery.Skills.Count);
        foreach (var entry in discovery.Skills)
        {
            if (preferences.IsSkillEnabled(entry.Id) && preferences.IsSkillEnabled(entry.Name))
            {
                ids.Add(entry.Id);
            }
        }

        return ids;
    }

    private static bool IsRootSet(string key) =>
        string.Equals(key, SkillSettings.RegularSet, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, SkillSettings.MainSet, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(IReadOnlyList<string> names, string name)
    {
        foreach (var candidate in names)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameSet(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var name in left)
        {
            if (!Contains(right, name))
            {
                return false;
            }
        }

        return true;
    }

    private bool CanApply => !disposed && Environment.CurrentManagedThreadId == uiThread;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!CanApply)
        {
            return;
        }

        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(AddText));
        OnPropertyChanged(nameof(AddHeading));
        OnPropertyChanged(nameof(AddHintText));
        OnPropertyChanged(nameof(AddNoneText));
        OnPropertyChanged(nameof(CancelAddText));
        Reload();
    }

    /// <summary>One background read: the discovery, the added folders already parsed, and the agent kind names.</summary>
    private sealed record ReadResult(SkillDiscovery Discovery, IReadOnlyList<ImportReading> Imports, IReadOnlyList<string> KindNames);

    /// <summary>
    /// One added folder as the pool read it: its stored entry and resolved path, the front matter's name, description and
    /// workflow flag, whether the file could be read at all, and the winner's path when a same-named copy took its name.
    /// </summary>
    private sealed record ImportReading(
        SkillImport Import,
        string Name,
        string Description,
        bool IsWorkflow,
        bool ReadFailed,
        string ShadowedWinner);
}
