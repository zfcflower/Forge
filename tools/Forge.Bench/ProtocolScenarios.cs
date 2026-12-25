using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Segments;
using Forge.Mcp;

namespace Forge.Bench;

/// <summary>
/// Protocol framing and dispatch micro-benchmarks for <c>Forge.Mcp</c> and <c>Forge.Acp</c>:
/// JSON-RPC envelope encoding, SSE event stream parsing, ACP newline pump + dispatch + segment mapping,
/// and ACP outbound frame serialization.
/// </summary>
internal static class ProtocolScenarios
{
    private const int FrameCount = 1_000;

    /// <summary>The root sessions one shared ACP connection carries in the multi-session scenario.</summary>
    private const int SharedSessions = 4;

    /// <summary>Larger session count exercised to verify linear UTF-8 routing with MRU cache scales cleanly.</summary>
    private const int EightSessions = 8;

    /// <summary>
    /// What one extra session on a connection costs over a turn, once: its own segment buffers and terminal segment (a
    /// TextBlock and a ThinkingBlock), which is per session and not per update. Measured against this row's zero-allocation
    /// baseline: four sessions +5,824 B/op (1.9 KB per extra session), five +9,096 B/op (2.3 KB on average, 3.3 KB for the
    /// last one). 4 KB per extra session covers that spread and still trips on a per-update allocation of 6.5 B/frame or more
    /// at four sessions.
    /// </summary>
    private const long PerSessionTerminalBytes = 4_096;

    /// <summary>The other session's burst the delivered-after-burst row queues behind.</summary>
    private const int BurstFrames = 2_000;

    /// <summary>The wait a session's update may take behind another session's burst on the same connection.</summary>
    private const double BurstBudgetMs = 50;

    public static IEnumerable<BenchScenario> Create()
    {
        yield return McpRpcEncode();
        yield return McpSseParse();
        yield return AcpPumpDispatch();
        yield return AcpPumpDispatchMultiSession();
        yield return AcpPumpDispatchEightSessions();
        yield return AcpPumpDispatchBurst();
        yield return AcpTransportWrite();
    }

