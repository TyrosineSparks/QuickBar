using System.Runtime;
using System.Windows.Threading;
using QuickBar.Native;

namespace QuickBar.Services;

internal sealed class MemoryTrimmer : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _canTrim;

    public MemoryTrimmer(Dispatcher dispatcher, Func<bool> canTrim)
    {
        _canTrim = canTrim;
        _timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, dispatcher);
        _timer.Tick += OnTick;
    }

    public void ScheduleTrim(int delayMs)
    {
        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, delayMs));
        _timer.Start();
    }

    public void CancelPendingTrim()
    {
        _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (!_canTrim())
        {
            return;
        }

        TrimNow();
    }

    internal static void TrimNow()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            NativeMethods.SetProcessWorkingSetSize(NativeMethods.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // Best-effort idle memory compaction.
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
