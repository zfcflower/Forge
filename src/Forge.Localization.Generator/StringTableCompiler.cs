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

    internal readonly List<FeatureModel> Features = [];

    internal readonly Dictionary<string, LanguageModel> ByTag = new(StringComparer.Ordinal);

    internal LanguageModel? Neutral;

    internal bool CanEmit;
}

/// <summary>One shipped language: its metadata, its files, and the entries it translates, first occurrence per key.</summary>
internal sealed class LanguageModel
{
    internal LanguageModel(string tag, string sanitizedTag, ResxFile? metadata, ResxFile? firstFeatureFile)
    {
        Tag = tag;
        SanitizedTag = sanitizedTag;
        Metadata = metadata;
        FirstFeatureFile = firstFeatureFile;
    }

    internal string Tag { get; }
    internal string SanitizedTag { get; }
    internal ResxFile? Metadata { get; }
    internal ResxFile? FirstFeatureFile { get; }
    internal List<ResxFile> FeatureFiles { get; } = [];
    internal Dictionary<string, ResxEntry> Entries { get; } = new(StringComparer.Ordinal);

    internal string Endonym { get; set; } = "";
    internal string FallbackTag { get; set; } = "en";
    internal string PluralRule { get; set; } = "";
    internal bool RuleKnown { get; set; }
    internal bool Complete { get; set; }
    internal bool HasExplicitFallback { get; set; }
    internal int FallbackLine { get; set; }
    internal string NumberGroup { get; set; } = ",";
    internal string NumberDecimal { get; set; } = ".";
    internal string ClockPattern { get; set; } = "HH:mm:ss";
    internal string ShortStampPattern { get; set; } = "MM-dd HH:mm";
}

/// <summary>One feature: the accessors class of its neutral file, its normal keys in file order, and its plural groups.</summary>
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
/// One plural group: every entry sharing a base key, in the order the base key's first entry appears. The id indexes
/// the group id space; the group's six slots hold the categories in <see cref="KeyGrammar.Categories"/> order.
/// </summary>
internal sealed class PluralGroupModel
{
    internal PluralGroupModel(string baseKey, string firstEntryKey, int firstEntryLine, ResxFile firstEntryFile)
    {
        BaseKey = baseKey;
        FirstEntryKey = firstEntryKey;
        FirstEntryLine = firstEntryLine;
        FirstEntryFile = firstEntryFile;
    }

    internal string BaseKey { get; }
    internal string FirstEntryKey { get; }
    internal int FirstEntryLine { get; }
    internal ResxFile FirstEntryFile { get; }
    internal Dictionary<string, ResxEntry> NeutralEntries { get; } = new(StringComparer.Ordinal);
    internal int Id { get; set; } = -1;

    /// <summary>The largest placeholder index over the neutral entries; -1 when only the count is formatted.</summary>
    internal int MaxPlaceholderIndex { get; set; } = -1;
}

/// <summary>Aggregates the parsed files: metadata, the neutral key order, plural groups, fallbacks and every diagnostic.</summary>
internal sealed class StringTableCompiler
{
    internal static StringTableModel Compile(IEnumerable<ParsedFile> files)
    {
        var compiler = new StringTableCompiler(files);
        return compiler.Run();
    }

    private const string NeutralTag = "en";
    private const string NestedKeysClass = "(the nested Keys class)";

    private static readonly string[] ReservedMetadata =
    [
        "language.endonym", "language.fallback", "language.plural", "language.complete",
        "format.number.group", "format.number.decimal", "format.time.clock", "format.time.shortStamp",
    ];

    private readonly List<Diagnostic> diagnostics = [];
    private readonly List<UnplacedFile> unplacedFiles;
    private readonly List<ResxFile> resxFiles;
    private readonly List<XamlFile> xamlFiles;
    private readonly Dictionary<string, LanguageModel> languages = new(StringComparer.Ordinal);
    private readonly StringTableModel model = new();

