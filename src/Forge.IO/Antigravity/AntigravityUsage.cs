using System.Globalization;
using System.Text.Json;

namespace Forge.IO.Antigravity;

/// <summary>One quota window of an Antigravity account, as <c>agy usage</c> reports it.</summary>
/// <param name="Name">The window's name, such as <c>Weekly Limit Remaining</c>.</param>
/// <param name="Window">The agent's short window name (<c>weekly</c>, <c>5h</c>), empty when it gave none.</param>
/// <param name="Remaining">The share still available, 0..1; null when the agent reported no number.</param>
/// <param name="ResetAt">When the window refills; null when the agent gave no usable time.</param>
/// <param name="Disabled">True for a window the agent says does not currently apply.</param>
public sealed record AntigravityQuotaBucket(
    string Name,
    string Window,
    double? Remaining,
    DateTimeOffset? ResetAt,
    bool Disabled);

/// <summary>One group of models that shares a quota (Gemini, Claude and GPT).</summary>
public sealed record AntigravityQuotaGroup(string Name, IReadOnlyList<AntigravityQuotaBucket> Buckets);

/// <summary>One reading of the account's quota: what <c>agy usage</c> answered, and when.</summary>
public sealed record AntigravityQuota(DateTimeOffset ReadAt, IReadOnlyList<AntigravityQuotaGroup> Groups);

/// <summary>
/// Reads the account's windows from <c>agy usage --output-format json</c>.
/// <para>
/// This is the only place Antigravity's quota is visible: the ACP protocol reports context use and per-turn tokens, not the
/// subscription windows. The call is a network round trip measured at 5.7–7.1 seconds, so callers read it in the background
/// and show the last reading with its timestamp rather than blocking a window on it. The ACP client never touches credentials —
/// <c>agy</c> does — so this class only runs the official CLI and parses what it prints.
/// </para>
/// </summary>
public static class AntigravityUsage
{
    /// <summary>Runs the CLI and parses its answer; null when it failed or printed something this reader does not know.</summary>
    public static async Task<AntigravityQuota?> ReadAsync(
        string executable,
        IProcessRunner runner,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(runner);

        var result = await runner.ExecuteAsync(
                new ProcessRequest
                {
                    FileName = executable,
                    Arguments = ["usage", "--output-format", "json"],
                    WorkingDirectory = workingDirectory,
                    Timeout = timeout,
                    MaxStdoutBytes = 512 * 1024,
                    MaxStderrBytes = 64 * 1024,
                },
                cancellationToken)
            .ConfigureAwait(false);
        return result.Success ? Parse(result.Stdout, DateTimeOffset.UtcNow) : null;
    }

    /// <summary>Parses the CLI's JSON. Null when its status is not <c>SUCCESS</c> or the shape is not the one it documents.</summary>
    public static AntigravityQuota? Parse(string json, DateTimeOffset readAt)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (!string.Equals(AcpJson.GetString(root, "status"), "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!AcpJson.TryGetObject(root, "command", out var command)
                || !AcpJson.TryGetObject(command, "data", out var data)
                || !AcpJson.TryGetArray(data, "groups", out var groups))
            {
                return null;
            }

            var parsed = new List<AntigravityQuotaGroup>(2);
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object || AcpJson.GetString(group, "name") is not { Length: > 0 } name)
                {
                    continue;
                }

                var buckets = new List<AntigravityQuotaBucket>(2);
                if (AcpJson.TryGetArray(group, "buckets", out var reported))
                {
                    foreach (var bucket in reported.EnumerateArray())
                    {
                        if (bucket.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        buckets.Add(new AntigravityQuotaBucket(
                            AcpJson.GetString(bucket, "name") ?? "quota",
                            AcpJson.GetString(bucket, "window") ?? string.Empty,
                            AcpJson.GetDouble(bucket, "remaining_fraction"),
                            ResetAt(AcpJson.GetString(bucket, "reset_time")),
                            AcpJson.GetBoolean(bucket, "disabled")));
                    }
                }

                parsed.Add(new AntigravityQuotaGroup(name, buckets));
            }

            return parsed.Count == 0 ? null : new AntigravityQuota(readAt, parsed);
        }
    }

    /// <summary>
    /// One line for a tool result: each group's windows with the share still left. Null when there is nothing to say.
    /// </summary>
    public static string? Summarize(AntigravityQuota? quota)
    {
        if (quota is null)
        {
            return null;
        }

        var parts = new List<string>(quota.Groups.Count);
        foreach (var group in quota.Groups)
        {
            var windows = group.Buckets
                .Where(static bucket => !bucket.Disabled && bucket.Remaining is not null)
                .Select(bucket => $"{ShortWindow(bucket)} {Math.Round(bucket.Remaining!.Value * 100, MidpointRounding.AwayFromZero):0}% left")
                .ToList();
            if (windows.Count > 0)
            {
                parts.Add($"{group.Name}: {string.Join(", ", windows)}");
            }
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string ShortWindow(AntigravityQuotaBucket bucket) =>
        bucket.Window switch
        {
            "weekly" => "weekly",
            "5h" => "5h",
            _ => bucket.Name,
        };

    private static DateTimeOffset? ResetAt(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : null;
}
