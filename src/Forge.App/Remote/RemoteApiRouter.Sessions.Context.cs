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

        var usage = await store.GetTokenUsageAsync(sessionId, long.MaxValue, request.CancellationToken).ConfigureAwait(false);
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

}
