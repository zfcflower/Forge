using System.Text;
using System.Text.Json;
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

    public static IEnumerable<BenchScenario> Create()
    {
        yield return McpRpcEncode();
        yield return McpSseParse();
        yield return AcpPumpDispatch();
        yield return AcpPumpDispatchMultiSession();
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
    /// sessions gives every update. The baseline is one session on the same path (today's one-session-per-channel), so the
    /// row answers whether sharing the connection costs the per-update path anything.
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
                    // The extra allocation is per session, not per update: measured +1.8% at four sessions and +2.8% at five over the
                    // same 1000 frames, so it tracks the session count. 3% leaves room for that without hiding a per-update cost.
                    var noExtraAllocation = comparison.Implementation.AllocatedBytesPerOp <= baseline.AllocatedBytesPerOp * 1.03;
                    return new Verdict(
                        $"{SharedSessions} sessions on one connection dispatch each update no slower and with no more allocation than one session",
                        $"{NanosPerFrame(comparison.Implementation):F0} ns/frame vs {NanosPerFrame(baseline):F0} ns/frame, "
                        + $"{comparison.Implementation.AllocatedBytesPerOp} B/op vs {baseline.AllocatedBytesPerOp} B/op, "
                        + $"chars {comparison.Implementation.Signature} vs {baseline.Signature}",
                        sameAnswer && withinLatency && noExtraAllocation);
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
            sb.Append("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"sess-")
                .Append((i % sessions) + 1)
                .Append("\",\"update\":{\"sessionUpdate\":\"")
                .Append(kind)
                .Append("\",\"content\":{\"type\":\"text\",\"text\":\"token-").Append(i).Append(" \"}}}}\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static async Task<OpResult> DispatchAsync(byte[] payload, int sessions, CancellationToken ct)
    {
        var mappers = new AcpSegmentMapper[sessions];
        var chars = new long[sessions];
        for (var index = 0; index < sessions; index++)
        {
            var slot = index;
            mappers[index] = new AcpSegmentMapper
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
        }

        await using var transport = new AcpJsonRpcTransport(Stream.Null);
        transport.Message = message =>
        {
            var slot = SessionSlot(message.Params, sessions);
            if (slot >= 0)
            {
                mappers[slot].OnUpdate(message.Params);
            }
        };

        using var input = new MemoryStream(payload, writable: false);
        await AcpLinePump.ReadAsync(input, transport.Accept, ct).ConfigureAwait(false);
        foreach (var mapper in mappers)
        {
            mapper.OnPromptEnded();
        }

        var total = chars.Sum();
        return new OpResult(
            Items: FrameCount,
            Signature: total,
            Observation: $"sessions={sessions} frames={FrameCount} chars={total}");
    }

    /// <summary>The mapper a <c>sessionId</c> of the form <c>sess-N</c> belongs to, or -1 when it names no session of this run.</summary>
    private static int SessionSlot(JsonElement parameters, int sessions)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("sessionId", out var element)
            || element.GetString() is not { Length: > 5 } id
            || id[4] != '-')
        {
            return -1;
        }

        var slot = id[5] - '1';
        return slot >= 0 && slot < sessions ? slot : -1;
    }

    private static double NanosPerFrame(Measurement measurement) => measurement.P50Ms * 1_000_000 / FrameCount;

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