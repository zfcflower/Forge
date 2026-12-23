using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>
/// One background tool job as the transcript segment and the bottom job panel show it. The tracker's session events and
/// snapshot seed it; its elapsed text is refreshed by the session's one-second clock only while it runs.
/// </summary>
internal sealed class BackgroundJobViewModel : NotifyingObject
{
    private readonly SessionWorkspaceViewModel owner;
    private BackgroundJobState state;
    private TimeSpan elapsed;
    private string tail = string.Empty;
    private string body = string.Empty;
    private string cachedElapsedText = string.Empty;
    private string lastDescription;

    public BackgroundJobViewModel(
        SessionWorkspaceViewModel owner,
        string id,
        string kind,
        string description,
        string sessionId,
        string ownerSessionId,
        string? agentId,
        string? callId,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        BackgroundJobState state,
        string? tail,
        string? body,
        long sequence)
    {
        this.owner = owner;
        Id = id;
        Sequence = sequence;
        Kind = kind;
        lastDescription = description;
        SessionId = sessionId;
        OwnerSessionId = ownerSessionId;
        AgentId = agentId;
        CallId = callId;
        StartedAt = startedAt;
        this.elapsed = elapsed;
        this.state = state;
        this.tail = tail ?? string.Empty;
        this.body = body ?? string.Empty;
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
    }

    public string Id { get; }

    /// <summary>The job's start sequence in its session view: the ordering key inside a state group, so a move the list made never becomes a job's position.</summary>
    public long Sequence { get; }

    public string Kind { get; }

    public string Description => lastDescription;

    public string SessionId { get; }

    public string OwnerSessionId { get; }

    public string? AgentId { get; }

    public string? CallId { get; }

    public DateTimeOffset StartedAt { get; }

    public BackgroundJobState State => state;

    public bool IsRunning => state == BackgroundJobState.Running;

    public bool IsFinished => state != BackgroundJobState.Running;

    public bool IsError => state == BackgroundJobState.Error;

    public bool IsCancelled => state == BackgroundJobState.Cancelled;

    public string StatusText => Loc.Instance[state switch
    {
        BackgroundJobState.Running => "session.backgroundJobs.status.running",
        BackgroundJobState.Completed => "session.backgroundJobs.status.completed",
        BackgroundJobState.Error => "session.backgroundJobs.status.error",
        _ => "session.backgroundJobs.status.cancelled",
    }];

    public string KindLabel => Loc.Instance[Kind switch
    {
        BackgroundJobKinds.CodeMode => "session.backgroundJobs.kind.script",
        _ => "session.backgroundJobs.kind.shell",
    }];

    public string AgentLabel => string.IsNullOrEmpty(AgentId) || string.Equals(AgentId, "root", StringComparison.Ordinal)
        ? Loc.Instance["session.backgroundJobs.agent.main"]
        : AgentId!;

    public string Title => KindLabel;

    public TimeSpan Elapsed => elapsed;

    public string ElapsedText => cachedElapsedText.Length > 0
        ? cachedElapsedText
        : (cachedElapsedText = TextFormat.Duration(elapsed));

    public string OutputText => IsRunning
        ? (tail.Length > 0 ? tail : body)
        : body;

    public bool HasOutput => OutputText.Length > 0;

    public string OutputLabel => Loc.Instance[IsRunning ? "session.backgroundJobs.output.live" : "session.backgroundJobs.output.result"];

    public bool CanCancel => IsRunning;

    public RelayCommand CancelCommand { get; }

