using Forge.Abstractions;
using Forge.App.Agents;
using Xunit;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// The session decides placement from the extension host's state: while scripts can run, every work tool except
/// <c>read</c> is offered only through <c>run_code</c>; once the host is gone the direct surface comes back whole, because
/// a script-only tool with no way to run scripts would be a tool nobody can call.
/// </summary>
public sealed class ScriptPlacementRuntimeTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-script-placement-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public async Task A_turn_waits_for_a_starting_host_so_its_first_request_already_has_the_script_surface()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var (client, accept) = FakeExtensionHost.StartPending(_ => Task.FromResult(new Sdk.CodeExecutionResult("done")));
        await using (client)
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools = [new RunCodeEndToEndTests.RecordingTool("edit", ToolSideEffect.Write, _ => "")],
            };
            using var runtime = new SessionRuntime(services, root);

            var waiting = runtime.WaitForScriptHostAsync(CancellationToken.None);
            Assert.Equal(Forge.HostClient.HostStatus.Starting, client.Status);
            Assert.False(waiting.IsCompleted);

            await using var host = await accept();
            await waiting;

            Assert.Equal(["edit"], runtime.BuildTools().ScriptOnly);
        }
    }

    [Fact]
    public async Task Work_tools_move_into_scripts_while_the_host_runs_and_back_when_it_stops()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var (host, client) = await FakeExtensionHost.ConnectAsync(
            _ => Task.FromResult(new Sdk.CodeExecutionResult("done")),
            (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
        await using (host)
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
                HostClient: client,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                FileTools =
                [
                    new RunCodeEndToEndTests.RecordingTool("read", ToolSideEffect.ReadOnly, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("edit", ToolSideEffect.Write, _ => ""),
                    new RunCodeEndToEndTests.RecordingTool("bash", ToolSideEffect.Execute, _ => ""),
                ],
            };
            using var runtime = new SessionRuntime(services, root);

            var running = runtime.BuildTools();
            await client.DisposeAsync();
            var stopped = runtime.BuildTools();

            Assert.Equal(["bash", "edit"], running.ScriptOnly.Order(StringComparer.Ordinal));
            Assert.Contains(running.Conditional, tool => tool.Definition.Name == "run_code");
            Assert.Empty(stopped.ScriptOnly);
        }
    }
}
