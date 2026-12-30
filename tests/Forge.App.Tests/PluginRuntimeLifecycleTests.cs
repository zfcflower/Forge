using System.Text.Json;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plugin runtime's lifecycle beyond the authoring flow: a prebuilt package is verified, installed and invoked at
/// once, tampered or unexpected package entries are refused, a new version replaces the active one, a disabled plugin
/// registers nothing until it is switched back on, and a delete removes the directory so the same id and version can be
/// installed again.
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
    public async Task A_prebuilt_package_installs_lists_and_invokes_through_its_worker_without_any_approval_step()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var compileData = Path.Combine(workspace, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        var compiled = await CompileAsync(compileData, PluginId, "1.0.0", EchoSource, ct);
        var package = await WritePackageAsync(workspace, "package-1", compiled, ct);

        var result = await runtime.InstallPackageAsync(package, ct);
        Assert.True(result.Success, result.ErrorText);
        var installed = Assert.IsType<InstalledPlugin>(result.Installed);
        Assert.Equal(
            (PluginId, "1.0.0", true, true),
            (installed.PluginId, installed.Version, installed.Enabled, installed.IsRunnable));
        Assert.Equal(["echo"], installed.ToolNames);
        Assert.Null(installed.Problem);

        var listed = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.Equal((PluginId, "1.0.0", true), (listed.PluginId, listed.Version, listed.Enabled));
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

        Assert.Empty(await runtime.ListInstalledAsync(ct));
    }

    [Fact]
    public async Task A_new_version_replaces_the_active_one_and_its_tool_behaviour()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var first = await InstallSourceAsync(runtime, PluginId, "1.0.0", VersionedSource("v1"), ct);
        Assert.Equal(("1.0.0", true, true), (first.Version, first.Enabled, first.IsRunnable));

        var second = await InstallSourceAsync(runtime, PluginId, "2.0.0", VersionedSource("v2"), ct);
        Assert.Equal(("2.0.0", true, true), (second.Version, second.Enabled, second.IsRunnable));
        var installed = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.Equal("2.0.0", installed.Version);
        var response = await InvokeEchoAsync(runtime, PluginId, "x", "run-v2", ct);
        Assert.False(response.IsError, response.Content);
        Assert.Equal("v2:x", response.Content);
    }

    [Fact]
    public async Task A_disabled_plugin_registers_no_tool_and_refuses_calls_until_it_is_switched_back_on()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallSourceAsync(runtime, PluginId, "1.0.0", EchoSource, ct);

        var disabled = await runtime.SetEnabledAsync(PluginId, enabled: false, ct);
        Assert.Equal((false, false), (disabled.Enabled, disabled.IsRunnable));
        Assert.Empty(await runtime.ListAvailableToolsAsync(ct));
        var catalog = await runtime.ReadCatalogAsync(ct);
        Assert.Empty(catalog.Tools);
        Assert.Equal(0, catalog.CommandCount);

        var refused = await Assert.ThrowsAsync<PluginRuntimeException>(() =>
            InvokeEchoAsync(runtime, PluginId, "x", "run-disabled", ct));
        Assert.Equal("plugin_disabled", refused.Code);

        var enabled = await runtime.SetEnabledAsync(PluginId, enabled: true, ct);
        Assert.Equal((true, true), (enabled.Enabled, enabled.IsRunnable));
        Assert.Single(await runtime.ListAvailableToolsAsync(ct));
        var response = await InvokeEchoAsync(runtime, PluginId, "x", "run-enabled", ct);
        Assert.False(response.IsError, response.Content);
        Assert.Equal("packaged:x", response.Content);
    }

    [Fact]
    public async Task An_update_keeps_the_disabled_switch_the_user_left_the_plugin_in()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallSourceAsync(runtime, PluginId, "1.0.0", VersionedSource("v1"), ct);
        await runtime.SetEnabledAsync(PluginId, enabled: false, ct);

        var updated = await InstallSourceAsync(runtime, PluginId, "2.0.0", VersionedSource("v2"), ct);
        Assert.Equal(("2.0.0", false, false), (updated.Version, updated.Enabled, updated.IsRunnable));
        Assert.Empty(await runtime.ListAvailableToolsAsync(ct));
    }

    [Fact]
    public async Task Deleting_a_plugin_removes_its_directory_and_the_same_id_and_version_can_be_installed_again()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallSourceAsync(runtime, PluginId, "1.0.0", VersionedSource("v1"), ct);
        Assert.True(Directory.Exists(Path.Combine(runtime.PluginsDirectory, PluginId)));

        await runtime.DeletePluginAsync(PluginId, ct);
        Assert.False(Directory.Exists(Path.Combine(runtime.PluginsDirectory, PluginId)));
        Assert.Empty(await runtime.ListInstalledAsync(ct));

        var reinstalled = await InstallSourceAsync(runtime, PluginId, "1.0.0", VersionedSource("v2"), ct);
        Assert.Equal((PluginId, "1.0.0", true), (reinstalled.PluginId, reinstalled.Version, reinstalled.IsRunnable));
        var response = await InvokeEchoAsync(runtime, PluginId, "x", "run-reinstalled", ct);
        Assert.False(response.IsError, response.Content);
        Assert.Equal("v2:x", response.Content);
    }

    [Fact]
    public async Task A_directory_without_a_state_file_is_not_a_plugin_and_is_removed_when_the_registry_is_listed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var leftover = Path.Combine(runtime.PluginsDirectory, "leftover.plugin");
        Directory.CreateDirectory(leftover);
        await File.WriteAllTextAsync(Path.Combine(leftover, PluginRuntimeService.ManifestFileName), "{}", ct);

        Assert.Empty(await runtime.ListInstalledAsync(ct));
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public async Task Changing_an_installed_package_on_disk_invalidates_the_verified_cache_and_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallSourceAsync(runtime, PluginId, "1.0.0", EchoSource, ct);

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

        var listed = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.False(listed.IsRunnable);
        var problem = Assert.IsType<string>(listed.Problem);
        Assert.Contains("does not match", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Registry_changes_raise_Changed_for_successful_install_enable_and_delete_only()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        var changed = 0;
        runtime.Changed += () => Interlocked.Increment(ref changed);
        var compileData = Path.Combine(workspace, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        var compiled = await CompileAsync(compileData, PluginId, "1.0.0", EchoSource, ct);
        var package = await WritePackageAsync(workspace, "package-events", compiled, ct);

        var installed = await runtime.InstallPackageAsync(package, ct);
        Assert.True(installed.Success, installed.ErrorText);
        Assert.Equal(1, Volatile.Read(ref changed));

        var invalid = Path.Combine(workspace, "package-invalid");
        Directory.CreateDirectory(invalid);
        var refused = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.InstallPackageAsync(invalid, ct));
        Assert.Equal("invalid_package", refused.Code);
        Assert.Equal(1, Volatile.Read(ref changed));

        var disabled = await runtime.SetEnabledAsync(PluginId, false, ct);
        Assert.False(disabled.Enabled);
        Assert.Equal(2, Volatile.Read(ref changed));

        var enabled = await runtime.SetEnabledAsync(PluginId, true, ct);
        Assert.True(enabled.Enabled);
        Assert.Equal(3, Volatile.Read(ref changed));

        await runtime.DeletePluginAsync(PluginId, ct);
        Assert.Equal(4, Volatile.Read(ref changed));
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

    private static async Task<InstalledPlugin> InstallSourceAsync(
        PluginRuntimeService runtime,
        string pluginId,
        string version,
        string source,
        CancellationToken ct)
    {
        var result = await runtime.InstallSourceAsync(
            new PluginInstallRequest { PluginId = pluginId, Version = version, Source = source },
            ct);
        Assert.True(
            result.Success,
            result.ErrorText ?? string.Join("\n", result.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        return Assert.IsType<InstalledPlugin>(result.Installed);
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
