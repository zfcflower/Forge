using CushtyUI;
using CushtyUI.Platform;

namespace Forge.App.UI.Controls;

/// <summary>
/// Parts of the code editor control: interactive children inside the document root are taken by the editor control
/// before DocumentState sees the press. The top two bits say which control, the rest carries its data.
/// </summary>
internal static class ForgeCodeEditorParts
{
    public const uint FoldKind = 0;
    public const uint BulbKind = 1;
    public const uint DiagnosticKind = 2;
    public const uint InlayKind = 3;
    public const uint MaxInlayOffset = 0x003F_FFFF;

    public static int Fold(int line) => line & 0x3FFF_FFFF;

    public static int Bulb => unchecked((int)0x4000_0000);

    public static int ReviewAdd(int line) =>
        unchecked((int)0x4000_0000) | (Math.Clamp(line, 0, 0x3FFF_FFFE) + 1);

    public static int Diagnostic(int offset) => unchecked((int)0x8000_0000) | (offset & 0x3FFF_FFFF);

    public static int Inlay(int offset, int partIndex) =>
        unchecked((int)0xC000_0000) | ((offset & (int)MaxInlayOffset) << 8) | (partIndex & 0xFF);
}

/// <summary>Parts of an inline review card inside the code editor.</summary>
public static class ForgeReviewParts
{
    public const int Background = 0;
    public const int Open = 1;
    public const int Send = 2;
    public const int Delete = 3;
    public const int Resolve = 4;
    public const int Dismiss = 5;
    public const int AcceptPushBack = 6;
    public const int Uphold = 7;
    public const int Answer = 8;
}

/// <summary>
/// Routes clicks on an inline review card inside the code editor document root, where the document control would
/// otherwise take the press. The card binds the message of every part it renders on each render.
/// </summary>
public sealed class ForgeReviewInlineControl<TMessage> : ControlState
    where TMessage : struct
{
    private readonly Dictionary<int, TMessage> _partMessages = [];
    private int _heldPart;

    public void ClearParts() => _partMessages.Clear();

    public void Bind(int part, TMessage message) => _partMessages[part] = message;

    protected override bool OnPress(int part)
    {
        _heldPart = part;
        return true;
    }

    protected override void OnRelease()
    {
        var part = _heldPart;
        _heldPart = 0;
        if (_partMessages.TryGetValue(part, out var message))
        {
            Send(message);
        }
    }

    protected override void OnReset() => _heldPart = 0;
}

/// <summary>
/// Routes the completion list's keys (Up/Down/Enter/Tab/Escape) to the editor's LSP commands before the platform
/// document pipeline sees them as caret moves or newlines. Kept per code tab and attached to the editor element with
/// <c>Control</c>.
/// </summary>
public sealed class ForgeCodeEditorControl<TMessage> : ControlState
    where TMessage : struct
{
    public ForgeCodeDocument? Document { get; init; }

    public TMessage? NextCompletionCommand { get; init; }

    public TMessage? PrevCompletionCommand { get; init; }

    public TMessage? AcceptCompletionCommand { get; init; }

    public TMessage? DismissCompletionCommand { get; init; }

    public Func<int, TMessage>? ToggleFoldAtLineCommand { get; init; }

    public TMessage? CodeActionsCommand { get; init; }

    public Func<int, TMessage>? DiagnosticClickCommand { get; init; }

    public Func<long, TMessage>? InlayClickCommand { get; init; }

    public Func<int, TMessage>? OpenReviewAtLineCommand { get; init; }

    private readonly Dictionary<long, ForgeReviewInlineControl<TMessage>> _reviewCardControls = [];

    public ForgeReviewInlineControl<TMessage> ReviewCardControl(long commentId)
    {
        if (!_reviewCardControls.TryGetValue(commentId, out var control))
        {
            control = new ForgeReviewInlineControl<TMessage>();
            _reviewCardControls[commentId] = control;
        }

        return control;
    }

    public void ClearReviewControls() => _reviewCardControls.Clear();

    public void PruneReviewControls(HashSet<long> activeIds)
    {
        if (_reviewCardControls.Count == 0)
        {
            return;
        }

        List<long>? stale = null;
        foreach (var id in _reviewCardControls.Keys)
        {
            if (!activeIds.Contains(id))
            {
                (stale ??= []).Add(id);
            }
        }

        if (stale is not null)
        {
            for (var i = 0; i < stale.Count; i++)
            {
                _reviewCardControls.Remove(stale[i]);
            }
        }
    }

    private bool _partHeld;
    private int _heldPart;

    protected override bool OnPress(int part)
    {
        _partHeld = true;
        _heldPart = part;
        return true;
    }

    protected override void OnRelease()
    {
        if (!_partHeld)
        {
            return;
        }

        _partHeld = false;
        var part = _heldPart;
        _heldPart = -1;
        var bits = (uint)part;
        switch (bits >> 30)
        {
            case ForgeCodeEditorParts.FoldKind:
                if (ToggleFoldAtLineCommand is { } toggleFold)
                {
                    Send(toggleFold((int)(bits & 0x3FFF_FFFF)));
                }

                break;
            case ForgeCodeEditorParts.BulbKind:
                var reviewData = bits & 0x3FFF_FFFF;
                if (reviewData > 0)
                {
                    if (OpenReviewAtLineCommand is { } openReviewAtLine)
                    {
                        Send(openReviewAtLine((int)reviewData - 1));
                    }
                }
                else if (CodeActionsCommand is { } codeActions)
                {
                    Send(codeActions);
                }

                break;
            case ForgeCodeEditorParts.DiagnosticKind:
                if (DiagnosticClickCommand is { } diagnosticClick)
                {
                    Send(diagnosticClick((int)(bits & 0x3FFF_FFFF)));
                }

                break;
            case ForgeCodeEditorParts.InlayKind:
                if (InlayClickCommand is { } inlayClick)
                {
                    var offset = (int)((bits >> 8) & ForgeCodeEditorParts.MaxInlayOffset);
                    var partIndex = (int)(bits & 0xFF);
                    var document = Document;
                    var line = document is not null ? document.BlockOf(Math.Clamp(offset, 0, document.Length)) : 0;
                    Send(inlayClick(ForgeInlayHintIndex.PackKey(line, offset, partIndex)));
                }

                break;
        }
    }

    protected override bool OnKey(int key, KeyModifiers modifiers)
    {
        if (Document is not { Suggesting: true })
        {
            return false;
        }

        if ((modifiers & (KeyModifiers.Ctrl | KeyModifiers.Meta | KeyModifiers.Alt | KeyModifiers.Shift)) != 0)
        {
            return false;
        }

        switch (key)
        {
            case Keys.Down:
                if (NextCompletionCommand is { } next)
                {
                    Send(next);
                    return true;
                }

                return false;
            case Keys.Up:
                if (PrevCompletionCommand is { } prev)
                {
                    Send(prev);
                    return true;
                }

                return false;
            case Keys.Enter:
            case Keys.KeypadEnter:
            case Keys.Tab:
                if (AcceptCompletionCommand is { } accept)
                {
                    Send(accept);
                    return true;
                }

                return false;
            case Keys.Escape:
                if (DismissCompletionCommand is { } dismiss)
                {
                    Send(dismiss);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }
}
