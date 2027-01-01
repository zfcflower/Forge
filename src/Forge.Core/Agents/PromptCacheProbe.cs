using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Logging;
using Microsoft.Extensions.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Debug-only prompt-cache miss diagnosis. While <c>FORGE_LOG_LEVEL=Debug</c> is active, each completed request's
/// cache-sensitive shape is fingerprinted and compared with the previous settled request of the same session, so a miss
/// names the first segment that changed or falls back to the provider's cache lifetime / eviction. With the default
/// log level only the logger's <see cref="ILogger.IsEnabled"/> check runs; no request bytes are read or changed.
/// </summary>
internal static class PromptCacheProbe
{
    internal const int MaxSessions = 256;
    internal const int MissFloor = 1024;
    internal const int MaxToolNames = 5;

    internal static bool IsEnabled => ForgeLog.IsEnabled(LogLevel.Debug, "cache");

    internal sealed record Options(
        string CacheRoutingKey,
        bool CacheSystemAndTools,
        int? CacheThroughOffset,
        string Ttl,
        bool IncludeToolImages);

    internal sealed record ToolPrint(string Name, int Hash);

    internal sealed record MessagePrint(string? Key, MessageRole Role, int Hash, int Media, bool Checkpoint);

    internal sealed record Fingerprint(
        long At,
        string Model,
        Options Options,
        ToolPrint[] Tools,
        int SystemHash,
        MessagePrint[] Messages);

    internal sealed record Step(Fingerprint Print, TokenUsage Usage, string? CacheTtl = null);

    internal sealed record Change(string Reason, string Detail);

    internal sealed record Diagnosis(int Missed, string Reason, string? Detail, string? Idle);

    internal sealed record Pending(string SessionId, Fingerprint Print);

    internal sealed record Miss(
        string SessionId,
        int Step,
        string Model,
        int Missed,
        int Read,
        int Write,
        string Reason,
        string? Detail,
        string? Idle);

    internal static Fingerprint Print(ChatRequest request, long at)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tools = new ToolPrint[request.Tools.Count];
        for (var index = 0; index < tools.Length; index++)
        {
            var tool = request.Tools[index];
            tools[index] = new ToolPrint(tool.Name, HashTool(tool));
        }

        var messages = new MessagePrint[request.Messages.Count];
        for (var index = 0; index < messages.Length; index++)
        {
            messages[index] = PrintMessage(request.Messages[index]);
        }