    private StringTableCompiler(IEnumerable<ParsedFile> files)
    {
        unplacedFiles = files.OfType<UnplacedFile>().OrderBy(static file => file.Path, StringComparer.Ordinal).ToList();
        resxFiles = files.OfType<ResxFile>()
            .OrderBy(static file => file.Tag, StringComparer.Ordinal)
            .ThenBy(static file => file.Feature ?? "", StringComparer.Ordinal)
            .ThenBy(static file => file.Path, StringComparer.Ordinal)
            .ToList();
        xamlFiles = files.OfType<XamlFile>().OrderBy(static file => file.Path, StringComparer.Ordinal).ToList();
    }

    private StringTableModel Run()
    {
        // Parse-level findings first, files in a deterministic order.
        foreach (var file in unplacedFiles) diagnostics.AddRange(file.ParseDiagnostics);
        foreach (var file in resxFiles) diagnostics.AddRange(file.ParseDiagnostics);
        if (resxFiles.Count == 0) return Finish();  // nothing shipped yet: no tables, and no XAML complaints without a key table

        BuildLanguages();
        foreach (var pair in languages) model.ByTag[pair.Key] = pair.Value;
        CheckTableNames();
        if (!languages.TryGetValue(NeutralTag, out var neutral))
        {
            Report(Floc.BadLanguageMetadata, Location.None, "there is no neutral language 'en' under Localization/Text");
            return Finish();
        }

        model.Neutral = neutral;
        model.Languages.Add(neutral);
        foreach (var tag in languages.Keys.OrderBy(static tag => tag, StringComparer.Ordinal))
            if (tag != NeutralTag)
                model.Languages.Add(languages[tag]);

        BuildNeutral(neutral);
        CheckTranslations(neutral);
        CheckFallbackTags();
        CheckCompleteness();
        CheckXaml();
        return Finish();
    }

    private StringTableModel Finish()
    {
        model.Diagnostics.AddRange(diagnostics);
        model.CanEmit = model.Neutral is not null && diagnostics.All(static d => d.Severity != DiagnosticSeverity.Error);
        return model;
    }

    // --- languages and metadata ---------------------------------------------------

    private void BuildLanguages()
    {
        var filesByTag = new Dictionary<string, List<ResxFile>>(StringComparer.Ordinal);
        foreach (var file in resxFiles)
        {
            if (!filesByTag.TryGetValue(file.Tag, out var list))
                filesByTag[file.Tag] = list = [];
            list.Add(file);
        }

        foreach (var tag in filesByTag.Keys.OrderBy(static tag => tag, StringComparer.Ordinal))
        {
            var features = filesByTag[tag]
                .Where(static file => file.Feature is not null)
                .OrderBy(static file => file.Feature, StringComparer.Ordinal)
                .ToList();
            var metadata = filesByTag[tag].FirstOrDefault(static file => file.Feature is null);

            var language = new LanguageModel(tag, SanitizeTag(tag), metadata, features.FirstOrDefault());
            language.FeatureFiles.AddRange(features);
            if (features.Count > 0 && metadata is null)
                Report(Floc.BadLanguageMetadata, features[0].At(1), $"the language '{tag}' has texts but no _language.resx");
            if (metadata is not null)
                ReadMetadata(language, metadata);

            foreach (var resx in features)
                foreach (var entry in resx.Entries)
                    if (language.Entries.ContainsKey(entry.Key))
                        Report(Floc.DuplicateKey, resx.At(entry.Line), entry.Key, tag);
                    else
                        language.Entries[entry.Key] = entry;

            languages[tag] = language;
        }
    }

