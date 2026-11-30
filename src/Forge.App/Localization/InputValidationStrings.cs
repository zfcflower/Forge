#nullable enable
using Forge.App.ViewModels;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class InputValidationStrings
{
    public static string NonNegativeDecimal(int maxDecimals) =>
        ValidationNonNegativeDecimal(maxDecimals.ToString(CultureInfo.InvariantCulture));

    /// <summary>The footer line when a save was stopped by invalid fields; <paramref name="count"/> is the number of them.</summary>
    public static string SaveBlocked(int count) =>
        ValidationSaveBlocked(count.ToString(CultureInfo.InvariantCulture));

    public static string Describe(InputError? error) => error?.Kind switch
    {
        InputRuleKind.Required => ValidationRequired,
        InputRuleKind.PositiveInteger => ValidationPositiveInteger,
        InputRuleKind.NonNegativeDecimal => NonNegativeDecimal(error.Value.MaxDecimals),
        InputRuleKind.AbsoluteHttpUrl => ValidationAbsoluteHttpUrl,
        InputRuleKind.AbsolutePath => ValidationAbsolutePath,
        InputRuleKind.EnvironmentVariable => ValidationEnvironmentVariable,
        InputRuleKind.PriceSet => ValidationPriceSet,
        _ => string.Empty,
    };

}