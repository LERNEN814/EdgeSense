using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EdgeSense.Core.Memory;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Ocr;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Windows;
using Drawing = System.Drawing;
using DrawingImaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;

namespace EdgeSense.Shell.Capture;

/// <summary>
/// Holds a raw BGRA32 screen capture backed by deterministic unmanaged memory (<see cref="NativePixelBuffer"/>)
/// along with a frozen WPF <see cref="BitmapSource"/> and lazy on-demand PNG encoders.
/// </summary>
public sealed class CapturedFrame : IDisposable
{
    public CapturedFrame(
        MonitorLayoutHelper.ResolvedMonitorLayout layout,
        Drawing.Rectangle physicalBoundsPx,
        BitmapSource image,
        NativePixelBuffer pixelBuffer,
        int widthPx,
        int heightPx,
        int strideBytes,
        string? windowTitle)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(pixelBuffer);

        Layout = layout;
        PhysicalBoundsPx = physicalBoundsPx;
        Image = image;
        PixelBuffer = pixelBuffer;
        WidthPx = widthPx;
        HeightPx = heightPx;
        StrideBytes = strideBytes;
        WindowTitle = windowTitle;
    }

    public MonitorLayoutHelper.ResolvedMonitorLayout Layout { get; }
    public Drawing.Rectangle PhysicalBoundsPx { get; }
    public BitmapSource Image { get; }
    public NativePixelBuffer PixelBuffer { get; }
    public ReadOnlyMemory<byte> BgraPixels => PixelBuffer.Memory;
    public int WidthPx { get; }
    public int HeightPx { get; }
    public int StrideBytes { get; }
    public string? WindowTitle { get; }

    public IDisposable? TryAcquirePixelLease() => PixelBuffer.TryAcquireLease();

    public void Dispose() => PixelBuffer.Dispose();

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
    /// Lazily slices the specified normalized region from <see cref="PixelBuffer"/>
    /// and encodes only the cropped bitmap to PNG bytes.
    /// </summary>
    public byte[] EncodeCropPng(OcrNormalizedRect region)
    {
        var cropBitmap = CreateCropBitmapSource(region);
        return EncodeBitmapSourceToPng(cropBitmap);
    }

    /// <summary>
    /// Lazily slices the specified normalized region from <see cref="PixelBuffer"/>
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

        using var lease = TryAcquirePixelLease();
        if (lease is null)
        {
            throw new ObjectDisposedException(nameof(CapturedFrame), "Captured frame pixel buffer has been released.");
        }

        var srcSpan = PixelBuffer.Memory.Span;
        if (WidthPx <= 0 || HeightPx <= 0 || StrideBytes < (long)WidthPx * 4 || srcSpan.Length < (long)StrideBytes * HeightPx)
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
        int cropByteLen = checked(cropStride * cropH);
        var cropBuffer = ArrayPool<byte>.Shared.Rent(cropByteLen);

        try
        {
            for (int row = 0; row < cropH; row++)
            {
                int srcOffset = (topPx + row) * StrideBytes + leftPx * 4;
                srcSpan.Slice(srcOffset, cropStride).CopyTo(cropBuffer.AsSpan(row * cropStride, cropStride));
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
        finally
        {
            ArrayPool<byte>.Shared.Return(cropBuffer);
        }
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
/// Captures monitor or foreground-window pixel buffers directly into deterministic native BGRA32 memory
/// using Win32 <c>CreateDIBSection</c> + <c>BitBlt</c> (with GDI+ fallback) and zero synchronous PNG encoding.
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

        int strideBytes = checked(width * 4);
        int byteLength = checked(strideBytes * height);
        var pixelBuffer = NativePixelBuffer.Allocate(byteLength);

        try
        {
            if (!TryCaptureWithDibSection(normalizedBounds.Left, normalizedBounds.Top, width, height, byteLength, pixelBuffer))
            {
                CaptureWithGdiPlusFallback(normalizedBounds, width, height, strideBytes, pixelBuffer);
            }

            double dpi = 96.0 * (layout.Scale > 0 ? layout.Scale : 1.0);
            // Bgr32 shares the exact 32-bit BGRA byte layout while treating alpha as opaque,
            // preventing GDI BitBlt alpha=0 pixels from rendering black in WPF.
            var wpfBitmap = BitmapSource.Create(
                width,
                height,
                dpi,
                dpi,
                PixelFormats.Bgr32,
                palette: null,
                pixelBuffer.Pointer,
                pixelBuffer.ByteLength,
                strideBytes);
            wpfBitmap.Freeze();

            return new CapturedFrame(
                layout,
                normalizedBounds,
                wpfBitmap,
                pixelBuffer,
                width,
                height,
                strideBytes,
                windowTitle);
        }
        catch
        {
            pixelBuffer.Dispose();
            throw;
        }
    }

    private static unsafe bool TryCaptureWithDibSection(
        int leftPx,
        int topPx,
        int width,
        int height,
        int byteLength,
        NativePixelBuffer destination)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr prevObj = IntPtr.Zero;

        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                return false;
            }

            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return false;
            }

            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB matching WPF/PP-OCR row order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = (uint)byteLength
                }
            };

            hBitmap = NativeMethods.CreateDIBSection(
                memDc,
                ref bmi,
                NativeMethods.DIB_RGB_COLORS,
                out IntPtr dibBits,
                IntPtr.Zero,
                0);
            if (hBitmap == IntPtr.Zero || dibBits == IntPtr.Zero)
            {
                return false;
            }

            prevObj = NativeMethods.SelectObject(memDc, hBitmap);
            if (!NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, leftPx, topPx, NativeMethods.SRCCOPY))
            {
                return false;
            }

            Buffer.MemoryCopy((void*)dibBits, (void*)destination.Pointer, byteLength, byteLength);
            return true;
        }
        finally
        {
            if (prevObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                _ = NativeMethods.SelectObject(memDc, prevObj);
            }

            if (hBitmap != IntPtr.Zero)
            {
                _ = NativeMethods.DeleteObject(hBitmap);
            }

            if (memDc != IntPtr.Zero)
            {
                _ = NativeMethods.DeleteDC(memDc);
            }

            if (screenDc != IntPtr.Zero)
            {
                _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    private static unsafe void CaptureWithGdiPlusFallback(
        Drawing.Rectangle normalizedBounds,
        int width,
        int height,
        int strideBytes,
        NativePixelBuffer destination)
    {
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

        var lockRect = new Drawing.Rectangle(0, 0, width, height);
        var bitmapData = bitmap.LockBits(
            lockRect,
            DrawingImaging.ImageLockMode.ReadOnly,
            DrawingImaging.PixelFormat.Format32bppArgb);

        try
        {
            byte* dstBase = (byte*)destination.Pointer;
            byte* srcBase = (byte*)bitmapData.Scan0;
            int srcStride = bitmapData.Stride;

            if (srcStride == strideBytes)
            {
                Buffer.MemoryCopy(srcBase, dstBase, destination.ByteLength, destination.ByteLength);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(srcBase + y * srcStride, dstBase + y * strideBytes, strideBytes, strideBytes);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }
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
