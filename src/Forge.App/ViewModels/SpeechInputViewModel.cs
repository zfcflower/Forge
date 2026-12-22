using System.Windows.Input;
using Forge.App.Input;
using Forge.App.Localization;
using Forge.App.Speech;

namespace Forge.App.ViewModels;

/// <summary>
/// The shell's speech-input surface: the state of the one <see cref="SpeechInputController"/> the window owns, projected
/// into the flags, the level and the localized texts the window's speech control binds to.
/// <para>
/// Every notification the controller raises goes through <c>postToUi</c>, because a level arrives from the recorder's
/// audio thread, and a language switch re-reads the texts the same way. The two commands are the shell's own (the key
/// handler and the button share them), so the surface never grows a second path to the controller.
/// </para>
/// </summary>
internal sealed class SpeechInputViewModel : ObservableObject, IDisposable
{
    private readonly SpeechInputController controller;
    private readonly Action<Action> postToUi;
    private bool disposed;

    public SpeechInputViewModel(
        SpeechInputController controller,
        ICommand toggleCommand,
        ICommand cancelCommand,
        Action<Action> postToUi)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
        ToggleCommand = toggleCommand ?? throw new ArgumentNullException(nameof(toggleCommand));
        CancelCommand = cancelCommand ?? throw new ArgumentNullException(nameof(cancelCommand));
        controller.Changed += OnControllerChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        KeymapApplier.Changed += OnKeymapChanged;
    }

    /// <summary>Starts a recording, stops and transcribes it, or does nothing while a transcription runs.</summary>
    public ICommand ToggleCommand { get; }

    /// <summary>Aborts the current take, cancels the transcription, or clears an error.</summary>
    public ICommand CancelCommand { get; }

    /// <summary>The control's visible caption.</summary>
    public string Title => SpeechStrings.SpeechTitle;

    public bool IsRecording => controller.State == SpeechInputState.Recording;

    public bool IsTranscribing => controller.State == SpeechInputState.Transcribing;

    public bool IsIdle => controller.State == SpeechInputState.Idle;

    public bool HasError => controller.State == SpeechInputState.Error;

    /// <summary>The recorder's last peak level, 0 to 1; 0 while nothing is recording.</summary>
    public double Level => controller.Level;

    /// <summary>The state-dependent hover text: idle names the live shortcut, recording and transcribing the action, and an error names what failed.</summary>
    public string Tooltip => controller.State switch
    {
        SpeechInputState.Recording => SpeechStrings.SpeechTooltipRecording,
        SpeechInputState.Transcribing => SpeechStrings.SpeechTooltipTranscribing,
        SpeechInputState.Error => SpeechStrings.SpeechTooltipError(controller.ErrorText ?? string.Empty),
        _ => SpeechStrings.SpeechTooltipIdle(KeymapApplier.DisplayGesture(KeymapActionIds.ToggleSpeech)),
    };

    /// <summary>The accessible name of the control.</summary>
    public string AutomationName => SpeechStrings.SpeechAutomationName;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        controller.Changed -= OnControllerChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        KeymapApplier.Changed -= OnKeymapChanged;
    }

    private void OnControllerChanged() => postToUi(RaiseState);

    private void OnLanguageChanged(object? sender, EventArgs e) => postToUi(RaiseText);

    private void OnKeymapChanged() => postToUi(RaiseTooltip);

    private void RaiseState()
    {
        if (disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsTranscribing));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(Level));
        OnPropertyChanged(nameof(Tooltip));
    }

    private void RaiseText()
    {
        if (disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(AutomationName));
    }

    private void RaiseTooltip()
    {
        if (disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(Tooltip));
    }
}
