using Forge.Localization.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Drives the localization generator over an in-memory .resx/.axaml set: the same pipeline the app build runs, with
/// every input in hand and the output inspected through Roslyn (the generated sources and their diagnostics), never
/// a whole-file snapshot.
/// </summary>
internal static class LocGen
{
    internal const string TextRoot = "/proj/Localization";

    /// <summary>A resx whose &lt;data&gt; elements sit on known lines: entry i (0-based) is on line i + 2.</summary>
    internal static string Resx(params (string Key, string Value)[] entries)
    {
        var lines = new List<string> { "<root>" };
        foreach (var (key, value) in entries)
        {
            // One file per language: a text entry names its feature, the reserved metadata keys carry none.
            var feature = key.StartsWith("language.", StringComparison.Ordinal) || key.StartsWith("format.", StringComparison.Ordinal)
                ? string.Empty
                : " feature=\"diff\"";
            lines.Add($"  <data name=\"{key}\"{feature} xml:space=\"preserve\"><value>{XmlText(value)}</value></data>");
        }
        lines.Add("</root>");
        return string.Join("\n", lines);
    }

    /// <summary>An .axaml whose body starts on line 2; every attribute in it reports the line it starts on.</summary>
    internal static string Axaml(string body) =>
        "<UserControl xmlns='https://github.com/avaloniaui'>\n" + body + "\n</UserControl>";

    internal static AdditionalText Source(string path, string text) => new InMemoryAdditionalText(path, text);

    internal static AdditionalText EnLanguage() =>
        Source($"{TextRoot}/en.resx", Resx(
            ("language.endonym", "English"),
            ("language.plural", "one-other")));

    internal static AdditionalText EnDiff(params (string Key, string Value)[] entries) =>
        Source($"{TextRoot}/en.resx", Resx(entries));

    /// <summary>zh-Hans metadata; endonym on line 2, plural on line 3, complete (when given) on line 4.</summary>
    internal static AdditionalText ZhLanguage(string? complete = null, string plural = "other") =>
        Source($"{TextRoot}/zh-Hans.resx", Resx(complete is null
            ? [("language.endonym", "简体中文"), ("language.plural", plural)]
            : [("language.endonym", "简体中文"), ("language.plural", plural), ("language.complete", complete)]));

    internal static AdditionalText ZhDiff(params (string Key, string Value)[] entries) =>
        Source($"{TextRoot}/zh-Hans.resx", Resx(entries));

    /// <summary>Runs the generator once over the inputs and returns everything it produced.</summary>
    internal static GeneratorDriverRunResult Run(params AdditionalText[] additional)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create("Scratch", options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new LocalizationGenerator())
            .AddAdditionalTexts([.. additional]);
        // The run state lives on the driver the call returns, not on the one it was called on.
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, cancellation).GetRunResult();
    }

    /// <summary>The one diagnostic with <paramref name="id"/>; fails with every diagnostic when there is not exactly one.</summary>
    internal static Diagnostic Single(GeneratorDriverRunResult run, string id)
    {
        var matches = run.Diagnostics.Where(diagnostic => diagnostic.Id == id).ToArray();
        Assert.True(matches.Length == 1, $"expected exactly one {id}, got:\n{Describe(run.Diagnostics)}");
        return matches[0];
    }

    internal static void AtLine(Diagnostic diagnostic, string path, int line)
    {
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal(path, span.Path);
        Assert.Equal(line, span.StartLinePosition.Line + 1);
    }

    internal static string Describe(IEnumerable<Diagnostic> diagnostics) =>
        string.Join("\n", diagnostics.Select(static diagnostic =>
            $"{diagnostic.Id} {diagnostic.Severity} {diagnostic.Location.GetLineSpan().Path}:{diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1} {diagnostic.GetMessage()}"));

    /// <summary>The generated tree named by its hint; asserts the generated code parses without errors.</summary>
    internal static SyntaxTree Generated(GeneratorDriverRunResult run, string hint)
    {
        var cancellation = TestContext.Current.CancellationToken;
        // The driver prefixes each hint with the generator's identity; the generated file is the one the hint ends with.
        var tree = run.GeneratedTrees.Single(candidate => candidate.FilePath.EndsWith(hint, StringComparison.Ordinal));
        Assert.Empty(tree.GetDiagnostics(cancellation));
        return tree;
    }

    /// <summary>The values of a <c>string[]</c> field's collection-expression initializer, parsed out of generated code.</summary>
    internal static string[] StringArray(SyntaxTree tree, string className, string fieldName)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var root = tree.GetRoot(cancellation);
        var declaration = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(candidate => candidate.Identifier.Text == className);
        var initializer = declaration.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Single(candidate => candidate.Identifier.Text == fieldName);
        return initializer.DescendantNodes().OfType<CollectionExpressionSyntax>().Single()
            .Elements.OfType<ExpressionElementSyntax>()
            .Select(static element => ((LiteralExpressionSyntax)element.Expression).Token.ValueText)
            .ToArray();
    }

    private static string XmlText(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText? GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}

