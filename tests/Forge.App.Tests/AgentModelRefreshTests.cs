using Forge.Abstractions;
using Forge.App.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The refresh that carries a settings-page model change to a live host. It compares against what the host was last given, so a
/// value changed and then changed back is applied both times (comparing against the host-build snapshot would swallow the
/// second save and leave the session on the first value), and a save that moved nothing keeps the same list instance.
/// </summary>
public sealed class AgentModelRefreshTests
{
    private static readonly Dictionary<string, AgentModelDefault> Rules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Worker"] = new("worker", ExplicitThinking: false),
        ["Reviewer"] = new("reviewer", ExplicitThinking: false),
    };

    [Fact]
    public void A_model_changed_and_changed_back_is_applied_both_times()
    {
        AgentDefinition[] started = [Kind("Worker", "m0"), Kind("Reviewer", "m0")];
        var refresh = new AgentModelRefresh(started);
        var model = "m1";
        Func<string, ModelSettings?> resolve = _ => new ModelSettings(model);

        var first = refresh.Apply(Rules, resolve, out var changed);
        Assert.True(changed);
        Assert.Equal("m1", first[0].Model.Model);
        Assert.Equal("m1", first[1].Model.Model);

        // Back to the value the host was built with: the comparison base is the list the host runs now, so it must apply.
        model = "m0";
        var second = refresh.Apply(Rules, resolve, out changed);
        Assert.True(changed);
        Assert.Equal("m0", second[0].Model.Model);
        Assert.Equal("m0", second[1].Model.Model);
    }

    [Fact]
    public void A_save_that_moves_nothing_keeps_the_same_list()
    {
        AgentDefinition[] started = [Kind("Worker", "m0")];
        var refresh = new AgentModelRefresh(started);

        var result = refresh.Apply(Rules, static _ => new ModelSettings("m0"), out var changed);

        Assert.False(changed);
        Assert.Same(started, result);
    }

    [Fact]
    public void A_template_that_pinned_its_thinking_keeps_it()
    {
        var rules = new Dictionary<string, AgentModelDefault>(StringComparer.OrdinalIgnoreCase)
        {
            ["Worker"] = new("worker", ExplicitThinking: true),
        };
        var refresh = new AgentModelRefresh([Kind("Worker", "m0", ThinkingEffort.High)]);

        var result = refresh.Apply(rules, static _ => new ModelSettings("m1", ThinkingEffort.Low), out var changed);

        Assert.True(changed);
        Assert.Equal(new ModelSettings("m1", ThinkingEffort.High), result[0].Model);
    }

    private static AgentDefinition Kind(string name, string model, ThinkingEffort thinking = ThinkingEffort.Off) =>
        new(name, "d", "p", new ModelSettings(model, thinking), ToolPermissions.FromAllowList(["read"]));
}
