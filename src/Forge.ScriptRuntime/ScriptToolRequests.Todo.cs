using System.Text.Json;

namespace Forge.Scripting.Tools;

public readonly record struct TodoListRequest : IScriptToolRequest
{
    public TodoListRequest(string? status = null, int? offset = null)
    {
        Status = status;
        Offset = offset;
    }

    public string? Status { get; init; }
    public int? Offset { get; init; }

    public static string ToolName => "todo_list";
    public static int BuiltInSlot => BuiltInToolSlots.TodoList;
    public string? Subject => Status;

    public string? Validate()
    {
        if (Status is not null && Status is not ("pending" or "in_progress" or "done"))
        {
            return "todo_list 'status' must be one of pending, in_progress or done.";
        }

        return Offset is < 0 ? "Use a nonnegative integer offset." : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Status is not null)
        {
            writer.WriteString("status"u8, Status);
        }

        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }
    }
}

public readonly record struct TodoAddRequest : IScriptToolRequest
{
    public TodoAddRequest(string title, string? group = null, string? after = null, string? note = null)
    {
        Title = title;
        Group = group;
        After = after;
        Note = note;
    }

    public string Title { get; init; }
    public string? Group { get; init; }
    public string? After { get; init; }
    public string? Note { get; init; }

    public static string ToolName => "todo_add";
    public static int BuiltInSlot => BuiltInToolSlots.TodoAdd;
    public string? Subject => Title;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Title) ? "todo_add requires a non-empty 'title'." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("title"u8, Title);
        if (Group is not null)
        {
            writer.WriteString("group"u8, Group);
        }

        if (After is not null)
        {
            writer.WriteString("after"u8, After);
        }

        if (Note is not null)
        {
            writer.WriteString("note"u8, Note);
        }
    }
}

public readonly record struct TodoPromoteRequest : IScriptToolRequest
{
    public TodoPromoteRequest(string id, string? title = null)
    {
        Id = id;
        Title = title;
    }

    public string Id { get; init; }
    public string? Title { get; init; }

    public static string ToolName => "todo_promote";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPromote;
    public string? Subject => Id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) ? "todo_promote requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Title is not null)
        {
            writer.WriteString("title"u8, Title);
        }
    }
}

public readonly record struct TodoRemoveRequest : IScriptToolRequest
{
    public TodoRemoveRequest(string id)
    {
        Id = id;
    }

    public string Id { get; init; }

    public static string ToolName => "todo_remove";
    public static int BuiltInSlot => BuiltInToolSlots.TodoRemove;
    public string? Subject => Id;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) ? "todo_remove requires the 'id' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("id"u8, Id);
}

public readonly record struct TodoWriteItemRequest
{
    public TodoWriteItemRequest(string title, string? status = null, string? note = null)
    {
        Title = title;
        Status = status;
        Note = note;
    }

    public string Title { get; init; }
    public string? Status { get; init; }
    public string? Note { get; init; }
}

public readonly record struct TodoWriteGroupRequest
{
    public TodoWriteGroupRequest(string title, IReadOnlyList<TodoWriteItemRequest> todos)
    {
        Title = title;
        Todos = todos;
    }

    public string Title { get; init; }
    public IReadOnlyList<TodoWriteItemRequest> Todos { get; init; }
}

