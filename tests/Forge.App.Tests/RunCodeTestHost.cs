using Forge.Abstractions;
using Forge.RunCodeHost;
using Forge.WorkerHost;

namespace Forge.App.Tests;

/// <summary>
/// A real <see cref="RunCodeService"/> over a real CLR script worker (<see cref="ScriptWorkerSupervisor"/>), scoped to
/// one test. Workers are spawned per script; the host writes worker data under the test's workspace and stops them all on
/// disposal.
/// </summary>
internal sealed class RunCodeTestHost : IAsyncDisposable
{
    /// <summary>Production heap ceiling of one script worker process.</summary>
    public const long GcHeapLimitBytes = 512L * 1024 * 1024;

    private readonly ScriptWorkerSupervisor supervisor;
    private readonly RunCodeService service;

    public RunCodeTestHost(
        string workspace,
        RunCodeApprovalPath? approval = null,
        int maxConcurrent = 4,
        int prewarmTarget = 0,
        TimeProvider? timeProvider = null,
        IToolGuard? toolGuard = null)
    {
        Workspace = workspace;
        var executable = WorkerHostOptions.Locate();
        if (executable is null)
        {
            var local = Path.Combine(
                AppContext.BaseDirectory,
                OperatingSystem.IsWindows() ? "Forge.ClrWorker.exe" : "Forge.ClrWorker");
            if (!File.Exists(local))
            {
                throw new InvalidOperationException("The CLR worker executable is not built near the tests.");
            }

            executable = local;
        }

        var data = Path.Combine(workspace, ".run-code-worker-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(data);
        supervisor = new ScriptWorkerSupervisor(
            executable,
            data,
            gcHeapHardLimitBytes: GcHeapLimitBytes,
            maxConcurrent: maxConcurrent,
            prewarmTarget: prewarmTarget);
        service = new RunCodeService(supervisor, approval ?? AllowAll, timeProvider, toolGuard);
    }

    public string Workspace { get; }

    public RunCodeService Service => service;

    public static ValueTask<ApprovalDecision> AllowAll(string sessionId, ApprovalRequest request, CancellationToken ct) =>
        ValueTask.FromResult(ApprovalDecision.Allow);

    public ITool CreateTool(IToolRegistry surface, RunCodeProxyOptions? options = null) =>
        service.CreateRunCodeTool(surface, options);

    public async ValueTask DisposeAsync()
    {
        await service.DisposeAsync().ConfigureAwait(false);
        await supervisor.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>A clock that stands still until the test advances it, firing the budget timers it reaches.</summary>
internal sealed class RunCodeTestClock : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<ArmedTimer> timers = [];
    private long now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ArmedTimer(this, callback, state);
        lock (gate)
        {
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : now + dueTime.Ticks;
            timers.Add(timer);
        }

        return timer;
    }

    public void Advance(TimeSpan by)
    {
        lock (gate)
        {
            now += by.Ticks;
        }

        while (true)
        {
            List<ArmedTimer> due;
            lock (gate)
            {
                due = [.. timers.FindAll(timer => timer.DueAt <= now)];
                foreach (var timer in due)
                {
                    timers.Remove(timer);
                }
            }

            if (due.Count == 0)
            {
                return;
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }
    }

    private void Remove(ArmedTimer timer)
    {
        lock (gate)
        {
            timers.Remove(timer);
        }
    }

    private sealed class ArmedTimer(RunCodeTestClock owner, TimerCallback callback, object? state) : ITimer
    {
        private bool armed = true;

        public long DueAt { get; set; } = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (!armed)
                {
                    return false;
                }

                DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner.now + dueTime.Ticks;
                if (!owner.timers.Contains(this))
                {
                    owner.timers.Add(this);
                }

                return true;
            }
        }

        public void Fire()
        {
            if (!armed)
            {
                return;
            }

            armed = false;
            callback(state);
        }

        public void Dispose()
        {
            armed = false;
            owner.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
