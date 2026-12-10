using System.Buffers;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Unicode;
using Forge.Abstractions.Logging;
using Microsoft.Win32;

namespace Forge.IO;

/// <summary>
/// How a child's bytes become text. Cross-platform tools (git, dotnet, node) write UTF-8, but a native Windows console tool
/// (ping, ipconfig, dir, subst) writes the console OEM code page (936 on a Chinese system), which UTF-8 decoding turns into
/// U+FFFD. So: valid UTF-8 stays UTF-8 (ASCII is both), and the first invalid sequence switches the stream to the OEM code
/// page. Off Windows there is no legacy page and the old behaviour (replace invalid bytes) stays.
/// <para>The build enables <c>InvariantGlobalization</c>, so <c>CultureInfo.CurrentCulture.TextInfo.OEMCodePage</c> always
/// reports 437 instead of the machine's OEM page. On Windows the real OEM code page is read from
/// <c>HKLM\SYSTEM\CurrentControlSet\Control\Nls\CodePage\OEMCP</c> through BCL <see cref="Registry"/> (no P/Invoke).</para>
/// </summary>
internal static class ProcessTextDecoding
{
    private const string CodePageKey = @"SYSTEM\CurrentControlSet\Control\Nls\CodePage";
    private const int Utf8CodePage = 65001;

    private static readonly Encoding? WindowsOem = ResolveWindowsOem();
    private static readonly Encoding? Legacy = WindowsOem is { CodePage: not Utf8CodePage } ? WindowsOem : null;

    /// <summary>The system OEM encoding on Windows (UTF-8 when the machine uses UTF-8 or lookup fails); UTF-8 off Windows.</summary>
    public static Encoding SystemOemEncoding => WindowsOem ?? Encoding.UTF8;

    /// <summary>One decoder per stream; it carries a split character and the UTF-8 / legacy decision across chunks.</summary>
    public static Decoder CreateDecoder() => new AdaptiveDecoder(Legacy);

    /// <summary>
    /// Decodes a whole captured buffer: UTF-8 unless it holds an invalid sequence. A cap cuts characters, and a cut is not
    /// invalid data: <paramref name="cutAtTail"/> forgives 1–3 trailing bytes that begin a character (a head that stopped at
    /// the cap) and <paramref name="cutAtStart"/> drops 1–3 leading continuation bytes (a tail ring that begins inside one).
    /// Without the second, the whole end of a stream would be decoded as the OEM code page on a machine that has one.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, bool cutAtTail = false, bool cutAtStart = false)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        if (cutAtStart)
        {
            var skip = 0;
            while (skip < Math.Min(3, bytes.Length) && IsContinuation(bytes[skip]))
            {
                skip++;
            }

            bytes = bytes[skip..];
            if (bytes.IsEmpty)
            {
                return string.Empty;
            }
        }

        if (Legacy is not null && !IsUtf8(bytes, allowIncompleteTail: cutAtTail))
        {
            return Legacy.GetString(bytes);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>A byte that continues a multi-byte sequence rather than starting one.</summary>
    private static bool IsContinuation(byte value) => (value & 0xC0) == 0x80;

    /// <summary>
    /// True when <paramref name="bytes"/> is valid UTF-8. When <paramref name="allowIncompleteTail"/> is true (a capture hit
    /// its byte cap), 1–3 trailing bytes that begin a valid UTF-8 sequence are treated as a cut character rather than invalid data.
    /// </summary>
    private static bool IsUtf8(ReadOnlySpan<byte> bytes, bool allowIncompleteTail)
    {
        if (Utf8.IsValid(bytes))
        {
            return true;
        }

        if (!allowIncompleteTail)
        {
            return false;
        }

        var maxTail = Math.Min(3, bytes.Length);
        for (var tail = 1; tail <= maxTail; tail++)
        {
            if (Rune.DecodeFromUtf8(bytes[^tail..], out _, out _) == OperationStatus.NeedMoreData
                && Utf8.IsValid(bytes[..^tail]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the Windows OEM encoding without P/Invoke: reads <c>OEMCP</c> from the NLS code-page registry key first
    /// (surviving <c>InvariantGlobalization</c>), falling back to <see cref="TextInfo.OEMCodePage"/> if the key cannot be read.
    /// </summary>
    private static Encoding? ResolveWindowsOem()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var page = ReadWindowsOemCodePage() ?? CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        if (page == Utf8CodePage)
        {
            return Encoding.UTF8;
        }

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(page);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int? ReadWindowsOemCodePage()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(CodePageKey, writable: false);
            return ParseCodePage(key?.GetValue("OEMCP", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            ForgeLog.Info("process.encoding", $"could not read HKLM\\{CodePageKey}\\OEMCP: {exception.Message}");
            return null;
        }
    }

    private static int? ParseCodePage(object? raw) => raw switch
    {
        int number when number > 0 => number,
        string text when int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 => parsed,
        _ => null,
    };

    private sealed class AdaptiveDecoder(Encoding? legacy) : Decoder
    {
        private readonly Decoder? legacyDecoder = legacy?.GetDecoder();
        private byte[] carry = [];
        private bool useLegacy;

        public override int GetCharCount(byte[] bytes, int index, int count) =>
            GetCharCount(bytes.AsSpan(index, count), flush: false);

        public override int GetCharCount(ReadOnlySpan<byte> bytes, bool flush) =>
            useLegacy
                ? legacyDecoder!.GetCharCount(bytes, flush)
                : bytes.Length + carry.Length;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex), flush: false);

        public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars, bool flush)
        {
            if (useLegacy)
            {
                return legacyDecoder!.GetChars(bytes, chars, flush);
            }

            ReadOnlySpan<byte> input = bytes;
            if (carry.Length > 0)
            {
                var joined = new byte[carry.Length + bytes.Length];
                carry.CopyTo(joined, 0);
                bytes.CopyTo(joined.AsSpan(carry.Length));
                input = joined;
                carry = [];
            }

            var status = Utf8.ToUtf16(input, chars, out var read, out var written, replaceInvalidSequences: false, isFinalBlock: flush);
            switch (status)
            {
                case OperationStatus.InvalidData when legacyDecoder is not null:
                    useLegacy = true;
                    return written + legacyDecoder.GetChars(input[read..], chars[written..], flush);
                case OperationStatus.InvalidData:
                    // No legacy page: replace invalid sequences while still carrying an incomplete trailing character over.
                    var fallbackStatus = Utf8.ToUtf16(
                        input[read..],
                        chars[written..],
                        out var fallbackRead,
                        out var fallbackWritten,
                        replaceInvalidSequences: true,
                        isFinalBlock: flush);
                    if (fallbackStatus == OperationStatus.NeedMoreData)
                    {
                        carry = input[(read + fallbackRead)..].ToArray();
                    }

                    return written + fallbackWritten;
                case OperationStatus.NeedMoreData:
                    carry = input[read..].ToArray();
                    return written;
                default:
                    return written;
            }
        }

        public override void Reset()
        {
            carry = [];
            useLegacy = false;
            legacyDecoder?.Reset();
        }
    }
}
