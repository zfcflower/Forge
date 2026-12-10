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
/// U+FFFD. Which of the two a piece of output is comes from how much of it is not UTF-8 - decided per line of a capture and
/// per read of the live tail. A stray damaged byte in an otherwise valid UTF-8 segment is not evidence for the OEM decoder:
/// PowerShell's own code-page round trip swallows the tail of a character whose bytes form no legal OEM pair, and reading
/// the whole stream with the OEM page in answer turned every Chinese line of a build log into different characters. Only a
/// segment whose non-ASCII bytes are mostly not UTF-8 is a legacy-code-page one. Off Windows there is no legacy page and
/// invalid bytes become U+FFFD.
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

    /// <summary>One decoder per stream; it carries a split character over and decides the OEM code page read by read.</summary>
    public static Decoder CreateDecoder() => new AdaptiveDecoder(Legacy);

    /// <summary>
    /// Decodes a whole captured buffer, a line at a time once any line is damaged. A clean buffer is one UTF-8 string, and a
    /// cap cuts characters, and a cut is not invalid data: <paramref name="cutAtTail"/> forgives 1–3 trailing bytes that
    /// begin a character (a head that stopped at the cap) and <paramref name="cutAtStart"/> drops 1–3 leading continuation
    /// bytes (a tail ring that begins inside one). Without the second, the whole end of a stream would read as damage and
    /// could hand the tail to the OEM decoder.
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

        if (Legacy is null)
        {
            return Encoding.UTF8.GetString(bytes);
        }

        CountDamage(bytes, cutAtTail, out var nonAscii, out var invalid);
        if (invalid == 0)
        {
            return Encoding.UTF8.GetString(bytes);
        }

        // Damage exists and is local, so each line answers for itself: one OEM line must not turn the UTF-8 lines around it
        // into different characters, and one damaged byte must not turn a UTF-8 log into OEM text.
        var text = new StringBuilder(bytes.Length);
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] is not ((byte)'\n' or (byte)'\r'))
            {
                continue;
            }

            text.Append(DecodeSegment(bytes[start..(index + 1)], allowIncompleteTail: false));
            start = index + 1;
        }

        if (start < bytes.Length)
        {
            text.Append(DecodeSegment(bytes[start..], cutAtTail));
        }

        return text.ToString();
    }

    /// <summary>A byte that continues a multi-byte sequence rather than starting one.</summary>
    private static bool IsContinuation(byte value) => (value & 0xC0) == 0x80;

    /// <summary>
    /// One line, or one live read: the OEM code page only when most of its non-ASCII bytes are not UTF-8, so a few damaged
    /// bytes leave the text UTF-8 with U+FFFD in their place. A character running past the end is a cut, never damage.
    /// </summary>
    private static string DecodeSegment(ReadOnlySpan<byte> segment, bool allowIncompleteTail)
    {
        CountDamage(segment, allowIncompleteTail, out var nonAscii, out var invalid);
        return PrefersLegacy(nonAscii, invalid) ? Legacy!.GetString(segment) : Encoding.UTF8.GetString(segment);
    }

    /// <summary>True when damage is most of a segment's non-ASCII bytes: a legacy stream, not a UTF-8 one with strays.</summary>
    private static bool PrefersLegacy(int nonAscii, int invalid) => invalid * 2 > nonAscii;

    /// <summary>Counts a segment's non-ASCII bytes and how many of them are not part of a valid UTF-8 sequence.</summary>
    private static void CountDamage(ReadOnlySpan<byte> bytes, bool allowIncompleteTail, out int nonAscii, out int invalid)
    {
        nonAscii = 0;
        invalid = 0;
        var index = 0;
        while (index < bytes.Length)
        {
            if (bytes[index] < 0x80)
            {
                index++;
                continue;
            }

            var status = Rune.DecodeFromUtf8(bytes[index..], out _, out var consumed);
            if (status == OperationStatus.NeedMoreData)
            {
                // Only the end of the buffer can hold half a character, and only a cap or a split read can cut it there.
                var remaining = bytes.Length - index;
                nonAscii += remaining;
                invalid += allowIncompleteTail ? 0 : remaining;
                return;
            }

            var taken = Math.Max(1, consumed);
            nonAscii += taken;
            if (status == OperationStatus.InvalidData)
            {
                invalid += taken;
            }

            index += taken;
        }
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

        public override int GetCharCount(byte[] bytes, int index, int count) =>
            GetCharCount(bytes.AsSpan(index, count), flush: false);

        /// <summary>An upper bound: one byte never becomes more than one character under either encoding.</summary>
        public override int GetCharCount(ReadOnlySpan<byte> bytes, bool flush) => bytes.Length + carry.Length;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex), flush: false);

        public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars, bool flush)
        {
            ReadOnlySpan<byte> input = bytes;
            if (carry.Length > 0)
            {
                var joined = new byte[carry.Length + bytes.Length];
                carry.CopyTo(joined, 0);
                bytes.CopyTo(joined.AsSpan(carry.Length));
                input = joined;
                carry = [];
            }

            CountDamage(input, allowIncompleteTail: true, out var nonAscii, out var invalid);
            if (legacyDecoder is not null && PrefersLegacy(nonAscii, invalid))
            {
                return legacyDecoder.GetChars(input, chars, flush);
            }

            // The two decoders never share a pending character: leaving the legacy one mid-sequence would drop it.
            legacyDecoder?.Reset();
            var status = Utf8.ToUtf16(input, chars, out var read, out var written, replaceInvalidSequences: true, isFinalBlock: flush);
            if (status == OperationStatus.NeedMoreData)
            {
                carry = input[read..].ToArray();
            }

            return written;
        }

        public override void Reset()
        {
            carry = [];
            legacyDecoder?.Reset();
        }
    }
}
