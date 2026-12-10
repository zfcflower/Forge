namespace Forge.IO.Tools;

/// <summary>
/// Whether a <c>shell</c> command line runs a one-file C# app and which file it names, so the approval card can show the program the
/// user is about to allow when the command line names a path outside the workspace (an allowed app is then unrestricted).
/// </summary>
public static class FileApps
{
    /// <summary>The <c>.cs</c> path as written in <paramref name="command"/>, empty when the run names none that can be shown, or null when no file app runs.</summary>
    public static string? PathOf(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Contains("dotnet", StringComparison.OrdinalIgnoreCase) || command.Contains(".cs", StringComparison.OrdinalIgnoreCase)
            ? ShellPolicy.FileAppPath(ShellCommandAnalyzer.Analyze(command))
            : null;
    }
}
