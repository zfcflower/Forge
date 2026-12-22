using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forge.Core.Speech;

/// <summary>
/// The Chat Completions audio-input shape: the WAV travels as one base64 <c>input_audio</c> content part and the answer is
/// the first choice's message content, either a plain string or a list of text parts.
/// <para>
/// <c>input_audio.data</c> is a <c>data:audio/wav;base64,</c> Data URI and <c>input_audio.format</c> names the codec,
/// which is the shape Qwen-ASR's OpenAI-compatible endpoint documents (Audio input must be a URL or a Base64 Data URI;
/// see https://platform.qianwenai.com/docs/api-reference/speech-recognition/qwen-asr/api-reference).
/// </para>
/// </summary>
internal sealed class OpenAiChatAudioTranscriber(SpeechProviderConfig config, HttpClient http)
    : OpenAiSpeechTranscriber(config, http)
{
    protected override string EndpointPath => "/chat/completions";

    protected override HttpContent BuildContent(SpeechAudio audio)
    {
        var message = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonNode?[]
            {
                new JsonObject
                {
                    ["type"] = "input_audio",
                    ["input_audio"] = new JsonObject
                    {
                        ["data"] = "data:audio/wav;base64," + Convert.ToBase64String(audio.Wav),
                        ["format"] = "wav",
                    },
                },
            }),
        };
        var body = new JsonObject
        {
            ["model"] = Config.Model,
            ["messages"] = new JsonArray(new JsonNode?[] { message }),
            ["stream"] = false,
        };
        var language = Config.Language;
        if (!string.IsNullOrWhiteSpace(language))
        {
            body["asr_options"] = new JsonObject { ["language"] = language };
        }

        return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }

    protected override string Parse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var content = ContentOf(document.RootElement);
        var text = content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => Concatenated(content),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new SpeechTranscriptionException("the speech provider returned no transcription text", retryable: false);
        }

        return text;
    }

    /// <summary>The <c>choices[0].message.content</c> element, or an undefined element when the response has no such choice.</summary>
    private static JsonElement ContentOf(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("choices", out var choices)
        && choices.ValueKind == JsonValueKind.Array
        && choices.GetArrayLength() > 0
        && choices[0].ValueKind == JsonValueKind.Object
        && choices[0].TryGetProperty("message", out var message)
        && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content)
            ? content
            : default;

    private static string Concatenated(JsonElement parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("text", out var piece)
                && piece.ValueKind == JsonValueKind.String)
            {
                text.Append(piece.GetString());
            }
        }

        return text.ToString();
    }
}
