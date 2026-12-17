using System.ComponentModel;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Workbench;
using Forge.Workspace;

namespace Forge.App.ViewModels;

/// <summary>
/// The home page's wiring: what the main group shows while it has no tab (<see cref="HomeViewModel"/>), the project it
/// follows, and the two flow cards, which open a new root session and start its workflow at once.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private const string SpecWorkflow = "brainstorming";
    private const string TestsWorkflow = "hardening-tests";

    public HomeViewModel Home { get; }

    private HomeViewModel CreateHome() =>
        new(
            AddProjectCommand,
            (project, ct) => Projects.NewWorkspaceAsync(project, ct),
            (project, ct) => StartHomeFlowAsync(project, SpecWorkflow, HomeStrings.HomeSpecPrompt, ct),
            (project, ct) => StartHomeFlowAsync(project, TestsWorkflow, HomeStrings.HomeTestsPrompt, ct),
            ct => composition.Projects.ListAsync(ct),
            async (root, ct) => (await new SpecGraph(root).ListAllAsync(ct).ConfigureAwait(false)).Count > 0,
            OnCommandFailed);

    /// <summary>The home page is on screen exactly while the main group has no tab to show.</summary>
    private void OnMainTabsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabGroupModel.ActiveTab))
        {
            Home.SetShown(Workbench.MainTabs.ActiveTab is null);
        }
    }

    /// <summary>
    /// Opens the new session and sends <paramref name="prompt"/> under the workflow - the card's click, or the dialog it
    /// opened, was the confirmation. A dialog the user cancelled, or a handover that kept the old session, opens nothing new:
    /// the active session is then the one from before, and it is left as it is. The turn runs on its own; the card does not
    /// wait for it.
    /// </summary>
    private async Task StartHomeFlowAsync(ProjectInfo project, string workflow, string prompt, CancellationToken ct)
    {
        var before = activeSession;
        await OpenHomeSessionAsync(project, ct).ConfigureAwait(true);
        if (activeSession is not { IsReadOnlyView: false } session || ReferenceEquals(session, before))
        {
            return;
        }

        _ = session.StartFlowAsync(prompt, OrchestrationChoice.ForWorkflow(workflow));
    }

    /// <summary>
    /// Where a flow card's session goes. The project's own checkout with nobody in it takes a root session at once - the
    /// click was the confirmation. A checkout that already has a session asks first, in the new-workspace dialog with its
    /// "start in a new workspace" switch on: kept on, a new worktree and branch take the session; turned off, the checkout
    /// gets a new root session through the same handover a new root session on an occupied branch always goes through.
    /// </summary>
    private async Task OpenHomeSessionAsync(ProjectInfo project, CancellationToken ct)
    {
        var root = project.RootPath;
        var create = new SessionCreate(root, ProjectStrings.WorktreeSessionTitle())
        {
            ProjectId = project.Id,
            WorktreePath = root,
            Branch = await LiveBranchAsync(root, null).ConfigureAwait(true),
        };

        WorktreeOccupiedException occupied;
        try
        {
            var session = await BackgroundRead.RunAsync(token => composition.Catalog.CreateAsync(create, token), ct)
                .ConfigureAwait(true);
            await OpenSessionAsync(session, ct).ConfigureAwait(true);
            await Projects.RefreshAsync(ct).ConfigureAwait(true);
            return;
        }
        catch (WorktreeOccupiedException exception)
        {
            occupied = exception;
        }

        var choice = await PickNewBranchAsync(
                new NewBranchRequest(root, Projects.DefaultBranchName(), OfferSparse: true, OfferCheckout: true),
                ct)
            .ConfigureAwait(true);
        if (choice is null)
        {
            return;
        }

        if (!choice.InCheckout)
        {
            await Projects.NewWorktreeSessionAsync(project, choice, ct).ConfigureAwait(true);
            return;
        }

        var holder = await BackgroundRead
            .RunAsync(token => composition.Sessions.GetSessionAsync(occupied.HolderSessionId, token), ct)
            .ConfigureAwait(true);
        if (holder is null)
        {
            await ShowOccupiedAsync(occupied, null, ct).ConfigureAwait(true);
            return;
        }

        await NewRootSessionAsync(holder, create, ct).ConfigureAwait(true);
    }
}
