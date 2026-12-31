using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>Everything the skill preferences say, read once when a session host is built.</summary>
internal sealed record ForgeSkillPreferences(
    IReadOnlyList<string> Imports,
    IReadOnlyList<string> Disabled,
    IReadOnlyList<string> Sets)
{
    public static ForgeSkillPreferences Default { get; } = new([], [], []);

    public static ForgeSkillPreferences From(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return new ForgeSkillPreferences(
            preferences.SkillImports ?? [],
            preferences.SkillsDisabled ?? [],
            preferences.SkillSets ?? []);
    }
}

/// <summary>The <c>skillSets</c> table and its one reading, matching <c>Forge.App.Skills.SkillSettings</c>.</summary>
internal static class ForgeSkillSettings
{
    public const string RegularSet = "regular";
    public const string MainSet = "main";
    private const char TableSeparator = '|';

    public static IReadOnlyList<string>? SetEntries(IReadOnlyList<string>? entries, string? key)
    {
        if (key is not { Length: > 0 })
        {
            return null;
        }

        foreach (var entry in entries ?? [])
        {
            var separator = entry.IndexOf(TableSeparator, StringComparison.Ordinal);
            if (separator <= 0 || !string.Equals(Unescape(entry[..separator].Trim()), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return Split(entry[(separator + 1)..]);
        }

        return null;
    }

    private static string[] Split(string values) =>
        [.. values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static value => Unescape(value))];

    private static string Unescape(string text) =>
        text.Replace("%2C", ",", StringComparison.Ordinal)
            .Replace("%7C", "|", StringComparison.Ordinal)
            .Replace("%25", "%", StringComparison.Ordinal);
}

internal static class ForgeAgentSkillPlan
{
    private static readonly IReadOnlyList<string> WorkerSkills = ["codemode", "csharp-file-apps"];

    public static IReadOnlyList<string> Default(string? kind) =>
        string.Equals(kind, "Worker", StringComparison.OrdinalIgnoreCase) ? WorkerSkills : [];
}

internal sealed record ForgeSkillRoot(string Path, string ScopeLabel, bool IsSkillFolder, bool IsBuiltIn);

internal static class ForgeSkillSources
{
    public const string SkillFileName = "SKILL.md";

    public static IReadOnlyList<ForgeSkillRoot> Resolve(
        string? workspace,
        string? userDirectory,
        string? productDirectory,
        IReadOnlyList<string>? imports)
    {
        var roots = new List<ForgeSkillRoot>(4 + (imports?.Count ?? 0));
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            roots.Add(new ForgeSkillRoot(
                Path.Combine(workspace, ".forge", "skills"),
                Loc.Instance["settings.path.workspace"],
                IsSkillFolder: false,
                IsBuiltIn: false));
        }

