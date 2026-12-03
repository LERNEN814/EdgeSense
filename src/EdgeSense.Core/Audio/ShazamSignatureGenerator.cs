using System.Buffers.Binary;

namespace EdgeSense.Core.Audio;

public sealed record ShazamSignaturePayload(
    string Uri,
    int SampleMs,
    int PeakCount,
    byte[] RawBytes);

/// <summary>
/// Generates Shazam Discovery v5 acoustic fingerprint signatures (<c>data:audio/vnd.shazam.sig;base64,...</c>)
/// using a pure-C# 2048-point radix-2 FFT (128-sample hop at 16 kHz) and 4-band peak constellation encoding.
/// </summary>
public static class ShazamSignatureGenerator
{
    public const int TargetSampleRate = 16000;
    private const int FftSize = 2048;
    private const int HopSize = 128;
    private const int NumBins = FftSize / 2 + 1; // 1025 bins (0..1024)
    private const int RingSize = 256;
    private const uint Magic1 = 0xCAFE2580u;
    private const uint Magic2 = 0x94119C00u;
    private const uint ContentsMagic = 0x40000000u;
    private const uint BandTagBase = 0x60030040u;
    private const uint SampleRateCode16k = 3u;
    private const int MaxPeaksPerBand = 500;
    private const string UriPrefix = "data:audio/vnd.shazam.sig;base64,";

    private static readonly double[] HannWindow = BuildHannWindow();
    private static readonly int[] BitReverse2048 = BuildBitReverseTable();
    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly int[] TimeSpreadOffsets = [0, 1, 3, 6];

    private readonly record struct ConstellationPeak(
        int PassIndex,
        ushort PeakMagnitude,
        ushort CorrectedFrequencyBin);

    public static ShazamSignaturePayload Generate(
        ReadOnlySpan<float> interleavedSamples,
        int sampleRate,
        int channels)
    {
        if (interleavedSamples.IsEmpty)
        {
            throw new ArgumentException("Audio sample buffer cannot be empty.", nameof(interleavedSamples));
        }

        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be positive.");
        }

        if (channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channels must be at least 1.");
        }

        var mono = AudioResampler.DownmixStereoToMono(interleavedSamples, channels);
        var resampled = AudioResampler.ResampleLinear(mono, sampleRate, TargetSampleRate);
        var pcm16 = AudioResampler.ToPcm16(resampled);
        var sampleMs = (int)Math.Round(pcm16.Length * 1000.0 / TargetSampleRate);

        var bands = ExtractPeaksByBand(pcm16);
        CapPeaksPerBand(bands);
        var totalPeaks = bands[0].Count + bands[1].Count + bands[2].Count + bands[3].Count;
        var rawBytes = SerializeSignature(pcm16.Length, bands);
        var uri = UriPrefix + Convert.ToBase64String(rawBytes);

