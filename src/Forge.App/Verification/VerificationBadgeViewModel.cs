using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.IO;

namespace Forge.App.Verification;

/// <summary>
/// The title-row verification badge: the effective mode of the active session's workspace and the source it came from.
/// It follows changes raised by <see cref="VerificationPolicyService"/> without rebuilding any session host, and the
/// caller updates the workspace by calling <see cref="Refresh"/> when the active session changes.
/// </summary>
internal sealed class VerificationBadgeViewModel : ObservableObject, IDisposable
{
    private readonly VerificationPolicyService service;
    private readonly Func<string?> workspaceDirectory;
    private readonly string fallbackWorkspace;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private VerificationWorkspaceState state;
    private string workspace;
    private bool disposed;

    public VerificationBadgeViewModel(
        VerificationPolicyService service,
        Func<string?> workspaceDirectory,
        string fallbackWorkspace)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(workspaceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackWorkspace);
        this.service = service;
        this.workspaceDirectory = workspaceDirectory;
        this.fallbackWorkspace = WorkspacePath.Normalize(fallbackWorkspace);
        workspace = ResolveWorkspace();
        state = service.WorkspaceState(workspace);
        service.Changed += OnPolicyChanged;
    }

    /// <summary>The badge label: <c>Verify: Hybrid</c> or <c>Verify: Formal+E2E</c> in the current UI language.</summary>
    public string Text => state.Policy.Mode == VerificationMode.FormalE2E
        ? VerificationStrings.VerificationBadgeFormalE2e
        : VerificationStrings.VerificationBadgeHybrid;

    /// <summary>The tooltip naming where the effective mode comes from and which workspace it applies to.</summary>
    public string Tooltip => VerificationStrings.VerificationBadgeTooltip(
        state.HasOverride ? VerificationStrings.VerificationBadgeSourceWorkspace : VerificationStrings.VerificationBadgeSourceGlobal,
        workspace);

    /// <summary>Re-reads the active workspace's policy snapshot; called when the active session changes.</summary>
    public void Refresh()
    {
        if (disposed)
        {
            return;
        }

        workspace = ResolveWorkspace();
        state = service.WorkspaceState(workspace);
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Tooltip));
    }

    /// <summary>Re-raises the computed texts after a language switch.</summary>
    public void RefreshText()
    {
        if (disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Tooltip));
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        service.Changed -= OnPolicyChanged;
    }

    private string ResolveWorkspace()
    {
        var active = workspaceDirectory();
        return WorkspacePath.Normalize(string.IsNullOrWhiteSpace(active) ? fallbackWorkspace : active);
    }

    private void OnPolicyChanged(object? sender, VerificationChangedEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId == uiThread)
        {
            Refresh();
            return;
        }

        Dispatcher.UIThread.Post(Refresh);
    }
}
