using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Approval;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Acp;
using Forge.IO;
using Forge.Mcp;
using Forge.RunCodeHost;
using Forge.Workspace;
using Forge.App.Logging;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Verification;
using ZLogger;

namespace Forge.App.Agents;

internal sealed partial class SessionRuntime
{
    /// <summary>
    /// The provider for one model request. An ACP provider is the session's channel wrapped in <see cref="AcpProvider"/>
    /// (forge-acp); every HTTP provider still comes from the composition root's factory.
    /// </summary>
    private IChatProvider ResolveProvider(ModelSettings model)
    {
        var catalog = services.Providers?.Invoke();
        var connected = catalog?.Find(model.ProviderId) ?? catalog?.Default;
        if (connected is { Protocol: ProviderProtocol.Acp } && connected.Definition.Acp is { } acp)
        {
            return AcpProviderFor(connected, acp);
        }

        return services.ProviderFactory(model);
    }

    /// <summary>
    /// Instance-aware provider lookup: root turns (depth 0) use the root conversation's <see cref="AcpSessionHandle"/>, while
    /// spawned sub-agents (depth &gt; 0) get their own lightweight <see cref="AcpSessionHandle"/> on the same shared
    /// <see cref="AcpHost"/> without touching the root conversation's <c>provider_sessions</c> row.
    /// </summary>
    private IChatProvider ResolveInstanceProvider(AgentInstance instance, ModelSettings model)
    {
        var catalog = services.Providers?.Invoke();
        var connected = catalog?.Find(model.ProviderId) ?? catalog?.Default;
        if (connected is { Protocol: ProviderProtocol.Acp } && connected.Definition.Acp is { } acp)
        {
            var handle = instance.Depth == 0
                ? EnsureAcpHandle(connected, acp)
                : EnsureAcpSubAgentHandle(connected, acp, instance.SessionId, instance.WorkingDirectory);
            return new AcpProvider(connected.Id, handle);
        }

        return services.ProviderFactory(model);
    }

    /// <summary>
    /// The ACP provider of this session: a lightweight <see cref="AcpSessionHandle"/> on the shared process-level
    /// <see cref="AcpHost"/> for <paramref name="provider"/>, created lazily on first use and rolled over automatically
    /// if the provider's host retired after a configuration or login change.
    /// </summary>
    private AcpProvider AcpProviderFor(ConnectedProvider provider, AcpProviderConfig acp) =>
        new(provider.Id, EnsureAcpHandle(provider, acp));

