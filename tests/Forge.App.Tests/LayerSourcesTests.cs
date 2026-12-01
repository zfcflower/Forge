using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

public sealed class LayerSourcesTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "forge-layers-" + Guid.NewGuid().ToString("N")));

    public LayerSourcesTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_project_layer_and_its_file_come_from_the_same_read()
    {
        // A blank workspace file is no layer, so the .forge fallback is the one in context — and the one the window links.
        File.WriteAllText(Path.Combine(root, LayerSources.AgentsFileName), "  \n");
        var fallback = Path.Combine(root, LayerSources.ForgeDirectoryName, LayerSources.AgentsFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(fallback)!);
        File.WriteAllText(fallback, "project rules");

        var resolved = LayerSources.ResolveWithFiles("system", userDirectory: null, root);

        Assert.Equal("project rules", resolved.Layers.ProjectAgent);
        Assert.Equal(fallback, resolved.ProjectAgentPath);
        Assert.Equal("system", resolved.Layers.System);
    }

    [Fact]
    public void A_blank_layer_has_no_file_to_link()
    {
        File.WriteAllText(Path.Combine(root, LayerSources.AgentsFileName), "\r\n");

        var resolved = LayerSources.ResolveWithFiles("system", userDirectory: root, root);

        Assert.Null(resolved.Layers.ProjectAgent);
        Assert.Null(resolved.ProjectAgentPath);
        Assert.Null(resolved.Layers.GlobalAgent);
        Assert.Null(resolved.GlobalAgentPath);
    }
}
