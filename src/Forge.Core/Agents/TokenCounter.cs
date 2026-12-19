using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Token estimate shared by the provider budget guard and the resource window.</summary>
public interface ITokenCounter
{
    int Count(IReadOnlyList<ChatMessage> messages);

    int Count(string text);
}

/// <summary>
/// OpenCode's <c>Token.estimate</c>: four UTF-16 characters per token for every script, rounded to nearest, with media by
/// kind (the same arithmetic compaction uses). The estimate only sizes a request before a provider reports real usage.
/// </summary>
public sealed class ApproximateTokenCounter : ITokenCounter
{
    public int Count(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        long total = 0;
        foreach (var message in messages)
        {
            total += CompactionTokens.EstimateMessage(message);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    public int Count(string text) => CompactionTokens.Count(text);

    /// <summary>
    /// The estimate for three texts taken as one - the answer <see cref="Count(string)"/> gives for their concatenation,
    /// without building the concatenation. A tool definition is three separately held strings (name, description, schema), and
    /// the resource window sizes every one of them on each refresh.
    /// </summary>
    public static int Count(string? first, string? second, string? third) =>
        CompactionTokens.CountLength((long)(first?.Length ?? 0) + (second?.Length ?? 0) + (third?.Length ?? 0));
}
