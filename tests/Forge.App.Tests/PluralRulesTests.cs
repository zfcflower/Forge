using Forge.App.Localization;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two plural families this build carries, held to their CLDR definitions. The slot table is indexed by
/// <see cref="PluralCategory"/>'s member order, so the exact category list of each rule is pinned here, not just the
/// selection of a count or two.
/// </summary>
public sealed class PluralRulesTests
{
    [Theory]
    [InlineData(PluralRules.RuleOther, 0L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, 1L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, 2L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, -1L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, 11L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, 100L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, long.MaxValue, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOther, long.MinValue, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, 0L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, 1L, (int)PluralCategory.One)]
    [InlineData(PluralRules.RuleOneOther, 2L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, -1L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, 11L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, 100L, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, long.MaxValue, (int)PluralCategory.Other)]
    [InlineData(PluralRules.RuleOneOther, long.MinValue, (int)PluralCategory.Other)]
    public void Select_puts_each_count_in_its_category(string rule, long count, int expected)
    {
        // PluralCategory is internal, so the theory row carries its underlying value; the assertion reads it as the enum.
        Assert.Equal((PluralCategory)expected, PluralRules.Select(rule, count));
    }

    [Fact]
    public void Categories_lists_the_exact_slots_in_the_table_order()
    {
        Assert.Equal([PluralCategory.Other], PluralRules.Categories(PluralRules.RuleOther));
        Assert.Equal([PluralCategory.One, PluralCategory.Other], PluralRules.Categories(PluralRules.RuleOneOther));
    }

    [Theory]
    [InlineData("one")]
    [InlineData("")]
    [InlineData("zero-one-other")]
    public void An_unknown_rule_id_is_rejected_by_both_methods(string rule)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PluralRules.Categories(rule));
        Assert.Throws<ArgumentOutOfRangeException>(() => PluralRules.Select(rule, 0L));
    }

    [Fact]
    public void Categories_does_not_allocate_once_warmed_up()
    {
        // The type initializer and the JIT allocate legitimately; the steady-state call must not.
        _ = PluralRules.Categories(PluralRules.RuleOther);
        _ = PluralRules.Categories(PluralRules.RuleOneOther);

        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = PluralRules.Categories(PluralRules.RuleOther);
        _ = PluralRules.Categories(PluralRules.RuleOneOther);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(before, after);
    }
}
