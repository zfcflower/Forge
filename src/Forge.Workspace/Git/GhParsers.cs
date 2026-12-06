using System.Globalization;
using System.Text.Json;

namespace Forge.Workspace;

/// <summary>State of a pull request as gh reports it; an unfamiliar value is <see cref="Unknown"/>, never "open".</summary>
public enum GhPullRequestState { Unknown, Open, Closed, Merged }

/// <summary>
/// A pull request as <c>gh pr view --json ...</c> reports it. It carries no platform-specific raw value: an unrecognised
/// state or draft flag has already been mapped by <see cref="GhParsers"/>.
/// </summary>
public sealed record GhPullRequest(
    int Number,
    string Url,
    GhPullRequestState State,
    string Title,
    string Body,
    string HeadRefName,
    string BaseRefName,
    string HeadRefOid,
    bool IsDraft,
    bool IsCrossRepository);

/// <summary>How a check ended, as the one set of words the app and the agent both read.</summary>
public enum GhCheckBucket { Unknown, Pending, Pass, Fail, Skipping, Cancel }

/// <summary>
/// One CI check of a pull request. <see cref="LogRef"/> is the handle <c>gh run view</c> needs for the failed steps' log
/// (a workflow job link has one, an external status does not).
/// </summary>
public sealed record GhCheck(
    string Name,
    string Workflow,
    string Description,
    GhCheckBucket Bucket,
    string? Link,
    string? LogRef);

/// <summary>
/// Pure parsers over gh's output: text in, plain records out, no process and no I/O. Malformed or empty input yields null
/// (never an exception) and an unknown enum string yields the <c>Unknown</c> member, so a gh upgrade that adds a state
/// cannot break a read.
/// </summary>
public static class GhParsers
{
    private const string RunsSegment = "/actions/runs/";
    private const string PullSegment = "/pull/";

    public static GhPullRequest? ParsePullRequest(string json)
    {
        var dto = Deserialize(json, GhJsonContext.Default.GhPullRequestDto);
        if (dto is null || dto.Number is not { } number || string.IsNullOrEmpty(dto.Url))
        {
            return null;
        }

        return new GhPullRequest(
            number,
            dto.Url,
            MapState(dto.State),
            dto.Title ?? string.Empty,
            dto.Body ?? string.Empty,
            dto.HeadRefName ?? string.Empty,
            dto.BaseRefName ?? string.Empty,
            dto.HeadRefOid ?? string.Empty,
            dto.IsDraft ?? false,
            dto.IsCrossRepository ?? false);
    }

    /// <summary>Parses the JSON array of <c>gh pr checks --json</c>; an empty array is an empty list, malformed input is null.</summary>
    public static IReadOnlyList<GhCheck>? ParseChecks(string json)
    {
        var dtos = Deserialize(json, GhJsonContext.Default.ListGhCheckDto);
        if (dtos is null)
        {
            return null;
        }

        var checks = new List<GhCheck>(dtos.Count);
        foreach (var dto in dtos)
        {
            if (dto is null)
            {
                continue;
            }

            checks.Add(new GhCheck(
                dto.Name ?? string.Empty,
                dto.Workflow ?? string.Empty,
                dto.Description ?? string.Empty,
                MapCheckBucket(dto.Bucket, dto.State),
                string.IsNullOrEmpty(dto.Link) ? null : dto.Link,
                LogRefOf(dto.Link)));
        }

        return checks;
    }

    /// <summary>
    /// The log handle of a check: <c>&lt;run&gt;/&lt;job&gt;</c> for a workflow job link, null for anything else (a link to
    /// the run alone, an external status, a blank link), because only a job has a failed-step log.
    /// </summary>
    public static string? LogRefOf(string? link) =>
        ParseRunAndJob(link) is ({ } run, { } job)
            ? run.ToString(CultureInfo.InvariantCulture) + "/" + job.ToString(CultureInfo.InvariantCulture)
            : null;

    /// <summary>The run and job ids of a <see cref="LogRefOf"/> handle; null for anything this surface did not hand out.</summary>
    public static (long RunId, long JobId)? ParseLogRef(string? logRef)
    {
        var slash = logRef?.IndexOf('/') ?? -1;
        if (slash <= 0)
        {
            return null;
        }

        var text = logRef.AsSpan();
        var runText = text[..slash];
        var jobText = text[(slash + 1)..];
        return long.TryParse(runText, NumberStyles.None, CultureInfo.InvariantCulture, out var run) && run > 0
            && long.TryParse(jobText, NumberStyles.None, CultureInfo.InvariantCulture, out var job) && job > 0
                ? (run, job)
                : null;
    }

