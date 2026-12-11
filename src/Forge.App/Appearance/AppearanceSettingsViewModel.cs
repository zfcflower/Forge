using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Appearance;

/// <summary>
/// The <c>appearance</c> settings section: one <see cref="FontGroupViewModel"/> for the UI font and one for the code font.
/// UI thread only. Edits go through the <see cref="AppPreferences"/> setters (validation and persistence belong to the
/// preferences foundation); external changes to the preferences are echoed back into the editors.
/// <para>The installed font list is enumerated once, in the background, and published to both groups on the UI thread
/// (<see cref="PublishFamilies"/>).</para>
/// </summary>
internal sealed class AppearanceSettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppPreferences preferences;

    /// <summary>
    /// The dispatcher of the running application's UI thread when this view model was built on it, otherwise null (a plain
    /// host or pool thread, whose own dispatcher may be stale and unpumped, so a post to it would never run).
    /// Deliberately not <c>Dispatcher.UIThread</c>: reading that property off the UI thread creates a UI dispatcher
    /// on the calling thread, which then hijacks the platform the next headless session sets up.
    /// </summary>
    private readonly Dispatcher? dispatcher;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool disposed;

    /// <summary>Starts loading <paramref name="catalog"/> in the background; the groups' families fill in when it completes.</summary>
    public AppearanceSettingsViewModel(AppPreferences preferences, SystemFontCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(catalog);

        this.preferences = preferences;
        dispatcher = Application.Current is { } app && app.CheckAccess() ? app.Dispatcher : null;
        Ui = new FontGroupViewModel(preferences, FontGroupKind.Ui);
        Code = new FontGroupViewModel(preferences, FontGroupKind.Code);
        Language = new LanguageSettingsViewModel(preferences);

        preferences.PropertyChanged += OnPreferencesChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        // The load is started, not awaited: the constructor runs on the UI thread and must not block on font
        // enumeration. Nothing observes the task, and LoadFamiliesAsync never faults.
        _ = LoadFamiliesAsync(catalog);
    }

    public FontGroupViewModel Ui { get; }

    public FontGroupViewModel Code { get; }

    /// <summary>
    /// The UI language: "follow the system" plus every language this build ships. It is the first block of the page because
    /// it is the one choice that changes every other label on it; it was a section of its own, which made "how the app looks"
    /// and "what language it speaks" two stops in the same group.
    /// </summary>
    public LanguageSettingsViewModel Language { get; }

    /// <summary>
    /// The theme segments in <see cref="ThemeOrder"/> order, in the current language: the capsule draws one segment per entry.
    /// </summary>
    public IReadOnlyList<string> ThemeLabels { get; private set; } = ThemeText();

    /// <summary>
    /// The chosen segment. <see cref="ThemeOrder"/> is the one place that says which index means which variant - both this
    /// property and <see cref="ThemeLabels"/> are built from it, so an index can never name one mode in the data and another
    /// in the UI. Writing it stores the variant; the <see cref="AppearanceApplier"/> that already listens to the preferences
    /// pushes it onto the application, so the switch needs no apply step of its own here.
    /// </summary>
    public int ThemeIndex
    {
        get => Array.IndexOf(ThemeOrder, preferences.Theme);
        set
        {
            if (value >= 0 && value < ThemeOrder.Length && preferences.Theme != ThemeOrder[value])
            {
                preferences.Theme = ThemeOrder[value];
            }
        }
    }

    private void RaiseTheme()
    {
        OnPropertyChanged(nameof(ThemeIndex));
    }

    /// <summary>The segments' order: index i is <c>ThemeLabels[i]</c> and means <c>ThemeOrder[i]</c>.</summary>
    private static readonly ThemeMode[] ThemeOrder = [ThemeMode.System, ThemeMode.Light, ThemeMode.Dark];

    /// <summary>The three segment labels, read in the current language and in <see cref="ThemeOrder"/> order.</summary>
    private static string[] ThemeText() =>
    [
        AppearanceStrings.AppearanceThemeSystem,
        AppearanceStrings.AppearanceThemeLight,
        AppearanceStrings.AppearanceThemeDark,
    ];

    /// <summary>Unsubscribes from the preferences and <c>Loc.LanguageChanged</c>. Idempotent.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        preferences.PropertyChanged -= OnPreferencesChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Language.Dispose();
    }

    private async Task LoadFamiliesAsync(SystemFontCatalog catalog)
    {
        IReadOnlyList<string> families;
        try
        {
            // Resume on the thread that constructed the view model when it has a synchronization context (the app's UI
            // thread); a context-less host resumes on the pool, which PublishFamilies handles.
            families = await catalog.GetFamiliesAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The catalog contract says it does not throw; a failing source must still leave an editable section.
            AppLogs.Appearance.ZLogWarning($"the font catalog failed: {exception.Message}");
            families = [];
        }

        PublishFamilies(families);
    }

    /// <summary>
    /// Hands the list over on the constructing thread: bound controls may only be told from their own thread, and the
    /// continuation after the background enumeration is only back on that thread when it has a synchronization context.
    /// A thread without a dispatcher assigns straight away; with a dispatcher the list is only posted and the completion comes
    /// from the posted action.
    /// </summary>
    private void PublishFamilies(IReadOnlyList<string> families)
    {
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            AssignFamilies(families);
            return;
        }

        // Off the constructing thread: only the posted action may touch the groups.
        dispatcher.Post(() => AssignFamilies(families));
    }

    /// <summary>
    /// Re-reads both groups' chain, size and preview from the preferences. The preferences finish loading after this
    /// view model is built and the load raises no PropertyChanged, so without this the editors would keep the defaults and
    /// a later commit would write that stale text over the saved value. UI thread only.
    /// </summary>
    internal void SyncAll()
    {
        if (disposed)
        {
            return;
        }

        Ui.SyncFamily();
        Ui.SyncSize();
        Code.SyncFamily();
        Code.SyncSize();
    }

    private void AssignFamilies(IReadOnlyList<string> families)
    {
        Ui.SetFamilies(families);
        Code.SetFamilies(families);
    }

    /// <summary>Echoes an external edit (another view, a reset elsewhere) into the editors.</summary>
    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppPreferences.UiFontFamily):
                Ui.SyncFamily();
                break;
            case nameof(AppPreferences.UiFontSize):
                Ui.SyncSize();
                break;
            case nameof(AppPreferences.CodeFontFamily):
                Code.SyncFamily();
                break;
            case nameof(AppPreferences.CodeFontSize):
                Code.SyncSize();
                break;
            case nameof(AppPreferences.Theme):
                RaiseTheme();
                break;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: both groups are bound on the
        // thread that built the section.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        ThemeLabels = ThemeText();
        OnPropertyChanged(nameof(ThemeLabels));
        Ui.RefreshText();
        Code.RefreshText();
    }
}

