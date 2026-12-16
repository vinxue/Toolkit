using System.Windows;
using System.Windows.Threading;

namespace PdfReader.Core;

/// <summary>
/// Coalesces optional idle collections after cache releases; WPF owns bitmap memory pressure.
/// </summary>
internal static class MemoryTrim
{
    private const int MinimumIntervalMilliseconds = 2000;
    private static DispatcherTimer? s_timer;
    private static long s_lastCollection;

    public static void Request()
    {
        if (Application.Current is not { } app || app.Dispatcher.HasShutdownStarted) return;
        if (s_timer == null)
        {
            s_timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, app.Dispatcher);
            s_timer.Tick += (_, _) =>
            {
                s_timer.Stop();
                s_lastCollection = Environment.TickCount64;
                // BitmapSource wrappers are tiny on the managed heap while pinning large unmanaged WIC/MIL
                // surfaces. Background Gen 2 collection can reclaim them but may still cause GC pauses.
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
            };
        }
        if (s_timer.IsEnabled) return;
        long remaining = MinimumIntervalMilliseconds - (Environment.TickCount64 - s_lastCollection);
        s_timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
        s_timer.Start();
    }
}
