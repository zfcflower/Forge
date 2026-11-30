using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Forge.App.Localization;

namespace Forge.Localization.Generator;

/// <summary>
/// The whole build's string tables: the dense id spaces (normal keys in emission order, then plural group slots), the
/// languages in emission order, and the diagnostics. The neutral language is <c>en</c>; nothing is emitted when a
/// diagnostic of error severity was reported.
/// </summary>
internal sealed class StringTableModel
{
    internal readonly List<Diagnostic> Diagnostics = [];

    /// <summary>The neutral language first, the rest ordered by tag (ordinal).</summary>
    internal readonly List<LanguageModel> Languages = [];

    /// <summary>Every normal key, in emission order; the index is the text id.</summary>
    internal readonly List<string> Keys = [];

    internal readonly List<PluralGroupModel> Groups = [];

    internal readonly Dictionary<string, PluralGroupModel> GroupsByBase = new(StringComparer.Ordinal);

    internal readonly List<FeatureModel> Features = [];

    internal readonly Dictionary<string, LanguageModel> ByTag = new(StringComparer.Ordinal);

    internal LanguageModel? Neutral;

    /// <summary>What a XAML binding may name; null when there is no neutral language to check against.</summary>
    internal XamlKeys? Xaml;

    internal bool CanEmit;
}

/// <summary>The keys a Loc binding can resolve, and the plural base keys it cannot.</summary>
internal sealed class XamlKeys
{
    internal XamlKeys(IEnumerable<string> normalKeys, IEnumerable<string> pluralBases)
    {
        NormalKeys = new HashSet<string>(normalKeys, StringComparer.Ordinal);
        PluralBases = new HashSet<string>(pluralBases, StringComparer.Ordinal);
    }

    internal HashSet<string> NormalKeys { get; }
    internal HashSet<string> PluralBases { get; }
}

/// <summary>One shipped language: its metadata and the texts it translates, first occurrence per key.</summary>
internal sealed class LanguageModel
{
    internal LanguageModel(string tag, string sanitizedTag, SourceLines firstFile)
    {
        Tag = tag;
        SanitizedTag = sanitizedTag;
        FirstFile = firstFile;
    }

    internal string Tag { get; }
    internal string SanitizedTag { get; }

    /// <summary>Where a finding about the language as a whole (a missing metadata key, its completeness) is reported.</summary>
    internal SourceLines FirstFile { get; }

    /// <summary>Every text entry, in file order.</summary>
    internal List<ResxEntry> Texts { get; } = [];

    internal Dictionary<string, ResxEntry> Entries { get; } = new(StringComparer.Ordinal);

    internal string Endonym { get; set; } = "";
    internal string FallbackTag { get; set; } = "en";
    internal ResxEntry? ExplicitFallback { get; set; }
    internal string PluralRule { get; set; } = "";
    internal bool RuleKnown { get; set; }
    internal bool Complete { get; set; }
    internal string NumberGroup { get; set; } = ",";
    internal string NumberDecimal { get; set; } = ".";
    internal string ClockPattern { get; set; } = "HH:mm:ss";
    internal string ShortStampPattern { get; set; } = "MM-dd HH:mm";
}

/// <summary>One feature: the accessors class it generates, its normal keys in file order, and its plural groups.</summary>
internal sealed class FeatureModel
{
    internal FeatureModel(string name, string className)
    {
        Name = name;
        ClassName = className;
    }

    internal string Name { get; }
    internal string ClassName { get; }
    internal List<ResxEntry> NormalKeys { get; } = [];
    internal List<PluralGroupModel> Groups { get; } = [];
}

/// <summary>
/// One plural group: every neutral entry sharing a base key. The id indexes the group id space; the group's six slots hold
/// the categories in <see cref="KeyGrammar.Categories"/> order.
/// </summary>
internal sealed class PluralGroupModel
{
    internal PluralGroupModel(string baseKey, ResxEntry firstEntry)
    {
        BaseKey = baseKey;
        FirstEntry = firstEntry;
    }

