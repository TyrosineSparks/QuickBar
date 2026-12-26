using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using QuickBar.Models;
using QuickBar.Native;
using QuickBar.Services;

using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace QuickBar.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly TaskbarReaderService _taskbarReader;
    private readonly List<string> _blacklist = new();

    private sealed record ComboOption<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    internal SettingsWindow(SettingsService settingsService, TaskbarReaderService taskbarReader)
    {
        _settingsService = settingsService;
        _taskbarReader = taskbarReader;

        InitializeComponent();
        SourceInitialized += OnSourceInitialized;

        TriggerCombo.ItemsSource = new[]
        {
            new ComboOption<TriggerButton>("鼠标中键（按住移动，短按保留原功能）", TriggerButton.MiddleButton),
            new ComboOption<TriggerButton>("鼠标侧键 · 后退（XButton1，短按保留原功能）", TriggerButton.XButton1),
            new ComboOption<TriggerButton>("鼠标侧键 · 前进（XButton2，短按保留原功能）", TriggerButton.XButton2),
            new ComboOption<TriggerButton>("Alt + 鼠标中键（零冲突兜底）", TriggerButton.AltPlusMiddleButton)
        };

        NavModeCombo.ItemsSource = new[]
        {
            new ComboOption<NavigationMode>("二维模式（左右换应用，上下/滚轮选子窗口）", NavigationMode.TwoDimensional),
            new ComboOption<NavigationMode>("一维串联（左右依次走过全部子窗口）", NavigationMode.OneDimensionalChain)
        };

        MonitorScopeCombo.ItemsSource = new[]
        {
            new ComboOption<MultiMonitorScope>("所有显示器合并", MultiMonitorScope.AllMonitors),
            new ComboOption<MultiMonitorScope>("仅当前光标所在显示器", MultiMonitorScope.CurrentCursorMonitor)
        };

        DeadzoneSlider.ValueChanged += (_, _) => DeadzoneLabel.Text = $"{(int)DeadzoneSlider.Value} px";
        HStepSlider.ValueChanged += (_, _) => HStepLabel.Text = $"{(int)HStepSlider.Value} px";
        VStepSlider.ValueChanged += (_, _) => VStepLabel.Text = $"{(int)VStepSlider.Value} px";

        LoadFromSettings(_settingsService.Current);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int darkMode = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
    }

    private void LoadFromSettings(AppSettings s)
    {
        SelectComboValue(TriggerCombo, s.Trigger);
        SelectComboValue(NavModeCombo, s.NavigationMode);
        SelectComboValue(MonitorScopeCombo, s.MonitorScope);

        DeadzoneSlider.Value = s.DeadzonePx;
        HStepSlider.Value = s.HorizontalStepPx;
        VStepSlider.Value = s.VerticalStepPx;
        DeadzoneLabel.Text = $"{s.DeadzonePx} px";
        HStepLabel.Text = $"{s.HorizontalStepPx} px";
        VStepLabel.Text = $"{s.VerticalStepPx} px";

        PreserveAutoScrollCheck.IsChecked = s.PreserveMiddleButtonAutoScroll;
        WheelSubCheck.IsChecked = s.WheelSwitchesSubWindows;
        WrapAroundCheck.IsChecked = s.WrapAround;
        IncludePinnedCheck.IsChecked = s.IncludePinnedApps;
        CurrentDesktopCheck.IsChecked = s.CurrentVirtualDesktopOnly;
        DisableFullscreenCheck.IsChecked = s.DisableInFullscreen;
        StartWithWindowsCheck.IsChecked = s.StartWithWindows;

        _blacklist.Clear();
        _blacklist.AddRange(s.ProcessBlacklist);
        RefreshBlacklistBox();
    }

    private static void SelectComboValue<T>(System.Windows.Controls.ComboBox combo, T value)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboOption<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void RefreshBlacklistBox()
    {
        BlacklistBox.ItemsSource = null;
        BlacklistBox.ItemsSource = _blacklist.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void AddBlacklistProcess(string raw)
    {
        string normalized = AppSettings.NormalizeProcessName(raw);
        if (string.IsNullOrEmpty(normalized))
        {
            return;
        }

        if (!_blacklist.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _blacklist.Add(normalized);
            RefreshBlacklistBox();
        }
    }

    private void OnAddBlacklistClick(object sender, RoutedEventArgs e)
    {
        AddBlacklistProcess(BlacklistInput.Text);
        BlacklistInput.Clear();
    }

    private void OnBlacklistInputKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddBlacklistProcess(BlacklistInput.Text);
            BlacklistInput.Clear();
            e.Handled = true;
        }
    }

    private void OnRemoveBlacklistClick(object sender, RoutedEventArgs e)
    {
        if (BlacklistBox.SelectedItem is string selected)
        {
            _blacklist.RemoveAll(s => string.Equals(s, selected, StringComparison.OrdinalIgnoreCase));
            RefreshBlacklistBox();
        }
    }

    private void OnResetBlacklistClick(object sender, RoutedEventArgs e)
    {
        _blacklist.Clear();
        _blacklist.AddRange(AppSettings.CreateDefaultBlacklist());
        RefreshBlacklistBox();
    }

    private void OnPickRunningClick(object sender, RoutedEventArgs e)
    {
        List<string> procs = _taskbarReader.GetRunningWindowProcessNames();
        var menu = new ContextMenu
        {
            PlacementTarget = PickRunningButton,
            Placement = PlacementMode.Bottom
        };

        if (procs.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "未发现运行中的窗口进程", IsEnabled = false });
        }
        else
        {
            foreach (string proc in procs)
            {
                bool alreadyAdded = _blacklist.Contains(proc, StringComparer.OrdinalIgnoreCase);
                var item = new MenuItem
                {
                    Header = alreadyAdded ? $"{proc}（已在黑名单）" : proc,
                    IsEnabled = !alreadyAdded
                };
                item.Click += (_, _) => AddBlacklistProcess(proc);
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var updated = new AppSettings
        {
            Trigger = (TriggerCombo.SelectedItem as ComboOption<TriggerButton>)?.Value ?? TriggerButton.MiddleButton,
            NavigationMode = (NavModeCombo.SelectedItem as ComboOption<NavigationMode>)?.Value ?? NavigationMode.TwoDimensional,
            MonitorScope = (MonitorScopeCombo.SelectedItem as ComboOption<MultiMonitorScope>)?.Value ?? MultiMonitorScope.AllMonitors,
            DeadzonePx = (int)DeadzoneSlider.Value,
            HorizontalStepPx = (int)HStepSlider.Value,
            VerticalStepPx = (int)VStepSlider.Value,
            PreserveMiddleButtonAutoScroll = PreserveAutoScrollCheck.IsChecked == true,
            WheelSwitchesSubWindows = WheelSubCheck.IsChecked == true,
            WrapAround = WrapAroundCheck.IsChecked == true,
            IncludePinnedApps = IncludePinnedCheck.IsChecked == true,
            CurrentVirtualDesktopOnly = CurrentDesktopCheck.IsChecked == true,
            DisableInFullscreen = DisableFullscreenCheck.IsChecked == true,
            StartWithWindows = StartWithWindowsCheck.IsChecked == true,
            ProcessBlacklist = new List<string>(_blacklist)
        };

        _settingsService.Save(updated);
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
