using System.Buffers;
using System.Numerics.Tensors;
using System.Text;

namespace EdgeSense.Core.Ocr;

/// <summary>
/// Post-processing helpers for PP-OCRv4 DBNet detection boxes, CTC greedy decoding,
/// reading-order sorting, and normalized coordinate text extraction.
/// </summary>
public static class OcrPostProcessor
{
    private const int MinComponentPixels = 4;
    private const int MinComponentSidePx = 2;

    /// <summary>
    /// Clamps a normalized rectangle safely into <c>[0..1]</c> image coordinates.
    /// </summary>
    public static OcrNormalizedRect ClampNormalizedRect(OcrNormalizedRect rect)
    {
        ArgumentNullException.ThrowIfNull(rect);

        var x = SanitizeFinite(rect.X);
        var y = SanitizeFinite(rect.Y);
        var w = Math.Max(0.0, SanitizeFinite(rect.Width));
        var h = Math.Max(0.0, SanitizeFinite(rect.Height));

        var left = Math.Clamp(x, 0.0, 1.0);
        var top = Math.Clamp(y, 0.0, 1.0);
        var right = Math.Clamp(x + w, left, 1.0);
        var bottom = Math.Clamp(y + h, top, 1.0);

        return new OcrNormalizedRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// Extracts normalized bounding boxes from a DBNet probability map using connected-component BFS,
    /// region mean-score filtering, and symmetric unclip expansion.
    /// </summary>
    public static IReadOnlyList<OcrNormalizedRect> ExtractDetBoxes(
        float[] probMap,
        int mapWidth,
        int mapHeight,
        int origWidth,
        int origHeight,
        float binThresh = 0.3f,
        float boxThresh = 0.50f,
        float unclipRatio = 1.5f)
    {
        ArgumentNullException.ThrowIfNull(probMap);
        return ExtractDetBoxes(probMap.AsSpan(), mapWidth, mapHeight, origWidth, origHeight, binThresh, boxThresh, unclipRatio);
    }

    /// <summary>
    /// Zero-copy span overload of <see cref="ExtractDetBoxes(float[], int, int, int, int, float, float, float)"/>
    /// using pooled BFS buffers.
    /// </summary>
    public static IReadOnlyList<OcrNormalizedRect> ExtractDetBoxes(
        ReadOnlySpan<float> probMap,
        int mapWidth,
        int mapHeight,
        int origWidth,
        int origHeight,
        float binThresh = 0.3f,
        float boxThresh = 0.50f,
        float unclipRatio = 1.5f)
    {
        if (mapWidth <= 0 || mapHeight <= 0 || origWidth <= 0 || origHeight <= 0)
        {
            return Array.Empty<OcrNormalizedRect>();
        }

        var totalPixels = mapWidth * mapHeight;
        if (probMap.Length < totalPixels)
        {
            throw new ArgumentException(
                $"Probability map length {probMap.Length} is smaller than {mapWidth}x{mapHeight}.",
                nameof(probMap));
        }

        var visited = ArrayPool<bool>.Shared.Rent(totalPixels);
        var stack = ArrayPool<int>.Shared.Rent(totalPixels);
        Array.Clear(visited, 0, totalPixels);
        var boxes = new List<OcrNormalizedRect>();

        try
        {
            for (var startY = 0; startY < mapHeight; startY++)
            {
                var rowOffset = startY * mapWidth;
                for (var startX = 0; startX < mapWidth; startX++)
                {
                    var startIdx = rowOffset + startX;
                    if (visited[startIdx] || probMap[startIdx] < binThresh)
                    {
                        continue;
                    }

                    visited[startIdx] = true;
                    var sp = 0;
                    stack[sp++] = startIdx;

                    var minX = startX;
                    var maxX = startX;
                    var minY = startY;
                    var maxY = startY;
                    var count = 0;
                    var scoreSum = 0.0;

                    while (sp > 0)
                    {
                        var idx = stack[--sp];
                        var px = idx % mapWidth;
                        var py = idx / mapWidth;

                        count++;
                        scoreSum += probMap[idx];

                        if (px < minX) minX = px;
                        if (px > maxX) maxX = px;
                        if (py < minY) minY = py;
                        if (py > maxY) maxY = py;

                        // 8-connected neighbors so thin diagonal strokes stay unified.
                        for (var dy = -1; dy <= 1; dy++)
                        {
                            var ny = py + dy;
                            if ((uint)ny >= (uint)mapHeight)
                            {
                                continue;
                            }

                            var nRow = ny * mapWidth;
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0)
                                {
                                    continue;
                                }

                                var nx = px + dx;
                                if ((uint)nx >= (uint)mapWidth)
                                {
                                    continue;
                                }

                                var nIdx = nRow + nx;
                                if (!visited[nIdx] && probMap[nIdx] >= binThresh)
                                {
                                    visited[nIdx] = true;
                                    stack[sp++] = nIdx;
                                }
                            }
                        }
                    }

                    var bw = maxX - minX + 1;
                    var bh = maxY - minY + 1;
                    if (count < MinComponentPixels || bw < MinComponentSidePx || bh < MinComponentSidePx)
                    {
                        continue;
                    }

                    var meanScore = (float)(scoreSum / count);
                    if (meanScore < boxThresh)
                    {
                        continue;
                    }

                    var area = (double)bw * bh;
                    var perimeter = 2.0 * (bw + bh);
                    var unclipDist = unclipRatio > 1.0f && perimeter > 0.0
                        ? area * unclipRatio / perimeter
                        : 0.0;

                    var left = (minX - unclipDist) / mapWidth;
                    var top = (minY - unclipDist) / mapHeight;
                    var right = (maxX + 1 + unclipDist) / mapWidth;
                    var bottom = (maxY + 1 + unclipDist) / mapHeight;

                    var normalized = ClampNormalizedRect(
                        new OcrNormalizedRect(left, top, right - left, bottom - top));

                    var origBoxW = normalized.Width * origWidth;
                    var origBoxH = normalized.Height * origHeight;
                    if (origBoxW >= 2.0 && origBoxH >= 2.0)
                    {
                        boxes.Add(normalized);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(stack);
            ArrayPool<bool>.Shared.Return(visited);
        }

        return SortBoxReadingOrder(boxes);
    }

    /// <summary>
    /// Decodes a PP-OCRv4 CTC output tensor (<c>[T, V]</c> flattened) using greedy argmax, blank=0 and
    /// consecutive-duplicate collapse, handling both raw logits and pre-softmaxed probabilities.
    /// </summary>
    public static (string Text, float Confidence, IReadOnlyList<OcrCharBox> Chars) DecodeCtcGreedy(
        float[] logits,
        int timeSteps,
        int vocabSize,
        IReadOnlyList<string> charset,
        OcrNormalizedRect lineBounds)
    {
        ArgumentNullException.ThrowIfNull(logits);
        return DecodeCtcGreedy(logits.AsSpan(), timeSteps, vocabSize, charset, lineBounds);
    }

    /// <summary>
    /// Zero-copy SIMD-accelerated span overload of <see cref="DecodeCtcGreedy(float[], int, int, IReadOnlyList{string}, OcrNormalizedRect)"/>.
    /// </summary>
    public static (string Text, float Confidence, IReadOnlyList<OcrCharBox> Chars) DecodeCtcGreedy(
        ReadOnlySpan<float> logits,
        int timeSteps,
        int vocabSize,
        IReadOnlyList<string> charset,
        OcrNormalizedRect lineBounds)
    {
        ArgumentNullException.ThrowIfNull(charset);
        ArgumentNullException.ThrowIfNull(lineBounds);

        if (timeSteps <= 0 || vocabSize <= 1)
        {
            return (string.Empty, 0f, Array.Empty<OcrCharBox>());
        }

        if (logits.Length < timeSteps * vocabSize)
        {
            throw new ArgumentException(
                $"Logits length {logits.Length} is smaller than {timeSteps}x{vocabSize}.",
                nameof(logits));
        }

        var clampedLine = ClampNormalizedRect(lineBounds);
        var tokens = new List<(string Char, float Prob)>();
        var prevIdx = 0;

        for (var t = 0; t < timeSteps; t++)
        {
            var step = logits.Slice(t * vocabSize, vocabSize);
            var bestIdx = TensorPrimitives.IndexOfMax(step);
            if (bestIdx < 0)
            {
                prevIdx = 0;
                continue;
            }

            if (bestIdx != 0 && bestIdx != prevIdx)
            {
                var charIdx = bestIdx - 1;
                if ((uint)charIdx < (uint)charset.Count)
                {
                    var tokenProb = ComputeStepProbability(step, step[bestIdx]);
                    tokens.Add((charset[charIdx], tokenProb));
                }
            }

            prevIdx = bestIdx;
        }

        if (tokens.Count == 0)
        {
            return (string.Empty, 0f, Array.Empty<OcrCharBox>());
        }

        var sb = new StringBuilder(tokens.Count);
        var chars = new List<OcrCharBox>(tokens.Count);
        var charWidth = clampedLine.Width / tokens.Count;
        var confSum = 0.0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var (ch, prob) = tokens[i];
            sb.Append(ch);
            confSum += prob;

            var charBox = ClampNormalizedRect(new OcrNormalizedRect(
                clampedLine.X + i * charWidth,
                clampedLine.Y,
                charWidth,
                clampedLine.Height));
            chars.Add(new OcrCharBox(ch, charBox));
        }

        var confidence = (float)(confSum / tokens.Count);
        return (sb.ToString(), confidence, chars);
    }

    /// <summary>
    /// Sorts recognized OCR lines in natural reading order (top-to-bottom row clustering, left-to-right within rows).
    /// </summary>
    public static IReadOnlyList<OcrLineResult> SortReadingOrder(IEnumerable<OcrLineResult> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var items = lines.Where(static l => l is not null).ToList();
        if (items.Count <= 1)
        {
            return items;
        }

        var rows = BuildReadingOrderRows(items);
        var result = new List<OcrLineResult>(items.Count);
        foreach (var row in rows)
        {
            result.AddRange(row);
        }

        return result;
    }

    /// <summary>
    /// Extracts text between two drag selection anchors in reading order, supporting forward and reverse drags.
    /// </summary>
    public static string ExtractSelectionText(
        OcrDocumentResult doc,
        OcrNormalizedRect startAnchor,
        OcrNormalizedRect endAnchor)
    {
        var selectedRows = CollectSelectedCharSpans(doc, startAnchor, endAnchor);
        if (selectedRows.Count == 0)
        {
            return string.Empty;
        }

        var selectedRowTexts = new List<string>(selectedRows.Count);
        foreach (var rowLines in selectedRows)
        {
            var rowParts = new List<string>(rowLines.Count);
            foreach (var lineChars in rowLines)
            {
                var lineBuilder = new StringBuilder(lineChars.Count);
                foreach (var c in lineChars)
                {
                    lineBuilder.Append(c.Char);
                }

                if (lineBuilder.Length > 0)
                {
                    rowParts.Add(lineBuilder.ToString());
                }
            }

            if (rowParts.Count > 0)
            {
                selectedRowTexts.Add(string.Join(" ", rowParts));
            }
        }

        return string.Join("\n", selectedRowTexts);
    }

    /// <summary>
    /// Computes merged per-line normalized highlight rectangles matching <see cref="ExtractSelectionText"/>
    /// between two drag selection anchors in reading order, supporting forward and reverse drags.
    /// </summary>
    public static IReadOnlyList<OcrNormalizedRect> ExtractSelectionHighlightRects(
        OcrDocumentResult doc,
        OcrNormalizedRect startAnchor,
        OcrNormalizedRect endAnchor)
    {
        var selectedRows = CollectSelectedCharSpans(doc, startAnchor, endAnchor);
        if (selectedRows.Count == 0)
        {
            return Array.Empty<OcrNormalizedRect>();
        }

        var rects = new List<OcrNormalizedRect>();
        foreach (var rowLines in selectedRows)
        {
            foreach (var lineChars in rowLines)
            {
                var selLeft = double.PositiveInfinity;
                var selTop = double.PositiveInfinity;
                var selRight = double.NegativeInfinity;
                var selBottom = double.NegativeInfinity;

                foreach (var c in lineChars)
                {
                    var left = c.Bounds.X;
                    var top = c.Bounds.Y;
                    var right = c.Bounds.X + c.Bounds.Width;
                    var bottom = c.Bounds.Y + c.Bounds.Height;
                    if (left < selLeft) selLeft = left;
                    if (top < selTop) selTop = top;
                    if (right > selRight) selRight = right;
                    if (bottom > selBottom) selBottom = bottom;
                }

                if (selLeft < selRight && selTop < selBottom)
                {
                    rects.Add(ClampNormalizedRect(
                        new OcrNormalizedRect(selLeft, selTop, selRight - selLeft, selBottom - selTop)));
                }
            }
        }

        return rects;
    }

    private static List<List<List<OcrCharBox>>> CollectSelectedCharSpans(
        OcrDocumentResult doc,
        OcrNormalizedRect startAnchor,
        OcrNormalizedRect endAnchor)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(startAnchor);
        ArgumentNullException.ThrowIfNull(endAnchor);

        var selectedRows = new List<List<List<OcrCharBox>>>();
        if (doc.Lines.Count == 0)
        {
            return selectedRows;
        }

        var rows = BuildReadingOrderRows(doc.Lines);
        if (rows.Count == 0)
        {
            return selectedRows;
        }

        var p1 = AnchorPoint(startAnchor);
        var p2 = AnchorPoint(endAnchor);

        var order1 = ComputeAnchorOrderKey(rows, p1);
        var order2 = ComputeAnchorOrderKey(rows, p2);
        var (start, end) = CompareOrderKeys(order1, order2) <= 0 ? (p1, p2) : (p2, p1);

        foreach (var row in rows)
        {
            var (rowTop, rowBottom) = GetRowVerticalSpan(row);
            if (end.Y < rowTop || start.Y > rowBottom)
            {
                continue;
            }

            var minX = start.Y >= rowTop && start.Y <= rowBottom ? start.X : double.NegativeInfinity;
            var maxX = end.Y >= rowTop && end.Y <= rowBottom ? end.X : double.PositiveInfinity;

            var rowLineChars = new List<List<OcrCharBox>>();
            foreach (var line in row)
            {
                var lineChars = GetEffectiveChars(line);
                var matched = new List<OcrCharBox>();
                foreach (var c in lineChars)
                {
                    var left = c.Bounds.X;
                    var right = c.Bounds.X + c.Bounds.Width;
                    if (right > minX && left < maxX)
                    {
                        matched.Add(c);
                    }
                }

                if (matched.Count > 0)
                {
                    rowLineChars.Add(matched);
                }
            }

            if (rowLineChars.Count > 0)
            {
                selectedRows.Add(rowLineChars);
            }
        }

        return selectedRows;
    }

