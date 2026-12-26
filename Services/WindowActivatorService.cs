using System.Runtime.InteropServices;
using System.Windows.Automation;
using QuickBar.Models;
using QuickBar.Native;

namespace QuickBar.Services;

internal sealed class WindowActivatorService
{
    public void Activate(TaskbarItem item, WindowEntry? selectedWindow, IntPtr initialForegroundHwnd)
    {
        if (item.IsPinnedOnly)
        {
            InvokeTaskbarButton(item.PinnedAutomationElement ?? item.TaskbarButtonElement, item.DisplayName);
            return;
        }

        if (selectedWindow is null || selectedWindow.Hwnd == IntPtr.Zero)
        {
            return;
        }

        IntPtr target = selectedWindow.Hwnd;
        if (!NativeMethods.IsWindow(target))
        {
            DiagLog.Info($"Activate skipped: hwnd 0x{target.ToInt64():X} no longer valid ({selectedWindow.ProcessName})");
            return;
        }

        bool isMinimized = NativeMethods.IsIconic(target);
        if (target == initialForegroundHwnd && !isMinimized)
        {
            return;
        }

        // Stage 1: Restore/Show + SwitchToThisWindow + AttachThreadInput + SetForegroundWindow
        NativeMethods.ShowWindow(target, isMinimized ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOW);
        NativeMethods.SwitchToThisWindow(target, true);
        TryAttachAndFocus(target);

        _ = FinishActivationWithFallbacksAsync(item, selectedWindow, target);
    }

    internal static (int AbsX, int AbsY) ComputeVirtualDesktopAbsoluteCoords(
        int pxX,
        int pxY,
        int vLeft,
        int vTop,
        int vWidth,
        int vHeight)
    {
        if (vWidth <= 1 || vHeight <= 1)
        {
            return (0, 0);
        }

        int normX = (int)Math.Round(((pxX - vLeft) * 65535.0) / (vWidth - 1));
        int normY = (int)Math.Round(((pxY - vTop) * 65535.0) / (vHeight - 1));
        return (Math.Clamp(normX, 0, 65535), Math.Clamp(normY, 0, 65535));
    }

    private static async Task FinishActivationWithFallbacksAsync(
        TaskbarItem item,
        WindowEntry selectedWindow,
        IntPtr target)
    {
        try
        {
            await Task.Delay(45);
            if (IsProcessOrWindowActive(target, selectedWindow.ProcessId))
            {
                DiagLog.Info($"Activate stage1 ok: {selectedWindow.ProcessName} (0x{target.ToInt64():X})");
                return;
            }

            // Stage 2: Topmost pulse (bypasses stubborn z-order without injecting synthetic keys)
            NativeMethods.SetWindowPos(
                target,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            NativeMethods.SetWindowPos(
                target,
                NativeMethods.HWND_NOTOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            TryAttachAndFocus(target);

            await Task.Delay(45);
            if (IsProcessOrWindowActive(target, selectedWindow.ProcessId))
            {
                DiagLog.Info($"Activate stage2 (topmost pulse) ok: {selectedWindow.ProcessName} (0x{target.ToInt64():X})");
                return;
            }

            // Stage 3: Click the real Windows taskbar icon (explorer.exe handles elevated/UIPI apps like UU)
            if (item.Windows.Count == 1)
            {
                if (!item.TaskbarRectPx.IsEmpty)
                {
                    DiagLog.Info($"Activate stage3 (taskbar click fallback): {selectedWindow.ProcessName} rect=({item.TaskbarRectPx.Left},{item.TaskbarRectPx.Top},{item.TaskbarRectPx.Right},{item.TaskbarRectPx.Bottom})");
                    bool hasSaved = NativeMethods.GetCursorPos(out NativeMethods.POINT savedPt);
                    SendTaskbarLeftClick(item.TaskbarRectPx.CenterX, item.TaskbarRectPx.CenterY);
                    await Task.Delay(35);
                    if (hasSaved)
                    {
                        NativeMethods.SetCursorPos(savedPt.X, savedPt.Y);
                    }

                    await Task.Delay(40);
                    bool ok = IsProcessOrWindowActive(target, selectedWindow.ProcessId);
                    DiagLog.Info($"Activate stage3 result: {selectedWindow.ProcessName} ok={ok} fgNow=0x{NativeMethods.GetForegroundWindow().ToInt64():X}");
                    return;
                }

                if (item.TaskbarButtonElement is not null)
                {
                    DiagLog.Info($"Activate stage3b (UIA taskbar button fallback): {selectedWindow.ProcessName} (0x{target.ToInt64():X})");
                    InvokeTaskbarButton(item.TaskbarButtonElement, selectedWindow.ProcessName);
                    return;
                }
            }

            DiagLog.Info($"Activate failed: {selectedWindow.ProcessName} (0x{target.ToInt64():X}), fgNow=0x{NativeMethods.GetForegroundWindow().ToInt64():X}");
        }
        catch (Exception ex)
        {
            DiagLog.Info($"Activate fallback exception ({selectedWindow.ProcessName}): {ex.Message}");
        }
    }

    private static bool IsProcessOrWindowActive(IntPtr target, uint targetPid)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return false;
        }

        if (fg == target)
        {
            return true;
        }

        if (NativeMethods.GetAncestor(fg, NativeMethods.GA_ROOTOWNER) == target)
        {
            return true;
        }

        if (targetPid != 0 && !NativeMethods.IsIconic(target))
        {
            NativeMethods.GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == targetPid)
            {
                return true;
            }
        }

        return false;
    }

    private static void SendTaskbarLeftClick(int pxX, int pxY)
    {
        int vLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vWidth = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vHeight = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        (int absX, int absY) = ComputeVirtualDesktopAbsoluteCoords(pxX, pxY, vLeft, vTop, vWidth, vHeight);

        uint moveFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK;

        NativeMethods.INPUT[] inputs =
        {
            new()
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = moveFlags,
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
                        dx = absX,
                        dy = absY,
                        dwFlags = NativeMethods.MOUSEEVENTF_LEFTDOWN,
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
                        dx = absX,
                        dy = absY,
                        dwFlags = NativeMethods.MOUSEEVENTF_LEFTUP,
                        dwExtraInfo = NativeMethods.MagicReplayTag
                    }
                }
            }
        };

        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void TryAttachAndFocus(IntPtr target)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint currentThread = NativeMethods.GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        uint targetThread = NativeMethods.GetWindowThreadProcessId(target, out _);

        bool attachedFg = false;
        bool attachedTarget = false;

        try
        {
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);

            if (fgThread != 0 && fgThread != currentThread)
            {
                attachedFg = NativeMethods.AttachThreadInput(currentThread, fgThread, true);
            }

            if (targetThread != 0 && targetThread != currentThread && targetThread != fgThread)
            {
                attachedTarget = NativeMethods.AttachThreadInput(currentThread, targetThread, true);
            }

            NativeMethods.BringWindowToTop(target);
            NativeMethods.SetForegroundWindow(target);
        }
        finally
        {
            if (attachedTarget)
            {
                NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            }

            if (attachedFg)
            {
                NativeMethods.AttachThreadInput(currentThread, fgThread, false);
            }
        }
    }

    private static void InvokeTaskbarButton(AutomationElement? element, string label)
    {
        if (element is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out object? patternObj) &&
                    patternObj is InvokePattern invoke)
                {
                    invoke.Invoke();
                }
            }
            catch (Exception ex)
            {
                DiagLog.Info($"UIA invoke failed ({label}): {ex.Message}");
            }
        });
    }
}
