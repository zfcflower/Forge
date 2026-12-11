using Forge.Plugin.Sdk;
using Forge.Scripting;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The wrapper that turns a script into a method: its own using directives move to the file header and everything else stays
/// in the body, line-mapped so a diagnostic names the line the script wrote - and shows it, with a caret under the
/// column, so the text says what the compiler saw instead of asking the reader to count columns into a nested literal
/// (the escaping of a verbatim string is where that goes wrong). A top-level <c>using var</c> is a
/// <em>statement</em>, not a directive, and must stay in the body - treating it as a directive used to fail the script with
/// two syntax errors pointing at the wrapper.
/// </summary>
public sealed class ScriptSourceMappingTests
{
    private static async Task<ScriptCompilation> CompileAsync(string code) =>
        await new ScriptCodeCompiler().CompileAsync(code, new CodeExecutionOptions(), CancellationToken.None);

    [Fact]
    public async Task A_using_declaration_on_the_first_line_stays_a_statement()
    {
        var compilation = await CompileAsync(
            """
            using var gate = new System.Threading.SemaphoreSlim(2);
            return await Task.FromResult(gate.CurrentCount);
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    [Fact]
    public async Task The_script_s_own_using_directive_still_moves_to_the_header()
    {
        var compilation = await CompileAsync(
            """
            using System.Diagnostics;
            using var gate = new System.Threading.SemaphoreSlim(2);
            return Stopwatch.IsHighResolution ? gate.CurrentCount : 0;
            """);

        Assert.True(compilation.Ok, compilation.Error);
    }

    // forge-scripting/R6
    [Fact]
    public async Task A_compile_error_shows_the_line_it_saw_and_a_caret_under_the_column()
    {
        var compilation = await CompileAsync(
            """
            var total = 1;
            return totalt;
            """);

        Assert.False(compilation.Ok);
        Assert.Equal(
            "The script does not compile (1 error(s)):\n"
            + "  line 2, column 8: CS0103: The name 'totalt' does not exist in the current context\n"
            + "      return totalt;\n"
            + "             ^",
            compilation.Error);
    }

    // forge-scripting/R7
    [Fact]
    public async Task A_banned_api_shows_the_line_under_its_caret_as_well()
    {
        var compilation = await CompileAsync(
            """
            using System.IO;
            return Path.GetFullPath("src");
            """);

        Assert.False(compilation.Ok);
        Assert.EndsWith(
            "\n  line 2, column 8: banned API: System.IO.Path.GetFullPath"
            + "\n      return Path.GetFullPath(\"src\");"
            + "\n             ^",
            compilation.Error,
            StringComparison.Ordinal);
    }

    // forge-scripting/R6
    [Fact]
    public async Task A_diagnostic_on_a_lifted_using_names_the_script_s_own_line()
    {
        var compilation = await CompileAsync(
            """
            using NoSuchNamespace;
            return 1;
            """);

        Assert.False(compilation.Ok);
        Assert.Equal(
            "The script does not compile (1 error(s)):\n"
            + "  line 1, column 7: CS0246: The type or namespace name 'NoSuchNamespace' could not be found (are you missing a using directive or an assembly reference?)\n"
            + "      using NoSuchNamespace;\n"
            + "            ^",
            compilation.Error);
    }

    [Fact]
    public async Task A_compile_error_names_the_line_the_script_wrote()
    {
        var compilation = await CompileAsync(
            """
            return 1;
            var fine = 2;
            this is not C#
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("line 3", compilation.Error, StringComparison.Ordinal);
    }
}