    /// <summary>
    /// Extracts recognized text whose character centers fall inside <paramref name="region"/> (clamped to <c>[0..1]</c>).
    /// </summary>
    public static string ExtractTextInRegion(OcrDocumentResult doc, OcrNormalizedRect region)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(region);

        var clamped = ClampNormalizedRect(region);
        if (clamped.Width <= 0.0 || clamped.Height <= 0.0 || doc.Lines.Count == 0)
        {
            return string.Empty;
        }

        var rLeft = clamped.X;
        var rTop = clamped.Y;
        var rRight = clamped.X + clamped.Width;
        var rBottom = clamped.Y + clamped.Height;

        var rows = BuildReadingOrderRows(doc.Lines);
        var selectedRowTexts = new List<string>();

        foreach (var row in rows)
        {
            var rowParts = new List<string>();
            foreach (var line in row)
            {
                var b = ClampNormalizedRect(line.Bounds);
                if (b.X + b.Width < rLeft || b.X > rRight || b.Y + b.Height < rTop || b.Y > rBottom)
                {
                    continue;
                }

                var lineChars = GetEffectiveChars(line);
                var lineBuilder = new StringBuilder();
                foreach (var c in lineChars)
                {
                    var cx = c.Bounds.X + c.Bounds.Width * 0.5;
                    var cy = c.Bounds.Y + c.Bounds.Height * 0.5;
                    if (cx >= rLeft && cx <= rRight && cy >= rTop && cy <= rBottom)
                    {
                        lineBuilder.Append(c.Char);
                    }
                }

                if (lineBuilder.Length > 0)
                {
                    rowParts.Add(lineBuilder.ToString());
                }
            }

            if (rowParts.Count > 0)
            {
                selectedRowTexts.Add(string.Join(" ", rowParts));
            }
        }

