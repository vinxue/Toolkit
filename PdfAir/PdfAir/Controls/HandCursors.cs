using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace PdfAir.Controls;

/// <summary>Open/closed hand cursors for panning; WPF only ships the link-pointer hand.</summary>
public static class HandCursors
{
    private const double Design = 32;
    private const double CursorScale = 0.9;

    // Sculpted Bézier paths on a 32×32 grid (open pan hand & compact curled grab fist),
    // both centered around the (16, 16) hotspot so pressing down feels like clenching in place.
    private static readonly Geometry OpenOutline = Freeze(Geometry.Parse(
        "M 10.5,14.5 L 10.5,7.2 C 10.5,6.0 11.4,5.2 12.4,5.2 C 13.4,5.2 14.2,6.0 14.2,7.2 " +
        "L 14.2,12.0 L 14.2,5.6 C 14.2,4.4 15.1,3.5 16.1,3.5 C 17.1,3.5 18.0,4.4 18.0,5.6 " +
        "L 18.0,12.0 L 18.0,6.6 C 18.0,5.5 18.8,4.7 19.8,4.7 C 20.8,4.7 21.6,5.5 21.6,6.6 " +
        "L 21.6,12.8 L 21.6,9.2 C 21.6,8.2 22.4,7.4 23.3,7.4 C 24.3,7.4 25.0,8.2 25.0,9.2 " +
        "L 25.0,17.2 C 25.0,22.2 21.8,26.2 17.0,26.2 L 14.6,26.2 C 11.2,26.2 9.2,24.1 7.6,21.2 " +
        "L 5.4,17.2 C 4.8,16.1 5.1,14.8 6.1,14.2 C 7.1,13.6 8.3,14.0 8.9,15.0 L 10.5,17.4 Z"));

    private static readonly Geometry OpenLines = Freeze(Geometry.Parse(
        "M 14.2,11.8 L 14.2,15.6 M 18.0,11.8 L 18.0,15.8 M 21.6,12.6 L 21.6,16.2"));

    private static readonly Geometry GrabOutline = Freeze(Geometry.Parse(
        "M 10.4,16.4 L 10.4,12.4 C 10.4,11.2 11.3,10.3 12.3,10.3 C 13.3,10.3 14.0,11.0 14.2,11.8 " +
        "C 14.5,10.6 15.3,9.8 16.4,9.8 C 17.5,9.8 18.2,10.5 18.4,11.5 " +
        "C 18.7,10.6 19.5,10.1 20.4,10.1 C 21.4,10.1 22.1,10.9 22.2,12.0 " +
        "C 22.6,11.5 23.1,11.2 23.7,11.2 C 24.7,11.2 25.4,12.1 25.4,13.3 " +
        "L 25.4,17.6 C 25.4,22.2 22.4,25.6 17.8,25.6 L 14.6,25.6 C 11.5,25.6 9.5,23.8 8.2,21.4 " +
        "L 6.8,18.9 C 6.2,17.8 6.6,16.5 7.6,15.9 C 8.6,15.4 9.7,15.7 10.4,16.4 Z"));

    private static readonly Geometry GrabLines = Freeze(Geometry.Parse(
        "M 14.2,11.8 L 14.2,16.0 M 18.4,11.5 L 18.4,16.0 M 22.2,12.0 L 22.2,16.0"));

    private static readonly Brush OutlineBrush = Freeze(new SolidColorBrush(Color.FromRgb(24, 24, 24)));
    private static readonly Brush LineBrush = Freeze(new SolidColorBrush(Color.FromRgb(36, 36, 36)));
    private static readonly Brush ShadowBrush = Freeze(new SolidColorBrush(Color.FromArgb(52, 0, 0, 0)));

    private static readonly Dictionary<(int Size, bool Grabbing), Cursor> Cache = [];

    /// <summary>The open hand as an outline icon (32×32 design grid) for toolbar buttons.</summary>
    public static Geometry IconGeometry { get; } = Freeze(new GeometryGroup { Children = { OpenOutline, OpenLines } });

    public static Cursor Open(Visual visual) => Get(visual, grabbing: false);
    public static Cursor Grab(Visual visual) => Get(visual, grabbing: true);

    private static Cursor Get(Visual visual, bool grabbing)
    {
        double scale = VisualTreeHelper.GetDpi(visual).DpiScaleX;
        int size = GetTargetCursorSize(scale);
        var key = (size, grabbing);
        if (!Cache.TryGetValue(key, out var cursor))
        {
            cursor = grabbing
                ? Create(GrabOutline, GrabLines, size)
                : Create(OpenOutline, OpenLines, size);
            Cache[key] = cursor;
        }
        return cursor;
    }

    private static int GetTargetCursorSize(double scale)
    {
        uint dpi = (uint)Math.Max(96, Math.Round(96.0 * scale));
        int metric = GetSystemMetricsForDpi(SmCxCursor, dpi);
        int target = metric > 0 ? metric : (int)Math.Round(Design * scale);
        return Math.Clamp(target, 32, 256);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static Cursor Create(Geometry outline, Geometry lines, int size)
    {
        double k = size / Design;

        var outlinePen = new Pen(OutlineBrush, 1.35)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        var linePen = new Pen(LineBrush, 1.15)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(k, k));
            dc.PushTransform(new ScaleTransform(CursorScale, CursorScale, Design / 2, Design / 2));
            // Subtle drop shadow improves contrast over both white PDF pages and dark chrome.
            dc.PushTransform(new TranslateTransform(0.6, 1.3));
            dc.DrawGeometry(ShadowBrush, null, outline);
            dc.Pop();

            dc.DrawGeometry(Brushes.White, outlinePen, outline);
            dc.DrawGeometry(null, linePen, lines);
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[size * size * 4];
        bitmap.CopyPixels(pixels, size * 4, 0);

        // Cursor DIBs use straight alpha.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a is 0 or 255) continue;
            for (int c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, pixels[i + c] * 255 / a);
        }
        // CreateIconIndirect honors exact per-monitor pixel dimensions, unlike WPF's
        // new Cursor(Stream) which calls LoadImage(..., LR_DEFAULTSIZE) and forces every
        // cursor to the primary monitor's SM_CXCURSOR size.
        int hot = (int)Math.Round(16 * k);
        return CreateCursorFromBgra(pixels, size, hot, hot);
    }

    private static Cursor CreateCursorFromBgra(byte[] bgra, int size, int hotX, int hotY)
    {
        var bmi = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = size,
            biHeight = -size, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            hColor = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (hColor == IntPtr.Zero || bits == IntPtr.Zero) return Cursors.Hand;
            Marshal.Copy(bgra, 0, bits, bgra.Length);

            hMask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (hMask == IntPtr.Zero) return Cursors.Hand;

            var iconInfo = new IconInfo
            {
                fIcon = false,
                xHotspot = hotX,
                yHotspot = hotY,
                hbmMask = hMask,
                hbmColor = hColor,
            };

            IntPtr hCursor = CreateIconIndirect(ref iconInfo);
            if (hCursor == IntPtr.Zero) return Cursors.Hand;
            return CursorInteropHelper.Create(new SafeCursorHandle(hCursor));
        }
        finally
        {
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
        }
    }

    private const int SmCxCursor = 13;

    private sealed class SafeCursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeCursorHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);
        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
