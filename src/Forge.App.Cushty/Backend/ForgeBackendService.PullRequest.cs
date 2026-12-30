using System.Text;
using Forge.App.Localization;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

internal sealed partial class ForgeBackendService
{
    private const string PullRequestFields =
        "number,url,state,title,body,headRefName,baseRefName,headRefOid,isDraft,isCrossRepository";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async Task<string> LoadPlanPullRequestBodyAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        try
        {
            var summary = await _todos.GetPlanSummaryAsync(sessionId, ct).ConfigureAwait(false);
            var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
            var groups = await _todos.ListGroupsAsync(sessionId, ct).ConfigureAwait(false);
            var body = PrBodyRenderer.Render(summary, items, groups);
            return body.Length > 0 ? body : string.Empty;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("ship", $"could not render the plan for the pull request body: {ex.Message}");
            return string.Empty;
        }
    }

    public async Task<GhPullRequest?> ReadPullRequestAsync(string workingDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        try
        {
            var gh = CreateGhCli();
            var result = await gh.RunAsync(workingDirectory, ["pr", "view", "--json", PullRequestFields], null, ct)
                .ConfigureAwait(false);
            return result.Success ? GhParsers.ParsePullRequest(result.StandardOutput) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ForgeLog.Warn("ship", $"could not read the branch's pull request: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> IsGlabAvailableAsync(string workingDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return false;
        }

        try
        {
            return await CreateGlabCli().IsAvailableAsync(workingDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ForgeLog.Warn("ship", $"could not ask glab whether it is installed: {ex.Message}");
            return false;
        }
    }

    public async Task<(bool Ok, string Message)> CreatePullRequestAsync(
        string workingDirectory,
        string title,
        string body,
        string baseBranch,
        string headBranch,
        bool draft,
        CancellationToken ct = default)
    {
        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length == 0)
        {
            return (false, Loc.Instance["git.ship.error.prTitleRequired"]);
        }

        if (string.IsNullOrWhiteSpace(baseBranch) || LooksLikeCommandOption(baseBranch))
        {
            return (false, Loc.Instance.Format("git.ship.error.prInvalidBase", baseBranch));
        }

        if (string.IsNullOrWhiteSpace(headBranch) || LooksLikeCommandOption(headBranch))
        {
            return (false, Loc.Instance.Format("git.ship.error.prInvalidHead", headBranch));
        }

        var bodyFile = Path.Combine(Path.GetTempPath(), "forge-pr-create-" + Guid.NewGuid().ToString("N") + ".md");
        try
        {
            await File.WriteAllTextAsync(bodyFile, body, Utf8NoBom, ct).ConfigureAwait(false);
            var arguments = new List<string>
            {
                "pr", "create",
                "--title", trimmedTitle,
                "--body-file", bodyFile,
                "--base", baseBranch.Trim(),
                "--head", headBranch.Trim(),
            };
            if (draft)
            {
                arguments.Add("--draft");
            }

            var result = await CreateGhCli().RunAsync(workingDirectory, arguments, null, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return (false, Loc.Instance.Format("git.ship.error.prCreateFailed", DescribeGhFailure(result)));
            }

            var url = GhParsers.FindPullRequestUrl(result.StandardOutput);
            var number = GhParsers.ParsePullRequestNumber(url);
            return number is { } known
                ? (true, Loc.Instance.Format("git.ship.created", known))
                : (false, Loc.Instance["git.ship.error.prMissingNumber"]);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Instance.Format("git.ship.error.prCreateFailed", ex.Message));
        }
        finally
        {
            try
            {
                File.Delete(bodyFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("ship", $"could not delete the temporary PR body file '{bodyFile}': {ex.Message}");
            }
        }
    }

    public async Task<(bool Ok, string Message)> CreateMergeRequestAsync(
        string workingDirectory,
        string title,
        string body,
        string baseBranch,
        string headBranch,
        bool draft,
        CancellationToken ct = default)
    {
        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length == 0)
        {
            return (false, Loc.Instance["git.ship.error.mrTitleRequired"]);
        }

        if (string.IsNullOrWhiteSpace(baseBranch) || LooksLikeCommandOption(baseBranch)
            || string.IsNullOrWhiteSpace(headBranch) || LooksLikeCommandOption(headBranch))
        {
            return (false, Loc.Instance["git.ship.error.mrInvalidBranches"]);
        }

        try
        {
            var result = await CreateGlabCli().CreateMergeRequestAsync(
                workingDirectory,
                trimmedTitle,
                body,
                baseBranch.Trim(),
                headBranch.Trim(),
                draft,
                ct).ConfigureAwait(false);
            if (result.Success)
            {
                return (true, Loc.Instance["git.ship.createdMergeRequest"]);
            }

            var detail = string.IsNullOrWhiteSpace(result.Error)
                ? Loc.Instance["git.ship.createFailed"]
                : result.Error.Trim();
            return (false, Loc.Instance.Format("git.ship.error.mrCreateFailed", detail));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Instance.Format("git.ship.error.mrCreateFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> MarkPullRequestReadyAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default)
    {
        if (number < 1)
        {
            return (false, Loc.Instance["git.ship.error.invalidNumber"]);
        }

        try
        {
            var result = await CreateGhCli().RunAsync(
                workingDirectory,
                ["pr", "ready", number.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                null,
                ct).ConfigureAwait(false);
            if (result.Success)
            {
                return (true, Loc.Instance.Format("git.ship.ready.done", number));
            }

            var text = result.StandardOutput + " " + result.StandardError;
            return text.Contains("already", StringComparison.OrdinalIgnoreCase)
                ? (true, Loc.Instance.Format("git.ship.ready.done", number))
                : (false, Loc.Instance.Format("git.ship.error.readyFailed", DescribeGhFailure(result)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Instance.Format("git.ship.error.readyFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> ReopenPullRequestAsync(
        string workingDirectory,
        int number,
        CancellationToken ct = default)
    {
        if (number < 1)
        {
            return (false, Loc.Instance["git.ship.error.invalidNumber"]);
        }

        try
        {
            var result = await CreateGhCli().RunAsync(
                workingDirectory,
                ["pr", "reopen", number.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                null,
                ct).ConfigureAwait(false);
            return result.Success
                ? (true, Loc.Instance.Format("git.ship.reopen.done", number))
                : (false, Loc.Instance.Format("git.ship.error.reopenFailed", DescribeGhFailure(result)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Instance.Format("git.ship.error.reopenFailed", ex.Message));
        }
    }

    private GhCli CreateGhCli()
    {
        var preferences = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        var executable = string.IsNullOrWhiteSpace(preferences.GitGhPath) ? null : preferences.GitGhPath.Trim();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(preferences.GitNetworkTimeoutSeconds, 10, 600));
        return new GhCli(executable, _git) { NetworkTimeout = () => timeout };
    }

    private GlabCli CreateGlabCli()
    {
        var preferences = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(preferences.GitNetworkTimeoutSeconds, 10, 600));
        return new GlabCli { NetworkTimeout = timeout };
    }

    private static bool LooksLikeCommandOption(string value) => value.TrimStart().StartsWith('-');

    private static string DescribeGhFailure(GhCommandResult result)
    {
        if (result.StartFailed)
        {
            return string.IsNullOrWhiteSpace(result.StandardError)
                ? Loc.Instance["git.ship.error.ghStartFailed"]
                : result.StandardError.Trim();
        }

        if (result.TimedOut)
        {
            return Loc.Instance["git.ship.error.ghTimedOut"];
        }

        var text = (result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput).Trim();
        if (text.Length == 0)
        {
            return Loc.Instance.Format("git.ship.error.ghExitCode", result.ExitCode);
        }

        return text.Length <= 500 ? text : text[..500] + "...";
    }
}
