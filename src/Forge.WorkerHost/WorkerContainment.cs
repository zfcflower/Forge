using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Forge.WorkerHost;

/// <summary>
/// OS containment for one worker process: a Windows job object with kill-on-close, or on POSIX a child started in its
/// own process group with <c>posix_spawnp</c> so the group exists before its first instruction. Killing the tree through
/// the containment reaches descendants that <see cref="Process.Kill(bool)"/> could miss, and the kill-on-close job
/// closes the tree when the host exits unexpectedly.
/// </summary>
internal abstract class ContainedProcess : IDisposable
{
    internal abstract int Id { get; }

    internal abstract bool HasExited { get; }

    internal abstract Task WaitForExitAsync(CancellationToken ct);

    /// <summary>Kills the whole process tree. False with a description when the native call itself reported a problem.</summary>
    internal abstract bool KillTree(out string problem);

    public abstract void Dispose();

    internal static ContainedProcess Start(WorkerHostOptions options, IReadOnlyDictionary<string, string> environment)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsContainedProcess.StartCore(options, environment);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return UnixContainedProcess.StartCore(options, environment);
        }

        throw new WorkerHostException($"Unsupported worker platform '{RuntimeInformation.OSDescription}'.");
    }

    private sealed class WindowsContainedProcess : ContainedProcess
    {
        private const uint JobObjectLimitKillOnJobClose = 0x0000_2000;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobTerminateExitCode = 1;

        private readonly Process process;
        private readonly SafeJobHandle job;
        private int disposed;

        private WindowsContainedProcess(Process process, SafeJobHandle job)
        {
            this.process = process;
            this.job = job;
        }

        internal static WindowsContainedProcess StartCore(WorkerHostOptions options, IReadOnlyDictionary<string, string> environment)
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                job.Dispose();
                throw new WorkerHostException($"The worker's job object could not be created: CreateJobObject failed with error {error}.");
            }

            var limits = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
            };
            if (!SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformationClass,
                    ref limits,
                    Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastPInvokeError();
                job.Dispose();
                throw new WorkerHostException(
                    $"The worker's job object could not be limited to kill-on-close: SetInformationJobObject failed with error {error}.");
            }

            var info = new ProcessStartInfo
            {
                FileName = options.ExecutablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("--mode");
            info.ArgumentList.Add(options.Mode);
            info.ArgumentList.Add("--pipe");
            info.ArgumentList.Add(options.PipeName);
            if (!string.IsNullOrWhiteSpace(options.DataDirectory))
            {
                info.ArgumentList.Add("--data");
                info.ArgumentList.Add(options.DataDirectory);
            }

            // The worker receives only the allowlisted environment, never an inherited copy of the host's secrets.
            info.Environment.Clear();
            foreach (var pair in environment)
            {
                info.Environment[pair.Key] = pair.Value;
            }

            Process? process = null;
            try
            {
                process = Process.Start(info)
                    ?? throw new WorkerHostException($"The worker '{options.ExecutablePath}' could not be started.");
                if (!AssignProcessToJobObject(job, process.SafeHandle))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new WorkerHostException(
                        $"The worker (pid {process.Id}) could not be assigned to its job object: AssignProcessToJobObject failed with error {error}.");
                }

                return new WindowsContainedProcess(process, job);
            }
            catch
            {
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(5_000);
                        }
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }

                    process.Dispose();
                }

                job.Dispose();
                throw;
            }
        }

        internal override int Id => process.Id;

        internal override bool HasExited => process.HasExited;

        internal override Task WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);

        internal override bool KillTree(out string problem)
        {
            problem = string.Empty;
            if (Volatile.Read(ref disposed) != 0)
            {
                problem = "its job object was already released";
                return false;
            }

            if (TerminateJobObject(job, JobTerminateExitCode))
            {
                return true;
            }

            problem = $"TerminateJobObject failed with error {Marshal.GetLastPInvokeError()}";
            return false;
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            // Closing the last handle to a kill-on-close job kills whatever is left in it.
            job.Dispose();
            process.Dispose();
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeJobHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeJobHandle job,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            int length);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        private sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
        {
            protected override bool ReleaseHandle() => CloseHandle(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectIoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public JobObjectIoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }
    }

    private sealed class UnixContainedProcess : ContainedProcess
    {
        private const int SignalKill = 9;
        private const short PosixSpawnSetPgroup = 0x02;
        private const int OwnProcessGroup = 0;
        private const int WaitForProcessId = 1;
        private const int WaitReportExit = 4;
        private const int Interrupted = 4;
        private const int NoSuchProcess = 3;
        private const int ChildMissing = 10;
        private const int PosixSpawnOpaqueSize = 512;
        private const int SignalInformationSize = 128;
        private static readonly int WaitLeaveChild = OperatingSystem.IsMacOS() ? 0x20 : 0x0100_0000;
        private static readonly int ReportedChildOffset = OperatingSystem.IsMacOS() ? 12 : 16;

        private readonly int processId;
        private readonly TaskCompletionSource exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? reapProblem;
        private int groupClosed;
        private int disposed;

        private UnixContainedProcess(int processId)
        {
            this.processId = processId;
            var reaper = new Thread(ReapLoop)
            {
                IsBackground = true,
                Name = "worker-reaper-" + processId.ToString(CultureInfo.InvariantCulture),
            };
            reaper.Start();
        }

        internal static UnixContainedProcess StartCore(WorkerHostOptions options, IReadOnlyDictionary<string, string> environment)
        {
            var attributes = Marshal.AllocHGlobal(PosixSpawnOpaqueSize);
            var commandLine = new List<string>(3) { options.ExecutablePath, "--mode", options.Mode };
            commandLine.Add("--pipe");
            commandLine.Add(options.PipeName);
            if (!string.IsNullOrWhiteSpace(options.DataDirectory))
            {
                commandLine.Add("--data");
                commandLine.Add(options.DataDirectory);
            }

            var argv = AllocateVector(commandLine);
            var envp = AllocateVector([.. environment.Select(static pair => pair.Key + "=" + pair.Value)]);
            var attributesInitialised = false;
            try
            {
                var initError = posix_spawnattr_init(attributes);
                if (initError != 0)
                {
                    throw new WorkerHostException(
                        $"The worker could not be prepared for its process group: posix_spawnattr_init failed with error {initError}.");
                }

                attributesInitialised = true;
                var groupError = posix_spawnattr_setpgroup(attributes, OwnProcessGroup);
                if (groupError != 0)
                {
                    throw new WorkerHostException(
                        $"The worker could not be prepared for its process group: posix_spawnattr_setpgroup failed with error {groupError}.");
                }

                var flagsError = posix_spawnattr_setflags(attributes, PosixSpawnSetPgroup);
                if (flagsError != 0)
                {
                    throw new WorkerHostException(
                        $"The worker could not be prepared for its process group: posix_spawnattr_setflags failed with error {flagsError}.");
                }

                var spawnError = posix_spawnp(
                    out var processId,
                    options.ExecutablePath,
                    IntPtr.Zero,
                    attributes,
                    argv,
                    envp);
                if (spawnError != 0)
                {
                    throw new WorkerHostException(
                        $"The worker '{options.ExecutablePath}' could not be started: posix_spawnp failed with error {spawnError} ({Marshal.GetPInvokeErrorMessage(spawnError)}).");
                }

                var groupId = getpgid(processId);
                if (groupId != processId)
                {
                    var groupProblem = groupId < 0
                        ? $"getpgid failed with error {Marshal.GetLastPInvokeError()}"
                        : $"the child was placed in process group {groupId} instead of one of its own";
                    _ = kill(processId, SignalKill);
                    throw new WorkerHostException($"The worker (pid {processId}) is not contained in its own process group: {groupProblem}.");
                }

                return new UnixContainedProcess(processId);
            }
            finally
            {
                if (attributesInitialised)
                {
                    _ = posix_spawnattr_destroy(attributes);
                }

                ReleaseVector(argv);
                ReleaseVector(envp);
                Marshal.FreeHGlobal(attributes);
            }
        }

        internal override int Id => processId;

        internal override bool HasExited => exit.Task.IsCompleted;

        internal override Task WaitForExitAsync(CancellationToken ct) =>
            exit.Task.WaitAsync(ct);

        internal override bool KillTree(out string problem)
        {
            problem = string.Empty;
            if (Volatile.Read(ref groupClosed) != 0)
            {
                var closedProblem = Volatile.Read(ref reapProblem);
                problem = closedProblem ?? string.Empty;
                return closedProblem is null;
            }

            if (kill(-processId, SignalKill) == 0)
            {
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == NoSuchProcess)
            {
                return true;
            }

            problem = $"kill(-{processId}, SIGKILL) failed with error {error}";
            return false;
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            // The reaper thread owns the pid until it closes the group; nothing else to release here.
            if (Volatile.Read(ref groupClosed) == 0)
            {
                _ = KillTree(out _);
            }
        }

        private void ReapLoop()
        {
            var information = Marshal.AllocHGlobal(SignalInformationSize);
            try
            {
                while (true)
                {
                    Marshal.Copy(new byte[SignalInformationSize], 0, information, SignalInformationSize);
                    var observed = waitid(
                        WaitForProcessId,
                        processId,
                        information,
                        WaitReportExit | WaitLeaveChild);
                    if (observed != 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error is Interrupted or 0)
                        {
                            continue;
                        }

                        // ECHILD/ESRCH: the child is out of the process table already; its group id is free now.
                        Volatile.Write(ref groupClosed, 1);
                        return;
                    }

                    if (Marshal.ReadInt32(information, ReportedChildOffset) != processId)
                    {
                        continue;
                    }

                    // The child is a zombie: its pid (and so its process group id) cannot have been reused. Sweep the
                    // group's remaining descendants before waitpid releases the pid.
                    var sweepError = 0;
                    if (kill(-processId, SignalKill) != 0)
                    {
                        sweepError = Marshal.GetLastPInvokeError();
                    }

                    if (sweepError is not (0 or NoSuchProcess))
                    {
                        Volatile.Write(
                            ref reapProblem,
                            $"kill(-{processId}, SIGKILL) failed with error {sweepError} while the worker was being reaped");
                    }

                    Volatile.Write(ref groupClosed, 1);
                    int status;
                    var reaped = waitpid(processId, out status, 0);
                    while (reaped < 0 && Marshal.GetLastPInvokeError() == Interrupted)
                    {
                        reaped = waitpid(processId, out status, 0);
                    }

                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(information);
                exit.TrySetResult();
            }
        }

        private static IntPtr[] AllocateVector(IReadOnlyList<string> values)
        {
            var vector = new IntPtr[values.Count + 1];
            for (var index = 0; index < values.Count; index++)
            {
                vector[index] = Marshal.StringToCoTaskMemUTF8(values[index]);
            }

            return vector;
        }

        private static void ReleaseVector(IntPtr[] vector)
        {
            foreach (var value in vector)
            {
                if (value != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(value);
                }
            }
        }

#pragma warning disable SYSLIB1054
        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        private static extern int kill(int processId, int signal);

        [DllImport("libc", ExactSpelling = true)]
        private static extern int posix_spawnp(
            out int processId,
            string file,
            IntPtr fileActions,
            IntPtr attributes,
            IntPtr[] argv,
            IntPtr[] envp);

        [DllImport("libc", ExactSpelling = true)]
        private static extern int posix_spawnattr_init(IntPtr attributes);

        [DllImport("libc", ExactSpelling = true)]
        private static extern int posix_spawnattr_destroy(IntPtr attributes);

        [DllImport("libc", ExactSpelling = true)]
        private static extern int posix_spawnattr_setflags(IntPtr attributes, short flags);

        [DllImport("libc", ExactSpelling = true)]
        private static extern int posix_spawnattr_setpgroup(IntPtr attributes, int processGroup);

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        private static extern int getpgid(int processId);

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        private static extern int waitid(int idType, int id, IntPtr information, int options);

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        private static extern int waitpid(int processId, out int status, int options);
#pragma warning restore SYSLIB1054
    }
}
