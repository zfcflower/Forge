using System.Runtime.CompilerServices;
using Forge.App.Preferences;
using Forge.App.Terminal.Vt;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The scrollback is a ring of full-width cell arrays (forge-app "VT 引擎"), so its cost is line count times width. The
/// preference therefore caps lines and the emulator caps memory: a wide terminal keeps fewer of the lines it asks for, and
/// the default (1 000, the same order as VS Code's terminal scrollback) fits the budget at any sane width.
/// </summary>
public sealed class TerminalScrollbackBudgetTests
{
    private static readonly int CellBytes = Unsafe.SizeOf<TerminalCell>();

    [Fact]
    public void The_default_line_count_fits_the_budget_at_a_wide_terminal()
    {
        var emulator = new TerminalEmulator(240, 24, AppPreferences.DefaultScrollbackLines, SilentHost.Instance);

        Assert.Equal(AppPreferences.DefaultScrollbackLines, emulator.ScrollbackLimit);
        Assert.True(
            (long)AppPreferences.DefaultScrollbackLines * 240 * CellBytes < TerminalEmulator.ScrollbackBudgetBytes,
            "the default must not be clipped by the memory budget");
    }

    [Fact]
    public void A_high_line_count_is_capped_by_the_budget_and_the_cap_follows_the_width()
    {
        var wide = new TerminalEmulator(240, 24, AppPreferences.MaxScrollbackLines, SilentHost.Instance);
        Assert.Equal(BudgetLines(240), wide.ScrollbackLimit);
        Assert.True(wide.ScrollbackLimit < AppPreferences.MaxScrollbackLines);

        // Narrowing the terminal makes each line cheaper, so the same budget buys more of them - never more than asked for.
        wide.Resize(80, 24);
        Assert.Equal(BudgetLines(80), wide.ScrollbackLimit);
        Assert.True(wide.ScrollbackLimit > BudgetLines(240));
        Assert.True(wide.ScrollbackLimit <= AppPreferences.MaxScrollbackLines);

        // A terminal that fits the budget keeps exactly the lines the preference asks for.
        var narrow = new TerminalEmulator(80, 24, 500, SilentHost.Instance);
        Assert.Equal(500, narrow.ScrollbackLimit);
    }

    private static int BudgetLines(int columns) =>
        (int)Math.Min(TerminalEmulator.MaxScrollback, TerminalEmulator.ScrollbackBudgetBytes / ((long)columns * CellBytes));

    private sealed class SilentHost : ITerminalEmulatorHost
    {
        public static readonly SilentHost Instance = new();

        public TerminalColor DefaultForeground => default;

        public TerminalColor DefaultBackground => default;

        public void Respond(ReadOnlySpan<byte> bytes)
        {
        }

        public void TitleChanged(string title)
        {
        }

        public void Bell()
        {
        }

        public void ClipboardWrite(string text)
        {
        }
    }
}
