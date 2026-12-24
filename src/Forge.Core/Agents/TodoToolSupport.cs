using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Rendering, nudges and argument parsing shared by the seven ThinkRail-shaped todo tools.
/// </summary>
internal static class TodoToolSupport
{
    public const string ConsistencyNudgeText = "note: nothing is in_progress — flip the step you're working on.";

    public static string FormatTodo(TodoItem item) => $"{Glyph(item.Status)} {item.Title} — {item.Id}";

    public static string FormatGroupHeader(string title, TodoGroupStatus status, int done, int total) =>
        $"▸ {title} [{StatusName(status)} {done}/{total}]";

    public static string FormatPlan(TodoPlanView plan)
    {
        var lines = new List<string>();
        foreach (var group in plan.Groups)
        {
            var steps = plan.Steps[group.Id];
            var done = 0;
            for (var index = 0; index < steps.Count; index++)
            {
                if (steps[index].Status == TodoStatus.Done)
                {
                    done++;
                }
            }

            lines.Add(FormatGroupHeader(group.Title, TodoGroupStatusRules.Of(steps), done, steps.Count));
            for (var index = 0; index < steps.Count; index++)
            {
                lines.Add("  " + FormatTodo(steps[index]));
            }
        }

        if (plan.Loose.Count > 0)
        {
            if (plan.Groups.Count > 0)
            {
                lines.Add("Loose queue:");
            }

            for (var index = 0; index < plan.Loose.Count; index++)
            {
                lines.Add(FormatTodo(plan.Loose[index]));
            }
        }

        return string.Join('\n', lines);
    }

    public static string? ConsistencyNudge(IReadOnlyList<TodoItem> items)
    {
        var anyOpen = false;
        var anyInProgress = false;
        for (var index = 0; index < items.Count; index++)
        {
            var status = items[index].Status;
            if (status == TodoStatus.Done)
            {
                continue;
            }

            anyOpen = true;
            if (status == TodoStatus.InProgress)
            {
                anyInProgress = true;
                break;
            }
        }

        return anyOpen && !anyInProgress ? ConsistencyNudgeText : null;
    }

    public static string WithNudges(string text, params string?[] nudges)
    {
        var extra = new List<string>(nudges.Length);
        foreach (var nudge in nudges)
        {
            if (!string.IsNullOrEmpty(nudge))
            {
                extra.Add(nudge);
            }
        }

        return extra.Count == 0 ? text : text + "\n" + string.Join('\n', extra);
    }

    public static string StatusName(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "in_progress",
        TodoStatus.Done => "done",
        _ => "pending",
    };

    private static string Glyph(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "[~]",
        TodoStatus.Done => "[x]",
        _ => "[ ]",
    };

    private static string StatusName(TodoGroupStatus status) => status switch
    {
        TodoGroupStatus.Active => "active",
        TodoGroupStatus.Done => "done",
        _ => "pending",
    };

    public static bool TryParseStatus(string value, out TodoStatus status)
    {
        switch (value)
        {
            case "pending":
                status = TodoStatus.Pending;
                return true;
            case "in_progress":
                status = TodoStatus.InProgress;
                return true;
            case "done":
                status = TodoStatus.Done;
                return true;
            default:
                status = TodoStatus.Pending;
                return false;
        }
    }

    public static JsonDocument? TryParseObject(ToolCall call, string toolName, out ToolResult? error)
    {
        error = null;
        try
        {
            var document = JsonDocument.Parse(call.ArgumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                var received = ToolArgumentError.KindOf(document.RootElement.ValueKind);
                document.Dispose();
                error = new ToolResult(ToolArgumentError.NotAnObject(toolName, received), IsError: true);
                return null;
            }

            return document;
        }
        catch (JsonException exception)
        {
            error = new ToolResult(ToolArgumentError.NotJson(toolName, exception.Message), IsError: true);
            return null;
        }
    }