/// <summary>Which pair of <see cref="AppPreferences"/> font properties a <see cref="FontGroupViewModel"/> edits.</summary>
internal enum FontGroupKind
{
    Ui,
    Code,
}

/// <summary>
/// One font group (a chain of families + the size + the preview + the reset) bound by <c>AppearanceSettingsView</c>.
/// <para>The chain is edited as tags: picking a family appends it, removing a tag drops it, and the preference text is the
/// tags joined with <see cref="FontFamilyChain.Separator"/>. Order is the fallback priority and is never rearranged by the
/// editor - dropping and re-picking a tag is how a family moves.</para>
/// </summary>
internal sealed class FontGroupViewModel : ObservableObject, ITagField
{
    public const int MinSize = (int)AppPreferences.MinFontSize;
    public const int MaxSize = (int)AppPreferences.MaxFontSize;
    public const int SizeStep = 1;

    /// <summary>How many matching rows the picker renders at once: a machine has a few hundred families and a list that
    /// scrolls through all of them holds a container for each, so the tail is reached through the search box instead.</summary>
    public const int MaxOptions = 100;

    /// <summary>
    /// The most families one chain may hold. Two cover a script pair (a Latin face and the CJK one behind it); six leaves room
    /// for a few spares without turning the field into a second list or the chain into a lookup nobody can reason about.
    /// </summary>
    public const int MaxFamilies = 6;

    // The numeric-up-down range takes decimal(?); the XAML compiler will not convert these int constants, so
    // AppearanceSettingsView binds the decimal mirrors below. The numbers themselves stay in one place.
    public static decimal MinSizeDecimal => MinSize;

    public static decimal MaxSizeDecimal => MaxSize;

    public static decimal SizeStepDecimal => SizeStep;

    private readonly AppPreferences preferences;
    private readonly FontGroupKind kind;
    private readonly RelayCommand resetCommand;

    /// <summary>Every family this system has, in catalogue order; the picker lists this set, filtered.</summary>
    private readonly List<FontFamilyItem> catalog = [];

