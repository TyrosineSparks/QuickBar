using System.Threading;
using System.Windows;
using QuickBar.Services;

using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace QuickBar;

public partial class App : WpfApplication
{
    private const string MutexName = @"Local\QuickBar_SingleInstance_Mutex";

    private Mutex? _instanceMutex;
    private SettingsService? _settingsService;
    private TaskbarReaderService? _taskbarReader;
    private NavigationController? _controller;
    private TrayIconService? _trayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            WpfMessageBox.Show(
                "QuickBar 已在系统托盘中运行。",
                "QuickBar",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        _taskbarReader = new TaskbarReaderService();
        _controller = new NavigationController(Dispatcher, _settingsService, _taskbarReader);
        bool hookOk = _controller.Start();

        _trayIcon = new TrayIconService(
            _settingsService,
            _taskbarReader,
            _controller,
            () => Shutdown(),
            () => _controller.NotifyIdleTrimRequested(2000));
        _trayIcon.ShowStartupHint(hookOk);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _controller?.Dispose();
        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if mutex was not owned.
            }

            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
