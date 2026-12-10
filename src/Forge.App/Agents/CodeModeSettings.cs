using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.IO.Tools;
using Sdk = Forge.Plugin.Sdk;

namespace Forge.App.Agents;

/// <summary>
/// The <c>tools</c> section's four script dials (wave W14), snapshotted: how many inner tool calls of one script may be in
/// flight, how much of a single inner result and of the returned result the main program keeps, and which of the callable
/// tools the script may see.
/// <para>
/// The dials are read from <see cref="AppPreferences"/> on every use instead of being captured once, so a settings edit
/// reaches the next model request's <c>run_code</c> description and every later script without rebuilding a session host.
/// A read costs one small record and, for a non-blank list, one split of a short string; it happens once per description
/// build and once per inner tool call, each of which already pays an IPC round trip and a JSON parse.
/// </para>
/// <para>
/// The list can only ever <b>narrow</b>: which tools scripts may call at all is decided in code
/// (<see cref="CodeModeTools"/>). Every inner call still goes through the session's approval path. A blank list therefore
/// means "every candidate", never "add one"; a candidate the list leaves out is offered as a direct tool instead (the
/// placement follows the list, see <c>SessionRuntime.ScriptOnlyNames</c>).
/// </para>
/// </summary>
internal sealed record CodeModeSettings(
    int MaxConcurrentCalls,
    int InnerResultChars,
    IReadOnlyList<string> VisibleTools)
{
    /// <summary>The SDK's own defaults, the source of the concurrency bound <see cref="Default"/> carries: a script with no
    /// settings store must run as many inner calls at once as one that never touched the field. The inner-result bound is not
    /// taken from here - it is the larger of the product default and the session's inline budget.</summary>
    private static readonly Sdk.CodeExecutionOptions Defaults = new();

    /// <summary>The values in force when the runtime was assembled without the settings store.</summary>
    public static CodeModeSettings Default { get; } = new(
        Defaults.MaxConcurrentToolCalls,
        Math.Max(AppPreferences.DefaultCodeScriptInnerResultChars, ToolOptions.DefaultReadMaxChars),
        []);

    /// <summary>The characters that separate two names of the visible-tool list.</summary>
    private static readonly char[] Separators = [',', ';', '\n', '\r', '\t', ' '];

    /// <summary>Reads the three dials of the <c>tools</c> section. The setters clamp, so this reads ranges that are already valid.</summary>
    public static CodeModeSettings From(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return new CodeModeSettings(
            preferences.CodeScriptMaxConcurrentCalls,
            EffectiveInnerResultChars(preferences),
            ParseTools(preferences.CodeScriptTools));
    }

    /// <summary>The bound that runs: <paramref name="dial"/> raised to <paramref name="inlineLimit"/> (see <see cref="From"/>).</summary>
    public static int RaisedInnerResultChars(int dial, int inlineLimit) => Math.Max(dial, inlineLimit);

    /// <summary>True when the dial would run lower than the session's inline limit, so the settings row can say which value runs.</summary>
    public static bool RaisesInnerResultChars(int dial, int inlineLimit) => inlineLimit > dial;

    /// <summary>
    /// How much one inner <c>Tools.Call</c> result may bring into the script. The dial only ever <b>raises</b> the bound:
    /// <c>read</c> and <c>grep</c> page themselves at the session's inline answer budget
    /// (<see cref="ToolPreferences.ReadMaxChars"/>, the same number the loop spills at), so a smaller value here would cut the
    /// same text a second time - and a script has no artifact to read the rest back from. The settings hint says so.
    /// </summary>
    private static int EffectiveInnerResultChars(AppPreferences preferences) =>
        RaisedInnerResultChars(preferences.CodeScriptInnerResultChars, ToolPreferences.ReadMaxChars(preferences));

    /// <summary>
    /// The execution bounds to hand to the <c>run_code</c> proxy. Only the two script dials are overridden: the script
    /// size, result, log and diagnostic bounds keep <see cref="Sdk.CodeExecutionOptions"/>' defaults.
    /// </summary>
    public Sdk.CodeExecutionOptions ToExecution() => new()
    {
        MaxConcurrentToolCalls = MaxConcurrentCalls,
        MaxInnerResultChars = InnerResultChars,
    };

    /// <summary>
    /// Whether a callable tool is visible under this list: an empty list admits everything it is offered, a name admits
    /// that tool, and a name ending in <c>*</c> admits the tools whose name starts with the part before it (that is how a
    /// whole MCP server, <c>github__*</c>, is admitted). Matching ignores case and never matches part of a name without
    /// the wildcard.
    /// </summary>
    public bool Allows(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var visible = VisibleTools;
        if (visible.Count == 0)
        {
            return true;
        }

        foreach (var pattern in visible)
        {
            if (pattern.EndsWith('*'))
            {
                if (toolName.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(pattern, toolName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The list as names: separators collapsed, blanks dropped, case-insensitive duplicates removed. A blank
    /// text is the empty list, which admits every candidate.</summary>
    internal static IReadOnlyList<string> ParseTools(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var parts = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(parts.Length, StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (seen.Add(part))
            {
                names.Add(part);
            }
        }

        return names;
    }
}
