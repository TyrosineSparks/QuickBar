using System.Windows.Threading;
using QuickBar.Models;
using QuickBar.UI;

namespace QuickBar.Services;

internal sealed class NavigationController : IDisposable
{
    private const int PrewarmDelayMs = 75;
    private const int StartupTrimDelayMs = 5000;
    private const int PostSessionTrimDelayMs = 8000;

    private readonly Dispatcher _dispatcher;
    private readonly SettingsService _settingsService;
    private readonly TaskbarReaderService _taskbarReader;
    private readonly WindowActivatorService _activator;
    private readonly NavigationEngine _engine;
    private readonly HighlightOverlayWindow _highlightWindow;
    private readonly ThumbnailPopupWindow _popupWindow;
    private readonly MouseHookService _hookService;
    private readonly MemoryTrimmer _memoryTrimmer;

    private bool _isPaused;
    private bool _isActive;
    private int _sessionGeneration;
    private CancellationTokenSource? _prewarmCts;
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
                ReleaseSessionState();
                HideOverlays();
                _memoryTrimmer.ScheduleTrim(PostSessionTrimDelayMs);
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
        _memoryTrimmer = new MemoryTrimmer(dispatcher, () => !_isActive);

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

    public bool Start()
    {
        bool installed = _hookService.Install();
        _memoryTrimmer.ScheduleTrim(StartupTrimDelayMs);
        return installed;
    }

    public void NotifyIdleTrimRequested(int delayMs = 2000)
    {
        if (!_isActive)
        {
            _memoryTrimmer.ScheduleTrim(delayMs);
        }
    }

    public void Dispose()
    {
        CancelPrewarm();
        ReleaseSessionState();
        _memoryTrimmer.Dispose();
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
        _memoryTrimmer.CancelPendingTrim();
        CancelPrewarm();

        int gen = ++_sessionGeneration;
        AppSettings snapshotSettings = _settingsService.Current.Clone();
        var cts = new CancellationTokenSource();
        _prewarmCts = cts;
        CancellationToken token = cts.Token;

        // Delay snapshot enumeration slightly so normal short middle-clicks and quick vertical
        // auto-scroll gestures incur zero EnumWindows / UIA COM allocations.
        _prewarmTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PrewarmDelayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || gen != _sessionGeneration)
                {
                    return new TaskbarSnapshot();
                }

                return _taskbarReader.CaptureSnapshot(snapshotSettings);
            }
            catch (OperationCanceledException)
            {
                return new TaskbarSnapshot();
            }
            catch
            {
                return new TaskbarSnapshot();
            }
        }, token);
    }

    private void OnPendingAborted()
    {
        _sessionGeneration++;
        CancelPrewarm();
        _isActive = false;
    }

    private async void OnActivated(int initialDx, int initialDy)
    {
        _memoryTrimmer.CancelPendingTrim();

        int gen = _sessionGeneration;
        AppSettings settings = _settingsService.Current.Clone();

        // If user crossed the deadzone before the delayed pre-warm started, cancel the delay
        // and immediately capture a snapshot on a background thread.
        Task<TaskbarSnapshot>? prewarm = _prewarmTask;
        bool needImmediateCapture = prewarm is null || prewarm.IsCanceled || (_prewarmCts is { IsCancellationRequested: false } && !prewarm.IsCompleted);

        TaskbarSnapshot snapshot;
        if (needImmediateCapture)
        {
            CancelPrewarm();
            snapshot = await Task.Run(() => _taskbarReader.CaptureSnapshot(settings));
        }
        else
        {
            try
            {
                snapshot = await prewarm!;
            }
            catch
            {
                snapshot = new TaskbarSnapshot();
            }
        }

        // Ignore if user already released or cancelled while snapshot was finishing.
        if (gen != _sessionGeneration)
        {
            return;
        }

        CancelPrewarm();
        _currentSnapshot = snapshot;
        if (snapshot.Items.Count == 0)
        {
            _isActive = false;
            _currentSnapshot = null;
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
        CancelPrewarm();

        if (!_isActive)
        {
            ReleaseSessionState();
            HideOverlays();
            return;
        }

        _isActive = false;
        TaskbarItem? item = _engine.CurrentItem;
        WindowEntry? win = _engine.CurrentWindow;
        IntPtr initialFg = _currentSnapshot?.ForegroundRootHwnd ?? IntPtr.Zero;

        ReleaseSessionState();
        HideOverlays();

        if (item is not null)
        {
            _dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                () => _activator.Activate(item, win, initialFg));
        }

        _memoryTrimmer.ScheduleTrim(PostSessionTrimDelayMs);
    }

    private void OnCancelled()
    {
        _sessionGeneration++;
        CancelPrewarm();
        _isActive = false;
        ReleaseSessionState();
        HideOverlays();
        _memoryTrimmer.ScheduleTrim(PostSessionTrimDelayMs);
    }

    private void CancelPrewarm()
    {
        if (_prewarmCts is not null)
        {
            try
            {
                _prewarmCts.Cancel();
            }
            catch
            {
                // Ignore if already disposed.
            }

            _prewarmCts.Dispose();
            _prewarmCts = null;
        }

        _prewarmTask = null;
    }

    private void ReleaseSessionState()
    {
        _currentSnapshot = null;
        _engine.Clear();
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

        // Lazily resolve icons only for what is actually rendered.
        if (item.Icon is null && item.Windows.Count > 0)
        {
            item.Icon = _taskbarReader.ResolveWindowIcon(item.Windows[0]);
        }

        foreach (WindowEntry win in item.Windows)
        {
            if (win.IsMinimized && win.Icon is null)
            {
                win.Icon = _taskbarReader.ResolveWindowIcon(win);
            }
        }

        if (useFallbackDock)
        {
            foreach (TaskbarItem dockItem in _engine.Items)
            {
                if (dockItem.Icon is null && dockItem.Windows.Count > 0)
                {
                    dockItem.Icon = _taskbarReader.ResolveWindowIcon(dockItem.Windows[0]);
                }
            }
        }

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
