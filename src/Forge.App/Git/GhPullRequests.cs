using System.Globalization;
using System.Text;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>One read of <c>gh</c>: the value when it succeeded, the reason it did not when it failed.</summary>
internal readonly record struct GhRead<T>(bool Success, T? Value, string Error)
    where T : class
{
    public static GhRead<T> Ok(T value) => new(true, value, string.Empty);

    public static GhRead<T> Fail(string error) => new(false, null, error);
}

/// <summary>A created pull request: the number and address gh printed.</summary>
internal sealed record GhPullRequestReference(int Number, string Url);

/// <summary>A job log with the fact that gh already had to cut it.</summary>
internal sealed record GhLogText(string Text, bool Truncated);

/// <summary>
/// The one-shot <c>gh</c> surface of the app: the pull request commands the dock's 打开 PR row and the CI fix chain need,
/// built like <see cref="RemotePairing"/> — one process per call, arguments listed (never a shell), the JSON parsed by
/// <see cref="GhParsers"/>. Nothing is cached and no state is kept between calls. The executable is read on every call
/// through <see cref="ConfiguredGh"/>, so a change of the gh path preference applies to the next one.
/// </summary>
internal sealed class GhPullRequests(ConfiguredGh gh)
{
    private const string PullRequestFields =
        "number,url,state,title,body,headRefName,baseRefName,headRefOid,isDraft,isCrossRepository";

    private const string CheckFields = "name,state,bucket,link,workflow,description";

    /// <summary>Cap on a returned job log; the end of the log is kept when it is exceeded.</summary>
    private const int MaxLogCharacters = 8 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The pull request of the current branch in <paramref name="workingDirectory"/>, or the reason there is none.</summary>
    public async Task<GhRead<GhPullRequest>> ViewAsync(string workingDirectory, CancellationToken ct = default)
    {
        var arguments = new List<string> { "pr", "view", "--json", PullRequestFields };
        var result = await gh.Cli.RunAsync(workingDirectory, arguments, null, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return GhRead<GhPullRequest>.Fail(Failure(result, "Could not read the pull request."));
        }

        return GhParsers.ParsePullRequest(result.StandardOutput) is { } pullRequest
            ? GhRead<GhPullRequest>.Ok(pullRequest)
            : GhRead<GhPullRequest>.Fail("Could not read the pull request: gh printed something that is not one.");
    }

    /// <summary>
    /// <c>gh pr create</c>. The body goes through a temporary file, so its text never becomes part of a command line.
    /// Never forced, never merged: this only opens the pull request the user described.
    /// </summary>
    public async Task<GhRead<GhPullRequestReference>> CreateAsync(
        string workingDirectory,
        string title,
        string body,
        string baseBranch,
        string headBranch,
        bool draft,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return GhRead<GhPullRequestReference>.Fail("A pull request needs a title.");
        }

        if (string.IsNullOrWhiteSpace(baseBranch) || LooksLikeOption(baseBranch))
        {
            return GhRead<GhPullRequestReference>.Fail($"'{baseBranch}' is not a valid base branch.");
        }

        if (string.IsNullOrWhiteSpace(headBranch) || LooksLikeOption(headBranch))
        {
            return GhRead<GhPullRequestReference>.Fail($"'{headBranch}' is not a valid head branch.");
        }

        ArgumentNullException.ThrowIfNull(body);

