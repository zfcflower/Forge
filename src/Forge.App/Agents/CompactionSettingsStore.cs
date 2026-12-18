using System.Text.Json.Nodes;
using Forge.Abstractions.Logging;
using Forge.Core.Agents;

namespace Forge.App.Agents;

/// <summary>
/// The OpenCode-shaped compaction settings: <c>auto</c> (default true), <c>background</c> (default true),
/// <c>keep.tokens</c> (default 15 000), <c>buffer</c> (a percentage from <c>"1%"</c> to <c>"99%"</c> or a token count;
/// unset keeps 15% of the window free, at least 16 000 tokens when the window allows it), plus the
/// <c>idle_compaction</c> and <c>compaction_jobs</c> feature flags (<c>experimental.&lt;key&gt;</c>, <c>all_flags</c>, or
/// <c>FORGE_FLAGS</c>). <c>idle_compaction</c> is opt-in on every build; <c>compaction_jobs</c> defaults on in Debug builds
/// and off in Release ones.
/// </summary>
internal sealed record CompactionSettings(
    bool Auto = true,
    bool Background = true,
    int KeepTokens = CompactionSettings.DefaultKeepTokens,
    CompactionBuffer? Buffer = null,
    bool IdleCompaction = false,
    bool CompactionJobs = CompactionSettings.DefaultCompactionJobs)
{
    public const int DefaultKeepTokens = 15_000;

#if DEBUG
    public const bool DefaultCompactionJobs = true;
#else
    public const bool DefaultCompactionJobs = false;
#endif

    public static CompactionSettings Default { get; } = new();

    public bool IsValid =>
        KeepTokens >= 0 && (Buffer is not { } buffer || buffer.IsValid);

    /// <summary>
    /// The Core policy for these settings; the window and output-limit resolvers come from the provider catalog, and the
    /// summary-model resolver reads the explicit <c>agents.compaction</c> entry (null keeps the session model).
    /// </summary>
    public CompactionPolicy ToPolicy(
        Func<Forge.Abstractions.ModelSettings, int?>? contextWindow,
        Func<Forge.Abstractions.ModelSettings, int?>? outputLimit,
        Func<Forge.Abstractions.ModelSettings, string?>? cacheTtl = null,
        Func<Forge.Abstractions.ModelSettings, Forge.Abstractions.ModelSettings?>? summaryModel = null,
        Func<Forge.Abstractions.ModelSettings, int?>? contextLimit = null)
    {
        var valid = IsValid
            ? this
            : Default with
            {
                Auto = Auto,
                Background = Background,
                IdleCompaction = IdleCompaction,
                CompactionJobs = CompactionJobs,
            };
        return new CompactionPolicy
        {
            Auto = valid.Auto,
            Background = valid.Background,
            KeepTokens = valid.KeepTokens,
            Buffer = valid.Buffer,
            IdleCompaction = valid.IdleCompaction,
            CompactionJobs = valid.CompactionJobs,
            ContextWindow = contextWindow,
            ContextLimit = contextLimit,
            OutputLimit = outputLimit,
            CacheTtl = cacheTtl,
            SummaryModel = summaryModel,
        };
    }
}

/// <summary>
/// The <c>compaction</c> section plus the <c>experimental</c> flag block of <c>settings.json</c>:
/// <c>{"compaction":{"auto":true,"background":true,"keep":{"tokens":15000},"buffer":"15%"},"experimental":{"idle_compaction":false,"compaction_jobs":true}}</c>.
/// Edits are read from the file when the session next resolves its host (see <see cref="Refresh"/>); missing or invalid
/// fields fall back individually, so one bad value never discards the valid settings beside it.
/// </summary>
internal sealed class CompactionSettingsStore
{
    private const string SectionName = "compaction";
    private const string ExperimentalSectionName = "experimental";
    private const string FlagsEnvironment = "FORGE_FLAGS";

    private readonly Lock gate = new();
    private readonly string settingsPath;
    private CompactionSettings current = CompactionSettings.Default;
    private DateTime lastWriteUtc;
    private long lastLength = -1;

    public CompactionSettingsStore(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        this.settingsPath = settingsPath;
        Reload();
    }

    public CompactionSettings Current => Volatile.Read(ref current);

