using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Approval;

/// <summary>
/// The approval queue as the shell shows it in the bottom-right corner: one card per waiting tool call or staged
/// extension, collapsed to a header with the pending count. The view model owns the expand/collapse state and forwards the
/// queue's own observable list, so the queue stays the single owner of the cards.
/// <para>UI thread only: it is created by the composition root and driven by the queue's UI-thread events.</para>
/// </summary>
internal sealed class ApprovalQueueViewModel : NotifyingObject, IDisposable
{
    /// <summary>How often a waiting card re-reads its own age; a person reads minutes, not seconds.</summary>
    private static readonly TimeSpan WaitingTick = TimeSpan.FromSeconds(15);

    private readonly ApprovalQueue queue;
    private readonly DispatcherTimer? waiter;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool isExpanded = true;
    private bool disposed;

    public ApprovalQueueViewModel(ApprovalQueue queue)
    {
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        ToggleCommand = new RelayCommand(Toggle);
        queue.CardAdded += OnCardAdded;
        queue.Changed += OnQueueChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        // One ticker for the whole queue, not one per card, and none at all while the queue is empty: an idle app should not
        // wake up to age a card that does not exist. A card nobody answered has to be visible as such, which is the point.
        waiter = new DispatcherTimer { Interval = WaitingTick, IsEnabled = false };
        waiter.Tick += (_, _) => AgeCards();
    }

    /// <summary>The queued cards; the same list the queue owns.</summary>
    public RangeObservableCollection<ApprovalCardViewModel> Items => queue.Items;

    public bool HasItems => queue.Items.Count > 0;

    /// <summary>Count next to the collapsed header.</summary>
    public int Count => queue.Items.Count;

    public string CountText => Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The queue starts expanded; collapsing leaves the header (and the count) on screen.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        private set => SetAndNotify(ref isExpanded, value, nameof(ToggleText));
    }

    public string ToggleText => IsExpanded ? ExtensionsStrings.ExtensionsQueueCollapse : ExtensionsStrings.ExtensionsQueueExpand;

    public RelayCommand ToggleCommand { get; }

    /// <summary>Opens the panel without changing a decision; the settings section uses it to reveal a card.</summary>
    public void Expand() => IsExpanded = true;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        waiter?.Stop();
        queue.CardAdded -= OnCardAdded;
        queue.Changed -= OnQueueChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void Toggle() => IsExpanded = !IsExpanded;

    private void OnCardAdded(ApprovalCardViewModel card)
    {
        IsExpanded = true;
        AgeCards();
        waiter?.Start();
    }

    /// <summary>Re-reads every tool card's age; the ticking stops as soon as nothing is left to age.</summary>
    private void AgeCards()
    {
        if (disposed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var card in queue.Items)
        {
            if (card is ToolApprovalCardViewModel tool)
            {
                tool.RefreshWait(now);
            }
        }

        if (queue.Items.Count == 0)
        {
            waiter?.Stop();
        }
    }

    private void OnQueueChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the header text is bound on
        // the thread that built the queue.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(ToggleText));
    }
}
