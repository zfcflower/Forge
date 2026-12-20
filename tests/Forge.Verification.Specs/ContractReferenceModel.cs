using Forge.Abstractions;
using Forge.Verification;

namespace Forge.Verification.Specs;

/// <summary>Abstract actions the shared contract lifecycle reference model understands.</summary>
public enum ContractActionKind
{
    Lock,
    EditProduct,
    EditContract,
    Tamper,
    Verify,
    ChangePolicy,
    Unlock,
}

/// <summary>One abstract state of the contract lifecycle shared by formal and real E2E checks.</summary>
public sealed record ContractSnapshot(
    ContractPhase Phase,
    int ContractRevision,
    int WorkspaceRevision,
    int? LockedContractRevision,
    bool HasReceipt,
    int ReceiptContractRevision,
    int ReceiptWorkspaceRevision,
    VerificationPolicy Policy,
    VerificationPolicy? ReceiptPolicy);

/// <summary>Raised when a snapshot violates a global contract-lifecycle invariant.</summary>
public sealed class ContractInvariantException(string message) : Exception(message);

/// <summary>The one shared invariant checker: both FormalTests and E2ETests call this exact code.</summary>
public static class ContractInvariants
{
    public static void Check(ContractSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.ContractRevision < 0 || snapshot.WorkspaceRevision < 0)
        {
            throw new ContractInvariantException("Revisions must be non-negative.");
        }

        if (snapshot.Phase == ContractPhase.Unlocked)
        {
            if (snapshot.LockedContractRevision is not null)
            {
                throw new ContractInvariantException("An unlocked contract cannot keep a locked baseline revision.");
            }

            if (snapshot.HasReceipt)
            {
                throw new ContractInvariantException("An unlocked contract cannot hold an active verification receipt.");
            }
        }
        else if (snapshot.LockedContractRevision is not { } locked)
        {
            throw new ContractInvariantException("A locked or tampered contract must retain its baseline revision.");
        }
        else if (snapshot.Phase == ContractPhase.Locked && snapshot.ContractRevision != locked)
        {
            throw new ContractInvariantException("A locked contract baseline revision moved without entering the tampered phase.");
        }

        if (snapshot.HasReceipt)
        {
            if (snapshot.Phase == ContractPhase.Tampered)
            {
                throw new ContractInvariantException("A tampered contract cannot hold a verification receipt.");
            }

            if (snapshot.ReceiptWorkspaceRevision != snapshot.WorkspaceRevision)
            {
                throw new ContractInvariantException("A receipt for an old workspace revision cannot be valid.");
            }

            if (snapshot.ReceiptContractRevision != snapshot.ContractRevision)
            {
                throw new ContractInvariantException("A receipt for an old contract revision cannot be valid.");
            }

            if (snapshot.ReceiptPolicy != snapshot.Policy)
            {
                throw new ContractInvariantException("A receipt produced under another policy snapshot cannot be valid.");
            }
        }
    }
}

/// <summary>Reference transition model used by CsCheck property tests.</summary>
public static class ContractReferenceModel
{
    public static ContractSnapshot Initial(VerificationPolicy policy) =>
        new(ContractPhase.Unlocked, 0, 0, null, false, 0, 0, policy, null);

    public static ContractSnapshot Apply(ContractSnapshot state, ContractActionKind action)
    {
        ArgumentNullException.ThrowIfNull(state);
        var next = action switch
        {
            ContractActionKind.Lock when state.Phase == ContractPhase.Unlocked =>
                state with
                {
                    Phase = ContractPhase.Locked,
                    LockedContractRevision = state.ContractRevision,
                    HasReceipt = false,
                    ReceiptPolicy = null,
                },
            ContractActionKind.EditProduct when state.Phase == ContractPhase.Locked =>
                state with { WorkspaceRevision = state.WorkspaceRevision + 1, HasReceipt = false, ReceiptPolicy = null },
            ContractActionKind.EditContract when state.Phase == ContractPhase.Unlocked =>
                state with { ContractRevision = state.ContractRevision + 1, HasReceipt = false, ReceiptPolicy = null },
            ContractActionKind.EditContract when state.Phase == ContractPhase.Locked =>
                state with
                {
                    ContractRevision = state.ContractRevision + 1,
                    Phase = ContractPhase.Tampered,
                    HasReceipt = false,
                    ReceiptPolicy = null,
                },
            ContractActionKind.Tamper when state.Phase == ContractPhase.Locked =>
                state with
                {
                    ContractRevision = state.ContractRevision + 1,
                    Phase = ContractPhase.Tampered,
                    HasReceipt = false,
                    ReceiptPolicy = null,
                },
            ContractActionKind.Verify when state.Phase != ContractPhase.Tampered =>
                state with
                {
                    HasReceipt = true,
                    ReceiptContractRevision = state.ContractRevision,
                    ReceiptWorkspaceRevision = state.WorkspaceRevision,
                    ReceiptPolicy = state.Policy,
                },
            ContractActionKind.ChangePolicy =>
                state with
                {
                    Policy = state.Policy with { RejectVacuousProofs = !state.Policy.RejectVacuousProofs },
                    HasReceipt = false,
                    ReceiptPolicy = null,
                },
            ContractActionKind.Unlock when state.Phase != ContractPhase.Unlocked =>
                state with
                {
                    Phase = ContractPhase.Unlocked,
                    LockedContractRevision = null,
                    HasReceipt = false,
                    ReceiptPolicy = null,
                },
            _ => state,
        };
        return next;
    }
}

/// <summary>Mapping from persisted harness state to the shared invariant snapshot used by E2E tests.</summary>
public static class ContractSnapshotMapper
{
    public static ContractSnapshot FromPersisted(
        ContractState state,
        VerificationPolicy policy,
        int workspaceRevision)
    {
        ArgumentNullException.ThrowIfNull(state);
        var receiptValid = state.Receipt is { } receipt && receipt.Policy == policy && state.Phase != ContractPhase.Tampered;
        var contractRevision = state.ContractFiles.Count;
        return new ContractSnapshot(
            state.Phase,
            contractRevision,
            workspaceRevision,
            state.Phase == ContractPhase.Unlocked ? null : contractRevision,
            receiptValid,
            receiptValid ? contractRevision : 0,
            receiptValid ? workspaceRevision : 0,
            policy,
            receiptValid ? policy : null);
    }
}
