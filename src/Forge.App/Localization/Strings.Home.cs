using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

/// <summary>
/// The home page's table: what the main group shows while it has no tab. Each card has a title and one sentence; a sentence
/// that names the current project is split around the name (<c>.before</c> / <c>.after</c>) so the view can set the name in
/// its own weight. The two flow cards also carry the draft they leave in the new session's input.
/// <para>Keys: <c>home.*</c>. Each key has a Chinese and an English text; the view reads them through the
/// <see cref="Loc.Instance"/> indexer, so a language switch re-renders them in place.</para>
/// </summary>
internal static class HomeStrings
{
    public const string SpecDraftKey = "home.spec.draft";
    public const string TestsDraftKey = "home.tests.draft";

    /// <summary>Registers this table before any code of the assembly runs (module initializer, AOT safe).</summary>
    [ModuleInitializer]
    internal static void Initialize() => Register();

    /// <summary>Idempotent: registering the same key with the same texts twice is a no-op.</summary>
    internal static void Register()
    {
        Loc.Register("home.addProject.title", "添加项目", "Add project");
        Loc.Register(
            "home.addProject.body",
            "从零新建、打开已有文件夹或克隆仓库，开始一个项目。",
            "Start from scratch, open an existing folder or clone a repository to begin a project.");

        Loc.Register("home.spec.title", "规格驱动开发", "Spec-driven development");
        Loc.Register("home.spec.before", "开始 ", "Before you start building ");
        Loc.Register(
            "home.spec.after",
            " 项目开发之前，先让 agent 从项目目标出发起草 spec。",
            ", have the agent draft a spec from the project goals.");

        Loc.Register("home.workspace.title", "新建工作区", "New workspace");
        Loc.Register("home.workspace.before", "为 ", "Cut an isolated worktree and branch for ");
        Loc.Register(
            "home.workspace.after",
            " 项目切出隔离的工作树和分支，更安全地开发一个功能。",
            " to build a feature more safely.");

        Loc.Register("home.tests.title", "编写有效测试", "Write effective tests");
        Loc.Register("home.tests.before", "找出 ", "Find the key behaviors the tests of ");
        Loc.Register(
            "home.tests.after",
            " 项目测试没守住的关键行为，逐条确认后补上能防回归的测试。",
            " miss, confirm each gap, and add tests that catch regressions.");

        Loc.Register(
            SpecDraftKey,
            "这个项目还没有规格。请先问清项目的目标、用户和关键需求，再据此起草项目的规格。",
            "This project has no spec yet. First ask me about its goals, users and key requirements, then draft the project's spec from them.");
        Loc.Register(
            TestsDraftKey,
            "为这个项目编写有效测试：找出测试没守住的关键行为，逐条确认缺口，再补上能防回归的测试。",
            "Write effective tests for this project: find the key behaviors the tests miss, confirm each gap, then add tests that catch regressions.");
    }

    public static string SpecDraft => Loc.Instance[SpecDraftKey];

    public static string TestsDraft => Loc.Instance[TestsDraftKey];
}