        var bodyFile = Path.Combine(Path.GetTempPath(), "forge-pr-create-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            await File.WriteAllTextAsync(bodyFile, body, Utf8NoBom, ct).ConfigureAwait(false);

            var arguments = new List<string>
            {
                "pr", "create",
                "--title", title,
                "--body-file", bodyFile,
                "--base", baseBranch.Trim(),
                "--head", headBranch.Trim(),
            };
            if (draft)
            {
                arguments.Add("--draft");
            }

            var result = await gh.Cli.RunAsync(workingDirectory, arguments, null, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return GhRead<GhPullRequestReference>.Fail(Failure(result, "Could not create the pull request."));
            }

            var url = GhParsers.FindPullRequestUrl(result.StandardOutput);
            var number = GhParsers.ParsePullRequestNumber(url);
            return number is { } known
                ? GhRead<GhPullRequestReference>.Ok(new GhPullRequestReference(known, url ?? string.Empty))
                : GhRead<GhPullRequestReference>.Fail(
                    "The pull request was created, but gh printed no address for it. Open it in the browser to check.");
        }
        finally
        {
            try
            {
                File.Delete(bodyFile);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A temporary file left behind is the operating system's cleanup problem; the command already ran.
            }
        }
    }

    /// <summary>
    /// <c>gh pr ready &lt;n&gt;</c> or <c>gh pr ready &lt;n&gt; --undo</c>: a draft becomes reviewable, or goes back to being one.
    /// Both are one-shot commands, and neither merges, closes or changes what the pull request says. gh answers "already
    /// ready" / "already a draft" with a non-zero exit code, which is the state that was asked for and not a failure.
    /// </summary>
    public async Task<GhRead<GhDone>> SetDraftAsync(
        string workingDirectory,
        int number,
        bool draft,
        CancellationToken ct = default)
    {
        if (number < 1)
        {
            return GhRead<GhDone>.Fail("That is not a pull request number.");
        }

        var arguments = new List<string> { "pr", "ready", number.ToString(CultureInfo.InvariantCulture) };
        if (draft)
        {
            arguments.Add("--undo");
        }

        var result = await gh.Cli.RunAsync(workingDirectory, arguments, null, ct).ConfigureAwait(false);
        if (result.Success)
        {
            return GhRead<GhDone>.Ok(GhDone.Value);
        }

        // gh exits non-zero when the pull request is already in the state that was asked for; that is the answer, not an error.
        var text = result.StandardOutput + " " + result.StandardError;
        if (text.Contains("already", StringComparison.OrdinalIgnoreCase))
        {
            return GhRead<GhDone>.Ok(GhDone.Value);
        }

        return GhRead<GhDone>.Fail(Failure(result, draft ? "Could not turn it back into a draft." : "Could not mark it ready."));
    }

    /// <summary>
    /// <c>gh pr reopen &lt;n&gt;</c>: a closed pull request is opened again. Reopening says nothing about merging - it puts back
    /// the pull request that was there, with its checks and its comments.
    /// </summary>
    public async Task<GhRead<GhDone>> ReopenAsync(string workingDirectory, int number, CancellationToken ct = default)
    {
        if (number < 1)
        {
            return GhRead<GhDone>.Fail("That is not a pull request number.");
        }

        var result = await gh.Cli
            .RunAsync(workingDirectory, ["pr", "reopen", number.ToString(CultureInfo.InvariantCulture)], null, ct)
            .ConfigureAwait(false);
        return result.Success
            ? GhRead<GhDone>.Ok(GhDone.Value)
            : GhRead<GhDone>.Fail(Failure(result, "Could not reopen the pull request."));
    }

    /// <summary>
    /// <c>gh pr checks &lt;n&gt; --json</c>. gh exits 8 while checks are pending and 1 when some failed but prints the JSON
    /// either way, so a valid array on stdout is the answer whatever the exit code says; no checks at all is an empty list,
    /// never an error.
    /// </summary>
    public async Task<GhRead<IReadOnlyList<GhCheck>>> ChecksAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default)
    {
        if (number <= 0)
        {
            return GhRead<IReadOnlyList<GhCheck>>.Fail($"{number} is not a valid pull request number.");
        }

        var arguments = new List<string>
        {
            "pr", "checks", number.ToString(CultureInfo.InvariantCulture), "--json", CheckFields,
        };
        var result = await gh.Cli.RunAsync(workingDirectory, arguments, null, ct).ConfigureAwait(false);
        if (!result.TimedOut && !result.StartFailed)
        {
            var text = result.StandardOutput.Trim();
            if (text.StartsWith('['))
            {
                if (GhParsers.ParseChecks(text) is { } checks)
                {
                    return GhRead<IReadOnlyList<GhCheck>>.Ok(checks);
                }

                return GhRead<IReadOnlyList<GhCheck>>.Fail("Could not read the checks: gh printed something that is not a list.");
            }

            if (text.Length == 0
                && (result.Success || result.StandardError.Contains("no checks reported", StringComparison.OrdinalIgnoreCase)))
            {
                // No checks registered (yet) is an empty read, not a failure; gh says it either way depending on its version.
                return GhRead<IReadOnlyList<GhCheck>>.Ok([]);
            }
        }

        return GhRead<IReadOnlyList<GhCheck>>.Fail(Failure(result, "Could not read the checks."));
    }

    /// <summary>
    /// <c>gh run view &lt;run&gt; --job &lt;job&gt; --log-failed</c> for a handle <see cref="GhParsers.LogRefOf"/> made. The
    /// tail is kept: a failure is at the bottom, and a head-only capture would return the noise and drop the cause.
    /// </summary>
    public async Task<GhRead<GhLogText>> CheckLogAsync(string workingDirectory, string logRef, CancellationToken ct = default)
    {
        if (GhParsers.ParseLogRef(logRef) is not (var runId, var jobId))
        {
            return GhRead<GhLogText>.Fail($"'{logRef}' is not a job log handle.");
        }

        var arguments = new List<string>
        {
            "run", "view", runId.ToString(CultureInfo.InvariantCulture),
            "--job", jobId.ToString(CultureInfo.InvariantCulture),
            "--log-failed",
        };

        var options = new GhRunOptions { MaxCapturedCharacters = MaxLogCharacters, KeepTail = true };
        var result = await gh.Cli.RunAsync(workingDirectory, arguments, options, ct).ConfigureAwait(false);
        return result.Success
            ? GhRead<GhLogText>.Ok(new GhLogText(result.StandardOutput, result.IsTruncated))
            : GhRead<GhLogText>.Fail(Failure(result, "Could not read the job log."));
    }

    /// <summary>gh would read an argument that starts with <c>-</c> as an option rather than a value.</summary>
    private static bool LooksLikeOption(string value) => value.TrimStart().StartsWith('-');

    /// <summary>One line of gh's own words: what it printed, or that it timed out.</summary>
    private static string Failure(GhCommandResult result, string action)
    {
        if (result.StartFailed)
        {
            return action + " " + result.StandardError.Trim();
        }

        if (result.TimedOut)
        {
            return action + " The command line tool timed out.";
        }

        var text = (result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput).Trim();
        if (text.Length == 0)
        {
            return action;
        }

        return action + " " + (text.Length <= ShortestDetailCharacters ? text : text[..ShortestDetailCharacters] + "...");
    }

    /// <summary>Characters of gh's own words a failure carries: enough to recognise it, short enough for a toast.</summary>
    private const int ShortestDetailCharacters = 500;
}

/// <summary>
/// The answer of a <c>gh</c> command that only has to have happened: there is no value to read back, and a failure is the only
/// other outcome. It exists so those two calls do not have to invent a payload.
/// </summary>
internal sealed record GhDone
{
    public static GhDone Value { get; } = new();
}
