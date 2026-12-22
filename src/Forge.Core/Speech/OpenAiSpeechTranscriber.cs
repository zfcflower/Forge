using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Forge.Core.Speech;

/// <summary>
/// Shared plumbing of the OpenAI-compatible speech adapters: the endpoint under the configured base URL, the bearer header
/// when a key is set, validation ahead of any request, and the one mapping from an HTTP answer to
/// <see cref="SpeechTranscriptionException"/>.
/// </summary>
internal abstract class OpenAiSpeechTranscriber(SpeechProviderConfig config, HttpClient http) : ISpeechTranscriber
{
    /// <summary>How much of an error body the failure message repeats: enough to act on, short enough to show.</summary>
    private const int BodySnippetLength = 300;

    protected SpeechProviderConfig Config { get; } = config;

    protected HttpClient Http { get; } = http;

    /// <summary>The endpoint path appended to the trimmed base URL.</summary>
    protected abstract string EndpointPath { get; }

    public async Task<string> TranscribeAsync(SpeechAudio audio, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audio);
        Validate();

        var (status, body) = await PostAsync(audio, ct).ConfigureAwait(false);
        if ((int)status is < 200 or > 299)
        {
            throw Refusal(status, body);
        }

        try
        {
            return Parse(body);
        }
        catch (JsonException exception)
        {
            throw new SpeechTranscriptionException(
                "the speech provider returned a response that is not JSON",
                retryable: false,
                exception);
        }
    }

    /// <summary>The request body for one recording: the multipart file part or the JSON audio message.</summary>
    protected abstract HttpContent BuildContent(SpeechAudio audio);

    /// <summary>The text in a successful response body; throws <see cref="SpeechTranscriptionException"/> when it has none.</summary>
    protected abstract string Parse(string body);

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Config.BaseUrl))
        {
            throw new SpeechTranscriptionException("the speech provider base URL is not configured", retryable: false);
        }

        if (string.IsNullOrWhiteSpace(Config.Model))
        {
            throw new SpeechTranscriptionException("the speech provider model is not configured", retryable: false);
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(SpeechAudio audio, CancellationToken ct)
    {
        using var request = BuildRequest(audio);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (response.StatusCode, body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new SpeechTranscriptionException(
                "the speech provider request failed: " + exception.Message,
                retryable: true,
                exception);
        }
    }

    private HttpRequestMessage BuildRequest(SpeechAudio audio)
    {
        var url = Config.BaseUrl.Trim().TrimEnd('/') + EndpointPath;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint))
        {
            throw new SpeechTranscriptionException("the speech provider base URL is not an absolute URL: " + Config.BaseUrl, retryable: false);
        }

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = BuildContent(audio),
        };
        var apiKey = Config.ApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        return request;
    }

    private static SpeechTranscriptionException Refusal(HttpStatusCode status, string body)
    {
        var code = (int)status;
        var snippet = body.Length <= BodySnippetLength ? body : body[..BodySnippetLength];
        return new SpeechTranscriptionException(
            $"the speech provider returned {code} {status}: {snippet}",
            retryable: code is 408 or 429 or >= 500 and <= 599);
    }
}
