using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Logging;

namespace Forge.App.Cushty.Backend;

/// <summary>The outcome of one automatic title attempt: the cleaned title (null when nothing readable came back), the total usage of the model calls, and the model that produced the title.</summary>
internal sealed record ForgeSessionTitleResult(string? Title, TokenUsage Usage, ModelSettings? Model, bool Written)
{
    public static ForgeSessionTitleResult None { get; } = new(null, TokenUsage.Empty, null, false);
}

/// <summary>Creates the provider for one configured model, resolving subscription auth when the caller needs to.</summary>
internal delegate Task<IChatProvider> ForgeTitleProviderFactory(string sessionId, ForgeConfiguredModel model, CancellationToken ct);

/// <summary>Resolves the summary model for title generation; null keeps the session model.</summary>
internal delegate ForgeConfiguredModel? ForgeTitleSummaryModelResolver(ForgeConfiguredModel sessionModel);

/// <summary>
/// Automatic session title generation ported from the old runtime: after the first user message is persisted the caller
/// runs <see cref="GenerateTitleAsync(string, ChatMessage, ForgeConfiguredModel, ThinkingEffort?, CancellationToken)"/> (or
/// <see cref="GenerateTitleForFirstMessageAsync"/>) in whatever background scope it owns. The summary model is preferred
/// with the session model as fallback; the model's cleaned first line is stored only while the title is still replaceable
/// (<see cref="SessionTitleSource.Agent"/>), so a person's rename always wins, and the model call's usage is recorded
/// against the session and returned to the caller. This service never starts an uncancelled background task itself.
/// </summary>
internal sealed class ForgeSessionTitleService
{
    private const string LogArea = "title";
    private readonly ISessionStore _store;
    private readonly ISessionCatalog _catalog;
    private readonly ISessionUsageStore? _usage;
    private readonly ForgeTitleProviderFactory _providerFactory;
    private readonly ForgeTitleSummaryModelResolver? _summaryModel;

    public ForgeSessionTitleService(
        ISessionStore store,
        ForgeTitleProviderFactory providerFactory,
        ForgeTitleSummaryModelResolver? summaryModel = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(providerFactory);
        _store = store;
        _catalog = store as ISessionCatalog
            ?? throw new ArgumentException("The session store must also implement ISessionCatalog.", nameof(store));
        _usage = store as ISessionUsageStore;
        _providerFactory = providerFactory;
        _summaryModel = summaryModel;
    }

    /// <summary>Raised after the store accepted a generated title, so a live session list can update.</summary>
    public event Action<string, string, string>? TitleNamed;

    /// <summary>Raised when a title model call reports usage, before the title is written.</summary>
    public event Action<string, TokenUsage>? TitleUsageRecorded;