    private AcpHostPool ResolveAcpHostPool()
    {
        if (services.AcpHosts is { } shared)
        {
            return shared;
        }

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return ownedAcpHosts ??= new AcpHostPool();
        }
    }

    private AcpHostOptions BuildAcpHostOptions(ConnectedProvider provider, AcpProviderConfig acp)
    {
        var neutralDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new AcpHostOptions
        {
            ProviderId = provider.Id,
            Command = acp.Command,
            Arguments = acp.Arguments,
            Environment = AcpEnvironment.Resolve(acp.Environment, provider.Id, services.AcpSecretResolver),
            DataDirectory = acp.DataDirectory,
            AgentId = acp.AgentId,
            AgentVersion = acp.AgentVersion,
            ClientVersion = services.ClientVersion,
            HostWorkingDirectory = string.IsNullOrWhiteSpace(neutralDir) ? acp.DataDirectory : neutralDir,
        };
    }

    private AcpHost GetAcpHost(ConnectedProvider provider, AcpProviderConfig acp) =>
        ResolveAcpHostPool().GetOrCreate(BuildAcpHostOptions(provider, acp));

    private AcpSessionHandle EnsureAcpHandle(ConnectedProvider provider, AcpProviderConfig acp)
    {
        var pool = ResolveAcpHostPool();
        var hostOptions = BuildAcpHostOptions(provider, acp);
        var host = pool.GetOrCreate(hostOptions);
        AcpSessionHandle? stale = null;
        AcpSessionHandle selected;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (acpHandles.TryGetValue(provider.Id, out var existing)
                && !existing.IsDisposed
                && ReferenceEquals(existing.Host, host))
            {
                return existing;
            }

            stale = existing;
            selected = OpenRootAcpHandle(pool, hostOptions);
            acpHandles[provider.Id] = selected;
        }

        stale?.Shutdown();
        return selected;
    }

    private AcpSessionHandle EnsureAcpSubAgentHandle(
        ConnectedProvider provider,
        AcpProviderConfig acp,
        string childSessionId,
        string? workingDirectory)
    {
        var pool = ResolveAcpHostPool();
        var hostOptions = BuildAcpHostOptions(provider, acp);
        var host = pool.GetOrCreate(hostOptions);
        var key = string.Concat(provider.Id, "\0", childSessionId);
        var directory = string.IsNullOrWhiteSpace(workingDirectory) ? WorkingDirectory : workingDirectory;
        AcpSessionHandle? stale = null;
        AcpSessionHandle selected;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (acpSubAgentHandles.TryGetValue(key, out var existing)
                && !existing.IsDisposed
                && ReferenceEquals(existing.Host, host))
            {
                return existing;
            }

            stale = existing;
            selected = OpenSubAgentAcpHandle(pool, hostOptions, childSessionId, directory);
            acpSubAgentHandles[key] = selected;
        }

        stale?.Shutdown();
        return selected;
    }

    private AcpSessionHandle OpenRootAcpHandle(AcpHostPool pool, AcpHostOptions hostOptions)
    {
        var handle = pool.OpenSession(
            hostOptions,
            new AcpSessionHandleOptions
            {
                SessionId = SessionId,
                WorkingDirectory = WorkingDirectory,
                Branch = Session.Branch,
            },
            services.ProviderSessions ?? services.Store as IProviderSessionStore,
            AcpTranscriptSummaryAsync);
        handle.ConfigChanged += updated => AcpModelSurface.Shared.Observe(hostOptions.ProviderId, updated);
        handle.UsageUpdated += OnAcpUsageUpdated;
        return handle;
    }

    private static AcpSessionHandle OpenSubAgentAcpHandle(
        AcpHostPool pool,
        AcpHostOptions hostOptions,
        string childSessionId,
        string workingDirectory)
    {
        var handle = pool.OpenSession(
            hostOptions,
            new AcpSessionHandleOptions
            {
                SessionId = childSessionId,
                WorkingDirectory = workingDirectory,
            },
            store: null,
            transcriptSummary: null);
        handle.ConfigChanged += updated => AcpModelSurface.Shared.Observe(hostOptions.ProviderId, updated);
        return handle;
    }

    private static async Task DisposeOwnedAcpPoolAsync(AcpHostPool pool)
    {
        try
        {
            await pool.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", $"the fallback ACP host pool was not released cleanly: {exception.Message}");
        }
    }

    private void OnAcpUsageUpdated(Forge.Acp.Segments.AcpUsageUpdate update)
    {
        if (update.UsedTokens is not { } rawUsed)
        {
            return;
        }

        var used = (int)Math.Clamp(rawUsed, 0, int.MaxValue);
        int? size = update.SizeTokens is > 0
            ? (int)Math.Min(int.MaxValue, update.SizeTokens.Value)
            : null;
        AcpContextMeasured?.Invoke(used, size);
    }

    private const int AcpSummaryMessages = 24;
    internal const int AcpSummaryChars = 4000;
    private const int AcpSummaryTailPageSize = 64;
    private const int AcpSummaryTailPages = 4;
    private const string AcpSummaryHeader =
        "Earlier in this Forge session (bounded summary of the transcript before this message; the rest is in Forge's own transcript):";

    /// <summary>
    /// Forge's bounded transcript summary, prefixed to the first prompt of an agent session that was started fresh where a
    /// continuation could not be used: the agent's own context copy is gone and Forge's messages are the only
    /// record of what came before. It summarizes only completed text (assistant replies and tool results), newest last, and
    /// stops at <see cref="AcpSummaryChars"/> characters; null when there is nothing to summarize.
    /// </summary>
    private async Task<string?> AcpTranscriptSummaryAsync(CancellationToken ct) =>
        await BuildAcpTranscriptSummaryAsync(services.Store, SessionId, ct).ConfigureAwait(false);

    /// <summary>
    /// Builds the ACP transcript summary from the session's store: it reads only a bounded tail of messages (never the whole
    /// history), takes the newest completed text, and folds the latest completed compaction's summary into the same
    /// character budget. Messages before that checkpoint are represented by its summary instead of being read again.
    /// </summary>
    internal static async Task<string?> BuildAcpTranscriptSummaryAsync(
        ISessionStore store,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var compaction = await store.GetLatestCompletedCompactionAsync(sessionId, ct).ConfigureAwait(false);
        var checkpoint = compaction is { Summary.Length: > 0 } ? compaction.Summary : null;
        var fromSeq = checkpoint is not null ? compaction!.Seq + 1 : 1;
        var newestFirst = new List<string>(AcpSummaryMessages);
        long beforeSeq = long.MaxValue;
        for (var pages = 0; pages < AcpSummaryTailPages && beforeSeq > fromSeq && newestFirst.Count < AcpSummaryMessages; pages++)
        {
            var page = await store.ReadTailAsync(sessionId, beforeSeq, AcpSummaryTailPageSize, ct).ConfigureAwait(false);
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

                var text = new System.Text.StringBuilder();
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

        // The first entry is the newest text - the user message this turn is about to send; drop it so the summary is what
        // came before. No compaction and no older text leaves nothing to summarize.
        var checkpointLine = checkpoint is null ? null : ClipAcpCandidate(string.Concat("summary: ", checkpoint));
        if (newestFirst.Count <= 1 && checkpointLine is null)
        {
            return null;
        }

        var builder = new System.Text.StringBuilder(AcpSummaryHeader);
        var recentBudget = AcpSummaryChars - (checkpointLine is { Length: > 0 } line ? line.Length + 1 : 0);
        for (var index = 1; index < newestFirst.Count; index++)
        {
            var candidate = ClipAcpCandidate(newestFirst[index]);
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

    private static string ClipAcpCandidate(string candidate) =>
        candidate.Length > AcpSummaryChars / 2
            ? string.Concat(candidate.AsSpan(0, AcpSummaryChars / 2), "…")
            : candidate;
}
