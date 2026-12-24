using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Verification;
using Forge.Core.Tools.Web;
using Forge.Editor.Languages;
using Forge.IO.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One rule for every built-in tool a script or the model can call: an argument the tool's own schema does not declare is
/// refused, never ignored. What this guards is the misspelled optional parameter — <c>{"path":"a.cs","offest":2}</c> used to
/// read from line 1 and say nothing about it. Each case below is one argument-parsing entry (a tool family's single
/// <c>InvokeAsync</c>, or a tool that parses its own arguments), so a family whose check is dropped fails here.
/// </summary>
public sealed class UndeclaredArgumentTests : IDisposable
{
    private const string Session = "session-undeclared-args";

    private readonly string root = TempDirectories.Create("forge-undeclared-args-");

    public void Dispose() => TempDirectories.Delete(root);

    private ToolContext Context => new(Session, root);

    private async Task<ToolResult> CallAsync(ITool tool, string arguments) =>
        await tool.InvokeAsync(new ToolCall("call", tool.Definition.Name, arguments), Context, CancellationToken.None);

    [Fact]
    public async Task A_file_tool_refuses_an_undeclared_argument_and_still_accepts_a_declared_one()
    {
        await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "line1\nline2\n", TestContext.Current.CancellationToken);
        var read = new ReadTool();

        var refused = await CallAsync(read, """{"path":"a.cs","offest":2}""");
        var declared = await CallAsync(read, """{"path":"a.cs","offset":2}""");

