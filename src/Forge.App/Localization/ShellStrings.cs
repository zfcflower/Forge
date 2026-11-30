#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ShellStrings
{
    public static string Mcp(int configured) => StatusMcp(TextFormat.Number(configured));

    public static string Approvals(int records) => StatusApprovals(TextFormat.Number(records));

    public static string ProcessId(int id) => StatusProcessId(TextFormat.Id(id));

    /// <summary>"<c>kind · model · key: …</c>": the provider section's detail row, rebuilt on every language switch.</summary>
    public static string ProviderDetail(string summary, bool hasKey, bool fromEnvironment) =>
        ProviderDetail(            summary,             Loc.Instance[
                hasKey
                    ? fromEnvironment ? Keys.ProviderKeyEnvironment : Keys.ProviderKeyFile
                    : Keys.ProviderKeyMissing]);

    public static string EditorDetail(int languages, int grammars, string? problem) =>
        problem is null
            ? DiagEditorDetail(TextFormat.Number(languages), TextFormat.Number(grammars))
            : DiagEditorDetailWithProblem(TextFormat.Number(languages), TextFormat.Number(grammars), problem);

}