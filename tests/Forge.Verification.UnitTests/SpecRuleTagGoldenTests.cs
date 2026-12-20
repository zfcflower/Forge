using Forge.Abstractions;
using Forge.Verification;
using Forge.Workspace;
using Xunit;

namespace Forge.Verification.UnitTests;

public sealed class SpecRuleTagGoldenTests
{
    [Fact]
    [SpecRule("verification-7")]
    public void Canonical_tags_invalid_tokens_and_legacy_manual_suffix_are_parsed_exactly()
    {
        var expected = new (string Token, SpecRuleTag Tag)[]
        {
            ("invariant", SpecRuleTag.Invariant),
            ("formal:cscheck", SpecRuleTag.FormalCsCheck),
            ("formal:coyote", SpecRuleTag.FormalCoyote),
            ("formal:z3", SpecRuleTag.FormalZ3),
            ("formal:dafny", SpecRuleTag.FormalDafny),
            ("e2e", SpecRuleTag.E2E),
            ("unit", SpecRuleTag.Unit),
            ("manual", SpecRuleTag.Manual),
        };
        foreach (var (token, tag) in expected)
        {
            var rule = Assert.Single(SpecRules.Scan($"- `demo-1` [{token}] Assertion."));
            Assert.Equal(tag, rule.Tag);
            Assert.Null(rule.InvalidTag);
            Assert.Equal(token, SpecRuleTags.Name(tag));
        }

        var invalid = Assert.Single(SpecRules.Scan("- `demo-2` [bogus] Assertion."));
        Assert.Null(invalid.Tag);
        Assert.Equal("bogus", invalid.InvalidTag);

        var legacy = Assert.Single(SpecRules.Scan("- `demo-3` Legacy criteria. (manual)"));
        Assert.Equal(SpecRuleTag.Manual, legacy.Tag);
        Assert.Null(legacy.InvalidTag);

        var codeBlock = SpecRules.Scan("```md\n- `demo-4` [e2e] Example in code fence.\n```\n");
        Assert.Empty(codeBlock);
    }
}
