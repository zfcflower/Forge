using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Backend;

// ─── Orchestration ─────────

internal enum ForgeOrchestrationMode
{
    Auto,
    Direct,
    Workflow,
}

internal readonly record struct ForgeOrchestrationChoice(
    ForgeOrchestrationMode Mode = ForgeOrchestrationMode.Auto,
    string Skill = "")
{
    public static ForgeOrchestrationChoice Auto => default;
    public static ForgeOrchestrationChoice Direct => new(ForgeOrchestrationMode.Direct);
    public static ForgeOrchestrationChoice ForWorkflow(string skill) => new(ForgeOrchestrationMode.Workflow, skill);
}

internal static class ForgeOrchestrationDirective
{
    public const string RouterSkillName = "choosing-a-workflow";
    private const string Open = "<orchestration>";
    private const string Close = "</orchestration>";

    public static string Apply(ForgeOrchestrationChoice choice, string text) =>
        choice.Mode switch
        {
            ForgeOrchestrationMode.Direct =>
                Open + "For this message only: skip choosing-a-workflow and all workflow skills; handle the request directly." + Close + "\n\n" + text,
            ForgeOrchestrationMode.Workflow when choice.Skill.Length > 0 =>
                Open + "For this message only: skip choosing-a-workflow, load the \"" + choice.Skill + "\" skill with the skill tool, and follow it." + Close + "\n\n" + text,
            _ => text,
        };

    public static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith(Open, StringComparison.Ordinal))
        {
            return text;
        }

        var end = text.IndexOf(Close, StringComparison.Ordinal);
        if (end < 0)
        {
            return text;
        }

        return text[(end + Close.Length)..].TrimStart('\n', '\r');
    }
}

internal sealed record ForgeDiscoveredSkill(
    string Id,
    string Name,
    string Description,
    string FilePath,
    string ScopeLabel,
    bool IsBuiltIn,
    bool IsWorkflow,
    IReadOnlyList<string>? AllowedTools = null);

internal sealed record ForgeOrchestrationSkillLine(ForgeDiscoveredSkill Skill, string IndexText);

internal sealed record ForgeOrchestrationBreakdown(
    string Text,
    string Lead,
    string Tail,
    IReadOnlyList<ForgeOrchestrationSkillLine> Lines);

internal static class ForgeSkillDiscovery
{
    private const string SkillFileName = "SKILL.md";

    private const string IndexHeader =
        """
        <skills>
        Skills are playbooks you load with the skill tool ({"name": "<name>"}). Available here:
        """;

    private const string RoutingTail =
        """
        </skills>

        <workflow-routing>
        - If the user message opens with `<orchestration>`, follow that per-message directive instead of routing.
        - If resuming work already inside an active workflow, continue that workflow without re-routing.
        - For pure questions, read-only lookups, explanations, or greetings where nothing user-visible changes, answer directly without loading `choosing-a-workflow`.
        - Otherwise, for each new task that may change code, tests, specs, or PRs, load the `choosing-a-workflow` skill before any other tool call and follow its route.
        - Load the `todos` skill before creating, updating, or completing plan steps.
        </workflow-routing>
        """;

    public static IReadOnlyList<ForgeDiscoveredSkill> Discover(string? userDataDir, string? workspaceDir) =>
        Discover(userDataDir, workspaceDir, imports: null, disabled: null);

    public static IReadOnlyList<ForgeDiscoveredSkill> Discover(
        string? userDataDir,
        string? workspaceDir,
        IReadOnlyList<string>? imports,
        IReadOnlySet<string>? disabled)
    {
        var roots = new List<(string Path, string Scope, bool IsSkillFolder, bool IsBuiltIn)>(8);
        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            roots.Add((Path.Combine(workspaceDir, ".forge", "skills"), Loc.Instance["settings.path.workspace"], false, false));
        }

