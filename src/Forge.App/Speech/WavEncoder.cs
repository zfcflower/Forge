using System.Buffers.Binary;

namespace Forge.App.Speech;

/// <summary>
/// Wraps captured PCM in the canonical 44-byte RIFF/WAVE header. The speech providers take a WAV file, and the stream
/// this app records is always mono 16-bit PCM, so the header carries no more than that one shape.
/// </summary>
internal static class WavEncoder
{
    /// <summary>Bytes the header takes before the first sample.</summary>
    public const int HeaderSize = 44;

    private const short PcmFormat = 1;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const short BlockAlign = Channels * (BitsPerSample / 8);

    /// <summary>
    /// Encodes <paramref name="pcm16Mono"/> - little-endian 16-bit samples, one channel - as a WAV file at
    /// <paramref name="sampleRate"/>.
    /// </summary>
    /// <param name="pcm16Mono">The samples; an empty span yields a valid header-only file.</param>
    /// <param name="sampleRate">The sample rate the samples were captured at, in hertz.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sampleRate"/> is zero or negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="pcm16Mono"/> ends in half a sample.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> pcm16Mono, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if ((pcm16Mono.Length & 1) != 0)
        {
            throw new ArgumentException("16-bit PCM holds whole samples; the payload must have an even length.", nameof(pcm16Mono));
        }

        var dataLength = pcm16Mono.Length;
        var wav = new byte[HeaderSize + dataLength];
        var header = wav.AsSpan(0, HeaderSize);

        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + dataLength); // the chunk size counts everything after itself
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16); // a PCM format chunk is 16 bytes
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], PcmFormat);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sampleRate * BlockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], BlockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], BitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], dataLength);

        pcm16Mono.CopyTo(wav.AsSpan(HeaderSize));
        return wav;
    }
}