    internal string BaseKey { get; }
    internal ResxEntry FirstEntry { get; }
    internal Dictionary<string, ResxEntry> NeutralEntries { get; } = new(StringComparer.Ordinal);
    internal int Id { get; set; } = -1;

    /// <summary>The largest placeholder index over the neutral entries; -1 when only the count is formatted.</summary>
    internal int MaxPlaceholderIndex { get; set; } = -1;
}

/// <summary>Aggregates the language files: metadata, the neutral key order, plural groups and every diagnostic.</summary>
internal sealed class StringTableCompiler
{
    private const string NeutralTag = "en";
    private const string NestedKeysClass = "(the nested Keys class)";

    private static readonly string[] ReservedMetadata =
    [
        "language.endonym", "language.fallback", "language.plural", "language.complete",
        "format.number.group", "format.number.decimal", "format.time.clock", "format.time.shortStamp",
    ];

    private readonly List<ResxFile> files;
    private readonly StringTableModel model = new();

    private StringTableCompiler(ImmutableArray<ResxFile> files)
    {
        // Deterministic whatever order the host hands the files in; several files of one tag merge in path order.
        this.files = files
            .OrderBy(static file => file.Tag, StringComparer.Ordinal)
            .ThenBy(static file => file.Lines.Path, StringComparer.Ordinal)
            .ToList();
    }

    internal static StringTableModel Compile(ImmutableArray<ResxFile> files) => new StringTableCompiler(files).Run();

    private StringTableModel Run()
    {
        foreach (var file in files) model.Diagnostics.AddRange(file.ParseDiagnostics);
        if (files.Count == 0) return model;  // nothing shipped: no tables, and no XAML complaints without a key table

        BuildLanguages();
        CheckTableNames();
        if (!model.ByTag.TryGetValue(NeutralTag, out var neutral))
        {
            Report(Floc.BadLanguageMetadata, Location.None, "there is no neutral language file 'Localization/en.resx'");
            return model;
        }

        model.Neutral = neutral;
        model.Languages.Add(neutral);
        model.Languages.AddRange(model.ByTag.Values.Where(static language => language.Tag != NeutralTag));

        BuildNeutral(neutral);
        CheckTranslations(neutral);
        CheckFallbackTags();
        CheckCompleteness();

        model.Xaml = new XamlKeys(model.Keys, model.GroupsByBase.Keys);
        model.CanEmit = model.Diagnostics.All(static d => d.Severity != DiagnosticSeverity.Error);
        return model;
    }

    // --- languages and metadata ---------------------------------------------------

    private void BuildLanguages()
    {
        // files is ordered by tag, so the languages are too.
        foreach (var byTag in files.GroupBy(static file => file.Tag, StringComparer.Ordinal))
        {
            var language = new LanguageModel(byTag.Key, SanitizeTag(byTag.Key), byTag.First().Lines);
            var metadata = new Dictionary<string, ResxEntry>(StringComparer.Ordinal);
            foreach (var entry in byTag.SelectMany(static file => file.Entries))
            {
                if (entry.Feature is null)
                {
                    if (metadata.ContainsKey(entry.Key))
                        Report(Floc.BadLanguageMetadata, entry.Location, $"the language '{language.Tag}' defines the metadata key '{entry.Key}' twice");
                    else
                        metadata[entry.Key] = entry;
                }
                else if (language.Entries.ContainsKey(entry.Key))
                {
                    Report(Floc.DuplicateKey, entry.Location, entry.Key, language.Tag);
                }
                else
                {
                    language.Entries[entry.Key] = entry;
                    language.Texts.Add(entry);
                }
            }

            ReadMetadata(language, metadata);
            model.ByTag[language.Tag] = language;
        }
    }

