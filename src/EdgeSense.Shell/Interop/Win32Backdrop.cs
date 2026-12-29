using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace EdgeSense.Shell.Interop;

/// <summary>
/// Configures Windows 11 native DWM Acrylic backdrop and non-activating edge handle styles
/// following the verified Task 2 spike rules.
/// </summary>
public static class Win32Backdrop
{
    /// <summary>
    /// Prepares a frameless WPF window for native Windows 11 DWM Acrylic before showing.
    /// Must be paired with <see cref="ApplyAcrylic(Window, bool)"/> once the HWND exists.
    /// </summary>
    public static void ConfigureAcrylicWindowChrome(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.AllowsTransparency = false;
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;
        window.Background = Brushes.Transparent;

        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            GlassFrameThickness = new Thickness(-1),
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
            CornerRadius = new CornerRadius(0)
        });
    }

    /// <summary>
    /// Applies Windows 11 DWM Acrylic (<c>DWMWA_SYSTEMBACKDROP_TYPE = 3</c>) with rounded corners,
    /// falling back to <c>SetWindowCompositionAttribute</c> if DWM backdrop attributes are unsupported.
    /// </summary>
    public static bool ApplyAcrylic(Window window, bool darkTheme = true)
    {
        ArgumentNullException.ThrowIfNull(window);

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } compositionTarget)
        {
            compositionTarget.BackgroundColor = Colors.Transparent;
        }

        var margins = new NativeMethods.MARGINS
        {
            cxLeftWidth = -1,
            cxRightWidth = -1,
            cyTopHeight = -1,
            cyBottomHeight = -1
        };
        _ = NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);

        int darkMode = darkTheme ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
            ref darkMode,
            sizeof(int));

        int cornerPref = NativeMethods.DWMWCP_ROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref cornerPref,
            sizeof(int));

        int backdropType = NativeMethods.DWMSBT_TRANSIENTWINDOW;
        int backdropHr = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE,
            ref backdropType,
            sizeof(int));

        DisableDwmTransitions(window);

        if (backdropHr == 0)
        {
            return true;
        }

        return ApplyCompositionAcrylicFallback(hwnd, darkTheme);
    }

    /// <summary>
    /// Disables Windows default DWM show/hide animations so custom spring transitions never double-animate.
    /// </summary>
    public static void DisableDwmTransitions(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int disable = 1;
        _ = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
            ref disable,
            sizeof(int));
    }

    /// <summary>
    /// Marks a window with <c>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW</c> so it never steals foreground focus.
    /// </summary>
    public static void ApplyNoActivateStyle(Window window) => SetNoActivate(window, noActivate: true);

    /// <summary>
    /// Toggles <c>WS_EX_NOACTIVATE</c> (preserving <c>WS_EX_TOOLWINDOW</c>) on a window's HWND.
    /// </summary>
    public static void SetNoActivate(Window window, bool noActivate)
    {
        ArgumentNullException.ThrowIfNull(window);

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        if (noActivate)
        {
            exStyle |= NativeMethods.WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle &= ~NativeMethods.WS_EX_NOACTIVATE;
        }

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE |
            NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_FRAMECHANGED);
    }

    private static bool ApplyCompositionAcrylicFallback(IntPtr hwnd, bool darkTheme)
    {
        var policy = new NativeMethods.ACCENT_POLICY
        {
            AccentState = NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            // ABGR format: translucent dark or light tint
            GradientColor = darkTheme ? 0xCC1E222Au : 0xCCF5F7FAu
        };

        int size = Marshal.SizeOf<NativeMethods.ACCENT_POLICY>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, fDeleteOld: false);
            var data = new NativeMethods.WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = NativeMethods.WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size
            };
            return NativeMethods.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
