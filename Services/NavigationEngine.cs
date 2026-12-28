using QuickBar.Models;

namespace QuickBar.Services;

internal sealed class NavigationEngine
{
    private const double AxisDominanceRatio = 1.4;

    private double _accumX;
    private double _accumY;

    public IReadOnlyList<TaskbarItem> Items { get; private set; } = Array.Empty<TaskbarItem>();
    public int ItemIndex { get; private set; }
    public int SubIndex { get; private set; }
    public int InitialItemIndex { get; private set; }
    public int InitialSubIndex { get; private set; }
    public double AccumX => _accumX;
    public double AccumY => _accumY;

    public TaskbarItem? CurrentItem
        => Items.Count > 0 && ItemIndex >= 0 && ItemIndex < Items.Count
            ? Items[ItemIndex]
            : null;

    public WindowEntry? CurrentWindow
    {
        get
        {
            TaskbarItem? item = CurrentItem;
            if (item is null || item.Windows.Count == 0)
            {
                return null;
            }

            int idx = Math.Clamp(SubIndex, 0, item.Windows.Count - 1);
            return item.Windows[idx];
        }
    }

    public void Initialize(IReadOnlyList<TaskbarItem> items, IntPtr foregroundRootHwnd)
    {
        Items = items;
        _accumX = 0;
        _accumY = 0;
        ItemIndex = 0;
        SubIndex = 0;

        if (items.Count > 0 && foregroundRootHwnd != IntPtr.Zero)
        {
            for (int i = 0; i < items.Count; i++)
            {
                int foundSub = items[i].Windows.FindIndex(w => w.Hwnd == foregroundRootHwnd);
                if (foundSub >= 0)
                {
                    ItemIndex = i;
                    SubIndex = foundSub;
                    break;
                }
            }
        }

        InitialItemIndex = ItemIndex;
        InitialSubIndex = SubIndex;
    }

    public void Clear()
    {
        Items = Array.Empty<TaskbarItem>();
        ItemIndex = 0;
        SubIndex = 0;
        InitialItemIndex = 0;
        InitialSubIndex = 0;
        _accumX = 0;
        _accumY = 0;
    }

    public void SeedInitialDelta(int dx, int dy, AppSettings settings)
    {
        int maxH = Math.Max(0, settings.HorizontalStepPx - 1);
        int maxV = Math.Max(0, settings.VerticalStepPx - 1);
        _accumX = Math.Clamp(dx, -maxH, maxH);
        _accumY = Math.Clamp(dy, -maxV, maxV);
    }

    public bool ApplyDelta(int dx, int dy, AppSettings settings)
    {
        if (Items.Count == 0)
        {
            return false;
        }

        int prevItem = ItemIndex;
        int prevSub = SubIndex;

        if (settings.NavigationMode == NavigationMode.TwoDimensional)
        {
            ApplyTwoDimensionalDelta(dx, dy, settings);
        }
        else
        {
            ApplyOneDimensionalDelta(dx, settings);
        }

        return ItemIndex != prevItem || SubIndex != prevSub;
    }

    public bool ApplyWheel(int wheelDelta, AppSettings settings)
    {
        if (Items.Count == 0 || wheelDelta == 0)
        {
            return false;
        }

        int steps = wheelDelta > 0 ? 1 : -1;
        int prevItem = ItemIndex;
        int prevSub = SubIndex;

        if (settings.NavigationMode == NavigationMode.TwoDimensional)
        {
            if (!settings.WheelSwitchesSubWindows)
            {
                return false;
            }

            TaskbarItem? item = CurrentItem;
            if (item is null || item.Windows.Count <= 1)
            {
                return false;
            }

            SubIndex = StepIndex(SubIndex, steps, item.Windows.Count, settings.WrapAround);
        }
        else
        {
            // In 1D chain mode, wheel up moves backward/left or forward/right? Keep natural: wheel up = previous, wheel down = next.
            StepOneDimensional(-steps, settings.WrapAround);
        }

        return ItemIndex != prevItem || SubIndex != prevSub;
    }

