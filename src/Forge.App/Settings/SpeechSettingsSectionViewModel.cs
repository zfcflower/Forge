using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Preferences;
using Forge.App.Speech;
using Forge.App.ViewModels;
using Forge.Core.Speech;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>One entry of the microphone picker; <see cref="Id"/> is null for the system default microphone.</summary>
internal sealed record SpeechMicrophoneOption(string? Id, string Label);

/// <summary>
/// The <c>speech</c> settings section (<see cref="SettingsSectionIds.Speech"/>): the one speech provider (protocol, base
/// URL, API key, model, language), the microphone speech input records from, and a level test that captures from that
/// microphone without leaving the page.
/// <para>
/// Edits are written by <see cref="SaveCommand"/> alone, so a half-typed endpoint never reaches <c>settings.json</c>; the
/// key goes to the encrypted secret store and is never read back into the box, and an empty box on save leaves the stored
/// key untouched. <see cref="Reload"/> is the one load path — the settings page calls it when the section is shown — and
/// it also re-reads the microphone list, so a device plugged in since the page was built appears without a restart.
/// </para>
/// <para>
/// The level test owns the only recorder the page creates: it is built from the injected factory (the shell's own
/// <see cref="SoundFlowSpeechRecorder"/> unless a test hands in another), it is always aborted rather than stopped, so no
/// WAV is produced and no provider is ever reached, and it is released when the test stops, when the section is disposed
/// and when the view leaves the window.
/// </para>
/// </summary>
internal sealed class SpeechSettingsSectionViewModel : ObservableObject, IDisposable, IReloadableSettingsSection
{
    /// <summary>What a section without a stored <c>speech</c> node shows: transcriptions, no endpoint, the default mic.</summary>
    private static readonly SpeechSettings Defaults = new(
        SpeechProtocol.OpenAiTranscriptions,
        string.Empty,
        string.Empty,
        null,
        null);

    private readonly SpeechSettingsStore store;
    private readonly Func<ISpeechRecorder> recorderFactory;

    /// <summary>The thread the section was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    private SpeechProtocol protocol = SpeechProtocol.OpenAiTranscriptions;
    private string baseUrl = string.Empty;
    private string apiKeyText = string.Empty;
    private string model = string.Empty;
    private string language = string.Empty;
    private bool hasStoredKey;
    private string rawProblem = string.Empty;

    private SpeechMicrophoneOption[] microphones;
    private SpeechMicrophoneOption selectedMicrophone;

    private ISpeechRecorder? testRecorder;
    private Action<float>? testLevelChanged;
    private int testGeneration;
    private bool isTesting;
    private double testLevel;
    private string testErrorText = string.Empty;
    private bool disposed;

    public SpeechSettingsSectionViewModel(SpeechSettingsStore store, Func<ISpeechRecorder>? recorderFactory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        this.recorderFactory = recorderFactory ?? (static () => new SoundFlowSpeechRecorder());

        // The microphone list starts at the system default alone: the devices are read when the section is shown, so
        // building the composition root never initialises the audio engine.
        microphones = [SystemMicrophone()];
        selectedMicrophone = microphones[0];
        SaveCommand = new AsyncRelayCommand(
            _ => SaveAsync(),
            onError: exception => AppLogs.Speech.ZLogError($"saving the speech settings failed: {exception.Message}"));
        ToggleTestCommand = new AsyncRelayCommand(
            _ => ToggleTestAsync(),
            onError: exception => AppLogs.Speech.ZLogError($"the microphone test failed: {exception.Message}"));
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        ApplyStore();
    }

    /// <summary>Writes the edited settings (and the typed key, when there is one) through the store.</summary>
    public AsyncRelayCommand SaveCommand { get; }

    /// <summary>Starts the microphone level test, or stops the capture it started.</summary>
    public AsyncRelayCommand ToggleTestCommand { get; }

