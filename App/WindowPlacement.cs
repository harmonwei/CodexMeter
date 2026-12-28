using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;

namespace CodexMeter;

internal sealed class WindowPlacement
{
    private readonly Window _window;
    private readonly Preferences _prefs;
    private readonly IntPtr _hwnd;
    private bool _dragging;

    public WindowPlacement(Window window, Preferences prefs)
    {
        _window = window;
        _prefs = prefs;
        _hwnd = new WindowInteropHelper(window).Handle;
        _window.SizeChanged += (_, _) => Restore();
        _window.DpiChanged += (_, _) => QueueRestore();
        SystemEvents.DisplaySettingsChanged += OnDisplayChange;
        _window.Closed += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplayChange;
    }

    private void OnDisplayChange(object? sender, EventArgs e) => QueueRestore();
    private void QueueRestore() => _window.Dispatcher.InvokeAsync(Restore, DispatcherPriority.Loaded);

    public void Drag()
    {
        _dragging = true;
        try { _window.DragMove(); }
        finally { _dragging = false; }
        if (!GetWindowRect(_hwnd, out var rect)) return;
        var screen = Screen.FromHandle(_hwnd);
        _prefs.Display = screen.DeviceName;
        _prefs.OffsetX = rect.Left - screen.WorkingArea.Left;
        _prefs.OffsetY = rect.Top - screen.WorkingArea.Top;
        Restore();
    }

    public void Restore()
    {
        if (_dragging || !_window.IsVisible) return;
        var saved = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _prefs.Display);
        var area = (saved ?? Screen.PrimaryScreen ?? Screen.FromHandle(_hwnd)).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(_window);
        _window.MaxHeight = area.Height / dpi.DpiScaleY;
        if (!GetWindowRect(_hwnd, out var rect)) return;
        int maxLeft = Math.Max(0, area.Width - (rect.Right - rect.Left));
        int maxTop = Math.Max(0, area.Height - (rect.Bottom - rect.Top));
        // Clamp temporarily on expansion or monitor disconnect. Keep the compact anchor for restore.
        int x = area.Left + Math.Clamp(saved == null ? maxLeft - 16 : _prefs.OffsetX, 0, maxLeft);
        int y = area.Top + Math.Clamp(saved == null ? 32 : _prefs.OffsetY, 0, maxTop);
        if (rect.Left != x || rect.Top != y)
            SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectPixels { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectPixels rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