        foreach (var entry in imports ?? [])
        {
            var text = entry?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            var relative = !Path.IsPathRooted(text);
            string? full;
            try
            {
                full = Path.IsPathRooted(text)
                    ? Path.GetFullPath(text)
                    : string.IsNullOrWhiteSpace(workspace) ? null : Path.GetFullPath(Path.Combine(workspace, text));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                full = null;
            }

            if (full is null)
            {
                continue;
            }

            var exists = false;
            try
            {
                exists = File.Exists(Path.Combine(full, SkillFileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                exists = false;
            }

            if (relative && !exists)
            {
                continue;
            }

            if (exists)
            {
                roots.Add(new ForgeSkillRoot(full, Loc.Instance["backend.composer.imported"], IsSkillFolder: true, IsBuiltIn: false));
            }
        }

        if (!string.IsNullOrWhiteSpace(userDirectory))
        {
            roots.Add(new ForgeSkillRoot(
                Path.Combine(userDirectory, "skills"),
                Loc.Instance["backend.composer.user"],
                IsSkillFolder: false,
                IsBuiltIn: false));
        }

        if (!string.IsNullOrWhiteSpace(productDirectory))
        {
            roots.Add(new ForgeSkillRoot(
                productDirectory,
                Loc.Instance["automations.settings.list.builtIn"],
                IsSkillFolder: false,
                IsBuiltIn: true));
        }

        return roots;
    }

    public static IReadOnlyList<ForgeDiscoveredSkill> Discover(
        string? workspace,
        string? userDirectory,
        string? productDirectory,
        IReadOnlyList<string>? imports)
    {
        var roots = Resolve(workspace, userDirectory, productDirectory, imports);
        var found = new List<ForgeDiscoveredSkill>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            string[] folders;
            try
            {
                if (!Directory.Exists(root.Path))
                {
                    continue;
                }

                folders = root.IsSkillFolder ? [root.Path] : Directory.GetDirectories(root.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("skills", $"skill root '{root.Path}' could not be listed: {exception.Message}", exception);
                continue;
            }

            if (!root.IsSkillFolder)
            {
                Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var folder in folders)
            {
                var file = Path.Combine(folder, SkillFileName);
                string text;
                try
                {
                    if (!File.Exists(file))
                    {
                        continue;
                    }

                    text = File.ReadAllText(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("skills", $"skill '{file}' could not be read: {exception.Message}", exception);
                    continue;
                }

                var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                {
                    continue;
                }

                var parsed = ForgeSkillFrontMatter.Parse(text);
                found.Add(new ForgeDiscoveredSkill(
                    Id: id,
                    Name: string.IsNullOrWhiteSpace(parsed.Name) ? id : parsed.Name,
                    Description: parsed.Description ?? string.Empty,
                    FilePath: file,
                    ScopeLabel: root.ScopeLabel,
                    IsBuiltIn: root.IsBuiltIn,
                    IsWorkflow: parsed.IsWorkflow,
                    AllowedTools: parsed.AllowedTools));
            }
        }

        return found;
    }
}

internal readonly record struct ForgeSkillFrontMatterResult(
    string? Name,
    string? Description,
    bool IsWorkflow,
    IReadOnlyList<string>? AllowedTools);

internal static class ForgeSkillFrontMatter
{
    public static ForgeSkillFrontMatterResult Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(null, null, false, null);
        }

        var span = text.AsSpan().TrimStart('\uFEFF');
        if (!span.StartsWith("---", StringComparison.Ordinal))
        {
            return new(null, null, false, null);
        }

        var lineEnd = span.IndexOf('\n');
        if (lineEnd < 0)
        {
            return new(null, null, false, null);
        }

        span = span[(lineEnd + 1)..];
        string? name = null;
        string? description = null;
        var isWorkflow = false;
        IReadOnlyList<string>? allowedTools = null;
        while (!span.IsEmpty)
        {
            var nl = span.IndexOf('\n');
            var line = nl >= 0 ? span[..nl] : span;
            span = nl >= 0 ? span[(nl + 1)..] : ReadOnlySpan<char>.Empty;
            var trimmed = line.Trim();
            if (trimmed.Equals("---", StringComparison.Ordinal))
            {
                break;
            }

            var colon = trimmed.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = trimmed[..colon].Trim();
            var valSpan = trimmed[(colon + 1)..].Trim();
            var folded = valSpan is ">" or ">-" or "|" or "|-" or ">+" or "|+";
            if (folded)
            {
                var builder = new StringBuilder();
                while (!span.IsEmpty)
                {
                    var nextNl = span.IndexOf('\n');
                    var nextLine = nextNl >= 0 ? span[..nextNl] : span;
                    var nextTrim = nextLine.Trim();
                    if (nextTrim.Equals("---", StringComparison.Ordinal) || (!nextLine.IsEmpty && !char.IsWhiteSpace(nextLine[0])))
                    {
                        break;
                    }

                    span = nextNl >= 0 ? span[(nextNl + 1)..] : ReadOnlySpan<char>.Empty;
                    if (nextTrim.IsEmpty)
                    {
                        continue;
                    }

                    if (builder.Length > 0)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(nextTrim);
                }

                valSpan = builder.ToString().AsSpan();
            }

            if (valSpan.Length >= 2 && ((valSpan[0] == '"' && valSpan[^1] == '"') || (valSpan[0] == '\'' && valSpan[^1] == '\'')))
            {
                valSpan = valSpan[1..^1];
            }

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name = valSpan.ToString();
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description = valSpan.ToString();
            }
            else if (key.Equals("workflow", StringComparison.OrdinalIgnoreCase))
            {
                isWorkflow = valSpan.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("allowed-tools", StringComparison.OrdinalIgnoreCase))
            {
                var tools = new List<string>();
                var i = 0;
                while (i < valSpan.Length)
                {
                    while (i < valSpan.Length && char.IsWhiteSpace(valSpan[i]))
                    {
                        i++;
                    }

                    var start = i;
                    while (i < valSpan.Length && !char.IsWhiteSpace(valSpan[i]))
                    {
                        i++;
                    }

                    if (i > start)
                    {
                        tools.Add(valSpan[start..i].ToString());
                    }
                }

                allowedTools = tools.Count > 0 ? tools : null;
            }
        }

