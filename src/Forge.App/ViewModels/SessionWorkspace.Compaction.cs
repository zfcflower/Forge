using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Automations;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class SessionWorkspaceViewModel
{
    // --- compaction ---
    /// <summary>The composer command that compacts the root context now instead of sending a message.</summary>
    public const string CompactCommandText = "/compact";

    /// <summary>True while a local composer command is running; background tool jobs do not hold the host.</summary>
    private bool localCommandRunning;

    private CancellationTokenSource? localCommandCancellation;

    private CancellationTokenSource? compactionCancellation;

    /// <summary><c>/compact</c> in any case, alone on the line; <c>/compactfoo</c> or focus text is an ordinary message.</summary>
    internal static bool IsCompactCommand(string text) =>
        text.AsSpan().Trim().Equals(CompactCommandText.AsSpan(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this live tab can take a manual compaction request.</summary>
    public bool CanCompactNow =>
        !disposed && !isReadOnlyView && runtime is not null && !isHandingOver && !localCommandRunning && !IsCompacting &&
        !revertInProgress && !revertSettling && pendingRevert is null;

    /// <summary>
    /// Manual compaction (<c>/compact</c>, the context gauge): summarizes the stored context into a checkpoint regardless
    /// of the ceiling and the automatic-compaction switch. During a running turn the request runs between model steps; an
    /// in-flight compaction merges this duplicate; the outcome is a notice. Stop cancels the pending or draining request.
    /// </summary>
    public async Task CompactNowAsync()
    {
        if (disposed || isReadOnlyView || runtime is not { } live || IsCompacting
            || revertInProgress || revertSettling || pendingRevert is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        compactionCancellation = cancellation;
        var ct = cancellation.Token;
        AgentContextMeasured? measured = null;
        var settled = new int[1];
        var native = new int[1];
        try
        {
            // The measurement arrives on a worker thread; it is only read after the await, back on the UI thread. The
            // request's own sink owns its compaction events in both idle and running turns, so the callback forwards them
            // through the same funnel the turn events use.
            var request = live.CompactNowAsync(
                value =>
                {
                    if (value is AgentContextMeasured context
                        && string.Equals(context.AgentId, "root", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref measured, context);
                    }

                    if (value is AgentCompactionStarted or AgentCompactionDelta or AgentCompactionEnded
                        or AgentCompactionFailed or AgentCompactionInterrupted)
                    {
                        OnAgentEvent(value);
                        if (value is AgentCompactionEnded ended && ended.NativeJson is { Length: > 0 })
                        {
                            Volatile.Write(ref native[0], 1);
                        }

                        if (value is AgentCompactionEnded or AgentCompactionFailed or AgentCompactionInterrupted)
                        {
                            Volatile.Write(ref settled[0], 1);
                        }
                    }
                },
                ct);
            RefreshCanSend();
            // A compaction is one of this tab's busy sources: a delivery waiting for it looks again when it starts or ends.
            PulseIdle();
            var result = await request.ConfigureAwait(true)
                         ?? throw new CompactionFailedException("Compaction failed", errorType: "compaction.failed");
            if (Volatile.Read(ref settled[0]) == 0 && Volatile.Read(ref native[0]) == 0)
            {
                Transcript.AddNotice(SessionStrings.Compacted(result.TokensBefore, result.TokensAfter));
            }

            if (Volatile.Read(ref measured) is { } context)
            {
                Instruments.NoteContext(
                    context.AgentId,
                    context.ContextTokens,
                    context.UsableTokens,
                    context.TriggerTokens);
                NoteLiveUsage(context.AgentId, context.Usage);
                if (!IsRunning)
                {
                    agentUsage[context.AgentId] = context.Usage;
                }
            }
            else if (Volatile.Read(ref native[0]) == 0)
            {
                Instruments.NoteCompacted(result.TokensAfter);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref settled[0]) == 0 && !disposed)
            {
                Transcript.AddNotice(
                    CompactionStrings.Failed(CompactionStrings.InterruptedMessage()),
                    isError: true);
            }
        }
        catch (Exception exception) when (exception is CompactionFailedException or ProviderException or IOException or DbException or InvalidOperationException)
        {
            if (Volatile.Read(ref settled[0]) == 0 && !disposed)
            {
                var message = exception is CompactionFailedException { ErrorType: "compaction.interrupted" }
                    ? CompactionStrings.InterruptedMessage()
                    : exception.Message;
                Transcript.AddNotice(CompactionStrings.Failed(message), isError: true);
            }
        }
        finally
        {
            if (ReferenceEquals(compactionCancellation, cancellation))
            {
                compactionCancellation = null;
            }

            cancellation.Dispose();
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                // Compaction events arrive through the Background coalescer; let its flush draw the compaction row before a
                // queued next turn opens a card after it.
                Dispatcher.UIThread.Post(ScheduleNext, DispatcherPriority.Background);
            }
        }
    }
    /// <summary>Consumes <c>/compact</c> typed while a turn runs or a queue control is chosen, queuing it without attachments.</summary>
    private bool TryTakeCompactCommand()
    {
        if (!IsCompactCommand(draft) || Composer.HasAttachments)
        {
            return false;
        }

        Composer.ClearSlotSession();
        Draft = string.Empty;
        queuePaused = false;
        _ = CompactNowAsync();
        return true;
    }

    /// <summary>
    /// Consumes the agent token the <c>/</c> picker inserted: removes it from the draft (the root agent was already
    /// switched when the row was picked) and returns true when nothing was left to send. Hand-typed <c>/agent args</c>
    /// text is not tracked and goes out as ordinary message text. The text after the token continues through the
    /// caller's normal send path.
    /// </summary>
    private bool TryTakePickedAgentCommand()
    {
        if (disposed || isReadOnlyView || Composer.StripPickedAgentToken(draft) is not { } remaining)
        {
            return false;
        }

        Composer.ClearSlotSession();
        if (string.IsNullOrWhiteSpace(remaining))
        {
            Draft = string.Empty;
            return true;
        }

        Draft = remaining;
        return false;
    }

    /// <summary>
    /// Consumes a local composer command (<c>/cd</c>, <c>/shell</c>) before any queue or turn path sees it. The command runs
    /// as a standalone action with no model turn; it is refused while a turn or child holds the host, and a refusal keeps
    /// the typed draft.
    /// </summary>
    private bool TryTakeLocalCommand()
    {
        if (Composer.HasAttachments || !ComposerSuggestions.TryReadCommand(draft, out var name, out var argument))
        {
            return false;
        }

        if (!string.Equals(name, "cd", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (disposed || isReadOnlyView || runtime is not { } live)
        {
            return true;
        }

        if (localCommandRunning)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandBusyText(), isError: true);
            return true;
        }

        if (argument.Length == 0)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandMissingArgumentText(), isError: true);
            ScheduleNext();
            return true;
        }

        if (!IsAutomationIdle || !live.CanRunLocalCommand)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandBusyText(), isError: true);
            ScheduleNext();
            return true;
        }

        var cancellation = new CancellationTokenSource();
        localCommandCancellation = cancellation;
        localCommandRunning = true;
        Composer.ClearSlotSession();
        Draft = string.Empty;
        queuePaused = false;
        RefreshCanSend();
        PulseIdle();
        _ = RunLocalCommandAsync(name, argument, live, cancellation);
        return true;
    }

    private async Task RunLocalCommandAsync(
        string name,
        string argument,
        SessionRuntime live,
        CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        try
        {
            if (string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase))
            {
                var result = await live.RunUserShellCommandAsync(argument, ct).ConfigureAwait(true);
                if (disposed)
                {
                    return;
                }

                Transcript.AddNotice(
                    SessionStrings.SessionShellFinishedText(argument, ToolRowViewModel.Compact(result.Output, 600)),
                    isError: result.IsError);
            }
            else
            {
                var directory = await live.MoveWorkingDirectoryAsync(argument, ct).ConfigureAwait(true);
                if (disposed)
                {
                    return;
                }

                ApplyWorkingDirectory(directory);
                Transcript.AddNotice(SessionStrings.SessionWorkingDirectoryChangedText(directory));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!disposed)
            {
                Transcript.AddNotice(SessionStrings.SessionStoppedText());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"local composer command '/{name}' failed: {exception.Message}");
            if (!disposed)
            {
                Transcript.AddNotice(LocText.Literal(exception.Message), isError: true);
            }
        }
        finally
        {
            localCommandRunning = false;
            if (ReferenceEquals(localCommandCancellation, cancellation))
            {
                localCommandCancellation = null;
            }

            cancellation.Dispose();
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                ScheduleNext();
            }
        }
    }

    private void ApplyWorkingDirectory(string directory)
    {
        Info = Info with
        {
            WorkingDirectory = WorkspacePath.SamePath(directory, Info.WorkspacePath) ? null : directory,
        };
        Transcript.Workspace = directory;
        Composer.UpdateWorkspace(directory);
        OnPropertyChanged(nameof(WorkDir));
        WorkspaceDirectoryChanged?.Invoke(this);
    }

    // --- end compaction ---
}
