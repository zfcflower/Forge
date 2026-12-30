using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Verification;
using Forge.Core.Agents;
using Forge.Core.Tools;
using Forge.Core.Tools.Web;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.RunCodeHost;
using Forge.IO.Tools;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.Scripting.Tools;
using Forge.ScriptRuntime;
using Forge.Workspace;
using Xunit;
using Sdk = Forge.Plugin.Sdk;
using ToolResult = Forge.Scripting.Tools.ToolResult;

namespace Forge.App.Tests;

/// <summary>
/// The strongly-typed built-in calls a script makes (<c>await Tools.CallAsync(new EditRequest(...))</c>): compiled through
/// the real whitelist and run through the real harness, they must reach the host as the tool's own name and argument names -
/// a wrong argument name would be a call the tool rejects, and an omitted default must not be sent at all.
/// </summary>
public sealed class ScriptBuiltInCallsTests
{
    private sealed class RecordingHost : IHostFacade
    {
        public List<(string Name, string Arguments)> Calls { get; } = [];

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add((name, arguments.GetRawText()));
            }

            return Task.FromResult(new HostToolResult(name + " ok"));
        }
    }

    private sealed class SyncScriptHost : IScriptHostFacade
    {
        private static readonly HostToolResult CachedOk = new("ok");

        public int Calls { get; private set; }

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(CachedOk);
        }

        public ValueTask<HostToolResult> CallToolUtf8Async(string name, ReadOnlyMemory<byte> argumentsUtf8, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(CachedOk);
        }
    }

    private static Sdk.ToolDeclaration Declared(string name) => new(name, name, "{}", Sdk.ToolSideEffect.Write);

    /// <summary>A host that numbers its answers the way the main program numbers calls, so a header can name one.</summary>
    private sealed class NumberedHost : IHostFacade
    {
        private int count;

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref count);
            return Task.FromResult(new HostToolResult("answer " + number, Index: number));
        }
    }

    /// <summary>A host whose answers fail, numbered the way the main program numbers calls.</summary>
    private sealed class FailingNumberedHost : IHostFacade
    {
        private int count;

        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref count);
            return Task.FromResult(new HostToolResult("missing file", IsError: true, Index: number));
        }
    }

    /// <summary>A host whose answer is as long as a tool's own budget allows, so the script-side cut is what shows.</summary>
    private sealed class LongAnswerHost(int length) : IHostFacade
    {
        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct) =>
            Task.FromResult(new HostToolResult(new string('r', length)));
    }

    /// <summary>A host answering four CJK characters: twelve UTF-8 bytes in four UTF-16 chars.</summary>
    private sealed class CjkAnswerHost : IHostFacade
    {
        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct) =>
            Task.FromResult(new HostToolResult("你好世界"));
    }

    /// <summary>
    /// The inner result cap is the same number the file tools cap themselves with. A smaller one cuts a `read` the tool's own
    /// schema promised 32000 UTF-8 bytes for, and the script pays a second request for text it had already asked for.
    /// </summary>
    [Fact]
    public async Task An_inner_answer_is_cut_at_the_same_budget_its_tool_promises()
    {
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            var text = (await Tools.CallExternalAsync("echo", new { })).ValueOrThrow();
            return text.Contains("kept 32000 of 40000 bytes") ? "cut at 32000" : "not cut at 32000";
            """,
            new LongAnswerHost(40_000),
            [Declared("echo")],
            new CodeExecutionOptions());

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\ncut at 32000", result.Content);
    }

    /// <summary>
    /// A byte bound cuts the host's UTF-8 text on a whole character boundary and reports UTF-8 bytes: four three-byte CJK
    /// characters under a ten-byte bound keep three characters and nine bytes, without a replacement character or lone
    /// surrogate.
    /// </summary>
    [Fact]
    public async Task An_inner_result_is_cut_at_a_utf8_scalar_boundary_and_reports_bytes()
    {
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            var text = (await Tools.CallExternalAsync("echo", new { })).ValueOrThrow();
            var head = text.Split('\n')[0];
            var hasSurrogate = false;
            foreach (var c in head)
            {
                if (char.IsSurrogate(c))
                {
                    hasSurrogate = true;
                }
            }
            return $"{head}|{head.Length}|{text.Contains("kept 9 of 12 bytes")}|{text.Contains('\uFFFD')}|{hasSurrogate}";
            """,
            new CjkAnswerHost(),
            [Declared("echo")],
            new CodeExecutionOptions { MaxInnerResultBytes = 10 });

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\n你好世|3|True|False|False", result.Content);
    }

    // tool names are exposed as the read-only property `Tools.Names` (ordinal-sorted, excluding
    // `run_code`), and JSON parsing lives at top level as `ScriptGlobals.ParseJson` / `ParseJson<T>` (usable both at
    // top level and inside lifted script types).
    [Fact]
    public async Task Tools_Names_and_top_level_ParseJson_work_without_await_including_inside_lifted_types()
    {
        var result = await RunAsync(
            """
            record Helper()
            {
                public static int ReadPort(string raw) => ParseJson<Dictionary<string, int>>(raw)["a"];
            }

            var names = string.Join(",", Tools.Names);
            var parsed = ParseJson<Dictionary<string, int>>("{\"a\":1,\"b\":2}");
            var element = ParseJson("{\"c\":3}");
            return names + "|" + parsed["a"] + "|" + parsed["b"] + "|" + element.GetProperty("c").GetInt32() + "|" + Helper.ReadPort("{\"a\":9}");
            """,
            new RecordingHost(),
            [Declared("zeta"), Declared("run_code"), Declared("alpha")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nalpha,zeta|1|2|3|9", result.Content);
    }

    [Fact]
    public async Task Built_in_calls_reach_the_host_with_the_tools_own_argument_names()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var edited = (await Tools.CallAsync(new EditRequest("src/a.cs", "maxAttempts: 3", "maxAttempts: 5"))).ValueOrThrow();
            _ = await Tools.CallAsync(new EditRequest("src/b.cs", "x", "y", replaceAll: true));
            var listed = (await Tools.CallAsync(new ShellRequest("dotnet test", timeoutSeconds: 120))).ValueOrThrow();
            _ = await Tools.CallAsync(new GrepRequest("retryPolicy", path: "src", regex: true, totalBytes: 4000));
            _ = await Tools.CallAsync(new GrepRequest("Retry", "src", "*.cs", true, false, 2));
            _ = await Tools.CallAsync(new ReadRequest("src/a.cs", offset: 3, limit: 40));
            _ = await Tools.CallAsync(new FindRequest("*.cs", "src", 3, 4000));
            _ = await Tools.CallAsync(new ShellRequest("dotnet build", workdir: "src"));
            _ = await Tools.CallAsync(new WebFetchRequest("https://example.com/docs", maxBytes: 5000));
            _ = await Tools.CallAsync(new WebSearchRequest("script tool surface", limit: 7));
            _ = await Tools.CallAsync(new LsRequest("src", 2000));
            return edited + "|" + listed;
            """,
            host,
            [Declared("edit"), Declared("shell"), Declared("grep"), Declared("read"), Declared("find"), Declared("web_fetch"), Declared("web_search"), Declared("ls")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nedit ok|shell ok", result.Content);
        Assert.Equal(
            [
                ("edit", """{"path":"src/a.cs","oldString":"maxAttempts: 3","newString":"maxAttempts: 5"}"""),
                ("edit", """{"path":"src/b.cs","oldString":"x","newString":"y","replaceAll":true}"""),
                ("shell", """{"command":"dotnet test","timeoutSeconds":120}"""),
                ("grep", """{"pattern":"retryPolicy","path":"src","regex":true,"totalBytes":4000}"""),
                // Positions follow the grep schema (pattern, path, glob, regex, caseSensitive, context, ...).
                ("grep", """{"pattern":"Retry","path":"src","glob":"*.cs","regex":true,"caseSensitive":false,"context":2}"""),
                ("read", """{"path":"src/a.cs","offset":3,"limit":40}"""),
                // The appended calls prove the new parameters travel under the tool's own names, and that the optionals
                // the script did not give (shell timeoutSeconds here) are absent from the JSON.
                ("find", """{"glob":"*.cs","path":"src","depth":3,"totalBytes":4000}"""),
                ("shell", """{"command":"dotnet build","workdir":"src"}"""),
                ("web_fetch", """{"url":"https://example.com/docs","maxBytes":5000}"""),
                ("web_search", """{"query":"script tool surface","limit":7}"""),
                ("ls", """{"path":"src","totalBytes":2000}"""),
            ],
            host.Calls);
    }

    // the description names both call verbs and the request-type rule the model derives
    // every built-in from — there is no per-helper method list anymore.
    [Fact]
    public void The_run_code_description_names_the_call_verbs_and_the_request_naming_rule()
    {
        var text = RunCodeDescription.Build(new RunCodeProxyOptions(), new CodeExecutionOptions());

        // Every public ScriptGlobals method the model calls must be visible in the description (Log, ParseJson).
        var methods = typeof(ScriptGlobals)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(static method => !method.IsSpecialName)
            .Select(static method => method.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["Log", "ParseJson"], methods);
        Assert.All(methods, name => Assert.Contains(name, text, StringComparison.Ordinal));

        // Removed helpers and shapes must not linger in the model-facing description.
        Assert.DoesNotContain("await Read(", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Task<string>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TryCall", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Call<T>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("`Tools.Call`", text, StringComparison.Ordinal);
        Assert.DoesNotContain("never throws", text, StringComparison.Ordinal);
        Assert.DoesNotContain("`Shell`", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ValueOr(", text, StringComparison.Ordinal);
        Assert.DoesNotContain("`ValueOr`", text, StringComparison.Ordinal);

        Assert.Contains("Tools.CallAsync", text, StringComparison.Ordinal);
        Assert.Contains("Tools.CallExternalAsync", text, StringComparison.Ordinal);
        Assert.Contains("only cancellation/budget throws", text, StringComparison.Ordinal);
        Assert.Contains("checked at call time", text, StringComparison.Ordinal);
        Assert.Contains("`string[]`, or `List<string>`", text, StringComparison.Ordinal);
        Assert.Contains("Tools.WhenAll", text, StringComparison.Ordinal);
        Assert.Contains("ValueTask<ToolResult>", text, StringComparison.Ordinal);
        // The batch shape: WhenAll takes the ValueTask values the call verbs return, so a list of request objects
        // cannot stand in for it.
        Assert.Contains("Tools.WhenAll(ValueTask<ToolResult>…)", text, StringComparison.Ordinal);
        Assert.Contains(
            "await Tools.WhenAll(Tools.CallAsync(new ReadRequest(\"a.cs\")), Tools.CallAsync(new GrepRequest(\"x\")))",
            text,
            StringComparison.Ordinal);
        Assert.Contains("ValueOrThrow", text, StringComparison.Ordinal);
        Assert.Contains("IsSuccess", text, StringComparison.Ordinal);
        Assert.Contains("Error", text, StringComparison.Ordinal);
        Assert.Contains("ReadRequest", text, StringComparison.Ordinal);
        Assert.Contains("PascalCase(tool) + `Request`", text, StringComparison.Ordinal);
        // Nested request structs are named after tool and field, not derived from the schema's wording.
        Assert.Contains("TodoWriteGroupRequest", text, StringComparison.Ordinal);
        Assert.Contains("TodoWriteItemRequest", text, StringComparison.Ordinal);
        Assert.Contains("SpawnReviewRequest", text, StringComparison.Ordinal);
        Assert.Contains("Tools.CallAsync(new <PascalCase>Request(...))", text, StringComparison.Ordinal);
        Assert.Contains("ReadRequest(\"a.cs\", offset: 1, limit: 50)", text, StringComparison.Ordinal);
        Assert.Contains("(await Tools.CallAsync(...)).ValueOrThrow()", text, StringComparison.Ordinal);
        Assert.Contains("(await Tools.CallExternalAsync(...)).ValueOrThrow()", text, StringComparison.Ordinal);
        Assert.Contains("Tools.CallExternalAsync(\"name\", new { arg = 1 })", text, StringComparison.Ordinal);
        // an MCP or plugin schema may use snake_case, so the description must not promise camelCase -
        // it sends the model to the schema itself, which is the only source that is right for every tool.
        Assert.DoesNotContain("(camelCase)", text, StringComparison.Ordinal);
        Assert.Contains("never assume a casing", text, StringComparison.Ordinal);
        Assert.Contains("Tools.Names", text, StringComparison.Ordinal);
        Assert.Contains("Tools.Describe", text, StringComparison.Ordinal);
        Assert.Contains("ParseJson<T>", text, StringComparison.Ordinal);
        var asyncAt = text.IndexOf("Async API", StringComparison.Ordinal);
        var syncAt = text.IndexOf("Sync helpers", StringComparison.Ordinal);
        Assert.True(asyncAt >= 0 && syncAt > asyncAt, "Async surface must precede Sync helpers.");
    }

    // one vocabulary in the same order, and one naming rule the description relies on:
    // every built-in's request type is PascalCase(tool name) + "Request" and takes the schema's property names verbatim.
    [Fact]
    public async Task Every_typed_request_is_named_and_parameterised_after_its_tools_schema()
    {
        var fileTools = new FileTools();
        using var http = new HttpClient();
        var webFetch = new WebFetchTool(http);
        var webSearch = new WebSearchTool(static () => null);
        var gitCli = new GitCli();
        var git = new GitTools(gitCli, new GitToolSettings(), new NoopCommitScopes());
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default);
        var codeTools = CodeIntelligenceTools.Create(pool, static () => ToolOptions.Default);
        var specTools = new SpecTools();
        var state = TempDirectories.Create("forge-request-parity-");
        try
        {
            var todos = TempDirectories.Todos(state);
            var sessions = TempDirectories.Sessions(state);
            using var coreHost = new AgentHost(new AgentHostOptions
            {
                Providers = static _ => throw new InvalidOperationException("not called here"),
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                Store = sessions,
                Todos = todos,
                Reviews = new NoopReviewChangeSets(),
                SpawnModels = static _ => throw new InvalidOperationException("not called here"),
                AgentReview = static () => true,
            });
            var skill = new SkillTool(static () => null);
            var verification = new VerificationEngine();
            using var reviews = new ReviewStore(Path.Combine(state, "reviews"));
            var models = new ModelsTool(static () => throw new InvalidOperationException("models is not called here"), null);
            var verifySpecs = new VerifySpecsTool(verification, static _ => VerificationPolicy.Default);
            await using var mcpManager = new Forge.Mcp.McpServerManager(new Forge.Mcp.McpConfig([], []));
            var mcpResource = new Forge.Mcp.McpResourceTool(mcpManager);

            IReadOnlyList<ITool> allBuiltIns =
            [
                .. coreHost.AllTools.BuiltIns,
                skill,
                .. fileTools.All,
                fileTools.RepoMap,
                webFetch,
                webSearch,
                .. git.All,
                models,
                verifySpecs,
                mcpResource,
                .. ReviewCommentTools.Create(gitCli, reviews, markStale: null),
                .. codeTools,
                .. specTools.All,
            ];

            var tools = RunCodeToolSurface
                .Snapshot(allBuiltIns)
                .ToDictionary(static entry => entry.Name, StringComparer.Ordinal);
            var requestTypes = typeof(IScriptToolRequest).Assembly
                .GetTypes()
                .Where(static type => type.IsValueType && typeof(IScriptToolRequest).IsAssignableFrom(type))
                .ToDictionary(
                    static type => (string)type.GetProperty(nameof(IScriptToolRequest.ToolName), BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!,
                    StringComparer.Ordinal);

            Assert.Equal(48, tools.Count);
            Assert.Equal(48, requestTypes.Count);

            var gaps = new List<string>();
            foreach (var (name, tool) in tools)
            {
                using var schema = JsonDocument.Parse(tool.SchemaJson);
                var properties = schema.RootElement.GetProperty("properties").EnumerateObject()
                    .Select(static property => property.Name)
                    .ToArray();

                if (!requestTypes.TryGetValue(name, out var requestType))
                {
                    gaps.Add($"{name}: no IScriptToolRequest struct");
                    continue;
                }

                var expectedName = ToPascalCase(name) + "Request";
                if (!string.Equals(requestType.Name, expectedName, StringComparison.Ordinal))
                {
                    gaps.Add($"{name}: type name {requestType.Name} is not {expectedName}");
                }

                var ctor = requestType.GetConstructors(BindingFlags.Public | BindingFlags.Instance).SingleOrDefault();
                string[] ctorParams = ctor is null ? [] : [.. ctor.GetParameters().Select(static parameter => parameter.Name!)];
                if (!ctorParams.SequenceEqual(properties, StringComparer.Ordinal))
                {
                    gaps.Add($"{requestType.Name}: ctor [{string.Join(", ", ctorParams)}] vs schema [{string.Join(", ", properties)}]");
                }
            }

            Assert.True(gaps.Count == 0, string.Join("; ", gaps));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TempDirectories.Delete(state);
        }

        static string ToPascalCase(string snake) =>
            string.Concat(snake.Split('_').Select(static part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    [Fact]
    public async Task Typed_requests_compile_without_generic_args_and_serialize_exact_schema_arguments()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var r1 = await Tools.CallAsync(new ReadRequest("a.cs", offset: 1, limit: 50));
            var r2 = await Tools.CallAsync(new CopyRequest(["a.txt", "b.txt"], "out/"));
            var r3 = await Tools.CallAsync(new DeleteRequest("old.txt", recursive: true));
            var r4 = await Tools.CallAsync(new GitStatusRequest());
            var r5 = await Tools.CallAsync(new FindReferencesRequest("a.cs", 12, "Foo"));
            var r6 = await Tools.CallAsync(new SpecGetRequest(id: "forge-io"));
            var r7 = await Tools.CallAsync(new GitStatusRequest());
            var r8 = await Tools.CallAsync(new SpecValidateRequest());
            var r9 = await Tools.CallAsync(new SpecSearchRequest(query: ["rename session", "session history"], tag: "ui"));
            var r10 = await Tools.CallAsync(new SpecSearchRequest(pattern: "renam\\w", regex: true, ignoreCase: false, limit: 5, offset: 2));
            var r11 = await Tools.CallAsync(new SpecSearchRequest(query: ["", "rename"]));
            var r12 = await Tools.CallAsync(new SpecEditRequest("create", id: "app", path: "src/App/SPEC.md", type: "module-design", title: "App", tags: ["ui"]));
            var r13 = await Tools.CallAsync(new SpecEditRequest("update", id: "app", set: new Dictionary<string, string> { ["title"] = "App" }, addList: new Dictionary<string, IReadOnlyList<string>> { ["tags"] = ["ui"] }));
            return $"{r1.IsSuccess}|{r2.IsSuccess}|{r3.IsSuccess}|{r4.IsSuccess}|{r5.IsSuccess}|{r6.IsSuccess}|{r7.IsSuccess}|{r8.IsSuccess}|{r9.IsSuccess}|{r10.IsSuccess}|{r11.IsSuccess}|{r12.IsSuccess}|{r13.IsSuccess}";
            """,
            host,
            [
                Declared("read"), Declared("copy"), Declared("delete"), Declared("git_status"),
                Declared("find_references"), Declared("spec_get"), Declared("spec_validate"), Declared("spec_search"), Declared("spec_edit"),
            ]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nTrue|True|True|True|True|True|True|True|True|True|True|True|True", result.Content);
        Assert.Equal(
            [
                ("read", """{"path":"a.cs","offset":1,"limit":50}"""),
                ("copy", """{"from":["a.txt","b.txt"],"to":"out/"}"""),
                ("delete", """{"path":"old.txt","recursive":true}"""),
                ("git_status", "{}"),
                ("find_references", """{"path":"a.cs","line":12,"symbol":"Foo"}"""),
                ("spec_get", """{"id":"forge-io"}"""),
                ("git_status", "{}"),
                ("spec_validate", "{}"),
                ("spec_search", """{"query":["rename session","session history"],"tag":"ui"}"""),
                ("spec_search", """{"pattern":"renam\\w","regex":true,"ignoreCase":false,"limit":5,"offset":2}"""),
                // A blank phrasing is dropped by the tool's ranking, not refused, so the request accepts it too.
                ("spec_search", """{"query":["","rename"]}"""),
                ("spec_edit", """{"action":"create","id":"app","path":"src/App/SPEC.md","type":"module-design","title":"App","tags":["ui"]}"""),
                ("spec_edit", """{"action":"update","id":"app","set":{"title":"App"},"addList":{"tags":["ui"]}}"""),
            ],
            host.Calls);
    }

    [Fact]
    public async Task Find_references_request_omits_an_absent_symbol_and_accepts_a_column()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var withSymbol = await Tools.CallAsync(new FindReferencesRequest("a.cs", 3, "Foo"));
            var withColumn = await Tools.CallAsync(new FindReferencesRequest("a.cs", 3, column: 29));
            var blankSymbol = await Tools.CallAsync(new FindReferencesRequest("a.cs", 3, "  ", 29));
            return $"{withSymbol.IsSuccess}|{withColumn.IsSuccess}|{blankSymbol.IsSuccess}";
            """,
            host,
            [Declared("find_references")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nTrue|True|True", result.Content);
        Assert.Equal(
            [
                ("find_references", """{"path":"a.cs","line":3,"symbol":"Foo"}"""),
                ("find_references", """{"path":"a.cs","line":3,"column":29}"""),
                ("find_references", """{"path":"a.cs","line":3,"column":29}"""),
            ],
            host.Calls);
    }

    [Fact]
    public async Task Git_models_verification_and_review_requests_serialize_their_schema_arguments()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var r1 = await Tools.CallAsync(new GitBranchRequest("create", name: "feat/x", startPoint: "HEAD"));
            var r2 = await Tools.CallAsync(new GitBranchRequest("delete", name: "old", force: true));
            var r3 = await Tools.CallAsync(new GitSyncRequest("push", remote: "origin", setUpstream: false, forceWithLease: true));
            var r4 = await Tools.CallAsync(new GitSyncRequest("pull"));
            var r5 = await Tools.CallAsync(new ModelsRequest(provider: "deepseek"));
            var r6 = await Tools.CallAsync(new VerifySpecsRequest(action: "audit", rules: ["verification-4", "verification-7"]));
            var r8 = await Tools.CallAsync(new ReviewCommentsRequest(all: true));
            var r9 = await Tools.CallAsync(new ReviewCommentResolveRequest(283, "push_back", note: "not a defect"));
            var r10 = await Tools.CallAsync(new McpResourceRequest("list"));
            var r11 = await Tools.CallAsync(new McpResourceRequest("read", server: "docs", uri: "file:///a.md"));
            return $"{r1.IsSuccess}|{r2.IsSuccess}|{r3.IsSuccess}|{r4.IsSuccess}|{r5.IsSuccess}|{r6.IsSuccess}|{r8.IsSuccess}|{r9.IsSuccess}|{r10.IsSuccess}|{r11.IsSuccess}";
            """,
            host,
            [
                Declared("git_branch"), Declared("git_sync"), Declared("models"), Declared("verify_specs"),
                Declared("review_comments"), Declared("review_comment_resolve"), Declared("mcp_resource"),
            ]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nTrue|True|True|True|True|True|True|True|True|True", result.Content);
        Assert.Equal(
            [
                ("git_branch", """{"operation":"create","name":"feat/x","startPoint":"HEAD"}"""),
                ("git_branch", """{"operation":"delete","name":"old","force":true}"""),
                ("git_sync", """{"operation":"push","remote":"origin","setUpstream":false,"forceWithLease":true}"""),
                // `setUpstream` is left out when not given: the tool decides its default from the branch's upstream state.
                ("git_sync", """{"operation":"pull"}"""),
                ("models", """{"provider":"deepseek"}"""),
                ("verify_specs", """{"action":"audit","rules":["verification-4","verification-7"]}"""),
                ("review_comments", """{"all":true}"""),
                ("review_comment_resolve", """{"commentId":283,"verdict":"push_back","note":"not a defect"}"""),
                ("mcp_resource", """{"action":"list"}"""),
                ("mcp_resource", """{"action":"read","server":"docs","uri":"file:///a.md"}"""),
            ],
            host.Calls);
    }

    [Fact]
    public async Task Todo_requests_serialize_and_validate_locally_without_calling_the_host()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var r1 = await Tools.CallAsync(new TodoListRequest(status: "pending", offset: 0));
            var r2 = await Tools.CallAsync(new TodoAddRequest("Fix redirect", group: "Auth", after: "t_1", note: "check cookie"));
            var r3 = await Tools.CallAsync(new TodoPromoteRequest("t_2", title: "Login"));
            var r4 = await Tools.CallAsync(new TodoRemoveRequest("t_3"));
            var bad1 = await Tools.CallAsync(new TodoListRequest(status: "bogus"));
            var bad2 = await Tools.CallAsync(new TodoListRequest(offset: -1));
            var bad3 = await Tools.CallAsync(new TodoAddRequest("  "));
            var bad4 = await Tools.CallAsync(new TodoPromoteRequest(""));
            var bad5 = await Tools.CallAsync(new TodoRemoveRequest("  "));
            return string.Join("\n",
                $"{r1.IsSuccess}|{r2.IsSuccess}|{r3.IsSuccess}|{r4.IsSuccess}",
                $"{bad1.IsSuccess}|{bad1.Error}",
                $"{bad2.IsSuccess}|{bad2.Error}",
                $"{bad3.IsSuccess}|{bad3.Error}",
                $"{bad4.IsSuccess}|{bad4.Error}",
                $"{bad5.IsSuccess}|{bad5.Error}");
            """,
            host,
            [Declared("todo_list"), Declared("todo_add"), Declared("todo_promote"), Declared("todo_remove")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            [
                ("todo_list", """{"status":"pending","offset":0}"""),
                ("todo_add", """{"title":"Fix redirect","group":"Auth","after":"t_1","note":"check cookie"}"""),
                ("todo_promote", """{"id":"t_2","title":"Login"}"""),
                ("todo_remove", """{"id":"t_3"}"""),
            ],
            host.Calls);
        Assert.Equal(
            string.Join(
                "\n",
                "[--- result ---]",
                "True|True|True|True",
                Refused("todo_list", "todo_list 'status' must be one of pending, in_progress or done."),
                Refused("todo_list", "Use a nonnegative integer offset."),
                Refused("todo_add", "todo_add requires a non-empty 'title'."),
                Refused("todo_promote", "todo_promote requires the 'id' string."),
                Refused("todo_remove", "todo_remove requires the 'id' string.")),
            result.Content);
    }

    [Fact]
    public async Task Git_models_verification_and_review_requests_validate_locally_without_calling_the_host()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var a = await Tools.CallAsync(new GitBranchRequest("bogus"));
            var b = await Tools.CallAsync(new GitBranchRequest("create"));
            var c = await Tools.CallAsync(new GitBranchRequest("set_upstream", name: "feat/x"));
            var d = await Tools.CallAsync(new GitSyncRequest("bogus"));
            var e = await Tools.CallAsync(new VerifySpecsRequest(action: "bogus"));
            var f = await Tools.CallAsync(new VerifySpecsRequest(rules: ["ok", " "]));
            var h = await Tools.CallAsync(new ReviewCommentResolveRequest(0, "apply"));
            var i = await Tools.CallAsync(new ReviewCommentResolveRequest(7, "bogus"));
            var j = await Tools.CallAsync(new ReviewCommentResolveRequest(7, "push_back"));
            var k = await Tools.CallAsync(new McpResourceRequest("bogus"));
            var l = await Tools.CallAsync(new McpResourceRequest("read", uri: "file:///a.md"));
            var m = await Tools.CallAsync(new McpResourceRequest("read", server: "docs"));
            var o = await Tools.CallAsync(new SpecEditRequest("delete", id: "app", tags: ["x"]));
            return string.Join("\n", new[] { a, b, c, d, e, f, h, i, j, k, l, m, o }.Select(r => r.IsSuccess + "|" + r.Error));
            """,
            host,
            [
                Declared("git_branch"), Declared("git_sync"), Declared("verify_specs"),
                Declared("review_comment_resolve"), Declared("mcp_resource"), Declared("spec_edit"),
            ]);

        Assert.False(result.IsError, result.Content);
        Assert.Empty(host.Calls);
        Assert.Equal(
            string.Join(
                "\n",
                "[--- result ---]",
                Refused("git_branch", "Unknown operation 'bogus'; use create, switch, set_upstream or delete."),
                Refused("git_branch", "'name' must be a non-empty string."),
                Refused("git_branch", "'upstream' must be a non-empty string."),
                Refused("git_sync", "Unknown operation 'bogus'; use pull, push, rebase, merge, continue or abort."),
                Refused("verify_specs", "verify_specs: 'action' must be verify or audit."),
                Refused("verify_specs", "verify_specs: 'rules' must contain non-empty strings."),
                Refused(
                    "review_comment_resolve",
                    "'commentId' must be a positive integer (the number in [rc/N] from a review comment message, [#N] from a review report, or the id from review_comments)."),
                Refused("review_comment_resolve", "Unknown verdict 'bogus'; use apply, push_back or clarify."),
                Refused(
                    "review_comment_resolve",
                    "push_back needs 'note': explain in clear, concise plain words why the comment is wrong or out of scope — the user reads it and decides."),
                Refused("mcp_resource", "mcp_resource: 'action' must be 'list' or 'read'."),
                Refused("mcp_resource", "mcp_resource: 'server' is required when action is 'read'."),
                Refused("mcp_resource", "mcp_resource: 'uri' is required when action is 'read'."),
                Refused("spec_edit", "spec_edit: 'tags' applies to `create` only.")),
            result.Content);
    }

    [Fact]
    public async Task Typed_request_validation_and_undeclared_tool_fail_without_calling_host()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var badOffset = await Tools.CallAsync(new ReadRequest("a.cs", offset: 0));
            var badLimit = await Tools.CallAsync(new ReadRequest("a.cs", limit: 0));
            var badUrl = await Tools.CallAsync(new WebFetchRequest("ftp://invalid"));
            var badSpec = await Tools.CallAsync(new SpecGetRequest(id: "a", path: "b"));
            var badReferences = await Tools.CallAsync(new FindReferencesRequest("a.cs", 0, "X"));
            var bareReferences = await Tools.CallAsync(new FindReferencesRequest("a.cs", 3));
            var searchNeither = await Tools.CallAsync(new SpecSearchRequest());
            var searchBoth = await Tools.CallAsync(new SpecSearchRequest(query: "a", pattern: "b"));
            var searchRegexOnQuery = await Tools.CallAsync(new SpecSearchRequest(query: "a", regex: true));
            var searchBlankQuery = await Tools.CallAsync(new SpecSearchRequest(query: ["  ", ""]));
            var missing = await Tools.CallAsync(new ReadRequest("a.cs"));
            return string.Join('\n',
                badOffset.IsSuccess + "|" + badOffset.Error,
                badLimit.IsSuccess + "|" + badLimit.Error,
                badUrl.IsSuccess + "|" + badUrl.Error,
                badSpec.IsSuccess + "|" + badSpec.Error,
                badReferences.IsSuccess + "|" + badReferences.Error,
                bareReferences.IsSuccess + "|" + bareReferences.Error,
                searchNeither.IsSuccess + "|" + searchNeither.Error,
                searchBoth.IsSuccess + "|" + searchBoth.Error,
                searchRegexOnQuery.IsSuccess + "|" + searchRegexOnQuery.Error,
                searchBlankQuery.IsSuccess + "|" + searchBlankQuery.Error,
                missing.IsSuccess + "|" + missing.Error);
            """,
            host,
            [Declared("echo")]);

        Assert.False(result.IsError, result.Content);
        Assert.Empty(host.Calls);
        Assert.Contains("False|ReadRequest: 'offset' must be at least 1", result.Content, StringComparison.Ordinal);
        Assert.Contains("False|ReadRequest: 'limit' must be at least 1", result.Content, StringComparison.Ordinal);
        Assert.Contains("False|WebFetchRequest: 'url' must be an absolute http or https URL", result.Content, StringComparison.Ordinal);
        Assert.Contains("False|SpecGetRequest: spec_get needs exactly one of 'id' or 'path'", result.Content, StringComparison.Ordinal);
        Assert.Contains("False|FindReferencesRequest: 'line' must be at least 1", result.Content, StringComparison.Ordinal);
        Assert.Contains(
            "False|FindReferencesRequest: either 'symbol' or 'column' is required",
            result.Content,
            StringComparison.Ordinal);
        Assert.Contains(
            "False|SpecSearchRequest: spec_search needs exactly one of 'query' or 'pattern'",
            result.Content,
            StringComparison.Ordinal);
        Assert.Contains(
            "False|SpecSearchRequest: 'regex', 'ignoreCase' and 'offset' apply to 'pattern', not to 'query'",
            result.Content,
            StringComparison.Ordinal);
        Assert.Contains("False|SpecSearchRequest: 'query' must not be empty", result.Content, StringComparison.Ordinal);
        Assert.Contains("False|Tool 'read' is not available to this agent. Available here: echo.", result.Content, StringComparison.Ordinal);
    }

    /// <summary>
    /// One failed script call as the script prints it: the call's own success flag, then the argument error the shared
    /// builder composes for <paramref name="tool"/> — its request type over <paramref name="sentence"/>, then the structure.
    /// </summary>
    private static string Refused(string tool, string sentence) => "False|" + ToolArgumentError.Refusal(tool, sentence);

    [Fact]
    public async Task Tools_WhenAll_and_dynamic_CallExternalAsync_preserve_surviving_results_on_partial_failure()
    {
        var result = await RunAsync(
            """
            var batch = await Tools.WhenAll(
                Tools.CallAsync(new ReadRequest("ok.cs")),
                Tools.CallAsync(new ReadRequest("fail.cs")),
                Tools.CallExternalAsync("unknown_dyn", new { x = 1 }));
            return $"{batch[0].IsSuccess}:{batch[0].Value}|{batch[1].IsSuccess}:{batch[1].Error}|{batch[2].IsSuccess}:{batch[2].Error!.StartsWith("Unknown tool 'unknown_dyn'")}";
            """,
            new PartialFailHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nTrue:read ok|False:file missing|False:True", result.Content);
    }

    // both WhenAll overloads take the ValueTask<ToolResult> either call verb leaves behind, for
    // positional arguments and for a LINQ projection alike.
    [Fact]
    public async Task Tools_WhenAll_accepts_typed_calls_by_value_and_by_enumeration()
    {
        var result = await RunAsync(
            """
            var paths = new[] { "a.cs", "b.cs" };
            var byParams = await Tools.WhenAll(Tools.CallAsync(new ReadRequest("a.cs")), Tools.CallAsync(new ReadRequest("b.cs")));
            var byEnumerable = await Tools.WhenAll(paths.Select(p => Tools.CallAsync(new ReadRequest(p))));
            return $"{byParams[0].ValueOrThrow()}|{byParams[1].ValueOrThrow()}|{byParams.Count}|{byEnumerable.Count}";
            """,
            new PartialFailHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nread ok|read ok|2|2", result.Content);
    }

    private sealed class PartialFailHost : IHostFacade
    {
        public Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var path = arguments.TryGetProperty("path", out var p) ? p.GetString() : null;
            return path == "fail.cs"
                ? Task.FromResult(new HostToolResult("file missing", IsError: true))
                : Task.FromResult(new HostToolResult(name + " ok"));
        }
    }

    [Fact]
    public async Task Typed_call_validation_and_sync_fast_path_allocate_zero_bytes_after_warmup()
    {
        var host = new SyncScriptHost();
        var result = await ScriptHarness.RunAsync(
            static (globals, ct) =>
            {
                static ToolResult SyncResult(ValueTask<ToolResult> task) =>
                    task.IsCompleted ? task.Result : throw new InvalidOperationException("Expected synchronous completion.");

                var tools = globals.Tools;
                _ = SyncResult(tools.CallAsync(new ReadRequest("", offset: 0), ct));
                _ = SyncResult(tools.CallAsync(new ReadRequest("a.cs", offset: 0), ct));
                _ = SyncResult(tools.CallAsync(new ReadRequest("a.cs", offset: 1, limit: 50), ct));
                _ = SyncResult(tools.CallAsync(new GitStatusRequest(), ct));

                var beforeValidation = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 100; i++)
                {
                    var r1 = SyncResult(tools.CallAsync(new ReadRequest("", offset: 0), ct));
                    var r2 = SyncResult(tools.CallAsync(new ReadRequest("a.cs", offset: 0), ct));
                    if (r1.IsSuccess || r2.IsSuccess)
                    {
                        throw new InvalidOperationException("Expected validation failure.");
                    }
                }
                var validationBytes = GC.GetAllocatedBytesForCurrentThread() - beforeValidation;

                var beforeSync = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 100; i++)
                {
                    var r1 = SyncResult(tools.CallAsync(new ReadRequest("a.cs", offset: 1, limit: 50), ct));
                    var r2 = SyncResult(tools.CallAsync(new GitStatusRequest(), ct));
                    if (!r1.IsSuccess || !r2.IsSuccess)
                    {
                        throw new InvalidOperationException("Expected sync success.");
                    }
                }
                var syncBytes = GC.GetAllocatedBytesForCurrentThread() - beforeSync;
                return Task.FromResult<object?>($"{validationBytes}|{syncBytes}");
            },
            host,
            new ScriptRunSettings(
                [Declared("read"), Declared("git_status")],
                new CodeExecutionOptions(),
                30_000),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\n0|0", result.Content);
        Assert.Equal(202, host.Calls);
    }

    [Fact]
    public async Task Log_of_typed_call_result_names_its_numbered_call()
    {
        var result = await RunAsync(
            """
            var r = await Tools.CallAsync(new ReadRequest("src/a.cs"));
            Log(r);
            return "ok";
            """,
            new NumberedHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\nok\n\n[--- log 1 · call #1: read src/a.cs ---]\nanswer 1", result.Content);
    }

    // a failed result names its numbered call too (the CallNumber path, not the value text),
    // and the boxed Log overload prints the same block as Log(in ToolResult).
    [Fact]
    public async Task Log_of_a_failed_result_names_its_call_and_matches_the_boxed_path()
    {
        var result = await RunAsync(
            """
            var r = await Tools.CallAsync(new ReadRequest("src/a.cs"));
            object boxed = r;
            Log(r);
            Log(boxed);
            return "ok";
            """,
            new FailingNumberedHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n"
            + "[--- log 1 · call #1: read src/a.cs ---]\nError: missing file\n\n"
            + "[--- log 2 · call #1: read src/a.cs ---]\nError: missing file",
            result.Content);
    }

    // a default ToolResult is still a complete failure line, and an explicit ToolResult in a
    // script binds to the script-facing type despite Forge.Plugin.Sdk carrying a type of the same name.
    [Fact]
    public async Task Default_ToolResult_and_explicit_tool_result_type_work_in_a_script()
    {
        var result = await RunAsync(
            """
            ToolResult empty = default;
            string thrown;
            try
            {
                empty.ValueOrThrow();
                thrown = "no throw";
            }
            catch (ToolCallException ex)
            {
                thrown = ex.ToolName + "|" + ex.Message;
            }

            ToolResult ok = await Tools.CallAsync(new ReadRequest("a.cs"));
            return string.Join('\n',
                $"{empty.IsSuccess}|{empty.Value}|{empty.Error}|{empty.Value ?? "fallback"}",
                empty.ToString(),
                thrown,
                $"{ok.IsSuccess}|{ok.Value}|{ok.Error ?? "none"}");
            """,
            new RecordingHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\n"
            + "False||Tool call failed.|fallback\n"
            + "Error: Tool call failed.\n"
            + "|Tool call failed.\n"
            + "True|read ok|none",
            result.Content);
    }

    // a model that reached for a harness tool inside a script was using the tool it wanted in the
    // wrong place, not making a typo, and the bare "Unknown tool" cost a real session six turns. Both refusal sites - CallExternalAsync
    // and Describe - have to name that, so the script re-sent for the right reason is one the model already knows.
    [Fact]
    public async Task Newly_scriptable_direct_tools_serialize_and_validate_locally_without_calling_the_host()
    {
        var host = new RecordingHost();
        var result = await RunAsync(
            """
            var ok = new[]
            {
                await Tools.CallAsync(new TodoUpdateRequest("t_1", status: "done", title: "Done", note: "", summary: "s", verification: "v", commitSubject: "fix: x")),
                await Tools.CallAsync(new TodoWriteRequest([new TodoWriteGroupRequest("G", [new TodoWriteItemRequest("S", status: "pending", note: "n")])])),
                await Tools.CallAsync(new TodoPlanSummaryRequest("")),
                await Tools.CallAsync(new GitDiffRequest(@base: "main", paths: ["src/A.cs"], statOnly: true)),
                await Tools.CallAsync(new GitCommitRequest("feat: add x", body: "why")),
                await Tools.CallAsync(new SessionReadRequest(sessionID: "s1", messageID: "m1", direction: "before", limit: 10, full: true)),
                await Tools.CallAsync(new SessionSearchRequest(query: "foo", scope: "all", sessionID: "s1", directory: "src", subagents: true, limit: 5, offset: 0)),
                await Tools.CallAsync(new SkillRequest("todos")),
                await Tools.CallAsync(new SpawnAgentRequest("Reviewer", "check", model: "m", provider: "p", thinking: "high", review: new SpawnReviewRequest(@base: "main", to: "HEAD", paths: ["src/A.cs"], focus: "bugs"))),
                await Tools.CallAsync(new SpawnAgentRequest("Reviewer", "check commit", review: new SpawnReviewRequest(commit: "abc1234"))),
                await Tools.CallAsync(new SpawnAgentRequest("Reviewer", "check worktree", review: new SpawnReviewRequest(uncommitted: true))),
                await Tools.CallAsync(new SpawnAgentRequest("Reviewer", "check steps", review: new SpawnReviewRequest(steps: ["s1", "s2"]))),
                await Tools.CallAsync(new SpawnAgentRequest("Reviewer", "check step", review: new SpawnReviewRequest(stepId: "t_1"))),
                await Tools.CallAsync(new SubagentRequest("list")),
                await Tools.CallAsync(new MessageSessionRequest("main-2", "hello")),
                await Tools.CallAsync(new CancelRequest([" job-1 "])),
            };
            var bad = new[]
            {
                await Tools.CallAsync(new TodoUpdateRequest("", status: "bogus")),
                await Tools.CallAsync(new TodoUpdateRequest("t_1", status: "bogus")),
                await Tools.CallAsync(new TodoWriteRequest([new TodoWriteGroupRequest("", [])])),
                await Tools.CallAsync(new TodoWriteRequest([new TodoWriteGroupRequest("G", [new TodoWriteItemRequest("S", status: "bad")])])),
                await Tools.CallAsync(new GitCommitRequest("  ")),
                await Tools.CallAsync(new SessionReadRequest(direction: "sideways")),
                await Tools.CallAsync(new SessionSearchRequest(scope: "global")),
                await Tools.CallAsync(new SkillRequest("")),
                await Tools.CallAsync(new SpawnAgentRequest("Scout", "q", resumeId: "r1", fresh: true)),
                await Tools.CallAsync(new SubagentRequest("steer", agentId: "a1")),
                await Tools.CallAsync(new MessageSessionRequest("s2", " ")),
                await Tools.CallAsync(new CancelRequest([" "])),
            };
            return string.Join("|", ok.Select(static r => r.IsSuccess)) + "\n" + string.Join("|", bad.Select(static r => r.IsSuccess));
            """,
            host,
            [
                Declared("todo_update"), Declared("todo_write"), Declared("todo_plan_summary"),
                Declared("git_diff"), Declared("git_commit"), Declared("session_read"), Declared("session_search"),
                Declared("skill"), Declared("spawn_agent"), Declared("subagent"), Declared("message_session"), Declared("cancel"),
            ]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nTrue|True|True|True|True|True|True|True|True|True|True|True|True|True|True|True\nFalse|False|False|False|False|False|False|False|False|False|False|False",
            result.Content);
        Assert.Equal(
            [
                ("todo_update", """{"id":"t_1","status":"done","title":"Done","note":"","summary":"s","verification":"v","commitSubject":"fix: x"}"""),
                ("todo_write", """{"groups":[{"title":"G","todos":[{"title":"S","status":"pending","note":"n"}]}]}"""),
                ("todo_plan_summary", """{"summary":""}"""),
                ("git_diff", """{"base":"main","paths":["src/A.cs"],"statOnly":true}"""),
                ("git_commit", """{"subject":"feat: add x","body":"why"}"""),
                ("session_read", """{"sessionID":"s1","messageID":"m1","direction":"before","limit":10,"full":true}"""),
                ("session_search", """{"query":"foo","scope":"all","sessionID":"s1","directory":"src","subagents":true,"limit":5,"offset":0}"""),
                ("skill", """{"name":"todos"}"""),
                ("spawn_agent", """{"kind":"Reviewer","task":"check","model":"m","provider":"p","thinking":"high","review":{"base":"main","to":"HEAD","paths":["src/A.cs"],"focus":"bugs"}}"""),
                ("spawn_agent", """{"kind":"Reviewer","task":"check commit","review":{"commit":"abc1234"}}"""),
                ("spawn_agent", """{"kind":"Reviewer","task":"check worktree","review":{"uncommitted":true}}"""),
                ("spawn_agent", """{"kind":"Reviewer","task":"check steps","review":{"steps":["s1","s2"]}}"""),
                ("spawn_agent", """{"kind":"Reviewer","task":"check step","review":{"stepId":"t_1"}}"""),
                ("subagent", """{"action":"list"}"""),
                ("message_session", """{"target":"main-2","message":"hello"}"""),
                ("cancel", """{"ids":["job-1"]}"""),
            ],
            host.Calls);
    }

    private sealed class NoopReviewChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Failed("not used"));
    }

    private sealed class NoopCommitScopes : ISessionCommitScopeSource
    {
        public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(SessionCommitScope.None("not used"));
    }

    [Fact]
    public async Task An_undeclared_name_says_the_harness_tools_are_called_directly()
    {
        var result = await RunAsync(
            """
            var refused = await Tools.CallExternalAsync("ask_user_question", new { });
            var called = refused.IsSuccess ? "no refusal" : refused.Error!;

            string described;
            try
            {
                Tools.Describe("extension");
                described = "no refusal";
            }
            catch (ToolCallException refusal)
            {
                described = refusal.Message;
            }

            return called + "\n---\n" + described;
            """,
            new RecordingHost(),
            [Declared("echo")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\n"
            + "Unknown tool 'ask_user_question'. Scripts cannot call `run_code`, `ask_user_question`, `mcp_tool_search`, or `extension` — call them directly instead. Available here: echo.\n"
            + "---\n"
            + "Unknown tool 'extension'. Scripts cannot call `run_code`, `ask_user_question`, `mcp_tool_search`, or `extension` — call them directly instead. Available here: echo.",
            result.Content);
    }

    [Fact]
    public async Task Calling_or_describing_unheld_built_in_tool_states_availability_instead_of_harness_refusal()
    {
        var result = await RunAsync(
            """
            var called = (await Tools.CallAsync(new ShellRequest("echo hi"))).Error ?? "ok";
            string described;
            try
            {
                Tools.Describe("shell");
                described = "no refusal";
            }
            catch (ToolCallException refusal)
            {
                described = refusal.Message;
            }

            return called + "\n---\n" + described;
            """,
            new RecordingHost(),
            [Declared("echo")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\n"
            + "Tool 'shell' is not available to this agent. Available here: echo.\n"
            + "---\n"
            + "Tool 'shell' is not available to this agent. Available here: echo.",
            result.Content);
    }

    /// <summary>
    /// A script's log is part of its result and is bounded only by the result's own transport bound: a log cut far below it
    /// is text the model can never read back, so it re-runs the same search in smaller pieces - one wasted request per cut.
    /// </summary>
    [Fact]
    public async Task A_long_log_reaches_the_result_whole()
    {
        var result = await RunAsync(
            """
            Log(new string('a', 30_000));
            Log("tail");
            return "done";
            """,
            new RecordingHost(),
            []);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\ndone\n\n[--- log 1 · expression: new string('a', 30_000) ---]\n" + new string('a', 30_000)
            + "\n\n[--- log 2 · expression: \"tail\" ---]\ntail",
            result.Content);
    }

    /// <summary>
    /// One bound for the value and the log together. They used to get one each, twice the transport bound, and the proxy's
    /// guard then cut the log off the tail - so the reader lost both the answer and what the script said about it.
    /// </summary>
    [Fact]
    public async Task A_value_and_a_log_share_one_transport_bound()
    {
        // The budget has to leave room for both log headers (each one now carries a label) plus the truncation note, or the
        // log alone fills the bound and the case being pinned - the value giving way - never happens.
        var options = new CodeExecutionOptions { MaxResultBytes = 260 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Log("first line");
            Log("tail");
            return new string('v', 5_000);
            """,
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        var byteCount = OutputText.ByteCount(result.Content);
        Assert.True(byteCount <= options.MaxResultBytes, byteCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("result truncated", result.Content, StringComparison.Ordinal);
        Assert.StartsWith("[--- result ---]\n", result.Content, StringComparison.Ordinal);
        Assert.EndsWith(
            "\n[--- log 1 · expression: \"first line\" ---]\nfirst line\n\n[--- log 2 · expression: \"tail\" ---]\ntail",
            result.Content,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_result_alone_is_bounded_including_its_truncation_note()
    {
        var options = new CodeExecutionOptions { MaxResultBytes = 260 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            "return new string('v', 5_000);",
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= options.MaxResultBytes, OutputText.ByteCount(result.Content).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.StartsWith("[--- result ---]\n", result.Content, StringComparison.Ordinal);
        Assert.Contains("result truncated", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_log_alone_is_bounded_including_its_truncation_note()
    {
        var options = new CodeExecutionOptions { MaxResultBytes = 260 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Log(new string('l', 5_000));
            return (object?)null;
            """,
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= options.MaxResultBytes, OutputText.ByteCount(result.Content).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.StartsWith("[--- log 1 ", result.Content, StringComparison.Ordinal);
        Assert.Contains("log truncated", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_small_result_beside_a_log_is_kept_whole()
    {
        var options = new CodeExecutionOptions { MaxResultBytes = 260 };
        var value = new string('v', 100);
        var log = new string('l', 60);
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Log(new string('l', 60));
            return new string('v', 100);
            """,
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= options.MaxResultBytes);
        Assert.Contains(value, result.Content, StringComparison.Ordinal);
        Assert.Contains(log, result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("truncated", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tiny_transport_cap_still_bounds_the_whole_result()
    {
        var options = new CodeExecutionOptions { MaxResultBytes = 60 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            "return new string('x', 1_000);",
            new RecordingHost(),
            [],
            options);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= options.MaxResultBytes, OutputText.ByteCount(result.Content).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotEmpty(result.Content);
    }

    /// <summary>
    /// A logged tool result names the call that returned it - the same number the run's call ledger prints - so two similar
    /// results stay apart; a value that is no longer that exact text (or was never a tool result) falls back to the argument as
    /// the script wrote it, which is the only other fact there is.
    /// </summary>
    [Fact]
    public async Task A_logged_tool_result_names_its_call_and_anything_else_names_the_expression()
    {
        var result = await RunAsync(
            """
            var first = await Tools.CallExternalAsync("read", new { path = "src/a.cs" });
            Log(first);
            var second = (await Tools.CallExternalAsync("read", new { path = "src/b.cs" })).ValueOrThrow();
            Log(second + "!");
            Log("step done");
            return "ok";
            """,
            new NumberedHost(),
            [Declared("read")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n"
            + "[--- log 1 · call #1: read src/a.cs ---]\nanswer 1\n\n"
            + "[--- log 2 · expression: second + \"!\" ---]\nanswer 2!\n\n"
            + "[--- log 3 · expression: \"step done\" ---]\nstep done",
            result.Content);
    }

    /// <summary>
    /// A header stays one line whatever the argument looked like in the source: newlines and runs of spaces fold to one space
    /// and a long expression is cut, because a header names a block and must not become a second copy of the script.
    /// </summary>
    [Fact]
    public async Task A_block_header_folds_and_cuts_the_expression_it_names()
    {
        var folded = await RunAsync(
            """
            Log("first" +
                "second");
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(folded.IsError, folded.Content);
        Assert.Equal("[--- result ---]\nok\n\n[--- log 1 · expression: \"first\" + \"second\" ---]\nfirstsecond", folded.Content);

        var literal = new string('a', 130);
        var cut = await RunAsync("Log(\"" + literal + "\");\nreturn \"ok\";", new RecordingHost(), []);

        Assert.False(cut.IsError, cut.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: \"" + new string('a', 119) + "… ---]\n" + literal,
            cut.Content);
    }

    /// <summary>
    /// A runtime error names the frames the script wrote. The wrapper's own entry frame carries <c>script.csx</c> only because
    /// the body is line-mapped into it, and its fixed line number is a line no script has.
    /// </summary>
    [Fact]
    public async Task A_runtime_error_drops_the_wrapper_frame_and_names_the_script_line()
    {
        var result = await RunAsync(
            """
            throw new InvalidOperationException("boom");
            """,
            new RecordingHost(),
            []);

        Assert.True(result.IsError);
        Assert.Contains("script.csx:line 1", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("ForgeScriptEntry.Run(", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trailing_statement_expression_compiles_with_replaced_syntax_tree_after_warmup()
    {
        var compiler = new ScriptCodeCompiler();
        await compiler.WarmUpAsync(CancellationToken.None);

        var host = new RecordingHost();
        var valueResult = await RunWithCompilerAsync(
            compiler,
            """await Tools.CallExternalAsync("echo", new { x = 7 });""",
            host,
            [Declared("echo")]);
        Assert.False(valueResult.IsError, valueResult.Content);
        Assert.Equal("[--- result ---]\necho ok", valueResult.Content);
        Assert.Equal([("echo", """{"x":7}""")], host.Calls);

        var voidResult = await RunWithCompilerAsync(
            compiler,
            """Log("side-effect");""",
            host,
            []);
        Assert.False(voidResult.IsError, voidResult.Content);
        // No `return` means no answer at all: the head and a `null` line under it read as an answer the script gave.
        Assert.Equal("[--- log 1 · expression: \"side-effect\" ---]\nside-effect", voidResult.Content);
    }

    [Fact]
    public async Task Tools_CallExternalAsync_with_JsonElement_survives_disposing_its_JsonDocument_while_queued_on_concurrency_limit()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new GatedHost(firstEntered, releaseFirst);

        var options = new CodeExecutionOptions { MaxConcurrentToolCalls = 1 };
        var result = await RunWithOptionsAsync(
            new ScriptCodeCompiler(),
            """
            Task<ToolResult> CallFromTransientDoc(string tag)
            {
                using var doc = System.Text.Json.JsonDocument.Parse("{\"tag\":\"" + tag + "\"}");
                return Tools.CallExternalAsync("echo", doc.RootElement).AsTask();
            }

            var first = CallFromTransientDoc("first");
            var second = CallFromTransientDoc("queued");
            var answers = await Task.WhenAll(first, second);
            return answers[0].ValueOrThrow() + "|" + answers[1].ValueOrThrow();
            """,
            host,
            [Declared("echo")],
            options,
            onAfterStart: async () =>
            {
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseFirst.SetResult();
            });

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\n{\"tag\":\"first\"}|{\"tag\":\"queued\"}", result.Content);
    }

    private sealed class GatedHost(TaskCompletionSource firstEntered, TaskCompletionSource releaseFirst) : IHostFacade
    {
        private int count;

        public async Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            var raw = arguments.GetRawText();
            if (Interlocked.Increment(ref count) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }

            return new HostToolResult(raw);
        }
    }

    /// <summary>
    /// A logged sequence is read only up to the item cap, and an iterator that never ends still answers: the serializer has no
    /// item limit of its own, so without the cap <c>Log(Ticks())</c> would enumerate until the run's budget killed it, and a
    /// long projection would be materialized to be then cut to the log's character bound.
    /// </summary>
    [Fact]
    public async Task A_logged_sequence_is_read_up_to_the_item_cap_and_says_so()
    {
        var capped = await RunAsync(
            """
            var numbers = System.Linq.Enumerable.Range(0, 250).Select(n => n * 2);
            Log(numbers);
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(capped.IsError, capped.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: numbers ---]\n[" +
            string.Join(",", System.Linq.Enumerable.Range(0, 200).Select(n => n * 2)) +
            "]\n[--- first 200 items · more not read: log a count, or Take(n) for the ones you want ---]",
            capped.Content);

        var endless = await RunAsync(
            """
            System.Collections.Generic.IEnumerable<int> Ticks()
            {
                for (var i = 0; ; i++)
                {
                    yield return i;
                }
            }

            Log(Ticks());
            return "done";
            """,
            new RecordingHost(),
            []);

        Assert.False(endless.IsError, endless.Content);
        Assert.Equal(
            "[--- result ---]\ndone\n\n[--- log 1 · expression: Ticks() ---]\n[" +
            string.Join(",", System.Linq.Enumerable.Range(0, 200)) +
            "]\n[--- first 200 items · more not read: log a count, or Take(n) for the ones you want ---]",
            endless.Content);
    }

    /// <summary>The cap bounds sequences, not the shapes a sequence-like value must keep: a dictionary stays an object and a
    /// JSON value keeps its serialized text, because bounding those would change what the block says the value was.</summary>
    [Fact]
    public async Task A_logged_dictionary_keeps_its_serialized_shape_under_the_cap()
    {
        var result = await RunAsync(
            """
            var counts = new System.Collections.Generic.Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
            Log(counts);
            Log(ParseJson("{\"c\":3}").GetProperty("c"));
            return "ok";
            """,
            new RecordingHost(),
            []);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "[--- result ---]\nok\n\n[--- log 1 · expression: counts ---]\n{\"a\":1,\"b\":2}" +
            "\n\n[--- log 2 · expression: ParseJson(\"{\\\"c\\\":3}\").GetProperty(\"c\") ---]\n3",
            result.Content);
    }

    /// <summary>
    /// Tools.Describe is the tool's name, description and argument schema, with no side-effect label: approval, parallelism
    /// and the prompt profile are the harness's own decision from the tool's side effect, never something the script text
    /// has to tell the model.
    /// </summary>
    [Fact]
    public async Task Tools_Describe_returns_the_name_description_and_schema_without_a_side_effect_label()
    {
        var result = await RunAsync(
            """
            return Tools.Describe("echo");
            """,
            new RecordingHost(),
            [Declared("echo")]);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("[--- result ---]\necho echo\nargs={}", result.Content);
    }

    private static Task<CodeExecutionResult> RunAsync(string code, IHostFacade host, IReadOnlyList<ToolDeclaration> tools) =>
        RunWithCompilerAsync(new ScriptCodeCompiler(), code, host, tools);

    private static Task<CodeExecutionResult> RunWithCompilerAsync(
        ScriptCodeCompiler compiler,
        string code,
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools) =>
        RunWithOptionsAsync(compiler, code, host, tools, new CodeExecutionOptions());

    private static async Task<CodeExecutionResult> RunWithOptionsAsync(
        ScriptCodeCompiler compiler,
        string code,
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools,
        CodeExecutionOptions options,
        Func<Task>? onAfterStart = null)
    {
        var compilation = await compiler.CompileAsync(code, options, CancellationToken.None);
        Assert.True(compilation.Ok, compilation.Error);

        var context = new AssemblyLoadContext("script-built-ins", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(compilation.Image!));
            var entry = assembly.GetType(ScriptArtifact.DefaultEntryPointType)!
                .GetMethod(ScriptArtifact.DefaultEntryPointMethod, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .CreateDelegate<ScriptEntryPoint>();
            var runTask = ScriptHarness.RunAsync(
                entry, host, new ScriptRunSettings(tools, options, 30_000), CancellationToken.None);
            if (onAfterStart is not null)
            {
                await onAfterStart();
            }

            return await runTask;
        }
        finally
        {
            context.Unload();
        }
    }
}

