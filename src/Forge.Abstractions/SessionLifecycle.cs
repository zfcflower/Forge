namespace Forge.Abstractions;

/// <summary>How a session's context began (<c>sessions.origin_kind</c>).</summary>
public enum SessionOrigin
{
    /// <summary>A fresh session with no carried-over context (also every session stored before v9).</summary>
    Cold,

    /// <summary>Started from an empty context (fork / blank session).</summary>
    Blank,

    /// <summary>An existing session that was resumed (continue / restore); recorded for diagnostics only.</summary>
    Resume,
}

/// <summary>Kinds of <see cref="StorageNotice"/>.</summary>
public static class StorageNoticeKinds
{
    /// <summary>The v5 migration archived duplicate Active root sessions of one workspace.</summary>
    public const string DedupeArchived = "dedupe-archived";

    /// <summary>Startup self-heal soft-deleted sessions whose directory is gone.</summary>
    public const string HealDeleted = "heal-deleted";
}

/// <summary>
/// One row of <c>storage_notices</c>: something the storage layer changed on its own that the user must hear about.
/// <paramref name="PayloadJson"/> is <c>{"sessionIds":[...]}</c> for both current kinds; <paramref name="SessionIds"/>
/// is that list, parsed.
/// </summary>
public sealed record StorageNotice(
    long Id,
    string Kind,
    IReadOnlyList<string> SessionIds,
    string PayloadJson,
    DateTimeOffset CreatedAt);
