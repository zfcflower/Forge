using System.Buffers;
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
    WorkspaceScratch,
}

/// <summary>Path classification rules shared by the guard, the linter and the baseline builder.</summary>
public static class VerificationPaths
{
    public const string PolicyRelativePath = ".forge/verification.json";
    public const string ContextScratchPrefix = ".forge/context";

    public static VerificationPathKind Classify(string relativePath)
    {
        var relative = WorkspacePath.NormalizeRelative(relativePath).AsSpan().TrimStart('/');
        if (relative.Equals(PolicyRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return VerificationPathKind.PolicyFile;
        }

        if (relative.Equals(ContextScratchPrefix, StringComparison.OrdinalIgnoreCase)
            || IsUnderNormalizedPrefix(relative, ContextScratchPrefix))
        {
            return VerificationPathKind.WorkspaceScratch;
        }

        // Single-pass segment scan preserving the exact priority order: Specs > FormalTests > E2ETests > UnitTests > LegacyTests.
        var bestRank = int.MaxValue;
        var segmentCount = 0;
        ReadOnlySpan<char> lastSegment = default;
        var remaining = relative;
        while (!remaining.IsEmpty)
        {
            var slash = remaining.IndexOf('/');
            ReadOnlySpan<char> segment;
            if (slash < 0)
            {
                segment = remaining;
                remaining = default;
            }
            else
            {
                segment = remaining[..slash];
                remaining = remaining[(slash + 1)..];
            }

            if (segment.IsEmpty)
            {
                continue;
            }

            segmentCount++;
            lastSegment = segment;
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (EndsWith(segment, ".Specs") || EndsWith(stem, ".Specs"))
            {
                return VerificationPathKind.SpecsProject;
            }

            if (bestRank > 2 && (EndsWith(segment, ".FormalTests") || EndsWith(stem, ".FormalTests")))
            {
                bestRank = 2;
            }
            else if (bestRank > 3 && (EndsWith(segment, ".E2ETests") || EndsWith(stem, ".E2ETests")))
            {
                bestRank = 3;
            }
            else if (bestRank > 4 && (EndsWith(segment, ".UnitTests") || EndsWith(stem, ".UnitTests")))
            {
                bestRank = 4;
            }
            else if (bestRank > 5 && (EndsWith(segment, ".Tests") || EndsWith(stem, ".Tests")))
            {
                bestRank = 5;
            }
        }

        switch (bestRank)
        {
            case 2: return VerificationPathKind.FormalTests;
            case 3: return VerificationPathKind.E2ETests;
            case 4: return VerificationPathKind.UnitTests;
            case 5: return VerificationPathKind.LegacyTests;
        }

        if (lastSegment.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)
            || lastSegment.Equals("Directory.Build.targets", StringComparison.OrdinalIgnoreCase)
            || lastSegment.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
            || (segmentCount == 1
                && (relative.Equals("global.json", StringComparison.OrdinalIgnoreCase)
                    || EndsWith(relative, ".sln") || EndsWith(relative, ".slnx"))))
        {
            return VerificationPathKind.BuildConfig;
        }

        return lastSegment.Equals("SPEC.md", StringComparison.OrdinalIgnoreCase) || EndsWith(lastSegment, ".SPEC.md")
            ? VerificationPathKind.SpecCandidate
            : VerificationPathKind.Product;
    }

    public static bool IsLayerProject(VerificationPathKind kind) => kind is
        VerificationPathKind.SpecsProject or
        VerificationPathKind.FormalTests or
        VerificationPathKind.E2ETests or
        VerificationPathKind.UnitTests;

    public static bool IsContractPath(VerificationPathKind kind) => IsLayerProject(kind)
        || kind is VerificationPathKind.ExistingSpec or VerificationPathKind.SpecCandidate;

    public static bool IsUnderDirectory(string relativePath, string directory)
    {
        var relative = WorkspacePath.NormalizeRelative(relativePath).AsSpan().TrimStart('/');
        var prefix = WorkspacePath.NormalizeRelative(directory).AsSpan().Trim("/ ");
        if (prefix.Length == 0)
        {
            return true;
        }

        return IsUnderNormalizedPrefix(relative, prefix);
    }

    internal static bool IsUnderNormalizedPrefix(ReadOnlySpan<char> normalizedRelative, ReadOnlySpan<char> normalizedPrefix) =>
        normalizedRelative.Length > normalizedPrefix.Length
        && normalizedRelative[normalizedPrefix.Length] == '/'
        && normalizedRelative.StartsWith(normalizedPrefix, WorkspacePath.Comparison);

