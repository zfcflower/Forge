using System.Xml;
using System.Xml.Linq;

namespace Forge.IO.Tools;

/// <summary>
/// Fails a build before it starts when a file the build must replace is held open. MSBuild answers that case by retrying
/// the copy ten times, one second apart, and only then failing: 77 seconds and a 119 KB warning log in production, when
/// the first warning already named the holding process.
/// <para>Only <c>dotnet build</c>, <c>publish</c> and <c>test</c> with a project path are probed. The named project and
/// the project files it builds through unconditional <c>ProjectReference</c> entries each get their own <c>bin</c> tree
/// tried: a test project that compiles the app before running its tests hits the lock the running app holds on the app's
/// output, and that is the output the named project's own <c>bin</c> does not contain. Anything the parser cannot read,
/// a missing <c>bin</c>, or any failure other than a sharing violation lets the command run as it always did: a probe must
/// never be the reason a build did not happen.</para>
/// </summary>
internal static class BuildLockProbe
{
    /// <summary>How many files of an output directory are tried; the running app holds the ones that matter.</summary>
    private const int MaxFilesPerDirectory = 64;

    /// <summary>How many assemblies one project may have (one per target framework and configuration).</summary>
    private const int MaxAssemblies = 4;

    /// <summary>How many project files one probe walks; a deeper graph is left to MSBuild.</summary>
    private const int MaxProjects = 64;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The first locked file of the build's own output (its project and the projects it references), or null when nothing is held.</summary>
    public static string? Find(IReadOnlyList<string> argv, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (ProjectPath(argv, out var project) is not { } relative)
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(Path.Combine(workingDirectory, relative));
            var pending = new Queue<string>();
            var visited = new HashSet<string>(PathComparer);
            pending.Enqueue(full);
            visited.Add(full);
            var probed = 0;
            while (pending.Count > 0 && probed < MaxProjects)
            {
                probed++;
                var current = pending.Dequeue();
                if (FindLocked(current) is { } locked)
                {
                    return locked;
                }

                foreach (var reference in References(current))
                {
                    if (visited.Add(reference))
                    {
                        pending.Enqueue(reference);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or XmlException)
        {
            // A probe that cannot look is not evidence of a lock.
        }

        return null;
    }

    /// <summary>The first locked file in one project's own output, or null when its <c>bin</c> is missing or free.</summary>
    private static string? FindLocked(string project)
    {
        var directory = Path.GetDirectoryName(project);
        if (directory is null)
        {
            return null;
        }

        var bin = Path.Combine(directory, "bin");
        if (!Directory.Exists(bin))
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(project);
        var assemblies = Directory
            .EnumerateFiles(bin, name + ".dll", SearchOption.AllDirectories)
            .Take(MaxAssemblies)
            .ToArray();
        var probed = new HashSet<string>(PathComparer);
        foreach (var assembly in assemblies)
        {
            if (Path.GetDirectoryName(assembly) is not { } folder || !probed.Add(folder))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(folder, "*.dll").Take(MaxFilesPerDirectory))
            {
                if (IsLocked(file))
                {
                    return file;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The project files this project builds unconditionally. A conditional reference (MSBuild <c>Condition</c>) or one
    /// whose <c>Include</c> carries an unevaluated property or item is skipped: whether it builds is not knowable here, and
    /// refusing a build over a project that would not be built is the one failure a probe must not cause.
    /// </summary>
    private static List<string> References(string project)
    {
        var references = new List<string>();
        var directory = Path.GetDirectoryName(project);
        if (directory is null || !File.Exists(project))
        {
            return references;
        }

        XDocument document;
        try
        {
            document = XDocument.Load(project);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return references;
        }

        foreach (var element in document.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "ProjectReference", StringComparison.OrdinalIgnoreCase)
                || IsConditional(element))
            {
                continue;
            }

            var include = Attribute(element, "Include")?.Value;
            if (string.IsNullOrWhiteSpace(include))
            {
                continue;
            }

            foreach (var item in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item.Contains('$')
                    || item.Contains('*')
                    || item.Contains('?')
                    || !IsProjectFile(item, out var referenced))
                {
                    continue;
                }

                string full;
                try
                {
                    full = Path.GetFullPath(Path.Combine(directory, referenced));
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
                {
                    continue;
                }

                if (File.Exists(full))
                {
                    references.Add(full);
                }
            }
        }

        return references;
    }

    /// <summary>
    /// Whether the element, or anything it sits in, is conditional: MSBuild evaluates <c>Condition</c> on any ancestor
    /// (<c>ItemGroup</c>, <c>Choose</c>/<c>When</c>, <c>Project</c>) and skips items inside a <c>Target</c> until it runs,
    /// so such a reference is not known to be built here. Attribute names are compared case-insensitively like MSBuild does.
    /// </summary>
    private static bool IsConditional(XElement element)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            var name = current.Name.LocalName;
            if (string.Equals(name, "Target", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Choose", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "When", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Otherwise", StringComparison.OrdinalIgnoreCase)
                || Attribute(current, "Condition") is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static XAttribute? Attribute(XElement element, string name)
    {
        foreach (var attribute in element.Attributes())
        {
            if (string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            {
                return attribute;
            }
        }

        return null;
    }

    /// <summary>
    /// The project argument of a <c>dotnet build|publish|test</c> command line, or null for anything else (another
    /// program, another verb, a solution, a directory).
    /// </summary>
    private static string? ProjectPath(IReadOnlyList<string> argv, out string project)
    {
        project = string.Empty;
        var name = Path.GetFileName(argv[0]);
        if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var verb = -1;
        for (var index = 1; index < argv.Count; index++)
        {
            if (argv[index].StartsWith('-') || argv[index].StartsWith('/'))
            {
                continue;
            }

            verb = index;
            break;
        }

        if (verb < 0 || argv[verb] is not ("build" or "publish" or "test"))
        {
            return null;
        }

        for (var index = verb + 1; index < argv.Count; index++)
        {
            var argument = argv[index];
            if (string.Equals(argument, "--project", StringComparison.OrdinalIgnoreCase))
            {
                return index + 1 < argv.Count && IsProjectFile(argv[index + 1], out project) ? project : null;
            }

            if (!argument.StartsWith('-') && !argument.StartsWith('/') && IsProjectFile(argument, out project))
            {
                return project;
            }
        }

        project = string.Empty;
        return null;
    }

    private static bool IsProjectFile(string argument, out string project)
    {
        project = argument;
        return argument.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
               || argument.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
               || argument.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when another process holds the file open — the one case MSBuild's copy step cannot win.</summary>
    private static bool IsLocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A read-only or protected file is not a sharing lock, and refusing the build over it would be wrong.
            return false;
        }
    }
}
