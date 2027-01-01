using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.Worker.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Forge.ClrWorker;

/// <summary>
/// Compiles a declarative plugin from source and derives its manifest from Roslyn symbols without running any plugin
/// code. Tool input schemas come from strongly typed argument types; unsupported shapes are compile errors rather than
/// silently drifting from the runtime serializer.
/// </summary>
internal static class DeclarativePluginCompiler
{
    private const int MaxSourceChars = 1_048_576;
    private const int MaxDiagnosticCount = 12;
    private const int MaxDiagnosticChars = 4_000;
    private const int MaxSchemaDepth = 6;
    private const int MaxProperties = 64;

    private static readonly string[] ReferenceNames =
    [
        "System.Private.CoreLib",
        "System.Runtime",
        "System.Collections",
        "System.Collections.Concurrent",
        "System.Console",
        "System.Diagnostics.Debug",
        "System.Diagnostics.Process",
        "System.IO.FileSystem",
        "System.IO.FileSystem.Watcher",
        "System.IO.Compression",
        "System.Linq",
        "System.Memory",
        "System.Net.Http",
        "System.Net.Primitives",
        "System.Net.Sockets",
        "System.Runtime.Extensions",
        "System.Runtime.InteropServices",
        "System.Runtime.Numerics",
        "System.Private.Uri",
        "System.Text.Json",
        "System.Text.Encodings.Web",
        "System.Text.RegularExpressions",
        "System.Threading",
        "System.Threading.Tasks",
        "System.Threading.Timer",
        "netstandard",
    ];

    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(CreateReferences, LazyThreadSafetyMode.ExecutionAndPublication);

