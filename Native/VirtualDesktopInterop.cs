using System.Runtime.InteropServices;

namespace QuickBar.Native;

internal sealed class VirtualDesktopInterop
{
    private static readonly Guid ClsidVirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    private interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private readonly IVirtualDesktopManager? _manager;

    public VirtualDesktopInterop()
    {
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidVirtualDesktopManager);
            if (type is not null)
            {
                _manager = Activator.CreateInstance(type) as IVirtualDesktopManager;
            }
        }
        catch
        {
            _manager = null;
        }
    }

    public bool IsWindowOnCurrentVirtualDesktop(IntPtr hwnd)
    {
        if (_manager is null || hwnd == IntPtr.Zero)
        {
            return true;
        }

        try
        {
            int hr = _manager.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent);
            return hr == 0 ? onCurrent : true;
        }
        catch
        {
            return true;
        }
    }
}
