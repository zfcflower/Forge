using System.Text.Json;
using Forge.Abstractions;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// The effective verification policy of one workspace, read from the global <c>verification</c> section of
/// <c>settings.json</c> and overridden field by field by <c>&lt;workspace&gt;/.forge/verification.json</c>.
/// </summary>
internal sealed class ForgeVerificationPolicyService(string settingsPath)
{
    private readonly string _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
        ? throw new ArgumentException("The settings path is required.", nameof(settingsPath))
        : settingsPath;

    public static string WorkspaceFilePath(string workspaceDirectory) =>
        Path.Combine(workspaceDirectory, WorkspaceLayout.ForgeDirectory, "verification.json");

    public VerificationPolicy Global => ToPolicy(ForgeSettingsStore.LoadVerificationSettings(_settingsPath, null, workspaceScope: false));

    public string? GlobalProblem
    {
        get
        {
            var problem = ForgeSettingsStore.LoadVerificationSettings(_settingsPath, null, workspaceScope: false).Problem;
            return string.IsNullOrEmpty(problem) ? null : problem;
        }
    }

    public VerificationPolicy EffectiveFor(string workspaceDirectory) =>
        ToPolicy(ForgeSettingsStore.LoadVerificationSettings(
            _settingsPath,
            string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory,
            workspaceScope: !string.IsNullOrWhiteSpace(workspaceDirectory)));

    private static VerificationPolicy ToPolicy(ForgeVerificationSettings settings) => new(
        string.Equals(settings.Mode, "formal-e2e", StringComparison.OrdinalIgnoreCase)
            ? VerificationMode.FormalE2E
            : VerificationMode.Hybrid,
        settings.RequireFullTraceability,
        settings.RejectVacuousProofs,
        settings.ExemptLegacyUnitTests);
}

internal static class ForgeSpecModeWiring
{
    private static readonly string[] ModeNoticeTools = ["write", "edit", "patch"];

    public static IReadOnlyList<ITool> WrapFileTools(
        IReadOnlyList<ITool> tools,
        Func<string, VerificationPolicy?> policyForWorkspace)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(policyForWorkspace);
        return
        [
            .. tools.Select(tool => ModeNoticeTools.Contains(tool.Definition.Name, StringComparer.Ordinal)
                ? (ITool)new SpecModeNoticeTool(tool, policyForWorkspace)
                : tool),
        ];
    }

    public static SpecTools CreateSpecTools(Func<string, VerificationPolicy?> policyForWorkspace)
    {
        ArgumentNullException.ThrowIfNull(policyForWorkspace);
        return new SpecTools(policyForWorkspace);
    }
}

/// <summary>The on-demand verification tool (<c>verify_specs</c>): Spec and static audits plus the required layer runs.</summary>
internal sealed class VerifySpecsTool : ITool
{
    private readonly VerificationEngine _engine;
    private readonly Func<string, VerificationPolicy> _policyProvider;
    private readonly ToolArguments _declared;

    public VerifySpecsTool(
        VerificationEngine engine,
        Func<string, VerificationPolicy> policyProvider)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(policyProvider);
        _engine = engine;
        _policyProvider = policyProvider;
        _declared = ToolArguments.FromSchema(Definition.InputSchemaJson);
    }

    public ToolDefinition Definition { get; } = new(
        VerificationToolNames.VerifySpecs,
        "Run the verification check on demand. `verify` (default) audits tagged Specs and static anti-cheat/traceability rules and "
        + "executes the test layers the active rules require (Formal/E2E, plus Unit in Hybrid mode); `audit` runs the Spec/static/traceability audit only. "
        + "Optional `rules`/`seed` narrow a verify run to rule ids or a reproduction seed. "
        + "Returns compact JSON: mode, passed, stage, rulesTotal, rulesCovered, gaps, diagnostics, manual, runs and nextStep.",
        """
        {"type":"object","properties":{"action":{"type":"string","enum":["verify","audit"],"description":"verify (default) or audit only."},"rules":{"type":"array","items":{"type":"string"},"description":"Optional rule ids for a targeted verification run."},"seed":{"type":"string","description":"Optional reproduction seed for targeted formal tests."}},"additionalProperties":false}
        """);

    public ToolSideEffect SideEffect => ToolSideEffect.Execute;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException exception)
        {
            return Error(ToolArgumentError.NotJson(Definition.Name, exception.Message));
        }

        using (document)
        {
            var arguments = document.RootElement;
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return Error(ToolArgumentError.NotAnObject(Definition.Name, ToolArgumentError.KindOf(arguments.ValueKind)));
            }

            if (_declared.UnknownProperty(arguments, Definition.Name) is { } unknown)
            {
                return Error(unknown);
            }

            var action = StringValue(arguments, "action")?.Trim().ToLowerInvariant() ?? "verify";
            if (action is not ("verify" or "audit"))
            {
                return Error(ToolArgumentError.Refusal(Definition.Name, "'action' must be verify or audit."));
            }

            var rules = StringArray(arguments, "rules", out var rulesError);
            if (rulesError is not null)
            {
                return Error(ToolArgumentError.Refusal(Definition.Name, rulesError));
            }

            var seed = StringValue(arguments, "seed");
            try
            {
                var policy = _policyProvider(context.WorkingDirectory);
                if (action == "audit")
                {
                    var audit = await VerificationEngine.AuditAsync(context.WorkingDirectory, policy, ct).ConfigureAwait(false);
                    return new ToolResult(audit.ToJson(), IsError: !audit.Passed);
                }

                var report = await _engine.VerifyAsync(
                        context.WorkingDirectory,
                        policy,
                        new VerificationRequest(rules, seed),
                        ct)
                    .ConfigureAwait(false);
                return new ToolResult(report.ToJson(), IsError: !report.Passed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return Error("verify_specs failed: " + exception.Message);
            }
        }
    }

    private static string? StringValue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string>? StringArray(JsonElement root, string name, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            error = $"'{name}' must be an array of strings.";
            return null;
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error = $"'{name}' must contain non-empty strings.";
                return null;
            }

            list.Add(item.GetString()!.Trim());
        }

        return list.Count == 0 ? null : list;
    }

    private static ToolResult Error(string message) => new(message, IsError: true);
}

