using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class OcrPostProcessorTests
{
    [Fact]
    public void ExtractDetBoxes_AndDecodeCtcGreedy_ProduceNormalizedReadingOrderLines()
    {
        const int w = 64;
        const int h = 32;
        var map = new float[w * h];
        for (var y = 8; y < 16; y++)
        {
            for (var x = 10; x < 42; x++)
            {
                map[y * w + x] = 0.9f;
            }
        }

        var boxes = OcrPostProcessor.ExtractDetBoxes(map, w, h, 1920, 1080);
        var box = Assert.Single(boxes);
        Assert.InRange(box.X, 0.05, 0.25);
        Assert.InRange(box.Width, 0.35, 0.70);
        Assert.InRange(box.Y, 0.0, 1.0);
        Assert.InRange(box.Height, 0.0, 1.0);

        var charset = new[] { "A", "B", "C" }; // index 0 = blank, 1 = A, 2 = B, 3 = C
        const int timeSteps = 6;
        const int vocabSize = 4;
        var logits = new float[timeSteps * vocabSize];
        void SetTok(int t, int idx, float val = 10f) => logits[t * vocabSize + idx] = val;
        SetTok(0, 1);
        SetTok(1, 1);
        SetTok(2, 0);
        SetTok(3, 2);
        SetTok(4, 3);
        SetTok(5, 0); // "ABC"

        var (text, conf, chars) = OcrPostProcessor.DecodeCtcGreedy(logits, timeSteps, vocabSize, charset, box);
        Assert.Equal("ABC", text);
        Assert.True(conf > 0.9f, $"Expected confidence > 0.9, got {conf}");
        Assert.Equal(3, chars.Count);
        Assert.Equal("A", chars[0].Char);
        Assert.Equal("B", chars[1].Char);
        Assert.Equal("C", chars[2].Char);
        Assert.True(chars[0].Bounds.X < chars[1].Bounds.X);
        Assert.True(chars[1].Bounds.X < chars[2].Bounds.X);

        // Also verify pre-softmaxed probabilities (rows summing to ~1.0) retain high confidence.
        var probs = new float[timeSteps * vocabSize];
        for (var t = 0; t < timeSteps; t++)
        {
            for (var v = 0; v < vocabSize; v++)
            {
                probs[t * vocabSize + v] = 0.002f;
            }
        }

        probs[0 * vocabSize + 1] = 0.994f;
        probs[1 * vocabSize + 1] = 0.994f;
        probs[2 * vocabSize + 0] = 0.994f;
        probs[3 * vocabSize + 2] = 0.994f;
        probs[4 * vocabSize + 3] = 0.994f;
        probs[5 * vocabSize + 0] = 0.994f;

        var (probText, probConf, probChars) = OcrPostProcessor.DecodeCtcGreedy(probs, timeSteps, vocabSize, charset, box);
        Assert.Equal("ABC", probText);
        Assert.True(probConf > 0.9f, $"Expected softmax confidence > 0.9, got {probConf}");
        Assert.Equal(3, probChars.Count);

        // Verify 6624-entry charset trailing space mapping (vocabSize = 6625, token 6624 -> " ").
        var fullCharset = new string[6624];
        for (var i = 0; i < 6623; i++)
        {
            fullCharset[i] = ((char)('a' + (i % 26))).ToString();
        }
        fullCharset[6623] = " ";
        var spaceLogits = new float[3 * 6625];
        spaceLogits[0 * 6625 + 1] = 10f;     // 'a'
        spaceLogits[1 * 6625 + 6624] = 10f;  // ' '
        spaceLogits[2 * 6625 + 2] = 10f;     // 'b'
        var (spaceText, _, _) = OcrPostProcessor.DecodeCtcGreedy(spaceLogits, 3, 6625, fullCharset, box);
        Assert.Equal("a b", spaceText);

        // Verify reading-order sort (row grouping + left-to-right within row).
        var row1Right = new OcrLineResult("Right1", 0.9f, new OcrNormalizedRect(0.6, 0.11, 0.2, 0.05), Array.Empty<OcrCharBox>());
        var row2Left = new OcrLineResult("Left2", 0.9f, new OcrNormalizedRect(0.1, 0.30, 0.2, 0.05), Array.Empty<OcrCharBox>());
        var row1Left = new OcrLineResult("Left1", 0.9f, new OcrNormalizedRect(0.1, 0.10, 0.2, 0.05), Array.Empty<OcrCharBox>());
        var sorted = OcrPostProcessor.SortReadingOrder(new[] { row2Left, row1Right, row1Left });
        Assert.Equal(new[] { "Left1", "Right1", "Left2" }, sorted.Select(static l => l.Text).ToArray());
    }

    [Fact]
    public void DragRangeSelection_AndRegionCrop_ClampSafelyAcrossDpiScales()
    {
        var line1 = new OcrLineResult(
            "Hello",
            0.99f,
            new OcrNormalizedRect(0.1, 0.1, 0.2, 0.05),
            new[]
            {
                new OcrCharBox("H", new OcrNormalizedRect(0.10, 0.10, 0.04, 0.05)),
                new OcrCharBox("e", new OcrNormalizedRect(0.14, 0.10, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.18, 0.10, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.10, 0.04, 0.05)),
                new OcrCharBox("o", new OcrNormalizedRect(0.26, 0.10, 0.04, 0.05))
            });
        var line2 = new OcrLineResult(
            "World",
            0.99f,
            new OcrNormalizedRect(0.1, 0.2, 0.2, 0.05),
            new[]
            {
                new OcrCharBox("W", new OcrNormalizedRect(0.10, 0.20, 0.04, 0.05)),
                new OcrCharBox("o", new OcrNormalizedRect(0.14, 0.20, 0.04, 0.05)),
                new OcrCharBox("r", new OcrNormalizedRect(0.18, 0.20, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.20, 0.04, 0.05)),
                new OcrCharBox("d", new OcrNormalizedRect(0.26, 0.20, 0.04, 0.05))
            });
        var doc = new OcrDocumentResult(3840, 2160, "IntelArc140T", 180, new[] { line2, line1 });

        var startAnchor = new OcrNormalizedRect(0.19, 0.11, 0, 0);
        var endAnchor = new OcrNormalizedRect(0.19, 0.22, 0, 0);

        var selectedForward = OcrPostProcessor.ExtractSelectionText(doc, startAnchor, endAnchor);
        Assert.Equal("llo\nWor", selectedForward);

        var selectedReverse = OcrPostProcessor.ExtractSelectionText(doc, endAnchor, startAnchor);
        Assert.Equal("llo\nWor", selectedReverse);

        var regionText = OcrPostProcessor.ExtractTextInRegion(doc, new OcrNormalizedRect(-0.05, 0.09, 0.26, 0.08));
        Assert.Equal("Hel", regionText);

        var multiLineRegion = OcrPostProcessor.ExtractTextInRegion(doc, new OcrNormalizedRect(0.17, 0.09, 0.16, 0.17));
        Assert.Equal("llo\nrld", multiLineRegion);

        var clamped = OcrPostProcessor.ClampNormalizedRect(new OcrNormalizedRect(-0.2, 0.8, 0.5, 0.5));
        Assert.Equal(0.0, clamped.X);
        Assert.Equal(0.8, clamped.Y);
        Assert.InRange(clamped.Width, 0.2999, 0.3001);
        Assert.InRange(clamped.Y + clamped.Height, 0.0, 1.0);
    }

    [Fact]
    public void ExtractSelectionHighlightRects_SingleLineAndMultiLine_MatchExtractedTextSpans()
    {
        var line1 = new OcrLineResult(
            "Hello",
            0.99f,
            new OcrNormalizedRect(0.1, 0.1, 0.2, 0.05),
            new[]
            {
                new OcrCharBox("H", new OcrNormalizedRect(0.10, 0.10, 0.04, 0.05)),
                new OcrCharBox("e", new OcrNormalizedRect(0.14, 0.10, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.18, 0.10, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.10, 0.04, 0.05)),
                new OcrCharBox("o", new OcrNormalizedRect(0.26, 0.10, 0.04, 0.05))
            });
        var line2 = new OcrLineResult(
            "World",
            0.99f,
            new OcrNormalizedRect(0.1, 0.2, 0.2, 0.05),
            new[]
            {
                new OcrCharBox("W", new OcrNormalizedRect(0.10, 0.20, 0.04, 0.05)),
                new OcrCharBox("o", new OcrNormalizedRect(0.14, 0.20, 0.04, 0.05)),
                new OcrCharBox("r", new OcrNormalizedRect(0.18, 0.20, 0.04, 0.05)),
                new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.20, 0.04, 0.05)),
                new OcrCharBox("d", new OcrNormalizedRect(0.26, 0.20, 0.04, 0.05))
            });
        // Line without explicit Chars verifies fallback uniform char subdivision.
        var line3 = new OcrLineResult(
            "Test",
            0.95f,
            new OcrNormalizedRect(0.4, 0.2, 0.16, 0.05),
            Array.Empty<OcrCharBox>());
        var doc = new OcrDocumentResult(3840, 2160, "IntelArc140T", 180, new[] { line3, line2, line1 });

        // 1. Single-line partial selection ("ell" -> X in [0.14, 0.26))
        var singleStart = new OcrNormalizedRect(0.15, 0.12, 0, 0);
        var singleEnd = new OcrNormalizedRect(0.25, 0.12, 0, 0);
        Assert.Equal("ell", OcrPostProcessor.ExtractSelectionText(doc, singleStart, singleEnd));
        var singleHighlights = OcrPostProcessor.ExtractSelectionHighlightRects(doc, singleStart, singleEnd);
        var singleRect = Assert.Single(singleHighlights);
        Assert.InRange(singleRect.X, 0.1399, 0.1401);
        Assert.InRange(singleRect.Y, 0.0999, 0.1001);
        Assert.InRange(singleRect.Width, 0.1199, 0.1201);
        Assert.InRange(singleRect.Height, 0.0499, 0.0501);

        // 2. Multi-line forward & reverse selection across row 1 ("llo") and row 2 ("World" + "Te")
        var multiStart = new OcrNormalizedRect(0.19, 0.12, 0, 0);
        var multiEnd = new OcrNormalizedRect(0.47, 0.22, 0, 0);
        Assert.Equal("llo\nWorld Te", OcrPostProcessor.ExtractSelectionText(doc, multiStart, multiEnd));

        var forwardHighlights = OcrPostProcessor.ExtractSelectionHighlightRects(doc, multiStart, multiEnd);
        var reverseHighlights = OcrPostProcessor.ExtractSelectionHighlightRects(doc, multiEnd, multiStart);
        Assert.Equal(3, forwardHighlights.Count);
        Assert.Equal(forwardHighlights, reverseHighlights);

        // Row 1 ("llo"): [0.18..0.30]
        Assert.InRange(forwardHighlights[0].X, 0.1799, 0.1801);
        Assert.InRange(forwardHighlights[0].Width, 0.1199, 0.1201);
        // Row 2 line2 ("World"): [0.10..0.30]
        Assert.InRange(forwardHighlights[1].X, 0.0999, 0.1001);
        Assert.InRange(forwardHighlights[1].Width, 0.1999, 0.2001);
        // Row 2 line3 ("Te" from fallback chars): [0.40..0.48]
        Assert.InRange(forwardHighlights[2].X, 0.3999, 0.4001);
        Assert.InRange(forwardHighlights[2].Width, 0.0799, 0.0801);
    }

    [Fact]
    public void OcrDeviceRouting_ResolvesAllPreferences_ExcludesSoftwareDrivers_AndFallsBackToCpu()
    {
        var arc = new OcrAdapterInfo(0, OcrDeviceRouting.IntelVendorId, 0x7D51u, 0x0u, 128UL * 1024 * 1024, "Intel(R) Arc(TM) 140T GPU (16GB)");
        var rtx = new OcrAdapterInfo(1, OcrDeviceRouting.NvidiaVendorId, 0x2D19u, 0x0u, 7899UL * 1024 * 1024, "NVIDIA GeForce RTX 5060 Laptop GPU");
        var basicRender = new OcrAdapterInfo(2, 0x1414u, 0x008Cu, OcrDeviceRouting.DxgiAdapterFlagSoftware, 0UL, "Microsoft Basic Render Driver");
        var allAdapters = new[] { arc, rtx, basicRender };

        // 1. Auto -> Intel Arc 140T on both AC and Battery (Task 2 ruling: zero RTX wakeup).
        var autoAc = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.Auto, isOnAcPower: true, allAdapters);
        Assert.True(autoAc.UseDirectML);
        Assert.Equal(0, autoAc.AdapterIndex);

        var autoBattery = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.Auto, isOnAcPower: false, allAdapters);
        Assert.True(autoBattery.UseDirectML);
        Assert.Equal(0, autoBattery.AdapterIndex);

        // 2. AcRtx5060BatteryArc -> RTX on AC, Arc on Battery.
        var acPrefOnAc = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.AcRtx5060BatteryArc, isOnAcPower: true, allAdapters);
        Assert.True(acPrefOnAc.UseDirectML);
        Assert.Equal(1, acPrefOnAc.AdapterIndex);

        var acPrefOnBattery = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.AcRtx5060BatteryArc, isOnAcPower: false, allAdapters);
        Assert.True(acPrefOnBattery.UseDirectML);
        Assert.Equal(0, acPrefOnBattery.AdapterIndex);

        // 3. ForceRtx5060 -> RTX on both AC and Battery.
        var forceRtx = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.ForceRtx5060, isOnAcPower: false, allAdapters);
        Assert.True(forceRtx.UseDirectML);
        Assert.Equal(1, forceRtx.AdapterIndex);

        // 4. IntelArc140T -> Arc on both AC and Battery.
        var forceArc = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.IntelArc140T, isOnAcPower: true, allAdapters);
        Assert.True(forceArc.UseDirectML);
        Assert.Equal(0, forceArc.AdapterIndex);

        // 5. Cpu -> CPU regardless of adapters.
        var cpu = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.Cpu, isOnAcPower: true, allAdapters);
        Assert.False(cpu.UseDirectML);
        Assert.Null(cpu.AdapterIndex);

        // 6. Software-flag exclusion: flagged adapters with (Flags & 0x2) != 0 must never be picked as GPU.
        var softwareOnlyAdapters = new[]
        {
            arc with { Flags = OcrDeviceRouting.DxgiAdapterFlagSoftware },
            rtx with { Flags = OcrDeviceRouting.DxgiAdapterFlagSoftware | 0x1u },
            basicRender
        };
        foreach (OcrDevicePreference pref in Enum.GetValues<OcrDevicePreference>())
        {
            var resolved = OcrDeviceRouting.ResolveTarget(pref, isOnAcPower: true, softwareOnlyAdapters);
            Assert.False(resolved.UseDirectML);
            Assert.Null(resolved.AdapterIndex);
        }

        // 7. Missing-adapter fallbacks.
        var arcOnly = new[] { arc, basicRender };
        var rtxFallbackToArc = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.ForceRtx5060, isOnAcPower: true, arcOnly);
        Assert.True(rtxFallbackToArc.UseDirectML);
        Assert.Equal(0, rtxFallbackToArc.AdapterIndex);

        var rtxOnly = new[] { rtx, basicRender };
        var arcFallbackToCpu = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.IntelArc140T, isOnAcPower: true, rtxOnly);
        Assert.False(arcFallbackToCpu.UseDirectML);
        Assert.Null(arcFallbackToCpu.AdapterIndex);

        // Battery avoids waking dGPU when Arc is absent.
        var batteryAvoidsDgpu = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.AcRtx5060BatteryArc, isOnAcPower: false, rtxOnly);
        Assert.False(batteryAvoidsDgpu.UseDirectML);
        Assert.Null(batteryAvoidsDgpu.AdapterIndex);

        // Empty adapter list falls back to CPU.
        var emptyFallback = OcrDeviceRouting.ResolveTarget(OcrDevicePreference.Auto, isOnAcPower: true, Array.Empty<OcrAdapterInfo>());
        Assert.False(emptyFallback.UseDirectML);
        Assert.Null(emptyFallback.AdapterIndex);
    }

    [Fact]
    public void DecodeCtcGreedy_SpanOverload_MatchesArrayOverload_ForSoftmaxAndRawLogits()
    {
        var charset = new[] { "A", "B", " " };
        const int vocabSize = 4; // 0=blank, 1='A', 2='B', 3=' '
        const int timeSteps = 6;
        var bounds = new OcrNormalizedRect(0.1, 0.2, 0.4, 0.05);

        // Pre-softmax probabilities: blank, A, A (dup), blank, B, ' '
        float[] probs =
        [
            0.90f, 0.04f, 0.03f, 0.03f,
            0.02f, 0.91f, 0.04f, 0.03f,
            0.05f, 0.85f, 0.05f, 0.05f,
            0.88f, 0.04f, 0.04f, 0.04f,
            0.01f, 0.03f, 0.92f, 0.04f,
            0.02f, 0.02f, 0.02f, 0.94f
        ];

        var expectedProb = OcrPostProcessor.DecodeCtcGreedy(probs, timeSteps, vocabSize, charset, bounds);
        var spanProb = OcrPostProcessor.DecodeCtcGreedy(probs.AsSpan(), timeSteps, vocabSize, charset, bounds);
        Assert.Equal("AB ", spanProb.Text);
        Assert.Equal(expectedProb.Text, spanProb.Text);
        Assert.InRange(Math.Abs(expectedProb.Confidence - spanProb.Confidence), 0f, 1e-5f);
        Assert.Equal(expectedProb.Chars, spanProb.Chars);

        // Unnormalized raw logits (including negative numbers)
        float[] rawLogits =
        [
            3.5f, -1.0f, -2.0f, -1.5f,
            -2.0f, 4.2f, 0.1f, -0.5f,
            -1.0f, 3.8f, -0.2f, -0.4f,
            2.9f, -0.5f, -0.8f, -1.0f,
            -3.0f, 0.2f, 5.1f, -1.2f,
            -2.0f, -1.0f, -1.5f, 4.0f
        ];

        var expectedRaw = OcrPostProcessor.DecodeCtcGreedy(rawLogits, timeSteps, vocabSize, charset, bounds);
        var spanRaw = OcrPostProcessor.DecodeCtcGreedy(rawLogits.AsSpan(), timeSteps, vocabSize, charset, bounds);
        Assert.Equal("AB ", spanRaw.Text);
        Assert.Equal(expectedRaw.Text, spanRaw.Text);
        Assert.InRange(Math.Abs(expectedRaw.Confidence - spanRaw.Confidence), 0f, 1e-5f);
        Assert.Equal(expectedRaw.Chars, spanRaw.Chars);
    }

    [Fact]
    public void ExtractDetBoxes_SpanOverload_MatchesArrayOverload_Exactly()
    {
        const int w = 64;
        const int h = 64;
        var probMap = new float[w * h];
        // Draw 3 separated text regions
        for (int y = 6; y < 12; y++)
            for (int x = 4; x < 24; x++)
                probMap[y * w + x] = 0.88f;
        for (int y = 26; y < 34; y++)
            for (int x = 10; x < 50; x++)
                probMap[y * w + x] = 0.92f;
        for (int y = 48; y < 54; y++)
            for (int x = 30; x < 58; x++)
                probMap[y * w + x] = 0.81f;

        var arrayBoxes = OcrPostProcessor.ExtractDetBoxes(probMap, w, h, 1920, 1080);
        var spanBoxes = OcrPostProcessor.ExtractDetBoxes(probMap.AsSpan(), w, h, 1920, 1080);

        Assert.Equal(3, spanBoxes.Count);
        Assert.Equal(arrayBoxes, spanBoxes);
    }
}
