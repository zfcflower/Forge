namespace Forge.Abstractions;

/// <summary>
/// The inline budget of one session: how much text one tool answer may carry, how much of a spilled answer stays as a
/// preview, and how much a read-back returns in one call. One unit (characters), one object, one place - the tool that pages
/// its own answer and the loop that moves a longer one out read the same numbers, so "the answer was cut" and "the answer
/// was moved out" cannot mean two different lengths.
/// <para><see cref="ReadWindowChars"/> equals <see cref="InlineChars"/> on purpose: an answer that fits in one call also
/// fits in one read-back, which is what makes a spilled result cost exactly one more call. Keeping a second, unrelated
/// read-back size is how the model ends up asking for a window it can never fill.</para>
/// <para>0 for <see cref="InlineChars"/> turns spilling off; the read-back window falls back to the default so a manual
/// <c>read_artifact</c> still has a bound. The bounds a *user* may set live in the settings layer, not here: this type has to
/// stay constructible with the tiny sizes a test uses to exercise the spill path.</para>
/// </summary>
public readonly record struct OutputBudget(int InlineChars, int PreviewChars, int ReadWindowChars)
{
    /// <summary>The settings default, so a host built without preferences behaves like one that never touched the field.</summary>
    public const int DefaultInlineChars = 32_000;

    public const int DefaultPreviewChars = 2_000;

    public static OutputBudget Default { get; } = Create(DefaultInlineChars, DefaultPreviewChars);

    /// <summary>Whether a longer result moves into the artifact store at all.</summary>
    public bool Spills => InlineChars > 0;

    /// <summary>
    /// The budget for a pair of settings values. The preview never covers the whole answer (a cut that keeps everything is
    /// not a cut), and the read-back window is the answer budget itself.
    /// </summary>
    public static OutputBudget Create(int inlineChars, int previewChars)
    {
        if (inlineChars <= 0)
        {
            return new OutputBudget(0, 0, DefaultInlineChars);
        }

        var inline = Math.Max(1, inlineChars);
        return new OutputBudget(inline, Math.Clamp(previewChars, 0, inline - 1), inline);
    }
}
