#nullable enable
using Forge.Abstractions;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class PromptsStrings
{
    /// <summary>The localized text of one validation problem; the detail (key, name, message) goes into <c>{0}</c> where the text has one.</summary>
    public static string Problem(PromptTemplateProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var key = problem.Code switch
        {
            PromptTemplateProblemCode.InvalidId => Keys.PromptsProblemInvalidId,
            PromptTemplateProblemCode.UnclosedFrontmatter => Keys.PromptsProblemUnclosedFrontmatter,
            PromptTemplateProblemCode.UnknownKey => Keys.PromptsProblemUnknownKey,
            PromptTemplateProblemCode.InvalidValue => Keys.PromptsProblemInvalidValue,
            PromptTemplateProblemCode.EmptyBody => Keys.PromptsProblemEmptyBody,
            PromptTemplateProblemCode.UnknownSlot => Keys.PromptsProblemUnknownSlot,
            PromptTemplateProblemCode.UnknownPlaceholder => Keys.PromptsProblemUnknownPlaceholder,
            PromptTemplateProblemCode.TooLarge => Keys.PromptsProblemTooLarge,
            _ => Keys.PromptsProblemUnreadable,
        };
        return Loc.Instance.Format(key, problem.Detail ?? string.Empty);
    }

}