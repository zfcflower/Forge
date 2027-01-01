using System.Text;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

namespace Forge.App.Backend;

/// <summary>
/// ACP providers in the turn runtime: one pooled <see cref="AcpHost"/> per provider id, one lightweight
/// <see cref="AcpSessionHandle"/> per root session and one per sub-agent session, so several sessions and their
/// children share one agent process without sharing conversation state.
/// </summary>
internal sealed partial class ForgeBackendService
{
    private readonly Lock _acpGate = new();
    private readonly AcpHostPool _acpHosts = new();
    private readonly Dictionary<string, AcpSessionHandle> _acpRootHandles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpSessionHandle> _acpSubAgentHandles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _acpSubAgentOwners = new(StringComparer.Ordinal);

    private IChatProvider ResolveHostProvider(
        ModelSettings settings,
        string hostKey,
        string rootSessionId,
        string workspaceDir)
    {
        var model = ResolveProviderModel(settings, hostKey);
        if (model.Acp is { } acp)
        {
            var handle = EnsureAcpRootHandle(model, acp, rootSessionId, workspaceDir);
            return new AcpProvider(model.ProviderId, handle);
        }

        return ForgeProviderConfigReader.CreateProvider(model, _httpClient);
    }

    private IChatProvider ResolveInstanceProvider(
        AgentInstance instance,
        ModelSettings settings,
        string hostKey,
        string rootSessionId,
        string workspaceDir)
    {
        var model = ResolveProviderModel(settings, hostKey);
        if (model.Acp is { } acp)
        {
            var handle = instance.Depth == 0
                ? EnsureAcpRootHandle(model, acp, rootSessionId, workspaceDir)
                : EnsureAcpSubAgentHandle(
                    model,
                    acp,
                    rootSessionId,
                    instance.SessionId,
                    string.IsNullOrWhiteSpace(instance.WorkingDirectory) ? workspaceDir : instance.WorkingDirectory);
            return new AcpProvider(model.ProviderId, handle);
        }

        return ForgeProviderConfigReader.CreateProvider(model, _httpClient);
    }

