using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Forge.Scripting;

/// <summary>One API the run_code whitelist refuses, with 1-based <see cref="Line"/> and <see cref="Column"/> (the
/// script coordinates a <c>#line</c> mapping gives) and, when the walk had the tree, the line it inspected.</summary>
internal readonly record struct ApiViolation(string Description, int Line, int Column)
{
    public string? SourceLine { get; init; }
}

/// <summary>
/// Semantic walk over a compiled script that rejects the members the reference whitelist cannot remove: the
/// core library itself carries <c>System.IO.File</c>, <c>System.Type</c> reflection and threading types.
/// <see cref="ScanSyntax"/> covers the constructs that must be refused before the script is compiled at all
/// (directives, unsafe code, <c>typeof</c>).
/// </summary>
internal static class ScriptSecurityAnalyzer
{
    /// <summary>Namespaces whose types a script may not name. The ban lands where a type or member is bound: a namespace
    /// name on its own — a using directive, or the prefix of a qualified name — grants nothing, so reporting it would refuse
    /// an allowed type that happens to live in a banned namespace.</summary>
    private static readonly string[] BannedNamespaces =
    [
        "System.IO",
        "System.Net",
        "System.Diagnostics",
        "System.Reflection",
        "System.Runtime.InteropServices",
        "System.Runtime.Loader",
        "System.Runtime.CompilerServices",
        "System.Runtime.Remoting",
        "System.Runtime.Serialization",
        "System.Resources",
        "System.Security",
        "System.Configuration",
        "System.Management",
        "System.CodeDom",
        "System.DirectoryServices",
        "System.Xml",
        "System.Data",
        "System.Timers",
        "System.Transactions",
        "System.Windows",
        "Microsoft",
    ];

