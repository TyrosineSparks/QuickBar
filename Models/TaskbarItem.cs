using System.Windows.Automation;
using System.Windows.Media;

namespace QuickBar.Models;

public readonly record struct RectInt(int Left, int Top, int Right, int Bottom)
{
    public static readonly RectInt Empty = new(0, 0, 0, 0);

    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static RectInt FromXYWH(int x, int y, int width, int height)
        => new(x, y, x + Math.Max(0, width), y + Math.Max(0, height));
}

public sealed class TaskbarItem
{
    public string AppId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public RectInt TaskbarRectPx { get; init; } = RectInt.Empty;
    public IntPtr TaskbarMonitorHandle { get; init; }
    public bool IsPinnedOnly { get; init; }
    public ImageSource? Icon { get; init; }
    public List<WindowEntry> Windows { get; init; } = new();
    public AutomationElement? PinnedAutomationElement { get; init; }
    public AutomationElement? TaskbarButtonElement { get; init; }
}
