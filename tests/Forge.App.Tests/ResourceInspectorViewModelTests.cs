using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

public sealed class ResourceInspectorViewModelTests
{
    private sealed class FakeSource : IResourceInspectorSource
    {
        public List<SubAgentViewModel> Agents { get; } = [];

        public ResourceUsage Usage { get; set; } = ResourceUsage.Empty;

        public bool PromptsStale { get; set; }

        public PromptReloadState PromptReload { get; set; } = PromptReloadState.Ready;

        public SubAgentViewModel? Opened { get; private set; }

        public event EventHandler? RunningResourcesChanged;

        public void CollectAutomationAgents(List<SubAgentViewModel> into) => into.AddRange(Agents);

        public ResourceUsage DescribeUsage() => Usage;

        public ProviderUsageView? ProviderUsage { get; set; }

        public AntigravityUsageView? AntigravityUsage { get; set; }

        public ProviderUsageView? DescribeProviderUsage() => ProviderUsage;

        public AntigravityUsageView? DescribeAntigravityUsage() => AntigravityUsage;

        public void RequestAntigravityQuotaRefresh()
        {
        }

        public void OpenAgent(SubAgentViewModel agent) => Opened = agent;

        public void Raise() => RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    private static SubAgentViewModel Agent(string id) =>
        new("s", id, "c-" + id, "explore", "look around", string.Empty, null) { IsAutomation = true };

    private static ResourceInspectorViewModel Window(
        FakeSource source,
        Action? close = null,
        Action? reload = null,
        Action<string>? openFile = null) =>
        new(source, mcp: null, close, reload, openFile, post: action => action());

    [Fact]
    public void Refresh_keeps_the_rows_that_stay_and_drops_the_ones_that_left()
    {
        var first = Agent("a1");
        var second = Agent("a2");
        var source = new FakeSource { Agents = { first, second } };
        using var window = Window(source);

        window.Start();
        Assert.Equal([first, second], window.Agents);

        source.Agents.Remove(first);
        source.Raise();

        Assert.Same(second, Assert.Single(window.Agents));
        Assert.True(window.HasAgents);

        source.Agents.Clear();
        source.Raise();
        Assert.False(window.HasAgents);
    }

    [Fact]
    public void Reload_is_refused_with_a_reason_while_a_turn_or_an_automation_agent_runs()
    {
        var reloads = 0;
        var source = new FakeSource { PromptsStale = true };
        using var window = Window(source, reload: () => reloads++);
        window.Start();

        Assert.True(window.PromptsAreStale);
        Assert.True(window.ReloadCommand.CanExecute(null));
        Assert.Null(window.ReloadBlockedReason);

        source.PromptReload = PromptReloadState.TurnRunning;
        source.Raise();
        Assert.False(window.ReloadCommand.CanExecute(null));
        Assert.Equal(ResourceInspectorStrings.ResourcesPromptsTurnRunning, window.ReloadBlockedReason);
        window.ReloadCommand.Execute(null);

        source.PromptReload = PromptReloadState.AutomationRunning;
        source.Raise();
        Assert.False(window.ReloadCommand.CanExecute(null));
        Assert.Equal(ResourceInspectorStrings.ResourcesPromptsAgentRunning, window.ReloadBlockedReason);
        window.ReloadCommand.Execute(null);
        Assert.Equal(0, reloads);

        source.PromptReload = PromptReloadState.Ready;
        source.Raise();
        window.ReloadCommand.Execute(null);
        Assert.Equal(1, reloads);
    }