    private void ReadMetadata(LanguageModel language, ResxFile meta)
    {
        var values = new Dictionary<string, ResxEntry>(StringComparer.Ordinal);
        foreach (var entry in meta.Entries)
            if (values.ContainsKey(entry.Key))
                Report(Floc.BadLanguageMetadata, meta.At(entry.Line), $"the language '{language.Tag}' defines the metadata key '{entry.Key}' twice");
            else
                values[entry.Key] = entry;

        if (values.TryGetValue("language.endonym", out var endonym))
            language.Endonym = endonym.Value;
        else
            Report(Floc.BadLanguageMetadata, meta.At(1), $"the language '{language.Tag}' has no 'language.endonym'");

        if (values.TryGetValue("language.plural", out var plural))
        {
            language.PluralRule = plural.Value;
            language.RuleKnown = PluralRulesKnows(plural.Value);
            if (!language.RuleKnown)
                Report(Floc.BadLanguageMetadata, meta.At(plural.Line), $"the plural rule '{plural.Value}' of the language '{language.Tag}' is not one this build knows");
        }
        else
        {
            Report(Floc.BadLanguageMetadata, meta.At(1), $"the language '{language.Tag}' has no 'language.plural'");
        }

        if (values.TryGetValue("language.complete", out var complete))
            if (string.Equals(complete.Value, "true", StringComparison.Ordinal))
                language.Complete = true;
            else if (string.Equals(complete.Value, "false", StringComparison.Ordinal))
                language.Complete = false;
            else
                Report(Floc.BadLanguageMetadata, meta.At(complete.Line), $"'{complete.Value}' is not a legal 'language.complete' value (true or false)");

        if (values.TryGetValue("language.fallback", out var fallback))
        {
            language.FallbackTag = fallback.Value;
            language.HasExplicitFallback = true;
            language.FallbackLine = fallback.Line;
        }

        if (values.TryGetValue("format.number.group", out var group)) language.NumberGroup = group.Value;
        if (values.TryGetValue("format.number.decimal", out var separator)) language.NumberDecimal = separator.Value;

        if (values.TryGetValue("format.time.clock", out var clock))
            if (TimePatterns.Validate(clock.Value, out var reason))
                language.ClockPattern = clock.Value;
            else
                Report(Floc.BadLanguageMetadata, meta.At(clock.Line), $"the clock pattern '{clock.Value}' of the language '{language.Tag}' is not composed of numeric specifiers: {reason}");

        if (values.TryGetValue("format.time.shortStamp", out var stamp))
            if (TimePatterns.Validate(stamp.Value, out var stampReason))
                language.ShortStampPattern = stamp.Value;
            else
                Report(Floc.BadLanguageMetadata, meta.At(stamp.Line), $"the short-stamp pattern '{stamp.Value}' of the language '{language.Tag}' is not composed of numeric specifiers: {stampReason}");

        foreach (var pair in values)
            if (!ReservedMetadata.Contains(pair.Key) &&
                (pair.Key.StartsWith("language.", StringComparison.Ordinal) || pair.Key.StartsWith("format.", StringComparison.Ordinal)))
                Report(Floc.BadLanguageMetadata, meta.At(pair.Value.Line), $"'{pair.Key}' is not a metadata key this build knows");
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
        foreach (var tag in languages.Keys.OrderBy(static tag => tag, StringComparer.Ordinal))
        {
            var language = languages[tag];
            if (seen.TryGetValue(language.SanitizedTag, out var first))
                Report(Floc.BadLanguageMetadata, (language.Metadata ?? language.FirstFeatureFile)?.At(1) ?? Location.None,
                    $"the tags '{first}' and '{tag}' both sanitize to the table name 'LocTable_{language.SanitizedTag}'");
            else
                seen[language.SanitizedTag] = tag;
        }
    }

    private void CheckFallbackTags()
    {
        foreach (var language in languages.Values)
            if (language.HasExplicitFallback && language.Metadata is not null && !languages.ContainsKey(language.FallbackTag))
                Report(Floc.BadLanguageMetadata, language.Metadata.At(language.FallbackLine),
                    $"the fallback '{language.FallbackTag}' of the language '{language.Tag}' is not a shipped language");
    }

    // --- the neutral tables -------------------------------------------------------

