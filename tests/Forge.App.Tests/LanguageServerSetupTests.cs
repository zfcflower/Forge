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
        var full = Path.Combine([root, .. relative.Split('/')]);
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
    public void A_server_missing_from_PATH_is_found_in_the_global_npm_folders()
    {
        // npm install -g writes the command into a folder the desktop launcher's PATH
        // need not contain. Without this lookup such a server is installed and still reported as missing.
        var npm = Path.Combine(root, "npm");
        Directory.CreateDirectory(npm);
        var shim = Touch("npm/typescript-language-server");

        var options = new LanguageServerDiscoveryOptions([], [], _ => null, [npm]);

        var found = LanguageServerDiscovery.Discover(options);

        // The command is looked up under its own name: a global npm install writes a shim named after the package's bin.
        var typescript = Assert.Single(found, server => server.LanguageId == "typescript");
        Assert.Equal(shim, typescript.Server.Command);
        Assert.Equal("npm", typescript.Origin);
    }

    [Fact]
    public void PATH_wins_over_the_global_npm_folders_for_the_same_command()
    {
        var npm = Path.Combine(root, "npm");
        Directory.CreateDirectory(npm);
        Touch("npm/typescript-language-server");
        var onPath = Touch("bin/typescript-language-server");

        var options = new LanguageServerDiscoveryOptions(
            [],
            [],
            command => command == "typescript-language-server" ? onPath : null,
            [npm]);

        var typescript = Assert.Single(LanguageServerDiscovery.Discover(options), server => server.LanguageId == "typescript");

        Assert.Equal(onPath, typescript.Server.Command);
        Assert.Equal("PATH", typescript.Origin);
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

    /// <summary>
    /// The app builds its language-server pool on a path that cannot await, so it reads the tables with the synchronous
    /// overload: the same user file, the same workspace file, the same merge as the async one - a loader that drifts leaves
    /// the pool's base table (and so the code tools' availability) reading a table nobody else has.
    /// </summary>
    [Fact]
    public async Task The_synchronous_load_reads_the_same_user_and_workspace_tables_as_the_async_one()
    {
        var user = Path.Combine(root, "user-languages.json");
        await File.WriteAllTextAsync(
            user,
            """{"typescript":{"server":{"command":"fake-ts","args":["--stdio"]}}}""",
            TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(root, ".forge"));
        await File.WriteAllTextAsync(
            Path.Combine(root, ".forge", "languages.json"),
            """{"rust":{"server":{"command":"fake-rust","args":["--stdio"]}}}""",
            TestContext.Current.CancellationToken);

        var sync = LanguageRegistry.Load(root, user);
        var async = await LanguageRegistry.LoadAsync(root, user, TestContext.Current.CancellationToken);

        static string[] Summary(LanguageRegistry registry) =>
            [.. registry.Languages.Select(language => language.Id + ":" + language.Server?.Command).OrderBy(text => text, StringComparer.Ordinal)];

        Assert.Equal(["csharp:roslyn-language-server", "rust:fake-rust", "typescript:fake-ts"], Summary(sync));
        Assert.Equal(Summary(async), Summary(sync));
    }
}
