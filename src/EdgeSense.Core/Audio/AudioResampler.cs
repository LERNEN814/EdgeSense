using System.Buffers.Binary;

namespace EdgeSense.Core.Audio;

/// <summary>
/// Pure-C# audio downmixing, linear resampling, silence detection, and 16-bit PCM WAV encoding helpers.
/// </summary>
public static class AudioResampler
{
    private const float MinDbfs = -120f;
    private const float DefaultSilenceThresholdDbfs = -65f;

    public static float[] DownmixStereoToMono(ReadOnlySpan<float> interleavedSamples, int channels = 2)
    {
        ValidateChannels(channels);
        if (interleavedSamples.IsEmpty)
        {
            return [];
        }

        var frameCount = interleavedSamples.Length / channels;
        if (frameCount == 0)
        {
            return [];
        }

        var mono = new float[frameCount];
        DownmixStereoToMono(interleavedSamples, mono.AsSpan(), channels);
        return mono;
    }

    public static int DownmixStereoToMono(
        ReadOnlySpan<float> interleavedSamples,
        Span<float> destination,
        int channels = 2)
    {
        ValidateChannels(channels);
        if (interleavedSamples.IsEmpty)
        {
            return 0;
        }

        if (interleavedSamples.Length % channels != 0)
        {
            throw new ArgumentException(
                $"Interleaved sample count ({interleavedSamples.Length}) must be divisible by channel count ({channels}).",
                nameof(interleavedSamples));
        }

        var frameCount = interleavedSamples.Length / channels;
        if (destination.Length < frameCount)
        {
            throw new ArgumentException(
                $"Destination buffer length ({destination.Length}) is smaller than required mono frame count ({frameCount}).",
                nameof(destination));
        }

        if (channels == 1)
        {
            interleavedSamples.CopyTo(destination);
            return frameCount;
        }

        if (channels == 2)
        {
            for (var i = 0; i < frameCount; i++)
            {
                var idx = i * 2;
                destination[i] = 0.5f * (interleavedSamples[idx] + interleavedSamples[idx + 1]);
            }

            return frameCount;
        }

        var invChannels = 1.0f / channels;
        for (var i = 0; i < frameCount; i++)
        {
            var baseIdx = i * channels;
            var sum = 0.0f;
            for (var ch = 0; ch < channels; ch++)
            {
                sum += interleavedSamples[baseIdx + ch];
            }

            destination[i] = sum * invChannels;
        }

        return frameCount;
    }

    public static float[] ResampleLinear(ReadOnlySpan<float> monoSamples, int sourceRate, int targetRate)
    {
        ValidateSampleRates(sourceRate, targetRate);
        if (monoSamples.IsEmpty)
        {
            return [];
        }

        if (sourceRate == targetRate)
        {
            return monoSamples.ToArray();
        }

        var targetLength = Math.Max(1, (int)Math.Round((double)monoSamples.Length * targetRate / sourceRate));
        var output = new float[targetLength];
        var ratio = (double)sourceRate / targetRate;
        var lastSrcIndex = monoSamples.Length - 1;

        for (var i = 0; i < targetLength; i++)
        {
            var srcPos = i * ratio;
            var idx0 = (int)srcPos;
            if (idx0 >= lastSrcIndex)
            {
                output[i] = monoSamples[lastSrcIndex];
                continue;
            }

            var frac = (float)(srcPos - idx0);
            var s0 = monoSamples[idx0];
            var s1 = monoSamples[idx0 + 1];
            output[i] = s0 + (s1 - s0) * frac;
        }

        return output;
    }

