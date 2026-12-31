namespace Forge.Abstractions;

/// <summary>Structured failure text shared by the code that settles a compaction row as interrupted.</summary>
internal static class CompactionErrors
{
    public const string Interrupted = "compaction.interrupted";
    public const string InterruptedMessage = "Compaction was interrupted";
}
