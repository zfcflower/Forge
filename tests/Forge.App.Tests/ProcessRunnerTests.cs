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

    private static async Task<ProcessResult> RunAsync(ProcessRequest request)
    {
        using var runner = new ProcessRunner();
        return await runner.ExecuteAsync(request, CancellationToken.None).ConfigureAwait(false);
    }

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
            ? Command("powershell.exe", "-NoProfile", "-Command", "Start-Sleep -Seconds 5")
            : Command("/bin/sh", "-c", "sleep 5");

        var result = await RunAsync(command with { Timeout = TimeSpan.FromMilliseconds(500) });

        Assert.Equal(ProcessEndReason.TimedOut, result.EndReason);

        // The tree kill is SIGKILL on POSIX, which is exactly the case an exit code alone reports as 137. Windows has no
        // signals at all, so the same kill there must leave the signal empty rather than invent one.
        Assert.Equal(OperatingSystem.IsWindows() ? null : PosixSignal.SIGKILL, result.Signal);
    }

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
        var oem = WindowsOemSample();
        if (oem is null)
        {
            Assert.Skip("the OEM code page fallback needs Windows and a non-UTF-8 OEM page");
            return;
        }

        var (encoding, sentence) = oem.Value;
        var sample = "\r\n" + sentence + "\r\n";
        var payload = encoding.GetBytes(sample);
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

    // forge-io 「进程执行」输出解码：坏字节占少数不推翻整段。
    [Fact]
    public async Task A_damaged_byte_does_not_turn_the_rest_of_a_utf8_stream_into_oem_text()
    {
        if (WindowsOemSample() is null)
        {
            Assert.Skip("the damage must not hand a stream to an OEM page, and this machine has no other page to fall back to");
            return;
        }

        // Exactly what a pwsh `dotnet test ... | Select-Object -Last 15` left on a 936 machine: '试' is E8 AF 95, and 95 20
        // is no legal GBK pair, so its last byte and the space after it came out as one '?'. 2 of 360 bytes were damaged.
        var payload = new List<byte>(64);
        payload.AddRange(Encoding.UTF8.GetBytes("正在从以下位置运行测"));
        payload.AddRange([0xE8, 0xAF, (byte)'?']);
        payload.AddRange(Encoding.UTF8.GetBytes(" D:\\FORGE\\forge\r\n"));
        var expected = "正在从以下位置运行测\uFFFD? D:\\FORGE\\forge\r\n";

        var file = Path.Combine(workspace, "damaged-utf8.bin");
        File.WriteAllBytes(file, [.. payload]);

        var lastTail = string.Empty;
        var result = await RunAsync(Command("cmd.exe", "/c", "type", file) with
        {
            OnOutput = snapshot => lastTail = snapshot,
            OutputInterval = TimeSpan.Zero,
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.Stdout);
        Assert.Equal(expected, lastTail);
    }

    // forge-io 「进程执行」输出解码：坏字节占少数不推翻整段。
    [Fact]
    public async Task An_oem_line_and_a_utf8_line_in_one_stream_are_each_decoded_on_their_own()
    {
        var oem = WindowsOemSample();
        if (oem is null)
        {
            Assert.Skip("the OEM code page fallback needs Windows and a non-UTF-8 OEM page");
            return;
        }

        var (encoding, sentence) = oem.Value;
        var utf8Line = "正在从以下位置运行测试";
        var file = Path.Combine(workspace, "mixed-output.bin");
        File.WriteAllBytes(file, [.. encoding.GetBytes(sentence + "\r\n"), .. Encoding.UTF8.GetBytes(utf8Line + "\r\n")]);

        var result = await RunAsync(Command("cmd.exe", "/c", "type", file));

        // The OEM line is decided on its own bytes and the UTF-8 line on its own: neither one decides for the other.
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(sentence + "\r\n" + utf8Line + "\r\n", result.Stdout);
    }

    // forge-io 「进程执行」pwsh 脚本模式按 UTF-8 编解码。
    [Fact]
    public async Task Pwsh_pipeline_output_survives_the_code_page_round_trip_that_used_to_mangle_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the code page round trip that this pins is the Windows one");
            return;
        }

        var shell = ShellResolver.Resolve(null);
        if (shell.Dialect != ShellDialect.Pwsh)
        {
            Assert.Skip("pwsh is not the script dialect on this machine");
            return;
        }

        // '试' followed by a space: 95 20 is no legal GBK pair, so a pwsh round trip through the console's OEM encoding wrote
        // '?' there and swallowed the space. `type` passes the bytes through untouched, so any damage is the pipeline's own.
        var sample = "正在从以下位置运行测试 D:\\FORGE\\forge";
        var file = Path.Combine(workspace, "utf8-through-pipeline.txt");
        File.WriteAllBytes(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(sample));

        var command = "cmd /c type '" + file + "' | Select-Object -Last 1";

        // The same command without the injection shows what the round trip does to a UTF-8 tool here. On a console whose
        // output encoding is already UTF-8 it damages nothing, and then this machine has no defect to pin: skip instead of
        // reporting a green test that would be green with the fix removed too.
        var before = await RunAsync(Command(shell.FileName, "-NoProfile", "-NonInteractive", "-Command", command));
        if (before.Stdout.TrimEnd('\r', '\n') == sample)
        {
            Assert.Skip("this console already decodes native output as UTF-8, so the injection has nothing to repair here");
            return;
        }

        var result = await RunAsync(Command(shell.FileName, [.. shell.ArgumentsForScript(command)]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(sample, result.Stdout.TrimEnd('\r', '\n'));
    }

    // forge-io 「进程执行」pwsh 脚本模式按 UTF-8 编解码：首语句只能在最前面时不注入。
    [Theory]
    [InlineData("param($a = 41)\nWrite-Output ($a + 1)")]
    [InlineData("param\n($a = 41)\nWrite-Output ($a + 1)")]
    [InlineData("[CmdletBinding()]\nparam($a = 41)\nWrite-Output ($a + 1)")]
    [InlineData("<# a comment before the block #>\nparam($a = 41)\nWrite-Output ($a + 1)")]
    public async Task A_script_that_has_to_start_with_its_param_block_still_runs(string command)
    {
        var shell = ShellResolver.Resolve(null);
        if (shell.Dialect != ShellDialect.Pwsh)
        {
            Assert.Skip("pwsh is not the script dialect on this machine");
            return;
        }

        // A statement in front of the param block - the encoding assignment included - is a ParserError, so these keep their
        // text exactly as written and run as they always did.
        var result = await RunAsync(Command(shell.FileName, [.. shell.ArgumentsForScript(command)]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("42", result.Stdout.TrimEnd('\r', '\n'));
        Assert.Equal(string.Empty, result.Stderr);
    }

    /// <summary>
    /// The machine's OEM encoding with a sentence it can write, or null when there is no legacy page to test: off Windows, and
    /// when the OEM page is UTF-8 already. The bar for the samples is a payload that is not valid UTF-8, asserted by the caller.
    /// </summary>
    private static (Encoding Encoding, string Sentence)? WindowsOemSample()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Nls\CodePage", writable: false);
        var raw = key?.GetValue("OEMCP", null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
        Assert.True(int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var oemPage) && oemPage > 0, $"Unexpected OEMCP '{raw}'");
        if (oemPage == 65001)
        {
            return null;
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sentence = oemPage switch
        {
            936 => "正在 Ping 127.0.0.1 具有 32 字节的数据:",
            950 => "正在 Ping 127.0.0.1 含有 32 位元組的資料:",
            932 => "127.0.0.1 に ping を送信しています 32 バイトのデータ:",
            949 => "Ping 127.0.0.1 32바이트 데이터 사용:",
            _ => "café naïve ─┐└┘",
        };
        return (Encoding.GetEncoding(oemPage), sentence);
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
        Assert.Equal("正" + newline + "[--- 43 bytes cut ---]" + newline + newline, cut.Stdout);
    }

    // the answer's byte cap bounds the answer, not what the run left behind.
    [Fact]
    public async Task The_complete_stream_is_written_to_disk_even_when_the_answer_is_capped()
    {
        var big = Path.Combine(workspace, "big.txt");
        File.WriteAllText(big, new string('x', 200_000));
        var request = (OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "type", big)
            : Command("/bin/cat", big)) with
        {
            MaxStdoutBytes = 1024,
            StdoutOutputPath = Path.Combine(workspace, "full", "stdout.log"),
        };

        var result = await RunAsync(request);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.StdoutTruncated);
        Assert.NotNull(result.StdoutFile);
        var file = result.StdoutFile!;
        Assert.True(file.Complete);
        Assert.Equal(200_000, file.Bytes);
        Assert.Equal(200_000, new FileInfo(file.Path).Length);
        Assert.Null(result.StderrFile);
    }

    // a stream the answer already carries whole leaves no file behind, so the tool has no path to name.
    [Fact]
    public async Task A_stream_that_fits_the_answer_writes_no_file_at_all()
    {
        var request = new ProcessRequest
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/echo",
            Arguments = OperatingSystem.IsWindows() ? ["/c", "echo hello"] : ["hello"],
            WorkingDirectory = workspace,
            Timeout = TimeSpan.FromSeconds(30),
            MaxStdoutBytes = 4096,
            StdoutOutputPath = Path.Combine(workspace, "full", "stdout.log"),
        };

        var result = await RunAsync(request);

        Assert.Equal("hello", result.Stdout.Trim());
        Assert.False(result.StdoutTruncated);
        Assert.Null(result.StdoutFile);
        Assert.False(Directory.Exists(Path.Combine(workspace, "full")));
    }

    [Fact]
    public async Task A_stream_past_half_the_cap_but_within_it_is_not_truncated()
    {
        var payload = new string('x', 900);
        var file = Path.Combine(workspace, "nine-hundred.txt");
        File.WriteAllText(file, payload);
        var request = (OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "type", file)
            : Command("/bin/cat", file)) with
        {
            MaxStdoutBytes = 1000,
            StdoutOutputPath = Path.Combine(workspace, "full", "stdout.log"),
        };

        var result = await RunAsync(request);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.StdoutTruncated);
        Assert.Equal(900, result.StdoutBytes);
        Assert.Equal(payload, result.Stdout);
        Assert.Null(result.StdoutFile);
        Assert.False(Directory.Exists(Path.Combine(workspace, "full")));
    }

    // the file opens only once the stream outgrows the answer, and it still begins at the stream's first byte.
    [Fact]
    public async Task The_file_starts_at_the_first_byte_even_though_it_opens_late()
    {
        var big = Path.Combine(workspace, "head.txt");
        File.WriteAllText(big, "HEAD" + new string('x', 200_000) + "TAIL");
        var request = (OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "type", big)
            : Command("/bin/cat", big)) with
        {
            MaxStdoutBytes = 1024,
            StdoutOutputPath = Path.Combine(workspace, "full", "stdout.log"),
        };

        var result = await RunAsync(request);

        Assert.NotNull(result.StdoutFile);
        var written = File.ReadAllText(result.StdoutFile!.Path);
        Assert.StartsWith("HEAD", written, StringComparison.Ordinal);
        Assert.EndsWith("TAIL", written, StringComparison.Ordinal);
        Assert.Equal(new FileInfo(big).Length, result.StdoutFile.Bytes);
    }

    [Fact]
    public async Task The_disk_ceiling_stops_the_file_and_the_result_calls_it_partial()
    {
        var big = Path.Combine(workspace, "big.txt");
        File.WriteAllText(big, new string('x', 200_000));
        var request = (OperatingSystem.IsWindows()
            ? Command("cmd.exe", "/c", "type", big)
            : Command("/bin/cat", big)) with
        {
            MaxStdoutBytes = 1024,
            StdoutOutputPath = Path.Combine(workspace, "full", "stdout.log"),
            FullOutputMaxBytes = 4096,
        };

        var result = await RunAsync(request);

        Assert.NotNull(result.StdoutFile);
        var file = result.StdoutFile!;
        Assert.False(file.Complete);
        Assert.Equal(4096, file.Bytes);
        Assert.Equal(4096, new FileInfo(file.Path).Length);
    }
}
