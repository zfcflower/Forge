namespace Forge.App.Views;

/// <summary>
/// Implemented by transcript row views that clear transient view state (markdown bindings, text selection, inner scroll
/// offsets) synchronously before returning to <see cref="TranscriptPanel"/>'s per-type reuse pool.
/// </summary>
internal interface IRecyclableRowView
{
    void ResetForReuse();
}
