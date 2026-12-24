using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Plugin.Sdk;
using Forge.ScriptRuntime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Forge.Scripting;

/// <summary>One compile attempt: the loadable image and its descriptor on success, a bounded error text on failure.</summary>
public sealed record ScriptCompilation(
    bool Ok,
    byte[]? Image,
    ScriptArtifactDescriptor? Descriptor,
    string? Error);

/// <summary>
/// The script compile service: it turns run_code source into one loadable PE image (embedded PDB, deterministic) whose
/// entry point is <c>Task&lt;object?&gt; (ScriptGlobals, CancellationToken)</c>, together with the
/// <see cref="ScriptArtifactDescriptor"/> the worker re-validates before loading.
/// <para>
/// One instance owns one bounded compilation cache. The worker holds a single instance, so the cache has exactly one
/// owner; the key covers the compile-surface fingerprint (references, imports, compiler settings and the identity of
/// every assembly the script binds to), the source and every execution option that shapes the bounded error text.
/// Failed compilations are cached too, so a malformed script does not re-enter Roslyn.
/// </para>
/// <para>
/// Nothing here runs a script: this module compiles, and it resolves no tool and evaluates no approval.
/// </para>
/// </summary>
public sealed class ScriptCodeCompiler
{
    private const string CompileHeadline = "The script does not compile";

    private const string MissingReferenceHint =
        "Note: run_code compiles against a fixed BCL subset (no #r/#load; System.Net, System.IO, System.Reflection, etc. are blocked by the sandbox). "
        + "For other .NET APIs or standalone programs, write a file app and run `dotnet run --file` (skill `csharp-file-apps`).";

    private const string SyncHelperHint =
        "Note: `Tools.Names` (property, not a method), `Tools.Describe(name)`, `ParseJson<T>(s)` / `ParseJson(s)`, "
        + "`Log(value)`, `ValueOrThrow()`, and `Cancellation.ThrowIfCancellationRequested()` are synchronous — remove `await` and do not add an `Async` suffix. "
        + "Among Forge APIs, only `Tools.CallAsync`, `Tools.CallExternalAsync` and `Tools.WhenAll` need `await` — write `(await Tools.CallAsync(new <Tool>Request(...))).ValueOrThrow()` or `(await Tools.CallExternalAsync(\"name\", new { ... })).ValueOrThrow()`.";

    /// <summary>The namespace every built-in script request struct is declared in.</summary>
    private const string ScriptToolRequestNamespace = "Forge.Scripting.Tools";

    private const string ViolationHeadline =
        "The script touches APIs run_code does not allow (no file, network, process, reflection, environment, threading or unsafe access):";

    private static readonly CSharpParseOptions RegularParseOptions =
        new(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular);

    private static readonly CSharpParseOptions ScriptParseOptions =
        new(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Script);

    private static readonly CSharpCompilationOptions CompilationOptions = new(
        OutputKind.DynamicallyLinkedLibrary,
        optimizationLevel: OptimizationLevel.Release,
        allowUnsafe: false,
        deterministic: true,
        concurrentBuild: false,
        nullableContextOptions: NullableContextOptions.Disable,
        generalDiagnosticOption: ReportDiagnostic.Default,
        warningLevel: 4);

    private static readonly EmitOptions EmitOptions = new(debugInformationFormat: DebugInformationFormat.Embedded);

    // Binding ScriptSurface.References once on a shared base compilation lets every uncached script inherit the
    // already-initialized Roslyn ReferenceManager via WithAssemblyName/AddSyntaxTrees instead of re-binding 18
    // assemblies per compile.
    private static readonly Lazy<CSharpCompilation> BaseCompilation = new(() =>
    {
        var compilation = CSharpCompilation.Create("ForgeScriptBase", references: ScriptSurface.References, options: CompilationOptions);
        _ = compilation.ObjectType;
        return compilation;
    });

    private readonly ScriptCompilationCache cache = new();
    private readonly ConcurrentDictionary<string, CompileFlight<ScriptCompilation>> inFlight = new(StringComparer.Ordinal);
    private int warmedUp;

