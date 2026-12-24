using System.Text.Json;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>spec_search</c> as the one place the model looks a spec up: <c>query</c> ranks sections by words (heading above body,
/// word forms and identifiers matched, several phrasings fused), <c>pattern</c> greps bodies with paging, both narrow by
/// frontmatter metadata, and neither ever sees a draft or deprecated spec.
/// </summary>
public sealed class SpecSearchTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-search-");
    private readonly ITool tool;

    public SpecSearchTests()
    {
        Write(
            "src/Alpha/SPEC.md",
            "id: alpha\ntype: module-design\ntitle: Alpha\nstatus: active\ntags: [billing]",
            "\n# Alpha\n\n## Rename session\n\nRenaming a session keeps its history.\n");
        Write(
            "src/Beta/SPEC.md",
            "id: beta\ntype: module-design\ntitle: Beta\nstatus: active\ntags: [ui]\nparent: alpha",
            "\n# Beta\n\n## Notes\n\nThe rename session command is documented elsewhere.\n");
        tool = new SpecTools(new SpecGraph(root)).Search;
    }

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task A_heading_match_outranks_a_body_mention_and_reports_coverage()
    {
        using var answer = await CallAsync("""{"query":"rename session"}""");
        var hits = answer.RootElement.GetProperty("hits").EnumerateArray().ToArray();

        Assert.Equal(["alpha", "beta"], hits.Select(static hit => hit.GetProperty("id").GetString()));
        Assert.Equal(("src/Alpha/SPEC.md", 11, "Rename session"), (
            hits[0].GetProperty("path").GetString(),
            hits[0].GetProperty("line").GetInt32(),
            hits[0].GetProperty("heading").GetString()));
        Assert.Equal((2, 2), (hits[0].GetProperty("matched").GetInt32(), hits[0].GetProperty("terms").GetInt32()));
        Assert.Equal(2, answer.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Identifiers_are_split_and_word_forms_folded_whichever_way_the_query_spells_them()
    {
        Write("src/Gamma/SPEC.md", "id: gamma\ntype: module-design\ntitle: Gamma\nstatus: active", "\n# Gamma\n\n## Notes\n\nCall `renameSession` before `archive_thread`.\n");

        using var camel = await CallAsync("""{"query":"rename session"}""");
        Assert.Equal(["alpha", "beta", "gamma"], Ids(camel));

        using var snake = await CallAsync("""{"query":"renameSession archive thread"}""");
        Assert.Equal("gamma", Ids(snake)[0]);
        Assert.Equal(
            "Call renameSession before archive_thread.",
            snake.RootElement.GetProperty("hits")[0].GetProperty("snippet").GetString());
    }

    [Fact]
    public async Task An_unknown_query_word_expands_to_the_known_terms_it_prefixes()
    {
        Write("src/Delta/SPEC.md", "id: delta\ntype: module-design\ntitle: Delta\nstatus: active", "\n# Delta\n\n## Notes\n\nAuthentication runs before routing.\n");

        using var answer = await CallAsync("""{"query":"authenticat"}""");
        var hit = Assert.Single(answer.RootElement.GetProperty("hits").EnumerateArray());
        Assert.Equal("delta", hit.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Several_phrasings_are_fused_into_one_ranking()
    {
        Write("src/Gamma/SPEC.md", "id: gamma\ntype: module-design\ntitle: Gamma\nstatus: active", "\n# Gamma\n\n## Posting\n\nJournal entries post to the ledger at midnight.\n");
        Write("src/Delta/SPEC.md", "id: delta\ntype: module-design\ntitle: Delta\nstatus: active", "\n# Delta\n\n## Eviction\n\nEviction drops the coldest cache entries first.\n");
        Write("src/Zeta/SPEC.md", "id: zeta\ntype: module-design\ntitle: Zeta\nstatus: active", "\n# Zeta\n\n## Both\n\nThe ledger cache keeps journal entries warm.\n");

        // Each phrasing reaches a section the other one cannot, and the section both reach is the only one in both
        // rankings - so the fused answer is the union neither single-phrasing call returns, with the shared hit first.
        using var ledgerOnly = await CallAsync("""{"query":"ledger journal"}""");
        Assert.Equal(["gamma", "zeta"], SortedIds(ledgerOnly));

        using var cacheOnly = await CallAsync("""{"query":"cache eviction"}""");
        Assert.Equal(["delta", "zeta"], SortedIds(cacheOnly));

        using var fused = await CallAsync("""{"query":["ledger journal","cache eviction"]}""");
        Assert.Equal(3, fused.RootElement.GetProperty("total").GetInt32());
        Assert.Equal("zeta", Ids(fused)[0]);
        Assert.Equal(["delta", "gamma", "zeta"], SortedIds(fused));
    }

    [Fact]
    public async Task A_spec_edited_between_two_searches_is_reindexed()
    {
        Write("src/Omega/SPEC.md", "id: omega\ntype: module-design\ntitle: Omega\nstatus: active", "\n# Omega\n\n## Notes\n\nNothing to see.\n");

        using var before = await CallAsync("""{"query":"ledger"}""");
        Assert.Equal(0, before.RootElement.GetProperty("total").GetInt32());

        Write("src/Omega/SPEC.md", "id: omega\ntype: module-design\ntitle: Omega\nstatus: active", "\n# Omega\n\n## Notes\n\nJournal entries post to the ledger.\n");

        using var after = await CallAsync("""{"query":"ledger"}""");
        var hit = Assert.Single(after.RootElement.GetProperty("hits").EnumerateArray());
        Assert.Equal("omega", hit.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Metadata_filters_narrow_query_and_pattern_alike()
    {
        using var byTag = await CallAsync("""{"query":"rename session","tag":"ui"}""");
        Assert.Equal(["beta"], Ids(byTag));

        using var byParent = await CallAsync("""{"query":"rename session","parent":"alpha"}""");
        Assert.Equal(["beta"], Ids(byParent));

        using var byType = await CallAsync("""{"pattern":"rename","type":"task-spec"}""");
        Assert.Empty(byType.RootElement.GetProperty("matches").EnumerateArray());
    }

    [Fact]
    public async Task Draft_and_deprecated_specs_are_never_searched_or_grepped()
    {
        Write("src/Hidden/SPEC.md", "id: hidden\ntype: module-design\ntitle: Hidden\nstatus: draft", "\n# Hidden\n\n## Notes\n\nzebra crossing.\n");
        Write("src/Old/SPEC.md", "id: old\ntype: module-design\ntitle: Old\nstatus: deprecated", "\n# Old\n\n## Notes\n\nzebra crossing.\n");

        using var searched = await CallAsync("""{"query":"zebra"}""");
        Assert.Equal(0, searched.RootElement.GetProperty("total").GetInt32());

        using var grepped = await CallAsync("""{"pattern":"zebra"}""");
        Assert.Empty(grepped.RootElement.GetProperty("matches").EnumerateArray());
    }

    [Fact]
    public async Task Grep_reports_file_line_numbers_and_pages_by_offset()
    {
        Write(
            "src/Lines/SPEC.md",
            "id: lines\ntype: module-design\ntitle: Lines\nstatus: active",
            "\n# Lines\n\nneedle one\nfiller\nneedle two\n");

        using var first = await CallAsync("""{"pattern":"needle","limit":1}""");
        var page = Assert.Single(first.RootElement.GetProperty("matches").EnumerateArray());
        Assert.Equal(("src/Lines/SPEC.md", 10, "needle one"), (
            page.GetProperty("path").GetString(),
            page.GetProperty("line").GetInt32(),
            page.GetProperty("snippet").GetString()));
        Assert.True(first.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(1, first.RootElement.GetProperty("next_offset").GetInt32());

        using var second = await CallAsync("""{"pattern":"needle","limit":1,"offset":1}""");
        var next = Assert.Single(second.RootElement.GetProperty("matches").EnumerateArray());
        Assert.Equal(("needle two", 12), (next.GetProperty("snippet").GetString(), next.GetProperty("line").GetInt32()));
        Assert.False(second.RootElement.GetProperty("truncated").GetBoolean());
        Assert.False(second.RootElement.TryGetProperty("next_offset", out _));
    }

    [Fact]
    public async Task Pattern_matches_case_insensitively_by_default_and_as_a_regex_when_asked()
    {
        using var insensitive = await CallAsync("""{"pattern":"RENAME SESSION"}""");
        Assert.Equal(2, insensitive.RootElement.GetProperty("matches").GetArrayLength());

        using var sensitive = await CallAsync("""{"pattern":"RENAME SESSION","ignoreCase":false}""");
        Assert.Empty(sensitive.RootElement.GetProperty("matches").EnumerateArray());

        using var regex = await CallAsync("""{"pattern":"renam\\w+ session","regex":true,"ignoreCase":false}""");
        var match = Assert.Single(regex.RootElement.GetProperty("matches").EnumerateArray());
        Assert.Equal(("src/Beta/SPEC.md", 14), (match.GetProperty("path").GetString(), match.GetProperty("line").GetInt32()));
    }

    [Theory]
    [InlineData("""{}""", "spec_search needs exactly one of 'query' or 'pattern'.")]
    [InlineData("""{"query":"session","pattern":"session"}""", "spec_search needs exactly one of 'query' or 'pattern'.")]
    [InlineData("""{"query":"session","regex":true}""", "'regex' applies to 'pattern', not to 'query'.")]
    [InlineData("""{"query":"   "}""", "'query' must not be empty.")]
    [InlineData("""{"pattern":"session","limit":0}""", "'limit' is 0; it must be at least 1.")]
    [InlineData("""{"pattern":"session","offset":-1}""", "'offset' is -1; it must be at least 0.")]
    public async Task A_malformed_call_is_refused_with_the_reason(string arguments, string expected)
    {
        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_search", arguments),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        // Ten parameters: the shared builder folds the structure one parameter per line, so the expectation is its own text.
        Assert.Equal(ToolArgumentError.Refusal("spec_search", expected), result.Content);
    }

    private static string?[] Ids(JsonDocument answer) =>
        [.. answer.RootElement.GetProperty("hits").EnumerateArray().Select(static hit => hit.GetProperty("id").GetString())];

    private static string?[] SortedIds(JsonDocument answer) =>
        [.. Ids(answer).Order(StringComparer.Ordinal)];

    private async Task<JsonDocument> CallAsync(string arguments)
    {
        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_search", arguments),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);
        Assert.False(result.IsError, result.Content);
        return JsonDocument.Parse(result.Content);
    }

    private void Write(string relative, string frontmatter, string body)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"---\n{frontmatter}\n---\n{body}");
    }
}
