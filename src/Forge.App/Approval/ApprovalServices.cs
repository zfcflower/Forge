using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.PluginRuntime;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>What the extensions settings section needs to know about the plugin runtime's availability.</summary>
internal interface IExtensionRuntimeState
{
    bool HasExtensions { get; }

    /// <summary>Why the plugin runtime is unavailable (the worker executable was not found), or null.</summary>
    string? ExtensionsProblem { get; }

    /// <summary>Raised after the extension registry changed; any thread.</summary>
    event Action? Changed;
}

/// <summary>
/// The shell's approval wiring: the queue, the per-session handlers (which hold the session's allowed outside
/// directories), the agent-facing extension authoring service and the extensions settings section. The composition root creates exactly one instance (before the
/// window, so the queue overlay can resolve it from its own constructor) and tears it down last.
/// <para>Threading: construction happens on the UI thread; the queue marshals its own work.</para>
/// </summary>
internal sealed class ApprovalServices : IAsyncDisposable, IExtensionRuntimeState
{
    private readonly LocText extensionsProblem;
    private readonly Lock gate = new();
    private bool disposed;

    private ApprovalServices(
        PluginRuntimeService? plugins,
        PluginToolCatalog? pluginTools,
        LocText extensionsProblem,
        INotifications? notifications,
        AppPreferences? preferences = null,
        HttpClient? repositoryHttp = null)
    {
        Queue = new ApprovalQueue();
        Sessions = new ApprovalSessionDirectory();
        Notifications = notifications;
        this.extensionsProblem = extensionsProblem;

        if (plugins is not null && pluginTools is not null)
        {
            Extensions = new ExtensionAuthoringService(
                plugins,
                pluginTools.RefreshAsync,
                RaiseChanged);
        }

        QueueViewModel = new ApprovalQueueViewModel(Queue);
        SettingsSection = new ExtensionsSettingsSectionViewModel(
            Extensions,
            this,
            Queue.Dispatcher,
            preferences,
            repositoryHttp);

        Current = this;
    }

    /// <summary>
    /// The instance the window overlay resolves from its own constructor. The queue overlay is a view of the shell, and the
    /// root view model is not a feature's to extend, so this one static reference is the seam between them. It is set once
    /// per composition root and cleared on dispose.
    /// </summary>
    public static ApprovalServices? Current { get; private set; }

    /// <summary>The shell's notification entry: a card that starts waiting is announced even when the panel is out of sight.</summary>
    public INotifications? Notifications { get; }

    public ApprovalQueue Queue { get; }

    public ApprovalSessionDirectory Sessions { get; }

    /// <summary>Null when the plugin runtime is unavailable; the settings section then says so instead of showing an empty list.</summary>
    public ExtensionAuthoringService? Extensions { get; }

    public ApprovalQueueViewModel QueueViewModel { get; }

    /// <summary>The <c>extensions</c> settings section body.</summary>
    public ExtensionsSettingsSectionViewModel SettingsSection { get; }

    /// <summary>
    /// Resolves the MCP server behind an exposed tool name for a tool approval card. Assigned by the composition root after the
    /// MCP services exist (they are created after this one); null when the app has no MCP services at all.
    /// </summary>
    public Func<string, McpApprovalServer?>? McpToolInfo { get; set; }

    public bool HasExtensions => Extensions is not null;

    public string? ExtensionsProblem => extensionsProblem.IsEmpty ? null : extensionsProblem.Resolve();

    /// <summary>Raised after the plugin runtime changed the extension registry; any thread.</summary>
    public event Action? Changed;

    public static ApprovalServices Create(
        PluginRuntimeService? plugins,
        PluginToolCatalog? pluginTools,
        LocText extensionsProblem,
        INotifications? notifications = null,
        AppPreferences? preferences = null,
        HttpClient? repositoryHttp = null) =>
        new(plugins, pluginTools, extensionsProblem, notifications, preferences, repositoryHttp);

    /// <summary>Registers the session title and returns the handler the session's agent host injects.</summary>
    public SessionApprovalHandler CreateHandler(
        SessionInfo session, Func<string, bool>? isUnattended = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        Sessions.Register(session.Id, session.Title);
        return new SessionApprovalHandler(Queue, session, Notifications, McpToolInfo, isUnattended);
    }

    /// <summary>The <c>ask_user_question</c> handler of one session; its cards share the approval queue and its notifications.</summary>
    public SessionQuestionHandler CreateQuestionHandler(
        SessionInfo session, Func<string, bool>? isUnattended = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        Sessions.Register(session.Id, session.Title);
        return new SessionQuestionHandler(Queue, session, Notifications, isUnattended);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }

        SettingsSection.Dispose();
        QueueViewModel.Dispose();

        // Every waiter sees a denial instead of hanging on a card nobody can click any more. Tearing the graph down may
        // happen where no dispatcher loop runs (the very last shutdown step), so the withdrawal is queued
        // rather than awaited when this is not the UI thread.
        if (Queue.Dispatcher.CheckAccess())
        {
            await Queue.WithdrawAllAsync().ConfigureAwait(false);
        }
        else
        {
            Queue.Dispatcher.Post(() => _ = Queue.WithdrawAllAsync());
        }
    }

    private void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Approval.ZLogWarning($"an extension-state subscriber failed: {exception.Message}");
        }
    }
}
