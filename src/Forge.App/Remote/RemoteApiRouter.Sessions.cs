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
        var usage = await store.GetTokenUsageAsync(info.Id, ct).ConfigureAwait(false);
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

    // ---------------------------------------------------------------- messages (#16)

    private async Task<RemoteHttpResponse> MessagesAsync(RemoteApiRequest request, string sessionId)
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

        var limit = request.QueryInt("limit", 50, 1, 200);
        var types = ParseTypes(request.QueryValue("types") ?? request.QueryValue("type"));
        var rows = new List<MessageRow>();
        var compactions = await store.GetCompactionsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        await foreach (var message in store.ReadAsync(sessionId, 1, null, request.CancellationToken).ConfigureAwait(false))
        {
            var rowType = message.Message.Kind switch
            {
                MessageKind.Synthetic => "synthetic",
                MessageKind.Skill => "skill",
                MessageKind.Shell => "shell",
                MessageKind.LocationSwitched => "location-switched",
                _ => message.Message.Role switch
                {
                    MessageRole.User => "user",
                    MessageRole.Assistant => "assistant",
                    MessageRole.Tool => "tool",
                    _ => "system",
                },
            };
            if (types is not null && !types.Contains(rowType))
            {
                continue;
            }

            rows.Add(new MessageRow(
                string.IsNullOrEmpty(message.MessageId) ? SessionMessageIds.ForMessage(message.Seq) : message.MessageId,
                message.Seq,
                "message",
                rowType,
                message.Message,
                null,
                message.Usage,
                message.At,
                message.ModelKey,
                message.InjectedTokens));
        }

        foreach (var compaction in compactions)
        {
            if (types is not null && !types.Contains("compaction"))
            {
                continue;
            }

            rows.Add(new MessageRow(
                SessionMessageIds.ForCompaction(compaction.Seq),
                compaction.Seq,
                "compaction",
                "compaction",
                null,
                compaction,
                compaction.Usage,
                compaction.At,
                compaction.Model,
                0));
        }

        rows.Sort(static (left, right) => left.Seq.CompareTo(right.Seq));

        var before = request.QueryValue("before");
        var after = request.QueryValue("after");
        var around = request.QueryValue("around") ?? request.QueryValue("anchor");
        int start;
        int end;
        if (before is not null)
        {
            var index = FindRowIndex(rows, before);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {before}");
            }

            end = index;
            start = Math.Max(0, end - limit);
        }
        else if (after is not null)
        {
            var index = FindRowIndex(rows, after);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {after}");
            }

            start = index + 1;
            end = Math.Min(rows.Count, start + limit);
        }
        else if (around is not null)
        {
            var index = FindRowIndex(rows, around);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {around}");
            }

            start = Math.Max(0, Math.Min(index - limit / 2, Math.Max(0, rows.Count - limit)));
            end = Math.Min(rows.Count, start + limit);
        }
        else
        {
            end = rows.Count;
            start = Math.Max(0, end - limit);
        }

        var page = rows.GetRange(start, Math.Max(0, end - start));
        var older = start > 0 && page.Count > 0 ? page[0].Id : null;
        var newer = end < rows.Count && page.Count > 0 ? page[^1].Id : null;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("data");
            foreach (var row in page)
            {
                WriteMessageRow(writer, row);
            }

            writer.WriteEndArray();
            if (older is not null)
            {
                writer.WriteString("older", older);
            }

            if (newer is not null)
            {
                writer.WriteString("newer", newer);
            }

            writer.WriteNumber("limit", limit);
            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(200, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private sealed record MessageRow(
        string Id,
        long Seq,
        string Kind,
        string Type,
        ChatMessage? Message,
        CompactionRecord? Compaction,
        TokenUsage? Usage,
        DateTimeOffset At,
        string? ModelKey,
        int InjectedTokens);

    private static HashSet<string>? ParseTypes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(item.ToLowerInvariant());
        }

        return set.Count == 0 ? null : set;
    }

    private static int FindRowIndex(List<MessageRow> rows, string cursor)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (string.Equals(rows[index].Id, cursor, StringComparison.Ordinal))
            {
                return index;
            }
        }

        if (SessionMessageIds.TryParse(cursor, out var compaction, out var seq))
        {
            var expectedKind = compaction ? "compaction" : "message";
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index].Seq == seq && string.Equals(rows[index].Kind, expectedKind, StringComparison.Ordinal))
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static void WriteMessageRow(Utf8JsonWriter writer, MessageRow row)
    {
        writer.WriteStartObject();
        writer.WriteString("id", row.Id);
        writer.WriteNumber("seq", row.Seq);
        writer.WriteString("kind", row.Kind);
        writer.WriteString("type", row.Type);
        writer.WriteNumber("at", Ms(row.At));
        if (row.Message is { } message)
        {
            writer.WriteString("role", message.Role.ToString().ToLowerInvariant());
            writer.WriteString("text", MessageJson.ExtractVisibleText(message));
            if (message.Kind == MessageKind.Standard)
            {
                // default kind needs no marker
            }
            else
            {
                writer.WriteString("messageKind", message.Kind.ToString().ToLowerInvariant());
            }

            if (message.Description is not null)
            {
                writer.WriteString("description", message.Description);
            }

            if (message.Source is not null)
            {
                writer.WriteString("source", message.Source);
            }

            if (message.SkillName is not null)
            {
                writer.WriteString("skill", message.SkillName);
            }

            if (message.ShellCommand is not null)
            {
                writer.WriteString("shellCommand", message.ShellCommand);
            }

            if (message.Directory is not null)
            {
                writer.WriteString("directory", message.Directory);
            }

            writer.WriteStartArray("blocks");
            WriteContentBlocks(writer, message.Content);
            writer.WriteEndArray();
        }
        else if (row.Compaction is { } compaction)
        {
            writer.WriteString("status", compaction.Status.ToString().ToLowerInvariant());
            writer.WriteString("reason", compaction.Reason.ToString().ToLowerInvariant());
            writer.WriteString("summary", compaction.Summary);
            if (compaction.Error is not null)
            {
                writer.WriteString("error", compaction.Error);
            }

            if (compaction.ErrorType is not null)
            {
                writer.WriteString("errorType", compaction.ErrorType);
            }

            if (compaction.KeepSeq is { } keep)
            {
                writer.WriteNumber("keepSeq", keep);
            }

            if (compaction.ProviderId is not null)
            {
                writer.WriteString("provider", compaction.ProviderId);
            }

            if (compaction.Model is not null)
            {
                writer.WriteString("model", compaction.Model);
            }

            if (compaction.InputId is not null)
            {
                writer.WriteString("inputId", compaction.InputId);
            }
        }

        if (row.Usage is { } usage)
        {
            WriteUsage(writer, usage);
        }

        if (row.ModelKey is not null)
        {
            writer.WriteString("modelKey", row.ModelKey);
        }

        writer.WriteNumber("injectedTokens", row.InjectedTokens);
        writer.WriteEndObject();
    }

    private static void WriteContentBlocks(Utf8JsonWriter writer, IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            writer.WriteStartObject();
            switch (block)
            {
                case TextBlock text when TextAttachment.TryExtract(text.Text, out var name, out var content):
                    writer.WriteString("type", "file");
                    writer.WriteString("name", name);
                    writer.WriteString("text", content);
                    break;
                case TextBlock text:
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    break;
                case ThinkingBlock thinking:
                    writer.WriteString("type", "thinking");
                    writer.WriteString("text", thinking.Text);
                    break;
                case ImageBlock image:
                    writer.WriteString("type", "image");
                    writer.WriteString("mediaType", image.MediaType);
                    if (image.Name is not null)
                    {
                        writer.WriteString("name", image.Name);
                    }

                    writer.WriteString("data", image.Data);
                    break;
                case FileBlock file:
                    writer.WriteString("type", "file");
                    writer.WriteString("mediaType", file.MediaType);
                    if (file.Name is not null)
                    {
                        writer.WriteString("name", file.Name);
                    }

                    writer.WriteString("data", file.Data);
                    break;
                case ToolCallBlock call:
                    writer.WriteString("type", "tool_call");
                    writer.WriteString("id", call.Id);
                    writer.WriteString("name", call.Name);
                    writer.WriteString("arguments", call.ArgumentsJson);
                    break;
                case ToolResultBlock result:
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("callId", result.CallId);
                    writer.WriteBoolean("isError", result.IsError);
                    writer.WriteString("text", result.Content);
                    break;
                case ArtifactRefBlock artifact:
                    writer.WriteString("type", "artifact");
                    writer.WriteString("artifactId", artifact.ArtifactId);
                    writer.WriteString("description", artifact.Description);
                    writer.WriteNumber("size", artifact.SizeBytes);
                    break;
                default:
                    writer.WriteString("type", "unknown");
                    break;
            }

            writer.WriteEndObject();
        }
    }

    // ---------------------------------------------------------------- prompt / inbox (#18, #20, #41)

    private async Task<RemoteHttpResponse> PromptAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (viewModel.RemoteClosing)
        {
            return RemoteJson.ServiceUnavailable("The application is closing.");
        }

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
            return RemoteJson.Conflict(sessionId, $"Sub-agent sessions cannot receive prompts directly: {sessionId}");
        }

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string text;
        string? commandName;
        string? skillName;
        string deliveryText;
        string? inputId;
        List<string> mediaIds;
        using (document)
        {
            var root = document!.RootElement;
            text = ReadString(root, "text") ?? string.Empty;
            commandName = ReadString(root, "command");
            skillName = ReadString(root, "skill");
            deliveryText = ReadString(root, "delivery") ?? "queue";
            inputId = ReadString(root, "id") ?? ReadString(root, "inputId");
            if (inputId is not null && (string.IsNullOrWhiteSpace(inputId) || inputId.Length > 256))
            {
                return RemoteJson.Invalid("'id' must be a non-empty string of at most 256 characters.");
            }

            mediaIds = [];
            var attachmentsElement = default(JsonElement);
            var hasAttachments = root.TryGetProperty("media", out attachmentsElement) || root.TryGetProperty("attachments", out attachmentsElement);
            if (hasAttachments && attachmentsElement.ValueKind is not JsonValueKind.Null)
            {
                if (attachmentsElement.ValueKind != JsonValueKind.Array)
                {
                    return RemoteJson.Invalid("'media' must be an array of media ids.");
                }

                foreach (var entry in attachmentsElement.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                    {
                        mediaIds.Add(entry.GetString()!.Trim());
                    }
                    else if (entry.ValueKind == JsonValueKind.Object
                             && (ReadString(entry, "mediaId") ?? ReadString(entry, "id")) is { Length: > 0 } nested)
                    {
                        mediaIds.Add(nested.Trim());
                    }
                    else
                    {
                        return RemoteJson.Invalid("'media' entries must be media id strings or objects with 'mediaId'.");
                    }
                }
            }

            if (commandName is not null && skillName is not null)
            {
                return RemoteJson.Invalid("Use either 'command' or 'skill', not both.");
            }

            if (!string.IsNullOrWhiteSpace(commandName) || !string.IsNullOrWhiteSpace(skillName))
            {
                var name = (commandName ?? skillName)!.Trim().TrimStart('/');
                if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                {
                    return RemoteJson.Invalid("'command'/'skill' must be a single slash name.");
                }

                text = "/" + name + (text.Trim().Length > 0 ? " " + text.Trim() : string.Empty);
            }
        }

        if (deliveryText is not ("steer" or "queue"))
        {
            return RemoteJson.Invalid("'delivery' must be 'steer' or 'queue'.");
        }

        IReadOnlyList<ContentBlock> attachments;
        try
        {
            attachments = await media.ResolveAttachmentsAsync(mediaIds, request.CancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return RemoteJson.Invalid(exception.Message);
        }

        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
        {
            return RemoteJson.Invalid("A prompt needs non-empty 'text' or at least one media attachment.");
        }

        var item = new SessionInboxItem(
            Guid.NewGuid().ToString("n"),
            sessionId,
            SessionInboxKind.User,
            deliveryText == "steer" ? SessionInboxDelivery.Steer : SessionInboxDelivery.Queue,
            text.Trim(),
            attachments,
            InputId: inputId,
            EnqueuedAt: DateTimeOffset.UtcNow);
        var stored = await store.EnqueueAsync(item, request.CancellationToken).ConfigureAwait(false);
        var accepted = false;
        if (stored.Created)
        {
            accepted = await viewModel.RemoteAcceptInboxItemAsync(info, stored.Item, request.CancellationToken).ConfigureAwait(false);
            viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
            {
                writer.WriteString("itemID", stored.Item.Id);
                writer.WriteString("state", accepted ? "accepted" : "queued");
            });
        }

        return RemoteJson.Data(200, writer =>
        {
            WriteInboxItem(writer, stored.Item, accepted ? "accepted" : stored.Created ? "queued" : "duplicate");
        });
    }

    private static void WriteInboxItem(Utf8JsonWriter writer, SessionInboxItem item, string status)
    {
        writer.WriteStartObject();
        writer.WriteString("id", item.Id);
        writer.WriteString("sessionID", item.SessionId);
        writer.WriteStartObject("time");
        writer.WriteNumber("created", Ms(item.EnqueuedAt));
        writer.WriteEndObject();
        writer.WriteString("type", item.Kind == SessionInboxKind.Synthetic ? "synthetic" : "user");
        writer.WriteString("delivery", item.Delivery == SessionInboxDelivery.Steer ? "steer" : "queue");
        writer.WriteString("status", status);
        writer.WriteStartObject("payload");
        writer.WriteString("text", item.Text);
        if (item.Attachments is { Count: > 0 })
        {
            writer.WriteStartArray("blocks");
            WriteContentBlocks(writer, item.Attachments);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        if (item.InputId is not null)
        {
            writer.WriteString("inputId", item.InputId);
        }

        if (item.Receipt)
        {
            writer.WriteBoolean("receipt", true);
        }

        if (item.SyntheticSource is not null)
        {
            writer.WriteString("source", item.SyntheticSource);
        }

        if (item.SyntheticDescription is not null)
        {
            writer.WriteString("description", item.SyntheticDescription);
        }

        if (item.FromSessionId is not null)
        {
            writer.WriteString("fromSessionID", item.FromSessionId);
        }

        writer.WriteEndObject();
    }

    private async Task<RemoteHttpResponse> ListInboxAsync(RemoteApiRequest request, string sessionId)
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

        var rows = await store.ListInboxAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.List(200, writer =>
        {
            foreach (var item in rows)
            {
                WriteInboxItem(writer, item, "pending");
            }
        });
    }

    private async Task<RemoteHttpResponse> CancelInboxItemAsync(RemoteApiRequest request, string sessionId, string itemId)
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

        var cancelled = await store.CancelAsync(sessionId, itemId, request.CancellationToken).ConfigureAwait(false);
        if (!cancelled)
        {
            return RemoteJson.NotFound($"Inbox item not found: {itemId}");
        }

        await viewModel.RemoteCancelInboxItemAsync(sessionId, itemId).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
        {
            writer.WriteString("itemID", itemId);
            writer.WriteString("state", "cancelled");
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", itemId);
            writer.WriteBoolean("cancelled", true);
        });
    }

    private async Task<RemoteHttpResponse> ChangeInboxDeliveryAsync(RemoteApiRequest request, string sessionId, string itemId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string deliveryText;
        using (document)
        {
            deliveryText = ReadString(document!.RootElement, "delivery") ?? string.Empty;
        }

        if (deliveryText is not ("steer" or "queue"))
        {
            return RemoteJson.Invalid("'delivery' must be 'steer' or 'queue'.");
        }

        var delivery = deliveryText == "steer" ? SessionInboxDelivery.Steer : SessionInboxDelivery.Queue;
        var changed = await store.ChangeDeliveryAsync(sessionId, itemId, delivery, request.CancellationToken).ConfigureAwait(false);
        if (!changed)
        {
            return RemoteJson.NotFound($"Inbox item not found: {itemId}");
        }

        await viewModel.RemoteChangeInboxDeliveryAsync(sessionId, itemId, delivery).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
        {
            writer.WriteString("itemID", itemId);
            writer.WriteString("delivery", deliveryText);
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", itemId);
            writer.WriteString("delivery", deliveryText);
            writer.WriteBoolean("updated", true);
        });
    }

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

    // ---------------------------------------------------------------- context / diff / generate (#31)

    private async Task<RemoteHttpResponse> ContextAsync(RemoteApiRequest request, string sessionId)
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

        var usage = await store.GetTokenUsageAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        var metrics = await viewModel.RemoteComposition.TurnMetrics.ListAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        var compactions = await store.GetCompactionsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        var tail = await store.ReadTailAsync(sessionId, long.MaxValue, 20, request.CancellationToken).ConfigureAwait(false);
        TokenUsage? lastMeasured = null;
        foreach (var message in tail.Messages)
        {
            if (message.Usage is { } messageUsage)
            {
                lastMeasured = messageUsage;
            }
        }

        var lastMetric = metrics.Count > 0 ? metrics[^1] : null;
        var model = info.Model?.Model ?? lastMetric?.Model;
        var provider = info.Model?.ProviderId ?? lastMetric?.Provider;
        ModelMetadata metadata = ModelMetadata.Unknown;
        if (!string.IsNullOrWhiteSpace(model))
        {
            try
            {
                metadata = viewModel.RemoteComposition.Providers.Catalog.MetadataFor(model, provider);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                AppLogs.Session.ZLogWarning($"context metadata lookup failed for model '{model}': {exception.Message}");
            }
        }

        var contextTokens = lastMeasured is { } measured ? measured.InputTokens + measured.CacheReadTokens : 0;
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("sessionID", sessionId);
            if (model is not null)
            {
                writer.WriteString("model", model);
            }

            if (provider is not null)
            {
                writer.WriteString("provider", provider);
            }

            WriteUsage(writer, usage, "tokens");
            writer.WriteStartObject("context");
            writer.WriteNumber("tokens", contextTokens);
            if (metadata.ContextWindow is { } window)
            {
                writer.WriteNumber("window", window);
            }
            else
            {
                writer.WriteNull("window");
            }

            if (metadata.MaxOutputTokens is { } maxOutput)
            {
                writer.WriteNumber("maxOutputTokens", maxOutput);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("turns");
            writer.WriteNumber("total", metrics.Count);
            if (lastMetric is not null)
            {
                writer.WriteString("lastStatus", lastMetric.Status.ToString().ToLowerInvariant());
                writer.WriteNumber("lastStartedAt", Ms(lastMetric.StartedAt));
                writer.WriteNumber("lastEndedAt", Ms(lastMetric.EndedAt));
                if (lastMetric.Error is not null)
                {
                    writer.WriteString("lastError", lastMetric.Error);
                }
            }

            writer.WriteEndObject();
            writer.WriteStartObject("compactions");
            writer.WriteNumber("total", compactions.Count);
            var latest = compactions.LastOrDefault(static row => row.Status == CompactionStatus.Completed);
            if (latest is not null)
            {
                writer.WriteNumber("latestSeq", latest.Seq);
                writer.WriteNumber("latestAt", Ms(latest.At));
            }

            writer.WriteEndObject();
        });
    }

    private async Task<RemoteHttpResponse> DiffAsync(RemoteApiRequest request, string sessionId)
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

        var checkpoints = await viewModel.RemoteComposition.TurnCheckpoints.ListAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (checkpoints.Count == 0)
        {
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteStartArray("turns");
                writer.WriteEndArray();
                writer.WriteStartArray("files");
                writer.WriteEndArray();
                writer.WriteString("patch", string.Empty);
            });
        }

        var minTurn = checkpoints.Min(static row => row.Turn);
        var maxTurn = checkpoints.Max(static row => row.Turn);
        var fromTurn = request.QueryInt("fromTurn", minTurn, minTurn, maxTurn);
        var toTurn = request.QueryInt("toTurn", maxTurn, Math.Min(fromTurn, maxTurn), maxTurn);
        if (toTurn < fromTurn)
        {
            return RemoteJson.Invalid("'toTurn' must not be less than 'fromTurn'.");
        }

        var selected = checkpoints.Where(row => row.Turn >= fromTurn && row.Turn <= toTurn).OrderBy(static row => row.Turn).ToList();
        if (selected.Count == 0)
        {
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteStartArray("turns");
                writer.WriteEndArray();
                writer.WriteStartArray("files");
                writer.WriteEndArray();
                writer.WriteString("patch", string.Empty);
            });
        }

        var directory = selected[0].WorktreePath;
        var root = await viewModel.RemoteComposition.Git.GetRepositoryRootAsync(directory, request.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return RemoteJson.Invalid("The session's worktree is not inside a git repository.");
        }

        var fromTree = selected[0].TreeBefore;
        var toTree = selected[^1].TreeAfter;
        if (string.IsNullOrWhiteSpace(toTree))
        {
            var next = checkpoints.Where(row => row.Turn > selected[^1].Turn && !string.IsNullOrWhiteSpace(row.TreeBefore))
                .OrderBy(static row => row.Turn)
                .FirstOrDefault();
            toTree = next?.TreeBefore;
        }

        if (string.IsNullOrWhiteSpace(toTree))
        {
            toTree = await viewModel.RemoteComposition.Git.SnapshotTreeAsync(
                selected[^1].WorktreePath,
                GitSnapshotPolicy.ForDirectory(selected[^1].WorktreePath),
                request.CancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<string> files = [];
        var patch = string.Empty;
        if (!string.Equals(fromTree, toTree, StringComparison.Ordinal))
        {
            files = await viewModel.RemoteComposition.Git.GetTreeDiffPathsAsync(root, fromTree, toTree, request.CancellationToken)
                .ConfigureAwait(false);
            patch = await viewModel.RemoteComposition.Git.GetTreeDiffTextAsync(root, fromTree, toTree, request.CancellationToken)
                .ConfigureAwait(false);
        }

        return RemoteJson.Data(200, writer =>
        {
            writer.WriteNumber("fromTurn", fromTurn);
            writer.WriteNumber("toTurn", toTurn);
            writer.WriteStartArray("turns");
            foreach (var checkpoint in selected)
            {
                writer.WriteStartObject();
                writer.WriteNumber("turn", checkpoint.Turn);
                writer.WriteString("worktreePath", checkpoint.WorktreePath);
                writer.WriteNumber("startedAt", Ms(checkpoint.StartedAt));
                if (checkpoint.EndedAt is { } ended)
                {
                    writer.WriteNumber("endedAt", Ms(ended));
                }

                writer.WriteString("treeBefore", checkpoint.TreeBefore);
                if (checkpoint.TreeAfter is not null)
                {
                    writer.WriteString("treeAfter", checkpoint.TreeAfter);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("files");
            foreach (var file in files)
            {
                writer.WriteStringValue(file);
            }

            writer.WriteEndArray();
            writer.WriteString("patch", patch);
        });
    }

    private async Task<RemoteHttpResponse> GenerateAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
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

        string prompt;
        string system;
        string? requestedModel;
        string? requestedProvider;
        ThinkingEffort thinking;
        using (document)
        {
            var root = document!.RootElement;
            prompt = ReadString(root, "prompt") ?? string.Empty;
            system = ReadString(root, "system") ?? ReadString(root, "systemPrompt") ?? string.Empty;
            requestedModel = ReadString(root, "model");
            requestedProvider = ReadString(root, "provider");
            thinking = ReadThinking(root);
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return RemoteJson.Invalid("'prompt' is required.");
        }

        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var catalog = viewModel.RemoteComposition.Providers.Catalog;
        var provider = catalog.Find(requestedProvider ?? info.Model?.ProviderId);
        if (provider is null)
        {
            return RemoteJson.Invalid(requestedProvider is null ? "No provider is configured." : $"Unknown provider '{requestedProvider}'.");
        }

        var modelId = requestedModel ?? info.Model?.Model;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            modelId = provider.DefaultModel;
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return RemoteJson.Invalid("'model' is required (the provider has no default model).");
        }

        var settings = new ModelSettings(modelId.Trim(), thinking, ProviderId: provider.Id);
        try
        {
            var chat = viewModel.RemoteComposition.Providers.CreateProvider(settings);
            var chatRequest = new ChatRequest(system, [], [ChatMessage.User(prompt)], settings) { SessionId = sessionId };
            var builder = new StringBuilder();
            string? completedText = null;
            TokenUsage usage = TokenUsage.Empty;
            await foreach (var chunk in chat.StreamAsync(chatRequest, request.CancellationToken).ConfigureAwait(false))
            {
                switch (chunk)
                {
                    case TextDelta delta:
                        builder.Append(delta.Text);
                        break;
                    case MessageCompleted completed:
                        completedText = MessageJson.ExtractVisibleText(completed.Message);
                        usage = completed.Usage;
                        break;
                }
            }

            var text = completedText ?? builder.ToString();
            return RemoteJson.Data(200, writer =>
            {
                writer.WriteString("text", text);
                writer.WriteString("model", settings.Model);
                if (settings.ProviderId is not null)
                {
                    writer.WriteString("provider", settings.ProviderId);
                }

                WriteUsage(writer, usage);
            });
        }
        catch (ProviderException exception)
        {
            return RemoteJson.ServiceUnavailable(exception.Message);
        }
    }

    // ---------------------------------------------------------------- switch model / agent (#24)

    private async Task<RemoteHttpResponse> SwitchModelAsync(RemoteApiRequest request, string sessionId)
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

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        ModelSettings model;
        using (document)
        {
            var root = document!.RootElement;
            if (!root.TryGetProperty("model", out var modelElement) || !TryReadModel(modelElement, out model, out var modelError))
            {
                return RemoteJson.Invalid(root.TryGetProperty("model", out _) ? "Invalid model." : "'model' is required.");
            }

            _ = modelError;
        }

        if (!string.IsNullOrWhiteSpace(model.ProviderId) && viewModel.RemoteComposition.Providers.Catalog.Find(model.ProviderId) is null)
        {
            return RemoteJson.Invalid($"Unknown provider '{model.ProviderId}'.");
        }

        var changed = await viewModel.RemoteComposition.Catalog.SetModelAsync(sessionId, model, request.CancellationToken).ConfigureAwait(false);
        if (!changed && await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        await viewModel.RemoteApplySelectionAsync(sessionId, model, null).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("session.updated", sessionId, writer => writer.WriteString("model", model.Model));
        return await SessionResultResponseAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteHttpResponse> SwitchAgentAsync(RemoteApiRequest request, string sessionId)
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

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string? requested;
        using (document)
        {
            var root = document!.RootElement;
            if (!root.TryGetProperty("agent", out var agentElement) && !root.TryGetProperty("agentKind", out agentElement))
            {
                return RemoteJson.Invalid("'agent' is required.");
            }

            if (agentElement.ValueKind == JsonValueKind.Null)
            {
                requested = null;
            }
            else if (agentElement.ValueKind == JsonValueKind.String)
            {
                requested = agentElement.GetString();
            }
            else
            {
                return RemoteJson.Invalid("'agent' must be a string or null.");
            }
        }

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

    // ---------------------------------------------------------------- search / projects / models / agents (#32/#23/#24)

    private async Task<RemoteHttpResponse> SearchAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var query = request.QueryValue("q") ?? request.QueryValue("query");
        if (string.IsNullOrWhiteSpace(query))
        {
            return RemoteJson.Invalid("'q' is required for session search.");
        }

        var limit = request.QueryInt("limit", 20, 1, 100);
        var offset = request.QueryInt("offset", 0, 0, 100_000);
        bool? subagents = null;
        if (bool.TryParse(request.QueryValue("subagents"), out var parsedSubagents))
        {
            subagents = parsedSubagents;
        }

        SessionSearchResult result;
        try
        {
            result = await store.SearchSessionsAsync(
                new SessionSearchQuery(
                    query.Trim(),
                    request.QueryValue("sessionId"),
                    request.QueryValue("projectId"),
                    request.QueryValue("directory"),
                    subagents,
                    limit,
                    offset),
                request.CancellationToken).ConfigureAwait(false);
        }
        catch (SessionSearchUnavailableException exception)
        {
            return RemoteJson.ServiceUnavailable(exception.Message);
        }

        var live = await viewModel.RemoteAllLiveStatesAsync().ConfigureAwait(false);
        var hits = new List<(SessionSummary? Summary, IReadOnlyList<SessionSearchMatch> Matches)>();
        foreach (var hit in result.Results ?? [])
        {
            var summary = await BuildSessionSummaryAsync(hit.Session, live.GetValueOrDefault(hit.Session.Id), request.CancellationToken).ConfigureAwait(false);
            hits.Add((summary, hit.Matches));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("data");
            foreach (var (summary, matches) in hits)
            {
                writer.WriteStartObject();
                if (summary is not null)
                {
                    writer.WritePropertyName("session");
                    WriteSessionSummary(writer, summary);
                }

                writer.WriteStartArray("matches");
                foreach (var match in matches)
                {
                    writer.WriteStartObject();
                    if (match.MessageId is not null)
                    {
                        writer.WriteString("messageId", match.MessageId);
                    }

                    writer.WriteString("type", match.Type);
                    writer.WriteNumber("at", Ms(match.At));
                    writer.WriteString("text", match.Text);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (result.Next is { } next)
            {
                writer.WriteNumber("next", next);
            }

            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(200, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private async Task<RemoteHttpResponse> ProjectsAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var projects = await viewModel.RemoteComposition.Projects.ListAsync(request.CancellationToken).ConfigureAwait(false);
        var sessionRows = await store.QueryAsync(new SessionQuery(), request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.List(200, writer =>
        {
            foreach (var project in projects)
            {
                writer.WriteStartObject();
                writer.WriteString("id", project.Id);
                writer.WriteString("name", project.Name);
                writer.WriteString("rootPath", project.RootPath);
                writer.WriteString("kind", project.Kind.ToString().ToLowerInvariant());
                writer.WriteNumber("sortOrder", project.SortOrder);
                writer.WriteNumber("addedAt", Ms(project.AddedAt));
                writer.WriteBoolean("exists", Directory.Exists(project.RootPath));
                writer.WriteStartArray("workspaces");
                var grouped = sessionRows
                    .Where(row => string.Equals(row.ProjectId, project.Id, StringComparison.Ordinal))
                    .GroupBy(row => row.WorkingDirectory ?? row.WorktreePath ?? row.WorkspacePath, StringComparer.OrdinalIgnoreCase);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var rootWritten = false;
                foreach (var group in grouped)
                {
                    writer.WriteStartObject();
                    writer.WriteString("directory", group.Key);
                    writer.WriteBoolean("exists", Directory.Exists(group.Key));
                    writer.WriteNumber("sessionCount", group.Count());
                    writer.WriteNumber("activeCount", group.Count(static row => row.Status == SessionStatus.Active));
                    var branches = group.Where(static row => !string.IsNullOrWhiteSpace(row.Branch))
                        .Select(static row => row.Branch!)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    writer.WriteStartArray("branches");
                    foreach (var branch in branches)
                    {
                        writer.WriteStringValue(branch);
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    if (string.Equals(group.Key, project.RootPath, comparison))
                    {
                        rootWritten = true;
                    }
                }

                if (!rootWritten)
                {
                    writer.WriteStartObject();
                    writer.WriteString("directory", project.RootPath);
                    writer.WriteBoolean("exists", Directory.Exists(project.RootPath));
                    writer.WriteNumber("sessionCount", 0);
                    writer.WriteNumber("activeCount", 0);
                    writer.WriteStartArray("branches");
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        });
    }

    private RemoteHttpResponse Models(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var catalog = viewModel.RemoteComposition.Providers.Catalog;
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteStartArray("providers");
            foreach (var provider in catalog.Providers)
            {
                writer.WriteStartObject();
                writer.WriteString("id", provider.Id);
                writer.WriteString("name", provider.DisplayName);
                writer.WriteString("defaultModel", provider.DefaultModel);
                writer.WriteBoolean("isDefault", ReferenceEquals(provider, catalog.Default));
                writer.WriteStartArray("models");
                foreach (var model in provider.Models)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", model);
                    try
                    {
                        var metadata = provider.MetadataFor(model);
                        if (metadata.ContextWindow is { } window)
                        {
                            writer.WriteNumber("contextWindow", window);
                        }

                        if (metadata.MaxOutputTokens is { } maxOutput)
                        {
                            writer.WriteNumber("maxOutputTokens", maxOutput);
                        }
                    }
                    catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
                    {
                        AppLogs.Session.ZLogWarning($"model metadata failed for '{provider.Id}/{model}': {exception.Message}");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    private async Task<RemoteHttpResponse> AgentsAsync(RemoteApiRequest request)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var workspace = request.QueryValue("workspace") ?? request.QueryValue("directory");
        var agents = await viewModel.RemoteAgentsAsync(workspace).ConfigureAwait(false);
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteStartArray("agents");
            foreach (var agent in agents)
            {
                writer.WriteStartObject();
                writer.WriteString("name", agent.Name);
                writer.WriteString("description", agent.Description);
                writer.WriteStartObject("model");
                if (agent.Model.ProviderId is not null)
                {
                    writer.WriteString("provider", agent.Model.ProviderId);
                }

                writer.WriteString("id", agent.Model.Model);
                writer.WriteNumber("thinking", (int)agent.Model.Thinking);
                writer.WriteEndObject();
                var unavailable = AgentCatalogue.UnavailableReason(agent);
                if (unavailable is not null)
                {
                    writer.WriteString("unavailableReason", unavailable);
                }

                writer.WriteBoolean("isMain", string.Equals(agent.Name, AgentIds.Main, StringComparison.OrdinalIgnoreCase));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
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
