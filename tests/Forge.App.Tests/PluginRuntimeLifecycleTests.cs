using System.Text.Json;
using Forge.Approval;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plugin runtime's lifecycle beyond the authoring flow: a prebuilt package is verified, staged and invoked after
/// commit, tampered or unexpected package entries are refused, a commit whose approved hashes differ from the staged
/// draft is refused without installing it, and rollback restores the previous approved version and its tool code.
/// </summary>
public sealed class PluginRuntimeLifecycleTests : IDisposable
{
    private const string PluginId = "lifecycle.plugin";

    private const string EchoSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record EchoArgs([property: PluginParameter("Text to echo")] string Text);

        [Plugin]
        public sealed class PackagedPlugin
        {
            [PluginTool("echo", "Echoes text", SideEffect = ToolSideEffect.ReadOnly)]
            public Task<PluginToolResult> Echo(EchoArgs args, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginToolResult("packaged:" + args.Text));
        }
        """;

    private readonly string workspace = TempDirectories.Create("forge-plugin-lifecycle");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task A_prebuilt_package_stages_commits_lists_and_invokes_through_its_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var compileData = Path.Combine(workspace, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        var compiled = await CompileAsync(compileData, PluginId, "1.0.0", EchoSource, ct);
        var package = await WritePackageAsync(workspace, "package-1", compiled, ct);

        var staged = await runtime.InstallPackageAsync(package, ct);
        Assert.True(staged.Success, staged.ErrorText);
        var draft = Assert.IsType<StagedPlugin>(staged.Staged);
        Assert.True(draft.IsPrebuilt);
        Assert.Equal((PluginId, "1.0.0"), (draft.PluginId, draft.Version));
        Assert.Empty(await runtime.ListInstalledAsync(ct));
        Assert.Single(await runtime.ListPendingAsync(ct));

        var committed = await runtime.CommitAsync(Approval(draft), ct);
        Assert.Equal(
            (PluginId, "1.0.0", PluginStatus.Approved, true),
            (committed.PluginId, committed.Version, committed.Status, committed.IsRunnable));
        var installed = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.Equal((PluginStatus.Approved, true), (installed.Status, installed.IsRunnable));
        Assert.Equal(["echo"], installed.ToolNames);
        Assert.Empty(await runtime.ListPendingAsync(ct));
        var descriptor = Assert.Single(await runtime.ListAvailableToolsAsync(ct));
        Assert.Equal((PluginId, "1.0.0", "echo"), (descriptor.PluginId, descriptor.Version, descriptor.Tool.Name));

        var response = await InvokeEchoAsync(runtime, PluginId, "hi", "run-prebuilt", ct);
        Assert.False(response.IsError, response.Content);
        Assert.Equal("packaged:hi", response.Content);
    }

    [Fact]
    public async Task A_prebuilt_package_with_a_tampered_assembly_or_extra_file_is_refused_as_invalid_package()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var compileData = Path.Combine(workspace, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        var compiled = await CompileAsync(compileData, PluginId, "1.0.0", EchoSource, ct);

        var tampered = await WritePackageAsync(workspace, "package-tampered", compiled, ct);
        var bytes = compiled.Assembly!.ToArray();
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(tampered, PluginRuntimeService.AssemblyFileName), bytes, ct);
        var tamperError = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.InstallPackageAsync(tampered, ct));
        Assert.Equal("invalid_package", tamperError.Code);
        Assert.Contains("does not match the manifest hash", tamperError.Message, StringComparison.Ordinal);

        var extra = await WritePackageAsync(workspace, "package-extra", compiled, ct);
        await File.WriteAllTextAsync(Path.Combine(extra, "notes.txt"), "not part of the package", ct);
        var extraError = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.InstallPackageAsync(extra, ct));
        Assert.Equal("invalid_package", extraError.Code);
        Assert.Contains("notes.txt", extraError.Message, StringComparison.Ordinal);

        Assert.Empty(await runtime.ListPendingAsync(ct));
        Assert.Empty(await runtime.ListInstalledAsync(ct));
    }

    [Fact]
    public async Task A_prebuilt_package_missing_its_manifest_or_assembly_is_refused_as_invalid_package()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var compileData = Path.Combine(workspace, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        var compiled = await CompileAsync(compileData, PluginId, "1.0.0", EchoSource, ct);

        var withoutManifest = await WritePackageAsync(workspace, "package-no-manifest", compiled, ct);
        File.Delete(Path.Combine(withoutManifest, PluginRuntimeService.ManifestFileName));
        var manifestError = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.InstallPackageAsync(withoutManifest, ct));
        Assert.Equal("invalid_package", manifestError.Code);
        Assert.Contains(PluginRuntimeService.ManifestFileName, manifestError.Message, StringComparison.Ordinal);

        var withoutAssembly = await WritePackageAsync(workspace, "package-no-assembly", compiled, ct);
        File.Delete(Path.Combine(withoutAssembly, PluginRuntimeService.AssemblyFileName));
        var assemblyError = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.InstallPackageAsync(withoutAssembly, ct));
        Assert.Equal("invalid_package", assemblyError.Code);
        Assert.Contains(PluginRuntimeService.AssemblyFileName, assemblyError.Message, StringComparison.Ordinal);

        Assert.Empty(await runtime.ListPendingAsync(ct));
        Assert.Empty(await runtime.ListInstalledAsync(ct));
    }

    [Fact]
    public async Task Commit_with_a_hash_that_differs_from_the_staged_draft_is_refused_as_approval_mismatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var staged = await runtime.StageSourceAsync(
            new PluginStageRequest { PluginId = PluginId, Version = "1.0.0", Source = EchoSource },
            ct);
        Assert.True(staged.Success, staged.ErrorText);
        var draft = Assert.IsType<StagedPlugin>(staged.Staged);
        var wrongHash = (draft.SourceHash[0] == '0' ? '1' : '0') + draft.SourceHash[1..];

        var error = await Assert.ThrowsAsync<PluginRuntimeException>(() =>
            runtime.CommitAsync(Approval(draft) with { SourceHash = wrongHash }, ct));
        Assert.Equal("approval_mismatch", error.Code);
        Assert.Empty(await runtime.ListInstalledAsync(ct));
        var pending = Assert.Single(await runtime.ListPendingAsync(ct), item => item.PluginId == PluginId);
        Assert.Equal(draft.SourceHash, pending.SourceHash);
    }

    [Fact]
    public async Task Commit_refuses_a_staged_source_changed_on_disk_and_installs_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var staged = await runtime.StageSourceAsync(
            new PluginStageRequest { PluginId = PluginId, Version = "1.0.0", Source = EchoSource },
            ct);
        Assert.True(staged.Success, staged.ErrorText);
        var draft = Assert.IsType<StagedPlugin>(staged.Staged);
        var sourcePath = Assert.Single(
            Directory.GetFiles(runtime.PluginsDirectory, PluginRuntimeService.SourceFileName, SearchOption.AllDirectories));
        var source = await File.ReadAllTextAsync(sourcePath, ct);
        await File.WriteAllTextAsync(sourcePath, source + "\n// changed after staging", ct);

        var error = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.CommitAsync(Approval(draft), ct));
        Assert.Equal("approval_mismatch", error.Code);
        Assert.Empty(await runtime.ListInstalledAsync(ct));
        Assert.Empty(await runtime.ListPendingAsync(ct));
    }

    [Fact]
    public async Task Rolling_back_restores_the_previous_approved_version_and_its_tool_behaviour()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var first = await StageAndCommitAsync(runtime, PluginId, "1.0.0", VersionedSource("v1"), ct);
        Assert.Equal(("1.0.0", PluginStatus.Approved, true), (first.Version, first.Status, first.IsRunnable));

        var second = await StageAndCommitAsync(runtime, PluginId, "2.0.0", VersionedSource("v2"), ct);
        Assert.Equal(("2.0.0", PluginStatus.Approved, true), (second.Version, second.Status, second.IsRunnable));
        var active = await InvokeEchoAsync(runtime, PluginId, "x", "run-v2", ct);
        Assert.False(active.IsError, active.Content);
        Assert.Equal("v2:x", active.Content);

        var restored = await runtime.RollbackAsync(PluginId, ct);
        Assert.Equal(("1.0.0", PluginStatus.Approved, true), (restored.Version, restored.Status, restored.IsRunnable));
        var installed = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.Equal(("1.0.0", PluginStatus.Approved, true), (installed.Version, installed.Status, installed.IsRunnable));
        Assert.Empty(await runtime.ListPendingAsync(ct));
        var rolledBack = await InvokeEchoAsync(runtime, PluginId, "x", "run-rollback", ct);
        Assert.False(rolledBack.IsError, rolledBack.Content);
        Assert.Equal("v1:x", rolledBack.Content);

        var again = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.RollbackAsync(PluginId, ct));
        Assert.Equal("no_previous_version", again.Code);
    }

    [Fact]
    public async Task Changing_an_installed_package_on_disk_invalidates_the_verified_cache_and_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await StageAndCommitAsync(runtime, PluginId, "1.0.0", EchoSource, ct);

        var first = await InvokeEchoAsync(runtime, PluginId, "x", "run-before-tamper", ct);
        Assert.False(first.IsError, first.Content);
        Assert.Equal("packaged:x", first.Content);

        var assemblyPath = Assert.Single(
            Directory.GetFiles(runtime.PluginsDirectory, PluginRuntimeService.AssemblyFileName, SearchOption.AllDirectories));
        await File.AppendAllTextAsync(assemblyPath, "tampered", ct);

        var error = await Assert.ThrowsAsync<PluginRuntimeException>(() =>
            InvokeEchoAsync(runtime, PluginId, "x", "run-after-tamper", ct));
        Assert.Equal("plugin_not_runnable", error.Code);
        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
    }

    private PluginRuntimeService CreateRuntime()
    {
        var data = Path.Combine(workspace, "runtime-" + Guid.NewGuid().ToString("N")[..8]);
        var plugins = Path.Combine(data, "plugins");
        Directory.CreateDirectory(plugins);
        return new PluginRuntimeService(new PluginRuntimeOptions
        {
            PluginsDirectory = plugins,
            DataDirectory = data,
            WorkerExecutablePath = WorkerHostOptions.Locate(),
        });
    }

    private static async Task<CompilePluginResponse> CompileAsync(
        string dataDirectory,
        string pluginId,
        string version,
        string source,
        CancellationToken ct)
    {
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        Directory.CreateDirectory(dataDirectory);
        await using var supervisor = new PluginWorkerSupervisor(executable!, dataDirectory, maxLive: 1);
        var compiled = await supervisor.CompileAsync(
            new CompilePluginRequest { PluginId = pluginId, Version = version, Source = source },
            ct);
        Assert.True(
            compiled.Success,
            compiled.ErrorText ?? string.Join("\n", compiled.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        return compiled;
    }

    private static async Task<string> WritePackageAsync(
        string root,
        string name,
        CompilePluginResponse compiled,
        CancellationToken ct)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(compiled.Manifest!, WorkerJsonContext.Default.PluginManifest);
        await File.WriteAllBytesAsync(Path.Combine(directory, PluginRuntimeService.ManifestFileName), manifest, ct);
        await File.WriteAllBytesAsync(Path.Combine(directory, PluginRuntimeService.AssemblyFileName), compiled.Assembly!, ct);
        return directory;
    }

    private static PluginCommitRequest Approval(StagedPlugin staged) => new()
    {
        PluginId = staged.PluginId,
        Version = staged.Version,
        SourceHash = staged.SourceHash,
        AssemblySha256 = staged.AssemblySha256,
        DependencyHash = staged.DependencyHash,
        SdkVersion = staged.SdkVersion,
    };

    private static async Task<InstalledPlugin> StageAndCommitAsync(
        PluginRuntimeService runtime,
        string pluginId,
        string version,
        string source,
        CancellationToken ct)
    {
        var staged = await runtime.StageSourceAsync(
            new PluginStageRequest { PluginId = pluginId, Version = version, Source = source },
            ct);
        Assert.True(
            staged.Success,
            staged.ErrorText ?? string.Join("\n", staged.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var draft = Assert.IsType<StagedPlugin>(staged.Staged);
        return await runtime.CommitAsync(Approval(draft), ct);
    }

    private static async Task<ExecutePluginToolResponse> InvokeEchoAsync(
        PluginRuntimeService runtime,
        string pluginId,
        string text,
        string runId,
        CancellationToken ct) =>
        await runtime.InvokeToolAsync(
            pluginId,
            new ExecutePluginToolRequest
            {
                ToolName = "echo",
                ArgumentsJson = JsonSerializer.Serialize(new { text }),
                Context = new WorkerCallContext
                {
                    RunId = runId,
                    SessionId = "session-1",
                    WorkingDirectory = ".",
                    Depth = 0,
                },
                TimeoutMilliseconds = 30_000,
            },
            static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
            ct);

    private static string VersionedSource(string reply) =>
        $$"""
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record EchoArgs([property: PluginParameter("Text to echo")] string Text);

        [Plugin]
        public sealed class VersionedPlugin
        {
            [PluginTool("echo", "Echoes text", SideEffect = ToolSideEffect.ReadOnly)]
            public Task<PluginToolResult> Echo(EchoArgs args, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginToolResult("{{reply}}:" + args.Text));
        }
        """;
}
