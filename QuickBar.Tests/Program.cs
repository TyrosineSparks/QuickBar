using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using QuickBar.Models;
using QuickBar.Native;
using QuickBar.Services;
using QuickBar.UI;

namespace QuickBar.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        Console.WriteLine("Running QuickBar tests...\n");

        Run("DWM_THUMBNAIL_PROPERTIES struct size is 45 bytes", TestDwmThumbnailPropertiesSize);
        Run("INPUT struct size matches native layout", TestInputStructSize);
        Run("Native tray and shell struct layouts and HICON creation", TestNativeTrayAndShellStructLayouts);
        Run("MouseHookService vertical auto-scroll passthrough decision", TestVerticalScrollPassthroughDecision);

        Run("NavigationEngine initializes to foreground window", TestNavInitializeForeground);
        Run("NavigationEngine falls back to index (0,0) when foreground not on taskbar", TestNavFallbackToFirst);
        Run("NavigationEngine 2D horizontal switching resets sub-index and clamps", TestNav2DHorizontalAndClamp);
        Run("NavigationEngine 2D vertical UP increments and DOWN decrements sub-index", TestNav2DVertical);
        Run("NavigationEngine 2D dominant-axis dampening prevents diagonal drift", TestNav2DAxisDampening);
        Run("NavigationEngine 2D wrap-around and mouse wheel switching", TestNav2DWrapAndWheel);
        Run("NavigationEngine 1D chain walks sub-windows forward and backward", TestNav1DChain);
        Run("NavigationEngine 1D chain wrap-around", TestNav1DWrapAround);
        Run("NavigationEngine Clear releases references and resets state", TestNavigationEngineClearReleasesState);

        Run("FullscreenDetector blocks blacklisted process case-insensitively", TestFullscreenBlacklist);
        Run("FullscreenDetector ignores desktop and shell classes", TestFullscreenShellExcluded);
        Run("FullscreenDetector blocks QUNS_RUNNING_D3D_FULL_SCREEN", TestFullscreenQunsD3D);
        Run("FullscreenDetector blocks borderless fullscreen covering rcMonitor", TestFullscreenBorderless);
        Run("FullscreenDetector allows normal maximized window within rcWork", TestFullscreenNormalMaximized);
        Run("FullscreenDetector allows maximized window on auto-hide taskbar", TestFullscreenMaximizedAutoHide);
        Run("FullscreenDetector blocks captionless fullscreen on auto-hide taskbar", TestFullscreenBorderlessAutoHide);
        Run("FullscreenDetector respects DisableInFullscreen=false", TestFullscreenDisabledSetting);

        Run("TaskbarMatcher preserves UIA order and matches AppId/Explorer/basename", TestMatcherOrderAndAliases);
        Run("TaskbarMatcher deduplicates multi-monitor windows", TestMatcherMultiMonitorDedup);
        Run("TaskbarMatcher respects IncludePinnedApps flag", TestMatcherPinnedApps);
        Run("TaskbarMatcher preserves unmatched live windows", TestMatcherUnmatchedWindows);
        Run("TaskbarMatcher matches Word, DOpus, and UU style names/AUMIDs", TestMatcherRealWorldApps);
        Run("TaskbarMatcher prevents short title substring stealing across apps", TestMatcherPreventsTitleSubstringStealing);
        Run("WindowActivatorService computes virtual desktop absolute coordinates", TestVirtualDesktopAbsoluteCoords);
        Run("WindowActivatorService preserves fullscreen and maximized windows", TestActivatorFullscreenPreservationPolicy);
        Run("ThumbnailPopupWindow computes dynamic max visible cards", TestComputeMaxVisibleCards);
        Run("ThumbnailPopupWindow expands immediately on first multi-card transition", TestMultiCardPopupFirstFrameExpansion);

        Run("SettingsService default settings match user profile", TestDefaultSettingsMatchUserProfile);
        Run("SettingsService JSON round-trip and normalization", TestSettingsRoundTrip);

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message} (expected: {expected}, actual: {actual})");
        }
    }

    private static WindowEntry MakeWin(int id, string proc, string appId, string title, int zOrder = 1, bool fg = false, IntPtr? monitor = null, string? exePath = null)
    {
        return new WindowEntry
        {
            Hwnd = new IntPtr(id),
            ProcessName = proc,
            AppId = appId,
            Title = title,
            ExePath = exePath ?? $@"C:\Apps\{proc}.exe",
            MonitorHandle = monitor ?? new IntPtr(1),
            IsForeground = fg,
            ZOrder = zOrder
        };
    }

    private static List<TaskbarItem> MakeSampleItems()
    {
        return new List<TaskbarItem>
        {
            new()
            {
                AppId = "explorer",
                DisplayName = "Explorer",
                Windows = new List<WindowEntry> { MakeWin(101, "explorer", "explorer", "Downloads") }
            },
            new()
            {
                AppId = "chrome",
                DisplayName = "Chrome",
                Windows = new List<WindowEntry>
                {
                    MakeWin(201, "chrome", "chrome", "Tab 1", zOrder: 1, fg: true),
                    MakeWin(202, "chrome", "chrome", "Tab 2", zOrder: 2),
                    MakeWin(203, "chrome", "chrome", "Tab 3", zOrder: 3)
                }
            },
            new()
            {
                AppId = "code",
                DisplayName = "VS Code",
                Windows = new List<WindowEntry>
                {
                    MakeWin(301, "code", "code", "Program.cs"),
                    MakeWin(302, "code", "code", "README.md")
                }
            }
        };
    }

    private static void TestDwmThumbnailPropertiesSize()
    {
        int size = Marshal.SizeOf<NativeMethods.DWM_THUMBNAIL_PROPERTIES>();
        AssertEqual(45, size, "DWM_THUMBNAIL_PROPERTIES must match native packed size");
    }

    private static void TestInputStructSize()
    {
        int size = Marshal.SizeOf<NativeMethods.INPUT>();
        int expected = IntPtr.Size == 8 ? 40 : 28;
        AssertEqual(expected, size, "INPUT struct size must match Win32 ABI");
    }

    private static void TestVerticalScrollPassthroughDecision()
    {
        var mid = new AppSettings { Trigger = TriggerButton.MiddleButton, PreserveMiddleButtonAutoScroll = true };
        AssertTrue(MouseHookService.ShouldPassthroughForVerticalScroll(2, -16, mid), "Vertical pull should passthrough for auto-scroll");
        AssertTrue(MouseHookService.ShouldPassthroughForVerticalScroll(4, 20, mid), "Downward pull should passthrough for auto-scroll");
        AssertTrue(!MouseHookService.ShouldPassthroughForVerticalScroll(16, -4, mid), "Horizontal pull should activate QuickBar");
        AssertTrue(!MouseHookService.ShouldPassthroughForVerticalScroll(12, -12, mid), "Equal diagonal should activate QuickBar");

        var disabled = new AppSettings { Trigger = TriggerButton.MiddleButton, PreserveMiddleButtonAutoScroll = false };
        AssertTrue(!MouseHookService.ShouldPassthroughForVerticalScroll(0, -20, disabled), "Disabled setting never passes through");

        var sideBtn = new AppSettings { Trigger = TriggerButton.XButton1, PreserveMiddleButtonAutoScroll = true };
        AssertTrue(!MouseHookService.ShouldPassthroughForVerticalScroll(0, -20, sideBtn), "Side buttons never passthrough for auto-scroll");
    }

    private static void TestNavInitializeForeground()
    {
        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(202));
        AssertEqual(1, engine.ItemIndex, "ItemIndex");
        AssertEqual(1, engine.SubIndex, "SubIndex");
    }

    private static void TestNavFallbackToFirst()
    {
        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(9999));
        AssertEqual(0, engine.ItemIndex, "Fallback ItemIndex should be 0");
        AssertEqual(0, engine.SubIndex, "Fallback SubIndex should be 0");
    }

    private static void TestNav2DHorizontalAndClamp()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.TwoDimensional,
            HorizontalStepPx = 40,
            VerticalStepPx = 40,
            WrapAround = false
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(202)); // Item 1, Sub 1

        AssertTrue(engine.ApplyDelta(45, 0, settings), "Should move right");
        AssertEqual(2, engine.ItemIndex, "Should be on item 2");
        AssertEqual(0, engine.SubIndex, "SubIndex resets to 0 on icon change");

        // Moving further right clamps at last item
        engine.ApplyDelta(120, 0, settings);
        AssertEqual(2, engine.ItemIndex, "Should clamp at last item");

        // Moving far left clamps at 0
        engine.ApplyDelta(-200, 0, settings);
        AssertEqual(0, engine.ItemIndex, "Should clamp at item 0");
    }

    private static void TestNav2DVertical()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.TwoDimensional,
            HorizontalStepPx = 40,
            VerticalStepPx = 40,
            WrapAround = false
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(201)); // Item 1 (3 windows), Sub 0

        // Moving UP (negative dy) increments SubIndex
        AssertTrue(engine.ApplyDelta(0, -45, settings), "UP should increment SubIndex");
        AssertEqual(1, engine.SubIndex, "SubIndex after 1st UP");
        AssertTrue(engine.ApplyDelta(0, -45, settings), "2nd UP should increment SubIndex");
        AssertEqual(2, engine.SubIndex, "SubIndex after 2nd UP");
        AssertTrue(!engine.ApplyDelta(0, -45, settings), "Clamped at top sub-window");
        AssertEqual(2, engine.SubIndex, "SubIndex stays at 2");

        // Moving DOWN (positive dy) decrements SubIndex
        AssertTrue(engine.ApplyDelta(0, 45, settings), "DOWN should decrement SubIndex");
        AssertEqual(1, engine.SubIndex, "SubIndex after DOWN");
    }

    private static void TestNav2DAxisDampening()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.TwoDimensional,
            HorizontalStepPx = 40,
            VerticalStepPx = 40,
            WrapAround = false
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(201)); // Item 1 (3 windows), Sub 0

        // Strong horizontal movement with minor vertical drift should NOT change SubIndex
        engine.ApplyDelta(50, -25, settings);
        AssertEqual(2, engine.ItemIndex, "Horizontal moved to item 2");
        AssertEqual(0, engine.SubIndex, "SubIndex unaffected by damped vertical drift");

        // Reset and test strong vertical with minor horizontal drift
        engine.Initialize(MakeSampleItems(), new IntPtr(201));
        engine.ApplyDelta(20, -50, settings);
        AssertEqual(1, engine.ItemIndex, "ItemIndex unaffected by damped horizontal drift");
        AssertEqual(1, engine.SubIndex, "Vertical moved SubIndex to 1");
    }

    private static void TestNav2DWrapAndWheel()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.TwoDimensional,
            HorizontalStepPx = 40,
            VerticalStepPx = 40,
            WheelSwitchesSubWindows = true,
            WrapAround = true
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(201)); // Item 1 (3 windows), Sub 0

        AssertTrue(engine.ApplyWheel(-120, settings), "Wheel down wraps from 0 to 2");
        AssertEqual(2, engine.SubIndex, "Wrapped SubIndex");

        AssertTrue(engine.ApplyWheel(120, settings), "Wheel up wraps from 2 to 0");
        AssertEqual(0, engine.SubIndex, "Wrapped back to 0");

        engine.ApplyDelta(-80, 0, settings); // 1 -> 0 -> 2
        AssertEqual(2, engine.ItemIndex, "Horizontal wrap-around");
    }

    private static void TestNav1DChain()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.OneDimensionalChain,
            HorizontalStepPx = 40,
            WrapAround = false
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(101)); // Item 0, Sub 0

        // Right into Chrome (3 windows)
        AssertTrue(engine.ApplyDelta(40, 0, settings), "Step 1");
        AssertEqual(1, engine.ItemIndex, "Chrome");
        AssertEqual(0, engine.SubIndex, "Chrome sub 0");

        engine.ApplyDelta(40, 0, settings);
        AssertEqual(1, engine.ItemIndex, "Still Chrome");
        AssertEqual(1, engine.SubIndex, "Chrome sub 1");

        engine.ApplyDelta(40, 0, settings);
        AssertEqual(1, engine.ItemIndex, "Still Chrome");
        AssertEqual(2, engine.SubIndex, "Chrome sub 2");

        // Carry into VS Code sub 0
        engine.ApplyDelta(40, 0, settings);
        AssertEqual(2, engine.ItemIndex, "VS Code");
        AssertEqual(0, engine.SubIndex, "VS Code sub 0");

        // Moving left from VS Code sub 0 lands on Chrome's LAST sub-window (index 2)
        engine.ApplyDelta(-40, 0, settings);
        AssertEqual(1, engine.ItemIndex, "Back to Chrome");
        AssertEqual(2, engine.SubIndex, "Chrome last sub-window");
    }

    private static void TestNav1DWrapAround()
    {
        var settings = new AppSettings
        {
            NavigationMode = NavigationMode.OneDimensionalChain,
            HorizontalStepPx = 40,
            WrapAround = true
        };

        var engine = new NavigationEngine();
        engine.Initialize(MakeSampleItems(), new IntPtr(101)); // Item 0, Sub 0

        engine.ApplyDelta(-40, 0, settings);
        AssertEqual(2, engine.ItemIndex, "Wraps to last item");
        AssertEqual(1, engine.SubIndex, "Wraps to last sub-window");

        engine.ApplyDelta(40, 0, settings);
        AssertEqual(0, engine.ItemIndex, "Wraps forward to first item");
        AssertEqual(0, engine.SubIndex, "Wraps forward to sub 0");
    }

    private static FullscreenWindowSnapshot BaseSnapshot()
    {
        return new FullscreenWindowSnapshot(
            ProcessName: "chrome",
            ClassName: "Chrome_WidgetWin_1",
            WindowStyle: NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME,
            WindowBounds: new RectInt(100, 100, 1400, 900),
            MonitorBounds: new RectInt(0, 0, 1920, 1080),
            WorkBounds: new RectInt(0, 0, 1920, 1032),
            NotificationState: NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS,
            DisableInFullscreen: true,
            ProcessBlacklist: AppSettings.CreateDefaultBlacklist());
    }

    private static void TestFullscreenBlacklist()
    {
        var snap = BaseSnapshot() with { ProcessName = "BLENDER.EXE" };
        AssertTrue(FullscreenDetector.EvaluateWindowFullscreen(snap, out string reason), "Should block blender");
        AssertTrue(reason.StartsWith("blacklisted:", StringComparison.Ordinal), $"Unexpected reason: {reason}");
    }

    private static void TestFullscreenShellExcluded()
    {
        foreach (string cls in new[] { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            var snap = BaseSnapshot() with
            {
                ClassName = cls,
                WindowBounds = new RectInt(0, 0, 1920, 1080)
            };
            AssertTrue(!FullscreenDetector.EvaluateWindowFullscreen(snap, out _), $"Shell class {cls} must not be blocked");
        }
    }

    private static void TestFullscreenQunsD3D()
    {
        var snap = BaseSnapshot() with
        {
            NotificationState = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
        };
        AssertTrue(FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "D3D fullscreen should be blocked");
    }

    private static void TestFullscreenBorderless()
    {
        var snap = BaseSnapshot() with
        {
            WindowBounds = new RectInt(0, 0, 1920, 1080)
        };
        AssertTrue(FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "Borderless fullscreen should be blocked");
    }

    private static void TestFullscreenNormalMaximized()
    {
        var snap = BaseSnapshot() with
        {
            WindowStyle = NativeMethods.WS_MAXIMIZE | NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME,
            WindowBounds = new RectInt(0, 0, 1920, 1032)
        };
        AssertTrue(!FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "Normal maximized window should be allowed");
    }

    private static void TestFullscreenMaximizedAutoHide()
    {
        var snap = BaseSnapshot() with
        {
            WindowStyle = NativeMethods.WS_MAXIMIZE | NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME,
            WindowBounds = new RectInt(0, 0, 1920, 1080),
            WorkBounds = new RectInt(0, 0, 1920, 1080)
        };
        AssertTrue(!FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "Maximized window with auto-hide taskbar should be allowed");
    }

    private static void TestFullscreenBorderlessAutoHide()
    {
        var snap = BaseSnapshot() with
        {
            WindowStyle = 0, // No WS_CAPTION
            WindowBounds = new RectInt(0, 0, 1920, 1080),
            WorkBounds = new RectInt(0, 0, 1920, 1080)
        };
        AssertTrue(FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "Captionless borderless fullscreen should be blocked even with auto-hide taskbar");
    }

    private static void TestFullscreenDisabledSetting()
    {
        var snap = BaseSnapshot() with
        {
            DisableInFullscreen = false,
            WindowBounds = new RectInt(0, 0, 1920, 1080),
            NotificationState = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
        };
        AssertTrue(!FullscreenDetector.EvaluateWindowFullscreen(snap, out _), "Should allow when DisableInFullscreen is false");
    }

    private static void TestMatcherOrderAndAliases()
    {
        var mon1 = new IntPtr(1);
        var buttons = new List<TaskbarButtonInfo>
        {
            new("Appid:Microsoft.Windows.Explorer", "Microsoft.Windows.Explorer", "文件资源管理器", RectInt.FromXYWH(600, 1032, 48, 48), mon1, 0, null),
            new("Appid:Chrome", "Chrome", "Google Chrome - 1 个运行窗口", RectInt.FromXYWH(652, 1032, 48, 48), mon1, 1, null),
            new("Appid:C:\\Tools\\MyApp.exe", @"C:\Tools\MyApp.exe", "MyApp", RectInt.FromXYWH(704, 1032, 48, 48), mon1, 2, null)
        };

        var windows = new List<WindowEntry>
        {
            MakeWin(1, "myapp", "other-id", "MyApp Window", zOrder: 3, monitor: mon1, exePath: @"C:\Tools\MyApp.exe"),
            MakeWin(2, "explorer", "explorer-fallback", "Desktop", zOrder: 2, monitor: mon1),
            MakeWin(3, "chrome", "Chrome", "Docs", zOrder: 1, fg: true, monitor: mon1)
        };

        var items = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings(), mon1);
        AssertEqual(3, items.Count, "Should produce 3 matched items");
        AssertEqual("explorer", items[0].Windows[0].ProcessName, "First item should preserve UIA explorer position");
        AssertEqual("chrome", items[1].Windows[0].ProcessName, "Second item should be chrome");
        AssertEqual("myapp", items[2].Windows[0].ProcessName, "Third item should match by exe basename/path");
    }

    private static void TestMatcherMultiMonitorDedup()
    {
        var mon1 = new IntPtr(1);
        var mon2 = new IntPtr(2);
        var buttons = new List<TaskbarButtonInfo>
        {
            new("Appid:Code", "Code", "VS Code", RectInt.FromXYWH(500, 1032, 48, 48), mon1, 0, null),
            new("Appid:Code", "Code", "VS Code", RectInt.FromXYWH(2400, 1032, 48, 48), mon2, 0, null)
        };

        var windows = new List<WindowEntry>
        {
            MakeWin(10, "code", "Code", "Main Window", zOrder: 1, monitor: mon1),
            MakeWin(11, "code", "Code", "Secondary Window", zOrder: 2, monitor: mon2)
        };

        var items = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings(), mon1);
        AssertEqual(2, items.Count, "Each monitor taskbar button gets its own monitor's window");
        AssertEqual(1, items[0].Windows.Count, "Monitor 1 has 1 window");
        AssertEqual(new IntPtr(10), items[0].Windows[0].Hwnd, "Monitor 1 matched hwnd 10");
        AssertEqual(1, items[1].Windows.Count, "Monitor 2 has 1 window");
        AssertEqual(new IntPtr(11), items[1].Windows[0].Hwnd, "Monitor 2 matched hwnd 11");
    }

    private static void TestMatcherPinnedApps()
    {
        var mon1 = new IntPtr(1);
        var buttons = new List<TaskbarButtonInfo>
        {
            new("Appid:Chrome", "Chrome", "Chrome", RectInt.FromXYWH(500, 1032, 48, 48), mon1, 0, null),
            new("Appid:Spotify", "Spotify", "Spotify", RectInt.FromXYWH(552, 1032, 48, 48), mon1, 1, null)
        };

        var windows = new List<WindowEntry>
        {
            MakeWin(1, "chrome", "Chrome", "Home", monitor: mon1)
        };

        var excluded = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings { IncludePinnedApps = false }, mon1);
        AssertEqual(1, excluded.Count, "Pinned-only app excluded when disabled");

        var included = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings { IncludePinnedApps = true }, mon1);
        AssertEqual(2, included.Count, "Pinned-only app included when enabled");
        AssertTrue(included[1].IsPinnedOnly, "Spotify should be marked IsPinnedOnly");
    }

    private static void TestMatcherUnmatchedWindows()
    {
        var mon1 = new IntPtr(1);
        var buttons = new List<TaskbarButtonInfo>();
        var windows = new List<WindowEntry>
        {
            MakeWin(1, "notepad", "notepad", "Untitled.txt", monitor: mon1)
        };

        var items = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings(), mon1);
        AssertEqual(1, items.Count, "Unmatched window must still appear");
        AssertTrue(items[0].TaskbarRectPx.IsEmpty, "Unmatched item has empty rect for fallback dock");
    }

    private static void TestMatcherRealWorldApps()
    {
        var mon1 = new IntPtr(1);
        var buttons = new List<TaskbarButtonInfo>
        {
            new("Appid:GPSoftware.DirectoryOpus", "GPSoftware.DirectoryOpus", "Directory Opus - 1 个运行窗口", RectInt.FromXYWH(500, 1032, 48, 48), mon1, 0, null),
            new("Appid:Microsoft.Office.WINWORD.EXE.15", "Microsoft.Office.WINWORD.EXE.15", "Word - 1 个运行窗口", RectInt.FromXYWH(552, 1032, 48, 48), mon1, 1, null),
            new("Appid:NetEase.UU", "NetEase.UU", "UU加速器 - 1 个运行窗口", RectInt.FromXYWH(604, 1032, 48, 48), mon1, 2, null)
        };

        var windows = new List<WindowEntry>
        {
            new() { Hwnd = new IntPtr(10), ProcessName = "dopus", AppId = @"C:\Program Files\GPSoftware\Directory Opus\dopus.exe", FileDescription = "Directory Opus", Title = "D:\\AntigravityProject", MonitorHandle = mon1, ZOrder = 3 },
            new() { Hwnd = new IntPtr(11), ProcessName = "WINWORD", AppId = "WordFallback", FileDescription = "Microsoft Word", Title = "文档1.docx - Word", MonitorHandle = mon1, ZOrder = 2 },
            new() { Hwnd = new IntPtr(12), ProcessName = "uu", AppId = "uu-id", FileDescription = "网易UU加速器", Title = "UU加速器", MonitorHandle = mon1, ZOrder = 1, IsForeground = true }
        };

        var items = TaskbarMatcher.BuildTaskbarItems(buttons, windows, new AppSettings(), mon1);
        AssertEqual(3, items.Count, "All 3 apps matched");
        AssertTrue(!items[0].TaskbarRectPx.IsEmpty, "DOpus matched real taskbar button");
        AssertEqual("dopus", items[0].Windows[0].ProcessName, "DOpus at position 0");
        AssertTrue(!items[1].TaskbarRectPx.IsEmpty, "Word matched real taskbar button");
        AssertEqual("WINWORD", items[1].Windows[0].ProcessName, "Word at position 1");
        AssertTrue(!items[2].TaskbarRectPx.IsEmpty, "UU matched real taskbar button");
        AssertEqual("uu", items[2].Windows[0].ProcessName, "UU at position 2");
    }

    private static void TestMatcherPreventsTitleSubstringStealing()
    {
        var mon1 = new IntPtr(1);

        // Case 1: Exact reproduction — QQ sits left of Antigravity while Antigravity's title contains "QQ".
        var buttons1 = new List<TaskbarButtonInfo>
        {
            new(@"Appid:D:\QQ4Napchat\QQ.exe", @"D:\QQ4Napchat\QQ.exe", "QQ - 1 个运行窗口", RectInt.FromXYWH(500, 1032, 48, 48), mon1, 0, null),
            new(@"Appid:C:\Apps\Antigravity.exe", @"C:\Apps\Antigravity.exe", "Antigravity - 1 个运行窗口", RectInt.FromXYWH(552, 1032, 48, 48), mon1, 1, null)
        };
        var windows1 = new List<WindowEntry>
        {
            new() { Hwnd = new IntPtr(101), ProcessName = "QQ", AppId = @"D:\QQ4Napchat\QQ.exe", ExePath = @"D:\QQ4Napchat\QQ.exe", FileDescription = "QQ", Title = "QQ", MonitorHandle = mon1, ZOrder = 2 },
            new() { Hwnd = new IntPtr(102), ProcessName = "Antigravity", AppId = @"C:\Apps\Antigravity.exe", ExePath = @"C:\Apps\Antigravity.exe", FileDescription = "Antigravity", Title = "排查 QQ 图标无法循环问题 - Antigravity", MonitorHandle = mon1, ZOrder = 1, IsForeground = true }
        };
        var items1 = TaskbarMatcher.BuildTaskbarItems(buttons1, windows1, new AppSettings(), mon1);
        AssertEqual(2, items1.Count, "Case 1: Both QQ and Antigravity must remain separate items");
        AssertEqual(1, items1[0].Windows.Count, "Case 1: QQ must not steal Antigravity");
        AssertEqual("QQ", items1[0].Windows[0].ProcessName, "Case 1: Item 0 is QQ");
        AssertEqual(1, items1[1].Windows.Count, "Case 1: Antigravity has its own window");
        AssertEqual("Antigravity", items1[1].Windows[0].ProcessName, "Case 1: Item 1 is Antigravity");

        // Case 2: Even when Antigravity button has no AppId, QQ must not steal it and Antigravity matches via Pass 2/3.
        var buttons2 = new List<TaskbarButtonInfo>
        {
            new(@"Appid:D:\QQ4Napchat\QQ.exe", @"D:\QQ4Napchat\QQ.exe", "QQ - 1 个运行窗口", RectInt.FromXYWH(500, 1032, 48, 48), mon1, 0, null),
            new(string.Empty, string.Empty, "Antigravity", RectInt.FromXYWH(552, 1032, 48, 48), mon1, 1, null)
        };
        var items2 = TaskbarMatcher.BuildTaskbarItems(buttons2, windows1, new AppSettings(), mon1);
        AssertEqual(2, items2.Count, "Case 2: QQ must not steal Antigravity when button AppId is empty");
        AssertEqual(1, items2[0].Windows.Count, "Case 2: QQ retains only 1 window");
        AssertEqual("Antigravity", items2[1].Windows[0].ProcessName, "Case 2: Antigravity matches its own button");

        // Case 3: Filesystem path parent folder token must not false-match an unrelated app.
        var helperBtn = new TaskbarButtonInfo(
            @"Appid:D:\AntigravityProject\Tools\Helper.exe",
            @"D:\AntigravityProject\Tools\Helper.exe",
            "Helper",
            RectInt.FromXYWH(600, 1032, 48, 48),
            mon1,
            0,
            null);
        var antigravityWin = new WindowEntry
        {
            Hwnd = new IntPtr(103),
            ProcessName = "Antigravity",
            AppId = @"C:\Apps\Antigravity.exe",
            ExePath = @"C:\Apps\Antigravity.exe",
            FileDescription = "Antigravity",
            Title = "Workspace",
            MonitorHandle = mon1
        };
        AssertTrue(!TaskbarMatcher.MatchesStrong(helperBtn, antigravityWin), "Case 3: Path folder name must not strongly match unrelated process");

        // Case 4: Launcher-stub multi-window grouping (two steamwebhelper windows under Steam) still works.
        var buttons4 = new List<TaskbarButtonInfo>
        {
            new(@"Appid:C:\Steam\steam.exe", @"C:\Steam\steam.exe", "Steam", RectInt.FromXYWH(652, 1032, 48, 48), mon1, 0, null)
        };
        var windows4 = new List<WindowEntry>
        {
            new() { Hwnd = new IntPtr(201), ProcessName = "steamwebhelper", AppId = "steam-web-1", ExePath = @"C:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe", FileDescription = "Steam Client WebHelper", Title = "Steam", MonitorHandle = mon1, ZOrder = 1, IsForeground = true },
            new() { Hwnd = new IntPtr(202), ProcessName = "steamwebhelper", AppId = "steam-web-2", ExePath = @"C:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe", FileDescription = "Steam Client WebHelper", Title = "好友列表", MonitorHandle = mon1, ZOrder = 2 }
        };
        var items4 = TaskbarMatcher.BuildTaskbarItems(buttons4, windows4, new AppSettings(), mon1);
        AssertEqual(1, items4.Count, "Case 4: Both steamwebhelper windows group into one Steam item");
        AssertEqual(2, items4[0].Windows.Count, "Case 4: Steam item retains both child windows");
    }

    private static void TestVirtualDesktopAbsoluteCoords()
    {
        var origin = WindowActivatorService.ComputeVirtualDesktopAbsoluteCoords(0, 0, 0, 0, 1920, 1080);
        AssertEqual((0, 0), origin, "Top-left of single monitor");

        var bottomRight = WindowActivatorService.ComputeVirtualDesktopAbsoluteCoords(1919, 1079, 0, 0, 1920, 1080);
        AssertEqual((65535, 65535), bottomRight, "Bottom-right of single monitor");

        var leftEdgeMulti = WindowActivatorService.ComputeVirtualDesktopAbsoluteCoords(-1920, 0, -1920, 0, 3840, 1080);
        AssertEqual((0, 0), leftEdgeMulti, "Left edge of negative-offset left monitor");

        var rightEdgeMulti = WindowActivatorService.ComputeVirtualDesktopAbsoluteCoords(1919, 1079, -1920, 0, 3840, 1080);
        AssertEqual((65535, 65535), rightEdgeMulti, "Right edge of dual-monitor virtual desktop");

        var centerMulti = WindowActivatorService.ComputeVirtualDesktopAbsoluteCoords(0, 540, -1920, 0, 3840, 1080);
        AssertTrue(centerMulti.AbsX is > 32700 and < 32900, $"Center X expected near 32776, got {centerMulti.AbsX}");
        AssertTrue(centerMulti.AbsY is > 32700 and < 32900, $"Center Y expected near 32798, got {centerMulti.AbsY}");
    }

    private static void TestActivatorFullscreenPreservationPolicy()
    {
        AssertEqual<int?>(null, WindowActivatorService.GetStage1ShowCommand(isMinimized: false, isVisible: true), "Visible window must not receive ShowWindow(SW_SHOW)");
        AssertEqual<int?>(null, WindowActivatorService.GetStage1ShowCommand(isMinimized: true, isVisible: true), "Minimized window lets SwitchToThisWindow restore natively first");
        AssertEqual<int?>(NativeMethods.SW_SHOW, WindowActivatorService.GetStage1ShowCommand(isMinimized: false, isVisible: false), "Hidden tray window still receives ShowWindow(SW_SHOW)");

        AssertTrue(!WindowActivatorService.ShouldUseTopmostPulse(isTargetFullscreen: true, isAlreadyTopmost: false), "Fullscreen target must skip topmost pulse");
        AssertTrue(!WindowActivatorService.ShouldUseTopmostPulse(isTargetFullscreen: false, isAlreadyTopmost: true), "Already-topmost target must skip topmost pulse");
        AssertTrue(WindowActivatorService.ShouldUseTopmostPulse(isTargetFullscreen: false, isAlreadyTopmost: false), "Normal non-topmost target may use topmost pulse");
    }

    private static void TestComputeMaxVisibleCards()
    {
        // Vertical 1080p @ 100% (~1032 DIP work height)
        AssertEqual(5, ThumbnailPopupWindow.ComputeMaxVisibleCards(1032, isVertical: true), "1080p@100% vertical");
        // Vertical 1600p @ 150% (~1018 DIP work height)
        AssertEqual(5, ThumbnailPopupWindow.ComputeMaxVisibleCards(1018, isVertical: true), "1600p@150% vertical");
        // Vertical 1080p @ 150% (~688 DIP work height)
        AssertEqual(3, ThumbnailPopupWindow.ComputeMaxVisibleCards(688, isVertical: true), "1080p@150% vertical");
        // Vertical tiny screen clamps to 2
        AssertEqual(2, ThumbnailPopupWindow.ComputeMaxVisibleCards(400, isVertical: true), "Tiny screen vertical clamps to 2");

        // Horizontal 1080p @ 100% (1920 DIP work width)
        AssertEqual(5, ThumbnailPopupWindow.ComputeMaxVisibleCards(1920, isVertical: false), "1080p@100% horizontal");
        // Horizontal 1600p @ 150% (~1706 DIP work width)
        AssertEqual(5, ThumbnailPopupWindow.ComputeMaxVisibleCards(1706, isVertical: false), "1600p@150% horizontal");
        // Horizontal 1080p @ 150% (1280 DIP work width)
        AssertEqual(4, ThumbnailPopupWindow.ComputeMaxVisibleCards(1280, isVertical: false), "1080p@150% horizontal");
        // Horizontal tiny screen clamps to 2
        AssertEqual(2, ThumbnailPopupWindow.ComputeMaxVisibleCards(500, isVertical: false), "Tiny screen horizontal clamps to 2");
    }

    private static void TestDefaultSettingsMatchUserProfile()
    {
        var defaults = new AppSettings();
        AssertEqual(TriggerButton.MiddleButton, defaults.Trigger, "Default Trigger");
        AssertEqual(NavigationMode.OneDimensionalChain, defaults.NavigationMode, "Default NavigationMode");
        AssertTrue(defaults.PreserveMiddleButtonAutoScroll, "Default PreserveMiddleButtonAutoScroll");
        AssertEqual(20, defaults.DeadzonePx, "Default DeadzonePx");
        AssertEqual(180, defaults.HorizontalStepPx, "Default HorizontalStepPx");
        AssertEqual(180, defaults.VerticalStepPx, "Default VerticalStepPx");
        AssertEqual(MultiMonitorScope.CurrentCursorMonitor, defaults.MonitorScope, "Default MonitorScope");
        AssertTrue(defaults.StartWithWindows, "Default StartWithWindows");
    }

    private static void TestMultiCardPopupFirstFrameExpansion()
    {
        Exception? threadError = null;
        string diagnostics = string.Empty;

        var thread = new Thread(() =>
        {
            try
            {
                var popup = new ThumbnailPopupWindow();
                try
                {
                    var items = new List<TaskbarItem>
                    {
                        new()
                        {
                            AppId = "edge",
                            DisplayName = "Edge",
                            TaskbarRectPx = RectInt.FromXYWH(600, 1032, 48, 48),
                            Windows = new List<WindowEntry>
                            {
                                MakeWin(101, "msedge", "edge", "Edge Tab")
                            }
                        },
                        new()
                        {
                            AppId = "dopus",
                            DisplayName = "DOpus",
                            TaskbarRectPx = RectInt.FromXYWH(660, 1032, 48, 48),
                            Windows = new List<WindowEntry>
                            {
                                MakeWin(201, "dopus", "dopus", "DOpus A", zOrder: 1),
                                MakeWin(202, "dopus", "dopus", "DOpus B", zOrder: 2)
                            }
                        }
                    };

                    static void Pump()
                    {
                        var frame = new DispatcherFrame();
                        Dispatcher.CurrentDispatcher.BeginInvoke(
                            DispatcherPriority.ContextIdle,
                            new Action(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                    }

                    var sb = new System.Text.StringBuilder();

                    void CheckState(string label, NavigationMode mode, bool expectTwoCards)
                    {
                        IntPtr popupHwnd = new WindowInteropHelper(popup).Handle;
                        NativeMethods.GetWindowRect(popupHwnd, out NativeMethods.RECT popupRect);
                        double scale = NativeMethods.GetMonitorDpiScale(
                            NativeMethods.MonitorFromWindow(popupHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST));

                        var cardsHost = (StackPanel)popup.FindName("CardsHost");
                        var captionField = typeof(ThumbnailPopupWindow).GetField("_captionOverlay", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        var captionOverlay = (ThumbnailCaptionOverlayWindow)captionField.GetValue(popup)!;
                        var overlayCanvas = (Canvas)captionOverlay.FindName("OverlayCanvas");
                        IntPtr capHwnd = new WindowInteropHelper(captionOverlay).Handle;
                        NativeMethods.GetWindowRect(capHwnd, out NativeMethods.RECT capRect);

                        double slot0W = 0, slot0H = 0, slot1W = 0, slot1H = 0;
                        double slot0Left = 0, slot1Left = 0, slot0Top = 0, slot1Top = 0;
                        if (cardsHost.Children.Count >= 1 && cardsHost.Children[0] is Border b0 && b0.Child is Border s0)
                        {
                            slot0W = s0.ActualWidth;
                            slot0H = s0.ActualHeight;
                            slot0Left = s0.TranslatePoint(new System.Windows.Point(0, 0), popup).X;
                            slot0Top = s0.TranslatePoint(new System.Windows.Point(0, 0), popup).Y;
                        }
                        if (cardsHost.Children.Count >= 2 && cardsHost.Children[1] is Border b1 && b1.Child is Border s1)
                        {
                            slot1W = s1.ActualWidth;
                            slot1H = s1.ActualHeight;
                            slot1Left = s1.TranslatePoint(new System.Windows.Point(0, 0), popup).X;
                            slot1Top = s1.TranslatePoint(new System.Windows.Point(0, 0), popup).Y;
                        }

                        sb.AppendLine($"[{label}] mode={mode} scale={scale:F2} popupRect=({popupRect.Left},{popupRect.Top},{popupRect.Width}x{popupRect.Height}) winSize=({popup.Width:F1}x{popup.Height:F1}) cards={cardsHost.Children.Count} captions={overlayCanvas.Children.Count} capRect=({capRect.Left},{capRect.Top},{capRect.Width}x{capRect.Height}) s0=({slot0Left:F1},{slot0Top:F1} {slot0W:F1}x{slot0H:F1}) s1=({slot1Left:F1},{slot1Top:F1} {slot1W:F1}x{slot1H:F1})");

                        if (expectTwoCards)
                        {
                            AssertEqual(2, cardsHost.Children.Count, $"{label}: CardsHost count");
                            AssertEqual(2, overlayCanvas.Children.Count, $"{label}: Caption overlay count");
                            AssertTrue(slot0W >= 259 && slot0H >= 153, $"{label}: slot0 too small ({slot0W:F1}x{slot0H:F1})");
                            AssertTrue(slot1W >= 259 && slot1H >= 153, $"{label}: slot1 too small ({slot1W:F1}x{slot1H:F1})");

                            if (mode == NavigationMode.OneDimensionalChain)
                            {
                                AssertTrue(popupRect.Width >= (int)(550 * scale), $"{label}: popup width too narrow ({popupRect.Width}px at scale {scale:F2})");
                                AssertTrue(slot1Left > slot0Left + 250, $"{label}: slot1 not to the right of slot0 (s0={slot0Left:F1}, s1={slot1Left:F1})");
                            }
                            else
                            {
                                AssertTrue(popupRect.Height >= (int)(340 * scale), $"{label}: popup height too short ({popupRect.Height}px at scale {scale:F2})");
                                AssertTrue(slot1Top > slot0Top + 150, $"{label}: slot1 not below slot0 (s0={slot0Top:F1}, s1={slot1Top:F1})");
                            }

                            AssertTrue(Math.Abs(capRect.Width - popupRect.Width) <= 2 && Math.Abs(capRect.Height - popupRect.Height) <= 2,
                                $"{label}: caption rect ({capRect.Width}x{capRect.Height}) != popup rect ({popupRect.Width}x{popupRect.Height})");
                        }
                    }

                    // 1) Hidden -> directly onto 2 cards (1D)
                    popup.ShowForSelection(items, 1, 0, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("1D-from-hidden", NavigationMode.OneDimensionalChain, expectTwoCards: true);

                    // 2) Exact quickbar.log regression sequence: 2-card -> 1-card -> 2-card (sub=0)
                    popup.ShowForSelection(items, 0, 0, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("1D-back-to-single", NavigationMode.OneDimensionalChain, expectTwoCards: false);

                    {
                        IntPtr h = new WindowInteropHelper(popup).Handle;
                        NativeMethods.GetWindowRect(h, out NativeMethods.RECT r1);
                        double s = NativeMethods.GetMonitorDpiScale(NativeMethods.MonitorFromWindow(h, NativeMethods.MONITOR_DEFAULTTONEAREST));
                        AssertTrue(r1.Width < (int)(360 * s), $"1D-back-to-single width should shrink for 1 card ({r1.Width}px at scale {s:F2})");
                    }

                    popup.ShowForSelection(items, 1, 0, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("1D-single-to-multi-sub0", NavigationMode.OneDimensionalChain, expectTwoCards: true);

                    // 3) 1-card -> 2-card (sub=1, entering from right)
                    popup.ShowForSelection(items, 0, 0, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    popup.ShowForSelection(items, 1, 1, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("1D-single-to-multi-sub1", NavigationMode.OneDimensionalChain, expectTwoCards: true);

                    // 4) Same 2-card -> 1-card -> 2-card cycle in 2D vertical mode
                    popup.ShowForSelection(items, 1, 0, NavigationMode.TwoDimensional, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("2D-multi-initial", NavigationMode.TwoDimensional, expectTwoCards: true);

                    popup.ShowForSelection(items, 0, 0, NavigationMode.TwoDimensional, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("2D-back-to-single", NavigationMode.TwoDimensional, expectTwoCards: false);

                    {
                        IntPtr h = new WindowInteropHelper(popup).Handle;
                        NativeMethods.GetWindowRect(h, out NativeMethods.RECT r2);
                        double s = NativeMethods.GetMonitorDpiScale(NativeMethods.MonitorFromWindow(h, NativeMethods.MONITOR_DEFAULTTONEAREST));
                        AssertTrue(r2.Height < (int)(280 * s), $"2D-back-to-single height should shrink for 1 card ({r2.Height}px at scale {s:F2})");
                    }

                    popup.ShowForSelection(items, 1, 0, NavigationMode.TwoDimensional, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("2D-single-to-multi-sub0", NavigationMode.TwoDimensional, expectTwoCards: true);

                    // 5) HidePopup clears visual tree & shrinks to 1x1, then re-opening 2 cards must still expand immediately.
                    popup.HidePopup();
                    Pump();
                    AssertEqual(0, ((StackPanel)popup.FindName("CardsHost")).Children.Count, "HidePopup clears CardsHost");
                    AssertTrue(popup.Width <= 4.0, $"HidePopup shrinks width near 1 DIP (got {popup.Width:F2})");
                    AssertTrue(popup.Height <= 4.0, $"HidePopup shrinks height near 1 DIP (got {popup.Height:F2})");
                    popup.ShowForSelection(items, 1, 0, NavigationMode.OneDimensionalChain, IntPtr.Zero, showFallbackDock: false);
                    Pump();
                    CheckState("1D-reopen-after-hide", NavigationMode.OneDimensionalChain, expectTwoCards: true);

                    diagnostics = sb.ToString();
                }
                finally
                {
                    popup.Close();
                }
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadError is not null)
        {
            throw new InvalidOperationException($"{threadError.Message}\n{diagnostics}", threadError);
        }
    }

    private static void TestNativeTrayAndShellStructLayouts()
    {
        if (IntPtr.Size == 8)
        {
            AssertEqual(976, Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(), "NOTIFYICONDATAW x64 size");
            AssertEqual(696, Marshal.SizeOf<NativeMethods.SHFILEINFOW>(), "SHFILEINFOW x64 size");
        }

        IntPtr active = TrayIconService.CreateTrayIconHandle(paused: false);
        IntPtr paused = TrayIconService.CreateTrayIconHandle(paused: true);
        try
        {
            AssertTrue(active != IntPtr.Zero, "Active tray HICON should be created");
            AssertTrue(paused != IntPtr.Zero, "Paused tray HICON should be created");
        }
        finally
        {
            if (active != IntPtr.Zero) NativeMethods.DestroyIcon(active);
            if (paused != IntPtr.Zero) NativeMethods.DestroyIcon(paused);
        }
    }

    private static void TestNavigationEngineClearReleasesState()
    {
        var items = new List<TaskbarItem>
        {
            new() { AppId = "a", DisplayName = "A", Windows = new List<WindowEntry> { MakeWin(1, "a", "a", "A") } },
            new() { AppId = "b", DisplayName = "B", Windows = new List<WindowEntry> { MakeWin(2, "b", "b", "B") } }
        };
        var engine = new NavigationEngine();
        engine.Initialize(items, new IntPtr(2));
        engine.SeedInitialDelta(50, -30, new AppSettings());
        AssertEqual(1, engine.ItemIndex, "Initialized to item 1");

        engine.Clear();
        AssertEqual(0, engine.Items.Count, "Items cleared");
        AssertEqual(0, engine.ItemIndex, "ItemIndex reset");
        AssertEqual(0, engine.SubIndex, "SubIndex reset");
        AssertEqual(0.0, engine.AccumX, "AccumX reset");
        AssertEqual(0.0, engine.AccumY, "AccumY reset");
    }

    private static void TestSettingsRoundTrip()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"quickbar_test_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new SettingsService(tempPath);
            var custom = new AppSettings
            {
                Trigger = TriggerButton.XButton1,
                NavigationMode = NavigationMode.OneDimensionalChain,
                PreserveMiddleButtonAutoScroll = false,
                DeadzonePx = 999, // Should clamp to 80
                HorizontalStepPx = 350, // Should clamp to 300
                VerticalStepPx = 300,
                WheelSwitchesSubWindows = false,
                WrapAround = true,
                IncludePinnedApps = true,
                CurrentVirtualDesktopOnly = false,
                MonitorScope = MultiMonitorScope.CurrentCursorMonitor,
                DisableInFullscreen = true,
                StartWithWindows = false,
                ProcessBlacklist = new List<string> { "Blender.exe", "  blender  ", "krita" }
            };

            svc.Save(custom, syncStartupRegistry: false);

            var reloaded = new SettingsService(tempPath).Current;
            AssertEqual(TriggerButton.XButton1, reloaded.Trigger, "Trigger");
            AssertEqual(NavigationMode.OneDimensionalChain, reloaded.NavigationMode, "NavigationMode");
            AssertTrue(!reloaded.PreserveMiddleButtonAutoScroll, "PreserveMiddleButtonAutoScroll");
            AssertEqual(80, reloaded.DeadzonePx, "Deadzone clamped");
            AssertEqual(300, reloaded.HorizontalStepPx, "HStep clamped to 300");
            AssertEqual(300, reloaded.VerticalStepPx, "VStep preserved at 300");
            AssertTrue(reloaded.WrapAround, "WrapAround");
            AssertTrue(reloaded.IncludePinnedApps, "IncludePinnedApps");
            AssertEqual(MultiMonitorScope.CurrentCursorMonitor, reloaded.MonitorScope, "MonitorScope");
            AssertEqual(2, reloaded.ProcessBlacklist.Count, "Blacklist deduplicated and normalized");
            AssertEqual("blender", reloaded.ProcessBlacklist[0], "First normalized blacklist item");
            AssertEqual("krita", reloaded.ProcessBlacklist[1], "Second normalized blacklist item");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
