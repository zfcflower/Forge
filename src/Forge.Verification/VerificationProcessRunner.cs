using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions.Logging;

namespace Forge.Verification;

/// <summary>One external command the verifier runs (the layer test projects).</summary>
public sealed record VerificationProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>The captured output of one verifier command; a non-zero exit is a failed run, not an exception.</summary>
public sealed record VerificationProcessResult(int ExitCode, string StandardOutput, string StandardError, string? StartError = null);

/// <summary>The process seam of the verification engine; tests can hand in a deterministic runner without Mock frameworks.</summary>
public interface IVerificationProcessRunner
{
    Task<VerificationProcessResult> RunAsync(VerificationProcessRequest request, CancellationToken ct = default);
}

/// <summary>Runs <c>dotnet test --project</c> in the workspace and captures bounded output.</summary>
public sealed class DotNetTestRunner : IVerificationProcessRunner
{
    public async Task<VerificationProcessResult> RunAsync(VerificationProcessRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var start = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in request.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var pair in request.Environment)
        {
            start.Environment[pair.Key] = pair.Value;
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return new VerificationProcessResult(-1, string.Empty, string.Empty, "The test process did not start.");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return new VerificationProcessResult(-1, string.Empty, string.Empty, exception.Message);
        }

        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException exception)
            {
                // The process already exited between cancellation and the kill attempt.
                ForgeLog.Warn("verification", "the cancelled test process had already exited before it could be killed.", exception);
            }

            throw;
        }

        return new VerificationProcessResult(
            process.ExitCode,
            await stdout.ConfigureAwait(false),
            await stderr.ConfigureAwait(false));
    }
}

internal sealed record ProbeEntries(
    IReadOnlyList<string> Engines,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Counterexamples);

internal static class ProbeReceiptReader
{
    public static ProbeEntries Read(string path)
    {
        var engines = new List<string>();
        var categories = new List<string>();
        var counterexamples = new List<string>();
        if (!File.Exists(path))
        {
            return new ProbeEntries(engines, categories, counterexamples);
        }

        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var typeElement)
                    || !root.TryGetProperty("value", out var valueElement)
                    || typeElement.ValueKind != JsonValueKind.String
                    || valueElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = valueElement.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                switch (typeElement.GetString())
                {
                    case "engine":
                        AddDistinct(engines, value);
                        break;
                    case "category":
                        AddDistinct(categories, value);
                        break;
                    case "counterexample":
                        AddDistinct(counterexamples, value);
                        break;
                }
            }
            catch (JsonException)
            {
                // A torn line from an aborted test process is ignored; the process failure itself still fails the run.
            }
        }

        return new ProbeEntries(engines, categories, counterexamples);
    }

    private static void AddDistinct(List<string> values, string value)
    {
        if (!values.Contains(value, StringComparer.Ordinal))
        {
            values.Add(value);
        }
    }
}

internal static class OutputTail
{
    private const int MaxLines = 8;
    private const int MaxLineChars = 240;

    public static IReadOnlyList<string> Extract(VerificationProcessResult result, bool passed)
    {
        if (passed && result.StartError is null)
        {
            return [];
        }

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.StartError))
        {
            lines.Add(Clip(result.StartError));
        }

        foreach (var line in (result.StandardOutput + "\n" + result.StandardError).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Error Message", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Assert", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Counterexample", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Seed", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Shrink", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                lines.Add(Clip(trimmed));
                if (lines.Count >= MaxLines)
                {
                    break;
                }
            }
        }

        if (lines.Count == 0)
        {
            foreach (var line in (result.StandardError + "\n" + result.StandardOutput).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    lines.Add(Clip(trimmed));
                    if (lines.Count >= 3)
                    {
                        break;
                    }
                }
            }
        }

        return lines;
    }

    private static string Clip(string value) => value.Length <= MaxLineChars ? value : value[..MaxLineChars].TrimEnd() + "…";
}

/// <summary>Reads how many tests passed from the host's summary line; an unknown format yields zero (fail-closed).</summary>
internal static class TestRunSummary
{
    private static readonly Regex BracketCounts = new(
        @"\[\+(\d+)/x(\d+)/\?(\d+)\]",
        RegexOptions.CultureInvariant);

    public static int PassedCount(VerificationProcessResult result)
    {
        foreach (var text in new[] { result.StandardOutput, result.StandardError })
        {
            Match? last = null;
            foreach (Match match in BracketCounts.Matches(text))
            {
                last = match;
            }

            if (last is not null
                && int.TryParse(last.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                return count;
            }
        }

        return 0;
    }
}
