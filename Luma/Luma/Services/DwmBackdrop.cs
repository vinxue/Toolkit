using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Luma.Services;

// WPF's own Fluent backdrop is disabled in the runtimeconfig (DisableFluentThemeWindowBackdrop), so Luma owns it.
public static class DwmBackdrop
{
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindow = 2; // Mica
    private const int DwmsbtTransientWindow = 3; // Acrylic

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;

    public static void AttachAcrylic(Window window) => Attach(window, DwmsbtTransientWindow, stripSystemMenu: true);

    public static void AttachMica(Window window) => Attach(window, DwmsbtMainWindow, stripSystemMenu: false);

    private static void Attach(Window window, int backdropType, bool stripSystemMenu)
    {
        void Reapply() => Apply(window, backdropType, stripSystemMenu, SystemParameters.HighContrast);
        void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
            {
                window.Dispatcher.BeginInvoke(Reapply);
            }
        }

        window.SourceInitialized += (_, _) => Reapply();
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
        window.Closed += (_, _) => SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
    }

    internal static void Apply(Window window, int backdropType, bool stripSystemMenu, bool highContrast)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // Strip WS_SYSMENU so Windows never paints a duplicate native close button,
        // while keeping WS_CAPTION intact for DWM Acrylic, rounded corners, and shadow.
        int style = GetWindowLong(hwnd, GwlStyle);
        if (stripSystemMenu && (style & WsSysMenu) != 0)
        {
            SetWindowLong(hwnd, GwlStyle, style & ~WsSysMenu);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpFrameChanged);
        }

        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: not null } source)
        {
            source.CompositionTarget.BackgroundColor = highContrast ? SystemColors.WindowColor : Colors.Transparent;
        }

        int corner = DwmwcpRound;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, Marshal.SizeOf<int>());

        int backdrop = highContrast ? DwmsbtNone : backdropType;
        DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, Marshal.SizeOf<int>());

        int extend = highContrast ? 0 : -1;
        var margins = new Margins { Left = extend, Right = extend, Top = extend, Bottom = extend };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);
}
