using System.Collections.Concurrent;
using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.RunCodeHost;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Backend;

/// <summary>
/// The <c>tools</c> section's script dials (max concurrent inner calls, inner result bytes and the visible-tool list),
/// read from the editable preferences on every use so a settings change reaches the next request and inner call.
/// </summary>
internal sealed record ForgeCodeModeSettings(
    int MaxConcurrentCalls,
    int InnerResultBytes,
    IReadOnlyList<string> VisibleTools)
{
    private static readonly Sdk.CodeExecutionOptions Defaults = new();

    public static ForgeCodeModeSettings Default { get; } = new(
        Defaults.MaxConcurrentToolCalls,
        Math.Max(51200, Forge.IO.Tools.ToolOptions.DefaultReadMaxBytes),
        []);

    private static readonly char[] Separators = [',', ';', '\n', '\r', '\t', ' '];

    public static ForgeCodeModeSettings From(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return new ForgeCodeModeSettings(
            preferences.CodeScriptMaxConcurrentCalls,
            Math.Max(preferences.CodeScriptInnerResultBytes, ForgeToolPreferences.ReadMaxBytes(preferences)),
            ParseTools(preferences.CodeScriptTools));
    }

    public Sdk.CodeExecutionOptions ToExecution() => new()
    {
        MaxConcurrentToolCalls = MaxConcurrentCalls,
        MaxInnerResultBytes = InnerResultBytes,
    };

    public bool Allows(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var visible = VisibleTools;
        if (visible.Count == 0)
        {
            return true;
        }

        foreach (var pattern in visible)
        {
            if (pattern.EndsWith('*'))
            {
                if (toolName.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(pattern, toolName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> ParseTools(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var parts = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(parts.Length, StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (seen.Add(part))
            {
                names.Add(part);
            }
        }

        return names;
    }
}

/// <summary>
/// Which of a session's held tools a <c>run_code</c> script may call: every held tool except the hard boundaries
/// (the script tool itself, interactive questions, MCP tool search and extension authoring).
/// </summary>
internal static class ForgeCodeModeTools
{
    private static readonly FrozenSet<string> NotCallable = FrozenSet.Create(
        StringComparer.Ordinal,
        [.. RunCodeDescription.NeverCallable, "mcp_tool_search", "extension"]);

    public static List<ITool> Collect(IReadOnlyList<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var candidates = new List<ITool>(tools.Count);
        var names = new HashSet<string>(tools.Count, StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            var name = tool.Definition.Name;
            if (NotCallable.Contains(name))
            {
                continue;
            }

            if (names.Add(name))
            {
                candidates.Add(tool);
            }
        }

        return candidates;
    }
}

/// <summary>The live-filtered registry a script resolves its inner calls against.</summary>
internal sealed class ForgeCodeModeToolRegistry(
    IReadOnlyList<ITool> candidates,
    Func<ForgeCodeModeSettings> settings,
    Func<IReadOnlyList<string>> disabledTools) : IToolRegistry
{
    private readonly Dictionary<string, ITool> _byName = BuildMap(candidates);

    public IReadOnlyList<ITool> Tools
    {
        get
        {
            var current = settings();
            var disabled = disabledTools();
            if (current.VisibleTools.Count == 0 && disabled.Count == 0)
            {
                return candidates;
            }

            var visible = new List<ITool>(candidates.Count);
            foreach (var tool in candidates)
            {
                var name = tool.Definition.Name;
                if (current.Allows(name) && !IsSwitchedOff(disabled, name))
                {
                    visible.Add(tool);
                }
            }

            return visible;
        }
    }

    public bool TryGet(string name, out ITool tool)
    {
        if (!string.IsNullOrEmpty(name)
            && _byName.TryGetValue(name, out var candidate)
            && settings().Allows(name))
        {
            var disabled = disabledTools();
            if (disabled.Count == 0 || !IsSwitchedOff(disabled, name))
            {
                tool = candidate;
                return true;
            }
        }

        tool = null!;
        return false;
    }

    private static Dictionary<string, ITool> BuildMap(IReadOnlyList<ITool> candidates)
    {
        var map = new Dictionary<string, ITool>(candidates.Count, StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            map.TryAdd(candidate.Definition.Name, candidate);
        }

        return map;
    }

    private static bool IsSwitchedOff(IReadOnlyList<string> stored, string name)
    {
        for (var i = 0; i < stored.Count; i++)
        {
            if (string.Equals(stored[i], name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What the tool router needs from one live session: its host (for tool lookup), policy and approval handler.</summary>
internal interface IForgeSessionToolScope
{
    ITool? FindTool(string toolName);

    IApprovalPolicy Policy { get; }

    IApprovalHandler? ApprovalHandler { get; }
}

/// <summary>
/// Routes the <c>host.tool_call</c> requests of script runs back to the session that made them: the tool comes from
/// that session's host, the policy is the one its agent loop uses and an "ask" goes to its approval handler.
/// </summary>
internal sealed class ForgeSessionToolRouter
{
    private readonly ConcurrentDictionary<string, IForgeSessionToolScope> _scopes = new(StringComparer.Ordinal);

    public void Register(string sessionId, IForgeSessionToolScope scope) => _scopes[sessionId] = scope;

    public void Unregister(string sessionId, IForgeSessionToolScope scope) =>
        _scopes.TryRemove(new KeyValuePair<string, IForgeSessionToolScope>(sessionId, scope));

    public bool ContainsSession(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _scopes.ContainsKey(sessionId);

    public ITool? Resolve(string sessionId, string toolName) =>
        !string.IsNullOrWhiteSpace(sessionId)
        && !string.IsNullOrEmpty(toolName)
        && _scopes.TryGetValue(sessionId, out var scope)
            ? scope.FindTool(toolName)
            : null;

    public async ValueTask<ApprovalDecision> ApproveAsync(string sessionId, ApprovalRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(sessionId)
            || !_scopes.TryGetValue(sessionId, out var scope))
        {
            return ApprovalDecision.Deny;
        }

        switch (scope.Policy.Evaluate(request))
        {
            case ApprovalMode.Allow:
                return ApprovalDecision.Allow;
            case ApprovalMode.Ask:
                return scope.ApprovalHandler is { } handler
                    ? await handler.RequestAsync(request, ct).ConfigureAwait(false)
                    : ApprovalDecision.Deny;
            default:
                return ApprovalDecision.Deny;
        }
    }
}
