using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Ocr;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Windows;
using Drawing = System.Drawing;
using DrawingImaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;

namespace EdgeSense.Shell.Capture;

/// <summary>
/// Holds a raw BGRA32 screen capture along with a frozen WPF <see cref="BitmapSource"/>
/// and lazy on-demand PNG encoders for full-frame or cropped exports.
/// </summary>
public sealed record CapturedFrame(
    MonitorLayoutHelper.ResolvedMonitorLayout Layout,
    Drawing.Rectangle PhysicalBoundsPx,
    BitmapSource Image,
    byte[] BgraPixels,
    int WidthPx,
    int HeightPx,
    int StrideBytes,
    string? WindowTitle)
{
    /// <summary>
    /// Lazily encodes the full captured frame to PNG bytes on demand.
    /// </summary>
    public byte[] EncodeFullPng() => EncodeBitmapSourceToPng(Image);

    /// <summary>
    /// Lazily encodes the full captured frame to PNG bytes for vision models,
    /// downscaling proportionally only if the longest side exceeds <paramref name="maxLongSidePx"/>.
    /// </summary>
    public byte[] EncodeVisionPng(int maxLongSidePx = 1280) =>
        EncodeDownscaledPng(Image, maxLongSidePx);

    /// <summary>
    /// Lazily slices the specified normalized region from <see cref="BgraPixels"/>
    /// and encodes only the cropped bitmap to PNG bytes.
    /// </summary>
    public byte[] EncodeCropPng(OcrNormalizedRect region)
    {
        var cropBitmap = CreateCropBitmapSource(region);
        return EncodeBitmapSourceToPng(cropBitmap);
    }

    /// <summary>
    /// Lazily slices the specified normalized region from <see cref="BgraPixels"/>
    /// and encodes it to PNG bytes for vision models, downscaling only when exceeding <paramref name="maxLongSidePx"/>.
    /// </summary>
    public byte[] EncodeCropVisionPng(OcrNormalizedRect region, int maxLongSidePx = 1280)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLongSidePx, 64);
        var cropBitmap = CreateCropBitmapSource(region);
        return EncodeDownscaledPng(cropBitmap, maxLongSidePx);
    }

    private BitmapSource CreateCropBitmapSource(OcrNormalizedRect region)
    {
        ArgumentNullException.ThrowIfNull(region);

        if (WidthPx <= 0 || HeightPx <= 0 || StrideBytes < (long)WidthPx * 4 || BgraPixels.Length < (long)StrideBytes * HeightPx)
        {
            throw new InvalidOperationException("Captured frame pixel buffer is invalid or unavailable.");
        }

        var clamped = OcrPostProcessor.ClampNormalizedRect(region);

        int leftPx = Math.Clamp((int)Math.Floor(clamped.X * WidthPx), 0, WidthPx - 1);
        int topPx = Math.Clamp((int)Math.Floor(clamped.Y * HeightPx), 0, HeightPx - 1);
        int rightPx = Math.Clamp((int)Math.Ceiling((clamped.X + clamped.Width) * WidthPx), leftPx + 1, WidthPx);
        int bottomPx = Math.Clamp((int)Math.Ceiling((clamped.Y + clamped.Height) * HeightPx), topPx + 1, HeightPx);

        int cropW = Math.Max(1, rightPx - leftPx);
        int cropH = Math.Max(1, bottomPx - topPx);
        int cropStride = cropW * 4;
        var cropBuffer = new byte[cropStride * cropH];

        for (int row = 0; row < cropH; row++)
        {
            int srcOffset = (topPx + row) * StrideBytes + leftPx * 4;
            Buffer.BlockCopy(BgraPixels, srcOffset, cropBuffer, row * cropStride, cropStride);
        }

        double dpi = 96.0 * (Layout.Scale > 0 ? Layout.Scale : 1.0);
        var cropBitmap = BitmapSource.Create(
            cropW,
            cropH,
            dpi,
            dpi,
            PixelFormats.Bgr32,
            palette: null,
            cropBuffer,
            cropStride);
        cropBitmap.Freeze();
        return cropBitmap;
    }

    private static byte[] EncodeDownscaledPng(BitmapSource source, int maxLongSidePx)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLongSidePx, 64);

        if (source.PixelWidth <= maxLongSidePx && source.PixelHeight <= maxLongSidePx)
        {
            return EncodeBitmapSourceToPng(source);
        }

        double ratio = (double)maxLongSidePx / Math.Max(source.PixelWidth, source.PixelHeight);
        var scaled = new TransformedBitmap(source, new ScaleTransform(ratio, ratio));
        scaled.Freeze();
        return EncodeBitmapSourceToPng(scaled);
    }

    private static byte[] EncodeBitmapSourceToPng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}

/// <summary>
/// Captures monitor or foreground-window pixel buffers in raw BGRA32 format without synchronous PNG encoding.
/// </summary>
public static class ScreenCaptureHelper
{
    private const int MinForegroundWindowSidePx = 32;

    public static MonitorLayoutHelper.ResolvedMonitorLayout ResolveCursorMonitor(string? fallbackDeviceName = null)
    {
        if (NativeMethods.GetCursorPos(out var pt))
        {
            var screen = WinForms.Screen.FromPoint(new Drawing.Point(pt.X, pt.Y));
            if (screen is not null)
            {
                return BuildMonitorLayout(screen);
            }
        }

        return MonitorLayoutHelper.ResolveMonitor(fallbackDeviceName);
    }

