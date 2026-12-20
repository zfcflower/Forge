using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The rule-line half of <c>spec_validate</c>: a rule lives in the spec body as a list item whose first token is its
/// backticked <c>&lt;spec-id&gt;-&lt;n&gt;</c> identifier followed by its bracketed verification tag. The graph checks the
/// identifier's shape and uniqueness, and the tag token's presence and membership in the canonical tag set. Whether a
/// rule is bound to a test in its routed layer is checked by the verification audit.
/// </summary>
public sealed class SpecRulesValidationTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-rules-");

    public void Dispose() => TempDirectories.Delete(root);

    private void Write(string relative, string id, string body, string status = "active")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"""
            ---
            id: {id}
            type: module-design
            title: {id}
            status: {status}
            ---

            {body}
            """);
    }

    private async Task<SpecIssue[]> IssuesAsync()
    {
        var result = await new SpecGraph(root).ValidateAsync(TestContext.Current.CancellationToken);
        return [.. result.Issues];
    }

    [Fact]
    public async Task A_rule_id_naming_another_spec_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Boundary\n\n- `bar-3` [invariant] No UI in Core.");

        var issue = Assert.Single(await IssuesAsync());
        Assert.Equal(SpecIssueCode.MalformedRuleId, issue.Code);
        Assert.Equal("Spec 'foo' has rule id 'bar-3'; a rule id is 'foo-<n>' with n >= 1.", issue.Message);
        Assert.Equal("src/Foo/SPEC.md", issue.Path);
    }

    [Fact]
    public async Task A_rule_id_without_a_positive_number_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Boundary\n\n- `foo-0` [invariant] No UI in Core.");

        Assert.Equal([SpecIssueCode.MalformedRuleId], (await IssuesAsync()).Select(static issue => issue.Code));
    }

    [Fact]
    public async Task A_rule_id_whose_number_is_not_canonical_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Boundary\n\n- `foo-bar-1` [invariant] No UI in Core.\n- `foo-01` [invariant] No UI in Core.");

        var issues = await IssuesAsync();
        Assert.Equal(
            [
                "Spec 'foo' has rule id 'foo-bar-1'; a rule id is 'foo-<n>' with n >= 1.",
                "Spec 'foo' has rule id 'foo-01'; a rule id is 'foo-<n>' with n >= 1.",
            ],
            issues.Select(static issue => issue.Message));
        Assert.All(issues, static issue => Assert.Equal(SpecIssueCode.MalformedRuleId, issue.Code));
    }

    [Fact]
    public async Task A_rule_id_used_twice_in_one_spec_is_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Boundary\n\n- `foo-1` [unit] First.\n- `foo-1` [unit] Second.");

        var issue = Assert.Single(await IssuesAsync());
        Assert.Equal(SpecIssueCode.DuplicateRuleId, issue.Code);
        Assert.Equal("Spec 'foo' numbers rule 'foo-1' twice.", issue.Message);
    }

    [Fact]
    public async Task Backticked_list_items_that_are_not_rule_ids_are_not_flagged()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n## Boundary\n\n- `spec_get` reads a spec.\n- **R1** the old shape is prose now.\n- `foo-1` [invariant] No UI in Core.\n- `foo-2` Never write without a transaction. (manual)");

        Assert.Empty(await IssuesAsync());
    }

    [Fact]
    public async Task Missing_and_invalid_tags_are_reported_with_canonical_expectations()
    {
        Write(
            "src/Foo/SPEC.md",
            "foo",
            "# Foo\n\n## Boundary\n\n- `foo-1` No tag.\n- `foo-2` [bogus] Bad tag.\n- `foo-3` [e2e] Valid.\n- `foo-4` Legacy manual. (manual)");

        var issues = await IssuesAsync();

        Assert.Equal(
            [
                (SpecIssueCode.MissingRuleTag, "Spec 'foo' rule 'foo-1' has no verification tag; add [invariant], [formal:cscheck], [formal:coyote], [formal:z3], [formal:dafny], [e2e], [unit], [manual]."),
                (SpecIssueCode.InvalidRuleTag, "Spec 'foo' rule 'foo-2' has invalid verification tag '[bogus]'; expected one of: invariant, formal:cscheck, formal:coyote, formal:z3, formal:dafny, e2e, unit, manual."),
            ],
            issues.Select(static issue => (issue.Code, issue.Message)));
    }

    [Fact]
    public async Task Rule_lines_inside_a_fenced_example_are_not_rules()
    {
        Write("src/Foo/SPEC.md", "foo", """
            # Foo

            ## Boundary

            - `foo-1` [invariant] No UI in Core.

            ```md
            - `bar-1` An example of another spec's rule.
            - `foo-1` Shown again as documentation.
            ```
            """);

        Assert.Empty(await IssuesAsync());
    }

    [Fact]
    public async Task A_draft_spec_keeps_its_rule_problems_out_of_validation()
    {
        Write("src/Foo/SPEC.md", "foo", "# Foo\n\n- `bar-3` [bogus] No UI in Core.", status: "draft");

        Assert.Empty(await IssuesAsync());
    }
}
