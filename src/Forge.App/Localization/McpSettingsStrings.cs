#nullable enable
using Forge.Abstractions;
using Forge.Mcp;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class McpSettingsStrings
{
    public static string StatusImported(int count) =>
        SettingsMcpStatusImported(TextFormat.Number(count));

    // ------------------------------------------------------------------ diagnostics
    public static string DiagnosticFile(McpConfigDiagnostic diagnostic) =>
        SettingsMcpDiagFile(diagnostic.Source, diagnostic.Message);

    public static string DiagnosticEntry(string serverName, McpEntryIssue issue) =>
        SettingsMcpDiagEntry(serverName, IssueText(issue));

    // ------------------------------------------------------------------ row
    /// <summary>The localized run-state line of one server, ready time included.</summary>
    public static string StatusOf(McpServerState state) => state.Status switch
    {
        McpServerStatus.Ready => state.ReadyAt is { } at
            ? SettingsMcpRowReadyAt(TextFormat.Clock(at))
            : SettingsMcpRowReady,
        McpServerStatus.Starting => SettingsMcpRowStarting,
        McpServerStatus.Failed => SettingsMcpRowFailed,
        _ => SettingsMcpRowStopped,
    };

    public static string ToolsTruncated(int shown) =>
        SettingsMcpRowToolsTruncated(TextFormat.Number(shown));

    public static string SideEffect(ToolSideEffect effect) => effect switch
    {
        ToolSideEffect.Write => SettingsMcpRowSideEffectWrite,
        ToolSideEffect.Execute => SettingsMcpRowSideEffectExecute,
        _ => SettingsMcpRowSideEffectReadOnly,
    };

    public static string TestOk(string elapsed, int toolCount, string capabilities) =>
        SettingsMcpRowTestOk(elapsed, TextFormat.Number(toolCount), capabilities);

    /// <summary>The capabilities a test reported, as one line; <see cref="RowCapsNoneKey"/> when the server lists none.</summary>
    public static string Capabilities(McpServerCapabilities capabilities)
    {
        var parts = new List<string>(5);
        if (capabilities.Tools)
        {
            parts.Add(SettingsMcpRowCapTools);
        }

        if (capabilities.Prompts)
        {
            parts.Add(SettingsMcpRowCapPrompts);
        }

        if (capabilities.Resources)
        {
            parts.Add(SettingsMcpRowCapResources);
        }

        if (capabilities.Logging)
        {
            parts.Add(SettingsMcpRowCapLogging);
        }

        if (capabilities.Completions)
        {
            parts.Add(SettingsMcpRowCapCompletions);
        }

        return parts.Count == 0 ? SettingsMcpRowCapsNone : string.Join(" · ", parts);
    }

    public static string TargetGlobal(string path) =>
        SettingsMcpEditorTargetLine(SettingsMcpEditorTargetGlobal, path);

    public static string TargetProject(string path) =>
        SettingsMcpEditorTargetLine(SettingsMcpEditorTargetProject, path);

    // ------------------------------------------------------------------ validation
    /// <summary>One validation problem as a sentence, the field label resolved to the current language.</summary>
    public static string IssueText(McpEntryIssue issue)
    {
        var field = Loc.Instance[FieldKey(issue.Field)];
        return issue.Problem switch
        {
            McpEntryProblem.Required => SettingsMcpValidationRequired(field),
            McpEntryProblem.InvalidCharacter => SettingsMcpValidationInvalidCharacter(field),
            McpEntryProblem.BothSet => SettingsMcpValidationBothSet,
            McpEntryProblem.NeitherSet => SettingsMcpValidationNeitherSet,
            McpEntryProblem.NotHttpUrl => SettingsMcpValidationNotHttpUrl(field, issue.Detail ?? string.Empty),
            McpEntryProblem.OutOfRange => SettingsMcpValidationOutOfRange(field, issue.Detail ?? string.Empty),
            McpEntryProblem.DuplicateKey => SettingsMcpValidationDuplicateKey(field, issue.Detail ?? string.Empty),
            _ => field,
        };
    }

    private static string FieldKey(McpEntryField field) => field switch
    {
        McpEntryField.Name => Keys.SettingsMcpValidationFieldName,
        McpEntryField.Transport => Keys.SettingsMcpValidationFieldTransport,
        McpEntryField.Command => Keys.SettingsMcpValidationFieldCommand,
        McpEntryField.Url => Keys.SettingsMcpValidationFieldUrl,
        McpEntryField.Timeout => Keys.SettingsMcpValidationFieldTimeout,
        McpEntryField.Env => Keys.SettingsMcpValidationFieldEnv,
        McpEntryField.Headers => Keys.SettingsMcpValidationFieldHeaders,
        _ => Keys.SettingsMcpValidationFieldTransport,
    };

    public static string ImportSummary(int selected, int total) =>
        SettingsMcpImportSummary(TextFormat.Number(selected), TextFormat.Number(total));

    // ------------------------------------------------------------------ presets
    public static string PresetTitle(string id) => id switch
    {
        "filesystem" => SettingsMcpPresetFilesystem,
        "context7" => SettingsMcpPresetContext7,
        "memory" => SettingsMcpPresetMemory,
        "playwright" => SettingsMcpPresetPlaywright,
        "git" => SettingsMcpPresetGit,
        "fetch" => SettingsMcpPresetFetch,
        "time" => SettingsMcpPresetTime,
        _ => id,
    };

    public static string PresetDescription(string id) => id switch
    {
        "filesystem" => SettingsMcpPresetFilesystemDesc,
        "context7" => SettingsMcpPresetContext7Desc,
        "memory" => SettingsMcpPresetMemoryDesc,
        "playwright" => SettingsMcpPresetPlaywrightDesc,
        "git" => SettingsMcpPresetGitDesc,
        "fetch" => SettingsMcpPresetFetchDesc,
        "time" => SettingsMcpPresetTimeDesc,
        _ => string.Empty,
    };

}