using System.Windows.Media;

namespace QuickBar.Models;

public sealed class WindowEntry
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public uint ProcessId { get; init; }
    public string AppId { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public string FileDescription { get; init; } = string.Empty;
    public IntPtr MonitorHandle { get; init; }
    public bool IsMinimized { get; init; }
    public bool IsForeground { get; init; }
    public ImageSource? Icon { get; init; }
    public int ZOrder { get; init; }
}
