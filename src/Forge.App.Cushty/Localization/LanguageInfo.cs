using System.Globalization;
using System.Text;

namespace Forge.App.Localization;

/// <summary>
/// One UI language this build ships: what the settings section calls it, how it counts, and how the texts of this
/// language are reached. Produced by the localization generator into <c>LocTable.Languages</c> and never built by hand,
/// so adding a language is one <c>Localization/&lt;tag&gt;.resx</c> and nothing else.
/// <para>The texts are behind a <see cref="Func{TResult}"/> so the strings of a language the user never picks are never
/// loaded: the type initializer of <c>LocTable_&lt;tag&gt;</c> runs on the first read, not at start-up.</para>
/// <para>The format pack is per language, not per region: <see cref="NumberFormat"/> is the invariant
/// <see cref="NumberFormatInfo"/> with this language's two separators, made read-only because every caller formats with
/// it. The two time patterns are stored as text because they are handed to <see cref="string.ToString(string)"/>.</para>
/// </summary>
internal sealed class LanguageInfo
{
    private readonly Func<string[]> loadTexts;
    private CompositeFormat?[]? formats;

    private LanguageInfo(
        string tag,
        string endonym,
        string fallbackTag,
        string pluralRule,
        string clockPattern,
        string shortStampPattern,
        NumberFormatInfo numberFormat,
        Func<string[]> loadTexts)
    {
        Tag = tag;
        Endonym = endonym;
        FallbackTag = fallbackTag;
        PluralRule = pluralRule;
        ClockPattern = clockPattern;
        ShortStampPattern = shortStampPattern;
        NumberFormat = numberFormat;
        this.loadTexts = loadTexts;
    }

    /// <summary>The BCP-47 tag this build ships, e.g. <c>en</c> or <c>zh-Hans</c>; the value the preference stores.</summary>
    public string Tag { get; }

    /// <summary>The language's own name (<c>English</c>, <c>中文(简体)</c>): shown in the picker whatever the UI language is.</summary>
    public string Endonym { get; }

    /// <summary>
    /// The tag this language falls back to for a key it does not translate. Only the generator reads it — the missing
    /// slots are already filled in at build time — so it is here to say in one place what a language's parent is.
    /// </summary>
    public string FallbackTag { get; }

    /// <summary>The CLDR plural rule id this language counts by; see <see cref="PluralRules"/>.</summary>
    public string PluralRule { get; }

    /// <summary>A <see cref="DateTimeOffset"/> pattern for a wall-clock time, e.g. <c>HH:mm:ss</c>.</summary>
    public string ClockPattern { get; }

    /// <summary>A <see cref="DateTimeOffset"/> pattern for month-day and minute, e.g. <c>MM-dd HH:mm</c>.</summary>
    public string ShortStampPattern { get; }

    /// <summary>This language's grouping, decimal separator and read-only everything else; one instance per language.</summary>
    public NumberFormatInfo NumberFormat { get; }

    /// <summary>The texts by <c>LocTable.Keys</c> index, loaded and kept for the life of the process on first use.</summary>
    public string[] Texts => loadTexts();

    internal void ClearFormatCache() => Volatile.Write(ref formats, null);

    /// <summary>The lazily parsed <see cref="CompositeFormat"/> for <paramref name="id"/>, cached per language.</summary>
    internal CompositeFormat GetFormat(int id)
    {
        var table = Volatile.Read(ref formats);
        if (table is null)
        {
            var created = new CompositeFormat?[Texts.Length];
            table = Interlocked.CompareExchange(ref formats, created, null) ?? created;
        }

        var cached = Volatile.Read(ref table[id]);
        if (cached is not null)
        {
            return cached;
        }

        var parsed = CompositeFormat.Parse(Texts[id]);
        Volatile.Write(ref table[id], parsed);
        return parsed;
    }

    /// <summary>
    /// One shipped language. Called from the generated <c>LocTable.Languages</c> only: the separators come from the
    /// language's own <c>format.number.*</c> metadata, the rest of the number format is the app's invariant behaviour.
    /// </summary>
    public static LanguageInfo Create(
        string tag,
        string endonym,
        string fallbackTag,
        string pluralRule,
        string numberGroup,
        string numberDecimal,
        string clockPattern,
        string shortStampPattern,
        Func<string[]> loadTexts)
    {
        var numberFormat = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
        numberFormat.NumberGroupSeparator = numberGroup;
        numberFormat.NumberDecimalSeparator = numberDecimal;
        numberFormat.NumberGroupSizes = [3];
        numberFormat = NumberFormatInfo.ReadOnly(numberFormat);

        return new LanguageInfo(
            tag,
            endonym,
            fallbackTag,
            pluralRule,
            clockPattern,
            shortStampPattern,
            numberFormat,
            loadTexts);
    }
}
