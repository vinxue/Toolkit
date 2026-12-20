using System.Runtime.InteropServices;
using System.Windows;

namespace Luma.Services;

public static class WindowPlacement
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    public static bool EnsureOnScreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !GetWindowRect(hwnd, out Rect32 bounds))
        {
            return false;
        }

        Rect windowPixels = ToRect(bounds);
        if (windowPixels.IsEmpty) return false;
        var workAreas = new List<Rect>();
        Rect primaryArea = Rect.Empty;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr monitor, IntPtr device, ref Rect32 monitorBounds, IntPtr data) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    Rect area = ToRect(info.Work);
                    if (!area.IsEmpty)
                    {
                        workAreas.Add(area);
                        if ((info.Flags & 1) != 0) primaryArea = area;
                    }
                }
                return true;
            }, IntPtr.Zero);

        uint dpi = GetDpiForWindow(hwnd);
        if (workAreas.Count == 0 || HasUsableCaption(windowPixels, workAreas, dpi == 0 ? 1 : dpi / 96.0))
        {
            return false;
        }

        var nearest = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        Rect target = GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref nearest) ? ToRect(nearest.Work) : Rect.Empty;
        if (target.IsEmpty) target = primaryArea.IsEmpty ? workAreas[0] : primaryArea;
        if (!MoveToCenter(hwnd, windowPixels, target)) return false;

        if (GetWindowRect(hwnd, out Rect32 adjustedBounds))
        {
            Rect adjusted = ToRect(adjustedBounds);
            if (!adjusted.IsEmpty && adjusted.Size != windowPixels.Size)
            {
                MoveToCenter(hwnd, adjusted, target);
            }
        }
        return true;
    }

    internal static bool HasUsableCaption(Rect windowPixels, IReadOnlyList<Rect> workAreasPixels, double dpiScale)
    {
        if (windowPixels.IsEmpty || windowPixels.Width <= 0 || windowPixels.Height <= 0) return false;
        double captionHeight = Math.Min(windowPixels.Height, 32 * dpiScale);
        double visibleWidth = Math.Min(windowPixels.Width, 96 * dpiScale);
        return workAreasPixels.Any(area => !area.IsEmpty &&
            windowPixels.Top >= area.Top && windowPixels.Top + captionHeight <= area.Bottom &&
            Math.Min(windowPixels.Right, area.Right) - Math.Max(windowPixels.Left, area.Left) >= visibleWidth);
    }

    private static bool MoveToCenter(IntPtr hwnd, Rect windowPixels, Rect workAreaPixels)
    {
        int left = (int)Math.Round(workAreaPixels.Left + Math.Max(0, (workAreaPixels.Width - windowPixels.Width) / 2));
        int top = (int)Math.Round(workAreaPixels.Top + Math.Max(0, (workAreaPixels.Height - windowPixels.Height) / 2));
        return SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
    }

    private static Rect ToRect(Rect32 rect) => rect.Right > rect.Left && rect.Bottom > rect.Top
        ? new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top)
        : Rect.Empty;

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr device, ref Rect32 bounds, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor;
        public Rect32 Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr device, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int left, int top, int width, int height, uint flags);
}