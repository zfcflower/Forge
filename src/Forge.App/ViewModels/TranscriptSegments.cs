using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Forge.App.ViewModels;

/// <summary>
/// One run of at most <see cref="TranscriptSegmentCollection.RowsPerSegment"/> consecutive rows of a round: what the
/// transcript list hosts as one item. A long agentic turn is one round of hundreds of rows; hosting the round as one item
/// realized every one of them as long as any part of it was on screen. A segment is the round cut into pieces the list can
/// realize and recycle one by one, while the round stays the model's unit.
/// </summary>
internal sealed class TranscriptSegmentViewModel : ObservableObject
{
    private readonly ObservableCollection<object> rows = [];
    private bool continuesAbove;
    private bool continuesBelow;

    internal TranscriptSegmentViewModel(TranscriptRoundViewModel round)
    {
        Round = round;
        Rows = new ReadOnlyObservableCollection<object>(rows);
    }

    /// <summary>The round these rows belong to.</summary>
    public TranscriptRoundViewModel Round { get; }

    /// <summary>The rows, in the round's order; the segment template binds a plain item host to it.</summary>
    public ReadOnlyObservableCollection<object> Rows { get; }

    /// <summary>An earlier segment of the same round sits above: the axis enters this segment's first row from the top.</summary>
    public bool ContinuesAbove
    {
        get => continuesAbove;
        internal set => Set(ref continuesAbove, value);
    }

    /// <summary>A later segment of the same round follows: the axis leaves this segment's last row at the bottom.</summary>
    public bool ContinuesBelow
    {
        get => continuesBelow;
        internal set => Set(ref continuesBelow, value);
    }

    internal ObservableCollection<object> RowList => rows;
}

/// <summary>
/// A transcript's rounds as the list shows them: every round as consecutive segments, kept in step with the rounds and with
/// each round's rows. A change to a round's rows touches only the segments from the changed row on, and inside each of those
/// only the rows that actually moved, so the common case - a block inserted before the round's closing rows - moves at most the
/// closing rows into the next segment instead of rebuilding the round. Every round has at least one segment, an empty round an
/// empty one, so a round and its first segment always exist together.
/// <para>The collection names its transcript, so the list displaying it follows that transcript's own signals (see
/// <c>TranscriptFollower</c>). UI thread only, like the rounds it mirrors.</para>
/// </summary>
internal sealed class TranscriptSegmentCollection : ReadOnlyObservableCollection<TranscriptSegmentViewModel>
{
    /// <summary>
    /// Rows per segment. Measured (forge-app SPEC, transcript round segments): four already realizes as little as one row per
    /// item would, and every doubling beyond that realizes visibly more around the viewport.
    /// </summary>
    internal const int RowsPerSegment = 4;

    private readonly ObservableCollection<TranscriptSegmentViewModel> segments;
    private readonly ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds;
    private readonly Dictionary<TranscriptRoundViewModel, List<TranscriptSegmentViewModel>> byRound = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, TranscriptRoundViewModel> roundOfRows = new(ReferenceEqualityComparer.Instance);

    private TranscriptSegmentCollection(
        TranscriptViewModel owner,
        ObservableCollection<TranscriptSegmentViewModel> segments,
        ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds)
        : base(segments)
    {
        Owner = owner;
        this.segments = segments;
        this.rounds = rounds;
        for (var index = 0; index < rounds.Count; index++)
        {
            Attach(rounds[index], segments.Count);
        }

        ((INotifyCollectionChanged)rounds).CollectionChanged += OnRoundsChanged;
    }

    internal static TranscriptSegmentCollection For(TranscriptViewModel owner, ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds) =>
        new(owner, [], rounds);

    public TranscriptViewModel Owner { get; }

    /// <summary>The list index of the first segment of the round at <paramref name="roundIndex"/>, or -1 when there is none.</summary>
    internal int IndexOfRound(int roundIndex) =>
        roundIndex >= 0 && roundIndex < rounds.Count ? segments.IndexOf(byRound[rounds[roundIndex]][0]) : -1;

    private void OnRoundsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { } added:
                for (var offset = 0; offset < added.Count; offset++)
                {
                    var next = e.NewStartingIndex + offset + 1;
                    var at = next < rounds.Count && byRound.TryGetValue(rounds[next], out var following)
                        ? segments.IndexOf(following[0])
                        : segments.Count;
                    Attach((TranscriptRoundViewModel)added[offset]!, at);
                }

                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { } removed:
                foreach (TranscriptRoundViewModel round in removed)
                {
                    Detach(round);
                }

                break;
            default:
                foreach (var round in byRound.Keys.ToList())
                {
                    Detach(round);
                }