        return new(name, description, isWorkflow, allowedTools);
    }
}

internal static class ForgeBuiltInSkillAvailability
{
    public static bool IsAvailable(ForgeDiscoveredSkill entry, Func<string, bool>? toolAvailable)
    {
        if (!entry.IsBuiltIn || toolAvailable is null)
        {
            return true;
        }

        string[] required = entry.Id switch
        {
            "asking-user-questions" => ["ask_user_question"],
            "authoring-extensions" => ["extension"],
            "codemode" => ["run_code"],
            "reviewing-a-pr" => ["git_diff", "review_comments"],
            "shipping-a-pr" => ["git_diff", "git_commit"],
            "todos" => ["todo_list"],
            _ => [],
        };
        foreach (var name in required)
        {
            if (!toolAvailable(name))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class ForgeSkillSnapshot
{
    private readonly ForgeSkillPreferences preferences;
    private readonly IReadOnlyList<ForgeDiscoveredSkill> entered;
    private readonly bool mainRoot;
    private readonly Func<string, bool>? toolAvailable;
    private readonly Dictionary<string, IReadOnlyList<ForgeDiscoveredSkill>> sets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();
    private IReadOnlyList<ForgeDiscoveredSkill>? rootSkills;

    public ForgeSkillSnapshot(
        IReadOnlyList<ForgeDiscoveredSkill> discovered,
        ForgeSkillPreferences preferences,
        bool mainRoot,
        Func<string, bool>? toolAvailable = null)
    {
        ArgumentNullException.ThrowIfNull(discovered);
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
        entered = discovered;
        this.mainRoot = mainRoot;
        this.toolAvailable = toolAvailable;
    }

    public IReadOnlyList<ForgeDiscoveredSkill> RootSkills
    {
        get
        {
            lock (gate)
            {
                return rootSkills ??= Set(mainRoot ? ForgeSkillSettings.MainSet : ForgeSkillSettings.RegularSet, fallback: null);
            }
        }
    }

    public IReadOnlyList<ForgeDiscoveredSkill> OfKind(string kind) =>
        kind.Length == 0 ? [] : Set(kind, ForgeAgentSkillPlan.Default(kind));

    public AgentDefinition Decorate(AgentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.Equals(definition.Name, BuiltInAgents.Reviewer.Name, StringComparison.OrdinalIgnoreCase))
        {
            // The host owns the Reviewer's role prompt and read-only tool set: skill configuration must not append
            // instructions or allow the skill tool for it.
            return BuiltInAgents.WithFixedReviewerRole(definition);
        }

        var set = OfKind(definition.Name);
        if (set.Count == 0)
        {
            return definition;
        }

        var permissions = definition.Permissions;
        if (permissions is not null && permissions.IsDenied(ToolPermissions.PermissionAction(ForgeSkillTool.Name)))
        {
            permissions = permissions.WithAllow(ForgeSkillTool.Name);
        }

        var index = ForgeSkillPrompt.BuildKindIndex(set);
        if (index.Length == 0)
        {
            return definition;
        }

        return definition with
        {
            Permissions = permissions,
            Prompt = definition.Prompt.Length == 0 ? index : definition.Prompt + "\n\n" + index,
        };
    }

    public bool TryResolve(string name, int agentDepth, string? agentName, out ForgeDiscoveredSkill skill, out string reason)
    {
        var available = agentDepth == 0 ? RootSkills : OfKind(agentName ?? string.Empty);
        List<ForgeDiscoveredSkill>? named = null;
        foreach (var candidate in available)
        {
            if (string.Equals(candidate.Id, name, StringComparison.OrdinalIgnoreCase))
            {
                skill = candidate;
                reason = string.Empty;
                return true;
            }

            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                (named ??= []).Add(candidate);
            }
        }

        if (named is [{ } single])
        {
            skill = single;
            reason = string.Empty;
            return true;
        }

        skill = null!;
        if (named is not null)
        {
            reason = $"Skill name '{name}' belongs to {named.Count.ToString(CultureInfo.InvariantCulture)} skills; call it by id: {string.Join(", ", named.Select(static item => item.Id))}.";
            return false;
        }

        ForgeDiscoveredSkill? known = null;
        foreach (var candidate in entered)
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Id, name, StringComparison.OrdinalIgnoreCase))
            {
                known = candidate;
                break;
            }
        }

        if (known is null)
        {
            reason = Available(available, $"No skill named '{name}' is available.");
        }
        else if (!IsOn(known))
        {
            reason = Available(available, $"Skill '{known.Id}' is switched off.");
        }
        else if (agentDepth == 0)
        {
            reason = Available(available, $"Skill '{known.Id}' is not available in this conversation type.");
        }
        else
        {
            reason = Available(available, $"Skill '{known.Id}' is not available to this agent kind.");
        }

        return false;
    }

    private IReadOnlyList<ForgeDiscoveredSkill> Set(string key, IReadOnlyList<string>? fallback)
    {
        lock (gate)
        {
            if (sets.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var names = ForgeSkillSettings.SetEntries(preferences.Sets, key) ?? fallback;
        var set = new List<ForgeDiscoveredSkill>(names?.Count ?? entered.Count);
        foreach (var entry in entered)
        {
            if (IsOn(entry)
                && IsUsable(entry)
                && (names is null || Contains(names, entry.Id) || Contains(names, entry.Name)))
            {
                set.Add(entry);
            }
        }

        lock (gate)
        {
            sets[key] = set;
        }

        return set;
    }

    private bool IsOn(ForgeDiscoveredSkill entry) =>
        !preferences.Disabled.Contains(entry.Id, StringComparer.Ordinal)
        && !preferences.Disabled.Contains(entry.Name, StringComparer.Ordinal);

    private bool IsUsable(ForgeDiscoveredSkill entry) =>
        ForgeBuiltInSkillAvailability.IsAvailable(entry, toolAvailable);

    private static string Available(IReadOnlyList<ForgeDiscoveredSkill> set, string lead)
    {
        if (set.Count == 0)
        {
            return lead + " No skill is available here.";
        }

        return lead + " Available here: " + string.Join(", ", set.Select(static item => item.Id)) + ".";
    }

    private static bool Contains(IReadOnlyList<string> names, string name)
    {
        foreach (var candidate in names)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

internal static class ForgeSkillPrompt
{
    private const string IndexHeader =
        """
        <skills>
        Skills are playbooks you load with the skill tool ({"name": "<name>"}). Available here:
        """;

    private const string CloseTag = "</skills>";

    public const string TodoRule =
        "This chat has a shared TODO list — your live plan for the conversation, which the user edits too.\n"
        + "A pending loose item already in that list is promoted into its own group when you take it into work, regardless of size.\n"
        + "When the user asks for a plan or new work needs at least three substantive execution steps, read the todos skill, create a concise plan once the task is understood enough to plan, and keep it current.";

    public static string BuildKindIndex(IReadOnlyList<ForgeDiscoveredSkill> skills)
    {
        if (skills.Count == 0)
        {
            return string.Empty;
        }

        var index = new StringBuilder(256);
        foreach (var skill in skills)
        {
            AppendIndexLine(index, skill);
        }

        return IndexHeader + "\n\n" + index + CloseTag;
    }

    // Shares the line rendering of ForgeSkillDiscovery.DescribeOrchestrationPrompt so root and kind indices read alike.
    private static void AppendIndexLine(StringBuilder index, ForgeDiscoveredSkill skill)
    {
        index.Append("- ").Append(skill.Name);
        if (!string.Equals(skill.Id, skill.Name, StringComparison.Ordinal))
        {
            index.Append(" [id: ").Append(skill.Id).Append(']');
        }

        if (skill.Description.Length > 0)
        {
            index.Append(" — ").Append(skill.Description);
        }

        index.Append('\n');
    }

    public static string BuildRootPrompt(ForgeSkillSnapshot? snapshot) =>
        snapshot is null ? string.Empty : ForgeSkillDiscovery.BuildOrchestrationPrompt(snapshot.RootSkills);

    public static AgentDefinition DecorateRoot(AgentDefinition definition, ForgeSkillSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var prompt = definition.Prompt;
        if (CanLoadSkills(definition))
        {
            var orchestration = BuildRootPrompt(snapshot);
            if (orchestration.Length > 0)
            {
                prompt = prompt.Length == 0 ? orchestration : prompt + "\n\n" + orchestration;
            }
        }

        if (CanUseTodos(definition))
        {
            prompt = prompt.Length == 0 ? TodoRule : prompt + "\n\n" + TodoRule;
        }

        return prompt.Length == definition.Prompt.Length ? definition : definition with { Prompt = prompt };
    }

    public static bool CanLoadSkills(AgentDefinition? definition) =>
        definition?.Permissions is not { } permissions
        || !permissions.IsDenied(ToolPermissions.PermissionAction(ForgeSkillTool.Name));

    public static bool CanUseTodos(AgentDefinition? definition) =>
        CanLoadSkills(definition)
        && (definition?.Permissions is not { } permissions
            || !permissions.IsDenied(ToolPermissions.PermissionAction(TodoListTool.Name)));

    public static bool CanReviewSteps(AgentDefinition? definition) =>
        CanUseTodos(definition)
        && (definition?.Permissions is not { } permissions
            || !permissions.IsDenied(ToolPermissions.PermissionAction(SpawnAgentTool.Name)));
}

internal sealed class ForgeSkillTool : ITool
{
    public const string Name = "skill";

    private const string SchemaJson =
        """{"type":"object","properties":{"name":{"type":"string","description":"Skill name or id from the skill index or `/` picker."}},"required":["name"],"additionalProperties":false}""";

    private const string Description =
        "Read a skill's full `SKILL.md` by name or id (from the prompt's skill index). Read before following and follow the text read, never from memory; unknown names list available skills.";

    private readonly Func<ForgeSkillSnapshot?> _snapshot;

    public ForgeSkillTool(Func<ForgeSkillSnapshot?> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string name;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ValueTask.FromResult(new ToolResult(
                    ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)),
                    IsError: true));
            }

            if (!root.TryGetProperty("name", out var element))
            {
                return ValueTask.FromResult(new ToolResult(ToolArgumentError.RequiredArgument(Name, "name"), IsError: true));
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                return ValueTask.FromResult(new ToolResult(
                    ToolArgumentError.WrongType(Name, "name", ToolArgumentError.KindOf(element.ValueKind)),
                    IsError: true));
            }

            name = element.GetString()!.Trim();
        }
        catch (JsonException exception)
        {
            return ValueTask.FromResult(new ToolResult(ToolArgumentError.NotJson(Name, exception.Message), IsError: true));
        }

        if (name.Length == 0)
        {
            return ValueTask.FromResult(new ToolResult(ToolArgumentError.RequiredArgument(Name, "name"), IsError: true));
        }

        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(name, context));
    }

    private ToolResult Read(string name, ToolContext context)
    {
        var current = _snapshot();
        if (current is null)
        {
            return new ToolResult($"No skill named '{name}' is available. This session has no skill index.", IsError: true);
        }

        if (!current.TryResolve(name, context.AgentDepth, context.AgentName, out var found, out var reason))
        {
            return new ToolResult(reason, IsError: true);
        }

        if (found.FilePath.Length == 0)
        {
            return new ToolResult($"Skill '{found.Name}' has no file to read.", IsError: true);
        }

        string text;
        try
        {
            text = File.ReadAllText(found.FilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ToolResult($"Skill '{found.Name}' could not be read: {exception.Message}", IsError: true);
        }

        var folder = Path.GetDirectoryName(found.FilePath) ?? string.Empty;
        return new ToolResult(text)
        {
            Footer = HarnessMarkers.Fact($"skill folder: {folder} — the skill's other files sit beside SKILL.md"),
        };
    }
}

