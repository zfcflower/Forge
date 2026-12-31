using System.ComponentModel;
using System.Globalization;
using System.Text;
using Forge.Logging;

namespace Forge.App.Localization;

/// <summary>
/// The live UI string table: one <c>string[]</c> per shipped language, generated at build time, plus the language the
/// user picked.
/// <para>A read costs one array index — <c>texts[id]</c>, no lock and no hash. The current language is a single array
/// reference swapped with <see cref="Volatile"/>, so a switch is atomic and a reader sees either the whole old table or
/// the whole new one. Only the data channel — a key kept as a string (<see cref="this[string]"/>, <see cref="Format(string,
/// ReadOnlySpan{object})"/>) — goes through a lazily built key-to-id map, because a key is a string only when it travelled as data.</para>
/// <para>XAML binds <c>{Binding [Key], Source={x:Static loc:Loc.Instance}}</c> (compiled indexer binding, AOT safe);
/// C# calls the typed accessors the generator emits. Switching the language raises <c>Item[]</c> and <c>Item</c> so every
/// bound text refreshes without a restart; view models that cache formatted strings listen to
/// <see cref="LanguageChanged"/>.</para>
/// </summary>
internal sealed class Loc : INotifyPropertyChanged
{
    /// <summary>The preference value that means "whatever the platform says".</summary>
    public const string System = "system";

    /// <summary>How many slots a plural group reserves, one per <see cref="PluralCategory"/>.</summary>
    private const int SlotsPerGroup = 6;

    private static readonly PropertyChangedEventArgs ItemChanged = new("Item[]");
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item");
    private static readonly PropertyChangedEventArgs NumberFormatChanged = new(nameof(NumberFormat));
    private static readonly object MissingGate = new();
    private static readonly HashSet<string> ReportedMissing = new(StringComparer.Ordinal);

    private string[]? texts;
    private LanguageInfo language;
    private int languageIndex;

    private Loc()
    {
        languageIndex = 0;
        language = LocTable.Languages[0];
    }

