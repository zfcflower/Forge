using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

/// <summary>A package directory that was read and verified: its declared bytes and metadata.</summary>
internal sealed record LoadedPackage(PluginPackage Package, byte[]? Assembly, string? SourceText);

/// <summary>Safe file-system segment, hash and token helpers shared by the plugin runtime.</summary>
internal static class PluginNames
{
    public const int MaxSegmentLength = 64;

    public const int MaxPathSegmentLength = 128;

    private static readonly char[] InvalidSegmentChars =
    [
        .. Path.GetInvalidFileNameChars(),
        '/',
        '\\',
        ':',
        '"',
        '<',
        '>',
        '|',
        '*',
        '?',
    ];

    /// <summary>True for a single safe path segment: bounded, no separators, no traversal and no reserved names.</summary>
    public static bool IsSafeSegment(string? value, int maxLength = MaxSegmentLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
        {
            return false;
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal) || value is "." or "..")
        {
            return false;
        }

        // A leading dot names a host-owned area of the plugins root and is also used by temporary directories.
        if (value[0] == '.')
        {
            return false;
        }

        if (value.Contains("..", StringComparison.Ordinal) || value.AsSpan().IndexOfAny(InvalidSegmentChars) >= 0)
        {
            return false;
        }

        if (value[^1] is '.' or ' ' || IsReservedDeviceName(value))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character < ' ')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True for a lowercase 64-character SHA-256 hex digest.</summary>
    public static bool IsLowerSha256(string? value)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!IsLowerHex(character))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Validates a SHA-256 digest and returns its lowercase form.</summary>
    public static string RequireSha256(string? value, string what, string code)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PluginRuntimeException(code, $"{what} is required.");
        }

        var trimmed = value.Trim();
        if (trimmed.Length != 64)
        {
            throw new PluginRuntimeException(code, $"{what} must be a 64-character SHA-256 hex digest.");
        }

        var buffer = new char[64];
        for (var index = 0; index < trimmed.Length; index++)
        {
            var character = trimmed[index];
            if (character is >= 'A' and <= 'F')
            {
                buffer[index] = (char)(character + ('a' - 'A'));
            }
            else if (IsLowerHex(character))
            {
                buffer[index] = character;
            }
            else
            {
                throw new PluginRuntimeException(code, $"{what} must be a 64-character SHA-256 hex digest.");
            }
        }

        return new string(buffer);
    }

    public static string StripBom(string text) =>
        text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    public static string RandomToken() => RandomNumberGenerator.GetHexString(8);

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// Hash of plugin source after line-ending and trailing-newline normalization (CRLF and lone CR become LF, one
    /// trailing newline dropped), so an editor or OS that rewrites line endings does not change the recorded hash.
    /// </summary>
    public static string SourceHash(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var span = source.AsSpan();
        if (!span.Contains('\r'))
        {
            if (span.Length > 0 && span[^1] == '\n')
            {
                span = span[..^1];
            }

            return Sha256HexOfText(span);
        }

        // Normalize CRLF and lone CR to LF in a single pass into a pooled char buffer so hashing avoids two
        // intermediate full-source string allocations.
        var rented = ArrayPool<char>.Shared.Rent(span.Length);
        try
        {
            var written = NormalizeInto(span, rented);
            return Sha256HexOfText(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static int NormalizeInto(ReadOnlySpan<char> source, Span<char> destination)
    {
        // Vectorized IndexOf('\r') + CopyTo chunks beat two-pass string.Replace in both latency and allocations.
        var written = 0;
        var remaining = source;
        while (!remaining.IsEmpty)
        {
            var cr = remaining.IndexOf('\r');
            if (cr < 0)
            {
                remaining.CopyTo(destination[written..]);
                written += remaining.Length;
                break;
            }

            if (cr > 0)
            {
                remaining[..cr].CopyTo(destination[written..]);
                written += cr;
            }

            destination[written++] = '\n';
            var advance = cr + 1 < remaining.Length && remaining[cr + 1] == '\n' ? cr + 2 : cr + 1;
            remaining = remaining[advance..];
        }

        if (written > 0 && destination[written - 1] == '\n')
        {
            written--;
        }

        return written;
    }

    private static string Sha256HexOfText(ReadOnlySpan<char> text)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var written = Encoding.UTF8.GetBytes(text, buffer);
            return Sha256Hex(buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static bool IsLowerHex(char character) =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static bool IsReservedDeviceName(string value)
    {
        var dot = value.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? value : value[..dot]).TrimEnd(' ');
        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        return stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9';
    }
}

/// <summary>Normalizes and validates the declarations of a plugin package.</summary>
internal static class PluginPackageValidator
{
    public static WorkerPermissionSpec[] NormalizePermissions(
        IReadOnlyList<WorkerPermissionSpec>? declared,
        string code = "invalid_request")
    {
        if (declared is null || declared.Count == 0)
        {
            return [];
        }

        var parsed = new List<WorkerPermissionSpec>(declared.Count);
        var seen = new HashSet<(int Kind, string Scope)>();
        foreach (var entry in declared)
        {
            if (entry is null)
            {
                throw new PluginRuntimeException(code, "A permission declaration is null.");
            }

            if (entry.Kind is < 0 or > 4)
            {
                throw new PluginRuntimeException(code, $"The permission kind {entry.Kind} is not valid.");
            }

            var scope = entry.Scope?.Trim();
            if (scope is { Length: 0 })
            {
                throw new PluginRuntimeException(code, $"Permission kind {entry.Kind} declares an empty scope.");
            }

            if (!seen.Add((entry.Kind, scope ?? string.Empty)))
            {
                throw new PluginRuntimeException(code, $"Permission kind {entry.Kind} is declared more than once.");
            }

            parsed.Add(new WorkerPermissionSpec { Kind = entry.Kind, Scope = scope });
        }

        parsed.Sort(static (left, right) =>
        {
            var byKind = left.Kind.CompareTo(right.Kind);
            return byKind != 0 ? byKind : string.CompareOrdinal(left.Scope, right.Scope);
        });
        return [.. parsed];
    }

    public static PluginDependencySpec[] NormalizeDependencies(
        IReadOnlyList<PluginDependencySpec>? declared,
        string code = "invalid_request")
    {
        if (declared is null || declared.Count == 0)
        {
            return [];
        }

        var parsed = new List<PluginDependencySpec>(declared.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in declared)
        {
            if (entry is null)
            {
                throw new PluginRuntimeException(code, "A dependency declaration is null.");
            }

            var name = entry.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new PluginRuntimeException(code, "A dependency declaration has no name.");
            }

            if (!names.Add(name))
            {
                throw new PluginRuntimeException(code, $"Dependency '{name}' is declared more than once.");
            }

            parsed.Add(new PluginDependencySpec { Name = name, Version = entry.Version?.Trim() ?? string.Empty });
        }

        parsed.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Version, right.Version);
        });
        return [.. parsed];
    }

    public static PluginManifest NormalizeManifest(
        PluginManifest? manifest,
        string? expectedId,
        string? expectedVersion,
        string? expectedAssemblySha256,
        string code)
    {
        if (manifest is null)
        {
            throw new PluginRuntimeException(code, "The plugin manifest is missing.");
        }

        if (manifest.SchemaVersion != 1)
        {
            throw new PluginRuntimeException(code, $"Unsupported plugin manifest schema version {manifest.SchemaVersion}.");
        }

        var pluginId = manifest.PluginId ?? string.Empty;
        var version = manifest.Version ?? string.Empty;
        if (!PluginNames.IsSafeSegment(pluginId))
        {
            throw new PluginRuntimeException(code, $"'{pluginId}' is not a usable plugin id.");
        }

        if (!PluginNames.IsSafeSegment(version))
        {
            throw new PluginRuntimeException(code, $"'{version}' is not a usable plugin version.");
        }

        if (expectedId is not null && !string.Equals(pluginId, expectedId, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The manifest declares plugin id '{pluginId}', not '{expectedId}'.");
        }

        if (expectedVersion is not null && !string.Equals(version, expectedVersion, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The manifest declares version '{version}', not '{expectedVersion}'.");
        }

        var entryType = RequireIdentifier(manifest.EntryTypeName, "entryTypeName", code, 512);
        var assemblySha = PluginNames.RequireSha256(manifest.AssemblySha256, "assemblySha256", code);
        if (expectedAssemblySha256 is not null &&
            !string.Equals(assemblySha, expectedAssemblySha256, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The manifest assembly hash '{assemblySha}' does not match the assembly.");
        }

        var tools = new List<PluginToolManifest>(manifest.Tools?.Count ?? 0);
        var toolNames = new HashSet<string>(StringComparer.Ordinal);
        if (manifest.Tools is { } declaredTools)
        {
            foreach (var tool in declaredTools)
            {
                if (tool is null)
                {
                    throw new PluginRuntimeException(code, "The plugin manifest declares a null tool.");
                }

                var name = RequireIdentifier(tool.Name, "tool name", code, 256);
                if (!toolNames.Add(name))
                {
                    throw new PluginRuntimeException(code, $"Tool '{name}' is declared more than once.");
                }

                if (tool.SideEffect is < 0 or > 2)
                {
                    throw new PluginRuntimeException(code, $"Tool '{name}' declares an unknown side effect {tool.SideEffect}.");
                }

                var schema = string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson;
                ValidateSchema(schema, code, name);
                tools.Add(new PluginToolManifest
                {
                    Name = name,
                    Description = tool.Description ?? string.Empty,
                    InputSchemaJson = schema,
                    SideEffect = tool.SideEffect,
                    MethodName = RequireIdentifier(tool.MethodName, $"tool '{name}' method name", code, 512),
                    ArgTypeName = RequireIdentifier(tool.ArgTypeName, $"tool '{name}' argument type", code, 512),
                });
            }
        }

        tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        var commands = new List<PluginCommandManifest>(manifest.Commands?.Count ?? 0);
        var commandNames = new HashSet<string>(StringComparer.Ordinal);
        if (manifest.Commands is { } declaredCommands)
        {
            foreach (var command in declaredCommands)
            {
                if (command is null)
                {
                    throw new PluginRuntimeException(code, "The plugin manifest declares a null command.");
                }

                var name = RequireIdentifier(command.Name, "command name", code, 256);
                if (!commandNames.Add(name))
                {
                    throw new PluginRuntimeException(code, $"Command '{name}' is declared more than once.");
                }

                commands.Add(new PluginCommandManifest
                {
                    Name = name,
                    Description = command.Description ?? string.Empty,
                    MethodName = RequireIdentifier(command.MethodName, $"command '{name}' method name", code, 512),
                });
            }
        }

        commands.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        var permissions = NormalizePermissions(manifest.Permissions, code);
        return new PluginManifest
        {
            SchemaVersion = 1,
            PluginId = pluginId,
            Version = version,
            EntryTypeName = entryType,
            AssemblySha256 = assemblySha,
            Tools = tools,
            Commands = commands,
            Permissions = permissions,
        };
    }

    public static bool SamePermissions(IReadOnlyList<WorkerPermissionSpec> left, IReadOnlyList<WorkerPermissionSpec> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index].Kind != right[index].Kind ||
                !string.Equals(left[index].Scope, right[index].Scope, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string RequireIdentifier(string? value, string what, string code, int maxLength)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Length > maxLength ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The plugin manifest has no valid {what}.");
        }

        return value;
    }

    private static void ValidateSchema(string schema, string code, string toolName)
    {
        try
        {
            using var document = JsonDocument.Parse(schema);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new PluginRuntimeException(code, $"Tool '{toolName}' input schema is not a JSON object.");
            }
        }
        catch (JsonException exception)
        {
            throw new PluginRuntimeException(code, $"Tool '{toolName}' input schema is not valid JSON: {exception.Message}", exception);
        }
    }
}

