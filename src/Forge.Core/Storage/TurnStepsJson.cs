using System.Text.Json;

namespace Forge.Core.Storage;

/// <summary>What one step of a turn was: the model's reasoning, or one tool call.</summary>
public enum TurnStepKind
{
    /// <summary>A stretch of the model's reasoning.</summary>
    Thinking,

    /// <summary>One tool call.</summary>
    Tool,
}

/// <summary>How a step ended. <see cref="Ok"/> is the only success state; a denied call is its own outcome, not a failure.</summary>
public enum TurnStepStatus
{
    Ok,
    Error,
    Denied,
}

/// <summary>
/// One step of a turn as the transcript draws it: what ran, how long it took, which segment of the turn it belonged to and —
/// for a tool call — which call it was, so a replay can hand the step the arguments and result the stored messages already
/// carry. Times are milliseconds from the turn's start, which is the one origin both the live card and its stored row agree on.
/// <para>The durations are measured where the events land (the App's frame coalescer), so a step is a fact of the turn,
/// not something a reader re-derives from message timestamps: a read-only batch runs concurrently and its calls share
/// one interval, which no per-message arithmetic can split.</para>
/// <para><see cref="Stage"/> is the segment (1-based, in the order the turn drew them) the step sat in. The replay cuts its
/// own segments from the stored messages, which is not always the same cut (a message the page lost carries no call), so the
/// segment is what puts every step back in the card it was drawn in; zero means the row predates the key and the reader falls
/// back to the order the messages imply.</para>
/// </summary>
public sealed record TurnStepRecord(
    TurnStepKind Kind,
    string Name,
    string CallId,
    int StartMs,
    int EndMs,
    TurnStepStatus Status,
    int Stage = 0,
    string ToolKind = "")
{
    /// <summary>How long the step took; never negative, whatever a clock did in between.</summary>
    public TimeSpan Duration => TimeSpan.FromMilliseconds(Math.Max(0, EndMs - StartMs));

    /// <summary>
    /// The call started a background job: the replay draws its segment fixed-width in the background job's own colour, the
    /// same way the live turn draws it while the job runs.
    /// </summary>
    public bool Background { get; init; }
}

/// <summary>
/// The compact text a turn's steps are stored in (<c>turn_metrics.steps_json</c>): an array of objects with one-letter
/// keys — <c>k</c> kind (<c>t</c> tool, <c>x</c> thinking), <c>n</c> name, <c>c</c> call id, <c>g</c> the segment it belonged
/// to (written only when known), <c>tk</c> optional provider tool kind (written only when known), <c>b</c> <c>1</c> when the
/// call started a background job (written only when it did), <c>s</c>/<c>e</c> start and
/// end in milliseconds, <c>r</c> outcome
/// (<c>ok</c>/<c>err</c>/<c>deny</c>). Hand-written rather than serializer-based: the App is AOT-published, the shape is a
/// handful of fields, and the reader must tolerate a row a newer or older build wrote instead of failing the whole page.
/// </summary>
public static class TurnStepsJson
{
    public static string Encode(IReadOnlyList<TurnStepRecord> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
        {
            return string.Empty;
        }

        using var buffer = new MemoryStream(steps.Count * 48);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var step in steps)
            {
                writer.WriteStartObject();
                writer.WriteString("k", step.Kind == TurnStepKind.Tool ? "t" : "x");
                if (step.Name.Length > 0)
                {
                    writer.WriteString("n", step.Name);
                }

                if (step.CallId.Length > 0)
                {
                    writer.WriteString("c", step.CallId);
                }

                if (step.Stage > 0)
                {
                    writer.WriteNumber("g", step.Stage);
                }

                if (step.ToolKind.Length > 0)
                {
                    writer.WriteString("tk", step.ToolKind);
                }

                if (step.Background)
                {
                    writer.WriteNumber("b", 1);
                }

                writer.WriteNumber("s", step.StartMs);
                writer.WriteNumber("e", step.EndMs);
                writer.WriteString("r", step.Status switch
                {
                    TurnStepStatus.Error => "err",
                    TurnStepStatus.Denied => "deny",
                    _ => "ok",
                });
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The steps a stored row carries; empty (never an error) when the text is missing, empty or not the shape this
    /// build writes — an unreadable row costs the turn its bar, not the page.
    /// </summary>
    public static IReadOnlyList<TurnStepRecord> Decode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<TurnStepRecord>();
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<TurnStepRecord>();
            }

            var steps = new List<TurnStepRecord>(document.RootElement.GetArrayLength());
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var kind = Text(element, "k") == "t" ? TurnStepKind.Tool : TurnStepKind.Thinking;
                var status = Text(element, "r") switch
                {
                    "err" => TurnStepStatus.Error,
                    "deny" => TurnStepStatus.Denied,
                    _ => TurnStepStatus.Ok,
                };
                steps.Add(new TurnStepRecord(
                    kind,
                    Text(element, "n"),
                    Text(element, "c"),
                    (int)Number(element, "s"),
                    (int)Number(element, "e"),
                    status,
                    (int)Number(element, "g"),
                    Text(element, "tk"))
                {
                    Background = Number(element, "b") != 0,
                });
            }

            return steps;
        }
        catch (JsonException)
        {
            return Array.Empty<TurnStepRecord>();
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static double Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number)
                ? number
                : 0;
}
