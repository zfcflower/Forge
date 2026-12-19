using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Forge.App.ViewModels;

/// <summary>
/// A transcript's rounds flattened into a single observable list of rows: every round's <see cref="TranscriptRoundViewModel.Rows"/>
/// in round order, kept in step with round additions, prepends, removals, collapses, and block updates using single range
/// notifications.
/// <para>The collection names its transcript so any list displaying it follows <see cref="TranscriptViewModel.Prepended"/> and
/// <see cref="TranscriptViewModel.IsPrepending"/>. UI thread only, like the rounds it mirrors.</para>
/// </summary>
internal sealed class TranscriptRowCollection : ReadOnlyObservableCollection<object>
{
    private readonly RangeObservableCollection<object> flatRows;
    private readonly ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds;
    private readonly Dictionary<object, TranscriptRoundViewModel> roundOfRows = new(ReferenceEqualityComparer.Instance);

    private TranscriptRowCollection(
        TranscriptViewModel owner,
        RangeObservableCollection<object> flatRows,
        ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds)
        : base(flatRows)
    {
        Owner = owner;
        this.flatRows = flatRows;
        this.rounds = rounds;

        var initial = new List<object>();
        for (var i = 0; i < rounds.Count; i++)
        {
            var round = rounds[i];
            SubscribeRound(round);
            foreach (var row in round.Rows)
            {
                initial.Add(row);
            }
        }

        if (initial.Count > 0)
        {
            flatRows.InsertRange(0, initial);
        }

        ((INotifyCollectionChanged)rounds).CollectionChanged += OnRoundsChanged;
    }

    internal static TranscriptRowCollection For(TranscriptViewModel owner, ReadOnlyObservableCollection<TranscriptRoundViewModel> rounds) =>
        new(owner, [], rounds);

    public TranscriptViewModel Owner { get; }

    /// <summary>The flat list index of the first row of the round at <paramref name="roundIndex"/>, or -1 when there is none.</summary>
    internal int IndexOfRound(int roundIndex)
    {
        if (roundIndex < 0 || roundIndex >= rounds.Count)
        {
            return -1;
        }

        var flatIndex = 0;
        for (var i = 0; i < roundIndex; i++)
        {
            flatIndex += rounds[i].Rows.Count;
        }

        return rounds[roundIndex].Rows.Count > 0 && flatIndex < flatRows.Count ? flatIndex : -1;
    }

    private void SubscribeRound(TranscriptRoundViewModel round)
    {
        roundOfRows[round.Rows] = round;
        ((INotifyCollectionChanged)round.Rows).CollectionChanged += OnRoundRowsChanged;
    }

    private void UnsubscribeRound(TranscriptRoundViewModel round)
    {
        if (roundOfRows.Remove(round.Rows))
        {
            ((INotifyCollectionChanged)round.Rows).CollectionChanged -= OnRoundRowsChanged;
        }
    }

    private void OnRoundsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: > 0 } added:
            {
                var at = FlatStartOfRound(e.NewStartingIndex);
                if (added.Count == 1)
                {
                    var round = (TranscriptRoundViewModel)added[0]!;
                    SubscribeRound(round);
                    var rows = round.Rows;
                    if (rows.Count == 1)
                    {
                        flatRows.Insert(at, rows[0]);
                    }
                    else if (rows.Count > 1)
                    {
                        flatRows.InsertRange(at, rows);
                    }

                    break;
                }

                var total = 0;
                for (var i = 0; i < added.Count; i++)
                {
                    total += ((TranscriptRoundViewModel)added[i]!).Rows.Count;
                }

                var batch = new List<object>(total);
                for (var i = 0; i < added.Count; i++)
                {
                    var round = (TranscriptRoundViewModel)added[i]!;
                    SubscribeRound(round);
                    var rows = round.Rows;
                    for (var r = 0; r < rows.Count; r++)
                    {
                        batch.Add(rows[r]);
                    }
                }

                if (batch.Count == 1)
                {
                    flatRows.Insert(at, batch[0]);
                }
                else if (batch.Count > 1)
                {
                    flatRows.InsertRange(at, batch);
                }

                break;
            }

            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: > 0 } removed:
            {
                var at = FlatStartOfRound(e.OldStartingIndex);
                var removeCount = 0;
                for (var i = 0; i < removed.Count; i++)
                {
                    var round = (TranscriptRoundViewModel)removed[i]!;
                    UnsubscribeRound(round);
                    removeCount += round.Rows.Count;
                }

                if (removeCount == 1)
                {
                    flatRows.RemoveAt(at);
                }
                else if (removeCount > 1)
                {
                    flatRows.RemoveRange(at, removeCount);
                }

                break;
            }

            default:
                RebuildAll();
                break;
        }
    }

    private void OnRoundRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (sender is null || !roundOfRows.TryGetValue(sender, out var round))
        {
            return;
        }

        var roundStart = 0;
        var found = false;
        for (var i = 0; i < rounds.Count; i++)
        {
            if (ReferenceEquals(rounds[i], round))
            {
                found = true;
                break;
            }

            roundStart += rounds[i].Rows.Count;
        }

        if (!found)
        {
            return;
        }

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: > 0 } added:
            {
                var at = roundStart + e.NewStartingIndex;
                if (added.Count == 1)
                {
                    flatRows.Insert(at, added[0]!);
                }
                else
                {
                    var batch = new List<object>(added.Count);
                    for (var i = 0; i < added.Count; i++)
                    {
                        batch.Add(added[i]!);
                    }

                    flatRows.InsertRange(at, batch);
                }

                break;
            }

            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: > 0 } removed:
            {
                var at = roundStart + e.OldStartingIndex;
                if (removed.Count == 1)
                {
                    flatRows.RemoveAt(at);
                }
                else
                {
                    flatRows.RemoveRange(at, removed.Count);
                }

                break;
            }

            case NotifyCollectionChangedAction.Replace when e.NewItems is { Count: > 0 } replaced:
            {
                for (var i = 0; i < replaced.Count; i++)
                {
                    flatRows[roundStart + e.NewStartingIndex + i] = replaced[i]!;
                }

                break;
            }

            default:
                RebuildAll();
                break;
        }
    }

    private int FlatStartOfRound(int roundIndex)
    {
        var at = 0;
        var limit = Math.Min(roundIndex, rounds.Count);
        for (var i = 0; i < limit; i++)
        {
            at += rounds[i].Rows.Count;
        }

        return at;
    }

    private void RebuildAll()
    {
        foreach (var rows in roundOfRows.Keys)
        {
            ((INotifyCollectionChanged)rows).CollectionChanged -= OnRoundRowsChanged;
        }

        roundOfRows.Clear();

        var total = 0;
        for (var i = 0; i < rounds.Count; i++)
        {
            total += rounds[i].Rows.Count;
        }

        var all = new List<object>(total);
        for (var i = 0; i < rounds.Count; i++)
        {
            var round = rounds[i];
            SubscribeRound(round);
            var rows = round.Rows;
            for (var r = 0; r < rows.Count; r++)
            {
                all.Add(rows[r]);
            }
        }

        flatRows.ReplaceAll(all);
    }
}
