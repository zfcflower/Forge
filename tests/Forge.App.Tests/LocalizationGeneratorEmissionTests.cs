using System.Reflection;
using Forge.Localization.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the generator emits, inspected through Roslyn over the run's output: the tables' contents (fallback and plural
/// slots read at their computed indices), the languages order, the accessor shapes, determinism, and silence without
/// input.
/// </summary>
public sealed class LocalizationGeneratorEmissionTests
{
    /// <summary>
    /// en: two normal keys and one plural group with a {1} beyond the count; zh-Hans (rule "other", incomplete)
    /// translates one normal key and the group's other form, so the rest falls back at build time.
    /// </summary>
    private static AdditionalText[] FullSet() =>
    [
        LocGen.EnLanguage(),
        LocGen.Source($"{LocGen.TextRoot}/en.resx", LocGen.Resx(
            ("changes.diff.unmodified", "Unchanged"),
            ("changes.diff.fileHeader", "File {0}"),
            ("lifecycle.fork.commits.one", "{0} commit from {1}"),
            ("lifecycle.fork.commits.other", "{0} commits from {1}"))),
        LocGen.ZhLanguage(complete: "false"),
        LocGen.Source($"{LocGen.TextRoot}/zh-Hans.resx", LocGen.Resx(
            ("changes.diff.unmodified", "未更改"),
            ("lifecycle.fork.commits.other", "来自 {1} 的 {0} 个提交"))),
    ];

    [Fact]
    public void A_missing_translation_of_an_incomplete_language_holds_the_english_text()
    {
        var run = LocGen.Run(FullSet());

        var missing = LocGen.Single(run, "FLOC100");
        Assert.Contains("missing 1", missing.GetMessage());

        var keys = LocGen.StringArray(LocGen.Generated(run, "LocTable.g.cs"), "LocTable", "Keys");
        Assert.Equal("changes.diff.unmodified", keys[0]);
        Assert.Equal("changes.diff.fileHeader", keys[1]);

        var texts = LocGen.StringArray(LocGen.Generated(run, "LocTable_zh_Hans.g.cs"), "LocTable_zh_Hans", "Texts");
        Assert.Equal("未更改", texts[0]);
        Assert.Equal("File {0}", texts[1]);  // zh-Hans does not translate it: the build-time fallback
    }

    [Fact]
    public void Plural_slots_hold_the_forms_the_languages_rules_select()
    {
        var run = LocGen.Run(FullSet());

        // Keys.Length is 2, so the group's six slots sit at indices 2..7, the One slot at 3, the Other slot at 7.
        var english = LocGen.StringArray(LocGen.Generated(run, "LocTable_en.g.cs"), "LocTable_en", "Texts");
        var chinese = LocGen.StringArray(LocGen.Generated(run, "LocTable_zh_Hans.g.cs"), "LocTable_zh_Hans", "Texts");

        Assert.Equal("{0} commit from {1}", english[3]);
        Assert.Equal("{0} commits from {1}", english[7]);

        // zh-Hans never selects "one": its One slot holds its own other form, not the English one.
        Assert.Equal("来自 {1} 的 {0} 个提交", chinese[3]);
        Assert.Equal("来自 {1} 的 {0} 个提交", chinese[7]);

        // The rules are what make those slots reachable: PluralRules is compiled into the generator project.
        Assert.Equal("One", SelectPlural("one-other", 1));
        Assert.Equal("Other", SelectPlural("other", 1));
    }

    [Fact]
    public void The_languages_table_lists_the_neutral_first_and_the_rest_by_tag()
    {
        var run = LocGen.Run(FullSet());

        var root = LocGen.Generated(run, "LocTable.g.cs").GetRoot(TestContext.Current.CancellationToken);
        var languages = root.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Single(declarator => declarator.Identifier.Text == "Languages");
        var calls = languages.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => call.ArgumentList.Arguments[0].Expression)
            .Cast<LiteralExpressionSyntax>()
            .Select(literal => literal.Token.ValueText)
            .ToArray();

        Assert.Equal(["en", "zh-Hans"], calls);
    }

    [Fact]
    public void The_feature_class_exposes_the_contract_accessor_shapes()
    {
        var run = LocGen.Run(FullSet());

        var root = LocGen.Generated(run, "DiffStrings.g.cs").GetRoot(TestContext.Current.CancellationToken);
        var feature = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.Text == "DiffStrings");

        // The nested Keys class holds the feature's normal keys as constants.
        var keys = feature.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.Text == "Keys");
        var constants = keys.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .ToDictionary(
                declarator => declarator.Identifier.Text,
                declarator => ((LiteralExpressionSyntax)declarator.Initializer!.Value).Token.ValueText);
        Assert.Equal("changes.diff.unmodified", constants["ChangesDiffUnmodified"]);
        Assert.Equal("changes.diff.fileHeader", constants["ChangesDiffFileHeader"]);

        var accessors = feature.Members.Where(Accessor).ToDictionary(Name);
        Assert.Equal("Loc.Instance.Text(0)", Arrow(accessors["ChangesDiffUnmodified"]));
        Assert.Equal("new LocText(0, null)", Arrow(accessors["ChangesDiffUnmodifiedText"]));

        Assert.Equal("Loc.Instance.Format(1, arg0)", Arrow(accessors["ChangesDiffFileHeader"]));
        Assert.Equal("new LocText(1, [arg0])", Arrow(accessors["ChangesDiffFileHeaderText"]));
        Assert.Equal("object? arg0", Params(accessors["ChangesDiffFileHeader"]));

        Assert.Equal("Loc.Instance.Plural(0, count, arg1)", Arrow(accessors["LifecycleForkCommits"]));
        Assert.Equal("long count, object? arg1", Params(accessors["LifecycleForkCommits"]));
        Assert.Equal("new LocText(0, count, [arg1])", Arrow(accessors["LifecycleForkCommitsText"]));
    }

    [Fact]
    public void Generating_twice_from_the_same_input_emits_identical_source()
    {
        var first = LocGen.Run(FullSet());
        var second = LocGen.Run(FullSet());

        var firstHints = first.GeneratedTrees.Select(static tree => tree.FilePath).OrderBy(static hint => hint, StringComparer.Ordinal).ToArray();
        var secondHints = second.GeneratedTrees.Select(static tree => tree.FilePath).OrderBy(static hint => hint, StringComparer.Ordinal).ToArray();
        Assert.Equal(firstHints, secondHints);

        foreach (var hint in firstHints)
        {
            var left = first.GeneratedTrees.Single(tree => tree.FilePath == hint)
                .GetText(TestContext.Current.CancellationToken).ToString();
            var right = second.GeneratedTrees.Single(tree => tree.FilePath == hint)
                .GetText(TestContext.Current.CancellationToken).ToString();
            Assert.Equal(left, right);
        }
    }

    [Fact]
    public void Without_resx_input_the_generator_emits_nothing()
    {
        var run = LocGen.Run();
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.GeneratedTrees);
    }

    [Fact]
    public void Xaml_without_resx_input_leaves_the_generator_silent()
    {
        // Today's app state: the .axaml files are already fed in, the Text/ directory does not exist yet. Without a
        // key table there is nothing to check the bindings against, so the generator must not complain either.
        var run = LocGen.Run(LocGen.Source("/proj/Views/Test.axaml", LocGen.Axaml(
            "  <TextBlock Text=\"{Binding [anything], Source={x:Static loc:Loc.Instance}}\" />")));

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.GeneratedTrees);
    }

    /// <summary>
    /// PluralRules is compiled into the generator project (and into Forge.App), so reach it through reflection: naming
    /// the type in test code would be ambiguous between the two assemblies.
    /// </summary>
    private static string SelectPlural(string rule, long count)
    {
        var type = typeof(LocalizationGenerator).Assembly.GetType("Forge.App.Localization.PluralRules", throwOnError: true)!;
        var select = type.GetMethod("Select", [typeof(string), typeof(long)])!;
        return select.Invoke(null, [rule, count])!.ToString()!;
    }

    private static bool Accessor(MemberDeclarationSyntax member) =>
        member is PropertyDeclarationSyntax or MethodDeclarationSyntax;

    private static string Name(MemberDeclarationSyntax member) => member switch
    {
        PropertyDeclarationSyntax property => property.Identifier.Text,
        MethodDeclarationSyntax method => method.Identifier.Text,
        _ => "",
    };

    private static string? Arrow(MemberDeclarationSyntax member) =>
        member.DescendantNodes().OfType<ArrowExpressionClauseSyntax>().FirstOrDefault()?.Expression.ToString();

    private static string Params(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => string.Join(", ", method.ParameterList.Parameters
            .Select(parameter => $"{parameter.Type} {parameter.Identifier.Text}")),
        _ => "",
    };
}
