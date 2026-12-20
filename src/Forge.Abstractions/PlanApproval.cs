using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Forge.Abstractions;

/// <summary>Where a session's plan stands for the approval gate; see <see cref="PlanApproval.Evaluate"/>.</summary>
public enum PlanApprovalState
{
    /// <summary>The session has no plan summary, so there is nothing the user could approve yet.</summary>
    NoSummary,

    /// <summary>A plan summary exists but the user has not approved what it and its steps say now.</summary>
    Pending,

    /// <summary>The user approved exactly the summary text and step set the session holds now.</summary>
    Approved,
}

/// <summary>
/// The plan approval contract: an approval is valid only while the plan summary text and the set of plan steps are both
/// the ones the user approved. Validity is computed from the stored approval each time it is asked, never switched off by
/// the writers of the plan, so no write path can forget to invalidate it. One definition shared by the <c>todo</c> tool
/// and the plan panel.
/// </summary>
public static class PlanApproval
{
    private const string FieldSeparator = "\u001F";
    private static readonly byte[] NewlineByte = [(byte)'\n'];

    /// <summary>The SHA-256 of the plan summary text (UTF-8), upper-case hex.</summary>
    public static string TextHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= 512)
        {
            Span<byte> buffer = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
            SHA256.TryHashData(buffer, hash, out _);
            return Convert.ToHexString(hash);
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(text.AsSpan(), rented);
            SHA256.TryHashData(rented.AsSpan(0, written), hash, out _);
            return Convert.ToHexString(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The SHA-256 of the plan's step set: every item that belongs to a group, as (group id, item id, title), sorted
    /// ordinally so neither the store's mixed layer order nor a user's drag changes it. Status, notes, summaries,
    /// verification and commit fields are left out: an agent's progress updates must not invalidate an approval. Loose
    /// items are left out too: they are not part of the plan until promoted.
    /// </summary>
    public static string StepsFingerprint(IEnumerable<TodoItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var keys = new List<string>();
        foreach (var item in items)
        {
            if (item.GroupId is not null)
            {
                keys.Add(string.Concat(item.GroupId, FieldSeparator, item.Id, FieldSeparator, item.Title));
            }
        }

        keys.Sort(StringComparer.Ordinal);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[]? rented = null;
        try
        {
            for (var index = 0; index < keys.Count; index++)
            {
                if (index > 0)
                {
                    hasher.AppendData(NewlineByte);
                }

                var key = keys[index];
                var byteCount = Encoding.UTF8.GetByteCount(key);
                if (rented is null || rented.Length < byteCount)
                {
                    if (rented is not null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                        rented = null;
                    }

                    rented = ArrayPool<byte>.Shared.Rent(byteCount);
                }

                var written = Encoding.UTF8.GetBytes(key.AsSpan(), rented);
                hasher.AppendData(rented.AsSpan(0, written));
            }

            hasher.TryGetHashAndReset(hash, out _);
            return Convert.ToHexString(hash);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// <see cref="PlanApprovalState.Approved"/> when the stored approval matches the current text and step set;
    /// <see cref="PlanApprovalState.NoSummary"/> without a summary; otherwise <see cref="PlanApprovalState.Pending"/>.
    /// </summary>
    public static PlanApprovalState Evaluate(PlanSummary? summary, IEnumerable<TodoItem> items)
    {
        if (summary is null)
        {
            return PlanApprovalState.NoSummary;
        }

        return summary.ApprovedTextHash is not null
               && summary.ApprovedStepsFingerprint is not null
               && string.Equals(summary.ApprovedTextHash, TextHash(summary.Text), StringComparison.Ordinal)
               && string.Equals(summary.ApprovedStepsFingerprint, StepsFingerprint(items), StringComparison.Ordinal)
            ? PlanApprovalState.Approved
            : PlanApprovalState.Pending;
    }

    /// <summary>
    /// The model-facing refusal for a state that is not <see cref="PlanApprovalState.Approved"/>: what is missing, then
    /// what to do instead, for every place that reviews a step under the approval. The text forbids <c>ask_user</c>: the
    /// approval is a button in the plan panel, and a question left unanswered would queue the user's approval message
    /// behind it.
    /// </summary>
    public static string Refusal(PlanApprovalState state) => state switch
    {
        PlanApprovalState.NoSummary =>
            "The plan has no summary yet, so there is nothing for the user to approve.\n"
            + "Write it with the 'planSummary' of the first todo add into a group (Summary, Changes and Testing sections), put every step of the plan into that group, then tell the user the plan waits for approval in the plan panel and end your turn. Do not use ask_user to ask for it; the user's approval or rejection reaches you as their next message.",
        PlanApprovalState.Pending =>
            "The plan is waiting for the user's approval: the plan summary or its steps changed since the last approval, or it was never approved.\n"
            + "Tell the user the plan is waiting for approval in the plan panel and end your turn. Do not use ask_user to ask for it; the user's approval or rejection reaches you as their next message.",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "An approved plan is never refused, and no other state exists."),
    };

    /// <summary>
    /// One model-facing line saying whether a step of the plan may start now, or what stands in the way - the
    /// <c>todo list</c> header carries it whenever the host requires approval. <see cref="Refusal"/> is read too late to be
    /// useful: an agent learns that the plan waits for the user only when its first step is refused, which is after the
    /// user has been staring at a checklist nothing moves on. Stated when the plan is laid out instead, the same fact says
    /// to write the summary before starting anything. The two blocked lines carry the same <c>ask_user</c> ban as
    /// <see cref="Refusal"/>: the header is where the model reads that the plan waits.
    /// </summary>
    public static string Status(PlanApprovalState state) => state switch
    {
        PlanApprovalState.NoSummary =>
            "plan approval is required and there is no summary yet: no step can start - write it with the 'planSummary' of an add into a group, then tell the user the plan waits for approval in the plan panel and end your turn (do not use ask_user for it).",
        PlanApprovalState.Pending =>
            "plan approval is required and the plan is not approved: no step can start - tell the user the plan waits for approval in the plan panel and end your turn (do not use ask_user for it).",
        PlanApprovalState.Approved =>
            "plan approval is required and the plan is approved: steps may start.",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No status line exists for this state."),
    };
}