    public static string RequireString(JsonElement root, string toolName, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            throw new ArgumentException(ToolArgumentError.RequiredArgument(toolName, name));
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(toolName, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetString()!;
    }

    public static string RequireNonEmptyString(JsonElement root, string toolName, string name)
    {
        var value = RequireString(root, toolName, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            // A blank required string is the argument left out, not a value to accept - the same reading
            // ToolJson.RequiredString gives an empty one.
            throw new ArgumentException(ToolArgumentError.RequiredArgument(toolName, name));
        }

        return value;
    }

    public static JsonElement RequireArray(JsonElement root, string toolName, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            throw new ArgumentException(ToolArgumentError.RequiredArgument(toolName, name));
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(toolName, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element;
    }

    public static string? OptionalString(JsonElement root, string toolName, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(toolName, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetString();
    }

    /// <summary>An optional string whose blank form means "not given" (Forge's blank-optional convention).</summary>
    public static string? OptionalText(JsonElement root, string toolName, string name)
    {
        var value = OptionalString(root, toolName, name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static TodoStatus? OptionalStatus(JsonElement root, string toolName, string name)
    {
        var value = OptionalString(root, toolName, name);
        if (value is null)
        {
            return null;
        }

        if (TryParseStatus(value, out var status))
        {
            return status;
        }

        throw new ArgumentException(
            ToolArgumentError.Refusal(toolName, $"'{name}' must be one of pending, in_progress or done"));
    }
}

/// <summary>One read of a session plan: ordered groups, their steps, the loose lane and flat display order.</summary>
internal sealed class TodoPlanView
{
    private TodoPlanView(
        IReadOnlyList<TodoGroup> groups,
        IReadOnlyList<TodoItem> loose,
        IReadOnlyDictionary<string, IReadOnlyList<TodoItem>> steps,
        IReadOnlyList<TodoItem> flatItems)
    {
        Groups = groups;
        Loose = loose;
        Steps = steps;
        FlatItems = flatItems;
    }

    public IReadOnlyList<TodoGroup> Groups { get; }

    public IReadOnlyList<TodoItem> Loose { get; }

    public IReadOnlyDictionary<string, IReadOnlyList<TodoItem>> Steps { get; }

    public IReadOnlyList<TodoItem> FlatItems { get; }

    public int Count => FlatItems.Count;

    public static TodoPlanView Build(IReadOnlyList<TodoGroup> groups, IReadOnlyList<TodoItem> items)
    {
        var orderedGroups = groups
            .OrderBy(static group => group.Order)
            .ThenBy(static group => group.Id, StringComparer.Ordinal)
            .ToList();
        var knownGroups = new HashSet<string>(orderedGroups.Select(static group => group.Id), StringComparer.Ordinal);
        var byGroup = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
        var loose = new List<TodoItem>();
        foreach (var item in items)
        {
            if (item.GroupId is { } groupId && knownGroups.Contains(groupId))
            {
                if (!byGroup.TryGetValue(groupId, out var steps))
                {
                    byGroup[groupId] = steps = [];
                }

                steps.Add(item);
            }
            else
            {
                loose.Add(item);
            }
        }

        var sortedSteps = new Dictionary<string, IReadOnlyList<TodoItem>>(StringComparer.Ordinal);
        var flat = new List<TodoItem>(items.Count);
        foreach (var group in orderedGroups)
        {
            var steps = byGroup.TryGetValue(group.Id, out var list) ? list : [];
            Sort(steps);
            sortedSteps[group.Id] = steps;
            flat.AddRange(steps);
        }

        Sort(loose);
        flat.AddRange(loose);
        return new TodoPlanView(orderedGroups, loose, sortedSteps, flat);
    }

    public string? ConsistencyNudge() => TodoToolSupport.ConsistencyNudge(FlatItems);

    private static void Sort(List<TodoItem> items) =>
        items.Sort(static (left, right) =>
        {
            var order = left.Order.CompareTo(right.Order);
            return order != 0 ? order : string.CompareOrdinal(left.Id, right.Id);
        });
}
