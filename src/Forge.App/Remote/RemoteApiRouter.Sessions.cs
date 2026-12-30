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
    private async Task<RemoteHttpResponse> RouteSessionAsync(RemoteApiRequest request)
    {
        var segments = request.Segments;
        var method = request.Method;
        if (segments.Count == 2)
        {
            return method switch
            {
                "GET" => await ListSessionsAsync(request).ConfigureAwait(false),
                "POST" => await CreateSessionAsync(request).ConfigureAwait(false),
                _ => RemoteJson.NotFound(),
            };
        }

        var sessionId = segments[2];
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256)
        {
            return RemoteJson.Invalid("The session id is invalid.");
        }

        if (segments.Count == 3)
        {
            return method switch
            {
                "GET" => await GetSessionAsync(request, sessionId).ConfigureAwait(false),
                "PATCH" => await UpdateSessionAsync(request, sessionId).ConfigureAwait(false),
                "DELETE" => await DeleteSessionAsync(request, sessionId).ConfigureAwait(false),
                _ => RemoteJson.NotFound(),
            };
        }

        var action = segments[3];
        if (segments.Count == 4)
        {
            return action switch
            {
                "archive" when method == "POST" => await ArchiveSessionAsync(request, sessionId, restore: false).ConfigureAwait(false),
                "restore" when method == "POST" => await ArchiveSessionAsync(request, sessionId, restore: true).ConfigureAwait(false),
                "read" when method == "POST" => await MarkSessionReadAsync(request, sessionId).ConfigureAwait(false),
                "reads" when method == "GET" => await SessionReadsAsync(request, sessionId).ConfigureAwait(false),
                "messages" when method == "GET" => await MessagesAsync(request, sessionId).ConfigureAwait(false),
                "prompt" or "message" when method == "POST" => await PromptAsync(request, sessionId).ConfigureAwait(false),
                "compact" when method == "POST" => await CompactAsync(request, sessionId).ConfigureAwait(false),
                "stop" or "interrupt" when method == "POST" => await StopAsync(request, sessionId).ConfigureAwait(false),
                "resume" when method == "POST" => await ResumeAsync(request, sessionId).ConfigureAwait(false),
                "inbox" when method == "GET" => await ListInboxAsync(request, sessionId).ConfigureAwait(false),
                "approvals" when method == "GET" => await SessionApprovalsAsync(request, sessionId, cardId: null).ConfigureAwait(false),
                "questions" when method == "GET" => await SessionQuestionsAsync(request, sessionId, cardId: null).ConfigureAwait(false),
                "children" when method == "GET" => await ChildrenAsync(request, sessionId).ConfigureAwait(false),
                "background-jobs" when method == "GET" => await BackgroundJobsAsync(request, sessionId).ConfigureAwait(false),
                "fork" when method == "POST" => await ForkAsync(request, sessionId).ConfigureAwait(false),
                "revert" when method == "POST" => await StageRevertAsync(request, sessionId).ConfigureAwait(false),
                "revert" when method == "GET" => await GetRevertAsync(request, sessionId).ConfigureAwait(false),
                "context" when method == "GET" => await ContextAsync(request, sessionId).ConfigureAwait(false),
                "diff" when method == "GET" => await DiffAsync(request, sessionId).ConfigureAwait(false),
                "generate" when method == "POST" => await GenerateAsync(request, sessionId).ConfigureAwait(false),
                "model" when method == "POST" => await SwitchModelAsync(request, sessionId).ConfigureAwait(false),
                "agent" when method == "POST" => await SwitchAgentAsync(request, sessionId).ConfigureAwait(false),
                "title" when method == "POST" => await RegenerateTitleAsync(request, sessionId).ConfigureAwait(false),
                _ => RemoteJson.NotFound(),
            };
        }

        var itemId = segments[4];
        if (segments.Count == 5)
        {
            if (action == "inbox")
            {
                return method switch
                {
                    "DELETE" => await CancelInboxItemAsync(request, sessionId, itemId).ConfigureAwait(false),
                    "PATCH" => await ChangeInboxDeliveryAsync(request, sessionId, itemId).ConfigureAwait(false),
                    _ => RemoteJson.NotFound(),
                };
            }

            if (action == "approvals" && method == "GET")
            {
                return await SessionApprovalsAsync(request, sessionId, cardId: itemId).ConfigureAwait(false);
            }

            if (action == "questions" && method == "GET")
            {
                return await SessionQuestionsAsync(request, sessionId, cardId: itemId).ConfigureAwait(false);
            }

            if (action == "title" && itemId == "regenerate" && method == "POST")
            {
                return await RegenerateTitleAsync(request, sessionId).ConfigureAwait(false);
            }

            if (action == "revert" && method == "POST")
            {
                return itemId switch
                {
                    "commit" => await CommitRevertAsync(request, sessionId).ConfigureAwait(false),
                    "clear" or "undo" => await ClearRevertAsync(request, sessionId).ConfigureAwait(false),
                    _ => RemoteJson.NotFound(),
                };
            }

        }

        if (segments.Count == 6)
        {
            if (action == "inbox" && segments[5] == "cancel" && method == "POST")
            {
                return await CancelInboxItemAsync(request, sessionId, itemId).ConfigureAwait(false);
            }

            if (action == "approvals" && method == "POST" && segments[5] == "reply")
            {
                return await ReplyApprovalAsync(request, sessionId, itemId).ConfigureAwait(false);
            }

            if (action == "questions" && method == "POST" && segments[5] == "reply")
            {
                return await ReplyQuestionAsync(request, sessionId, itemId, cancel: false).ConfigureAwait(false);
            }

            if (action == "questions" && method == "POST" && segments[5] == "cancel")
            {
                return await ReplyQuestionAsync(request, sessionId, itemId, cancel: true).ConfigureAwait(false);
            }

            if (action == "children" && method == "POST" && segments[5] == "cancel")
            {
                return await CancelSubAgentAsync(request, sessionId, itemId).ConfigureAwait(false);
            }

            if (action == "background-jobs" && method == "POST" && segments[5] == "cancel")
            {
                return await CancelBackgroundJobAsync(request, sessionId, itemId).ConfigureAwait(false);
            }
        }

        return RemoteJson.NotFound();
    }

    // ---------------------------------------------------------------- summaries and listings (#14)

    private async Task<RemoteHttpResponse> ListSessionsAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var limit = request.QueryInt("limit", 50, 1, 200);
        var sortAscending = string.Equals(request.QueryValue("sort"), "asc", StringComparison.OrdinalIgnoreCase);
        var search = request.QueryValue("q") ?? request.QueryValue("search");
        var projectId = request.QueryValue("projectId") ?? request.QueryValue("project");
        var workspaceFilter = request.QueryValue("workspace");
        var directoryFilter = request.QueryValue("directory");
        var parentQuery = request.QueryValue("parent");
        var rootOnly = string.Equals(request.QueryValue("root"), "true", StringComparison.OrdinalIgnoreCase);
        var includeSubagents = string.Equals(request.QueryValue("subagents"), "true", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(request.QueryValue("includeSubagents"), "true", StringComparison.OrdinalIgnoreCase);
        var archived = string.Equals(request.QueryValue("archived"), "true", StringComparison.OrdinalIgnoreCase);
        var statusQuery = request.QueryValue("status")?.Trim().ToLowerInvariant();

        string? parentFilter;
        if (!string.IsNullOrEmpty(parentQuery) && !string.Equals(parentQuery, "root", StringComparison.OrdinalIgnoreCase))
        {
            parentFilter = parentQuery;
        }
        else if (rootOnly || string.Equals(parentQuery, "root", StringComparison.OrdinalIgnoreCase))
        {
            parentFilter = string.Empty;
        }
        else if (!includeSubagents)
        {
            parentFilter = string.Empty;
        }
        else
        {
            parentFilter = null;
        }

        SessionStatus? status = statusQuery switch
        {
            "active" => SessionStatus.Active,
            "archived" => SessionStatus.Archived,
            "deleted" => SessionStatus.Deleted,
            "all" => null,
            _ => archived ? SessionStatus.Archived : SessionStatus.Active,
        };

        var query = new SessionQuery
        {
            ProjectId = projectId,
            WorkspacePath = workspaceFilter,
            ParentSessionId = parentFilter,
            Status = status,
        };
        var rows = await store.QueryAsync(query, request.CancellationToken).ConfigureAwait(false);
        if (status is null)
        {
            // "all" lists Active and Archived but never Deleted.
            rows = [.. rows.Where(static row => row.Status is SessionStatus.Active or SessionStatus.Archived)];
        }
        else
        {
            rows = [.. rows.Where(row => row.Status == status)];
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim();
            rows = [.. rows.Where(row => row.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) || row.Id.Contains(needle, StringComparison.OrdinalIgnoreCase))];
        }

        if (!string.IsNullOrWhiteSpace(directoryFilter))
        {
            var wanted = directoryFilter.Trim().TrimEnd('\\', '/');
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            rows = [.. rows.Where(row =>
            {
                var directory = (row.WorkingDirectory ?? row.WorktreePath ?? row.WorkspacePath).Trim().TrimEnd('\\', '/');
                return string.Equals(directory, wanted, comparison);
            })];
        }

        var sorted = new List<SessionInfo>(rows);
        sorted.Sort((left, right) =>
        {
            var comparison = left.LastActiveAt.CompareTo(right.LastActiveAt);
            if (comparison == 0)
            {
                comparison = string.CompareOrdinal(left.Id, right.Id);
            }

            return sortAscending ? comparison : -comparison;
        });

        var cursor = request.QueryValue("cursor");
        var offset = 0;
        if (!string.IsNullOrEmpty(cursor))
        {
            var index = sorted.FindIndex(row => string.Equals(row.Id, cursor, StringComparison.Ordinal));
            offset = index >= 0 ? index + 1 : 0;
        }

        var page = sorted.Skip(offset).Take(limit).ToList();
        var live = await viewModel.RemoteAllLiveStatesAsync().ConfigureAwait(false);
        var summaries = new List<SessionSummary>(page.Count);
        foreach (var row in page)
        {
            summaries.Add(await BuildSessionSummaryAsync(row, live.GetValueOrDefault(row.Id), request.CancellationToken).ConfigureAwait(false));
        }

        var next = offset + page.Count < sorted.Count && page.Count > 0 ? page[^1].Id : null;
        return RemoteJson.List(200, writer =>
        {
            foreach (var summary in summaries)
            {
                WriteSessionSummary(writer, summary);
            }
        }, next);
    }

    private sealed record SessionSummary(
        SessionInfo Info,
        RemoteLiveState? Live,
        TokenUsage Usage,
        double? Cost,
        string? ModelId,
        string? ProviderId,
        string? Agent);

    private async Task<SessionSummary> BuildSessionSummaryAsync(SessionInfo info, RemoteLiveState? live, CancellationToken ct)
    {
        var usage = await store.GetTokenUsageAsync(info.Id, long.MaxValue, ct).ConfigureAwait(false);
        var modelId = live?.Model ?? info.Model?.Model;
        var providerId = live?.ProviderId ?? info.Model?.ProviderId;
        var agent = live?.Agent ?? info.AgentKind;
        double? cost = null;
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            try
            {
                var metadata = viewModel.RemoteComposition.Providers.Catalog.MetadataFor(modelId, providerId);
                cost = CostOf(usage, metadata.Pricing);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                // Pricing lookup is decoration; a catalogue that cannot price this model keeps cost omitted.
                AppLogs.Session.ZLogWarning($"cost lookup failed for model '{modelId}': {exception.Message}");
            }
        }

        return new SessionSummary(info, live, usage, cost, modelId, providerId, agent);
    }

    private static double? CostOf(TokenUsage usage, ModelPricing? pricing)
    {
        if (pricing is null)
        {
            return null;
        }

        var cacheWrite1h = Math.Min(usage.CacheWrite1hTokens, usage.CacheWriteTokens);
        var cacheWrite5m = usage.CacheWriteTokens - cacheWrite1h;
        return (usage.InputTokens * pricing.Input
                + usage.OutputTokens * pricing.Output
                + usage.CacheReadTokens * pricing.CacheRead
                + cacheWrite5m * pricing.CacheWrite
                + cacheWrite1h * pricing.CacheWrite * 2) / 1_000_000d;
    }

    private static void WriteUsage(Utf8JsonWriter writer, TokenUsage usage, string name = "usage")
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("input", usage.InputTokens);
        writer.WriteNumber("output", usage.OutputTokens);
        writer.WriteNumber("cacheRead", usage.CacheReadTokens);
        writer.WriteNumber("cacheWrite", usage.CacheWriteTokens);
        writer.WriteNumber("cacheWrite1h", usage.CacheWrite1hTokens);
        writer.WriteEndObject();
    }

    private static void WriteSessionSummary(Utf8JsonWriter writer, SessionSummary summary)
    {
        var info = summary.Info;
        writer.WriteStartObject();
        writer.WriteString("id", info.Id);
        writer.WriteString("workspacePath", info.WorkspacePath);
        if (info.ProjectId is not null)
        {
            writer.WriteString("projectId", info.ProjectId);
        }

        if (info.WorktreePath is not null)
        {
            writer.WriteString("worktreePath", info.WorktreePath);
        }

        if (info.Branch is not null)
        {
            writer.WriteString("branch", info.Branch);
        }

        writer.WriteString("directory", info.WorkingDirectory ?? info.WorktreePath ?? info.WorkspacePath);
        if (info.WorkingDirectory is not null)
        {
            writer.WriteString("workingDirectory", info.WorkingDirectory);
        }

        if (info.ParentSessionId is not null)
        {
            writer.WriteString("parentSessionId", info.ParentSessionId);
        }

        if (info.AgentKind is not null)
        {
            writer.WriteString("agentKind", info.AgentKind);
        }

        writer.WriteString("title", info.Title);
        if (info.TitleSource is not null)
        {
            writer.WriteString("titleSource", info.TitleSource);
        }

        writer.WriteString("status", info.Status.ToString().ToLowerInvariant());
        writer.WriteBoolean("unread", info.Unread);
        if (info.ArchivedAt is { } archived)
        {
            writer.WriteNumber("archivedAt", Ms(archived));
        }

        if (info.DeletedAt is { } deleted)
        {
            writer.WriteNumber("deletedAt", Ms(deleted));
        }

        writer.WriteNumber("createdAt", Ms(info.CreatedAt));
        writer.WriteNumber("updatedAt", Ms(info.LastActiveAt));
        writer.WriteNumber("lastActiveAt", Ms(info.LastActiveAt));
        if (info.ForkSessionId is not null)
        {
            writer.WriteString("forkSessionId", info.ForkSessionId);
        }

        if (info.ForkBoundarySeq is { } boundary)
        {
            writer.WriteNumber("forkBoundarySeq", boundary);
        }

        writer.WriteStartObject("model");
        if (summary.ProviderId is not null)
        {
            writer.WriteString("provider", summary.ProviderId);
        }

        if (summary.ModelId is not null)
        {
            writer.WriteString("id", summary.ModelId);
        }

        if (summary.ModelId is not null)
        {
            var thinking = info.Model is { Model.Length: > 0 } stored && string.Equals(stored.Model, summary.ModelId, StringComparison.Ordinal)
                ? (int)stored.Thinking
                : 0;
            writer.WriteNumber("thinking", summary.Live is { } live ? (int)live.Thinking : thinking);
        }

        writer.WriteEndObject();
        if (summary.Agent is not null)
        {
            writer.WriteString("agent", summary.Agent);
        }

        WriteUsage(writer, summary.Usage);
        if (summary.Cost is { } cost)
        {
            writer.WriteNumber("cost", cost);
        }
        else
        {
            writer.WriteNull("cost");
        }

        var liveState = summary.Live;
        writer.WriteBoolean("running", liveState?.Running == true);
        writer.WriteBoolean("compacting", liveState?.Compacting == true);
        writer.WriteBoolean("rewinding", liveState?.Rewinding == true);
        writer.WriteBoolean("queuePaused", liveState?.QueuePaused == true);
        writer.WriteNumber("queued", liveState?.Queued ?? 0);
        writer.WriteEndObject();
    }

    private async Task<SessionInfo?> ReadSessionForApiAsync(string sessionId, CancellationToken ct) =>
        await store.GetSessionAsync(sessionId, ct).ConfigureAwait(false);

    private async Task<RemoteHttpResponse> GetSessionAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var live = await viewModel.RemoteLiveStateAsync(sessionId).ConfigureAwait(false);
        var summary = await BuildSessionSummaryAsync(info, live, request.CancellationToken).ConfigureAwait(false);
        var inbox = await store.ListInboxAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        var staged = await viewModel.RemoteComposition.SessionReverts.GetStagedAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.Data(200, writer =>
        {
            WriteSessionSummary(writer, summary);
            writer.WriteNumber("pendingInbox", inbox.Count);
            writer.WriteBoolean("revertStaged", staged is not null);
        });
    }

    // ---------------------------------------------------------------- create / update / lifecycle (#15, #39)

    private async Task<RemoteHttpResponse> CreateSessionAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (viewModel.RemoteClosing)
        {
            return RemoteJson.ServiceUnavailable("The application is closing.");
        }

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        using (document)
        {
            var root = document!.RootElement;
            var inputId = ReadString(root, "clientId") ?? ReadString(root, "id");
            if (inputId is not null && (string.IsNullOrWhiteSpace(inputId) || inputId.Length > 256))
            {
                return RemoteJson.Invalid("'id' must be a non-empty string of at most 256 characters.");
            }

            if (inputId is not null)
            {
                if (await store.GetApiInputAsync(inputId, request.CancellationToken).ConfigureAwait(false) is { } existingInput)
                {
                    if (!string.Equals(existingInput.Kind, "session.create", StringComparison.Ordinal))
                    {
                        return RemoteJson.Conflict(inputId, $"Input id '{inputId}' is already used by another request.");
                    }

                    return await SessionResultResponseAsync(existingInput.SessionId, request.CancellationToken).ConfigureAwait(false);
                }

                if (await store.FindCompactionByInputIdAsync(inputId, request.CancellationToken).ConfigureAwait(false) is not null)
                {
                    return RemoteJson.Conflict(inputId, $"Input id '{inputId}' is already used by another request.");
                }
            }

            var projectId = ReadString(root, "projectId");
            ProjectInfo? project = null;
            if (projectId is not null)
            {
                var projects = await viewModel.RemoteComposition.Projects.ListAsync(request.CancellationToken).ConfigureAwait(false);
                project = projects.FirstOrDefault(candidate => string.Equals(candidate.Id, projectId, StringComparison.Ordinal));
                if (project is null)
                {
                    return RemoteJson.Invalid($"Unknown project '{projectId}'.");
                }
            }

            var workspacePath = ReadString(root, "workspacePath") ?? project?.RootPath;
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                return RemoteJson.Invalid("'workspacePath' or 'projectId' is required.");
            }

            workspacePath = Path.GetFullPath(workspacePath);
            if (!Directory.Exists(workspacePath))
            {
                return RemoteJson.Invalid($"Workspace directory does not exist: {workspacePath}");
            }

            if (project is null)
            {
                var projects = await viewModel.RemoteComposition.Projects.ListAsync(request.CancellationToken).ConfigureAwait(false);
                project = projects.FirstOrDefault(candidate =>
                    string.Equals(Path.GetFullPath(candidate.RootPath).TrimEnd(Path.DirectorySeparatorChar), workspacePath.TrimEnd(Path.DirectorySeparatorChar),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            }

            var title = ReadString(root, "title")?.Trim();
            if (title is { Length: 0 })
            {
                return RemoteJson.Invalid("'title' must not be empty when provided.");
            }

            var agentInput = ReadString(root, "agent") ?? ReadString(root, "agentKind");
            string? agentKind = null;
            if (!string.IsNullOrWhiteSpace(agentInput) && !string.Equals(agentInput.Trim(), "main", StringComparison.OrdinalIgnoreCase))
            {
                agentKind = agentInput.Trim();
                var unavailable = await viewModel.RemoteValidateAgentAsync(workspacePath, agentKind).ConfigureAwait(false);
                if (unavailable is not null)
                {
                    return RemoteJson.Invalid(unavailable);
                }
            }

            ModelSettings? model = null;
            var modelId = ReadString(root, "model");
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                var providerId = ReadString(root, "provider");
                var thinking = ReadThinking(root);
                model = new ModelSettings(modelId.Trim(), thinking, ProviderId: providerId?.Trim());
            }

            var worktree = ReadString(root, "worktreePath");
            var branch = ReadString(root, "branch");
            var workingDirectory = ReadString(root, "workingDirectory");
            var create = new SessionCreate(workspacePath, title ?? "New session")
            {
                ProjectId = project?.Id,
                WorktreePath = string.IsNullOrWhiteSpace(worktree) ? workspacePath : Path.GetFullPath(worktree),
                Branch = branch,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? null : Path.GetFullPath(workingDirectory),
                Model = model,
                AgentKind = agentKind,
            };

            var created = await viewModel.RemoteComposition.Catalog.CreateAsync(create, request.CancellationToken).ConfigureAwait(false);
            if (inputId is not null)
            {
                var resultJson = "{\"sessionID\":\"" + System.Text.Json.JsonEncodedText.Encode(created.Id).Value + "\"}";
                var added = await store.AddApiInputAsync(inputId, "session.create", created.Id, resultJson, request.CancellationToken)
                    .ConfigureAwait(false);
                if (!added)
                {
                    var existing = await store.GetApiInputAsync(inputId, request.CancellationToken).ConfigureAwait(false);
                    try
                    {
                        await viewModel.RemoteComposition.SessionLifecycle.SoftDeleteAsync([created.Id], CancellationToken.None).ConfigureAwait(false);
                        await viewModel.RemoteComposition.SessionLifecycle.PurgeAsync(created.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        AppLogs.Session.ZLogWarning($"duplicate idempotent session '{created.Id}' could not be cleaned: {exception.Message}");
                    }

                    if (existing is null || !string.Equals(existing.Kind, "session.create", StringComparison.Ordinal))
                    {
                        return RemoteJson.Conflict(inputId, $"Input id '{inputId}' is already used by another request.");
                    }

                    return await SessionResultResponseAsync(existing.SessionId, request.CancellationToken).ConfigureAwait(false);
                }
            }

            viewModel.PublishRemoteEvent("session.created", created.Id, writer =>
            {
                writer.WriteString("id", created.Id);
                writer.WriteString("title", created.Title);
            });
            _ = viewModel.RemoteRefreshTreesAsync();
            return await SessionResultResponseAsync(created.Id, request.CancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<RemoteHttpResponse> SessionResultResponseAsync(string? sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return RemoteJson.ServiceUnavailable("The created session could not be read back.");
        }

        var info = await ReadSessionForApiAsync(sessionId, ct).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var live = await viewModel.RemoteLiveStateAsync(sessionId).ConfigureAwait(false);
        var summary = await BuildSessionSummaryAsync(info, live, ct).ConfigureAwait(false);
        return RemoteJson.Data(200, writer => WriteSessionSummary(writer, summary));
    }

    private async Task<RemoteHttpResponse> UpdateSessionAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        using (document)
        {
            var root = document!.RootElement;
            var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
            if (info is null)
            {
                return RemoteJson.SessionNotFound(sessionId);
            }

            if (root.TryGetProperty("title", out var titleElement))
            {
                if (titleElement.ValueKind != JsonValueKind.String)
                {
                    return RemoteJson.Invalid("'title' must be a string.");
                }

                var title = titleElement.GetString() ?? string.Empty;
                var local = await MainWindowViewModel.RemoteUiAsync(() => viewModel.UpdateSessionFromApiAsync(sessionId, title, request.CancellationToken))
                    .ConfigureAwait(false);
                return RemoteHttpResponse.Json(local.Status, local.Json);
            }

            if (root.TryGetProperty("regenerateTitle", out var regenerateElement) && regenerateElement.ValueKind == JsonValueKind.True)
            {
                var local = await MainWindowViewModel.RemoteUiAsync(() => viewModel.UpdateSessionFromApiAsync(sessionId, string.Empty, request.CancellationToken))
                    .ConfigureAwait(false);
                return RemoteHttpResponse.Json(local.Status, local.Json);
            }

            if (root.TryGetProperty("model", out var modelElement))
            {
                if (!TryReadModel(modelElement, out var modelSettings, out var modelError))
                {
                    return RemoteJson.Invalid(modelError);
                }

                var providerId = modelSettings.ProviderId;
                if (!string.IsNullOrWhiteSpace(providerId) && viewModel.RemoteComposition.Providers.Catalog.Find(providerId) is null)
                {
                    return RemoteJson.Invalid($"Unknown provider '{providerId}'.");
                }

                var updated = await viewModel.RemoteComposition.Catalog.SetModelAsync(sessionId, modelSettings, request.CancellationToken).ConfigureAwait(false);
                if (!updated && await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
                {
                    return RemoteJson.SessionNotFound(sessionId);
                }

                await viewModel.RemoteApplySelectionAsync(sessionId, modelSettings, null).ConfigureAwait(false);
                viewModel.PublishRemoteEvent("session.updated", sessionId, writer =>
                {
                    writer.WriteString("model", modelSettings.Model);
                    if (modelSettings.ProviderId is not null)
                    {
                        writer.WriteString("provider", modelSettings.ProviderId);
                    }

                    writer.WriteNumber("thinking", (int)modelSettings.Thinking);
                });
                return await SessionResultResponseAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
            }

            if (root.TryGetProperty("agent", out var agentElement) || root.TryGetProperty("agentKind", out agentElement))
            {
                if (agentElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return RemoteJson.Invalid("'agent' must be a string or null.");
                }

                var requested = agentElement.GetString();
                var normalized = string.IsNullOrWhiteSpace(requested) || string.Equals(requested.Trim(), "main", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : requested.Trim();
                if (normalized is not null)
                {
                    var unavailable = await viewModel.RemoteValidateAgentAsync(info.WorkingDirectory ?? info.WorktreePath ?? info.WorkspacePath, normalized)
                        .ConfigureAwait(false);
                    if (unavailable is not null)
                    {
                        return RemoteJson.Invalid(unavailable);
                    }
                }

                await viewModel.RemoteComposition.Catalog.SetAgentKindAsync(sessionId, normalized, request.CancellationToken).ConfigureAwait(false);
                await viewModel.RemoteApplySelectionAsync(sessionId, null, normalized ?? string.Empty).ConfigureAwait(false);
                viewModel.PublishRemoteEvent("session.updated", sessionId, writer =>
                {
                    if (normalized is null)
                    {
                        writer.WriteNull("agent");
                    }
                    else
                    {
                        writer.WriteString("agent", normalized);
                    }
                });
                return await SessionResultResponseAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
            }

            return RemoteJson.Invalid("The request has no supported field (title, model, agent).");
        }
    }

    private async Task<RemoteHttpResponse> DeleteSessionAsync(RemoteApiRequest request, string sessionId)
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

        var mode = (request.QueryValue("mode") ?? "delete").Trim().ToLowerInvariant();
        if (mode == "delete")
        {
            var changed = await viewModel.RemoteComposition.SessionLifecycle.SoftDeleteAsync([sessionId], request.CancellationToken).ConfigureAwait(false);
            await viewModel.NotifyRemoteSessionClosedAsync(sessionId).ConfigureAwait(false);
            viewModel.PublishRemoteEvent("session.deleted", sessionId, writer => writer.WriteString("id", sessionId));
            _ = viewModel.RemoteRefreshTreesAsync();
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("id", sessionId);
                writer.WriteBoolean("deleted", changed > 0);
                writer.WriteNumber("count", changed);
            });
        }

        if (mode == "purge")
        {
            await viewModel.RemoteComposition.SessionLifecycle.SoftDeleteAsync([sessionId], request.CancellationToken).ConfigureAwait(false);
            var purged = await viewModel.RemoteComposition.SessionLifecycle.PurgeAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
            foreach (var id in purged)
            {
                try
                {
                    await viewModel.RemoteComposition.PurgeCleanup
                        .CleanUpAsync(new PurgeCleanupRecord(id), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    AppLogs.Session.ZLogWarning($"purge cleanup of '{id}' failed after an API purge: {exception.Message}");
                }
            }

            await viewModel.NotifyRemoteSessionClosedAsync(sessionId).ConfigureAwait(false);
            viewModel.PublishRemoteEvent("session.deleted", sessionId, writer => writer.WriteString("id", sessionId));
            _ = viewModel.RemoteRefreshTreesAsync();
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("id", sessionId);
                writer.WriteBoolean("purged", true);
                writer.WriteStartArray("purged");
                foreach (var id in purged)
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
            });
        }

        return RemoteJson.Invalid("'mode' must be 'delete' or 'purge'.");
    }

    private async Task<RemoteHttpResponse> ArchiveSessionAsync(RemoteApiRequest request, string sessionId, bool restore)
    {
        if (Auth(request, RemoteDeviceScopes.Manage, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var exists = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (exists is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var changed = restore
            ? await viewModel.RemoteComposition.SessionLifecycle.ActivateAsync(sessionId, request.CancellationToken).ConfigureAwait(false)
            : await viewModel.RemoteComposition.Catalog.SetStatusAsync(sessionId, SessionStatus.Archived, request.CancellationToken).ConfigureAwait(false);
        if (!changed)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (!restore)
        {
            await viewModel.NotifyRemoteSessionClosedAsync(sessionId).ConfigureAwait(false);
        }

        viewModel.PublishRemoteEvent("session.updated", sessionId, writer =>
        {
            writer.WriteString("status", restore ? "active" : "archived");
        });
        _ = viewModel.RemoteRefreshTreesAsync();
        return await SessionResultResponseAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteHttpResponse> SessionReadsAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var reads = await viewModel.RemoteComposition.Catalog.ListReadsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            writer.WriteBoolean("unread", info.Unread);
            writer.WriteStartArray("reads");
            foreach (var mark in reads)
            {
                writer.WriteStartObject();
                writer.WriteString("deviceId", mark.DeviceId);
                writer.WriteNumber("readAt", Ms(mark.ReadAt));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    private async Task<RemoteHttpResponse> MarkSessionReadAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var now = DateTimeOffset.UtcNow;
        await viewModel.RemoteComposition.Catalog.MarkReadAsync(sessionId, request.Principal.Id, now, request.CancellationToken)
            .ConfigureAwait(false);
        await viewModel.RemoteMarkReadUiAsync(sessionId, request.Principal.Id).ConfigureAwait(false);
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", sessionId);
            writer.WriteBoolean("unread", false);
            writer.WriteNumber("readAt", Ms(now));
        });
    }

    // ---------------------------------------------------------------- helpers

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static ThinkingEffort ReadThinking(JsonElement root)
    {
        if (!root.TryGetProperty("thinking", out var element) && !root.TryGetProperty("effort", out element))
        {
            return ThinkingEffort.Off;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numeric))
        {
            return Enum.IsDefined(typeof(ThinkingEffort), numeric) ? (ThinkingEffort)numeric : ThinkingEffort.Off;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return (element.GetString() ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "minimal" or "min" => ThinkingEffort.Minimal,
                "low" => ThinkingEffort.Low,
                "medium" or "med" or "default" => ThinkingEffort.Medium,
                "high" => ThinkingEffort.High,
                "xhigh" or "extra-high" => ThinkingEffort.XHigh,
                "max" => ThinkingEffort.Max,
                _ => ThinkingEffort.Off,
            };
        }

        return ThinkingEffort.Off;
    }

    private static bool TryReadModel(JsonElement element, out ModelSettings model, out string error)
    {
        model = new ModelSettings(string.Empty);
        error = string.Empty;
        if (element.ValueKind == JsonValueKind.String)
        {
            var id = element.GetString()?.Trim() ?? string.Empty;
            if (id.Length == 0)
            {
                error = "'model' must not be empty.";
                return false;
            }

            model = new ModelSettings(id);
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "'model' must be a model id string or an object.";
            return false;
        }

        var modelId = ReadString(element, "id") ?? ReadString(element, "model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            error = "The model object needs an 'id' (or 'model') string.";
            return false;
        }

        var provider = ReadString(element, "provider") ?? ReadString(element, "providerId");
        var thinking = ReadThinking(element);
        model = new ModelSettings(modelId.Trim(), thinking, ProviderId: provider?.Trim());
        return true;
    }
}
