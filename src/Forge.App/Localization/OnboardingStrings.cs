#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class OnboardingStrings
{
    // ---------------------------------------------------------------- accessors: the frame

    /// <summary>The counter over the wizard's steps, "step 2 of 3"; the numbers are grouped like every count is.</summary>
    public static string StepCaption(int step, int count) =>
        OnboardingStepCaption(TextFormat.Number(step), TextFormat.Number(count));

}