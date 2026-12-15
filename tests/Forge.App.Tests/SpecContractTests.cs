using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Forge.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The repository's own specs, held to what they say. The spec graph has to stay whole (no dangling link, no broken parent,
/// no duplicate id, every module SPEC visible to the spec tools), and the boundary rules the specs state as "never appears"
/// are checked against the tree rather than left to a reviewer's eye: each of these regressions builds and passes every
/// behavioral test, so this is the only place it turns red.
/// </summary>
public sealed class SpecContractTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Fact]
    public async Task The_repository_specs_form_a_valid_graph()
    {
        var result = await new SpecGraph(RepositoryRoot).ValidateAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Issues.Count == 0, string.Join(Environment.NewLine, result.Issues.Select(static issue => $"{issue.Code} {issue.Path}: {issue.Message}")));
    }

    [Fact]
    public async Task Every_module_spec_is_a_node_of_the_graph()
    {
        var graphed = (await new SpecGraph(RepositoryRoot).ListAsync(TestContext.Current.CancellationToken))
            .Select(static node => node.Path.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = Directory.EnumerateFiles(Path.Combine(RepositoryRoot, "src"), "SPEC.md", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(RepositoryRoot, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .Where(path => !graphed.Contains(path))
            .ToArray();

        Assert.Empty(missing);
    }

    /// <summary>
    /// AGENTS.md 「规则与架构」: a module or submodule spec opens with <c>## Rules</c> - the section <c>spec_get</c> hands to
    /// every agent that asks about a path the spec owns - written as numbered one-line rules within the budget. Without it
    /// that agent gets no rules at all, and nothing else notices.
    /// </summary>
    [Fact]
    public async Task A_module_spec_opens_with_numbered_rules_within_the_budget()
    {
        var problems = new List<string>();
        foreach (var spec in await DesignSpecsAsync())
        {
            var id = spec.Node.Id;
            if (SpecSections.Rules(spec.Body) is not { } rules)
            {
                problems.Add($"{id}: no ## {SpecSections.RulesTitle} section");
                continue;
            }

            if (SpecSections.Outline(spec.Body).First(static section => section.Level == 2).Title != SpecSections.RulesTitle)
            {
                problems.Add($"{id}: ## {SpecSections.RulesTitle} is not the first section");
            }

            if (rules.Length > RulesBudget)
            {
                problems.Add($"{id}: ## {SpecSections.RulesTitle} has {rules.Length} characters, over {RulesBudget}");
            }

            var numbers = new HashSet<int>();
            foreach (var line in rules.Split('\n').Select(static line => line.TrimEnd('\r')).Where(static line => line.Length > 0))
            {
                var match = RuleLine.Match(line);
                if (!match.Success)
                {
                    problems.Add($"{id}: not one numbered rule: {line}");
                }
                else if (!numbers.Add(int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture)))
                {
                    problems.Add($"{id}: R{match.Groups["n"].Value} is numbered twice");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// AGENTS.md 「规则与架构」: a test that protects a rule names it as <c>{spec id}/R{n}</c>, and every such name is a rule
    /// that exists - renumbering or deleting a rule turns the names that cited it red instead of leaving them to cite nothing.
    /// A rule no automated test can protect says so in its own line with <see cref="ManualVerification"/>, so a new rule
    /// arrives with either its test or that acknowledgement.
    /// </summary>
    [Fact]
    public async Task Every_rule_is_named_by_a_test_and_every_name_is_a_rule()
    {
        var rules = new SortedSet<string>(StringComparer.Ordinal);
        var manuallyVerified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in await DesignSpecsAsync())
        {
            if (SpecSections.Rules(spec.Body) is not { } text)
            {
                continue;
            }

            foreach (var line in text.Split('\n'))
            {
                if (RuleLine.Match(line) is not { Success: true } match)
                {
                    continue;
                }

                var rule = $"{spec.Node.Id}/R{match.Groups["n"].Value}";
                rules.Add(rule);
                if (line.Contains(ManualVerification, StringComparison.Ordinal))
                {
                    manuallyVerified.Add(rule);
                }
            }
        }

        var named = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (relative, full) in SourceFiles("tests", ["*.cs"]))
        {
            var lines = File.ReadAllLines(full);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in RuleReference.Matches(lines[i]))
                {
                    named.TryAdd(match.Value, []);
                    named[match.Value].Add($"{relative}:{i + 1}");
                }
            }
        }

        var unprotected = rules.Where(rule => !named.ContainsKey(rule) && !manuallyVerified.Contains(rule)).ToHashSet(StringComparer.Ordinal);
        var problems = named
            .Where(pair => !rules.Contains(pair.Key))
            .SelectMany(static pair => pair.Value.Select(at => $"{at}: {pair.Key} is not a rule"))
            .Concat(unprotected.Order(StringComparer.Ordinal).Select(static rule => $"{rule}: no test names it and it is not marked {ManualVerification}"))
            .ToList();

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // forge-io/R19
    [Fact]
    public void Out_of_band_metadata_is_spelled_by_the_one_renderer()
    {
        // The marker shapes `HarnessMarkers` replaced, as a caller would have written them by hand. A tool that goes back to
        // any of these - a bare `[truncated: …]`, a `--- stdout (…) ---` header, an inline `[×N more lines]` - produces text
        // the model cannot tell from payload, which is the whole regression this rule exists to prevent.
        string[] retired =
        [
            "[truncated: kept ", "[calls ", "[changed ", "[result]", "[log output block ", "[meter: ",
            "[compacted: turns ", "[pinned for this turn]", "[harness: ", "--- stdout (", "--- stderr (",
            "[… output cut", "[… cut …]",
            // The capture pumps' own cut note and the trailing notes of a review or a spawn: each was a third spelling that
            // reached the model beside a Fact, so a reader keying on `[--- ` missed them.
            "[… output truncated", "\n… [output truncated]", "[agentId: ", "[model: ",
            "[the diff was cut at ", "[the diff is incomplete", "note: the diff was cut",
        ];

        var hits = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        foreach (var (relative, full) in SourceFiles("src", ["*.cs"]))
        {
            // The renderer owns the shapes; its own file names them on purpose.
            if (relative == "src/Forge.Abstractions/HarnessMarkers.cs")
            {
                continue;
            }

            foreach (var token in CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: ct).GetRoot(ct).DescendantTokens())
            {
                if (!LiteralKinds.Contains(token.Kind()) || token.ValueText is not { Length: > 0 } text)
                {
                    continue;
                }

                foreach (var shape in retired)
                {
                    if (text.Contains(shape, StringComparison.Ordinal))
                    {
                        hits.Add($"{relative}:{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {shape}");
                    }
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// AGENTS.md 「规则与架构」: a spec a task reads end to end stays within the line limit, and a larger one is split into
    /// submodule specs.
    /// </summary>
    [Fact]
    public async Task A_spec_stays_within_the_line_limit()
    {
        var problems = new List<string>();
        foreach (var node in await new SpecGraph(RepositoryRoot).ListAsync(TestContext.Current.CancellationToken))
        {
            if (node.Type == "task-spec")
            {
                continue;
            }

            var lines = File.ReadAllLines(Path.Combine(RepositoryRoot, node.Path)).Length;
            if (lines > SpecLineLimit)
            {
                problems.Add($"{node.Path}: {lines} lines, over {SpecLineLimit}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>A rule no automated test protects, marked in its own line as verified by hand.</summary>
    private const string ManualVerification = "(manual)";

    private const int RulesBudget = 1500;

    private const int SpecLineLimit = 400;

    /// <summary>One rule of a <c>## Rules</c> section: <c>- **R3** text</c>, on one line.</summary>
    private static readonly Regex RuleLine = new(@"^- \*\*R(?<n>[1-9][0-9]*)\*\* \S", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>A kebab-case spec id followed by a rule number, as a test names the rule it protects.</summary>
    private static readonly Regex RuleReference = new(@"\b[a-z][a-z0-9]*(?:-[a-z0-9]+)+/R[0-9]+\b", RegexOptions.CultureInvariant);

    private static async Task<List<SpecNodeView>> DesignSpecsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var graph = new SpecGraph(RepositoryRoot);
        var specs = new List<SpecNodeView>();
        foreach (var node in await graph.ListAsync(ct))
        {
            if (node.Type is "module-design" or "submodule-design" && await graph.GetAsync(node.Id, ct) is { } spec)
            {
                specs.Add(spec);
            }
        }

        return specs;
    }

    /// <summary>forge-app 「边界」: the app composes storage and Git, it never implements them.</summary>
    // forge-app/R3
    [Fact]
    public void The_app_source_holds_no_storage_or_git_plumbing()
    {
        Assert.Empty(Occurrences("src/Forge.App", ["*.cs", "*.axaml"], ["SqliteConnection", "CREATE TABLE", "write-tree", "GIT_INDEX_FILE"]));
    }

    /// <summary>forge-app 「边界」: no P/Invoke in the app; process ownership belongs to the extension host.</summary>
    // forge-app/R4
    [Fact]
    public void The_app_source_declares_no_native_imports()
    {
        Assert.Empty(Occurrences("src/Forge.App", ["*.cs"], ["DllImport", "LibraryImport"]));
    }

    /// <summary>
    /// architecture.md 「诊断与吞异常」: a <c>catch (Exception)</c> — or a bare <c>catch</c> — with an empty body has to say
    /// why it needs no report. Anything else hides a failure, which is the whole class of defect this rule exists for.
    /// </summary>
    [Fact]
    public void A_swallowed_catch_all_states_why()
    {
        var ct = TestContext.Current.CancellationToken;
        var offenders = new List<string>();
        foreach (var (relative, full) in SourceFiles("src", ["*.cs"]))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: ct).GetRoot(ct);
            offenders.AddRange(root.DescendantNodes().OfType<CatchClauseSyntax>()
                .Where(static clause => IsCatchAll(clause) && clause.Block.Statements.Count == 0 && !ExplainsItself(clause.Block))
                .Select(clause => $"{relative}:{clause.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"));
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// forge-app 「环境自检与依赖解析」: writes that would outlive the process or need elevation — a registry value, a user or
    /// machine environment variable, <c>setx</c>.
    /// </summary>
    private static readonly Regex SystemEnvironmentWrites = new(
        @"EnvironmentVariableTarget\.(User|Machine)|\bSetValue\(|\bCreateSubKey\(|\bsetx\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// forge-app 「环境自检与依赖解析」: every fix the environment check makes changes this process only — no registry, no
    /// user or system PATH, no administrator right.
    /// </summary>
    // forge-app/R9
    [Fact]
    public void The_environment_check_never_writes_outside_its_own_process()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App/Prerequisites", ["*.cs"]))
        {
            var lines = File.ReadAllLines(full);
            for (var i = 0; i < lines.Length; i++)
            {
                if (SystemEnvironmentWrites.IsMatch(lines[i]))
                {
                    hits.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.Empty(hits);
    }

    /// <summary>
    /// forge-app 「TODO 与计划面板」: the plan panel writes the user's approval record and nothing else of the plan - never the
    /// summary, a step's status or title, the checklist's shape, or a step commit. Those belong to the agent's <c>todo</c> calls.
    /// </summary>
    // forge-app/R10
    [Fact]
    public void The_plan_panel_writes_no_plan_content_or_step_state()
    {
        string[] writes =
        [
            "SetPlanSummaryAsync", ".UpdateAsync(", ".AddAsync(", ".RemoveAsync(", ".MoveAsync(", ".PromoteAsync(",
            "FindOrCreateGroupAsync", "SetCommitResultAsync",
        ];

        Assert.Empty(Occurrences("src/Forge.App/ViewModels", ["PlanPanel*.cs"], writes));
    }

    /// <summary>forge-app 「边界」 and architecture.md: the Native AOT closure carries no Roslyn and no script compiler or executor.</summary>
    // forge-app/R1
    [Fact]
    public void The_app_closure_carries_no_compiler_or_script_executor()
    {
        Assert.Empty(Forbidden(typeof(App).Assembly, ["Microsoft.CodeAnalysis", "Forge.Scripting", "Forge.ScriptExecutor"]));
    }

    /// <summary>
    /// architecture.md: <c>Forge.App.csproj</c> keeps <c>ValidateExecutableReferencesMatchSelfContained</c> off because the three
    /// JIT-side executables are referenced for build order only (<c>ReferenceOutputAssembly="false"</c>); this test stands in
    /// for the disabled SDK check and holds the real invariant - none of them, nor anything they pull in, is part of the app's
    /// closure.
    /// </summary>
    // forge-app/R1
    [Fact]
    public void The_app_closure_carries_no_jit_side_executable()
    {
        Assert.Empty(Forbidden(typeof(App).Assembly, ["Forge.ExtensionHost", "Forge.PluginWorker", "Forge.ScriptExecutor"]));
    }

    /// <summary>
    /// architecture.md: the three JIT-side executables are referenced for build order only — output-less and never copied.
    /// The closure test above cannot see this: an unused reference stays out of the metadata either way, while a reference
    /// that dropped <c>Private="false"</c> would quietly copy the whole JIT side into the app's publish directory.
    /// </summary>
    // forge-app/R1
    [Fact]
    public void The_app_references_to_jit_side_executables_are_output_less()
    {
        Assert.Equal(3, Occurrences("src/Forge.App", ["Forge.App.csproj"], ["ReferenceOutputAssembly=\"false\" Private=\"false\" GlobalPropertiesToRemove"]).Count);
    }

    /// <summary>forge-plugin-sdk and forge-script-runtime: BCL and MessagePack only - no Roslyn, no Ipc, no Avalonia.</summary>
    [Fact]
    public void The_sdk_and_script_runtime_closures_carry_no_compiler_ipc_or_ui()
    {
        string[] forbidden = ["Microsoft.CodeAnalysis", "Forge.Ipc", "Avalonia"];

        Assert.Empty(Forbidden(typeof(Forge.Plugin.Sdk.ExtensionKinds).Assembly, forbidden));
        Assert.Empty(Forbidden(typeof(Forge.ScriptRuntime.ScriptArtifact).Assembly, forbidden));
    }

    /// <summary>
    /// forge-app 「本地化」 防回归: shown text lives in the string tables only, so switching the UI language reaches all of it.
    /// What is checked is what can reach the screen - C# string and character literals, XAML attribute values and text;
    /// a comment that quotes a label is not shown and stays allowed.
    /// </summary>
    // forge-app-localization/R1
    [Fact]
    public void App_text_outside_the_string_tables_carries_no_cjk()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            var ct = TestContext.Current.CancellationToken;
            foreach (var token in CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: ct).GetRoot(ct).DescendantTokens())
            {
                if (LiteralKinds.Contains(token.Kind()) && HasCjk(token.Text) && !CjkExceptions.Contains($"{relative}: {token.Text}"))
                {
                    hits.Add($"{relative}:{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {token.Text}");
                }
            }
        }

        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            IEnumerable<XObject> shown = document.Descendants().Attributes().Where(static attribute => HasCjk(attribute.Value));
            shown = shown.Concat(document.DescendantNodes().OfType<XText>().Where(static text => HasCjk(text.Value)));
            hits.AddRange(shown.Select(node => $"{relative}:{((IXmlLineInfo)node).LineNumber}: {node}"));
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app-localization 「数据文件与目录」: the neutral language is the one file that must stay CJK-free, and every
    /// other language file is where the translations live.
    /// </summary>
    // forge-app-localization/R2
    [Fact]
    public void Only_a_non_neutral_language_file_carries_cjk()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App/Localization", ["*.resx"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            var shown = document.Descendants("value").Where(static value => HasCjk(value.Value));
            var neutral = relative.EndsWith("/en.resx", StringComparison.Ordinal);
            hits.AddRange(shown
                .Where(_ => neutral)
                .Select(value => $"{relative}:{((IXmlLineInfo)value).LineNumber}: {value.Value}"));
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
        Assert.True(File.Exists(Path.Combine(RepositoryRoot, "src/Forge.App/Localization/zh-Hans.resx")));
    }

    /// <summary>
    /// Every key in the neutral table is shown by something: a string nothing shows is dead weight in the binaries and in every
    /// translation, and it piles up silently because deleting an accessor leaves its key behind. A key is reachable when the
    /// product (or a bench scenario) names it either way the generator allows: the dotted literal a XAML binding reads
    /// (<c>{Binding [key], Source={x:Static loc:Loc.Instance}}</c>) or the generated member (<c>Keys.X</c>, the accessor, or the
    /// accessor's <c>Text</c> overload for a key with placeholders); a plural entry counts on its base key's member.
    /// </summary>
    // forge-app-localization/R3
    [Fact]
    public void Every_string_table_key_is_named_by_the_code_that_shows_it()
    {
        var keys = XDocument
            .Load(Path.Combine(RepositoryRoot, "src/Forge.App/Localization/en.resx"))
            .Descendants("data")
            .Select(static data => (string?)data.Attribute("name"))
            .OfType<string>()
            .ToArray();
        Assert.NotEmpty(keys);

        var literals = new HashSet<string>(StringComparer.Ordinal);
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in new[] { "src", "tools" })
        {
            foreach (var (_, full) in SourceFiles(directory, ["*.cs", "*.axaml"]))
            {
                var text = File.ReadAllText(full);
                foreach (Match match in DottedKey.Matches(text))
                {
                    literals.Add(match.Value);
                }

                foreach (Match match in Member.Matches(text))
                {
                    members.Add(match.Value);
                }
            }
        }

        var dead = keys.Where(key => !literals.Contains(key) && !member(members, key)).ToArray();
        Assert.True(dead.Length == 0, $"{dead.Length} string-table key(s) nothing names: {string.Join(", ", dead)}");

        // The grammar the generator applies (Forge.Localization.Generator/KeyGrammar.MemberName): every dot-separated segment
        // with its first character uppercased, concatenated; a plural entry is named by its base key.
        static bool member(HashSet<string> members, string key)
        {
            var segments = key.Split('.');
            var plural = segments.Length > 2 && PluralCategories.Contains(segments[^1])
                ? segments[..^1]
                : segments;
            var name = string.Concat(plural.Select(static segment => char.ToUpperInvariant(segment[0]) + segment[1..]));
            return members.Contains(name) || members.Contains(name + "Text");
        }
    }

    private static readonly Regex DottedKey = new(@"[a-z][A-Za-z0-9]*(?:\.[a-z0-9][A-Za-z0-9]*)+", RegexOptions.Compiled);

    private static readonly Regex Member = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    private static readonly HashSet<string> PluralCategories = new(StringComparer.Ordinal)
    {
        "zero", "one", "two", "few", "many", "other",
    };

    /// <summary>forge-app-localization 「注册」: the tables are built at compile time, so nothing registers at run time.</summary>
    // forge-app-localization/R5
    [Fact]
    public void The_localization_tables_are_not_registered_at_run_time()
    {
        string[] forbidden = ["Loc.Register", "[ModuleInitializer]", "EnsureRegistered"];

        Assert.Empty(Occurrences("src/Forge.App/Localization", ["*.cs"], forbidden));
    }

    /// <summary>
    /// forge-app-localization 「key 与生成成员」: a key reaches the table through a generated constant or accessor, never as
    /// a literal at the call site — a mistyped literal would only show up as <c>[key]</c> on screen.
    /// </summary>
    // forge-app-localization/R4
    [Fact]
    public void A_key_passed_to_the_table_is_never_a_string_literal()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            var ct = TestContext.Current.CancellationToken;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: ct).GetRoot(ct);
            foreach (var node in root.DescendantNodes())
            {
                var text = node switch
                {
                    ElementAccessExpressionSyntax { Expression: var target, ArgumentList.Arguments: [var index] }
                        when target.ToString() == "Loc.Instance" => index.Expression,
                    InvocationExpressionSyntax
                        {
                            Expression: MemberAccessExpressionSyntax
                            {
                                Expression: var target,
                                Name.Identifier.Text: "Format" or "Plural",
                            },
                            ArgumentList.Arguments: [var first, ..],
                        } when target.ToString() == "Loc.Instance" => first.Expression,
                    ObjectCreationExpressionSyntax { Type: var type, ArgumentList.Arguments: [var first, ..] }
                        when type.ToString() == "LocText" => first.Expression,
                    _ => null,
                };

                if (text is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    hits.Add($"{relative}:{literal.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {literal}");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app-localization 「产物」: the tables are compiled into the assembly as strings, so no satellite resource
    /// payload ships — a <c>.resources</c> entry would mean something still reads a resource manager, which is exactly the
    /// path that silently fell back to English under Native AOT.
    /// </summary>
    // forge-app-localization/R5
    [Fact]
    public void The_app_ships_no_resource_payload()
    {
        Assert.DoesNotContain(
            typeof(Forge.App.Localization.Loc).Assembly.GetManifestResourceNames(),
            static name => name.EndsWith(".resources", StringComparison.Ordinal));
    }

    /// <summary>
    /// forge-core 「提供商、限速与元数据 · 请求体分块写、不池化」: a request body may still be read by the connection after its
    /// response arrived, so a pooled chunk could go out carrying another request's bytes.
    /// </summary>
    // forge-core/R14
    [Fact]
    public void The_chunked_request_body_never_rents_from_a_pool()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Forge.Core/Providers/ChunkedBuffer.cs"));

        Assert.DoesNotContain("ArrayPool", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MemoryPool", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// forge-workspace 「捕获字节级且诚实」: the capture grows with the output. Sized to the cap, every git and gh call took a
    /// large-object-heap block for an answer of a few dozen bytes.
    /// </summary>
    // forge-workspace/R4
    [Theory]
    [InlineData("src/Forge.Workspace/Git/GitCli.cs")]
    [InlineData("src/Forge.Workspace/Git/GhCli.cs")]
    public void A_process_capture_is_not_preallocated_to_its_limit(string path)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot, path));

        Assert.DoesNotMatch(@"new StringBuilder\([^)]*[Ll]imit", source);
    }

    /// <summary>
    /// forge-app-sessions/R19: the transcript's rail sits on the card's corner tangent, which is the card's left edge plus its
    /// corner radius. Two tokens state that number twice — the rail's left margin and `RadiusMd` — and a rail that no longer
    /// lands on the tangent reads as a line that stops short of the bubbles it is supposed to join, with every behavioural test
    /// still green. Changing the cards' radius therefore has to move the rail with it.
    /// </summary>
    // forge-app-sessions/R19
    [Fact]
    public void The_transcript_rail_sits_on_the_card_corner_tangent()
    {
        var tokens = XDocument.Load(Path.Combine(RepositoryRoot, "src/Forge.App/Resources/Tokens.axaml"))
            .Descendants()
            .Where(static element => element.Attributes().Any(static attribute => attribute.Name.LocalName == "Key"))
            .GroupBy(
                static element => element.Attributes().First(static attribute => attribute.Name.LocalName == "Key").Value,
                StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().Value, StringComparer.Ordinal);

        // Both strings start with the number that matters: a Thickness is left-first, a CornerRadius top-left-first.
        Assert.Equal(First(tokens["RadiusMd"]), First(tokens["TranscriptRailMargin"]));

        static double First(string thickness) => double.Parse(
            thickness.Split(',', StringSplitOptions.TrimEntries)[0],
            CultureInfo.InvariantCulture);
    }

    /// <summary>forge-app 「风格与配色 · 硬规矩」: a key missing from one theme only shows up after switching to it.</summary>
    // forge-app/R6
    [Fact]
    public void Both_theme_dictionaries_define_the_same_keys()
    {
        var themes = XDocument.Load(Path.Combine(RepositoryRoot, "src/Forge.App/Resources/Tokens.axaml"))
            .Descendants()
            .Where(static element => element.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .Elements()
            .ToDictionary(static theme => Key(theme)!, static theme => theme.Elements().Select(Key).OfType<string>().ToHashSet(StringComparer.Ordinal));

        Assert.Equal(["Dark", "Light"], themes.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(themes["Light"].Except(themes["Dark"]).Select(static key => "only Light: " + key)
            .Concat(themes["Dark"].Except(themes["Light"]).Select(static key => "only Dark: " + key)));

        static string? Key(XElement element) =>
            element.Attributes().FirstOrDefault(static attribute => attribute.Name.LocalName == "Key")?.Value;
    }

    /// <summary>
    /// forge-app-tokens R1: the retired second-blue family is gone, in every place a colour name can be written. A key left
    /// behind in the token file is only one of the three: an alias's <c>ResourceKey</c> and a view's <c>{DynamicResource}</c>
    /// name the same retired brush, and either resolves to <c>UnsetValue</c> in Avalonia - the area simply paints nothing
    /// while the build and the key-set test above stay green (that one only compares the two themes against each other).
    /// So this scans the whole of <c>src/Forge.App</c>, not just the dictionary.
    /// </summary>
    // forge-app-tokens/R1
    [Fact]
    public void The_retired_second_blue_is_named_nowhere()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml", "*.cs"]))
        {
            var lines = File.ReadAllLines(full);
            for (var i = 0; i < lines.Length; i++)
            {
                if (RetiredSecondBlue.IsMatch(lines[i]))
                {
                    hits.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>The retired family's name, anywhere it could be written: a key, a <c>ResourceKey</c>, a resource reference, a string key.</summary>
    private static readonly Regex RetiredSecondBlue = new(@"Tiffany", RegexOptions.CultureInvariant);

    /// <summary>
    /// forge-app 「风格与配色 · 硬规矩」: colours are defined in <c>Tokens.axaml</c> only. Views and styles never spell a hex
    /// value (an inline shadow included), and C# never spells a colour - neither a hex string nor a constant
    /// <c>Color.FromArgb</c>/<c>FromRgb</c>/<c>FromUInt32</c>/<c>new Color</c> - outside the exceptions that rule names.
    /// </summary>
    // forge-app/R6
    [Fact]
    public void Colours_are_spelled_in_the_token_file_only()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            if (relative == "src/Forge.App/Resources/Tokens.axaml")
            {
                continue;
            }

            hits.AddRange(XDocument.Load(full, LoadOptions.SetLineInfo).Descendants().Attributes()
                .Where(static attribute => attribute.Name.LocalName != "Selector" && HexColour.IsMatch(attribute.Value))
                .Select(attribute => $"{relative}:{((IXmlLineInfo)attribute).LineNumber}: {attribute}"));
        }

        var ct = TestContext.Current.CancellationToken;
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            if (ColourFileExceptions.Contains(relative))
            {
                continue;
            }

            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: ct).GetRoot(ct);
            var spelled = root.DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.StringLiteralToken) && HexColour.IsMatch(token.ValueText)
                    && !ColourLiteralExceptions.Contains($"{relative}: {token.Text}"))
                .Select(static token => (Node: (SyntaxNodeOrToken)token, Text: token.Text))
                .Concat(root.DescendantNodes()
                    .Where(static node => IsConstantColour(node))
                    .Select(static node => (Node: (SyntaxNodeOrToken)node, Text: node.ToString())));
            hits.AddRange(spelled.Select(item => $"{relative}:{item.Node.GetLocation()!.GetLineSpan().StartLinePosition.Line + 1}: {item.Text}"));
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>The rule's exceptions ① and ②: copies of third-party palettes, and the terminal's colours before it is attached.</summary>
    private static readonly HashSet<string> ColourFileExceptions =
    [
        "src/Forge.App/Terminal/TerminalPalette.cs",
        "src/Forge.App/Services/MermaidPalette.cs",
        "src/Forge.App/Terminal/TerminalControl.cs",
    ];

    /// <summary>The rule's exception ③: the fully transparent mix a Mermaid fill needs, since Svg.Skia has no <c>none</c>.</summary>
    private static readonly HashSet<string> ColourLiteralExceptions = ["src/Forge.App/Services/MermaidSvgColors.cs: \"#00000000\""];

    /// <summary>A hex colour anywhere in the text (<c>#RGB</c>, <c>#ARGB</c>, <c>#RRGGBB</c>, <c>#AARRGGBB</c>), not part of a longer name.</summary>
    private static readonly Regex HexColour = new(@"#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3,4})(?![\w-])", RegexOptions.CultureInvariant);

    private static bool IsConstantColour(SyntaxNode node)
    {
        var arguments = node switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Color" }, Name.Identifier.Text: "FromArgb" or "FromRgb" or "FromUInt32" } } call => call.ArgumentList.Arguments,
            ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "Color" }, ArgumentList: { } list } => list.Arguments,
            _ => default,
        };

        return arguments.Count > 0 && arguments.All(static argument => argument.Expression is LiteralExpressionSyntax);
    }

    /// <summary>
    /// The rule's exact-match exceptions, file + literal. <c>SessionTitles</c>: the full-width marks a title is trimmed and
    /// split at — parsing data for Chinese input, never shown.
    /// </summary>
    private static readonly HashSet<string> CjkExceptions =
        [.. "，。、：；！？（）「」".Select(static mark => $"src/Forge.App/Agents/SessionTitles.cs: '{mark}'")];

    private static readonly HashSet<SyntaxKind> LiteralKinds =
    [
        SyntaxKind.StringLiteralToken,
        SyntaxKind.CharacterLiteralToken,
        SyntaxKind.InterpolatedStringTextToken,
        SyntaxKind.SingleLineRawStringLiteralToken,
        SyntaxKind.MultiLineRawStringLiteralToken,
        SyntaxKind.Utf8StringLiteralToken,
        SyntaxKind.Utf8SingleLineRawStringLiteralToken,
        SyntaxKind.Utf8MultiLineRawStringLiteralToken,
    ];

    /// <summary>
    /// forge-app-sessions《轮内形态》: the transcript's cards copy from a right-click - the selection, or the whole card when it
    /// holds none - so none of them mounts a copy badge. The badge survives only where no card wraps a block (a hover card, a
    /// file preview, the plan panel), where it is the block's only way to the clipboard.
    /// </summary>
    // forge-app-sessions/R2
    [Fact]
    public void No_transcript_card_mounts_a_copy_badge()
    {
        string[] cards =
        [
            "src/Forge.App/App.axaml",
            "src/Forge.App/Views/TurnTextView.axaml",
            "src/Forge.App/Views/TurnBarDrawer.axaml",
        ];

        var offenders = cards
            .Where(card => File.ReadAllText(Path.Combine(RepositoryRoot, card)).Contains("corner-copy", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(offenders);
    }

    /// <summary>
    /// forge-app 「控件形态」: a row of buttons is one geometry. <c>flat</c>/<c>outline</c>/<c>tinted</c> are the 26 px small
    /// tier and <c>ghost</c>/<c>primary</c> the 32 px medium one, so a row holding one of each draws two button heights side
    /// by side. A row is a container that lays its children out horizontally, or one line of a <c>Grid</c>; buttons inside a
    /// further row belong to that inner row, and a flyout's or menu's buttons belong to the popup they open. The <c>icon</c>,
    /// <c>link</c>, <c>tab</c> and <c>breadcrumb</c> classes have a geometry of their own and take no part.
    /// </summary>
    [Fact]
    public void A_row_of_buttons_is_one_geometry()
    {
        string[] ownGeometry = ["icon", "link", "tab", "breadcrumb"];
        string[] popupContent = ["Button.Flyout", "Flyout", "ContextMenu", "ToolTip"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            // One entry per row: its first line, and the geometry each of its buttons wears, grouped by the Grid line it sits on
            // (the empty key is a row that names no Grid.Row).
            var rows = new Dictionary<XElement, (int Line, string Name, Dictionary<string, List<string>> Tiers)>(ReferenceEqualityComparer.Instance);

            void Walk(XElement element, XElement? row, string? line)
            {
                foreach (var child in element.Elements())
                {
                    var name = child.Name.LocalName;
                    if (popupContent.Contains(name, StringComparer.Ordinal))
                    {
                        continue;
                    }

                    var childLine = (string?)child.Attribute("Grid.Row") ?? line;
                    var inner = row;
                    var innerLine = childLine;
                    if (SideBySide(child))
                    {
                        inner = child;
                        innerLine = name == "Grid" ? childLine : line;
                        rows.TryAdd(child, (((IXmlLineInfo)child).LineNumber, name, new Dictionary<string, List<string>>()));
                    }

                    if (name == "Button" && inner is not null)
                    {
                        var classes = ((string?)child.Attribute("Classes") ?? string.Empty)
                            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var tier = classes.FirstOrDefault(tier => tiers.Contains(tier, StringComparer.Ordinal));
                        if (tier is not null && !classes.Any(own => ownGeometry.Contains(own, StringComparer.Ordinal)))
                        {
                            var group = rows[inner].Tiers.TryGetValue(childLine ?? string.Empty, out var found) ? found : rows[inner].Tiers[childLine ?? string.Empty] = [];
                            group.Add(tier);
                        }

                        continue;
                    }

                    Walk(child, inner, innerLine);
                }
            }

            Walk(XDocument.Load(full, LoadOptions.SetLineInfo).Root!, null, null);

            foreach (var row in rows.Values)
            {
                foreach (var (line, worn) in row.Tiers)
                {
                    if (worn.Count > 1 && worn.Any(smallTier.Contains) && worn.Any(mediumTier.Contains))
                    {
                        hits.Add($"{relative}:{row.Line}: <{row.Name}> row {(line.Length == 0 ? "-" : line)} holds {string.Join(" + ", worn)}");
                    }
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app 「输入控件」: a field's geometry and colours come from the field sheet, never from the view. The scar this
    /// bars is the one this repository's own history shows: 16 multi-line boxes with four different minimum heights, 37
    /// identical `MinWidth="120" HorizontalAlignment="Left"` pairs on number fields, and a palette search box that silently
    /// ran on Fluent's stock text box because its view had forgotten a style include. None of those broke a behaviour test.
    /// <para>What stays allowed, because it is the standard's own vocabulary rather than a number picked in a view: any
    /// attribute on a control carrying one of the named variants, and the three placement properties - <c>Width</c>,
    /// <c>MinWidth</c>, <c>HorizontalAlignment</c>, plus <c>Margin</c> - because how wide a field is and where it sits is the
    /// row's decision (a path field is wider than a port field), not the field's look.</para>
    /// </summary>
    [Fact]
    public void A_view_writes_no_field_geometry_or_colour()
    {
        string[] controls = ["TextBox", "ComboBox", "NumericUpDown"];
        string[] geometry =
        [
            "Height", "MinHeight", "MaxHeight", "Padding", "CornerRadius", "BorderThickness",
            "FontSize", "FontFamily", "Background", "Foreground", "BorderBrush", "CaretBrush", "SelectionBrush",
            "VerticalContentAlignment",
        ];
        string[] variants = ["multiline", "composer-input", "row-input", "cell-field", "output-well"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            // The field sheet is where a field's geometry lives; the sheet is also the one place that names the template
            // parts these attributes would otherwise land on.
            if (relative.EndsWith("/FieldStyles.axaml", StringComparison.Ordinal))
            {
                continue;
            }

            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            foreach (var element in document.Descendants())
            {
                var name = element.Name.LocalName;
                if (!controls.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                var classes = ((string?)element.Attribute("Classes") ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (classes.Any(variants.Contains))
                {
                    continue;
                }

                hits.AddRange(element.Attributes()
                    .Where(attribute => geometry.Contains(Local(attribute.Name.LocalName), StringComparer.Ordinal))
                    .Select(attribute => $"{relative}:{((IXmlLineInfo)attribute).LineNumber}: <{name} {Local(attribute.Name.LocalName)}=\"{attribute.Value}\"> - the field sheet owns this"));
            }

            // A view-local style block is the other way to re-specify a field, and the one this change had to delete twice
            // (`TextBox.todo-input` carried four template rules, two of them no-ops): scanning only the control elements
            // would let the next one back in - a `MinHeight` on `TextBox.palette-query` - with every check still green.
            // The box is what is protected here, so the two type properties are left out of this half: a shared class that
            // sets the code font on a text box (`.mono` in Controls.axaml) changes the text, not the field.
            string[] box = [.. geometry.Where(static property => property is not ("FontSize" or "FontFamily"))];
            foreach (var style in document.Descendants().Where(static element => element.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? string.Empty;
                if (!controls.Any(control => selector.Contains(control, StringComparison.Ordinal)))
                {
                    continue;
                }

                hits.AddRange(style.Elements()
                    .Where(static setter => setter.Name.LocalName == "Setter")
                    .Where(setter => box.Contains((string?)setter.Attribute("Property") ?? string.Empty, StringComparer.Ordinal))
                    .Select(setter => $"{relative}:{((IXmlLineInfo)setter).LineNumber}: <Style Selector=\"{selector}\"> sets {(string?)setter.Attribute("Property")} - the field sheet owns this"));
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>The one sheet a flyout menu's card and rows may come from.</summary>
    private const string MenuSheet = "src/Forge.App/Resources/MenuStyles.axaml";

    /// <summary>forge-app 「弹层一个样」: the card is the menu sheet's, and a view cannot repaint or reshape it.</summary>
    /// <remarks>
    /// Seven hand-built menus each drew their own card before this rule - four paddings, three corner radii, two border
    /// colours, and one presenter deliberately flattened to transparent so a border inside it could draw a second card.
    /// A menu that inherits the presenter gets the standard for free; the one menu inside a native <c>Popup</c> (the
    /// appearance page's font picker) draws <c>Border.menu-card</c>, and only there.
    /// </remarks>
    // forge-app/R7
    [Fact]
    public void A_menu_card_comes_only_from_the_menu_sheet()
    {
        string[] presenters = ["FlyoutPresenter", "MenuFlyoutPresenter", "ContextMenu"];
        string[] owned =
        [
            "Background", "BorderBrush", "BorderThickness", "CornerRadius", "Padding", "MaxHeight", "MinHeight", "BoxShadow",
        ];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            if (relative == MenuSheet)
            {
                continue;
            }

            var text = File.ReadAllText(full);
            if (text.Contains("FlyoutPresenterClasses", StringComparison.Ordinal))
            {
                hits.Add($"{relative}: a flyout selects its own presenter classes; the menu sheet owns the card");
            }

            foreach (var element in XDocument.Load(full, LoadOptions.SetLineInfo).Descendants())
            {
                var name = element.Name.LocalName;
                var line = ((IXmlLineInfo)element).LineNumber;
                var classes = ((string?)element.Attribute("Classes") ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (presenters.Contains(name, StringComparer.Ordinal))
                {
                    hits.AddRange(element.Attributes()
                        .Where(attribute => owned.Contains(Local(attribute.Name.LocalName), StringComparer.Ordinal))
                        .Select(attribute => $"{relative}:{line}: <{name} {Local(attribute.Name.LocalName)}=\"{attribute.Value}\"> - the menu sheet owns this"));
                }

                if (classes.Contains("menu-card", StringComparer.Ordinal)
                    && !element.Ancestors().Any(static ancestor => ancestor.Name.LocalName == "Popup"))
                {
                    hits.Add($"{relative}:{line}: <{name} Classes=\"menu-card\"> outside a Popup - a Flyout already has a card");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// The row vocabulary is closed: <c>menu-row</c> and the four text classes carry no geometry of their own anywhere but
    /// the sheet, and no other file may style them at all. The seven row variants this replaces (26 / 28 / 30 px, paddings
    /// 6,3 through 11,4,11,7, radii 0 through 6, and two hover greys) all began as one host's local override.
    /// <para>A row's <c>Margin</c>, width, text wrapping and lines are its content's business and stay allowed.</para>
    /// </summary>
    [Fact]
    public void A_menu_row_comes_only_from_the_menu_sheet()
    {
        string[] classes = ["menu-row", "menu-label", "menu-hint", "menu-group", "menu-subgroup", "menu-note"];
        string[] owned = ["MinHeight", "Padding", "CornerRadius", "Background", "FontSize", "Foreground", "FontWeight"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            if (relative == MenuSheet)
            {
                continue;
            }

            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            foreach (var style in document.Descendants().Where(static element => element.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? string.Empty;
                if (classes.Any(item => selector.Contains(item, StringComparison.Ordinal)))
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)style).LineNumber}: <Style Selector=\"{selector}\"> - the menu sheet owns menu rows");
                }
            }

            foreach (var element in document.Descendants())
            {
                var classes_here = ((string?)element.Attribute("Classes") ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!classes_here.Any(classes.Contains))
                {
                    continue;
                }

                hits.AddRange(element.Attributes()
                    .Where(attribute => owned.Contains(Local(attribute.Name.LocalName), StringComparer.Ordinal))
                    .Select(attribute => $"{relative}:{((IXmlLineInfo)element).LineNumber}: <{element.Name.LocalName} {Local(attribute.Name.LocalName)}=\"{attribute.Value}\"> - the menu sheet owns this"));
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    private const string GroupedSheet = "src/Forge.App/Resources/GroupedCards.axaml";

    /// <summary>
    /// forge-app 「分组卡片」: the grouped-list vocabulary is closed. Its six classes are styled once, in the shared sheet, and a
    /// page that uses them may only lay them out - never restate padding, radius, colour or divider geometry, which is how the
    /// same "title outside, cards split by rows" idea would become three different cards again.
    /// <para>A row's own margins, widths and the text it carries are the page's business and stay allowed.</para>
    /// </summary>
    [Fact]
    public void A_grouped_card_comes_only_from_the_grouped_sheet()
    {
        string[] classes = ["group-title", "group-card", "group-row", "group-divider", "group-badge", "group-badge-text"];
        string[] owned = ["Padding", "CornerRadius", "BorderThickness", "BorderBrush", "Background", "Height", "MinHeight", "FontSize", "FontWeight", "Foreground"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            if (relative == GroupedSheet)
            {
                continue;
            }

            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            foreach (var style in document.Descendants().Where(static element => element.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? string.Empty;
                if (Regex.Matches(selector, @"\.([A-Za-z0-9_-]+)")
                    .Select(match => match.Groups[1].Value)
                    .Any(name => classes.Contains(name, StringComparer.Ordinal)))
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)style).LineNumber}: <Style Selector=\"{selector}\"> - the grouped-card sheet owns this class");
                }
            }

            foreach (var element in document.Descendants())
            {
                var here = ((string?)element.Attribute("Classes") ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!here.Any(classes.Contains))
                {
                    continue;
                }

                hits.AddRange(element.Attributes()
                    .Where(attribute => owned.Contains(Local(attribute.Name.LocalName), StringComparer.Ordinal))
                    .Select(attribute => $"{relative}:{((IXmlLineInfo)element).LineNumber}: <{element.Name.LocalName} {Local(attribute.Name.LocalName)}=\"{attribute.Value}\"> - the grouped-card sheet owns this"));
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app-tokens 「分组卡片」: the grouped-card sheet is no longer mounted application-wide (an idle StyleInstance on
    /// every TextBlock/Border); its four host views include it themselves, and the next page that uses grouped cards must
    /// add the same include.
    /// </summary>
    [Fact]
    public void The_grouped_card_sheet_is_included_by_its_host_views_not_the_application()
    {
        const string include = "avares://Forge.App/Resources/GroupedCards.axaml";
        string[] hosts =
        [
            "src/Forge.App/Views/AgentsSettingsSectionView.axaml",
            "src/Forge.App/Views/PlanPanelView.axaml",
            "src/Forge.App/Views/SkillsSettingsSectionView.axaml",
            "src/Forge.App/Views/TodoToolView.axaml",
        ];

        var app = XDocument.Load(Path.Combine(RepositoryRoot, "src", "Forge.App", "App.axaml"));
        Assert.DoesNotContain(app.Descendants().Where(static element => element.Name.LocalName == "StyleInclude"),
            element => ((string?)element.Attribute("Source"))?.Contains("GroupedCards.axaml", StringComparison.Ordinal) == true);

        foreach (var host in hosts)
        {
            var document = XDocument.Load(Path.Combine(RepositoryRoot, host));
            Assert.Contains(document.Descendants().Where(static element => element.Name.LocalName == "StyleInclude"),
                element => (string?)element.Attribute("Source") == include);
        }
    }

    /// <summary>
    /// forge-app 「应用级样式表里的类规则按类型收窄作用域」: a selector that names one of the app's own types matches by style key,
    /// exactly. A type that hands its key to another type (<c>StyleKeyOverride</c>, as <c>MenuRow</c> → <c>Border</c> or every
    /// <c>Window</c> subclass → <c>Window</c>) is never matched by its own name, so a type-scoped group or a
    /// <c>views|SelectableCard.user-bubble</c> rule naming it would silently style nothing.
    /// </summary>
    [Fact]
    public void A_selector_names_only_types_that_keep_their_own_style_key()
    {
        var forge = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => assembly.GetName().Name?.StartsWith("Forge.", StringComparison.Ordinal) == true)
            .Append(typeof(Forge.App.App).Assembly)
            .Distinct()
            .ToArray();
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            var namespaces = document.Root!.Attributes()
                .Where(static attribute => attribute.IsNamespaceDeclaration && attribute.Value.StartsWith("using:Forge.", StringComparison.Ordinal))
                .ToDictionary(static attribute => attribute.Name.LocalName, static attribute => attribute.Value["using:".Length..]);
            foreach (var style in document.Descendants().Where(static element => element.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? string.Empty;
                foreach (Match named in Regex.Matches(selector, @"(\w+)\|(\w+)"))
                {
                    if (!namespaces.TryGetValue(named.Groups[1].Value, out var space))
                    {
                        continue;
                    }

                    var where = $"{relative}:{((IXmlLineInfo)style).LineNumber}: {named.Value}";
                    var type = forge.Select(assembly => assembly.GetType($"{space}.{named.Groups[2].Value}")).FirstOrDefault(static found => found is not null);
                    if (type is null)
                    {
                        hits.Add($"{where} - no such type");
                        continue;
                    }

                    var key = type.GetProperty("StyleKeyOverride", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!.DeclaringType;
                    if (key != typeof(Avalonia.StyledElement))
                    {
                        hits.Add($"{where} - {key!.Name} overrides the style key, so this name never matches");
                    }
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app 「弹层一个样」: a menu row is a <c>MenuItem</c> or a <c>MenuRow</c>, never a button. A full-width button inside a
    /// flyout is the shape that produced the MCP preset list's 26 px rows and the font picker's 28 px ones; a button that is
    /// only as wide as its own glyph (a row's inline action) is not a row and stays allowed.
    /// </summary>
    [Fact]
    public void A_flyout_menu_puts_no_stretched_button_in_its_rows()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            foreach (var button in XDocument.Load(full, LoadOptions.SetLineInfo).Descendants()
                         .Where(static element => element.Name.LocalName == "Button"))
            {
                if ((string?)button.Attribute("HorizontalAlignment") != "Stretch")
                {
                    continue;
                }

                if (button.Ancestors().Any(static ancestor => ancestor.Name.LocalName is "Flyout" or "Popup"))
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)button).LineNumber}: a full-width Button in a menu - use views:MenuRow or a MenuItem");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// A menu's scrolling body caps itself with a menu token, not with a number: the seven hand-written ceilings (220 through
    /// 440) were the same decision made seven times, and the body also has to reserve the scroll bar's strip, which the
    /// <c>menu-body</c> class does and an inline height cannot.
    /// </summary>
    [Fact]
    public void A_menu_scroll_ceiling_is_a_menu_token()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            foreach (var element in XDocument.Load(full, LoadOptions.SetLineInfo).Descendants())
            {
                var maxHeight = (string?)element.Attribute("MaxHeight");
                if (maxHeight is null || maxHeight.Contains("MenuMaxHeight", StringComparison.Ordinal))
                {
                    continue;
                }

                if (element.Ancestors().Any(static ancestor => ancestor.Name.LocalName is "Flyout" or "Popup"))
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)element).LineNumber}: MaxHeight=\"{maxHeight}\" in a menu - use {{StaticResource MenuMaxHeight}} or MenuMaxHeightCompact");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// The framework's own menu keys are pinned in <c>Tokens.axaml</c>, because a <c>MenuFlyoutPresenter</c>, a
    /// <c>ContextMenu</c> and the submenu popup inside every <c>MenuItem</c> template bind them directly: a missing one
    /// silently restores Fluent's geometry (row padding 11,4,11,7, presenter padding 0, item hover from a second colour ramp)
    /// in a place no style in the app can reach.
    /// </summary>
    [Fact]
    public void The_menu_sheet_pins_every_framework_menu_key()
    {
        string[] keys =
        [
            "FlyoutBorderThemePadding",
            "MenuFlyoutPresenterThemePadding",
            "MenuFlyoutPresenterBorderThemeThickness",
            "MenuFlyoutScrollerMargin",
            "MenuFlyoutItemThemePaddingNarrow",
            "MenuFlyoutSeparatorThemePadding",
            "MenuFlyoutPresenterBackground",
            "MenuFlyoutPresenterBorderBrush",
            "MenuFlyoutItemBackgroundPointerOver",
            "MenuFlyoutItemBackgroundPressed",
            "MenuFlyoutItemForeground",
            "MenuFlyoutItemForegroundPointerOver",
            "MenuFlyoutItemForegroundPressed",
            "MenuFlyoutItemForegroundDisabled",
            "MenuFlyoutItemKeyboardAcceleratorTextForeground",
        ];

        var tokens = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Forge.App/Resources/Tokens.axaml"));
        var missing = keys.Where(key => !tokens.Contains($"x:Key=\"{key}\"", StringComparison.Ordinal)).ToArray();

        Assert.Empty(missing);
    }

    /// <summary>
    /// A resource dictionary defines a key once. `ResourceDictionary.Add` throws on a repeat, so a duplicate is not a silent
    /// override - it is an <c>App.Initialize()</c> that dies before the first window, with every UI test falling over and
    /// nothing naming the cause (attempting to add `MenuFlyoutPresenterBackground` twice took 199 of them down at once).
    /// Nothing else catches it: the key exists, so the menu-sheet contract passes; the XAML is well formed; the build is clean.
    /// <para>Scoped per dictionary, because the two theme dictionaries are supposed to carry the same key set - that is the
    /// invariant the tokens file relies on, and it is checked as agreement. What is barred here is one dictionary listing a
    /// key twice.</para>
    /// </summary>
    [Fact]
    public void A_resource_dictionary_defines_each_key_once()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);

            // Three places build a dictionary, and all three throw on a repeated key: the root when it is one (Tokens.axaml),
            // a nested <ResourceDictionary> (the two theme dictionaries), and the `X.Resources` property element - which is a
            // dictionary too even though its tag is not, and is where `FieldStyles.axaml` keeps its three ControlThemes.
            var dictionaries = new List<XElement>();
            if (document.Root!.Name.LocalName == "ResourceDictionary")
            {
                dictionaries.Add(document.Root);
            }

            dictionaries.AddRange(document.Descendants()
                .Where(static element => element.Name.LocalName == "ResourceDictionary"
                    || element.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal)));

            foreach (var dictionary in dictionaries)
            {
                var seen = new Dictionary<string, int>(StringComparer.Ordinal);

                // Only this dictionary's own entries: a nested ResourceDictionary answers for its own keys.
                foreach (var entry in dictionary.Elements().Where(static element => element.Name.LocalName != "ResourceDictionary"))
                {
                    if ((string?)entry.Attribute(XamlKey) is not { } key)
                    {
                        continue;
                    }

                    if (seen.TryGetValue(key, out var first))
                    {
                        hits.Add($"{relative}:{((IXmlLineInfo)entry).LineNumber}: '{key}' repeats the definition at line {first} of the same dictionary");
                        continue;
                    }

                    seen[key] = ((IXmlLineInfo)entry).LineNumber;
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app「独立窗口与浮层」: an independent window is built on the one shell, so its header, body padding, scroll
    /// gutter, footer band and caption buttons cannot be re-invented per window. <c>MainWindow</c> is the only one left (its
    /// title row carries the product lockup and the app's own tools); <c>FloatingPanelWindow</c> builds its chrome in code
    /// and is not an <c>.axaml</c> window.
    /// </summary>
    // forge-app/R7
    [Fact]
    public void A_window_is_built_on_the_shell()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            if (document.Root is not { } root || root.Name.LocalName != "Window")
            {
                continue;
            }

            var content = FirstContent(root);
            if (content is null || content.Name.LocalName == "WindowShell")
            {
                continue;
            }

            hits.Add($"{relative}:{((IXmlLineInfo)content).LineNumber}: <Window> hosts <{content.Name.LocalName}> - a window is built on <WindowShell>");
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// The shell owns the window's surface: a window that still sets its own <c>Background</c>, padding or border paints the
    /// chrome twice and drifts from the standard the first time either side changes.
    /// </summary>
    // forge-app/R7
    [Fact]
    public void A_window_writes_no_chrome_geometry_or_colour()
    {
        string[] chrome = ["Background", "BorderBrush", "BorderThickness", "Padding", "Foreground", "FontSize"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            if (document.Root is not { } root || root.Name.LocalName != "Window" || FirstContent(root)?.Name.LocalName != "WindowShell")
            {
                continue;
            }

            hits.AddRange(root.Attributes()
                .Where(attribute => chrome.Contains(Local(attribute.Name.LocalName), StringComparer.Ordinal))
                .Select(attribute => $"{relative}:{((IXmlLineInfo)attribute).LineNumber}: <Window {Local(attribute.Name.LocalName)}=\"{attribute.Value}\"> - the shell owns the window's chrome"));
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// The window-level cards (the plan panel, the command palette, the first-run wizard, the approval queue and the two
    /// pull-request popovers) wear the same shell as a window's
    /// inner frame, and none of them dims the workbench behind it: the card is pinned over it, a transparent layer takes the
    /// click that dismisses it. Both halves are invisible to a rendering test — headless draws no shadow and no dimming.
    /// </summary>
    [Fact]
    public void A_window_level_card_is_built_on_the_shell()
    {
        string[] cards =
        [
            "src/Forge.App/Views/PlanPanelView.axaml",
            "src/Forge.App/Views/PaletteView.axaml",
            "src/Forge.App/Views/OnboardingView.axaml",
            "src/Forge.App/Approval/ApprovalQueueOverlay.axaml",
            "src/Forge.App/Views/ResourceInspectorView.axaml",
        ];

        var hits = new List<string>();
        foreach (var relative in cards)
        {
            var document = XDocument.Load(Path.Combine(RepositoryRoot, relative), LoadOptions.SetLineInfo);
            var shell = document.Descendants().FirstOrDefault(static element => element.Name.LocalName == "WindowShell");
            if (shell is null || (string?)shell.Attribute("Frame") != "Overlay")
            {
                hits.Add($"{relative}: a window-level card is a <WindowShell Frame=\"Overlay\">");
            }

            if (document.Descendants().Any(static element => (string?)element.Attribute("Background") == "{DynamicResource BackdropScrimBrush}"))
            {
                hits.Add($"{relative}: a card does not dim what is behind it - drop the BackdropScrimBrush layer");
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// A card floats over the workbench; nothing dims it. Scanned across every view so a card nobody listed in the guard
    /// above cannot bring the scrim back: the decision is "the card is pinned, the background is not darkened".
    /// </summary>
    // forge-app/R7
    [Fact]
    public void No_card_dims_the_workbench()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            // The token sheet defines the brush; the ban is on views painting it behind a card.
            if (relative.EndsWith("/Tokens.axaml", StringComparison.Ordinal))
            {
                continue;
            }

            var lines = File.ReadAllLines(full);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("BackdropScrimBrush", StringComparison.Ordinal))
                {
                    hits.Add($"{relative}:{i + 1}: BackdropScrimBrush - a card does not dim what is behind it");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// A window built in code has no XAML for the decoration guard above to read, so the same rule is checked where the
    /// window is declared: no system title bar next to the shell's own.
    /// </summary>
    [Fact]
    public void A_code_built_window_hides_the_system_title_bar()
    {
        var hits = new List<string>();
        var declares = new Regex(
            @"class\s+\w+\s*:\s*Window|new Window\s*[({]|Window\s+\w+\s*\(",
            RegexOptions.CultureInvariant);
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            var text = File.ReadAllText(full);
            if (!declares.IsMatch(text))
            {
                continue;
            }

            // A partial class's window attributes live in its .axaml, which the guard above already covers.
            if (File.Exists(Path.ChangeExtension(full, ".axaml")))
            {
                continue;
            }

            if (!text.Contains("WindowDecorations.BorderOnly", StringComparison.Ordinal))
            {
                hits.Add($"{relative}: a window built in code sets WindowDecorations.BorderOnly - the shell draws the title row");
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// Every window draws its own title row, so none of them may also show the system one: with the default decorations a
    /// dialog shows two title bars and two close buttons, and no rendering test can see it because headless has no system
    /// chrome at all. Scanned for every <c>Window</c> in the tree, including the one the shell has not taken over yet.
    /// </summary>
    [Fact]
    public void A_window_hides_the_system_title_bar()
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            if (document.Root is not { } root || root.Name.LocalName != "Window")
            {
                continue;
            }

            if ((string?)root.Attribute("WindowDecorations") != "BorderOnly")
            {
                hits.Add($"{relative}: WindowDecorations is not BorderOnly - the shell draws the title row, the system must not");
            }

            if ((string?)root.Attribute("ExtendClientAreaToDecorationsHint") != "True")
            {
                hits.Add($"{relative}: ExtendClientAreaToDecorationsHint is not True - the client area has to reach the top edge");
            }

            if ((string?)root.Attribute("ExtendClientAreaTitleBarHeightHint") != "-1")
            {
                hits.Add($"{relative}: ExtendClientAreaTitleBarHeightHint is not -1 - a system-high band would stay above the shell");
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// forge-app (tip 的字与版式): a tip's appearance is Views/ToolTipText's, decided once for every tip in the app. A view
    /// writes what the tip says and nothing else - an ink, a size or a width written in markup is the second copy of the
    /// contract that made a tip on a brand button brand teal on a light card, and it is invisible until that one owner tier
    /// is hovered.
    /// </summary>
    [Fact]
    public void A_view_states_what_a_tip_says_and_never_how_it_looks()
    {
        string[] styled = ["Foreground", "FontSize", "MaxWidth", "TextWrapping", "TextTrimming", "MaxLines"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            foreach (var tip in document.Descendants().Where(static element => element.Name.LocalName == "ToolTip.Tip"))
            {
                foreach (var attribute in tip.Descendants().SelectMany(static element => element.Attributes()))
                {
                    if (attribute.Name.Namespace == XNamespace.None && styled.Contains(attribute.Name.LocalName, StringComparer.Ordinal))
                    {
                        hits.Add($"{relative}:{((IXmlLineInfo)attribute).LineNumber}: {attribute.Name.LocalName} on a tip - ToolTipText decides how a tip looks");
                    }
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// A window whose height follows its content is a dialog, and a dialog takes one of the three widths — the same three
    /// every other prompt uses, so two dialogs opened in a row do not jump from 460 to 470.
    /// </summary>
    [Fact]
    public void A_content_sized_window_takes_one_of_the_three_widths()
    {
        string[] widths = ["460", "520", "560"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            if (document.Root is not { } root || root.Name.LocalName != "Window")
            {
                continue;
            }

            if ((string?)root.Attribute("SizeToContent") != "Height")
            {
                continue;
            }

            if (root.Attribute("Width") is not { } width || widths.Contains(width.Value, StringComparer.Ordinal))
            {
                continue;
            }

            hits.Add($"{relative}:{((IXmlLineInfo)width).LineNumber}: Width=\"{width.Value}\" - a content-sized dialog is 460, 520 or 560 wide");
        }

        // The code-built prompts take the same three widths, and the scan above cannot see them: the frame is built in C#.
        var literal = new Regex(@"DialogFrame\.Create\(\s*[^,]+,\s*(\d+)", RegexOptions.CultureInvariant);
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            foreach (Match match in literal.Matches(File.ReadAllText(full)))
            {
                if (widths.Contains(match.Groups[1].Value, StringComparer.Ordinal))
                {
                    continue;
                }

                hits.Add($"{relative}: DialogFrame.Create width {match.Groups[1].Value} - a content-sized dialog is 460, 520 or 560 wide");
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>
    /// The footer is where a window answers: every action there wears one of the button tiers (never Fluent's unclassed
    /// default), and the band shows at most one filled action — two brand fills in one footer read as two main actions.
    /// </summary>
    [Fact]
    public void A_window_footer_button_carries_a_tier()
    {
        string[] tiers = ["primary", "ghost", "outline", "tinted", "flat"];

        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.axaml"]))
        {
            var document = XDocument.Load(full, LoadOptions.SetLineInfo);
            var footer = document.Descendants().FirstOrDefault(static element => element.Name.LocalName == "WindowShell.Footer");
            if (footer is null)
            {
                continue;
            }

            var primaries = 0;
            foreach (var button in footer.Descendants().Where(static element => element.Name.LocalName == "Button"))
            {
                var classes = ((string?)button.Attribute("Classes") ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!classes.Any(tier => tiers.Contains(tier, StringComparer.Ordinal)))
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)button).LineNumber}: footer <Button> has no tier class - a footer action is primary/ghost/outline/tinted/flat");
                    continue;
                }

                if (classes.Contains("primary", StringComparer.Ordinal) && ++primaries > 1)
                {
                    hits.Add($"{relative}:{((IXmlLineInfo)button).LineNumber}: a footer shows more than one primary action");
                }
            }
        }

        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
    }

    /// <summary>The first child element that is content rather than a property (<c>Window.Styles</c> carries a dot).</summary>
    private static XElement? FirstContent(XElement root) =>
        root.Elements().FirstOrDefault(static element => !element.Name.LocalName.Contains('.'));

    /// <summary>The <c>x:Key</c> of a dictionary entry, as the attribute name it is.</summary>
    private static readonly XName XamlKey = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");

    /// <summary><c>ToolTip.Tip</c> / <c>Grid.Column</c>: the property name without its namespace.</summary>
    private static string Local(string attribute) => attribute[(attribute.LastIndexOf('.') + 1)..];

    /// <summary>The 26 px tiers, and the 32 px ones their rows must not sit beside (the four in the SPEC's button table).</summary>
    private static readonly string[] smallTier = ["flat", "outline", "tinted"];

    private static readonly string[] mediumTier = ["ghost", "primary"];

    private static readonly string[] tiers = [.. smallTier, .. mediumTier];

    /// <summary>A container that puts its children on one line, or a <c>Grid</c> whose lines are read one at a time.</summary>
    private static bool SideBySide(XElement element) => element.Name.LocalName switch
    {
        "StackPanel" => (string?)element.Attribute("Orientation") == "Horizontal",
        "WrapPanel" or "DockPanel" or "UniformGrid" or "Panel" or "Canvas" or "Grid" => true,
        _ => false,
    };

    /// <summary>Han (with extension A), kana, Hangul syllables, CJK punctuation and the full-width forms.</summary>
    private static bool HasCjk(string text) =>
        text.Any(static c => c is (>= '㐀' and <= '䶿') or (>= '一' and <= '鿿') or (>= '　' and <= 'ヿ')
            or (>= '가' and <= '힯') or (>= '＀' and <= '￯'));

    /// <summary><c>catch (Exception)</c>, <c>catch (System.Exception)</c> or a bare <c>catch</c> — the forms that can hide any failure.</summary>
    private static bool IsCatchAll(CatchClauseSyntax clause) =>
        clause.Declaration is null || clause.Declaration.Type switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "Exception" } => true,
            QualifiedNameSyntax { Right: IdentifierNameSyntax { Identifier.ValueText: "Exception" } } => true,
            AliasQualifiedNameSyntax { Name: IdentifierNameSyntax { Identifier.ValueText: "Exception" } } => true,
            _ => false,
        };

    /// <summary>Whether the empty body carries a comment, which is where the reason for swallowing belongs.</summary>
    private static bool ExplainsItself(BlockSyntax block) =>
        block.OpenBraceToken.TrailingTrivia.Concat(block.CloseBraceToken.LeadingTrivia)
            .Any(static trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia));

    /// <summary>Repository-relative (<c>/</c>-separated) and full paths of the matching files, build output excluded.</summary>
    private static IEnumerable<(string Relative, string Full)> SourceFiles(string directory, string[] patterns) =>
        patterns
            .SelectMany(pattern => Directory.EnumerateFiles(Path.Combine(RepositoryRoot, directory), pattern, SearchOption.AllDirectories))
            .Select(full => (Relative: Path.GetRelativePath(RepositoryRoot, full).Replace('\\', '/'), Full: full))
            .Where(static file => !file.Relative.Contains("/bin/", StringComparison.Ordinal) && !file.Relative.Contains("/obj/", StringComparison.Ordinal));

    /// <summary>Every <c>file:line: needle</c> under <paramref name="directory"/>, build output excluded.</summary>
    private static List<string> Occurrences(string directory, string[] patterns, string[] needles)
    {
        var hits = new List<string>();
        foreach (var (relative, full) in SourceFiles(directory, patterns))
        {
            var lines = File.ReadAllLines(full);
            for (var i = 0; i < lines.Length; i++)
            {
                hits.AddRange(needles.Where(needle => lines[i].Contains(needle, StringComparison.Ordinal)).Select(needle => $"{relative}:{i + 1}: {needle}"));
            }
        }

        return hits;
    }

    /// <summary>
    /// The assemblies reachable from <paramref name="start"/> whose name starts with a forbidden prefix, each with the chain
    /// that pulls it in. Framework assemblies are not walked: none of them references a project or package assembly.
    /// </summary>
    private static List<string> Forbidden(Assembly start, string[] prefixes)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start.GetName().Name! };
        var queue = new Queue<(Assembly Assembly, string Chain)>([(start, start.GetName().Name!)]);
        while (queue.Count > 0)
        {
            var (assembly, chain) = queue.Dequeue();
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                var name = reference.Name!;
                if (!seen.Add(name) || IsFramework(name))
                {
                    continue;
                }

                var path = $"{chain} -> {name}";
                if (prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    found.Add(path);
                    continue;
                }

                queue.Enqueue((Assembly.Load(reference), path));
            }
        }

        return found;
    }

    private static bool IsFramework(string name) =>
        name is "mscorlib" or "netstandard"
        || name.StartsWith("System.", StringComparison.Ordinal)
        || name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal)
        || name.StartsWith("Microsoft.CSharp", StringComparison.Ordinal)
        || name.StartsWith("Microsoft.VisualBasic", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Forge.slnx above {AppContext.BaseDirectory}.");
    }

    /// <summary>forge-app R2: every JSON call goes through a source-generated context, and no DI/MVVM package is referenced.</summary>
    // forge-app/R2
    [Fact]
    public void App_json_goes_through_source_generated_contexts_and_no_di_or_mvvm_package()
    {
        var offenders = new List<string>();
        foreach (var (relative, full) in SourceFiles("src/Forge.App", ["*.cs"]))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(full), cancellationToken: TestContext.Current.CancellationToken)
                .GetRoot(TestContext.Current.CancellationToken);
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "JsonSerializer" } } member)
                {
                    continue;
                }

                if (member.Name.Identifier.Text is not ("Serialize" or "Deserialize" or "SerializeAsync" or "DeserializeAsync"
                    or "SerializeToUtf8Bytes" or "SerializeToNode" or "DeserializeAsyncEnumerable"))
                {
                    continue;
                }

                var arguments = call.ArgumentList.ToString();
                var context = arguments.Contains("JsonContext.Default.", StringComparison.Ordinal);
                var typed = arguments.Contains("typeInfo", StringComparison.Ordinal) &&
                    File.ReadAllText(full).Contains("JsonTypeInfo<", StringComparison.Ordinal);
                if (!context && !typed)
                {
                    offenders.Add($"{relative}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {arguments}");
                }
            }
        }

        Assert.Empty(offenders);

        var project = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Forge.App/Forge.App.csproj"));
        Assert.DoesNotContain("Microsoft.Extensions.DependencyInjection", project, StringComparison.Ordinal);
        Assert.DoesNotContain("CommunityToolkit.Mvvm", project, StringComparison.Ordinal);
        Assert.DoesNotContain("ReactiveUI", project, StringComparison.Ordinal);
    }
}