/// <summary>
/// Length-framed, domain-separated fingerprint over everything the recorded hashes cover besides the normalized source:
/// the manifest document, the assembly digest, declared dependencies and declared permissions.
/// </summary>
internal static class PluginPackageFingerprint
{
    private const string SchemaMarker = "forge.declarative-plugin-fingerprint/v1";

    private readonly record struct Entry(string Domain, string Key, string Value);

    public static string Compute(PluginDependencySpec[] dependencies, PluginManifest manifest, string assemblySha256)
    {
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, WorkerJsonContext.Default.PluginManifest);
        var manifestSha = PluginNames.Sha256Hex(manifestBytes);
        var entries = new List<Entry>(dependencies.Length + manifest.Permissions.Count + 2)
        {
            new("assembly", "sha256", assemblySha256),
            new("manifest", "json-sha256", manifestSha),
        };
        foreach (var dependency in dependencies)
        {
            entries.Add(new Entry("dep", dependency.Name, dependency.Version));
        }

        foreach (var permission in manifest.Permissions)
        {
            entries.Add(new Entry("perm", permission.Kind.ToString(CultureInfo.InvariantCulture), permission.Scope ?? string.Empty));
        }

        entries.Sort(CompareEntries);
        var writer = new ArrayBufferWriter<byte>(256);
        WriteField(writer, SchemaMarker);
        var distinct = 0;
        for (var index = 0; index < entries.Count; index++)
        {
            if (index == 0 || CompareEntries(entries[index - 1], entries[index]) != 0)
            {
                distinct++;
            }
        }