    private void ReadMetadata(LanguageModel language, Dictionary<string, ResxEntry> values)
    {
        var top = language.FirstFile.At(1);
        if (values.TryGetValue("language.endonym", out var endonym))
            language.Endonym = endonym.Value;
        else
            Report(Floc.BadLanguageMetadata, top, $"the language '{language.Tag}' has no 'language.endonym'");

        if (values.TryGetValue("language.plural", out var plural))
        {
            language.PluralRule = plural.Value;
            language.RuleKnown = PluralRulesKnows(plural.Value);
            if (!language.RuleKnown)
                Report(Floc.BadLanguageMetadata, plural.Location, $"the plural rule '{plural.Value}' of the language '{language.Tag}' is not one this build knows");
        }
        else
        {
            Report(Floc.BadLanguageMetadata, top, $"the language '{language.Tag}' has no 'language.plural'");
        }

        if (values.TryGetValue("language.complete", out var complete))
            if (string.Equals(complete.Value, "true", StringComparison.Ordinal))
                language.Complete = true;
            else if (!string.Equals(complete.Value, "false", StringComparison.Ordinal))
                Report(Floc.BadLanguageMetadata, complete.Location, $"'{complete.Value}' is not a legal 'language.complete' value (true or false)");

        if (values.TryGetValue("language.fallback", out var fallback))
        {
            language.FallbackTag = fallback.Value;
            language.ExplicitFallback = fallback;
        }

        if (values.TryGetValue("format.number.group", out var group)) language.NumberGroup = group.Value;
        if (values.TryGetValue("format.number.decimal", out var separator)) language.NumberDecimal = separator.Value;
        if (TimePattern(language, values, "format.time.clock", "clock") is { } clock) language.ClockPattern = clock;
        if (TimePattern(language, values, "format.time.shortStamp", "short-stamp") is { } stamp) language.ShortStampPattern = stamp;

        foreach (var pair in values)
            if (Array.IndexOf(ReservedMetadata, pair.Key) < 0)
                Report(Floc.BadLanguageMetadata, pair.Value.Location, $"'{pair.Key}' is not a metadata key this build knows");
    }

    /// <summary>The metadata time pattern under <paramref name="key"/> when it is present and legal; null otherwise.</summary>
    private string? TimePattern(LanguageModel language, Dictionary<string, ResxEntry> values, string key, string what)
    {
        if (!values.TryGetValue(key, out var entry)) return null;
        if (TimePatterns.Validate(entry.Value, out var reason)) return entry.Value;
        Report(Floc.BadLanguageMetadata, entry.Location,
            $"the {what} pattern '{entry.Value}' of the language '{language.Tag}' is not composed of numeric specifiers: {reason}");
        return null;
    }

    private static bool PluralRulesKnows(string rule)
    {
        try
        {
            PluralRules.Categories(rule);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private void CheckTableNames()
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var language in model.ByTag.Values)
            if (seen.TryGetValue(language.SanitizedTag, out var first))
                Report(Floc.BadLanguageMetadata, language.FirstFile.At(1),
                    $"the tags '{first}' and '{language.Tag}' both sanitize to the table name 'LocTable_{language.SanitizedTag}'");
            else
                seen[language.SanitizedTag] = language.Tag;
    }

    private void CheckFallbackTags()
    {
        foreach (var language in model.ByTag.Values)
            if (language.ExplicitFallback is { } fallback && !model.ByTag.ContainsKey(fallback.Value))
                Report(Floc.BadLanguageMetadata, fallback.Location,
                    $"the fallback '{fallback.Value}' of the language '{language.Tag}' is not a shipped language");
    }

    // --- the neutral tables -------------------------------------------------------