    /// <summary>True while the section edits the transcription protocol (<c>/audio/transcriptions</c>).</summary>
    public bool IsTranscriptionsProtocol
    {
        get => protocol == SpeechProtocol.OpenAiTranscriptions;
        set
        {
            if (!value || protocol == SpeechProtocol.OpenAiTranscriptions)
            {
                return;
            }

            protocol = SpeechProtocol.OpenAiTranscriptions;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsChatAudioProtocol));
        }
    }

    /// <summary>True while the section edits the chat-audio protocol (<c>/chat/completions</c>).</summary>
    public bool IsChatAudioProtocol
    {
        get => protocol == SpeechProtocol.OpenAiChatAudio;
        set
        {
            if (!value || protocol == SpeechProtocol.OpenAiChatAudio)
            {
                return;
            }

            protocol = SpeechProtocol.OpenAiChatAudio;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTranscriptionsProtocol));
        }
    }

    /// <summary>The endpoint both protocols hang their path on; empty until saved.</summary>
    public string BaseUrl
    {
        get => baseUrl;
        set => Set(ref baseUrl, value ?? string.Empty);
    }

    /// <summary>The key the user just typed. Empty after a save; the stored key is never read into it.</summary>
    public string ApiKeyText
    {
        get => apiKeyText;
        set => Set(ref apiKeyText, value ?? string.Empty);
    }

    /// <summary>Whether the secret store already holds a key for speech, so the page can say so without showing it.</summary>
    public bool HasStoredKey => hasStoredKey;

    public string Model
    {
        get => model;
        set => Set(ref model, value ?? string.Empty);
    }

    /// <summary>The BCP-47 tag the provider is asked to expect; empty means the provider decides.</summary>
    public string Language
    {
        get => language;
        set => Set(ref language, value ?? string.Empty);
    }

    /// <summary>The microphones the picker offers: the system default first, then every capture device of this machine.</summary>
    public IReadOnlyList<SpeechMicrophoneOption> Microphones => microphones;

    /// <summary>The microphone speech input records from; the system default when nothing else is chosen.</summary>
    public SpeechMicrophoneOption SelectedMicrophone
    {
        get => selectedMicrophone;
        set
        {
            if (value is null || string.Equals(value.Id, selectedMicrophone.Id, StringComparison.Ordinal))
            {
                return;
            }

            selectedMicrophone = value;
            OnPropertyChanged();
        }
    }

    /// <summary>True while the level test is capturing from <see cref="SelectedMicrophone"/>.</summary>
    public bool IsTesting => isTesting;

    /// <summary>The test button's caption: the same button starts the capture and stops the one it started.</summary>
    public string TestButtonText => isTesting ? SpeechStrings.SpeechSettingsTestStop : SpeechStrings.SpeechSettingsTest;

    /// <summary>The recorder's last peak level of the test capture, 0 to 1.</summary>
    public double TestLevel => testLevel;

    /// <summary>Why the level test could not start, in words the user can read; empty when it did not fail.</summary>
    public string TestErrorText => testErrorText;

    public bool HasTestError => testErrorText.Length > 0;

    /// <summary>The store's load or save problem, localized; empty when there is none.</summary>
    public string Problem => rawProblem.Length == 0 ? string.Empty : SpeechStrings.SpeechSettingsProblem(rawProblem);

    public bool HasProblem => rawProblem.Length > 0;

    /// <summary>
    /// Re-reads the stored settings, the stored key and the microphone list. The settings page calls this when the section
    /// is shown, so a hand edit of <c>settings.json</c> or a microphone plugged in since the page was built is picked up.
    /// A running level test belongs to the previous list and is stopped first.
    /// </summary>
    public void Reload()
    {
        if (disposed)
        {
            return;
        }

        _ = ObserveReloadAsync(ReloadAsync());

        static async Task ObserveReloadAsync(Task reload)
        {
            try
            {
                await reload.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Speech.ZLogWarning($"reloading the speech settings failed: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The asynchronous half of <see cref="Reload"/>: the settings file, the secret store and the capture-device list are
    /// read on the thread pool (the device list constructs the audio engine), and the result is applied on the UI thread.
    /// Stops a running level test first: it belongs to the microphone list being replaced.
    /// </summary>
    internal async Task ReloadAsync()
    {
        if (disposed)
        {
            return;
        }

        StopTest();
        var (stored, problem, hasKey, devices) = await Task.Run(() =>
        {
            var settings = store.Load() ?? Defaults;
            var storeProblem = store.Problem ?? string.Empty;
            var storedKey = store.LoadApiKey() is not null;
            return (settings, storeProblem, storedKey, BuildMicrophones());
        }).ConfigureAwait(true);

        if (disposed)
        {
            return;
        }

        microphones = devices;
        OnPropertyChanged(nameof(Microphones));
        ApplyStored(stored, problem, hasKey);
    }

    /// <summary>
    /// Writes the edited settings and the typed key (when there is one) on the thread pool, so the UI thread never holds
    /// the settings file's mutex, then clears the key box and reports what the store made of the write.
    /// </summary>
    public async Task SaveAsync()
    {
        if (disposed)
        {
            return;
        }

        var settings = new SpeechSettings(protocol, baseUrl, model, language, selectedMicrophone.Id);
        var typedKey = apiKeyText.Trim();
        string? apiKey = typedKey.Length == 0 ? null : typedKey;

        try
        {
            await Task.Run(() => store.Save(settings, apiKey)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The store writes the key before the file, so a failed file write can still have stored it: keep the hint
            // and the box agreeing with the store while the problem line reports the failed write.
            RefreshStoredKeyFromStore();
            SetProblem(exception.Message);
            return;
        }

        if (disposed)
        {
            return;
        }

        if (apiKey is not null)
        {
            // The key has moved into the encrypted store: the box keeps nothing, and the hint takes over.
            apiKeyText = string.Empty;
            OnPropertyChanged(nameof(ApiKeyText));
            hasStoredKey = true;
            OnPropertyChanged(nameof(HasStoredKey));
        }

        SetProblem(store.Problem ?? string.Empty);
    }

    /// <summary>
    /// Starts capturing from the chosen microphone for the level test, or stops the capture it started. The recorder is
    /// only ever aborted, never stopped into a WAV: the test reports a level and produces no audio to transcribe.
    /// </summary>
    public async Task ToggleTestAsync()
    {
        if (disposed)
        {
            return;
        }

        if (testRecorder is not null)
        {
            StopTest();
            return;
        }

        var recorder = recorderFactory();
        var generation = ++testGeneration;
        var levelChanged = new Action<float>(value =>
        {
            var level = Math.Clamp(value, 0f, 1f);
            PostToUi(() => ApplyTestLevel(generation, level));
        });
        recorder.LevelChanged += levelChanged;
        testRecorder = recorder;
        testLevelChanged = levelChanged;
        SetTestError(string.Empty);
        SetTestLevel(0d);

        try
        {
            // Opening the device constructs the audio engine; keep that off the UI thread.
            await Task.Run(() => recorder.StartAsync(selectedMicrophone.Id)).ConfigureAwait(true);
        }
        catch (SpeechRecordingException exception)
        {
            FailTest(recorder, levelChanged, exception.Message);
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"starting the microphone test failed: {exception.Message}");
            FailTest(recorder, levelChanged, exception.Message);
            return;
        }

        if (!ReferenceEquals(testRecorder, recorder))
        {
            // Stopped (or the section disposed) while the microphone was still opening: whoever cleared the field has
            // already released the recorder, so the test must not revive the capture.
            return;
        }

        SetTesting(true);
    }

    /// <summary>Stops the level test if it is capturing: the recorder is aborted and released, and the level falls to 0.</summary>
    public void StopTest()
    {
        var recorder = testRecorder;
        if (recorder is null)
        {
            return;
        }

        testRecorder = null;
        var levelChanged = testLevelChanged;
        testLevelChanged = null;
        testGeneration++;
        ReleaseRecorder(recorder, levelChanged);
        SetTesting(false);
        SetTestLevel(0d);
    }

    /// <summary>Cancels any running test capture and drops the language subscription.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        StopTest();
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>Fills every field from the store; no stored config leaves the page at its defaults.</summary>
    private void ApplyStore()
    {
        var stored = store.Load() ?? Defaults;

        // Read after the load, so a damaged settings.json that fell back to the defaults is still reported.
        ApplyStored(stored, store.Problem ?? string.Empty, store.LoadApiKey() is not null);
    }

    /// <summary>Applies one loaded snapshot to the bound fields and notifies every one of them.</summary>
    private void ApplyStored(SpeechSettings stored, string problem, bool hasKey)
    {
        protocol = stored.Protocol;
        baseUrl = stored.BaseUrl;
        model = stored.Model;
        language = stored.Language ?? string.Empty;
        apiKeyText = string.Empty;
        hasStoredKey = hasKey;
        rawProblem = problem;
        selectedMicrophone = MicrophoneOf(stored.MicrophoneDevice);

        OnPropertyChanged(nameof(IsTranscriptionsProtocol));
        OnPropertyChanged(nameof(IsChatAudioProtocol));
        OnPropertyChanged(nameof(BaseUrl));
        OnPropertyChanged(nameof(ApiKeyText));
        OnPropertyChanged(nameof(HasStoredKey));
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(SelectedMicrophone));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(HasProblem));
    }

    private void ApplyTestLevel(int generation, float level)
    {
        if (disposed || generation != testGeneration || testRecorder is null)
        {
            return;
        }

        SetTestLevel(level);
    }

    /// <summary>
    /// Releases a recorder that failed to open. Only the recorder the test still holds is released and reported: a
    /// failure that arrives after a stop or a dispose belongs to a capture the page has already dropped.
    /// </summary>
    private void FailTest(ISpeechRecorder recorder, Action<float> levelChanged, string message)
    {
        if (!ReferenceEquals(testRecorder, recorder))
        {
            return;
        }

        testRecorder = null;
        testLevelChanged = null;
        testGeneration++;
        ReleaseRecorder(recorder, levelChanged);
        SetTesting(false);
        SetTestLevel(0d);
        SetTestError(message);
    }

    private static void ReleaseRecorder(ISpeechRecorder recorder, Action<float>? levelChanged)
    {
        if (levelChanged is not null)
        {
            recorder.LevelChanged -= levelChanged;
        }

        try
        {
            recorder.Abort();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"stopping the microphone test failed: {exception.Message}");
        }

        try
        {
            recorder.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"releasing the microphone test recorder failed: {exception.Message}");
        }
    }

    private static SpeechMicrophoneOption SystemMicrophone() => new(null, SpeechStrings.SpeechSettingsMicrophoneSystem);

    /// <summary>Re-reads whether a key is stored, so a failed save cannot leave the hint disagreeing with the store.</summary>
    private void RefreshStoredKeyFromStore()
    {
        var stored = store.LoadApiKey() is not null;
        if (stored == hasStoredKey)
        {
            return;
        }

        hasStoredKey = stored;
        OnPropertyChanged(nameof(HasStoredKey));
    }

    private static SpeechMicrophoneOption[] BuildMicrophones()
    {
        var devices = SoundFlowSpeechRecorder.Devices();
        var options = new SpeechMicrophoneOption[devices.Count + 1];
        options[0] = SystemMicrophone();
        for (var index = 0; index < devices.Count; index++)
        {
            options[index + 1] = new SpeechMicrophoneOption(devices[index].Id, devices[index].Name);
        }

        return options;
    }

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>
    /// The picker entry for a stored device. A device this machine no longer offers falls back to the system default,
    /// exactly as the recorder itself falls back when asked for an id it cannot find.
    /// </summary>
    private SpeechMicrophoneOption MicrophoneOf(string? id) =>
        Array.Find(microphones, option => string.Equals(option.Id, id, StringComparison.Ordinal)) ?? microphones[0];

    private void SetTesting(bool value)
    {
        if (isTesting == value)
        {
            return;
        }

        isTesting = value;
        OnPropertyChanged(nameof(IsTesting));
        OnPropertyChanged(nameof(TestButtonText));
    }

    private void SetTestLevel(double value)
    {
        if (testLevel.Equals(value))
        {
            return;
        }

        testLevel = value;
        OnPropertyChanged(nameof(TestLevel));
    }

    private void SetTestError(string value)
    {
        if (string.Equals(testErrorText, value, StringComparison.Ordinal))
        {
            return;
        }

        testErrorText = value;
        OnPropertyChanged(nameof(TestErrorText));
        OnPropertyChanged(nameof(HasTestError));
    }

    private void SetProblem(string value)
    {
        if (string.Equals(rawProblem, value, StringComparison.Ordinal))
        {
            return;
        }

        rawProblem = value;
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(HasProblem));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a page that is gone: the picker's labels are bound on the thread
        // that built the section.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        // Only the system-default label is ours; the device names are the platform's, so the list is relabelled as a new
        // array instead of asking the audio engine for the devices again. The array itself is the bound list, so it has
        // to be a fresh instance or the picker would keep the old label.
        var selectedId = selectedMicrophone.Id;
        SpeechMicrophoneOption[] relabelled = [.. microphones];
        relabelled[0] = SystemMicrophone();
        microphones = relabelled;
        selectedMicrophone = MicrophoneOf(selectedId);
        OnPropertyChanged(nameof(Microphones));
        OnPropertyChanged(nameof(SelectedMicrophone));
        OnPropertyChanged(nameof(TestButtonText));
        OnPropertyChanged(nameof(Problem));
    }
}