    private static BenchScenario McpRpcEncode()
    {
        return new BenchScenario(
            "protocol.mcp.rpc-encode",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                Run = _ =>
                {
                    long totalBytes = 0;
                    for (var i = 1; i <= FrameCount; i++)
                    {
                        var req = RpcJson.Request(i, "tools/call", writer =>
                        {
                            writer.WriteString("name", "search_files");
                            writer.WriteStartObject("arguments");
                            writer.WriteString("query", "AcpJsonRpcTransport");
                            writer.WriteNumber("limit", 50);
                            writer.WriteEndObject();
                        });
                        totalBytes += req.Length;

                        var note = RpcJson.Notification("notifications/progress", writer =>
                        {
                            writer.WriteNumber("progressToken", i);
                            writer.WriteNumber("progress", i);
                            writer.WriteNumber("total", FrameCount);
                        });
                        totalBytes += note.Length;
                    }

                    return Task.FromResult(new OpResult(
                        Items: FrameCount * 2,
                        Signature: totalBytes,
                        Observation: $"frames={FrameCount * 2} bytes={totalBytes}"));
                },
            }));
    }

    private static BenchScenario McpSseParse()
    {
        var sb = new StringBuilder(FrameCount * 160);
        for (var i = 0; i < FrameCount; i++)
        {
            sb.Append("id: evt-").Append(i).Append('\n');
            sb.Append("event: message\n");
            sb.Append("data: {\"jsonrpc\":\"2.0\",\"id\":").Append(i)
                .Append(",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"ok-").Append(i).Append("\"}]}}\n\n");
        }

        var payloadBytes = Encoding.UTF8.GetBytes(sb.ToString());

        return new BenchScenario(
            "protocol.mcp.sse-parse",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                Run = async ct =>
                {
                    using var stream = new MemoryStream(payloadBytes, writable: false);
                    using var sse = new SseEventStream(stream);
                    long count = 0;
                    long totalChars = 0;
                    while (await sse.ReadAsync(ct).ConfigureAwait(false) is { } evt)
                    {
                        count++;
                        totalChars += evt.Data.Length;
                    }

                    return new OpResult(
                        Items: count,
                        Signature: totalChars,
                        Observation: $"events={count} chars={totalChars}");
                },
            }));
    }

    private static BenchScenario AcpPumpDispatch()
    {
        var sb = new StringBuilder(FrameCount * 160);
        for (var i = 0; i < FrameCount; i++)
        {
            var kind = (i & 3) == 0 ? "agent_thought_chunk" : "agent_message_chunk";
            sb.Append("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"sess-1\",\"update\":{\"sessionUpdate\":\"")
                .Append(kind)
                .Append("\",\"content\":{\"type\":\"text\",\"text\":\"token-").Append(i).Append(" \"}}}}\n");
        }

        var payloadBytes = Encoding.UTF8.GetBytes(sb.ToString());

        return new BenchScenario(
            "protocol.acp.pump-dispatch",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                Run = async ct =>
                {
                    var mapper = new AcpSegmentMapper();
                    var finalChars = 0;
                    mapper.SegmentReady = seg =>
                    {
                        foreach (var block in seg.Content)
                        {
                            if (block is Forge.Abstractions.TextBlock tb)
                            {
                                finalChars += tb.Text.Length;
                            }
                            else if (block is Forge.Abstractions.ThinkingBlock th)
                            {
                                finalChars += th.Text.Length;
                            }
                        }
                    };

                    await using var transport = new AcpJsonRpcTransport(Stream.Null);
                    transport.Message = msg => mapper.OnUpdate(msg.Params);

                    using var input = new MemoryStream(payloadBytes, writable: false);
                    await AcpLinePump.ReadAsync(input, transport.Accept, ct).ConfigureAwait(false);
                    mapper.OnPromptEnded();

                    return new OpResult(
                        Items: FrameCount,
                        Signature: finalChars,
                        Observation: $"frames={FrameCount} chars={finalChars}");
                },
            }));
    }

    /// <summary>
    /// The same pump + dispatch as <see cref="AcpPumpDispatch"/>, but with the frames of four root sessions interleaved on
    /// one connection and routed by <c>sessionId</c> to their own mapper - the shape one agent process hosting several
    /// sessions gives every update. Both halves route through the same zero-allocation UTF-8 match against the wire bytes
    /// (<see cref="JsonElement.ValueEquals(ReadOnlySpan{byte})"/>, the way the channel's own session filter reads
    /// <c>sessionId</c>), so the only difference between them is how many sessions the frames belong to; the baseline is one
    /// session, today's one-session-per-channel path.
    /// </summary>
    private static BenchScenario AcpPumpDispatchMultiSession()
    {
        var sharedPayload = MultiSessionPayload(SharedSessions);
        var singlePayload = MultiSessionPayload(1);

        return new BenchScenario(
            "protocol.acp.pump-dispatch-multi-session",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                BaselineName = "the same frames on one session of one connection",
                Run = ct => DispatchAsync(sharedPayload, SharedSessions, ct),
                Baseline = ct => DispatchAsync(singlePayload, 1, ct),
                Check = comparison =>
                {
                    if (comparison.Baseline is not { } baseline)
                    {
                        return null;
                    }

                    var sameAnswer = comparison.Implementation.Signature == baseline.Signature && baseline.Signature > 0;
                    var withinLatency = comparison.PairedDeltaShare is { } share
                        ? share <= 0.05
                        : comparison.Ratio is { } ratio && ratio <= 1.05;
                    // The extra bytes are per session (its own segment buffers and terminal segment), never per update:
                    // see PerSessionTerminalBytes for the two measurements the allowance is drawn from.
                    var allowance = baseline.AllocatedBytesPerOp + (long)(SharedSessions - 1) * PerSessionTerminalBytes;
                    var noExtraAllocation = comparison.Implementation.AllocatedBytesPerOp <= allowance;
                    return new Verdict(
                        $"{SharedSessions} sessions on one connection dispatch each update no slower and allocate no more than one session",
                        $"{NanosPerFrame(comparison.Implementation):F0} ns/frame vs {NanosPerFrame(baseline):F0} ns/frame, "
                        + $"{comparison.Implementation.AllocatedBytesPerOp} B/op vs {baseline.AllocatedBytesPerOp} B/op, "
                        + $"chars {comparison.Implementation.Signature} vs {baseline.Signature}",
                        sameAnswer && withinLatency && noExtraAllocation);
                },
            }));
    }

    private static BenchScenario AcpPumpDispatchEightSessions()
    {
        var sharedPayload = MultiSessionPayload(EightSessions);
        var singlePayload = MultiSessionPayload(1);

        return new BenchScenario(
            "protocol.acp.pump-dispatch-8-sessions",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                BaselineName = "the same frames on one session of one connection",
                Run = ct => DispatchAsync(sharedPayload, EightSessions, ct),
                Baseline = ct => DispatchAsync(singlePayload, 1, ct),
                Check = comparison =>
                {
                    if (comparison.Baseline is not { } baseline)
                    {
                        return null;
                    }

                    var sameAnswer = comparison.Implementation.Signature == baseline.Signature && baseline.Signature > 0;
                    var allowance = baseline.AllocatedBytesPerOp + (long)(EightSessions - 1) * PerSessionTerminalBytes;
                    var noExtraAllocation = comparison.Implementation.AllocatedBytesPerOp <= allowance;
                    return new Verdict(
                        $"{EightSessions} sessions on one production AcpSessionRouter allocate no per-frame routing bytes",
                        $"{NanosPerFrame(comparison.Implementation):F0} ns/frame vs {NanosPerFrame(baseline):F0} ns/frame, "
                        + $"{comparison.Implementation.AllocatedBytesPerOp} B/op vs {baseline.AllocatedBytesPerOp} B/op, "
                        + $"chars {comparison.Implementation.Signature} vs {baseline.Signature}",
                        sameAnswer && noExtraAllocation);
                },
            }));
    }

    /// <summary>
    /// Gate ②: one session's update does not wait behind another session's burst beyond the budget. The line pump dispatches
    /// a connection's frames in order on one thread, so the wait is whatever the frames already queued cost to dispatch:
    /// the payload is a <see cref="BurstFrames"/>-frame burst of one session followed by a single frame of another, and the
    /// whole dispatch has to stay under <see cref="BurstBudgetMs"/>.
    /// </summary>
    private static BenchScenario AcpPumpDispatchBurst()
    {
        var payload = BurstPayload(BurstFrames);

        return new BenchScenario(
            "protocol.acp.pump-dispatch-burst",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                Note = $"the second session's update arrives after a {BurstFrames}-frame burst of the first",
                Run = ct => DispatchAsync(payload, 2, ct),
                Check = comparison =>
                {
                    // Every frame, including the trailing one of the second session, has to have been routed and mapped: a
                    // regression that dropped frames would make the dispatch faster and pass a latency-only check.
                    var allFramesMapped = comparison.Implementation.ItemsPerOp == BurstFrames + 1
                        && comparison.Implementation.Signature > 0;
                    return new Verdict(
                        $"a session's update behind a {BurstFrames}-frame burst of another session on the same connection waits less than {BurstBudgetMs:F0} ms (p50), all {BurstFrames + 1} frames mapped",
                        $"{comparison.Implementation.P50Ms.ToString("F2", CultureInfo.InvariantCulture)} ms for "
                        + $"{comparison.Implementation.ItemsPerOp} frames, {comparison.Implementation.Signature} chars",
                        comparison.Implementation.P50Ms <= BurstBudgetMs && allFramesMapped);
                },
            }));
    }

    /// <summary>
    /// The same frames for every session count: round robin by <c>sessionId</c>, and the kind follows the session's own
    /// frame index so each session sees the same thought/text pattern a single session sees. Only the routing differs, so
    /// the two runs must map the very same text.
    /// </summary>
    private static byte[] MultiSessionPayload(int sessions)
    {
        var sb = new StringBuilder(FrameCount * 176);
        for (var i = 0; i < FrameCount; i++)
        {
            var kind = ((i / sessions) & 3) == 0 ? "agent_thought_chunk" : "agent_message_chunk";
            AppendFrame(sb, (i % sessions) + 1, kind, i);
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>A burst of text chunks for session 1, then one frame for session 2 - the update that has to wait.</summary>
    private static byte[] BurstPayload(int frames)
    {
        var sb = new StringBuilder((frames + 1) * 176);
        for (var i = 0; i < frames; i++)
        {
            AppendFrame(sb, 1, "agent_message_chunk", i);
        }

        AppendFrame(sb, 2, "agent_message_chunk", frames);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static void AppendFrame(StringBuilder sb, int session, string kind, int index)
    {
        sb.Append("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"sess-")
            .Append(session)
            .Append("\",\"update\":{\"sessionUpdate\":\"")
            .Append(kind)
            .Append("\",\"content\":{\"type\":\"text\",\"text\":\"token-").Append(index).Append(" \"}}}}\n");
    }

    private static async Task<OpResult> DispatchAsync(byte[] payload, int sessions, CancellationToken ct)
    {
        var router = new AcpSessionRouter();
        var sinks = new BenchSessionSink[sessions];
        var chars = new long[sessions];
        for (var index = 0; index < sessions; index++)
        {
            var slot = index;
            var sessionId = string.Create(CultureInfo.InvariantCulture, $"sess-{index + 1}");
            var mapper = new AcpSegmentMapper
            {
                SegmentReady = segment =>
                {
                    foreach (var block in segment.Content)
                    {
                        if (block is Forge.Abstractions.TextBlock text)
                        {
                            chars[slot] += text.Text.Length;
                        }
                        else if (block is Forge.Abstractions.ThinkingBlock thinking)
                        {
                            chars[slot] += thinking.Text.Length;
                        }
                    }
                },
            };
            var sink = new BenchSessionSink(mapper);
            sinks[index] = sink;
            router.Add(sessionId, sink);
        }

        await using var transport = new AcpJsonRpcTransport(Stream.Null);
        transport.Message = message => router.TryDispatchUpdate(message.Params);

        using var input = new MemoryStream(payload, writable: false);
        await AcpLinePump.ReadAsync(input, transport.Accept, ct).ConfigureAwait(false);
        var dispatched = 0;
        foreach (var sink in sinks)
        {
            dispatched += sink.Dispatched;
            sink.Mapper.OnPromptEnded();
        }

        var total = chars.Sum();
        return new OpResult(
            Items: dispatched,
            Signature: total,
            Observation: $"sessions={sessions} frames={dispatched} chars={total}");
    }

    private sealed class BenchSessionSink(AcpSegmentMapper mapper) : IAcpSessionSink
    {
        public AcpSegmentMapper Mapper { get; } = mapper;

        public int Dispatched { get; private set; }

        public void OnUpdate(JsonElement parameters)
        {
            Dispatched++;
            Mapper.OnUpdate(parameters);
        }

        public Task AnswerPermissionAsync(AcpClient client, AcpServerMessage message, AcpRequestId requestId) => Task.CompletedTask;

        public void OnClientLost(string reason)
        {
        }
    }

    private static double NanosPerFrame(Measurement measurement) => measurement.P50Ms * 1_000_000 / Math.Max(1, FrameCount);
    private static BenchScenario AcpTransportWrite()
    {
        return new BenchScenario(
            "protocol.acp.transport-write",
            "protocol",
            Heavy: false,
            PrepareAsync: _ => Task.FromResult(new BenchCase
            {
                Iterations = 40,
                Run = async ct =>
                {
                    await using var transport = new AcpJsonRpcTransport(Stream.Null);
                    for (var i = 0; i < FrameCount; i++)
                    {
                        await transport.NotifyAsync(
                            "session/update",
                            writer =>
                            {
                                writer.WriteStartObject();
                                writer.WriteString("sessionId", "sess-1");
                                writer.WriteNumber("seq", i);
                                writer.WriteEndObject();
                            },
                            ct).ConfigureAwait(false);
                    }

                    return new OpResult(
                        Items: FrameCount,
                        Signature: FrameCount,
                        Observation: $"frames={FrameCount}");
                },
            }));
    }
}