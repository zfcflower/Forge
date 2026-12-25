using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.Terminal;
using Forge.App.Git;
using Forge.App.Workbench;
using Forge.App.Lifecycle;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    // ---------------------------------------------------------------- commands

    /// <summary>
    /// The add-project button: an existing folder, a clone or a new repository. The flow itself lives in
    /// <c>MainWindowViewModel.Projects.cs</c> (wave W9), next to the creation dialog and the registration every branch shares;
    /// this method only keeps the name the command and the panel button were wired to.
    /// </summary>
    private Task AddProjectAsync(CancellationToken ct) => AddProjectFlowAsync(ct);

    /// <summary>
    /// Creates the root session a tree row asked for and opens it - the click (or the new-workspace dialog's switch) is the
    /// confirmation, so nothing asks a second time. The occupied cases still need the shell: a branch that gained a session in
    /// the meantime goes through the handover dialog, a workspace occupied by another session through the occupied notice.
    /// </summary>
    private async Task<bool> CreateRootSessionAsync(Func<CancellationToken, Task<SessionInfo>> factory)
    {
        try
        {
            var session = await factory(CancellationToken.None).ConfigureAwait(true);
            await OpenSessionAsync(session, CancellationToken.None).ConfigureAwait(true);
            return true;
        }
        catch (Exception exception) when (exception is GitException or InvalidOperationException or IOException or ArgumentException)
        {
            Status.SetWorkspaceProblem(LocText.Literal(exception.Message));
            return false;
        }
    }
    private async Task<string?> PromptTextAsync(string title, string initial) =>
        dialogs is null ? null : await dialogs.PromptTextAsync(title, initial).ConfigureAwait(true);

    /// <summary>Opens the new-branch dialog; a shell without dialogs (a headless host) creates nothing.</summary>
    private async Task<NewBranchChoice?> PickNewBranchAsync(NewBranchRequest request, CancellationToken ct) =>
        dialogs is null ? null : await dialogs.PickNewBranchAsync(request, ct).ConfigureAwait(true);

    /// <summary>
    /// Opens the settings page on one section: the click target of the app's "open settings" links. The window is created on
    /// demand and reused; selecting the section before showing it means the window opens on the right page.
    /// </summary>
    private void OpenSettingsSection(string sectionId)
    {
        Settings.SelectSection(sectionId);
        var window = ShowSettingsWindow();
        window.Activate();
    }

    /// <summary>
    /// The composer's Chat History hands one message over as a new instruction: the prompts section opens with a fresh
    /// command editor already holding the text. A composition without that section (a headless host) only gets the window.
    /// </summary>
    private void OpenPromptFromMessage(string message)
    {
        if (Settings.Sections.Items.FirstOrDefault(
                section => string.Equals(section.Id, Forge.App.Preferences.SettingsSectionIds.Prompts, StringComparison.Ordinal))?.ViewModel
            is Forge.App.Settings.Prompts.PromptsSettingsViewModel prompts)
        {
            prompts.NewFromText(message);
        }

        OpenSettingsSection(Forge.App.Preferences.SettingsSectionIds.Prompts);
    }

    /// <summary>The gear button: closes the window when it is open, otherwise opens (or re-focuses) it.</summary>
    private void ToggleSettings()
    {
        if (settingsWindow is { } open && open.IsVisible)
        {
            open.Close();
            return;
        }

        ShowSettingsWindow();
    }

    /// <summary>
    /// Creates the settings window unless it already exists, then shows it. Both entry points go through here so there is
    /// only ever one, and closing it flips <see cref="SettingsViewModel.IsOpen"/> back in one place.
    /// </summary>
    private SettingsWindow ShowSettingsWindow()
    {
        if (settingsWindow is { } existing)
        {
            if (!existing.IsVisible)
            {
                if (SettingsOwner?.Invoke() is { } existingOwner)
                {
                    existing.Show(existingOwner);
                }
                else
                {
                    existing.Show();
                }
            }

            return existing;
        }

        var window = new SettingsWindow(Settings);
        settingsWindow = window;
        window.Closed += OnSettingsWindowClosed;
        var owner = SettingsOwner?.Invoke();
        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        return window;
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (settingsWindow is { } window)
        {
            window.Closed -= OnSettingsWindowClosed;
        }

        settingsWindow = null;
        Settings.IsOpen = false;
    }

    private static Task RevealAsync(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "/select,\"" + path + "\"", UseShellExecute = true });
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ForgeLog.Report("shell.open", exception);
        }

        return Task.CompletedTask;
    }

    private void OnCommandFailed(Exception exception) => Status.SetWorkspaceProblem(LocText.Literal(exception.Message));

    private void OnClockTick(object? sender, EventArgs e)
    {
        foreach (var session in sessions.Values)
        {
            session.Tick();
        }

        foreach (var session in sessions.Values)
        {
            var running = session.IsRunning;
            if (!lastTreeRunning.TryGetValue(session.SessionId, out var prev) || prev != running)
            {
                SetTreeRunning(session.SessionId, running);
            }
        }

        TickAutomationBanners();

        // A long turn can raise the heap before any quiet moment arrives (turn end, window deactivation); checking the
        // pressure every five seconds lets rebuildable caches and inactive read-only histories go while it runs.
        if (++memoryCheckTick % 5 == 0)
        {
            var level = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
            MemoryGovernor.ReclaimRebuildableCaches(level);
            if (level != MemoryPressureLevel.Normal)
            {
                RelieveMemoryPressure(level);
            }
        }
    }

    private void OnPluginSurfaceChanged() => Dispatcher.UIThread.Post(RefreshInventory);

    /// <summary>
    /// Only the texts this view model computes have to be re-raised: the workbench titles belong to
    /// <see cref="WorkbenchLayout"/>, the status bar to <see cref="StatusBarViewModel"/> and the settings page to
    /// <see cref="SettingsViewModel"/>, each of which listens on its own.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(ActiveSessionTitle));
        OnPropertyChanged(nameof(ProviderNotice));
        RefreshOpenChangesTool();
        RefreshProjectTools();

        // The bottom group's "new terminal" tool carries its tooltip as a plain string too; rebuild it and re-sync the row.
        newTerminalButton = CreateNewTerminalButton();
        SyncFinishedMenu(activeSession);
        SyncBackgroundJobsTab();
        OnPropertyChanged(nameof(TerminalButtonText));
    }

    /// <summary>
    /// The open-changes header tool carries its tooltip as a plain string on the model, so a language switch replaces
    /// that one item in place; the collection is a view model the panel binds to, not a control built here.
    /// </summary>
    private void RefreshOpenChangesTool()
    {
        if (openChangesTool is not { } existing)
        {
            return;
        }

        var tools = Workbench.InspectorFiles.HeaderTools;
        var index = tools.IndexOf(existing);
        if (index < 0)
        {
            return;
        }

        openChangesTool = new PanelToolButton(
            OpenChangesToolId,
            ShellStrings.ShellOpenChangesTooltip,
            "IconChangesDocument",
            ShowChangesCommand);
        tools[index] = openChangesTool;
    }

    private void RefreshInventory()
    {
        if (composition.PluginTools is not { } pluginTools)
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                var inventory = await pluginTools.ReadInventoryAsync(CancellationToken.None).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    Status.SetInventory(inventory);
                    composition.Inventory = inventory;
                });
            });
    }

    private void ReloadSettings()
    {
        var provider = composition.ReloadProvider();
        OnPropertyChanged(nameof(ProviderNotice));
        OnPropertyChanged(nameof(ShowProviderNotice));
        Status.ApplyProvider(provider);
        Settings.Rebuild();
        _ = Status.RefreshApprovalsAsync();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        closing = true;
        CloseSetupPrompt();
        if (settingsWindow is { } window)
        {
            window.Closed -= OnSettingsWindowClosed;
            window.Close();
            settingsWindow = null;
        }

        clock.Stop();
        layoutSaveTimer.Stop();

        // Terminals are ended before the final layout capture, so no terminal tab can end up in a snapshot, and before the
        // composition root tears the worker runtime down.
        ShutdownTerminals();
        SaveLayoutOnShutdown();

        disposed = true;
        DisposePlan();

        if (composition.PluginTools is { } pluginTools)
        {
            pluginTools.Changed -= OnPluginSurfaceChanged;
        }

        if (composition.Approvals is { } approvals)
        {
            approvals.Changed -= OnPluginSurfaceChanged;
        }

        // The overlay reads every open session's live work; it goes before the sessions it reads do.
        CloseInspector();

        DetachAutomations();
        foreach (var session in sessions.Values)
        {
            UnhookAutomations(session);
            session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
            session.ProviderConfigurationRequested -= OnProviderPromptRequested;
            turnDone.Detach(session);
            session.Dispose();
        }

        deferredReleases.ClearAll();
        turnDone.ClearAll();

        // An archived session leaves the tree together with its tab.
        openTabs.Clear();

        if (watchedFinishedMenu is not null)
        {
            watchedFinishedMenu.Items.CollectionChanged -= OnFinishedItemsChanged;
            watchedFinishedMenu = null;
        }

        watchedMenuSession = null;

        // Every runtime is released before the composition root tears its stores down.
        composition.Runtimes.Dispose();

        Workbench.TabClosed -= OnTabClosed;
        Workbench.ContentCloseGuard = null;
        Workbench.ActiveTabChanged -= OnActiveTabChanged;
        Workbench.LayoutChanged -= OnLayoutChanged;
        Workbench.PropertyChanged -= OnWorkbenchPropertyChanged;
        GitSync.PropertyChanged -= OnGitSyncPropertyChanged;
        GitSync.Dispose();

        // The long-lived owners subscribe to the string table themselves; they drop it with the window.
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        PropertyChanged -= OnPaletteActiveSessionChanged;
        paletteViewModel.PropertyChanged -= OnPaletteOpenChanged;
        paletteViewModel.Dispose();
        Status.Dispose();
        Settings.Dispose();
        Projects.Dispose();
        GeneralChats.Dispose();
        Files.Dispose();
        Artifacts.Dispose();
        Changes.Dispose();
        Todos.Dispose();
        Reviews.Dispose();
        Specs.Dispose();
        DisposeSpeech();
        ClosePlan();
        PropertyChanged -= OnPlanActiveSessionChanged;
        Problems.Dispose();
        problemsDiagnostics?.Dispose();
        Workbench.Dispose();

        // The final layout capture and the disposals above can still raise a layout change, which restarts the save
        // timer. Stop() only disables a DispatcherTimer: the Dispatcher drops it from its list on its next pass, so a
        // dispatcher that is not pumped any more (a closed headless session) would keep the entry, its Tick handler,
        // this view model and through the dialogs owner the whole window alive. Unhooking Tick ends that reference.
        clock.Stop();
        layoutSaveTimer.Stop();
        clock.Tick -= OnClockTick;
        layoutSaveTimer.Tick -= OnLayoutSaveTick;
    }

    /// <summary>
    /// Ends every terminal with a bounded wait. The terminal host is disposed right after this, so the wait is only about
    /// letting the graceful stop finish; a host that does not answer cannot hold the window open.
    /// </summary>
    private void ShutdownTerminals()
    {
        if (questionQueue is { } queue)
        {
            queue.Questions.CollectionChanged -= OnQuestionsChanged;
        }

        try
        {
            if (!terminals.DisposeAsync().AsTask().Wait(TerminalShutdownBudget))
            {
                AppLogs.Terminal.ZLogWarning($"shutdown timed out");
            }
        }
        catch (AggregateException exception)
        {
            AppLogs.Terminal.ZLogError(exception, $"shutdown failed");
        }
    }

    /// <summary>
    /// Told by the window before it closes: from here on a floating window keeps its place in the layout snapshot, so the
    /// final capture still sees the tab that was floating rather than one the layout already docked back.
    /// </summary>
    public void PrepareForShutdown() => Workbench.IsShuttingDown = true;

    /// <summary>Number of tabs currently open; used by the status bar.</summary>
    public int OpenTabCount => openTabs.Count;

    public string LayoutSummary =>
        (activeSession is null ? ShellStrings.ShellNoOpenSession : activeSession.WorkDir) + " · " +
        openTabs.Count.ToString(CultureInfo.InvariantCulture) + " tabs";

    public IReadOnlyCollection<string> OpenTabIds => openTabs;
}
