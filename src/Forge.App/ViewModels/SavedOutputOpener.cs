namespace Forge.App.ViewModels;

/// <summary>
/// The shell's "open the saved full output behind a pointer" entry: a tool result the loop saved to a retained file carries
/// its path in the cut note, and a transcript row hands that path here. The card is a leaf of the transcript, so the shell
/// installs the opener the same way it installs <see cref="Services.EditorFileOpener"/>. Null in a host without a shell.
/// </summary>
internal static class SavedOutputOpener
{
    internal static Action<string>? Handler { get; set; }
}
