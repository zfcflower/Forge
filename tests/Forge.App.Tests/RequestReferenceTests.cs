using System.Reflection;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Scripting.Tools;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>codemode</c> skill's request table against the compiled request structs. A model writing <c>new ReadRequest(...)</c>
/// reads that table, so a constructor parameter renamed, added or reordered in code without the table moving would teach the
/// wrong call — and a table row for a type that no longer exists would too. The comparison is the whole row text, so the C#
/// type, the nullability, the default and the order all have to agree.
/// </summary>
public sealed class RequestReferenceTests
{
    [Fact]
    public void The_codemode_request_table_lists_every_compiled_request_struct_with_its_exact_constructor()
    {
        var skill = ForgeBuiltInSkills.All.Single(static entry => entry.Name == "codemode");

        var listed = TableRows(skill.Text);
        var compiled = CompiledRows();

        Assert.NotEmpty(listed);
        Assert.Equal(compiled, listed);
    }

    /// <summary>
    /// A request is a C# type: every property is PascalCase (so <c>request.Pattern</c> exists and an object initializer
    /// reads like the rest of the language) while every constructor and method parameter is camelCase, keeping the schema
    /// name (so <c>new GrepRequest(pattern: "x")</c> stays the documented call). Positional record parameters are both at
    /// once, which is how the properties came to be camelCase and <c>new GrepRequest { Pattern = "x" }</c> became CS0117.
    /// </summary>
    [Fact]
    public void Every_request_property_is_PascalCase_and_every_parameter_is_camelCase()
    {
        var requests = typeof(IScriptToolRequest).Assembly
            .GetTypes()
            .Where(static type => type.IsValueType && type.Name.EndsWith("Request", StringComparison.Ordinal))
            .OrderBy(static type => type.Name, StringComparer.Ordinal)
            .ToList();
        var offenders = new List<string>();

        Assert.NotEmpty(requests);
        foreach (var type in requests)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!char.IsUpper(property.Name[0]))
                {
                    offenders.Add($"{type.Name}.{property.Name} (property)");
                }
            }

            foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                Collect(offenders, type, type.Name, constructor.GetParameters());
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (!method.IsSpecialName)
                {
                    Collect(offenders, type, method.Name, method.GetParameters());
                }
            }
        }

        Assert.Empty(offenders);

        static void Collect(List<string> offenders, Type type, string member, ParameterInfo[] parameters)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.Name is not { Length: > 0 } name || !char.IsLower(name[0]))
                {
                    offenders.Add($"{type.Name}.{member}({parameter.Name}) (parameter)");
                }
            }
        }
    }

    /// <summary>
    /// The shape the reported failure turned on: a request is built either by its constructor (camelCase named
    /// arguments, the schema names) or by an object initializer (PascalCase properties). Both must produce the same
    /// value, and the record equality over those properties must still hold.
    /// </summary>
    [Fact]
    public void A_request_is_built_by_its_constructor_or_by_an_object_initializer()
    {
        var built = new GrepRequest("retryPolicy", path: "src", regex: true, context: 2);
        var initialized = new GrepRequest { Pattern = "retryPolicy", Path = "src", Regex = true, Context = 2 };

        Assert.Equal("retryPolicy", initialized.Pattern);
        Assert.Equal("src", initialized.Path);
        Assert.True(initialized.Regex);
        Assert.Equal(2, initialized.Context);
        Assert.Equal(built, initialized);
    }

    /// <summary>
    /// A script's <c>grep</c> defaults to a regex like the tool does, and a literal search says so in the JSON instead of
    /// relying on a tool-side default that would quietly turn it back into a regex.
    /// </summary>
    [Fact]
    public void A_script_grep_request_defaults_to_regex_and_spells_out_a_literal_search()
    {
        var byDefault = new GrepRequest("alpha|beta");
        Assert.True(byDefault.Regex);
        Assert.DoesNotContain("\"regex\"", Arguments(byDefault), StringComparison.Ordinal);

        var literal = new GrepRequest("alpha|beta", regex: false);
        Assert.False(literal.Regex);
        Assert.Contains("\"regex\":false", Arguments(literal), StringComparison.Ordinal);
    }

    private static string Arguments(IScriptToolRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            request.WriteArguments(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The structure an argument error prints (<see cref="ToolStructures"/>) against the compiled request structs: the
    /// error text is composed in the main program, which holds no reference to the script runtime, so the table is a copy —
    /// and this is what keeps a renamed, added or removed parameter from leaving it behind. The request-type lookup the
    /// compile-error hint uses must reach the same row.
    /// </summary>
    [Fact]
    public void Every_tool_structure_is_its_compiled_request_constructor()
    {
        var nullability = new NullabilityInfoContext();
        var compiled = typeof(IScriptToolRequest).Assembly
            .GetTypes()
            .Where(static type => type.IsValueType && typeof(IScriptToolRequest).IsAssignableFrom(type))
            .OrderBy(static type => type.Name, StringComparer.Ordinal)
            .Select(static type => (Tool: (string)type.GetProperty(nameof(IScriptToolRequest.ToolName))!.GetValue(null)!, Type: type))
            .ToList();
        var mismatches = new List<string>();

        Assert.NotEmpty(compiled);
        foreach (var (tool, type) in compiled)
        {
            var expected = Structure(type, nullability);
            var actual = ToolStructures.Of(tool);
            var byType = ToolStructures.OfRequestType(type.Name);
            if (actual is null || actual != byType || actual != expected)
            {
                mismatches.Add($"{tool}: table [{actual ?? "missing"}] type lookup [{byType ?? "missing"}] vs compiled [{expected}]");
            }
        }

        Assert.Empty(mismatches);
    }

    /// <summary>The constructor as an argument error spells it, keyword parameters included (<c>@base</c>).</summary>
    private static string Structure(Type type, NullabilityInfoContext nullability)
    {
        var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).SingleOrDefault();
        ParameterInfo[] declared = constructor is null ? [] : constructor.GetParameters();
        var parameters = declared.Select(parameter =>
        {
            var name = StructureTypeName(parameter.ParameterType, nullability.Create(parameter));
            return parameter.HasDefaultValue
                ? $"{name} {ParameterName(parameter.Name)} = {Literal(parameter.DefaultValue)}"
                : $"{name} {ParameterName(parameter.Name)}";
        });
        return $"{type.Name}({string.Join(", ", parameters)})";
    }

    /// <summary>A parameter as C# spells it at a call site: a reserved keyword keeps its <c>@</c> prefix.</summary>
    private static string ParameterName(string? name) =>
        name is null ? string.Empty : SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    private static string StructureTypeName(Type type, NullabilityInfo info)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if ((underlying ?? type) == typeof(StringOrArray))
        {
            var nullable = underlying is not null || info.ReadState == NullabilityState.Nullable;
            return nullable ? "StringOrArray?" : "StringOrArray";
        }

        return TypeName(type, info);
    }
    [Fact]
    public void The_request_table_says_patch_and_edit_write_are_model_alternative()
    {
        var skill = ForgeBuiltInSkills.All.Single(static entry => entry.Name == "codemode");

        Assert.Contains("`patch` and `edit`/`write` are model-alternative", skill.Text, StringComparison.Ordinal);
    }

    /// <summary>The rows of the <c>## Built-in request reference</c> table, in the order the skill lists them.</summary>
    private static List<string> TableRows(string text)
    {
        var lines = text.Split('\n').Select(static line => line.TrimEnd('\r')).ToList();
        var heading = lines.FindIndex(static line => line == "## Built-in request reference");
        Assert.True(heading >= 0, "the codemode skill has no '## Built-in request reference' section");

        var rows = new List<string>();
        foreach (var line in lines.Skip(heading + 1))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                break;
            }

            if (line.StartsWith("| `", StringComparison.Ordinal))
            {
                rows.Add(line);
            }
        }

        return rows;
    }

    /// <summary>One row per request struct, rendered from the type itself exactly as the skill spells it.</summary>
    private static List<string> CompiledRows()
    {
        var nullability = new NullabilityInfoContext();
        return typeof(IScriptToolRequest).Assembly
            .GetTypes()
            .Where(static type => type.IsValueType && typeof(IScriptToolRequest).IsAssignableFrom(type))
            .Select(static type => (Type: type, Tool: (string)type.GetProperty(nameof(IScriptToolRequest.ToolName))!.GetValue(null)!))
            .OrderBy(static entry => entry.Tool, StringComparer.Ordinal)
            .Select(entry =>
            {
                // A request with no parameters declares no constructor of its own: a struct keeps its implicit
                // parameterless one, and the row reads "none" exactly as the empty parameter list did.
                var constructor = entry.Type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).SingleOrDefault();
                ParameterInfo[] declared = constructor is null ? [] : constructor.GetParameters();
                var parameters = declared.Select(parameter =>
                {
                    var name = TypeName(parameter.ParameterType, nullability.Create(parameter));
                    return parameter.HasDefaultValue
                        ? $"{name} {ParameterName(parameter.Name)} = {Literal(parameter.DefaultValue)}"
                        : $"{name} {ParameterName(parameter.Name)}";
                });
                var signature = string.Join(", ", parameters);
                return $"| `{entry.Tool}` | `{entry.Type.Name}` | {(signature.Length == 0 ? "none" : $"`{signature}`")} |";
            })
            .ToList();
    }

    private static string Literal(object? value) => value switch
    {
        null => "null",
        bool flag => flag ? "true" : "false",
        _ => value.ToString() ?? "null",
    };

    private static string TypeName(Type type, NullabilityInfo info)
    {
        var nullableValue = Nullable.GetUnderlyingType(type);
        var core = CoreType(nullableValue ?? type, info);
        return nullableValue is not null || info.ReadState == NullabilityState.Nullable ? core + "?" : core;
    }

    private static string CoreType(Type type, NullabilityInfo info) => type switch
    {
        _ when type == typeof(string) => "string",
        _ when type == typeof(int) => "int",
        _ when type == typeof(bool) => "bool",
        _ when type == typeof(StringOrArray) => "StringOrArray",
        _ when type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) =>
            $"IReadOnlyList<{TypeName(type.GetGenericArguments()[0], info.GenericTypeArguments[0])}>",
        _ when type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>) =>
            $"IReadOnlyDictionary<{TypeName(type.GetGenericArguments()[0], info.GenericTypeArguments[0])}, {TypeName(type.GetGenericArguments()[1], info.GenericTypeArguments[1])}>",
        _ => type.Name,
    };
}