        if (imports is { Count: > 0 })
        {
            for (var i = 0; i < imports.Count; i++)
            {
                var entry = imports[i]?.Trim() ?? string.Empty;
                if (entry.Length == 0)
                {
                    continue;
                }

                string? full;
                try
                {
                    full = Path.IsPathRooted(entry)
                        ? Path.GetFullPath(entry)
                        : string.IsNullOrWhiteSpace(workspaceDir) ? null : Path.GetFullPath(Path.Combine(workspaceDir, entry));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    full = null;
                }

                if (full is not null && File.Exists(Path.Combine(full, SkillFileName)))
                {
                    roots.Add((full, Loc.Instance["backend.composer.imported"], true, false));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(userDataDir))
        {
            roots.Add((Path.Combine(userDataDir, "skills"), Loc.Instance["backend.composer.user"], false, false));
            var builtInRoot = Path.Combine(userDataDir, "builtin-skills");
            if (Directory.Exists(builtInRoot))
            {
                string[] versions;
                try
                {
                    versions = Directory.GetDirectories(builtInRoot);
                    Array.Sort(versions, StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("composer", "skill builtin roots could not be listed: " + ex.Message, ex);
                    versions = [];
                }

                if (versions.Length > 0)
                {
                    roots.Add((versions[^1], Loc.Instance["automations.settings.list.builtIn"], false, true));
                }
            }
        }

        var appSkills = Path.Combine(AppContext.BaseDirectory, "skills");
        if (Directory.Exists(appSkills))
        {
            roots.Add((appSkills, Loc.Instance["automations.settings.list.builtIn"], false, true));
        }

        var found = new List<ForgeDiscoveredSkill>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var r = 0; r < roots.Count; r++)
        {
            var (rootPath, scope, isSkillFolder, isBuiltIn) = roots[r];
            string[] dirs;
            try
            {
                if (isSkillFolder)
                {
                    dirs = [rootPath];
                }
                else
                {
                    if (!Directory.Exists(rootPath))
                    {
                        continue;
                    }

                    dirs = Directory.GetDirectories(rootPath);
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("composer", $"skill root '{rootPath}' could not be listed: {ex.Message}", ex);
                continue;
            }

            for (var d = 0; d < dirs.Length; d++)
            {
                var folder = dirs[d];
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("composer", $"skill '{file}' could not be read: {ex.Message}", ex);
                    continue;
                }

                var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                {
                    continue;
                }

                var (name, description, isWorkflow, allowedTools) = ParseFrontMatter(text);
                var resolvedName = string.IsNullOrWhiteSpace(name) ? id : name;
                if (disabled is not null && (disabled.Contains(resolvedName) || disabled.Contains(id)))
                {
                    continue;
                }

                found.Add(new ForgeDiscoveredSkill(
                    Id: id,
                    Name: resolvedName,
                    Description: description ?? string.Empty,
                    FilePath: file,
                    ScopeLabel: scope,
                    IsBuiltIn: isBuiltIn,
                    IsWorkflow: isWorkflow,
                    AllowedTools: allowedTools));
            }
        }

        return found;
    }

    public static string BuildOrchestrationPrompt(IReadOnlyList<ForgeDiscoveredSkill> skills) =>
        DescribeOrchestrationPrompt(skills).Text;

    /// <summary>
    /// The block together with the pieces it was composed from, matching the orchestration description rules: the fixed
    /// lead (<c>&lt;skills&gt;</c> header), the routing tail, and one line per skill. The resource window sizes and links
    /// them one by one, so the row it heads and its breakdown are the same text split up, never two renderings that drift.
    /// </summary>
    public static ForgeOrchestrationBreakdown DescribeOrchestrationPrompt(IReadOnlyList<ForgeDiscoveredSkill> skills)
    {
        if (skills.Count == 0)
        {
            return new ForgeOrchestrationBreakdown(string.Empty, string.Empty, string.Empty, []);
        }

        var hasRouter = false;
        var index = new StringBuilder(256);
        var lines = new List<ForgeOrchestrationSkillLine>(skills.Count);
        for (var i = 0; i < skills.Count; i++)
        {
            var s = skills[i];
            if (string.Equals(s.Name, ForgeOrchestrationDirective.RouterSkillName, StringComparison.OrdinalIgnoreCase))
            {
                hasRouter = true;
            }

            var line = new StringBuilder(40 + s.Name.Length + s.Description.Length);
            line.Append("- ").Append(s.Name);
            if (!string.Equals(s.Id, s.Name, StringComparison.Ordinal))
            {
                line.Append(" [id: ").Append(s.Id).Append(']');
            }

            if (s.Description.Length > 0)
            {
                line.Append(" — ").Append(s.Description);
            }

            line.Append('\n');
            var text = line.ToString();
            index.Append(text);
            lines.Add(new ForgeOrchestrationSkillLine(s, text));
        }

        if (!hasRouter)
        {
            return new ForgeOrchestrationBreakdown(string.Empty, string.Empty, string.Empty, []);
        }

        var lead = IndexHeader + "\n\n";
        return new ForgeOrchestrationBreakdown(lead + index + RoutingTail, lead, RoutingTail, lines);
    }

    private static (string? Name, string? Description, bool IsWorkflow, IReadOnlyList<string>? AllowedTools) ParseFrontMatter(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null, false, null);
        }

