using System.Windows;
using System.Windows.Interop;
using EdgeSense.Core.Motion;
using WinForms = System.Windows.Forms;

namespace EdgeSense.Shell.Windows;

public static class MonitorLayoutHelper
{
    public sealed record ResolvedMonitorLayout(
        WinForms.Screen Screen,
        double Scale,
        DockRect WorkAreaDip);

    public static ResolvedMonitorLayout ResolveMonitor(string? savedDeviceName)
    {
        var screens = WinForms.Screen.AllScreens;
        if (screens.Length == 0)
        {
            return new ResolvedMonitorLayout(
                WinForms.Screen.PrimaryScreen!,
                1.0,
                new DockRect(0, 0, 1920, 1080));
        }

        var monitorInfos = new List<MonitorInfo>(screens.Length);
        var scales = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var screen in screens)
        {
            double scale = GetMonitorScale(screen);
            scales[screen.DeviceName] = scale;
            var wa = screen.WorkingArea;
            monitorInfos.Add(new MonitorInfo(
                screen.DeviceName,
                new DockRect(wa.Left / scale, wa.Top / scale, wa.Width / scale, wa.Height / scale),
                screen.Primary));
        }

        var chosen = EdgeDockGeometry.ResolveTargetWorkArea(monitorInfos, savedDeviceName);
        var matchedScreen = screens.FirstOrDefault(s =>
            string.Equals(s.DeviceName, chosen.DeviceName, StringComparison.OrdinalIgnoreCase))
            ?? WinForms.Screen.PrimaryScreen
            ?? screens[0];

        double chosenScale = scales.TryGetValue(matchedScreen.DeviceName, out var s) ? s : 1.0;
        return new ResolvedMonitorLayout(matchedScreen, chosenScale, chosen.WorkArea);
    }

    public static void PlaceWindowPhysical(
        Window window,
        ResolvedMonitorLayout layout,
        DockRect targetDipRect)
    {
        double scale = layout.Scale;
        var wa = layout.Screen.WorkingArea;

        int pxLeft = wa.Left + (int)Math.Round((targetDipRect.Left - layout.WorkAreaDip.Left) * scale);
        int pxTop = wa.Top + (int)Math.Round((targetDipRect.Top - layout.WorkAreaDip.Top) * scale);
        int pxWidth = Math.Max(1, (int)Math.Round(targetDipRect.Width * scale));
        int pxHeight = Math.Max(1, (int)Math.Round(targetDipRect.Height * scale));

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Interop.NativeMethods.SetWindowPos(
                hwnd,
                Interop.NativeMethods.HWND_TOPMOST,
                pxLeft,
                pxTop,
                pxWidth,
                pxHeight,
                Interop.NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            window.Left = targetDipRect.Left;
            window.Top = targetDipRect.Top;
            window.Width = targetDipRect.Width;
            window.Height = targetDipRect.Height;
        }
    }

    public static (int LeftPx, int TopPx) ComputePhysicalTopLeft(
        ResolvedMonitorLayout layout,
        DockRect targetDipRect)
    {
        double scale = layout.Scale;
        var wa = layout.Screen.WorkingArea;
        int pxLeft = wa.Left + (int)Math.Round((targetDipRect.Left - layout.WorkAreaDip.Left) * scale);
        int pxTop = wa.Top + (int)Math.Round((targetDipRect.Top - layout.WorkAreaDip.Top) * scale);
        return (pxLeft, pxTop);
    }

    /// <summary>
    /// Fast per-frame window move omitting size and Z-order flags so Win11 DWM Acrylic avoids
    /// surface reallocation and topmost Z-order thrashing during spring animations.
    /// </summary>
    public static void MoveWindowFast(IntPtr hwnd, int pxLeft, int pxTop)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        Interop.NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            pxLeft,
            pxTop,
            0,
            0,
            Interop.NativeMethods.SWP_NOSIZE |
            Interop.NativeMethods.SWP_NOZORDER |
            Interop.NativeMethods.SWP_NOACTIVATE);
    }

    public static double GetMonitorScale(WinForms.Screen screen)
    {
        var wa = screen.WorkingArea;
        var pt = new Interop.NativeMethods.POINT
        {
            X = wa.Left + wa.Width / 2,
            Y = wa.Top + wa.Height / 2
        };

        IntPtr hMonitor = Interop.NativeMethods.MonitorFromPoint(pt, Interop.NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (hMonitor != IntPtr.Zero &&
            Interop.NativeMethods.GetDpiForMonitor(hMonitor, Interop.NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
            dpiX >= 96)
        {
            return dpiX / 96.0;
        }

        return 1.0;
    }
}