    private static bool EndsWith(ReadOnlySpan<char> value, ReadOnlySpan<char> suffix) =>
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
        // Reuse FileWalker's FileSystemEnumerator + directory-scoped SearchFilter fast path instead of allocating
        // DirectoryInfo/FileInfo objects and calling Path.GetRelativePath per entry.
        foreach (var entry in FileWalker.Walk(root, root, maxDepth: 64, filter, CancellationToken.None))
        {
            if (!entry.IsDirectory
                && !entry.IsLink
                && VerificationPaths.Classify(entry.RelativePath) != VerificationPathKind.WorkspaceScratch)
            {
                files.Add((entry.RelativePath, entry.FullPath));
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

    public static string Sha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, digest);
        return Convert.ToHexStringLower(digest);
    }

    public static string? HashFile(string fullPath)
    {
        try
        {
            using var stream = File.OpenRead(fullPath);
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(stream, digest);
            return Convert.ToHexStringLower(digest);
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
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var readBuffer = ArrayPool<byte>.Shared.Rent(65_536);
        Span<byte> fileDigest = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> pathStack = stackalloc byte[512];
        ReadOnlySpan<byte> zero = [0];
        try
        {
            foreach (var (relative, fullPath) in files)
            {
                try
                {
                    using var stream = File.OpenRead(fullPath);
                    int read;
                    while ((read = stream.Read(readBuffer, 0, readBuffer.Length)) > 0)
                    {
                        fileHash.AppendData(readBuffer.AsSpan(0, read));
                    }

                    fileHash.TryGetHashAndReset(fileDigest, out _);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    fileHash.TryGetHashAndReset(fileDigest, out _);
                    var marker = Encoding.UTF8.GetBytes("!unreadable:" + exception.GetType().Name);
                    SHA256.HashData(marker, fileDigest);
                }

                var maxPathBytes = Encoding.UTF8.GetMaxByteCount(relative.Length);
                if (maxPathBytes <= pathStack.Length)
                {
                    var written = Encoding.UTF8.GetBytes(relative, pathStack);
                    hash.AppendData(pathStack[..written]);
                }
                else
                {
                    var rentedPath = ArrayPool<byte>.Shared.Rent(maxPathBytes);
                    try
                    {
                        var written = Encoding.UTF8.GetBytes(relative, rentedPath);
                        hash.AppendData(rentedPath.AsSpan(0, written));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rentedPath);
                    }
                }

                hash.AppendData(zero);
                hash.AppendData(fileDigest);
                hash.AppendData(zero);
            }

            Span<byte> finalDigest = stackalloc byte[SHA256.HashSizeInBytes];
            hash.TryGetHashAndReset(finalDigest, out _);
            return Convert.ToHexStringLower(finalDigest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    public static WorkspaceScan Discover(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var files = Enumerate(root);
        var projects = new List<ProjectInfo>();
        var allFiles = new string[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            var (relative, fullPath) = files[i];
            allFiles[i] = relative;
            if (relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                projects.Add(ReadProject(root, relative, fullPath));
            }
        }

        projects.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new WorkspaceScan(root, projects, allFiles);
    }

    public static IReadOnlyList<(string Relative, string FullPath)> ProjectFiles(
        WorkspaceScan scan,
        ProjectInfo project,
        IReadOnlyList<(string Relative, string FullPath)>? allFiles = null)
    {
        allFiles ??= Enumerate(scan.Root);
        var prefix = WorkspacePath.NormalizeRelative(project.Directory).Trim('/', ' ');
        if (prefix.Length == 0)
        {
            return allFiles;
        }

        var result = new List<(string Relative, string FullPath)>();
        var prefixSpan = prefix.AsSpan();
        for (var i = 0; i < allFiles.Count; i++)
        {
            var file = allFiles[i];
            var rel = file.Relative.Contains('\\')
                ? WorkspacePath.NormalizeRelative(file.Relative).AsSpan().TrimStart('/')
                : file.Relative.AsSpan().TrimStart('/');
            if (VerificationPaths.IsUnderNormalizedPrefix(rel, prefixSpan))
            {
                result.Add(file);
            }
        }

        return result;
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
    private static readonly SearchValues<char> NonCodeTriggers = SearchValues.Create(['/', '"', '\'']);

    public static string StripComments(string source)
    {
        if (!source.Contains("//", StringComparison.Ordinal) && !source.Contains("/*", StringComparison.Ordinal))
        {
            return source;
        }

        var rented = ArrayPool<char>.Shared.Rent(source.Length);
        try
        {
            var buffer = rented.AsSpan(0, source.Length);
            var state = LexState.Code;
            var rawQuotes = 0;
            var written = 0;
            for (var index = 0; index < source.Length; index++)
            {
                var current = source[index];
                var next = index + 1 < source.Length ? source[index + 1] : '\0';
                switch (state)
                {
                    case LexState.Code:
                        if (current == '/' && next == '/')
                        {
                            buffer[written++] = ' ';
                            buffer[written++] = ' ';
                            index++;
                            state = LexState.LineComment;
                        }
                        else if (current == '/' && next == '*')
                        {
                            buffer[written++] = ' ';
                            buffer[written++] = ' ';
                            index++;
                            state = LexState.BlockComment;
                        }
                        else if (current == '"')
                        {
                            var quotes = QuoteRun(source, index);
                            if (quotes >= 3)
                            {
                                source.AsSpan(index, quotes).CopyTo(buffer[written..]);
                                written += quotes;
                                index += quotes - 1;
                                rawQuotes = quotes;
                                state = LexState.RawString;
                            }
                            else
                            {
                                buffer[written++] = current;
                                state = IsVerbatimString(source, index) ? LexState.VerbatimString : LexState.String;
                            }
                        }
                        else if (current == '\'')
                        {
                            buffer[written++] = current;
                            state = LexState.Char;
                        }
                        else
                        {
                            buffer[written++] = current;
                        }

                        break;
                    case LexState.LineComment:
                        if (current == '\n')
                        {
                            buffer[written++] = '\n';
                            state = LexState.Code;
                        }
                        else
                        {
                            buffer[written++] = ' ';
                        }

                        break;
                    case LexState.BlockComment:
                        if (current == '*' && next == '/')
                        {
                            buffer[written++] = ' ';
                            buffer[written++] = ' ';
                            index++;
                            state = LexState.Code;
                        }
                        else
                        {
                            buffer[written++] = current == '\n' ? '\n' : ' ';
                        }

                        break;
                    case LexState.String:
                        buffer[written++] = current;
                        if (current == '\\' && index + 1 < source.Length)
                        {
                            buffer[written++] = source[++index];
                        }
                        else if (current == '"')
                        {
                            state = LexState.Code;
                        }

                        break;
                    case LexState.VerbatimString:
                        buffer[written++] = current;
                        if (current == '"')
                        {
                            if (next == '"')
                            {
                                buffer[written++] = source[++index];
                            }
                            else
                            {
                                state = LexState.Code;
                            }
                        }

                        break;
                    case LexState.Char:
                        buffer[written++] = current;
                        if (current == '\\' && index + 1 < source.Length)
                        {
                            buffer[written++] = source[++index];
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
                            source.AsSpan(index, quotes).CopyTo(buffer[written..]);
                            written += quotes;
                            index += quotes - 1;
                            if (quotes >= rawQuotes)
                            {
                                state = LexState.Code;
                            }
                        }
                        else
                        {
                            buffer[written++] = current;
                        }

                        break;
                }
            }

            return new string(buffer[..written]);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>Blanks comments, literal string/char contents and interpolation literal text while preserving expression code.</summary>
    public static string StripNonCode(string source)
    {
        if (source.AsSpan().IndexOfAny(NonCodeTriggers) < 0)
        {
            return source;
        }

        var rented = ArrayPool<char>.Shared.Rent(source.Length);
        try
        {
            var buffer = rented.AsSpan(0, source.Length);
            source.CopyTo(buffer);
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
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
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

    private static void BlankLineComment(string source, Span<char> buffer, ref int index)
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

    private static void BlankBlockComment(string source, Span<char> buffer, ref int index)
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

    private static void BlankCharLiteral(string source, Span<char> buffer, ref int index)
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
        Span<char> buffer,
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
        Span<char> buffer,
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
        Span<char> buffer,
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

    private static void MaskInterpolationHole(string source, Span<char> buffer, ref int index, int closeCount)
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

    private static void BlankRange(Span<char> buffer, int start, int length)
    {
        for (var index = 0; index < length && start + index < buffer.Length; index++)
        {
            Blank(buffer, start + index);
        }
    }

    private static void Blank(Span<char> buffer, int index)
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
