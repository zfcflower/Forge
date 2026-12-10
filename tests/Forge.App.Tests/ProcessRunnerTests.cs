using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Forge.IO;
using Microsoft.Win32;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// How the runner reports that a child ended: its own exit code, the timeout classification, and — on the platforms that
/// have them — the signal. The signal matters because a signal death otherwise arrives as nothing but a number (SIGKILL
/// is 137), so an externally killed process and one that chose 137 are indistinguishable in a tool result.
/// </summary>
public sealed class ProcessRunnerTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-process-runner-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private ProcessRequest Command(string fileName, params string[] arguments) => new()
    {
        FileName = fileName,
        Arguments = arguments,
        WorkingDirectory = workspace,
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static Task<ProcessResult> RunAsync(ProcessRequest request) =>
        new ProcessRunner().ExecuteAsync(request, CancellationToken.None);

    [Fact]
    public async Task TheChildsOwnExitCodeIsReportedWithoutASignal()
    {
        var result = await RunAsync(OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "exit 7")
            : Command("/bin/sh", "-c", "exit 7"));

        Assert.Equal(7, result.ExitCode);
        Assert.Equal(ProcessEndReason.Exited, result.EndReason);
        Assert.Null(result.Signal);
    }

    [Fact]
    public async Task ATimeoutIsStillClassifiedAsTimedOutAndNamesTheKillOnPosix()
    {
        var command = OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "ping -n 6 127.0.0.1")
            : Command("/bin/sh", "-c", "sleep 5");

        var result = await RunAsync(command with { Timeout = TimeSpan.FromMilliseconds(500) });

        Assert.Equal(ProcessEndReason.TimedOut, result.EndReason);

        // The tree kill is SIGKILL on POSIX, which is exactly the case an exit code alone reports as 137. Windows has no
        // signals at all, so the same kill there must leave the signal empty rather than invent one.
        Assert.Equal(OperatingSystem.IsWindows() ? null : PosixSignal.SIGKILL, result.Signal);
    }

    // forge-io/R8
    [Fact]
    public async Task Arguments_reach_the_child_as_a_vector_not_as_a_command_line()
    {
        var init = await RunAsync(Command("git", "init", "--quiet"));
        Assert.True(init.Success, init.Stderr);

        var spaced = Path.Combine(workspace, "a file with spaces.txt");
        File.WriteAllText(spaced, "x");

        var add = await RunAsync(Command("git", "add", "a file with spaces.txt"));
        Assert.True(add.Success, add.Stderr);

        var status = await RunAsync(Command("git", "status", "--porcelain"));
        Assert.Contains("a file with spaces.txt", status.Stdout, StringComparison.Ordinal);
    }

    // forge-io/R8
    [Fact]
    public async Task Output_beyond_the_cap_is_cut_but_the_child_still_finishes()
    {
        var result = await RunAsync(Command("dotnet", "--info") with { MaxStdoutBytes = 32 });

        Assert.True(result.StdoutTruncated);
        Assert.True(result.StdoutBytes >= 32);
        Assert.Equal(ProcessEndReason.Exited, result.EndReason);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Windows_oem_console_output_with_leading_ascii_decodes_without_replacement_characters()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("OEM code page fallback is Windows-only");
            return;
        }

        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Nls\CodePage", writable: false);
        var raw = key?.GetValue("OEMCP", null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
        Assert.True(int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var oemPage) && oemPage > 0, $"Unexpected OEMCP '{raw}'");
        Assert.SkipWhen(oemPage == 65001, "System OEM code page is already UTF-8");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(oemPage);
        var sample = oemPage switch
        {
            936 => "\r\n正在 Ping 127.0.0.1 具有 32 字节的数据:\r\n",
            950 => "\r\n正在 Ping 127.0.0.1 含有 32 位元組的資料:\r\n",
            932 => "\r\n127.0.0.1 に ping を送信しています 32 バイトのデータ:\r\n",
            949 => "\r\nPing 127.0.0.1 32바이트 데이터 사용:\r\n",
            _ => "\r\ncafé naïve ─┐└┘\r\n",
        };
        var payload = oem.GetBytes(sample);
        Assert.False(System.Text.Unicode.Utf8.IsValid(payload), "test payload must be non-UTF-8 OEM bytes");

        var file = Path.Combine(workspace, "oem-output.bin");
        File.WriteAllBytes(file, payload);

        var lastTail = string.Empty;
        var result = await RunAsync(Command("cmd.exe", "/c", "type", file) with
        {
            OnOutput = snapshot => lastTail = snapshot,
            OutputInterval = TimeSpan.Zero,
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(sample, result.Stdout);
        Assert.Equal(sample, lastTail);
        Assert.DoesNotContain('\uFFFD', result.Stdout);
    }

    [Fact]
    public async Task Valid_utf8_output_stays_utf8_even_when_truncated_mid_character()
    {
        var sample = "正在 Ping 127.0.0.1 具有 32 字节的数据\n";
        var file = Path.Combine(workspace, "utf8-output.txt");
        File.WriteAllBytes(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(sample));

        var request = OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "type", file)
            : Command("/bin/cat", file);

        var full = await RunAsync(request);
        Assert.Equal(0, full.ExitCode);
        Assert.Equal(sample, full.Stdout);

        // 5 bytes split 3/2: the head holds '正' whole, and the tail is the last two bytes of the stream - the second byte of
        // '据' plus the final newline, so it *begins* inside a character. Each side is decoded on its own and both cuts are
        // forgiven, which is what keeps the tail out of the OEM code page: a whole-buffer decode would read those two bytes as
        // one GBK character, and a tail decode that only forgave a cut at the end would do the same.
        var cut = await RunAsync(request with { MaxStdoutBytes = 5 });
        Assert.Equal(0, cut.ExitCode);
        Assert.True(cut.StdoutTruncated);
        // The tail begins inside a character, so a decode that only forgives a cut at the end would hand the whole end of
        // the stream to the OEM code page; the two texts around the marker pin exactly what came back.
        var newline = (char)10;
        Assert.Equal("正" + newline + "[… output cut: 43 bytes …]" + newline + newline, cut.Stdout);
    }
}
