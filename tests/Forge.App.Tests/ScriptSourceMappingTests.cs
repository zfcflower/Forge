using Forge.Plugin.Sdk;
using Forge.Scripting;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The wrapper that turns a script into a method: its own using directives move to the file header and everything else stays
/// in the body, line-mapped so a diagnostic names the line the script wrote. A top-level <c>using var</c> is a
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