/// <summary>Every FLOC diagnostic: the id, the severity, and the line the location points at.</summary>
public sealed class LocalizationGeneratorDiagnosticsTests
{
    // --- FLOC001 ------------------------------------------------------------------

    [Fact]
    public void A_key_defined_twice_in_one_language_is_an_error_at_the_second_occurrence()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.Source($"{LocGen.TextRoot}/en.resx", LocGen.Resx(("k", "First"))),
            LocGen.Source($"{LocGen.TextRoot}/en.resx", LocGen.Resx(("k", "Second"))));

        var diagnostic = LocGen.Single(run, "FLOC001");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    // --- FLOC002 ------------------------------------------------------------------

    [Fact]
    public void A_translation_of_a_key_the_neutral_lacks_is_an_error()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.ZhLanguage(),
            LocGen.ZhDiff(("changes.extra", "额外")));

        var diagnostic = LocGen.Single(run, "FLOC002");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 2);
    }

    [Fact]
    public void A_plural_category_the_neutral_never_uses_is_a_translation_not_a_foreign_key()
    {
        // en counts with "other" alone; a language that separates one translates the group's "one" form, which en
        // does not have, and that form is what its One slot holds.
        var run = LocGen.Run(
            LocGen.Source($"{LocGen.TextRoot}/en.resx", LocGen.Resx(
                ("language.endonym", "English"), ("language.plural", "other"), ("a.count.other", "{0} items"))),
            LocGen.Source($"{LocGen.TextRoot}/de.resx", LocGen.Resx(
                ("language.endonym", "Deutsch"), ("language.plural", "one-other"),
                ("a.count.one", "{0} Element"), ("a.count.other", "{0} Elemente"))));

        Assert.True(!run.Diagnostics.Any(), LocGen.Describe(run.Diagnostics));
        var german = LocGen.StringArray(LocGen.Generated(run, "LocTable_de.g.cs"), "LocTable_de", "Texts");
        Assert.Equal(["{0} Element", "{0} Elemente"], new[] { german[1], german[5] });
    }

    // --- FLOC003 ------------------------------------------------------------------

    [Fact]
    public void A_translation_that_repeats_a_placeholder_has_the_same_placeholders()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Retry {0}")),
            LocGen.ZhLanguage(),
            LocGen.ZhDiff(("k", "重试 {0}({0})")));

        Assert.True(!run.Diagnostics.Any(), LocGen.Describe(run.Diagnostics));
    }

    [Fact]
    public void A_translation_with_other_placeholders_is_an_error()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value {0}")),
            LocGen.ZhLanguage(),
            LocGen.ZhDiff(("k", "值 {0} 与 {1}")));

        var diagnostic = LocGen.Single(run, "FLOC003");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 2);
    }

    // --- FLOC004 ------------------------------------------------------------------

    [Fact]
    public void A_key_outside_the_grammar_is_an_error()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("Bad-Key", "Value")));

        var diagnostic = LocGen.Single(run, "FLOC004");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void A_plural_category_used_as_a_segment_is_an_error()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("a.one.b", "Value")));

        var diagnostic = LocGen.Single(run, "FLOC004");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void A_bare_plural_category_is_an_error()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("one", "Value")));

        var diagnostic = LocGen.Single(run, "FLOC004");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void Two_keys_with_the_same_member_name_are_an_error_at_the_later_key()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("a", "First"), ("a.text", "Second")));

        var diagnostic = LocGen.Single(run, "FLOC004");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 3);
    }

    [Fact]
    public void A_key_named_keys_collides_with_the_nested_keys_class()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("keys", "First"), ("plain.key", "Second")));

        var diagnostic = LocGen.Single(run, "FLOC004");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    // --- FLOC005 ------------------------------------------------------------------

    private const string LocSource = "Source={x:Static loc:Loc.Instance}";

    [Fact]
    public void A_loc_binding_to_an_undefined_key_is_an_error_at_the_attribute()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                $"  <TextBlock Text=\"{{Binding [changes.diff.missing], {LocSource}}}\" />")));

        var diagnostic = LocGen.Single(run, "FLOC005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, "/proj/Views/Test.axaml", 2);
    }

    [Fact]
    public void A_loc_binding_split_over_lines_is_reported_at_the_line_the_attribute_starts()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                $"  <TextBlock Text=\"{{Binding [changes.diff.missing],\n    {LocSource}}}\" />")));

        var diagnostic = LocGen.Single(run, "FLOC005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, "/proj/Views/Test.axaml", 2);
    }

    [Fact]
    public void Two_loc_bindings_in_one_attribute_are_each_checked()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                $"  <TextBlock ToolTip.Tip=\"{{Binding [changes.diff.unmodified], {LocSource}}} {{Binding [nope], {LocSource}}}\" />")));

        var diagnostic = LocGen.Single(run, "FLOC005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, "/proj/Views/Test.axaml", 2);
        Assert.Contains("[nope]", diagnostic.GetMessage());
    }

    [Fact]
    public void A_loc_binding_to_a_plural_base_key_is_an_error()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("a.count.one", "{0}"), ("a.count.other", "{0}s")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                $"  <TextBlock Text=\"{{Binding [a.count], {LocSource}}}\" />")));

        var diagnostic = LocGen.Single(run, "FLOC005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, "/proj/Views/Test.axaml", 2);
        Assert.Contains("plural", diagnostic.GetMessage());
    }

    [Fact]
    public void A_loc_binding_whose_path_is_not_closed_is_an_error()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                $"  <TextBlock Text=\"{{Binding [nope, {LocSource}}}\" />")));

        var diagnostic = LocGen.Single(run, "FLOC005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, "/proj/Views/Test.axaml", 2);
    }

    [Fact]
    public void Bindings_without_the_loc_source_are_ignored()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("changes.diff.unmodified", "Unchanged")),
            LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
                "  <TextBlock Text=\"{Binding [nope]}\" />\n" +
                $"  <TextBlock Text=\"{{Binding Path=[nope], {LocSource}}}\" />")));

        Assert.Empty(run.Diagnostics);
    }

    // --- FLOC006 ------------------------------------------------------------------

    [Fact]
    public void A_text_with_an_unpaired_brace_is_an_error()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("k", "Value {0")));

        var diagnostic = LocGen.Single(run, "FLOC006");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void A_text_with_a_non_numeric_placeholder_is_an_error()
    {
        // A lone brace group is data ({session} in a hint, a JSON sample); it is an error only when the same text is
        // formatted, because string.Format would throw on it.
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("k", "Value {0} of {what}")));

        var diagnostic = LocGen.Single(run, "FLOC006");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void A_lone_brace_group_in_a_text_without_placeholders_is_shown_as_written()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("k", "Sent as x-session: {session}")));

        Assert.Empty(run.Diagnostics);
    }

    [Fact]
    public void A_resx_that_is_not_well_formed_xml_is_an_error_on_its_first_line()
    {
        var run = LocGen.Run(LocGen.Source($"{LocGen.TextRoot}/en.resx", "not xml at all"));

        var diagnostic = LocGen.Single(run, "FLOC006");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 1);
    }

    // --- FLOC007 ------------------------------------------------------------------

    [Fact]
    public void A_plural_group_without_other_is_an_error_at_its_first_entry()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("a.count.one", "{0}")));

        var diagnostic = LocGen.Single(run, "FLOC007");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    [Fact]
    public void A_category_the_languages_own_rule_does_not_allow_is_an_error()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("a.count.one", "{0}"), ("a.count.other", "{0}s")),
            LocGen.ZhLanguage(),  // the "other" rule: only the "other" category is ever selected
            LocGen.ZhDiff(("a.count.one", "{0}")));

        var diagnostic = LocGen.Single(run, "FLOC007");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 2);
    }

    // --- FLOC008 ------------------------------------------------------------------

    [Fact]
    public void A_language_without_an_endonym_is_an_error_at_the_metadata_first_line()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value")),
            LocGen.Source($"{LocGen.TextRoot}/zh-Hans.resx", LocGen.Resx(("language.plural", "other"))),
            LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 1);
    }

    [Fact]
    public void An_unknown_plural_rule_is_an_error_at_its_own_line()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value")),
            LocGen.Source($"{LocGen.TextRoot}/zh-Hans.resx", LocGen.Resx(
                ("language.endonym", "简体中文"),
                ("language.plural", "many-other"))),
            LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 3);
    }

    [Fact]
    public void A_completeness_value_that_is_not_true_or_false_is_an_error_at_its_own_line()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value")),
            LocGen.ZhLanguage(complete: "maybe"),
            LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 4);
    }

    [Fact]
    public void A_clock_pattern_with_a_text_specifier_is_an_error_at_its_own_line()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value")),
            LocGen.Source($"{LocGen.TextRoot}/zh-Hans.resx", LocGen.Resx(
                ("language.endonym", "简体中文"),
                ("language.plural", "other"),
                ("format.time.clock", "HH:mm:ss tt"))),
            LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 4);
    }

    [Fact]
    public void A_short_stamp_pattern_with_a_month_name_is_an_error_at_its_own_line()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("k", "Value")),
            LocGen.Source($"{LocGen.TextRoot}/zh-Hans.resx", LocGen.Resx(
                ("language.endonym", "简体中文"),
                ("language.plural", "other"),
                ("format.time.shortStamp", "MMM dd HH:mm"))),
            LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 4);
    }

    [Fact]
    public void A_build_without_the_neutral_language_is_an_error_without_a_location()
    {
        var run = LocGen.Run(LocGen.ZhLanguage(), LocGen.ZhDiff(("k", "值")));

        var diagnostic = LocGen.Single(run, "FLOC008");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(LocationKind.None, diagnostic.Location.Kind);
    }

    // --- FLOC009 ------------------------------------------------------------------

    [Fact]
    public void An_empty_or_whitespace_text_is_an_error()
    {
        var run = LocGen.Run(LocGen.EnLanguage(), LocGen.EnDiff(("k", "   ")));

        var diagnostic = LocGen.Single(run, "FLOC009");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/en.resx", 2);
    }

    // --- FLOC100 / FLOC101 ----------------------------------------------------------

    [Fact]
    public void An_incomplete_language_reports_its_missing_count_as_info_at_the_metadata()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("first", "First"), ("second", "Second")),
            LocGen.ZhLanguage(complete: "false"),
            LocGen.ZhDiff(("first", "第一")));

        var diagnostic = LocGen.Single(run, "FLOC100");
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 1);
        Assert.Contains("missing 1", diagnostic.GetMessage());
        Assert.Empty(run.Diagnostics.Where(candidate => candidate.Id == "FLOC101"));
    }

    [Fact]
    public void A_complete_language_missing_a_translation_is_an_error_at_the_metadata()
    {
        var run = LocGen.Run(
            LocGen.EnLanguage(),
            LocGen.EnDiff(("first", "First"), ("second", "Second")),
            LocGen.ZhLanguage(complete: "true"),
            LocGen.ZhDiff(("first", "第一")));

        var diagnostic = LocGen.Single(run, "FLOC101");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        LocGen.AtLine(diagnostic, $"{LocGen.TextRoot}/zh-Hans.resx", 1);
        Assert.Contains("second", diagnostic.GetMessage());
        Assert.Empty(run.Diagnostics.Where(candidate => candidate.Id == "FLOC100"));
    }
}
