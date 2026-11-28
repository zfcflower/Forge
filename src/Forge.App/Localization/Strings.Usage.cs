using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

/// <summary>
/// The session usage summary's own string table (wave W16a, L4): the label of the strip chip that opens it and one row
/// per number inside it. Keys are namespaced <c>usage.*</c> and are registered from a module initializer.
/// <para>The numbers themselves are formatted by <c>SessionInstrumentsViewModel</c> (token scaling, cost, elapsed time),
/// so a row is built as "label + value" and this table only owns the words. The strip's own usage tooltip stays in
/// <see cref="InstrumentsStrings"/>; this table is the expanded summary, not a second reading of the same numbers.</para>
/// </summary>
internal static class UsageStrings
{
    /// <summary>The chip's label and the hover line of the row it opens.</summary>
    public const string SummaryTitle = "usage.summary.title";

    public const string Input = "usage.summary.input";
    public const string Output = "usage.summary.output";
    public const string CacheRead = "usage.summary.cacheRead";
    public const string CacheWrite = "usage.summary.cacheWrite";
    public const string Cost = "usage.summary.cost";
    public const string Turns = "usage.summary.turns";

    /// <summary>Wall clock of the turns that recorded a checkpoint.</summary>
    public const string Duration = "usage.summary.duration";

    /// <summary>The share of input tokens served from the prompt cache, one decimal.</summary>
    public const string CacheHit = "usage.summary.cacheHit";

    public const string AverageInput = "usage.summary.avgInput";
    public const string AverageOutput = "usage.summary.avgOutput";
    public const string AverageCost = "usage.summary.avgCost";

    /// <summary>The model's context window — the one constant among the session's numbers, carried in the popover so it
    /// answers everything the strip's hover line does.</summary>
    public const string Window = "usage.summary.window";

    /// <summary>What the loop moved out of the context, and how often the model went back for some of it.</summary>
    public const string ToolOutput = "usage.summary.toolOutput";

    /// <summary><c>{0}</c> spilled results, <c>{1}</c> characters, <c>{2}</c> reads back.</summary>
    public const string ToolOutputValue = "usage.summary.toolOutput.value";

    /// <summary>The cache-write total with its hour-lived share split out: <c>{0}（5m {1} · 1h {2}）</c>.</summary>
    public const string CacheWriteSplit = "usage.summary.cacheWrite.split";

    /// <summary>Where the numbers come from, and which part of them a non-git session cannot report.</summary>
    public const string Hint = "usage.summary.hint";

    /// <summary>The summary of a session that has not spent anything yet.</summary>
    public const string Empty = "usage.summary.empty";

    /// <summary>A reading this session has no source for (no price, no window, no checkpoint).</summary>
    public const string Unknown = "usage.summary.unknown";

    /// <summary>Turns read from the session's own checkpoints, and the ones this window watched: <c>{0}</c>, <c>{1}</c>.</summary>
    public const string TurnsValue = "usage.summary.turns.value";

    public static string Title => Loc.Instance[SummaryTitle];

    public static string InputLabel => Loc.Instance[Input];

    public static string OutputLabel => Loc.Instance[Output];

    public static string CacheReadLabel => Loc.Instance[CacheRead];

    public static string CacheWriteLabel => Loc.Instance[CacheWrite];

    public static string CostLabel => Loc.Instance[Cost];

    public static string TurnsLabel => Loc.Instance[Turns];

    public static string DurationLabel => Loc.Instance[Duration];

    public static string CacheHitLabel => Loc.Instance[CacheHit];

    public static string AverageInputLabel => Loc.Instance[AverageInput];

    public static string AverageOutputLabel => Loc.Instance[AverageOutput];

    public static string AverageCostLabel => Loc.Instance[AverageCost];

    public static string HintText => Loc.Instance[Hint];

    public static string EmptyText => Loc.Instance[Empty];

    public static string UnknownText => Loc.Instance[Unknown];

    public static string WindowLabel => Loc.Instance[Window];

    public static string ToolOutputLabel => Loc.Instance[ToolOutput];

    public static string ToolOutputText(int spilled, string characters, int readBack) =>
        Loc.Instance.Format(ToolOutputValue, spilled, characters, readBack);

    public static string CacheWriteSplitText(string total, string shortLived, string hourLived) =>
        Loc.Instance.Format(CacheWriteSplit, total, shortLived, hourLived);

    public static string TurnsValueText(string recorded, string live) =>
        Loc.Instance.Format(TurnsValue, recorded, live);

    [ModuleInitializer]
    internal static void Initialize() => Register();

    /// <summary>Idempotent: registering the same key with the same texts twice is a no-op.</summary>
    internal static void Register()
    {
        Loc.Register(SummaryTitle, "用量", "Usage");
        Loc.Register(Input, "总输入", "Input");
        Loc.Register(Output, "总输出", "Output");
        Loc.Register(CacheRead, "缓存读", "Cache read");
        Loc.Register(CacheWrite, "缓存写", "Cache write");
        Loc.Register(Cost, "成本", "Cost");
        Loc.Register(Turns, "回合", "Turns");
        Loc.Register(Duration, "总耗时", "Total time");
        Loc.Register(CacheHit, "缓存命中率", "Cache hit rate");
        Loc.Register(AverageInput, "每回合输入", "Input per turn");
        Loc.Register(AverageOutput, "每回合输出", "Output per turn");
        Loc.Register(AverageCost, "每回合成本", "Cost per turn");
        Loc.Register(
            Hint,
            "累计来自本会话已保存的消息;回合数与耗时来自回合检查点,只有 git 会话才记录。",
            "The totals come from this session's stored messages; turns and time come from turn checkpoints, which only " +
            "a git session records.");
        Loc.Register(Empty, "这个会话还没有用量", "This session has no usage yet");
        Loc.Register(Unknown, "—", "—");
        Loc.Register(Window, "窗口", "Window");
        Loc.Register(ToolOutput, "工具输出", "Tool output");
        Loc.Register(ToolOutputValue, "{0} 次转存 · {1} 字符 · 取回 {2} 次", "{0} spilled · {1} chars · {2} read back");
        Loc.Register(CacheWriteSplit, "{0}（5m {1} · 1h {2}）", "{0} (5m {1} · 1h {2})");
        Loc.Register(TurnsValue, "{0} 已记录 · {1} 本次", "{0} recorded · {1} this window");
    }
}
