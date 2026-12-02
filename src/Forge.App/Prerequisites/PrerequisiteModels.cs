using Forge.App.Localization;

namespace Forge.App.Prerequisites;

/// <summary>How much of the product a missing prerequisite takes away. Mirrors the levels the report and the
/// environment settings section show; the text lives in the localization tables, never here.</summary>
internal enum PrerequisiteLevel
{
    /// <summary>An extension-side feature group is gone until this is fixed (runtime, <c>jit/</c>, git for projects).</summary>
    Blocking,

    /// <summary>One feature group degrades but the app stays usable (the shell dialect, PR tooling).</summary>
    Recommended,

    /// <summary>Noticed, never blocks anything (fonts, GitHub CLI).</summary>
    Optional,
}

/// <summary>The outcome of one probe. <see cref="NotOnPath"/> is a finding, not a failure: the app adopts the path it
/// found instead of asking the user to edit PATH and restart.</summary>
internal enum PrerequisiteState
{
    Ready,
    NotInstalled,
    NotOnPath,
    TooOld,

    /// <summary>Present but unusable: the wrong architecture, an incomplete runtime tree, or a publish missing <c>jit/</c>.</summary>
    Unusable,

    /// <summary>Deliberately not probed in this process (the font check before a window exists).</summary>
    Unknown,
}

internal enum PrerequisiteKind
{
    ExtensionHostComponents,
    DotNetRuntime,
    Git,
    PowerShell,
    GitHubCli,
    CjkFonts,
}

/// <summary>
/// One row of <see cref="EnvironmentReport"/>. <paramref name="Path"/> is what the app resolved (the muxer, the git
/// executable's directory); <paramref name="Searched"/> lists where the probe looked so the settings page can say what it
/// checked instead of only what it missed.
/// </summary>
internal sealed record PrerequisiteItem(
    PrerequisiteKind Kind,
    PrerequisiteLevel Level,
    PrerequisiteState State,
    string? Version,
    string? Path,
    IReadOnlyList<string> Searched,
    LocText Detail = default);

/// <summary>
/// Whether the extension side can start at all, and what to use for it. <see cref="RuntimeMuxer"/> is a muxer the host can
/// be launched through, or null when none was found; <see cref="GitDirectory"/> is the directory adopted onto the process
/// PATH (null when git already sat there or was not found).
/// </summary>
internal sealed record EnvironmentReport(
    IReadOnlyList<PrerequisiteItem> Items,
    string? RuntimeMuxer,
    string? GitDirectory)
{
    public static EnvironmentReport Empty { get; } = new([], null, null);

    public bool HasBlocking => Items.Any(static item =>
        item.Level == PrerequisiteLevel.Blocking && IsMissing(item.State));

    /// <summary>
    /// How many rows the user has something to act on: neither ready nor optional nor merely unchecked. "Unknown" is
    /// deliberately not a problem — the font check runs after this report is built, and a check that has not run must not
    /// keep the "n missing" chip on screen forever. "Not on PATH" is not one either: the app already adopted that directory,
    /// and the row only reports what it fixed.
    /// </summary>
    public int ProblemCount => Items.Count(static item =>
        item.Level != PrerequisiteLevel.Optional && IsMissing(item.State));

    public bool HasProblems => ProblemCount > 0;

    private static bool IsMissing(PrerequisiteState state) => state is
        PrerequisiteState.NotInstalled or PrerequisiteState.TooOld or PrerequisiteState.Unusable;

    public PrerequisiteItem? Find(PrerequisiteKind kind) => Items.FirstOrDefault(item => item.Kind == kind);
}
