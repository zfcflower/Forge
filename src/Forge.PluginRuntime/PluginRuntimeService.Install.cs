using System.Text;
using System.Text.Json;
using Forge.Logging;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

public sealed partial class PluginRuntimeService
{
    /// <summary>
    /// Compiles declarative plugin source in a single-use compile worker and installs the result as the plugin's active
    /// version: the compiled package goes live at once, switched on (an already installed plugin keeps the switch the user
    /// left it in). A failed compile returns diagnostics and installs nothing.
    /// </summary>
    public async Task<PluginInstallResult> InstallSourceAsync(PluginInstallRequest request, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var pluginId = RequirePluginId(request.PluginId);
        var version = RequireVersion(request.Version);
        var source = PluginNames.StripBom(request.Source ?? string.Empty);
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new PluginRuntimeException("invalid_request", "A plugin source is required.");
        }

        if (source.Length > MaxSourceChars)
        {
            throw new PluginRuntimeException("invalid_request", $"The plugin source is {source.Length} chars; the limit is {MaxSourceChars}.");
        }

        if (Encoding.UTF8.GetByteCount(source) > MaxSourceBytes)
        {
            throw new PluginRuntimeException("invalid_request", $"The plugin source exceeds the {MaxSourceBytes}-byte limit.");
        }

        var permissions = PluginPackageValidator.NormalizePermissions(request.Permissions);
        var dependencies = PluginPackageValidator.NormalizeDependencies(request.Dependencies);

        var compiled = await supervisor.CompileAsync(
            new CompilePluginRequest
            {
                PluginId = pluginId,
                Version = version,
                Source = source,
                Permissions = permissions,
            },
            ct).ConfigureAwait(false);
        IReadOnlyList<WorkerDiagnostic> diagnostics = compiled.Diagnostics ?? [];
        if (!compiled.Success)
        {
            return new PluginInstallResult
            {
                Success = false,
                ErrorText = string.IsNullOrWhiteSpace(compiled.ErrorText)
                    ? "The plugin source did not compile."
                    : compiled.ErrorText,
                Diagnostics = diagnostics,
            };
        }

        var assembly = compiled.Assembly
            ?? throw new PluginRuntimeException("worker_invalid_response", "The compile worker reported success without an assembly.");
        if (assembly.Length == 0 || assembly.Length > MaxAssemblyBytes)
        {
            throw new PluginRuntimeException(
                "worker_invalid_response",
                $"The compile worker returned an assembly of {assembly.Length} bytes; the limit is {MaxAssemblyBytes}.");
        }

        var manifest = PluginPackageValidator.NormalizeManifest(compiled.Manifest, pluginId, version, null, "worker_invalid_response");
        var assemblySha = PluginNames.Sha256Hex(assembly);
        if (!string.Equals(manifest.AssemblySha256, assemblySha, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(
                "worker_invalid_response",
                "The compile worker's manifest assembly hash does not match the returned assembly.");
        }

        if (!PluginPackageValidator.SamePermissions(manifest.Permissions, permissions))
        {
            throw new PluginRuntimeException(
                "worker_invalid_response",
                "The compile worker's manifest permissions do not match the request.");
        }

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, WorkerJsonContext.Default.PluginManifest);
        if (manifestBytes.Length > MaxManifestBytes)
        {
            throw new PluginRuntimeException(
                "worker_invalid_response",
                $"The compiled manifest is {manifestBytes.Length} bytes; the limit is {MaxManifestBytes}.");
        }

        var metadata = new PluginPackageMetadata
        {
            PluginId = pluginId,
            Version = version,
            SourceHash = PluginNames.SourceHash(source),
            AssemblySha256 = assemblySha,
            DependencyHash = PluginPackageFingerprint.Compute(dependencies, manifest, assemblySha),
            SdkVersion = SdkVersion,
            IsPrebuilt = false,
            Dependencies = dependencies,
            Permissions = [.. manifest.Permissions],
            Diagnostics = [.. diagnostics],
            CreatedAt = DateTimeOffset.UtcNow,
        };

