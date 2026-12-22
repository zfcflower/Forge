using System.Net.Http.Headers;
using System.Text.Json;

namespace Forge.Core.Speech;

/// <summary>
/// OpenAI's <c>/audio/transcriptions</c> endpoint: the WAV is one multipart file part named <c>file</c>, the model and the
/// optional language are form fields, and the answer carries the transcribed text in <c>text</c>.
/// </summary>
internal sealed class OpenAiTranscriptionsTranscriber(SpeechProviderConfig config, HttpClient http)
    : OpenAiSpeechTranscriber(config, http)
{
    protected override string EndpointPath => "/audio/transcriptions";

    protected override HttpContent BuildContent(SpeechAudio audio)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio.Wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "audio.wav");
        form.Add(new StringContent(Config.Model), "model");
        var language = Config.Language;
        if (!string.IsNullOrWhiteSpace(language))
        {
            form.Add(new StringContent(language), "language");
        }

        return form;
    }

    protected override string Parse(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("text", out var text)
            || text.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(text.GetString()))
        {
            throw new SpeechTranscriptionException("the speech provider returned no transcription text", retryable: false);
        }

        return text.GetString()!;
    }
}
