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
    /// <summary>True while the title is still replaceable (the creation default or a legacy placeholder).</summary>
    private bool IsReplaceableTitle => Volatile.Read(ref titleSource) is null;

    /// <summary>
    /// Explicitly regenerates the title from bounded conversation context: the original request (head 2000 characters)
    /// plus recent user and assistant text, with the whole prompt capped at 8000 characters, asking for a different title
    /// from the current one. It may replace a generated or hand-typed title, while a rename that lands meanwhile wins.
    /// Returns true when the store accepted a new title.
    /// </summary>
    public async Task<bool> RegenerateTitleAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task<bool>? running;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                running = titleTask;
            }

            if (running is not null)
            {
                await running.WaitAsync(ct).ConfigureAwait(false);
            }

            Task<bool>? started = null;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (gate)
            {
                if (disposed)
                {
                    cancellation.Dispose();
                    throw new ObjectDisposedException(nameof(SessionRuntime));
                }

                if (titleTask is null)
                {
                    titleCancellation = cancellation;
                    started = Task.Run(() => GenerateTitleAsync(cancellation, regenerate: true));
                    titleTask = started;
                }
            }

            if (started is null)
            {
                cancellation.Dispose();
                continue;
            }

            return await started.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts the background title request after a root session's user message was persisted. The request uses the summary
    /// model (falling back to the session model), runs at most one at a time per runtime, and leaves a manually renamed
    /// title alone; a failed request clears the task so a later turn can retry. A runtime with no summary resolver keeps
    /// automatic naming off.
    /// </summary>
    private void StartTitleGeneration()
    {
        if (services.SummaryModel is null || !IsReplaceableTitle)
        {
            return;
        }

        lock (gate)
        {
            if (disposed || titleTask is not null)
            {
                return;
            }

            var cancellation = new CancellationTokenSource();
            titleCancellation = cancellation;
            titleTask = Task.Run(() => GenerateTitleAsync(cancellation, regenerate: false));
        }
    }

    private async Task<bool> GenerateTitleAsync(CancellationTokenSource cancellation, bool regenerate)
    {
        try
        {
            var ct = cancellation.Token;
            var current = await services.Store.GetSessionAsync(SessionId, ct).ConfigureAwait(false);
            if (current is null)
            {
                return false;
            }

            if (!regenerate && current.TitleSource is not null)
            {
                Volatile.Write(ref titleSource, current.TitleSource);
                Volatile.Write(ref currentTitle, current.Title);
                return false;
            }

            var expectedTitle = current.Title;
            var expectedSource = current.TitleSource;
            var renameVersion = Volatile.Read(ref titleRenames);
            var first = await FirstUserAsync(ct).ConfigureAwait(false);
            if (first is null)
            {
                return false;
            }

            var existingTitle = regenerate && expectedSource is not null ? expectedTitle : null;
            var title = await AttemptTitleChainAsync(first.Value, existingTitle, regenerate, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            lock (gate)
            {
                if (disposed)
                {
                    return false;
                }
            }

            if (regenerate)
            {
                if (string.Equals(title, expectedTitle, StringComparison.Ordinal)
                    || Volatile.Read(ref titleRenames) != renameVersion)
                {
                    return false;
                }

                return await TryRegenerateTitleAsync(title, expectedTitle, expectedSource, cancellation.Token).ConfigureAwait(false);
            }

            return await TryWriteTitleAsync(SessionId, title, SessionTitleSource.Agent, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Runtime disposal or the caller cancelled the request; keep the session under its current title.
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: title generation failed: {exception.Message}");
            return false;
        }
        finally
        {
            var owned = false;
            lock (gate)
            {
                if (ReferenceEquals(titleCancellation, cancellation))
                {
                    titleCancellation = null;
                    titleTask = null;
                    owned = true;
                }
            }

            if (owned)
            {
                cancellation.Dispose();
            }
        }
    }

    private async Task<string?> AttemptTitleChainAsync(
        (long Seq, string Text) firstUser,
        string? currentTitle,
        bool regenerate,
        CancellationToken ct)
    {
        var sessionModel = Volatile.Read(ref selectedRootModel);
        var primary = UsableTitleModel(sessionModel);
        var summary = ResolveSummaryModel(sessionModel);
        var preferred = summary is { } candidate && IsUsableTitleModel(candidate) ? candidate : primary;
        if (summary is { } rejected && !IsUsableTitleModel(rejected))
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: summary model '{rejected.Model}' cannot generate titles; using the fallback model");
        }

        if (preferred is null)
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: no model is available to generate a session title");
            return null;
        }

        if (primary is null || preferred == primary)
        {
            return await AttemptTitleAsync(preferred, firstUser, currentTitle, regenerate, ct).ConfigureAwait(false);
        }

        string? preferredTitle = null;
        try
        {
            preferredTitle = await AttemptTitleAsync(preferred, firstUser, currentTitle, regenerate, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: title model failed; retrying with the session model: {exception.Message}");
        }

        return preferredTitle ?? await AttemptTitleAsync(primary, firstUser, currentTitle, regenerate, ct).ConfigureAwait(false);
    }

    private async Task<string?> AttemptTitleAsync(
        ModelSettings model,
        (long Seq, string Text) firstUser,
        string? currentTitle,
        bool regenerate,
        CancellationToken ct)
    {
        string prompt;
        if (currentTitle is null)
        {
            prompt = SessionTitleGenerator.FirstMessagePrompt(firstUser.Text);
        }
        else
        {
            string? recent = null;
            try
            {
                recent = await RecentConversationAsync(firstUser.Seq, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"{SessionId}: recent conversation could not be read for the title: {exception.Message}");
            }

            prompt = SessionTitleGenerator.BuildConversationPrompt(firstUser.Text, currentTitle, recent);
        }

        var request = SessionTitleGenerator.BuildRequest(model, prompt, SessionId);
        if (services.TitleHook is { } hook)
        {
            var hookRequest = new TitleHookRequest(
                SessionId,
                regenerate,
                request.Model,
                request.SystemPrompt,
                request.Messages);
            var result = hook(hookRequest);
            var systemPrompt = hookRequest.SystemPrompt
                ?? throw new InvalidOperationException("Title hook returned a null system prompt.");
            var messages = hookRequest.Messages
                ?? throw new InvalidOperationException("Title hook returned a null message list.");
            var hookModel = hookRequest.Model
                ?? throw new InvalidOperationException("Title hook returned a null model.");
            request = request with { SystemPrompt = systemPrompt, Messages = messages, Model = hookModel };
            if (result is not null)
            {
                return result.Title is null ? null : SessionTitleGenerator.Truncate(result.Title);
            }
        }

        var generation = await RequestTitleAsync(request, ct).ConfigureAwait(false);
        if (generation.Usage is { } usage && HasUsage(usage))
        {
            await RecordTitleUsageAsync(request.Model, usage).ConfigureAwait(false);
        }

        return generation.Title;
    }

    private async Task<TitleGenerationResult> RequestTitleAsync(ChatRequest request, CancellationToken ct)
    {
        var catalog = services.Providers?.Invoke();
        var connected = catalog?.Find(request.Model.ProviderId) ?? catalog?.Default;
        if (connected is { Protocol: ProviderProtocol.Acp } && connected.Definition.Acp is { } acp)
        {
            AcpChannel? existing;
            string? rootProviderId;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                acpChannels.TryGetValue(connected.Id, out existing);
                rootProviderId = selectedRootModel.ProviderId;
            }

            if (existing is not null)
            {
                return await SessionTitleGenerator
                    .GenerateAsync(new AcpCompletionProvider(connected.Id, existing), request, ct)
                    .ConfigureAwait(false);
            }

            if (string.Equals(rootProviderId, connected.Id, StringComparison.Ordinal))
            {
                var shared = EnsureAcpChannel(connected, acp);
                return await SessionTitleGenerator
                    .GenerateAsync(new AcpCompletionProvider(connected.Id, shared), request, ct)
                    .ConfigureAwait(false);
            }

            // No established conversation channel for this provider (the session's own model is not this ACP provider, or
            // another one already owns the channel): a title call never takes over or lingers on the conversation's channel.
            await using var ephemeral = NewAcpChannel(connected, acp);
            return await SessionTitleGenerator
                .GenerateAsync(new AcpCompletionProvider(connected.Id, ephemeral), request, ct)
                .ConfigureAwait(false);
        }

        var provider = services.ProviderFactory(request.Model);
        return await SessionTitleGenerator.GenerateAsync(provider, request, ct).ConfigureAwait(false);
    }

    private async Task RecordTitleUsageAsync(ModelSettings model, TokenUsage usage)
    {
        if (services.Store is ISessionUsageStore store)
        {
            try
            {
                await store.RecordAsync(
                        new SessionUsageRecord(
                            SessionId,
                            SessionUsageSource.Title,
                            usage,
                            model.ProviderId,
                            model.Model,
                            DateTimeOffset.UtcNow),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"{SessionId}: title usage could not be recorded: {exception.Message}");
            }
        }

        TitleUsageRecorded?.Invoke(SessionId, usage);
    }

    private static bool HasUsage(TokenUsage usage) =>
        usage.InputTokens != 0
        || usage.OutputTokens != 0
        || usage.CacheReadTokens != 0
        || usage.CacheWriteTokens != 0
        || usage.CacheWrite1hTokens != 0;

    private ModelSettings? ResolveSummaryModel(ModelSettings sessionModel)
    {
        try
        {
            return services.SummaryModel?.Invoke(sessionModel);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: summary model resolver failed; title uses the session model: {exception.Message}");
            return null;
        }
    }

    private static ModelSettings? UsableTitleModel(ModelSettings model) =>
        string.IsNullOrWhiteSpace(model.Model) ? null : model;

    private static bool IsUsableTitleModel(ModelSettings model) =>
        !string.IsNullOrWhiteSpace(model.Model);

    private async Task<(long Seq, string Text)?> FirstUserAsync(CancellationToken ct)
    {
        await foreach (var stored in services.Store.ReadAsync(SessionId, 1, null, ct).ConfigureAwait(false))
        {
            var message = stored.Message;
            if (message.Role != MessageRole.User || message.Kind is MessageKind.Synthetic or MessageKind.Shell or MessageKind.LocationSwitched)
            {
                continue;
            }

            var text = UserMessageText(message);
            return string.IsNullOrWhiteSpace(text) ? null : (stored.Seq, text);
        }

        return null;
    }

    private const int RecentTitlePageSize = 64;
    private const int RecentTitlePages = 4;
    private const int RecentTitleCharCap = 16_000;

    private async Task<string?> RecentConversationAsync(long firstUserSeq, CancellationToken ct)
    {
        var lines = new List<string>();
        var chars = 0;
        long beforeSeq = long.MaxValue;
        for (var page = 0; page < RecentTitlePages && chars < RecentTitleCharCap; page++)
        {
            var tail = await services.Store.ReadTailAsync(SessionId, beforeSeq, RecentTitlePageSize, ct).ConfigureAwait(false);
            if (tail.Messages.Count == 0)
            {
                break;
            }

            var reachedFirst = false;
            for (var index = tail.Messages.Count - 1; index >= 0; index--)
            {
                var stored = tail.Messages[index];
                if (stored.Seq <= firstUserSeq)
                {
                    reachedFirst = true;
                    break;
                }

                var message = stored.Message;
                string? line = null;
                if (message.Role == MessageRole.User
                    && message.Kind is not (MessageKind.Synthetic or MessageKind.Shell or MessageKind.LocationSwitched))
                {
                    var text = UserMessageText(message).Trim();
                    if (text.Length > 0)
                    {
                        line = "User: " + text;
                    }
                }
                else if (message.Role == MessageRole.Assistant)
                {
                    var text = string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text)).Trim();
                    if (text.Length > 0)
                    {
                        line = "Assistant: " + text;
                    }
                }

                if (line is not null)
                {
                    lines.Add(line);
                    chars += line.Length + 2;
                    if (chars >= RecentTitleCharCap)
                    {
                        break;
                    }
                }
            }

            if (reachedFirst || !tail.HasMore)
            {
                break;
            }

            beforeSeq = tail.Messages[0].Seq;
        }

        if (lines.Count == 0)
        {
            return null;
        }

        lines.Reverse();
        return string.Join("\n\n", lines);
    }

    private static string UserMessageText(ChatMessage message)
    {
        var text = message.Kind == MessageKind.Skill
            ? SkillTitleText(message)
            : string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));
        return OrchestrationDirective.Strip(text);
    }

    private static string SkillTitleText(ChatMessage message)
    {
        var display = message.Description?.Trim() ?? string.Empty;
        if (display.Length > 0 && message.SkillName is { Length: > 0 } name)
        {
            var command = "/" + name;
            if (display.StartsWith(command, StringComparison.OrdinalIgnoreCase))
            {
                var arguments = display[command.Length..].Trim();
                if (arguments.Length > 0)
                {
                    return arguments;
                }
            }
        }

        return display.Length > 0 ? display : message.SkillName ?? string.Empty;
    }

    private async ValueTask<bool> TryWriteTitleAsync(string sessionId, string title, string source, CancellationToken ct)
    {
        var applied = await services.Catalog.TryTitleAsync(sessionId, title, source, ct).ConfigureAwait(false);
        if (applied)
        {
            if (string.Equals(sessionId, SessionId, StringComparison.Ordinal))
            {
                Volatile.Write(ref titleSource, source);
                Volatile.Write(ref currentTitle, title);
            }

            TitleNamed?.Invoke(sessionId, title, source);
        }

        return applied;
    }

    private async ValueTask<bool> TryRegenerateTitleAsync(
        string title,
        string expectedTitle,
        string? expectedSource,
        CancellationToken ct)
    {
        var applied = await services.Catalog
            .TryRegenerateTitleAsync(SessionId, title, expectedTitle, expectedSource, ct)
            .ConfigureAwait(false);
        if (applied)
        {
            Volatile.Write(ref titleSource, SessionTitleSource.Agent);
            Volatile.Write(ref currentTitle, title);
            TitleNamed?.Invoke(SessionId, title, SessionTitleSource.Agent);
        }

        return applied;
    }
}