        return string.Join("\n", selectedRowTexts);
    }

    private static float ComputeStepProbability(ReadOnlySpan<float> step, float bestVal)
    {
        var minVal = TensorPrimitives.Min(step);
        var rawSum = (double)TensorPrimitives.Sum(step);
        var isAlreadySoftmax = minVal >= 0f && bestVal <= 1.0f && Math.Abs(rawSum - 1.0) <= 0.05;
        if (isAlreadySoftmax)
        {
            return Math.Clamp(bestVal, 0f, 1f);
        }

        var expSum = 0.0;
        for (var v = 0; v < step.Length; v++)
        {
            expSum += Math.Exp(step[v] - bestVal);
        }

        return expSum > 0.0 ? Math.Clamp((float)(1.0 / expSum), 0f, 1f) : 0f;
    }

    private static List<List<OcrLineResult>> BuildReadingOrderRows(IEnumerable<OcrLineResult> lines)
    {
        var orderedByCenter = lines
            .Where(static l => l is not null)
            .OrderBy(static l => l.Bounds.Y + l.Bounds.Height * 0.5)
            .ThenBy(static l => l.Bounds.X)
            .ToList();

        var rows = new List<List<OcrLineResult>>();
        var rowMeta = new List<(double CenterSum, int Count, double MaxHeight)>();

        foreach (var line in orderedByCenter)
        {
            var centerY = line.Bounds.Y + line.Bounds.Height * 0.5;
            var height = Math.Max(line.Bounds.Height, 1e-4);

            var placed = false;
            if (rows.Count > 0)
            {
                var lastIdx = rows.Count - 1;
                var meta = rowMeta[lastIdx];
                var avgCenter = meta.CenterSum / meta.Count;
                var threshold = Math.Max(meta.MaxHeight, height) * 0.5;
                if (Math.Abs(centerY - avgCenter) <= threshold)
                {
                    rows[lastIdx].Add(line);
                    rowMeta[lastIdx] = (meta.CenterSum + centerY, meta.Count + 1, Math.Max(meta.MaxHeight, height));
                    placed = true;
                }
            }

            if (!placed)
            {
                rows.Add([line]);
                rowMeta.Add((centerY, 1, height));
            }
        }

        foreach (var row in rows)
        {
            row.Sort(static (a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
        }

        return rows;
    }

    private static IReadOnlyList<OcrNormalizedRect> SortBoxReadingOrder(List<OcrNormalizedRect> boxes)
    {
        if (boxes.Count <= 1)
        {
            return boxes;
        }

        var dummyLines = boxes.Select(static b => new OcrLineResult(string.Empty, 1f, b, Array.Empty<OcrCharBox>()));
        return SortReadingOrder(dummyLines).Select(static l => l.Bounds).ToList();
    }

    private static (double X, double Y) AnchorPoint(OcrNormalizedRect anchor)
    {
        var cx = SanitizeFinite(anchor.X) + Math.Max(0.0, SanitizeFinite(anchor.Width)) * 0.5;
        var cy = SanitizeFinite(anchor.Y) + Math.Max(0.0, SanitizeFinite(anchor.Height)) * 0.5;
        return (Math.Clamp(cx, 0.0, 1.0), Math.Clamp(cy, 0.0, 1.0));
    }

    private static (double Top, double Bottom) GetRowVerticalSpan(IReadOnlyList<OcrLineResult> row)
    {
        var top = double.PositiveInfinity;
        var bottom = double.NegativeInfinity;
        foreach (var line in row)
        {
            var clamped = ClampNormalizedRect(line.Bounds);
            if (clamped.Y < top) top = clamped.Y;
            if (clamped.Y + clamped.Height > bottom) bottom = clamped.Y + clamped.Height;
        }

        return (top, bottom);
    }

    private static (int Slot, double Y, double X) ComputeAnchorOrderKey(
        IReadOnlyList<IReadOnlyList<OcrLineResult>> rows,
        (double X, double Y) point)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var (top, bottom) = GetRowVerticalSpan(rows[i]);
            if (point.Y < top)
            {
                return (i * 2, point.Y, point.X);
            }

            if (point.Y <= bottom)
            {
                return (i * 2 + 1, point.Y, point.X);
            }
        }

        return (rows.Count * 2, point.Y, point.X);
    }

    private static int CompareOrderKeys((int Slot, double Y, double X) a, (int Slot, double Y, double X) b)
    {
        var slotCmp = a.Slot.CompareTo(b.Slot);
        if (slotCmp != 0)
        {
            return slotCmp;
        }

        // Within the same row (odd slot), order left-to-right so slight diagonal drags stay intuitive.
        if ((a.Slot & 1) == 1)
        {
            var xCmp = a.X.CompareTo(b.X);
            return xCmp != 0 ? xCmp : a.Y.CompareTo(b.Y);
        }

        var yCmp = a.Y.CompareTo(b.Y);
        return yCmp != 0 ? yCmp : a.X.CompareTo(b.X);
    }

    private static IReadOnlyList<OcrCharBox> GetEffectiveChars(OcrLineResult line)
    {
        if (line.Chars is { Count: > 0 })
        {
            return line.Chars;
        }

        if (string.IsNullOrEmpty(line.Text))
        {
            return Array.Empty<OcrCharBox>();
        }

        var bounds = ClampNormalizedRect(line.Bounds);
        var charW = bounds.Width / line.Text.Length;
        var fallback = new List<OcrCharBox>(line.Text.Length);
        for (var i = 0; i < line.Text.Length; i++)
        {
            fallback.Add(new OcrCharBox(
                line.Text[i].ToString(),
                new OcrNormalizedRect(bounds.X + i * charW, bounds.Y, charW, bounds.Height)));
        }

        return fallback;
    }

    private static double SanitizeFinite(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : value;
}