        var span = text.AsSpan().TrimStart('\uFEFF');
        if (!span.StartsWith("---", StringComparison.Ordinal))
        {
            return (null, null, false, null);
        }

        var lineEnd = span.IndexOf('\n');
        if (lineEnd < 0)
        {
            return (null, null, false, null);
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

        return (name, description, isWorkflow, allowedTools);
    }
}

// ─── Composer Preferences ───

internal static class ForgeComposerPreferences
{
    private const string FileName = "composer.json";
    internal static readonly Lock SaveGate = new();

    public static HashSet<string> LoadPinnedModels(string? userDataDir)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(userDataDir))
        {
            return result;
        }

        var path = Path.Combine(userDataDir, FileName);
        if (!File.Exists(path))
        {
            return result;
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("pinnedModels", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var val = el.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            result.Add(val);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("composer", "composer preferences could not be loaded: " + ex.Message, ex);
        }

        return result;
    }

    public static void SavePinnedModels(string? userDataDir, IReadOnlyCollection<string> pinnedModels)
    {
        if (string.IsNullOrWhiteSpace(userDataDir))
        {
            return;
        }

        var directory = userDataDir;
        var path = Path.Combine(userDataDir, FileName);
        var snapshot = new string[pinnedModels.Count];
        var count = 0;
        foreach (var modelKey in pinnedModels)
        {
            if (!string.IsNullOrWhiteSpace(modelKey))
            {
                snapshot[count++] = modelKey;
            }
        }

        if (count != snapshot.Length)
        {
            Array.Resize(ref snapshot, count);
        }

        _ = Task.Run(() =>
        {
            try
            {
                lock (SaveGate)
                {
                    Directory.CreateDirectory(directory);
                    Dictionary<string, JsonElement>? existing = null;
                    if (File.Exists(path))
                    {
                        try
                        {
                            var bytes = File.ReadAllBytes(path);
                            using var doc = JsonDocument.Parse(bytes);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            {
                                existing = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                                foreach (var prop in doc.RootElement.EnumerateObject())
                                {
                                    if (!string.Equals(prop.Name, "pinnedModels", StringComparison.Ordinal))
                                    {
                                        existing[prop.Name] = prop.Value.Clone();
                                    }
                                }
                            }
                        }
                        catch (Exception ex) when (ex is IOException or JsonException)
                        {
                            ForgeLog.Warn("composer", "existing composer.json could not be read: " + ex.Message, ex);
                        }
                    }

                    var tmp = path + ".tmp";
                    using (var fs = File.Create(tmp))
                    using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
                    {
                        writer.WriteStartObject();
                        if (existing is not null)
                        {
                            foreach (var kv in existing)
                            {
                                writer.WritePropertyName(kv.Key);
                                kv.Value.WriteTo(writer);
                            }
                        }

                        writer.WritePropertyName("pinnedModels");
                        writer.WriteStartArray();
                        for (var i = 0; i < snapshot.Length; i++)
                        {
                            writer.WriteStringValue(snapshot[i]);
                        }

                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }

                    File.Move(tmp, path, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("composer", "composer preferences could not be saved: " + ex.Message, ex);
            }
        });
    }
}

// ─── Usage & Context Formatting (1:1 SessionInstrumentsViewModel.cs) ────────

public enum ForgeContextLevel
{
    Normal,
    Warning,
    Over,
}

internal static class ForgeUsageFormatter
{
    public const int WarningMarginPercent = 10;

    public static string Scale(long count)
    {
        if (count >= 1_000_000L)
        {
            return (count / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        }

        if (count >= 1_000L)
        {
            return (count / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }

        return count.ToString("0", CultureInfo.InvariantCulture);
    }

    public static string Price(double dollars)
    {
        if (dollars >= 10.0)
        {
            return "$" + dollars.ToString("0.0", CultureInfo.InvariantCulture);
        }

        if (dollars >= 1.0)
        {
            return "$" + dollars.ToString("0.00", CultureInfo.InvariantCulture);
        }

        if (dollars >= 0.01)
        {
            return "$" + dollars.ToString("0.000", CultureInfo.InvariantCulture);
        }

        return "$" + dollars.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    private const long MinuteRoundsUpTicks = 599_500_000;

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return "—";
        }

        var ticks = elapsed.Ticks;
        if (ticks < TimeSpan.TicksPerSecond)
        {
            var milliseconds = (long)Math.Round(ticks / (double)TimeSpan.TicksPerMillisecond);
            if (milliseconds < 1000)
            {
                return Loc.Instance.Format("format.elapsed.milliseconds", milliseconds.ToString(CultureInfo.InvariantCulture));
            }

            ticks = TimeSpan.TicksPerSecond;
        }

        if (ticks < MinuteRoundsUpTicks)
        {
            return Loc.Instance.Format("format.elapsed.seconds", (ticks / (double)TimeSpan.TicksPerSecond).ToString("0.0", CultureInfo.InvariantCulture));
        }

        if (ticks < TimeSpan.TicksPerHour)
        {
            var roundedUp = ticks < TimeSpan.TicksPerMinute;
            var mins = roundedUp ? 1 : ticks / TimeSpan.TicksPerMinute;
            var secs = roundedUp ? 0 : (ticks % TimeSpan.TicksPerMinute) / TimeSpan.TicksPerSecond;
            return Loc.Instance.Format("format.elapsed.minutesSeconds", mins.ToString(CultureInfo.InvariantCulture), secs.ToString("00", CultureInfo.InvariantCulture));
        }

        if (ticks < TimeSpan.TicksPerDay)
        {
            var hrs = ticks / TimeSpan.TicksPerHour;
            var mins = (ticks % TimeSpan.TicksPerHour) / TimeSpan.TicksPerMinute;
            return Loc.Instance.Format("format.elapsed.hoursMinutes", hrs.ToString(CultureInfo.InvariantCulture), mins.ToString("00", CultureInfo.InvariantCulture));
        }

        var days = ticks / TimeSpan.TicksPerDay;
        var hours = (ticks % TimeSpan.TicksPerDay) / TimeSpan.TicksPerHour;
        return Loc.Instance.Format("format.elapsed.daysHours", days.ToString(CultureInfo.InvariantCulture), hours.ToString("00", CultureInfo.InvariantCulture));
    }

    public static string FormatRelativeTime(DateTimeOffset at)
    {
        if (at == default)
        {
            return string.Empty;
        }

        var local = at.ToLocalTime();
        var now = DateTimeOffset.Now;
        var diff = now - local;

        if (diff.TotalSeconds < 60)
        {
            return Loc.Instance["changes.picker.ago.now"];
        }

        if (diff.TotalMinutes < 60)
        {
            return Loc.Instance.Format("session.history.minutesAgo", ((int)diff.TotalMinutes).ToString(CultureInfo.InvariantCulture));
        }

        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        if (local.Date == now.Date.AddDays(-1))
        {
            return Loc.Instance.Format("session.history.yesterday", local.ToString("HH:mm", CultureInfo.InvariantCulture));
        }

        if (local.Year == now.Year)
        {
            return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static ForgeContextLevel LevelOf(int contextTokens, int? usableTokens, int? triggerTokens)
    {
        if (usableTokens is not > 0 || triggerTokens is not > 0)
        {
            return ForgeContextLevel.Normal;
        }

        if (contextTokens >= triggerTokens.Value)
        {
            return ForgeContextLevel.Over;
        }

        return (long)contextTokens * 100 >= (long)triggerTokens.Value * 100 - (long)usableTokens.Value * WarningMarginPercent
            ? ForgeContextLevel.Warning
            : ForgeContextLevel.Normal;
    }

    public static string FormatUsageChip(TokenUsage usage)
    {
        var hit = (SessionUsageMath.CacheHitRatio(usage) * 100.0).ToString("0.0", CultureInfo.InvariantCulture);
        return $"↑{Scale(usage.InputTokens)} ↓{Scale(usage.OutputTokens)} · RC {hit}%";
    }

    public static string FormatThinkingLabel(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Off => Loc.Instance["session.composer.effort.off"],
        ThinkingEffort.Minimal => Loc.Instance["session.composer.effort.minimal"],
        ThinkingEffort.Low => Loc.Instance["session.composer.effort.low"],
        ThinkingEffort.Medium => Loc.Instance["session.composer.effort.medium"],
        ThinkingEffort.High => Loc.Instance["session.composer.effort.high"],
        ThinkingEffort.XHigh => Loc.Instance["session.composer.effort.xhigh"],
        ThinkingEffort.Max => Loc.Instance["session.composer.effort.max"],
        _ => Loc.Instance["session.composer.effort.medium"],
    };

    public static ThinkingEffort ClampThinkingEffort(ThinkingEffort desired, IReadOnlyList<ThinkingEffort> allowed)
    {
        if (allowed.Count == 0)
        {
            return ThinkingEffort.Off;
        }

        for (var i = 0; i < allowed.Count; i++)
        {
            if (allowed[i] == desired)
            {
                return desired;
            }
        }

        var best = allowed[0];
        var bestDist = Math.Abs((int)allowed[0] - (int)desired);
        for (var i = 1; i < allowed.Count; i++)
        {
            var dist = Math.Abs((int)allowed[i] - (int)desired);
            if (dist < bestDist)
            {
                best = allowed[i];
                bestDist = dist;
            }
        }

        return best;
    }
}

// ─── Resource Inspector Models ────────────

internal sealed record ForgeMcpServerRow(
    string Name,
    string StatusText,
    bool IsFailed,
    bool IsRunning,
    bool CanToggle,
    string ToggleText,
    string ToggleTooltip,
    bool CanSignIn,
    string SignInText,
    int ToolCount,
    int Chars,
    int Tokens)
{
    private string? _rowElementId;
    private string? _actionsElementId;

    public string RowElementId => _rowElementId ??= "resource_mcp_row_" + Name;

    public string ActionsElementId => _actionsElementId ??= "resource_mcp_actions_" + Name;
}

internal sealed record ForgeToolItemRow(
    string Name,
    int Calls,
    int Chars,
    int Tokens,
    bool InScripts)
{
    private string? _rowElementId;

    public string RowElementId => _rowElementId ??= "resource_tool_item_" + Name;
}

internal sealed record ForgeToolCategoryRow(
    string Key,
    string Name,
    int Calls,
    int Chars,
    int Tokens,
    IReadOnlyList<ForgeToolItemRow> Tools)
{
    private string? _rowElementId;

    public string RowElementId => _rowElementId ??= "resource_tool_category_" + Key;
}

internal sealed record ForgePromptPartRow(
    string Name,
    string? FilePath,
    string FileText,
    string FileTooltip,
    bool IsFramework,
    bool IsLink,
    int Chars,
    int Tokens)
{
    private string? _rowElementId;

    public string RowElementId => _rowElementId ??= "resource_prompt_part_" + Name;
}

internal sealed record ForgePromptLayerRow(
    string Key,
    string SourceName,
    string FileText,
    string? FullPath,
    string FileTooltip,
    bool IsLink,
    int Chars,
    int Tokens,
    IReadOnlyList<ForgePromptPartRow> Parts)
{
    private string? _rowElementId;

    public string RowElementId => _rowElementId ??= "resource_prompt_layer_" + Key;
}

internal sealed record ForgeRegisteredTool(string Group, string Name, int Chars, int Tokens, bool InScripts);

internal sealed record ForgeResourceInspectorSnapshot(
    IReadOnlyList<ForgeMcpServerRow> McpServers,
    IReadOnlyList<ForgeToolCategoryRow> ToolCategories,
    int TotalTools,
    int TotalToolCalls,
    int TotalToolChars,
    int TotalToolTokens,
    IReadOnlyList<ForgePromptLayerRow> PromptLayers,
    int TotalPromptChars,
    int TotalPromptTokens,
    bool PromptsStale,
    bool HasMcpFailure,
    bool HasHost);

internal static class ForgeResourceSnapshotBuilder
{
    private static readonly ApproximateTokenCounter TokenCounter = new();

    public static ForgeResourceInspectorSnapshot Build(
        string? userDataDir,
        string? workspaceDir,
        IReadOnlyDictionary<string, int> toolCallCounts,
        IReadOnlyList<ForgeDiscoveredSkill> skills,
        IReadOnlyList<ForgeRegisteredTool> registeredTools,
        bool promptsStale,
        bool hasHost,
        AgentLayerFiles? layerFiles,
        string? systemFilePath,
        IReadOnlyList<ForgeMcpServerRow> mcpServers,
        bool hasMcpFailure,
        string? roleText,
        string? roleLabel,
        string? chatRenderingText,
        PromptProfile profile)
    {
        if (!hasHost)
        {
            // Usage returns ResourceUsage.Empty until the first turn builds the host; MCP rows still come
            // from the app-wide manager so an enabled server that failed can be reconnected before any turn.
            return new ForgeResourceInspectorSnapshot(
                mcpServers,
                [],
                0,
                0,
                0,
                0,
                [],
                0,
                0,
                promptsStale,
                hasMcpFailure,
                false);
        }

        // Tool definitions grouped by their ToolCatalog group (1:1 ResourceUsageBuilder.Tools).
        var byGroup = new Dictionary<string, List<ForgeToolItemRow>>(StringComparer.Ordinal);
        for (var i = 0; i < registeredTools.Count; i++)
        {
            var reg = registeredTools[i];
            if (string.IsNullOrEmpty(reg.Group))
            {
                continue;
            }

            if (!byGroup.TryGetValue(reg.Group, out var list))
            {
                list = [];
                byGroup[reg.Group] = list;
            }

            var calls = toolCallCounts.TryGetValue(reg.Name, out var c) ? c : 0;
            list.Add(new ForgeToolItemRow(reg.Name, calls, reg.Chars, reg.Tokens, reg.InScripts));
        }

        var groupKeys = new List<string>(byGroup.Keys);
        groupKeys.Sort(StringComparer.Ordinal);
        var toolCategories = new List<ForgeToolCategoryRow>(groupKeys.Count);
        var totalTools = 0;
        var totalCalls = 0;
        var totalToolChars = 0;
        var totalToolTokens = 0;
        for (var g = 0; g < groupKeys.Count; g++)
        {
            var key = groupKeys[g];
            var entries = byGroup[key];
            entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            var catCalls = 0;
            var catChars = 0;
            var catTokens = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                catCalls += entries[i].Calls;
                catChars += entries[i].Chars;
                catTokens += entries[i].Tokens;
            }

            totalTools += entries.Count;
            totalCalls += catCalls;
            totalToolChars += catChars;
            totalToolTokens += catTokens;
            toolCategories.Add(new ForgeToolCategoryRow(
                Key: key,
                Name: ToolGroupDisplayName(key),
                Calls: catCalls,
                Chars: catChars,
                Tokens: catTokens,
                Tools: entries));
        }

        // Prompt layers snapshot
        var promptLayers = new List<ForgePromptLayerRow>();
        var totalPromptChars = 0;
        var totalPromptTokens = 0;

        var resolved = layerFiles ?? LayerSources.ResolveWithFiles(BuiltInPrompts.System, userDataDir, workspaceDir);
        var systemText = PromptComposer.EffectiveSystem(resolved.Layers.System, profile);
        if (!string.IsNullOrWhiteSpace(chatRenderingText))
        {
            systemText = systemText.Length == 0 ? chatRenderingText : systemText + "\n\n" + chatRenderingText;
        }

        if (!string.IsNullOrWhiteSpace(systemText))
        {
            var sysChars = systemText.Length;
            var sysTokens = TokenCounter.Count(systemText);
            totalPromptChars += sysChars;
            totalPromptTokens += sysTokens;
            var linkPath = string.IsNullOrWhiteSpace(systemFilePath) ? null : systemFilePath;
            promptLayers.Add(new ForgePromptLayerRow(
                Key: "builtin_system",
                SourceName: Loc.Instance["resources.prompts.system"],
                FileText: linkPath is null ? Loc.Instance["resources.prompts.builtin"] : DisplayPromptPath(linkPath, userDataDir, workspaceDir),
                FullPath: linkPath,
                FileTooltip: linkPath ?? Loc.Instance["resources.prompts.builtinTooltip"],
                IsLink: linkPath is not null,
                Chars: sysChars,
                Tokens: sysTokens,
                Parts: []));
        }

        AddPromptLayer(promptLayers, ref totalPromptChars, ref totalPromptTokens, userDataDir, workspaceDir, "user_agents",
            Loc.Instance["resources.prompts.userAgents"], resolved.Layers.GlobalAgent, resolved.GlobalAgentPath);
        AddPromptLayer(promptLayers, ref totalPromptChars, ref totalPromptTokens, userDataDir, workspaceDir, "workspace_agents",
            Loc.Instance["resources.prompts.workspaceAgents"], resolved.Layers.ProjectAgent, resolved.ProjectAgentPath);

        if (!string.IsNullOrWhiteSpace(roleText))
        {
            var roleChars = roleText.Length;
            var roleTokens = TokenCounter.Count(roleText);
            totalPromptChars += roleChars;
            totalPromptTokens += roleTokens;
            promptLayers.Add(new ForgePromptLayerRow(
                Key: "role",
                SourceName: roleLabel ?? Loc.Instance["resources.prompts.roleName"],
                FileText: Loc.Instance["resources.prompts.builtin"],
                FullPath: null,
                FileTooltip: Loc.Instance["resources.prompts.builtinTooltip"],
                IsLink: false,
                Chars: roleChars,
                Tokens: roleTokens,
                Parts: []));
        }

        var breakdown = ForgeSkillDiscovery.DescribeOrchestrationPrompt(skills);
        if (breakdown.Text.Length > 0)
        {
            var frameworkText = breakdown.Lead + breakdown.Tail;
            var frameworkChars = frameworkText.Length;
            var frameworkTokens = TokenCounter.Count(frameworkText);
            var skillParts = new List<ForgePromptPartRow>(breakdown.Lines.Count + 1);
            var indexChars = frameworkChars;
            var indexTokens = frameworkTokens;
            var hasRouter = false;
            for (var i = 0; i < breakdown.Lines.Count; i++)
            {
                var line = breakdown.Lines[i];
                var s = line.Skill;
                if (string.Equals(s.Name, ForgeOrchestrationDirective.RouterSkillName, StringComparison.OrdinalIgnoreCase))
                {
                    hasRouter = true;
                }

                var lineChars = line.IndexText.Length;
                var lineTokens = TokenCounter.Count(line.IndexText);
                indexChars += lineChars;
                indexTokens += lineTokens;
                var isBuiltIn = s.IsBuiltIn;
                string? filePath = isBuiltIn || string.IsNullOrWhiteSpace(s.FilePath) ? null : s.FilePath;
                var fileText = filePath is null ? Loc.Instance["resources.prompts.builtin"] : DisplayPromptPath(filePath, userDataDir, workspaceDir);
                var tooltip = filePath ?? Loc.Instance["resources.prompts.skillBuiltinTooltip"];
                skillParts.Add(new ForgePromptPartRow(
                    s.Name,
                    filePath,
                    fileText,
                    tooltip,
                    IsFramework: false,
                    IsLink: filePath is not null,
                    Chars: lineChars,
                    Tokens: lineTokens));
            }

            skillParts.Insert(0, new ForgePromptPartRow(
                hasRouter ? Loc.Instance["resources.prompts.framework"] : Loc.Instance["resources.prompts.indexFrame"],
                null,
                Loc.Instance["resources.prompts.generated"],
                Loc.Instance["resources.prompts.generatedTooltip"],
                IsFramework: true,
                IsLink: false,
                Chars: frameworkChars,
                Tokens: frameworkTokens));
            totalPromptChars += indexChars;
            totalPromptTokens += indexTokens;
            promptLayers.Add(new ForgePromptLayerRow(
                Key: "skills_index",
                SourceName: Loc.Instance["resources.prompts.skills"],
                FileText: ResourceInspectorStrings.ResourcesPromptsSkillCount(breakdown.Lines.Count),
                FullPath: null,
                FileTooltip: Loc.Instance["resources.prompts.skillsCountTooltip"],
                IsLink: false,
                Chars: indexChars,
                Tokens: indexTokens,
                Parts: skillParts));
        }

        return new ForgeResourceInspectorSnapshot(
            McpServers: mcpServers,
            ToolCategories: toolCategories,
            TotalTools: totalTools,
            TotalToolCalls: totalCalls,
            TotalToolChars: totalToolChars,
            TotalToolTokens: totalToolTokens,
            PromptLayers: promptLayers,
            TotalPromptChars: totalPromptChars,
            TotalPromptTokens: totalPromptTokens,
            PromptsStale: promptsStale,
            HasMcpFailure: hasMcpFailure,
            HasHost: true);
    }

    /// <summary>
    /// Re-projects a cached host snapshot for the live call counts and MCP/prompt state. Tool definitions, grouping,
    /// sizes and prompt layers are already fixed per host surface, so a refresh only copies tool rows whose call count
    /// changed.
    /// </summary>
    public static ForgeResourceInspectorSnapshot Update(
        ForgeResourceInspectorSnapshot cached,
        IReadOnlyDictionary<string, int> toolCallCounts,
        IReadOnlyList<ForgeMcpServerRow> mcpServers,
        bool promptsStale,
        bool hasMcpFailure)
    {
        var mcpUnchanged = McpRowsEqual(cached.McpServers, mcpServers);
        if (!cached.HasHost)
        {
            if (mcpUnchanged && cached.PromptsStale == promptsStale && cached.HasMcpFailure == hasMcpFailure)
            {
                return cached;
            }

            return cached with
            {
                McpServers = mcpServers,
                PromptsStale = promptsStale,
                HasMcpFailure = hasMcpFailure,
            };
        }

        List<ForgeToolCategoryRow>? toolCategories = null;
        var totalCalls = 0;
        for (var g = 0; g < cached.ToolCategories.Count; g++)
        {
            var cat = cached.ToolCategories[g];
            List<ForgeToolItemRow>? tools = null;
            var catCalls = 0;
            for (var i = 0; i < cat.Tools.Count; i++)
            {
                var tool = cat.Tools[i];
                var calls = toolCallCounts.TryGetValue(tool.Name, out var count) ? count : 0;
                catCalls += calls;
                if (calls == tool.Calls)
                {
                    tools?.Add(tool);
                    continue;
                }

                if (tools is null)
                {
                    tools = new List<ForgeToolItemRow>(cat.Tools.Count);
                    for (var previous = 0; previous < i; previous++)
                    {
                        tools.Add(cat.Tools[previous]);
                    }
                }

                tools.Add(tool with { Calls = calls });
            }

            totalCalls += catCalls;
            if (tools is null)
            {
                toolCategories?.Add(cat);
                continue;
            }

            if (toolCategories is null)
            {
                toolCategories = new List<ForgeToolCategoryRow>(cached.ToolCategories.Count);
                for (var previous = 0; previous < g; previous++)
                {
                    toolCategories.Add(cached.ToolCategories[previous]);
                }
            }

            toolCategories.Add(cat with { Calls = catCalls, Tools = tools });
        }

        if (toolCategories is null
            && mcpUnchanged
            && cached.PromptsStale == promptsStale
            && cached.HasMcpFailure == hasMcpFailure)
        {
            return cached;
        }

        return cached with
        {
            McpServers = mcpUnchanged ? cached.McpServers : mcpServers,
            ToolCategories = toolCategories ?? cached.ToolCategories,
            TotalToolCalls = totalCalls,
            PromptsStale = promptsStale,
            HasMcpFailure = hasMcpFailure,
        };
    }

    private static bool McpRowsEqual(IReadOnlyList<ForgeMcpServerRow> left, IReadOnlyList<ForgeMcpServerRow> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var a = left[index];
            var b = right[index];
            if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                || !string.Equals(a.StatusText, b.StatusText, StringComparison.Ordinal)
                || a.IsFailed != b.IsFailed
                || a.IsRunning != b.IsRunning
                || a.CanToggle != b.CanToggle
                || !string.Equals(a.ToggleText, b.ToggleText, StringComparison.Ordinal)
                || !string.Equals(a.ToggleTooltip, b.ToggleTooltip, StringComparison.Ordinal)
                || a.CanSignIn != b.CanSignIn
                || !string.Equals(a.SignInText, b.SignInText, StringComparison.Ordinal)
                || a.ToolCount != b.ToolCount
                || a.Chars != b.Chars
                || a.Tokens != b.Tokens)
            {
                return false;
            }
        }

        return true;
    }

    private static string ToolGroupDisplayName(string group) => group switch
    {
        ToolGroups.Files => Loc.Instance["settings.tools.group.files"],
        ToolGroups.Git => Loc.Instance["settings.tools.group.git"],
        ToolGroups.Web => Loc.Instance["settings.tools.group.web"],
        ToolGroups.Session => Loc.Instance["settings.tools.group.session"],
        ToolGroups.Agents => Loc.Instance["settings.tools.group.agents"],
        ToolGroups.Retrieval => Loc.Instance["settings.tools.group.retrieval"],
        ToolGroups.Extensions => Loc.Instance["settings.tools.group.extensions"],
        _ => group,
    };

    private static void AddPromptLayer(
        List<ForgePromptLayerRow> sink,
        ref int totalChars,
        ref int totalTokens,
        string? userDataDir,
        string? workspaceDir,
        string key,
        string sourceName,
        string? text,
        string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var chars = text.Length;
        var tokens = TokenCounter.Count(text);
        totalChars += chars;
        totalTokens += tokens;
        sink.Add(new ForgePromptLayerRow(
            Key: key,
            SourceName: sourceName,
            FileText: DisplayPromptPath(fullPath, userDataDir, workspaceDir),
            FullPath: fullPath,
            FileTooltip: fullPath,
            IsLink: true,
            Chars: chars,
            Tokens: tokens,
            Parts: []));
    }

    private static string DisplayPromptPath(string fullPath, string? userDataDir, string? workspaceDir)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            var full = Path.GetFullPath(fullPath);
            if (!string.IsNullOrWhiteSpace(workspaceDir))
            {
                var root = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                {
                    return full[(root.Length + 1)..].Replace('\\', '/');
                }
            }

            if (!string.IsNullOrWhiteSpace(userDataDir))
            {
                var home = Path.GetDirectoryName(Path.GetFullPath(userDataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(home))
                {
                    var root = home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                    {
                        return "~/" + full[(root.Length + 1)..].Replace('\\', '/');
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ForgeLog.Warn("composer", "prompt path display fell back to raw path: " + ex.Message, ex);
        }

        return fullPath.Replace('\\', '/');
    }
}
