using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using EdgeSense.Core.Motion;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;

namespace EdgeSense.Shell.Windows;

public enum QuickMenuAction
{
    AiScreenshot,
    SummarizePage,
    RecognizeBgm,
    SmartShelf,
    Clipboard,
    Settings
}

public partial class QuickMenuWindow : Window
{
    private const double MenuWidthDip = 208.0;
    private const double MenuHeightNormalDip = 282.0;
    private const double MenuHeightDropDip = 324.0;
    private const double EdgeMarginDip = 14.0;
    private const double SlideOffsetDip = 22.0;
    private const string SlideChannelKey = "QuickMenu.Slide";

    private readonly SpringAnimator _animator;
    private readonly DispatcherTimer _dropGraceTimer;
    private readonly DispatcherTimer _hoverLeaveTimer;

    private MonitorLayoutHelper.ResolvedMonitorLayout? _activeLayout;
    private DockRect _targetRectDip;
    private DockRect _handleRectDip;
    private IntPtr _cachedHwnd;
    private int _targetBaseLeftPx;
    private int _targetBaseTopPx;
    private double _currentSlideOffsetDip;
    private long _outsideSinceTimestamp;
    private bool _isClosingHide;
    private bool _isDropWake;
    private bool _isDragInsideMenu;
    private bool _allowClose;

    public QuickMenuWindow(SpringAnimator animator)
    {
        ArgumentNullException.ThrowIfNull(animator);
        _animator = animator;

        Win32Backdrop.ConfigureAcrylicWindowChrome(this);
        InitializeComponent();

        _dropGraceTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher);
        _dropGraceTimer.Tick += OnDropGraceTimerTick;

        _hoverLeaveTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _hoverLeaveTimer.Tick += OnHoverLeaveTimerTick;

