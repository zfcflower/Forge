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
    private static async Task<ScriptCompilation> CompileAsync(string code, CodeExecutionOptions? options = null) =>
        await new ScriptCodeCompiler().CompileAsync(code, options ?? new CodeExecutionOptions(), CancellationToken.None);

    private const string MissingReferenceNote =
        "Note: run_code compiles against a fixed BCL subset (no #r/#load; System.Net, System.IO, System.Reflection, etc. are blocked by the sandbox). "
        + "Forge script types are the request and helper structs: `Tools.Describe(name)` shows a tool's schema, skill `codemode` lists every constructor when `skill` is available, and a mis-called top-level request prints its signature to copy. "
        + "For other .NET APIs or standalone programs, write a file app and run `dotnet run --file` (skill `csharp-file-apps` when available).";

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
            + "            ^\n"
            + MissingReferenceNote,
            compilation.Error);
    }

    [Fact]
    public async Task Missing_assembly_reference_diagnostic_includes_sandbox_subset_guidance()
    {
        var compilation = await CompileAsync(
            """
            return nameof(System.Net.Http.HttpRequestException);
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS0234", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith(
            "\n" + MissingReferenceNote,
            compilation.Error,
            StringComparison.Ordinal);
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

    [Fact]
    public async Task Top_level_type_declarations_compile_anywhere_and_preserve_trailing_expression()
    {
        var topRecord = await CompileAsync(
            """
            record Hit(string Path, int Line);
            var hit = ParseJson<Hit>("{\"path\":\"a.cs\",\"line\":7}");
            return $"{hit.Path}:{hit.Line}";
            """);
        Assert.True(topRecord.Ok, topRecord.Error);

        var bottomRecordAndClass = await CompileAsync(
            """
            var x = new Pair("a.cs", Mode.Read);
            x.Summary();
            enum Mode { Read, Write }
            record Pair(string Path, Mode Mode)
            {
                public string Summary() => $"{Path}:{Mode}";
            }
            """);
        Assert.True(bottomRecordAndClass.Ok, bottomRecordAndClass.Error);
    }

    [Fact]
    public async Task Errors_and_banned_apis_inside_lifted_type_declarations_report_script_coordinates()
    {
        var compileError = await CompileAsync(
            """
            var x = 1;
            record Bad(int N)
            {
                public int Broken() => "not-an-int";
            }
            """);
        Assert.False(compileError.Ok);
        Assert.Contains("line 4, column 28: CS0029", compileError.Error, StringComparison.Ordinal);

        var bannedApi = await CompileAsync(
            """
            using System.IO;
            class Helper
            {
                public static string Load() => File.ReadAllText("a.cs");
            }
            return Helper.Load();
            """);
        Assert.False(bannedApi.Ok);
        Assert.Contains("line 4, column 36: banned API: System.IO.File.ReadAllText", bannedApi.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return await Tools.Names;")]
    [InlineData("return await Tools.Describe(\"read\");")]
    [InlineData("return await ParseJson<int>(\"1\");")]
    [InlineData("return await ParseJson(\"{\\\"a\\\":1}\");")]
    [InlineData("await Log(\"hi\");")]
    [InlineData("await Cancellation.ThrowIfCancellationRequested();")]
    [InlineData("var r = await Tools.CallAsync(new ReadRequest(\"a.cs\")); return await r.ValueOrThrow();")]
    [InlineData("return Tools.Names();")]
    [InlineData("return await Tools.DescribeAsync(\"read\");")]
    [InlineData("return await ParseJsonAsync<int>(\"1\");")]
    public async Task Sync_helper_misuse_reports_targeted_hint(string code)
    {
        var compilation = await CompileAsync(code);

        Assert.False(compilation.Ok);
        Assert.Contains("remove `await`", compilation.Error, StringComparison.Ordinal);
        Assert.Contains("Tools.Names", compilation.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return await 42;")]
    [InlineData("var s = \"abc\"; return await s;")]
    public async Task Unrelated_await_error_does_not_emit_sync_helper_hint(string code)
    {
        var compilation = await CompileAsync(code);

        Assert.False(compilation.Ok);
        Assert.DoesNotContain("remove `await`", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// The failure that prompted the hint: a request called positionally with a guessed parameter order. Roslyn names only
    /// the argument index and the target type, so the compile error carries the request's structure line the same way a
    /// runtime argument error does — folded when it does not fit one line, and stated once however many arguments failed.
    /// </summary>
    [Fact]
    public async Task A_request_constructor_error_appends_the_requests_structure_once()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new GrepRequest("\\.forge/specs", null, null, null, 20, null, null, null, null, null));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS1503: Argument 4", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith(
            "\nCorrect structure: GrepRequest(\n"
            + "    string pattern,\n"
            + "    string? path = null,\n"
            + "    string? glob = null,\n"
            + "    bool regex = false,\n"
            + "    bool? caseSensitive = null,\n"
            + "    int? context = null,\n"
            + "    int? limit = null,\n"
            + "    bool filesOnly = false,\n"
            + "    int? totalBytes = null,\n"
            + "    bool includeIgnored = false)",
            compilation.Error,
            StringComparison.Ordinal);
        var error = compilation.Error!;
        Assert.Equal(
            error.IndexOf("Correct structure:", StringComparison.Ordinal),
            error.LastIndexOf("Correct structure:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(
        "var r = await Tools.CallAsync(new SkillRequest(42)); return r.ValueOrThrow();",
        "CS1503",
        "\nCorrect structure: SkillRequest(string name)")]
    [InlineData(
        "var r = await Tools.CallAsync(new SkillRequest(nam: \"x\")); return r.ValueOrThrow();",
        "CS1739",
        "\nCorrect structure: SkillRequest(string name)")]
    [InlineData(
        "var r = await Tools.CallAsync(new SkillRequest(\"a\", 2)); return r.ValueOrThrow();",
        "CS1729",
        "\nCorrect structure: SkillRequest(string name)")]
    [InlineData(
        "var r = await Tools.CallAsync(new MessageSessionRequest(\"target\")); return r.ValueOrThrow();",
        "CS7036",
        "\nCorrect structure: MessageSessionRequest(string target, string message)")]
    public async Task Every_request_constructor_argument_fault_appends_its_structure(string code, string diagnostic, string structure)
    {
        var compilation = await CompileAsync(code);

        Assert.False(compilation.Ok);
        Assert.Contains(diagnostic, compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith(structure, compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Only the runtime's own request types get a structure: a script's record that happens to carry a request's name is
    /// its own type, and the table's row would teach the wrong constructor.
    /// </summary>
    [Fact]
    public async Task An_argument_error_on_a_script_owned_type_of_the_same_name_reports_no_request_structure()
    {
        var compilation = await CompileAsync(
            """
            record GrepRequest(int Size);
            return new GrepRequest("big", 2);
            """);

        Assert.False(compilation.Ok);
        Assert.DoesNotContain("Correct structure:", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// The call the diagnostic sits in owns it: a failing nested call inside a request's argument list is that call's
    /// error, not the request's, so the request's structure is not printed either.
    /// </summary>
    [Fact]
    public async Task A_failing_call_inside_a_request_argument_reports_no_request_structure()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new SkillRequest(int.Parse("1", "2").ToString()));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS1503", compilation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Correct structure:", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A call- or creation-valued argument is credited to the call that rejected it, not to the expression written for it:
    /// the receiving request's structure is printed for the wrong type, and an inner request's row is never substituted.
    /// </summary>
    [Fact]
    public async Task A_wrong_type_argument_that_is_a_call_reports_the_receiving_requests_structure()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new SkillRequest(int.Parse("1")));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS1503", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith("\nCorrect structure: SkillRequest(string name)", compilation.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_type_argument_that_is_another_request_reports_only_the_receiving_requests_structure()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new SkillRequest(new ReadRequest("x")));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS1503", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith("\nCorrect structure: SkillRequest(string name)", compilation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Correct structure: ReadRequest", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A request without parameters has nothing to copy: the runtime argument error leaves its structure line out, and the
    /// compile error does the same.
    /// </summary>
    [Fact]
    public async Task A_zero_parameter_request_gets_no_structure_line()
    {
        var compilation = await CompileAsync(
            """
            var request = new SpecValidateRequest(1);
            return request.GetHashCode();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS1729", compilation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Correct structure:", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A long diagnostic list cannot crowd the structure out of the bounded text: the hint bytes are reserved before the
    /// diagnostics are formatted, so the structure line still ends the error even after they were truncated.
    /// </summary>
    [Fact]
    public async Task A_long_diagnostic_list_truncates_diagnostics_but_keeps_the_structure_line()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new GrepRequest("\\.forge/specs", null, null, null, 20, null, null, null, null, null));
            return r.ValueOrThrow();
            """,
            new CodeExecutionOptions { MaxDiagnosticBytes = 700 });

        Assert.False(compilation.Ok);
        Assert.Contains("diagnostics truncated", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith(
            "\nCorrect structure: GrepRequest(\n"
            + "    string pattern,\n"
            + "    string? path = null,\n"
            + "    string? glob = null,\n"
            + "    bool regex = false,\n"
            + "    bool? caseSensitive = null,\n"
            + "    int? context = null,\n"
            + "    int? limit = null,\n"
            + "    bool filesOnly = false,\n"
            + "    int? totalBytes = null,\n"
            + "    bool includeIgnored = false)",
            compilation.Error,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A missing-argument error on a nested method call inside a request's argument list is that call's own error: the
    /// enclosing request was called correctly and gets no structure line.
    /// </summary>
    [Fact]
    public async Task A_nested_call_missing_its_argument_reports_no_request_structure()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new SkillRequest(Tools.Describe()));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS7036", compilation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Correct structure:", compilation.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// An unknown helper type written inside a request's arguments (TodoWriteGroup for TodoWriteGroupRequest) reads the
    /// enclosing request's structure, whose row names the helper type the script surface really carries.
    /// </summary>
    [Fact]
    public async Task An_unknown_type_inside_a_request_creation_reports_the_enclosing_requests_structure()
    {
        var compilation = await CompileAsync(
            """
            var r = await Tools.CallAsync(new TodoWriteRequest(groups: new[] { new TodoWriteGroup("G", new[] { new TodoWriteStep("S") }) }));
            return r.ValueOrThrow();
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS0246", compilation.Error, StringComparison.Ordinal);
        Assert.EndsWith(
            "\nCorrect structure: TodoWriteRequest(IReadOnlyList<TodoWriteGroupRequest> groups)",
            compilation.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_type_outside_a_request_creation_reports_no_request_structure()
    {
        var compilation = await CompileAsync(
            """
            var group = new TodoWriteGroup("G");
            return group;
            """);

        Assert.False(compilation.Ok);
        Assert.Contains("CS0246", compilation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Correct structure:", compilation.Error, StringComparison.Ordinal);
    }
}
