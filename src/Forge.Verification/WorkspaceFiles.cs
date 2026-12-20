using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Forge.IO;
using Forge.IO.Tools;

namespace Forge.Verification;

/// <summary>The contract role of a workspace-relative path for the tool guard.</summary>
public enum VerificationPathKind
{
    Product,
    ExistingSpec,
    SpecCandidate,
    SpecsProject,
    FormalTests,
    E2ETests,
    UnitTests,
    LegacyTests,
    BuildConfig,
    PolicyFile,
}

/// <summary>Path classification rules shared by the guard, the linter and the baseline builder.</summary>
public static class VerificationPaths
{
    public const string PolicyRelativePath = ".forge/verification.json";

    public static VerificationPathKind Classify(string relativePath)
    {
        var relative = WorkspacePath.NormalizeRelative(relativePath).TrimStart('/');
        if (string.Equals(relative, PolicyRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return VerificationPathKind.PolicyFile;
        }

        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".Specs") || EndsWith(stem, ".Specs"))
            {
                return VerificationPathKind.SpecsProject;
            }
        }

        foreach (var segment in segments)
        {
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".FormalTests") || EndsWith(stem, ".FormalTests"))
            {
                return VerificationPathKind.FormalTests;
            }
        }

        foreach (var segment in segments)
        {
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".E2ETests") || EndsWith(stem, ".E2ETests"))
            {
                return VerificationPathKind.E2ETests;
            }
        }

        foreach (var segment in segments)
        {
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".UnitTests") || EndsWith(stem, ".UnitTests"))
            {
                return VerificationPathKind.UnitTests;
            }
        }

        foreach (var segment in segments)
        {
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".Tests") || EndsWith(stem, ".Tests"))
            {
                return VerificationPathKind.LegacyTests;
            }
        }

        var name = Path.GetFileName(relative);
        if (string.Equals(name, "Directory.Build.props", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Directory.Build.targets", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
            || (segments.Length == 1
                && (string.Equals(relative, "global.json", StringComparison.OrdinalIgnoreCase)
                    || EndsWith(relative, ".sln") || EndsWith(relative, ".slnx"))))
        {
            return VerificationPathKind.BuildConfig;
        }

        return string.Equals(name, "SPEC.md", StringComparison.OrdinalIgnoreCase) || EndsWith(name, ".SPEC.md")
            ? VerificationPathKind.SpecCandidate
            : VerificationPathKind.Product;
    }

    public static bool IsLayerProject(VerificationPathKind kind) => kind is
        VerificationPathKind.SpecsProject or
        VerificationPathKind.FormalTests or
        VerificationPathKind.E2ETests or
        VerificationPathKind.UnitTests;

    public static bool IsContractPath(VerificationPathKind kind) => IsLayerProject(kind)
        || kind is VerificationPathKind.ExistingSpec or VerificationPathKind.SpecCandidate or VerificationPathKind.BuildConfig;

    public static bool IsUnderDirectory(string relativePath, string directory)
    {
        var relative = WorkspacePath.NormalizeRelative(relativePath).TrimStart('/');
        var prefix = WorkspacePath.NormalizeRelative(directory).Trim('/', ' ');
        if (prefix.Length == 0)
        {
            return true;
        }

        return relative.StartsWith(prefix + "/", WorkspacePath.Comparison);
    }

    private static bool EndsWith(string value, string suffix) =>
        value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>File walking, hashing and MSBuild project discovery shared by the audit, the engine and the guard.</summary>
