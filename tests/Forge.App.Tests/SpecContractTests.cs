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

    /// <summary>forge-app 「边界」: the app composes storage and Git, it never implements them.</summary>
    [Fact]
    public void The_app_source_holds_no_storage_or_git_plumbing()
    {
        Assert.Empty(Occurrences("src/Forge.App", ["*.cs", "*.axaml"], ["SqliteConnection", "CREATE TABLE", "write-tree", "GIT_INDEX_FILE"]));
    }

    /// <summary>forge-app 「边界」: no P/Invoke in the app; process ownership belongs to the extension host.</summary>
    [Fact]
    public void The_app_source_declares_no_native_imports()
    {
        Assert.Empty(Occurrences("src/Forge.App", ["*.cs"], ["DllImport", "LibraryImport"]));
    }

    /// <summary>
    /// forge-app 「TODO 与计划面板」: the plan panel writes the user's approval record and nothing else of the plan - never the
    /// summary, a step's status or title, the checklist's shape, or a step commit. Those belong to the agent's <c>todo</c> calls.
    /// </summary>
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
    [Fact]
    public void The_app_closure_carries_no_compiler_or_script_executor()
    {
        Assert.Empty(Forbidden(typeof(App).Assembly, ["Microsoft.CodeAnalysis", "Forge.Scripting", "Forge.ScriptExecutor"]));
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

    /// <summary>forge-app-localization 「注册」: the tables are built at compile time, so nothing registers at run time.</summary>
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
    [Fact]
    public void The_app_ships_no_resource_payload()
    {
        Assert.DoesNotContain(
            typeof(Forge.App.Localization.Loc).Assembly.GetManifestResourceNames(),
            static name => name.EndsWith(".resources", StringComparison.Ordinal));
    }

    /// <summary>forge-app 「风格与配色 · 硬规矩」: a key missing from one theme only shows up after switching to it.</summary>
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
    /// forge-app 「风格与配色 · 硬规矩」: colours are defined in <c>Tokens.axaml</c> only. Views and styles never spell a hex
    /// value (an inline shadow included), and C# never spells a colour - neither a hex string nor a constant
    /// <c>Color.FromArgb</c>/<c>FromRgb</c>/<c>FromUInt32</c>/<c>new Color</c> - outside the exceptions that rule names.
    /// </summary>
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
}
