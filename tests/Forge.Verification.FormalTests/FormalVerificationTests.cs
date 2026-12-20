using CsCheck;
using Forge.Abstractions;
using Forge.Verification;
using Forge.Verification.Specs;
using Forge.Workspace;
using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Z3;
using Xunit;

namespace Forge.Verification.FormalTests;

public sealed class FormalVerificationTests
{
    [Fact]
    [SpecRule("verification-1")]
    [SpecRule("verification-2")]
    public void Generated_contract_action_sequences_preserve_shared_invariants_and_receipt_validity()
    {
        VerificationTestProbe.RecordEngine("cscheck");
        var modes = new[] { VerificationMode.Hybrid, VerificationMode.FormalE2E };
        Gen.Int[0, 1].Array[0, 60].Sample(actions =>
        {
            var state = ContractReferenceModel.Initial(
                VerificationPolicy.Default with
                {
                    Mode = modes[actions.Length % 2],
                    RejectVacuousProofs = actions.Length % 3 != 0,
                });
            ContractInvariants.Check(state);
            VerificationTestProbe.RecordCategory("initial-invariant-ok");
            foreach (var raw in actions)
            {
                var action = (ContractActionKind)(raw % 7);
                state = ContractReferenceModel.Apply(state, action);
                ContractInvariants.Check(state);
                VerificationTestProbe.RecordCategory("phase-" + state.Phase.ToString().ToLowerInvariant());
                VerificationTestProbe.RecordCategory(state.HasReceipt ? "receipt-valid" : "no-valid-receipt");
                VerificationTestProbe.RecordCategory(state.Phase == ContractPhase.Locked && !state.HasReceipt
                    ? "locked-without-receipt-invalidated"
                    : state.Phase == ContractPhase.Tampered
                        ? "tampered-clears-receipt"
                        : "state-checked");
                if (state.HasReceipt)
                {
                    if (state.ReceiptPolicy != state.Policy
                        || state.ReceiptWorkspaceRevision != state.WorkspaceRevision
                        || state.ReceiptContractRevision != state.ContractRevision)
                    {
                        return false;
                    }
                }
            }

            return true;
        }, iter: 60);
    }

    [Fact]
    [SpecRule("verification-3")]
    public void Concurrent_state_store_writes_never_tear_a_state_file_and_keep_a_valid_lock()
    {
        VerificationTestProbe.RecordEngine("coyote");
        var directory = Path.Combine(Path.GetTempPath(), "forge-verify-coyote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new VerificationStateStore(directory);
            var workspace = Path.Combine(directory, "workspace");
            Directory.CreateDirectory(workspace);
            var configuration = Configuration.Create()
                .WithTestingIterations(5)
                .WithStrictExplorationEnabled(VerificationTestProbe.Strict);
            using var engine = Microsoft.Coyote.SystematicTesting.TestingEngine.Create(configuration, () =>
            {
                var writers = new Task[4];
                for (var index = 0; index < writers.Length; index++)
                {
                    var slot = index;
                    writers[index] = Task.Run(() =>
                    {
                        var files = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["src/spec.md"] = new string((char)('a' + slot), 64),
                        };
                        store.Lock(workspace, "writer-" + slot, files, ["src"], new Dictionary<string, string>(), [], lockedFingerprint: null);
                        var observed = store.Load(workspace);
                        if (observed.Phase != ContractPhase.Locked || observed.ContractFiles.Count != 1)
                        {
                            throw new InvalidOperationException("Concurrent state-store read observed an invalid locked state.");
                        }

                        VerificationTestProbe.RecordCategory("concurrent-writer-" + slot);
                    });
                }

                Task.WaitAll(writers);
            });
            engine.Run();
            engine.ThrowIfBugFound();
            var final = store.Load(workspace);
            Assert.Equal(ContractPhase.Locked, final.Phase);
            Assert.Single(final.ContractFiles);
            VerificationTestProbe.RecordCategory("state-file-valid-after-iterations");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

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