    /// <summary>
    /// Compiles through the cache. Concurrent calls for one key share a single compile; each caller's cancellation only
    /// cancels its own wait, and the shared compile is cancelled only after every waiter has cancelled. A malformed
    /// script returns a bounded error instead of throwing.
    /// </summary>
    public async Task<ScriptCompilation> CompileAsync(string code, CodeExecutionOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(options);

        var key = CacheKey(code, options);
        if (cache.TryGet(key, out var cached))
        {
            return cached;
        }

        ct.ThrowIfCancellationRequested();

        while (true)
        {
            if (inFlight.TryGetValue(key, out var flight))
            {
                if (flight.TryAttach())
                {
                    try
                    {
                        return await flight.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        flight.Detach();
                    }
                }

                // The previous flight is being abandoned; drop it so the next iteration starts a fresh compile.
                inFlight.TryRemove(KeyValuePair.Create(key, flight));
                continue;
            }

            var candidate = new CompileFlight<ScriptCompilation>();
            if (!inFlight.TryAdd(key, candidate))
            {
                continue;
            }

            _ = RunCompileAsync(this, code, options, key, candidate);
            try
            {
                return await candidate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                candidate.Detach();
            }
        }
    }

    private static async Task RunCompileAsync(
        ScriptCodeCompiler compiler,
        string code,
        CodeExecutionOptions options,
        string key,
        CompileFlight<ScriptCompilation> flight)
    {
        try
        {
            var compiled = await Task.Run(
                () => Compile(code, options, key, flight.Token),
                flight.Token).ConfigureAwait(false);
            compiler.cache.Set(key, compiled, options.CompilationCacheCapacity);
            flight.Complete(compiled);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            flight.Cancel();
        }
        catch (Exception exception)
        {
            flight.Fail(exception);
        }
        finally
        {
            compiler.inFlight.TryRemove(KeyValuePair.Create(key, flight));
        }
    }