    private void BuildNeutral(LanguageModel neutral)
    {
        // Features in name order, each feature's entries in file order.
        foreach (var byFeature in neutral.Texts
            .GroupBy(static entry => entry.Feature!, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var feature = new FeatureModel(byFeature.Key, ClassName(byFeature.Key));
            foreach (var entry in byFeature)
            {
                var classification = KeyGrammar.Classify(entry.Key);
                if (classification.SyntaxError is not null)
                {
                    Report(Floc.IllegalKey, entry.Location, entry.Key, classification.SyntaxError);
                    continue;
                }

                var maxIndex = CheckText(neutral, entry);
                if (!classification.IsPlural)
                {
                    feature.NormalKeys.Add(entry);
                    continue;
                }

                CheckCategory(neutral, entry, classification);

                // The feature of the base key's first entry owns the group.
                if (!model.GroupsByBase.TryGetValue(classification.BaseKey, out var group))
                {
                    group = new PluralGroupModel(classification.BaseKey, entry);
                    model.GroupsByBase[classification.BaseKey] = group;
                    feature.Groups.Add(group);
                }

                group.NeutralEntries[classification.Category] = entry;
                if (maxIndex > group.MaxPlaceholderIndex) group.MaxPlaceholderIndex = maxIndex;
            }

            model.Features.Add(feature);
        }

        // The dense id spaces: every normal key first (features by name, then file order), then the plural groups in
        // the same order.
        foreach (var feature in model.Features)
            foreach (var entry in feature.NormalKeys)
                model.Keys.Add(entry.Key);
        foreach (var feature in model.Features)
            foreach (var group in feature.Groups)
            {
                group.Id = model.Groups.Count;
                model.Groups.Add(group);
                if (!group.NeutralEntries.ContainsKey("other"))
                    Report(Floc.BadPluralGroup, group.FirstEntry.Location, group.BaseKey, "it has no 'other' entry in the neutral language");
            }

        CheckMemberNames();
    }

    /// <summary>
    /// Two keys (or a key and the nested <c>Keys</c> class) producing the same accessor name in one feature: the later
    /// one is reported, at its own line.
    /// </summary>
    private void CheckMemberNames()
    {
        foreach (var feature in model.Features)
        {
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            void Member(string member, string producer, ResxEntry at)
            {
                if (!seen.TryGetValue(member, out var first))
                {
                    seen[member] = producer;
                    return;
                }

                var reason = first == NestedKeysClass
                    ? $"the member name '{member}' collides with the nested Keys class"
                    : $"the member name '{member}' collides with the one the key '{first}' already produced";
                Report(Floc.IllegalKey, at.Location, producer, reason);
            }

            if (feature.NormalKeys.Count > 0)
                Member("Keys", NestedKeysClass, feature.NormalKeys[0]);
            foreach (var entry in feature.NormalKeys)
            {
                var member = KeyGrammar.MemberName(entry.Key);
                Member(member, entry.Key, entry);
                Member(member + "Text", entry.Key, entry);
            }

            foreach (var group in feature.Groups)
            {
                var member = KeyGrammar.MemberName(group.BaseKey);
                Member(member, group.FirstEntry.Key, group.FirstEntry);
                Member(member + "Text", group.FirstEntry.Key, group.FirstEntry);
            }
        }
    }

    // --- translations -------------------------------------------------------------

    private void CheckTranslations(LanguageModel neutral)
    {
        foreach (var language in model.Languages)
        {
            if (language == neutral) continue;
            foreach (var entry in language.Texts)
            {
                var classification = KeyGrammar.Classify(entry.Key);
                if (classification.SyntaxError is not null)
                {
                    Report(Floc.IllegalKey, entry.Location, entry.Key, classification.SyntaxError);
                    continue;
                }

                // A plural entry belongs to a neutral group, not to a neutral key: a language may count with a category
                // the neutral one never uses (ru "few"), and its placeholders are checked against the neutral form of the
                // same category, else the neutral "other".
                ResxEntry? reference;
                if (classification.IsPlural)
                {
                    if (!model.GroupsByBase.TryGetValue(classification.BaseKey, out var group))
                    {
                        Report(Floc.ForeignKey, entry.Location, language.Tag, entry.Key);
                        continue;
                    }

                    CheckCategory(language, entry, classification);
                    if (!group.NeutralEntries.TryGetValue(classification.Category, out reference))
                        group.NeutralEntries.TryGetValue("other", out reference);
                }
                else if (!neutral.Entries.TryGetValue(entry.Key, out reference))
                {
                    Report(Floc.ForeignKey, entry.Location, language.Tag, entry.Key);
                    continue;
                }

                CheckText(language, entry);
                if (reference is not null && !FormatStrings.Indices(reference.Value).SetEquals(FormatStrings.Indices(entry.Value)))
                    Report(Floc.PlaceholderMismatch, entry.Location, entry.Key, language.Tag);
            }
        }
    }

    /// <summary>FLOC009 and FLOC006 for one entry; the largest placeholder index, or -1 when there is none.</summary>
    private int CheckText(LanguageModel language, ResxEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Value))
        {
            Report(Floc.EmptyText, entry.Location, entry.Key, language.Tag);
            return -1;
        }