public static class WorkspaceFiles
{
    private static readonly HashSet<string> MockPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Moq",
        "NSubstitute",
        "FakeItEasy",
        "Rocks",
        "Telerik.JustMock",
        "Microsoft.Moles",
    };

    /// <summary>Every non-ignored file in the workspace plus the workspace policy file, sorted by relative path.</summary>
    public static IReadOnlyList<(string Relative, string FullPath)> Enumerate(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var filter = new SearchFilter(root, ToolOptions.DefaultIgnoredDirectories);
        var files = new List<(string, string)>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            FileSystemInfo[] children;
            try
            {
                children = directory.GetFileSystemInfos();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var relative = Path.GetRelativePath(root, child.FullName).Replace('\\', '/');
                if (child is DirectoryInfo)
                {
                    if (!filter.IsIgnored(relative, isDirectory: true))
                    {
                        pending.Push((DirectoryInfo)child);
                    }
                }
                else if (child is FileInfo file && !filter.IsIgnored(relative, isDirectory: false))
                {
                    files.Add((relative, file.FullName));
                }
            }
        }

        var policy = Path.Combine(root, ".forge", "verification.json");
        if (File.Exists(policy) && !files.Exists(static entry => string.Equals(entry.Item1, VerificationPaths.PolicyRelativePath, StringComparison.OrdinalIgnoreCase)))
        {
            files.Add((VerificationPaths.PolicyRelativePath, policy));
        }

        files.Sort(static (left, right) => string.CompareOrdinal(left.Item1, right.Item1));
        return files;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string? HashFile(string fullPath)
    {
        try
        {
            return Sha256Hex(File.ReadAllBytes(fullPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string Fingerprint(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var files = Enumerate(root);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (relative, fullPath) in files)
        {
            byte[] content;
            try
            {
                content = File.ReadAllBytes(fullPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                content = Encoding.UTF8.GetBytes("!unreadable:" + exception.GetType().Name);
            }

            hash.AppendData(Encoding.UTF8.GetBytes(relative));
            hash.AppendData([0]);
            hash.AppendData(SHA256.HashData(content));
            hash.AppendData([0]);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static WorkspaceScan Discover(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var files = Enumerate(root);
        var projects = new List<ProjectInfo>();
        foreach (var (relative, fullPath) in files)
        {
            if (!relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            projects.Add(ReadProject(root, relative, fullPath));
        }

        projects.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new WorkspaceScan(root, projects, [.. files.Select(static file => file.Relative)]);
    }

    public static IReadOnlyList<(string Relative, string FullPath)> ProjectFiles(
        WorkspaceScan scan,
        ProjectInfo project,
        IReadOnlyList<(string Relative, string FullPath)>? allFiles = null)
    {
        allFiles ??= Enumerate(scan.Root);
        return [.. allFiles.Where(file => VerificationPaths.IsUnderDirectory(file.Relative, project.Directory))];
    }

    public static bool IsForbiddenMockPackage(string packageName) => MockPackages.Contains(packageName);

    private static ProjectInfo ReadProject(string root, string relative, string fullPath)
    {
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var directory = Path.GetRelativePath(root, Path.GetDirectoryName(fullPath) ?? root).Replace('\\', '/');
        if (directory == ".")
        {
            directory = string.Empty;
        }

        var assemblyName = name;
        var packages = new List<string>();
        var internals = new List<string>();
        try
        {
            var document = XDocument.Load(fullPath);
            if (document.Root is { } rootElement)
            {
                foreach (var element in rootElement.Descendants())
                {
                    var local = element.Name.LocalName;
                    if (string.Equals(local, "AssemblyName", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(element.Value))
                    {
                        assemblyName = element.Value.Trim();
                    }
                    else if (string.Equals(local, "PackageReference", StringComparison.OrdinalIgnoreCase))
                    {
                        var include = element.Attribute("Include")?.Value;
                        if (!string.IsNullOrWhiteSpace(include))
                        {
                            packages.Add(include.Trim());
                        }
                    }
                    else if (string.Equals(local, "InternalsVisibleTo", StringComparison.OrdinalIgnoreCase))
                    {
                        var include = element.Attribute("Include")?.Value;
                        if (!string.IsNullOrWhiteSpace(include))
                        {
                            internals.Add(TrimTarget(include));
                        }
                    }
                    else if (string.Equals(local, "AssemblyAttribute", StringComparison.OrdinalIgnoreCase)
                             && (element.Attribute("Include")?.Value.Contains("InternalsVisibleTo", StringComparison.Ordinal) ?? false))
                    {
                        var parameter = element.Elements().FirstOrDefault(child => child.Name.LocalName is "_Parameter1" or "Parameter1")?.Value;
                        if (!string.IsNullOrWhiteSpace(parameter))
                        {
                            internals.Add(TrimTarget(parameter));
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Unreadable project files still participate by name; the linter keeps no hidden exception channel.
        }

        var kind = ClassifyProject(name, packages);
        return new ProjectInfo(
            name,
            relative,
            fullPath,
            directory,
            assemblyName,
            kind,
            packages,
            internals);
    }

    private static string TrimTarget(string value)
    {
        var trimmed = value.Trim();
        var comma = trimmed.IndexOf(',');
        if (comma >= 0)
        {
            trimmed = trimmed[..comma].Trim();
        }

        return trimmed;
    }

    private static VerificationProjectKind ClassifyProject(string name, IReadOnlyList<string> packages)
    {
        if (name.EndsWith(".Specs", StringComparison.OrdinalIgnoreCase))
        {
            return VerificationProjectKind.Specs;
        }

        if (name.EndsWith(".FormalTests", StringComparison.OrdinalIgnoreCase))
        {
            return VerificationProjectKind.FormalTests;
        }

        if (name.EndsWith(".E2ETests", StringComparison.OrdinalIgnoreCase))
        {
            return VerificationProjectKind.E2ETests;
        }

        if (name.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase))
        {
            return VerificationProjectKind.UnitTests;
        }

        if (name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || packages.Any(static package =>
                package is "xunit.v3" or "xunit"
                || package.StartsWith("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)
                || package.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase)
                || package.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase)))
        {
            return VerificationProjectKind.LegacyTest;
        }

        return VerificationProjectKind.Product;
    }
}

/// <summary>Small C# text helpers for the static fake-formal and boundary checks.</summary>
internal static class SourceText
{
    /// <summary>Returns <paramref name="source"/> with comments blanked, keeping strings and code positions.</summary>
    public static string StripComments(string source)
    {
        var builder = new StringBuilder(source.Length);
        var state = LexState.Code;
        var rawQuotes = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            switch (state)
            {
                case LexState.Code:
                    if (current == '/' && next == '/')
                    {
                        builder.Append("  ");
                        index++;
                        state = LexState.LineComment;
                    }
                    else if (current == '/' && next == '*')
                    {
                        builder.Append("  ");
                        index++;
                        state = LexState.BlockComment;
                    }
                    else if (current == '"')
                    {
                        var quotes = QuoteRun(source, index);
                        if (quotes >= 3)
                        {
                            builder.Append(source, index, quotes);
                            index += quotes - 1;
                            rawQuotes = quotes;
                            state = LexState.RawString;
                        }
                        else
                        {
                            builder.Append(current);
                            state = IsVerbatimString(source, index) ? LexState.VerbatimString : LexState.String;
                        }
                    }
                    else if (current == '\'')
                    {
                        builder.Append(current);
                        state = LexState.Char;
                    }
                    else
                    {
                        builder.Append(current);
                    }

                    break;
                case LexState.LineComment:
                    if (current == '\n')
                    {
                        builder.Append('\n');
                        state = LexState.Code;
                    }
                    else
                    {
                        builder.Append(' ');
                    }

                    break;
                case LexState.BlockComment:
                    if (current == '*' && next == '/')
                    {
                        builder.Append("  ");
                        index++;
                        state = LexState.Code;
                    }
                    else
                    {
                        builder.Append(current == '\n' ? '\n' : ' ');
                    }

                    break;
                case LexState.String:
                    builder.Append(current);
                    if (current == '\\' && index + 1 < source.Length)
                    {
                        builder.Append(source[++index]);
                    }
                    else if (current == '"')
                    {
                        state = LexState.Code;
                    }

                    break;
                case LexState.VerbatimString:
                    builder.Append(current);
                    if (current == '"')
                    {
                        if (next == '"')
                        {
                            builder.Append(source[++index]);
                        }
                        else
                        {
                            state = LexState.Code;
                        }
                    }

                    break;
                case LexState.Char:
                    builder.Append(current);
                    if (current == '\\' && index + 1 < source.Length)
                    {
                        builder.Append(source[++index]);
                    }
                    else if (current == '\'')
                    {
                        state = LexState.Code;
                    }

                    break;
                case LexState.RawString:
                    if (current == '"')
                    {
                        var quotes = QuoteRun(source, index);
                        builder.Append(source, index, quotes);
                        index += quotes - 1;
                        if (quotes >= rawQuotes)
                        {
                            state = LexState.Code;
                        }
                    }
                    else
                    {
                        builder.Append(current);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>Blanks comments, literal string/char contents and interpolation literal text while preserving expression code.</summary>
    public static string StripNonCode(string source)
    {
        var buffer = source.ToCharArray();
        var index = 0;
        while (index < source.Length)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            if (current == '/' && next == '/')
            {
                BlankLineComment(source, buffer, ref index);
            }
            else if (current == '/' && next == '*')
            {
                BlankBlockComment(source, buffer, ref index);
            }
            else if (current == '\'')
            {
                BlankCharLiteral(source, buffer, ref index);
            }
            else if (current == '"')
            {
                var prefix = StringPrefix(source, index);
                var quotes = QuoteRun(source, index);
                var raw = quotes >= 3;
                BlankString(source, buffer, ref index, prefix, raw ? quotes : 0);
            }
            else
            {
                index++;
            }
        }

        return new string(buffer);
    }

    private static (bool Verbatim, int Dollars) StringPrefix(string source, int quoteIndex)
    {
        var verbatim = false;
        var dollars = 0;
        for (var index = quoteIndex - 1; index >= 0 && source[index] is '@' or '$'; index--)
        {
            if (source[index] == '@')
            {
                verbatim = true;
            }
            else
            {
                dollars++;
            }
        }

        return (verbatim, dollars);
    }

    private static void BlankLineComment(string source, char[] buffer, ref int index)
    {
        Blank(buffer, index);
        Blank(buffer, index + 1);
        index += 2;
        while (index < source.Length && source[index] is not ('\r' or '\n'))
        {
            Blank(buffer, index);
            index++;
        }
    }

    private static void BlankBlockComment(string source, char[] buffer, ref int index)
    {
        Blank(buffer, index);
        Blank(buffer, index + 1);
        index += 2;
        while (index < source.Length)
        {
            if (source[index] == '*' && index + 1 < source.Length && source[index + 1] == '/')
            {
                Blank(buffer, index);
                Blank(buffer, index + 1);
                index += 2;
                return;
            }

            Blank(buffer, index);
            index++;
        }
    }

    private static void BlankCharLiteral(string source, char[] buffer, ref int index)
    {
        Blank(buffer, index);
        index++;
        while (index < source.Length)
        {
            var current = source[index];
            if (current == '\\' && index + 1 < source.Length)
            {
                Blank(buffer, index);
                Blank(buffer, index + 1);
                index += 2;
                continue;
            }

            Blank(buffer, index);
            index++;
            if (current == '\'' || current == '\n')
            {
                return;
            }
        }
    }

    private static void BlankString(
        string source,
        char[] buffer,
        ref int index,
        (bool Verbatim, int Dollars) prefix,
        int rawQuotes)
    {
        var raw = rawQuotes > 0;
        var interpolated = prefix.Dollars > 0;
        if (raw)
        {
            BlankRange(buffer, index, rawQuotes);
            index += rawQuotes;
            BlankRawStringBody(source, buffer, ref index, rawQuotes, interpolated ? prefix.Dollars : 0);
            return;
        }

        Blank(buffer, index);
        index++;
        BlankQuotedStringBody(source, buffer, ref index, prefix.Verbatim, interpolated);
    }

    private static void BlankQuotedStringBody(
        string source,
        char[] buffer,
        ref int index,
        bool verbatim,
        bool interpolated)
    {
        while (index < source.Length)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            if (!verbatim && current == '\\' && index + 1 < source.Length)
            {
                Blank(buffer, index);
                Blank(buffer, index + 1);
                index += 2;
                continue;
            }

            if (current == '"')
            {
                if (verbatim && next == '"')
                {
                    Blank(buffer, index);
                    Blank(buffer, index + 1);
                    index += 2;
                    continue;
                }

                Blank(buffer, index);
                index++;
                return;
            }

            if (interpolated && current == '{')
            {
                if (next == '{')
                {
                    Blank(buffer, index);
                    Blank(buffer, index + 1);
                    index += 2;
                    continue;
                }

                Blank(buffer, index);
                index++;
                MaskInterpolationHole(source, buffer, ref index, closeCount: 1);
                continue;
            }

            if (interpolated && current == '}' && next == '}')
            {
                Blank(buffer, index);
                Blank(buffer, index + 1);
                index += 2;
                continue;
            }

            Blank(buffer, index);
            index++;
        }
    }

    private static void BlankRawStringBody(
        string source,
        char[] buffer,
        ref int index,
        int rawQuotes,
        int interpolationDollars)
    {
        while (index < source.Length)
        {
            var current = source[index];
            if (current == '"')
            {
                var run = QuoteRun(source, index);
                BlankRange(buffer, index, run);
                index += run;
                if (run >= rawQuotes)
                {
                    return;
                }

                continue;
            }

            if (interpolationDollars > 0 && current == '{')
            {
                var run = BraceRun(source, index, '{');
                if (run >= interpolationDollars)
                {
                    BlankRange(buffer, index, interpolationDollars);
                    index += interpolationDollars;
                    MaskInterpolationHole(source, buffer, ref index, interpolationDollars);
                    continue;
                }

                BlankRange(buffer, index, run);
                index += run;
                continue;
            }

            Blank(buffer, index);
            index++;
        }
    }

    private static void MaskInterpolationHole(string source, char[] buffer, ref int index, int closeCount)
    {
        var depth = 1;
        while (index < source.Length && depth > 0)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            if (current == '/' && next == '/')
            {
                BlankLineComment(source, buffer, ref index);
                continue;
            }

            if (current == '/' && next == '*')
            {
                BlankBlockComment(source, buffer, ref index);
                continue;
            }

            if (current == '\'')
            {
                BlankCharLiteral(source, buffer, ref index);
                continue;
            }

            if (current == '"')
            {
                var prefix = StringPrefix(source, index);
                var quotes = QuoteRun(source, index);
                var raw = quotes >= 3;
                BlankString(source, buffer, ref index, prefix, raw ? quotes : 0);
                continue;
            }

            if (current == '{')
            {
                depth++;
                index++;
                continue;
            }

            if (current == '}')
            {
                if (depth == 1 && BraceRun(source, index, '}') >= closeCount)
                {
                    BlankRange(buffer, index, closeCount);
                    index += closeCount;
                    return;
                }

                depth--;
                Blank(buffer, index);
                index++;
                continue;
            }

            index++;
        }
    }

    private static int BraceRun(string source, int start, char brace)
    {
        var count = 0;
        while (start + count < source.Length && source[start + count] == brace)
        {
            count++;
        }

        return count;
    }

    private static void BlankRange(char[] buffer, int start, int length)
    {
        for (var index = 0; index < length && start + index < buffer.Length; index++)
        {
            Blank(buffer, start + index);
        }
    }

    private static void Blank(char[] buffer, int index)
    {
        if (index >= 0 && index < buffer.Length && buffer[index] is not ('\r' or '\n'))
        {
            buffer[index] = ' ';
        }
    }

    private static bool IsVerbatimString(string source, int quoteIndex)
    {
        var index = quoteIndex - 1;
        while (index >= 0 && source[index] is '@' or '$')
        {
            if (source[index] == '@')
            {
                return true;
            }

            index--;
        }

        return false;
    }

    private static int QuoteRun(string text, int start)
    {
        var count = 0;
        while (start + count < text.Length && text[start + count] == '"')
        {
            count++;
        }

        return count;
    }

    private enum LexState
    {
        Code,
        LineComment,
        BlockComment,
        String,
        VerbatimString,
        RawString,
        Char,
    }
}
