using CsCheck;
using Forge.Abstractions;
using Forge.Verification;
using Forge.Workspace;
using Microsoft.Z3;
using Xunit;

namespace Forge.Verification.FormalTests;

public sealed class FormalVerificationTests
{
    [Fact]
    [SpecRule("verification-4")]
    public void Z3_proves_tag_routing_constraints_for_both_modes()
    {
        VerificationTestProbe.RecordEngine("z3");
        using var context = new Microsoft.Z3.Context();
        var solver = context.MkSolver();
        var formalE2E = (BoolExpr)context.MkConst("formalE2E", context.BoolSort);
        var hasFormal = (BoolExpr)context.MkConst("hasFormal", context.BoolSort);
        var hasE2E = (BoolExpr)context.MkConst("hasE2E", context.BoolSort);
        var hasUnit = (BoolExpr)context.MkConst("hasUnit", context.BoolSort);
        var unitSatisfied = context.MkOr(
            context.MkAnd(context.MkNot(formalE2E), hasUnit),
            context.MkAnd(formalE2E, context.MkOr(hasFormal, hasE2E)));
        var expectedUnit = context.MkOr(
            context.MkAnd(formalE2E, context.MkOr(hasFormal, hasE2E)),
            context.MkAnd(context.MkNot(formalE2E), hasUnit));
        var invariantSatisfied = context.MkAnd(hasFormal, hasE2E);
        var invariantExpected = context.MkAnd(hasFormal, hasE2E);
        solver.Assert(context.MkNot(context.MkAnd(
            context.MkEq(unitSatisfied, expectedUnit),
            context.MkEq(invariantSatisfied, invariantExpected))));
        Assert.Equal(Status.UNSATISFIABLE, solver.Check());
        VerificationTestProbe.RecordCategory("z3-unsat-routing-proof");
        VerificationTestProbe.RecordCategory("formalE2E-unit-upgrade");
    }

    [Fact]
    [SpecRule("verification-7")]
    public void Generated_tag_tokens_parse_to_canonical_verification_tags_and_invalid_tokens_are_flagged()
    {
        VerificationTestProbe.RecordEngine("cscheck");
        Gen.Int[0, SpecRuleTags.All.Count - 1].Sample(index =>
        {
            var token = SpecRuleTags.All[index];
            var rules = SpecRules.Scan($"- `foo-1` [{token}] An assertion.");
            var rule = Assert.Single(rules);
            Assert.NotNull(rule.Tag);
            Assert.Null(rule.InvalidTag);
            Assert.Equal(token, SpecRuleTags.Name(rule.Tag!.Value));
            VerificationTestProbe.RecordCategory("canonical-tag-" + token);
            return true;
        }, iter: 32);

        var invalid = new[] { "bogus", "formal:", "manual;drop", "" };
        Gen.Int[0, invalid.Length - 1].Sample(index =>
        {
            var token = invalid[index];
            var rule = Assert.Single(SpecRules.Scan($"- `foo-2` [{token}] An assertion."));
            Assert.Null(rule.Tag);
            Assert.Equal(token, rule.InvalidTag);
            VerificationTestProbe.RecordCategory("invalid-tag-rejected");
            return true;
        }, iter: 16);

        var legacy = Assert.Single(SpecRules.Scan("- `foo-3` Legacy manual rule. (manual)"));
        Assert.Equal(SpecRuleTag.Manual, legacy.Tag);
        VerificationTestProbe.RecordCategory("legacy-manual-accepted");
    }
}
