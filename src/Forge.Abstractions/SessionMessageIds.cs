using System.Globalization;

namespace Forge.Abstractions;

/// <summary>Stable string ids for session transcript rows. A message or a compaction row shares the session's sequence stream.</summary>
public static class SessionMessageIds
{
    public const string MessagePrefix = "m";
    public const string CompactionPrefix = "c";

    public static string ForMessage(long seq) => MessagePrefix + seq.ToString(CultureInfo.InvariantCulture);

    public static string ForCompaction(long seq) => CompactionPrefix + seq.ToString(CultureInfo.InvariantCulture);

    public static bool TryParse(string? id, out bool compaction, out long seq)
    {
        compaction = false;
        seq = 0;
        if (string.IsNullOrEmpty(id) || id.Length < 2)
        {
            return false;
        }

        switch (id[0])
        {
            case 'm':
                break;
            case 'c':
                compaction = true;
                break;
            default:
                return false;
        }

        return long.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out seq) && seq > 0;
    }
}
