using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The rules-shape half of <c>spec_validate</c>: the <c>## Rules</c> section is what <c>spec_get</c> hands to every
/// agent, so a section that is missing, misplaced, malformed, numbered twice or over budget is reported instead of
/// being served as if it were fine.
/// </summary>
public sealed class SpecRulesValidationTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-rules-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Write(string relative, string id, string body, string type = "module-design")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"""
            ---
            id: {id}
            type: {type}
            title: {id}
            ---

            {body}
            """);
    }

    private async Task<SpecIssueCode[]> CodesAsync()
    {
        var result = await new SpecGraph(root).ValidateAsync(TestContext.Current.CancellationToken);
        return [.. result.Issues.Select(static issue => issue.Code)];
    }

    // forge-workspace/R13
    [Fact]
    public async Task A_module_spec_without_a_rules_section_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## 边界\n\n- nothing.");

        Assert.Equal([SpecIssueCode.MissingRules], await CodesAsync());
    }

    // forge-workspace/R13
    [Fact]
    public async Task Rules_after_another_section_are_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## 边界\n\n- nothing.\n\n## Rules\n\n- **R1** it holds.");

        Assert.Equal([SpecIssueCode.RulesNotFirst], await CodesAsync());
    }

    // forge-workspace/R13
    [Fact]
    public async Task A_rule_line_that_is_not_numbered_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Rules\n\n- it holds without a number.");

        Assert.Equal([SpecIssueCode.MalformedRuleLine], await CodesAsync());
    }

    // forge-workspace/R13
    [Fact]
    public async Task A_rule_number_used_twice_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Rules\n\n- **R1** first.\n- **R1** second.");

        Assert.Equal([SpecIssueCode.DuplicateRuleNumber], await CodesAsync());
    }

    // forge-workspace/R13
    [Fact]
    public async Task A_rules_section_over_the_budget_is_flagged()
    {
        var long_rule = new string('x', 1600);
        Write("src/Foo/SPEC.md", "foo", $"# Foo\n\n## Rules\n\n- **R1** {long_rule}");

        var result = await new SpecGraph(root).ValidateAsync(TestContext.Current.CancellationToken);

        Assert.Equal([SpecIssueCode.RulesTooLong], result.Issues.Select(static issue => issue.Code));
        Assert.Contains("over 1500", result.Issues[0].Message, StringComparison.Ordinal);
        Assert.Equal("src/Foo/SPEC.md", result.Issues[0].Path);
    }

    // forge-workspace/R13
    [Fact]
    public async Task A_compliant_spec_has_no_issues()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Rules\n\n- **R1** it holds.\n- **R2** it still holds.");

        Assert.Empty(await CodesAsync());
    }
}
