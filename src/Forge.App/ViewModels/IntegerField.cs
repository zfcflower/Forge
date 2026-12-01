namespace Forge.App.ViewModels;

/// <summary>
/// The value a number field must hold when the setting behind it is a count or a percent: a whole number.
/// <para>No number field in the app declares "integers only" — Fluent's <c>NumericUpDown</c> has <c>Minimum</c>/<c>Maximum</c>
/// and a <c>FormatString</c>, and the standard sets the format to <c>0</c>, which <em>rounds for display only</em>. So a typed
/// <c>85.7</c> would paint <c>86</c> in the box while the view model kept <c>85.7</c> and wrote it to <c>settings.json</c>:
/// the screen and the disk would disagree, which is the one thing a number field must never do (see
/// <c>src/Forge.App/SPEC.md</c>, 「控件形态 › 输入控件」 — <c>Views/NumberField.cs</c> keeps non-numbers out, this keeps halves
/// out). The rounding matches the <c>0</c> format: half away from zero, so the painted and the stored value are the same rounding
/// of the same keystroke.</para>
/// </summary>
internal static class IntegerField
{
    /// <summary><paramref name="typed"/> as a whole number; <c>null</c> (an empty box) stays <c>null</c>.</summary>
    public static decimal? Of(decimal? typed) =>
        typed is { } value ? decimal.Round(value, 0, MidpointRounding.AwayFromZero) : null;
}