                segments.Clear();
                for (var index = 0; index < rounds.Count; index++)
                {
                    Attach(rounds[index], segments.Count);
                }

                break;
        }
    }

    private void Attach(TranscriptRoundViewModel round, int at)
    {
        var list = new List<TranscriptSegmentViewModel>();
        byRound[round] = list;
        roundOfRows[round.Rows] = round;
        var needed = SegmentsFor(round.Rows.Count);
        for (var k = 0; k < needed; k++)
        {
            var segment = new TranscriptSegmentViewModel(round);
            Fill(segment.RowList, round.Rows, k * RowsPerSegment);
            list.Add(segment);
        }

        Mark(list);
        foreach (var segment in list)
        {
            segments.Insert(at++, segment);
        }

        ((INotifyCollectionChanged)round.Rows).CollectionChanged += OnRowsChanged;
    }

    private void Detach(TranscriptRoundViewModel round)
    {
        if (!byRound.Remove(round, out var list))
        {
            return;
        }

        ((INotifyCollectionChanged)round.Rows).CollectionChanged -= OnRowsChanged;
        roundOfRows.Remove(round.Rows);
        foreach (var segment in list)
        {
            segments.Remove(segment);
        }
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (sender is null || !roundOfRows.TryGetValue(sender, out var round))
        {
            return;
        }

        var from = e.Action switch
        {
            NotifyCollectionChangedAction.Add => e.NewStartingIndex,
            NotifyCollectionChangedAction.Remove => e.OldStartingIndex,
            NotifyCollectionChangedAction.Replace => e.NewStartingIndex,
            NotifyCollectionChangedAction.Move => Math.Min(e.OldStartingIndex, e.NewStartingIndex),
            _ => 0,
        };
        Resync(round, Math.Max(0, from));
    }

    /// <summary>Brings the round's segments in line with its rows from row <paramref name="from"/> on.</summary>
    private void Resync(TranscriptRoundViewModel round, int from)
    {
        var list = byRound[round];
        var rows = round.Rows;
        var needed = SegmentsFor(rows.Count);
        for (var k = Math.Min(from / RowsPerSegment, list.Count - 1); k < Math.Min(list.Count, needed); k++)
        {
            Fill(list[k].RowList, rows, k * RowsPerSegment);
        }

        if (list.Count > needed)
        {
            for (var k = list.Count - 1; k >= needed; k--)
            {
                segments.Remove(list[k]);
                list.RemoveAt(k);
            }
        }
        else if (list.Count < needed)
        {
            var at = segments.IndexOf(list[^1]) + 1;
            for (var k = list.Count; k < needed; k++)
            {
                // A segment arrives already saying it continues its round, as every list observer sees it on the add.
                var segment = new TranscriptSegmentViewModel(round) { ContinuesAbove = true };
                Fill(segment.RowList, rows, k * RowsPerSegment);
                list.Add(segment);
                segments.Insert(at++, segment);
            }
        }

        Mark(list);
    }

    private static int SegmentsFor(int rows) => Math.Max(1, (rows + RowsPerSegment - 1) / RowsPerSegment);

    /// <summary>
    /// Makes <paramref name="target"/> hold the round's rows from <paramref name="start"/> on (at most one segment's worth) with
    /// the fewest edits the usual change needs: a row already in place stays (and keeps its control), a row that is gone is
    /// removed where it was, and a row that arrived is inserted where it belongs.
    /// </summary>
    private static void Fill(ObservableCollection<object> target, IReadOnlyList<object> rows, int start)
    {
        var count = Math.Clamp(rows.Count - start, 0, RowsPerSegment);
        var index = 0;
        while (index < count || index < target.Count)
        {
            if (index >= count)
            {
                target.RemoveAt(index);
                continue;
            }

            var wanted = rows[start + index];
            if (index >= target.Count)
            {
                target.Add(wanted);
                index++;
                continue;
            }

            if (ReferenceEquals(target[index], wanted))
            {
                index++;
                continue;
            }

            if (IndexOf(target, wanted, index + 1) > index)
            {
                // The wanted row is further down: the one in its way left this stretch.
                target.RemoveAt(index);
                continue;
            }

            target.Insert(index, wanted);
            index++;
        }
    }

    private static int IndexOf(ObservableCollection<object> rows, object row, int from)
    {
        for (var index = from; index < rows.Count; index++)
        {
            if (ReferenceEquals(rows[index], row))
            {
                return index;
            }
        }

        return -1;
    }

    private static void Mark(List<TranscriptSegmentViewModel> list)
    {
        for (var k = 0; k < list.Count; k++)
        {
            list[k].ContinuesAbove = k > 0;
            list[k].ContinuesBelow = k < list.Count - 1;
        }
    }
}
