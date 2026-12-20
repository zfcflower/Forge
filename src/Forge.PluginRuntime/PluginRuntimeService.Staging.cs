using System.Text;
using System.Text.Json;
using Forge.Abstractions.Logging;
using Forge.Approval;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

public sealed partial class PluginRuntimeService
{
    /// <summary>
    /// Compiles declarative plugin source in a single-use compile worker and stages the resulting assembly as a
    /// pending draft. Nothing becomes live until <see cref="CommitAsync"/> records an explicit approval.
    /// </summary>
    public async Task<PluginStageResult> StageSourceAsync(PluginStageRequest request, CancellationToken ct = default)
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
        RequireNotBlocked(pluginId, version);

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
            return new PluginStageResult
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
            SourceHash = Hashing.SourceHash(source),
            AssemblySha256 = assemblySha,
            DependencyHash = PluginPackageFingerprint.Compute(dependencies, manifest, assemblySha),
            SdkVersion = SdkVersion,
            IsPrebuilt = false,
            Dependencies = dependencies,
            Permissions = [.. manifest.Permissions],
            Diagnostics = [.. diagnostics],
            StagedAt = DateTimeOffset.UtcNow,
        };

        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireNotBlocked(pluginId, version);
            await WritePendingPackageAsync(metadata, manifest, assembly, source, ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }

        return new PluginStageResult
        {
            Success = true,
            Diagnostics = metadata.Diagnostics,
            Staged = ToStagedPlugin(metadata, manifest),
        };
    }

    /// <summary>
    /// Validates a prebuilt package directory containing <c>manifest.json</c> and <c>plugin.dll</c> and stages it as a
    /// pending draft; approval still requires <see cref="CommitAsync"/> with the returned hashes.
    /// </summary>
    public async Task<PluginStageResult> InstallPackageAsync(string packageDirectory, CancellationToken ct = default)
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
        RequireNotBlocked(manifest.PluginId, manifest.Version);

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
            StagedAt = DateTimeOffset.UtcNow,
        };

        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireNotBlocked(manifest.PluginId, manifest.Version);
            await WritePendingPackageAsync(metadata, manifest, assembly, null, ct).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }

        return new PluginStageResult
        {
            Success = true,
            Diagnostics = [],
            Staged = ToStagedPlugin(metadata, manifest),
        };
    }

    /// <summary>Lists every verified pending draft, ordered by plugin id ordinal.</summary>
    public async Task<IReadOnlyList<StagedPlugin>> ListPendingAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(pendingRoot))
            {
                return [];
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(pendingRoot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("plugin.runtime.pending", $"The staged draft directory '{pendingRoot}' could not be listed.", exception);
                throw new PluginRuntimeException(
                    "pending_unavailable",
                    $"The staged drafts in '{pendingRoot}' could not be listed: {exception.Message}",
                    exception);
            }

            Array.Sort(directories, StringComparer.Ordinal);
            var staged = new List<StagedPlugin>(directories.Length);
            foreach (var directory in directories)
            {
                ct.ThrowIfCancellationRequested();
                var pluginId = Path.GetFileName(directory);
                if (pluginId is null || !PluginNames.IsSafeSegment(pluginId))
                {
                    continue;
                }

                try
                {
                    EnsureNoLink(directory, "invalid_package", "The staged draft directory");
                    var loaded = await ReadPackageAsync(directory, pluginId, null, "approval_mismatch", false, ct).ConfigureAwait(false);
                    staged.Add(loaded.Staged);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is PluginRuntimeException or IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn(
                        "plugin.runtime.pending",
                        $"The staged draft '{pluginId}' is invalid and was ignored: {exception.Message}",
                        exception);
                }
            }

            return staged;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Removes one pending draft; a missing draft is not an error.</summary>
    public async Task DiscardStagedAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DeleteTreeStrict(PendingDirectory(id), "discard_failed", $"The staged draft of '{id}'");
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>
    /// Turns the verified staged draft into the live version: re-reads and re-hashes the staged bytes, refuses a
    /// mismatch with the approved hashes, writes an immutable version directory, atomically switches the active pointer
    /// and records the approval. Any failure restores the previous pointer, approval record and directory state.
    /// </summary>
    public async Task<InstalledPlugin> CommitAsync(PluginCommitRequest request, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var pluginId = RequirePluginId(request.PluginId);
        var version = RequireVersion(request.Version);
        var sourceHash = PluginNames.RequireSha256(request.SourceHash, "sourceHash", "invalid_request");
        var assemblySha = PluginNames.RequireSha256(request.AssemblySha256, "assemblySha256", "invalid_request");
        var dependencyHash = PluginNames.RequireSha256(request.DependencyHash, "dependencyHash", "invalid_request");
        if (!string.Equals(request.SdkVersion, SdkVersion, StringComparison.Ordinal))
        {
            throw new PluginRuntimeException("invalid_request", $"An approval must be committed against SDK '{SdkVersion}'.");
        }

        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(pluginId).EnterWriteAsync(ct).ConfigureAwait(false);
            RequireNotBlocked(pluginId, version);
                var pendingDirectory = PendingDirectory(pluginId);
                if (!Directory.Exists(pendingDirectory))
                {
                    throw new PluginRuntimeException(
                        "staged_missing",
                        $"There is no staged draft for '{pluginId}'; stage or install it before committing.");
                }

                var loaded = await ReadPackageAsync(pendingDirectory, pluginId, version, "approval_mismatch", true, ct).ConfigureAwait(false);
                var stagedAssembly = loaded.Assembly
                    ?? throw new PluginRuntimeException("approval_mismatch", "The staged package assembly could not be read.");
                var staged = loaded.Staged;
                if (!string.Equals(staged.SourceHash, sourceHash, StringComparison.Ordinal) ||
                    !string.Equals(staged.AssemblySha256, assemblySha, StringComparison.Ordinal) ||
                    !string.Equals(staged.DependencyHash, dependencyHash, StringComparison.Ordinal) ||
                    !string.Equals(staged.SdkVersion, request.SdkVersion, StringComparison.Ordinal))
                {
                    throw new PluginRuntimeException(
                        "approval_mismatch",
                        $"The staged bytes of '{pluginId}' no longer match the approval: staged source {staged.SourceHash}, "
                        + $"assembly {staged.AssemblySha256}, dependencies {staged.DependencyHash}. Nothing was changed.");
                }

                await EnsureNoActivationCollisionsAsync(pluginId, staged.Manifest, ct).ConfigureAwait(false);

                var previousState = await ReadStateAsync(pluginId, ct).ConfigureAwait(false);
                var previousRecord = approvals.Get(pluginId, version);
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
                var approvalWritten = false;
                try
                {
                    Directory.CreateDirectory(temporaryDirectory);
                    await WritePackageFilesAsync(
                        temporaryDirectory,
                        ToMetadata(staged),
                        staged.Manifest,
                        stagedAssembly,
                        loaded.SourceText,
                        ct).ConfigureAwait(false);
                    Directory.Move(temporaryDirectory, versionDirectory);
                    versionCreated = true;

                    var pointer = new PluginVersionPointer
                    {
                        Version = staged.Version,
                        SourceHash = staged.SourceHash,
                        AssemblySha256 = staged.AssemblySha256,
                        DependencyHash = staged.DependencyHash,
                        SdkVersion = staged.SdkVersion,
                        Directory = directoryName,
                    };
                    var history = new List<PluginVersionPointer>();
                    if (previousState?.Active is { } previousActive)
                    {
                        history.Add(previousActive);
                    }

                    if (previousState?.History is { } previousHistory)
                    {
                        history.AddRange(previousHistory);
                    }

                    var newState = new PluginRuntimeState
                    {
                        PluginId = pluginId,
                        Active = pointer,
                        History = [.. history],
                    };

                    await supervisor.StopPluginAsync(pluginId, ct).ConfigureAwait(false);
                    await WriteStateAsync(pluginId, newState, ct).ConfigureAwait(false);
                    stateWritten = true;
                    var record = approvals.SetApproved(
                        pluginId,
                        version,
                        sourceHash,
                        dependencyHash,
                        SdkVersion,
                        CancellationToken.None)
                        ?? throw new PluginRuntimeException("approval_failed", $"The approval record for '{pluginId}' {version} could not be written.");
                    approvalWritten = true;
                    var decision = ApprovalEngine.Evaluate(Candidate(pluginId, staged), record);
                    var installed = BuildInstalled(pluginId, staged, record, decision);
                    TryDeleteDirectory(pendingDirectory, "plugin.runtime.cleanup");
                    InvalidateVerifiedPackages(pluginId);
                    return installed;
                }
                catch
                {
                    await RollBackCommitAsync(
                        pluginId,
                        version,
                        previousState,
                        previousRecord,
                        versionDirectory,
                        versionCreated,
                        stateWritten,
                        approvalWritten).ConfigureAwait(false);
                    TryDeleteDirectory(temporaryDirectory, "plugin.runtime.cleanup");
                    throw;
                }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>Restores the previous active version when its approval record still covers the installed bytes.</summary>
    public async Task<InstalledPlugin> RollbackAsync(string pluginId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var id = RequirePluginId(pluginId);
        await mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await GetPluginGate(id).EnterWriteAsync(ct).ConfigureAwait(false);
            var state = await ReadStateAsync(id, ct).ConfigureAwait(false)
                ?? throw new PluginRuntimeException("unknown_plugin", $"No plugin '{id}' is installed.");
            if (state.History is not { Length: > 0 } history)
                {
                    throw new PluginRuntimeException("no_previous_version", $"Plugin '{id}' has no previous version to roll back to.");
                }

                var previous = history[0];
                var loaded = await LoadVersionPackageAsync(id, previous, "invalid_package", ct).ConfigureAwait(false);
                var record = approvals.Get(id, previous.Version)
                    ?? throw new PluginRuntimeException(
                        "approval_mismatch",
                        $"The previous version '{id}' {previous.Version} has no approval record.");
                var decision = ApprovalEngine.Evaluate(Candidate(id, loaded.Staged), record);
                if (!decision.IsAllowed)
                {
                    throw new PluginRuntimeException(
                        "approval_mismatch",
                        $"The previous version '{id}' {previous.Version} cannot be restored: {decision.Reason}");
                }

                await EnsureNoActivationCollisionsAsync(id, loaded.Staged.Manifest, ct).ConfigureAwait(false);

                PluginVersionPointer[] remaining = history.Length > 1 ? history[1..] : [];
                var newState = new PluginRuntimeState
                {
                    PluginId = id,
                    Active = previous,
                    History = remaining,
                };
                await supervisor.StopPluginAsync(id, ct).ConfigureAwait(false);
                try
                {
                    await WriteStateAsync(id, newState, ct).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        await RestoreStateAsync(id, state).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ForgeLog.Report("plugin.runtime.rollback", exception);
                    }

                    throw;
                }

                return BuildInstalled(id, loaded.Staged, record, decision);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task WritePendingPackageAsync(
        PluginPackageMetadata metadata,
        PluginManifest manifest,
        byte[] assembly,
        string? source,
        CancellationToken ct)
    {
        Directory.CreateDirectory(pendingRoot);
        var target = PendingDirectory(metadata.PluginId);
        var temporary = Path.Combine(pendingRoot, ".tmp-" + PluginNames.RandomToken());
        string? displaced = null;
        try
        {
            Directory.CreateDirectory(temporary);
            await WritePackageFilesAsync(temporary, metadata, manifest, assembly, source, ct).ConfigureAwait(false);
            if (File.Exists(target))
            {
                throw new PluginRuntimeException("invalid_package", $"The staged draft path '{target}' is not a directory.");
            }

            if (Directory.Exists(target))
            {
                EnsureNoLink(target, "invalid_package", "The staged draft directory");
                displaced = Path.Combine(pendingRoot, ".old-" + PluginNames.RandomToken());
                Directory.Move(target, displaced);
            }

            try
            {
                Directory.Move(temporary, target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new PluginRuntimeException(
                    "stage_failed",
                    $"The staged draft of '{metadata.PluginId}' could not be written: {exception.Message}",
                    exception);
            }

            if (displaced is not null)
            {
                TryDeleteDirectory(displaced, "plugin.runtime.cleanup");
            }
        }
        catch
        {
            RestoreDisplacedPending(target, ref displaced);
            TryDeleteDirectory(temporary, "plugin.runtime.cleanup");
            throw;
        }
    }

    private static void RestoreDisplacedPending(string target, ref string? displaced)
    {
        if (displaced is null || !Directory.Exists(displaced) || Directory.Exists(target) || File.Exists(target))
        {
            return;
        }

        try
        {
            Directory.Move(displaced, target);
            displaced = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Report("plugin.runtime.stage_rollback", exception);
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

    private async Task RollBackCommitAsync(
        string pluginId,
        string version,
        PluginRuntimeState? previousState,
        PluginRecord? previousRecord,
        string versionDirectory,
        bool versionCreated,
        bool stateWritten,
        bool approvalWritten)
    {
        if (approvalWritten)
        {
            try
            {
                if (previousRecord is not null)
                {
                    approvals.Upsert(previousRecord, CancellationToken.None);
                }
                else
                {
                    approvals.Revoke(pluginId, version, CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                ForgeLog.Report("plugin.runtime.commit_rollback", exception);
            }
        }

        if (stateWritten)
        {
            try
            {
                await RestoreStateAsync(pluginId, previousState).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ForgeLog.Report("plugin.runtime.commit_rollback", exception);
            }
        }

        if (versionCreated)
        {
            TryDeleteDirectory(versionDirectory, "plugin.runtime.commit_rollback");
        }
    }
}
