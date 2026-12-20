using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Luma.Services;

// Notification-area icon via Shell_NotifyIcon (v4), using the owner window's HWND for callbacks.
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 1;
    private const int NinSelect = 0x400;
    private const int NinKeySelect = 0x401;
    private const int WmContextMenu = 0x7B;
    private const int WmDisplayChange = 0x7E;
    private const int WmDpiChanged = 0x2E0;
    private const uint IconId = 1;

    private readonly IntPtr _hwnd;
    private readonly HwndSource _source;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _icon;
    private bool _ownsIcon;
    private int _iconSize;
    private readonly string _tip;
    private bool _disposed;

    public bool IsAdded { get; private set; }

    public event Action? Selected;
    public event Action<int, int>? ContextRequested;

    public TrayIcon(Window owner, string tip)
    {
        _tip = tip;
        _hwnd = new WindowInteropHelper(owner).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd)
            ?? throw new InvalidOperationException("Failed to obtain HwndSource.");
        _source.AddHook(WndProc);
        // An elevated instance would otherwise never hear Explorer's restart broadcast.
        ChangeWindowMessageFilterEx(_hwnd, _taskbarCreated, 1, IntPtr.Zero);

        UpdateIconHandle();
        Add();
    }

    private void UpdateIconHandle()
    {
        int size = GetTrayIconSize();
        if (_icon != IntPtr.Zero && size == _iconSize)
        {
            return;
        }

        IntPtr extracted = IntPtr.Zero;
        if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            PrivateExtractIcons(Environment.ProcessPath, 0, size, size, out extracted, out _, 1, 0);
        }

        DestroyOwnedIcon();
        _iconSize = size;
        if (extracted != IntPtr.Zero)
        {
            _icon = extracted;
            _ownsIcon = true;
        }
        else
        {
            _icon = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
            _ownsIcon = false;
        }
    }

    // The notification area follows the taskbar's monitor DPI, not Luma's window DPI.
    private int GetTrayIconSize()
    {
        uint dpi = 0;
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero ||
            GetDpiForMonitor(MonitorFromWindow(taskbar, 1), 0, out dpi, out _) != 0)
        {
            dpi = GetDpiForWindow(_hwnd);
        }

        return GetSystemMetricsForDpi(49, dpi == 0 ? 96 : dpi);
    }

    private void RefreshIcon()
    {
        int previousSize = _iconSize;
        UpdateIconHandle();
        if (IsAdded && _iconSize != previousSize)
        {
            var data = NewData(NifIcon);
            Shell_NotifyIcon(NimModify, ref data);
        }
    }

    private void DestroyOwnedIcon()
    {
        if (_ownsIcon && _icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
        }

        _icon = IntPtr.Zero;
        _ownsIcon = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _source.RemoveHook(WndProc);
        if (IsAdded)
        {
            var data = NewData(0);
            Shell_NotifyIcon(NimDelete, ref data);
            IsAdded = false;
        }

        DestroyOwnedIcon();
    }

    private bool Add()
    {
        var data = NewData(NifMessage | NifIcon | NifTip | NifShowTip);
        IsAdded = Shell_NotifyIcon(NimAdd, ref data);
        if (IsAdded)
        {
            data.uVersion = 4;
            if (!Shell_NotifyIcon(NimSetVersion, ref data))
            {
                Shell_NotifyIcon(NimDelete, ref data);
                IsAdded = false;
            }
        }

        return IsAdded;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NinSelect:
                case NinKeySelect:
                    Selected?.Invoke();
                    handled = true;
                    break;
                case WmContextMenu:
                    long w = wParam.ToInt64();
                    ContextRequested?.Invoke((short)(w & 0xFFFF), (short)((w >> 16) & 0xFFFF));
                    handled = true;
                    break;
            }
        }
        else if (msg == _taskbarCreated)
        {
            UpdateIconHandle();
            Add();
        }
        else if (msg is WmDisplayChange or WmDpiChanged)
        {
            RefreshIcon();
        }

        return IntPtr.Zero;
    }

    private NotifyIconData NewData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tip.Length > 127 ? _tip[..127] : _tip
    };

    private const uint NifMessage = 1;
    private const uint NifIcon = 2;
    private const uint NifTip = 4;
    private const uint NifShowTip = 0x80;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr changeFilter);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PrivateExtractIconsW")]
    private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, out IntPtr icon, out uint id, uint count, uint flags);
}
