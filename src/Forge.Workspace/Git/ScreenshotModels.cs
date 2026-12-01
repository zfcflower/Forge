namespace Forge.Workspace;

/// <summary>
/// One screen that was captured, matched by file name. <see cref="Name"/> is the file name without extension, made safe for
/// a git tree entry and a URL (letters, digits, <c>.</c>, <c>_</c>, <c>-</c>). An image that exists on one side only is kept:
/// the other path is null and the rendered table says so. The paths are local files; the published names are
/// <see cref="BeforeFileName"/> and <see cref="AfterFileName"/>.
/// </summary>
public sealed record ScreenshotPair(string Name, string? BeforePath, string? AfterPath)
{
    public string BeforeFileName => Name + "-before.png";

    public string AfterFileName => Name + "-after.png";

    public bool HasBefore => BeforePath is not null;

    public bool HasAfter => AfterPath is not null;
}

/// <summary>
/// One captured image handed back to the caller as bytes (wave W17a): the runner reads it before the capture directory is
/// removed, so a tool can return it as an <c>ImageBlock</c> instead of only naming it in text. <see cref="MediaType"/> is the
/// MIME type the extension maps to (png only today, the format every capture produces).
/// </summary>
public sealed record ScreenshotImage(string FileName, string MediaType, byte[] Data);

/// <summary>How one run of the screenshot command went: which side, the exit code, whether the timeout killed it, and the end of its output.</summary>
public sealed record ScreenshotRunReport(string Side, int ExitCode, bool TimedOut, TimeSpan Duration, string OutputTail)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>
/// Outcome of <see cref="ScreenshotCapture.CaptureAsync(string, string, string?, CancellationToken)"/>. On success
/// <see cref="Pairs"/> is non-empty and <see cref="CaptureDirectory"/> holds the copied images; the caller owns that directory
/// and removes it with <see cref="ScreenshotCapture.DeleteCaptureDirectory"/> once the images are published. On failure there
/// are no images and no directory: everything the capture created is already gone.
/// </summary>
public sealed record ScreenshotCaptureResult(
    bool Success,
    string Message,
    IReadOnlyList<ScreenshotPair> Pairs,
    string? CaptureDirectory,
    ScreenshotRunReport? After,
    ScreenshotRunReport? Before,
    IReadOnlyList<string> Notes)
{
    internal static ScreenshotCaptureResult Failed(
        string message,
        ScreenshotRunReport? after = null,
        ScreenshotRunReport? before = null,
        IReadOnlyList<string>? notes = null) =>
        new(false, message, [], null, after, before, notes ?? []);
}

/// <summary>Knobs for <see cref="ScreenshotCapture"/>; the defaults are what the tool uses.</summary>
public sealed record ScreenshotCaptureOptions
{
    /// <summary>
    /// Overrides the time one run of the command may take. Without it the value from <c>.forge/screenshots.json</c> applies,
    /// else five minutes. The configuration file itself cannot go below ten seconds; this override exists so a caller
    /// can set a shorter limit deliberately.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Where the temporary worktree and the collected images are created; the system temporary directory when null.</summary>
    public string? TempRoot { get; init; }

    /// <summary>
    /// Files or directories (relative to the session worktree) that are copied into the temporary base worktree before the
    /// "before" run, but only where the base has no file of that name. A one-off capture script the agent wrote exists on the
    /// branch only; without this the "before" run could never start it. Nothing the base already has is replaced.
    /// </summary>
    public IReadOnlyList<string> OverlayPaths { get; init; } = [];
}

/// <summary>Where a step of the screenshot publication stopped.</summary>
public enum ScreenshotPublishStage
{
    /// <summary>Nothing went wrong.</summary>
    Done,

    /// <summary>The branch or the remote could not be determined.</summary>
    Remote,

    /// <summary>The images could not be stored as git objects.</summary>
    Objects,

    /// <summary>The assets branch could not be pushed.</summary>
    Push,

    /// <summary>The images are on the remote but the pull request description could not be updated.</summary>
    Body,
}

/// <summary>
/// Outcome of <see cref="ScreenshotPublisher.PublishAsync"/>. After a failure at <see cref="ScreenshotPublishStage.Body"/> the
/// images are already pushed: <see cref="AssetsCommit"/> and <see cref="Markdown"/> are then set so the section can be written
/// by hand with <c>pr_edit</c>.
/// </summary>
public sealed record ScreenshotPublishResult(
    bool Success,
    ScreenshotPublishStage Stage,
    string Message,
    GitRemoteFailureKind Failure = GitRemoteFailureKind.None,
    PrFailureReason Reason = PrFailureReason.None,
    string? AssetsRef = null,
    string? AssetsCommit = null,
    string? Markdown = null,
    string? PullRequestUrl = null);