    private void ApplyTwoDimensionalDelta(int dx, int dy, AppSettings settings)
    {
        TaskbarItem current = Items[ItemIndex];
        bool hasSubWindows = current.Windows.Count > 1;

        bool applyX = true;
        bool applyY = hasSubWindows;

        if (hasSubWindows)
        {
            int absX = Math.Abs(dx);
            int absY = Math.Abs(dy);
            if (absX > absY * AxisDominanceRatio)
            {
                applyY = false;
            }
            else if (absY > absX * AxisDominanceRatio)
            {
                applyX = false;
            }
        }
        else
        {
            _accumY = 0;
        }

        int hStep = Math.Max(1, settings.HorizontalStepPx);
        int vStep = Math.Max(1, settings.VerticalStepPx);

        if (applyX)
        {
            _accumX += dx;
            int moveX = ConsumeSteps(ref _accumX, hStep);
            if (moveX != 0)
            {
                int nextItem = StepIndex(ItemIndex, moveX, Items.Count, settings.WrapAround);
                if (nextItem != ItemIndex)
                {
                    ItemIndex = nextItem;
                    SubIndex = 0;
                    _accumY = 0;
                    return;
                }

                // Clamped at boundary: clear residual momentum in blocked direction for instant reversal.
                _accumX = 0;
            }
        }

        if (applyY && current.Windows.Count > 1)
        {
            _accumY += dy;
            // Moving UP (negative dy) increments SubIndex toward upper cards; moving DOWN decrements.
            int moveDown = ConsumeSteps(ref _accumY, vStep);
            if (moveDown != 0)
            {
                int nextSub = StepIndex(SubIndex, -moveDown, current.Windows.Count, settings.WrapAround);
                if (nextSub == SubIndex)
                {
                    _accumY = 0;
                }
                else
                {
                    SubIndex = nextSub;
                }
            }
        }
    }

    private void ApplyOneDimensionalDelta(int dx, AppSettings settings)
    {
        int hStep = Math.Max(1, settings.HorizontalStepPx);
        _accumX += dx;
        int steps = ConsumeSteps(ref _accumX, hStep);
        if (steps != 0)
        {
            bool clamped = StepOneDimensional(steps, settings.WrapAround);
            if (clamped)
            {
                _accumX = 0;
            }
        }
    }

    private bool StepOneDimensional(int steps, bool wrapAround)
    {
        int remaining = Math.Abs(steps);
        int direction = steps > 0 ? 1 : -1;

        while (remaining > 0)
        {
            remaining--;
            int subCount = Math.Max(1, Items[ItemIndex].Windows.Count);

            if (direction > 0)
            {
                if (SubIndex + 1 < subCount)
                {
                    SubIndex++;
                }
                else if (ItemIndex + 1 < Items.Count)
                {
                    ItemIndex++;
                    SubIndex = 0;
                }
                else if (wrapAround)
                {
                    ItemIndex = 0;
                    SubIndex = 0;
                }
                else
                {
                    return true;
                }
            }
            else
            {
                if (SubIndex > 0)
                {
                    SubIndex--;
                }
                else if (ItemIndex > 0)
                {
                    ItemIndex--;
                    SubIndex = Math.Max(0, Items[ItemIndex].Windows.Count - 1);
                }
                else if (wrapAround)
                {
                    ItemIndex = Items.Count - 1;
                    SubIndex = Math.Max(0, Items[ItemIndex].Windows.Count - 1);
                }
                else
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int ConsumeSteps(ref double accum, int stepSize)
    {
        int steps = (int)(accum / stepSize);
        if (steps != 0)
        {
            accum -= steps * stepSize;
        }

        return steps;
    }

    private static int StepIndex(int current, int delta, int count, bool wrapAround)
    {
        if (count <= 0)
        {
            return 0;
        }

        int next = current + delta;
        if (wrapAround)
        {
            return ((next % count) + count) % count;
        }

        return Math.Clamp(next, 0, count - 1);
    }
}
