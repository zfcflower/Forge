using System.Text;
using System.Text.Json.Nodes;
using Forge.Abstractions.Logging;
using Forge.App.Composition;
using Forge.App.Providers;
using Forge.Core.Agents;
using Forge.IO;

namespace Forge.App.Agents;

/// <summary>
/// The OpenCode-shaped compaction settings: <c>auto</c> (default true), <c>background</c> (default true),
/// <c>keep.tokens</c> (default 15 000), <c>buffer</c> (a percentage from <c>"1%"</c> to <c>"99%"</c> or a token count;
/// unset keeps 15% of the window free, at least 16 000 tokens when the window allows it), <c>idle_compaction</c>
/// (default false) and <c>compaction_jobs</c> (default true).
/// </summary>
internal sealed record CompactionSettings(
    bool Auto = true,
    bool Background = true,
    int KeepTokens = CompactionSettings.DefaultKeepTokens,
    CompactionBuffer? Buffer = null,
    bool IdleCompaction = false,
    bool CompactionJobs = true)
{
    public const int DefaultKeepTokens = 15_000;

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
/// The <c>compaction</c> section of <c>settings.json</c>:
/// <c>{"compaction":{"auto":true,"background":true,"keep":{"tokens":15000},"buffer":"15%","idle_compaction":false,"compaction_jobs":true}}</c>.
/// Hand edits are read from the file when the session next resolves its host (see <see cref="Refresh"/>); missing or invalid
/// fields fall back individually, so one bad value never discards the valid settings beside it. Writes take
/// <see cref="SettingsFileMutex"/>, replace only the <c>compaction</c> node (preserving the rest of the file) and go through
/// <see cref="AtomicFile"/>.
/// </summary>
internal sealed class CompactionSettingsStore
{
    private const string SectionName = "compaction";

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
                        Volatile.Write(ref current, Parse(new JsonObject()));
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
                Volatile.Write(ref current, Parse(new JsonObject()));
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

    /// <summary>
    /// Writes the compaction section, preserving every other section. Throws <see cref="ArgumentException"/> for invalid
    /// settings (a negative keep count or an invalid buffer) and <see cref="InvalidOperationException"/> when
    /// <c>settings.json</c> is not a JSON object, so a damaged file is never overwritten. Raises <see cref="Changed"/>
    /// after the write and the in-memory refresh.
    /// </summary>
    public void Save(CompactionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.KeepTokens < 0)
        {
            throw new ArgumentException("compaction.keep.tokens must be a non-negative integer.", nameof(settings));
        }

        if (settings.Buffer is { } buffer && !buffer.IsValid)
        {
            throw new ArgumentException("compaction.buffer must be a percentage from 1% to 99% or a non-negative token count.", nameof(settings));
        }

        lock (gate)
        {
            using var lease = SettingsFileMutex.Acquire(settingsPath);
            var root = ProviderStore.ReadRootForEdit(settingsPath);
            var section = new JsonObject
            {
                ["auto"] = settings.Auto,
                ["background"] = settings.Background,
                ["keep"] = new JsonObject { ["tokens"] = settings.KeepTokens },
                ["idle_compaction"] = settings.IdleCompaction,
                ["compaction_jobs"] = settings.CompactionJobs,
            };
            if (settings.Buffer is { } savedBuffer)
            {
                if (savedBuffer.Tokens is { } tokens)
                {
                    section["buffer"] = tokens;
                }
                else if (savedBuffer.Percent is { } percent)
                {
                    section["buffer"] = new CompactionBuffer { Percent = percent }.Format();
                }
            }

            root[SectionName] = section;

            var json = root.ToJsonString(SettingsJson.Indented);
            AtomicFile.WriteAllBytes(settingsPath, Encoding.UTF8.GetBytes(json));
            var info = new FileInfo(settingsPath);
            lastWriteUtc = info.LastWriteTimeUtc;
            lastLength = info.Length;
            Volatile.Write(ref current, Parse(root));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised after <see cref="Save"/> wrote the file and refreshed <see cref="Current"/>.</summary>
    public event EventHandler? Changed;

    private void ReloadLocked()
    {
        var loaded = Parse(new JsonObject());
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
                    loaded = Parse(root);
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
            loaded = Parse(new JsonObject());
            lastLength = -1;
            lastWriteUtc = default;
        }

        Volatile.Write(ref current, loaded);
    }

    /// <summary>Parses a settings root (or an empty object for defaults).</summary>
    internal static CompactionSettings Parse(JsonObject root)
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

        var idleCompaction = ReadBool(section?["idle_compaction"]) ?? CompactionSettings.Default.IdleCompaction;
        var compactionJobs = ReadBool(section?["compaction_jobs"]) ?? CompactionSettings.Default.CompactionJobs;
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