    private ForgeConfiguredModel ResolveProviderModel(ModelSettings settings, string hostKey)
    {
        if (_hostModels.TryGetValue(hostKey, out var latest)
            && (string.IsNullOrWhiteSpace(settings.ProviderId)
                || string.Equals(latest.ProviderId, settings.ProviderId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(settings.Model)
                || string.Equals(latest.ModelId, settings.Model, StringComparison.OrdinalIgnoreCase)))
        {
            return latest;
        }

        var load = ForgeProviderConfigReader.Load(_paths.SettingsPath, _paths.UserDataDirectory);
        for (var i = 0; i < load.Models.Count; i++)
        {
            var candidate = load.Models[i];
            if (!candidate.IsConfigured
                || !string.Equals(candidate.ModelId, settings.Model, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(settings.ProviderId)
                && !string.Equals(candidate.ProviderId, settings.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return candidate;
        }

        if (_hostModels.TryGetValue(hostKey, out latest))
        {
            return latest;
        }

        throw new InvalidOperationException(
            $"No configured provider matches model '{settings.Model}' (provider '{settings.ProviderId}').");
    }

    private AcpHost GetAcpHost(ForgeConfiguredModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return _acpHosts.GetOrCreate(BuildAcpHostOptions(model.ProviderId, model.Acp
            ?? throw new InvalidOperationException($"Provider '{model.ProviderId}' is not an ACP provider.")));
    }

    private AcpSessionHandle EnsureAcpRootHandle(
        ForgeConfiguredModel model,
        ForgeAcpRuntimeConfig acp,
        string rootSessionId,
        string workspaceDir)
    {
        var hostOptions = BuildAcpHostOptions(model.ProviderId, acp);
        var key = model.ProviderId + "\0" + rootSessionId;
        AcpSessionHandle? stale = null;
        AcpSessionHandle selected;
        lock (_acpGate)
        {
            var host = _acpHosts.GetOrCreate(hostOptions);
            if (_acpRootHandles.TryGetValue(key, out var existing)
                && !existing.IsDisposed
                && ReferenceEquals(existing.Host, host)
                && WorkspacePath.SamePath(existing.WorkingDirectory, workspaceDir))
            {
                return existing;
            }

            stale = existing;
            selected = _acpHosts.OpenSession(
                hostOptions,
                new AcpSessionHandleOptions
                {
                    SessionId = rootSessionId,
                    WorkingDirectory = workspaceDir,
                },
                _sessions,
                transcriptSummary: ct => BuildAcpTranscriptSummaryAsync(rootSessionId, ct));
            AttachAcpHandleEvents(selected, model.ProviderId);
            _acpRootHandles[key] = selected;
        }

        stale?.Shutdown();
        return selected;
    }

    private AcpSessionHandle EnsureAcpSubAgentHandle(
        ForgeConfiguredModel model,
        ForgeAcpRuntimeConfig acp,
        string rootSessionId,
        string childSessionId,
        string workingDirectory)
    {
        var hostOptions = BuildAcpHostOptions(model.ProviderId, acp);
        var key = model.ProviderId + "\0" + childSessionId;
        AcpSessionHandle? stale = null;
        AcpSessionHandle selected;
        lock (_acpGate)
        {
            var host = _acpHosts.GetOrCreate(hostOptions);
            if (_acpSubAgentHandles.TryGetValue(key, out var existing)
                && !existing.IsDisposed
                && ReferenceEquals(existing.Host, host)
                && WorkspacePath.SamePath(existing.WorkingDirectory, workingDirectory))
            {
                _acpSubAgentOwners[key] = rootSessionId;
                return existing;
            }

            stale = existing;
            selected = _acpHosts.OpenSession(
                hostOptions,
                new AcpSessionHandleOptions
                {
                    SessionId = childSessionId,
                    WorkingDirectory = workingDirectory,
                },
                store: null,
                transcriptSummary: null);
            AttachAcpHandleEvents(selected, model.ProviderId);
            _acpSubAgentHandles[key] = selected;
            _acpSubAgentOwners[key] = rootSessionId;
        }

        stale?.Shutdown();
        return selected;
    }

    private void AttachAcpHandleEvents(AcpSessionHandle handle, string providerId)
    {
        handle.ConfigChanged += updated =>
        {
            try
            {
                var models = AcpSessionConfig.Find(updated, "model")?.Values
                    .Select(static value => value.Value)
                    .ToList() ?? [];
                ForgeProviderProbe.WriteCachedAcpSurface(_paths.UserDataDirectory, providerId, models, updated);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("acp", $"{providerId}: the reported configuration could not be cached: {exception.Message}", exception);
            }
        };
    }

    private AcpHostOptions BuildAcpHostOptions(string providerId, ForgeAcpRuntimeConfig acp)
    {
        var neutralDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new AcpHostOptions
        {
            ProviderId = providerId,
            Command = acp.Command,
            Arguments = acp.Arguments,
            Environment = acp.Environment,
            DataDirectory = acp.DataDirectory,
            AgentId = acp.AgentId,
            AgentVersion = acp.AgentVersion,
            ClientVersion = ForgeSettingsStore.CurrentAppVersion(),
            HostWorkingDirectory = string.IsNullOrWhiteSpace(neutralDirectory)
                ? _paths.UserDataDirectory
                : neutralDirectory,
        };
    }

    private void ReleaseAcpHandlesForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var suffix = "\0" + sessionId;
        List<AcpSessionHandle>? stale = null;
        lock (_acpGate)
        {
            CollectMatching(_acpRootHandles, suffix, ref stale);
            CollectMatchingSubAgents(sessionId, suffix, ref stale);
        }

        if (stale is null)
        {
            return;
        }

        foreach (var handle in stale)
        {
            handle.Shutdown();
        }
    }

    private static void CollectMatching(
        Dictionary<string, AcpSessionHandle> handles,
        string suffix,
        ref List<AcpSessionHandle>? collected)
    {
        List<string>? remove = null;
        foreach (var pair in handles)
        {
            if (pair.Key.EndsWith(suffix, StringComparison.Ordinal))
            {
                (remove ??= []).Add(pair.Key);
                (collected ??= []).Add(pair.Value);
            }
        }

        if (remove is null)
        {
            return;
        }

        foreach (var key in remove)
        {
            handles.Remove(key);
        }
    }

    /// <summary>
    /// Releases the ACP handle of one sub-agent session the scheduler evicted or that can no longer be reused; handles of
    /// reusable idle children stay alive so a later continuation keeps its ACP session context.
    /// </summary>
    private void ReleaseAcpSubAgentHandle(string childSessionId)
    {
        if (string.IsNullOrEmpty(childSessionId))
        {
            return;
        }

        var suffix = "\0" + childSessionId;
        List<AcpSessionHandle>? stale = null;
        lock (_acpGate)
        {
            List<string>? remove = null;
            foreach (var pair in _acpSubAgentHandles)
            {
                if (pair.Key.EndsWith(suffix, StringComparison.Ordinal))
                {
                    (remove ??= []).Add(pair.Key);
                    (stale ??= []).Add(pair.Value);
                }
            }

            if (remove is not null)
            {
                foreach (var key in remove)
                {
                    _acpSubAgentHandles.Remove(key);
                    _acpSubAgentOwners.Remove(key);
                }
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var handle in stale)
        {
            handle.Shutdown();
        }
    }

    private void CollectMatchingSubAgents(
        string sessionId,
        string suffix,
        ref List<AcpSessionHandle>? collected)
    {
        List<string>? remove = null;
        foreach (var pair in _acpSubAgentHandles)
        {
            if (pair.Key.EndsWith(suffix, StringComparison.Ordinal)
                || (_acpSubAgentOwners.TryGetValue(pair.Key, out var owner)
                    && string.Equals(owner, sessionId, StringComparison.Ordinal)))
            {
                (remove ??= []).Add(pair.Key);
                (collected ??= []).Add(pair.Value);
            }
        }

        if (remove is null)
        {
            return;
        }

        foreach (var key in remove)
        {
            _acpSubAgentHandles.Remove(key);
            _acpSubAgentOwners.Remove(key);
        }
    }

    private const int AcpSummaryMessages = 24;
    private const int AcpSummaryChars = 4000;
    private const int AcpSummaryTailPageSize = 64;
    private const int AcpSummaryTailPages = 4;
    private const string AcpSummaryHeader =
        "Earlier in this Forge session (bounded summary of the transcript before this message; the rest is in Forge's own transcript):";

    /// <summary>
    /// Builds the bounded transcript summary handed to a fresh ACP continuation: only the newest completed text, folded
    /// with the latest completed compaction summary, never the whole history.
    /// </summary>
    private async Task<string?> BuildAcpTranscriptSummaryAsync(string sessionId, CancellationToken ct)
    {
        var compaction = await _sessions.GetLatestCompletedCompactionAsync(sessionId, ct).ConfigureAwait(false);
        var checkpoint = compaction is { Summary.Length: > 0 } ? compaction.Summary : null;
        var fromSeq = checkpoint is not null ? compaction!.Seq + 1 : 1;
        var newestFirst = new List<string>(AcpSummaryMessages);
        long beforeSeq = long.MaxValue;
        for (var pages = 0; pages < AcpSummaryTailPages && beforeSeq > fromSeq && newestFirst.Count < AcpSummaryMessages; pages++)
        {
            var page = await _sessions.ReadTailAsync(sessionId, beforeSeq, AcpSummaryTailPageSize, ct).ConfigureAwait(false);
            if (page.Messages.Count == 0)
            {
                break;
            }

            for (var index = page.Messages.Count - 1; index >= 0; index--)
            {
                var stored = page.Messages[index];
                if (stored.Seq < fromSeq)
                {
                    break;
                }

                var text = new StringBuilder();
                foreach (var block in stored.Message.Content)
                {
                    switch (block)
                    {
                        case TextBlock value when value.Text.Trim().Length > 0:
                            text.Append(value.Text.Trim());
                            break;
                        case ToolResultBlock result when result.Text.Trim().Length > 0:
                            text.Append("[tool] ").Append(result.Text.Trim());
                            break;
                    }
                }

                if (text.Length == 0)
                {
                    continue;
                }

                var role = stored.Message.Role switch
                {
                    MessageRole.User => "user",
                    MessageRole.Assistant => "assistant",
                    MessageRole.Tool => "tool",
                    _ => "note",
                };
                newestFirst.Add(string.Concat(role, ": ", text));
                if (newestFirst.Count == AcpSummaryMessages)
                {
                    break;
                }
            }

            var oldest = page.Messages[0].Seq;
            if (!page.HasMore || oldest <= fromSeq)
            {
                break;
            }

            beforeSeq = oldest;
        }

        var checkpointLine = checkpoint is null ? null : ClipAcpSummary(string.Concat("summary: ", checkpoint));
        if (newestFirst.Count <= 1 && checkpointLine is null)
        {
            return null;
        }

        var builder = new StringBuilder(AcpSummaryHeader);
        var recentBudget = AcpSummaryChars - (checkpointLine is { Length: > 0 } line ? line.Length + 1 : 0);
        for (var index = 1; index < newestFirst.Count; index++)
        {
            var candidate = ClipAcpSummary(newestFirst[index]);
            if (builder.Length + candidate.Length + 1 > recentBudget)
            {
                break;
            }

            builder.Append('\n').Append(candidate);
        }

        if (checkpointLine is not null)
        {
            builder.Append('\n').Append(checkpointLine);
        }

        return builder.Length > AcpSummaryHeader.Length ? builder.ToString() : null;
    }

    private static string ClipAcpSummary(string candidate) =>
        candidate.Length > AcpSummaryChars / 2
            ? string.Concat(candidate.AsSpan(0, AcpSummaryChars / 2), "…")
            : candidate;

    private async Task DisposeAcpAsync()
    {
        List<AcpSessionHandle> handles;
        lock (_acpGate)
        {
            handles = [.. _acpRootHandles.Values, .. _acpSubAgentHandles.Values];
            _acpRootHandles.Clear();
            _acpSubAgentHandles.Clear();
            _acpSubAgentOwners.Clear();
        }

        foreach (var handle in handles)
        {
            try
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("acp", $"the ACP session handle was not released cleanly: {exception.Message}");
            }
        }

        try
        {
            await _acpHosts.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"the ACP host pool was not released cleanly: {exception.Message}");
        }
    }
}
