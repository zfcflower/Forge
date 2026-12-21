using System.Text;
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

    public static IEnumerable<BenchScenario> Create()
    {
        yield return McpRpcEncode();
        yield return McpSseParse();
        yield return AcpPumpDispatch();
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
