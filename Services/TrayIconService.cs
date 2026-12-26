using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using QuickBar.Models;
using QuickBar.Native;
using QuickBar.UI;

namespace QuickBar.Services;

internal sealed class TrayIconService : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly TaskbarReaderService _taskbarReader;
    private readonly NavigationController _controller;
    private readonly Action _exitAction;

    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _activeIcon;
    private readonly Icon _pausedIcon;

    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly Dictionary<TriggerButton, ToolStripMenuItem> _triggerItems = new();
    private readonly Dictionary<NavigationMode, ToolStripMenuItem> _navModeItems = new();

    private SettingsWindow? _settingsWindow;

    public TrayIconService(
        SettingsService settingsService,
        TaskbarReaderService taskbarReader,
        NavigationController controller,
        Action exitAction)
    {
        _settingsService = settingsService;
        _taskbarReader = taskbarReader;
        _controller = controller;
        _exitAction = exitAction;

        _activeIcon = CreateTrayIcon(paused: false);
        _pausedIcon = CreateTrayIcon(paused: true);

        var menu = new ContextMenuStrip();

        _pauseItem = new ToolStripMenuItem("暂停 QuickBar", null, (_, _) => TogglePause());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new ToolStripSeparator());

        var triggerMenu = new ToolStripMenuItem("触发按键");
        AddTriggerOption(triggerMenu, "鼠标中键", TriggerButton.MiddleButton);
        AddTriggerOption(triggerMenu, "侧键 · 后退 (XButton1)", TriggerButton.XButton1);
        AddTriggerOption(triggerMenu, "侧键 · 前进 (XButton2)", TriggerButton.XButton2);
        AddTriggerOption(triggerMenu, "Alt + 鼠标中键", TriggerButton.AltPlusMiddleButton);
        menu.Items.Add(triggerMenu);

        var navMenu = new ToolStripMenuItem("多窗口模式");
        AddNavModeOption(navMenu, "二维模式（上下/滚轮选子窗口）", NavigationMode.TwoDimensional);
        AddNavModeOption(navMenu, "一维串联（左右依次走过子窗口）", NavigationMode.OneDimensionalChain);
        menu.Items.Add(navMenu);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("设置...", null, (_, _) => ShowSettings()));
        menu.Items.Add(new ToolStripMenuItem("打开诊断日志", null, (_, _) => OpenDiagnosticLog()));

        _autoStartItem = new ToolStripMenuItem("开机自动启动", null, (_, _) =>
        {
            _settingsService.Update(s => s.StartWithWindows = !s.StartWithWindows);
        });
        menu.Items.Add(_autoStartItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => _exitAction()));

        _notifyIcon = new NotifyIcon
        {
            Icon = _activeIcon,
            Text = "QuickBar - 快速任务栏切换",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowSettings();

        _settingsService.SettingsChanged += SyncMenuState;
        SyncMenuState(_settingsService.Current);
    }

    public void ShowStartupHint(bool hookInstalled)
    {
        if (!hookInstalled)
        {
            _notifyIcon.ShowBalloonTip(
                3500,
                "QuickBar",
                "全局鼠标钩子安装失败，请尝试重新启动程序。",
                ToolTipIcon.Warning);
        }
    }

    private void OpenDiagnosticLog()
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

    public void ShowSettings()
    {
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settingsService, _taskbarReader);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void TogglePause()
    {
        _controller.IsPaused = !_controller.IsPaused;
        _notifyIcon.Icon = _controller.IsPaused ? _pausedIcon : _activeIcon;
        _notifyIcon.Text = _controller.IsPaused ? "QuickBar（已暂停）" : "QuickBar - 快速任务栏切换";
        _pauseItem.Checked = _controller.IsPaused;
        _pauseItem.Text = _controller.IsPaused ? "恢复 QuickBar" : "暂停 QuickBar";
    }

    private void AddTriggerOption(ToolStripMenuItem parent, string text, TriggerButton value)
    {
        var item = new ToolStripMenuItem(text, null, (_, _) =>
        {
            _settingsService.Update(s => s.Trigger = value);
        });
        _triggerItems[value] = item;
        parent.DropDownItems.Add(item);
    }

    private void AddNavModeOption(ToolStripMenuItem parent, string text, NavigationMode value)
    {
        var item = new ToolStripMenuItem(text, null, (_, _) =>
        {
            _settingsService.Update(s => s.NavigationMode = value);
        });
        _navModeItems[value] = item;
        parent.DropDownItems.Add(item);
    }

    private void SyncMenuState(AppSettings s)
    {
        foreach (var kv in _triggerItems)
        {
            kv.Value.Checked = kv.Key == s.Trigger;
        }

        foreach (var kv in _navModeItems)
        {
            kv.Value.Checked = kv.Key == s.NavigationMode;
        }

        _autoStartItem.Checked = s.StartWithWindows;
    }

    private static Icon CreateTrayIcon(bool paused)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color bg = paused ? Color.FromArgb(255, 82, 88, 102) : Color.FromArgb(255, 18, 130, 198);
            Color fg = paused ? Color.FromArgb(255, 200, 206, 218) : Color.FromArgb(255, 235, 250, 255);
            Color accent = paused ? Color.FromArgb(255, 145, 152, 166) : Color.FromArgb(255, 96, 205, 255);

            using (var path = CreateRoundedRect(new Rectangle(2, 2, 28, 28), 7))
            using (var brush = new SolidBrush(bg))
            {
                g.FillPath(brush, path);
            }

            // Three mini taskbar slots across the bottom
            using (var slotBrush = new SolidBrush(fg))
            using (var highlightBrush = new SolidBrush(accent))
            {
                g.FillRectangle(slotBrush, 6, 21, 5, 4);
                g.FillRectangle(highlightBrush, 13, 19, 6, 6);
                g.FillRectangle(slotBrush, 21, 21, 5, 4);
            }

            // Preview card floating above center slot
            using (var cardPen = new Pen(fg, 2f))
            {
                g.DrawRectangle(cardPen, 9, 7, 14, 9);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _settingsService.SettingsChanged -= SyncMenuState;
        _settingsWindow?.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _activeIcon.Dispose();
        _pausedIcon.Dispose();
    }
}
