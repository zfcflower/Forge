using System.ComponentModel;
using Forge.App.ViewModels;

namespace Forge.App.Localization;

/// <summary>
/// The list of UI language choices, shared by the settings section and the first-run wizard so the two can never drift:
/// "follow the system" first — naming the language it currently resolves to — then every language this build ships, each
/// in its own script. Checking one writes <see cref="Preferences.AppPreferences.Language"/>; unchecking is ignored, so the
/// group behaves like a radio group without a converter.
/// <para>A new language appears here without touching this file, and a language switch rebuilds the list because the first
/// entry's text changes with it.</para>
/// </summary>
internal sealed class LanguagePicker : ObservableObject, IDisposable
{
    private readonly Preferences.AppPreferences preferences;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private LanguageChoice[] choices;
    private bool disposed;

    public LanguagePicker(Preferences.AppPreferences preferences)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        this.preferences.PropertyChanged += OnPreferencesChanged;
        choices = Build();
    }

    /// <summary>
    /// "Follow the system" first — naming the language the system resolves to, not the one on screen — then every shipped
    /// language.
    /// </summary>
    public IReadOnlyList<LanguageChoice> Choices => choices;

    /// <summary>The choice matching the stored language preference (used by ComboBox pickers).</summary>
    public LanguageChoice? SelectedChoice
    {
        get
        {
            var current = Current();
            return choices.FirstOrDefault(choice => string.Equals(choice.Tag, current, StringComparison.Ordinal))
                ?? (choices.Length > 0 ? choices[0] : null);
        }
        set
        {
            if (value is not null && !string.Equals(Current(), value.Tag, StringComparison.Ordinal))
            {
                Select(value.Tag);
            }
        }
    }

    /// <summary>Drops the subscriptions; a disposed picker no longer follows the language or the preference.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        preferences.PropertyChanged -= OnPreferencesChanged;
    }

    private LanguageChoice[] Build()
    {
        var options = new LanguageChoice[Loc.Instance.Languages.Count + 1];
        options[0] = new LanguageChoice(Select, Current, Loc.System, LanguageStrings.LanguageSystemResolved(Loc.SystemLanguage.Endonym));
        for (var index = 0; index < Loc.Instance.Languages.Count; index++)
        {
            var language = Loc.Instance.Languages[index];
            options[index + 1] = new LanguageChoice(Select, Current, language.Tag, language.Endonym);
        }

        return options;
    }

    /// <summary>UI thread only: the setter raises PropertyChanged, which the root turns into a Loc update and the store a write.</summary>
    private void Select(string tag) => preferences.Language = tag;

    /// <summary>The stored choice, read live so a rebuilt list cannot point at a stale option.</summary>
    private string Current() => preferences.Language;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: these properties are bound on the thread
        // that built the picker.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        choices = Build();
        OnPropertyChanged(nameof(Choices));
        OnPropertyChanged(nameof(SelectedChoice));
    }

    /// <summary>
    /// The choice can change without a language switch: "follow the system" while the system already resolves to the
    /// language on screen leaves <see cref="Loc.Language"/> unchanged, so the selection refreshes from the preference.
    /// </summary>
    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(Preferences.AppPreferences.Language), StringComparison.Ordinal))
        {
            return;
        }

        foreach (var choice in choices)
        {
            choice.RaiseSelection();
        }

        OnPropertyChanged(nameof(SelectedChoice));
    }
}

/// <summary>One row of the picker: the value to store, the text to show, and whether it is the stored choice.</summary>
internal sealed class LanguageChoice : ObservableObject
{
    private readonly Action<string> select;
    private readonly Func<string> current;

    internal LanguageChoice(Action<string> select, Func<string> current, string tag, string text)
    {
        this.select = select;
        this.current = current;
        Tag = tag;
        Text = text;
    }

    /// <summary><see cref="Loc.System"/> or a shipped language tag.</summary>
    public string Tag { get; }

    /// <summary>The language's own name, or "Follow system (currently …)".</summary>
    public string Text { get; }

    /// <summary>
    /// True when the preference holds this tag; checking one writes the preference, unchecking one is ignored. Read from the
    /// preference rather than captured, so a list rebuilt after a switch cannot show the previous selection.
    /// </summary>
    public bool IsSelected
    {
        get => string.Equals(current(), Tag, StringComparison.Ordinal);
        set
        {
            if (value)
            {
                select(Tag);
            }
        }
    }

    internal void RaiseSelection() => OnPropertyChanged(nameof(IsSelected));
}
