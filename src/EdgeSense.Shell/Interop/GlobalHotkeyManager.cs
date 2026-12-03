using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace EdgeSense.Shell.Interop;

/// <summary>
/// Registers and dispatches global Win32 hotkeys with <c>MOD_NOREPEAT</c>,
/// gracefully reporting occupied shortcut conflicts instead of crashing.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int ScreenshotHotkeyId = 0x5101;
    private const int DrawerHotkeyId = 0x5102;

    private readonly List<int> _registeredIds = new();
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _disposed;

    public event EventHandler? ScreenshotHotkeyPressed;
    public event EventHandler? DrawerHotkeyPressed;

    public IReadOnlyList<string> RegisterHotkeys(IntPtr hwnd, string screenshotHotkey, string drawerHotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("Window handle cannot be zero.", nameof(hwnd));
        }

        UnregisterAll();
        AttachHook(hwnd);

        var conflicts = new List<string>();
        TryRegisterSingle(
            ScreenshotHotkeyId,
            "AI 多截图",
            screenshotHotkey,
            conflicts);
        TryRegisterSingle(
            DrawerHotkeyId,
            "侧边抽屉",
            drawerHotkey,
            conflicts);

        return conflicts;
    }

    public void UnregisterAll()
    {
        if (_hwnd != IntPtr.Zero)
        {
            foreach (var id in _registeredIds)
            {
                _ = NativeMethods.UnregisterHotKey(_hwnd, id);
            }
        }

        _registeredIds.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterAll();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        _hwnd = IntPtr.Zero;
    }

    private void AttachHook(IntPtr hwnd)
    {
        if (_hwnd == hwnd && _hwndSource is not null)
        {
            return;
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        _hwnd = hwnd;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private void TryRegisterSingle(
        int id,
        string label,
        string hotkeyExpression,
        List<string> conflicts)
    {
        if (!TryParseHotkey(hotkeyExpression, out uint modifiers, out uint vk))
        {
            conflicts.Add($"{label}快捷键格式无效: '{hotkeyExpression}'");
            return;
        }

        if (NativeMethods.RegisterHotKey(_hwnd, id, modifiers | NativeMethods.MOD_NOREPEAT, vk))
        {
            _registeredIds.Add(id);
            return;
        }

        int error = Marshal.GetLastWin32Error();
        conflicts.Add($"{label}快捷键 '{hotkeyExpression}' 已被其他程序占用 (Win32 {error})");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == ScreenshotHotkeyId)
            {
                handled = true;
                ScreenshotHotkeyPressed?.Invoke(this, EventArgs.Empty);
            }
            else if (id == DrawerHotkeyId)
            {
                handled = true;
                DrawerHotkeyPressed?.Invoke(this, EventArgs.Empty);
            }
        }

        return IntPtr.Zero;
    }

    public static bool TryParseHotkey(string expression, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        var parts = expression.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        Key? parsedKey = null;
        foreach (var rawPart in parts)
        {
            var token = rawPart.Trim();
            if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("LWin", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("RWin", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_WIN;
                continue;
            }

            if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_ALT;
                continue;
            }

            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_CONTROL;
                continue;
            }

            if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_SHIFT;
                continue;
            }

            if (parsedKey is not null || !TryParseKeyToken(token, out var key))
            {
                return false;
            }

            parsedKey = key;
        }

        if (modifiers == 0 || parsedKey is null)
        {
            return false;
        }

        int vk = KeyInterop.VirtualKeyFromKey(parsedKey.Value);
        if (vk <= 0)
        {
            return false;
        }

        virtualKey = (uint)vk;
        return true;
    }

    private static bool TryParseKeyToken(string token, out Key key)
    {
        if (token.Length == 1 && char.IsDigit(token[0]))
        {
            return Enum.TryParse("D" + token, ignoreCase: true, out key);
        }

        if (token.Equals("Esc", StringComparison.OrdinalIgnoreCase))
        {
            key = Key.Escape;
            return true;
        }

        if (token.Equals("Del", StringComparison.OrdinalIgnoreCase))
        {
            key = Key.Delete;
            return true;
        }

        if (token.Equals("Enter", StringComparison.OrdinalIgnoreCase))
        {
            key = Key.Return;
            return true;
        }

        return Enum.TryParse(token, ignoreCase: true, out key) && key != Key.None;
    }
}
