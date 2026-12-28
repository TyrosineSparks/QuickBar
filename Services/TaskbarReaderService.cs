using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickBar.Models;
using QuickBar.Native;

namespace QuickBar.Services;

internal sealed class TaskbarSnapshot
{
    public List<TaskbarItem> Items { get; init; } = new();
    public IntPtr ForegroundRootHwnd { get; init; }
    public IntPtr CursorMonitorHandle { get; init; }
    public bool HasAnyValidTaskbarRects => Items.Any(i => !i.TaskbarRectPx.IsEmpty);
}

internal sealed class TaskbarReaderService
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "Windows.UI.Core.CoreWindow",
        "ApplicationFrameInputSinkWindow",
        "EdgeUiInputTopWndClass",
        "EdgeUiInputWndClass"
    };

    private const int MaxIconCacheEntries = 64;
    private const int MaxFileDescCacheEntries = 128;

    private readonly VirtualDesktopInterop _virtualDesktop = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly ConcurrentDictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fileDescCache = new(StringComparer.OrdinalIgnoreCase);

    public TaskbarSnapshot CaptureSnapshot(AppSettings settings)
    {
        NativeMethods.GetCursorPos(out NativeMethods.POINT cursorPt);
        IntPtr cursorMonitor = NativeMethods.MonitorFromPoint(cursorPt, NativeMethods.MONITOR_DEFAULTTONEAREST);

        IntPtr fg = NativeMethods.GetForegroundWindow();
        IntPtr fgRoot = fg != IntPtr.Zero
            ? NativeMethods.GetAncestor(fg, NativeMethods.GA_ROOTOWNER)
            : IntPtr.Zero;
        if (fgRoot == IntPtr.Zero)
        {
            fgRoot = fg;
        }

        List<WindowEntry> windows = EnumerateTaskbarWindows(settings, cursorMonitor, fgRoot);
        List<TaskbarButtonInfo> buttons = ReadTaskbarButtons(settings, cursorMonitor);
        List<TaskbarItem> items = TaskbarMatcher.BuildTaskbarItems(buttons, windows, settings, cursorMonitor);

        int unmatched = items.Count(i => !i.IsPinnedOnly && i.TaskbarRectPx.IsEmpty);
        DiagLog.Info($"Snapshot: buttons={buttons.Count}, windows={windows.Count}, items={items.Count}, unmatched={unmatched}, fgRoot=0x{fgRoot.ToInt64():X}");
        if (unmatched > 0)
        {
            foreach (TaskbarItem item in items.Where(i => !i.IsPinnedOnly && i.TaskbarRectPx.IsEmpty))
            {
                WindowEntry w = item.Windows[0];
                DiagLog.Info($"  [UNMATCHED] proc={w.ProcessName} appId={w.AppId} desc={w.FileDescription} title={w.Title}");
            }
        }

        foreach (TaskbarItem item in items.Where(i => i.Windows.Count > 1))
        {
            var procs = item.Windows
                .Select(w => w.ProcessName)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (procs.Count > 1)
            {
                DiagLog.Info($"  [MULTI-PROC] item={item.DisplayName} procs={string.Join(",", procs)}");
            }
        }

        return new TaskbarSnapshot
        {
            Items = items,
            ForegroundRootHwnd = fgRoot,
            CursorMonitorHandle = cursorMonitor
        };
    }

    public List<string> GetRunningWindowProcessNames()
    {
        var tempSettings = new AppSettings
        {
            CurrentVirtualDesktopOnly = false,
            MonitorScope = MultiMonitorScope.AllMonitors
        };

        return EnumerateTaskbarWindows(tempSettings, IntPtr.Zero, IntPtr.Zero)
            .Select(w => AppSettings.NormalizeProcessName(w.ProcessName))
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<WindowEntry> EnumerateTaskbarWindows(
        AppSettings settings,
        IntPtr cursorMonitor,
        IntPtr fgRoot)
    {
        var result = new List<WindowEntry>();
        int zOrder = 0;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            zOrder++;
            if (!IsEligibleTaskbarWindow(hwnd, settings, out string className, out uint pid))
            {
                return true;
            }

            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (settings.MonitorScope == MultiMonitorScope.CurrentCursorMonitor &&
                cursorMonitor != IntPtr.Zero &&
                monitor != cursorMonitor)
            {
                return true;
            }

            if (settings.CurrentVirtualDesktopOnly && !_virtualDesktop.IsWindowOnCurrentVirtualDesktop(hwnd))
            {
                return true;
            }

            string title = NativeMethods.GetWindowTitleText(hwnd);
            bool isMinimized = NativeMethods.IsIconic(hwnd);

            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            if (!isMinimized && NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
            {
                if (rect.Width <= 1 || rect.Height <= 1)
                {
                    return true;
                }
            }

            string exePath = NativeMethods.GetProcessExePath(pid);
            string procName = !string.IsNullOrEmpty(exePath)
                ? Path.GetFileNameWithoutExtension(exePath)
                : SafeGetProcessName(pid);
            string fileDesc = GetFileDescription(exePath);

            string appId = NativeMethods.GetWindowAppUserModelId(hwnd, pid);
            if (string.IsNullOrWhiteSpace(appId))
            {
                appId = !string.IsNullOrEmpty(exePath) ? exePath : procName;
            }

            // Skip Windows 11/10 empty host ApplicationFrameWindow without title/content
            if (string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            result.Add(new WindowEntry
            {
                Hwnd = hwnd,
                Title = title,
                ProcessName = procName,
                ProcessId = pid,
                AppId = appId,
                ExePath = exePath,
                FileDescription = fileDesc,
                MonitorHandle = monitor,
                IsMinimized = isMinimized,
                IsForeground = hwnd == fgRoot,
                Icon = null,
                ZOrder = zOrder
            });

            return true;
        }, IntPtr.Zero);

        return result;
    }

    private bool IsEligibleTaskbarWindow(
        IntPtr hwnd,
        AppSettings settings,
        out string className,
        out uint pid)
    {
        className = string.Empty;
        pid = 0;

        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
        if (pid == 0 || pid == _ownPid)
        {
            return false;
        }

        // Check DWM cloaked (skips suspended UWP, other virtual desktop shells, hidden system frames).
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
            cloaked != 0)
        {
            return false;
        }

        className = NativeMethods.GetWindowClassName(hwnd);
        if (string.IsNullOrEmpty(className) || ExcludedClasses.Contains(className))
        {
            return false;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        bool isAppWindow = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
        bool isToolWindow = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
        bool isNoActivate = (exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0;

        if ((isToolWindow || isNoActivate) && !isAppWindow)
        {
            return false;
        }

        // Skip fully transparent layered shadow/helper windows.
        if ((exStyle & NativeMethods.WS_EX_LAYERED) != 0 &&
            NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint lwaFlags) &&
            (lwaFlags & NativeMethods.LWA_ALPHA) != 0 &&
            alpha == 0)
        {
            return false;
        }

        IntPtr owner = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
        if (owner != IntPtr.Zero && !isAppWindow)
        {
            // Some desktop frameworks (e.g., Delphi/Qt/DOpus) give main windows a hidden zero-size owner window.
            bool ownerVisible = NativeMethods.IsWindowVisible(owner);
            bool ownerHasArea = NativeMethods.GetWindowRect(owner, out NativeMethods.RECT ownerRect) &&
                                (ownerRect.Width > 1 && ownerRect.Height > 1);
            if (ownerVisible || ownerHasArea)
            {
                return false;
            }
        }

        return true;
    }

    private static List<TaskbarButtonInfo> ReadTaskbarButtons(AppSettings settings, IntPtr cursorMonitor)
    {
        var result = new List<TaskbarButtonInfo>();
        var trayWindows = new List<IntPtr>();

        IntPtr primary = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero)
        {
            trayWindows.Add(primary);
        }

        IntPtr secondary = IntPtr.Zero;
        while ((secondary = NativeMethods.FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            trayWindows.Add(secondary);
        }

        ReadAllTrays(trayWindows, settings, cursorMonitor, result);

        // UIA can transiently return 0 buttons immediately after display wake or Explorer hiccup.
        if (result.Count == 0 && trayWindows.Count > 0)
        {
            System.Threading.Thread.Sleep(25);
            ReadAllTrays(trayWindows, settings, cursorMonitor, result);
        }

        return result;
    }

    private static void ReadAllTrays(
        List<IntPtr> trayWindows,
        AppSettings settings,
        IntPtr cursorMonitor,
        List<TaskbarButtonInfo> result)
    {
        foreach (IntPtr trayHwnd in trayWindows)
        {
            IntPtr trayMonitor = NativeMethods.MonitorFromWindow(trayHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (settings.MonitorScope == MultiMonitorScope.CurrentCursorMonitor &&
                cursorMonitor != IntPtr.Zero &&
                trayMonitor != cursorMonitor)
            {
                continue;
            }

            try
            {
                AutomationElement? trayElement = AutomationElement.FromHandle(trayHwnd);
                if (trayElement is null)
                {
                    continue;
                }

                ReadButtonsFromTrayElement(trayElement, trayMonitor, result);
            }
            catch (Exception ex)
            {
                DiagLog.Info($"UIA ReadTaskbarButtons warning: {ex.Message}");
            }
        }
    }

    private static void ReadButtonsFromTrayElement(
        AutomationElement trayElement,
        IntPtr trayMonitor,
        List<TaskbarButtonInfo> output)
    {
        var cacheRequest = new CacheRequest
        {
            TreeScope = TreeScope.Element
        };
        cacheRequest.Add(AutomationElement.AutomationIdProperty);
        cacheRequest.Add(AutomationElement.NameProperty);
        cacheRequest.Add(AutomationElement.BoundingRectangleProperty);
        cacheRequest.Add(AutomationElement.ClassNameProperty);

        using (cacheRequest.Activate())
        {
            var win11Condition = new OrCondition(
                new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListLabeledButtonPanel"));

            AutomationElementCollection buttons = trayElement.FindAll(TreeScope.Descendants, win11Condition);
            if (buttons.Count == 0)
            {
                // Fallback for classic / Windows 10 taskbar
                AutomationElement? taskList = trayElement.FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "MSTaskListWClass"));
                if (taskList is not null)
                {
                    var classicCondition = new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));
                    buttons = taskList.FindAll(TreeScope.Children, classicCondition);
                }
            }

            int order = 0;
            foreach (AutomationElement el in buttons)
            {
                try
                {
                    string aid = el.Cached.AutomationId ?? string.Empty;
                    string className = el.Cached.ClassName ?? string.Empty;
                    string name = el.Cached.Name ?? string.Empty;
                    Rect bounds = el.Cached.BoundingRectangle;

                    bool isWin11TaskButton =
                        className.Equals("Taskbar.TaskListButtonAutomationPeer", StringComparison.OrdinalIgnoreCase) ||
                        className.Equals("Taskbar.TaskListLabeledButtonPanel", StringComparison.OrdinalIgnoreCase);

                    // Skip non-app taskbar buttons (Start, Search, Task View, Widgets, Copilot) on Win11
                    if (isWin11TaskButton && !aid.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rawAppId = aid;
                    string normalizedAppId = rawAppId.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase)
                        ? rawAppId["Appid:".Length..].Trim()
                        : rawAppId.Trim();

                    normalizedAppId = NativeMethods.ExpandKnownFolderGuidPath(normalizedAppId);

                    RectInt rectPx = RectInt.Empty;
                    if (!bounds.IsEmpty &&
                        double.IsFinite(bounds.Left) &&
                        double.IsFinite(bounds.Top) &&
                        bounds.Width > 1 &&
                        bounds.Height > 1)
                    {
                        rectPx = RectInt.FromXYWH(
                            (int)Math.Round(bounds.Left),
                            (int)Math.Round(bounds.Top),
                            (int)Math.Round(bounds.Width),
                            (int)Math.Round(bounds.Height));
                    }

                    output.Add(new TaskbarButtonInfo(
                        RawAppId: rawAppId,
                        NormalizedAppId: normalizedAppId,
                        Name: name,
                        RectPx: rectPx,
                        MonitorHandle: trayMonitor,
                        OrderIndex: order++,
                        Element: el));
                }
                catch
                {
                    // Skip stale UIA elements.
                }
            }
        }
    }

    public ImageSource? ResolveWindowIcon(WindowEntry entry)
    {
        if (entry.Icon is not null)
        {
            return entry.Icon;
        }

        string cacheKey = !string.IsNullOrWhiteSpace(entry.AppId)
            ? entry.AppId
            : (!string.IsNullOrWhiteSpace(entry.ExePath) ? entry.ExePath : $"hwnd:{entry.Hwnd.ToInt64()}");

        if (_iconCache.TryGetValue(cacheKey, out ImageSource? cached))
        {
            entry.Icon = cached;
            return cached;
        }

        ImageSource? resolved = ExtractWindowIcon(entry.Hwnd, entry.ExePath);
        if (_iconCache.Count >= MaxIconCacheEntries)
        {
            _iconCache.Clear();
        }

        if (resolved is not null)
        {
            _iconCache[cacheKey] = resolved;
        }

        entry.Icon = resolved;
        return resolved;
    }

    private static ImageSource? ExtractWindowIcon(IntPtr hwnd, string exePath)
    {
        IntPtr hIcon = IntPtr.Zero;

        try
        {
            if (hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd))
            {
                if (NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_GETICON, NativeMethods.ICON_BIG, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 40, out hIcon) == IntPtr.Zero || hIcon == IntPtr.Zero)
                {
                    NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_GETICON, NativeMethods.ICON_SMALL2, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 40, out hIcon);
                }

                if (hIcon == IntPtr.Zero)
                {
                    NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_GETICON, NativeMethods.ICON_SMALL, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 40, out hIcon);
                }

                if (hIcon == IntPtr.Zero)
                {
                    hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCL_HICON);
                }

                if (hIcon == IntPtr.Zero)
                {
                    hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCL_HICONSM);
                }

                if (hIcon != IntPtr.Zero)
                {
                    BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                        hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    src.Freeze();
                    return src;
                }
            }
        }
        catch
        {
            // Fall through to shell file icon extraction.
        }

        if (!string.IsNullOrEmpty(exePath))
        {
            try
            {
                if (!File.Exists(exePath))
                {
                    return null;
                }

                IntPtr res = NativeMethods.SHGetFileInfoW(
                    exePath,
                    0,
                    out NativeMethods.SHFILEINFOW shfi,
                    (uint)Marshal.SizeOf<NativeMethods.SHFILEINFOW>(),
                    NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);

                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                            shfi.hIcon,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromWidthAndHeight(32, 32));
                        src.Freeze();
                        return src;
                    }
                    finally
                    {
                        NativeMethods.DestroyIcon(shfi.hIcon);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private string GetFileDescription(string exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return string.Empty;
        }

        if (_fileDescCache.TryGetValue(exePath, out string? cached))
        {
            return cached;
        }

        string desc = string.Empty;
        try
        {
            if (File.Exists(exePath))
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(exePath);
                desc = info.FileDescription?.Trim() ?? string.Empty;
            }
        }
        catch
        {
            desc = string.Empty;
        }

        if (_fileDescCache.Count >= MaxFileDescCacheEntries)
        {
            _fileDescCache.Clear();
        }

        _fileDescCache[exePath] = desc;
        return desc;
    }

    private static string SafeGetProcessName(uint pid)
    {
        try
        {
            using Process p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
