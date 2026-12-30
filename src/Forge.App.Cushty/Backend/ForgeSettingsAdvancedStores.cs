using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.IO;

using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Settings persistence helpers that are shared by several sections: the home-level <c>~/.forge</c> directory,
/// the <c>automations.json</c> document, and small JSON helpers matching Forge.App's schema.
/// </summary>
internal static partial class ForgeSettingsStore
{
    public static string UserForgeDirectory
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(profile)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Forge")
                : Path.Combine(profile, ".forge");
        }
    }

    public static string? FindBuiltInSkillsDirectory(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        var root = Path.Combine(dataDirectory, "builtin-skills");
        try
        {
            if (!Directory.Exists(root))
            {
                return null;
            }

            var dirs = Directory.GetDirectories(root);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            return dirs.Length > 0 ? dirs[^1] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const int AutomationFileErrorIndex = -1;

    public static string AutomationConfigPath(string dataDirectory) => Path.Combine(dataDirectory, "automations.json");

    public static AutomationConfigLoad LoadAutomationConfig(string dataDirectory)
    {
        var path = AutomationConfigPath(dataDirectory);
        byte[]? bytes;
        try
        {
            bytes = AtomicFile.ReadAllBytesShared(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AutomationConfigLoad(new AutomationConfig(),
                [new AutomationDefinitionError(AutomationFileErrorIndex, null, "automations.json: " + ex.Message)]);
        }

        if (bytes is null || bytes.Length == 0)
        {
            return new AutomationConfigLoad(new AutomationConfig(), []);
        }

        var errors = new List<AutomationDefinitionError>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            return new AutomationConfigLoad(new AutomationConfig(),
                [Problem(
                    AutomationFileErrorIndex,
                    null,
                    "automations.settings.config.notJson",
                    "The automation file is not valid JSON: {0}",
                    ex.Message)]);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AutomationConfigLoad(new AutomationConfig(),
                    [Problem(
                        AutomationFileErrorIndex,
                        null,
                        "automations.settings.config.notObject",
                        "The automation file must hold a JSON object.")]);
            }

            var paused = false;
            if (TryGet(root, "paused", out var pausedEl))
            {
                if (pausedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    paused = pausedEl.GetBoolean();
                }
                else
                {
                    errors.Add(Problem(
                        AutomationFileErrorIndex,
                        null,
                        "automations.settings.config.pausedBool",
                        "'paused' must be true or false."));
                }
            }

            var disabledBuiltIns = ReadAutomationStrings(root, "disabledBuiltIns", errors);
            var ciOff = ReadAutomationStrings(root, "ciAutoPushOffProjects", errors);
            var definitions = new List<AutomationDefinition>();
            if (TryGet(root, "definitions", out var defs))
            {
                if (defs.ValueKind != JsonValueKind.Array)
                {
                    errors.Add(Problem(
                        AutomationFileErrorIndex,
                        null,
                        "automations.settings.config.definitionsArray",
                        "'definitions' must be an array."));
                }
                else
                {
                    ReadAutomationDefinitions(defs, definitions, errors);
                }
            }

            return new AutomationConfigLoad(
                new AutomationConfig
                {
                    Paused = paused,
                    Definitions = definitions,
                    DisabledBuiltIns = disabledBuiltIns,
                    CiAutoPushOffProjects = ciOff,
                },
                errors);
        }
    }

    private static void ReadAutomationDefinitions(
        JsonElement list,
        List<AutomationDefinition> definitions,
        List<AutomationDefinitionError> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in list.EnumerateArray())
        {
            string? id = null;
            try
            {
                if (element.ValueKind == JsonValueKind.Object &&
                    element.TryGetProperty("id", out var idEl) &&
                    idEl.ValueKind == JsonValueKind.String)
                {
                    id = idEl.GetString();
                }

                var definition = ParseAutomationDefinition(element);
                if (BuiltInAutomations.IsBuiltIn(definition.Id))
                {
                    throw Bad(
                        "automations.settings.config.reservedId",
                        "The id '{0}' is reserved for built-in automations.",
                        definition.Id);
                }

                if (!seen.Add(definition.Id))
                {
                    throw Bad(
                        "automations.settings.config.duplicateId",
                        "The id '{0}' is used by an earlier definition.",
                        definition.Id);
                }

                definitions.Add(definition);
            }
            catch (AutomationConfigProblem problem)
            {
                errors.Add(Problem(index, id, problem.Key, problem.English, problem.Args));
            }
            catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException)
            {
                errors.Add(Problem(
                    index,
                    id,
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    ex.Message));
            }

            index++;
        }
    }

    private static AutomationDefinitionError Problem(
        int index,
        string? id,
        string key,
        string english,
        params string[] args) =>
        new(index, id, string.Format(CultureInfo.InvariantCulture, english, args))
        {
            MessageKey = key,
            MessageArgs = args,
        };

    private static AutomationConfigProblem Bad(string key, string english, params string[] args) =>
        new(key, english, args);

    private sealed class AutomationConfigProblem(string key, string english, string[] args)
        : FormatException(string.Format(CultureInfo.InvariantCulture, english, args))
    {
        public string Key { get; } = key;

        public string English { get; } = english;

        public string[] Args { get; } = args;
    }

    private static bool TryGet(JsonElement root, string name, out JsonElement value) =>
        root.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    private static List<string> ReadAutomationStrings(JsonElement root, string name, List<AutomationDefinitionError> errors)
    {
        var result = new List<string>();
        if (!TryGet(root, name, out var element))
        {
            return result;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            errors.Add(Problem(
                AutomationFileErrorIndex,
                null,
                "automations.settings.config.stringsArray",
                "'{0}' must be an array of strings.",
                name));
            return result;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                result.Add(text);
            }
            else
            {
                errors.Add(Problem(
                    AutomationFileErrorIndex,
                    null,
                    "automations.settings.config.stringsNonEmpty",
                    "'{0}' must hold only non-empty strings.",
                    name));
            }
        }

        return result;
    }

    private static AutomationDefinition ParseAutomationDefinition(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            throw Bad("automations.settings.config.nullDefinition", "The definition is null.");
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Bad(
                "automations.settings.config.invalidElement",
                "The definition is malformed: {0}",
                $"The definition must be a JSON object (got {element.ValueKind}).");
        }

        var id = ReadAutomationString(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw Bad("automations.settings.config.noId", "The definition has no id.");
        }

        var name = ReadAutomationString(element, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw Bad("automations.settings.config.noName", "The definition has no name.");
        }

        var triggers = new List<AutomationTrigger>();
        if (element.TryGetProperty("triggers", out var triggersEl) && triggersEl.ValueKind != JsonValueKind.Null)
        {
            if (triggersEl.ValueKind != JsonValueKind.Array)
            {
                throw Bad(
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    "'triggers' must be an array.");
            }

            foreach (var triggerEl in triggersEl.EnumerateArray())
            {
                triggers.Add(ParseAutomationTrigger(triggerEl));
            }
        }

        ModelSettings? model = null;
        if (TryGet(element, "model", out var modelEl))
        {
            if (modelEl.ValueKind != JsonValueKind.Object)
            {
                throw Bad(
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    "'model' must be an object.");
            }

            var modelId = ReadAutomationString(modelEl, "model");
            if (string.IsNullOrWhiteSpace(modelId))
            {
                throw Bad("automations.settings.config.noModelName", "The model has no name.");
            }

            var thinking = ParseThinking(modelEl);
            int? maxOut = null;
            if (TryGet(modelEl, "maxOutputTokens", out var maxEl))
            {
                if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetInt32(out var maxVal))
                {
                    throw Bad(
                        "automations.settings.config.invalidElement",
                        "The definition is malformed: {0}",
                        "'maxOutputTokens' must be an integer.");
                }

                maxOut = maxVal;
            }

            model = new ModelSettings(modelId, thinking, maxOut, ReadAutomationString(modelEl, "providerId"));
        }

        var action = ParseEnum(element, "action", AutomationAction.Prompt);
        var placement = ParseEnum(element, "placement", AutomationPlacement.Scratch);
        return new AutomationDefinition(id, name)
        {
            Enabled = ReadAutomationBool(element, "enabled", true),
            Triggers = triggers,
            Action = action,
            Prompt = ReadAutomationString(element, "prompt") ?? string.Empty,
            Placement = placement,
            ProjectId = ReadAutomationString(element, "projectId"),
            TargetSessionId = ReadAutomationString(element, "targetSessionId"),
            ReadOnlyTools = ReadAutomationBool(element, "readOnlyTools", false),
            Model = model,
            CatchUp = ReadAutomationBool(element, "catchUp", false),
        };
    }

    private static AutomationTrigger ParseAutomationTrigger(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            throw Bad("automations.settings.config.nullTrigger", "A trigger is null.");
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Bad(
                "automations.settings.config.invalidElement",
                "The definition is malformed: {0}",
                $"A trigger must be a JSON object (got {element.ValueKind}).");
        }

        var kind = ParseEnum(element, "kind", AutomationTriggerKind.Hourly);
        var times = new List<AutomationTime>();
        if (TryGet(element, "times", out var timesEl))
        {
            if (timesEl.ValueKind != JsonValueKind.Array)
            {
                throw Bad(
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    "'times' must be an array.");
            }

            foreach (var timeEl in timesEl.EnumerateArray())
            {
                if (timeEl.ValueKind != JsonValueKind.Object ||
                    !timeEl.TryGetProperty("hour", out var hourEl) || hourEl.ValueKind != JsonValueKind.Number ||
                    !hourEl.TryGetInt32(out var hour) || hour is < 0 or > 23 ||
                    !timeEl.TryGetProperty("minute", out var minEl) || minEl.ValueKind != JsonValueKind.Number ||
                    !minEl.TryGetInt32(out var minuteValue) || minuteValue is < 0 or > 59)
                {
                    throw Bad(
                        "automations.settings.config.badTime",
                        "A time of day must be hour 0-23 and minute 0-59.");
                }

                times.Add(new AutomationTime(hour, minuteValue));
            }
        }

        var days = new List<DayOfWeek>();
        if (TryGet(element, "days", out var daysEl))
        {
            if (daysEl.ValueKind != JsonValueKind.Array)
            {
                throw Bad(
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    "'days' must be an array.");
            }

            foreach (var dayEl in daysEl.EnumerateArray())
            {
                if (dayEl.ValueKind == JsonValueKind.String &&
                    Enum.TryParse<DayOfWeek>(dayEl.GetString(), ignoreCase: true, out var day) &&
                    Enum.IsDefined(day))
                {
                    days.Add(day);
                }
                else if (dayEl.ValueKind == JsonValueKind.Number &&
                         dayEl.TryGetInt32(out var dayNumber) &&
                         Enum.IsDefined(typeof(DayOfWeek), dayNumber))
                {
                    days.Add((DayOfWeek)dayNumber);
                }
                else
                {
                    throw Bad("automations.settings.config.badWeekday", "A weekday is out of range.");
                }
            }
        }

        var interval = ReadAutomationInt(element, "intervalHours", 1);
        var minute = ReadAutomationInt(element, "minute", 0);
        var cron = ReadAutomationString(element, "cron");

        switch (kind)
        {
            case AutomationTriggerKind.Hourly when interval is < 1 or > 12 || minute is < 0 or > 59:
                throw Bad(
                    "automations.settings.config.badHourly",
                    "An hourly trigger needs an interval of 1-12 hours and a minute of 0-59.");
            case AutomationTriggerKind.Daily when times.Count == 0:
                throw Bad("automations.settings.config.dailyNeedsTime", "A daily trigger needs at least one time.");
            case AutomationTriggerKind.Weekly when times.Count == 0 || days.Count == 0:
                throw Bad(
                    "automations.settings.config.weeklyNeedsDayTime",
                    "A weekly trigger needs at least one day and one time.");
            case AutomationTriggerKind.Cron when string.IsNullOrWhiteSpace(cron):
                throw Bad("automations.settings.config.cronNeedsExpression", "A cron trigger needs an expression.");
        }

        return new AutomationTrigger(kind)
        {
            IntervalHours = interval,
            Minute = minute,
            Times = times,
            Days = days,
            Cron = cron,
        };
    }

    private static string? ReadAutomationString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        throw Bad(
            "automations.settings.config.invalidElement",
            "The definition is malformed: {0}",
            $"'{name}' must be a string.");
    }

    private static bool ReadAutomationBool(JsonElement obj, string name, bool fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad(
                "automations.settings.config.invalidElement",
                "The definition is malformed: {0}",
                $"'{name}' must be true or false."),
        };
    }

    private static int ReadAutomationInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value))
        {
            return value;
        }

        throw Bad(
            "automations.settings.config.invalidElement",
            "The definition is malformed: {0}",
            $"'{name}' must be an integer.");
    }

    private static TEnum ParseEnum<TEnum>(JsonElement obj, string name, TEnum fallback)
        where TEnum : struct, Enum
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.String &&
            Enum.TryParse<TEnum>(el.GetString(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            return parsed;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var number))
        {
            var candidate = (TEnum)Enum.ToObject(typeof(TEnum), number);
            if (Enum.IsDefined(candidate))
            {
                return candidate;
            }
        }

        throw Bad(
            "automations.settings.config.invalidElement",
            "The definition is malformed: {0}",
            $"'{name}' is not a valid {typeof(TEnum).Name}.");
    }

    private static ThinkingEffort ParseThinking(JsonElement modelEl)
    {
        if (!modelEl.TryGetProperty("thinking", out var el))
        {
            return ThinkingEffort.Off;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var text = (el.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            return text switch
            {
                "off" => ThinkingEffort.Off,
                "minimal" => ThinkingEffort.Minimal,
                "low" => ThinkingEffort.Low,
                "medium" => ThinkingEffort.Medium,
                "high" => ThinkingEffort.High,
                "xhigh" => ThinkingEffort.XHigh,
                "max" => ThinkingEffort.Max,
                _ => throw Bad(
                    "automations.settings.config.invalidElement",
                    "The definition is malformed: {0}",
                    "'thinking' is not a valid ThinkingEffort."),
            };
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var number) &&
            Enum.IsDefined(typeof(ThinkingEffort), number))
        {
            return (ThinkingEffort)number;
        }

        throw Bad(
            "automations.settings.config.invalidElement",
            "The definition is malformed: {0}",
            "'thinking' is not a valid ThinkingEffort.");
    }

    private static void ValidateAutomationConfig(AutomationConfig config)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in config.Definitions)
        {
            if (string.IsNullOrWhiteSpace(definition.Id) || BuiltInAutomations.IsBuiltIn(definition.Id))
            {
                throw new ArgumentException(
                    $"'{definition.Id}' is not a valid id for a user-defined automation.",
                    nameof(config));
            }

            if (!seen.Add(definition.Id))
            {
                throw new ArgumentException($"Duplicate automation id '{definition.Id}'.", nameof(config));
            }
        }
    }

    public static (bool Ok, string Message) SaveAutomationConfig(string dataDirectory, AutomationConfig config)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return (false, Loc.Instance["backend.settings.dataDirRequired"]);
        }

        try
        {
            ValidateAutomationConfig(config);
            var path = AutomationConfigPath(dataDirectory);
            lock (SettingsIoLock)
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var root = new JsonObject
                {
                    ["paused"] = config.Paused,
                    ["disabledBuiltIns"] = ToAutomationArray(config.DisabledBuiltIns),
                    ["ciAutoPushOffProjects"] = ToAutomationArray(config.CiAutoPushOffProjects),
                };
                var defs = new JsonArray();
                foreach (var definition in config.Definitions)
                {
                    defs.Add((JsonNode)AutomationDefinitionToNode(definition));
                }

                root["definitions"] = defs;
                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    root.WriteTo(writer);
                }

                var bytes = ms.ToArray();
                AtomicFile.WriteAllBytes(path, bytes);
                var readBack = AtomicFile.ReadAllBytesShared(path);
                if (readBack is null || !readBack.AsSpan().SequenceEqual(bytes))
                {
                    throw new IOException($"The automation file '{path}' does not hold what was just written.");
                }
            }

            return (true, Loc.Instance["backend.settings.automationSaved"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return (false, Loc.Instance.Format("backend.settings.saveAutomationFailed", ex.Message));
        }
    }

    private static JsonArray ToAutomationArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var value in values)
        {
            arr.Add((JsonNode)value);
        }

        return arr;
    }

    public static string CurrentAppVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(ForgeSettingsStore).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public static async Task<DateTimeOffset?> LoadLastUpdateCheckAsync(string dataDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        try
        {
            using var store = new SqliteUiStateStore(dataDirectory);
            var entry = await store.GetAsync("updates.lastCheck", ct).ConfigureAwait(false);
            if (entry is null)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(entry.Json);
            if (doc.RootElement.TryGetProperty("checkedAt", out var checkedEl) &&
                checkedEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(checkedEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
            {
                return at;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }

        return null;
    }

    private static JsonObject AutomationDefinitionToNode(AutomationDefinition definition)
    {
        var node = new JsonObject
        {
            ["id"] = definition.Id,
            ["name"] = definition.Name,
            ["enabled"] = definition.Enabled,
            ["action"] = definition.Action.ToString(),
            ["prompt"] = definition.Prompt,
            ["placement"] = definition.Placement.ToString(),
            ["readOnlyTools"] = definition.ReadOnlyTools,
            ["catchUp"] = definition.CatchUp,
        };

        var triggers = new JsonArray();
        foreach (var trigger in definition.Triggers)
        {
            var triggerNode = new JsonObject
            {
                ["kind"] = trigger.Kind.ToString(),
                ["intervalHours"] = trigger.IntervalHours,
                ["minute"] = trigger.Minute,
            };
            var times = new JsonArray();
            foreach (var time in trigger.Times)
            {
                times.Add((JsonNode)new JsonObject { ["hour"] = time.Hour, ["minute"] = time.Minute });
            }

            triggerNode["times"] = times;
            var days = new JsonArray();
            foreach (var day in trigger.Days)
            {
                days.Add((JsonNode)day.ToString());
            }

            triggerNode["days"] = days;
            if (!string.IsNullOrWhiteSpace(trigger.Cron))
            {
                triggerNode["cron"] = trigger.Cron;
            }

            triggers.Add((JsonNode)triggerNode);
        }

        node["triggers"] = triggers;
        if (!string.IsNullOrWhiteSpace(definition.ProjectId))
        {
            node["projectId"] = definition.ProjectId;
        }

        if (!string.IsNullOrWhiteSpace(definition.TargetSessionId))
        {
            node["targetSessionId"] = definition.TargetSessionId;
        }

        if (definition.Model is { } model)
        {
            var modelNode = new JsonObject
            {
                ["model"] = model.Model,
                ["thinking"] = model.Thinking.ToString(),
            };
            if (model.MaxOutputTokens is { } maxOut)
            {
                modelNode["maxOutputTokens"] = maxOut;
            }

            if (!string.IsNullOrWhiteSpace(model.ProviderId))
            {
                modelNode["providerId"] = model.ProviderId;
            }

            node["model"] = modelNode;
        }

        return node;
    }
}