        return new Fingerprint(
            at,
            ModelIdentity(request.Model),
            PrintOptions(request),
            tools,
            HashText(request.SystemPrompt),
            messages);
    }

    internal static Diagnosis? Diagnose(Step previous, Step current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var missed = Missed(previous.Usage, current.Usage);
        if (missed <= MissFloor)
        {
            return null;
        }

        var gap = current.Print.At - previous.Print.At;
        var ttl = string.IsNullOrWhiteSpace(previous.CacheTtl)
            ? previous.Print.Options.Ttl
            : previous.CacheTtl;
        var idle = gap > CompactionPolicy.CacheLifetimeMs(ttl)
            ? FormatDuration(gap)
            : null;
        var change = FirstChange(previous.Print, current.Print);
        return change is not null
            ? new Diagnosis(missed, change.Reason, change.Detail, idle)
            : new Diagnosis(missed, idle is not null ? "idle-ttl" : "provider-eviction", null, idle);
    }

    internal static int Missed(TokenUsage previous, TokenUsage current)
    {
        var missed = (long)previous.InputTokens - current.CacheReadTokens;
        return (int)Math.Clamp(missed, 0, int.MaxValue);
    }

    internal static Change? FirstChange(Fingerprint previous, Fingerprint current)
    {
        if (!string.Equals(previous.Model, current.Model, StringComparison.Ordinal))
        {
            return new Change("model-switch", string.Concat(previous.Model, "→", current.Model));
        }

        var optionChanges = new List<string>(5);
        if (!string.Equals(previous.Options.CacheRoutingKey, current.Options.CacheRoutingKey, StringComparison.Ordinal))
        {
            optionChanges.Add("cacheRoutingKey");
        }

        if (previous.Options.CacheSystemAndTools != current.Options.CacheSystemAndTools)
        {
            optionChanges.Add("cacheSystemAndTools");
        }

        if (previous.Options.CacheThroughOffset != current.Options.CacheThroughOffset)
        {
            optionChanges.Add("cacheThrough");
        }

        if (!string.Equals(previous.Options.Ttl, current.Options.Ttl, StringComparison.Ordinal))
        {
            optionChanges.Add("cacheTtl");
        }

        if (previous.Options.IncludeToolImages != current.Options.IncludeToolImages)
        {
            optionChanges.Add("includeToolImages");
        }

        if (optionChanges.Count > 0)
        {
            return new Change("options-changed", string.Join(',', optionChanges));
        }

        if (ToolChange(previous.Tools, current.Tools) is { } tools)
        {
            return tools;
        }

        if (previous.SystemHash != current.SystemHash)
        {
            return new Change("instructions-changed", "system");
        }

        return MessageChange(previous.Messages, current.Messages);
    }

    internal static void Log(Miss miss)
    {
        ArgumentNullException.ThrowIfNull(miss);
        if (!ForgeLog.IsEnabled(LogLevel.Debug, "cache"))
        {
            return;
        }

        var builder = new StringBuilder(192)
            .Append("[cache] miss session=").Append(miss.SessionId)
            .Append(" step=").Append(miss.Step.ToString(CultureInfo.InvariantCulture))
            .Append(" model=").Append(miss.Model)
            .Append(" missed=").Append(miss.Missed.ToString(CultureInfo.InvariantCulture))
            .Append(" read=").Append(miss.Read.ToString(CultureInfo.InvariantCulture))
            .Append(" write=").Append(miss.Write.ToString(CultureInfo.InvariantCulture))
            .Append(" reason=").Append(miss.Reason);
        if (!string.IsNullOrEmpty(miss.Detail))
        {
            builder.Append(" detail=").Append(miss.Detail);
        }

        if (miss.Idle is { } idle)
        {
            builder.Append(" idle=").Append(idle);
        }

        ForgeLog.Debug("cache", builder.ToString());
    }

    internal sealed class Tracker
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, SessionState> sessions = new(StringComparer.Ordinal);
        private readonly LinkedList<string> order = new();
        private readonly TimeProvider time;

        public Tracker(TimeProvider? time = null)
        {
            this.time = time ?? TimeProvider.System;
        }

        public int Count
        {
            get
            {
                lock (gate)
                {
                    return sessions.Count;
                }
            }
        }

        public Pending Observe(string sessionId, ChatRequest request)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            var print = Print(request, time.GetUtcNow().ToUnixTimeMilliseconds());
            lock (gate)
            {
                _ = TouchLocked(sessionId);
                return new Pending(sessionId, print);
            }
        }

        public Pending? ObserveIfEnabled(string sessionId, ChatRequest request) =>
            PromptCacheProbe.IsEnabled ? Observe(sessionId, request) : null;

        public Miss? Settle(Pending pending, TokenUsage usage, string? cacheTtl = null)
        {
            ArgumentNullException.ThrowIfNull(pending);
            lock (gate)
            {
                var state = TouchLocked(pending.SessionId);
                var previous = state.Last;
                var step = ++state.Step;
                var reported = usage.InputTokens > 0;
                var hadCache = reported && (usage.CacheReadTokens > 0 || usage.CacheWriteTokens > 0);
                state.Last = new LastRequest(pending.Print, usage, hadCache, NormalizeTtl(cacheTtl));
                if (!reported || previous is null || !previous.Cached)
                {
                    return null;
                }

                var diagnosis = Diagnose(
                    new Step(previous.Print, previous.Usage, previous.CacheTtl),
                    new Step(pending.Print, usage));
                return diagnosis is null
                    ? null
                    : new Miss(
                        pending.SessionId,
                        step,
                        pending.Print.Model,
                        diagnosis.Missed,
                        usage.CacheReadTokens,
                        usage.CacheWriteTokens,
                        diagnosis.Reason,
                        diagnosis.Detail,
                        diagnosis.Idle);
            }
        }

        private SessionState TouchLocked(string sessionId)
        {
            if (sessions.TryGetValue(sessionId, out var existing))
            {
                if (existing.Node is { } node)
                {
                    order.Remove(node);
                }

                existing.Node = order.AddFirst(sessionId);
                return existing;
            }

            var state = new SessionState { Node = order.AddFirst(sessionId) };
            sessions.Add(sessionId, state);
            while (sessions.Count > MaxSessions)
            {
                var oldest = order.Last!;
                order.RemoveLast();
                sessions.Remove(oldest.Value);
            }

            return state;
        }

        private sealed class SessionState
        {
            public int Step { get; set; }

            public LastRequest? Last { get; set; }

            public LinkedListNode<string>? Node { get; set; }
        }

        private sealed record LastRequest(Fingerprint Print, TokenUsage Usage, bool Cached, string? CacheTtl);
    }

    private static Options PrintOptions(ChatRequest request)
    {
        var hint = request.Cache;
        // A breakpoint on the newest message moves with every append: compare its distance from the tail so an
        // append-only request does not look like a cache-option change.
        int? through = hint?.CacheThroughMessageIndex is { } index
            ? (request.Messages.Count > 0 ? request.Messages.Count - 1 - index : null)
            : null;
        return new Options(
            request.CacheRoutingKey ?? string.Empty,
            hint?.CacheSystemAndTools ?? false,
            through,
            NormalizeTtl(hint?.Ttl) ?? string.Empty,
            request.IncludeToolImages);
    }

    private static string? NormalizeTtl(string? ttl) =>
        string.IsNullOrWhiteSpace(ttl) ? null : ttl.Trim().ToLowerInvariant();

    private static MessagePrint PrintMessage(ChatMessage message)
    {
        var hash = new HashCode();
        hash.Add((int)message.Role);
        hash.Add(message.Content.Count);
        var media = 0;
        foreach (var block in message.Content)
        {
            AddBlock(ref hash, block, ref media);
        }

        return new MessagePrint(MessageKey(message), message.Role, hash.ToHashCode(), media, IsCheckpoint(message));
    }

    private static bool IsCheckpoint(ChatMessage message)
    {
        if (string.Equals(message.Source, "compaction", StringComparison.Ordinal)
            && message.Content.Count > 0
            && message.Content[0] is TextBlock text
            && text.Text.StartsWith("<conversation-checkpoint>", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var block in message.Content)
        {
            if (block is NativeCompactionBlock)
            {
                return true;
            }
        }

        return false;
    }

    private static void AddBlock(ref HashCode hash, ContentBlock block, ref int media)
    {
        switch (block)
        {
            case TextBlock text:
                hash.Add(1);
                hash.Add(text.Text);
                break;
            case ThinkingBlock thinking:
                hash.Add(2);
                hash.Add(thinking.Text);
                hash.Add(thinking.Signature ?? string.Empty);
                break;
            case ToolCallBlock call:
                hash.Add(3);
                hash.Add(call.Id);
                hash.Add(call.Name);
                hash.Add(call.ArgumentsJson);
                hash.Add(call.Signature ?? string.Empty);
                break;
            case ToolResultBlock result:
                hash.Add(4);
                hash.Add(result.CallId);
                hash.Add(result.IsError);
                hash.Add(result.Blocks.Count);
                foreach (var inner in result.Blocks)
                {
                    AddBlock(ref hash, inner, ref media);
                }

                break;
            case ImageBlock image:
                hash.Add(5);
                hash.Add(image.MediaType);
                hash.Add(image.EncodedLength);
                hash.Add(image.Name ?? string.Empty);
                media++;
                break;
            case FileBlock file:
                hash.Add(6);
                hash.Add(file.MediaType);
                hash.Add(file.EncodedLength);
                hash.Add(file.Name ?? string.Empty);
                media++;
                break;
            case ArtifactRefBlock artifact:
                hash.Add(7);
                hash.Add(artifact.ArtifactId);
                hash.Add(artifact.Description);
                hash.Add(artifact.SizeBytes);
                break;
            case NativeCompactionBlock native:
                hash.Add(8);
                hash.Add(native.Format);
                hash.Add(native.ItemsJson);
                break;
            default:
                hash.Add(9);
                hash.Add(block.ToString() ?? string.Empty);
                break;
        }
    }

    private static string? MessageKey(ChatMessage message)
    {
        foreach (var block in message.Content)
        {
            if (block is ToolResultBlock result && result.CallId.Length > 0)
            {
                return result.CallId;
            }

            if (block is ToolCallBlock call && call.Id.Length > 0)
            {
                return call.Id;
            }
        }

        return null;
    }

    private static Change? ToolChange(ToolPrint[] previous, ToolPrint[] current)
    {
        if (previous.Length == current.Length)
        {
            var same = true;
            for (var index = 0; index < current.Length; index++)
            {
                if (!string.Equals(previous[index].Name, current[index].Name, StringComparison.Ordinal)
                    || previous[index].Hash != current[index].Hash)
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return null;
            }
        }

        var before = new Dictionary<string, int>(previous.Length, StringComparer.Ordinal);
        foreach (var tool in previous)
        {
            before[tool.Name] = tool.Hash;
        }

        var after = new Dictionary<string, int>(current.Length, StringComparer.Ordinal);
        foreach (var tool in current)
        {
            after[tool.Name] = tool.Hash;
        }

        var detail = new List<string>();
        foreach (var tool in current)
        {
            if (!before.TryGetValue(tool.Name, out var beforeHash))
            {
                detail.Add(string.Concat("+", tool.Name));
            }
            else if (beforeHash != tool.Hash)
            {
                detail.Add(string.Concat("~", tool.Name));
            }
        }

        foreach (var tool in previous)
        {
            if (!after.ContainsKey(tool.Name))
            {
                detail.Add(string.Concat("-", tool.Name));
            }
        }

        return new Change("tools-changed", detail.Count > 0 ? Names(detail) : "reordered");
    }

    private static string Names(IReadOnlyList<string> values)
    {
        if (values.Count <= MaxToolNames)
        {
            return string.Join(' ', values);
        }

        var shown = new string[MaxToolNames];
        for (var index = 0; index < shown.Length; index++)
        {
            shown[index] = values[index];
        }

        return string.Concat(
            string.Join(' ', shown),
            " …+",
            (values.Count - MaxToolNames).ToString(CultureInfo.InvariantCulture));
    }

    private static Change? MessageChange(MessagePrint[] previous, MessagePrint[] current)
    {
        var index = -1;
        for (var position = 0; position < previous.Length; position++)
        {
            if (position >= current.Length || previous[position].Hash != current[position].Hash)
            {
                index = position;
                break;
            }
        }

        if (index < 0)
        {
            return null;
        }

        var before = previous[index];
        var after = index < current.Length ? current[index] : null;
        if (after?.Checkpoint == true)
        {
            return new Change("compaction", string.Create(
                CultureInfo.InvariantCulture,
                $"messages {previous.Length}→{current.Length}"));
        }

        var why = after is null
            ? "truncated"
            : before.Media > after.Media
                ? "media-removed"
                : !string.Equals(before.Key, after.Key, StringComparison.Ordinal)
                    ? "replaced"
                    : "edited";
        return new Change("history-rewritten", string.Create(
            CultureInfo.InvariantCulture,
            $"messages[{index}] {RoleName(before.Role)} {why}"));
    }

    private static string RoleName(MessageRole role) => role switch
    {
        MessageRole.System => "system",
        MessageRole.User => "user",
        MessageRole.Assistant => "assistant",
        MessageRole.Tool => "tool",
        _ => role.ToString().ToLowerInvariant(),
    };

    private static string FormatDuration(long milliseconds)
    {
        var seconds = (long)Math.Round(milliseconds / 1000d, MidpointRounding.AwayFromZero);
        return seconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}m{seconds % 60}s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
    }

    private static string ModelIdentity(ModelSettings model) =>
        string.Concat(
            model.ProviderId ?? string.Empty,
            "/",
            model.Model,
            "#",
            model.Thinking.ToString());

    private static int HashText(string? text)
    {
        var hash = new HashCode();
        hash.Add(text ?? string.Empty);
        return hash.ToHashCode();
    }

    private static int HashTool(ToolDefinition tool)
    {
        var hash = new HashCode();
        hash.Add(tool.Description);
        hash.Add(tool.InputSchemaJson);
        return hash.ToHashCode();
    }
}
