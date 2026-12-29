namespace EdgeSense.Core.Motion;

public readonly record struct DockRect(double Left, double Top, double Width, double Height);

public readonly record struct PhysicalDrawerAnchor(DockRect RectDip, int BaseLeftPx, int BaseTopPx, double Scale)
{
    public int SlideLeftPx(double offsetDip) => BaseLeftPx + (int)Math.Round(offsetDip * Scale);
}

public sealed record MonitorInfo(string DeviceName, DockRect WorkArea, bool IsPrimary);

/// <summary>
/// Pure geometry and anti-accidental-touch rules for right-edge docking across multi-monitor setups.
/// </summary>
public static class EdgeDockGeometry
{
    private const double MinYRatio = 0.05;
    private const double MaxYRatio = 0.95;
    private const double DefaultYRatio = 0.5;
    private const double HandleEdgeMargin = 16.0;
    private const double FallbackWorkAreaWidth = 1920.0;
    private const double FallbackWorkAreaHeight = 1080.0;

    public static double ClampYRatio(double ratio) =>
        double.IsFinite(ratio) ? Math.Clamp(ratio, MinYRatio, MaxYRatio) : DefaultYRatio;

    public static DockRect ComputeHandleRect(
        DockRect workArea,
        double yRatio,
        double width = 8,
        double height = 84)
    {
        double clampedRatio = ClampYRatio(yRatio);
        double safeWidth = double.IsFinite(width) && width > 0 ? Math.Min(width, Math.Max(0, workArea.Width)) : 8;
        double safeHeight = double.IsFinite(height) && height > 0 ? height : 84;

        double minTop = workArea.Top + HandleEdgeMargin;
        double maxTop = Math.Max(minTop, workArea.Top + workArea.Height - HandleEdgeMargin - safeHeight);
        double idealTop = workArea.Top + clampedRatio * workArea.Height - safeHeight / 2.0;
        double top = Math.Clamp(idealTop, minTop, maxTop);
        double left = workArea.Left + workArea.Width - safeWidth;

        return new DockRect(left, top, safeWidth, safeHeight);
    }

    public static DockRect ComputeDrawerRect(
        DockRect workArea,
        double drawerWidth = 380,
        double margin = 12)
    {
        double safeMargin = double.IsFinite(margin) && margin >= 0 ? margin : 12;
        double maxAvailableWidth = Math.Max(0, workArea.Width - safeMargin * 2);
        double effectiveWidth = double.IsFinite(drawerWidth) && drawerWidth > 0
            ? Math.Min(drawerWidth, maxAvailableWidth)
            : Math.Min(380, maxAvailableWidth);
        double height = Math.Max(0, workArea.Height - safeMargin * 2);

        double left = workArea.Left + workArea.Width - effectiveWidth - safeMargin;
        double top = workArea.Top + safeMargin;

        return new DockRect(left, top, effectiveWidth, height);
    }

    public static PhysicalDrawerAnchor ComputeDrawerPhysicalAnchor(
        int workAreaLeftPx,
        int workAreaTopPx,
        DockRect workAreaDip,
        double scale,
        double drawerWidth = 380,
        double margin = 12)
    {
        double safeScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        var rectDip = ComputeDrawerRect(workAreaDip, drawerWidth, margin);
        int baseLeftPx = workAreaLeftPx + (int)Math.Round((rectDip.Left - workAreaDip.Left) * safeScale);
        int baseTopPx = workAreaTopPx + (int)Math.Round((rectDip.Top - workAreaDip.Top) * safeScale);
        return new PhysicalDrawerAnchor(rectDip, baseLeftPx, baseTopPx, safeScale);
    }

    public static MonitorInfo ResolveTargetWorkArea(
        IReadOnlyList<MonitorInfo> monitors,
        string? savedDeviceName)
    {
        if (monitors is null || monitors.Count == 0)
        {
            return new MonitorInfo(
                string.Empty,
                new DockRect(0, 0, FallbackWorkAreaWidth, FallbackWorkAreaHeight),
                IsPrimary: true);
        }

        if (!string.IsNullOrWhiteSpace(savedDeviceName))
        {
            for (int i = 0; i < monitors.Count; i++)
            {
                if (string.Equals(monitors[i].DeviceName, savedDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return monitors[i];
                }
            }
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].IsPrimary)
            {
                return monitors[i];
            }
        }

        return monitors[0];
    }

    public static bool ShouldOpenFromHover(
        bool cursorInsideHandleBounds,
        double hoverElapsedMs,
        int dwellMs,
        bool isDraggingExternalData)
    {
        if (!cursorInsideHandleBounds)
        {
            return false;
        }

        if (isDraggingExternalData)
        {
            return true;
        }

        if (!double.IsFinite(hoverElapsedMs) || hoverElapsedMs < 0)
        {
            return false;
        }

        return hoverElapsedMs >= Math.Max(0, dwellMs);
    }
}
