using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using EdgeSense.Core.Config;
using EdgeSense.Core.Motion;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;
using Microsoft.Win32;

namespace EdgeSense.Shell.Windows;

public partial class EdgeHandleWindow : Window
{
    private const double HandleWidthDip = 10.0;
    private const double HandleHeightDip = 84.0;
    private const double DragThresholdPx = 4.0;
    private const string CapsuleWidthKey = "EdgeHandle.Width";
    private const string CapsuleOpacityKey = "EdgeHandle.Opacity";

    private readonly EdgeSenseConfig _config;
    private readonly ConfigStore _configStore;
    private readonly SpringAnimator? _animator;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _fullscreenTimer;

    private MonitorLayoutHelper.ResolvedMonitorLayout _layout;
    private long _hoverEnteredTimestamp;
    private bool _isPointerInside;
    private bool _isPointerDown;
    private bool _isDragging;
    private int _dragStartCursorYPx;
    private int _dragStartWindowTopPx;
    private bool _isFullscreenSuppressed;

    public EdgeHandleWindow(
        EdgeSenseConfig config,
        ConfigStore configStore,
        bool enableFullscreenMonitor = true,
        SpringAnimator? animator = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configStore);

        _config = config;
        _configStore = configStore;
        _animator = animator;
        _layout = MonitorLayoutHelper.ResolveMonitor(_config.TargetMonitorDevice);

        InitializeComponent();

