namespace Forge.Abstractions;

public enum ToolPermissionEffect
{
    Allow,
    Ask,
    Deny,
}

/// <summary>One ordered permission rule. Later rules win; <c>*</c> and <c>?</c> are wildcards in action and resource.</summary>
public sealed record ToolPermissionRule(string Action, string Resource, ToolPermissionEffect Effect);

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

    public static string PermissionAction(string toolName) =>
        toolName switch
        {
            "write" or "edit" or "copy" or "move" or "delete" or "patch" => "edit",
            "web_fetch" or "webfetch" => "webfetch",
            "web_search" or "websearch" => "websearch",
            "find" or "glob" => "glob",
            "spawn_agent" or "subagent" => "subagent",
            "run_code" or "execute" => "execute",
            "ask_user_question" or "question" => "question",
            _ => toolName,
        };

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

    public bool IsDenied(string action)
    {
        var actionSpan = action.AsSpan();
        var mask = 1 << (int)ToolPermissionEffect.Ask;
        foreach (var rule in Rules)
        {
            if (!WildcardMatch(actionSpan, rule.Action.AsSpan()))
            {
                continue;
            }

            var bit = 1 << (int)rule.Effect;
            mask = IsUniversalPattern(rule.Resource.AsSpan()) ? bit : mask | bit;
        }

        return mask == (1 << (int)ToolPermissionEffect.Deny);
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

    private static bool IsUniversalPattern(ReadOnlySpan<char> pattern)
    {
        if (pattern.EndsWith(" *", StringComparison.Ordinal))
        {
            pattern = pattern[..^2];
        }

        return !pattern.IsEmpty && pattern.IndexOfAnyExcept('*') < 0;
    }

    private static bool WildcardMatch(ReadOnlySpan<char> value, ReadOnlySpan<char> pattern)
    {
        if (pattern is "*")
        {
            return true;
        }

        if (pattern.IndexOfAny('*', '?') < 0)
        {
            return value.SequenceEqual(pattern);
        }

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
