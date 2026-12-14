namespace Forge.App.ViewModels;

/// <summary>A view model whose text a copy button puts on the clipboard (the plan panel's copy actions).</summary>
internal interface ICopyableText
{
    /// <summary>The whole message as plain text, read when the button is pressed.</summary>
    string CopyText { get; }
}
