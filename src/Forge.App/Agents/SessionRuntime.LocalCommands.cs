using Forge.Abstractions;
using Forge.Acp;
using Forge.Core.Agents;
using Forge.IO;
using Forge.IO.Tools;

namespace Forge.App.Agents;

/// <summary>The result of a user shell command typed in the composer: what the model-facing shell tool returned and whether it was an error.</summary>
internal sealed record UserShellOutcome(string Output, bool IsError);

/// <summary>
/// Local composer commands that do not start a model turn: <c>/shell</c> executes a command as the user and records a
/// <see cref="MessageKind.Shell"/> message, and <c>/cd</c> moves the session's working directory and records a
/// <see cref="MessageKind.LocationSwitched"/> message. Both are admitted only while no turn, child, background job or
/// compaction holds the runtime.
/// </summary>
internal sealed partial class SessionRuntime
{
    /// <summary>Whether the composer may run <c>/shell</c> or <c>/cd</c> on this runtime right now.</summary>
    internal bool CanRunLocalCommand
    {
        get
        {
            lock (gate)
            {
                return !disposed
                       && activeRoot is null
                       && !rootIsCompacting
                       && localCommandBusy == 0
                       && Volatile.Read(ref outsideChildren) == 0
                       && (host is null || (!host.HasLiveSubAgents && !host.HasOutstandingBackgroundJobs));
            }
        }
    }

    /// <summary>
    /// Executes a command the user typed in the composer with the session's shell tool (the user's explicit action bypasses
    /// the model's permissions, like the terminal), then stores the result as a <see cref="MessageKind.Shell"/> message so
    /// the next turn reads it as context and a reopened transcript replays it. The host's root is marked stale so the next
    /// turn resumes from the store and sees the new row.
    /// </summary>
    internal async Task<UserShellOutcome> RunUserShellCommandAsync(string command, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        EnsureLocalCommandStarted();
        try
        {
            var shell = FindUserShellTool()
                        ?? throw new InvalidOperationException("The shell tool is not available in this session.");
            var workingDirectory = WorkingDirectory;
            var context = new ToolContext(SessionId, workingDirectory)
            {
                OwnerSessionId = SessionId,
                ScratchDirectory = WorkspaceLayout.SessionScratchPath(workingDirectory, SessionId),
                ToolOutputs = services.ToolOutputs,
            };
            var result = await shell.RunUserCommandAsync(command, context, ct).ConfigureAwait(false);
            var message = ChatMessage.Shell(command, result.Content);
            await services.Store.AppendAsync(SessionId, message, null, ct).ConfigureAwait(false);
            lock (gate)
            {
                rootStale = true;
            }

            return new UserShellOutcome(result.Content, result.IsError);
        }
        finally
        {
            lock (gate)
            {
                localCommandBusy = 0;
            }
        }
    }

    /// <summary>
    /// Moves the session's working directory to <paramref name="requested"/> (relative to the current directory, or absolute
    /// with <c>~</c> expansion), persists it, stores a <see cref="MessageKind.LocationSwitched"/> message, and invalidates the
    /// host so the next turn rebuilds prompts, skills, tools and the ACP continuation for the new directory. Returns the real
    /// destination path.
    /// </summary>
    internal async Task<string> MoveWorkingDirectoryAsync(string requested, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        EnsureLocalCommandStarted();
        try
        {
            string resolved;
            try
            {
                resolved = WorkspacePath.Resolve(WorkingDirectory, requested, rootIsReal: false, allowOutside: true);
            }
            catch (WorkspacePathException exception)
            {
                throw new InvalidOperationException(exception.Message, exception);
            }

            if (!Directory.Exists(resolved))
            {
                throw new InvalidOperationException($"Directory does not exist: {resolved}");
            }

            if (WorkspacePath.SamePath(resolved, WorkingDirectory))
            {
                return resolved;
            }

            var stored = WorkspacePath.SamePath(resolved, Session.WorkspacePath) ? null : resolved;
            if (!await services.Catalog
                    .MoveWorkingDirectoryAsync(SessionId, stored, ChatMessage.LocationSwitched(resolved), ct)
                    .ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Session {SessionId} could not be updated.");
            }

            AcpChannel[] acpToClose;
            lock (gate)
            {
                session = Session with { WorkingDirectory = stored };
                rootStale = true;
                reloadPending = true;
                reloadBuilt = false;
                preHostSkills = null;
                skillSnapshot = null;
                acpToClose = [.. acpChannels.Values];
                acpChannels.Clear();
                acpProviderId = null;
            }

            foreach (var channel in acpToClose)
            {
                channel.Shutdown();
            }
            return resolved;
        }
        finally
        {
            lock (gate)
            {
                localCommandBusy = 0;
            }
        }
    }

    private void EnsureLocalCommandStarted()
    {
        lock (gate)
        {
            if (disposed
                || activeRoot is not null
                || rootIsCompacting
                || localCommandBusy != 0
                || Volatile.Read(ref outsideChildren) != 0
                || (host is { } live && (live.HasLiveSubAgents || live.HasOutstandingBackgroundJobs)))
            {
                throw new InvalidOperationException("The session is busy; try again when the current work finishes.");
            }

            localCommandBusy = 1;
        }
    }

    private ShellTool? FindUserShellTool()
    {
        foreach (var tool in services.FileTools)
        {
            if (tool is ShellTool shell)
            {
                return shell;
            }
        }

        AgentHost? current;
        lock (gate)
        {
            current = disposed ? null : host;
        }

        return current is not null && current.Tools.TryGet(ShellTool.Name, out var published) && published is ShellTool built
            ? built
            : null;
    }
}
