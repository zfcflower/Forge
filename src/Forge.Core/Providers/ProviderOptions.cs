namespace Forge.Core.Providers;

/// <summary>
/// Per-provider wire switches that are not part of <see cref="Forge.Abstractions.ProviderConfig"/>. Every member
/// defaults to the behaviour Forge had before the option existed.
/// </summary>
public sealed record ProviderOptions
{
    public static ProviderOptions Default { get; } = new();

    /// <summary>
    /// OpenAI-compatible only: send <c>prompt_cache_key</c> = <see cref="Forge.Abstractions.ChatRequest.CacheRoutingKey"/>.
    /// Off by default because strict endpoints may reject unknown fields; never sent to DeepSeek whatever the setting.
    /// </summary>
    public bool SendPromptCacheKey { get; init; }

    /// <summary>
    /// OpenAI-compatible, OpenAI only: send <c>prompt_cache_retention</c> (<c>in_memory</c> for the short lifetime, <c>24h</c> for the
    /// long one). Off by default: the values depend on the model, and a model that does not know the field answers 400.
    /// </summary>
    public bool SendPromptCacheRetention { get; init; }

    /// <summary>
    /// OpenAI-compatible, xAI only: send the conversation id header (<c>x-grok-conv-id</c>) that raises the automatic cache's hit rate.
    /// </summary>
    public bool SendConversationCacheHeader { get; init; }

    /// <summary>
    /// OpenAI-compatible, GitHub Copilot only: send <c>X-Interaction-Id</c>, the header its API keys the prompt cache on. Without it
    /// the cache barely hits for the Claude models Copilot serves.
    /// </summary>
    public bool SendInteractionId { get; init; }

    /// <summary>
    /// Compress JSON request bodies with <c>Content-Encoding: gzip</c>. Null uses OpenCode's default: gzip for the
    /// <c>opencode</c> and <c>opencode-go</c> providers on an <c>opencode.ai</c> HTTPS host, unless
    /// <c>FORGE_DISABLE_GZIP</c> is <c>1</c> or <c>true</c>. An explicit value overrides that default and the variable.
    /// </summary>
    public bool? RequestGzip { get; init; }

    /// <summary>
    /// The clock a provider reads when it turns a relative reset in a response header into an instant. Injectable so a caller
    /// can pin it; the system clock otherwise.
    /// </summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}