public readonly record struct SpawnReviewRequest
{
    public SpawnReviewRequest(
        string? @base = null,
        string? to = null,
        string? commit = null,
        bool uncommitted = false,
        IReadOnlyList<string>? steps = null,
        IReadOnlyList<string>? paths = null,
        string? focus = null,
        string? stepId = null
    )
    {
        Base = @base;
        To = to;
        Commit = commit;
        Uncommitted = uncommitted;
        Steps = steps;
        Paths = paths;
        Focus = focus;
        StepId = stepId;
    }

    public string? Base { get; init; }
    public string? To { get; init; }
    public string? Commit { get; init; }
    public bool Uncommitted { get; init; }
    public IReadOnlyList<string>? Steps { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
    public string? Focus { get; init; }
    public string? StepId { get; init; }
}

public readonly record struct TodoUpdateRequest : IScriptToolRequest
{
    public TodoUpdateRequest(
        string id,
        string? status = null,
        string? title = null,
        string? note = null,
        string? summary = null,
        string? verification = null,
        string? commitSubject = null
    )
    {
        Id = id;
        Status = status;
        Title = title;
        Note = note;
        Summary = summary;
        Verification = verification;
        CommitSubject = commitSubject;
    }

    public string Id { get; init; }
    public string? Status { get; init; }
    public string? Title { get; init; }
    public string? Note { get; init; }
    public string? Summary { get; init; }
    public string? Verification { get; init; }
    public string? CommitSubject { get; init; }

    public static string ToolName => "todo_update";
    public static int BuiltInSlot => BuiltInToolSlots.TodoUpdate;
    public string? Subject => Id;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            return "todo_update requires the 'id' string.";
        }

        return Status is not null && Status is not ("pending" or "in_progress" or "done")
            ? "todo_update 'status' must be one of pending, in_progress or done."
            : null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Status is not null)
        {
            writer.WriteString("status"u8, Status);
        }

        if (Title is not null)
        {
            writer.WriteString("title"u8, Title);
        }

        if (Note is not null)
        {
            writer.WriteString("note"u8, Note);
        }

        if (Summary is not null)
        {
            writer.WriteString("summary"u8, Summary);
        }

        if (Verification is not null)
        {
            writer.WriteString("verification"u8, Verification);
        }

        if (CommitSubject is not null)
        {
            writer.WriteString("commitSubject"u8, CommitSubject);
        }
    }
}

public readonly record struct TodoWriteRequest : IScriptToolRequest
{
    public TodoWriteRequest(IReadOnlyList<TodoWriteGroupRequest> groups)
    {
        Groups = groups;
    }

    public IReadOnlyList<TodoWriteGroupRequest> Groups { get; init; }

    public static string ToolName => "todo_write";
    public static int BuiltInSlot => BuiltInToolSlots.TodoWrite;
    public string? Subject => null;

    public string? Validate()
    {
        if (Groups is null)
        {
            return "todo_write requires a 'groups' array.";
        }

        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            if (string.IsNullOrWhiteSpace(group.Title))
            {
                return $"todo_write group {i + 1} requires a non-empty 'title'.";
            }

            if (group.Todos is null)
            {
                return $"todo_write group {i + 1} requires a 'todos' array.";
            }

            for (var j = 0; j < group.Todos.Count; j++)
            {
                var item = group.Todos[j];
                if (string.IsNullOrWhiteSpace(item.Title))
                {
                    return $"todo_write group {i + 1} item {j + 1} requires a non-empty 'title'.";
                }

                if (item.Status is not null && item.Status is not ("pending" or "in_progress" or "done"))
                {
                    return "todo_write 'status' must be one of pending, in_progress or done.";
                }
            }
        }

        return null;
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("groups"u8);
        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            writer.WriteStartObject();
            writer.WriteString("title"u8, group.Title);
            writer.WriteStartArray("todos"u8);
            for (var j = 0; j < group.Todos.Count; j++)
            {
                var item = group.Todos[j];
                writer.WriteStartObject();
                writer.WriteString("title"u8, item.Title);
                if (item.Status is not null)
                {
                    writer.WriteString("status"u8, item.Status);
                }

                if (item.Note is not null)
                {
                    writer.WriteString("note"u8, item.Note);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}

public readonly record struct TodoPlanSummaryRequest : IScriptToolRequest
{
    public TodoPlanSummaryRequest(string summary)
    {
        Summary = summary;
    }

    public string Summary { get; init; }

    public static string ToolName => "todo_plan_summary";
    public static int BuiltInSlot => BuiltInToolSlots.TodoPlanSummary;
    public string? Subject => null;

    public string? Validate() =>
        Summary is null ? "todo_plan_summary requires the 'summary' string." : null;

    public void WriteArguments(Utf8JsonWriter writer) => writer.WriteString("summary"u8, Summary);
}
