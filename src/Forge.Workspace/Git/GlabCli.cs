namespace Forge.Workspace;

/// <summary>What one <c>glab</c> call answered.</summary>
public sealed record GlabResult(bool Success, string Output, string? Error)
{
    public static GlabResult Ok(string output) => new(true, output, null);

    public static GlabResult Fail(string error) => new(false, string.Empty, error);
}

/// <summary>
/// One-shot <c>glab</c> calls, in the same discipline as <see cref="GhCli"/>: one process per command, arguments through
/// <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/> (never a shell), no cache and no session state. It exists for
/// the one thing GitHub's CLI cannot do - open a merge request on GitLab - and for nothing else: Forge does not bind a
/// platform, and a repository whose origin is GitLab is served by the same one-shot rule as one whose origin is GitHub.
/// <para>A missing <c>glab</c> is an answer, not an exception: <see cref="IsAvailableAsync"/> reports false and the dock draws
/// no row for it.</para>
/// </summary>
public sealed class GlabCli
{
    /// <summary>The executable looked up on PATH when no path is configured.</summary>
    public const string DefaultExecutable = "glab";

    private readonly string? executablePath;

    public GlabCli(string? executablePath = null) =>
        this.executablePath = string.IsNullOrWhiteSpace(executablePath) ? null : executablePath.Trim();

    /// <summary>Timeout for every call; a change in the settings applies to the next one.</summary>
    public TimeSpan NetworkTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The executable this instance runs: the configured path, or the tool's name on PATH.</summary>
    public string ExecutablePath => executablePath ?? DefaultExecutable;

    /// <summary>
    /// Whether <c>glab</c> can be run at all. It asks the tool for its version, which is the cheapest question that needs no
    /// repository and no login: a merge request needs a login, but a tool that is not installed is the answer this row is
    /// about, and a login failure is reported by the command itself when the user presses it.
    /// </summary>
    public async Task<bool> IsAvailableAsync(string workingDirectory, CancellationToken ct = default)
    {
        var result = await RunAsync(workingDirectory, ["--version"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return result.Success;
    }

    /// <summary>
    /// <c>glab mr create</c>: opens the merge request the user described. Nothing is merged, and a draft is a flag on the same
    /// command.
    /// </summary>
    public async Task<GlabResult> CreateMergeRequestAsync(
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
            return GlabResult.Fail("A merge request needs a title.");
        }

        if (string.IsNullOrWhiteSpace(baseBranch) || LooksLikeOption(baseBranch)
            || string.IsNullOrWhiteSpace(headBranch) || LooksLikeOption(headBranch))
        {
            return GlabResult.Fail("A merge request needs a base branch and a head branch that are not options.");
        }

        ArgumentNullException.ThrowIfNull(body);

        // The description travels as one argument: glab has no description-file flag, and its argument vector is not a shell, so
        // the text is neither re-parsed nor interpolated. The cost is a length bound the platform imposes anyway.
        var arguments = new List<string>
        {
            "mr", "create",
            "--title", title,
            "--description", body,
            "--source-branch", headBranch.Trim(),
            "--target-branch", baseBranch.Trim(),
            "--yes",
        };
        if (draft)
        {
            arguments.Add("--draft");
        }

        var result = await RunAsync(workingDirectory, arguments, NetworkTimeout, ct).ConfigureAwait(false);
        return result.Success ? GlabResult.Ok(result.Output) : GlabResult.Fail(result.Error ?? "glab failed.");
    }

    /// <summary>One <c>glab</c> invocation; a failure is reported, never thrown, and cancellation is the one exception.</summary>
    private async Task<GlabResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ExecutablePath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // No prompt, no pager, no colour and no update notice: the same pinning GhCli does, for the same reason.
        start.Environment["NO_COLOR"] = "1";
        start.Environment["GLAB_NO_PROMPT"] = "1";
        start.Environment["GLAB_CHECK_UPDATE"] = "0";
        start.Environment["PAGER"] = "cat";

        using var process = new System.Diagnostics.Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return GlabResult.Fail("glab could not be started.");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return GlabResult.Fail(exception.Message);
        }

        process.StandardInput.Close();
        // Disposed here, not by the process: Process.Dispose leaves a stream the caller has read open, and on Windows its
        // overlapped pipe handle roots itself once read, leaking two handles per run (forge-io/R9).
        using var stdoutPipe = process.StandardOutput;
        using var stderrPipe = process.StandardError;
        using var timer = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        var output = stdoutPipe.ReadToEndAsync(linked.Token);
        var error = stderrPipe.ReadToEndAsync(linked.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process already left; the timeout answer below is the one that matters.
            }

            await DrainReadAsync(output).ConfigureAwait(false);
            await DrainReadAsync(error).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return GlabResult.Fail("glab did not answer in time.");
        }

        var text = await output.ConfigureAwait(false);
        var errors = await error.ConfigureAwait(false);
        return process.ExitCode == 0
            ? GlabResult.Ok(text)
            : GlabResult.Fail(string.IsNullOrWhiteSpace(errors) ? text : errors);
    }

    private static async Task DrainReadAsync(Task<string> readTask)
    {
        try
        {
            await readTask.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // The timed-out or cancelled process was killed; observing the pipe read avoids UnobservedTaskException.
        }
    }

    private static bool LooksLikeOption(string value) => value.TrimStart().StartsWith('-');
}
