using System.Text.Json;

namespace Forge.Scripting.Tools;

public readonly record struct SpecGetRequest : IScriptToolRequest
{
    public SpecGetRequest(string? id = null, string? path = null, string? section = null)
    {
        Id = id;
        Path = path;
        Section = section;
    }

    public string? Id { get; init; }
    public string? Path { get; init; }
    public string? Section { get; init; }

    public static string ToolName => "spec_get";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGet;
    public string? Subject => Path;

    public string? Validate() =>
        string.IsNullOrWhiteSpace(Id) == string.IsNullOrWhiteSpace(Path)
            ? "spec_get needs exactly one of 'id' or 'path'."
            : null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Id is not null)
        {
            writer.WriteString("id"u8, Id);
        }

        if (Path is not null)
        {
            writer.WriteString("path"u8, Path);
        }

        if (Section is not null)
        {
            writer.WriteString("section"u8, Section);
        }
    }
}

public readonly record struct SpecGraphRequest : IScriptToolRequest
{
    public SpecGraphRequest(string id, string? direction = null, string? edge = null, int? depth = null)
    {
        Id = id;
        Direction = direction;
        Edge = edge;
        Depth = depth;
    }

    public string Id { get; init; }
    public string? Direction { get; init; }
    public string? Edge { get; init; }
    public int? Depth { get; init; }

    public static string ToolName => "spec_graph";
    public static int BuiltInSlot => BuiltInToolSlots.SpecGraph;
    public string? Subject => null;

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            return "'id' must not be empty.";
        }

        if (Direction is not null && Direction is not ("subtree" or "ancestors" or "neighbors"))
        {
            return "'direction' must be subtree, ancestors or neighbors.";
        }

        if (Edge is not null && Edge is not ("parent" or "depends-on" or "references" or "implements"))
        {
            return "'edge' must be parent, depends-on, references or implements.";
        }

        return RequestValidation.PositiveInt(Depth, "depth");
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("id"u8, Id);
        if (Direction is not null)
        {
            writer.WriteString("direction"u8, Direction);
        }

        if (Edge is not null)
        {
            writer.WriteString("edge"u8, Edge);
        }

        if (Depth.HasValue)
        {
            writer.WriteNumber("depth"u8, Depth.Value);
        }
    }
}

public readonly record struct SpecValidateRequest : IScriptToolRequest
{
    public static string ToolName => "spec_validate";
    public static int BuiltInSlot => BuiltInToolSlots.SpecValidate;
    public string? Subject => null;

    public string? Validate() => null;

    public void WriteArguments(Utf8JsonWriter writer)
    {
    }
}

public readonly record struct SpecSearchRequest : IScriptToolRequest
{
    public SpecSearchRequest(
        StringOrArray? query = null,
        string? pattern = null,
        bool? regex = null,
        bool? ignoreCase = null,
        string? type = null,
        string? tag = null,
        string? parent = null,
        string? dependsOn = null,
        int? limit = null,
        int? offset = null
    )
    {
        Query = query;
        Pattern = pattern;
        Regex = regex;
        IgnoreCase = ignoreCase;
        Type = type;
        Tag = tag;
        Parent = parent;
        DependsOn = dependsOn;
        Limit = limit;
        Offset = offset;
    }

    public StringOrArray? Query { get; init; }
    public string? Pattern { get; init; }
    public bool? Regex { get; init; }
    public bool? IgnoreCase { get; init; }
    public string? Type { get; init; }
    public string? Tag { get; init; }
    public string? Parent { get; init; }
    public string? DependsOn { get; init; }
    public int? Limit { get; init; }
    public int? Offset { get; init; }

    public static string ToolName => "spec_search";
    public static int BuiltInSlot => BuiltInToolSlots.SpecSearch;
    public string? Subject => null;

    public string? Validate()
    {
        if (Query.HasValue == (Pattern is not null))
        {
            return "spec_search needs exactly one of 'query' or 'pattern'.";
        }

        if (Query is { } texts)
        {
            if (!texts.HasAnyText())
            {
                return "'query' must not be empty.";
            }

            if (Regex.HasValue || IgnoreCase.HasValue || Offset.HasValue)
            {
                return "'regex', 'ignoreCase' and 'offset' apply to 'pattern', not to 'query'.";
            }
        }
        else if (string.IsNullOrWhiteSpace(Pattern))
        {
            return "'pattern' must not be empty.";
        }

        return RequestValidation.PositiveInt(Limit, "limit") ?? (Offset is < 0 ? "'offset' must be at least 0." : null);
    }

    public void WriteArguments(Utf8JsonWriter writer)
    {
        if (Query is { } texts)
        {
            texts.WriteProperty(writer, "query"u8);
        }

        if (Pattern is not null)
        {
            writer.WriteString("pattern"u8, Pattern);
        }

        if (Regex is { } asRegex)
        {
            writer.WriteBoolean("regex"u8, asRegex);
        }

        if (IgnoreCase is { } caseInsensitive)
        {
            writer.WriteBoolean("ignoreCase"u8, caseInsensitive);
        }

        if (Type is not null)
        {
            writer.WriteString("type"u8, Type);
        }

        if (Tag is not null)
        {
            writer.WriteString("tag"u8, Tag);
        }

        if (Parent is not null)
        {
            writer.WriteString("parent"u8, Parent);
        }

        if (DependsOn is not null)
        {
            writer.WriteString("dependsOn"u8, DependsOn);
        }

        if (Limit.HasValue)
        {
            writer.WriteNumber("limit"u8, Limit.Value);
        }

        if (Offset.HasValue)
        {
            writer.WriteNumber("offset"u8, Offset.Value);
        }
    }
}

