using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plan panel's step row as it is drawn: closed it is one line of summary with the changed-file count, and opening it
/// reveals the recorded change and every verification check as its own line. The row's template is the only place those two
/// shapes meet, so a binding that silently resolves to nothing (an <c>x:String</c> list, a visibility flag) has to show up
/// here rather than in a screenshot.
/// </summary>
[Collection("forge-app-ui")]
public sealed class PlanPanelViewTests : IDisposable
{
    private const string SessionId = "s1";
    private readonly string dir = TempDirectories.Create("forge-plan-view-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private sealed class FakeHost : IPlanPanelHost
    {
        public PlanPanelSession? PlanSession => new(SessionId, "session", IsReadOnly: false);

        public bool CanOpenPlanPullRequest => false;

        public void OpenPlanPullRequest()
        {
        }

        public AgentHandoff HandoffToAgent(string prompt) => AgentHandoff.Sent;

        public Task<int?> StepCommitFileCountAsync(string commitId, CancellationToken ct) => Task.FromResult<int?>(2);

        public void ClosePlan()
        {
        }
    }

    [Fact]
    public Task A_closed_step_previews_its_change_and_an_open_one_lists_every_check() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", CancellationToken.None);
        var step = await store.AddAsync(new TodoAddRequest(SessionId, "把控件形态补上", GroupId: group.Id), CancellationToken.None);
        await store.UpdateAsync(
            step.Id,
            title: null,
            status: TodoStatus.Done,
            note: null,
            new TodoStepFields(
                CommitSubject: "cap the bubble",
                Summary: "气泡改成包一层 ScrollViewer。\n第二段只在收据里出现。",
                Verification: "- dotnet build → 0 errors\n- dotnet test → 3 passed"),
            CancellationToken.None);
        await store.SetCommitResultAsync(step.Id, "3f2a1c9d4e5f", null, CancellationToken.None);
        await store.AddAsync(new TodoAddRequest(SessionId, "第二件事", GroupId: group.Id), CancellationToken.None);

        using var panel = new PlanPanelViewModel(store, new FakeHost());
        await panel.RefreshAsync(CancellationToken.None);

        var window = new Window { Width = 1120, Height = 760, Content = new PlanPanelView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var row = panel.Rows.Single(candidate => candidate.Id == step.Id);
        var rowControl = window.GetVisualDescendants()
            .OfType<Border>()
            .Single(border => AutomationProperties.GetAutomationId(border) == "plan-step-row" && ReferenceEquals(border.DataContext, row));
        Assert.True(rowControl.IsEffectivelyVisible);

        // Closed: one line of summary, the file count beside the title, and no receipt.
        Assert.Equal([row.SummaryPreview], Texts(rowControl, "plan-step-summary-preview"));
        Assert.Equal([PlanStrings.PlanFiles(2)], Texts(rowControl, "plan-step-files"));
        Assert.Empty(Texts(rowControl, "plan-step-verification"));
        Assert.Empty(Texts(rowControl, "plan-step-summary"));

        // Open: the change, both checks and the commit line; the one-line preview gives way to them.
        row.ToggleCommand!.Execute(null);
        SharedUi.Settle(window);

        Assert.Equal([row.Summary!], Texts(rowControl, "plan-step-summary"));
        Assert.Equal(
            ["dotnet build → 0 errors", "dotnet test → 3 passed"],
            Texts(rowControl, "plan-step-verification"));
        Assert.Equal([row.CommitLine], Texts(rowControl, "plan-step-commit"));
        Assert.Empty(Texts(rowControl, "plan-step-summary-preview"));

        window.Close();
    });

    /// <summary>
    /// The summary is the Markdown the reader copies from - a command inside a code block, a line of prose - so it renders
    /// through the transcript's Markdown view: one selection region over every block, code fenced when it is copied.
    /// Rendering the blocks into a plain panel instead left each block, the code blocks above all, answering a drag on its own.
    /// </summary>
    [Fact]
    public Task The_summary_selects_as_one_region_over_its_blocks() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        await store.SetPlanSummaryAsync(SessionId, "摘要第一段。\n\n```bash\ndotnet build Forge.slnx\n```", CancellationToken.None);
        using var panel = new PlanPanelViewModel(store, new FakeHost());
        await panel.RefreshAsync(CancellationToken.None);

        var window = new Window { Width = 1120, Height = 760, Content = new PlanPanelView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var summary = Assert.Single(window.GetVisualDescendants().OfType<MarkdownTextView>());
        summary.Selection.SelectAll();

        Assert.Equal("摘要第一段。\n\n```\ndotnet build Forge.slnx\n```", summary.Selection.SelectedText());

        window.Close();
    });

    /// <summary>The texts of one automation id that the row is actually drawing.</summary>
    private static List<string> Texts(Visual row, string automationId) =>
        row.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && AutomationProperties.GetAutomationId(text) == automationId)
            .Select(text => text.Text ?? string.Empty)
            .ToList();
}