    /// <summary>One item per family name the group ever shows, so a tag and its picker row are the same object.</summary>
    private readonly Dictionary<string, FontFamilyItem> items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False until the catalogue arrives; a stored name is treated as installed until then (no dashed flash).</summary>
    private bool catalogLoaded;

    /// <summary>Backing store of <see cref="Options"/>; a new list per filter edit, so the items control hears one change.</summary>
    private List<FontFamilyItem> options = [];

    /// <summary>True when the filter matches more families than <see cref="MaxOptions"/>, so the picker lists only a prefix.</summary>
    private bool truncated;

    private decimal? size;
    private FontFamily previewFamily;
    private string previewFamilyName;
    private string filter = string.Empty;

    /// <summary>How many families match the filter; <see cref="Options"/> is capped at <see cref="MaxOptions"/> of them.</summary>
    private int matching;

    internal FontGroupViewModel(AppPreferences preferences, FontGroupKind kind)
    {
        this.preferences = preferences;
        this.kind = kind;
        size = (decimal)StoredSize;
        previewFamilyName = StoredFamily;
        previewFamily = FontFamilyChain.Parse(previewFamilyName);
        resetCommand = new RelayCommand(Reset);
        SyncFamily();
    }

    /// <summary>Group heading in the current language.</summary>
    public string Title => kind == FontGroupKind.Ui ? AppearanceStrings.AppearanceUiTitle : AppearanceStrings.AppearanceCodeTitle;

    public string FamilyLabel => AppearanceStrings.AppearanceFamily;

    public string SizeLabel => AppearanceStrings.AppearanceSize;

    public string ResetText => AppearanceStrings.AppearanceReset;

    /// <summary>What the empty field says: the families are picked, not typed.</summary>
    public string EmptyText => AppearanceStrings.AppearanceFamilyEmpty;

    public string SearchHint => AppearanceStrings.AppearanceFamilySearch;

    /// <summary>Footer of the picker: how much of the catalogue is listed, what the order means, or that the chain is full.</summary>
    public string PickerHint => truncated
        ? AppearanceStrings.AppearanceFamilyTruncated(Options.Count, matching)
        : CanAdd ? AppearanceStrings.AppearanceFamilyOrder : AppearanceStrings.AppearanceFamilyFull;

    /// <summary>Sample sentence rendered with <see cref="PreviewFamily"/>/<see cref="PreviewSize"/>.</summary>
    public string PreviewText => kind == FontGroupKind.Ui ? AppearanceStrings.AppearanceUiPreview : AppearanceStrings.AppearanceCodePreview;

    /// <summary>The chosen families, in chain order; the field draws one tag per entry.</summary>
    public ObservableCollection<FontFamilyItem> Tags { get; } = [];

    /// <summary>The picker's rows: installed families matching <see cref="Filter"/>, in catalogue order.</summary>
    public IReadOnlyList<FontFamilyItem> Options => options;

    public bool HasTags => Tags.Count > 0;

    /// <summary>Whether another family may be appended; the picker's rows are disabled while the chain is full.</summary>
    public bool CanAdd => Tags.Count < MaxFamilies;

    /// <summary>The picker's search box; filters <see cref="Options"/>, never edits the chain.</summary>
    public string Filter
    {
        get => filter;
        set
        {
            if (Set(ref filter, value ?? string.Empty))
            {
                Refilter();
            }
        }
    }

    /// <summary>True while the catalogue is still being read (the picker shows a line instead of an empty list).</summary>
    public bool ShowsLoading => !catalogLoaded;

    /// <summary>True when the catalogue is in and the filter matches nothing.</summary>
    public bool ShowsNoMatch => catalogLoaded && Options.Count == 0;

    /// <summary>
    /// One line under the field saying what actually draws the text: with a chain, the first family and the one that supplies
    /// the rest of the glyphs; with none, the system default.
    /// </summary>
    public string EffectiveText
    {
        get
        {
            var names = FontFamilyChain.Split(StoredFamily);
            if (names.Count == 0)
            {
                return AppearanceStrings.AppearanceFamilyEffectiveNone;
            }

            var resolved = names.Where(Installed).ToList();
            if (resolved.Count == 0)
            {
                return AppearanceStrings.AppearanceFamilyEffectiveMissing;
            }

            return resolved.Count > 1
                ? AppearanceStrings.AppearanceFamilyEffectiveChain(resolved[0], resolved[1])
                : AppearanceStrings.AppearanceFamilyEffectiveSingle(resolved[0]);
        }
    }