    /// <summary>The number in a <c>.../pull/&lt;n&gt;</c> address, or null.</summary>
    public static int? ParsePullRequestNumber(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var at = url.LastIndexOf(PullSegment, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var rest = url.AsSpan(at + PullSegment.Length);
        return ReadNumber(ref rest) is { } number && number <= int.MaxValue ? (int)number : null;
    }

    /// <summary>The last line of <paramref name="output"/> that is a pull request address, or null.</summary>
    public static string? FindPullRequestUrl(string output)
    {
        var lines = output.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("http", StringComparison.OrdinalIgnoreCase) && ParsePullRequestNumber(line) is not null)
            {
                return line;
            }
        }

        return null;
    }

    public static GhPullRequestState MapState(string? value) => Match(value) switch
    {
        "OPEN" => GhPullRequestState.Open,
        "CLOSED" => GhPullRequestState.Closed,
        "MERGED" => GhPullRequestState.Merged,
        _ => GhPullRequestState.Unknown,
    };

    /// <summary>
    /// Bucket from gh's <c>bucket</c> field; when that is missing or unfamiliar, derived from the raw check <c>state</c>.
    /// A state that is neither known pending, passing, failing nor skipped stays <see cref="GhCheckBucket.Unknown"/> –
    /// an uncertain check is never reported as a pass.
    /// </summary>
    public static GhCheckBucket MapCheckBucket(string? bucket, string? state)
    {
        switch (Match(bucket))
        {
            case "PASS":
                return GhCheckBucket.Pass;
            case "FAIL":
                return GhCheckBucket.Fail;
            case "PENDING":
                return GhCheckBucket.Pending;
            case "SKIPPING":
                return GhCheckBucket.Skipping;
            case "CANCEL":
                return GhCheckBucket.Cancel;
        }

        return Match(state) switch
        {
            "SUCCESS" => GhCheckBucket.Pass,
            "FAILURE" or "ERROR" or "TIMED_OUT" or "ACTION_REQUIRED" or "STARTUP_FAILURE" => GhCheckBucket.Fail,
            "PENDING" or "QUEUED" or "IN_PROGRESS" or "WAITING" or "REQUESTED" or "EXPECTED" => GhCheckBucket.Pending,
            "SKIPPED" or "NEUTRAL" or "STALE" => GhCheckBucket.Skipping,
            "CANCELLED" => GhCheckBucket.Cancel,
            _ => GhCheckBucket.Unknown,
        };
    }

    private static string Match(string? value) =>
        value is null ? string.Empty : value.Trim().ToUpperInvariant();

    /// <summary>
    /// Run and job id of a workflow job link, <c>https://host/owner/repo/actions/runs/&lt;run&gt;/job/&lt;job&gt;</c>.
    /// A link to the run alone yields only the run id; anything else (an external status, a blank link) yields neither.
    /// </summary>
    private static (long? RunId, long? JobId) ParseRunAndJob(string? link)
    {
        if (string.IsNullOrEmpty(link))
        {
            return (null, null);
        }

        var at = link.IndexOf(RunsSegment, StringComparison.Ordinal);
        if (at < 0)
        {
            return (null, null);
        }

        var rest = link.AsSpan(at + RunsSegment.Length);
        var runId = ReadNumber(ref rest);
        if (runId is null)
        {
            return (null, null);
        }

        long? jobId = null;
        if (rest.StartsWith("/job/", StringComparison.Ordinal))
        {
            rest = rest[5..];
            jobId = ReadNumber(ref rest);
        }
        else if (rest.StartsWith("/jobs/", StringComparison.Ordinal))
        {
            rest = rest[6..];
            jobId = ReadNumber(ref rest);
        }

        return (runId, jobId);
    }

    private static long? ReadNumber(ref ReadOnlySpan<char> text)
    {
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length]))
        {
            length++;
        }

        if (length == 0 || !long.TryParse(text[..length], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        text = text[length..];
        return value;
    }

    private static T? Deserialize<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
