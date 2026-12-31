#if FORGE_VERIFY_HARNESS
using System.Diagnostics;
using System.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Logging;
using Microsoft.Data.Sqlite;

namespace Forge.App;

/// <summary>
/// <c>--verify-restart-resume</c>: the headless acceptance of the restart continuation. A worker process runs a turn that
/// never finishes and is killed (the crash), the parent then boots the backend over the same data directory the way the
/// app starts and checks that the interrupted work is resumed: the turn gets one synthetic "continue" message, an archived
/// session's claim is dropped, a claim that used up its attempts is given up with a visible line, and the resumed turn's
/// own end releases the claim.
/// </summary>
internal static partial class Program
{
    private static async Task<int> RunRestartResumeVerificationAsync(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_restart_resume_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var repoDir = Path.Combine(tempRoot, "repo");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(generalDir);
        // The held handler blocks on this until the run is done; releasing it lets the server dispose stop cleanly.
        using var hold = new ManualResetEventSlim(false);

        void Fail(string line)
        {
            sb.AppendLine("  - " + line);
            exitCode = 1;
        }

        try
        {
            var git = new Forge.Workspace.GitCli();
            await git.RunAsync(repoDir, ["init", "-b", "main"]).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "seed\n", Encoding.UTF8).ConfigureAwait(false);
            await git.RunAsync(repoDir, ["add", "."]).ConfigureAwait(false);
            await git.RunAsync(
                    repoDir,
                    ["-c", "user.name=Verify", "-c", "user.email=verify@forge.local", "commit", "-m", "seed"])
                .ConfigureAwait(false);

            // The turn the worker opens is held forever; every other request (the resumed turn) is answered. The history the
            // resumed turn sends still carries the worker's own prompt, so a request that also carries the continuation
            // message is answered instead of held.
            using var server = new FakeOpenAiServer((body, usage) =>
            {
                if (body.Contains("hold the turn open", StringComparison.Ordinal)
                    && !body.Contains("The previous run was interrupted", StringComparison.Ordinal))
                {
                    hold.Wait();
                    return ChatTextPayload("never", usage);
                }

                return ChatTextPayload("resumed assistant reply", usage);
            });

            var settingsPath = Path.Combine(dataDir, "settings.json");
            await File.WriteAllTextAsync(
                    settingsPath,
                    "{\"providers\":{\"items\":[{\"id\":\"p-fake\",\"name\":\"Fake Local\","
                    + "\"protocol\":\"openai-compatible\",\"baseUrl\":\"" + server.BaseUrl + "\","
                    + "\"model\":\"fake-model\",\"models\":[\"fake-model\"],\"thinking\":\"off\"}]},"
                    + "\"preferences\":{\"language\":\"zh-Hans\",\"toolsPermission\":\"workspace\",\"toolsDisabled\":[]}}",
                    Encoding.UTF8)
                .ConfigureAwait(false);

            // Phase 1: a real process runs a turn that stays in flight, then is killed hard (a crash, no shutdown path).
            var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The verify process path is unavailable.");
            var start = new ProcessStartInfo(processPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = repoDir,
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(
                    Path.Combine(AppContext.BaseDirectory, typeof(Program).Assembly.GetName().Name + ".dll"));
            }

            start.ArgumentList.Add("--verify-restart-resume-worker");
            start.Environment["FORGE_DATA_DIR"] = dataDir;
            start.Environment["FORGE_WORKSPACE"] = repoDir;
            start.Environment["FORGE_GENERAL_WORKSPACE"] = generalDir;
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("The worker process did not start.");
            _ = worker.StandardError.ReadToEndAsync();
            string? readyLine = null;
            try
            {
                readyLine = await worker.StandardOutput.ReadLineAsync()
                    .WaitAsync(TimeSpan.FromSeconds(120))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Reported as a failed check below: the worker never announced its running turn.
            }

            var ready = readyLine == "READY";
            var workerPid = worker.Id;
            var paths = ForgeAppPaths.Create(dataDir, repoDir);
            if (!ready)
            {
                Fail("the worker process did not reach its running turn");
            }
            else
            {
                // While the worker lives its claim is its own: another store's claim, release or attempt rewrite of the same
                // key must not take the row over, delete it or change its count (the owner guard two live processes depend on).
                await using (var guard = new SqliteSessionStore(dataDir))
                {
                    var live = (await guard.ListRunClaimsAsync().ConfigureAwait(false))
                        .FirstOrDefault(claim => claim.Kind == RunClaimKind.Turn);
                    if (live is null)
                    {
                        Fail("expected the live worker's turn claim to be listed before it was killed");
                    }
                    else
                    {
                        await guard.ClaimTurnRunAsync(live.Scope).ConfigureAwait(false);
                        await guard.ReleaseTurnRunAsync(live.Scope).ConfigureAwait(false);
                        var rewritten = await guard.SetRunClaimAttemptsAsync(RunClaimKind.Turn, live.Scope, string.Empty, 7)
                            .ConfigureAwait(false);
                        var kept = (await guard.ListRunClaimsAsync().ConfigureAwait(false))
                            .FirstOrDefault(claim => claim.Kind == RunClaimKind.Turn && claim.Scope == live.Scope);
                        var untouched = kept is { } row
                            && row.Owner == live.Owner
                            && row.ResumeAttempts == live.ResumeAttempts
                            && !rewritten;
                        sb.AppendLine($"[LiveOwnerGuard] Untouched={untouched}");
                        if (!untouched)
                        {
                            Fail("expected another process's claim, release and rewrite to leave a live owner's claim untouched");
                        }
                    }
                }
            }

            // The worker goes whatever happened above: one that never announced readiness may still be alive holding a claim.
            try
            {
                worker.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It had already exited on its own.
            }

            await worker.WaitForExitAsync().ConfigureAwait(false);

            string crashedSessionId;
            string archivedId;
            string budgetId;
            var resumedChildSessionId = string.Empty;
            var reviewerChildSessionId = string.Empty;
            await using (var fixture = new SqliteSessionStore(dataDir))
            {
                var crashClaim = (await fixture.ListRunClaimsAsync().ConfigureAwait(false))
                    .FirstOrDefault(claim => claim.Kind == RunClaimKind.Turn);
                crashedSessionId = crashClaim?.Scope ?? string.Empty;
                var ownerDead = crashClaim is { } crashed && !crashed.Owner.IsAlive() && crashed.Owner.ProcessId == workerPid;
                sb.AppendLine($"[RestartClaim] Found={crashClaim is not null}, OwnerDead={ownerDead}, Attempts={crashClaim?.ResumeAttempts}");
                if (!ownerDead)
                {
                    Fail("expected one turn claim owned by the killed worker process");
                }

                // A claim on an archived session: nothing to continue, the sweep drops it.
                var archived = await fixture.CreateSessionAsync(repoDir, "archived session", CancellationToken.None).ConfigureAwait(false);
                archivedId = archived.Id;
                await fixture.ClaimTurnRunAsync(archived.Id).ConfigureAwait(false);
                await SetDeadOwnerAsync(paths.DatabasePath, RunClaimKind.Turn, archived.Id, string.Empty, attempts: 0).ConfigureAwait(false);
                await fixture.SoftDeleteAsync([archived.Id], CancellationToken.None).ConfigureAwait(false);

                // A claim that already used every restart it was allowed: given up with a visible line.
                var budget = await fixture.CreateSessionAsync(repoDir, "budget session", CancellationToken.None).ConfigureAwait(false);
                budgetId = budget.Id;
                await fixture.ClaimTurnRunAsync(budget.Id).ConfigureAwait(false);
                await SetDeadOwnerAsync(paths.DatabasePath, RunClaimKind.Turn, budget.Id, string.Empty, attempts: 10).ConfigureAwait(false);

                // A background job that was still running when the worker died: its row (with the arguments it was started
                // with) hangs off the crashed session, and its claim dies with the worker.
                var jobCommand = OperatingSystem.IsWindows()
                    ? "Start-Sleep -Seconds 4; echo relaunched-marker"
                    : "sleep 4; echo relaunched-marker";
                await ((IBackgroundJobStore)fixture).AddBackgroundJobAsync(
                    new BackgroundJobRecord(
                        "shell-9",
                        crashedSessionId,
                        crashedSessionId,
                        AgentId: null,
                        BackgroundJobKinds.Shell,
                        jobCommand,
                        DateTimeOffset.UtcNow)
                    {
                        CallId = "call-relaunch",
                        WorkingDirectory = repoDir,
                        ArgumentsJson = "{\"command\":\"" + jobCommand.Replace("\\", "\\\\", StringComparison.Ordinal)
                            .Replace("\"", "\\\"", StringComparison.Ordinal) + "\",\"background\":true}",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                await SetDeadOwnerAsync(paths.DatabasePath, RunClaimKind.Job, crashedSessionId, "shell-9", attempts: 0)
                    .ConfigureAwait(false);

                // A sub-agent whose run was in flight when the worker died: its child session, its unfinished state row and
                // its claim all belong to the crashed session's tree.
                var child = await ((ISessionCatalog)fixture).CreateAsync(
                    new SessionCreate(repoDir, "worker: check the tree")
                    {
                        ParentSessionId = crashedSessionId,
                        AgentKind = "worker",
                        Task = "check the tree",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                resumedChildSessionId = child.Id;
                await fixture.SaveSubAgentStateAsync(
                    new SubAgentState(child.Id, "worker-1", "worker", new ModelSettings("fake-model"), FinishedAt: null)
                    {
                        Task = "check the tree",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                await SetDeadOwnerAsync(paths.DatabasePath, RunClaimKind.SubAgent, child.Id, string.Empty, attempts: 0)
                    .ConfigureAwait(false);

                // A reviewer that was mid-review when the worker died: the pipeline owns it, so startup must close its claim
                // and unfinished state instead of resuming it as a bare "continue" sub-agent.
                var reviewer = await ((ISessionCatalog)fixture).CreateAsync(
                    new SessionCreate(repoDir, "reviewer: review the tree")
                    {
                        ParentSessionId = crashedSessionId,
                        AgentKind = "Reviewer",
                        Task = "review the tree",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                reviewerChildSessionId = reviewer.Id;
                await fixture.SaveSubAgentStateAsync(
                    new SubAgentState(reviewer.Id, "Reviewer-1", "Reviewer", new ModelSettings("fake-model"), FinishedAt: null)
                    {
                        Task = "review the tree",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                await SetDeadOwnerAsync(paths.DatabasePath, RunClaimKind.SubAgent, reviewer.Id, string.Empty, attempts: 0)
                    .ConfigureAwait(false);
            }

            // Phase 2: the app boots over the same data directory - the startup sweep is what LoadProjectsAndSessions awaits.
            var endpoint = new VerifyReceiptEndpoint();
            await using var backend = new ForgeBackendService(paths);
            backend.SessionMessagesEndpoint = endpoint;
            await backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);

            var resumeReceipts = endpoint.Receipts.Where(receipt => receipt.Source == SyntheticSources.Resume).ToList();
            var resumed = resumeReceipts.FirstOrDefault(receipt => receipt.SessionId == crashedSessionId);
            var resumedOk = resumed.Source == SyntheticSources.Resume && resumed.Text.Length > 0;
            sb.AppendLine($"[RestartResume] ResumeReceipts={resumeReceipts.Count}, Resumed={resumedOk}, Source={resumed.Source}");
            if (!resumedOk || resumeReceipts.Count != 1)
            {
                Fail("expected exactly one synthetic continue message, for the killed turn's session");
            }

            var claimsAfterSweep = await backend.ListRunClaimsAsync().ConfigureAwait(false);
            var crashedClaim = claimsAfterSweep.FirstOrDefault(claim =>
                claim.Kind == RunClaimKind.Turn && claim.Scope == crashedSessionId);
            sb.AppendLine($"[SweepState] CrashedAttempts={crashedClaim?.ResumeAttempts}, CrashedOwnerAlive={crashedClaim?.Owner.IsAlive()}");
            if (crashedClaim is not { ResumeAttempts: 1 } || !crashedClaim.Owner.IsAlive())
            {
                Fail("expected the crashed turn's claim to be taken over with one counted attempt");
            }

            var archivedClaimGone = !claimsAfterSweep.Any(claim => claim.Scope == archivedId);
            var budgetClaimGone = !claimsAfterSweep.Any(claim => claim.Scope == budgetId);
            sb.AppendLine($"[Dropped] Archived={archivedClaimGone}, BudgetReleased={budgetClaimGone}");
            if (!archivedClaimGone || !budgetClaimGone)
            {
                Fail("expected the archived session's claim dropped and the exhausted claim released");
            }

            var exhaustedPage = await backend.LoadSessionPageAsync(budgetId).ConfigureAwait(false);
            var notice = exhaustedPage.Page.Messages.Any(message =>
                message.Message.Kind == MessageKind.Synthetic && message.Message.Source == SyntheticSources.Resume);
            sb.AppendLine($"[GaveUpNotice] Present={notice}");
            if (!notice)
            {
                Fail("expected the exhausted session to carry one visible gave-up notice");
            }

            // The other two resume branches the same sweep drives: the interrupted sub-agent run and the background job.
            var subAgentReported = false;
            var subAgentFinished = false;
            var subAgentClaimGone = false;
            var reviewerCleaned = false;
            var reviewerResumed = false;
            var jobReceipt = false;
            var jobClaimAttempts = -1;
            var relaunchDeadline = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < relaunchDeadline)
            {
                var claimsNow = await backend.ListRunClaimsAsync().ConfigureAwait(false);
                var jobClaim = claimsNow.FirstOrDefault(claim =>
                    claim.Kind == RunClaimKind.Job && claim.Scope == crashedSessionId);
                if (jobClaim is not null)
                {
                    jobClaimAttempts = jobClaim.ResumeAttempts;
                }

                var pageNow = await backend.LoadSessionPageAsync(crashedSessionId).ConfigureAwait(false);
                subAgentReported = endpoint.Receipts.Any(receipt =>
                        receipt.SessionId == crashedSessionId && receipt.Source == SyntheticSources.Subagent)
                    || pageNow.Page.Messages.Any(message =>
                        message.Message.Kind == MessageKind.Synthetic
                        && message.Message.Source == SyntheticSources.Subagent);
                reviewerResumed = endpoint.Receipts.Any(receipt =>
                        receipt.SessionId == crashedSessionId
                        && receipt.Source == SyntheticSources.Subagent
                        && receipt.Text.Contains("description=\"Reviewer\"", StringComparison.Ordinal))
                    || pageNow.Page.Messages.Any(message =>
                        message.Message.Kind == MessageKind.Synthetic
                        && message.Message.Source == SyntheticSources.Subagent
                        && string.Concat(message.Message.Content.OfType<TextBlock>().Select(static block => block.Text))
                            .Contains("description=\"Reviewer\"", StringComparison.Ordinal));
                jobReceipt = endpoint.Receipts.Any(receipt =>
                        receipt.SessionId == crashedSessionId
                        && receipt.Source == SyntheticSources.Shell
                        && receipt.Text.Contains("relaunched-marker", StringComparison.Ordinal))
                    || pageNow.Page.Messages.Any(message =>
                        message.Message.Kind == MessageKind.Synthetic
                        && message.Message.Source == SyntheticSources.Shell
                        && string.Concat(message.Message.Content.OfType<TextBlock>().Select(static block => block.Text))
                            .Contains("relaunched-marker", StringComparison.Ordinal));
                if (resumedChildSessionId.Length > 0)
                {
                    await using var check = new SqliteSessionStore(dataDir);
                    var states = await check.LoadSubAgentStatesAsync(crashedSessionId).ConfigureAwait(false);
                    subAgentFinished = states.Any(state =>
                        state.State.SessionId == resumedChildSessionId && state.State.FinishedAt is not null);
                    subAgentClaimGone = !claimsNow.Any(claim =>
                        claim.Kind == RunClaimKind.SubAgent && claim.Scope == resumedChildSessionId);
                    reviewerCleaned = states.Any(state =>
                            state.State.SessionId == reviewerChildSessionId
                            && state.State.FinishedAt is not null
                            && !state.State.Reusable)
                        && !claimsNow.Any(claim =>
                            claim.Kind == RunClaimKind.SubAgent && claim.Scope == reviewerChildSessionId);
                }

                if (subAgentReported && subAgentFinished && subAgentClaimGone && reviewerCleaned && jobReceipt)
                {
                    break;
                }

                await Task.Delay(150).ConfigureAwait(false);
            }

            sb.AppendLine($"[SubAgentResume] Reported={subAgentReported}, Finished={subAgentFinished}, ClaimGone={subAgentClaimGone}");
            if (!subAgentReported || !subAgentFinished || !subAgentClaimGone)
            {
                Fail("expected the interrupted sub-agent to be resumed through its scheduler and report to the parent");
            }

            sb.AppendLine($"[ReviewerRestart] Cleaned={reviewerCleaned}, Resumed={reviewerResumed}");
            if (!reviewerCleaned || reviewerResumed)
            {
                Fail("expected the interrupted reviewer claim to be closed without resuming it as a bare sub-agent");
            }

            sb.AppendLine($"[JobRelaunch] Receipt={jobReceipt}, Attempts={jobClaimAttempts}");
            if (!jobReceipt || (jobClaimAttempts >= 0 && jobClaimAttempts != 1))
            {
                Fail("expected the interrupted background job to be relaunched with its arguments and inherit one attempt");
            }

            // The resumed turn: the ordinary turn the app would run for the synthetic continue message.
            if (crashedSessionId.Length > 0)
            {
                var session = await backend.LoadSessionAsync(crashedSessionId, CancellationToken.None).ConfigureAwait(false);
                var model = backend.LoadProviders().Models.First(configured => configured.IsConfigured);
                var events = new List<AgentEvent>();
                await backend.RunAgentTurnAsync(
                        session!,
                        model,
                        ThinkingEffort.Off,
                        resumed.Message!,
                        ev => events.Add(ev),
                        (_, approvalId) => backend.ResolveApproval(approvalId, allow: false),
                        generateTitle: false)
                    .ConfigureAwait(false);
                var completed = events.OfType<AgentTurnCompleted>().Any(turn => turn.AgentId == "root");
                var released = !(await backend.ListRunClaimsAsync().ConfigureAwait(false))
                    .Any(claim => claim.Kind == RunClaimKind.Turn && claim.Scope == crashedSessionId);
                var page = await backend.LoadSessionPageAsync(crashedSessionId).ConfigureAwait(false);
                var answered = page.Page.Messages.Any(message =>
                    message.Message.Role == MessageRole.Assistant
                    && message.Message.Content.OfType<TextBlock>().Any(block => block.Text.Contains("resumed assistant reply", StringComparison.Ordinal)));
                sb.AppendLine($"[ResumedEvents] Count={events.Count}, Types={string.Join(",", events.Select(static e => e.GetType().Name).Distinct())}");
                foreach (var failure in events.OfType<AgentFailed>())
                {
                    sb.AppendLine($"[ResumedFailure] {failure.AgentId}: {failure.Error}");
                }

                sb.AppendLine($"[Requests] Total={server.RequestCount}, Errors={server.Errors.Count}");
                sb.AppendLine($"[ResumedTurn] Completed={completed}, ClaimReleased={released}, Answered={answered}");
                if (!completed || !released || !answered)
                {
                    Fail("expected the resumed turn to complete, answer, and release its claim");
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }

        // The held handler never returns on its own; releasing it lets the server dispose stop cleanly.
        hold.Set();
        sb.AppendLine($"[Result] ExitCode={exitCode}");
        return await FinishHostVerifyAsync(sb, reportPath, exitCode, tempRoot).ConfigureAwait(false);
    }

    /// <summary>The second process of the restart verification: its turn stays in flight until the parent kills it.</summary>
    private static async Task<int> RunRestartResumeWorkerAsync()
    {
        var paths = ForgeAppPaths.Create();
        await using var backend = new ForgeBackendService(paths);
        var snapshots = await backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
        var session = await backend.CreateSessionAsync(snapshots[0].Project, "Restart Verify").ConfigureAwait(false);
        var model = backend.LoadProviders().Models.First(configured => configured.IsConfigured);
        _ = Task.Run(async () =>
        {
            try
            {
                await backend.RunAgentTurnAsync(
                        session,
                        model,
                        ThinkingEffort.Off,
                        "hold the turn open",
                        static _ => { },
                        (_, approvalId) => backend.ResolveApproval(approvalId, allow: false),
                        generateTitle: false)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The parent kills this process while the turn is still running.
                ForgeLog.Warn("verify", "worker turn ended: " + exception.Message);
            }
        });

        await using var store = new SqliteSessionStore(paths.UserDataDirectory);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if ((await store.ListRunClaimsAsync().ConfigureAwait(false)).Count > 0)
            {
                Console.Out.WriteLine("READY");
                Console.Out.Flush();
                break;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Makes one run claim look like a dead process's leftover, the state a crash leaves behind.</summary>
    private static async Task SetDeadOwnerAsync(
        string databasePath,
        RunClaimKind kind,
        string scope,
        string target,
        int attempts)
    {
        var kindText = kind switch
        {
            RunClaimKind.Turn => "turn",
            RunClaimKind.SubAgent => "subagent",
            RunClaimKind.Job => "job",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run claim kind."),
        };
        await using var connection = new SqliteConnection("Data Source=" + databasePath + ";Pooling=False");
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE run_claims
            SET owner_pid = 999999, owner_started = 1, resume_attempts = $attempts
            WHERE kind = $kind AND scope = $scope AND target = $target
            """;
        command.Parameters.AddWithValue("$kind", kindText);
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$attempts", attempts);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Stands in for the window's receipt seam: records what the sweep hands over, runs nothing itself.</summary>
    private sealed class VerifyReceiptEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private readonly HashSet<string> busy = new(StringComparer.Ordinal);
        private readonly List<(string SessionId, string Source, string Text, ChatMessage? Message)> receipts = [];

        public IReadOnlyList<(string SessionId, string Source, string Text, ChatMessage? Message)> Receipts
        {
            get
            {
                lock (gate)
                {
                    return [.. receipts];
                }
            }
        }

        public bool IsBusy(string sessionId)
        {
            lock (gate)
            {
                return busy.Contains(sessionId);
            }
        }

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            var text = string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));
            lock (gate)
            {
                busy.Add(initiatorSessionId);
                receipts.Add((initiatorSessionId, message.Source ?? string.Empty, text, message));
            }

            return Task.FromResult(true);
        }
    }
}
#endif
