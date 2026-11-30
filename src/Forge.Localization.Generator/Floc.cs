using Microsoft.CodeAnalysis;

namespace Forge.Localization.Generator;

// RS2008 asks shipped analyzers to keep a release-tracking file; this generator is one project's build step, not a
// release train, and its diagnostics live in this file alone.
#pragma warning disable RS2008

/// <summary>
/// The <c>FLOC</c> diagnostic family: every way a localization input can fail the build. Only <c>error</c> and
/// <c>info</c> exist — <c>TreatWarningsAsErrors</c> is on, so a warning would break the build without saying why.
/// </summary>
internal static class Floc
{
    private const string Category = "Localization";

    internal static readonly DiagnosticDescriptor DuplicateKey =
        New("FLOC001", DiagnosticSeverity.Error, "A localization key is defined twice",
            "The key '{0}' is defined twice in the language '{1}'.");

    internal static readonly DiagnosticDescriptor ForeignKey =
        New("FLOC002", DiagnosticSeverity.Error, "A translation names a key the neutral language does not have",
            "The language '{0}' defines the key '{1}', which the neutral language 'en' does not.");

    internal static readonly DiagnosticDescriptor PlaceholderMismatch =
        New("FLOC003", DiagnosticSeverity.Error, "A translation's placeholders differ from the neutral text's",
            "The placeholders of the key '{0}' in the language '{1}' differ from the neutral text's.");

    internal static readonly DiagnosticDescriptor IllegalKey =
        New("FLOC004", DiagnosticSeverity.Error, "A localization key is not legal",
            "The key '{0}' is not legal: {1}.");

    internal static readonly DiagnosticDescriptor UndefinedXamlKey =
        New("FLOC005", DiagnosticSeverity.Error, "A XAML Loc binding names no key of the string tables",
            "The Loc binding '{0}' does not name a normal key of the string tables ({1}).");

    internal static readonly DiagnosticDescriptor BadFormatString =
        New("FLOC006", DiagnosticSeverity.Error, "A text is not a valid format string",
            "The text of the key '{0}' in the language '{1}' is not a valid format string: {2}.");

    internal static readonly DiagnosticDescriptor BadPluralGroup =
        New("FLOC007", DiagnosticSeverity.Error, "A plural group is not valid",
            "The plural group '{0}' is not valid: {1}.");

    internal static readonly DiagnosticDescriptor BadLanguageMetadata =
        New("FLOC008", DiagnosticSeverity.Error, "A language's metadata is not valid",
            "{0}");

    internal static readonly DiagnosticDescriptor EmptyText =
        New("FLOC009", DiagnosticSeverity.Error, "A text is empty or whitespace only",
            "The text of the key '{0}' in the language '{1}' is empty or whitespace only.");

    internal static readonly DiagnosticDescriptor IncompleteLanguage =
        New("FLOC100", DiagnosticSeverity.Info, "A language is missing translations",
            "The language '{0}' is missing {1} of its texts; the missing ones fall back at build time.");

    internal static readonly DiagnosticDescriptor CompleteLanguageMissing =
        New("FLOC101", DiagnosticSeverity.Error, "A complete language is missing a translation",
            "The language '{0}' is marked complete but is missing {1} of its texts, the first being '{2}'.");

    private static DiagnosticDescriptor New(string id, DiagnosticSeverity severity, string title, string message) =>
        new(id, title, message, Category, severity, isEnabledByDefault: true);
}
#pragma warning restore RS2008