    public static CompilePluginResponse Compile(CompilePluginRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PluginId))
        {
            return Failure("plugin.compile requires a non-empty pluginId.");
        }

        if (string.IsNullOrWhiteSpace(request.Version))
        {
            return Failure("plugin.compile requires a non-empty version.");
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            return Failure("plugin.compile requires a non-empty C# source file.");
        }

        if (request.Source.Length > MaxSourceChars)
        {
            return Failure($"The plugin source is {request.Source.Length} chars; the limit is {MaxSourceChars}.");
        }

        ct.ThrowIfCancellationRequested();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular);
        var tree = CSharpSyntaxTree.ParseText(
            SourceText.From(request.Source, Encoding.UTF8),
            parseOptions,
            "plugin.cs",
            ct);
        var compilation = CSharpCompilation.Create(
            AssemblyName(request.PluginId),
            [tree],
            References.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false,
                deterministic: true,
                concurrentBuild: false,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Default,
                warningLevel: 4));

        var diagnostics = new List<WorkerDiagnostic>();
        CollectDiagnostics(compilation.GetDiagnostics(ct), diagnostics);
        if (HasErrors(diagnostics))
        {
            return Failed(diagnostics);
        }

        var analyzer = new ManifestAnalyzer(compilation, request, diagnostics, ct);
        var manifest = analyzer.TryBuildManifest();
        if (manifest is null || HasErrors(diagnostics))
        {
            return Failed(diagnostics);
        }

        using var image = new MemoryStream(64 * 1024);
        var emit = compilation.Emit(
            image,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded),
            cancellationToken: ct);
        CollectDiagnostics(emit.Diagnostics, diagnostics);
        if (!emit.Success || HasErrors(diagnostics))
        {
            return Failed(diagnostics);
        }

        var bytes = image.ToArray();
        manifest = manifest with { AssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        return new CompilePluginResponse
        {
            Success = true,
            Diagnostics = Bounded(diagnostics),
            Manifest = manifest,
            Assembly = bytes,
        };
    }

    private static void CollectDiagnostics(IEnumerable<Diagnostic> source, List<WorkerDiagnostic> into)
    {
        foreach (var diagnostic in source)
        {
            if (diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                continue;
            }

            var span = diagnostic.Location.IsInSource ? diagnostic.Location.GetLineSpan() : default(FileLinePositionSpan);
            into.Add(new WorkerDiagnostic
            {
                Severity = diagnostic.Severity == DiagnosticSeverity.Error ? "Error" : "Warning",
                Code = diagnostic.Id,
                Message = diagnostic.GetMessage(CultureInfo.InvariantCulture).Trim(),
                Line = diagnostic.Location.IsInSource ? span.StartLinePosition.Line + 1 : 0,
                Column = diagnostic.Location.IsInSource ? span.StartLinePosition.Character + 1 : 0,
            });
        }
    }

    private static bool HasErrors(List<WorkerDiagnostic> diagnostics) =>
        diagnostics.Exists(static diagnostic => diagnostic.Severity == "Error");

    private static List<WorkerDiagnostic> Bounded(List<WorkerDiagnostic> diagnostics)
    {
        var ordered = diagnostics
            .OrderByDescending(static diagnostic => diagnostic.Severity == "Error")
            .ThenBy(static diagnostic => diagnostic.Line)
            .ThenBy(static diagnostic => diagnostic.Column)
            .ThenBy(static diagnostic => diagnostic.Code, StringComparer.Ordinal)
            .ThenBy(static diagnostic => diagnostic.Message, StringComparer.Ordinal)
            .ToList();
        return ordered.Count <= MaxDiagnosticCount ? ordered : ordered.GetRange(0, MaxDiagnosticCount);
    }

    private static CompilePluginResponse Failure(string message) => new()
    {
        Success = false,
        ErrorText = message,
        Diagnostics = [new WorkerDiagnostic { Severity = "Error", Code = "FORGE000", Message = message }],
    };

    private static CompilePluginResponse Failed(List<WorkerDiagnostic> diagnostics)
    {
        var bounded = Bounded(diagnostics);
        var errorCount = diagnostics.Count(static diagnostic => diagnostic.Severity == "Error");
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"The plugin source does not compile ({errorCount} error(s)):");
        foreach (var diagnostic in bounded)
        {
            text.Append('\n');
            if (diagnostic.Line > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $"plugin.cs({diagnostic.Line},{diagnostic.Column}): ");
            }

            text.Append(CultureInfo.InvariantCulture, $"{diagnostic.Severity.ToLowerInvariant()} {diagnostic.Code}: {diagnostic.Message}");
        }

        var formatted = text.ToString();
        if (formatted.Length > MaxDiagnosticChars)
        {
            formatted = formatted[..MaxDiagnosticChars];
        }

        return new CompilePluginResponse { Success = false, ErrorText = formatted, Diagnostics = bounded };
    }

    private static string AssemblyName(string pluginId)
    {
        var builder = new StringBuilder(pluginId.Length + 12);
        foreach (var c in pluginId)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '.')
            {
                builder.Append(c);
            }
        }

        return builder.Length == 0 ? "ForgePlugin" : "ForgePlugin." + builder;
    }

    private static IReadOnlyList<MetadataReference> CreateReferences()
    {
        // Share Roslyn's metadata references with the script compiler living in the same worker process: a reference
        // keeps the assembly's metadata loaded, so two private copies would double the worker's reference footprint.
        var platform = ReferenceResolver.PlatformAssemblies;
        var references = new List<MetadataReference>(ReferenceNames.Length + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ReferenceNames)
        {
            if (!platform.TryGetValue(name, out var path) || !File.Exists(path))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(path);
            if (seen.Add(fullPath))
            {
                references.Add(ReferenceResolver.Get(fullPath));
            }
        }

        AddContractAssembly(typeof(PluginAttribute).Assembly);
        AddContractAssembly(typeof(ToolSideEffect).Assembly);
        return references;

        void AddContractAssembly(System.Reflection.Assembly assembly)
        {
            var location = assembly.Location;
            if (string.IsNullOrEmpty(location) || !File.Exists(location))
            {
                return;
            }

            var fullPath = Path.GetFullPath(location);
            if (seen.Add(fullPath) && ReferenceResolver.ForAssembly(assembly) is { } reference)
            {
                references.Add(reference);
            }
        }
    }

    private sealed class ManifestAnalyzer(
        CSharpCompilation compilation,
        CompilePluginRequest request,
        List<WorkerDiagnostic> diagnostics,
        CancellationToken ct)
    {
        private readonly CSharpCompilation compilation = compilation;
        private readonly INamedTypeSymbol? pluginAttribute = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginAttribute");
        private readonly INamedTypeSymbol? toolAttribute = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginToolAttribute");
        private readonly INamedTypeSymbol? commandAttribute = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginCommandAttribute");
        private readonly INamedTypeSymbol? parameterAttribute = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginParameterAttribute");
        private readonly INamedTypeSymbol? toolContext = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginToolContext");
        private readonly INamedTypeSymbol? toolResult = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginToolResult");
        private readonly INamedTypeSymbol? commandResult = compilation.GetTypeByMetadataName("Forge.Plugin.Sdk.PluginCommandResult");
        private readonly INamedTypeSymbol? cancellationToken = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
        private readonly INamedTypeSymbol? jsonIgnore = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonIgnoreAttribute");
        private readonly INamedTypeSymbol? jsonPropertyName = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonPropertyNameAttribute");

        public PluginManifest? TryBuildManifest()
        {
            if (pluginAttribute is null || toolAttribute is null || commandAttribute is null || toolContext is null
                || toolResult is null || commandResult is null || cancellationToken is null)
            {
                Add("FORGE001", "The plugin SDK contracts could not be resolved; the worker build is inconsistent.");
                return null;
            }

            var pluginTypes = new List<INamedTypeSymbol>();
            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            {
                if (type.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, pluginAttribute)))
                {
                    pluginTypes.Add(type);
                }
            }

            if (pluginTypes.Count != 1)
            {
                Add("FORGE002", $"A declarative plugin must declare exactly one [Plugin] class; found {pluginTypes.Count}.");
                return null;
            }

            var pluginType = pluginTypes[0];
            if (pluginType.TypeKind != TypeKind.Class || pluginType.IsAbstract || pluginType.IsGenericType || pluginType.ContainingType is not null
                || pluginType.DeclaredAccessibility != Accessibility.Public)
            {
                Add("FORGE003", "The [Plugin] class must be a public, non-abstract, non-generic top-level class.");
                return null;
            }

            if (!pluginType.InstanceConstructors.Any(static ctor => ctor.Parameters.Length == 0 && ctor.DeclaredAccessibility == Accessibility.Public))
            {
                Add("FORGE004", "The [Plugin] class must have a public parameterless constructor.");
                return null;
            }

            var tools = new List<PluginToolManifest>();
            var commands = new List<PluginCommandManifest>();
            var toolNames = new HashSet<string>(StringComparer.Ordinal);
            var commandNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in pluginType.GetMembers().OfType<IMethodSymbol>())
            {
                ct.ThrowIfCancellationRequested();
                if (method.MethodKind != MethodKind.Ordinary || method.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                var tool = method.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, toolAttribute));
                var command = method.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, commandAttribute));
                if (tool is null && command is null)
                {
                    continue;
                }

                if (tool is not null && command is not null)
                {
                    Add("FORGE010", $"Method '{method.Name}' cannot be both [PluginTool] and [PluginCommand].", method);
                    continue;
                }

                if (method.IsGenericMethod)
                {
                    Add("FORGE011", $"Method '{method.Name}' must not be generic.", method);
                    continue;
                }

                if (tool is not null)
                {
                    if (TryReadTool(method, tool, out var manifest))
                    {
                        if (!toolNames.Add(manifest.Name))
                        {
                            Add("FORGE012", $"More than one tool is named '{manifest.Name}'.", method);
                            continue;
                        }

                        tools.Add(manifest);
                    }
                }
                else if (TryReadCommand(method, command!, out var manifest))
                {
                    if (!commandNames.Add(manifest.Name))
                    {
                        Add("FORGE013", $"More than one command is named '{manifest.Name}'.", method);
                        continue;
                    }

                    commands.Add(manifest);
                }
            }

            tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            commands.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            return new PluginManifest
            {
                SchemaVersion = 1,
                PluginId = request.PluginId,
                Version = request.Version,
                EntryTypeName = MetadataTypeName(pluginType),
                Tools = tools,
                Commands = commands,
                Permissions = request.Permissions ?? [],
            };
        }

        private bool TryReadTool(IMethodSymbol method, AttributeData attribute, out PluginToolManifest manifest)
        {
            manifest = null!;
            var name = AttributeText(attribute, 0).Trim();
            if (name.Length == 0)
            {
                Add("FORGE020", $"Tool method '{method.Name}' declares an empty tool name.", method);
                return false;
            }

            if (!IsTaskOf(method.ReturnType, toolResult!))
            {
                Add("FORGE021", $"Tool method '{method.Name}' must return Task<PluginToolResult>.", method);
                return false;
            }

            if (!HasToolSignature(method, out var argumentType))
            {
                Add(
                    "FORGE022",
                    $"Tool method '{method.Name}' must have parameters (TArgs args, PluginToolContext context, CancellationToken ct); TArgs is a public class or record.",
                    method);
                return false;
            }

            var sideEffect = 2;
            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == "SideEffect" && named.Value.Value is int value)
                {
                    sideEffect = value;
                }
            }

            if (sideEffect is < 0 or > 2)
            {
                Add("FORGE023", $"Tool method '{method.Name}' declares an unknown side effect {sideEffect}.", method);
                return false;
            }

            var schema = new SchemaBuilder(this, ct).BuildRoot(argumentType);
            if (schema is null)
            {
                return false;
            }

            manifest = new PluginToolManifest
            {
                Name = name,
                Description = AttributeText(attribute, 1),
                InputSchemaJson = schema.ToJsonString(),
                SideEffect = sideEffect,
                MethodName = method.Name,
                ArgTypeName = MetadataTypeName(argumentType),
            };
            return true;
        }

        private bool TryReadCommand(IMethodSymbol method, AttributeData attribute, out PluginCommandManifest manifest)
        {
            manifest = null!;
            var name = AttributeText(attribute, 0).Trim();
            if (name.Length == 0)
            {
                Add("FORGE030", $"Command method '{method.Name}' declares an empty command name.", method);
                return false;
            }

            if (!IsTaskOf(method.ReturnType, commandResult!))
            {
                Add("FORGE031", $"Command method '{method.Name}' must return Task<PluginCommandResult>.", method);
                return false;
            }

            if (method.Parameters.Length != 3 ||
                method.Parameters[0].Type.SpecialType != SpecialType.System_String ||
                !SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, toolContext) ||
                !SymbolEqualityComparer.Default.Equals(method.Parameters[2].Type, cancellationToken))
            {
                Add(
                    "FORGE032",
                    $"Command method '{method.Name}' must have parameters (string arguments, PluginToolContext context, CancellationToken ct).",
                    method);
                return false;
            }

            manifest = new PluginCommandManifest
            {
                Name = name,
                Description = AttributeText(attribute, 1),
                MethodName = method.Name,
            };
            return true;
        }

        private bool HasToolSignature(IMethodSymbol method, out INamedTypeSymbol argumentType)
        {
            argumentType = null!;
            if (method.Parameters.Length != 3 ||
                !SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, toolContext) ||
                !SymbolEqualityComparer.Default.Equals(method.Parameters[2].Type, cancellationToken) ||
                method.Parameters[0].Type is not INamedTypeSymbol candidate ||
                candidate.TypeKind != TypeKind.Class ||
                candidate.IsAbstract ||
                candidate.IsGenericType ||
                candidate.ContainingType is not null ||
                candidate.DeclaredAccessibility != Accessibility.Public || candidate.SpecialType != SpecialType.None)
            {
                return false;
            }

            argumentType = candidate;
            return true;
        }

        private static bool IsTaskOf(ITypeSymbol type, INamedTypeSymbol expected)
        {
            if (type is not INamedTypeSymbol named ||
                named.Name != "Task" ||
                named.TypeArguments.Length != 1 ||
                named.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks")
            {
                return false;
            }

            return SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], expected);
        }

        private static string AttributeText(AttributeData attribute, int index) =>
            index < attribute.ConstructorArguments.Length && attribute.ConstructorArguments[index].Value is string text
                ? text
                : string.Empty;

        private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol root)
        {
            foreach (var member in root.GetMembers())
            {
                switch (member)
                {
                    case INamespaceSymbol ns:
                        foreach (var type in AllTypes(ns))
                        {
                            yield return type;
                        }

                        break;
                    case INamedTypeSymbol type:
                        yield return type;
                        foreach (var nested in NestedTypes(type))
                        {
                            yield return nested;
                        }

                        break;
                }
            }
        }

        private static IEnumerable<INamedTypeSymbol> NestedTypes(INamedTypeSymbol type)
        {
            foreach (var member in type.GetTypeMembers())
            {
                yield return member;
                foreach (var nested in NestedTypes(member))
                {
                    yield return nested;
                }
            }
        }

        internal static string MetadataTypeName(INamedTypeSymbol type)
        {
            var parts = new Stack<string>();
            for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
            {
                parts.Push(current.Name);
            }

            var @namespace = type.ContainingNamespace;
            var typeName = string.Join('+', parts);
            return @namespace is null || @namespace.IsGlobalNamespace ? typeName : @namespace.ToDisplayString() + "." + typeName;
        }

        internal void Add(string code, string message, ISymbol? symbol = null)
        {
            var line = 0;
            var column = 0;
            if (symbol?.Locations.FirstOrDefault(static location => location.IsInSource) is { IsInSource: true } location)
            {
                var span = location.GetLineSpan();
                line = span.StartLinePosition.Line + 1;
                column = span.StartLinePosition.Character + 1;
            }

            diagnostics.Add(new WorkerDiagnostic { Severity = "Error", Code = code, Message = message, Line = line, Column = column });
        }

        private sealed class SchemaBuilder(ManifestAnalyzer owner, CancellationToken ct)
        {
            public JsonObject? BuildRoot(INamedTypeSymbol type) => BuildObject(type, 0, []);

            private JsonObject? BuildObject(INamedTypeSymbol type, int depth, HashSet<INamedTypeSymbol> path)
            {
                ct.ThrowIfCancellationRequested();
                if (depth > MaxSchemaDepth)
                {
                    owner.Add("FORGE040", $"Argument type '{type.ToDisplayString()}' nests deeper than {MaxSchemaDepth} levels.", type);
                    return null;
                }

                if (!path.Add(type))
                {
                    owner.Add("FORGE041", $"Argument type '{type.ToDisplayString()}' is recursive; recursive schemas are not supported.", type);
                    return null;
                }

                var properties = new JsonObject();
                var required = new SortedSet<string>(StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.Ordinal);
                var count = 0;
                foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
                {
                    if (property.IsStatic || property.IsIndexer || property.GetMethod is null || property.GetMethod.DeclaredAccessibility != Accessibility.Public)
                    {
                        continue;
                    }

                    if (owner.jsonIgnore is not null &&
                        property.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, owner.jsonIgnore)))
                    {
                        continue;
                    }

                    if (++count > MaxProperties)
                    {
                        owner.Add("FORGE042", $"Argument type '{type.ToDisplayString()}' has more than {MaxProperties} properties.", type);
                        return null;
                    }

                    var name = PropertyName(property);
                    if (!names.Add(name))
                    {
                        owner.Add("FORGE043", $"Argument type '{type.ToDisplayString()}' maps two properties to '{name}'.", property);
                        return null;
                    }

                    var schema = BuildType(property.Type, depth + 1, path);
                    if (schema is null)
                    {
                        return null;
                    }

                    foreach (var attribute in property.GetAttributes())
                    {
                        if (owner.parameterAttribute is not null &&
                            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, owner.parameterAttribute) &&
                            AttributeText(attribute, 0) is { Length: > 0 } description)
                        {
                            schema["description"] = description;
                        }
                    }

                    properties[name] = schema;
                    if (!IsOptional(property.Type))
                    {
                        required.Add(name);
                    }
                }

                path.Remove(type);
                if (properties.Count == 0)
                {
                    owner.Add("FORGE044", $"Argument type '{type.ToDisplayString()}' has no public properties.", type);
                    return null;
                }

                var root = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = new JsonArray([.. required.Select(static item => (JsonNode?)JsonValue.Create(item))]),
                    ["additionalProperties"] = false,
                };
                return root;
            }

            private JsonObject? BuildType(ITypeSymbol type, int depth, HashSet<INamedTypeSymbol> path)
            {
                ct.ThrowIfCancellationRequested();
                if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
                {
                    type = nullable.TypeArguments[0];
                }

                if (type is IArrayTypeSymbol array)
                {
                    if (array.Rank != 1 || BuildType(array.ElementType, depth + 1, path) is not { } item)
                    {
                        if (array.Rank != 1)
                        {
                            owner.Add("FORGE045", "Only single-dimensional arrays are supported in tool arguments.", type);
                        }

                        return null;
                    }

                    return new JsonObject { ["type"] = "array", ["items"] = item };
                }

                if (type.SpecialType is not SpecialType.None)
                {
                    return type.SpecialType switch
                    {
                        SpecialType.System_String => new JsonObject { ["type"] = "string" },
                        SpecialType.System_Boolean => new JsonObject { ["type"] = "boolean" },
                        SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16
                            or SpecialType.System_Byte or SpecialType.System_SByte
                            or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64
                            => new JsonObject { ["type"] = "integer" },
                        SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                            => new JsonObject { ["type"] = "number" },
                        _ => Unsupported(type),
                    };
                }

                if (type.TypeKind == TypeKind.Enum)
                {
                    return Unsupported(type);
                }

                if (type is INamedTypeSymbol { IsGenericType: true } generic)
                {
                    var definition = generic.OriginalDefinition.ToDisplayString();
                    if (definition is "System.Collections.Generic.List<T>" or "System.Collections.Generic.IList<T>"
                        or "System.Collections.Generic.IReadOnlyList<T>" or "System.Collections.Generic.ICollection<T>"
                        or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.IEnumerable<T>")
                    {
                        return BuildType(generic.TypeArguments[0], depth + 1, path) is { } item
                            ? new JsonObject { ["type"] = "array", ["items"] = item }
                            : null;
                    }

                    return Unsupported(type);
                }

                if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, ContainingType: null, IsGenericType: false } named &&
                    named.DeclaredAccessibility == Accessibility.Public &&
                    !named.IsAbstract &&
                    named.ContainingAssembly is not null &&
                    SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, owner.compilation.Assembly))
                {
                    return BuildObject(named, depth, path);
                }

                return Unsupported(type);
            }

            private JsonObject? Unsupported(ITypeSymbol type)
            {
                owner.Add("FORGE046", $"Property type '{type.ToDisplayString()}' is not supported in tool arguments.", type);
                return null;
            }

            private static bool IsOptional(ITypeSymbol type) =>
                type.NullableAnnotation == NullableAnnotation.Annotated ||
                type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

            private string PropertyName(IPropertySymbol property)
            {
                if (owner.jsonPropertyName is not null)
                {
                    foreach (var attribute in property.GetAttributes())
                    {
                        if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, owner.jsonPropertyName) &&
                            AttributeText(attribute, 0) is { Length: > 0 } explicitName)
                        {
                            return explicitName;
                        }
                    }
                }

                return JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            }
        }
    }
}
