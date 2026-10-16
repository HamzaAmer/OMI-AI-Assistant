using System.Buffers.Binary;
using Jarvis.Voice;

namespace Jarvis.Infrastructure.Voice;

/// <summary>Minimal RIFF/WAVE reading and writing for 16-bit PCM: what the speech providers exchange.</summary>
public static class WavFormat
{
    public static byte[] Write(byte[] pcm16, int sampleRate, int channels = 1)
    {
        var result = new byte[44 + pcm16.Length];
        void Ascii(int offset, string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                result[offset + i] = (byte)text[i];
            }
        }

        Ascii(0, "RIFF");
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 36 + pcm16.Length);
        Ascii(8, "WAVE");
        Ascii(12, "fmt ");
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(32), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(34), 16);
        Ascii(36, "data");
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(40), pcm16.Length);
        Buffer.BlockCopy(pcm16, 0, result, 44, pcm16.Length);
        return result;
    }

    /// <summary>Reads a 16-bit PCM WAVE. Anything else (compressed, 8-bit, float) is refused: the provider is asked for plain PCM.</summary>
    public static AudioClip Read(byte[] wav)
    {
        if (wav.Length < 44 || wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F' || wav[8] != 'W' || wav[9] != 'A')
        {
            throw new VoiceProviderException("The speech provider did not return a WAVE file.");
        }

        var position = 12;
        var rate = 0;
        var channels = 0;
        var bits = 0;
        var format = 0;
        while (position + 8 <= wav.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, position, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(position + 4));
            var body = position + 8;
            if (id == "fmt " && body + 16 <= wav.Length)
            {
                format = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body));
                channels = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(body + 14));
            }
            else if (id == "data")
            {
                if (format != 1 || bits != 16 || channels is < 1 or > 2 || rate is < 8_000 or > 48_000)
                {
                    throw new VoiceProviderException("The speech provider returned audio in an unsupported format.");
                }

                // A streaming server may write an unknown (0 or -1) size: the rest of the body is the audio.
                var length = size <= 0 || body + size > wav.Length ? wav.Length - body : size;
                length -= length % (2 * channels);
                var pcm = new byte[length];
                Buffer.BlockCopy(wav, body, pcm, 0, length);
                return new AudioClip(pcm, rate, channels);
            }

            position = body + size + (size & 1);
        }

        throw new VoiceProviderException("The speech provider returned a WAVE file without audio.");
    }
}