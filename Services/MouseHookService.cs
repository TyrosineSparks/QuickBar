using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using QuickBar.Models;
using QuickBar.Native;

namespace QuickBar.Services;

internal sealed class MouseHookService : IDisposable
{
    private enum HookState
    {
        Idle,
        Pending,
        Active,
        Passthrough,
        Cancelled
    }

    private const int SafeEdgeMarginPx = 128;
    private const double VerticalAutoScrollRatio = 1.25;

    private readonly Dispatcher _dispatcher;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<bool> _canTrigger;

    private readonly NativeMethods.LowLevelMouseProc _mouseProc;
    private readonly NativeMethods.LowLevelKeyboardProc _keyboardProc;

    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;

    private HookState _state = HookState.Idle;
    private TriggerButton _activeTrigger = TriggerButton.MiddleButton;
    private NativeMethods.POINT _pressPt;
    private NativeMethods.POINT _anchorPt;
    private NativeMethods.POINT _originalCursorPt;
    private bool _cursorNudged;
    private bool _swallowNextRButtonUp;
    private bool _disposed;

    // Coalesce high-polling-rate (e.g. 1000Hz) WM_MOUSEMOVE deltas onto the UI thread.
    private int _queuedDx;
    private int _queuedDy;
    private int _moveDispatchPending;

    // Guards against a replayed DOWN firing after a super-fast physical UP already arrived.
    private volatile int _passthroughGeneration;

    public event Action? TriggerPressed;
    public event Action? PendingAborted;
    public event Action<int, int>? Activated;
    public event Action<int, int>? DeltaMoved;
    public event Action<int>? WheelScrolled;
    public event Action? Committed;
    public event Action? Cancelled;

    public MouseHookService(
        Dispatcher dispatcher,
        Func<AppSettings> getSettings,
        Func<bool> canTrigger)
    {
        _dispatcher = dispatcher;
        _getSettings = getSettings;
        _canTrigger = canTrigger;
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
    }

    internal static bool ShouldPassthroughForVerticalScroll(int dx, int dy, AppSettings settings)
    {
        if (!settings.PreserveMiddleButtonAutoScroll || settings.Trigger != TriggerButton.MiddleButton)
        {
            return false;
        }

        return Math.Abs(dy) > Math.Abs(dx) * VerticalAutoScrollRatio;
    }