        WriteField(writer, distinct.ToString(CultureInfo.InvariantCulture));
        for (var index = 0; index < entries.Count; index++)
        {
            if (index > 0 && CompareEntries(entries[index - 1], entries[index]) == 0)
            {
                continue;
            }

            WriteField(writer, entries[index].Domain);
            WriteField(writer, entries[index].Key);
            WriteField(writer, entries[index].Value);
        }

        return PluginNames.Sha256Hex(writer.WrittenSpan);
    }

    private static int CompareEntries(Entry left, Entry right)
    {
        var byDomain = string.CompareOrdinal(left.Domain, right.Domain);
        if (byDomain != 0)
        {
            return byDomain;
        }

        var byKey = string.CompareOrdinal(left.Key, right.Key);
        return byKey != 0 ? byKey : string.CompareOrdinal(left.Value, right.Value);
    }

    private static void WriteField(ArrayBufferWriter<byte> buffer, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        var header = buffer.GetSpan(12);
        if (!Utf8Formatter.TryFormat(byteCount, header, out var written))
        {
            throw new InvalidOperationException("The dependency fingerprint frame length could not be formatted.");
        }

        header[written] = (byte)'\n';
        buffer.Advance(written + 1);
        if (byteCount == 0)
        {
            return;
        }

        var payload = buffer.GetSpan(byteCount);
        Encoding.UTF8.GetBytes(value, payload);
        buffer.Advance(byteCount);
    }
}
