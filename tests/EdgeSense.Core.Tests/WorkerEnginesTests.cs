using EdgeSense.AiWorker;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Semantic;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class WorkerEnginesTests
{
    [Fact]
    public void MdxFft5120_MatchesDirectDft_AndRoundtripsExactly()
    {
        const int n = BgmModelManager.DefaultFftSize;
        Assert.Equal(5120, n);

        var inputReal = new double[n];
        var inputImag = new double[n];
        var rng = new Random(42);
        for (var i = 0; i < n; i++)
        {
            inputReal[i] = Math.Sin(2.0 * Math.PI * 17.0 * i / n)
                + 0.4 * Math.Cos(2.0 * Math.PI * 313.0 * i / n)
                + (rng.NextDouble() - 0.5) * 0.2;
        }

        var specReal = (double[])inputReal.Clone();
        var specImag = (double[])inputImag.Clone();
        MdxVocalSeparator.Fft5120(specReal, specImag, inverse: false);

        // Verify selected bins against direct O(N^2) DFT
        int[] probeBins = [0, 1, 17, 313, 1024, 2559, 2560, 4097];
        foreach (var k in probeBins)
        {
            double refRe = 0;
            double refIm = 0;
            for (var idx = 0; idx < n; idx++)
            {
                var angle = -2.0 * Math.PI * k * idx / n;
                var c = Math.Cos(angle);
                var s = Math.Sin(angle);
                refRe += inputReal[idx] * c - inputImag[idx] * s;
                refIm += inputReal[idx] * s + inputImag[idx] * c;
            }

            Assert.True(
                Math.Abs(specReal[k] - refRe) < 1e-9 && Math.Abs(specImag[k] - refIm) < 1e-9,
                $"Bin {k} mismatch: got ({specReal[k]}, {specImag[k]}), expected ({refRe}, {refIm})");
        }

        MdxVocalSeparator.Fft5120(specReal, specImag, inverse: true);

        var maxErr = 0.0;
        for (var i = 0; i < n; i++)
        {
            maxErr = Math.Max(maxErr, Math.Abs(specReal[i] - inputReal[i]));
            maxErr = Math.Max(maxErr, Math.Abs(specImag[i] - inputImag[i]));
        }

        Assert.True(maxErr < 1e-11, $"5120-pt FFT/iFFT roundtrip max error {maxErr:E3} exceeded 1e-11.");
    }

    [Theory]
    [InlineData(5120)]
    [InlineData(20000)]
    [InlineData(44100)]
    [InlineData(102400)]
    public void MdxStft_ForwardAndInverse_RoundtripErrorBelow1e4(int sampleCount)
    {
        var signal = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var t = (double)i / BgmModelManager.DefaultSampleRate;
            // Multi-tone + linear chirp well below Nyquist (22050 Hz)
            var chirpFreq = 200.0 + 3000.0 * i / Math.Max(1, sampleCount - 1);
            signal[i] = (float)(
                0.5 * Math.Sin(2.0 * Math.PI * 440.0 * t) +
                0.3 * Math.Cos(2.0 * Math.PI * 1760.0 * t) +
                0.2 * Math.Sin(2.0 * Math.PI * chirpFreq * t));
        }

        MdxVocalSeparator.ForwardStft(signal, out var real, out var imag, out var numFrames);
        var reconstructed = MdxVocalSeparator.InverseStft(real, imag, numFrames, sampleCount);

        Assert.Equal(sampleCount, reconstructed.Length);
        var maxErr = 0.0f;
        for (var i = 0; i < sampleCount; i++)
        {
            var err = MathF.Abs(signal[i] - reconstructed[i]);
            if (err > maxErr)
            {
                maxErr = err;
            }
        }

        Assert.True(maxErr < 1e-4f, $"STFT/iSTFT roundtrip max error {maxErr:E3} for N={sampleCount} exceeded 1e-4.");
    }

    [Fact]
    public void MdxStft_ChunkedOverlapAdd_IdentityPassThrough_PreservesContinuityAcrossChunks()
    {
        // 8 seconds at 44100 Hz -> 345 frames -> spans 2 chunks of 256 frames with 128-frame overlap
        const int sampleCount = 44100 * 8;
        var left = new float[sampleCount];
        var right = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var t = (double)i / 44100.0;
            left[i] = (float)(0.6 * Math.Sin(2.0 * Math.PI * 330.0 * t) + 0.25 * Math.Cos(2.0 * Math.PI * 2200.0 * t));
            right[i] = (float)(0.5 * Math.Cos(2.0 * Math.PI * 550.0 * t) + 0.3 * Math.Sin(2.0 * Math.PI * 4100.0 * t));
        }

        MdxVocalSeparator.ForwardStft(left, out var lReal, out var lImag, out var numFrames);
        MdxVocalSeparator.ForwardStft(right, out var rReal, out var rImag, out var rFrames);
        Assert.Equal(numFrames, rFrames);
        Assert.True(numFrames > BgmModelManager.DefaultDimT);

        // Identity pass-through across chunked [1, 4, 2560, 256] tensors
        var (outLReal, outLImag, outRReal, outRImag) = MdxVocalSeparator.RunChunkedSpectrogramPass(
            lReal,
            lImag,
            rReal,
            rImag,
            numFrames,
            compensate: 1.0f,
            chunkInference: static inputTensor => inputTensor);

        var recLeft = MdxVocalSeparator.InverseStft(outLReal, outLImag, numFrames, sampleCount);
        var recRight = MdxVocalSeparator.InverseStft(outRReal, outRImag, numFrames, sampleCount);

        var maxErr = 0.0f;
        for (var i = 0; i < sampleCount; i++)
        {
            maxErr = MathF.Max(maxErr, MathF.Abs(left[i] - recLeft[i]));
            maxErr = MathF.Max(maxErr, MathF.Abs(right[i] - recRight[i]));
        }

        Assert.True(maxErr < 1e-4f, $"Chunked overlap-add roundtrip max error {maxErr:E3} exceeded 1e-4.");
    }

    [Fact]
    public void BertWordPieceTokenizer_LowerCases_SplitsCjkAndPunctuation_AppliesWordPiece_AndTruncates()
    {
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["[PAD]"] = 0,
            ["[UNK]"] = 100,
            ["[CLS]"] = 101,
            ["[SEP]"] = 102,
            ["上"] = 677,
            ["周"] = 1453,
            ["存"] = 2100,
            ["的"] = 4638,
            ["发"] = 1355,
            ["票"] = 4873,
            ["hello"] = 7592,
            ["world"] = 2088,
            ["un"] = 4895,
            ["##aff"] = 12345,
            ["##able"] = 3085,
            ["caf"] = 12000,
            ["##e"] = 2063,
            [","] = 117,
            ["!"] = 106,
            ["pdf"] = 11433
        };

        var tokenizer = new BertWordPieceTokenizer(vocab);

        // 1. CJK character splitting + ASCII lowercase + punctuation splitting
        var encoded1 = tokenizer.Encode("上周存的发票, HELLO World!", sequenceLength: 16);
        long[] expectedIds1 =
        [
            101, // [CLS]
            677, 1453, 2100, 4638, 1355, 4873, // 上 周 存 的 发 票
            117, // ,
            7592, 2088, // hello world
            106, // !
            102, // [SEP]
            0, 0, 0, 0 // [PAD]
        ];
        Assert.Equal(expectedIds1, encoded1.InputIds);
        Assert.Equal([1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0], encoded1.AttentionMask);
        Assert.All(encoded1.TokenTypeIds, static t => Assert.Equal(0L, t));

        // 2. WordPiece greedy longest match + accent stripping + [UNK] fallback
        var encoded2 = tokenizer.Encode("Unaffable CAFÉ zzzunknown 发票PDF", sequenceLength: 16);
        long[] expectedIds2 =
        [
            101,
            4895, 12345, 3085, // un ##aff ##able
            12000, 2063, // caf ##e
            100, // [UNK]
            1355, 4873, 11433, // 发 票 pdf
            102,
            0, 0, 0, 0, 0
        ];
        Assert.Equal(expectedIds2, encoded2.InputIds);

        // 3. Truncation at DefaultStaticSequenceLength (256): [CLS] + 254 tokens + [SEP]
        var longText = string.Join(' ', Enumerable.Repeat("hello", 300));
        var encodedLong = tokenizer.Encode(longText, EmbeddingModelManager.DefaultStaticSequenceLength);
        Assert.Equal(256, encodedLong.InputIds.Length);
        Assert.Equal(256, encodedLong.AttentionMask.Length);
        Assert.Equal(256, encodedLong.TokenTypeIds.Length);
        Assert.Equal(101, encodedLong.InputIds[0]);
        Assert.Equal(102, encodedLong.InputIds[255]);
        for (var i = 1; i <= 254; i++)
        {
            Assert.Equal(7592, encodedLong.InputIds[i]);
        }

        Assert.All(encodedLong.AttentionMask, static m => Assert.Equal(1L, m));
    }

    [Fact]
    public void PpOcrEngine_BuildWidthSortedBatches_SortsAscendingAndSplitsWideOutliers()
    {
        var crops = new List<PpOcrEngine.CropSpec>();
        // Mix 10 short crops (80..120px) with 2 wide outliers (1800px, 2200px) in scrambled order
        crops.Add(new PpOcrEngine.CropSpec(new EdgeSense.Core.Ocr.OcrNormalizedRect(0.0, 0.0, 0.9, 0.03), 0, 0, 1800, 48, 1800));
        for (int i = 0; i < 10; i++)
        {
            int w = 80 + (i % 5) * 10;
            crops.Add(new PpOcrEngine.CropSpec(new EdgeSense.Core.Ocr.OcrNormalizedRect(0.0, 0.1 + i * 0.05, 0.1, 0.03), 0, i * 50, w, 48, w));
        }
        crops.Add(new PpOcrEngine.CropSpec(new EdgeSense.Core.Ocr.OcrNormalizedRect(0.0, 0.8, 0.95, 0.03), 0, 800, 2200, 48, 2200));

        var batches = PpOcrEngine.BuildWidthSortedBatches(crops);

        Assert.True(batches.Count >= 2);
        // Short crops must NOT share a batch with the 1800px/2200px wide outliers
        Assert.All(batches[0], c => Assert.True(c.ScaledWidth <= 120));
        Assert.Equal(10, batches[0].Count);
        Assert.Equal(crops.Count, batches.Sum(b => b.Count));
        // Ascending width ordering preserved across batches
        var flattened = batches.SelectMany(b => b).ToList();
        for (int i = 1; i < flattened.Count; i++)
        {
            Assert.True(flattened[i].ScaledWidth >= flattened[i - 1].ScaledWidth);
        }
    }

    [Fact]
    public void MdxFft5120_ScratchOverload_MatchesDefault_AndParallelStftPreservesPrecision()
    {
        const int n = BgmModelManager.DefaultFftSize;
        var reA = new double[n];
        var imA = new double[n];
        var rng = new Random(123);
        for (int i = 0; i < n; i++)
        {
            reA[i] = rng.NextDouble() * 2.0 - 1.0;
            imA[i] = rng.NextDouble() * 2.0 - 1.0;
        }

        var reB = (double[])reA.Clone();
        var imB = (double[])imA.Clone();
        var workRe = new double[n];
        var workIm = new double[n];

        MdxVocalSeparator.Fft5120(reA, imA, inverse: false);
        MdxVocalSeparator.Fft5120(reB, imB, workRe, workIm, inverse: false);

        for (int i = 0; i < n; i++)
        {
            Assert.Equal(reA[i], reB[i]);
            Assert.Equal(imA[i], imB[i]);
        }

        // Verify double-precision inverse FFT roundtrip < 1e-12
        MdxVocalSeparator.Fft5120(reB, imB, workRe, workIm, inverse: true);
        MdxVocalSeparator.Fft5120(reA, imA, inverse: true);
        for (int i = 0; i < n; i++)
        {
            Assert.True(Math.Abs(reA[i] - reB[i]) < 1e-12);
            Assert.True(Math.Abs(imA[i] - imB[i]) < 1e-12);
        }

        // Verify 8s parallel float32 STFT -> iSTFT precision matches existing < 1e-4f contract
        const int sampleCount = 44100 * 8;
        var signal = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            signal[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) + 0.3 * Math.Cos(2.0 * Math.PI * 1760.0 * i / 44100.0));
        }

        MdxVocalSeparator.ForwardStft(signal, out var specRe, out var specIm, out var frames);
        var rec = MdxVocalSeparator.InverseStft(specRe, specIm, frames, sampleCount);
        float maxErr = 0f;
        for (int i = 0; i < sampleCount; i++)
        {
            maxErr = MathF.Max(maxErr, MathF.Abs(signal[i] - rec[i]));
        }

        Assert.True(maxErr < 1e-4f, $"Parallel STFT roundtrip error {maxErr:E3} exceeded 1e-4.");
    }

    [Fact]
    public void BertWordPieceTokenizer_EncodeInto_MatchesEncode_AcrossRepeatedCalls()
    {
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["[PAD]"] = 0,
            ["[UNK]"] = 100,
            ["[CLS]"] = 101,
            ["[SEP]"] = 102,
            ["hello"] = 7592,
            ["world"] = 2088,
            ["上"] = 677,
            ["周"] = 1453
        };
        var tokenizer = new BertWordPieceTokenizer(vocab);
        var ids = new long[16];
        var mask = new long[16];
        var types = new long[16];

        // First encode a longer string filling most slots
        var longRef = tokenizer.Encode("hello world hello world hello world 上周", sequenceLength: 16);
        tokenizer.EncodeInto("hello world hello world hello world 上周", ids, mask, types);
        Assert.Equal(longRef.InputIds, ids);
        Assert.Equal(longRef.AttentionMask, mask);
        Assert.Equal(longRef.TokenTypeIds, types);

        // Next encode a short string into the SAME buffers -> stale tail tokens must be cleared to 0
        var shortRef = tokenizer.Encode("上周", sequenceLength: 16);
        tokenizer.EncodeInto("上周", ids, mask, types);
        Assert.Equal(shortRef.InputIds, ids);
        Assert.Equal(shortRef.AttentionMask, mask);
        Assert.Equal(shortRef.TokenTypeIds, types);
    }
}