    [Fact]
    public void Usage_tables_list_every_tool_behind_its_group_and_end_with_a_total()
    {
        var source = new FakeSource();
        using var window = Window(source);
        window.Start();
        Assert.False(window.HasTools);
        Assert.False(window.HasPrompts);
        Assert.Equal(ResourceInspectorStrings.ResourcesToolsExpandAll, window.ExpandAllText);

        source.Usage = new ResourceUsage(
            [
                new ToolUsageRow(
                    "files",
                    [new ToolUsageEntry("edit", new UsageSize(40, 10)), new ToolUsageEntry("read", new UsageSize(40, 10))],
                    new UsageSize(80, 20)),
                new ToolUsageRow("web", [new ToolUsageEntry("web_fetch", new UsageSize(40, 10))], new UsageSize(40, 10)),
            ],
            [],
            [
                new PromptUsageRow(PromptUsageKind.System, new UsageSize(100, 25)),
                new PromptUsageRow(PromptUsageKind.UserAgents, new UsageSize(20, 5)),
            ]);
        source.Raise();

        Assert.Equal(2, window.Tools.Count);
        Assert.Equal(2, window.Tools[0].Tools.Count);
        Assert.Equal("3", window.ToolsTotal.CountText);
        Assert.Equal("120", window.ToolsTotal.CharsText);
        Assert.Equal("≈ 30", window.ToolsTotal.TokensText);

        window.ExpandAllCommand.Execute(null);
        Assert.All(window.Tools, row => Assert.True(row.IsExpanded));
        Assert.Equal(ResourceInspectorStrings.ResourcesToolsCollapseAll, window.ExpandAllText);

        source.Raise();
        Assert.All(window.Tools, row => Assert.True(row.IsExpanded));

        window.ExpandAllCommand.Execute(null);
        Assert.All(window.Tools, row => Assert.False(row.IsExpanded));

        Assert.Equal(2, window.Prompts.Count);
        Assert.Equal("120", window.PromptsTotal.CharsText);
        Assert.Equal("≈ 30", window.PromptsTotal.TokensText);
    }

    [Fact]
    public void A_prompt_file_link_opens_the_file_and_closes_the_window()
    {
        var opened = new List<string>();
        var closed = 0;
        var source = new FakeSource
        {
            Usage = new ResourceUsage(
                [],
                [],
                [new PromptUsageRow(PromptUsageKind.WorkspaceAgents, new UsageSize(30, 8), new PromptFile("/ws/AGENTS.md", "AGENTS.md"))]),
        };
        using var window = Window(source, close: () => closed++, openFile: opened.Add);
        window.Start();

        var row = Assert.Single(window.Prompts);
        Assert.True(row.IsLink);
        Assert.Equal("AGENTS.md", row.FileText);
        Assert.Equal("/ws/AGENTS.md", row.FileTooltip);

        row.OpenCommand!.Execute(null);

        Assert.Equal(["/ws/AGENTS.md"], opened);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void The_skill_index_expands_into_its_skills_and_keeps_that_state_across_a_refresh()
    {
        var opened = new List<string>();
        PromptPartUsage[] parts =
        [
            new(PromptPartKind.Framework, ResourceInspectorStrings.ResourcesPromptsIndexFrame, new UsageSize(10, 3), null),
            new(PromptPartKind.Skill, "mine", new UsageSize(20, 5), new PromptFile("/ws/.forge/skills/mine/SKILL.md", ".forge/skills/mine/SKILL.md")),
            new(PromptPartKind.Skill, "theirs", new UsageSize(20, 5), null),
        ];
        var source = new FakeSource
        {
            Usage = new ResourceUsage([], [], [new PromptUsageRow(PromptUsageKind.Skills, new UsageSize(50, 13), null, parts)]),
        };
        using var window = Window(source, openFile: opened.Add);
        window.Start();

        var row = Assert.Single(window.Prompts);
        Assert.True(row.HasParts);
        Assert.Equal(ResourceInspectorStrings.SkillsCount(2), row.FileText);
        Assert.False(row.IsExpanded);
        Assert.Equal(ResourceInspectorStrings.ResourcesPromptsIndexFrame, row.Parts[0].Name);

        row.ToggleCommand!.Execute(null);
        Assert.True(row.IsExpanded);

        source.Raise();
        Assert.Same(row, window.Prompts[0]);
        Assert.True(window.Prompts[0].IsExpanded);

        window.Prompts[0].Parts[1].OpenCommand!.Execute(null);
        Assert.Equal(["/ws/.forge/skills/mine/SKILL.md"], opened);
        Assert.False(window.Prompts[0].Parts[2].IsLink);
    }

    [Fact]
    public void A_disposed_window_no_longer_listens_to_the_session()
    {
        var posts = 0;
        var source = new FakeSource();
        var window = new ResourceInspectorViewModel(source, mcp: null, post: action => { posts++; action(); });
        window.Start();

        window.Dispose();
        source.Raise();

        Assert.Equal(0, posts);
    }
}
