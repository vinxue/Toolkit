using System.Runtime.InteropServices;

namespace PdfAir.Controls
{
    internal static class WindowFrame
    {
        public static bool TryConstrainMaximizedClient(IntPtr hwnd, int message, IntPtr lParam, bool fullScreen)
        {
            if (message != WM_NCCALCSIZE || lParam == IntPtr.Zero || fullScreen || !IsZoomed(hwnd))
            {
                return false;
            }

            var bounds = Marshal.PtrToStructure<RECT>(lParam);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromRect(ref bounds, MONITOR_DEFAULTTONEAREST), ref info))
            {
                return false;
            }

            RECT work = info.rcWork;
            for (uint edge = 0; edge < 4; edge++)
            {
                var bar = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), uEdge = edge, rc = info.rcMonitor };
                if (SHAppBarMessage(ABM_GETAUTOHIDEBAREX, ref bar) == UIntPtr.Zero) continue;
                switch (edge)
                {
                    case 0 when work.Left == info.rcMonitor.Left: work.Left += 2; break;
                    case 1 when work.Top == info.rcMonitor.Top: work.Top += 2; break;
                    case 2 when work.Right == info.rcMonitor.Right: work.Right -= 2; break;
                    case 3 when work.Bottom == info.rcMonitor.Bottom: work.Bottom -= 2; break;
                }
            }

            bounds.Left = Math.Max(bounds.Left, work.Left);
            bounds.Top = Math.Max(bounds.Top, work.Top);
            bounds.Right = Math.Min(bounds.Right, work.Right);
            bounds.Bottom = Math.Min(bounds.Bottom, work.Bottom);
            if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) return false;
            Marshal.StructureToPtr(bounds, lParam, false);
            return true;
        }

        public static void RefreshFrame(IntPtr hwnd) =>
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        public static IntPtr GetNcCalcSizeResult(IntPtr wParam) =>
            wParam == IntPtr.Zero ? IntPtr.Zero : new IntPtr(WVR_REDRAW);

        private const int WM_NCCALCSIZE = 0x0083;
        private const int WVR_REDRAW = 0x0300;
        private const int MONITOR_DEFAULTTONEAREST = 2;
        private const uint ABM_GETAUTOHIDEBAREX = 0x000B;
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004,
            SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect(ref RECT bounds, int flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int left, int top, int width, int height, uint flags);

        [DllImport("shell32.dll")]
        private static extern UIntPtr SHAppBarMessage(uint message, ref APPBARDATA data);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    }
}