    /// <summary>Bound to <c>NumericUpDown.Value</c>; setting applies immediately (null is ignored).</summary>
    public decimal? Size
    {
        get => size;
        set
        {
            // NumericUpDown clears its value while the user edits the text into an invalid state; there is nothing to apply.
            if (value is not { } requested)
            {
                return;
            }

            // The spec's step is 1 (integer sizes); typed fractions round half away from zero.
            var rounded = (double)Math.Round(requested, MidpointRounding.AwayFromZero);
            if (kind == FontGroupKind.Ui)
            {
                preferences.UiFontSize = rounded;
            }
            else
            {
                preferences.CodeFontSize = rounded;
            }

            SyncSize();
        }
    }

    public FontFamily PreviewFamily => previewFamily;

    public double PreviewSize => StoredSize;

    /// <summary>Resets only this group's chain and size to the defaults of <see cref="AppPreferences"/>.</summary>
    public ICommand ResetCommand => resetCommand;

    private string StoredFamily => kind == FontGroupKind.Ui ? preferences.UiFontFamily : preferences.CodeFontFamily;

    private double StoredSize => kind == FontGroupKind.Ui ? preferences.UiFontSize : preferences.CodeFontSize;

    /// <summary>
    /// Appends a family to the chain (the end of the fallback order). Does nothing when it is already in the chain, and nothing
    /// once the chain holds <see cref="MaxFamilies"/> families.
    /// </summary>
    public void Add(string family)
    {
        if (string.IsNullOrWhiteSpace(family) || !CanAdd)
        {
            return;
        }

        var names = FontFamilyChain.Split(StoredFamily).ToList();
        if (names.Any(name => string.Equals(name, family, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        names.Add(family);
        WriteFamily(names);
    }

    /// <summary>Drops one family from the chain, leaving the order of the others alone.</summary>
    public void Remove(FontFamilyItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var names = FontFamilyChain.Split(StoredFamily)
            .Where(name => !string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        WriteFamily(names);
    }

    // ITagField: the shared tag field edits this chain through the same members the Mermaid type list offers.
    IReadOnlyList<ITagItem> ITagField.Tags => Tags;

    IReadOnlyList<ITagItem> ITagField.Options => Options;

    string ITagField.Label => FamilyLabel;

    void ITagField.Pick(string name) => Add(name);

    void ITagField.Remove(ITagItem item)
    {
        if (item is FontFamilyItem family)
        {
            Remove(family);
        }
    }

    /// <summary>
    /// Publishes the installed families: the picker's rows, plus the install state of every tag already in the chain (a name
    /// the user carried over from another machine is drawn dashed rather than dropped).
    /// </summary>
    internal void SetFamilies(IReadOnlyList<string> families)
    {
        catalog.Clear();
        foreach (var name in families)
        {
            catalog.Add(ItemFor(name));
        }

        catalogLoaded = true;

        // Names the chain carries are looked up first, so a tag created before the catalogue arrived is the same object.
        var installed = new HashSet<string>(families, StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Values)
        {
            item.SetInstalled(installed.Contains(item.Name));
        }

        Refilter();
        OnPropertyChanged(nameof(ShowsLoading));
        OnPropertyChanged(nameof(ShowsNoMatch));
        OnPropertyChanged(nameof(EffectiveText));
    }

    /// <summary>Re-reads the chain preference into the tags and the preview; called for external changes and after a write.</summary>
    internal void SyncFamily()
    {
        var stored = StoredFamily;
        var names = FontFamilyChain.Split(stored);

        var ordered = new List<FontFamilyItem>(names.Count);
        for (var i = 0; i < names.Count; i++)
        {
            var item = ItemFor(names[i]);
            item.SetOrder(i + 1);
            ordered.Add(item);
        }

        foreach (var item in items.Values)
        {
            if (!ordered.Contains(item))
            {
                item.SetOrder(0);
            }
        }

        // Rebuilt rather than diffed: a chain has a handful of entries and the order is the whole value of the list.
        Tags.Clear();
        foreach (var item in ordered)
        {
            Tags.Add(item);
        }

        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(PickerHint));
        OnPropertyChanged(nameof(EffectiveText));

        // Only a changed chain needs a new preview; comparing the source text avoids relying on FontFamily equality.
        if (!string.Equals(previewFamilyName, stored, StringComparison.Ordinal))
        {
            previewFamilyName = stored;
            previewFamily = FontFamilyChain.Parse(stored);
            OnPropertyChanged(nameof(PreviewFamily));
        }
    }

    /// <summary>Re-reads the size preference into the spin box and the preview; the preference already clamped it.</summary>
    internal void SyncSize()
    {
        var stored = (decimal)StoredSize;
        if (size != stored)
        {
            size = stored;
            OnPropertyChanged(nameof(Size));
        }

        OnPropertyChanged(nameof(PreviewSize));
    }

    /// <summary>Re-reads the strings that come from <see cref="Loc"/> after a language switch.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(FamilyLabel));
        OnPropertyChanged(nameof(SizeLabel));
        OnPropertyChanged(nameof(ResetText));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(PickerHint));
        OnPropertyChanged(nameof(EffectiveText));
    }

    /// <summary>True when this system has the family; a name read before the catalogue arrived counts as installed.</summary>
    private bool Installed(string name) =>
        !catalogLoaded || items.TryGetValue(name, out var item) && item.Installed;

    /// <summary>The item for a family name, created on first sight; a name outside the catalogue is not installed.</summary>
    private FontFamilyItem ItemFor(string name)
    {
        if (items.TryGetValue(name, out var existing))
        {
            return existing;
        }

        var item = new FontFamilyItem(name);
        if (catalogLoaded)
        {
            item.SetInstalled(catalog.Any(known => string.Equals(known.Name, name, StringComparison.OrdinalIgnoreCase)));
        }

        items.Add(name, item);
        return item;
    }

    /// <summary>
    /// Rebuilds the picker's rows for the current filter. A fresh list assigned once, not a per-row add: the control hears one
    /// change instead of one per family, and typing in the search box stays free of a re-layout per entry.
    /// </summary>
    private void Refilter()
    {
        var listed = new List<FontFamilyItem>(Math.Min(catalog.Count, MaxOptions));
        matching = 0;
        foreach (var item in catalog)
        {
            if (filter.Length > 0 && !item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matching++;
            if (listed.Count < MaxOptions)
            {
                listed.Add(item);
            }
        }

        options = listed;
        truncated = matching > listed.Count;
        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(ShowsNoMatch));
        OnPropertyChanged(nameof(PickerHint));
    }

    /// <summary>Writes the chain, then re-reads it: the setter may store the same text (a no-op raise), so nothing is assumed.</summary>
    private void WriteFamily(IReadOnlyList<string> names)
    {
        var text = FontFamilyChain.Join(names);
        if (kind == FontGroupKind.Ui)
        {
            preferences.UiFontFamily = text;
        }
        else
        {
            preferences.CodeFontFamily = text;
        }

        SyncFamily();
    }

    private void Reset()
    {
        if (kind == FontGroupKind.Ui)
        {
            preferences.UiFontFamily = AppPreferences.DefaultUiFontFamily;
            preferences.UiFontSize = AppPreferences.DefaultUiFontSize;
        }
        else
        {
            preferences.CodeFontFamily = AppPreferences.DefaultCodeFontFamily;
            preferences.CodeFontSize = AppPreferences.DefaultCodeFontSize;
        }

        // Same reasoning as WriteFamily: the defaults may already be stored, so the editors are re-read explicitly.
        SyncFamily();
        SyncSize();
    }
}

/// <summary>
/// One font family as both a tag in the field and a row of the picker, so the two always agree on whether the chain holds it
/// and where. Only <see cref="Order"/> and <see cref="Installed"/> change after construction.
/// </summary>
internal sealed class FontFamilyItem : ObservableObject, ITagItem
{
    private bool installed = true;
    private int order;

    public FontFamilyItem(string name) => Name = name;

    public string Name { get; }

    /// <summary>False for a family the chain carries but this system does not have; its tag is drawn dashed and skipped.</summary>
    public bool Installed => installed;

    /// <summary>The same fact for the shared tag field, which draws any unavailable value dashed.</summary>
    public bool IsMissing => !installed;

    /// <summary>1-based place in the fallback chain; 0 when the family is not in it.</summary>
    public int Order => order;

    public bool IsSelected => order > 0;

    internal void SetInstalled(bool value)
    {
        if (installed == value)
        {
            return;
        }

        installed = value;
        OnPropertyChanged(nameof(Installed));
    }

    internal void SetOrder(int value)
    {
        if (order == value)
        {
            return;
        }

        order = value;
        OnPropertyChanged(nameof(Order));
        OnPropertyChanged(nameof(IsSelected));
    }
}