public readonly record struct SpecEditRequest : IScriptToolRequest
{
    public SpecEditRequest(
        string action,
        string? id = null,
        string? path = null,
        string? type = null,
        string? title = null,
        string? status = null,
        string? parent = null,
        IReadOnlyList<string>? dependsOn = null,
        IReadOnlyList<string>? references = null,
        IReadOnlyList<string>? implements = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyDictionary<string, string>? set = null,
        IReadOnlyList<string>? remove = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? addList = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null
    )
    {
        Action = action;
        Id = id;
        Path = path;
        Type = type;
        Title = title;
        Status = status;
        Parent = parent;
        DependsOn = dependsOn;
        References = references;
        Implements = implements;
        Tags = tags;
        Set = set;
        Remove = remove;
        AddList = addList;
        RemoveList = removeList;
    }

    public string Action { get; init; }
    public string? Id { get; init; }
    public string? Path { get; init; }
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    public string? Parent { get; init; }
    public IReadOnlyList<string>? DependsOn { get; init; }
    public IReadOnlyList<string>? References { get; init; }
    public IReadOnlyList<string>? Implements { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyDictionary<string, string>? Set { get; init; }
    public IReadOnlyList<string>? Remove { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? AddList { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? RemoveList { get; init; }

    public static string ToolName => "spec_edit";
    public static int BuiltInSlot => BuiltInToolSlots.SpecEdit;
    public string? Subject => Id;

    public string? Validate()
    {
        if (Action is not ("create" or "update" or "delete"))
        {
            return "spec_edit: 'action' must be create, update or delete.";
        }

        // Before the action's own required fields: the host refuses a misplaced property first too.
        if (Misplaced() is { } misplaced)
        {
            return misplaced;
        }

        if (string.IsNullOrWhiteSpace(Id))
        {
            return "'id' must be a non-empty string.";
        }

        if (Action == "create")
        {
            if (string.IsNullOrWhiteSpace(Type))
            {
                return "'type' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(Title))
            {
                return "'title' must be a non-empty string.";
            }

            if (string.IsNullOrWhiteSpace(Path))
            {
                return "'path' must be a non-empty string.";
            }
        }

        if (Action == "update"
            && (Set is null || Set.Count == 0)
            && (Remove is null || Remove.Count == 0)
            && (AddList is null || AddList.Count == 0)
            && (RemoveList is null || RemoveList.Count == 0))
        {
            return "spec_edit: 'update' needs at least one of 'set', 'remove', 'addList' or 'removeList'.";
        }

        return null;
    }

    /// <summary>
    /// The property an action does not read, which the host would refuse anyway: catching it here keeps the whole call
    /// local instead of spending a host roundtrip on it. A property left null counts as absent, as it does in the host.
    /// </summary>
    private string? Misplaced()
    {
        if (Action != "create")
        {
            var createOnly = Misplaced(Path, "path", "create") ?? Misplaced(Type, "type", "create")
                ?? Misplaced(Title, "title", "create") ?? Misplaced(Status, "status", "create")
                ?? Misplaced(Parent, "parent", "create") ?? Misplaced(DependsOn, "dependsOn", "create")
                ?? Misplaced(References, "references", "create") ?? Misplaced(Implements, "implements", "create")
                ?? Misplaced(Tags, "tags", "create");
            if (createOnly is not null)
            {
                return createOnly;
            }
        }

        if (Action != "update")
        {
            return Misplaced(Set, "set", "update") ?? Misplaced(Remove, "remove", "update")
                ?? Misplaced(AddList, "addList", "update") ?? Misplaced(RemoveList, "removeList", "update");
        }

        return null;
    }

    private static string? Misplaced(object? given, string name, string owner) =>
        given is null ? null : $"spec_edit: '{name}' applies to `{owner}` only.";

    public void WriteArguments(Utf8JsonWriter writer)
    {
        writer.WriteString("action"u8, Action);
        WriteString(writer, "id"u8, Id);
        WriteString(writer, "path"u8, Path);
        WriteString(writer, "type"u8, Type);
        WriteString(writer, "title"u8, Title);
        WriteString(writer, "status"u8, Status);
        WriteString(writer, "parent"u8, Parent);
        WriteStrings(writer, "dependsOn"u8, DependsOn);
        WriteStrings(writer, "references"u8, References);
        WriteStrings(writer, "implements"u8, Implements);
        WriteStrings(writer, "tags"u8, Tags);
        WriteMap(writer, "set"u8, Set);
        WriteStrings(writer, "remove"u8, Remove);
        WriteListMap(writer, "addList"u8, AddList);
        WriteListMap(writer, "removeList"u8, RemoveList);
    }

    private static void WriteString(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(Name, value);
        }
    }

    private static void WriteStrings(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartArray(Name);
        for (var i = 0; i < values.Count; i++)
        {
            writer.WriteStringValue(values[i]);
        }

        writer.WriteEndArray();
    }

    private static void WriteMap(Utf8JsonWriter writer, ReadOnlySpan<byte> Name, IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(Name);
        foreach (var (key, value) in values)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteListMap(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> Name,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteStartObject(Name);
        foreach (var (key, items) in values)
        {
            writer.WriteStartArray(key);
            for (var i = 0; i < items.Count; i++)
            {
                writer.WriteStringValue(items[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }
}