    /// <summary>A null set bans the type outright; otherwise it lists the only members a script may touch.</summary>
    private static readonly FrozenDictionary<string, FrozenSet<string>?> RestrictedTypes = new Dictionary<string, FrozenSet<string>?>(StringComparer.Ordinal)
    {
        ["System.Environment"] = null,
        ["System.AppContext"] = null,
        ["System.AppDomain"] = null,
        ["System.Activator"] = null,
        ["System.GC"] = null,
        ["System.Console"] = null,
        ["System.IntPtr"] = null,
        ["System.UIntPtr"] = null,
        ["System.TypedReference"] = null,
        ["System.ArgIterator"] = null,
        ["System.RuntimeArgumentHandle"] = null,
        ["System.RuntimeFieldHandle"] = null,
        ["System.RuntimeMethodHandle"] = null,
        ["System.RuntimeTypeHandle"] = null,
        ["System.Type"] = FrozenSet.Create(StringComparer.Ordinal, "Name", "FullName", "Namespace", "ToString", "Equals", "GetHashCode"),
        ["System.Reflection.MemberInfo"] = FrozenSet.Create(StringComparer.Ordinal, "Name", "FullName", "Namespace", "ToString", "Equals", "GetHashCode"),
        ["System.Delegate"] = FrozenSet.Create(StringComparer.Ordinal, "Invoke", "Equals", "GetHashCode", "ToString"),
        ["System.MulticastDelegate"] = FrozenSet.Create(StringComparer.Ordinal, "Invoke", "Equals", "GetHashCode", "ToString"),

        // System.Diagnostics stays banned (Process, Debugger, StackTrace, etc.), while Stopwatch provides pure
        // monotonic timing without touching processes or the environment.
        ["System.Diagnostics.Stopwatch"] = FrozenSet.Create(
            StringComparer.Ordinal,
            ".ctor",
            "Elapsed",
            "ElapsedMilliseconds",
            "ElapsedTicks",
            "Equals",
            "Frequency",
            "GetElapsedTime",
            "GetHashCode",
            "GetTimestamp",
            "IsHighResolution",
            "IsRunning",
            "Reset",
            "Restart",
            "Start",
            "StartNew",
            "Stop",
            "ToString"),

        // System.IO stays a banned namespace, but a path is also just a string: these members only split and join text, so
        // a script can name a file without gaining any file access. Everything that reads the file system or the
        // environment (GetFullPath, GetTempPath, GetRandomFileName) stays out, and File/Directory/FileInfo stay banned by
        // namespace.
        ["System.IO.Path"] = FrozenSet.Create(
            StringComparer.Ordinal,
            "ChangeExtension",
            "Combine",
            "GetDirectoryName",
            "GetExtension",
            "GetFileName",
            "GetFileNameWithoutExtension",
            "GetRelativePath",
            "HasExtension"),

        ["System.Threading.Thread"] = null,
        ["System.Threading.ThreadPool"] = null,
        ["System.Threading.Timer"] = null,
        ["System.Threading.PeriodicTimer"] = null,
        ["System.Threading.WaitHandle"] = null,
        ["System.Threading.Mutex"] = null,
        ["System.Threading.Semaphore"] = null,
        ["System.Threading.EventWaitHandle"] = null,
        ["System.Threading.Tasks.TaskFactory"] = null,
        ["System.Threading.Tasks.TaskScheduler"] = null,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// The compiler assembly is referenced so its types are nameable and refused by the semantic walk instead of silently
    /// disappearing: only the three script-facing types in Forge.ScriptRuntime may be bound; everything else in the
    /// <c>Forge.Scripting</c> namespace is treated as a banned API.
    /// </summary>
    private static readonly FrozenSet<string> ScriptSurfaceTypes = FrozenSet.Create(
        StringComparer.Ordinal,
        "Forge.Scripting.ScriptGlobals",
        "Forge.Scripting.ToolsFacade",
        "Forge.Scripting.ToolCallException");

    /// <summary>
    /// Syntax-only pass; runs before compilation so <c>#r</c>/<c>#load</c>, <c>unsafe</c> and <c>typeof</c> are refused
    /// without the compiler ever trying to read a file.
    /// </summary>
    public static List<ApiViolation> ScanSyntax(SyntaxTree tree, int maxViolations, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var violations = new List<ApiViolation>(2);
        if (maxViolations <= 0)
        {
            return violations;
        }

        var root = tree.GetRoot(ct);
        var reportedUnsafe = false;

        // Only descend into trivia when the tree actually contains directives (#r/#load are structured directive trivia).
        foreach (var item in root.DescendantNodesAndTokensAndSelf(descendIntoTrivia: root.ContainsDirectives))
        {
            ct.ThrowIfCancellationRequested();
            if (violations.Count >= maxViolations)
            {
                break;
            }

            if (item.IsToken)
            {
                if (!reportedUnsafe && item.IsKind(SyntaxKind.UnsafeKeyword))
                {
                    Add(violations, item.AsToken().GetLocation(), "unsafe code is not allowed");
                    reportedUnsafe = true;
                }

                continue;
            }

            if (item.AsNode() is { } node && RejectBySyntax(node) is { } text)
            {
                Add(violations, node.GetLocation(), text);
            }
        }

        return violations;
    }

    public static List<ApiViolation> Analyze(SemanticModel model, int maxViolations, CancellationToken ct) =>
        Analyze(model, maxViolations, scanTokens: true, ct);

    public static List<ApiViolation> Analyze(SemanticModel model, int maxViolations, bool scanTokens, CancellationToken ct) =>
        new Walker(model, maxViolations, scanTokens, ct).Run();

    private static void Add(List<ApiViolation> violations, Location location, string description) =>
        violations.Add(At(location, description));

    /// <summary>Reported position is the mapped one (the script's own coordinates); the excerpt is the line the walk
    /// actually inspected, read from the tree that produced it.</summary>
    private static ApiViolation At(Location location, string description)
    {
        var span = location.GetMappedLineSpan().StartLinePosition;
        return new ApiViolation(description, span.Line + 1, span.Character + 1)
        {
            SourceLine = DiagnosticText.LineAt(location),
        };
    }

    private sealed class Walker(SemanticModel model, int maxViolations, bool scanTokens, CancellationToken ct)
    {
        private readonly List<ApiViolation> violations = new(4);
        private readonly List<(string Api, int Index)> reportedApis = new(4);
        private readonly HashSet<string> messages = new(StringComparer.Ordinal);
        private readonly Dictionary<INamedTypeSymbol, string> fullNames = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<INamespaceSymbol, (string Name, bool IsBanned)> namespaces = new(SymbolEqualityComparer.Default);
        private readonly HashSet<INamedTypeSymbol> safeTypes = new(SymbolEqualityComparer.Default);

        public List<ApiViolation> Run()
        {
            var root = model.SyntaxTree.GetRoot(ct);
            if (scanTokens)
            {
                foreach (var token in root.DescendantTokens())
                {
                    ct.ThrowIfCancellationRequested();
                    if (token.IsKind(SyntaxKind.UnsafeKeyword))
                    {
                        ReportMessage(token.GetLocation(), "unsafe code is not allowed");
                        break;
                    }
                }
            }

            // A using directive names nothing it could reach on its own: binding a type or member is what gives access,
            // and every such binding is still inspected. Skipping the directive subtree is what makes `using System.IO;`
            // compile while the only System.IO members a script may then touch are the ones in RestrictedTypes.
            foreach (var node in root.DescendantNodesAndSelf(static node => node is not UsingDirectiveSyntax))
            {
                ct.ThrowIfCancellationRequested();
                if (violations.Count >= maxViolations)
                {
                    break;
                }

                if (node is UsingDirectiveSyntax)
                {
                    continue;
                }

                if (RejectBySyntax(node) is { } text)
                {
                    ReportMessage(node.GetLocation(), text);
                    continue;
                }

                if (!BindsSymbol(node))
                {
                    continue;
                }

                var symbol = model.GetSymbolInfo(node, ct).Symbol;
                if (symbol is null)
                {
                    if (node is ExpressionSyntax)
                    {
                        Inspect(model.GetTypeInfo(node, ct).Type, node.GetLocation());
                    }

                    continue;
                }

                Inspect(symbol, node.GetLocation());
            }

            return violations;
        }

        private void Inspect(ISymbol? symbol, Location location)
        {
            switch (symbol)
            {
                case null:
                    return;
                case IAliasSymbol alias:
                    Inspect(alias.Target, location);
                    return;
                case ITypeSymbol type:
                    InspectType(type, location);
                    return;
                case IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction }:
                    return;
                case IMethodSymbol method:
                    InspectMember(method, method.Name, location);
                    return;
                case IPropertySymbol property:
                    InspectMember(property, property.Name, location);
                    return;
                case IFieldSymbol field:
                    InspectMember(field, field.Name, location);
                    return;
                case IEventSymbol @event:
                    InspectMember(@event, @event.Name, location);
                    return;
            }
        }

        private void InspectType(ITypeSymbol type, Location location)
        {
            switch (type)
            {
                case IArrayTypeSymbol array:
                    InspectType(array.ElementType, location);
                    return;
                case IPointerTypeSymbol or IFunctionPointerTypeSymbol:
                    Report(location, type.ToDisplayString());
                    return;
                case INamedTypeSymbol named when named.TypeKind != TypeKind.Error:
                    if (!safeTypes.Contains(named))
                    {
                        var full = FullName(named);
                        if (RestrictedRule(named, memberName: null) is { } restriction)
                        {
                            if (restriction)
                            {
                                Report(location, full);
                            }

                            return;
                        }

                        if (IsBannedScriptingType(named))
                        {
                            Report(location, full);
                            return;
                        }

                        if (GetNamespaceInfo(named).IsBanned)
                        {
                            Report(location, full);
                            return;
                        }

                        safeTypes.Add(named);
                    }

                    foreach (var argument in named.TypeArguments)
                    {
                        InspectType(argument, location);
                    }

                    return;
            }
        }

        private void InspectMember(ISymbol member, string name, Location location)
        {
            if (member is IMethodSymbol { MethodKind: MethodKind.Constructor } && member.ContainingType is { } constructed)
            {
                InspectType(constructed, location);
            }

            if (member.ContainingType is not { } owner)
            {
                return;
            }

            if (safeTypes.Contains(owner))
            {
                return;
            }

            var ownerFull = FullName(owner);
            var display = member is IMethodSymbol { MethodKind: MethodKind.Constructor } ? ownerFull : ownerFull + "." + name;
            if (RestrictedRule(owner, name) is { } restriction)
            {
                if (restriction)
                {
                    Report(location, display);
                }

                return;
            }

            if (IsBannedScriptingType(owner))
            {
                Report(location, display);
                return;
            }

            if (GetNamespaceInfo(owner).IsBanned)
            {
                Report(location, display);
                return;
            }

            safeTypes.Add(owner);
        }

        /// <summary>True when the restricted type bans this use, false when it is allowed, null when no rule applies.</summary>
        private bool? RestrictedRule(INamedTypeSymbol type, string? memberName)
        {
            for (var current = type; current is not null; current = current.ContainingType)
            {
                if (!RestrictedTypes.TryGetValue(FullName(current), out var allowed))
                {
                    continue;
                }

                if (allowed is null)
                {
                    return true;
                }

                // An allowed-list entry still lets a script name the type; only members outside the list are banned.
                return memberName is not null && !allowed.Contains(memberName);
            }

            return null;
        }

        private bool IsBannedScriptingType(INamedTypeSymbol type) =>
            GetNamespaceInfo(type).Name.Equals("Forge.Scripting", StringComparison.Ordinal) &&
            !ScriptSurfaceTypes.Contains(FullName(type));

        private (string Name, bool IsBanned) GetNamespaceInfo(INamedTypeSymbol type)
        {
            var ns = type.ContainingNamespace;
            if (ns is null || ns.IsGlobalNamespace)
            {
                return (string.Empty, false);
            }

            if (namespaces.TryGetValue(ns, out var cached))
            {
                return cached;
            }

            var name = ns.ToDisplayString();
            var info = (name, IsBannedNamespace(name));
            namespaces[ns] = info;
            return info;
        }

        private string FullName(INamedTypeSymbol type)
        {
            if (fullNames.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var name = type.Name;
            for (var current = type.ContainingType; current is not null; current = current.ContainingType)
            {
                name = current.Name + "." + name;
            }

            var ns = GetNamespaceInfo(type).Name;
            var computed = ns.Length == 0 ? name : ns + "." + name;
            fullNames[type] = computed;
            return computed;
        }

        private void Report(Location location, string api)
        {
            for (var i = 0; i < reportedApis.Count; i++)
            {
                var (existing, index) = reportedApis[i];
                if (existing.Equals(api, StringComparison.Ordinal) ||
                    existing.StartsWith(api + ".", StringComparison.Ordinal))
                {
                    return;
                }

                if (api.StartsWith(existing + ".", StringComparison.Ordinal))
                {
                    reportedApis[i] = (api, index);
                    var previous = violations[index];
                    violations[index] = previous with { Description = "banned API: " + api };
                    return;
                }
            }

            reportedApis.Add((api, violations.Count));
            violations.Add(At(location, "banned API: " + api));
        }

        private void ReportMessage(Location location, string text)
        {
            if (!messages.Add(text))
            {
                return;
            }

            Add(violations, location, text);
        }
    }

    private static string? RejectBySyntax(SyntaxNode node) => node switch
    {
        TypeOfExpressionSyntax => "typeof is not allowed (reflection)",
        UnsafeStatementSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax or FixedStatementSyntax
            or StackAllocArrayCreationExpressionSyntax => "unsafe code is not allowed",
        ReferenceDirectiveTriviaSyntax => "#r directives are not allowed",
        LoadDirectiveTriviaSyntax => "#load directives are not allowed",
        _ => null,
    };

    private static bool BindsSymbol(SyntaxNode node) => node switch
    {
        IdentifierNameSyntax or GenericNameSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax
            or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or InvocationExpressionSyntax
            or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
            or ElementAccessExpressionSyntax or AttributeSyntax => true,
        _ => false,
    };

    private static bool IsBannedNamespace(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var banned in BannedNamespaces)
        {
            if (name.Equals(banned, StringComparison.Ordinal))
            {
                return true;
            }

            if (name.Length > banned.Length && name[banned.Length] == '.' &&
                name.StartsWith(banned, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Bounded text for whitelist violations: at most <c>maxBytes</c> UTF-8 bytes, one line per violation
/// followed by the source line it points at and a caret, exactly as <see cref="DiagnosticText.Format"/> renders a
/// compiler diagnostic.</summary>
internal static class ApiViolationText
{
    public static string Format(string headline, IReadOnlyList<ApiViolation> violations, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(headline);
        ArgumentNullException.ThrowIfNull(violations);

        var text = new StringBuilder(256 + (violations.Count * 96));
        text.Append(headline);
        foreach (var violation in violations)
        {
            text.Append("\n  line ")
                .Append(violation.Line.ToString(CultureInfo.InvariantCulture))
                .Append(", column ")
                .Append(violation.Column.ToString(CultureInfo.InvariantCulture))
                .Append(": ")
                .Append(violation.Description);
            if (violation.SourceLine is { } sourceLine)
            {
                DiagnosticText.AppendExcerpt(text, sourceLine, violation.Column);
            }
        }

        return TextBounds.Truncate(text.ToString(), maxBytes, "diagnostics");
    }
}
