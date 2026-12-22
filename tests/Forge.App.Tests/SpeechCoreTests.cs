using System.Net;
using System.Text;
using System.Text.Json;
using Forge.App.Providers;
using Forge.App.Speech;
using Forge.Core.Speech;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The speech layer's wire and storage contract: the two OpenAI-compatible transcription requests (multipart upload and
/// chat audio part), how a refused or truncated answer becomes a <see cref="SpeechTranscriptionException"/>, and the
/// <c>speech</c> section of <c>settings.json</c> with its key kept out of the file.
/// </summary>
public sealed class SpeechCoreTests : IDisposable
{
    private static readonly byte[] Wav =
    [
        0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00,
        0x57, 0x41, 0x56, 0x45,
    ];

    private static readonly SpeechAudio Clip = new(Wav, 16_000, 1);

    private readonly string root = TempDirectories.Create("forge-speech-");

    public void Dispose() => TempDirectories.Delete(root);

    private sealed record Captured(string Method, string Url, string? Authorization, string ContentType, string Body);

    /// <summary>Answers every request with the canned response and keeps what the adapter sent.</summary>
    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Captured(
                request.Method.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.ToString() ?? string.Empty,
                body));
            return answer();
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static SpeechProviderConfig Config(SpeechProtocol protocol, string? language = null, string apiKey = "sk-speech") =>
        new(protocol, "https://speech.example/v1/", apiKey, "whisper-1", language);

    /// <summary>A settings file and its secret store in a directory of this test alone, so no other test's secret is visible.</summary>
    private (SpeechSettingsStore Store, ProviderSecretStore Secrets, string SettingsPath) CreateStore(string name, string? settingsJson = null)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "settings.json");
        if (settingsJson is not null)
        {
            File.WriteAllText(settingsPath, settingsJson);
        }

        var secrets = new ProviderSecretStore(directory);
        return (new SpeechSettingsStore(settingsPath, secrets), secrets, settingsPath);
    }

    [Fact]
    public async Task A_transcription_upload_carries_the_wav_as_a_multipart_file_and_returns_the_text_verbatim()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, """{"text":"你好"}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions, language: "zh"), new HttpClient(handler));

        var text = await transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken);

        Assert.Equal("你好", text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("https://speech.example/v1/audio/transcriptions", request.Url);
        Assert.Equal("Bearer sk-speech", request.Authorization);
        Assert.StartsWith("multipart/form-data", request.ContentType, StringComparison.Ordinal);
        Assert.Matches("""filename="?audio\.wav"?""", request.Body);
        Assert.Matches("""name="?file"?""", request.Body);
        Assert.Contains("audio/wav", request.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Matches("""name="?model"?""", request.Body);
        Assert.Contains("whisper-1", request.Body, StringComparison.Ordinal);
        Assert.Matches("""name="?language"?""", request.Body);
        Assert.Contains("zh", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transcription_without_a_language_sends_no_language_field()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, """{"text":"hello"}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        Assert.Equal("hello", await transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("language", Assert.Single(handler.Requests).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_chat_audio_request_embeds_the_wav_as_base64_and_reads_a_string_content()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, """{"choices":[{"message":{"content":"你好"}}]}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiChatAudio, language: "zh"), new HttpClient(handler));

        var text = await transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken);

        Assert.Equal("你好", text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("https://speech.example/v1/chat/completions", request.Url);
        Assert.Equal("Bearer sk-speech", request.Authorization);
        Assert.StartsWith("application/json", request.ContentType, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.Equal("whisper-1", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("zh", root.GetProperty("asr_options").GetProperty("language").GetString());
        var message = root.GetProperty("messages")[0];
        Assert.Equal("user", message.GetProperty("role").GetString());
        var part = message.GetProperty("content")[0];
        Assert.Equal("input_audio", part.GetProperty("type").GetString());
        var data = part.GetProperty("input_audio").GetProperty("data").GetString()!;
        const string Prefix = "data:audio/wav;base64,";
        Assert.StartsWith(Prefix, data, StringComparison.Ordinal);
        Assert.Equal(Wav, Convert.FromBase64String(data[Prefix.Length..]));
        Assert.Equal("wav", part.GetProperty("input_audio").GetProperty("format").GetString());
    }

    [Fact]
    public async Task A_chat_audio_array_content_is_concatenated_and_a_missing_language_omits_asr_options()
    {
        var handler = new Handler(() => Answer(
            HttpStatusCode.OK,
            """{"choices":[{"message":{"content":[{"type":"text","text":"你"},{"type":"audio"},{"type":"text","text":"好"}]}}]}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiChatAudio), new HttpClient(handler));

        Assert.Equal("你好", await transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));
        using var document = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.False(document.RootElement.TryGetProperty("asr_options", out _));
    }

    [Fact]
    public async Task An_unauthorized_answer_is_a_non_retryable_failure_naming_the_status_and_body()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("401", failure.Message, StringComparison.Ordinal);
        Assert.Contains("bad key", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_error_is_a_retryable_failure()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.ServiceUnavailable, "busy"));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiChatAudio), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.True(failure.Retryable);
        Assert.Contains("503", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_without_a_choice_is_a_non_retryable_failure()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, """{"choices":[]}"""));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiChatAudio), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("speech provider", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_error_message_repeats_at_most_the_first_300_characters_of_the_body()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.InternalServerError, new string('x', 400) + "TAIL"));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.Contains(new string('x', 300), failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "whisper-1", "base URL")]
    [InlineData("https://speech.example/v1", " ", "model")]
    public async Task A_transcriber_without_a_base_url_or_model_refuses_before_sending_anything(
        string baseUrl,
        string model,
        string missing)
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, """{"text":"never"}"""));
        var transcriber = SpeechTranscribers.Create(
            new SpeechProviderConfig(SpeechProtocol.OpenAiTranscriptions, baseUrl, "sk", model),
            new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("speech provider", failure.Message, StringComparison.Ordinal);
        Assert.Contains(missing, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Speech_settings_round_trip_and_preserve_the_other_sections()
    {
        var (store, secrets, settingsPath) = CreateStore(
            "round-trip",
            """{"providers":{"version":1},"network":{"dns":"system"},"future":"kept"}""");
        var settings = new SpeechSettings(
            SpeechProtocol.OpenAiChatAudio,
            "https://speech.example/v1",
            "whisper-1",
            "zh",
            "Built-in Microphone");

        store.Save(settings, "sk-speech-secret");

        Assert.Equal(settings, store.Load());
        Assert.Equal("sk-speech-secret", store.LoadApiKey());
        Assert.Equal("sk-speech-secret", secrets.Get(SpeechSettingsStore.SecretReference));
        Assert.Null(store.Problem);
        var json = File.ReadAllText(settingsPath);
        Assert.DoesNotContain("sk-speech-secret", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        var rootElement = document.RootElement;
        var section = rootElement.GetProperty("speech");
        Assert.Equal("openai-chat-audio", section.GetProperty("protocol").GetString());
        Assert.Equal("https://speech.example/v1", section.GetProperty("baseUrl").GetString());
        Assert.Equal("whisper-1", section.GetProperty("model").GetString());
        Assert.Equal("zh", section.GetProperty("language").GetString());
        Assert.Equal("Built-in Microphone", section.GetProperty("microphoneDevice").GetString());
        Assert.Equal(1, rootElement.GetProperty("providers").GetProperty("version").GetInt32());
        Assert.Equal("system", rootElement.GetProperty("network").GetProperty("dns").GetString());
        Assert.Equal("kept", rootElement.GetProperty("future").GetString());

        // Saving without a key leaves the stored secret alone.
        store.Save(settings with { MicrophoneDevice = "Other" }, null);
        Assert.Equal("sk-speech-secret", store.LoadApiKey());
        Assert.Equal("Other", store.Load()!.MicrophoneDevice);
    }

    [Fact]
    public void Saving_a_speech_config_omits_empty_fields_and_an_empty_one_removes_only_the_section()
    {
        var (store, _, settingsPath) = CreateStore("partial", """{"providers":{"version":1}}""");

        store.Save(new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "whisper-1", null, null), null);

        var saved = File.ReadAllText(settingsPath);
        Assert.DoesNotContain("language", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("microphoneDevice", saved, StringComparison.Ordinal);
        Assert.Equal(
            new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "whisper-1", null, null),
            store.Load());

        store.Save(new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, " ", "", null, null), "");

        Assert.Null(store.Load());
        Assert.Null(store.Problem);
        using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
        Assert.False(document.RootElement.TryGetProperty("speech", out _));
        Assert.Equal(1, document.RootElement.GetProperty("providers").GetProperty("version").GetInt32());
    }

    [Fact]
    public void A_settings_file_without_a_speech_section_loads_as_nothing_without_a_problem()
    {
        var (store, _, _) = CreateStore("absent", """{"providers":{"version":1}}""");

        Assert.Null(store.Load());
        Assert.Null(store.Problem);
    }

    [Fact]
    public void A_damaged_settings_file_reads_as_no_speech_with_a_stated_problem()
    {
        var (store, _, _) = CreateStore("broken", "{ not json");

        Assert.Null(store.Load());
        Assert.NotNull(store.Problem);
    }

    [Fact]
    public void An_unrecognised_speech_protocol_makes_the_section_unusable()
    {
        var (store, _, _) = CreateStore(
            "protocol",
            """{"speech":{"protocol":"whisper-x","baseUrl":"https://speech.example/v1","model":"whisper-1"}}""");

        Assert.Null(store.Load());
        Assert.NotNull(store.Problem);
    }

    [Fact]
    public void The_provider_config_needs_the_base_url_model_and_stored_key()
    {
        var (store, _, _) = CreateStore("provider");
        var settings = new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "whisper-1", "zh", null);

        store.Save(settings, null);
        Assert.Null(store.ToProviderConfig());

        store.Save(settings, "sk-key");
        Assert.Equal(
            new SpeechProviderConfig(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "sk-key", "whisper-1", "zh"),
            store.ToProviderConfig());
    }

    [Fact]
    public void Saving_preserves_unknown_fields_inside_the_speech_section()
    {
        var (store, _, settingsPath) = CreateStore(
            "speech-future",
            """{"speech":{"protocol":"openai-transcriptions","baseUrl":"https://speech.example/v1","model":"whisper-1","futureField":42}}""");

        store.Save(new SpeechSettings(SpeechProtocol.OpenAiChatAudio, "https://speech.example/v2", "qwen3-asr-flash", null, null), null);

        using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
        var section = document.RootElement.GetProperty("speech");
        Assert.Equal(42, section.GetProperty("futureField").GetInt32());
        Assert.Equal("openai-chat-audio", section.GetProperty("protocol").GetString());
        Assert.Equal("https://speech.example/v2", section.GetProperty("baseUrl").GetString());
        Assert.Equal("qwen3-asr-flash", section.GetProperty("model").GetString());
    }

    [Fact]
    public void A_whitespace_only_key_is_not_stored_and_leaves_the_previous_key_in_place()
    {
        var (store, _, _) = CreateStore("blank-key");
        var settings = new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "whisper-1", null, null);

        store.Save(settings, "sk-first");
        store.Save(settings, "   ");

        Assert.Equal("sk-first", store.LoadApiKey());
    }

    [Fact]
    public async Task A_transport_failure_is_a_retryable_failure()
    {
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(new ThrowingHandler()));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.True(failure.Retryable);
        Assert.Contains("request failed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_successful_answer_that_is_not_json_is_a_non_retryable_failure()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, "not json"));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("not JSON", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"text":""}""")]
    public async Task A_transcription_answer_without_text_is_a_non_retryable_failure(string body)
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, body));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("no transcription text", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":""}}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"   "}}]}""")]
    public async Task A_chat_audio_answer_without_text_is_a_non_retryable_failure(string body)
    {
        var handler = new Handler(() => Answer(HttpStatusCode.OK, body));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiChatAudio), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.False(failure.Retryable);
        Assert.Contains("no transcription text", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rate_limited_answer_is_a_retryable_failure()
    {
        var handler = new Handler(() => Answer(HttpStatusCode.TooManyRequests, "slow down"));
        var transcriber = SpeechTranscribers.Create(Config(SpeechProtocol.OpenAiTranscriptions), new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<SpeechTranscriptionException>(
            () => transcriber.TranscribeAsync(Clip, TestContext.Current.CancellationToken));

        Assert.True(failure.Retryable);
        Assert.Contains("429", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Fails every request at the transport layer, the way a refused connection or a reset does.</summary>
    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
    }
}