    /// <summary>UI thread, once per session clock tick; refreshes only the displayed elapsed while the job runs.</summary>
    internal void Tick(DateTimeOffset now)
    {
        if (!IsRunning)
        {
            return;
        }

        var next = now > StartedAt ? now - StartedAt : TimeSpan.Zero;
        elapsed = next;
        var text = TextFormat.Duration(next);
        if (string.Equals(text, cachedElapsedText, StringComparison.Ordinal))
        {
            return;
        }

        cachedElapsedText = text;
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(Elapsed));
    }

    internal void ApplyProgress(string? output)
    {
        if (!IsRunning || output is null || string.Equals(tail, output, StringComparison.Ordinal))
        {
            return;
        }

        tail = output;
        OnPropertyChanged(nameof(OutputText));
        OnPropertyChanged(nameof(HasOutput));
    }

    internal void ApplyFinished(BackgroundJobState outcome, TimeSpan finalElapsed, string? finalBody)
    {
        var wasRunning = IsRunning;
        var outputChanged = tail.Length > 0 || finalBody is not null;
        state = outcome;
        tail = string.Empty;
        if (finalElapsed > elapsed)
        {
            elapsed = finalElapsed;
            cachedElapsedText = string.Empty;
            OnPropertyChanged(nameof(Elapsed));
            OnPropertyChanged(nameof(ElapsedText));
        }

        if (finalBody is not null)
        {
            body = finalBody;
        }

        if (outputChanged || wasRunning)
        {
            OnPropertyChanged(nameof(OutputText));
            OnPropertyChanged(nameof(HasOutput));
        }

        if (wasRunning)
        {
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsFinished));
            OnPropertyChanged(nameof(IsError));
            OnPropertyChanged(nameof(IsCancelled));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(OutputLabel));
            OnPropertyChanged(nameof(CanCancel));
            CancelCommand.NotifyCanExecuteChanged();
        }
    }

    internal void ApplyDescription(string description)
    {
        if (string.Equals(lastDescription, description, StringComparison.Ordinal))
        {
            return;
        }

        lastDescription = description;
        OnPropertyChanged(nameof(Description));
    }

    internal void RefreshText()
    {
        cachedElapsedText = TextFormat.Duration(elapsed);
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(AgentLabel));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(OutputLabel));
    }

    private void Cancel() => owner.CancelBackgroundJob(this);
}

/// <summary>The bottom group's singleton job panel: one session's jobs, selection and the actions the view binds.</summary>
internal sealed class BackgroundJobsPanelViewModel : NotifyingObject, IDisposable
{
    private readonly SessionWorkspaceViewModel owner;
    private BackgroundJobViewModel? selectedJob;
    private bool disposed;

    public BackgroundJobsPanelViewModel(SessionWorkspaceViewModel owner)
    {
        this.owner = owner;
        ClearCompletedCommand = new RelayCommand(owner.ClearCompletedBackgroundJobs, () => CanClearCompleted);
        owner.BackgroundJobs.CollectionChanged += OnJobsChanged;
    }

    public ObservableCollection<BackgroundJobViewModel> Jobs => owner.BackgroundJobs;

    public BackgroundJobViewModel? SelectedJob
    {
        get => selectedJob;
        set
        {
            if (Set(ref selectedJob, value))
            {
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => selectedJob is not null;

    public int RunningCount => owner.RunningBackgroundJobCount;

    public bool HasJobs => Jobs.Count > 0;

    public bool HasRunningJobs => RunningCount > 0;

    public string Title => Loc.Instance["session.backgroundJobs.panel.title"];

    public string EmptyText => Loc.Instance["session.backgroundJobs.panel.empty"];

    public string ClearCompletedLabel => Loc.Instance["session.backgroundJobs.panel.clearCompleted"];

    public bool CanClearCompleted => Jobs.Any(static job => job.IsFinished);

    public RelayCommand ClearCompletedCommand { get; }

    internal void Tick(DateTimeOffset now)
    {
        foreach (var job in Jobs)
        {
            job.Tick(now);
        }
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(ClearCompletedLabel));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(HasRunningJobs));
        foreach (var job in Jobs)
        {
            job.RefreshText();
        }
    }

    /// <summary>Raises the properties the drawer and list bind to when a job's running state moves.</summary>
    internal void NotifyJobStateChanged()
    {
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(HasRunningJobs));
        OnPropertyChanged(nameof(CanClearCompleted));
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (selectedJob is not null && !Jobs.Contains(selectedJob))
        {
            SelectedJob = Jobs.FirstOrDefault(static job => job.IsRunning) ?? Jobs.FirstOrDefault();
        }

        if (selectedJob is null && Jobs.Count > 0)
        {
            SelectedJob = Jobs.LastOrDefault(static job => job.IsRunning) ?? Jobs[^1];
        }

        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasRunningJobs));
        OnPropertyChanged(nameof(CanClearCompleted));
        OnPropertyChanged(nameof(EmptyText));
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        owner.BackgroundJobs.CollectionChanged -= OnJobsChanged;
        SelectedJob = null;
    }
}
