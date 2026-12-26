using System.Windows;
using System.Windows.Interop;
using QuickBar.Models;
using QuickBar.Native;

namespace QuickBar.UI;

public partial class HighlightOverlayWindow : Window
{
    private IntPtr _hwnd;

    public HighlightOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TRANSPARENT
                 | NativeMethods.WS_EX_NOACTIVATE
                 | NativeMethods.WS_EX_TOOLWINDOW
                 | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            handled = true;
            return NativeMethods.HTTRANSPARENT;
        }

        return IntPtr.Zero;
    }

    public void ShowAtPhysicalRect(RectInt rectPx)
    {
        if (rectPx.IsEmpty)
        {
            HideOverlay();
            return;
        }

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
        }

        var centerPt = new NativeMethods.POINT { X = rectPx.CenterX, Y = rectPx.CenterY };
        IntPtr hMonitor = NativeMethods.MonitorFromPoint(centerPt, NativeMethods.MONITOR_DEFAULTTONEAREST);
        double scale = NativeMethods.GetMonitorDpiScale(hMonitor);
        int padPx = Math.Max(2, (int)Math.Round(3 * scale));

        int x = rectPx.Left - padPx;
        int y = rectPx.Top - padPx;
        int w = rectPx.Width + (padPx * 2);
        int h = rectPx.Height + (padPx * 2);

        Width = w / scale;
        Height = h / scale;

        if (!IsVisible)
        {
            Show();
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            x,
            y,
            w,
            h,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    public void HideOverlay()
    {
        if (IsVisible)
        {
            Hide();
        }
    }
}
