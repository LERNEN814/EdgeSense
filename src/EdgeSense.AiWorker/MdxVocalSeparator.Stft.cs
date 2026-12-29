using System.Buffers;
using EdgeSense.Core.Audio;

namespace EdgeSense.AiWorker;

public sealed partial class MdxVocalSeparator
{
    internal const int FftSize = BgmModelManager.DefaultFftSize;       // 5120
    internal const int HopLength = BgmModelManager.DefaultHopLength;   // 1024
    internal const int DimF = BgmModelManager.DefaultDimF;             // 2560
    internal const int DimT = BgmModelManager.DefaultDimT;             // 256
    private const int HalfFft = FftSize / 2;                           // 2560
    private const int ChunkHopFrames = DimT / 2;                       // 128
    private const int Radix2Size = 1024;
    private const int Radix5Size = 5;

    private static readonly double[] PeriodicHannWindow = BuildPeriodicHannWindow();
    private static readonly double[] Twiddle5120Cos = BuildTwiddle5120(isCos: true);
    private static readonly double[] Twiddle5120SinFwd = BuildTwiddle5120(isCos: false);
    private static readonly double[] Dft5Cos = BuildDft5(isCos: true);
    private static readonly double[] Dft5SinFwd = BuildDft5(isCos: false);
    private static readonly double[] Fft1024Cos = BuildFft1024Twiddles(isCos: true);
    private static readonly double[] Fft1024SinFwd = BuildFft1024Twiddles(isCos: false);
    private static readonly int[] BitRev1024 = BuildBitReverse1024();
    private static readonly float[] RampUp128 = BuildHalfHannRamp(up: true);
    private static readonly float[] RampDown128 = BuildHalfHannRamp(up: false);

    /// <summary>
    /// Computes an in-place 5120-point (<c>5 x 1024</c> mixed-radix Cooley-Tukey) FFT or inverse FFT.
    /// </summary>
    internal static void Fft5120(double[] real, double[] imag, bool inverse)
    {
        var workRe = new double[FftSize];
        var workIm = new double[FftSize];
        Fft5120(real, imag, workRe, workIm, inverse);
    }