        Assert.True(refused.IsError, refused.Content);
        Assert.Equal(
            "ReadRequest: 'ReadRequest' does not have a parameter named 'offest'; did you mean 'offset'?\nCorrect structure: ReadRequest(string path, int? offset = null, int? limit = null, int? column = null)",
            refused.Content);
        Assert.False(declared.IsError, declared.Content);
        Assert.Equal("line2", declared.Content);
    }

    [Fact]
    public async Task A_read_call_names_the_argument_fault_and_the_structure_it_broke()
    {
        var read = new ReadTool();
        var structure = $"Correct structure: {ToolStructures.Of("read")}";

        var missing = await CallAsync(read, "{}");
        var wrongType = await CallAsync(read, """{"path": 5}""");
        var property = await CallAsync(read, """{"Path":"a.cs"}""");

        Assert.True(missing.IsError, missing.Content);
        Assert.Equal(
            $"ReadRequest: there is no argument given that corresponds to the required parameter 'path'\n{structure}",
            missing.Content);
        Assert.True(wrongType.IsError, wrongType.Content);
        Assert.Equal(
            $"ReadRequest: cannot convert argument 'path' from 'a number' to 'string'\n{structure}",
            wrongType.Content);
        // The PascalCase spelling of a parameter is what a model reaches for when it writes an object initializer, and it is
        // told which parameter it meant rather than that the name is unknown.
        Assert.True(property.IsError, property.Content);
        Assert.Equal(
            $"ReadRequest: 'Path' is a property, not a constructor parameter; did you mean 'path'?\n{structure}",
            property.Content);
    }

    [Fact]
    public async Task A_code_intelligence_tool_refuses_an_undeclared_argument()
    {
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);
        var outline = CodeIntelligenceTools.Create(pool, static () => ToolOptions.Default)
            .Single(static tool => tool.Definition.Name == CodeToolNames.FileSymbols);

        var refused = await CallAsync(outline, """{"path":"a.cs","bogus":1}""");

        Assert.True(refused.IsError, refused.Content);
        Assert.Equal($"FileSymbolsRequest: 'FileSymbolsRequest' does not have a parameter named 'bogus'\nCorrect structure: FileSymbolsRequest(string path)", refused.Content);
    }

    [Fact]
    public async Task A_spec_tool_refuses_an_undeclared_argument()
    {
        var tools = new SpecTools().All;
        var getTool = tools.Single(static tool => tool.Definition.Name == "spec_get");
        var validateTool = tools.Single(static tool => tool.Definition.Name == "spec_validate");

        var get = await CallAsync(getTool, """{"bogus":1}""");
        var validate = await CallAsync(validateTool, """{"bogus":1}""");
        var notAnObject = await CallAsync(validateTool, "[]");
        var declared = await CallAsync(validateTool, "{}");

        Assert.True(get.IsError, get.Content);
        Assert.Equal(
            "SpecGetRequest: 'SpecGetRequest' does not have a parameter named 'bogus'\nCorrect structure: SpecGetRequest(string? id = null, string? path = null, string? section = null)",
            get.Content);
        Assert.True(validate.IsError, validate.Content);
        Assert.Equal("SpecValidateRequest: 'SpecValidateRequest' has no parameters; it takes no arguments", validate.Content);
        Assert.True(notAnObject.IsError, notAnObject.Content);
        Assert.Equal("SpecValidateRequest: the arguments are not a JSON object (got an array)", notAnObject.Content);
        Assert.False(declared.IsError, declared.Content);
    }

    [Fact]
    public async Task A_git_tool_refuses_an_undeclared_argument()
    {
        var git = new GitTools(new GitCli(), new GitToolSettings());

        var log = await CallAsync(git.Log, """{"bogus":1}""");
        var status = await CallAsync(git.Status, """{"bogus":1}""");

        Assert.True(log.IsError, log.Content);
        Assert.Equal(
            "GitLogRequest: 'GitLogRequest' does not have a parameter named 'bogus'\nCorrect structure: GitLogRequest(string? revision = null, IReadOnlyList<string>? paths = null, bool patch = false, int? limit = null)",
            log.Content);
        Assert.True(status.IsError, status.Content);
        Assert.Equal("GitStatusRequest: 'GitStatusRequest' has no parameters; it takes no arguments", status.Content);
    }

    [Fact]
    public async Task A_web_tool_refuses_an_undeclared_argument_before_it_reaches_the_network()
    {
        using var http = new HttpClient();
        var fetch = new WebFetchTool(http);
        var search = new WebSearchTool(static () => null);

        var fetched = await CallAsync(fetch, """{"url":"https://example.com/","bogus":1}""");
        var searched = await CallAsync(search, """{"query":"forge","bogus":1}""");
        var fetchNotAnObject = await CallAsync(fetch, "[]");
        var searchNotAnObject = await CallAsync(search, "[]");
        var declared = await CallAsync(search, """{"query":"forge"}""");

        Assert.True(fetched.IsError, fetched.Content);
        Assert.Equal(
            "WebFetchRequest: 'WebFetchRequest' does not have a parameter named 'bogus'\nCorrect structure: WebFetchRequest(string url, int? maxBytes = null)",
            fetched.Content);
        Assert.True(searched.IsError, searched.Content);
        Assert.Equal(
            "WebSearchRequest: 'WebSearchRequest' does not have a parameter named 'bogus'\nCorrect structure: WebSearchRequest(string query, int? limit = null)",
            searched.Content);
        Assert.True(fetchNotAnObject.IsError, fetchNotAnObject.Content);
        Assert.Equal(
            "WebFetchRequest: the arguments are not a JSON object (got an array)\nCorrect structure: WebFetchRequest(string url, int? maxBytes = null)",
            fetchNotAnObject.Content);
        Assert.True(searchNotAnObject.IsError, searchNotAnObject.Content);
        Assert.Equal(
            "WebSearchRequest: the arguments are not a JSON object (got an array)\nCorrect structure: WebSearchRequest(string query, int? limit = null)",
            searchNotAnObject.Content);
        // The declared call passes the argument check and ends on the tool's own answer: no search backend is configured here.
        Assert.Equal($"web_search failed: {WebSearchTool.NotConfiguredMessage}", declared.Content);
    }

    [Fact]
    public async Task A_verification_tool_refuses_an_undeclared_argument()
    {
        var engine = new VerificationEngine();
        var verify = new VerifySpecsTool(engine, static _ => VerificationPolicy.Default);

        var verified = await CallAsync(verify, """{"bogus":1}""");

        Assert.True(verified.IsError, verified.Content);
        Assert.Equal(
            "VerifySpecsRequest: 'VerifySpecsRequest' does not have a parameter named 'bogus'\nCorrect structure: VerifySpecsRequest(string? action = null, IReadOnlyList<string>? rules = null, string? seed = null)",
            verified.Content);
    }

    [Fact]
    public async Task A_verification_tool_refuses_rules_and_seed_on_audit()
    {
        var engine = new VerificationEngine();
        var verify = new VerifySpecsTool(engine, static _ => VerificationPolicy.Default);

        var audited = await CallAsync(verify, """{"action":"audit","rules":["verification-1"]}""");

        Assert.True(audited.IsError, audited.Content);
        Assert.Equal(
            ToolArgumentError.Refusal("verify_specs", "'rules' and 'seed' apply to `verify` only."),
            audited.Content);
    }
}