    /// <summary>Re-reads the file when its timestamp or length changed; cheap enough to call before resolving a host.</summary>
    public void Refresh()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(settingsPath))
                {
                    if (lastLength != -1)
                    {
                        lastLength = -1;
                        lastWriteUtc = default;
                        Volatile.Write(ref current, FlagDefaults());
                    }

                    return;
                }

                var info = new FileInfo(settingsPath);
                if (info.LastWriteTimeUtc == lastWriteUtc && info.Length == lastLength)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("compaction", $"compaction settings could not be inspected; defaults apply: {exception.Message}");
                lastLength = -1;
                lastWriteUtc = default;
                Volatile.Write(ref current, FlagDefaults());
                return;
            }

            ReloadLocked();
        }
    }

    public void Reload()
    {
        lock (gate)
        {
            ReloadLocked();
        }
    }

    private void ReloadLocked()
    {
        var flags = Environment.GetEnvironmentVariable(FlagsEnvironment);
        var loaded = Parse(new JsonObject(), flags);
        try
        {
            if (!File.Exists(settingsPath))
            {
                lastWriteUtc = default;
                lastLength = -1;
            }
            else
            {
                var text = File.ReadAllText(settingsPath);
                var info = new FileInfo(settingsPath);
                var writeUtc = info.LastWriteTimeUtc;
                var length = info.Length;
                if (JsonNode.Parse(text) is JsonObject root)
                {
                    loaded = Parse(root, flags);
                }
                else
                {
                    ForgeLog.Warn("compaction", "compaction settings root is not an object; defaults apply");
                }

                lastWriteUtc = writeUtc;
                lastLength = length;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ForgeLog.Warn("compaction", $"compaction settings could not be read; defaults apply: {exception.Message}");
            loaded = Parse(new JsonObject(), flags);
            lastLength = -1;
            lastWriteUtc = default;
        }

        Volatile.Write(ref current, loaded);
    }

    private static CompactionSettings FlagDefaults() =>
        Parse(new JsonObject(), Environment.GetEnvironmentVariable(FlagsEnvironment));

    /// <summary>
    /// Parses a settings root (or an empty object for defaults). <paramref name="flagsEnvironment"/> is the
    /// <c>FORGE_FLAGS</c> value; tests pass it explicitly.
    /// </summary>
    internal static CompactionSettings Parse(JsonObject root, string? flagsEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        var section = root[SectionName] as JsonObject;
        var auto = ReadBool(section?["auto"]) ?? CompactionSettings.Default.Auto;
        var background = ReadBool(section?["background"]) ?? CompactionSettings.Default.Background;

        if (section is not null)
        {
            if (section.ContainsKey("tail_turns"))
            {
                ForgeLog.Warn("compaction", "compaction.tail_turns is no longer supported and was ignored");
            }

            if (section.ContainsKey("prune"))
            {
                ForgeLog.Warn("compaction", "compaction.prune is no longer supported and was ignored");
            }
        }

        var nativeKeep = section?["keep"] is JsonObject keep && keep["tokens"] is { } tokensNode
            ? ReadInt(tokensNode)
            : null;
        if (nativeKeep is < 0)
        {
            nativeKeep = null;
        }

        var legacyKeep = section?["preserve_recent_tokens"] is { } legacyTokens
            ? ReadInt(legacyTokens)
            : null;
        if (legacyKeep is < 0)
        {
            legacyKeep = null;
        }

        var keepTokens = nativeKeep ?? legacyKeep ?? CompactionSettings.DefaultKeepTokens;
        var nativeBuffer = ParseBuffer(section?["buffer"]);
        var legacyBuffer = ParseBuffer(section?["reserved"]);
        var buffer = nativeBuffer ?? legacyBuffer;

        var experimental = root[ExperimentalSectionName] as JsonObject;
        var allFlags = ReadBool(experimental?["all_flags"]) == true;
        var env = ParseFlagsEnvironment(flagsEnvironment);
        bool Resolve(string key, bool optInOnly, bool channelDefault)
        {
            if (env.TryGetValue(key, out var overridden))
            {
                return overridden;
            }

            if (!optInOnly && env.GetValueOrDefault("all"))
            {
                return true;
            }

            if (ReadBool(experimental?[key]) is { } configured)
            {
                return configured;
            }

            if (!optInOnly && allFlags)
            {
                return true;
            }

            return !optInOnly && channelDefault;
        }

        var idleCompaction = Resolve("idle_compaction", optInOnly: true, channelDefault: false);
        var compactionJobs = Resolve(
            "compaction_jobs",
            optInOnly: false,
            channelDefault: CompactionSettings.DefaultCompactionJobs);
        return new CompactionSettings(auto, background, keepTokens, buffer, idleCompaction, compactionJobs);
    }

    private static CompactionBuffer? ParseBuffer(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return CompactionBuffer.TryParse(text, out var parsed) ? parsed : null;
        }

        return ReadInt(node) is { } tokens && tokens >= 0
            ? new CompactionBuffer { Tokens = tokens }
            : null;
    }

    private static Dictionary<string, bool> ParseFlagsEnvironment(string? raw)
    {
        var values = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in (raw ?? string.Empty).Split(','))
        {
            var token = item.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            if (token[0] == '-')
            {
                var key = token[1..].Trim();
                if (key.Length > 0)
                {
                    values[key] = false;
                }
            }
            else
            {
                values[token] = true;
            }
        }

        return values;
    }

    private static bool? ReadBool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) ? result : null;

    private static int? ReadInt(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<double>(out var real) && real == Math.Floor(real) && real is >= int.MinValue and <= int.MaxValue
            ? (int)real
            : null;
    }
}