    /// <summary>
    /// Allocation-free in-place 5120-point FFT/iFFT reusing caller-provided scratch buffers.
    /// </summary>
    internal static void Fft5120(double[] real, double[] imag, double[] workRe, double[] workIm, bool inverse)
    {
        ArgumentNullException.ThrowIfNull(real);
        ArgumentNullException.ThrowIfNull(imag);
        ArgumentNullException.ThrowIfNull(workRe);
        ArgumentNullException.ThrowIfNull(workIm);
        if (real.Length < FftSize || imag.Length < FftSize || workRe.Length < FftSize || workIm.Length < FftSize)
        {
            throw new ArgumentException($"Input and scratch buffers must have length >= {FftSize}.");
        }

        var sign = inverse ? -1.0 : 1.0;

        // 1. 5-point DFT across stride-1024 elements + 5120-pt twiddle multiplication
        for (var n2 = 0; n2 < Radix2Size; n2++)
        {
            var x0Re = real[n2];
            var x0Im = imag[n2];
            var x1Re = real[Radix2Size + n2];
            var x1Im = imag[Radix2Size + n2];
            var x2Re = real[2 * Radix2Size + n2];
            var x2Im = imag[2 * Radix2Size + n2];
            var x3Re = real[3 * Radix2Size + n2];
            var x3Im = imag[3 * Radix2Size + n2];
            var x4Re = real[4 * Radix2Size + n2];
            var x4Im = imag[4 * Radix2Size + n2];

            // k1 = 0 (all W_5^0 = 1 and W_5120^0 = 1)
            workRe[n2] = x0Re + x1Re + x2Re + x3Re + x4Re;
            workIm[n2] = x0Im + x1Im + x2Im + x3Im + x4Im;

            for (var k1 = 1; k1 < Radix5Size; k1++)
            {
                var d5Base = k1 * Radix5Size;
                var sumRe = x0Re;
                var sumIm = x0Im;

                // n1 = 1..4
                var c1 = Dft5Cos[d5Base + 1];
                var s1 = sign * Dft5SinFwd[d5Base + 1];
                sumRe += x1Re * c1 - x1Im * s1;
                sumIm += x1Re * s1 + x1Im * c1;

                var c2 = Dft5Cos[d5Base + 2];
                var s2 = sign * Dft5SinFwd[d5Base + 2];
                sumRe += x2Re * c2 - x2Im * s2;
                sumIm += x2Re * s2 + x2Im * c2;

                var c3 = Dft5Cos[d5Base + 3];
                var s3 = sign * Dft5SinFwd[d5Base + 3];
                sumRe += x3Re * c3 - x3Im * s3;
                sumIm += x3Re * s3 + x3Im * c3;

                var c4 = Dft5Cos[d5Base + 4];
                var s4 = sign * Dft5SinFwd[d5Base + 4];
                sumRe += x4Re * c4 - x4Im * s4;
                sumIm += x4Re * s4 + x4Im * c4;

                var twIdx = k1 * Radix2Size + n2;
                var twC = Twiddle5120Cos[twIdx];
                var twS = sign * Twiddle5120SinFwd[twIdx];

                workRe[twIdx] = sumRe * twC - sumIm * twS;
                workIm[twIdx] = sumRe * twS + sumIm * twC;
            }
        }

        // 2. Five independent 1024-point radix-2 FFTs
        for (var k1 = 0; k1 < Radix5Size; k1++)
        {
            Fft1024(workRe.AsSpan(k1 * Radix2Size, Radix2Size), workIm.AsSpan(k1 * Radix2Size, Radix2Size), sign);
        }

        // 3. Permute k = k2 * 5 + k1
        if (inverse)
        {
            const double invN = 1.0 / FftSize;
            for (var k2 = 0; k2 < Radix2Size; k2++)
            {
                var outBase = k2 * Radix5Size;
                for (var k1 = 0; k1 < Radix5Size; k1++)
                {
                    var src = k1 * Radix2Size + k2;
                    real[outBase + k1] = workRe[src] * invN;
                    imag[outBase + k1] = workIm[src] * invN;
                }
            }
        }
        else
        {
            for (var k2 = 0; k2 < Radix2Size; k2++)
            {
                var outBase = k2 * Radix5Size;
                for (var k1 = 0; k1 < Radix5Size; k1++)
                {
                    var src = k1 * Radix2Size + k2;
                    real[outBase + k1] = workRe[src];
                    imag[outBase + k1] = workIm[src];
                }
            }
        }
    }

