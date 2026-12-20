namespace Forge.Abstractions;

/// <summary>
/// The inline budget of one session: how many UTF-8 bytes and lines one tool answer may carry before its full text is saved
/// to a retained file and only a head+tail view stays in context. One unit (UTF-8 bytes), one object, one place - the tools
/// that shape their own answers and the loop that shortens a longer one read the same numbers, so "the answer was cut" and
/// "the answer was moved out" cannot mean two different lengths.
/// <para>0 for <see cref="InlineBytes"/> turns the loop's generic spill off; tools that shape their own answers fall back
/// to their configured <c>ToolOptions.ReadMaxBytes</c> bound. The bounds a *user* may set live in the settings layer, not
/// here: this type has to stay constructible with the tiny sizes a test uses to exercise the cut path.</para>
/// </summary>
public readonly record struct OutputBudget(int InlineBytes, int MaxLines)
{
    /// <summary>The settings default, so a host built without preferences behaves like one that never touched the field.</summary>
    public const int DefaultInlineBytes = 50 * 1024;

    public const int DefaultMaxLines = 2_000;

    public static OutputBudget Default { get; } = new(DefaultInlineBytes, DefaultMaxLines);

    /// <summary>Whether a longer result is cut and saved to an output file at all.</summary>
    public bool Spills => InlineBytes > 0;

    public static OutputBudget Create(int inlineBytes, int maxLines = DefaultMaxLines)
    {
        if (inlineBytes <= 0)
        {
            return new OutputBudget(0, DefaultMaxLines);
        }

        return new OutputBudget(Math.Max(1, inlineBytes), maxLines > 0 ? maxLines : DefaultMaxLines);
    }
}