        return await InstallCoreAsync(metadata, manifest, assembly, source, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates a prebuilt package directory containing <c>manifest.json</c> and <c>plugin.dll</c> and installs it as
    /// the plugin's active version.
    /// </summary>
    public async Task<PluginInstallResult> InstallPackageAsync(string packageDirectory, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        var directory = Path.GetFullPath(packageDirectory);
        if (!Directory.Exists(directory))
        {
            throw new PluginRuntimeException("invalid_package", $"The package directory '{packageDirectory}' does not exist.");
        }

        EnsureNoLink(directory, "invalid_package", "The package directory");
        ValidatePrebuiltPackageEntries(directory);
        var manifestBytes = await ReadFileAsync(
            Path.Combine(directory, ManifestFileName),
            MaxManifestBytes,
            "invalid_package",
            "The package manifest",
            ct).ConfigureAwait(false);
        var manifest = PluginPackageValidator.NormalizeManifest(
            ParseManifest(manifestBytes, "invalid_package"),
            null,
            null,
            null,
            "invalid_package");

        var assembly = await ReadFileAsync(
            Path.Combine(directory, AssemblyFileName),
            MaxAssemblyBytes,
            "invalid_package",
            "The package assembly",
            ct).ConfigureAwait(false);
        if (assembly.Length == 0)
        {
            throw new PluginRuntimeException("invalid_package", "The package assembly is empty.");
        }

        if (manifestBytes.Length + assembly.Length > MaxPackageBytes)
        {
            throw new PluginRuntimeException(
                "invalid_package",
                $"The package is {manifestBytes.Length + assembly.Length} bytes; the limit is {MaxPackageBytes}.");
        }

        var assemblySha = PluginNames.Sha256Hex(assembly);
        if (!string.Equals(manifest.AssemblySha256, assemblySha, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException(
                "invalid_package",
                $"The package assembly hash '{assemblySha}' does not match the manifest hash '{manifest.AssemblySha256}'.");
        }

        var metadata = new PluginPackageMetadata
        {
            PluginId = manifest.PluginId,
            Version = manifest.Version,
            SourceHash = assemblySha,
            AssemblySha256 = assemblySha,
            DependencyHash = PluginPackageFingerprint.Compute([], manifest, assemblySha),
            SdkVersion = SdkVersion,
            IsPrebuilt = true,
            Dependencies = [],
            Permissions = [.. manifest.Permissions],
            Diagnostics = [],
            CreatedAt = DateTimeOffset.UtcNow,
        };

        return await InstallCoreAsync(metadata, manifest, assembly, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the immutable version directory and switches the active pointer to it. The switch is atomic: any failure
    /// restores the previous pointer and removes the directory this call created.
    /// </summary>
    private async Task<PluginInstallResult> InstallCoreAsync(
        PluginPackageMetadata metadata,
        PluginManifest manifest,
        byte[] assembly,
        string? source,
        CancellationToken ct)
    {
        var pluginId = metadata.PluginId;
        var version = metadata.Version;
        PluginInstallResult result;
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(pluginId).EnterWriteAsync(ct).ConfigureAwait(false);
            var previousState = await ReadStateAsync(pluginId, ct).ConfigureAwait(false);
            var enabled = previousState?.Enabled ?? true;
            if (enabled)
            {
                // Only an enabled plugin claims callable names; a switched-off one re-checks them when it is switched on.
                await EnsureNoActivationCollisionsAsync(pluginId, manifest, ct).ConfigureAwait(false);
            }

            var pluginDirectory = PluginDirectory(pluginId);
            var versionsDirectory = VersionsDirectory(pluginId);
            Directory.CreateDirectory(pluginDirectory);
            Directory.CreateDirectory(versionsDirectory);

            string directoryName;
            string versionDirectory;
            do
            {
                directoryName = $"{version}-{PluginNames.RandomToken()}";
                if (!PluginNames.IsSafeSegment(directoryName, PluginNames.MaxPathSegmentLength))
                {
                    throw new PluginRuntimeException("invalid_request", $"The version '{version}' cannot be used as a directory name.");
                }

                versionDirectory = Path.Combine(versionsDirectory, directoryName);
                EnsureWithin(versionsDirectory, versionDirectory, "invalid_state");
            }
            while (Directory.Exists(versionDirectory) || File.Exists(versionDirectory));

            var temporaryDirectory = Path.Combine(pluginDirectory, ".tmp-" + PluginNames.RandomToken());
            var versionCreated = false;
            var stateWritten = false;
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                await WritePackageFilesAsync(temporaryDirectory, metadata, manifest, assembly, source, ct).ConfigureAwait(false);
                Directory.Move(temporaryDirectory, versionDirectory);
                versionCreated = true;

                var pointer = new PluginVersionPointer
                {
                    Version = version,
                    SourceHash = metadata.SourceHash,
                    AssemblySha256 = metadata.AssemblySha256,
                    DependencyHash = metadata.DependencyHash,
                    SdkVersion = metadata.SdkVersion,
                    Directory = directoryName,
                };
                var newState = new PluginRuntimeState
                {
                    PluginId = pluginId,
                    Enabled = enabled,
                    Active = pointer,
                };

                await supervisor.StopPluginAsync(pluginId, ct).ConfigureAwait(false);
                await WriteStateAsync(pluginId, newState, ct).ConfigureAwait(false);
                stateWritten = true;
                InvalidateVerifiedPackages(pluginId);
                result = new PluginInstallResult
                {
                    Success = true,
                    Diagnostics = [.. metadata.Diagnostics],
                    Installed = BuildInstalled(pluginId, ToPluginPackage(metadata, manifest), enabled, null),
                };
            }
            catch
            {
                await RollBackInstallAsync(pluginId, previousState, versionDirectory, versionCreated, stateWritten).ConfigureAwait(false);
                TryDeleteDirectory(temporaryDirectory, "plugin.runtime.cleanup");
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }

        RaiseChanged();
        return result;
    }

    private async Task RollBackInstallAsync(
        string pluginId,
        PluginRuntimeState? previousState,
        string versionDirectory,
        bool versionCreated,
        bool stateWritten)
    {
        if (stateWritten)
        {
            try
            {
                await RestoreStateAsync(pluginId, previousState).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ForgeLog.Report("plugin.runtime.install_rollback", exception);
            }
        }

        if (versionCreated)
        {
            TryDeleteDirectory(versionDirectory, "plugin.runtime.install_rollback");
        }
    }

    private static void ValidatePrebuiltPackageEntries(string directory)
    {
        var hasManifest = false;
        var hasAssembly = false;
        foreach (var entry in Directory.GetFileSystemEntries(directory))
        {
            EnsureNoLink(entry, "invalid_package", "A package entry");
            if (Directory.Exists(entry))
            {
                throw new PluginRuntimeException("invalid_package", $"The package contains the unexpected directory '{Path.GetFileName(entry)}'.");
            }

            var name = Path.GetFileName(entry);
            if (string.Equals(name, ManifestFileName, StringComparison.Ordinal))
            {
                hasManifest = true;
            }
            else if (string.Equals(name, AssemblyFileName, StringComparison.Ordinal))
            {
                hasAssembly = true;
            }
            else
            {
                throw new PluginRuntimeException("invalid_package", $"The package contains the unexpected file '{name}'.");
            }
        }

        if (!hasManifest || !hasAssembly)
        {
            throw new PluginRuntimeException(
                "invalid_package",
                $"A prebuilt package must contain '{ManifestFileName}' and '{AssemblyFileName}'.");
        }
    }
}
