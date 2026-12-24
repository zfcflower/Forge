using System.Text.Json;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <c>spec_edit</c> as the one place a spec is written: <c>create</c> scaffolds frontmatter and a heading stub by type,
/// <c>update</c> rewrites only the frontmatter lines it is asked to (renaming the id rewrites the workspace's citations and
/// links with it), and <c>delete</c> reports the rule ids left cited elsewhere.
/// </summary>
public sealed class SpecEditTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-spec-edit-");
    private readonly ITool tool;

    public SpecEditTests() => tool = new SpecTools(new SpecGraph(root)).Edit;

    public void Dispose() => TempDirectories.Delete(root);

    [Fact]
    public async Task Create_writes_frontmatter_and_a_heading_stub_for_its_type()
    {
        using var answer = await AnswerAsync(
            """
            {"action":"create","path":"src/App/SPEC.md","id":"app","type":"module-design","title":"App","status":"active","parent":"root","dependsOn":["core"],"tags":["ui","billing"]}
            """);

        Assert.Equal("app", answer.RootElement.GetProperty("id").GetString());
        Assert.Equal("src/App/SPEC.md", answer.RootElement.GetProperty("path").GetString());
        Assert.Equal("active", answer.RootElement.GetProperty("status").GetString());
        Assert.Equal(
            "---\nid: app\ntype: module-design\nstatus: active\ntitle: App\nparent: root\ndepends-on: [core]\ntags: [ui, billing]\n---\n\n## Responsibility\n\n## Boundary\n",
            await File.ReadAllTextAsync(Path.Combine(root, "src/App/SPEC.md"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_defaults_to_draft_and_refuses_an_existing_file_or_an_id_in_use_by_a_draft()
    {
        var ct = TestContext.Current.CancellationToken;
        using var created = await AnswerAsync(
            """{"action":"create","path":"src/App/SPEC.md","id":"app","type":"module-design","title":"App"}""");
        Assert.Equal("draft", created.RootElement.GetProperty("status").GetString());
        Assert.Contains("status: draft", await File.ReadAllTextAsync(Path.Combine(root, "src/App/SPEC.md"), ct), StringComparison.Ordinal);

        var existing = await CallAsync(
            """{"action":"create","path":"src/App/SPEC.md","id":"other","type":"module-design","title":"Other"}""",
            isError: true);
        Assert.Equal("spec_edit: 'src/App/SPEC.md' already exists.", existing);

        // The draft above is invisible to the graph, and still holds its id.
        var inUse = await CallAsync(
            """{"action":"create","path":"src/Other/SPEC.md","id":"app","type":"module-design","title":"Again"}""",
            isError: true);
        Assert.Equal("spec_edit: spec id 'app' is already in use.", inUse);
    }

    [Theory]
    [InlineData("""{"action":"create","path":"/tmp/App.md","id":"a","type":"module-design","title":"A"}""", "'/tmp/App.md' must be workspace-relative, not absolute")]
    [InlineData("""{"action":"create","path":"src/App.txt","id":"a","type":"module-design","title":"A"}""", "'src/App.txt' must end in '.md'")]
    [InlineData("""{"action":"create","path":"../App.md","id":"a","type":"module-design","title":"A"}""", "'../App.md' must stay inside the workspace '{root}'")]
    [InlineData("""{"action":"create","path":"node_modules/App.md","id":"a","type":"module-design","title":"A"}""", "'node_modules/App.md' is ignored by the workspace's ignore rules, so the spec would not be indexed")]
    [InlineData("""{"action":"create","path":"src/App.md","id":"a","type":"module-design","title":"A","status":"stale"}""", "'status' is 'stale'; expected draft, active or deprecated")]
    [InlineData("""{"action":"rename","id":"a"}""", "'action' must be create, update or delete")]
    public async Task Create_refuses_a_path_or_status_the_index_cannot_use(string arguments, string expected)
    {
        Assert.Equal(Refusal(expected), await CallAsync(arguments, isError: true));
    }

    [Fact]
    public async Task Update_rewrites_only_the_named_fields_and_keeps_comments_unknown_fields_and_prose()
    {
        var ct = TestContext.Current.CancellationToken;
        Write(
            "src/Billing/SPEC.md",
            "---\n# owner: platform\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\ntags:\n  - billing\ncustom: keep-me\n---\n\n## Notes\n\n- `billing-1` Invoice totals include tax. (manual)\n");

        using var answer = await AnswerAsync(
            """
            {"action":"update","id":"billing","set":{"title":"Billing core"},"remove":["custom"],"addList":{"tags":["invoicing"]},"removeList":{"tags":["billing"]}}
            """);

        Assert.Equal("billing", answer.RootElement.GetProperty("id").GetString());
        Assert.Equal(
            "---\n# owner: platform\nid: billing\ntype: module-design\ntitle: Billing core\nstatus: active\ntags: [invoicing]\n---\n\n## Notes\n\n- `billing-1` Invoice totals include tax. (manual)\n",
            await File.ReadAllTextAsync(Path.Combine(root, "src/Billing/SPEC.md"), ct));
    }

    [Theory]
    [InlineData("""{"action":"update","id":"billing"}""", "'update' needs at least one of 'set', 'remove', 'addList' or 'removeList'")]
    [InlineData("""{"action":"update","id":"billing","set":{"tags":"ui"}}""", "'tags' is a list field; edit it with 'addList' or 'removeList'")]
    [InlineData("""{"action":"update","id":"billing","remove":["id"]}""", "'id' cannot be removed; a spec needs its id and type")]
    [InlineData("""{"action":"update","id":"billing","addList":{"title":["x"]}}""", "'title' is not a list field; set it with 'set'")]
    public async Task Update_refuses_an_edit_the_frontmatter_cannot_take(string arguments, string expected)
    {
        Write("src/Billing/SPEC.md", "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n");

        Assert.Equal(Refusal(expected), await CallAsync(arguments, isError: true));
    }

    [Fact]
    public async Task Update_reports_an_id_no_spec_carries()
    {
        Write("src/Billing/SPEC.md", "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n");

        Assert.Equal(
            $"No spec with id 'missing' exists in '{root}'.",
            await CallAsync("""{"action":"update","id":"missing","set":{"title":"X"}}""", isError: true));
    }

    [Theory]
    [InlineData("""{"action":"update","id":"billing","set":{"status":"stale"}}""", "'status' is 'stale'; expected draft, active or deprecated")]
    [InlineData("""{"action":"update","id":"billing","set":{"type":"  "}}""", "'type' must not be empty")]
    [InlineData("""{"action":"update","id":"billing","set":{"title":" "}}""", "'title' must not be empty")]
    [InlineData("""{"action":"update","id":"billing","set":{"id":"  "}}""", "'id' must not be empty")]
    public async Task Update_refuses_a_set_value_create_would_refuse(string arguments, string expected)
    {
        const string text = "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n";
        Write("src/Billing/SPEC.md", text);

        Assert.Equal(Refusal(expected), await CallAsync(arguments, isError: true));
        Assert.Equal(
            text,
            await File.ReadAllTextAsync(Path.Combine(root, "src/Billing/SPEC.md"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Update_writes_the_trimmed_id_it_checked_and_rewrote_citations_for()
    {
        var ct = TestContext.Current.CancellationToken;
        Write(
            "src/Billing/SPEC.md",
            "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n\n- `billing-1` Invoice totals include tax. (manual)\n");

        using var answer = await AnswerAsync("""{"action":"update","id":"billing","set":{"id":"  billing-core  "}}""");

        Assert.Equal("billing-core", answer.RootElement.GetProperty("id").GetString());
        Assert.Equal(
            "---\nid: billing-core\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n\n- `billing-core-1` Invoice totals include tax. (manual)\n",
            await File.ReadAllTextAsync(Path.Combine(root, "src/Billing/SPEC.md"), ct));
    }

    [Fact]
    public async Task Update_refuses_a_list_edit_on_a_field_written_in_a_form_it_cannot_rewrite()
    {
        var ct = TestContext.Current.CancellationToken;
        const string text = "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\ndepends-on: [core,\n  ledger]\n---\n\n## Notes\n";
        Write("src/Billing/SPEC.md", text);
        const string refused =
            "spec_edit: 'depends-on' is written in a form this tool cannot rewrite; edit that field with 'edit'.";

        Assert.Equal(
            refused,
            await CallAsync("""{"action":"update","id":"billing","addList":{"depends-on":["invoicing"]}}""", isError: true));
        Assert.Equal(
            refused,
            await CallAsync("""{"action":"update","id":"billing","removeList":{"depends-on":["core"]}}""", isError: true));
        Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(root, "src/Billing/SPEC.md"), ct));
    }

    [Fact]
    public async Task Renaming_the_id_rewrites_rule_citations_and_links_across_the_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        Write(
            "src/Billing/SPEC.md",
            "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Rules\n\n- `billing-1` [unit] Invoice totals include tax.\n- `billing-2` Refunds reverse the ledger. (manual)\n");
        Write(
            "src/Order/SPEC.md",
            "---\nid: order\ntype: module-design\ntitle: Order\nstatus: active\ndepends-on: [billing]\n---\n\n## Rules\n\n- `order-1` [e2e] Orders cite `billing-2` for refunds.\n");
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "tests/BillingTests.cs"),
            "// billing-1: totals include tax\n// my-billing-1 is not a citation\npublic class BillingTests { }\n",
            ct);

        using var answer = await AnswerAsync("""{"action":"update","id":"billing","set":{"id":"billing-core"}}""");

        Assert.Equal("billing-core", answer.RootElement.GetProperty("id").GetString());
        Assert.Equal("billing", answer.RootElement.GetProperty("renamed_from").GetString());
        Assert.Equal(
            "---\nid: billing-core\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Rules\n\n- `billing-core-1` [unit] Invoice totals include tax.\n- `billing-core-2` Refunds reverse the ledger. (manual)\n",
            await File.ReadAllTextAsync(Path.Combine(root, "src/Billing/SPEC.md"), ct));
        Assert.Equal(
            "---\nid: order\ntype: module-design\ntitle: Order\nstatus: active\ndepends-on: [billing-core]\n---\n\n## Rules\n\n- `order-1` [e2e] Orders cite `billing-core-2` for refunds.\n",
            await File.ReadAllTextAsync(Path.Combine(root, "src/Order/SPEC.md"), ct));
        Assert.Equal(
            "// billing-core-1: totals include tax\n// my-billing-1 is not a citation\npublic class BillingTests { }\n",
            await File.ReadAllTextAsync(Path.Combine(root, "tests/BillingTests.cs"), ct));
        Assert.Contains(
            """{"path":"tests/BillingTests.cs","citations":1}""",
            answer.RootElement.GetProperty("rewritten").ToString(),
            StringComparison.Ordinal);
        Assert.Equal("""["src/Order/SPEC.md"]""", answer.RootElement.GetProperty("relinked").ToString());

        // The renamed spec still validates: its rules name the new id.
        var validation = await new SpecTools(new SpecGraph(root)).Validate.InvokeAsync(
            new ToolCall("call", "spec_validate", "{}"),
            new ToolContext("session", root),
            ct);
        Assert.False(validation.IsError, validation.Content);
        Assert.Equal("""{"valid":true,"issues":[]}""", validation.Content);
    }

    [Fact]
    public async Task Renaming_refuses_an_id_another_spec_holds()
    {
        Write("src/Billing/SPEC.md", "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Notes\n");
        Write("src/Order/SPEC.md", "---\nid: order\ntype: module-design\ntitle: Order\nstatus: draft\n---\n\n## Notes\n");

        Assert.Equal(
            "spec_edit: spec id 'order' is already in use.",
            await CallAsync("""{"action":"update","id":"billing","set":{"id":"order"}}""", isError: true));
    }

    [Fact]
    public async Task Delete_removes_the_file_and_reports_rule_ids_still_cited_elsewhere()
    {
        var ct = TestContext.Current.CancellationToken;
        Write(
            "src/Billing/SPEC.md",
            "---\nid: billing\ntype: module-design\ntitle: Billing\nstatus: active\n---\n\n## Rules\n\n- `billing-1` Invoice totals include tax.\n- `billing-2` Refunds reverse the ledger. (manual)\n");
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "tests/BillingTests.cs"),
            "// billing-1: totals include tax\n// billing-2 manual\n// billing-9 is not a rule of the spec\n",
            ct);

        using var answer = await AnswerAsync("""{"action":"delete","id":"billing"}""");

        Assert.Equal("src/Billing/SPEC.md", answer.RootElement.GetProperty("path").GetString());
        Assert.False(File.Exists(Path.Combine(root, "src/Billing/SPEC.md")));
        Assert.Equal(
            """[{"rule":"billing-1","path":"tests/BillingTests.cs"},{"rule":"billing-2","path":"tests/BillingTests.cs"}]""",
            answer.RootElement.GetProperty("still_cited").ToString());
    }

    [Fact]
    public async Task An_action_scoped_property_under_another_action_is_refused_and_null_counts_as_absent()
    {
        Write("src/App/SPEC.md", "---\nid: app\ntype: module-design\ntitle: App\nstatus: active\n---\n\n## Responsibility\n");

        var misplaced = await CallAsync(
            """{"action":"update","id":"app","status":"draft","set":{"title":"Renamed"}}""",
            isError: true);
        Assert.Equal(Refusal("'status' applies to `create` only."), misplaced);

        using var updated = await AnswerAsync("""{"action":"update","id":"app","path":null,"set":{"title":"Renamed"}}""");
        Assert.Equal("app", updated.RootElement.GetProperty("id").GetString());
        Assert.Equal("src/App/SPEC.md", updated.RootElement.GetProperty("path").GetString());
    }

    private async Task<string> CallAsync(string arguments, bool isError = false)
    {
        var result = await tool.InvokeAsync(
            new ToolCall("call", "spec_edit", arguments),
            new ToolContext("session", root),
            TestContext.Current.CancellationToken);
        Assert.Equal(isError, result.IsError);
        return result.Content;
    }

    /// <summary>
    /// The refusal text the shared argument builder prints for <paramref name="sentence"/>: the request type over the
    /// sentence, then <c>SpecEditRequest</c>'s structure folded one parameter per line — it is fifteen parameters long.
    /// </summary>
    private string Refusal(string sentence) =>
        ToolArgumentError.Refusal("spec_edit", sentence.Replace("{root}", root, StringComparison.Ordinal));

    private async Task<JsonDocument> AnswerAsync(string arguments)
    {
        var content = await CallAsync(arguments, isError: false);
        return JsonDocument.Parse(content);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}