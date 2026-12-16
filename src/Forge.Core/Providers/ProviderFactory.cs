using Forge.Abstractions;

namespace Forge.Core.Providers;

public static class ProviderFactory
{
    public const string OpenAiCompatibleKind = "openai-compatible";

    public const string AnthropicKind = "anthropic";

    public const string OpenAiResponsesKind = "openai-responses";

    public const string GoogleGeminiKind = "google-gemini";

    /// <summary>
    /// The loop-owning ACP provider kind (see <c>forge-acp</c>): the agent runs its own loop, so this factory builds no HTTP
    /// provider for it - the App supplies the ACP provider through the host's <c>Providers</c> closure instead.
    /// </summary>
    public const string AcpKind = ProviderKinds.Acp;

    public static IChatProvider Create(ProviderConfig config, HttpClient httpClient) =>
        Create(config, httpClient, ProviderOptions.Default);

    /// <summary>Creates the provider for <paramref name="config"/>; <paramref name="options"/> carries the optional wire switches.</summary>
    public static IChatProvider Create(ProviderConfig config, HttpClient httpClient, ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);

        if (httpClient.Timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentException(
                $"The HttpClient timeout ({httpClient.Timeout}) also covers the streamed response body and would abort long streams without a retry. "
                    + $"Use {nameof(ProviderHttpClient)}.{nameof(ProviderHttpClient.Create)}() (Timeout.InfiniteTimeSpan) and rely on the provider idle timeout instead.",
                nameof(httpClient));
        }

        return config.Kind?.Trim().ToLowerInvariant() switch
        {
            OpenAiCompatibleKind => new OpenAiCompatibleProvider(config, httpClient, options: options),
            AnthropicKind => new AnthropicProvider(config, httpClient, options: options),
            OpenAiResponsesKind => new OpenAiResponsesProvider(config, httpClient, options: options),
            GoogleGeminiKind => new GoogleProvider(config, httpClient, options: options),
            _ => throw new ArgumentException(
                $"Unsupported provider kind '{config.Kind}'; expected '{OpenAiCompatibleKind}', '{AnthropicKind}', '{OpenAiResponsesKind}' or '{GoogleGeminiKind}'.",
                nameof(config)),
        };
    }
}
