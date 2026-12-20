using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Abstractions.Logging;
using Forge.Approval;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

public sealed partial class PluginRuntimeService
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private string PluginDirectory(string pluginId) => Path.Combine(pluginsRoot, pluginId);

    private string PendingDirectory(string pluginId) => Path.Combine(pendingRoot, pluginId);

    private string VersionsDirectory(string pluginId) => Path.Combine(PluginDirectory(pluginId), VersionsDirectoryName);

    private string StatePath(string pluginId) => Path.Combine(PluginDirectory(pluginId), StateFileName);

    private async Task<PluginRuntimeState?> ReadStateAsync(string pluginId, CancellationToken ct)
    {
        var path = StatePath(pluginId);
        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = await ReadFileAsync(path, MaxManifestBytes, "invalid_state", $"The state file of '{pluginId}'", ct).ConfigureAwait(false);
        PluginRuntimeState? state;
        try
        {
            state = JsonSerializer.Deserialize(bytes, PluginRuntimeJsonContext.Default.PluginRuntimeState);
        }
        catch (JsonException exception)
        {
            throw new PluginRuntimeException("invalid_state", $"The state file of '{pluginId}' is not valid JSON: {exception.Message}", exception);
        }

        if (state is null)
        {
            throw new PluginRuntimeException("invalid_state", $"The state file of '{pluginId}' is empty.");
        }

        ValidateState(state, pluginId);
        return state;
    }

    private async Task WriteStateAsync(string pluginId, PluginRuntimeState state, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, PluginRuntimeJsonContext.Default.PluginRuntimeState);
        await WriteAtomicAsync(StatePath(pluginId), bytes, ct).ConfigureAwait(false);
    }

    private async Task RestoreStateAsync(string pluginId, PluginRuntimeState? previousState)
    {
        if (previousState is null)
        {
            var path = StatePath(pluginId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return;
        }

        await WriteStateAsync(pluginId, previousState, CancellationToken.None).ConfigureAwait(false);
    }

    private static void ValidateState(PluginRuntimeState state, string pluginId)
    {
        if (state.SchemaVersion != 1)
        {
            throw new PluginRuntimeException("invalid_state", $"The state of '{pluginId}' uses unsupported schema version {state.SchemaVersion}.");
        }

        if (!string.Equals(state.PluginId, pluginId, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException("invalid_state", $"The state file declares plugin id '{state.PluginId}', not '{pluginId}'.");
        }

        if (state.Active is null)
        {
            throw new PluginRuntimeException("invalid_state", $"The state of '{pluginId}' has no active version.");
        }

        ValidatePointer(state.Active, pluginId, "active");
        foreach (var pointer in state.History ?? [])
        {
            if (pointer is null)
            {
                throw new PluginRuntimeException("invalid_state", $"The state of '{pluginId}' contains a null history entry.");
            }

            ValidatePointer(pointer, pluginId, "history");
        }
    }

    private static void ValidatePointer(PluginVersionPointer pointer, string pluginId, string role)
    {
        if (!PluginNames.IsSafeSegment(pointer.Version))
        {
            throw new PluginRuntimeException("invalid_state", $"The {role} version of '{pluginId}' is not a usable version segment.");
        }

        if (!PluginNames.IsSafeSegment(pointer.Directory, PluginNames.MaxPathSegmentLength))
        {
            throw new PluginRuntimeException("invalid_state", $"The {role} directory of '{pluginId}' is not a usable path segment.");
        }

        if (!PluginNames.IsLowerSha256(pointer.SourceHash) ||
            !PluginNames.IsLowerSha256(pointer.AssemblySha256) ||
            !PluginNames.IsLowerSha256(pointer.DependencyHash))
        {
            throw new PluginRuntimeException("invalid_state", $"The {role} hashes of '{pluginId}' are not valid SHA-256 digests.");
        }

        if (!string.Equals(pointer.SdkVersion, SdkVersion, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException("invalid_state", $"The {role} of '{pluginId}' targets unknown SDK '{pointer.SdkVersion}'.");
        }
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"The path '{path}' has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Path.GetFileName(path) + ".tmp-" + PluginNames.RandomToken());
        try
        {
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temporary);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("plugin.runtime.cleanup", $"The temporary file '{path}' could not be removed.", exception);
        }
    }

    private static async Task<byte[]> ReadFileAsync(
        string path,
        int maxBytes,
        string code,
        string what,
        CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
            {
                throw new PluginRuntimeException(code, $"{what} is missing: '{path}'.");
            }

            EnsureNoLink(path, code, what);
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length > maxBytes)
            {
                throw new PluginRuntimeException(code, $"{what} exceeds the {maxBytes}-byte limit.");
            }

            var bytes = length == 0 ? [] : new byte[(int)length];
            if (bytes.Length > 0)
            {
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            }

            if (stream.Length != length)
            {
                throw new PluginRuntimeException(code, $"{what} changed while it was being read.");
            }

            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginRuntimeException(code, $"{what} could not be read: {exception.Message}", exception);
        }
    }

    private static async Task<(byte[]? Bytes, string Sha256)> ReadAssemblyAsync(
        string path,
        string code,
        bool includeBytes,
        CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
            {
                throw new PluginRuntimeException(code, $"The plugin assembly is missing: '{path}'.");
            }

            EnsureNoLink(path, code, "The plugin assembly");
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length == 0)
            {
                throw new PluginRuntimeException(code, "The plugin assembly is empty.");
            }

            if (length > MaxAssemblyBytes)
            {
                throw new PluginRuntimeException(code, $"The plugin assembly exceeds the {MaxAssemblyBytes}-byte limit.");
            }

            if (!includeBytes)
            {
                var digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                if (stream.Position != length)
                {
                    throw new PluginRuntimeException(code, "The plugin assembly changed while it was being read.");
                }

                return (null, Convert.ToHexStringLower(digest));
            }

            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (stream.Length != length)
            {
                throw new PluginRuntimeException(code, "The plugin assembly changed while it was being read.");
            }

            return (bytes, PluginNames.Sha256Hex(bytes));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginRuntimeException(code, $"The plugin assembly could not be read: {exception.Message}", exception);
        }
    }

    private static async Task<byte[]> ReadAssemblyFileAsync(
        string path,
        string code,
        string expectedSha256,
        CancellationToken ct)
    {
        var (bytes, actual) = await ReadAssemblyAsync(path, code, includeBytes: true, ct).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(
                code,
                $"The plugin assembly hash '{actual}' no longer matches the approved hash '{expectedSha256}'.");
        }

        return bytes!;
    }

    private static void EnsureNoLink(string path, string code, string what)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginRuntimeException(code, $"{what} '{path}' could not be inspected: {exception.Message}", exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new PluginRuntimeException(code, $"{what} '{path}' is a link; links are not permitted.");
        }
    }

    private static void EnsureWithin(string root, string candidate, string code)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullCandidate = Path.GetFullPath(candidate);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(prefix, comparison))
        {
            throw new PluginRuntimeException(code, $"The path '{fullCandidate}' is outside '{fullRoot}'.");
        }
    }

    private static async Task WritePackageFilesAsync(
        string directory,
        PluginPackageMetadata metadata,
        PluginManifest manifest,
        byte[] assembly,
        string? source,
        CancellationToken ct)
    {
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, WorkerJsonContext.Default.PluginManifest);
        if (manifestBytes.Length > MaxManifestBytes)
        {
            throw new PluginRuntimeException("invalid_package", $"The plugin manifest is {manifestBytes.Length} bytes; the limit is {MaxManifestBytes}.");
        }

        var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, PluginRuntimeJsonContext.Default.PluginPackageMetadata);
        if (metadataBytes.Length > MaxManifestBytes)
        {
            throw new PluginRuntimeException("invalid_package", $"The plugin metadata is {metadataBytes.Length} bytes; the limit is {MaxManifestBytes}.");
        }

        await File.WriteAllBytesAsync(Path.Combine(directory, ManifestFileName), manifestBytes, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(directory, MetadataFileName), metadataBytes, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(directory, AssemblyFileName), assembly, ct).ConfigureAwait(false);
        if (source is not null)
        {
            var sourceBytes = Encoding.UTF8.GetBytes(source);
            if (sourceBytes.Length > MaxSourceBytes)
            {
                throw new PluginRuntimeException("invalid_package", $"The plugin source is {sourceBytes.Length} bytes; the limit is {MaxSourceBytes}.");
            }

            await File.WriteAllBytesAsync(Path.Combine(directory, SourceFileName), sourceBytes, ct).ConfigureAwait(false);
        }
    }

    private static bool ValidatePackageDirectoryEntries(string directory, string code, string what)
    {
        if (!Directory.Exists(directory))
        {
            throw new PluginRuntimeException(code, $"{what} does not exist: '{directory}'.");
        }

        EnsureNoLink(directory, code, what);
        var hasManifest = false;
        var hasAssembly = false;
        var hasMetadata = false;
        var hasSource = false;
        foreach (var entry in Directory.GetFileSystemEntries(directory))
        {
            var name = Path.GetFileName(entry);
            EnsureNoLink(entry, code, $"{what} entry");
            if (Directory.Exists(entry))
            {
                throw new PluginRuntimeException(code, $"{what} contains the unexpected directory '{name}'.");
            }

            if (string.Equals(name, ManifestFileName, StringComparison.Ordinal))
            {
                hasManifest = true;
            }
            else if (string.Equals(name, AssemblyFileName, StringComparison.Ordinal))
            {
                hasAssembly = true;
            }
            else if (string.Equals(name, MetadataFileName, StringComparison.Ordinal))
            {
                hasMetadata = true;
            }
            else if (string.Equals(name, SourceFileName, StringComparison.Ordinal))
            {
                hasSource = true;
            }
            else
            {
                throw new PluginRuntimeException(code, $"{what} contains the unexpected file '{name}'.");
            }
        }

        if (!hasManifest || !hasAssembly || !hasMetadata)
        {
            throw new PluginRuntimeException(code, $"{what} is missing required package files.");
        }

        return hasSource;
    }

    private static async Task<LoadedPackage> ReadPackageAsync(
        string directory,
        string expectedPluginId,
        string? expectedVersion,
        string code,
        bool includePayload,
        CancellationToken ct)
    {
        var hasSourceFile = ValidatePackageDirectoryEntries(directory, code, $"The package of '{expectedPluginId}'");
        var manifestBytes = await ReadFileAsync(
            Path.Combine(directory, ManifestFileName),
            MaxManifestBytes,
            code,
            "The plugin manifest",
            ct).ConfigureAwait(false);
        var metadataBytes = await ReadFileAsync(
            Path.Combine(directory, MetadataFileName),
            MaxManifestBytes,
            code,
            "The plugin metadata",
            ct).ConfigureAwait(false);
        var (assembly, actualAssemblySha) = await ReadAssemblyAsync(
            Path.Combine(directory, AssemblyFileName),
            code,
            includePayload,
            ct).ConfigureAwait(false);

        var parsedManifest = ParseManifest(manifestBytes, code);
        var manifest = PluginPackageValidator.NormalizeManifest(parsedManifest, expectedPluginId, expectedVersion, null, code);
        var metadata = DeserializeMetadata(metadataBytes, code);
        if (metadata.SchemaVersion != 1)
        {
            throw new PluginRuntimeException(code, $"The plugin metadata uses unsupported schema version {metadata.SchemaVersion}.");
        }

        if (!string.Equals(metadata.PluginId, expectedPluginId, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The plugin metadata declares id '{metadata.PluginId}', not '{expectedPluginId}'.");
        }

        if (!string.Equals(metadata.Version, manifest.Version, StringComparison.Ordinal) ||
            (expectedVersion is not null && !string.Equals(metadata.Version, expectedVersion, StringComparison.Ordinal)))
        {
            throw new PluginRuntimeException(code, $"The plugin metadata version '{metadata.Version}' does not match the manifest.");
        }

        if (!string.Equals(metadata.SdkVersion, SdkVersion, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The plugin metadata targets unknown SDK '{metadata.SdkVersion}'.");
        }

        if (!string.Equals(manifest.AssemblySha256, actualAssemblySha, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The plugin assembly hash '{actualAssemblySha}' does not match the manifest hash '{manifest.AssemblySha256}'.");
        }

        if (!string.Equals(metadata.AssemblySha256, actualAssemblySha, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, $"The plugin assembly hash '{actualAssemblySha}' does not match the staged hash '{metadata.AssemblySha256}'.");
        }

        if (!PluginNames.IsLowerSha256(metadata.SourceHash) || !PluginNames.IsLowerSha256(metadata.DependencyHash))
        {
            throw new PluginRuntimeException(code, "The plugin metadata has invalid hashes.");
        }

        var dependencies = PluginPackageValidator.NormalizeDependencies(metadata.Dependencies, code);
        var metadataPermissions = PluginPackageValidator.NormalizePermissions(metadata.Permissions, code);
        if (!PluginPackageValidator.SamePermissions(manifest.Permissions, metadataPermissions))
        {
            throw new PluginRuntimeException(code, "The plugin metadata permissions do not match the manifest permissions.");
        }

        string sourceHash;
        string? sourceText = null;
        if (metadata.IsPrebuilt)
        {
            if (hasSourceFile)
            {
                throw new PluginRuntimeException(code, "A prebuilt plugin package must not carry source.cs.");
            }

            sourceHash = actualAssemblySha;
        }
        else
        {
            if (!hasSourceFile)
            {
                throw new PluginRuntimeException(code, "A source plugin package is missing source.cs.");
            }

            var sourceBytes = await ReadFileAsync(
                Path.Combine(directory, SourceFileName),
                MaxSourceBytes,
                code,
                "The plugin source",
                ct).ConfigureAwait(false);
            string decoded;
            try
            {
                decoded = StrictUtf8.GetString(sourceBytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new PluginRuntimeException(code, "The plugin source is not valid UTF-8.", exception);
            }

            sourceText = PluginNames.StripBom(decoded);
            if (sourceText.Length > MaxSourceChars)
            {
                throw new PluginRuntimeException(code, $"The plugin source is {sourceText.Length} chars; the limit is {MaxSourceChars}.");
            }

            sourceHash = Hashing.SourceHash(sourceText);
        }

        if (!string.Equals(metadata.SourceHash, sourceHash, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, "The plugin source no longer matches its recorded source hash.");
        }

        var dependencyHash = PluginPackageFingerprint.Compute(dependencies, manifest, actualAssemblySha);
        if (!string.Equals(metadata.DependencyHash, dependencyHash, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(code, "The plugin package metadata no longer matches its recorded dependency hash.");
        }

        var diagnostics = metadata.Diagnostics ?? [];
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic is null)
            {
                throw new PluginRuntimeException(code, "The plugin metadata contains a null diagnostic.");
            }
        }

        var staged = new StagedPlugin
        {
            PluginId = expectedPluginId,
            Version = manifest.Version,
            SourceHash = sourceHash,
            AssemblySha256 = actualAssemblySha,
            DependencyHash = dependencyHash,
            SdkVersion = SdkVersion,
            IsPrebuilt = metadata.IsPrebuilt,
            Manifest = manifest,
            Permissions = manifest.Permissions,
            Dependencies = dependencies,
            Diagnostics = diagnostics,
            StagedAt = metadata.StagedAt,
        };
        return new LoadedPackage(staged, assembly, includePayload ? sourceText : null);
    }

    private static PluginManifest ParseManifest(byte[] bytes, string code)
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, WorkerJsonContext.Default.PluginManifest)
                ?? throw new PluginRuntimeException(code, "The plugin manifest is empty.");
        }
        catch (JsonException exception)
        {
            throw new PluginRuntimeException(code, $"The plugin manifest is not valid JSON: {exception.Message}", exception);
        }
    }

    private static PluginPackageMetadata DeserializeMetadata(byte[] bytes, string code)
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, PluginRuntimeJsonContext.Default.PluginPackageMetadata)
                ?? throw new PluginRuntimeException(code, "The plugin metadata is empty.");
        }
        catch (JsonException exception)
        {
            throw new PluginRuntimeException(code, $"The plugin metadata is not valid JSON: {exception.Message}", exception);
        }
    }

    private async Task<LoadedPackage> LoadVersionPackageAsync(
        string pluginId,
        PluginVersionPointer pointer,
        string code,
        CancellationToken ct,
        bool includePayload = false)
    {
        var versionsDirectory = VersionsDirectory(pluginId);
        var directory = Path.Combine(versionsDirectory, pointer.Directory);
        EnsureWithin(versionsDirectory, directory, "invalid_state");
        var key = new PackageCacheKey(
            pluginId,
            pointer.Version,
            pointer.Directory,
            pointer.SourceHash,
            pointer.AssemblySha256,
            pointer.DependencyHash,
            pointer.SdkVersion);
        var hasPreSignature = TryReadPackageSignature(directory, out var preSignature);
        if (!includePayload &&
            hasPreSignature &&
            verifiedPackages.TryGetValue(key, out var cached) &&
            cached.Signature == preSignature)
        {
            return cached.Package;
        }

        var loaded = await ReadPackageAsync(directory, pluginId, pointer.Version, code, includePayload, ct).ConfigureAwait(false);
        if (!MatchesPointer(pointer, loaded.Staged))
        {
            throw new PluginRuntimeException(code, $"The installed bytes of '{pluginId}' {pointer.Version} no longer match the recorded hashes.");
        }

        if (!includePayload &&
            hasPreSignature &&
            TryReadPackageSignature(directory, out var postSignature) &&
            preSignature == postSignature)
        {
            verifiedPackages[key] = new VerifiedPackageCacheEntry(loaded, postSignature);
        }

        return loaded;
    }

    private void InvalidateVerifiedPackages(string pluginId)
    {
        foreach (var pair in verifiedPackages)
        {
            if (string.Equals(pair.Key.PluginId, pluginId, StringComparison.Ordinal))
            {
                verifiedPackages.TryRemove(pair.Key, out _);
            }
        }
    }

    private static bool TryReadPackageSignature(string directory, out PackageFileSignature signature)
    {
        signature = default;
        try
        {
            var hasSource = ValidatePackageDirectoryEntries(directory, "invalid_package", "The installed package");
            var directoryAttributes = File.GetAttributes(directory);
            if ((directoryAttributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            if (!TryFileStamp(directory, ManifestFileName, out var manifest) ||
                !TryFileStamp(directory, MetadataFileName, out var metadata) ||
                !TryFileStamp(directory, AssemblyFileName, out var assembly))
            {
                return false;
            }

            var source = default(PackageFileStamp);
            if (hasSource && !TryFileStamp(directory, SourceFileName, out source))
            {
                return false;
            }

            signature = new PackageFileSignature(
                (int)directoryAttributes,
                manifest,
                metadata,
                assembly,
                hasSource,
                source);
            return true;
        }
        catch (Exception exception) when (exception is PluginRuntimeException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryFileStamp(string directory, string name, out PackageFileStamp stamp)
    {
        stamp = default;
        var path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            return false;
        }

        var info = new FileInfo(path);
        info.Refresh();
        var attributes = info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        stamp = new PackageFileStamp(info.Length, info.LastWriteTimeUtc.Ticks, (int)attributes);
        return true;
    }

    private readonly record struct PackageCacheKey(
        string PluginId,
        string Version,
        string Directory,
        string SourceHash,
        string AssemblySha256,
        string DependencyHash,
        string SdkVersion);

    private readonly record struct PackageFileStamp(long Length, long LastWriteUtcTicks, int Attributes);

    private readonly record struct PackageFileSignature(
        int DirectoryAttributes,
        PackageFileStamp Manifest,
        PackageFileStamp Metadata,
        PackageFileStamp Assembly,
        bool HasSource,
        PackageFileStamp Source);

    private sealed record VerifiedPackageCacheEntry(LoadedPackage Package, PackageFileSignature Signature);

    private async Task<byte[]> LoadApprovedAssemblyAsync(
        string pluginId,
        PluginVersionPointer pointer,
        CancellationToken ct)
    {
        var versionsDirectory = VersionsDirectory(pluginId);
        var directory = Path.Combine(versionsDirectory, pointer.Directory);
        EnsureWithin(versionsDirectory, directory, "invalid_state");
        return await ReadAssemblyFileAsync(
            Path.Combine(directory, AssemblyFileName),
            "invalid_package",
            pointer.AssemblySha256,
            ct).ConfigureAwait(false);
    }

    private static bool MatchesPointer(PluginVersionPointer pointer, StagedPlugin staged) =>
        string.Equals(pointer.Version, staged.Version, StringComparison.Ordinal) &&
        string.Equals(pointer.SourceHash, staged.SourceHash, StringComparison.Ordinal) &&
        string.Equals(pointer.AssemblySha256, staged.AssemblySha256, StringComparison.Ordinal) &&
        string.Equals(pointer.DependencyHash, staged.DependencyHash, StringComparison.Ordinal) &&
        string.Equals(pointer.SdkVersion, staged.SdkVersion, StringComparison.Ordinal);

    private static PluginPackageMetadata ToMetadata(StagedPlugin staged) => new()
    {
        PluginId = staged.PluginId,
        Version = staged.Version,
        SourceHash = staged.SourceHash,
        AssemblySha256 = staged.AssemblySha256,
        DependencyHash = staged.DependencyHash,
        SdkVersion = staged.SdkVersion,
        IsPrebuilt = staged.IsPrebuilt,
        Dependencies = [.. staged.Dependencies],
        Permissions = [.. staged.Permissions],
        Diagnostics = [.. staged.Diagnostics],
        StagedAt = staged.StagedAt,
    };

    private static StagedPlugin ToStagedPlugin(PluginPackageMetadata metadata, PluginManifest manifest) => new()
    {
        PluginId = metadata.PluginId,
        Version = metadata.Version,
        SourceHash = metadata.SourceHash,
        AssemblySha256 = metadata.AssemblySha256,
        DependencyHash = metadata.DependencyHash,
        SdkVersion = metadata.SdkVersion,
        IsPrebuilt = metadata.IsPrebuilt,
        Manifest = manifest,
        Permissions = manifest.Permissions,
        Dependencies = metadata.Dependencies,
        Diagnostics = metadata.Diagnostics,
        StagedAt = metadata.StagedAt,
    };

    private static PluginRecord Candidate(string pluginId, StagedPlugin staged) => new()
    {
        PluginId = pluginId,
        Version = staged.Version,
        SourceHash = staged.SourceHash,
        DependencyHash = staged.DependencyHash,
        SdkVersion = staged.SdkVersion,
    };

    private static InstalledPlugin BuildInstalled(
        string pluginId,
        StagedPlugin staged,
        PluginRecord? record,
        ApprovalDecision decision) => new()
    {
        PluginId = pluginId,
        Version = staged.Version,
        Status = record?.Status ?? PluginStatus.Draft,
        IsRunnable = decision.IsAllowed,
        StatusReason = decision.IsAllowed ? null : decision.Reason,
        Manifest = staged.Manifest,
        SourceHash = staged.SourceHash,
        AssemblySha256 = staged.AssemblySha256,
        DependencyHash = staged.DependencyHash,
        SdkVersion = staged.SdkVersion,
        Permissions = staged.Permissions,
        Dependencies = staged.Dependencies,
        ToolNames = [.. staged.Manifest.Tools.Select(static tool => tool.Name)],
        CommandNames = [.. staged.Manifest.Commands.Select(static command => command.Name)],
    };

    private async Task<InstalledPlugin> BuildInstalledViewAsync(
        string pluginId,
        PluginVersionPointer active,
        PluginRecord? record,
        CancellationToken ct)
    {
        try
        {
            var loaded = await LoadVersionPackageAsync(pluginId, active, "invalid_package", ct).ConfigureAwait(false);
            var decision = ApprovalEngine.Evaluate(Candidate(pluginId, loaded.Staged), record);
            return BuildInstalled(pluginId, loaded.Staged, record, decision);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is PluginRuntimeException or IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn(
                "plugin.runtime.list",
                $"The installed package of '{pluginId}' {active.Version} could not be verified; reporting it as not runnable.",
                exception);
            return new InstalledPlugin
            {
                PluginId = pluginId,
                Version = active.Version,
                Status = record?.Status ?? PluginStatus.Draft,
                IsRunnable = false,
                StatusReason = exception.Message,
                SourceHash = active.SourceHash,
                AssemblySha256 = active.AssemblySha256,
                DependencyHash = active.DependencyHash,
                SdkVersion = active.SdkVersion,
            };
        }
    }

    private static void DeleteTreeStrict(string path, string code, string what)
    {
        if (!Directory.Exists(path))
        {
            if (!File.Exists(path))
            {
                return;
            }

            EnsureNoLink(path, code, what);
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new PluginRuntimeException(code, $"{what} could not be removed: {exception.Message}", exception);
            }

            return;
        }

        EnsureNoLink(path, code, what);
        try
        {
            var pending = new Stack<string>();
            pending.Push(Path.GetFullPath(path));
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                foreach (var entry in Directory.GetFileSystemEntries(directory))
                {
                    EnsureNoLink(entry, code, $"{what} entry");
                    if (Directory.Exists(entry))
                    {
                        pending.Push(entry);
                    }
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (PluginRuntimeException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginRuntimeException(code, $"{what} could not be removed: {exception.Message}", exception);
        }
    }

    private static void TryDeleteDirectory(string path, string area)
    {
        try
        {
            DeleteTreeStrict(path, "cleanup_failed", $"'{path}'");
        }
        catch (Exception exception) when (exception is PluginRuntimeException or IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn(area, $"The directory '{path}' could not be removed during cleanup.", exception);
        }
    }
}
