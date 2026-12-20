using System.Text;
using Forge.App.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Under NativeAOT, interpolating an enum directly into a <c>ZLog*</c> call triggers
/// <c>ZLogger.Internal.EnumDictionary&lt;T&gt;..cctor</c>, which calls <c>GetEnumValues()</c> /
/// <c>Array.CreateInstance(typeof(T), ...)</c> and fails with <see cref="NotSupportedException"/> whenever <c>T[]</c>
/// metadata was trimmed. This guard scans every <c>ZLog*</c> call site in <c>src/Forge.App</c> at test time so no enum
/// interpolation can slip back in, at zero runtime or binary-size cost.
/// </summary>
public sealed class ZLoggerAotGuardTests
{
    private static readonly HashSet<string> ZLogMethods = new(StringComparer.Ordinal)
    {
        "ZLogTrace",
        "ZLogDebug",
        "ZLogInformation",
        "ZLogWarning",
        "ZLogError",
        "ZLogCritical",
    };

    [Fact]
    public void ZLog_interpolations_in_Forge_App_never_pass_enum_values()
    {
        var appSourceDir = FindForgeAppSourceDirectory();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(
                """
                global using global::System;
                global using global::System.Collections.Generic;
                global using global::System.IO;
                global using global::System.Linq;
                global using global::System.Net.Http;
                global using global::System.Threading;
                global using global::System.Threading.Tasks;
                """,
                parseOptions,
                "GlobalUsings.g.cs",
                cancellationToken: TestContext.Current.CancellationToken),
        };
        var filesWithZLog = new List<(string RelativePath, SyntaxTree Tree)>();

        foreach (var path in Directory.EnumerateFiles(appSourceDir, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(appSourceDir, path);
            if (relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(text, parseOptions, path, cancellationToken: TestContext.Current.CancellationToken);
            trees.Add(tree);
            if (text.Contains("ZLog", StringComparison.Ordinal))
            {
                filesWithZLog.Add((relative, tree));
            }
        }

        Assert.NotEmpty(filesWithZLog);

        // Reference all non-Forge.App assemblies already loaded in the test host so external/BCL/Forge.* types bind.
        var references = AppDomain.CurrentDomain
            .GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Where(static a => !string.Equals(a.GetName().Name, "Forge.App", StringComparison.OrdinalIgnoreCase))
            .Select(static a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        var compilation = CSharpCompilation.Create(
            "Forge.App.ZLoggerGuard",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var violations = new List<string>();
        foreach (var (relative, tree) in filesWithZLog)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot(TestContext.Current.CancellationToken);
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var methodName = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => null,
                };

                if (methodName is null || !ZLogMethods.Contains(methodName))
                {
                    continue;
                }

                foreach (var interpolation in invocation.ArgumentList.DescendantNodes().OfType<InterpolationSyntax>())
                {
                    var type = UnwrapNullable(model.GetTypeInfo(interpolation.Expression, TestContext.Current.CancellationToken).Type);
                    if (type?.TypeKind == TypeKind.Enum)
                    {
                        var line = interpolation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        violations.Add(
                            $"{relative}:{line}: {{{interpolation.Expression}}} has enum type '{type.ToDisplayString()}'");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Found enum interpolation(s) in ZLog* calls (unsafe under NativeAOT):\n" + string.Join('\n', violations));
    }

    [Fact]
    public void MemoryGovernor_Name_maps_every_MemoryPressureLevel_to_its_literal_name()
    {
        foreach (var level in Enum.GetValues<MemoryPressureLevel>())
        {
            Assert.Equal(level.ToString(), MemoryGovernor.Name(level));
        }
    }

    [Fact]
    public void PaletteItem_KindName_maps_every_PaletteItemKind_to_its_literal_name()
    {
        foreach (var kind in Enum.GetValues<PaletteItemKind>())
        {
            var item = new PaletteItem
            {
                Source = PaletteSource.Files,
                Kind = kind,
                Title = "probe",
            };
            Assert.Equal(kind.ToString(), item.KindName);
        }
    }

    private static ITypeSymbol? UnwrapNullable(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
            ? nullable.TypeArguments[0]
            : type;

    private static string FindForgeAppSourceDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "Forge.App");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate 'src/Forge.App' above " + AppContext.BaseDirectory);
    }
}