    private void BuildNeutral(LanguageModel neutral)
    {
        var groupByBase = new Dictionary<string, PluralGroupModel>(StringComparer.Ordinal);
        foreach (var resx in neutral.FeatureFiles)
        {
            var feature = new FeatureModel(resx.Feature!, ClassName(resx.Feature!));
            foreach (var entry in resx.Entries)
            {
                var classification = KeyGrammar.Classify(entry.Key);
                if (classification.SyntaxError is not null)
                {
                    Report(Floc.IllegalKey, resx.At(entry.Line), entry.Key, classification.SyntaxError);
                    continue;
                }

                var maxIndex = CheckText(neutral, resx, entry);
                if (classification.IsPlural)
                {
                    if (neutral.RuleKnown && !CategoryAllowed(neutral.PluralRule, classification.Category))
                        Report(Floc.BadPluralGroup, resx.At(entry.Line), classification.BaseKey,
                            $"the language '{neutral.Tag}' uses the category '{classification.Category}', which its rule '{neutral.PluralRule}' does not allow");

                    // The feature that owns the base key's first entry owns the group; features are visited in name order.
                    if (!groupByBase.TryGetValue(classification.BaseKey, out var group))
                    {
                        group = new PluralGroupModel(classification.BaseKey, entry.Key, entry.Line, resx);
                        groupByBase[classification.BaseKey] = group;
                        feature.Groups.Add(group);
                    }

                    group.NeutralEntries[classification.Category] = entry;
                    if (maxIndex > group.MaxPlaceholderIndex) group.MaxPlaceholderIndex = maxIndex;
                }
                else
                {
                    feature.NormalKeys.Add(entry);
                }
            }

            model.Features.Add(feature);
        }

        // The dense id spaces: every normal key first (features by name, then file order), then the plural groups in
        // the order their base key first appears.
        foreach (var feature in model.Features)
            foreach (var entry in feature.NormalKeys)
                model.Keys.Add(entry.Key);
        foreach (var feature in model.Features)
            foreach (var group in feature.Groups)
            {
                group.Id = model.Groups.Count;
                model.Groups.Add(group);
            }

        foreach (var group in model.Groups)
            if (!group.NeutralEntries.ContainsKey("other"))
                Report(Floc.BadPluralGroup, group.FirstEntryFile.At(group.FirstEntryLine), group.BaseKey,
                    "it has no 'other' entry in the neutral language");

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
            void Member(string member, string producer, ResxFile file, int line)
            {
                if (seen.TryGetValue(member, out var first))
                {
                    var reason = first == NestedKeysClass
                        ? $"the member name '{member}' collides with the nested Keys class"
                        : $"the member name '{member}' collides with the one the key '{first}' already produced";
                    Report(Floc.IllegalKey, file.At(line), producer, reason);
                    return;
                }

                seen[member] = producer;
            }

            if (feature.NormalKeys.Count > 0)
                Member("Keys", NestedKeysClass, feature.NormalKeys[0].File, feature.NormalKeys[0].Line);
            foreach (var entry in feature.NormalKeys)
            {
                var member = KeyGrammar.MemberName(entry.Key);
                Member(member, entry.Key, entry.File, entry.Line);
                Member(member + "Text", entry.Key, entry.File, entry.Line);
            }

            foreach (var group in feature.Groups)
            {
                var member = KeyGrammar.MemberName(group.BaseKey);
                Member(member, group.FirstEntryKey, group.FirstEntryFile, group.FirstEntryLine);
                Member(member + "Text", group.FirstEntryKey, group.FirstEntryFile, group.FirstEntryLine);
            }
        }
    }

    // --- translations -------------------------------------------------------------

    private void CheckTranslations(LanguageModel neutral)
    {
        foreach (var tag in languages.Keys.OrderBy(static tag => tag, StringComparer.Ordinal))
        {
            if (tag == NeutralTag) continue;
            var language = languages[tag];
            foreach (var resx in language.FeatureFiles)
                foreach (var entry in resx.Entries)
                {
                    var classification = KeyGrammar.Classify(entry.Key);
                    if (classification.SyntaxError is not null)
                    {
                        Report(Floc.IllegalKey, resx.At(entry.Line), entry.Key, classification.SyntaxError);
                        continue;
                    }

                    if (!neutral.Entries.TryGetValue(entry.Key, out var neutralEntry))
                    {
                        Report(Floc.ForeignKey, resx.At(entry.Line), language.Tag, entry.Key);
                        continue;
                    }

                    CheckText(language, resx, entry);
                    if (classification.IsPlural && language.RuleKnown && !CategoryAllowed(language.PluralRule, classification.Category))
                        Report(Floc.BadPluralGroup, resx.At(entry.Line), classification.BaseKey,
                            $"the language '{language.Tag}' uses the category '{classification.Category}', which its rule '{language.PluralRule}' does not allow");

                    if (!SamePlaceholders(neutralEntry.Value, entry.Value))
                        Report(Floc.PlaceholderMismatch, resx.At(entry.Line), entry.Key, language.Tag);
                }
        }
    }

    /// <summary>FLOC009 and FLOC006 for one entry; the largest placeholder index, or -1 when there is none.</summary>
    private int CheckText(LanguageModel language, ResxFile resx, ResxEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Value))
        {
            Report(Floc.EmptyText, resx.At(entry.Line), entry.Key, language.Tag);
            return -1;
        }

        if (!FormatStrings.Validate(entry.Value, out var maxIndex, out var reason))
        {
            Report(Floc.BadFormatString, resx.At(entry.Line), entry.Key, language.Tag, reason);
            return -1;
        }

        return maxIndex;
    }

    private static bool SamePlaceholders(string neutral, string translation)
    {
        var left = FormatStrings.Indices(neutral);
        var right = FormatStrings.Indices(translation);
        if (left.Count != right.Count) return false;
        foreach (var index in left)
            if (!right.Contains(index)) return false;
        return true;
    }

    // --- completeness and XAML -----------------------------------------------------

    private void CheckCompleteness()
    {
        foreach (var tag in languages.Keys.OrderBy(static tag => tag, StringComparer.Ordinal))
        {
            if (tag == NeutralTag) continue;
            var language = languages[tag];
            if (!language.RuleKnown) continue;  // FLOC008 already said the rule is unknown

            var missing = new List<string>();
            foreach (var key in model.Keys)
                if (!language.Entries.ContainsKey(key)) missing.Add(key);
            foreach (var group in model.Groups)
                foreach (var category in PluralRules.Categories(language.PluralRule))
                {
                    var key = group.BaseKey + "." + KeyGrammar.Categories[(int)category];
                    if (!language.Entries.ContainsKey(key)) missing.Add(key);
                }

            if (missing.Count == 0) continue;
            var location = language.Metadata?.At(1) ?? language.FirstFeatureFile?.At(1) ?? Location.None;
            if (language.Complete)
                Report(Floc.CompleteLanguageMissing, location, language.Tag, missing.Count, missing[0]);
            else
                Report(Floc.IncompleteLanguage, location, language.Tag, missing.Count);
        }
    }

    private void CheckXaml()
    {
        var normalKeys = new HashSet<string>(model.Keys, StringComparer.Ordinal);
        var pluralBases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in model.Groups) pluralBases.Add(group.BaseKey);

        foreach (var file in xamlFiles)
            foreach (var binding in file.Bindings)
            {
                if (binding.Unclosed)
                {
                    Report(Floc.UndefinedXamlKey, file.At(binding.Line), "[" + binding.Raw, "the [key] path is not closed");
                    continue;
                }

                var key = binding.Key!;
                if (normalKeys.Contains(key)) continue;
                if (pluralBases.Contains(key))
                    Report(Floc.UndefinedXamlKey, file.At(binding.Line), "[" + key + "]", "it is a plural base key; a binding cannot resolve a counted text");
                else
                    Report(Floc.UndefinedXamlKey, file.At(binding.Line), "[" + key + "]", "no such key in the string tables");
            }
    }

    // --- helpers -------------------------------------------------------------------

    private void Report(DiagnosticDescriptor descriptor, Location location, params object?[] args) =>
        diagnostics.Add(Diagnostic.Create(descriptor, location, args));

    private static bool CategoryAllowed(string rule, string category)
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