    /// <summary>
    /// Generates a title from the first user message's text; returns <see cref="ForgeSessionTitleResult.None"/> when the
    /// session is missing, already has a title source, the message has no readable text, or the request fails.
    /// </summary>
    public Task<ForgeSessionTitleResult> GenerateTitleAsync(
        string sessionId,
        string firstUserMessage,
        ForgeConfiguredModel model,
        ThinkingEffort? thinking = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstUserMessage);
        return GenerateCoreAsync(sessionId, firstUserMessage, model, thinking, ct);
    }

    /// <summary>
    /// Generates a title from a user message: a skill invocation is named from its arguments and an orchestration
    /// directive prefix is stripped. Synthetic, shell and location-switched messages have no title input.
    /// </summary>
    public Task<ForgeSessionTitleResult> GenerateTitleAsync(
        string sessionId,
        ChatMessage firstUserMessage,
        ForgeConfiguredModel model,
        ThinkingEffort? thinking = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(firstUserMessage);
        var text = UserMessageText(firstUserMessage);
        return string.IsNullOrWhiteSpace(text)
            ? Task.FromResult(ForgeSessionTitleResult.None)
            : GenerateCoreAsync(sessionId, text, model, thinking, ct);
    }

    /// <summary>
    /// Reads the session's first persisted user message and generates its title, matching the old runtime's retry path:
    /// a later turn after a failed attempt retries from the original first message, not from the latest one.
    /// </summary>
    public async Task<ForgeSessionTitleResult> GenerateTitleForFirstMessageAsync(
        string sessionId,
        ForgeConfiguredModel model,
        ThinkingEffort? thinking = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            ct.ThrowIfCancellationRequested();
            var first = await FirstUserAsync(sessionId, ct).ConfigureAwait(false);
            if (first is null)
            {
                return ForgeSessionTitleResult.None;
            }

            return await GenerateCoreAsync(sessionId, first, model, thinking, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ForgeSessionTitleResult.None;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: title generation failed: {exception.Message}");
            return ForgeSessionTitleResult.None;
        }
    }

    private async Task<ForgeSessionTitleResult> GenerateCoreAsync(
        string sessionId,
        string firstUserMessage,
        ForgeConfiguredModel model,
        ThinkingEffort? thinking,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(firstUserMessage);
        ArgumentNullException.ThrowIfNull(model);
        var firstText = ForgeOrchestrationDirective.Strip(firstUserMessage).Trim();
        if (firstText.Length == 0)
        {
            return ForgeSessionTitleResult.None;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var current = await _store.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
            if (current is null || current.TitleSource is not null)
            {
                return ForgeSessionTitleResult.None;
            }

            var effective = thinking is { } effort ? model with { DefaultThinking = effort } : model;
            var prompt = SessionTitleGenerator.FirstMessagePrompt(firstText);
            var attempt = await AttemptTitleChainAsync(sessionId, effective, prompt, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (attempt is null)
            {
                return ForgeSessionTitleResult.None;
            }

            if (string.IsNullOrWhiteSpace(attempt.Title))
            {
                return new ForgeSessionTitleResult(null, attempt.Usage, attempt.Model, false);
            }

            var applied = await _catalog.TryTitleAsync(sessionId, attempt.Title, SessionTitleSource.Agent, ct).ConfigureAwait(false);
            if (applied)
            {
                TitleNamed?.Invoke(sessionId, attempt.Title, SessionTitleSource.Agent);
            }

            return new ForgeSessionTitleResult(attempt.Title, attempt.Usage, attempt.Model, applied);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ForgeSessionTitleResult.None;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: title generation failed: {exception.Message}");
            return ForgeSessionTitleResult.None;
        }
    }

    private async Task<ForgeTitleAttempt?> AttemptTitleChainAsync(
        string sessionId,
        ForgeConfiguredModel sessionModel,
        string prompt,
        CancellationToken ct)
    {
        var primary = UsableTitleModel(sessionModel);
        var summary = ResolveSummaryModel(sessionModel);
        var preferred = summary is { } candidate && IsUsableTitleModel(candidate) ? candidate : primary;
        if (summary is { } rejected && !IsUsableTitleModel(rejected))
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: summary model '{rejected.ModelId}' cannot generate titles; using the fallback model");
        }

        if (preferred is null)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: no model is available to generate a session title");
            return null;
        }

        if (primary is null || TitleSettings(preferred) == TitleSettings(primary))
        {
            return await AttemptTitleSafelyAsync(sessionId, preferred, prompt, ct).ConfigureAwait(false);
        }

        ForgeTitleAttempt? preferredAttempt = null;
        try
        {
            preferredAttempt = await AttemptTitleAsync(sessionId, preferred, prompt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: title model failed; retrying with the session model: {exception.Message}");
        }

        if (!string.IsNullOrWhiteSpace(preferredAttempt?.Title))
        {
            return preferredAttempt;
        }

        ForgeTitleAttempt? fallbackAttempt = null;
        try
        {
            fallbackAttempt = await AttemptTitleAsync(sessionId, primary, prompt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: fallback title model failed: {exception.Message}");
        }

        if (fallbackAttempt is null)
        {
            return preferredAttempt;
        }

        var usage = (preferredAttempt?.Usage ?? TokenUsage.Empty) + fallbackAttempt.Usage;
        return string.IsNullOrWhiteSpace(fallbackAttempt.Title)
            ? new ForgeTitleAttempt(null, usage, preferredAttempt?.Model ?? fallbackAttempt.Model)
            : new ForgeTitleAttempt(fallbackAttempt.Title, usage, fallbackAttempt.Model);
    }

    private async Task<ForgeTitleAttempt?> AttemptTitleSafelyAsync(
        string sessionId,
        ForgeConfiguredModel model,
        string prompt,
        CancellationToken ct)
    {
        try
        {
            return await AttemptTitleAsync(sessionId, model, prompt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"{sessionId}: title generation failed: {exception.Message}");
            return null;
        }
    }

    private async Task<ForgeTitleAttempt> AttemptTitleAsync(
        string sessionId,
        ForgeConfiguredModel model,
        string prompt,
        CancellationToken ct)
    {
        var settings = TitleSettings(model);
        var request = SessionTitleGenerator.BuildRequest(settings, prompt, sessionId);
        var provider = await _providerFactory(sessionId, model, ct).ConfigureAwait(false);
        var generation = await SessionTitleGenerator.GenerateAsync(provider, request, ct).ConfigureAwait(false);
        if (HasUsage(generation.Usage))
        {
            await RecordTitleUsageAsync(sessionId, settings, generation.Usage).ConfigureAwait(false);
        }

        return new ForgeTitleAttempt(generation.Title, generation.Usage, settings);
    }

    private async Task RecordTitleUsageAsync(string sessionId, ModelSettings model, TokenUsage usage)
    {
        if (_usage is not null)
        {
            try
            {
                await _usage.RecordAsync(
                        new SessionUsageRecord(
                            sessionId,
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
                ForgeLog.Warn(LogArea, $"{sessionId}: title usage could not be recorded: {exception.Message}");
            }
        }

        TitleUsageRecorded?.Invoke(sessionId, usage);
    }

    private ForgeConfiguredModel? ResolveSummaryModel(ForgeConfiguredModel sessionModel)
    {
        if (_summaryModel is null)
        {
            return null;
        }

        try
        {
            return _summaryModel(sessionModel);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(LogArea, $"summary model resolver failed; title uses the session model: {exception.Message}");
            return null;
        }
    }

    private static ForgeConfiguredModel? UsableTitleModel(ForgeConfiguredModel model) =>
        IsUsableTitleModel(model) ? model : null;

    private static bool IsUsableTitleModel(ForgeConfiguredModel model) =>
        !string.IsNullOrWhiteSpace(model.ModelId);

    private static ModelSettings TitleSettings(ForgeConfiguredModel model) =>
        new(model.ModelId, model.DefaultThinking, ProviderId: model.ProviderId);

    private static bool HasUsage(TokenUsage usage) =>
        usage.InputTokens != 0
        || usage.OutputTokens != 0
        || usage.CacheReadTokens != 0
        || usage.CacheWriteTokens != 0
        || usage.CacheWrite1hTokens != 0;

    private async Task<string?> FirstUserAsync(string sessionId, CancellationToken ct)
    {
        await foreach (var stored in _store.ReadAsync(sessionId, 1, null, ct).ConfigureAwait(false))
        {
            var message = stored.Message;
            if (message.Role != MessageRole.User || message.Kind is MessageKind.Synthetic or MessageKind.Shell or MessageKind.LocationSwitched)
            {
                continue;
            }

            var text = UserMessageText(message);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        return null;
    }

    private static string? UserMessageText(ChatMessage message)
    {
        if (message.Role != MessageRole.User || message.Kind is MessageKind.Synthetic or MessageKind.Shell or MessageKind.LocationSwitched)
        {
            return null;
        }

        var text = message.Kind == MessageKind.Skill
            ? SkillTitleText(message)
            : string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));
        text = ForgeOrchestrationDirective.Strip(text);
        return string.IsNullOrWhiteSpace(text) ? null : text;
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

    private sealed record ForgeTitleAttempt(string? Title, TokenUsage Usage, ModelSettings Model);
}