    public bool Install()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            return true;
        }

        using Process currentProcess = Process.GetCurrentProcess();
        using ProcessModule? module = currentProcess.MainModule;
        IntPtr hMod = NativeMethods.GetModuleHandle(module?.ModuleName);

        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        DiagLog.Info($"Hooks installed: mouse={_mouseHook != IntPtr.Zero}, keyboard={_keyboardHook != IntPtr.Zero}");
        return _mouseHook != IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _passthroughGeneration++;
        RestoreCursorIfNudged();
        _state = HookState.Idle;
        ResetQueuedDeltas();

        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        try
        {
            return ProcessMouseMessage(nCode, wParam, lParam, wParam.ToInt32(), Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam));
        }
        catch (Exception ex)
        {
            DiagLog.Info($"[ERROR] MouseHookCallback: {ex.GetType().Name}: {ex.Message}");
            _passthroughGeneration++;
            _state = HookState.Idle;
            _swallowNextRButtonUp = false;
            ResetQueuedDeltas();
            RestoreCursorIfNudged();
            _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Cancelled?.Invoke());
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
    }

    private IntPtr ProcessMouseMessage(int nCode, IntPtr wParam, IntPtr lParam, int msg, NativeMethods.MSLLHOOKSTRUCT msll)
    {
        // Always pass through our own replayed clicks/downs.
        if (msll.dwExtraInfo == NativeMethods.MagicReplayTag)
        {
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        AppSettings settings = _getSettings();

        switch (_state)
        {
            case HookState.Idle:
                if (IsTriggerDownMessage(msg, msll, settings.Trigger))
                {
                    if (settings.Trigger == TriggerButton.AltPlusMiddleButton && !IsAltPressed())
                    {
                        break;
                    }

                    if (!_canTrigger())
                    {
                        break;
                    }

                    _activeTrigger = settings.Trigger;
                    _pressPt = msll.pt;
                    _cursorNudged = false;
                    _swallowNextRButtonUp = false;
                    ResetQueuedDeltas();
                    _state = HookState.Pending;
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () => TriggerPressed?.Invoke());
                    return new IntPtr(1);
                }
                break;

            case HookState.Pending:
                if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN)
                {
                    // Safety escape: never swallow normal clicks if user pressed another button.
                    DiagLog.Info($"[WATCHDOG] Pending reset by msg=0x{msg:X}");
                    _state = HookState.Idle;
                    ResetQueuedDeltas();
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () => PendingAborted?.Invoke());
                    break;
                }

                if (msg == NativeMethods.WM_MOUSEMOVE)
                {
                    if ((msll.flags & NativeMethods.LLMHF_INJECTED) != 0)
                    {
                        break;
                    }

                    int dx = msll.pt.X - _pressPt.X;
                    int dy = msll.pt.Y - _pressPt.Y;
                    int deadzone = Math.Max(4, settings.DeadzonePx);
                    if ((dx * dx) + (dy * dy) >= deadzone * deadzone)
                    {
                        if (ShouldPassthroughForVerticalScroll(dx, dy, settings))
                        {
                            TriggerButton passthroughBtn = _activeTrigger;
                            int gen = ++_passthroughGeneration;
                            _state = HookState.Passthrough;
                            DiagLog.Info($"Pending -> Passthrough (vertical scroll dx={dx}, dy={dy})");
                            _dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                            {
                                PendingAborted?.Invoke();
                                if (gen == _passthroughGeneration && _state == HookState.Passthrough)
                                {
                                    ReplayMouseDown(passthroughBtn);
                                }
                            });
                            break;
                        }

                        _state = HookState.Active;
                        ResetQueuedDeltas();
                        CaptureAnchorAndNudgeIfNeeded();
                        int initDx = dx;
                        int initDy = dy;
                        DiagLog.Info($"Pending -> Active (dx={dx}, dy={dy}, trigger={_activeTrigger})");
                        _dispatcher.BeginInvoke(DispatcherPriority.Input, () => Activated?.Invoke(initDx, initDy));
                        return new IntPtr(1);
                    }

                    // Within deadzone: let cursor move naturally until activation threshold is crossed.
                    break;
                }

                if (IsTriggerUpMessage(msg, msll, _activeTrigger))
                {
                    TriggerButton replayTrigger = _activeTrigger;
                    _state = HookState.Idle;
                    DiagLog.Info($"Pending -> Idle (short click replay {replayTrigger})");
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        PendingAborted?.Invoke();
                        ReplayClick(replayTrigger);
                    });
                    return new IntPtr(1);
                }
                break;

            case HookState.Passthrough:
                if (IsTriggerUpMessage(msg, msll, _activeTrigger))
                {
                    _passthroughGeneration++;
                    _state = HookState.Idle;
                    DiagLog.Info("Passthrough -> Idle (trigger up passed through)");
                }
                else if (msg == NativeMethods.WM_LBUTTONDOWN)
                {
                    _passthroughGeneration++;
                    _state = HookState.Idle;
                    DiagLog.Info("[WATCHDOG] Passthrough reset by WM_LBUTTONDOWN");
                }
                break;

            case HookState.Active:
                if (msg == NativeMethods.WM_LBUTTONDOWN)
                {
                    // Anti-lockout safety: if trigger UP was ever dropped (e.g. elevated window / driver quirk),
                    // a left click immediately frees QuickBar and passes the click through.
                    DiagLog.Info("[WATCHDOG] Active force-reset by WM_LBUTTONDOWN");
                    _state = HookState.Idle;
                    _swallowNextRButtonUp = false;
                    ResetQueuedDeltas();
                    RestoreCursorIfNudged();
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Cancelled?.Invoke());
                    break;
                }

                if (msg == NativeMethods.WM_MOUSEMOVE)
                {
                    if ((msll.flags & NativeMethods.LLMHF_INJECTED) != 0)
                    {
                        break;
                    }

                    int dx = msll.pt.X - _anchorPt.X;
                    int dy = msll.pt.Y - _anchorPt.Y;
                    if (dx != 0 || dy != 0)
                    {
                        QueueDeltaMove(dx, dy);
                    }

                    return new IntPtr(1);
                }

                if (msg == NativeMethods.WM_MOUSEWHEEL)
                {
                    short wheelDelta = unchecked((short)((msll.mouseData >> 16) & 0xFFFF));
                    int delta = wheelDelta;
                    _dispatcher.BeginInvoke(DispatcherPriority.Input, () => WheelScrolled?.Invoke(delta));
                    return new IntPtr(1);
                }

                if (msg == NativeMethods.WM_RBUTTONDOWN)
                {
                    _state = HookState.Cancelled;
                    _swallowNextRButtonUp = true;
                    ResetQueuedDeltas();
                    RestoreCursorIfNudged();
                    DiagLog.Info("Active -> Cancelled (right click)");
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Cancelled?.Invoke());
                    return new IntPtr(1);
                }

                if (IsTriggerUpMessage(msg, msll, _activeTrigger))
                {
                    _state = HookState.Idle;
                    ResetQueuedDeltas();
                    RestoreCursorIfNudged();
                    DiagLog.Info("Active -> Idle (committed)");
                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Committed?.Invoke());
                    return new IntPtr(1);
                }
                break;

            case HookState.Cancelled:
                if (msg == NativeMethods.WM_RBUTTONUP && _swallowNextRButtonUp)
                {
                    _swallowNextRButtonUp = false;
                    return new IntPtr(1);
                }

                if (msg == NativeMethods.WM_LBUTTONDOWN)
                {
                    DiagLog.Info("[WATCHDOG] Cancelled force-reset by WM_LBUTTONDOWN");
                    _state = HookState.Idle;
                    _swallowNextRButtonUp = false;
                    break;
                }

                if (IsTriggerUpMessage(msg, msll, _activeTrigger))
                {
                    _state = HookState.Idle;
                    _swallowNextRButtonUp = false;
                    DiagLog.Info("Cancelled -> Idle");
                    return new IntPtr(1);
                }
                break;
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _state == HookState.Active)
        {
            try
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
                {
                    NativeMethods.KBDLLHOOKSTRUCT kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    if (kb.vkCode == NativeMethods.VK_ESCAPE)
                    {
                        _state = HookState.Cancelled;
                        _swallowNextRButtonUp = false;
                        ResetQueuedDeltas();
                        RestoreCursorIfNudged();
                        DiagLog.Info("Active -> Cancelled (Escape)");
                        _dispatcher.BeginInvoke(DispatcherPriority.Send, () => Cancelled?.Invoke());
                        return new IntPtr(1);
                    }
                }
            }
            catch (Exception ex)
            {
                DiagLog.Info($"[ERROR] KeyboardHookCallback: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void QueueDeltaMove(int dx, int dy)
    {
        Interlocked.Add(ref _queuedDx, dx);
        Interlocked.Add(ref _queuedDy, dy);

        if (Interlocked.CompareExchange(ref _moveDispatchPending, 1, 0) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Input, FlushQueuedDeltas);
        }
    }

    private void FlushQueuedDeltas()
    {
        int dx = Interlocked.Exchange(ref _queuedDx, 0);
        int dy = Interlocked.Exchange(ref _queuedDy, 0);
        Interlocked.Exchange(ref _moveDispatchPending, 0);

        if (_state == HookState.Active && (dx != 0 || dy != 0))
        {
            DeltaMoved?.Invoke(dx, dy);
        }
    }

    private void ResetQueuedDeltas()
    {
        Interlocked.Exchange(ref _queuedDx, 0);
        Interlocked.Exchange(ref _queuedDy, 0);
        Interlocked.Exchange(ref _moveDispatchPending, 0);
    }

    private void CaptureAnchorAndNudgeIfNeeded()
    {
        if (!NativeMethods.GetCursorPos(out _originalCursorPt))
        {
            _originalCursorPt = _pressPt;
        }

        int vLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vWidth = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vHeight = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        int vRight = vLeft + vWidth;
        int vBottom = vTop + vHeight;

        int marginX = Math.Min(SafeEdgeMarginPx, Math.Max(0, vWidth / 4));
        int marginY = Math.Min(SafeEdgeMarginPx, Math.Max(0, vHeight / 4));

        var safe = new NativeMethods.POINT
        {
            X = Math.Clamp(_originalCursorPt.X, vLeft + marginX, vRight - marginX - 1),
            Y = Math.Clamp(_originalCursorPt.Y, vTop + marginY, vBottom - marginY - 1)
        };

        if (safe.X != _originalCursorPt.X || safe.Y != _originalCursorPt.Y)
        {
            _anchorPt = safe;
            _cursorNudged = true;
            NativeMethods.SetCursorPos(safe.X, safe.Y);
        }
        else
        {
            _anchorPt = _originalCursorPt;
            _cursorNudged = false;
        }
    }

    private void RestoreCursorIfNudged()
    {
        if (_cursorNudged)
        {
            _cursorNudged = false;
            NativeMethods.SetCursorPos(_originalCursorPt.X, _originalCursorPt.Y);
        }
    }

    private static bool IsAltPressed()
        => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;

    private static bool IsTriggerDownMessage(int msg, NativeMethods.MSLLHOOKSTRUCT msll, TriggerButton trigger)
    {
        return trigger switch
        {
            TriggerButton.MiddleButton or TriggerButton.AltPlusMiddleButton
                => msg == NativeMethods.WM_MBUTTONDOWN,
            TriggerButton.XButton1
                => msg == NativeMethods.WM_XBUTTONDOWN && GetXButton(msll.mouseData) == NativeMethods.XBUTTON1,
            TriggerButton.XButton2
                => msg == NativeMethods.WM_XBUTTONDOWN && GetXButton(msll.mouseData) == NativeMethods.XBUTTON2,
            _ => false
        };
    }

    private static bool IsTriggerUpMessage(int msg, NativeMethods.MSLLHOOKSTRUCT msll, TriggerButton trigger)
    {
        return trigger switch
        {
            TriggerButton.MiddleButton or TriggerButton.AltPlusMiddleButton
                => msg == NativeMethods.WM_MBUTTONUP,
            TriggerButton.XButton1
                => msg == NativeMethods.WM_XBUTTONUP && GetXButton(msll.mouseData) == NativeMethods.XBUTTON1,
            TriggerButton.XButton2
                => msg == NativeMethods.WM_XBUTTONUP && GetXButton(msll.mouseData) == NativeMethods.XBUTTON2,
            _ => false
        };
    }

    private static uint GetXButton(uint mouseData) => (mouseData >> 16) & 0xFFFF;

    private static bool TryGetMouseFlags(TriggerButton trigger, out uint downFlag, out uint upFlag, out uint mouseData)
    {
        mouseData = 0;
        switch (trigger)
        {
            case TriggerButton.MiddleButton:
            case TriggerButton.AltPlusMiddleButton:
                downFlag = NativeMethods.MOUSEEVENTF_MIDDLEDOWN;
                upFlag = NativeMethods.MOUSEEVENTF_MIDDLEUP;
                return true;
            case TriggerButton.XButton1:
                downFlag = NativeMethods.MOUSEEVENTF_XDOWN;
                upFlag = NativeMethods.MOUSEEVENTF_XUP;
                mouseData = NativeMethods.XBUTTON1;
                return true;
            case TriggerButton.XButton2:
                downFlag = NativeMethods.MOUSEEVENTF_XDOWN;
                upFlag = NativeMethods.MOUSEEVENTF_XUP;
                mouseData = NativeMethods.XBUTTON2;
                return true;
            default:
                downFlag = 0;
                upFlag = 0;
                return false;
        }
    }

    private static void ReplayMouseDown(TriggerButton trigger)
    {
        if (!TryGetMouseFlags(trigger, out uint downFlag, out _, out uint mouseData))
        {
            return;
        }

        NativeMethods.INPUT[] inputs =
        {
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dwFlags = downFlag,
                        mouseData = mouseData,
                        dwExtraInfo = NativeMethods.MagicReplayTag
                    }
                }
            }
        };

        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void ReplayClick(TriggerButton trigger)
    {
        if (!TryGetMouseFlags(trigger, out uint downFlag, out uint upFlag, out uint mouseData))
        {
            return;
        }

        NativeMethods.INPUT[] inputs =
        {
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dwFlags = downFlag,
                        mouseData = mouseData,
                        dwExtraInfo = NativeMethods.MagicReplayTag
                    }
                }
            },
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dwFlags = upFlag,
                        mouseData = mouseData,
                        dwExtraInfo = NativeMethods.MagicReplayTag
                    }
                }
            }
        };

        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
