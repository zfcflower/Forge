using System.Threading.Channels;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Destination for the events of one agent run; the host backs it with a channel.</summary>
public interface IAgentEventSink
{
    void Emit(AgentEvent value);
}

/// <summary>
/// A user interjection (see <see cref="AgentInstance.Interject(IReadOnlyList{ContentBlock})"/>) was handed to the agent as a
/// user message. <see cref="Text"/> is the typed part only (empty for an attachment-only interjection);
/// <see cref="Attachments"/> are the interjection's attachments, the same block instances the caller passed in, so the UI
/// can tell two attachment-only interjections apart by reference. Synthetic receipts keep their kind and source so the UI
/// does not present harness input as the user's own words.
/// </summary>
public sealed record AgentInterjected(
    string AgentId,
    string Text,
    DateTimeOffset At,
    IReadOnlyList<ContentBlock> Attachments,
    MessageKind Kind,
    string? Source)
    : AgentEvent(AgentId)
{
    /// <summary>The synthetic message's short label, when it carries one.</summary>
    public string? Description { get; init; }
}

internal sealed class ChannelEventSink(ChannelWriter<AgentEvent> writer) : IAgentEventSink
{
    public void Emit(AgentEvent value) => writer.TryWrite(value);
}

/// <summary>
/// The sink of a run that outlives the turn which started it (every <c>spawn_agent</c> does). Such a run's events belong to
/// the <b>session</b>, not to the turn: the starting turn's channel is completed when that turn ends, and a child usually
/// outlives it. So exactly one destination is picked, never both - the session's own sink when the host has one, the run's
/// sink only as the fallback for a host with no shell (a script, a test), which otherwise would see nothing.
/// <para>Delivery must stay exactly once: a terminal event processed twice loses the run's baseline on the second pass, and a
/// text delta has no run identity to de-duplicate by, so a consumer cannot defend itself.</para>
/// </summary>
internal sealed class SessionOwnedSink(IAgentEventSink run, Action<AgentEvent>? session) : IAgentEventSink
{
    public void Emit(AgentEvent value)
    {
        if (session is { } owned)
        {
            owned(value);
            return;
        }

        run.Emit(value);
    }
}

/// <summary>
/// Ambient pointer to the run currently on this execution context, so tools such as
/// <see cref="SpawnAgentTool"/> can reach the event sink, parent id and parallelism slot of the calling
/// agent.
/// </summary>
internal sealed class AgentScope
{
    private static readonly AsyncLocal<AgentScope?> Slot = new();

    private AgentScope(IAgentEventSink sink, string agentId, AgentInstance? instance, AgentSlot slot)
    {
        Sink = sink;
        AgentId = agentId;
        Instance = instance;
        Permit = slot;
    }

    public IAgentEventSink Sink { get; }

    public string AgentId { get; }

    public AgentInstance? Instance { get; }

    public AgentSlot Permit { get; }

    public static AgentScope? Current => Slot.Value;

    public static IDisposable Enter(IAgentEventSink sink, string agentId, AgentSlot slot) =>
        Enter(sink, agentId, instance: null, slot);

    public static IDisposable Enter(IAgentEventSink sink, AgentInstance instance, AgentSlot slot) =>
        Enter(sink, instance.Id, instance, slot);

    private static IDisposable Enter(IAgentEventSink sink, string agentId, AgentInstance? instance, AgentSlot slot)
    {
        var previous = Slot.Value;
        Slot.Value = new AgentScope(sink, agentId, instance, slot);
        return new Restore(previous);
    }

    private sealed class Restore(AgentScope? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}
