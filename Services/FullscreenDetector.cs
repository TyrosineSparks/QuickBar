using System.IO;
using System.Runtime.InteropServices;
using QuickBar.Models;
using QuickBar.Native;

namespace QuickBar.Services;

internal readonly record struct FullscreenWindowSnapshot(
    string ProcessName,
    string ClassName,
    long WindowStyle,
    RectInt WindowBounds,
    RectInt MonitorBounds,
    RectInt WorkBounds,
    NativeMethods.QUERY_USER_NOTIFICATION_STATE NotificationState,
    bool DisableInFullscreen,
    IReadOnlyCollection<string> ProcessBlacklist);

internal static class FullscreenDetector
{
    private const int MonitorCoverTolerancePx = 2;
    private const int AutoHideWorkTolerancePx = 4;

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd"
    };

    public static bool IsBlocked(AppSettings settings, out string reason)
    {
        IntPtr fgHwnd = NativeMethods.GetForegroundWindow();
        if (fgHwnd == IntPtr.Zero)
        {
            reason = string.Empty;
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(fgHwnd, out uint pid);
        string exePath = NativeMethods.GetProcessExePath(pid);
        string processName = string.IsNullOrEmpty(exePath)
            ? string.Empty
            : AppSettings.NormalizeProcessName(Path.GetFileName(exePath));

        string className = NativeMethods.GetWindowClassName(fgHwnd);
        long style = NativeMethods.GetWindowLongPtr(fgHwnd, NativeMethods.GWL_STYLE).ToInt64();
        RectInt windowBounds = GetVisibleWindowBounds(fgHwnd);

        IntPtr hMonitor = NativeMethods.MonitorFromWindow(fgHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        RectInt monitorBounds = RectInt.Empty;
        RectInt workBounds = RectInt.Empty;
        if (hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(hMonitor, ref mi))
        {
            monitorBounds = new RectInt(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
            workBounds = new RectInt(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        }

        NativeMethods.QUERY_USER_NOTIFICATION_STATE quns = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS;
        if (NativeMethods.SHQueryUserNotificationState(out NativeMethods.QUERY_USER_NOTIFICATION_STATE queried) == 0)
        {
            quns = queried;
        }

        var snapshot = new FullscreenWindowSnapshot(
            ProcessName: processName,
            ClassName: className,
            WindowStyle: style,
            WindowBounds: windowBounds,
            MonitorBounds: monitorBounds,
            WorkBounds: workBounds,
            NotificationState: quns,
            DisableInFullscreen: settings.DisableInFullscreen,
            ProcessBlacklist: settings.ProcessBlacklist);

        return EvaluateWindowFullscreen(snapshot, out reason);
    }

    public static bool IsWindowFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        string className = NativeMethods.GetWindowClassName(hwnd);
        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        RectInt windowBounds = GetVisibleWindowBounds(hwnd);

        IntPtr hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        RectInt monitorBounds = RectInt.Empty;
        RectInt workBounds = RectInt.Empty;
        if (hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(hMonitor, ref mi))
        {
            monitorBounds = new RectInt(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
            workBounds = new RectInt(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        }

        var snapshot = new FullscreenWindowSnapshot(
            ProcessName: string.Empty,
            ClassName: className,
            WindowStyle: style,
            WindowBounds: windowBounds,
            MonitorBounds: monitorBounds,
            WorkBounds: workBounds,
            NotificationState: NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS,
            DisableInFullscreen: true,
            ProcessBlacklist: Array.Empty<string>());

        return EvaluateWindowFullscreen(snapshot, out _);
    }

    public static bool EvaluateWindowFullscreen(FullscreenWindowSnapshot snapshot, out string reason)
    {
        if (!string.IsNullOrEmpty(snapshot.ProcessName))
        {
            foreach (string blocked in snapshot.ProcessBlacklist)
            {
                if (string.Equals(
                        AppSettings.NormalizeProcessName(blocked),
                        AppSettings.NormalizeProcessName(snapshot.ProcessName),
                        StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"blacklisted:{snapshot.ProcessName}";
                    return true;
                }
            }
        }

        if (!snapshot.DisableInFullscreen)
        {
            reason = string.Empty;
            return false;
        }

        if (ShellClasses.Contains(snapshot.ClassName))
        {
            reason = string.Empty;
            return false;
        }

        if (snapshot.NotificationState is NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
            or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
        {
            reason = $"quns:{snapshot.NotificationState}";
            return true;
        }

        if (snapshot.WindowBounds.IsEmpty || snapshot.MonitorBounds.IsEmpty)
        {
            reason = string.Empty;
            return false;
        }

        bool coversMonitor =
            snapshot.WindowBounds.Left <= snapshot.MonitorBounds.Left + MonitorCoverTolerancePx &&
            snapshot.WindowBounds.Top <= snapshot.MonitorBounds.Top + MonitorCoverTolerancePx &&
            snapshot.WindowBounds.Right >= snapshot.MonitorBounds.Right - MonitorCoverTolerancePx &&
            snapshot.WindowBounds.Bottom >= snapshot.MonitorBounds.Bottom - MonitorCoverTolerancePx;

        if (!coversMonitor)
        {
            reason = string.Empty;
            return false;
        }

        // Distinguish a normal maximized window with auto-hide taskbar from true borderless fullscreen.
        bool workEqualsMonitor =
            !snapshot.WorkBounds.IsEmpty &&
            Math.Abs(snapshot.WorkBounds.Left - snapshot.MonitorBounds.Left) <= AutoHideWorkTolerancePx &&
            Math.Abs(snapshot.WorkBounds.Top - snapshot.MonitorBounds.Top) <= AutoHideWorkTolerancePx &&
            Math.Abs(snapshot.WorkBounds.Right - snapshot.MonitorBounds.Right) <= AutoHideWorkTolerancePx &&
            Math.Abs(snapshot.WorkBounds.Bottom - snapshot.MonitorBounds.Bottom) <= AutoHideWorkTolerancePx;

        bool isStandardMaximized =
            (snapshot.WindowStyle & NativeMethods.WS_MAXIMIZE) != 0 &&
            (snapshot.WindowStyle & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION &&
            (snapshot.WindowStyle & NativeMethods.WS_THICKFRAME) == NativeMethods.WS_THICKFRAME;

        if (workEqualsMonitor && isStandardMaximized)
        {
            reason = string.Empty;
            return false;
        }

        reason = "borderless-fullscreen";
        return true;
    }

    private static RectInt GetVisibleWindowBounds(IntPtr hwnd)
    {
        if (NativeMethods.DwmGetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT dwmRect,
                Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            return new RectInt(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
        }

        if (NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
        {
            return new RectInt(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        return RectInt.Empty;
    }
}
