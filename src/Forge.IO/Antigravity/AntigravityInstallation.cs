using System.Globalization;

namespace Forge.IO.Antigravity;

/// <summary>One model the installed Antigravity CLI lists, as <c>agy models</c> prints it.</summary>
/// <param name="Id">The id, which already carries a thinking level when the model has one (<c>gemini-4-neon-high</c>).</param>
/// <param name="Name">The display name (<c>Gemini 4 Neon (High)</c>).</param>
public sealed record AntigravityModel(string Id, string Name);

/// <summary>
/// Whether the official Antigravity CLI (<c>agy</c>) is installed, and what it lists.
/// <para>
/// The tool exists only when the binary does: a host without Antigravity would otherwise offer the model a tool whose every
/// answer is "not installed", paying for its definition in the cached prompt prefix on every request. Discovery is the same
/// shape as <c>ClaudeCodeInstallation</c>: <c>PATH</c> first, then the directories the official installers use.
/// </para>
/// </summary>
public static class AntigravityInstallation
{
    private static readonly string[] WindowsNames = ["agy.exe", "agy"];
    private static readonly string[] OtherNames = ["agy"];
    private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The absolute path of the CLI, or null when this machine does not have it.</summary>
    public static string? Locate(string? path = null, string? localAppData = null, string? homeDirectory = null)
    {
        var names = OperatingSystem.IsWindows() ? WindowsNames : OtherNames;
        foreach (var directory in SearchDirectories(path, localAppData, homeDirectory))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry is not an installation; keep searching the rest.
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Runs <c>agy models</c> and reads its list. Empty when the CLI failed or printed nothing this reader knows: the settings
    /// page then says the list could not be read instead of showing an invented one.
    /// </summary>
    public static async Task<IReadOnlyList<AntigravityModel>> ReadModelsAsync(
        string executable,
        IProcessRunner runner,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(runner);

        var result = await runner.ExecuteAsync(
                new ProcessRequest
                {
                    FileName = executable,
                    Arguments = ["models"],
                    WorkingDirectory = workingDirectory,
                    Timeout = ModelsTimeout,
                    MaxStdoutBytes = 256 * 1024,
                    MaxStderrBytes = 64 * 1024,
                },
                cancellationToken)
            .ConfigureAwait(false);
        return result.Success ? ParseModels(result.Stdout) : [];
    }

    /// <summary>Parses the tab-separated <c>id	name</c> lines; the CLI's status line is not one of them.</summary>
    public static IReadOnlyList<AntigravityModel> ParseModels(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var models = new List<AntigravityModel>(24);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0 || tab == line.Length - 1)
            {
                continue;
            }

            var id = line[..tab].Trim();
            var name = line[(tab + 1)..].Trim();
            if (id.Length == 0 || name.Length == 0 || id.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            models.Add(new AntigravityModel(id, name));
        }

        return models;
    }

    private static IEnumerable<string> SearchDirectories(string? path, string? localAppData, string? homeDirectory)
    {
        var entries = (path ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            yield return entry;
        }

        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var local = localAppData ?? Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local) && !string.IsNullOrWhiteSpace(home))
            {
                local = Path.Combine(home, "AppData", "Local");
            }

            if (!string.IsNullOrWhiteSpace(local))
            {
                // The official installer's landing place: %LOCALAPPDATA%\agy\bin\agy.exe.
                yield return Path.Combine(local, "agy", "bin");
            }
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(home, ".local", "bin");
        }
    }

    /// <summary>The version line of <c>agy --version</c>, for a page that wants to name it; null when it did not answer.</summary>
    public static string? ParseVersion(string output) =>
        string.IsNullOrWhiteSpace(output) ? null : output.Trim().Split('\n')[0].Trim();

    /// <summary>Formats a token count the way the tool's footnote prints it.</summary>
    internal static string Tokens(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
