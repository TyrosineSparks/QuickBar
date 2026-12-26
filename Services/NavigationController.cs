using System.Windows.Threading;
using QuickBar.Models;
using QuickBar.UI;

namespace QuickBar.Services;

internal sealed class NavigationController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SettingsService _settingsService;
    private readonly TaskbarReaderService _taskbarReader;
    private readonly WindowActivatorService _activator;
    private readonly NavigationEngine _engine;
    private readonly HighlightOverlayWindow _highlightWindow;
    private readonly ThumbnailPopupWindow _popupWindow;
    private readonly MouseHookService _hookService;

    private bool _isPaused;
    private bool _isActive;
    private int _sessionGeneration;
    private Task<TaskbarSnapshot>? _prewarmTask;
    private TaskbarSnapshot? _currentSnapshot;

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            if (_isPaused)
            {
                HideOverlays();
            }
        }
    }

    public NavigationController(
        Dispatcher dispatcher,
        SettingsService settingsService,
        TaskbarReaderService taskbarReader)
    {
        _dispatcher = dispatcher;
        _settingsService = settingsService;
        _taskbarReader = taskbarReader;
        _activator = new WindowActivatorService();
        _engine = new NavigationEngine();
        _highlightWindow = new HighlightOverlayWindow();
        _popupWindow = new ThumbnailPopupWindow();

        _hookService = new MouseHookService(
            dispatcher,
            () => _settingsService.Current,
            CanTrigger);

        _hookService.TriggerPressed += OnTriggerPressed;
        _hookService.PendingAborted += OnPendingAborted;
        _hookService.Activated += OnActivated;
        _hookService.DeltaMoved += OnDeltaMoved;
        _hookService.WheelScrolled += OnWheelScrolled;
        _hookService.Committed += OnCommitted;
        _hookService.Cancelled += OnCancelled;
    }

    public bool Start() => _hookService.Install();

    public void Dispose()
    {
        _hookService.Dispose();
        _highlightWindow.Close();
        _popupWindow.Close();
    }

    private bool CanTrigger()
    {
        if (_isPaused)
        {
            return false;
        }

        return !FullscreenDetector.IsBlocked(_settingsService.Current, out _);
    }

    private void OnTriggerPressed()
    {
        int gen = ++_sessionGeneration;
        AppSettings snapshotSettings = _settingsService.Current.Clone();

        _prewarmTask = Task.Run(() =>
        {
            try
            {
                return _taskbarReader.CaptureSnapshot(snapshotSettings);
            }
            catch
            {
                return new TaskbarSnapshot();
            }
        });

        _ = _prewarmTask.ContinueWith(_ =>
        {
            if (gen != _sessionGeneration)
            {
                return;
            }
        }, TaskScheduler.Default);
    }

    private void OnPendingAborted()
    {
        _sessionGeneration++;
        _prewarmTask = null;
        _isActive = false;
    }

    private async void OnActivated(int initialDx, int initialDy)
    {
        int gen = _sessionGeneration;
        Task<TaskbarSnapshot>? prewarm = _prewarmTask;
        AppSettings settings = _settingsService.Current;

        TaskbarSnapshot snapshot;
        if (prewarm is not null)
        {
            try
            {
                snapshot = await prewarm;
            }
            catch
            {
                snapshot = new TaskbarSnapshot();
            }
        }
        else
        {
            snapshot = await Task.Run(() => _taskbarReader.CaptureSnapshot(settings));
        }

        // Ignore if user already released or cancelled while snapshot was finishing.
        if (gen != _sessionGeneration)
        {
            return;
        }

        _currentSnapshot = snapshot;
        if (snapshot.Items.Count == 0)
        {
            _isActive = false;
            return;
        }

        _isActive = true;
        _engine.Initialize(snapshot.Items, snapshot.ForegroundRootHwnd);
        _engine.SeedInitialDelta(initialDx / 2, initialDy / 2, settings);
        RenderCurrentSelection();
    }

    private void OnDeltaMoved(int dx, int dy)
    {
        if (!_isActive)
        {
            return;
        }

        if (_engine.ApplyDelta(dx, dy, _settingsService.Current))
        {
            RenderCurrentSelection();
        }
    }

    private void OnWheelScrolled(int wheelDelta)
    {
        if (!_isActive)
        {
            return;
        }

        if (_engine.ApplyWheel(wheelDelta, _settingsService.Current))
        {
            RenderCurrentSelection();
        }
    }

    private void OnCommitted()
    {
        _sessionGeneration++;
        _prewarmTask = null;

        if (!_isActive)
        {
            HideOverlays();
            return;
        }

        _isActive = false;
        TaskbarItem? item = _engine.CurrentItem;
        WindowEntry? win = _engine.CurrentWindow;
        IntPtr initialFg = _currentSnapshot?.ForegroundRootHwnd ?? IntPtr.Zero;

        HideOverlays();

        if (item is not null)
        {
            _dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                () => _activator.Activate(item, win, initialFg));
        }
    }

    private void OnCancelled()
    {
        _sessionGeneration++;
        _prewarmTask = null;
        _isActive = false;
        HideOverlays();
    }

    private void RenderCurrentSelection()
    {
        TaskbarItem? item = _engine.CurrentItem;
        if (item is null || _currentSnapshot is null)
        {
            HideOverlays();
            return;
        }

        bool useFallbackDock = !_currentSnapshot.HasAnyValidTaskbarRects || item.TaskbarRectPx.IsEmpty;

        if (!useFallbackDock)
        {
            _highlightWindow.ShowAtPhysicalRect(item.TaskbarRectPx);
        }
        else
        {
            _highlightWindow.HideOverlay();
        }

        _popupWindow.ShowForSelection(
            _engine.Items,
            _engine.ItemIndex,
            _engine.SubIndex,
            _settingsService.Current.NavigationMode,
            _currentSnapshot.CursorMonitorHandle,
            useFallbackDock);
    }

    private void HideOverlays()
    {
        _highlightWindow.HideOverlay();
        _popupWindow.HidePopup();
    }
}
