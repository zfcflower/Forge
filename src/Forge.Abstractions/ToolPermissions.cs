namespace Forge.Abstractions;

/// <summary>The effect of one permission rule, matching OpenCode's permission lattice.</summary>
public enum ToolPermissionEffect
{
    Allow,
    Ask,
    Deny,
}

/// <summary>One ordered permission rule. Later rules win; <c>*</c> and <c>?</c> are wildcards in action and resource.</summary>
public sealed record ToolPermissionRule(string Action, string Resource, ToolPermissionEffect Effect);

/// <summary>
/// OpenCode's permission policy for tools: an ordered ruleset (last match wins) whose action names are OpenCode's
/// permission actions (<c>edit</c>, <c>glob</c>, <c>webfetch</c>, <c>websearch</c>, <c>subagent</c>, <c>execute</c>,
/// <c>question</c>, or the tool's own name). Tool visibility and execution both derive from <see cref="IsDenied"/>, so a
/// denied tool is never in the model's schema and never reachable through <c>run_code</c>.
/// </summary>
public sealed class ToolPermissions : IEquatable<ToolPermissions>
{
    private ToolPermissions(IReadOnlyList<ToolPermissionRule> rules, IReadOnlyList<string>? allowList)
    {
        Rules = rules;
        AllowList = allowList;
    }

    /// <summary>An empty ruleset: every action evaluates to ask (visible and governed by the approval policy).</summary>
    public static ToolPermissions AllowAll { get; } = new([], null);

    public IReadOnlyList<ToolPermissionRule> Rules { get; }

    /// <summary>
    /// The tool names an explicit allow-list was built from, or null when the policy is not an allow-list. Kept only so
    /// the prompt/template/UI fields that describe an agent's declared tools can render the original syntax; visibility
    /// always evaluates <see cref="Rules"/>.
    /// </summary>
    public IReadOnlyList<string>? AllowList { get; }

    /// <summary>The OpenCode permission action for a Forge tool name (shared actions such as edit/write/patch).</summary>
    public static string PermissionAction(string toolName) =>
        toolName switch
        {
            "write" or "edit" or "copy" or "move" or "delete" or "patch" => "edit",
            "web_fetch" or "webfetch" => "webfetch",
            "web_search" or "websearch" => "websearch",
            "find" or "glob" => "glob",
            "spawn_agent" or "subagent" => "subagent",
            "run_code" or "execute" => "execute",
            "ask_user" or "question" => "question",
            _ => toolName,
        };

    /// <summary>
    /// An OpenCode-style restriction to exactly <paramref name="names"/>: <c>deny *</c> followed by one allow per
    /// tool action. Null means unrestricted (<see cref="AllowAll"/>); an empty list denies every action.
    /// </summary>
    public static ToolPermissions FromAllowList(IReadOnlyList<string>? names)
    {
        if (names is null)
        {
            return AllowAll;
        }

        var rules = new List<ToolPermissionRule>(names.Count + 1)
        {
            new("*", "*", ToolPermissionEffect.Deny),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var action = PermissionAction(name.Trim());
            if (seen.Add(action))
            {
                rules.Add(new ToolPermissionRule(action, "*", ToolPermissionEffect.Allow));
            }
        }

        return new ToolPermissions(rules, [.. names]);
    }

    /// <summary>This policy with one more allow rule appended (last-match-wins, so it overrides an earlier deny).</summary>
    public ToolPermissions WithAllow(string toolName)
    {
        var rule = new ToolPermissionRule(PermissionAction(toolName), "*", ToolPermissionEffect.Allow);
        var rules = new List<ToolPermissionRule>(Rules.Count + 1);
        rules.AddRange(Rules);
        rules.Add(rule);
        var names = AllowList is null ? null : (IReadOnlyList<string>)[.. AllowList, toolName];
        return new ToolPermissions(rules, names);
    }

    /// <summary>Appends <paramref name="rules"/> as later layers, OpenCode's <c>fromRules(agent, session)</c>.</summary>
    public ToolPermissions Override(params ToolPermissionRule[] rules)
    {
        if (rules.Length == 0)
        {
            return this;
        }

        var combined = new List<ToolPermissionRule>(Rules.Count + rules.Length);
        combined.AddRange(Rules);
        combined.AddRange(rules);
        return new ToolPermissions(combined, null);
    }

    /// <summary>
    /// OpenCode's sound whole-action denial: true only when every resource for <paramref name="action"/> is denied.
    /// This is the single predicate tool snapshots use to hide a tool.
    /// </summary>
    public bool IsDenied(string action)
    {
        var effects = new HashSet<ToolPermissionEffect> { ToolPermissionEffect.Ask };
        foreach (var rule in Rules)
        {
            if (!WildcardMatch(action, rule.Action))
            {
                continue;
            }

            if (IsUniversalPattern(rule.Resource))
            {
                effects.Clear();
                effects.Add(rule.Effect);
            }
            else
            {
                effects.Add(rule.Effect);
            }
        }

        return effects.Count == 1 && effects.Contains(ToolPermissionEffect.Deny);
    }

    public bool Equals(ToolPermissions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || Rules.Count != other.Rules.Count)
        {
            return false;
        }

        for (var index = 0; index < Rules.Count; index++)
        {
            if (!Equals(Rules[index], other.Rules[index]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is ToolPermissions other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var rule in Rules)
        {
            hash.Add(rule);
        }

        return hash.ToHashCode();
    }

    private static bool IsUniversalPattern(string pattern)
    {
        // OpenCode's /^\*+(?: \*)?$/: one or more '*' optionally followed by " *".
        if (pattern.EndsWith(" *", StringComparison.Ordinal))
        {
            pattern = pattern[..^2];
        }

        if (pattern.Length == 0)
        {
            return false;
        }

        foreach (var value in pattern)
        {
            if (value != '*')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Case-sensitive glob match supporting <c>*</c> and <c>?</c> (OpenCode's wildcard rules).</summary>
    private static bool WildcardMatch(string value, string pattern)
    {
        var valueIndex = 0;
        var patternIndex = 0;
        var star = -1;
        var mark = 0;
        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length && (pattern[patternIndex] == '?' || pattern[patternIndex] == value[valueIndex]))
            {
                valueIndex++;
                patternIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                star = patternIndex++;
                mark = valueIndex;
            }
            else if (star >= 0)
            {
                patternIndex = star + 1;
                valueIndex = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }
}
