using Forge.Abstractions.Logging;
using Microsoft.Extensions.Logging;

namespace Forge.App.Logging;

/// <summary>One logger per diagnostic category; the category is the name the old <c>[tag]</c> prefix carried.</summary>
internal static class AppLogs
{
    public static readonly ILogger Appearance = ForgeLog.Create("appearance");

    public static readonly ILogger Approval = ForgeLog.Create("approval");

    public static readonly ILogger Automation = ForgeLog.Create("automation");

    public static readonly ILogger Branches = ForgeLog.Create("branches");

    public static readonly ILogger Changes = ForgeLog.Create("changes");

    public static readonly ILogger Checkpoint = ForgeLog.Create("checkpoint");

    public static readonly ILogger Ci = ForgeLog.Create("ci");

    public static readonly ILogger Composer = ForgeLog.Create("composer");

    public static readonly ILogger Diff = ForgeLog.Create("diff");

    public static readonly ILogger Editor = ForgeLog.Create("editor");

    public static readonly ILogger File = ForgeLog.Create("file");

    public static readonly ILogger Fork = ForgeLog.Create("fork");

    public static readonly ILogger Handover = ForgeLog.Create("handover");

    public static readonly ILogger Housekeeping = ForgeLog.Create("housekeeping");

    public static readonly ILogger Instruments = ForgeLog.Create("instruments");

    public static readonly ILogger Layout = ForgeLog.Create("layout");

    public static readonly ILogger Lifecycle = ForgeLog.Create("lifecycle");

    public static readonly ILogger Loc = ForgeLog.Create("loc");

    public static readonly ILogger Markdown = ForgeLog.Create("markdown");

    public static readonly ILogger Menu = ForgeLog.Create("menu");

    /// <summary>Heap figures at the moments a compaction would consider running (see <see cref="HeapReadout"/>).</summary>
    public static readonly ILogger Memory = ForgeLog.Create("memory");

    public static readonly ILogger ModelCatalog = ForgeLog.Create("model-catalog");

    public static readonly ILogger NewBranch = ForgeLog.Create("new-branch");

    public static readonly ILogger Notify = ForgeLog.Create("notify");

    public static readonly ILogger Preferences = ForgeLog.Create("preferences");

    public static readonly ILogger Prompts = ForgeLog.Create("prompts");

    public static readonly ILogger Providers = ForgeLog.Create("providers");

    public static readonly ILogger Review = ForgeLog.Create("review");

    public static readonly ILogger Session = ForgeLog.Create("session");

    public static readonly ILogger Settings = ForgeLog.Create("settings");

    public static readonly ILogger Shell = ForgeLog.Create("shell");

    public static readonly ILogger Ship = ForgeLog.Create("ship");

    public static readonly ILogger StepCommit = ForgeLog.Create("step-commit");

    public static readonly ILogger Terminal = ForgeLog.Create("terminal");

    public static readonly ILogger Toast = ForgeLog.Create("toast");

    public static readonly ILogger Tree = ForgeLog.Create("tree");

    public static readonly ILogger Turn = ForgeLog.Create("turn");

    public static readonly ILogger Update = ForgeLog.Create("update");

    public static readonly ILogger Usage = ForgeLog.Create("usage");

    public static readonly ILogger Workbench = ForgeLog.Create("workbench");

    public static readonly ILogger Worktree = ForgeLog.Create("worktree");
}
