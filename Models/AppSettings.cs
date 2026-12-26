namespace QuickBar.Models;

public enum TriggerButton
{
    MiddleButton,
    XButton1,
    XButton2,
    AltPlusMiddleButton
}

public enum NavigationMode
{
    TwoDimensional,
    OneDimensionalChain
}

public enum MultiMonitorScope
{
    AllMonitors,
    CurrentCursorMonitor
}

public sealed class AppSettings
{
    public TriggerButton Trigger { get; set; } = TriggerButton.MiddleButton;
    public NavigationMode NavigationMode { get; set; } = NavigationMode.OneDimensionalChain;
    public bool PreserveMiddleButtonAutoScroll { get; set; } = true;
    public int DeadzonePx { get; set; } = 20;
    public int HorizontalStepPx { get; set; } = 180;
    public int VerticalStepPx { get; set; } = 180;
    public bool WheelSwitchesSubWindows { get; set; } = true;
    public bool WrapAround { get; set; } = false;
    public bool IncludePinnedApps { get; set; } = false;
    public bool CurrentVirtualDesktopOnly { get; set; } = true;
    public MultiMonitorScope MonitorScope { get; set; } = MultiMonitorScope.CurrentCursorMonitor;
    public bool DisableInFullscreen { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public List<string> ProcessBlacklist { get; set; } = CreateDefaultBlacklist();

    public static List<string> CreateDefaultBlacklist() => new()
    {
        "blender",
        "godot",
        "godot.windows.editor.x86_64",
        "fl64",
        "fl",
        "photoshop",
        "krita",
        "figma",
        "maya",
        "houdini",
        "cinema 4d",
        "zbrush"
    };

    public AppSettings Clone()
    {
        return new AppSettings
        {
            Trigger = Trigger,
            NavigationMode = NavigationMode,
            PreserveMiddleButtonAutoScroll = PreserveMiddleButtonAutoScroll,
            DeadzonePx = DeadzonePx,
            HorizontalStepPx = HorizontalStepPx,
            VerticalStepPx = VerticalStepPx,
            WheelSwitchesSubWindows = WheelSwitchesSubWindows,
            WrapAround = WrapAround,
            IncludePinnedApps = IncludePinnedApps,
            CurrentVirtualDesktopOnly = CurrentVirtualDesktopOnly,
            MonitorScope = MonitorScope,
            DisableInFullscreen = DisableInFullscreen,
            StartWithWindows = StartWithWindows,
            ProcessBlacklist = new List<string>(ProcessBlacklist)
        };
    }

    public void Normalize()
    {
        DeadzonePx = Math.Clamp(DeadzonePx, 4, 80);
        HorizontalStepPx = Math.Clamp(HorizontalStepPx, 16, 300);
        VerticalStepPx = Math.Clamp(VerticalStepPx, 16, 300);
        ProcessBlacklist ??= CreateDefaultBlacklist();
        ProcessBlacklist = ProcessBlacklist
            .Select(NormalizeProcessName)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string trimmed = name.Trim().ToLowerInvariant();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed;
    }
}