    public static float[] ResampleInterleavedLinear(
        ReadOnlySpan<float> interleavedSamples,
        int sourceRate,
        int targetRate,
        int channels)
    {
        ValidateChannels(channels);
        ValidateSampleRates(sourceRate, targetRate);

        if (interleavedSamples.IsEmpty)
        {
            return [];
        }

        if (channels == 1)
        {
            return ResampleLinear(interleavedSamples, sourceRate, targetRate);
        }

        if (interleavedSamples.Length % channels != 0)
        {
            throw new ArgumentException(
                $"Interleaved sample count ({interleavedSamples.Length}) must be divisible by channel count ({channels}).",
                nameof(interleavedSamples));
        }

        if (sourceRate == targetRate)
        {
            return interleavedSamples.ToArray();
        }

        var srcFrames = interleavedSamples.Length / channels;
        var dstFrames = Math.Max(1, (int)Math.Round((double)srcFrames * targetRate / sourceRate));
        var output = new float[dstFrames * channels];
        var ratio = (double)sourceRate / targetRate;
        var lastSrcFrame = srcFrames - 1;

        for (var f = 0; f < dstFrames; f++)
        {
            var srcPos = f * ratio;
            var frame0 = (int)srcPos;
            var dstBase = f * channels;
            if (frame0 >= lastSrcFrame)
            {
                var srcLastBase = lastSrcFrame * channels;
                for (var ch = 0; ch < channels; ch++)
                {
                    output[dstBase + ch] = interleavedSamples[srcLastBase + ch];
                }

                continue;
            }

            var frac = (float)(srcPos - frame0);
            var srcBase0 = frame0 * channels;
            var srcBase1 = (frame0 + 1) * channels;
            for (var ch = 0; ch < channels; ch++)
            {
                var s0 = interleavedSamples[srcBase0 + ch];
                var s1 = interleavedSamples[srcBase1 + ch];
                output[dstBase + ch] = s0 + (s1 - s0) * frac;
            }
        }

        return output;
    }

    public static float ComputeRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return MinDbfs;
        }

        double sumSquares = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSquares += s * s;
        }

        var meanSquare = sumSquares / samples.Length;
        if (meanSquare <= 0.0)
        {
            return MinDbfs;
        }

        var rms = Math.Sqrt(meanSquare);
        var dbfs = (float)(20.0 * Math.Log10(rms));
        return Math.Clamp(dbfs, MinDbfs, 0f);
    }

    public static bool IsSilent(ReadOnlySpan<float> samples, float thresholdDbfs = DefaultSilenceThresholdDbfs) =>
        samples.IsEmpty || ComputeRmsDbfs(samples) < thresholdDbfs;

    public static short[] ToPcm16(ReadOnlySpan<float> monoSamples)
    {
        if (monoSamples.IsEmpty)
        {
            return [];
        }

        var pcm16 = new short[monoSamples.Length];
        for (var i = 0; i < monoSamples.Length; i++)
        {
            var clamped = Math.Clamp(monoSamples[i], -1.0f, 1.0f);
            pcm16[i] = (short)Math.Clamp((int)Math.Round(clamped * 32767.0f), short.MinValue, short.MaxValue);
        }

        return pcm16;
    }

    public static byte[] EncodeWav16BitPcm(ReadOnlySpan<float> monoSamples, int sampleRate)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be positive.");
        }

        var pcm16 = ToPcm16(monoSamples);
        var dataByteLength = pcm16.Length * sizeof(short);
        var wav = new byte[44 + dataByteLength];
        var span = wav.AsSpan();

        // RIFF chunk descriptor
        wav[0] = (byte)'R';
        wav[1] = (byte)'I';
        wav[2] = (byte)'F';
        wav[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(36 + dataByteLength));
        wav[8] = (byte)'W';
        wav[9] = (byte)'A';
        wav[10] = (byte)'V';
        wav[11] = (byte)'E';

        // fmt subchunk (PCM mono 16-bit)
        wav[12] = (byte)'f';
        wav[13] = (byte)'m';
        wav[14] = (byte)'t';
        wav[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * sizeof(short)));
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

        // data subchunk
        wav[36] = (byte)'d';
        wav[37] = (byte)'a';
        wav[38] = (byte)'t';
        wav[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)dataByteLength);

        for (var i = 0; i < pcm16.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), pcm16[i]);
        }

        return wav;
    }

    private static void ValidateChannels(int channels)
    {
        if (channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be at least 1.");
        }
    }

    private static void ValidateSampleRates(int sourceRate, int targetRate)
    {
        if (sourceRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceRate), "Source sample rate must be positive.");
        }

        if (targetRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetRate), "Target sample rate must be positive.");
        }
    }
}
