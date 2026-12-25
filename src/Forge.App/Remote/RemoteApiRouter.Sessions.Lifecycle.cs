using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Lifecycle;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.Remote;

internal sealed partial class RemoteApiRouter
{
    // ---------------------------------------------------------------- stop / resume (#19)

    private async Task<RemoteHttpResponse> StopAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        string? scope = null;
        var resume = false;
        if (request.Body.Length > 0)
        {
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                scope = ReadString(root, "scope");
                resume = root.TryGetProperty("resume", out var resumeElement) && resumeElement.ValueKind == JsonValueKind.True;
            }
        }

        scope = string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim().ToLowerInvariant();
        if (scope is not ("all" or "turn" or "subagents" or "background" or "compaction"))
        {
            return RemoteJson.Invalid("'scope' must be all, turn, subagents, background or compaction.");
        }

        var data = await viewModel.RemoteStopAsync(sessionId, scope, resume).ConfigureAwait(false);
        var interrupted = data.Interrupted || data.SubAgents > 0 || data.Background > 0 || data.Compaction;
        viewModel.PublishRemoteEvent("session.status", sessionId, writer =>
        {
            writer.WriteBoolean("running", data.Running);
            writer.WriteBoolean("compacting", data.IsCompacting);
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            writer.WriteString("scope", scope);
            writer.WriteBoolean("interrupted", interrupted);
            writer.WriteBoolean("resumed", resume);
            writer.WriteStartObject("stopped");
            writer.WriteBoolean("turn", data.Interrupted);
            writer.WriteBoolean("compaction", data.Compaction);
            writer.WriteNumber("subagents", data.SubAgents);
            writer.WriteNumber("background", data.Background);
            writer.WriteEndObject();
            writer.WriteBoolean("running", data.Running);
            writer.WriteBoolean("compacting", data.IsCompacting);
            writer.WriteBoolean("queuePaused", data.QueuePaused);
            writer.WriteNumber("queued", data.Queued);
        });
    }

    private async Task<RemoteHttpResponse> ResumeAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (info.Status != SessionStatus.Active)
        {
            return RemoteJson.Conflict(sessionId, $"Session is not active: {sessionId}");
        }

        if (info.ParentSessionId is not null)
        {
            return RemoteJson.Conflict(sessionId, $"Sub-agent sessions cannot be resumed directly: {sessionId}");
        }

        var state = await viewModel.RemoteResumeAsync(info, request.CancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            return RemoteJson.ServiceUnavailable("The session runtime is not available.");
        }

        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            writer.WriteBoolean("running", state.Running);
            writer.WriteBoolean("compacting", state.Compacting);
            writer.WriteBoolean("queuePaused", state.QueuePaused);
            writer.WriteNumber("queued", state.Queued);
        });
    }

    // ---------------------------------------------------------------- compact + title (#30/#31)

    private async Task<RemoteHttpResponse> CompactAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        string? inputId = null;
        string? delivery = null;
        if (request.Body.Length > 0)
        {
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                inputId = ReadString(root, "id");
                if (inputId is not null && (string.IsNullOrWhiteSpace(inputId) || inputId.Length > 256))
                {
                    return RemoteJson.Invalid("'id' must be a non-empty string of at most 256 characters.");
                }

                delivery = ReadString(root, "delivery");
                if (delivery is not null && delivery is not ("steer" or "queue"))
                {
                    return RemoteJson.Invalid("'delivery' must be 'steer' or 'queue'.");
                }
            }
        }

        if (inputId is not null && await store.GetApiInputAsync(inputId, request.CancellationToken).ConfigureAwait(false) is not null)
        {
            return RemoteJson.Conflict(inputId, $"Input id '{inputId}' is already used by another request.");
        }

        var local = await MainWindowViewModel.RemoteUiAsync(
                () => viewModel.CompactSessionFromApiAsync(sessionId, inputId, delivery, request.CancellationToken))
            .ConfigureAwait(false);
        if (local.Status == 200)
        {
            viewModel.PublishRemoteEvent("compaction.requested", sessionId, writer => writer.WriteString("sessionID", sessionId));
        }

        return RemoteHttpResponse.Json(local.Status, local.Json);
    }

    private async Task<RemoteHttpResponse> RegenerateTitleAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var local = await MainWindowViewModel.RemoteUiAsync(
                () => viewModel.UpdateSessionFromApiAsync(sessionId, string.Empty, request.CancellationToken))
            .ConfigureAwait(false);
        return RemoteHttpResponse.Json(local.Status, local.Json);
    }

    // ---------------------------------------------------------------- approvals/questions session routes

    private async Task<RemoteHttpResponse> SessionApprovalsAsync(RemoteApiRequest request, string sessionId, string? cardId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var cards = await viewModel.RemoteListApprovalsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (cardId is null)
        {
            return RemoteJson.List(200, writer =>
            {
                foreach (var card in cards)
                {
                    WritePendingApproval(writer, card);
                }
            });
        }

        var found = cards.FirstOrDefault(card => string.Equals(card.Id, cardId, StringComparison.Ordinal));
        return found is null ? RemoteJson.NotFound($"Approval card not found: {cardId}") : RemoteJson.Data(200, writer => WritePendingApproval(writer, found));
    }

    private async Task<RemoteHttpResponse> ReplyApprovalAsync(RemoteApiRequest request, string sessionId, string cardId)
    {
        if (Auth(request, RemoteDeviceScopes.Approve, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string? decision;
        using (document)
        {
            decision = ReadString(document!.RootElement, "decision");
        }

        var (found, applied, resultError) = await viewModel.RemoteDecideApprovalAsync(cardId, decision, sessionId, request.CancellationToken)
            .ConfigureAwait(false);
        return ApprovalReplyResponse(cardId, found, applied, resultError, decision);
    }

    private async Task<RemoteHttpResponse> SessionQuestionsAsync(RemoteApiRequest request, string sessionId, string? cardId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var cards = await viewModel.RemoteListQuestionsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (cardId is null)
        {
            return RemoteJson.List(200, writer =>
            {
                foreach (var card in cards)
                {
                    WritePendingQuestion(writer, card);
                }
            });
        }

        var found = cards.FirstOrDefault(card => string.Equals(card.Id, cardId, StringComparison.Ordinal));
        return found is null ? RemoteJson.NotFound($"Question card not found: {cardId}") : RemoteJson.Data(200, writer => WritePendingQuestion(writer, found));
    }

    private async Task<RemoteHttpResponse> ReplyQuestionAsync(RemoteApiRequest request, string sessionId, string cardId, bool cancel)
    {
        if (Auth(request, RemoteDeviceScopes.Approve, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        string? outcome = cancel ? "cancelled" : null;
        List<UserQuestionAnswer>? answers = null;
        if (!cancel)
        {
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                outcome = ReadString(root, "outcome");
                if (!TryReadAnswers(root, out answers, out var answerError))
                {
                    return RemoteJson.Invalid(answerError);
                }
            }
        }

        var (found, applied, resultError) = await viewModel.RemoteReplyQuestionAsync(cardId, outcome, answers, sessionId, request.CancellationToken)
            .ConfigureAwait(false);
        if (!found)
        {
            return RemoteJson.NotFound($"Question card not found: {cardId}");
        }

        if (!applied)
        {
            return RemoteJson.Conflict(cardId, resultError ?? "The question could not be resolved.");
        }

        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", cardId);
            writer.WriteString("outcome", outcome ?? "answered");
            writer.WriteBoolean("resolved", true);
        });
    }

    // ---------------------------------------------------------------- children / background (#30)

    private async Task<RemoteHttpResponse> ChildrenAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var children = await store.QueryAsync(new SessionQuery { ParentSessionId = sessionId }, request.CancellationToken)
            .ConfigureAwait(false);
        var live = await viewModel.RemoteAllLiveStatesAsync().ConfigureAwait(false);
        var summaries = new List<SessionSummary>(children.Count);
        foreach (var child in children)
        {
            summaries.Add(await BuildSessionSummaryAsync(child, live.GetValueOrDefault(child.Id), request.CancellationToken).ConfigureAwait(false));
        }

        return RemoteJson.List(200, writer =>
        {
            foreach (var summary in summaries)
            {
                WriteSessionSummary(writer, summary);
            }
        });
    }

    private async Task<RemoteHttpResponse> CancelSubAgentAsync(RemoteApiRequest request, string sessionId, string agentId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var cancelled = await viewModel.RemoteCancelSubAgentAsync(sessionId, agentId).ConfigureAwait(false);
        return cancelled
            ? RemoteJson.Data(200, writer =>
            {
                writer.WriteString("agentID", agentId);
                writer.WriteBoolean("cancelled", true);
            })
            : RemoteJson.NotFound($"Live sub-agent not found: {agentId}");
    }

    private async Task<RemoteHttpResponse> BackgroundJobsAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var jobs = await store.ListBackgroundJobsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.List(200, writer =>
        {
            foreach (var job in jobs)
            {
                writer.WriteStartObject();
                writer.WriteString("id", job.Id);
                writer.WriteString("sessionID", job.SessionId);
                writer.WriteString("ownerSessionID", job.OwnerSessionId);
                if (job.AgentId is not null)
                {
                    writer.WriteString("agentId", job.AgentId);
                }

                writer.WriteString("kind", job.Kind);
                writer.WriteString("description", job.Description);
                writer.WriteNumber("startedAt", Ms(job.StartedAt));
                writer.WriteEndObject();
            }
        });
    }

    private async Task<RemoteHttpResponse> CancelBackgroundJobAsync(RemoteApiRequest request, string sessionId, string jobId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var outcome = await viewModel.RemoteCancelBackgroundJobAsync(sessionId, jobId).ConfigureAwait(false);
        return outcome switch
        {
            BackgroundJobCancelOutcome.Cancelled => RemoteJson.Data(200, writer =>
            {
                writer.WriteString("id", jobId);
                writer.WriteString("outcome", "cancelled");
            }),
            BackgroundJobCancelOutcome.Finished => RemoteJson.Conflict(jobId, "The background job already finished."),
            _ => RemoteJson.NotFound($"Background job not found: {jobId}"),
        };
    }

    // ---------------------------------------------------------------- fork / revert (#2, #3, #7, #8, #30)

    private async Task<RemoteHttpResponse> ForkAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var source = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (source.Status != SessionStatus.Active || source.ParentSessionId is not null)
        {
            return RemoteJson.Conflict(sessionId, "Only an active main session can be forked.");
        }

        var live = await viewModel.RemoteLiveStateAsync(sessionId).ConfigureAwait(false);
        if (live is { Running: true } or { Compacting: true } or { Rewinding: true })
        {
            return RemoteJson.Conflict(sessionId, "Stop the running work before you fork this session.");
        }

        if (await viewModel.RemoteComposition.SessionReverts.GetStagedAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is not null)
        {
            return RemoteJson.Conflict(sessionId, "Settle the staged rewind before you fork this session.");
        }

        long boundary = long.MaxValue;
        var hasBoundary = false;
        var boundaryLocked = false;
        string? customTitle = null;
        if (request.Body.Length > 0)
        {
            if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
            {
                return RemoteJson.Invalid(error);
            }

            using (document)
            {
                var root = document!.RootElement;
                customTitle = ReadString(root, "title")?.Trim();
                if (root.TryGetProperty("latest", out var latestElement))
                {
                    if (latestElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return RemoteJson.Invalid("'latest' must be a boolean.");
                    }

                    boundaryLocked = latestElement.ValueKind == JsonValueKind.True;
                    if (boundaryLocked)
                    {
                        if (root.TryGetProperty("beforeSeq", out _) || root.TryGetProperty("messageId", out _) || root.TryGetProperty("before", out _))
                        {
                            return RemoteJson.Invalid("Use either 'latest' or a message boundary, not both.");
                        }
                    }
                }

                if (!boundaryLocked && root.TryGetProperty("beforeSeq", out var beforeSeqElement))
                {
                    if (beforeSeqElement.ValueKind != JsonValueKind.Number || !beforeSeqElement.TryGetInt64(out var beforeSeqValue) || beforeSeqValue <= 0)
                    {
                        return RemoteJson.Invalid("'beforeSeq' must be a positive integer.");
                    }

                    await foreach (var message in store.ReadAsync(sessionId, beforeSeqValue, beforeSeqValue, request.CancellationToken).ConfigureAwait(false))
                    {
                        boundary = message.Seq;
                        hasBoundary = true;
                        break;
                    }

                    if (!hasBoundary)
                    {
                        return RemoteJson.NotFound($"Message not found at seq {beforeSeqValue}.");
                    }
                }
                else if (!boundaryLocked && (root.TryGetProperty("messageId", out var messageIdElement) || root.TryGetProperty("before", out messageIdElement)))
                {
                    if (messageIdElement.ValueKind != JsonValueKind.String)
                    {
                        return RemoteJson.Invalid("'messageId' must be a string.");
                    }

                    var messageId = messageIdElement.GetString() ?? string.Empty;
                    var seq = await store.FindMessageSeqByExternalIdAsync(sessionId, messageId, request.CancellationToken).ConfigureAwait(false);
                    if (seq is null && SessionMessageIds.TryParse(messageId, out var compaction, out var parsedSeq) && !compaction)
                    {
                        await foreach (var message in store.ReadAsync(sessionId, parsedSeq, parsedSeq, request.CancellationToken).ConfigureAwait(false))
                        {
                            seq = message.Seq;
                            break;
                        }
                    }

                    if (seq is null)
                    {
                        return RemoteJson.NotFound($"Message not found: {messageId}");
                    }

                    boundary = seq.Value;
                    hasBoundary = true;
                }

                if (root.TryGetProperty("latest", out latestElement) && latestElement.ValueKind == JsonValueKind.False && !hasBoundary)
                {
                    return RemoteJson.Invalid("'latest: false' requires 'beforeSeq', 'messageId' or 'before'.");
                }
            }
        }

        if (customTitle is { Length: 0 })
        {
            return RemoteJson.Invalid("'title' must not be empty when provided.");
        }

        var title = customTitle ?? SessionWorkspaceViewModel.ForkTitle(source.Title);
        string? createdId = null;
        var committed = false;
        try
        {
            var create = new SessionCreate(source.WorkspacePath, title)
            {
                ProjectId = source.ProjectId,
                WorktreePath = source.WorktreePath,
                Branch = source.Branch,
                WorkingDirectory = source.WorkingDirectory,
                Model = source.Model,
                AgentKind = source.AgentKind,
                ForkSessionId = source.Id,
                ForkBoundarySeq = boundary,
            };
            var created = await viewModel.RemoteComposition.Catalog.CreateAsync(create, request.CancellationToken).ConfigureAwait(false);
            createdId = created.Id;
            var copied = await viewModel.RemoteComposition.Store.CopyHistoryBeforeAsync(source.Id, created.Id, boundary, request.CancellationToken)
                .ConfigureAwait(false);
            if (!copied)
            {
                throw new InvalidOperationException("The source or target session could not be copied for the fork.");
            }

            var renamed = await viewModel.RemoteComposition.Catalog.RenameAsync(created.Id, title, request.CancellationToken).ConfigureAwait(false);
            if (!renamed)
            {
                throw new InvalidOperationException("The fork session could not be named.");
            }

            committed = true;
            viewModel.PublishRemoteEvent("session.created", created.Id, writer =>
            {
                writer.WriteString("id", created.Id);
                writer.WriteString("title", title);
                if (source.Id is not null)
                {
                    writer.WriteString("forkSessionID", source.Id);
                }
            });
            _ = viewModel.RemoteRefreshTreesAsync();
            return await SessionResultResponseAsync(created.Id, request.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !committed && createdId is not null)
        {
            try
            {
                await viewModel.RemoteComposition.SessionLifecycle.SoftDeleteAsync([createdId], CancellationToken.None).ConfigureAwait(false);
                await viewModel.RemoteComposition.SessionLifecycle.PurgeAsync(createdId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"failed fork '{createdId}' could not be cleaned up: {cleanup.Message}");
            }

            if (exception is OperationCanceledException)
            {
                throw;
            }

            throw new InvalidOperationException(exception.Message, exception);
        }
    }

    private async Task<RemoteHttpResponse> GetRevertAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var staged = await viewModel.RemoteComposition.SessionReverts.GetStagedAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteBoolean("staged", staged is not null);
            if (staged is not null)
            {
                writer.WriteNumber("fromSeq", staged.FromSeq);
                writer.WriteNumber("fromTurn", staged.FromTurn);
                writer.WriteNumber("stagedAt", Ms(staged.StagedAt));
            }
        });
    }

    private async Task<RemoteHttpResponse> StageRevertAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (info.Status != SessionStatus.Active || info.ParentSessionId is not null)
        {
            return RemoteJson.Conflict(sessionId, "Only an active main session can be rewound.");
        }

        if (await RejectBusySessionAsync(sessionId, "rewind", request.CancellationToken).ConfigureAwait(false) is { } busy)
        {
            return busy;
        }

        if (await viewModel.RemoteComposition.SessionReverts.GetStagedAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is not null)
        {
            return RemoteJson.Conflict(sessionId, "A rewind is already staged; clear or commit it first.");
        }

        long? fromSeq = null;
        var fromTurn = 0;
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        using (document)
        {
            var root = document!.RootElement;
            if (root.TryGetProperty("seq", out var seqElement) && seqElement.ValueKind == JsonValueKind.Number && seqElement.TryGetInt64(out var seqValue))
            {
                fromSeq = seqValue;
            }
            else if (root.TryGetProperty("fromSeq", out var fromSeqElement) && fromSeqElement.ValueKind == JsonValueKind.Number && fromSeqElement.TryGetInt64(out var fromSeqValue))
            {
                fromSeq = fromSeqValue;
            }
            else if (root.TryGetProperty("messageId", out var messageIdElement) && messageIdElement.ValueKind == JsonValueKind.String)
            {
                var messageId = messageIdElement.GetString() ?? string.Empty;
                fromSeq = await store.FindMessageSeqByExternalIdAsync(sessionId, messageId, request.CancellationToken).ConfigureAwait(false);
                if (fromSeq is null && SessionMessageIds.TryParse(messageId, out var compaction, out var parsedSeq) && !compaction)
                {
                    await foreach (var message in store.ReadAsync(sessionId, parsedSeq, parsedSeq, request.CancellationToken).ConfigureAwait(false))
                    {
                        fromSeq = message.Seq;
                        break;
                    }
                }

                if (fromSeq is null)
                {
                    return RemoteJson.NotFound($"Message not found: {messageId}");
                }
            }

            if (root.TryGetProperty("turn", out var turnElement) && turnElement.ValueKind == JsonValueKind.Number && turnElement.TryGetInt32(out var turnValue))
            {
                fromTurn = turnValue;
            }
        }

        if (fromSeq is null or < 1)
        {
            return RemoteJson.Invalid("'seq', 'fromSeq' or 'messageId' must name an existing message to rewind to.");
        }

        StoredMessage? target = null;
        await foreach (var row in store.ReadAsync(sessionId, fromSeq.Value, fromSeq.Value, request.CancellationToken).ConfigureAwait(false))
        {
            target = row;
            break;
        }

        if (target is null)
        {
            return RemoteJson.NotFound($"Message not found at seq {fromSeq.Value}.");
        }

        if (target.Message.Role != MessageRole.User)
        {
            return RemoteJson.Invalid("A rewind target must be a user message.");
        }

        try
        {
            var record = await viewModel.RemoteComposition.SessionReverts.StageAsync(sessionId, fromSeq.Value, fromTurn, request.CancellationToken)
                .ConfigureAwait(false);
            await viewModel.RemoteApplyExternalRevertAsync(sessionId, fromSeq.Value).ConfigureAwait(false);
            viewModel.PublishRemoteEvent("session.revert", sessionId, writer =>
            {
                writer.WriteString("state", "staged");
                writer.WriteNumber("fromSeq", record.FromSeq);
            });
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteBoolean("staged", true);
                writer.WriteNumber("fromSeq", record.FromSeq);
                writer.WriteNumber("stagedAt", Ms(record.StagedAt));
            });
        }
        catch (InvalidOperationException exception)
        {
            return RemoteJson.Conflict(sessionId, exception.Message);
        }
    }

    private async Task<RemoteHttpResponse> ClearRevertAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (await RejectBusySessionAsync(sessionId, "clear the rewind of", request.CancellationToken).ConfigureAwait(false) is { } busy)
        {
            return busy;
        }

        var cleared = await viewModel.RemoteComposition.SessionReverts.UndoAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (!cleared)
        {
            return RemoteJson.Conflict(sessionId, "No staged rewind exists for this session.");
        }

        await viewModel.RemoteUndoExternalRevertUiAsync(sessionId).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("session.revert", sessionId, writer => writer.WriteString("state", "cleared"));
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            writer.WriteBoolean("staged", false);
            writer.WriteBoolean("cleared", true);
        });
    }

    private async Task<RemoteHttpResponse> CommitRevertAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (await RejectBusySessionAsync(sessionId, "commit the rewind of", request.CancellationToken).ConfigureAwait(false) is { } busy)
        {
            return busy;
        }

        var record = await viewModel.RemoteComposition.SessionReverts.GetStagedAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return RemoteJson.Conflict(sessionId, "No staged rewind exists for this session.");
        }

        var committed = await viewModel.RemoteComposition.SessionReverts.CommitAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (!committed)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        await viewModel.RemoteCommitExternalRevertUiAsync(sessionId, record.FromSeq).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("session.revert", sessionId, writer =>
        {
            writer.WriteString("state", "committed");
            writer.WriteNumber("fromSeq", record.FromSeq);
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            writer.WriteBoolean("staged", false);
            writer.WriteBoolean("committed", true);
            writer.WriteNumber("fromSeq", record.FromSeq);
        });
    }

    private async Task<RemoteHttpResponse?> RejectBusySessionAsync(string sessionId, string action, CancellationToken ct)
    {
        var live = await viewModel.RemoteLiveStateAsync(sessionId).ConfigureAwait(false);
        return live is { Running: true } or { Compacting: true }
            ? RemoteJson.Conflict(sessionId, $"Stop the running work before you {action} this session.")
            : null;
    }

}
