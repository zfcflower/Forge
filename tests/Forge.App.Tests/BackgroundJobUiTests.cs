using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaTextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A background tool call's transcript entry is the fixed-width duration-bar segment and its drawer; the same job also
/// appears once in the bottom panel's singleton job panel. This drives the UI-thread event funnel directly.
/// </summary>
[Collection("forge-app-ui")]
public sealed class BackgroundJobUiTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-background-ui-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Background_tool_call_binds_fixed_segment_job_panel_drawer_and_progress() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var call = new ToolCall("call-bg", "shell", """{"command":"dotnet test","background":true}""");
            session.OnAgentEvent(new AgentToolStarted("root", call));
            Dispatcher.UIThread.RunJobs();
            var step = Step(session, "call-bg");
            Assert.True(step.IsBackgroundJob);
            Assert.Null(step.BackgroundJob);

            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "shell-7",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "call-bg",
                DateTimeOffset.UtcNow.AddSeconds(-12)));
            Dispatcher.UIThread.RunJobs();

            var job = Assert.Single(session.BackgroundJobs);
            Assert.Equal("shell-7", job.Id);
            Assert.Same(job, step.BackgroundJob);
            Assert.Same(job, session.BackgroundJobsPanel.SelectedJob);
            Assert.True(job.IsRunning);
            Assert.True(step.SegmentIsLive);
            Assert.False(step.SegmentIsError);
            Assert.Equal(job.ElapsedText, step.SegmentDurationText);
            Assert.True(step.SegmentDuration >= TimeSpan.FromSeconds(11));

            var bar = Bar(session);
            bar.Select(0, 1);
            Assert.True(bar.IsSingleTool);
            Assert.True(bar.IsBackgroundJob);
            Assert.True(bar.CanCancelBackgroundJob);
            Assert.Same(job.CancelCommand, bar.CancelBackgroundJobCommand);
            Assert.Equal(job.StatusText, bar.BackgroundJobStatusText);
            Assert.False(bar.HasToolOutput);

            session.OnAgentEvent(new AgentBackgroundJobProgress(
                "root",
                "shell-7",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "line one\nline two"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("line one\nline two", job.OutputText);
            Assert.True(bar.HasBackgroundJobOutput);
            Assert.Equal("line one\nline two", bar.BackgroundJobOutput);

            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root",
                "shell-7",
                BackgroundJobKinds.Shell,
                false,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "call-bg",
                BackgroundJobState.Completed,
                TimeSpan.FromSeconds(12.5),
                "passed"));
            var panelChanges = new List<string>();
            session.BackgroundJobsPanel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is { } property)
                {
                    panelChanges.Add(property);
                }
            };
            Dispatcher.UIThread.RunJobs();

            Assert.False(job.IsRunning);
            Assert.False(step.SegmentIsLive);
            Assert.False(step.SegmentIsError);
            Assert.Equal(BackgroundJobState.Completed, job.State);
            Assert.Equal("passed", job.OutputText);
            Assert.Equal("12.5s", step.SegmentDurationText);
            Assert.False(bar.CanCancelBackgroundJob);
            Assert.Contains("passed", bar.BackgroundJobOutput, StringComparison.Ordinal);
            Assert.Equal(0, session.BackgroundJobsPanel.RunningCount);
            Assert.True(session.BackgroundJobsPanel.ClearCompletedCommand.CanExecute(null));
            Assert.Contains(nameof(BackgroundJobsPanelViewModel.RunningCount), panelChanges);
            Assert.Contains(nameof(BackgroundJobsPanelViewModel.HasRunningJobs), panelChanges);
            Assert.Contains(nameof(BackgroundJobsPanelViewModel.CanClearCompleted), panelChanges);

            session.OnAgentEvent(new AgentBackgroundJobProgress(
                "root",
                "shell-7",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "late tail"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("passed", job.OutputText);

            session.BackgroundJobsPanel.ClearCompletedCommand.Execute(null);
            Assert.Empty(session.BackgroundJobs);
            Assert.False(session.HasBackgroundJobs);
        }
        finally
        {
            session.Dispose();
        }
    });

    [Fact]
    public Task Background_segment_drawer_and_job_panel_render_the_live_controls() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        Window? drawerWindow = null;
        Window? panelWindow = null;
        try
        {
            var call = new ToolCall("call-bg", "shell", """{"command":"dotnet test","background":true}""");
            session.OnAgentEvent(new AgentToolStarted("root", call));
            Dispatcher.UIThread.RunJobs();
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "shell-8",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "call-bg",
                DateTimeOffset.Now));
            session.OnAgentEvent(new AgentBackgroundJobProgress(
                "root",
                "shell-8",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "running row"));
            Dispatcher.UIThread.RunJobs();

            var bar = Bar(session);
            bar.Select(0, 1);
            var drawerView = new TurnBarView { DataContext = bar };
            drawerWindow = new Window { Width = 900, Height = 700, Content = drawerView };
            drawerWindow.Show();
            SharedUi.Settle(drawerWindow);
            var drawerVisuals = drawerWindow.GetVisualDescendants().ToList();
            Assert.Contains(drawerVisuals, visual => AutomationProperties.GetAutomationId(visual) == "turn-bar-background-status");
            Assert.Contains(drawerVisuals, visual => AutomationProperties.GetAutomationId(visual) == "turn-bar-background-cancel");
            Assert.Contains(
                drawerVisuals.OfType<AvaloniaTextBlock>().Where(static text => text.IsEffectivelyVisible),
                text => string.Equals(text.Text, "running row", StringComparison.Ordinal));

            var panelView = new BackgroundJobsView { DataContext = session.BackgroundJobsPanel };
            panelWindow = new Window { Width = 900, Height = 600, Content = panelView };
            panelWindow.Show();
            SharedUi.Settle(panelWindow);
            var panelVisuals = panelWindow.GetVisualDescendants().ToList();
            Assert.Contains(panelVisuals, visual => AutomationProperties.GetAutomationId(visual) == "background-jobs-list");
            Assert.Contains(panelVisuals, visual => AutomationProperties.GetAutomationId(visual) == "background-jobs-cancel");
            Assert.Contains(
                panelVisuals.OfType<AvaloniaTextBlock>().Where(static text => text.IsEffectivelyVisible),
                text => text.Text == "dotnet test");
        }
        finally
        {
            drawerWindow?.Close();
            panelWindow?.Close();
            session.Dispose();
        }
    });

    [Fact]
    public Task Failed_background_job_marks_its_segment_and_drawer_failed() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var call = new ToolCall("call-bg-fail", "shell", """{"command":"exit 2","background":true}""");
            session.OnAgentEvent(new AgentToolStarted("root", call));
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "shell-9",
                BackgroundJobKinds.Shell,
                "exit 2",
                session.SessionId,
                session.SessionId,
                "call-bg-fail",
                DateTimeOffset.Now));
            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root",
                "shell-9",
                BackgroundJobKinds.Shell,
                true,
                "exit 2",
                session.SessionId,
                session.SessionId,
                "call-bg-fail",
                BackgroundJobState.Error,
                TimeSpan.FromSeconds(2),
                "exit code 2"));
            Dispatcher.UIThread.RunJobs();

            var step = Step(session, "call-bg-fail");
            var bar = Bar(session);
            bar.Select(0, 1);
            Assert.True(step.SegmentIsError);
            Assert.True(bar.IsBackgroundJob);
            Assert.True(bar.IsFailedStep);
            Assert.Equal(Loc.Instance["session.backgroundJobs.status.error"], bar.BackgroundJobStatusText);
            Assert.Equal("exit code 2", bar.BackgroundJobOutput);
            Assert.False(bar.CanCancelBackgroundJob);
        }
        finally
        {
            session.Dispose();
        }
    });

    /// <summary>
    /// The job panel's list names a job by its kind alone (the command lives in the right-hand command block) and rules
    /// every pair of neighbouring rows with one dashed line: none above the first row, none after the last, and the count
    /// follows the list when a completed job is cleared.
    /// </summary>
    [Fact]
    public Task The_job_panel_lists_kind_labels_dashed_between_rows_and_keeps_the_command_on_the_right() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        Window? panelWindow = null;
        try
        {
            var started = DateTimeOffset.UtcNow.AddSeconds(-5);
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "shell-11",
                BackgroundJobKinds.Shell,
                "echo first",
                session.SessionId,
                session.SessionId,
                "call-bg-11",
                started));
            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root",
                "shell-11",
                BackgroundJobKinds.Shell,
                false,
                "echo first",
                session.SessionId,
                session.SessionId,
                "call-bg-11",
                BackgroundJobState.Completed,
                TimeSpan.FromSeconds(1),
                "first output"));
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "codemode-11",
                BackgroundJobKinds.CodeMode,
                "Code Mode script",
                session.SessionId,
                session.SessionId,
                "call-bg-12",
                DateTimeOffset.UtcNow));
            Dispatcher.UIThread.RunJobs();
            session.BackgroundJobsPanel.SelectedJob = session.BackgroundJobs.Single(job => job.Id == "shell-11");

            var panelView = new BackgroundJobsView { DataContext = session.BackgroundJobsPanel };
            panelWindow = new Window { Width = 900, Height = 600, Content = panelView };
            panelWindow.Show();
            SharedUi.Settle(panelWindow);

            var list = Assert.Single(
                panelWindow.GetVisualDescendants().OfType<ListBox>(),
                box => AutomationProperties.GetAutomationId(box) == "background-jobs-list");
            string[] listTexts =
            [
                .. list.GetVisualDescendants().OfType<AvaloniaTextBlock>()
                    .Where(static text => text.IsEffectivelyVisible)
                    .Select(static text => text.Text ?? string.Empty),
            ];
            Assert.Contains(Loc.Instance["session.backgroundJobs.kind.shell"], listTexts);
            Assert.Contains(Loc.Instance["session.backgroundJobs.kind.script"], listTexts);
            Assert.DoesNotContain(listTexts, text => text.Contains("echo first", StringComparison.Ordinal));
            Assert.DoesNotContain(listTexts, text => text.Contains("Code Mode script", StringComparison.Ordinal));

            var dividers = list.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>()
                .Where(static shape => shape.Classes.Contains("job-divider"))
                .ToArray();
            Assert.Equal(2, dividers.Length);
            var divider = Assert.Single(dividers, static shape => shape.IsEffectivelyVisible);
            Assert.Equal([2d, 2d], divider.StrokeDashArray!.ToArray());

            string[] panelTexts =
            [
                .. panelWindow.GetVisualDescendants().OfType<AvaloniaTextBlock>()
                    .Where(static text => text.IsEffectivelyVisible)
                    .Select(static text => text.Text ?? string.Empty),
            ];
            Assert.Contains("echo first", panelTexts);
            Assert.DoesNotContain(panelTexts, text => text.Contains("Code Mode script", StringComparison.Ordinal));
            Assert.DoesNotContain(
                panelTexts,
                text => text.StartsWith(Loc.Instance["session.backgroundJobs.kind.shell"] + " · ", StringComparison.Ordinal)
                    || text.StartsWith(Loc.Instance["session.backgroundJobs.kind.script"] + " · ", StringComparison.Ordinal));

            // Clearing the completed job leaves one row: its divider is the first row's and is hidden.
            session.BackgroundJobsPanel.ClearCompletedCommand.Execute(null);
            SharedUi.Settle(panelWindow);
            divider = Assert.Single(
                list.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>(),
                static shape => shape.Classes.Contains("job-divider"));
            Assert.False(divider.IsEffectivelyVisible);
        }
        finally
        {
            panelWindow?.Close();
            session.Dispose();
        }
    });

    /// <summary>
    /// The list's ordering rule: running jobs first, the finished ones after them, each group in start order — derived
    /// from each job's start sequence, never from where an earlier move left it. Settling a job drops it behind the ones
    /// still running; once the last one settles, the start order is back (the case that separates a real start-order
    /// sort from a partition over the already-reordered list).
    /// </summary>
    [Fact]
    public Task The_job_list_keeps_running_jobs_above_the_finished_ones() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var started = DateTimeOffset.UtcNow.AddSeconds(-5);
            void Start(string id, string callId) => session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root", id, BackgroundJobKinds.Shell, "job " + id, session.SessionId, session.SessionId, callId, started));
            void Finish(string id, string callId) => session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root", id, BackgroundJobKinds.Shell, false, "job " + id, session.SessionId, session.SessionId, callId,
                BackgroundJobState.Completed, TimeSpan.FromSeconds(1), "output"));

            Start("shell-31", "call-bg-31");
            Start("shell-32", "call-bg-32");
            Start("shell-33", "call-bg-33");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["shell-31", "shell-32", "shell-33"], session.BackgroundJobs.Select(static job => job.Id));

            // The middle job settles first: it drops behind the two still running.
            Finish("shell-32", "call-bg-32");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["shell-31", "shell-33", "shell-32"], session.BackgroundJobs.Select(static job => job.Id));

            // The rest settle out of order: the finished group returns to the start order, not to the move order.
            Finish("shell-31", "call-bg-31");
            Finish("shell-33", "call-bg-33");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["shell-31", "shell-32", "shell-33"], session.BackgroundJobs.Select(static job => job.Id));

            // A new job started while only finished rows exist joins the running group above them in one placement, and
            // falls in at its start position once it settles too.
            Start("shell-34", "call-bg-34");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["shell-34", "shell-31", "shell-32", "shell-33"], session.BackgroundJobs.Select(static job => job.Id));

            Finish("shell-34", "call-bg-34");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["shell-31", "shell-32", "shell-33", "shell-34"], session.BackgroundJobs.Select(static job => job.Id));
        }
        finally
        {
            session.Dispose();
        }
    });

    [Fact]
    public Task Background_call_without_a_live_job_keeps_its_tool_output_in_the_drawer() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var call = new ToolCall("call-bg-replay", "shell", """{"command":"echo hi","background":true}""");
            session.OnAgentEvent(new AgentToolStarted("root", call));
            session.OnAgentEvent(new AgentToolFinished("root", call, new ToolResult("refused before start", IsError: true)));
            Dispatcher.UIThread.RunJobs();

            var step = Step(session, "call-bg-replay");
            var bar = Bar(session);
            bar.Select(0, 1);
            Assert.True(step.IsBackgroundJob);
            Assert.True(step.SegmentIsError);
            Assert.False(bar.IsBackgroundJob);
            Assert.True(bar.IsFailedStep);
            Assert.True(bar.HasToolOutput);
            Assert.Contains("refused before start", bar.OutputText, StringComparison.Ordinal);
            Assert.Empty(session.BackgroundJobs);
        }
        finally
        {
            session.Dispose();
        }
    });

    [Fact]
    public Task A_finished_job_with_an_empty_final_body_does_not_show_the_stale_live_tail() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var call = new ToolCall("call-bg-empty", "run_code", """{"code":"","background":true}""");
            session.OnAgentEvent(new AgentToolStarted("root", call));
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "codemode-3",
                BackgroundJobKinds.CodeMode,
                "Code Mode script",
                session.SessionId,
                session.SessionId,
                "call-bg-empty",
                DateTimeOffset.UtcNow));
            session.OnAgentEvent(new AgentBackgroundJobProgress(
                "root",
                "codemode-3",
                BackgroundJobKinds.CodeMode,
                "Code Mode script",
                session.SessionId,
                session.SessionId,
                "stale live tail"));
            Dispatcher.UIThread.RunJobs();
            var job = Assert.Single(session.BackgroundJobs);
            Assert.Equal("stale live tail", job.OutputText);

            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root",
                "codemode-3",
                BackgroundJobKinds.CodeMode,
                false,
                "Code Mode script",
                session.SessionId,
                session.SessionId,
                "call-bg-empty",
                BackgroundJobState.Completed,
                TimeSpan.FromSeconds(1),
                string.Empty));
            Dispatcher.UIThread.RunJobs();

            Assert.True(job.IsFinished);
            Assert.Equal(string.Empty, job.OutputText);
            Assert.False(job.HasOutput);
        }
        finally
        {
            session.Dispose();
        }
    });

    [Fact]
    public Task A_background_job_of_a_retired_child_still_attaches_to_that_childs_step() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            var at = DateTimeOffset.Now;
            session.OnAgentEvent(new AgentSubAgentStarted(
                "root",
                "Worker-1",
                "Worker",
                "Run the test suite.",
                "test-model",
                "child-session",
                at));
            session.OnAgentEvent(new AgentSubAgentFinished(
                "Worker-1",
                SubAgentStatus.Completed,
                TokenUsage.Empty,
                TimeSpan.FromSeconds(1),
                null,
                at.AddSeconds(1)));
            Dispatcher.UIThread.RunJobs();
            var child = Assert.Single(session.SubAgents);
            session.RetireSubAgent(child);
            Assert.Empty(session.SubAgents);
            Assert.Same(child, Assert.Single(session.Finished));

            var call = new ToolCall("child-bg", "shell", """{"command":"dotnet test","background":true}""");
            var card = child.Transcript.BeginTurn(at);
            card.AddTool(call, at);
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "Worker-1",
                "shell-child-1",
                BackgroundJobKinds.Shell,
                "dotnet test",
                "child-session",
                session.SessionId,
                "child-bg",
                at));
            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "Worker-1",
                "shell-child-1",
                BackgroundJobKinds.Shell,
                false,
                "dotnet test",
                "child-session",
                session.SessionId,
                "child-bg",
                BackgroundJobState.Completed,
                TimeSpan.FromSeconds(2),
                "tests passed"));
            Dispatcher.UIThread.RunJobs();

            var job = Assert.Single(session.BackgroundJobs);
            var step = Assert.IsType<TurnStepViewModel>(child.Transcript.FindStep("child-bg"));
            Assert.Same(job, step.BackgroundJob);
            Assert.False(step.SegmentIsLive);
            Assert.Equal("tests passed", job.OutputText);
        }
        finally
        {
            session.Dispose();
        }
    });

    [Fact]
    public Task A_background_job_keeps_the_bottom_group_visible_when_its_tab_is_floated() => SharedUi.RunAsync(async () =>
    {
        var session = await SessionAsync();
        try
        {
            Assert.False(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));
            session.OnAgentEvent(new AgentBackgroundJobStarted(
                "root",
                "shell-20",
                BackgroundJobKinds.Shell,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "call-bg-20",
                DateTimeOffset.UtcNow));
            Dispatcher.UIThread.RunJobs();
            Assert.True(session.HasBackgroundJobs);
            Assert.True(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));

            session.OnAgentEvent(new AgentBackgroundJobFinished(
                "root",
                "shell-20",
                BackgroundJobKinds.Shell,
                false,
                "dotnet test",
                session.SessionId,
                session.SessionId,
                "call-bg-20",
                BackgroundJobState.Completed,
                TimeSpan.FromSeconds(1),
                "passed"));
            Dispatcher.UIThread.RunJobs();
            Assert.True(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));

            session.BackgroundJobsPanel.ClearCompletedCommand.Execute(null);
            Assert.False(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));
        }
        finally
        {
            session.Dispose();
        }
    });

    private async Task<SessionWorkspaceViewModel> SessionAsync()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        return new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
    }

    private static TurnStepViewModel Step(SessionWorkspaceViewModel session, string callId) =>
        Assert.Single(session.Transcript.Rounds
            .Select(round => round.Card)
            .OfType<TurnCardViewModel>()
            .SelectMany(card => card.Blocks.OfType<TurnBarViewModel>())
            .SelectMany(bar => bar.Steps),
            step => step.CallId == callId);

    private static TurnBarViewModel Bar(SessionWorkspaceViewModel session) =>
        Assert.Single(session.Transcript.Rounds
            .Select(round => round.Card)
            .OfType<TurnCardViewModel>()
            .SelectMany(card => card.Blocks.OfType<TurnBarViewModel>()));
}
