using Forge.PluginRuntime;
using Forge.Worker.Contracts;
using Forge.WorkerHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression coverage for the plugin control plane and worker supervision: cross-plugin callable-name collisions are
/// refused on activation, a timed-out plugin call discards its worker instead of reusing contaminated state, and a plugin
/// that throws its own cancellation is not misreported as a timed-out worker.
/// </summary>
public sealed class PluginRuntimeTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-plugin-runtime");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task Installing_a_plugin_whose_tool_or_command_name_collides_with_another_enabled_plugin_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallAsync(runtime, "alpha.plugin", "1.0.0", PluginSource("AlphaPlugin", "shared_tool", "shared_cmd"), ct);

        var toolConflict = await Assert.ThrowsAsync<PluginRuntimeException>(() =>
            InstallAsync(runtime, "beta.plugin", "1.0.0", PluginSource("BetaPlugin", "shared_tool", "beta_cmd"), ct));
        Assert.Equal("tool_name_conflict", toolConflict.Code);
        Assert.Contains("shared_tool", toolConflict.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), item => item.PluginId == "beta.plugin");

        var commandConflict = await Assert.ThrowsAsync<PluginRuntimeException>(() =>
            InstallAsync(runtime, "gamma.plugin", "1.0.0", PluginSource("GammaPlugin", "gamma_tool", "shared_cmd"), ct));
        Assert.Equal("command_name_conflict", commandConflict.Code);
        Assert.Contains("shared_cmd", commandConflict.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), item => item.PluginId == "gamma.plugin");

        // Disabling the holder makes its names free again.
        await runtime.SetEnabledAsync("alpha.plugin", enabled: false, ct);
        var installed = await InstallAsync(runtime, "beta.plugin", "1.0.0", PluginSource("BetaPlugin", "shared_tool", "beta_cmd"), ct);
        Assert.Equal((true, true), (installed.Enabled, installed.IsRunnable));
    }

    [Fact]
    public async Task Updating_a_switched_off_plugin_skips_the_collision_check_and_switching_it_on_checks_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        await InstallAsync(runtime, "alpha.plugin", "1.0.0", PluginSource("AlphaPlugin", "shared_tool", "alpha_cmd"), ct);
        await runtime.SetEnabledAsync("alpha.plugin", enabled: false, ct);
        await InstallAsync(runtime, "beta.plugin", "1.0.0", PluginSource("BetaPlugin", "shared_tool", "beta_cmd"), ct);

        // alpha is switched off, so it claims no name: its update installs and stays off.
        var updated = await InstallAsync(runtime, "alpha.plugin", "2.0.0", PluginSource("AlphaPlugin", "shared_tool", "alpha_cmd"), ct);
        Assert.Equal(("2.0.0", false, false), (updated.Version, updated.Enabled, updated.IsRunnable));

        // Switching it on is where the shared name is refused, and the plugin stays off.
        var conflict = await Assert.ThrowsAsync<PluginRuntimeException>(() => runtime.SetEnabledAsync("alpha.plugin", enabled: true, ct));
        Assert.Equal("tool_name_conflict", conflict.Code);
        Assert.Contains("shared_tool", conflict.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "alpha.plugin").Enabled);
    }

    [Fact]
    public async Task A_timed_out_plugin_call_terminates_its_worker_and_a_later_call_starts_a_clean_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(workspace, "supervisor-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(data);
        var executable = WorkerHostOptions.Locate();
        Assert.False(string.IsNullOrWhiteSpace(executable));
        await using var supervisor = new PluginWorkerSupervisor(executable!, data, maxLive: 2);

        var compiled = await supervisor.CompileAsync(
            new CompilePluginRequest
            {
                PluginId = "timeout.plugin",
                Version = "1.0.0",
                Source =
                    """
                    using System;
                    using System.Threading;
                    using System.Threading.Tasks;
                    using Forge.Plugin.Sdk;

                    public sealed record Args([property: PluginParameter("x")] int X);

                    [Plugin]
                    public sealed class TimeoutPlugin
                    {
                        [PluginTool("hang", "Never completes", SideEffect = ToolSideEffect.ReadOnly)]
                        public async Task<PluginToolResult> Hang(Args args, PluginToolContext context, CancellationToken ct)
                        {
                            await Task.Delay(Timeout.Infinite, CancellationToken.None);
                            return new PluginToolResult("never");
                        }

                        [PluginTool("add", "Adds one", SideEffect = ToolSideEffect.ReadOnly)]
                        public Task<PluginToolResult> Add(Args args, PluginToolContext context, CancellationToken ct) =>
                            Task.FromResult(new PluginToolResult((args.X + 1).ToString()));

                        [PluginTool("cancel", "Throws its own cancellation", SideEffect = ToolSideEffect.ReadOnly)]
                        public async Task<PluginToolResult> Cancel(Args args, PluginToolContext context, CancellationToken ct)
                        {
                            await Task.Yield();
                            throw new OperationCanceledException("plugin's own cancellation");
                        }
                    }
                    """,
            },
            ct);
        Assert.True(compiled.Success, compiled.ErrorText);
        var manifest = compiled.Manifest!;

        await supervisor.LoadAsync(
            new LoadPluginRequest { Manifest = manifest, Assembly = compiled.Assembly! },
            ct);
        Assert.Equal(1, supervisor.LiveWorkers);

        var cancelled = await supervisor.InvokeToolAsync(
            "timeout.plugin",
            "1.0.0",
            new ExecutePluginToolRequest
            {
                ToolName = "cancel",
                ArgumentsJson = """{"x":1}""",
                Context = Context("run-cancel"),
                TimeoutMilliseconds = 30_000,
            },
            static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
            ct);
        Assert.True(cancelled.IsError);
        Assert.False(cancelled.RequiresTermination);
        Assert.Contains("plugin's own cancellation", cancelled.Content, StringComparison.Ordinal);
        Assert.Equal(1, supervisor.LiveWorkers);

        var timedOut = await supervisor.InvokeToolAsync(
            "timeout.plugin",
            "1.0.0",
            new ExecutePluginToolRequest
            {
                ToolName = "hang",
                ArgumentsJson = """{"x":1}""",
                Context = Context("run-hang"),
                TimeoutMilliseconds = 150,
            },
            static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
            ct);
        Assert.True(timedOut.IsError);
        Assert.True(timedOut.RequiresTermination);
        Assert.Equal(0, supervisor.LiveWorkers);

        await supervisor.LoadAsync(
            new LoadPluginRequest { Manifest = manifest, Assembly = compiled.Assembly! },
            ct);
        var add = await supervisor.InvokeToolAsync(
            "timeout.plugin",
            "1.0.0",
            new ExecutePluginToolRequest
            {
                ToolName = "add",
                ArgumentsJson = """{"x":41}""",
                Context = Context("run-add"),
                TimeoutMilliseconds = 30_000,
            },
            static (_, _, _) => Task.FromException<ToolCallResponse>(new InvalidOperationException("no host call expected")),
            ct);
        Assert.False(add.IsError, add.Content);
        Assert.Equal("42", add.Content);
    }

    [Fact]
    public async Task Concurrent_tool_calls_to_one_plugin_overlap_up_to_the_execution_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = CreateRuntime();
        const string source =
            """
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Forge.Plugin.Sdk;

            public sealed record GateArgs([property: PluginParameter("x")] string X);

            [Plugin]
            public sealed class ParallelPlugin
            {
                [PluginTool("gate", "Waits on the host barrier", SideEffect = ToolSideEffect.ReadOnly)]
                public async Task<PluginToolResult> Gate(GateArgs args, PluginToolContext context, CancellationToken ct)
                {
                    var answer = await context.Host.CallToolAsync("barrier", JsonSerializer.SerializeToElement(new { }), ct);
                    return new PluginToolResult(answer.Content, answer.IsError);
                }
            }
            """;
        await InstallAsync(runtime, "parallel.plugin", "1.0.0", source, ct);

        var arrived = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ToolCallResponse> Barrier(ToolCallRequest _, WorkerCallContext __, CancellationToken token)
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothEntered.TrySetResult();
            }

            await bothEntered.Task.WaitAsync(token).ConfigureAwait(false);
            return new ToolCallResponse { Content = "ok", Index = 1 };
        }

        static ExecutePluginToolRequest Request(string runId) => new()
        {
            ToolName = "gate",
            ArgumentsJson = """{"x":"a"}""",
            Context = Context(runId),
            TimeoutMilliseconds = 30_000,
        };

        var first = runtime.InvokeToolAsync("parallel.plugin", Request("run-parallel-1"), Barrier, ct);
        var second = runtime.InvokeToolAsync("parallel.plugin", Request("run-parallel-2"), Barrier, ct);
        var responses = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.All(responses, static response => Assert.False(response.IsError, response.Content));
        Assert.All(responses, static response => Assert.Equal("ok", response.Content));
        Assert.Equal(2, Volatile.Read(ref arrived));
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

    private static async Task<InstalledPlugin> InstallAsync(PluginRuntimeService runtime, string pluginId, string version, string source, CancellationToken ct)
    {
        var installed = await runtime.InstallSourceAsync(
            new PluginInstallRequest { PluginId = pluginId, Version = version, Source = source },
            ct);
        Assert.True(
            installed.Success,
            installed.ErrorText ?? string.Join("\\n", installed.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        return Assert.IsType<InstalledPlugin>(installed.Installed);
    }

    private static string PluginSource(string className, string toolName, string commandName) =>
        $$"""
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record Args([property: PluginParameter("x")] string X);

        [Plugin]
        public sealed class {{className}}
        {
            [PluginTool("{{toolName}}", "A tool", SideEffect = ToolSideEffect.ReadOnly)]
            public Task<PluginToolResult> RunTool(Args args, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginToolResult(args.X));

            [PluginCommand("{{commandName}}", "A command")]
            public Task<PluginCommandResult> RunCommand(string arguments, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginCommandResult(arguments));
        }
        """;

    private static WorkerCallContext Context(string runId) => new()
    {
        RunId = runId,
        SessionId = "session-1",
        WorkingDirectory = ".",
        Depth = 0,
    };
}