/// <summary>Workspace probes deciding whether the spec/verification tool surface is offered.</summary>
internal static class ForgeWorkspaceTools
{
    public static bool HasSpecs(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return false;
        }

        try
        {
            return Task.Run(async () => (await new SpecGraph(workspacePath).ListAllAsync().ConfigureAwait(false)).Count > 0)
                .GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Forge.Logging.ForgeLog.Warn("spec", $"spec scan of '{workspacePath}' failed: {exception.Message}", exception);
            return false;
        }
    }

    public static bool HasVerification(string workspacePath, bool hasSpecs)
    {
        if (hasSpecs)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return false;
        }

        if (File.Exists(Path.Combine(workspacePath, ".forge", "verification.json")))
        {
            return true;
        }

        if (SolutionReferencesVerificationProject(workspacePath))
        {
            return true;
        }

        const int MaxDirs = 256;
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var queue = new Queue<(string Dir, int Depth)>();
        string[] roots =
        [
            workspacePath,
            Path.Combine(workspacePath, "tests"),
            Path.Combine(workspacePath, "test"),
            Path.Combine(workspacePath, "src"),
            Path.Combine(workspacePath, "packages"),
        ];
        foreach (var root in roots)
        {
            if (Directory.Exists(root) && visited.Add(root))
            {
                queue.Enqueue((root, 0));
            }
        }

        while (queue.Count > 0 && visited.Count <= MaxDirs)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                foreach (var csproj in Directory.EnumerateFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly))
                {
                    if (IsVerificationProject(csproj))
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Forge.Logging.ForgeLog.Warn("verification", $"verification scan skipped '{dir}': {exception.Message}", exception);
            }

            if (depth >= 2)
            {
                continue;
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name)
                        || name.StartsWith('.')
                        || name is "bin" or "obj" or "node_modules" or "artifacts" or "dist" or "build" or "target" or "coverage" or "vendor")
                    {
                        continue;
                    }

                    if (visited.Count < MaxDirs && visited.Add(sub))
                    {
                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Forge.Logging.ForgeLog.Warn("verification", $"verification scan skipped '{dir}': {exception.Message}", exception);
            }
        }

        return false;

        static bool IsVerificationProject(string path)
        {
            var file = Path.GetFileNameWithoutExtension(path);
            return file.EndsWith(".FormalTests", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".E2ETests", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".Specs", StringComparison.OrdinalIgnoreCase)
                || file.Contains("Verification", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool SolutionReferencesVerificationProject(string workspaceRoot)
    {
        try
        {
            const int MaxSolutionBytes = 256 * 1024;
            foreach (var pattern in new[] { "*.slnx", "*.sln" })
            {
                foreach (var sln in Directory.EnumerateFiles(workspaceRoot, pattern, SearchOption.TopDirectoryOnly))
                {
                    var info = new FileInfo(sln);
                    if (info.Length > MaxSolutionBytes)
                    {
                        continue;
                    }

                    var text = File.ReadAllText(sln);
                    if (text.Contains(".FormalTests.csproj", StringComparison.OrdinalIgnoreCase)
                        || text.Contains(".E2ETests.csproj", StringComparison.OrdinalIgnoreCase)
                        || text.Contains(".Specs.csproj", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("Verification", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("verification", $"solution scan skipped '{workspaceRoot}': {exception.Message}", exception);
        }

        return false;
    }
}
