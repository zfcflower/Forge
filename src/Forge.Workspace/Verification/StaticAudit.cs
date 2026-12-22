using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Forge.Abstractions;
using Forge.IO;
using Forge.Logging;

namespace Forge.Workspace;

/// <summary>One structured <c>[SpecRule("id")]</c> binding found in a verification layer project.</summary>
public sealed record RuleBinding(string RuleId, VerificationTestLayer Layer, string Path);

/// <summary>The static anti-cheat, layer-routing and traceability result before any tests are executed.</summary>
public sealed record StaticAuditResult(
    IReadOnlyList<VerificationDiagnostic> Diagnostics,
    IReadOnlyList<RuleBinding> Bindings,
    int RulesTotal,
    int RulesCovered,
    IReadOnlyList<string> Gaps);

/// <summary>Mode-aware static checks and structured rule-to-layer traceability.</summary>
public static partial class StaticAudit
{
    [GeneratedRegex(@"\[\s*SpecRule\s*\(\s*""(?<id>[^""]+)""\s*\)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex SpecRuleAttribute();

    [GeneratedRegex(@"InternalsVisibleTo\s*\(\s*""(?<name>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex InternalsAttribute();

    [GeneratedRegex(@"\[\s*(?:Fact|Theory)\b[^\]]*\]", RegexOptions.CultureInvariant)]
    private static partial Regex TestMethodAttribute();

    [GeneratedRegex(@"\bSkip(?:When|Unless)?\s*=", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SkipArgument();

    [GeneratedRegex(@"\[\s*(?:InlineData|MemberData|ClassData)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TheoryDataAttribute();

    [GeneratedRegex(@"\b(?:CsCheck|Gen|Check|Sample|Coyote|Z3|Solver|Dafny)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FormalEngineToken();

    [GeneratedRegex(@"\bnew\s+(?:Sqlite\w*(?:Store|Registry)|ReviewStore|FileArtifactStore)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex E2eBypass();

    public static StaticAuditResult Audit(string workspaceRoot, VerificationPolicy policy, SpecAuditResult spec, WorkspaceScan? scan = null)
    {
        scan ??= WorkspaceFiles.Discover(workspaceRoot);
        var diagnostics = new List<VerificationDiagnostic>();
        var files = WorkspaceFiles.Enumerate(scan.Root);
        // Cache text and parsed test methods for layered/build files so multi-pass static checks never re-read or
        // re-strip the same file during one audit.
        var fileTextCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var testMethodsCache = new Dictionary<string, IReadOnlyList<TestMethod>>(StringComparer.OrdinalIgnoreCase);

        CheckMockPackages(scan, files, fileTextCache, diagnostics);
        CheckInternalVisibility(scan, policy, files, fileTextCache, diagnostics);
        foreach (var project in scan.FormalProjects)
        {
            CheckFormalProject(scan, project, files, fileTextCache, testMethodsCache, diagnostics);
        }

        foreach (var project in scan.E2EProjects)
        {
            CheckE2eProject(scan, project, files, fileTextCache, diagnostics);
        }

        var bindings = ScanBindings(scan, files, fileTextCache, testMethodsCache);
        var catalog = new Dictionary<string, SpecRuleInfo>(StringComparer.Ordinal);
        foreach (var rule in spec.Rules)
        {
            catalog.TryAdd(rule.RuleId, rule);
        }

        var boundLayers = new Dictionary<string, HashSet<VerificationTestLayer>>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (!catalog.ContainsKey(binding.RuleId))
            {
                diagnostics.Add(new VerificationDiagnostic(
                    "unknown-rule-binding",
                    $"Test binding cites '{binding.RuleId}', which is not an active Spec rule.",
                    binding.RuleId,
                    binding.Path));
                continue;
            }

            if (!boundLayers.TryGetValue(binding.RuleId, out var layers))
            {
                layers = [];
                boundLayers[binding.RuleId] = layers;
            }

            layers.Add(binding.Layer);
        }

        var total = 0;
        var covered = 0;
        var gaps = new List<string>();
        foreach (var rule in spec.Rules)
        {
            if (rule.Tag == SpecRuleTag.Manual)
            {
                continue;
            }

            total++;
            var layers = boundLayers.GetValueOrDefault(rule.RuleId) ?? [];
            var satisfied = IsSatisfied(rule.Tag, policy.Mode, layers);
            if (satisfied)
            {
                covered++;
                continue;
            }

            gaps.Add(rule.RuleId);
            if (!policy.RequireFullTraceability)
            {
                continue;
            }

            if (layers.Count == 0)
            {
                diagnostics.Add(new VerificationDiagnostic(
                    "missing-rule-binding",
                    $"Rule '{rule.RuleId}' [{SpecRuleTags.Name(rule.Tag)}] has no [SpecRule] binding in {DescribeRequirement(rule.Tag, policy.Mode)}.",
                    rule.RuleId,
                    rule.Path));
            }
            else
            {
                diagnostics.Add(new VerificationDiagnostic(
                    "wrong-rule-layer",
                    $"Rule '{rule.RuleId}' [{SpecRuleTags.Name(rule.Tag)}] is bound only in {DescribeLayers(layers)}; it must be bound in {DescribeRequirement(rule.Tag, policy.Mode)}.",
                    rule.RuleId,
                    rule.Path));
            }
        }

        return new StaticAuditResult(diagnostics, bindings, total, covered, gaps);
    }

    public static bool IsSatisfied(SpecRuleTag tag, VerificationMode mode, IReadOnlySet<VerificationTestLayer> layers) => tag switch
    {
        SpecRuleTag.Manual => true,
        SpecRuleTag.Invariant => layers.Contains(VerificationTestLayer.Formal) && layers.Contains(VerificationTestLayer.E2E),
        SpecRuleTag.FormalCsCheck or SpecRuleTag.FormalCoyote or SpecRuleTag.FormalZ3 or SpecRuleTag.FormalDafny =>
            layers.Contains(VerificationTestLayer.Formal),
        SpecRuleTag.E2E => layers.Contains(VerificationTestLayer.E2E),
        SpecRuleTag.Unit when mode == VerificationMode.Hybrid => layers.Contains(VerificationTestLayer.Unit),
        SpecRuleTag.Unit => layers.Contains(VerificationTestLayer.Formal) || layers.Contains(VerificationTestLayer.E2E),
        _ => false,
    };

    private static void CheckMockPackages(
        WorkspaceScan scan,
        IReadOnlyList<(string Relative, string FullPath)> files,
        Dictionary<string, string?> fileTextCache,
        List<VerificationDiagnostic> diagnostics)
    {
        foreach (var project in scan.Projects)
        {
            foreach (var package in project.PackageReferences)
            {
                if (WorkspaceFiles.IsForbiddenMockPackage(package))
                {
                    diagnostics.Add(new VerificationDiagnostic(
                        "mock-framework",
                        $"Project '{project.Name}' references forbidden Mock framework '{package}'.",
                        Path: project.RelativePath));
                }
            }
        }

        foreach (var (relative, fullPath) in files)
        {
            if (!relative.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                && !relative.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = ReadTextCached(fullPath, fileTextCache);
            if (text is null || !text.Contains("PackageReference", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var package in PackagesInBuildFile(relative, text))
            {
                if (WorkspaceFiles.IsForbiddenMockPackage(package))
                {
                    diagnostics.Add(new VerificationDiagnostic(
                        "mock-framework",
                        $"Build configuration '{relative}' references forbidden Mock framework '{package}'.",
                        Path: relative));
                }
            }
        }
    }

    private static IReadOnlyList<string> PackagesInBuildFile(string relative, string text)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(text);
        }
        catch (XmlException exception)
        {
            ForgeLog.Warn("verification", $"build configuration '{relative}' could not be parsed for Mock framework references.", exception);
            return [];
        }

        var packages = new List<string>();
        foreach (var element in document.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "PackageReference", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var include = element.Attribute("Include")?.Value;
            if (!string.IsNullOrWhiteSpace(include))
            {
                packages.Add(include.Trim());
            }
        }

        return packages;
    }

    private static void CheckInternalVisibility(
        WorkspaceScan scan,
        VerificationPolicy policy,
        IReadOnlyList<(string Relative, string FullPath)> files,
        Dictionary<string, string?> fileTextCache,
        List<VerificationDiagnostic> diagnostics)
    {
        var restricted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in scan.Projects)
        {
            var include = project.Kind is VerificationProjectKind.Specs or VerificationProjectKind.FormalTests or VerificationProjectKind.E2ETests or VerificationProjectKind.UnitTests
                || (policy.Mode == VerificationMode.FormalE2E
                    && project.IsTestProject
                    && !(project.Kind == VerificationProjectKind.LegacyTest && policy.ExemptLegacyUnitTests));
            if (include)
            {
                restricted.Add(project.Name);
                restricted.Add(project.AssemblyName);
            }
        }

        if (restricted.Count == 0)
        {
            return;
        }

        foreach (var project in scan.Projects)
        {
            foreach (var target in project.InternalsVisibleTo)
            {
                if (restricted.Contains(target))
                {
                    diagnostics.Add(new VerificationDiagnostic(
                        "internal-visibility",
                        $"Project '{project.Name}' exposes internals to restricted verification project '{target}'.",
                        Path: project.RelativePath));
                }
            }
        }

        // Precompute normalized prefixes of layered projects so only files reused by later passes are retained in fileTextCache.
        var layeredPrefixes = new List<string>();
        foreach (var project in scan.Projects)
        {
            if (project.Layer is not null)
            {
                var prefix = WorkspacePath.NormalizeRelative(project.Directory).Trim('/', ' ');
                if (prefix.Length > 0)
                {
                    layeredPrefixes.Add(prefix);
                }
            }
        }

        foreach (var (relative, fullPath) in files)
        {
            var isCs = relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            if (!isCs
                && !relative.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                && !relative.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? text;
            if (!isCs || IsUnderAnyPrefix(relative, layeredPrefixes))
            {
                text = ReadTextCached(fullPath, fileTextCache);
            }
            else
            {
                text = ReadText(fullPath);
            }

            if (text is null || !text.Contains("InternalsVisibleTo", StringComparison.Ordinal))
            {
                continue;
            }

            var code = SourceText.StripComments(text);
            var nonCode = SourceText.StripNonCode(text);
            foreach (Match match in InternalsAttribute().Matches(code))
            {
                if (!IsCodeMatch(nonCode, match))
                {
                    continue;
                }

                var target = TrimAssemblyName(match.Groups["name"].Value);
                if (restricted.Contains(target))
                {
                    diagnostics.Add(new VerificationDiagnostic(
                        "internal-visibility",
                        $"Source '{relative}' exposes internals to restricted verification project '{target}'.",
                        Path: relative));
                }
            }
        }
    }

    private static void CheckFormalProject(
        WorkspaceScan scan,
        VerificationProjectInfo project,
        IReadOnlyList<(string Relative, string FullPath)> files,
        Dictionary<string, string?> fileTextCache,
        Dictionary<string, IReadOnlyList<TestMethod>> testMethodsCache,
        List<VerificationDiagnostic> diagnostics)
    {
        foreach (var (relative, fullPath) in WorkspaceFiles.ProjectFiles(scan, project, files))
        {
            if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = ReadTextCached(fullPath, fileTextCache);
            if (text is null)
            {
                continue;
            }

            var methods = GetTestMethodsCached(fullPath, text, testMethodsCache);
            foreach (var method in methods)
            {
                if (method.ReducedRegression || FormalEngineToken().IsMatch(method.Body))
                {
                    continue;
                }

                diagnostics.Add(new VerificationDiagnostic(
                    "fake-formal-test",
                    $"Formal test method in '{relative}' neither calls CsCheck/Coyote/Z3 nor carries [ReducedRegression].",
                    Path: relative));
            }
        }
    }

    private static void CheckE2eProject(
        WorkspaceScan scan,
        VerificationProjectInfo project,
        IReadOnlyList<(string Relative, string FullPath)> files,
        Dictionary<string, string?> fileTextCache,
        List<VerificationDiagnostic> diagnostics)
    {
        foreach (var (relative, fullPath) in WorkspaceFiles.ProjectFiles(scan, project, files))
        {
            if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = ReadTextCached(fullPath, fileTextCache);
            if (text is null)
            {
                continue;
            }

            var code = SourceText.StripNonCode(text);
            if (E2eBypass().IsMatch(code))
            {
                diagnostics.Add(new VerificationDiagnostic(
                    "e2e-bypass",
                    $"E2E test '{relative}' constructs an internal store/repository directly instead of driving the public host entry.",
                    Path: relative));
            }
        }
    }

    private static IReadOnlyList<RuleBinding> ScanBindings(
        WorkspaceScan scan,
        IReadOnlyList<(string Relative, string FullPath)> files,
        Dictionary<string, string?> fileTextCache,
        Dictionary<string, IReadOnlyList<TestMethod>> testMethodsCache)
    {
        var bindings = new List<RuleBinding>();
        foreach (var project in scan.Projects)
        {
            if (project.Layer is not { } layer)
            {
                continue;
            }

            foreach (var (relative, fullPath) in WorkspaceFiles.ProjectFiles(scan, project, files))
            {
                if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = ReadTextCached(fullPath, fileTextCache);
                if (text is null || !text.Contains("SpecRule", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var method in GetTestMethodsCached(fullPath, text, testMethodsCache))
                {
                    foreach (var ruleId in method.RuleIds)
                    {
                        bindings.Add(new RuleBinding(ruleId, layer, relative));
                    }
                }
            }
        }

        return bindings;
    }

    private static bool IsCodeMatch(string nonCode, Match match) => IsCodeMatch(nonCode, match.Index, match.Length);

    private static bool IsCodeMatch(string nonCode, int index, int length)
    {
        for (var cursor = index; cursor < index + length; cursor++)
        {
            if (!char.IsWhiteSpace(nonCode[cursor]))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<TestMethod> GetTestMethodsCached(
        string fullPath,
        string source,
        Dictionary<string, IReadOnlyList<TestMethod>> cache)
    {
        if (!cache.TryGetValue(fullPath, out var methods))
        {
            methods = TestMethods(source);
            cache[fullPath] = methods;
        }

        return methods;
    }

    private static IReadOnlyList<TestMethod> TestMethods(string source)
    {
        if (!source.Contains("Fact", StringComparison.Ordinal) && !source.Contains("Theory", StringComparison.Ordinal))
        {
            return [];
        }

        var code = SourceText.StripComments(source);
        var nonCode = SourceText.StripNonCode(source);
        var methods = new List<TestMethod>();
        foreach (Match attribute in TestMethodAttribute().Matches(code))
        {
            if (!IsCodeMatch(nonCode, attribute))
            {
                continue;
            }

            var open = -1;
            var expression = false;
            for (var index = attribute.Index + attribute.Length; index < code.Length; index++)
            {
                var character = code[index];
                if (character == ';')
                {
                    break;
                }

                if (character == '{')
                {
                    open = index;
                    break;
                }

                if (character == '=' && index + 1 < code.Length && code[index + 1] == '>')
                {
                    open = index;
                    expression = true;
                    break;
                }
            }

            if (open < 0)
            {
                continue;
            }

            var declarationStart = Math.Max(0, LastDelimiter(code, attribute.Index) + 1);
            var declaration = code[declarationStart..open];
            var declarationNonCode = nonCode[declarationStart..open];
            var reduced = declaration.Contains("ReducedRegression", StringComparison.Ordinal);
            var skipped = SkipArgument().IsMatch(attribute.Value);
            var isTheory = attribute.Value.Contains("Theory", StringComparison.Ordinal);
            var executable = !skipped && (!isTheory || TheoryDataAttribute().IsMatch(declaration));
            var ruleIds = new List<string>();
            foreach (Match rule in SpecRuleAttribute().Matches(declaration))
            {
                if (!executable || !IsCodeMatch(declarationNonCode, rule))
                {
                    continue;
                }

                var ruleId = rule.Groups["id"].Value.Trim();
                if (ruleId.Length > 0)
                {
                    ruleIds.Add(ruleId);
                }
            }

            var body = string.Empty;
            if (expression)
            {
                var semicolon = nonCode.IndexOf(';', open + 2);
                if (semicolon > open)
                {
                    body = nonCode[(open + 2)..semicolon];
                }
            }
            else
            {
                var depth = 0;
                var end = -1;
                for (var index = open; index < nonCode.Length; index++)
                {
                    if (nonCode[index] == '{')
                    {
                        depth++;
                    }
                    else if (nonCode[index] == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            end = index;
                            break;
                        }
                    }
                }

                if (end > open)
                {
                    body = nonCode[(open + 1)..end];
                }
            }

            methods.Add(new TestMethod(reduced, body, ruleIds));
        }

        return methods;
    }

    private static int LastDelimiter(string code, int before)
    {
        for (var index = before - 1; index >= 0; index--)
        {
            if (code[index] is '}' or ';' or '{')
            {
                return index;
            }
        }

        return -1;
    }

    private static string DescribeRequirement(SpecRuleTag tag, VerificationMode mode) => tag switch
    {
        SpecRuleTag.Invariant => "both FormalTests and E2ETests",
        SpecRuleTag.E2E => "E2ETests",
        SpecRuleTag.Unit when mode == VerificationMode.Hybrid => "UnitTests",
        SpecRuleTag.Unit => "FormalTests or E2ETests (unit layer is disabled in Formal+E2E)",
        SpecRuleTag.Manual => "no automated layer",
        _ => "FormalTests",
    };

    private static string DescribeLayers(IReadOnlySet<VerificationTestLayer> layers)
    {
        var names = new StringBuilder();
        foreach (var layer in layers.OrderBy(static layer => layer))
        {
            if (names.Length > 0)
            {
                names.Append(", ");
            }

            names.Append(layer switch
            {
                VerificationTestLayer.Formal => "FormalTests",
                VerificationTestLayer.E2E => "E2ETests",
                _ => "UnitTests",
            });
        }

        return names.ToString();
    }

    private static string TrimAssemblyName(string value)
    {
        var comma = value.IndexOf(',');
        return (comma >= 0 ? value[..comma] : value).Trim();
    }

    private static bool IsUnderAnyPrefix(string relative, List<string> prefixes)
    {
        var span = relative.AsSpan().TrimStart('/');
        for (var i = 0; i < prefixes.Count; i++)
        {
            if (VerificationPaths.IsUnderNormalizedPrefix(span, prefixes[i].AsSpan()))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadTextCached(string fullPath, Dictionary<string, string?> cache)
    {
        if (!cache.TryGetValue(fullPath, out var text))
        {
            text = ReadText(fullPath);
            cache[fullPath] = text;
        }

        return text;
    }

    private static string? ReadText(string fullPath)
    {
        try
        {
            return File.ReadAllText(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private readonly record struct TestMethod(bool ReducedRegression, string Body, IReadOnlyList<string> RuleIds);
}
