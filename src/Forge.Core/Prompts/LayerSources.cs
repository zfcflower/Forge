using Forge.Abstractions;

namespace Forge.Core.Prompts;

/// <summary>Text of the global and project agent layers; either is null when the file is absent or blank.</summary>
public sealed record AgentLayerText(string? GlobalAgent, string? ProjectAgent)
{
    public static AgentLayerText Empty { get; } = new(null, null);
}

/// <summary>
/// The resolved prompt layers and the files they were read from, taken from the same read: a file replaced between two
/// reads must not leave one layer's text paired with another layer's path.
/// </summary>
public sealed record AgentLayerFiles(PromptLayers Layers, string? GlobalAgentPath, string? ProjectAgentPath);

/// <summary>
/// Resolves the global agent layer from <c>&lt;userDir&gt;/AGENTS.md</c> and the project agent layer from
/// <c>&lt;workspace&gt;/AGENTS.md</c>, falling back to <c>&lt;workspace&gt;/.forge/AGENTS.md</c>.
/// </summary>
public static class LayerSources
{
    public const string AgentsFileName = "AGENTS.md";
    public const string ForgeDirectoryName = ".forge";

    public static AgentLayerText Load(string? userDirectory, string? workspaceDirectory)
    {
        var global = ReadLayer(GlobalAgentFile(userDirectory));
        var project = ReadProjectLayer(workspaceDirectory);
        return new AgentLayerText(global.Text, project.Text);
    }

    public static async Task<AgentLayerText> LoadAsync(
        string? userDirectory,
        string? workspaceDirectory,
        CancellationToken ct = default)
    {
        var global = LoadGlobalAgentAsync(userDirectory, ct);
        var project = LoadProjectAgentAsync(workspaceDirectory, ct);
        return new AgentLayerText(await global.ConfigureAwait(false), await project.ConfigureAwait(false));
    }

    public static PromptLayers Resolve(string systemPrompt, string? userDirectory, string? workspaceDirectory) =>
        ResolveWithFiles(systemPrompt, userDirectory, workspaceDirectory).Layers;

    /// <summary>The layers plus the files each one was actually read from; a file with no text yields neither.</summary>
    public static AgentLayerFiles ResolveWithFiles(string systemPrompt, string? userDirectory, string? workspaceDirectory)
    {
        var global = ReadLayer(GlobalAgentFile(userDirectory));
        var project = ReadProjectLayer(workspaceDirectory);
        return new AgentLayerFiles(
            new PromptLayers(systemPrompt, global.Text, project.Text),
            global.Path,
            project.Path);
    }

    public static async Task<PromptLayers> ResolveAsync(
        string systemPrompt,
        string? userDirectory,
        string? workspaceDirectory,
        CancellationToken ct = default)
    {
        var layers = await LoadAsync(userDirectory, workspaceDirectory, ct).ConfigureAwait(false);
        return new PromptLayers(systemPrompt, layers.GlobalAgent, layers.ProjectAgent);
    }

    /// <summary>Global agent layer: <c>&lt;userDir&gt;/AGENTS.md</c>.</summary>
    public static string? LoadGlobalAgent(string? userDirectory) => ReadLayer(GlobalAgentFile(userDirectory)).Text;

    public static Task<string?> LoadGlobalAgentAsync(string? userDirectory, CancellationToken ct = default) =>
        userDirectory is null ? Task.FromResult<string?>(null) : ReadLayerAsync(Path.Combine(userDirectory, AgentsFileName), ct);

    /// <summary>Project agent layer: <c>&lt;workspace&gt;/AGENTS.md</c>, then <c>&lt;workspace&gt;/.forge/AGENTS.md</c>.</summary>
    public static string? LoadProjectAgent(string? workspaceDirectory) => ReadProjectLayer(workspaceDirectory).Text;

    public static async Task<string?> LoadProjectAgentAsync(string? workspaceDirectory, CancellationToken ct = default)
    {
        if (workspaceDirectory is null)
        {
            return null;
        }

        var primary = await ReadLayerAsync(Path.Combine(workspaceDirectory, AgentsFileName), ct).ConfigureAwait(false);
        return primary
            ?? await ReadLayerAsync(Path.Combine(workspaceDirectory, ForgeDirectoryName, AgentsFileName), ct).ConfigureAwait(false);
    }

    private static string? GlobalAgentFile(string? userDirectory) =>
        userDirectory is null ? null : Path.Combine(userDirectory, AgentsFileName);

    /// <summary>The project layer's fallback chain: the workspace's file, then the one under <c>.forge</c>.</summary>
    private static (string? Text, string? Path) ReadProjectLayer(string? workspaceDirectory)
    {
        if (workspaceDirectory is null)
        {
            return default;
        }

        var primary = ReadLayer(Path.Combine(workspaceDirectory, AgentsFileName));
        return primary.Text is not null
            ? primary
            : ReadLayer(Path.Combine(workspaceDirectory, ForgeDirectoryName, AgentsFileName));
    }

    private static (string? Text, string? Path) ReadLayer(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return default;
        }

        var text = File.ReadAllText(path);
        return string.IsNullOrWhiteSpace(text) ? default : (text, path);
    }

    private static async Task<string?> ReadLayerAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
