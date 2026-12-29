using EdgeSense.Core.Motion;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class SpringAndEdgeLayoutTests
{
    [Fact]
    public void SpringSolver_ConvergesSmoothly_AndRetargetsMidFlightWithoutTeleport()
    {
        var spring = new SpringSolver(stiffness: 260, damping: 22);
        spring.SnapTo(0);
        spring.Retarget(100);

        for (int i = 0; i < 10; i++) spring.Step(1.0 / 60.0, reducedMotion: false);
        var midPos = spring.Position;
        Assert.True(spring.Velocity > 0);
        Assert.InRange(midPos, 10, 100);

        spring.Retarget(0);
        spring.Step(1.0 / 60.0, reducedMotion: false);
        Assert.True(Math.Abs(spring.Position - midPos) < 25.0);

        for (int i = 0; i < 180; i++) spring.Step(1.0 / 60.0, reducedMotion: false);
        Assert.True(spring.IsSettled);
        Assert.InRange(spring.Position, -0.1, 0.1);
    }

    [Fact]
    public void ReducedMotion_SnapsImmediately()
    {
        var spring = new SpringSolver();
        spring.SnapTo(0);
        spring.Retarget(120);
        spring.Step(0.016, reducedMotion: true);
        Assert.Equal(120, spring.Position);
        Assert.True(spring.IsSettled);
    }

    [Fact]
    public void ClampHandleY_UsesMonitorOriginAndStaysWithinMargin()
    {
        var workArea = new DockRect(Left: 1920, Top: -200, Width: 1920, Height: 1032);
        var topClamped = EdgeDockGeometry.ComputeHandleRect(workArea, -0.5);
        var bottomClamped = EdgeDockGeometry.ComputeHandleRect(workArea, 1.8);

        Assert.True(topClamped.Top >= workArea.Top + 16);
        Assert.True(bottomClamped.Top + bottomClamped.Height <= workArea.Top + workArea.Height - 16);
        Assert.Equal(workArea.Left + workArea.Width - topClamped.Width, topClamped.Left);
    }

    [Fact]
    public void ResolveTargetWorkArea_FallsBackToPrimaryWhenSavedMonitorDisconnected()
    {
        var primary = new MonitorInfo(@"\\.\DISPLAY1", new DockRect(0, 0, 2560, 1552), IsPrimary: true);
        var secondary = new MonitorInfo(@"\\.\DISPLAY2", new DockRect(2560, 0, 1920, 1032), IsPrimary: false);

        Assert.Equal(secondary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary, secondary }, @"\\.\DISPLAY2"));
        Assert.Equal(primary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary, secondary }, @"\\.\DISPLAY9_DISCONNECTED"));
        Assert.Equal(primary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary }, null));
    }

    [Fact]
    public void HoverDwell_Requires120MsInsideHandle_ButDragOverOpensAtZeroMs()
    {
        Assert.False(EdgeDockGeometry.ShouldOpenFromHover(false, 500, 120, false));
        Assert.False(EdgeDockGeometry.ShouldOpenFromHover(true, 119, 120, false));
        Assert.True(EdgeDockGeometry.ShouldOpenFromHover(true, 120, 120, false));
        Assert.True(EdgeDockGeometry.ShouldOpenFromHover(true, 0, 120, isDraggingExternalData: true));
    }

    [Fact]
    public void SpringSolver_GuardsInvalidAndHugeTimeSteps()
    {
        var spring = new SpringSolver();
        spring.SnapTo(10);
        spring.Retarget(110);

        Assert.Equal(10, spring.Step(0, reducedMotion: false));
        Assert.Equal(10, spring.Step(-0.016, reducedMotion: false));
        Assert.Equal(10, spring.Step(double.NaN, reducedMotion: false));
        Assert.Equal(10, spring.Step(double.PositiveInfinity, reducedMotion: false));

        var stepped = spring.Step(10.0, reducedMotion: false);
        Assert.True(double.IsFinite(stepped));
        Assert.InRange(stepped, 10, 125);
    }

    [Fact]
    public void EdgeDockGeometry_ComputesDrawerRectWithMonitorOrigin_AndHandlesEmptyMonitorsSafely()
    {
        var workArea = new DockRect(Left: -1920, Top: -120, Width: 1920, Height: 1040);
        var drawer = EdgeDockGeometry.ComputeDrawerRect(workArea, drawerWidth: 380, margin: 12);

        Assert.Equal(-1920 + 1920 - 380 - 12, drawer.Left);
        Assert.Equal(-120 + 12, drawer.Top);
        Assert.Equal(380, drawer.Width);
        Assert.Equal(1040 - 24, drawer.Height);

        Assert.Equal(0.5, EdgeDockGeometry.ClampYRatio(double.NaN));
        Assert.Equal(0.5, EdgeDockGeometry.ClampYRatio(double.PositiveInfinity));
        Assert.Equal(0.05, EdgeDockGeometry.ClampYRatio(-1.0));
        Assert.Equal(0.95, EdgeDockGeometry.ClampYRatio(2.0));

        var secondaryOnly = new MonitorInfo(@"\\.\DISPLAY3", new DockRect(1920, 0, 1280, 720), IsPrimary: false);
        Assert.Equal(secondaryOnly, EdgeDockGeometry.ResolveTargetWorkArea(new[] { secondaryOnly }, "missing"));

        var emptyFallback = EdgeDockGeometry.ResolveTargetWorkArea(Array.Empty<MonitorInfo>(), null);
        Assert.True(emptyFallback.WorkArea.Width > 0);
        Assert.True(emptyFallback.WorkArea.Height > 0);

        Assert.False(EdgeDockGeometry.ShouldOpenFromHover(false, 0, 120, isDraggingExternalData: true));
        Assert.False(EdgeDockGeometry.ShouldOpenFromHover(true, -5, 120, isDraggingExternalData: false));
    }

    [Fact]
    public void SpringSolver_WithNormalizedOpacityPreset_SettlesWithinFineEpsilon()
    {
        var spring = new SpringSolver(SpringPresets.NormalizedOpacity);
        spring.SnapTo(0.0);
        spring.Retarget(1.0);

        // After 1 frame from 0 -> 1, must NOT prematurely settle with old 0.05 epsilon.
        spring.Step(1.0 / 60.0, reducedMotion: false);
        Assert.False(spring.IsSettled);

        // Drive until settled; verify smooth convergence right to 1.0 without snapping at 0.96.
        bool passedAboveNinetyFiveWithoutSettle = false;
        for (int i = 0; i < 90; i++)
        {
            spring.Step(1.0 / 60.0, reducedMotion: false);
            if (!spring.IsSettled && spring.Position > 0.95)
            {
                passedAboveNinetyFiveWithoutSettle = true;
            }
        }

        Assert.True(passedAboveNinetyFiveWithoutSettle);
        Assert.True(spring.IsSettled);
        Assert.Equal(1.0, spring.Position);

        // Retargeting mid-flight with a different preset preserves continuity.
        var openClose = new SpringSolver(SpringPresets.SnappyOpen);
        openClose.SnapTo(24.0);
        openClose.Retarget(0.0);
        for (int i = 0; i < 6; i++) openClose.Step(1.0 / 60.0, reducedMotion: false);
        double midPos = openClose.Position;
        openClose.Configure(SpringPresets.CrispClose);
        openClose.Retarget(24.0);
        Assert.Equal(midPos, openClose.Position);
    }
}