    private string[] CurrentTexts()
    {
        var current = Volatile.Read(ref texts);
        if (current is not null)
        {
            return current;
        }

        var loaded = Volatile.Read(ref language).Texts;
        Volatile.Write(ref texts, loaded);
        return loaded;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public static Loc Instance { get; } = new();

    /// <summary>The language on screen, never the <c>system</c> preference.</summary>
    public LanguageInfo Language => Volatile.Read(ref language);

    /// <summary>Every language this build ships, the neutral one first.</summary>
    public static IReadOnlyList<LanguageInfo> Languages => LocTable.Languages;

    /// <summary>This language's grouping, decimal separator and read-only everything else.</summary>
    public NumberFormatInfo NumberFormat => Volatile.Read(ref language).NumberFormat;

    /// <summary>The text of a key kept as data; <c>[key]</c> plus a one-time warning when the key does not exist.</summary>
    public string this[string key]
    {
        get
        {
            if (!string.IsNullOrEmpty(key) && KeyIndex.TryGet(key, out var id))
            {
                return CurrentTexts()[id];
            }

            ReportMissing(key);
            return "[" + key + "]";
        }
    }

    /// <summary>Formats the text of a key kept as data with this language's number format.</summary>
    public string Format(string key, params ReadOnlySpan<object?> args)
    {
        if (!string.IsNullOrEmpty(key) && KeyIndex.TryGet(key, out var id))
        {
            return Format(id, args);
        }

        ReportMissing(key);
        return "[" + key + "]";
    }

    /// <summary>
    /// Picks the language: <see cref="System"/> follows the platform, anything else is matched against the shipped tags and
    /// falls back to the neutral language when nothing is close enough. Called by the composition root on start-up and on
    /// every preference change.
    /// </summary>
    public void Apply(string preference)
    {
        var candidate = string.Equals(preference, System, StringComparison.OrdinalIgnoreCase)
            ? SystemLanguageDetector.Resolve(SystemLanguageDetector.ReadCurrent())
            : preference;

        SetLanguage(LanguageMatcher.Match(candidate, LocTable.Languages) ?? LocTable.Languages[0].Tag);
    }

    /// <summary>The text of a text id; the generated accessors are the only callers.</summary>
    internal string Text(int id) => CurrentTexts()[id];

    /// <summary>The formatted text of a text id.</summary>
    internal string Format(int id, params ReadOnlySpan<object?> args)
    {
        // One snapshot: the table comes from the same language as the number format, whatever a concurrent switch does.
        var info = Volatile.Read(ref language);
        return string.Format(info.NumberFormat, info.GetFormat(id), args);
    }

    internal string Format<T0>(int id, T0 arg0)
    {
        var info = Volatile.Read(ref language);
        return string.Format(info.NumberFormat, info.GetFormat(id), arg0);
    }

    internal string Format<T0, T1>(int id, T0 arg0, T1 arg1)
    {
        var info = Volatile.Read(ref language);
        return string.Format(info.NumberFormat, info.GetFormat(id), arg0, arg1);
    }

    internal string Format<T0, T1, T2>(int id, T0 arg0, T1 arg1, T2 arg2)
    {
        var info = Volatile.Read(ref language);
        return string.Format(info.NumberFormat, info.GetFormat(id), arg0, arg1, arg2);
    }

    /// <summary>
    /// The form of a plural group this language selects for <paramref name="count"/>. A category the language does not
    /// translate reads its <c>other</c> slot, which the generator already filled with that language's text — so the choice
    /// is made here once and costs one switch and one index.
    /// </summary>
    internal string Plural(int groupId, long count)
    {
        var info = Volatile.Read(ref language);
        var format = PluralFormat(info, groupId, count);
        var number = count.ToString("N0", info.NumberFormat);  // TextFormat.Number, from the same snapshot
        return string.Format(info.NumberFormat, format, number);
    }

    internal string Plural<T0>(int groupId, long count, T0 arg0)
    {
        var info = Volatile.Read(ref language);
        var format = PluralFormat(info, groupId, count);
        var number = count.ToString("N0", info.NumberFormat);
        return string.Format(info.NumberFormat, format, number, arg0);
    }

    internal string Plural<T0, T1>(int groupId, long count, T0 arg0, T1 arg1)
    {
        var info = Volatile.Read(ref language);
        var format = PluralFormat(info, groupId, count);
        var number = count.ToString("N0", info.NumberFormat);
        return string.Format(info.NumberFormat, format, number, arg0, arg1);
    }

    internal string Plural(int groupId, long count, params ReadOnlySpan<object?> args)
    {
        var info = Volatile.Read(ref language);
        var format = PluralFormat(info, groupId, count);

        // Always formatted: `{0}` is the count, and a group with no other placeholder still has to substitute it. The
        // fixed-arity overloads cover every shipped group without an argument array.
        var number = count.ToString("N0", info.NumberFormat);  // TextFormat.Number, from the same snapshot
        return args.Length switch
        {
            0 => string.Format(info.NumberFormat, format, number),
            1 => string.Format(info.NumberFormat, format, number, args[0]),
            2 => string.Format(info.NumberFormat, format, number, args[0], args[1]),
            _ => string.Format(info.NumberFormat, format, [number, .. args]),
        };
    }

    private static CompositeFormat PluralFormat(LanguageInfo info, int groupId, long count)
    {
        // The generator writes six slots per group; this is the only place that assumes it, so it says so once.
        global::System.Diagnostics.Debug.Assert(
            info.Texts.Length == LocTable.Keys.Length + (LocTable.PluralGroupCount * SlotsPerGroup));

        return info.GetFormat(Slot(groupId, PluralRules.Select(info.PluralRule, count)));
    }

    /// <summary>The text id of a key that arrived as data; a key this build does not know answers false.</summary>
    internal static bool TryGetId(string key, out int id) => KeyIndex.TryGet(key, out id);

    /// <summary>
    /// The language "follow the system" resolves to right now, whatever is on screen: what the picker names next to that
    /// choice. Read from the platform on every call, because the platform can change it under a running app.
    /// </summary>
    internal static LanguageInfo SystemLanguage
    {
        get
        {
            var index = IndexOf(SystemLanguageDetector.Resolve(SystemLanguageDetector.ReadCurrent()));
            return LocTable.Languages[index < 0 ? 0 : index];
        }
    }

    /// <summary>The text id of one plural form; a group's slots follow every normal key.</summary>
    private static int Slot(int groupId, PluralCategory category) =>
        LocTable.Keys.Length + (groupId * SlotsPerGroup) + (int)category;

    /// <summary>Swaps the whole table, then tells every subscriber; a switch to the language already showing changes nothing.</summary>
    private void SetLanguage(string tag)
    {
        var index = IndexOf(tag);
        if (index < 0 || (index == languageIndex && Volatile.Read(ref texts) is not null))
        {
            return;
        }

        var previous = Volatile.Read(ref language);
        var next = LocTable.Languages[index];
        var nextTexts = next.Texts;
        Volatile.Write(ref texts, nextTexts);
        Volatile.Write(ref language, next);
        languageIndex = index;
        if (!ReferenceEquals(previous, next))
        {
            previous.ClearFormatCache();
        }

        Raise();
        RaiseLanguageChanged();
    }

    private static int IndexOf(string tag)
    {
        for (var index = 0; index < LocTable.Languages.Length; index++)
        {
            if (string.Equals(LocTable.Languages[index].Tag, tag, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static void ReportMissing(string? key)
    {
        lock (MissingGate)
        {
            if (!ReportedMissing.Add(key ?? string.Empty))
            {
                return;
            }
        }

        ForgeLog.Warn("loc", $"missing key: {key}");
    }

    /// <summary>
    /// Raises both indexer notifications: <c>Item[]</c> is the documented INPC convention, and the UI framework's compiled
    /// indexer binding — the <c>{Binding [Key], Source=...}</c> pattern this table is bound with — only refreshes on the
    /// indexer property name itself, so one name alone would leave every bound text stale.
    /// </summary>
    private void Raise()
    {
        RaisePropertyChanged(ItemChanged);
        RaisePropertyChanged(IndexerChanged);
        // The number fields take their format from here; a switch has to re-read it or input and display would diverge.
        RaisePropertyChanged(NumberFormatChanged);
    }

    private void RaiseLanguageChanged() => RaiseAll(LanguageChanged, handler => handler(this, EventArgs.Empty));

    private void RaisePropertyChanged(PropertyChangedEventArgs changed) => RaiseAll(PropertyChanged, handler => handler(this, changed));

    /// <summary>
    /// Invokes every subscriber on its own: one failing subscriber — a control of a closed window whose dispatcher is
    /// gone — must not stop the rest from refreshing or turn a language switch into an error for the caller. The failure
    /// is reported, not hidden.
    /// </summary>
    private static void RaiseAll<THandler>(THandler? callbacks, Action<THandler> invoke)
        where THandler : Delegate
    {
        if (callbacks is null)
        {
            return;
        }

        foreach (var callback in callbacks.GetInvocationList())
        {
            try
            {
                invoke((THandler)callback);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("loc", $"a language notification subscriber failed: {exception.Message}", exception);
            }
        }
    }

    /// <summary>
    /// The key-to-id map, built by the type initializer of this class on first use: only a key that arrived as data needs
    /// it, and the CLR already guarantees the build runs once, before any reader can see a half-filled dictionary.
    /// </summary>
    private static class KeyIndex
    {
        private static readonly Dictionary<string, int> Ids = Build();

        internal static bool TryGet(string key, out int id) => Ids.TryGetValue(key, out id);

        private static Dictionary<string, int> Build()
        {
            var keys = LocTable.Keys;
            var map = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
            for (var id = 0; id < keys.Length; id++)
            {
                map[keys[id]] = id;
            }

            return map;
        }
    }
}
