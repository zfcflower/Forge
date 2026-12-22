using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Input;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Settings;
using Forge.App.Speech;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Forge.Core.Speech;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The speech settings page and the shell's microphone button. The page is driven against the real
/// <see cref="SpeechSettingsStore"/> on a scratch directory: a stored config loads into the view, an emptied API-key box
/// leaves the secret alone, a protocol or endpoint edit persists, and a damaged settings file reports its problem without
/// overwriting anything. The level test runs over a fake recorder so its start / level / stop transitions are exact, and
/// the header button is checked as the window draws it - directly right of the automations entry - with one ink per
/// speech state in both themes and the live recording label beside the glyph.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SpeechSettingsUiTests : IDisposable
{
    private const string SavedBaseUrl = "https://speech.example/v1";
    private const string SavedModel = "whisper-1";
    private static readonly string[] Hello = ["hello"];

    private static readonly SpeechProviderConfig Provider = new(
        SpeechProtocol.OpenAiTranscriptions,
        "https://speech.example/v1",
        "test-key",
        "whisper-1");

    private readonly string root = TempDirectories.Create("forge-speech-settings-ui-");

    public void Dispose() => TempDirectories.Delete(root);

    /// <summary>A settings file and its secret store in a directory of this test alone, so no other test's key is visible.</summary>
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
    public Task A_saved_config_loads_into_the_section_and_an_edit_round_trips_through_the_store() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("round-trip");
        store.Save(
            new SpeechSettings(SpeechProtocol.OpenAiChatAudio, "https://chat.example/v1", "gpt-4o-audio", "zh", null),
            "sk-stored");

        using var model = new SpeechSettingsSectionViewModel(store, () => new FakeRecorder());

        Assert.False(model.IsTranscriptionsProtocol);
        Assert.True(model.IsChatAudioProtocol);
        Assert.Equal("https://chat.example/v1", model.BaseUrl);
        Assert.Equal("gpt-4o-audio", model.Model);
        Assert.Equal("zh", model.Language);
        Assert.True(model.HasStoredKey);
        Assert.Equal(string.Empty, model.ApiKeyText);
        Assert.False(model.HasProblem);

        model.IsTranscriptionsProtocol = true;
        model.BaseUrl = "https://speech.example/v1";
        model.Model = "whisper-1";
        model.Language = "en";
        await model.SaveAsync();

        Assert.Equal(
            new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, "https://speech.example/v1", "whisper-1", "en", null),
            store.Load());
        Assert.Equal("sk-stored", store.LoadApiKey());
        Assert.Equal(string.Empty, model.ApiKeyText);
        Assert.False(model.HasProblem);
    });

    [Fact]
    public Task An_empty_key_box_keeps_the_stored_secret_and_a_typed_one_replaces_it() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("api-key");
        store.Save(new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, SavedBaseUrl, SavedModel, null, null), "sk-old");

        using var model = new SpeechSettingsSectionViewModel(store, () => new FakeRecorder());
        Assert.True(model.HasStoredKey);
        Assert.Equal(string.Empty, model.ApiKeyText);

        model.BaseUrl = "https://speech.example/v2";
        model.ApiKeyText = string.Empty;
        await model.SaveAsync();

        Assert.Equal("sk-old", store.LoadApiKey());
        Assert.True(model.HasStoredKey);
        Assert.Equal("https://speech.example/v2", store.Load()!.BaseUrl);

        model.ApiKeyText = "  sk-new  ";
        await model.SaveAsync();

        Assert.Equal("sk-new", store.LoadApiKey());
        Assert.Equal(string.Empty, model.ApiKeyText);
        Assert.True(model.HasStoredKey);
    });

    [Fact]
    public Task The_page_binds_the_stored_config_and_a_protocol_edit_and_endpoint_persist() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("page");
        store.Save(new SpeechSettings(SpeechProtocol.OpenAiTranscriptions, SavedBaseUrl, SavedModel, "en", null), "sk-stored");

        using var model = new SpeechSettingsSectionViewModel(store, () => new FakeRecorder());
        var view = new SpeechSettingsSectionView { DataContext = model };
        var window = Pane(view);
        try
        {
            Assert.True(Control<RadioButton>(window, "speech-protocol-transcriptions").IsChecked);
            Assert.False(Control<RadioButton>(window, "speech-protocol-chat-audio").IsChecked);
            Assert.Equal(SavedBaseUrl, Control<TextBox>(window, "speech-base-url").Text);
            Assert.Equal(SavedModel, Control<TextBox>(window, "speech-model").Text);
            Assert.Equal("en", Control<TextBox>(window, "speech-language").Text);
            Assert.Equal(string.Empty, Control<TextBox>(window, "speech-api-key").Text);
            Assert.Equal('•', Control<TextBox>(window, "speech-api-key").PasswordChar);
            Assert.True(Control<TextBlock>(window, "speech-api-key-stored").IsVisible);
            Assert.False(Control<TextBlock>(window, "speech-problem").IsVisible);

            // The picker offers the system default until the section is shown, and the section holds no live capture yet.
            var microphone = Control<ComboBox>(window, "speech-microphone");
            Assert.Equal(model.Microphones[0], microphone.SelectedItem);
            Assert.Equal(SpeechStrings.SpeechSettingsMicrophoneSystem, model.Microphones[0].Label);
            Assert.Same(model.SaveCommand, Control<Button>(window, "speech-save").Command);
            Assert.Same(model.ToggleTestCommand, Control<Button>(window, "speech-test").Command);

            // A click in the page writes the model, the model feeds the other option back, and Save reaches the store.
            Control<RadioButton>(window, "speech-protocol-chat-audio").IsChecked = true;
            SharedUi.Settle(window);
            Assert.True(model.IsChatAudioProtocol);
            Assert.False(model.IsTranscriptionsProtocol);
            Assert.False(Control<RadioButton>(window, "speech-protocol-transcriptions").IsChecked);

            Control<TextBox>(window, "speech-base-url").Text = "https://chat.example/v1";
            SharedUi.Settle(window);
            Assert.Equal("https://chat.example/v1", model.BaseUrl);

            await model.SaveAsync();

            Assert.Equal(
                new SpeechSettings(SpeechProtocol.OpenAiChatAudio, "https://chat.example/v1", SavedModel, "en", null),
                store.Load());
            Assert.Equal("sk-stored", store.LoadApiKey());
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_damaged_settings_file_shows_its_problem_and_keeps_the_defaults() => SharedUi.RunAsync(() =>
    {
        var (store, _, _) = CreateStore("problem", "{ not json");
        using var model = new SpeechSettingsSectionViewModel(store, () => new FakeRecorder());
        var view = new SpeechSettingsSectionView { DataContext = model };
        var window = Pane(view);
        try
        {
            Assert.True(model.HasProblem);
            Assert.Contains("settings.json", model.Problem, StringComparison.Ordinal);

            var line = Control<TextBlock>(window, "speech-problem");
            Assert.True(line.IsVisible);
            Assert.Equal(model.Problem, line.Text);

            // A damaged file leaves the page on the defaults instead of on something it guessed from the broken text.
            Assert.True(Control<RadioButton>(window, "speech-protocol-transcriptions").IsChecked);
            Assert.Equal(string.Empty, model.BaseUrl);
            Assert.Equal(string.Empty, model.Model);
            Assert.False(model.HasStoredKey);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_level_test_starts_shows_the_live_level_and_releases_the_recorder_on_stop() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("level");
        var recorder = new FakeRecorder();
        using var model = new SpeechSettingsSectionViewModel(store, () => recorder);
        var view = new SpeechSettingsSectionView { DataContext = model };
        var window = Pane(view);
        try
        {
            Assert.False(model.IsTesting);
            Assert.Equal(SpeechStrings.SpeechSettingsTest, model.TestButtonText);
            Assert.False(Control<ProgressBar>(window, "speech-test-level").IsVisible);

            await model.ToggleTestAsync();
            SharedUi.Settle(window);

            Assert.Equal(1, recorder.Starts);
            Assert.Null(recorder.DeviceId);
            Assert.True(model.IsTesting);
            Assert.Equal(SpeechStrings.SpeechSettingsTestStop, model.TestButtonText);
            Assert.Equal(SpeechStrings.SpeechSettingsTestStop, Control<Button>(window, "speech-test").Content);
            Assert.True(Control<ProgressBar>(window, "speech-test-level").IsVisible);

            recorder.RaiseLevel(0.42f);
            Dispatcher.UIThread.RunJobs();
            SharedUi.Settle(window);
            Assert.Equal(0.42d, model.TestLevel, 5);
            Assert.Equal(0.42d, Control<ProgressBar>(window, "speech-test-level").Value, 5);

            // A level above full scale is clamped, not drawn past the end of the track.
            recorder.RaiseLevel(1.7f);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1d, model.TestLevel);

            await model.ToggleTestAsync();
            SharedUi.Settle(window);

            Assert.False(model.IsTesting);
            Assert.Equal(1, recorder.Aborts);
            Assert.True(recorder.Disposed);
            Assert.Equal(0d, model.TestLevel);
            Assert.False(Control<ProgressBar>(window, "speech-test-level").IsVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_microphone_that_cannot_open_reports_its_message_and_the_next_click_retries() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("failure");
        var recorders = new List<FakeRecorder>();
        using var model = new SpeechSettingsSectionViewModel(store, () =>
        {
            var recorder = new FakeRecorder
            {
                StartFailure = recorders.Count == 0 ? new SpeechRecordingException("The microphone could not be opened.") : null,
            };
            recorders.Add(recorder);
            return recorder;
        });
        var view = new SpeechSettingsSectionView { DataContext = model };
        var window = Pane(view);
        try
        {
            await model.ToggleTestAsync();
            SharedUi.Settle(window);

            Assert.False(model.IsTesting);
            Assert.True(model.HasTestError);
            Assert.Equal("The microphone could not be opened.", model.TestErrorText);
            var line = Control<TextBlock>(window, "speech-test-error");
            Assert.True(line.IsVisible);
            Assert.Equal("The microphone could not be opened.", line.Text);
            Assert.True(recorders[0].Disposed);

            await model.ToggleTestAsync();
            SharedUi.Settle(window);

            Assert.Equal(2, recorders.Count);
            Assert.True(model.IsTesting);
            Assert.False(model.HasTestError);
            Assert.False(Control<TextBlock>(window, "speech-test-error").IsVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Reload_picks_up_a_hand_edited_settings_file_and_stops_a_running_level_test() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("reload");
        var recorder = new FakeRecorder();
        using var model = new SpeechSettingsSectionViewModel(store, () => recorder);
        Assert.Equal(string.Empty, model.BaseUrl);
        Assert.False(model.HasStoredKey);

        // A hand edit of settings.json and a stored key beside the page: the section sees them when it reloads.
        store.Save(
            new SpeechSettings(SpeechProtocol.OpenAiChatAudio, "https://edited.example/v1", "qwen3-asr-flash", "zh", null),
            "sk-edited");

        await model.ToggleTestAsync();
        Assert.True(model.IsTesting);

        await model.ReloadAsync();

        Assert.False(model.IsTesting);
        Assert.Equal(1, recorder.Aborts);
        Assert.True(recorder.Disposed);
        Assert.True(model.IsChatAudioProtocol);
        Assert.Equal("https://edited.example/v1", model.BaseUrl);
        Assert.Equal("qwen3-asr-flash", model.Model);
        Assert.Equal("zh", model.Language);
        Assert.True(model.HasStoredKey);
        Assert.Equal(string.Empty, model.ApiKeyText);
        Assert.False(model.HasProblem);
    });

    [Fact]
    public Task A_failed_save_shows_the_problem_and_keeps_the_typed_key_in_the_box() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("save-failure", "{ not json");
        using var model = new SpeechSettingsSectionViewModel(store, () => new FakeRecorder());
        model.BaseUrl = SavedBaseUrl;
        model.Model = SavedModel;
        model.ApiKeyText = "  sk-typed  ";

        await model.SaveAsync();

        Assert.True(model.HasProblem);
        Assert.Contains("settings.json", model.Problem, StringComparison.Ordinal);

        // The store writes the key before the file, so the hint agrees with the store while the box keeps what was typed.
        Assert.True(model.HasStoredKey);
        Assert.Equal("  sk-typed  ", model.ApiKeyText);
        Assert.Equal("sk-typed", store.LoadApiKey());
    });

    [Fact]
    public Task Disposing_the_section_stops_the_running_capture() => SharedUi.RunAsync(async () =>
    {
        var (store, _, _) = CreateStore("dispose");
        var recorder = new FakeRecorder();
        var model = new SpeechSettingsSectionViewModel(store, () => recorder);
        await model.ToggleTestAsync();
        Assert.True(model.IsTesting);

        model.Dispose();

        Assert.False(model.IsTesting);
        Assert.Equal(1, recorder.Aborts);
        Assert.True(recorder.Disposed);
    });

    [Fact]
    public Task The_microphone_button_sits_right_of_automations_and_carries_the_recording_label() => SharedUi.RunAsync(() =>
    {
        var window = new MainWindow();
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var button = Control<Button>(window, "speech-mic");
            var automations = Control<Button>(window, "automations-open");

            // The leading row's last entry: directly right of the automations entry.
            var row = Assert.IsType<StackPanel>(button.Parent);
            Assert.Same(row, automations.Parent);
            Assert.Equal(row.Children.IndexOf(automations) + 1, row.Children.IndexOf(button));
            double X(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;
            Assert.True(X(automations) + automations.Bounds.Width <= X(button), "the microphone button sits right of automations");

            // The title row's icon box at rest, holding the microphone glyph and the hidden live label side by side.
            Assert.Equal(30, button.Bounds.Width);
            Assert.Equal(26, button.Bounds.Height);
            var content = Assert.IsType<StackPanel>(button.Content);
            Assert.Equal(Orientation.Horizontal, content.Orientation);
            var glyph = Assert.Single(content.Children.OfType<FluentIcon>());
            Assert.Equal(15, glyph.Width);
            Assert.Equal(15, glyph.Height);
            Assert.True(window.TryFindResource("IconMic", window.ActualThemeVariant, out var mic), "missing resource: IconMic");
            Assert.Same(mic, glyph.Data);
            var label = Control<TextBlock>(button, "speech-recording-label");
            Assert.Equal(SpeechStrings.SpeechRecordingLabel, label.Text);
            Assert.Same(glyph, content.Children[0]);
            Assert.Same(label, content.Children[1]);

            // No state flag is on until a data context says so.
            Assert.DoesNotContain("recording", button.Classes);
            Assert.DoesNotContain("transcribing", button.Classes);
            Assert.DoesNotContain("error", button.Classes);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_microphone_glyph_paints_one_ink_per_speech_state_in_both_themes() => SharedUi.RunAsync(() =>
    {
        var app = Application.Current!;
        var restore = app.RequestedThemeVariant;
        var failures = new List<string>();
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                var icon = new FluentIcon();
                var label = new TextBlock { Classes = { "caption" }, Text = SpeechStrings.SpeechRecordingLabel };
                var button = new Button
                {
                    Classes = { "ghost", "icon", "speech-mic" },
                    Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, label } },
                };
                var window = Pane(button);
                try
                {
                    // Idle keeps the icon tier's own ink.
                    Check(failures, $"{variant} idle", Color(Resource("TextPrimaryBrush", variant)), Color(icon.Foreground));

                    foreach (var (state, ink) in new[]
                             {
                                 ("recording", "BrandActionBrush"),
                                 ("transcribing", "TextMutedBrush"),
                                 ("error", "StatusErrorBrush"),
                             })
                    {
                        button.Classes.Add(state);
                        SharedUi.Settle(window);
                        Check(failures, $"{variant} {state}", Color(Resource(ink, variant)), Color(icon.Foreground));
                        if (state == "recording")
                        {
                            Check(failures, $"{variant} recording label", Color(Resource(ink, variant)), Color(label.Foreground));
                        }

                        button.Classes.Remove(state);
                        SharedUi.Settle(window);
                    }
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            app.RequestedThemeVariant = restore;
        }

        Assert.Empty(failures);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_speech_surface_reports_the_state_and_tooltip_the_header_binds_to() => SharedUi.RunAsync(async () =>
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new SpeechRig((_, _) => answer.Task);
        var changed = new List<string>();
        rig.Surface.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        var preferences = new AppPreferences();
        KeymapApplier.Bind(preferences);
        try
        {
            Assert.True(rig.Surface.IsIdle);
            Assert.False(rig.Surface.IsRecording);
            Assert.Equal(SpeechStrings.SpeechTooltipIdle("Alt+M"), rig.Surface.Tooltip);
            Assert.Equal(SpeechStrings.SpeechAutomationName, rig.Surface.AutomationName);

            preferences.KeymapOverrides = [KeymapActionIds.ToggleSpeech + AppPreferences.KeymapOverrideSeparator + "Ctrl+Alt+Space"];
            Assert.Equal(SpeechStrings.SpeechTooltipIdle("Ctrl+Alt+Space"), rig.Surface.Tooltip);

            await rig.Controller.ToggleAsync();
            Assert.True(rig.Surface.IsRecording);
            Assert.False(rig.Surface.IsIdle);
            Assert.Equal(SpeechStrings.SpeechTooltipRecording, rig.Surface.Tooltip);

            var transcribing = rig.Controller.ToggleAsync();
            Assert.True(rig.Surface.IsTranscribing);
            Assert.Equal(SpeechStrings.SpeechTooltipTranscribing, rig.Surface.Tooltip);
            Assert.Contains(nameof(SpeechInputViewModel.IsTranscribing), changed);

            answer.SetResult("  hello  ");
            await transcribing;
            Assert.True(rig.Surface.IsIdle);
            Assert.Equal(Hello, rig.Inserted);
            Assert.Contains(nameof(SpeechInputViewModel.Tooltip), changed);

            // A failed take is the one state whose tooltip carries the reason.
            rig.Transcriber.Throw = new SpeechTranscriptionException("quota exhausted", retryable: true);
            await rig.Controller.ToggleAsync();
            rig.Recorder.RaiseSilence();

            Assert.True(rig.Surface.HasError);
            Assert.Equal(SpeechStrings.SpeechTooltipError("quota exhausted"), rig.Surface.Tooltip);

            rig.Controller.Cancel();
            Assert.True(rig.Surface.IsIdle);
            Assert.Equal(SpeechStrings.SpeechTooltipIdle("Ctrl+Alt+Space"), rig.Surface.Tooltip);
        }
        finally
        {
            KeymapApplier.Unbind();
        }
    });

    /// <summary>A window over <paramref name="content"/> with the chrome sheet the section views rely on.</summary>
    private static Window Pane(Control content)
    {
        var window = new Window { Width = 900, Height = 900, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    private static T Control<T>(Visual view, string id)
        where T : Control =>
        view.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);

    /// <summary>The named resource of one theme; a missing key fails here instead of comparing two nulls.</summary>
    private static IBrush Resource(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryFindResource(key, variant, out var value), "missing resource: " + key);
        return Assert.IsAssignableFrom<IBrush>(value);
    }

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static void Check(List<string> failures, string what, Color? expected, Color? actual)
    {
        if (expected != actual)
        {
            failures.Add($"{what}: expected {expected}, got {actual}");
        }
    }

    /// <summary>
    /// A controller over a fake microphone and a scripted transcriber, with the UI posting run inline so each toggle
    /// finishes its synchronous work before returning. The surface is the one the header's microphone button binds to.
    /// </summary>
    private sealed class SpeechRig : IDisposable
    {
        private readonly HttpClient http = new();
        private readonly List<FakeRecorder> recorders = [];
        private readonly SpeechInputController controller;
        private readonly SpeechInputViewModel surface;

        public SpeechRig(Func<SpeechAudio, CancellationToken, Task<string>> transcribe)
        {
            Transcriber = new FakeTranscriber(transcribe);
            controller = new SpeechInputController(
                () =>
                {
                    var recorder = new FakeRecorder();
                    recorders.Add(recorder);
                    return recorder;
                },
                () => Provider,
                () => null,
                (_, _) => Transcriber,
                http,
                text => Inserted.Add(text),
                action => action());
            surface = new SpeechInputViewModel(
                controller,
                new AsyncRelayCommand(_ => controller.ToggleAsync()),
                new RelayCommand(controller.Cancel),
                action => action());
        }

        public SpeechInputController Controller => controller;

        public SpeechInputViewModel Surface => surface;

        public FakeTranscriber Transcriber { get; }

        public FakeRecorder Recorder => recorders[^1];

        public List<string> Inserted { get; } = [];

        public void Dispose()
        {
            surface.Dispose();
            controller.Dispose();
            http.Dispose();
        }
    }

    private sealed class FakeRecorder : ISpeechRecorder
    {
        public SpeechRecordingException? StartFailure { get; init; }

        public string? DeviceId { get; private set; }

        public int Starts { get; private set; }

        public int Aborts { get; private set; }

        public bool Disposed { get; private set; }

        public event Action<float>? LevelChanged;

        public event Action? SilenceDetected;

        public Task StartAsync(string? deviceId)
        {
            Starts++;
            DeviceId = deviceId;
            if (StartFailure is not null)
            {
                throw StartFailure;
            }

            return Task.CompletedTask;
        }

        public Task<SpeechAudio> StopAsync() => Task.FromResult(new SpeechAudio(WavEncoder.Encode(new byte[4], 16_000), 16_000, 1));

        public void Abort() => Aborts++;

        public void Dispose() => Disposed = true;

        public void RaiseLevel(float level) => LevelChanged?.Invoke(level);

        public void RaiseSilence() => SilenceDetected?.Invoke();
    }

    private sealed class FakeTranscriber(Func<SpeechAudio, CancellationToken, Task<string>> transcribe) : ISpeechTranscriber
    {
        public SpeechTranscriptionException? Throw { get; set; }

        public Task<string> TranscribeAsync(SpeechAudio audio, CancellationToken ct) =>
            Throw is { } failure ? Task.FromException<string>(failure) : transcribe(audio, ct);
    }
}