        SourceInitialized += OnSourceInitialized;
        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        DragEnter += OnMenuDragEnter;
        DragOver += OnMenuDragOver;
        DragLeave += OnMenuDragLeave;
        Drop += OnMenuDrop;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _dropGraceTimer.Stop();
            _hoverLeaveTimer.Stop();
            _animator.Cancel(SlideChannelKey);
        };
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    public event EventHandler<QuickMenuAction>? ActionSelected;
    public event EventHandler<IDataObject>? ExternalDataDropped;

    public void OpenAtHandle(
        MonitorLayoutHelper.ResolvedMonitorLayout layout,
        DockRect handleRectDip,
        bool dropWakeMode = false)
    {
        ArgumentNullException.ThrowIfNull(layout);

        _dropGraceTimer.Stop();
        _activeLayout = layout;
        _handleRectDip = handleRectDip;
        _outsideSinceTimestamp = 0;
        _isClosingHide = false;
        _isDropWake = dropWakeMode;
        _isDragInsideMenu = false;
        DropBanner.Visibility = dropWakeMode ? Visibility.Visible : Visibility.Collapsed;

        double menuHeight = dropWakeMode ? MenuHeightDropDip : MenuHeightNormalDip;
        var wa = layout.WorkAreaDip;

        double left = wa.Left + wa.Width - MenuWidthDip - EdgeMarginDip;
        double handleCenterY = handleRectDip.Top + handleRectDip.Height / 2.0;
        double minTop = wa.Top + EdgeMarginDip;
        double maxTop = Math.Max(minTop, wa.Top + wa.Height - menuHeight - EdgeMarginDip);
        double top = Math.Clamp(handleCenterY - menuHeight / 2.0, minTop, maxTop);

        _targetRectDip = new DockRect(left, top, MenuWidthDip, menuHeight);
        (_targetBaseLeftPx, _targetBaseTopPx) = MonitorLayoutHelper.ComputePhysicalTopLeft(layout, _targetRectDip);

        ShowActivated = !dropWakeMode;
        Win32Backdrop.SetNoActivate(this, noActivate: dropWakeMode);

        if (!IsVisible)
        {
            _currentSlideOffsetDip = SlideOffsetDip;
            ContentRoot.Opacity = 0.25;
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
            Show();
        }
        else
        {
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
        }

        if (_cachedHwnd == IntPtr.Zero)
        {
            _cachedHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        }

        if (!dropWakeMode)
        {
            Activate();
            _hoverLeaveTimer.Start();
        }
        else
        {
            _hoverLeaveTimer.Stop();
        }

        double scale = layout.Scale;
        _animator.AnimateTo(
            SlideChannelKey,
            _currentSlideOffsetDip,
            0.0,
            x =>
            {
                _currentSlideOffsetDip = x;
                if (IsVisible)
                {
                    if (_cachedHwnd != IntPtr.Zero)
                    {
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _targetBaseLeftPx + (int)Math.Round(x * scale), _targetBaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _targetRectDip with { Left = _targetRectDip.Left + x });
                    }

                    double progress = 1.0 - Math.Clamp(Math.Abs(x) / SlideOffsetDip, 0.0, 1.0);
                    ContentRoot.Opacity = 0.25 + 0.75 * progress;
                }
            },
            SpringPresets.SnappyOpen,
            onSettled: () => ContentRoot.Opacity = 1.0);
    }

    public void ScheduleDropWakeClose(int delayMs = 150)
    {
        if (!_isDropWake || !IsVisible || _isClosingHide || _isDragInsideMenu)
        {
            return;
        }

        _dropGraceTimer.Stop();
        _dropGraceTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _dropGraceTimer.Start();
    }

    public void CloseImmediately()
    {
        _dropGraceTimer.Stop();
        _hoverLeaveTimer.Stop();
        _outsideSinceTimestamp = 0;
        _animator.Cancel(SlideChannelKey);
        _isClosingHide = false;
        _isDropWake = false;
        _isDragInsideMenu = false;
        DropBanner.Visibility = Visibility.Collapsed;
        if (IsVisible)
        {
            Hide();
        }
    }

    public void CloseSmoothly()
    {
        _dropGraceTimer.Stop();
        _hoverLeaveTimer.Stop();
        _outsideSinceTimestamp = 0;
        if (!IsVisible || _isClosingHide)
        {
            return;
        }

        _isClosingHide = true;
        _isDropWake = false;
        _isDragInsideMenu = false;

        double scale = _activeLayout?.Scale ?? 1.0;
        _animator.AnimateTo(
            SlideChannelKey,
            _currentSlideOffsetDip,
            SlideOffsetDip,
            x =>
            {
                _currentSlideOffsetDip = x;
                if (IsVisible)
                {
                    if (_cachedHwnd != IntPtr.Zero)
                    {
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _targetBaseLeftPx + (int)Math.Round(x * scale), _targetBaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _targetRectDip with { Left = _targetRectDip.Left + x });
                    }

                    double progress = 1.0 - Math.Clamp(Math.Abs(x) / SlideOffsetDip, 0.0, 1.0);
                    ContentRoot.Opacity = Math.Clamp(progress, 0.0, 1.0);
                }
            },
            SpringPresets.CrispClose,
            onSettled: () =>
            {
                if (_isClosingHide)
                {
                    Hide();
                    ContentRoot.Opacity = 1.0;
                    _isClosingHide = false;
                    DropBanner.Visibility = Visibility.Collapsed;
                }
            });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _cachedHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Win32Backdrop.ApplyAcrylic(this, darkTheme: true);
        Win32Backdrop.SetNoActivate(this, noActivate: _isDropWake);
        if (_activeLayout is not null)
        {
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                _activeLayout,
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            CloseImmediately();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_isDropWake)
        {
            CloseSmoothly();
        }
    }

    private void OnHoverLeaveTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _isClosingHide || _isDropWake || _activeLayout is null)
        {
            _hoverLeaveTimer.Stop();
            _outsideSinceTimestamp = 0;
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        if (IsCursorInsideSafeHoverZone(pt, _activeLayout, _targetRectDip, _handleRectDip))
        {
            _outsideSinceTimestamp = 0;
            return;
        }

        if (_outsideSinceTimestamp == 0)
        {
            _outsideSinceTimestamp = Stopwatch.GetTimestamp();
            return;
        }

        if (Stopwatch.GetElapsedTime(_outsideSinceTimestamp).TotalMilliseconds >= 220.0)
        {
            _hoverLeaveTimer.Stop();
            CloseSmoothly();
        }
    }

    private static bool IsCursorInsideSafeHoverZone(
        NativeMethods.POINT pt,
        MonitorLayoutHelper.ResolvedMonitorLayout layout,
        DockRect menuRectDip,
        DockRect handleRectDip)
    {
        double scale = layout.Scale;
        var wa = layout.Screen.WorkingArea;
        var waDip = layout.WorkAreaDip;
        const int padPx = 12;

        int menuLeftPx = wa.Left + (int)Math.Round((menuRectDip.Left - waDip.Left) * scale) - padPx;
        int menuTopPx = wa.Top + (int)Math.Round((menuRectDip.Top - waDip.Top) * scale) - padPx;
        int menuRightPx = wa.Right + 4; // Bridge gap between QuickMenuWindow and right screen edge
        int menuBottomPx = wa.Top + (int)Math.Round((menuRectDip.Top + menuRectDip.Height - waDip.Top) * scale) + padPx;

        if (pt.X >= menuLeftPx && pt.X <= menuRightPx && pt.Y >= menuTopPx && pt.Y <= menuBottomPx)
        {
            return true;
        }

        int handleLeftPx = wa.Left + (int)Math.Round((handleRectDip.Left - waDip.Left) * scale) - padPx;
        int handleTopPx = wa.Top + (int)Math.Round((handleRectDip.Top - waDip.Top) * scale) - padPx;
        int handleRightPx = wa.Left + (int)Math.Round((handleRectDip.Left + handleRectDip.Width - waDip.Left) * scale) + padPx;
        int handleBottomPx = wa.Top + (int)Math.Round((handleRectDip.Top + handleRectDip.Height - waDip.Top) * scale) + padPx;

        return pt.X >= handleLeftPx && pt.X <= handleRightPx && pt.Y >= handleTopPx && pt.Y <= handleBottomPx;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSmoothly();
        }
    }

    private void OnMenuDragEnter(object sender, DragEventArgs e)
    {
        _isDragInsideMenu = true;
        _dropGraceTimer.Stop();
        e.Effects = OleDragDropHelper.CanAcceptDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnMenuDragOver(object sender, DragEventArgs e)
    {
        _isDragInsideMenu = true;
        _dropGraceTimer.Stop();
        e.Effects = OleDragDropHelper.CanAcceptDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnMenuDragLeave(object sender, DragEventArgs e)
    {
        _isDragInsideMenu = false;
        if (_isDropWake)
        {
            ScheduleDropWakeClose(150);
        }
    }

    private void OnDropGraceTimerTick(object? sender, EventArgs e)
    {
        _dropGraceTimer.Stop();
        if (_isDropWake && !_isDragInsideMenu)
        {
            CloseSmoothly();
        }
    }

    private void OnMenuDrop(object sender, DragEventArgs e)
    {
        _isDragInsideMenu = false;
        _dropGraceTimer.Stop();
        if (OleDragDropHelper.CanAcceptDrop(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            ExternalDataDropped?.Invoke(this, e.Data);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
        CloseSmoothly();
    }

    private void DispatchAction(QuickMenuAction action)
    {
        if (action is QuickMenuAction.AiScreenshot or QuickMenuAction.SummarizePage)
        {
            CloseImmediately();
        }
        else
        {
            CloseSmoothly();
        }

        ActionSelected?.Invoke(this, action);
    }

    private void OnAiScreenshotClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.AiScreenshot);

    private void OnSummarizePageClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.SummarizePage);

    private void OnRecognizeBgmClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.RecognizeBgm);

    private void OnSmartShelfClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.SmartShelf);

    private void OnClipboardClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.Clipboard);

    private void OnSettingsClick(object sender, RoutedEventArgs e) =>
        DispatchAction(QuickMenuAction.Settings);
}
