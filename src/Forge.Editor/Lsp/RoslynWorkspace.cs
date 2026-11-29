namespace Forge.Editor.Lsp;

/// <summary>
/// What Roslyn's language server must be told to load: it opens nothing by itself, so the client names a solution or the
/// projects. Mirrors what the VS Code C# extension does: one solution file at the root wins, otherwise the project files.
/// </summary>
public sealed record RoslynWorkspace(string? Solution, IReadOnlyList<string> Projects)
{
    /// <summary>Most projects opened when no solution exists; a folder of hundreds of unrelated projects is not a workspace.</summary>
    public const int MaxProjects = 100;

    /// <summary>Deepest sub-folder searched for project files.</summary>
    public const int MaxDepth = 3;

    private static readonly string[] SkippedDirectories = ["bin", "obj", "node_modules"];

    // A folder the user cannot read (a junction, a system folder) must not cost the projects already found, and a link back
    // up the tree must not be walked in circles.
    private static readonly EnumerationOptions Walk = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };

    /// <summary>Whether <paramref name="launch"/> starts Roslyn's server (the only one that needs <c>solution/open</c>).</summary>
    public static bool IsRoslyn(LanguageServerLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        return Mentions(launch.Command) || (launch.Arguments?.Any(Mentions) ?? false);

        static bool Mentions(string value)
        {
            var name = Path.GetFileName(value);
            return name.Contains("Microsoft.CodeAnalysis.LanguageServer", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("roslyn-language-server", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The solution or projects under <paramref name="root"/>; empty when there are none.</summary>
    public static RoslynWorkspace Locate(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return new RoslynWorkspace(null, []);
        }

        try
        {
            var solution = Directory.EnumerateFiles(root, "*.slnx", Walk).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                ?? Directory.EnumerateFiles(root, "*.sln", Walk).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (solution is not null)
            {
                return new RoslynWorkspace(solution, []);
            }

            var projects = new List<string>();
            CollectProjects(root, 0, projects);
            return new RoslynWorkspace(null, projects);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new RoslynWorkspace(null, []);
        }
    }

    private static void CollectProjects(string directory, int depth, List<string> projects)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.csproj", Walk).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (projects.Count >= MaxProjects)
            {
                return;
            }

            projects.Add(file);
        }

        if (depth >= MaxDepth)
        {
            return;
        }

        foreach (var child in Directory.EnumerateDirectories(directory, "*", Walk).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(child);
            if (projects.Count >= MaxProjects || name.StartsWith('.') || SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            CollectProjects(child, depth + 1, projects);
        }
    }
}
