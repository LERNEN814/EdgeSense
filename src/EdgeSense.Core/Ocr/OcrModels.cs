namespace EdgeSense.Core.Ocr;

/// <summary>
/// Normalized bounding rectangle in <c>[0..1]</c> image coordinates.
/// </summary>
public sealed record OcrNormalizedRect(double X, double Y, double Width, double Height);

/// <summary>
/// Character-level bounding box produced by OCR line decoding.
/// </summary>
public sealed record OcrCharBox(string Char, OcrNormalizedRect Bounds);

/// <summary>
/// Recognized text line with confidence score, normalized bounds, and character boxes.
/// </summary>
public sealed record OcrLineResult(
    string Text,
    float Confidence,
    OcrNormalizedRect Bounds,
    IReadOnlyList<OcrCharBox> Chars);

/// <summary>
/// Full OCR output for a single image frame, including execution device and latency telemetry.
/// </summary>
public sealed record OcrDocumentResult(
    int ImageWidthPx,
    int ImageHeightPx,
    string DeviceUsed,
    double ElapsedMs,
    IReadOnlyList<OcrLineResult> Lines);
