using System.Text;
using System.Text.Json;
using Forge.Verification;

namespace Forge.App.Tests;

/// <summary>Builders and a hand-written process runner for verification tests (no Mock frameworks).</summary>
internal static class VerificationTestSupport
{
    public static string CreateWorkspace(string root, bool unitBoundInFormal = true)
    {
        var workspace = Path.Combine(root, "workspace");
        Write(workspace, "src/Demo/SPEC.md", """
            ---
            id: demo
            type: module-design
            title: Demo
            status: active
            ---

            ## Rules

            - `demo-1` [formal:cscheck] A property holds for all generated inputs.
            - `demo-2` [e2e] The boundary appends one row.
            - `demo-3` [unit] The pure formatter has an exact golden string.
            - `demo-4` [manual] A person checks contrast in both themes.
            """);
        Write(
            workspace,
            "tests/Demo.FormalTests/Demo.FormalTests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(
            workspace,
            "tests/Demo.FormalTests/ContractFormalTests.cs",
            unitBoundInFormal
                ? """
                  public sealed class ContractFormalTests
                  {
                      [Fact]
                      [SpecRule("demo-1")]
                      [SpecRule("demo-3")]
                      public void Generated_property_holds() { Gen.Int.Sample(value => value == value); }
                  }
                  """
                : """
                  public sealed class ContractFormalTests
                  {
                      [Fact]
                      [SpecRule("demo-1")]
                      public void Generated_property_holds() { Gen.Int.Sample(value => value == value); }
                  }
                  """);
        Write(
            workspace,
            "tests/Demo.E2ETests/Demo.E2ETests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(
            workspace,
            "tests/Demo.E2ETests/ContractE2ETests.cs",
            """
            public sealed class ContractE2ETests
            {
                [Fact]
                [SpecRule("demo-2")]
                public void Boundary_appends_one_row() { }
            }
            """);
        Write(
            workspace,
            "tests/Demo.UnitTests/Demo.UnitTests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(
            workspace,
            "tests/Demo.UnitTests/ContractUnitTests.cs",
            """
            public sealed class ContractUnitTests
            {
                [Fact]
                [SpecRule("demo-3")]
                public void Formatter_golden_sample() { }
            }
            """);
        return workspace;
    }

    public static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public static string Read(string root, string relative) =>
        File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    public static string ProjectArgument(VerificationProcessRequest request)
    {
        var arguments = request.Arguments;
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (string.Equals(arguments[index], "--project", StringComparison.Ordinal))
            {
                return arguments[index + 1];
            }
        }

        throw new InvalidOperationException("The verification process request did not contain --project.");
    }

    public static string LayerFromProject(string project) =>
        project.Contains(".FormalTests", StringComparison.Ordinal) ? "formal"
        : project.Contains(".E2ETests", StringComparison.Ordinal) ? "e2e"
        : "unit";

    public static void WriteProbe(VerificationProcessRequest request, params (string Type, string Value)[] entries)
    {
        if (!request.Environment.TryGetValue(VerificationTestProbe.ReceiptVariable, out var path))
        {
            throw new InvalidOperationException("The verification process request has no receipt environment variable.");
        }

        var builder = new StringBuilder();
        foreach (var (type, value) in entries)
        {
            builder.Append("{\"type\":\"").Append(type).Append("\",\"value\":\"")
                .Append(JsonEncodedText.Encode(value)).Append("\"}\n");
        }

        File.WriteAllText(path, builder.ToString());
    }
}

internal sealed class ScriptedVerificationRunner(Func<VerificationProcessRequest, VerificationProcessResult> respond)
    : IVerificationProcessRunner
{
    public List<VerificationProcessRequest> Requests { get; } = [];

    public Task<VerificationProcessResult> RunAsync(VerificationProcessRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }
}