        if (!FormatStrings.Validate(entry.Value, out var maxIndex, out var reason))
        {
            Report(Floc.BadFormatString, entry.Location, entry.Key, language.Tag, reason);
            return -1;
        }

        return maxIndex;
    }

    /// <summary>FLOC007 for a plural entry whose category the language's own rule never selects.</summary>
    private void CheckCategory(LanguageModel language, ResxEntry entry, KeyClassification classification)
    {
        if (language.RuleKnown && !CategoryAllowed(language.PluralRule, classification.Category))
            Report(Floc.BadPluralGroup, entry.Location, classification.BaseKey,
                $"the language '{language.Tag}' uses the category '{classification.Category}', which its rule '{language.PluralRule}' does not allow");
    }

    // --- completeness -------------------------------------------------------------

    private void CheckCompleteness()
    {
        foreach (var language in model.Languages)
        {
            if (language.Tag == NeutralTag || !language.RuleKnown) continue;  // FLOC008 already said the rule is unknown

            var missing = model.Keys.Where(key => !language.Entries.ContainsKey(key)).ToList();
            foreach (var group in model.Groups)
                foreach (var category in PluralRules.Categories(language.PluralRule))
                {
                    var key = group.BaseKey + "." + KeyGrammar.Categories[(int)category];
                    if (!language.Entries.ContainsKey(key)) missing.Add(key);
                }

            if (missing.Count == 0) continue;
            var location = language.FirstFile.At(1);
            if (language.Complete)
                Report(Floc.CompleteLanguageMissing, location, language.Tag, missing.Count, missing[0]);
            else
                Report(Floc.IncompleteLanguage, location, language.Tag, missing.Count);
        }
    }

    // --- helpers -------------------------------------------------------------------

    private void Report(DiagnosticDescriptor descriptor, Location location, params object?[] args) =>
        model.Diagnostics.Add(Diagnostic.Create(descriptor, location, args));

    internal static bool CategoryAllowed(string rule, string category)
    {
        var slot = Array.IndexOf(KeyGrammar.Categories, category);
        foreach (var allowed in PluralRules.Categories(rule))
            if ((int)allowed == slot) return true;
        return false;
    }

    private static string SanitizeTag(string tag)
    {
        var sb = new System.Text.StringBuilder(tag.Length);
        foreach (var c in tag)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    private static string ClassName(string feature) =>
        char.ToUpperInvariant(feature[0]) + feature.Substring(1) + "Strings";
}

/// <summary>FLOC005: every Loc binding of one .axaml checked against the key table.</summary>
internal static class XamlCheck
{
    internal static void Report(SourceProductionContext production, XamlFile file, XamlKeys keys)
    {
        foreach (var binding in file.Bindings)
        {
            string? reason;
            if (binding.Unclosed)
                reason = "the [key] path is not closed";
            else if (keys.NormalKeys.Contains(binding.Key))
                reason = null;
            else if (keys.PluralBases.Contains(binding.Key))
                reason = "it is a plural base key; a binding cannot resolve a counted text";
            else
                reason = "no such key in the string tables";

            if (reason is not null)
                production.ReportDiagnostic(Diagnostic.Create(
                    Floc.UndefinedXamlKey, file.Lines.At(binding.Line),
                    binding.Unclosed ? "[" + binding.Key : "[" + binding.Key + "]", reason));
        }
    }
}
