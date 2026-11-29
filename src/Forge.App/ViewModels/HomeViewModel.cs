using Forge.Abstractions;
using ICommand = System.Windows.Input.ICommand;

namespace Forge.App.ViewModels;

/// <summary>
/// The home page: what the main group shows while it has no tab. "Add project" is always offered; the three project cards
/// follow the current project - the repository of the session that was active last, or of the project row clicked last
/// (<see cref="Follow"/>) - and the spec card only while that project has no spec. The project and its spec count are read
/// again whenever the page comes on screen (<see cref="SetShown"/>), so a spec written in the meantime takes its card away.
/// </summary>
internal sealed class HomeViewModel : ObservableObject
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<ProjectInfo>>> listProjects;
    private readonly Func<string, CancellationToken, Task<bool>> hasSpec;
    private string? projectId;
    private ProjectInfo? project;
    private bool showSpec;
    private bool shown;
    private int reads;

    public HomeViewModel(
        ICommand addProject,
        Func<ProjectInfo, CancellationToken, Task> newWorkspace,
        Func<ProjectInfo, CancellationToken, Task> startSpec,
        Func<ProjectInfo, CancellationToken, Task> startTests,
        Func<CancellationToken, Task<IReadOnlyList<ProjectInfo>>> listProjects,
        Func<string, CancellationToken, Task<bool>> hasSpec,
        Action<Exception> onError)
    {
        this.listProjects = listProjects;
        this.hasSpec = hasSpec;
        AddProjectCommand = addProject;
        NewWorkspaceCommand = ProjectCommand(newWorkspace, onError);
        SpecCommand = ProjectCommand(startSpec, onError);
        TestsCommand = ProjectCommand(startTests, onError);
    }

    public ICommand AddProjectCommand { get; }

    public ICommand NewWorkspaceCommand { get; }

    public ICommand SpecCommand { get; }

    public ICommand TestsCommand { get; }

    public bool HasProject => project is not null;

    public string ProjectName => project?.Name ?? string.Empty;

    public bool ShowSpec => showSpec;

    /// <summary>How many cards are on show: one row of them, so the view lays out this many columns.</summary>
    public int CardCount => project is null ? 1 : showSpec ? 4 : 3;

    /// <summary>The project the cards act on changed (a session became active, a project row was clicked).</summary>
    public void Follow(string projectIdValue)
    {
        if (string.Equals(projectId, projectIdValue, StringComparison.Ordinal))
        {
            return;
        }

        projectId = projectIdValue;
        if (shown)
        {
            _ = ReadAsync();
        }
    }

    /// <summary>The main group lost its last tab (true) or got one (false).</summary>
    public void SetShown(bool value)
    {
        shown = value;
        if (value)
        {
            _ = ReadAsync();
        }
    }

    /// <summary>Resolves the followed id to a repository project and asks whether it has a spec; only the latest read applies.</summary>
    internal async Task ReadAsync()
    {
        var read = ++reads;
        ProjectInfo? found = null;
        var specFound = true;
        try
        {
            if (projectId is { } id)
            {
                var projects = await listProjects(CancellationToken.None).ConfigureAwait(true);
                found = projects.FirstOrDefault(p => p.Kind == ProjectKind.Repository && string.Equals(p.Id, id, StringComparison.Ordinal));
                if (found is not null)
                {
                    specFound = await hasSpec(found.RootPath, CancellationToken.None).ConfigureAwait(true);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A registry or spec scan that cannot be read offers what needs nothing: "add project", and no spec card.
            found = null;
        }

        if (read != reads)
        {
            return;
        }

        project = found;
        showSpec = found is not null && !specFound;
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(ShowSpec));
        OnPropertyChanged(nameof(CardCount));
    }

    /// <summary>A project card's command; the card is only on show while there is a project, so it has no enable rule.</summary>
    private AsyncRelayCommand ProjectCommand(Func<ProjectInfo, CancellationToken, Task> run, Action<Exception> onError) =>
        new(ct => project is { } current ? run(current, ct) : Task.CompletedTask, onError: onError);
}
