using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Verification;
using Forge.Core.Tools.Web;
using Forge.Editor.Languages;
using Forge.IO.Tools;
using Forge.Verification;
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
        Assert.Equal("read: Unknown property 'offest'; allowed properties: path, offset, limit, column.", refused.Content);
        Assert.False(declared.IsError, declared.Content);
        Assert.Equal("line2", declared.Content);
    }

    [Fact]
    public async Task A_code_intelligence_tool_refuses_an_undeclared_argument()
    {
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);
        var outline = CodeIntelligenceTools.Create(pool, static () => ToolOptions.Default)
            .Single(static tool => tool.Definition.Name == CodeToolNames.FileOutline);

        var refused = await CallAsync(outline, """{"path":"a.cs","bogus":1}""");

        Assert.True(refused.IsError, refused.Content);
        Assert.Equal($"{CodeToolNames.FileOutline}: Unknown property 'bogus'; allowed properties: path.", refused.Content);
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
        Assert.Equal("spec_get: Unknown property 'bogus'; allowed properties: id, path, section.", get.Content);
        Assert.True(validate.IsError, validate.Content);
        Assert.Equal("spec_validate: Unknown property 'bogus'; this tool takes no arguments.", validate.Content);
        Assert.True(notAnObject.IsError, notAnObject.Content);
        Assert.Equal("spec_validate arguments must be a JSON object.", notAnObject.Content);
        Assert.False(declared.IsError, declared.Content);
    }

    [Fact]
    public async Task A_git_tool_refuses_an_undeclared_argument()
    {
        var git = new GitTools(new GitCli(), new GitToolSettings());

        var log = await CallAsync(git.Log, """{"bogus":1}""");
        var status = await CallAsync(git.Status, """{"bogus":1}""");

        Assert.True(log.IsError, log.Content);
        Assert.Equal("git_log failed: Unknown property 'bogus'; allowed properties: revision, paths, patch, limit.", log.Content);
        Assert.True(status.IsError, status.Content);
        Assert.Equal("git_status failed: Unknown property 'bogus'; this tool takes no arguments.", status.Content);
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
        Assert.Equal("web_fetch failed: Unknown property 'bogus'; allowed properties: url, maxBytes.", fetched.Content);
        Assert.True(searched.IsError, searched.Content);
        Assert.Equal("web_search failed: Unknown property 'bogus'; allowed properties: query, limit.", searched.Content);
        Assert.True(fetchNotAnObject.IsError, fetchNotAnObject.Content);
        Assert.Equal("web_fetch failed: the arguments must be a JSON object.", fetchNotAnObject.Content);
        Assert.True(searchNotAnObject.IsError, searchNotAnObject.Content);
        Assert.Equal("web_search failed: the arguments must be a JSON object.", searchNotAnObject.Content);
        // The declared call passes the argument check and ends on the tool's own answer: no search backend is configured here.
        Assert.Equal($"web_search failed: {WebSearchTool.NotConfiguredMessage}", declared.Content);
    }

    [Fact]
    public async Task A_verification_tool_refuses_an_undeclared_argument()
    {
        var engine = new VerificationEngine(Path.Combine(root, "verification-state"));
        var verify = new VerifySpecsTool(engine, static _ => VerificationPolicy.Default, Approve);
        var change = new RequestContractChangeTool(engine, Approve);

        var verified = await CallAsync(verify, """{"bogus":1}""");
        var requested = await CallAsync(change, """{"reason":"x","bogus":1}""");

        Assert.True(verified.IsError, verified.Content);
        Assert.Equal("verify_specs: Unknown property 'bogus'; allowed properties: action, rules, seed.", verified.Content);
        Assert.True(requested.IsError, requested.Content);
        Assert.Equal("request_contract_change: Unknown property 'bogus'; allowed properties: reason, rules.", requested.Content);
    }

    private static ValueTask<bool> Approve(string toolName, string argumentsJson, CancellationToken ct) =>
        ValueTask.FromResult(true);
}