    public static CapturedFrame CaptureMonitor(MonitorLayoutHelper.ResolvedMonitorLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return CaptureRegion(layout, layout.Screen.Bounds, windowTitle: null);
    }

    public static CapturedFrame CaptureForegroundWindowOrMonitor(
        IntPtr foregroundHwnd,
        MonitorLayoutHelper.ResolvedMonitorLayout fallbackLayout)
    {
        ArgumentNullException.ThrowIfNull(fallbackLayout);

        if (foregroundHwnd == IntPtr.Zero)
        {
            return CaptureMonitor(fallbackLayout);
        }

        if (!TryGetWindowPhysicalBounds(foregroundHwnd, out var windowRect) ||
            windowRect.Width < MinForegroundWindowSidePx ||
            windowRect.Height < MinForegroundWindowSidePx)
        {
            return CaptureMonitor(fallbackLayout);
        }

        var screen = WinForms.Screen.FromRectangle(windowRect) ?? fallbackLayout.Screen;
        var clipped = Drawing.Rectangle.Intersect(windowRect, screen.Bounds);
        if (clipped.Width < MinForegroundWindowSidePx || clipped.Height < MinForegroundWindowSidePx)
        {
            return CaptureMonitor(fallbackLayout);
        }

        var layout = string.Equals(screen.DeviceName, fallbackLayout.Screen.DeviceName, StringComparison.OrdinalIgnoreCase)
            ? fallbackLayout
            : BuildMonitorLayout(screen);

        string? windowTitle = TryGetWindowTitle(foregroundHwnd);
        return CaptureRegion(layout, clipped, windowTitle);
    }

    private static CapturedFrame CaptureRegion(
        MonitorLayoutHelper.ResolvedMonitorLayout layout,
        Drawing.Rectangle physicalBoundsPx,
        string? windowTitle)
    {
        int width = Math.Max(1, physicalBoundsPx.Width);
        int height = Math.Max(1, physicalBoundsPx.Height);
        var normalizedBounds = new Drawing.Rectangle(physicalBoundsPx.Left, physicalBoundsPx.Top, width, height);

        using var bitmap = new Drawing.Bitmap(width, height, DrawingImaging.PixelFormat.Format32bppArgb);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                normalizedBounds.Left,
                normalizedBounds.Top,
                0,
                0,
                new Drawing.Size(width, height),
                Drawing.CopyPixelOperation.SourceCopy);
        }

        int strideBytes = width * 4;
        var bgraPixels = new byte[strideBytes * height];
        var lockRect = new Drawing.Rectangle(0, 0, width, height);
        var bitmapData = bitmap.LockBits(
            lockRect,
            DrawingImaging.ImageLockMode.ReadOnly,
            DrawingImaging.PixelFormat.Format32bppArgb);

        try
        {
            int srcStride = bitmapData.Stride;
            if (srcStride == strideBytes)
            {
                Marshal.Copy(bitmapData.Scan0, bgraPixels, 0, bgraPixels.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    IntPtr srcRow = IntPtr.Add(bitmapData.Scan0, y * srcStride);
                    Marshal.Copy(srcRow, bgraPixels, y * strideBytes, strideBytes);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }

        double dpi = 96.0 * (layout.Scale > 0 ? layout.Scale : 1.0);
        // Bgr32 shares the exact 32-bit BGRA byte layout while treating alpha as opaque,
        // preventing GDI CopyFromScreen alpha=0 pixels from rendering black in WPF.
        var wpfBitmap = BitmapSource.Create(
            width,
            height,
            dpi,
            dpi,
            PixelFormats.Bgr32,
            palette: null,
            bgraPixels,
            strideBytes);
        wpfBitmap.Freeze();

        return new CapturedFrame(
            layout,
            normalizedBounds,
            wpfBitmap,
            bgraPixels,
            width,
            height,
            strideBytes,
            windowTitle);
    }

    private static MonitorLayoutHelper.ResolvedMonitorLayout BuildMonitorLayout(WinForms.Screen screen)
    {
        double scale = MonitorLayoutHelper.GetMonitorScale(screen);
        var wa = screen.WorkingArea;
        var workAreaDip = new DockRect(
            wa.Left / scale,
            wa.Top / scale,
            wa.Width / scale,
            wa.Height / scale);
        return new MonitorLayoutHelper.ResolvedMonitorLayout(screen, scale, workAreaDip);
    }

    private static bool TryGetWindowPhysicalBounds(IntPtr hwnd, out Drawing.Rectangle rect)
    {
        if (NativeMethods.DwmGetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var dwmRect,
                Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            rect = Drawing.Rectangle.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
            return true;
        }

        if (NativeMethods.GetWindowRect(hwnd, out var winRect))
        {
            rect = Drawing.Rectangle.FromLTRB(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);
            return true;
        }

        rect = Drawing.Rectangle.Empty;
        return false;
    }

    private static string? TryGetWindowTitle(IntPtr hwnd)
    {
        int length = NativeMethods.GetWindowTextLengthW(hwnd);
        if (length <= 0)
        {
            return null;
        }

        var buffer = new char[length + 1];
        int copied = NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Length);
        if (copied <= 0)
        {
            return null;
        }

        var title = new string(buffer, 0, copied).Trim();
        return string.IsNullOrEmpty(title) ? null : title;
    }
}
