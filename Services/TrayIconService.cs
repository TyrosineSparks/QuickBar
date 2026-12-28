using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using QuickBar.Models;
using QuickBar.Native;
using QuickBar.UI;

namespace QuickBar.Services;

internal sealed class TrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint TrayCallbackMessage = NativeMethods.WM_APP + 100;

    private const uint CmdPauseToggle = 1;
    private const uint CmdTriggerMiddle = 10;
    private const uint CmdTriggerX1 = 11;
    private const uint CmdTriggerX2 = 12;
    private const uint CmdTriggerAltMiddle = 13;
    private const uint CmdNav2D = 20;
    private const uint CmdNav1D = 21;
    private const uint CmdSettings = 30;
    private const uint CmdOpenLog = 31;
    private const uint CmdAutoStart = 32;
    private const uint CmdExit = 40;

    private readonly SettingsService _settingsService;
    private readonly TaskbarReaderService _taskbarReader;
    private readonly NavigationController _controller;
    private readonly Action _exitAction;
    private readonly Action? _onSettingsClosed;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMessage;
    private readonly IntPtr _activeIcon;
    private readonly IntPtr _pausedIcon;

    private SettingsWindow? _settingsWindow;
    private bool _disposed;

    public TrayIconService(
        SettingsService settingsService,
        TaskbarReaderService taskbarReader,
        NavigationController controller,
        Action exitAction,
        Action? onSettingsClosed = null)
    {
        _settingsService = settingsService;
        _taskbarReader = taskbarReader;
        _controller = controller;
        _exitAction = exitAction;
        _onSettingsClosed = onSettingsClosed;

        _activeIcon = CreateTrayIconHandle(paused: false);
        _pausedIcon = CreateTrayIconHandle(paused: true);
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("QuickBarTrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = IntPtr.Zero
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        AddOrUpdateTrayIcon(NativeMethods.NIM_ADD);
    }

    public void ShowStartupHint(bool hookInstalled)
    {
        if (hookInstalled || _disposed)
        {
            return;
        }

        var data = CreateBaseNotifyIconData();
        data.uFlags = NativeMethods.NIF_INFO;
        data.szInfoTitle = "QuickBar";
        data.szInfo = "全局鼠标钩子安装失败，请尝试重新启动程序。";
        data.dwInfoFlags = NativeMethods.NIIF_WARNING;
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    public void ShowSettings()
    {
        if (_disposed)
        {
            return;
        }

        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settingsService, _taskbarReader);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            _onSettingsClosed?.Invoke();
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
        {
            return IntPtr.Zero;
        }

        if (msg == (int)TrayCallbackMessage)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == NativeMethods.WM_LBUTTONDBLCLK)
            {
                handled = true;
                ShowSettings();
            }
            else if (mouseMsg == NativeMethods.WM_RBUTTONUP || mouseMsg == NativeMethods.WM_CONTEXTMENU)
            {
                handled = true;
                ShowContextMenu();
            }

            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            handled = true;
            AddOrUpdateTrayIcon(NativeMethods.NIM_ADD);
        }

        return IntPtr.Zero;
    }

    private void AddOrUpdateTrayIcon(uint message)
    {
        var data = CreateBaseNotifyIconData();
        data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
        data.uCallbackMessage = TrayCallbackMessage;
        data.hIcon = _controller.IsPaused ? _pausedIcon : _activeIcon;
        data.szTip = _controller.IsPaused ? "QuickBar（已暂停）" : "QuickBar - 快速任务栏切换";
        NativeMethods.Shell_NotifyIconW(message, ref data);
    }

    private NativeMethods.NOTIFYICONDATAW CreateBaseNotifyIconData()
    {
        return new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = TrayIconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private void ShowContextMenu()
    {
        AppSettings s = _settingsService.Current;

        IntPtr rootMenu = NativeMethods.CreatePopupMenu();
        IntPtr triggerMenu = NativeMethods.CreatePopupMenu();
        IntPtr navMenu = NativeMethods.CreatePopupMenu();

        if (rootMenu == IntPtr.Zero || triggerMenu == IntPtr.Zero || navMenu == IntPtr.Zero)
        {
            if (triggerMenu != IntPtr.Zero) NativeMethods.DestroyMenu(triggerMenu);
            if (navMenu != IntPtr.Zero) NativeMethods.DestroyMenu(navMenu);
            if (rootMenu != IntPtr.Zero) NativeMethods.DestroyMenu(rootMenu);
            return;
        }

        try
        {
            AppendCheckItem(rootMenu, _controller.IsPaused ? "恢复 QuickBar" : "暂停 QuickBar", CmdPauseToggle, _controller.IsPaused);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

            AppendCheckItem(triggerMenu, "鼠标中键", CmdTriggerMiddle, s.Trigger == TriggerButton.MiddleButton);
            AppendCheckItem(triggerMenu, "侧键 · 后退 (XButton1)", CmdTriggerX1, s.Trigger == TriggerButton.XButton1);
            AppendCheckItem(triggerMenu, "侧键 · 前进 (XButton2)", CmdTriggerX2, s.Trigger == TriggerButton.XButton2);
            AppendCheckItem(triggerMenu, "Alt + 鼠标中键", CmdTriggerAltMiddle, s.Trigger == TriggerButton.AltPlusMiddleButton);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_POPUP, (UIntPtr)(ulong)triggerMenu.ToInt64(), "触发按键");

            AppendCheckItem(navMenu, "二维模式（上下/滚轮选子窗口）", CmdNav2D, s.NavigationMode == NavigationMode.TwoDimensional);
            AppendCheckItem(navMenu, "一维串联（左右依次走过子窗口）", CmdNav1D, s.NavigationMode == NavigationMode.OneDimensionalChain);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_POPUP, (UIntPtr)(ulong)navMenu.ToInt64(), "多窗口模式");

            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_STRING, (UIntPtr)CmdSettings, "设置...");
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_STRING, (UIntPtr)CmdOpenLog, "打开诊断日志");
            AppendCheckItem(rootMenu, "开机自动启动", CmdAutoStart, s.StartWithWindows);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenuW(rootMenu, NativeMethods.MF_STRING, (UIntPtr)CmdExit, "退出");

            NativeMethods.GetCursorPos(out NativeMethods.POINT pt);
            NativeMethods.SetForegroundWindow(_hwndSource.Handle);

            uint cmd = NativeMethods.TrackPopupMenuEx(
                rootMenu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hwndSource.Handle,
                IntPtr.Zero);

            NativeMethods.PostMessageW(_hwndSource.Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            HandleMenuCommand(cmd);
        }
        finally
        {
            // Destroying rootMenu automatically destroys attached submenus (triggerMenu, navMenu).
            NativeMethods.DestroyMenu(rootMenu);
        }
    }

    private static void AppendCheckItem(IntPtr menu, string text, uint id, bool isChecked)
    {
        uint flags = NativeMethods.MF_STRING | (isChecked ? NativeMethods.MF_CHECKED : 0);
        NativeMethods.AppendMenuW(menu, flags, (UIntPtr)id, text);
    }

    private void HandleMenuCommand(uint cmd)
    {
        switch (cmd)
        {
            case CmdPauseToggle:
                TogglePause();
                break;
            case CmdTriggerMiddle:
                _settingsService.Update(s => s.Trigger = TriggerButton.MiddleButton);
                break;
            case CmdTriggerX1:
                _settingsService.Update(s => s.Trigger = TriggerButton.XButton1);
                break;
            case CmdTriggerX2:
                _settingsService.Update(s => s.Trigger = TriggerButton.XButton2);
                break;
            case CmdTriggerAltMiddle:
                _settingsService.Update(s => s.Trigger = TriggerButton.AltPlusMiddleButton);
                break;
            case CmdNav2D:
                _settingsService.Update(s => s.NavigationMode = NavigationMode.TwoDimensional);
                break;
            case CmdNav1D:
                _settingsService.Update(s => s.NavigationMode = NavigationMode.OneDimensionalChain);
                break;
            case CmdSettings:
                ShowSettings();
                break;
            case CmdOpenLog:
                OpenDiagnosticLog();
                break;
            case CmdAutoStart:
                _settingsService.Update(s => s.StartWithWindows = !s.StartWithWindows);
                break;
            case CmdExit:
                _exitAction();
                break;
        }
    }

    private void TogglePause()
    {
        _controller.IsPaused = !_controller.IsPaused;
        AddOrUpdateTrayIcon(NativeMethods.NIM_MODIFY);
    }

    private static void OpenDiagnosticLog()
    {
        try
        {
            string path = DiagLog.LogFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (!File.Exists(path))
            {
                DiagLog.Info("Diagnostic log opened (no previous events yet).");
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagLog.Info($"Failed to open diagnostic log: {ex.Message}");
        }
    }

    internal static IntPtr CreateTrayIconHandle(bool paused)
    {
        const int size = 32;
        byte[] pixels = new byte[size * size * 4]; // BGRA

        (byte B, byte G, byte R, byte A) bg = paused
            ? ((byte)102, (byte)88, (byte)82, (byte)255)
            : ((byte)198, (byte)130, (byte)18, (byte)255);
        (byte B, byte G, byte R, byte A) fg = paused
            ? ((byte)218, (byte)206, (byte)200, (byte)255)
            : ((byte)255, (byte)250, (byte)235, (byte)255);
        (byte B, byte G, byte R, byte A) accent = paused
            ? ((byte)166, (byte)152, (byte)145, (byte)255)
            : ((byte)255, (byte)205, (byte)96, (byte)255);

        void BlendPixel(int x, int y, (byte B, byte G, byte R, byte A) col, float coverage)
        {
            if (x < 0 || x >= size || y < 0 || y >= size || coverage <= 0f)
            {
                return;
            }

            int idx = (y * size + x) * 4;
            float srcA = (col.A / 255f) * Math.Clamp(coverage, 0f, 1f);
            float dstA = pixels[idx + 3] / 255f;
            float outA = srcA + dstA * (1f - srcA);
            if (outA <= 0f)
            {
                return;
            }

            pixels[idx + 0] = (byte)Math.Round((col.B * srcA + pixels[idx + 0] * dstA * (1f - srcA)) / outA);
            pixels[idx + 1] = (byte)Math.Round((col.G * srcA + pixels[idx + 1] * dstA * (1f - srcA)) / outA);
            pixels[idx + 2] = (byte)Math.Round((col.R * srcA + pixels[idx + 2] * dstA * (1f - srcA)) / outA);
            pixels[idx + 3] = (byte)Math.Round(outA * 255f);
        }

        // Rounded rectangle background (2, 2, 28x28, radius 7) with smooth SDF anti-aliasing.
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;
                float dx = Math.Max(0f, Math.Abs(px - 16f) - (14f - 7f));
                float dy = Math.Max(0f, Math.Abs(py - 16f) - (14f - 7f));
                float dist = MathF.Sqrt(dx * dx + dy * dy) - 7f;
                float cov = 0.5f - dist;
                if (cov > 0f)
                {
                    BlendPixel(x, y, bg, cov);
                }
            }
        }

        void FillRect(int rx, int ry, int rw, int rh, (byte B, byte G, byte R, byte A) col)
        {
            for (int y = ry; y < ry + rh; y++)
            {
                for (int x = rx; x < rx + rw; x++)
                {
                    BlendPixel(x, y, col, 1f);
                }
            }
        }

        // Three mini taskbar slots across the bottom
        FillRect(6, 21, 5, 4, fg);
        FillRect(13, 19, 6, 6, accent);
        FillRect(21, 21, 5, 4, fg);

        // Preview card outline floating above the center slot (9, 7, 14x9, 2px stroke)
        FillRect(8, 6, 16, 2, fg);
        FillRect(8, 15, 16, 2, fg);
        FillRect(8, 8, 2, 7, fg);
        FillRect(22, 8, 2, 7, fg);

        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB
            }
        };

        IntPtr hColor = NativeMethods.CreateDIBSection(IntPtr.Zero, ref bmi, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        if (hColor == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (hColor != IntPtr.Zero) NativeMethods.DeleteObject(hColor);
            return IntPtr.Zero;
        }

        IntPtr hMask = IntPtr.Zero;
        try
        {
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            hMask = NativeMethods.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (hMask == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var iconInfo = new NativeMethods.ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMask,
                hbmColor = hColor
            };

            return NativeMethods.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (hMask != IntPtr.Zero) NativeMethods.DeleteObject(hMask);
            NativeMethods.DeleteObject(hColor);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settingsWindow?.Close();

        var data = CreateBaseNotifyIconData();
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);

        _hwndSource.Dispose();

        if (_activeIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_activeIcon);
        }

        if (_pausedIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_pausedIcon);
        }
    }
}