        _hoverTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher);
        _hoverTimer.Tick += OnHoverTimerTick;

        _fullscreenTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _fullscreenTimer.Tick += OnFullscreenTimerTick;

        SourceInitialized += OnSourceInitialized;
        MouseEnter += OnHandleMouseEnter;
        MouseLeave += OnHandleMouseLeave;
        MouseLeftButtonDown += OnHandleMouseLeftButtonDown;
        MouseMove += OnHandleMouseMove;
        MouseLeftButtonUp += OnHandleMouseLeftButtonUp;
        LostMouseCapture += OnHandleLostMouseCapture;
        DragEnter += OnHandleDragEnter;
        DragOver += OnHandleDragOver;
        DragLeave += OnHandleDragLeave;
        Drop += OnHandleDrop;
        Closed += OnHandleClosed;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        ApplyPosition();

        if (enableFullscreenMonitor)
        {
            _fullscreenTimer.Start();
        }
    }

    public event EventHandler? HoverOpenRequested;
    public event EventHandler<IDataObject>? DragDropWakeRequested;
    public event EventHandler? DragDropLeft;
    public event EventHandler<IDataObject>? DroppedOnHandle;

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    public bool SuppressHoverOpen { get; set; }

    public DockRect CurrentHandleRectDip =>
        EdgeDockGeometry.ComputeHandleRect(_layout.WorkAreaDip, _config.HandleYRatio, HandleWidthDip, HandleHeightDip);

    public MonitorLayoutHelper.ResolvedMonitorLayout CurrentMonitorLayout => _layout;

    public void RefreshLayout()
    {
        _layout = MonitorLayoutHelper.ResolveMonitor(_config.TargetMonitorDevice);
        ApplyPosition();

        if (!_config.HideHandleInFullscreen && _isFullscreenSuppressed)
        {
            _isFullscreenSuppressed = false;
            ApplyFullscreenVisualState(false);
        }
    }

    public void ResetToDefaultPosition()
    {
        _config.HandleYRatio = 0.5;
        _configStore.Save(_config);
        RefreshLayout();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        Win32Backdrop.ApplyNoActivateStyle(this);
        ApplyPosition();
    }

    private void ApplyPosition()
    {
        var rect = CurrentHandleRectDip;
        MonitorLayoutHelper.PlaceWindowPhysical(this, _layout, rect);
    }

    private void OnHandleMouseEnter(object sender, MouseEventArgs e)
    {
        if (_isDragging || _isPointerDown)
        {
            return;
        }

        _isPointerInside = true;
        _hoverEnteredTimestamp = Stopwatch.GetTimestamp();
        CapsuleBorder.Background = (Brush)FindResource("GlassHoverBrush");
        AnimateCapsuleState(targetWidth: _isFullscreenSuppressed ? 6.0 : 9.0, targetOpacity: 1.0);

        int dwellMs = Math.Clamp(_config.HoverDwellMs, 0, 500);
        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(dwellMs);
        _hoverTimer.Start();
    }

    private void OnHandleMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerInside = false;
        _hoverTimer.Stop();
        if (!_isDragging)
        {
            CapsuleBorder.Background = (Brush)FindResource("HandleFillBrush");
            AnimateCapsuleState(
                targetWidth: _isFullscreenSuppressed ? 3.0 : 7.0,
                targetOpacity: _isFullscreenSuppressed ? 0.25 : 1.0);
        }
    }

    private void OnHoverTimerTick(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        if (SuppressHoverOpen || _isDragging || _isPointerDown || !_isPointerInside)
        {
            return;
        }

        if (!IsCursorInsideHandle())
        {
            return;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(_hoverEnteredTimestamp).TotalMilliseconds;
        if (elapsedMs < _config.HoverDwellMs)
        {
            _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(_config.HoverDwellMs - elapsedMs)));
            _hoverTimer.Start();
            return;
        }

        if (EdgeDockGeometry.ShouldOpenFromHover(
                cursorInsideHandleBounds: true,
                hoverElapsedMs: elapsedMs,
                dwellMs: _config.HoverDwellMs,
                isDraggingExternalData: false))
        {
            HoverOpenRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnHandleMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _hoverTimer.Stop();
        _isPointerDown = true;
        _isDragging = false;

        if (NativeMethods.GetCursorPos(out var pt))
        {
            _dragStartCursorYPx = pt.Y;
        }

        var rect = CurrentHandleRectDip;
        var wa = _layout.WorkAreaDip;
        _dragStartWindowTopPx = _layout.Screen.WorkingArea.Top +
            (int)Math.Round((rect.Top - wa.Top) * _layout.Scale);

        CaptureMouse();
        e.Handled = true;
    }

    private void OnHandleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown || !IsMouseCaptured)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        int deltaYPx = pt.Y - _dragStartCursorYPx;
        if (!_isDragging && Math.Abs(deltaYPx) < DragThresholdPx)
        {
            return;
        }

        _isDragging = true;

        var screenWa = _layout.Screen.WorkingArea;
        double scale = _layout.Scale;
        int marginPx = (int)Math.Round(16.0 * scale);
        int heightPx = Math.Max(1, (int)Math.Round(HandleHeightDip * scale));
        int widthPx = Math.Max(1, (int)Math.Round(HandleWidthDip * scale));

        int minTopPx = screenWa.Top + marginPx;
        int maxTopPx = Math.Max(minTopPx, screenWa.Bottom - marginPx - heightPx);
        int clampedTopPx = Math.Clamp(_dragStartWindowTopPx + deltaYPx, minTopPx, maxTopPx);
        int leftPx = screenWa.Right - widthPx;

        var hwnd = Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                leftPx,
                clampedTopPx,
                widthPx,
                heightPx,
                NativeMethods.SWP_NOACTIVATE);
        }

        double centerYPx = clampedTopPx + heightPx / 2.0;
        double ratio = (centerYPx - screenWa.Top) / Math.Max(1.0, screenWa.Height);
        _config.HandleYRatio = EdgeDockGeometry.ClampYRatio(ratio);
    }

    private void OnHandleMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (wasDragging)
        {
            _configStore.Save(_config);
            ApplyPosition();
        }
        else if (!SuppressHoverOpen)
        {
            HoverOpenRequested?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
    }

    private void OnHandleLostMouseCapture(object sender, MouseEventArgs e)
    {
        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;

        if (wasDragging)
        {
            _configStore.Save(_config);
            ApplyPosition();
        }

        if (!_isPointerInside)
        {
            CapsuleBorder.Background = (Brush)FindResource("HandleFillBrush");
        }
    }

    private void OnHandleDragEnter(object sender, DragEventArgs e)
    {
        _hoverTimer.Stop();
        bool canDrop = OleDragDropHelper.CanAcceptDrop(e.Data);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (!canDrop)
        {
            return;
        }

        CapsuleBorder.Background = (Brush)FindResource("HandleDropGlowBrush");
        AnimateCapsuleState(targetWidth: 9.0, targetOpacity: 1.0);
        if (EdgeDockGeometry.ShouldOpenFromHover(
                cursorInsideHandleBounds: true,
                hoverElapsedMs: 0,
                dwellMs: _config.HoverDwellMs,
                isDraggingExternalData: true))
        {
            DragDropWakeRequested?.Invoke(this, e.Data);
        }
    }

    private void OnHandleDragOver(object sender, DragEventArgs e)
    {
        e.Effects = OleDragDropHelper.CanAcceptDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnHandleDragLeave(object sender, DragEventArgs e)
    {
        CapsuleBorder.Background = (Brush)FindResource("HandleFillBrush");
        AnimateCapsuleState(targetWidth: _isFullscreenSuppressed ? 3.0 : 7.0, targetOpacity: _isFullscreenSuppressed ? 0.25 : 1.0);
        DragDropLeft?.Invoke(this, EventArgs.Empty);
    }

    private void OnHandleDrop(object sender, DragEventArgs e)
    {
        CapsuleBorder.Background = (Brush)FindResource("HandleFillBrush");
        AnimateCapsuleState(targetWidth: _isFullscreenSuppressed ? 3.0 : 7.0, targetOpacity: _isFullscreenSuppressed ? 0.25 : 1.0);
        if (OleDragDropHelper.CanAcceptDrop(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            DroppedOnHandle?.Invoke(this, e.Data);
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DragDropLeft?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
    }

    private void OnFullscreenTimerTick(object? sender, EventArgs e)
    {
        if (!_config.HideHandleInFullscreen)
        {
            if (_isFullscreenSuppressed)
            {
                _isFullscreenSuppressed = false;
                ApplyFullscreenVisualState(false);
            }
            return;
        }

        if (NativeMethods.SHQueryUserNotificationState(out int state) == 0)
        {
            bool isFullscreen = state == NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN ||
                                state == NativeMethods.QUNS_PRESENTATION_MODE;
            if (isFullscreen != _isFullscreenSuppressed)
            {
                _isFullscreenSuppressed = isFullscreen;
                ApplyFullscreenVisualState(isFullscreen);
            }
        }
    }

    private void ApplyFullscreenVisualState(bool suppressed)
    {
        if (suppressed)
        {
            InnerPill.Visibility = Visibility.Collapsed;
            AnimateCapsuleState(targetWidth: 3.0, targetOpacity: 0.25);
        }
        else
        {
            InnerPill.Visibility = Visibility.Visible;
            AnimateCapsuleState(targetWidth: _isPointerInside ? 9.0 : 7.0, targetOpacity: 1.0);
        }
    }

    private void AnimateCapsuleState(double targetWidth, double targetOpacity)
    {
        if (_animator is null)
        {
            CapsuleBorder.Width = targetWidth;
            CapsuleBorder.Opacity = targetOpacity;
            return;
        }

        double currentWidth = double.IsNaN(CapsuleBorder.Width) ? 7.0 : CapsuleBorder.Width;
        _animator.AnimateTo(
            CapsuleWidthKey,
            currentWidth,
            targetWidth,
            w => CapsuleBorder.Width = Math.Clamp(w, 2.0, HandleWidthDip),
            SpringPresets.MicroFeedback);
        _animator.AnimateTo(
            CapsuleOpacityKey,
            CapsuleBorder.Opacity,
            targetOpacity,
            o => CapsuleBorder.Opacity = Math.Clamp(o, 0.1, 1.0),
            SpringPresets.NormalizedOpacity);
    }

    private bool IsCursorInsideHandle()
    {
        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return _isPointerInside;
        }

        var rect = CurrentHandleRectDip;
        var wa = _layout.WorkAreaDip;
        var screenWa = _layout.Screen.WorkingArea;
        double scale = _layout.Scale;

        int left = screenWa.Left + (int)Math.Round((rect.Left - wa.Left) * scale) - 4;
        int top = screenWa.Top + (int)Math.Round((rect.Top - wa.Top) * scale) - 4;
        int right = left + (int)Math.Round(rect.Width * scale) + 8;
        int bottom = top + (int)Math.Round(rect.Height * scale) + 8;

        return pt.X >= left && pt.X <= right && pt.Y >= top && pt.Y <= bottom;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            Dispatcher.BeginInvoke(RefreshLayout);
        }
    }

    private void OnHandleClosed(object? sender, EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _hoverTimer.Stop();
        _fullscreenTimer.Stop();
        _animator?.Cancel(CapsuleWidthKey);
        _animator?.Cancel(CapsuleOpacityKey);
    }
}
