using EdgeSense.Core.Ocr;

namespace EdgeSense.AiWorker;

public sealed partial class PpOcrEngine
{
    internal readonly record struct CropSpec(
        OcrNormalizedRect Box,
        int X0,
        int Y0,
        int CropWidth,
        int CropHeight,
        int ScaledWidth);

    /// <summary>
    /// Sorts OCR text crops ascending by <see cref="CropSpec.ScaledWidth"/> and groups them into
    /// width-coherent batches so wide lines do not pad dozens of short words to 2000+ px.
    /// </summary>
    internal static List<List<CropSpec>> BuildWidthSortedBatches(
        IReadOnlyList<CropSpec> crops,
        int maxBatchSize = 32,
        double maxWidthRatio = 2.0,
        int minSplitBatchSize = 4)
    {
        ArgumentNullException.ThrowIfNull(crops);
        if (crops.Count == 0)
        {
            return [];
        }

        int batchCap = Math.Max(1, maxBatchSize);
        int splitFloor = Math.Max(1, minSplitBatchSize);
        double ratioLimit = maxWidthRatio > 1.0 ? maxWidthRatio : 2.0;

        var sorted = new List<CropSpec>(crops);
        sorted.Sort(static (a, b) =>
        {
            int cmp = a.ScaledWidth.CompareTo(b.ScaledWidth);
            if (cmp != 0) return cmp;
            cmp = a.Y0.CompareTo(b.Y0);
            return cmp != 0 ? cmp : a.X0.CompareTo(b.X0);
        });

        var batches = new List<List<CropSpec>>();
        var current = new List<CropSpec>(Math.Min(batchCap, sorted.Count));

        foreach (var crop in sorted)
        {
            if (current.Count > 0)
            {
                bool hitCap = current.Count >= batchCap;
                bool hitRatioSplit = current.Count >= splitFloor &&
                                     crop.ScaledWidth > current[0].ScaledWidth * ratioLimit;
                if (hitCap || hitRatioSplit)
                {
                    batches.Add(current);
                    current = new List<CropSpec>(Math.Min(batchCap, sorted.Count));
                }
            }

            current.Add(crop);
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }
}