    /// <summary>
    /// Computes the centered 5120-point STFT (<c>hop_length=1024</c>, periodic Hann window, <c>dim_f=2560</c> bins)
    /// matching <c>UVR-MDX-NET-Inst_HQ_4.onnx</c> preprocessing across multiple CPU cores with zero per-frame allocations.
    /// </summary>
    internal static void ForwardStft(
        float[] signal,
        out float[] real,
        out float[] imag,
        out int numFrames)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ForwardStftCore(signal.AsMemory(), out real, out imag, out numFrames);
    }

    internal static void ForwardStft(
        ReadOnlySpan<float> signal,
        out float[] real,
        out float[] imag,
        out int numFrames)
    {
        ForwardStftCore(signal.ToArray().AsMemory(), out real, out imag, out numFrames);
    }

    private static void ForwardStftCore(
        ReadOnlyMemory<float> signalMemory,
        out float[] real,
        out float[] imag,
        out int numFrames)
    {
        if (signalMemory.IsEmpty)
        {
            throw new ArgumentException("Signal must be non-empty.", nameof(signalMemory));
        }

        var signalLen = signalMemory.Length;
        var paddedLen = signalLen + FftSize; // center=True pads HalfFft on both sides
        var frames = (paddedLen - FftSize) / HopLength + 1;
        numFrames = frames;

        var outReal = new float[DimF * frames];
        var outImag = new float[DimF * frames];

        Parallel.For(
            0,
            frames,
            static () => (new double[FftSize], new double[FftSize], new double[FftSize], new double[FftSize]),
            (t, _, scratch) =>
            {
                var (frameRe, frameIm, workRe, workIm) = scratch;
                var sig = signalMemory.Span;
                var start = t * HopLength;
                for (var i = 0; i < FftSize; i++)
                {
                    var srcIdx = start + i - HalfFft;
                    frameRe[i] = (uint)srcIdx < (uint)sig.Length
                        ? sig[srcIdx] * PeriodicHannWindow[i]
                        : 0.0;
                    frameIm[i] = 0.0;
                }

                Fft5120(frameRe, frameIm, workRe, workIm, inverse: false);

                for (var f = 0; f < DimF; f++)
                {
                    var idx = f * frames + t;
                    outReal[idx] = (float)frameRe[f];
                    outImag[idx] = (float)frameIm[f];
                }

                return scratch;
            },
            static _ => { });

        real = outReal;
        imag = outImag;
    }

    /// <summary>
    /// Computes the centered inverse STFT (<c>n_fft=5120</c>, <c>hop_length=1024</c>, zero Nyquist bin, conjugate symmetry)
    /// using parallel frame iFFTs followed by deterministic single-threaded overlap-add reconstruction.
    /// </summary>
    internal static float[] InverseStft(
        float[] real,
        float[] imag,
        int numFrames,
        int outputLength)
    {
        ArgumentNullException.ThrowIfNull(real);
        ArgumentNullException.ThrowIfNull(imag);
        return InverseStftCore(real.AsMemory(), imag.AsMemory(), numFrames, outputLength);
    }

    internal static float[] InverseStft(
        ReadOnlySpan<float> real,
        ReadOnlySpan<float> imag,
        int numFrames,
        int outputLength) =>
        InverseStftCore(real.ToArray().AsMemory(), imag.ToArray().AsMemory(), numFrames, outputLength);

    private static float[] InverseStftCore(
        ReadOnlyMemory<float> realMemory,
        ReadOnlyMemory<float> imagMemory,
        int numFrames,
        int outputLength)
    {
        if (numFrames <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(numFrames));
        }

        if (outputLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLength));
        }

        var required = DimF * numFrames;
        if (realMemory.Length < required || imagMemory.Length < required)
        {
            throw new ArgumentException($"Spectrogram buffers must have length >= {required}.");
        }

        var paddedLen = outputLength + FftSize;
        var frameSamples = ArrayPool<double>.Shared.Rent(numFrames * FftSize);
        var acc = ArrayPool<double>.Shared.Rent(paddedLen);
        var winEnv = ArrayPool<double>.Shared.Rent(paddedLen);

        try
        {
            Array.Clear(acc, 0, paddedLen);
            Array.Clear(winEnv, 0, paddedLen);

            Parallel.For(
                0,
                numFrames,
                static () => (new double[FftSize], new double[FftSize], new double[FftSize], new double[FftSize]),
                (t, _, scratch) =>
                {
                    var (frameRe, frameIm, workRe, workIm) = scratch;
                    var reSpan = realMemory.Span;
                    var imSpan = imagMemory.Span;

                    frameRe[0] = reSpan[t];
                    frameIm[0] = imSpan[t];

                    for (var f = 1; f < DimF; f++)
                    {
                        var idx = f * numFrames + t;
                        var re = reSpan[idx];
                        var im = imSpan[idx];
                        frameRe[f] = re;
                        frameIm[f] = im;
                        frameRe[FftSize - f] = re;
                        frameIm[FftSize - f] = -im;
                    }

                    // Discarded Nyquist bin (2560) padded with 0+0j
                    frameRe[DimF] = 0.0;
                    frameIm[DimF] = 0.0;

                    Fft5120(frameRe, frameIm, workRe, workIm, inverse: true);

                    var dstOffset = t * FftSize;
                    for (var i = 0; i < FftSize; i++)
                    {
                        frameSamples[dstOffset + i] = frameRe[i] * PeriodicHannWindow[i];
                    }

                    return scratch;
                },
                static _ => { });

            // Deterministic sequential overlap-add
            for (var t = 0; t < numFrames; t++)
            {
                var start = t * HopLength;
                var limit = Math.Min(FftSize, paddedLen - start);
                var srcOffset = t * FftSize;
                for (var i = 0; i < limit; i++)
                {
                    var w = PeriodicHannWindow[i];
                    acc[start + i] += frameSamples[srcOffset + i];
                    winEnv[start + i] += w * w;
                }
            }

            var output = new float[outputLength];
            for (var n = 0; n < outputLength; n++)
            {
                var m = HalfFft + n;
                var env = winEnv[m];
                output[n] = env > 1e-11 ? (float)(acc[m] / env) : 0.0f;
            }

            return output;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(winEnv);
            ArrayPool<double>.Shared.Return(acc);
            ArrayPool<double>.Shared.Return(frameSamples);
        }
    }

    /// <summary>
    /// Slices stereo STFT planes into <c>[1, 4, 2560, 256]</c> chunks with 50% (128-frame) Hann crossfade overlap-add.
    /// </summary>
    internal static (float[] OutLReal, float[] OutLImag, float[] OutRReal, float[] OutRImag) RunChunkedSpectrogramPass(
        ReadOnlySpan<float> lReal,
        ReadOnlySpan<float> lImag,
        ReadOnlySpan<float> rReal,
        ReadOnlySpan<float> rImag,
        int numFrames,
        float compensate,
        Func<float[], float[]> chunkInference)
    {
        ArgumentNullException.ThrowIfNull(chunkInference);
        return RunChunkedSpectrogramPass(
            lReal,
            lImag,
            rReal,
            rImag,
            numFrames,
            compensate,
            (chunkInputMem, consumeOutput) =>
            {
                var copy = chunkInputMem.ToArray();
                consumeOutput(chunkInference(copy));
            });
    }

    internal static (float[] OutLReal, float[] OutLImag, float[] OutRReal, float[] OutRImag) RunChunkedSpectrogramPass(
        ReadOnlySpan<float> lReal,
        ReadOnlySpan<float> lImag,
        ReadOnlySpan<float> rReal,
        ReadOnlySpan<float> rImag,
        int numFrames,
        float compensate,
        Action<ReadOnlyMemory<float>, Action<ReadOnlySpan<float>>> chunkInference)
    {
        ArgumentNullException.ThrowIfNull(chunkInference);

        var totalBins = DimF * numFrames;
        var outLReal = new float[totalBins];
        var outLImag = new float[totalBins];
        var outRReal = new float[totalBins];
        var outRImag = new float[totalBins];
        var weightSum = new float[numFrames];

        const int planeStride = DimF * DimT;
        const int chunkFloats = 4 * planeStride;
        var chunkInput = ArrayPool<float>.Shared.Rent(chunkFloats);

        try
        {
            var start = 0;
            while (true)
            {
                Array.Clear(chunkInput, 0, chunkFloats);
                var validFrames = Math.Min(DimT, numFrames - start);

                for (var f = 0; f < DimF; f++)
                {
                    var srcRow = f * numFrames + start;
                    var dstRow = f * DimT;
                    lReal.Slice(srcRow, validFrames).CopyTo(chunkInput.AsSpan(dstRow, validFrames));
                    lImag.Slice(srcRow, validFrames).CopyTo(chunkInput.AsSpan(planeStride + dstRow, validFrames));
                    rReal.Slice(srcRow, validFrames).CopyTo(chunkInput.AsSpan(2 * planeStride + dstRow, validFrames));
                    rImag.Slice(srcRow, validFrames).CopyTo(chunkInput.AsSpan(3 * planeStride + dstRow, validFrames));
                }

                var hasPrev = start > 0;
                var hasNext = start + DimT < numFrames;
                var currentStart = start;
                var consumed = false;

                chunkInference(
                    chunkInput.AsMemory(0, chunkFloats),
                    chunkOutput =>
                    {
                        if (chunkOutput.Length < chunkFloats)
                        {
                            throw new InvalidOperationException(
                                $"Expected chunk output length >= {chunkFloats}, got {chunkOutput.Length}.");
                        }

                        consumed = true;
                        for (var dt = 0; dt < validFrames; dt++)
                        {
                            float w;
                            if (dt < ChunkHopFrames)
                            {
                                w = hasPrev ? RampUp128[dt] : 1.0f;
                            }
                            else
                            {
                                w = hasNext ? RampDown128[dt - ChunkHopFrames] : 1.0f;
                            }

                            weightSum[currentStart + dt] += w;
                            var wComp = w * compensate;

                            for (var f = 0; f < DimF; f++)
                            {
                                var dstIdx = f * numFrames + currentStart + dt;
                                var srcIdx = f * DimT + dt;

                                outLReal[dstIdx] += chunkOutput[srcIdx] * wComp;
                                outLImag[dstIdx] += chunkOutput[planeStride + srcIdx] * wComp;
                                outRReal[dstIdx] += chunkOutput[2 * planeStride + srcIdx] * wComp;
                                outRImag[dstIdx] += chunkOutput[3 * planeStride + srcIdx] * wComp;
                            }
                        }
                    });

                if (!consumed)
                {
                    throw new InvalidOperationException("Chunk inference callback did not supply an output span.");
                }

                if (!hasNext)
                {
                    break;
                }

                start += ChunkHopFrames;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(chunkInput);
        }

        for (var t = 0; t < numFrames; t++)
        {
            var w = weightSum[t];
            if (w > 1e-12f && MathF.Abs(w - 1.0f) > 1e-6f)
            {
                var invW = 1.0f / w;
                for (var f = 0; f < DimF; f++)
                {
                    var idx = f * numFrames + t;
                    outLReal[idx] *= invW;
                    outLImag[idx] *= invW;
                    outRReal[idx] *= invW;
                    outRImag[idx] *= invW;
                }
            }
        }

        return (outLReal, outLImag, outRReal, outRImag);
    }

    private static void Fft1024(Span<double> real, Span<double> imag, double sign)
    {
        for (var i = 0; i < Radix2Size; i++)
        {
            var j = BitRev1024[i];
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        var twOffset = 0;
        for (var len = 2; len <= Radix2Size; len <<= 1)
        {
            var half = len >> 1;
            for (var start = 0; start < Radix2Size; start += len)
            {
                for (var k = 0; k < half; k++)
                {
                    var wC = Fft1024Cos[twOffset + k];
                    var wS = sign * Fft1024SinFwd[twOffset + k];

                    var even = start + k;
                    var odd = even + half;

                    var oRe = real[odd];
                    var oIm = imag[odd];

                    var tRe = oRe * wC - oIm * wS;
                    var tIm = oRe * wS + oIm * wC;

                    var eRe = real[even];
                    var eIm = imag[even];

                    real[even] = eRe + tRe;
                    imag[even] = eIm + tIm;
                    real[odd] = eRe - tRe;
                    imag[odd] = eIm - tIm;
                }
            }

            twOffset += half;
        }
    }

    private static double[] BuildPeriodicHannWindow()
    {
        var w = new double[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            w[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / FftSize));
        }

        return w;
    }

    private static double[] BuildTwiddle5120(bool isCos)
    {
        var arr = new double[Radix5Size * Radix2Size];
        for (var k1 = 0; k1 < Radix5Size; k1++)
        {
            for (var n2 = 0; n2 < Radix2Size; n2++)
            {
                var angle = -2.0 * Math.PI * (n2 * k1) / FftSize;
                arr[k1 * Radix2Size + n2] = isCos ? Math.Cos(angle) : Math.Sin(angle);
            }
        }

        return arr;
    }

    private static double[] BuildDft5(bool isCos)
    {
        var arr = new double[Radix5Size * Radix5Size];
        for (var k1 = 0; k1 < Radix5Size; k1++)
        {
            for (var n1 = 0; n1 < Radix5Size; n1++)
            {
                var angle = -2.0 * Math.PI * (k1 * n1) / Radix5Size;
                arr[k1 * Radix5Size + n1] = isCos ? Math.Cos(angle) : Math.Sin(angle);
            }
        }

        return arr;
    }

    private static double[] BuildFft1024Twiddles(bool isCos)
    {
        var arr = new double[Radix2Size - 1];
        var offset = 0;
        for (var len = 2; len <= Radix2Size; len <<= 1)
        {
            var half = len >> 1;
            for (var k = 0; k < half; k++)
            {
                var angle = -2.0 * Math.PI * k / len;
                arr[offset + k] = isCos ? Math.Cos(angle) : Math.Sin(angle);
            }

            offset += half;
        }

        return arr;
    }

    private static int[] BuildBitReverse1024()
    {
        var rev = new int[Radix2Size];
        const int bits = 10;
        for (var i = 0; i < Radix2Size; i++)
        {
            var x = i;
            var r = 0;
            for (var b = 0; b < bits; b++)
            {
                r = (r << 1) | (x & 1);
                x >>= 1;
            }

            rev[i] = r;
        }

        return rev;
    }

    private static float[] BuildHalfHannRamp(bool up)
    {
        var arr = new float[ChunkHopFrames];
        for (var i = 0; i < ChunkHopFrames; i++)
        {
            var phase = Math.PI * (i + 0.5) / ChunkHopFrames;
            arr[i] = (float)(up ? 0.5 * (1.0 - Math.Cos(phase)) : 0.5 * (1.0 + Math.Cos(phase)));
        }

        return arr;
    }
}