internal sealed record ForgeBuiltInSkill(string Name, string Description, string Text);

/// <summary>
/// The product's embedded skills, materialized under <c>&lt;UserData&gt;/builtin-skills/&lt;version&gt;</c> at startup.
/// </summary>
internal static class ForgeBuiltInSkills
{
    private const string ResourceSuffix = ".SKILL.md";
    private const string RootFolder = "builtin-skills";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lazy<IReadOnlyList<ForgeBuiltInSkill>> Skills = new(ReadSkills);
    private static readonly Lazy<string> Version = new(() => Hash(Skills.Value));

    public static IReadOnlyList<ForgeBuiltInSkill> All => Skills.Value;

    public static string ContentVersion => Version.Value;

    public static string? Materialize(string? userDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(userDataDirectory))
        {
            return null;
        }

        try
        {
            var skills = All;
            if (skills.Count == 0)
            {
                return null;
            }

            var root = Path.Combine(userDataDirectory, RootFolder);
            var directory = Path.Combine(root, ContentVersion);
            if (!IsComplete(directory, skills))
            {
                foreach (var skill in skills)
                {
                    var folder = Path.Combine(directory, skill.Name);
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "SKILL.md"), skill.Text, Utf8NoBom);
                }
            }

            PruneVersions(root, ContentVersion);
            return directory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("skills", $"built-in skills could not be materialized under '{userDataDirectory}': {exception.Message}", exception);
            return null;
        }
    }

    private static IReadOnlyList<ForgeBuiltInSkill> ReadSkills()
    {
        var assembly = typeof(ForgeBuiltInSkills).Assembly;
        var skills = new List<ForgeBuiltInSkill>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.EndsWith(ResourceSuffix, StringComparison.Ordinal))
            {
                continue;
            }

            var withoutSuffix = resource[..^ResourceSuffix.Length];
            var separator = withoutSuffix.LastIndexOf('.');
            var folder = separator < 0 ? withoutSuffix : withoutSuffix[(separator + 1)..];
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream is null || folder.Length == 0)
            {
                continue;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd().ReplaceLineEndings("\n");
            var parsed = ForgeSkillFrontMatter.Parse(text);
            skills.Add(new ForgeBuiltInSkill(
                string.IsNullOrWhiteSpace(parsed.Name) ? folder : parsed.Name,
                parsed.Description ?? string.Empty,
                text));
        }

        skills.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Text, right.Text);
        });
        return skills;
    }

    private static bool IsComplete(string directory, IReadOnlyList<ForgeBuiltInSkill> skills)
    {
        foreach (var skill in skills)
        {
            if (!File.Exists(Path.Combine(directory, skill.Name, "SKILL.md")))
            {
                return false;
            }
        }

        return true;
    }

    private static void PruneVersions(string root, string current)
    {
        string[] versions;
        try
        {
            versions = Directory.GetDirectories(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var version in versions)
        {
            if (string.Equals(Path.GetFileName(version), current, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                Directory.Delete(version, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A version another running instance still has open is left where it is; the next start tries again.
            }
        }
    }

    private static string Hash(IReadOnlyList<ForgeBuiltInSkill> skills)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var skill in skills)
        {
            Append(hash, skill.Name);
            Append(hash, skill.Text);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 8));
    }

    private static void Append(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([(byte)'\n']);
    }
}
