namespace Forge.App.Localization;

internal static partial class UsageStrings
{
    public static string ReductionLabel => UsageSummaryReduction;

    public static string ReductionRatioLabel => UsageSummaryReductionRatio;

    public static string ReductionImageText(string value) => UsageSummaryReductionImage(value);

    public static string ReductionOtherText(string value) => UsageSummaryReductionOthers(value);

    public static string ReductionCountText(string total, string parts, int count) =>
        UsageSummaryReductionCount(total, parts, count);
}
