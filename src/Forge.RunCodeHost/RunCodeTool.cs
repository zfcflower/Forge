using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using CodeExecutionOptions = Forge.Plugin.Sdk.CodeExecutionOptions;

namespace Forge.RunCodeHost;

/// <summary>
/// <c>run_code</c> as the main program exposes it: AOT-safe tool that validates the arguments locally and runs one script
/// through the script worker supervisor. The base description is built from the budgets alone, so it stays byte-identical
/// while tools change.
/// </summary>
public sealed class RunCodeTool : ITool, IToolChangesWorkingTree
{
    public const string Name = "run_code";

    private static readonly string SchemaJson =
        """{"type":"object","properties":{"code":{"type":"string","description":"C# script body (top-level await/var/return; final expression is result)."},"timeoutSeconds":{"type":"integer","minimum":1,"description":"Timeout in whole seconds (clamped to max); approval-card waits pause it, up to """
        + RunBudget.ApprovalWaitCap.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)
        + """ s per run."},"background":{"type":"boolean","description":"Run in background and return immediately; notifies via <background-result> (do not poll)."}},"required":["code"],"additionalProperties":false}""";

    private readonly RunCodeService service;
    private readonly IToolRegistry registry;
    private readonly RunCodeProxyOptions options;
    private Published? published;

    internal RunCodeTool(RunCodeService service, IToolRegistry registry, RunCodeProxyOptions options)
    {
        this.service = service;
        this.registry = registry;
        this.options = options;
    }

    public ToolDefinition Definition
    {
        get
        {
            var execution = CurrentExecution;
            var fingerprint = RunCodeToolSurface.Fingerprint(options.DefaultTimeout, options.MaxTimeout, execution);
            var current = Volatile.Read(ref published);
            if (current is null || fingerprint != current.Fingerprint)
            {
                // The fingerprint and the definition built from it are one object, so a concurrent reader can never pair
                // one thread's fingerprint with another thread's definition.
                current = new Published(
                    fingerprint, new ToolDefinition(Name, RunCodeDescription.Build(options, execution), SchemaJson));
                Volatile.Write(ref published, current);
            }

            return current.Definition;
        }
    }

    private sealed record Published(int Fingerprint, ToolDefinition Definition);

    /// <summary>Runs code, and says so: the script worker cannot touch files, the network or processes directly.</summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Execute;

    /// <summary>
    /// The bounds in force right now: the live provider when one is configured, else the fixed options. A provider that
    /// answers null is a misconfiguration and throws; each answer is clamped so a later zero or negative bound cannot turn
    /// into a semaphore that never admits an inner call.
    /// </summary>
    private CodeExecutionOptions CurrentExecution =>
        options.ExecutionProvider is { } provider
            ? (provider() ?? throw new InvalidOperationException(
                "RunCodeProxyOptions.ExecutionProvider returned null; the run_code execution bounds are never optional."))
                .Clamped()
            : options.Execution;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        var execution = CurrentExecution;
        if (!TryParseArguments(call.ArgumentsJson, execution, out var code, out var timeout, out var background, out var argumentError))
        {
            return new ToolResult(argumentError, IsError: true);
        }

        var declarations = RunCodeToolSurface.Declarations(registry.Tools, context);
        if (background)
        {
            if (context.BackgroundJobs is null)
            {
                return new ToolResult("Background scripts are not available in this context.", IsError: true);
            }

            ct.ThrowIfCancellationRequested();
            var handle = await context.BackgroundJobs.StartAsync(
                BackgroundJobKinds.CodeMode,
                "Code Mode script",
                new BackgroundJobLaunch(context.WorkingDirectory, call.ArgumentsJson, call.Id),
                async (reportOutput, token) =>
                {
                    var jobContext = context with { BackgroundJobs = null, Progress = reportOutput, YieldSlot = null };
                    var completed = await service
                        .InvokeCodeAsync(registry, execution, code, declarations, timeout, jobContext, token)
                        .ConfigureAwait(false);
                    return new BackgroundJobResult(completed.IsError, completed.Text, completed.Footer);
                }).ConfigureAwait(false);
            return new ToolResult(
                $"run_code started in the background (job id: {handle.Id}). You will receive a <background-result kind=\"codemode\" id=\"{handle.Id}\"> when it finishes; do not poll for completion.");
        }

        return await service
            .InvokeCodeAsync(registry, execution, code, declarations, timeout, context, ct)
            .ConfigureAwait(false);
    }

    private bool TryParseArguments(
        string argumentsJson,
        CodeExecutionOptions execution,
        out string code,
        out TimeSpan timeout,
        out bool background,
        out string error)
    {
        code = string.Empty;
        timeout = options.DefaultTimeout;
        background = false;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            error = "run_code needs {\"code\": \"...\"}.";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException ex)
        {
            error = $"run_code arguments are not valid JSON: {ex.Message}";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "run_code arguments must be a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String)
            {
                error = "run_code requires a 'code' string.";
                return false;
            }

            code = codeElement.GetString() ?? string.Empty;
            if (code.Trim().Length == 0)
            {
                error = "run_code requires a non-empty 'code' script.";
                return false;
            }

            var scriptBytes = OutputText.ByteCount(code);
            if (scriptBytes > execution.MaxScriptBytes)
            {
                error = string.Create(
                    CultureInfo.InvariantCulture,
                    $"The script is {scriptBytes} bytes; the limit is {execution.MaxScriptBytes}.");
                return false;
            }

            if (root.TryGetProperty("timeoutSeconds", out var timeoutElement) &&
                timeoutElement.ValueKind != JsonValueKind.Null)
            {
                if (timeoutElement.ValueKind != JsonValueKind.Number ||
                    !timeoutElement.TryGetDouble(out var seconds) ||
                    !double.IsFinite(seconds) ||
                    seconds < 1 ||
                    seconds != Math.Floor(seconds))
                {
                    error = "'timeoutSeconds' must be a positive whole number.";
                    return false;
                }

                timeout = ClampSeconds(seconds);
            }

            if (root.TryGetProperty("background", out var backgroundElement) &&
                backgroundElement.ValueKind != JsonValueKind.Null)
            {
                if (backgroundElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "'background' must be a boolean.";
                    return false;
                }

                background = backgroundElement.GetBoolean();
            }

            return true;
        }
    }

    private TimeSpan ClampSeconds(double seconds)
    {
        var maximum = options.MaxTimeout;
        if (seconds >= maximum.TotalSeconds)
        {
            return maximum;
        }

        var requested = TimeSpan.FromSeconds(seconds);
        return requested < maximum ? requested : maximum;
    }
}
