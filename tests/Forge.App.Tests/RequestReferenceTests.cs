using System.Reflection;
using Forge.App.Skills;
using Forge.Scripting.Tools;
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
        var skill = BuiltInSkills.All.Single(static entry => entry.Name == "codemode");

        var listed = TableRows(skill.Text);
        var compiled = CompiledRows();

        Assert.NotEmpty(listed);
        Assert.Equal(compiled, listed);
    }

    [Fact]
    public void The_request_table_says_patch_and_edit_write_are_model_alternative()
    {
        var skill = BuiltInSkills.All.Single(static entry => entry.Name == "codemode");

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
                var constructor = entry.Type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
                var parameters = constructor.GetParameters().Select(parameter =>
                {
                    var name = TypeName(parameter.ParameterType, nullability.Create(parameter));
                    return parameter.HasDefaultValue
                        ? $"{name} {parameter.Name} = {Literal(parameter.DefaultValue)}"
                        : $"{name} {parameter.Name}";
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