        return new ShazamSignaturePayload(uri, sampleMs, totalPeaks, rawBytes);
    }

    private static List<ConstellationPeak>[] ExtractPeaksByBand(short[] pcm16)
    {
        var bands = new List<ConstellationPeak>[4];
        for (var b = 0; b < 4; b++)
        {
            bands[b] = [];
        }

        var numPasses = pcm16.Length < FftSize
            ? 1
            : (pcm16.Length - FftSize) / HopSize + 1;

        var fftRing = new double[RingSize][];
        var spreadRing = new double[RingSize][];
        for (var i = 0; i < RingSize; i++)
        {
            fftRing[i] = new double[NumBins];
            spreadRing[i] = new double[NumBins];
        }

        var real = new double[FftSize];
        var imag = new double[FftSize];
        var spreadScratch = new double[NumBins];

        for (var pass = 0; pass < numPasses; pass++)
        {
            var offset = pass * HopSize;
            Array.Clear(real);
            Array.Clear(imag);

            var copyLen = Math.Min(FftSize, pcm16.Length - offset);
            for (var i = 0; i < copyLen; i++)
            {
                real[i] = pcm16[offset + i] * HannWindow[i];
            }

            Fft2048InPlace(real, imag);

            var currentFft = fftRing[pass & (RingSize - 1)];
            const double scale = 1.0 / (1 << 17);
            for (var bin = 0; bin < NumBins; bin++)
            {
                var magSq = (real[bin] * real[bin] + imag[bin] * imag[bin]) * scale;
                currentFft[bin] = magSq > 1e-10 ? magSq : 1e-10;
            }

            // Frequency-domain local dilation
            for (var bin = 0; bin < NumBins; bin++)
            {
                var minB = Math.Max(0, bin - 2);
                var maxB = Math.Min(NumBins - 1, bin + 2);
                var maxVal = currentFft[minB];
                for (var k = minB + 1; k <= maxB; k++)
                {
                    if (currentFft[k] > maxVal)
                    {
                        maxVal = currentFft[k];
                    }
                }

                spreadScratch[bin] = maxVal;
            }

            // Propagate max across prior time slots in the spread ring buffer
            foreach (var timeOffset in TimeSpreadOffsets)
            {
                var targetIdx = (pass - timeOffset) & (RingSize - 1);
                var targetSpread = spreadRing[targetIdx];
                if (timeOffset == 0)
                {
                    Array.Copy(spreadScratch, targetSpread, NumBins);
                }
                else
                {
                    for (var bin = 0; bin < NumBins; bin++)
                    {
                        if (spreadScratch[bin] > targetSpread[bin])
                        {
                            targetSpread[bin] = spreadScratch[bin];
                        }
                    }
                }
            }

            if (pass >= 49)
            {
                CollectPassPeaks(pass - 46, fftRing, spreadRing, bands);
            }
        }

        // Flush remaining passes for short clips
        var startFlush = Math.Max(3, numPasses - 46);
        for (var t = startFlush; t < numPasses; t++)
        {
            CollectPassPeaks(t, fftRing, spreadRing, bands);
        }

        return bands;
    }

    private static void CollectPassPeaks(
        int passIndex,
        double[][] fftRing,
        double[][] spreadRing,
        List<ConstellationPeak>[] bands)
    {
        if (passIndex < 3)
        {
            return;
        }

        var fft = fftRing[passIndex & (RingSize - 1)];
        var spreadMinus3 = spreadRing[(passIndex - 3) & (RingSize - 1)];
        const double energyThreshold = 1.0 / 64.0;
        const double hzPerSubBin = TargetSampleRate / (double)(FftSize * 64);

        // Bins 32..704 cover 250 Hz .. 5500 Hz at 16 kHz / 2048 FFT
        for (var bin = 30; bin <= 706; bin++)
        {
            var center = fft[bin];
            if (center < energyThreshold)
            {
                continue;
            }

            var before = fft[bin - 1];
            var after = fft[bin + 1];
            if (center <= before || center < after)
            {
                continue;
            }

            if (center < spreadMinus3[bin])
            {
                continue;
            }

            var peakMagBefore = LogMagnitude(before);
            var peakMag = LogMagnitude(center);
            var peakMagAfter = LogMagnitude(after);

            var peakVar1 = peakMag * 2.0 - peakMagBefore - peakMagAfter;
            if (peakVar1 <= 0.0)
            {
                continue;
            }

            var peakVar2 = (peakMagAfter - peakMagBefore) * 32.0 / peakVar1;
            var correctedBin = (int)Math.Round(bin * 64.0 + peakVar2);
            if (correctedBin <= 0 || correctedBin > ushort.MaxValue)
            {
                continue;
            }

            var hz = correctedBin * hzPerSubBin;
            var bandIndex = hz switch
            {
                >= 250.0 and < 520.0 => 0,
                >= 520.0 and < 1450.0 => 1,
                >= 1450.0 and < 3500.0 => 2,
                >= 3500.0 and <= 5500.0 => 3,
                _ => -1
            };

            if (bandIndex < 0)
            {
                continue;
            }

            var clampedMag = (ushort)Math.Clamp((int)Math.Round(peakMag), 0, ushort.MaxValue);
            bands[bandIndex].Add(new ConstellationPeak(passIndex, clampedMag, (ushort)correctedBin));
        }
    }

    private static void CapPeaksPerBand(List<ConstellationPeak>[] bands)
    {
        for (var b = 0; b < bands.Length; b++)
        {
            var list = bands[b];
            if (list.Count <= MaxPeaksPerBand)
            {
                continue;
            }

            // Retain the strongest peaks per band and restore chronological PassIndex order
            // so SerializeSignature delta encoding remains monotonic.
            list.Sort(static (a, c) =>
            {
                var magCmp = c.PeakMagnitude.CompareTo(a.PeakMagnitude);
                return magCmp != 0 ? magCmp : a.PassIndex.CompareTo(c.PassIndex);
            });
            list.RemoveRange(MaxPeaksPerBand, list.Count - MaxPeaksPerBand);
            list.Sort(static (a, c) =>
            {
                var passCmp = a.PassIndex.CompareTo(c.PassIndex);
                return passCmp != 0 ? passCmp : a.CorrectedFrequencyBin.CompareTo(c.CorrectedFrequencyBin);
            });
        }
    }

    private static double LogMagnitude(double power) =>
        Math.Log(Math.Max(1.0 / 64.0, power)) * 1477.3 + 6144.0;

    private static byte[] SerializeSignature(int sampleCount, List<ConstellationPeak>[] bands)
    {
        using var contentsStream = new MemoryStream();
        using var contentsWriter = new BinaryWriter(contentsStream);

        for (var bandIndex = 0; bandIndex < bands.Length; bandIndex++)
        {
            var peaks = bands[bandIndex];
            if (peaks.Count == 0)
            {
                continue;
            }

            using var bandStream = new MemoryStream();
            using var bandWriter = new BinaryWriter(bandStream);
            var prevPass = 0;

            foreach (var peak in peaks)
            {
                var diff = peak.PassIndex - prevPass;
                if (diff >= 255)
                {
                    bandWriter.Write((byte)0xFF);
                    bandWriter.Write(peak.PassIndex);
                    prevPass = peak.PassIndex;
                    diff = 0;
                }

                bandWriter.Write((byte)diff);
                bandWriter.Write(peak.PeakMagnitude);
                bandWriter.Write(peak.CorrectedFrequencyBin);
                prevPass = peak.PassIndex;
            }

            var unpaddedLength = (uint)bandStream.Length;
            while (bandStream.Length % 4 != 0)
            {
                bandWriter.Write((byte)0);
            }

            contentsWriter.Write(BandTagBase + (uint)bandIndex);
            contentsWriter.Write(unpaddedLength);
            contentsWriter.Write(bandStream.ToArray());
        }

        var tlvBytes = contentsStream.ToArray();
        var totalSize = 48 + 8 + tlvBytes.Length;
        var buffer = new byte[totalSize];
        var span = buffer.AsSpan();

        // 48-byte little-endian RawSignatureHeader
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), Magic1);
        // CRC32 placeholder at bytes 4..7, computed after writing [8..]
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)(totalSize - 48));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), Magic2);
        // Bytes 16..27: void1[3] = 0
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), SampleRateCode16k << 27);
        // Bytes 32..39: void2[2] = 0
        var numberSamplesPlusDivided = (uint)(sampleCount + (int)(TargetSampleRate * 0.24));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), numberSamplesPlusDivided);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(44, 4), (15u << 19) + 0x40000u);

        // Contents envelope (0x40000000 + tlvBytes.Length)
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(48, 4), ContentsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), (uint)tlvBytes.Length);
        tlvBytes.CopyTo(span[56..]);

        var crc32 = ComputeCrc32(span[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), crc32);

        return buffer;
    }

    private static void Fft2048InPlace(double[] real, double[] imag)
    {
        for (var i = 0; i < FftSize; i++)
        {
            var j = BitReverse2048[i];
            if (j > i)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (var size = 2; size <= FftSize; size <<= 1)
        {
            var halfSize = size >> 1;
            var angleStep = -2.0 * Math.PI / size;
            var wStepRe = Math.Cos(angleStep);
            var wStepIm = Math.Sin(angleStep);

            for (var start = 0; start < FftSize; start += size)
            {
                var wRe = 1.0;
                var wIm = 0.0;

                for (var k = 0; k < halfSize; k++)
                {
                    var evenIdx = start + k;
                    var oddIdx = evenIdx + halfSize;

                    var tRe = wRe * real[oddIdx] - wIm * imag[oddIdx];
                    var tIm = wRe * imag[oddIdx] + wIm * real[oddIdx];

                    real[oddIdx] = real[evenIdx] - tRe;
                    imag[oddIdx] = imag[evenIdx] - tIm;
                    real[evenIdx] += tRe;
                    imag[evenIdx] += tIm;

                    var nextWRe = wRe * wStepRe - wIm * wStepIm;
                    wIm = wRe * wStepIm + wIm * wStepRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    private static double[] BuildHannWindow()
    {
        var window = new double[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
        }

        return window;
    }

    private static int[] BuildBitReverseTable()
    {
        var table = new int[FftSize];
        const int bits = 11; // log2(2048)
        for (var i = 0; i < FftSize; i++)
        {
            var reversed = 0;
            var val = i;
            for (var b = 0; b < bits; b++)
            {
                reversed = (reversed << 1) | (val & 1);
                val >>= 1;
            }

            table[i] = reversed;
        }

        return table;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }
}
