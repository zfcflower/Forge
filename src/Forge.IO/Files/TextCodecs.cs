using System.Text;

namespace Forge.IO;

/// <summary>
/// The encodings the file tools read and write, as strict codecs: bytes that are not valid text and characters the
/// encoding cannot store throw instead of turning into U+FFFD or <c>?</c>. A file is decoded and re-encoded with the
/// same codec, so every byte outside an edit stays byte-identical.
/// </summary>
internal static class TextCodecs
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding Gbk = CodePage(936);
    private static readonly Encoding Cp1252 = CodePage(1252);

    /// <summary>The strict codec for <paramref name="encoding"/>.</summary>
    public static Encoding Of(TextFileEncoding encoding) => encoding switch
    {
        TextFileEncoding.Utf16Le => Utf16Le,
        TextFileEncoding.Utf16Be => Utf16Be,
        TextFileEncoding.Gbk => Gbk,
        TextFileEncoding.Cp1252 => Cp1252,
        _ => Utf8,
    };

    /// <summary>The encoding's name in messages.</summary>
    public static string Name(TextFileEncoding encoding) => encoding switch
    {
        TextFileEncoding.Utf16Le => "UTF-16LE",
        TextFileEncoding.Utf16Be => "UTF-16BE",
        TextFileEncoding.Gbk => "GBK",
        TextFileEncoding.Cp1252 => "Windows-1252",
        _ => "UTF-8",
    };

    /// <summary>A legacy code page, strict in both directions; the provider brings the legacy tables to this runtime.</summary>
    private static Encoding CodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }
}

/// <summary>
/// The text cannot be stored in the target encoding as given: a character outside the code page (an emoji in GBK, a Han
/// character in Windows-1252) or an unpaired UTF-16 surrogate. The tools turn it into an error result; nothing is
/// written, and the character is never quietly replaced.
/// </summary>
public sealed class TextNotEncodableException : Exception
{
    private TextNotEncodableException(TextFileEncoding encoding, int index, int codePoint, bool unpairedSurrogate)
        : base(unpairedSurrogate
            ? $"cannot be written as {TextCodecs.Name(encoding)}: unpaired surrogate U+{codePoint:X4} at character {index}"
            : $"cannot be written as {TextCodecs.Name(encoding)}: U+{codePoint:X4} at character {index}")
    {
        Encoding = encoding;
        Index = index;
        CodePoint = codePoint;
        UnpairedSurrogate = unpairedSurrogate;
    }

    /// <summary>The encoding the text was being written in.</summary>
    public TextFileEncoding Encoding { get; }

    /// <summary>The index of the character in the text that could not be stored, in UTF-16 code units.</summary>
    public int Index { get; }

    /// <summary>The Unicode scalar value of the character, or the surrogate value when it is unpaired.</summary>
    public int CodePoint { get; }

    /// <summary>True when the character is an unpaired UTF-16 surrogate rather than a character the code page lacks.</summary>
    public bool UnpairedSurrogate { get; }

    /// <summary>Wraps the codec's encoder failure, which knows the index and the character it stopped at.</summary>
    internal static TextNotEncodableException From(TextFileEncoding encoding, EncoderFallbackException failure)
    {
        var codePoint = failure.IsUnknownSurrogate()
            ? char.ConvertToUtf32(failure.CharUnknownHigh, failure.CharUnknownLow)
            : failure.CharUnknown;
        return new TextNotEncodableException(
            encoding,
            Math.Max(failure.Index, 0),
            codePoint,
            codePoint is >= 0xD800 and <= 0xDFFF);
    }
}
