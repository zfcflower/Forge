using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaTextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The composer's bottom-area chip is the session's background-task entry: it appears for either a sub-agent or a
/// background job, is named "后台任务", and its badge sums only the work actually running right now.
/// </summary>
[Collection("forge-app-ui")]
public sealed class BackgroundTaskChipTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-background-task-chip-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task The_chip_shows_for_background_jobs_alone_and_hides_when_they_are_cleared() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var window = Show(session, out var chip);
        try
        {
            Assert.False(chip.IsVisible);

            StartJob(session, "shell-1", "call-1");
            Settle(window);
            Assert.True(chip.IsVisible);
            Assert.Contains(
                chip.GetVisualDescendants().OfType<AvaloniaTextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == SessionStrings.SubagentToggle);
            var count = Badge(chip);
            Assert.True(count.IsEffectivelyVisible);
            Assert.Equal("1", count.Text);
            Assert.Equal(SessionStrings.SubagentRunningName(1), AutomationProperties.GetName(chip));

            FinishJob(session, "shell-1", "call-1");
            Settle(window);
            Assert.True(chip.IsVisible);
            Assert.False(Badge(chip).IsEffectivelyVisible);

            // Clearing the retained finished job leaves this session with no background activity at all.
            session.BackgroundJobsPanel.ClearCompletedCommand.Execute(null);
            Settle(window);
            Assert.False(chip.IsVisible);
        }
        finally
        {
            session.Dispose();
            window.Close();
        }
    });

    [Fact]
    public Task The_badge_sums_running_subagents_and_running_jobs_and_ignores_queued_ones() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        var window = Show(session, out var chip);
        try
        {
            StartJob(session, "shell-2", "call-2");
            Settle(window);
            Assert.Equal("1", Badge(chip).Text);

            // A newly spawned child is queued, not working: it does not raise the badge until it holds a run slot.
            session.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-1", "Worker", "Do the work.", "test-model", "child-1", At));
            Settle(window);
            Assert.Equal("1", Badge(chip).Text);

            session.OnAgentEvent(new AgentSubAgentRunning("Worker-1", At));
            Settle(window);
            Assert.Equal("2", Badge(chip).Text);

            FinishJob(session, "shell-2", "call-2");
            Settle(window);
            Assert.Equal("1", Badge(chip).Text);

            session.OnAgentEvent(new AgentSubAgentFinished(
                "Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, At));
            Settle(window);
            Assert.False(Badge(chip).IsEffectivelyVisible);
            Assert.True(chip.IsVisible);
        }
        finally
        {
            session.Dispose();
            window.Close();
        }
    });

    private static readonly DateTimeOffset At = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private async Task<SessionWorkspaceViewModel> SessionAsync()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
    }

    private static Window Show(SessionWorkspaceViewModel session, out Button chip)
    {
        var view = new SessionView { DataContext = session };
        var window = new Window { Width = 900, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);
        chip = view.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "strip-subagents");
        return window;
    }

    private static AvaloniaTextBlock Badge(Button chip) => chip.GetVisualDescendants()
        .OfType<AvaloniaTextBlock>()
        .Single(text => AutomationProperties.GetAutomationId(text) == "strip-subagents-count");

    private static void StartJob(SessionWorkspaceViewModel session, string id, string callId) =>
        session.OnAgentEvent(new AgentBackgroundJobStarted(
            "root", id, BackgroundJobKinds.Shell, "dotnet test", session.SessionId, session.SessionId, callId, At));

    private static void FinishJob(SessionWorkspaceViewModel session, string id, string callId) =>
        session.OnAgentEvent(new AgentBackgroundJobFinished(
            "root",
            id,
            BackgroundJobKinds.Shell,
            false,
            "dotnet test",
            session.SessionId,
            session.SessionId,
            callId,
            BackgroundJobState.Completed,
            TimeSpan.FromSeconds(1),
            "passed"));

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        SharedUi.Settle(window);
    }
}