    /// <summary>
    /// Primes <see cref="ScriptSurface.References"/> and JIT-compiles Roslyn's parse/bind/rewrite/emit/security-scan
    /// pipeline once in the background without polluting the compilation cache.
    /// </summary>
    public Task WarmUpAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref warmedUp, 1) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            const string probe = "var _ = 0; _";
            var options = new CodeExecutionOptions();
            Compile(probe, options, CacheKey(probe, options), ct);
        }, ct);
    }

    /// <summary>
    /// Every input that can change a compiled script or its cached error text, length-prefixed so neighbouring fields
    /// cannot collide. Tool metadata is deliberately absent: it never reaches the compiler (scripts call tools by name at
    /// run time), and caching it here would carry one request's capabilities into the next.
    /// </summary>
    public static string CacheKey(string code, CodeExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(options);

        using var builder = new Hashing.Builder();
        builder.Add(ScriptSurface.Fingerprint);
        builder.Add(code);
        builder.Add(options.MaxScriptBytes);
        builder.Add(options.MaxConcurrentToolCalls);
        builder.Add(options.MaxResultBytes);
        builder.Add(options.MaxInnerResultBytes);
        builder.Add(options.MaxDiagnosticBytes);
        builder.Add(options.MaxDiagnosticCount);
        builder.Add(options.CompilationCacheCapacity);
        return builder.Finish();
    }

    private static ScriptCompilation Compile(string code, CodeExecutionOptions options, string cacheKey, CancellationToken ct)
    {
        var sourceHash = RequestIdentity.SourceHash(code);

        // The user code is parsed on its own first so the ban list runs before any compilation: #r, #load, unsafe and
        // typeof are refused without the compiler ever being asked to resolve a directive.
        var scanTree = CSharpSyntaxTree.ParseText(
            code,
            ScriptParseOptions,
            ScriptSourceBuilder.SourceFile,
            encoding: null,
            cancellationToken: ct);
        var banned = ScriptSecurityAnalyzer.ScanSyntax(scanTree, options.MaxDiagnosticCount, ct);
        if (banned.Count > 0)
        {
            return Failed(ApiViolationText.Format(ViolationHeadline, banned, options.MaxDiagnosticBytes));
        }

        var assemblyName = "ForgeScript" + cacheKey[..16];
        var scriptRoot = scanTree.GetRoot(ct);
        var optimisticReturn = ScriptSourceBuilder.ShouldOptimisticallyReturnTrailingStatement(scriptRoot);
        var source = ScriptSourceBuilder.Build(code, scriptRoot, returnStatementExpression: optimisticReturn);
        var tree = ParseWrapper(source, ct);
        var compilation = BaseCompilation.Value.WithAssemblyName(assemblyName).AddSyntaxTrees(tree);

        using var image = new MemoryStream(capacity: 16 * 1024);
        var emit = compilation.Emit(image, options: EmitOptions, cancellationToken: ct);

        // If an optimistic return wrapper failed (e.g. a void call, a ref-like type, or a compile error in the script),
        // retry once with the trailing statement kept as a statement so void/ref-like scripts succeed and genuine errors
        // report the exact script diagnostics without wrapper-cast noise.
        if (!emit.Success && optimisticReturn)
        {
            source = ScriptSourceBuilder.Build(code, scriptRoot, returnStatementExpression: false);
            var statementTree = ParseWrapper(source, ct);
            compilation = compilation.ReplaceSyntaxTree(tree, statementTree);
            tree = statementTree;
            image.SetLength(0);
            emit = compilation.Emit(image, options: EmitOptions, cancellationToken: ct);
        }

        var errors = new List<ScriptDiagnostic>(4);
        var total = 0;
        var hasMissingReference = false;
        foreach (var diagnostic in emit.Diagnostics)
        {
            ct.ThrowIfCancellationRequested();
            if (diagnostic.Severity != DiagnosticSeverity.Error)
            {
                continue;
            }

            total++;
            hasMissingReference |= IsMissingReferenceDiagnostic(diagnostic.Id);
            if (errors.Count < options.MaxDiagnosticCount)
            {
                errors.Add(ToScriptDiagnostic(diagnostic));
            }
        }

        if (total > 0 || !emit.Success)
        {
            var message = DiagnosticText.Format(
                string.Create(CultureInfo.InvariantCulture, $"{CompileHeadline} ({total} error(s)):"),
                errors,
                options.MaxDiagnosticCount,
                options.MaxDiagnosticBytes,
                total);
            var semanticModel = compilation.GetSemanticModel(tree);
            var hasSyncHelperHint = NeedsSyncHelperHint(tree, semanticModel, emit.Diagnostics, ct);
            var requestStructures = RequestStructures(tree, semanticModel, emit.Diagnostics, ct);
            if (hasMissingReference || hasSyncHelperHint || requestStructures.Count > 0)
            {
                var withHints = new StringBuilder(message);
                if (hasMissingReference)
                {
                    withHints.Append('\n').Append(MissingReferenceHint);
                }

                if (hasSyncHelperHint)
                {
                    withHints.Append('\n').Append(SyncHelperHint);
                }

                foreach (var structure in requestStructures)
                {
                    withHints.Append('\n').Append(ToolArgumentError.StructureLine(structure));
                }

                message = TextBounds.Truncate(withHints.ToString(), options.MaxDiagnosticBytes, "diagnostics");
            }

            return Failed(message);
        }

        var model = compilation.GetSemanticModel(tree);
        var violations = ScriptSecurityAnalyzer.Analyze(model, options.MaxDiagnosticCount, scanTokens: false, ct);
        if (violations.Count > 0)
        {
            return Failed(ApiViolationText.Format(ViolationHeadline, violations, options.MaxDiagnosticBytes));
        }

        var bytes = image.ToArray();
        var descriptor = new ScriptArtifactDescriptor(
            assemblyName,
            sourceHash,
            cacheKey,
            ScriptArtifact.ContractVersion,
            ScriptArtifact.RuntimeVersion,
            ScriptArtifact.DefaultEntryPointType,
            ScriptArtifact.DefaultEntryPointMethod,
            ScriptArtifact.GlobalsMvid,
            ScriptArtifact.Sha256(bytes),
            bytes.Length);
        return new ScriptCompilation(true, bytes, descriptor, null);
    }

    private static bool IsMissingReferenceDiagnostic(string id) =>
        id is "CS0234" or "CS0246" or "CS0012" or "CS1069";

    private static bool IsRequestConstructorDiagnostic(string id) =>
        id is "CS1503" or "CS1501" or "CS1729" or "CS1739" or "CS7036";

    /// <summary>
    /// The `Correct structure:` rows of every built-in request type whose constructor a reported error rejects: a positional
    /// argument of the wrong type, an unknown named parameter, a wrong argument count or a missing required one. A model that
    /// mis-called <c>new GrepRequest(…)</c> reads the same line a runtime argument error prints, without a second lookup.
    /// The call the diagnostic sits in must be the creation itself (an error in a nested call belongs to that call), and the
    /// created type must come from <see cref="ScriptToolRequestNamespace"/> (a script's own type of the same name gets no
    /// hint). Distinct types stay in first-error order. Runs on the failed-compile branch only, so a compiled script pays
    /// nothing for it.
    /// </summary>
    private static List<string> RequestStructures(
        SyntaxTree tree,
        SemanticModel model,
        ImmutableArray<Diagnostic> diagnostics,
        CancellationToken ct)
    {
        List<string>? structures = null;
        SyntaxNode? root = null;
        foreach (var diagnostic in diagnostics)
        {
            ct.ThrowIfCancellationRequested();
            if (diagnostic.Severity != DiagnosticSeverity.Error ||
                !diagnostic.Location.IsInSource ||
                diagnostic.Location.SourceTree != tree ||
                !IsRequestConstructorDiagnostic(diagnostic.Id))
            {
                continue;
            }

            root ??= tree.GetRoot(ct);
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            // The first call the diagnostic sits in decides the owner: an error inside a nested call's own arguments (or on
            // the nested call itself) is not the request creation's error, however the expression is nested.
            SyntaxNode? owner = node;
            while (owner is not null and not BaseObjectCreationExpressionSyntax and not InvocationExpressionSyntax)
            {
                owner = owner.Parent;
            }

            if (owner is not BaseObjectCreationExpressionSyntax { ArgumentList: not null } creation)
            {
                continue;
            }

            if (model.GetTypeInfo(creation, ct).Type is not INamedTypeSymbol named ||
                named.ContainingNamespace?.ToDisplayString() != ScriptToolRequestNamespace ||
                ToolStructures.OfRequestType(named.Name) is not { } structure)
            {
                continue;
            }

            structures ??= [];
            if (!structures.Contains(structure, StringComparer.Ordinal))
            {
                structures.Add(structure);
            }
        }

        return structures ?? [];
    }

    private static bool NeedsSyncHelperHint(
        SyntaxTree tree,
        SemanticModel model,
        ImmutableArray<Diagnostic> diagnostics,
        CancellationToken ct)
    {
        SyntaxNode? root = null;
        foreach (var diagnostic in diagnostics)
        {
            ct.ThrowIfCancellationRequested();
            if (diagnostic.Severity != DiagnosticSeverity.Error ||
                !diagnostic.Location.IsInSource ||
                diagnostic.Location.SourceTree != tree)
            {
                continue;
            }

            root ??= tree.GetRoot(ct);
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            switch (diagnostic.Id)
            {
                case "CS1061" or "CS4001" or "CS4008":
                    if (node.FirstAncestorOrSelf<AwaitExpressionSyntax>() is { } awaitExpr &&
                        IsSyncHelperAwait(model, awaitExpr.Expression, ct))
                    {
                        return true;
                    }

                    if (diagnostic.Id == "CS1061" &&
                        node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>() is { } member &&
                        IsToolsReceiver(model, member.Expression, ct) &&
                        member.Name.Identifier.ValueText is "DescribeAsync" or "NamesAsync")
                    {
                        return true;
                    }

                    break;

                case "CS1955":
                {
                    var invokedMember = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>()
                        ?? node.FirstAncestorOrSelf<InvocationExpressionSyntax>()?.Expression as MemberAccessExpressionSyntax;
                    if (invokedMember is not null &&
                        IsToolsReceiver(model, invokedMember.Expression, ct) &&
                        invokedMember.Name.Identifier.ValueText == nameof(ToolsFacade.Names))
                    {
                        return true;
                    }

                    break;
                }

                case "CS0103":
                    if (node.FirstAncestorOrSelf<SimpleNameSyntax>() is { Identifier.ValueText: "ParseJsonAsync" or "LogAsync" })
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    private static bool IsSyncHelperAwait(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is MemberAccessExpressionSyntax propertyAccess)
        {
            return IsToolsReceiver(model, propertyAccess.Expression, ct) &&
                propertyAccess.Name.Identifier.ValueText == nameof(ToolsFacade.Names);
        }

        if (expression is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax member =>
                (IsToolsReceiver(model, member.Expression, ct) &&
                 member.Name.Identifier.ValueText is "Describe" or "DescribeAsync" or "NamesAsync")
                || (member.Name.Identifier.ValueText == "ValueOrThrow")
                || (IsCancellationReceiver(model, member.Expression, ct) &&
                    member.Name.Identifier.ValueText == nameof(CancellationToken.ThrowIfCancellationRequested))
                || (member.Name.Identifier.ValueText is "ParseJson" or "ParseJsonAsync" or "Log" &&
                    IsGlobalsReceiver(model, member.Expression, ct)),
            SimpleNameSyntax simple =>
                simple.Identifier.ValueText is "ParseJson" or "ParseJsonAsync" or "Log",
            _ => false,
        };
    }

    private static bool IsToolsReceiver(SemanticModel model, ExpressionSyntax receiver, CancellationToken ct)
    {
        var type = model.GetTypeInfo(receiver, ct).Type;
        if (type is not null && type.TypeKind != TypeKind.Error)
        {
            return type.ToDisplayString() == "Forge.Scripting.ToolsFacade";
        }

        return receiver is IdentifierNameSyntax { Identifier.ValueText: nameof(ScriptGlobals.Tools) };
    }

    private static bool IsCancellationReceiver(SemanticModel model, ExpressionSyntax receiver, CancellationToken ct)
    {
        var type = model.GetTypeInfo(receiver, ct).Type;
        if (type is not null && type.TypeKind != TypeKind.Error)
        {
            return type.ToDisplayString() == "System.Threading.CancellationToken";
        }

        return receiver is IdentifierNameSyntax { Identifier.ValueText: nameof(ScriptGlobals.Cancellation) };
    }

    private static bool IsGlobalsReceiver(SemanticModel model, ExpressionSyntax receiver, CancellationToken ct)
    {
        for (var type = model.GetTypeInfo(receiver, ct).Type; type is not null; type = type.BaseType)
        {
            if (type.ToDisplayString() == "Forge.Scripting.ScriptGlobals")
            {
                return true;
            }
        }

        return false;
    }

    private static ScriptCompilation Failed(string error) =>
        new(false, null, null, error);

    /// <summary>Parses the generated wrapper as a regular (non-script) compilation unit.</summary>
    private static SyntaxTree ParseWrapper(string source, CancellationToken ct) =>
        CSharpSyntaxTree.ParseText(
            SourceText.From(source, Encoding.UTF8),
            RegularParseOptions,
            ScriptSourceBuilder.SourceFile,
            ct);

    private static ScriptDiagnostic ToScriptDiagnostic(Diagnostic diagnostic)
    {
        var inSource = diagnostic.Location.IsInSource;
        var span = inSource
            ? diagnostic.Location.GetMappedLineSpan().StartLinePosition
            : default;
        return new ScriptDiagnostic(
            diagnostic.Id,
            diagnostic.GetMessage(CultureInfo.InvariantCulture).Trim(),
            inSource ? span.Line + 1 : 0,
            inSource ? span.Character + 1 : 0)
        {
            SourceLine = DiagnosticText.LineAt(diagnostic.Location),
        };
    }
}
