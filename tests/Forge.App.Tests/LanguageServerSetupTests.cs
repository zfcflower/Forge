using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a discovered server has to be told before it is useful: Roslyn needs the solution or projects named, and
/// typescript-language-server only type-checks JavaScript when asked to.
/// </summary>
public sealed class LanguageServerSetupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-setup-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Touch(string relative)
    {
        var full = Path.Combine(root, Path.Combine(relative.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, string.Empty);
        return full;
    }

    [Fact]
    public void A_solution_at_the_root_wins_over_the_projects_below_it()
    {
        Touch("src/App/App.csproj");
        Touch("Forge.sln");
        var slnx = Touch("Forge.slnx");

        var workspace = RoslynWorkspace.Locate(root);

        Assert.Equal(slnx, workspace.Solution);
        Assert.Empty(workspace.Projects);
    }

    [Fact]
    public void Without_a_solution_the_projects_are_opened_but_build_output_and_hidden_folders_are_skipped()
    {
        var app = Touch("src/App/App.csproj");
        var tests = Touch("tests/App.Tests/App.Tests.csproj");
        Touch("src/App/obj/Generated.csproj");
        Touch("node_modules/pkg/Pkg.csproj");
        Touch(".git/Hidden.csproj");

        var workspace = RoslynWorkspace.Locate(root);

        Assert.Null(workspace.Solution);
        Assert.Equal([app, tests], workspace.Projects);
    }

    [Fact]
    public void Only_the_Roslyn_server_is_recognised_as_needing_a_workspace_to_be_opened()
    {
        Assert.True(RoslynWorkspace.IsRoslyn(new LanguageServerLaunch("dotnet", [@"C:\x\.roslyn\Microsoft.CodeAnalysis.LanguageServer.dll", "--stdio"])));
        Assert.True(RoslynWorkspace.IsRoslyn(new LanguageServerLaunch(Path.Combine("tools", "roslyn-language-server.exe"), ["--stdio"])));
        Assert.False(RoslynWorkspace.IsRoslyn(new LanguageServerLaunch("csharp-ls")));
        Assert.False(RoslynWorkspace.IsRoslyn(new LanguageServerLaunch("node", ["jsonServerMain.js"])));
    }

    [Fact]
    public void Discovered_TypeScript_and_JavaScript_servers_type_check_plain_JavaScript()
    {
        var options = new LanguageServerDiscoveryOptions([], [], command => command == "typescript-language-server" ? "tsls" : null);

        var found = LanguageServerDiscovery.Discover(options);

        Assert.Equal(["typescript", "javascript"], found.Select(server => server.LanguageId));
        foreach (var server in found)
        {
            Assert.Equal(true, (bool?)server.Settings?["implicitProjectConfiguration"]?["checkJs"]);
        }
    }
}
