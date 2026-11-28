using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DictionaryApp.Core;
using DictionaryApp.Services;

namespace DictionaryApp
{
    public partial class SelectionPopupWindow : Window
    {
        private const int GwlStyle = -16;
        private const int WsSysMenu = 0x00080000;
        private const int WmStyleChanging = 0x007C;
        private const int WmDisplayChange = 0x007E;
        private const int WmDpiChanged = 0x02E0;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmsbtTransientWindow = 3;

        // DWM's light acrylic tint is fixed and turns murky over dark content; this white veil brightens it.
        private static readonly Brush LightBackdropTint = CreateFrozenBrush(0x80, 0xFF, 0xFF, 0xFF);

        private readonly StarDictService _dictService;
        private readonly Action<string> _openInMainCallback;
        private readonly DispatcherTimer _copyResetTimer;

        private DictEntry? _currentEntry;
        private string _currentQuery = string.Empty;
        private bool _displayChangedWhileHidden;

        public SelectionPopupWindow(StarDictService dictService, Action<string> openInMainCallback)
        {
            _dictService = dictService;
            _openInMainCallback = openInMainCallback;
            InitializeComponent();

            _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _copyResetTimer.Tick += (_, _) =>
            {
                _copyResetTimer.Stop();
                CopyIconText.Text = "\uE8C8";
            };
        }

        private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            // Strip WS_SYSMENU so Windows 11 DWM does not render a duplicate native Close button on the glass frame.
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (HwndSource.FromHwnd(hwnd) is HwndSource source)
            {
                source.AddHook(WndProc);
            }

            int style = GetWindowLong(hwnd, GwlStyle);
            if ((style & WsSysMenu) != 0)
            {
                SetWindowLong(hwnd, GwlStyle, style & ~WsSysMenu);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }

            ApplyBackdrop(hwnd);
        }

        private void ApplyBackdrop(IntPtr hwnd)
        {
            bool acrylicApplied = false;
            if (hwnd != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                // Reapplied before showing because Fluent theme changes reset the system backdrop to Mica.
                int backdrop = DwmsbtTransientWindow;
                acrylicApplied = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
            }

            bool isDark = TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush primary && primary.Color.R > 128;
            BackdropTint.Background = acrylicApplied && !isDark ? LightBackdropTint : Brushes.Transparent;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmStyleChanging && (int)wParam.ToInt64() == GwlStyle)
            {
                var styles = Marshal.PtrToStructure<StyleStruct>(lParam);
                if ((styles.StyleNew & WsSysMenu) != 0)
                {
                    styles.StyleNew &= ~WsSysMenu;
                    Marshal.StructureToPtr(styles, lParam, fDeleteOld: false);
                }
            }
            else if ((msg == WmDisplayChange || msg == WmDpiChanged) && !IsVisible)
            {
                _displayChangedWhileHidden = true;
            }

            return IntPtr.Zero;
        }

        // A hidden window can keep a stale DPI/size across RDP or scaling switches; callers should recreate it.
        public bool IsLayoutStale()
        {
            if (_displayChangedWhileHidden)
            {
                return true;
            }

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            uint hwndDpi = GetDpiForWindow(hwnd);
            return hwndDpi > 0 && hwndDpi != (uint)Math.Round(VisualTreeHelper.GetDpi(this).PixelsPerInchX);
        }

        public void ShowAtCursor(LookupResult result)
        {
            Populate(result);

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ApplyBackdrop(hwnd);
            }

            bool hasCursor = GetCursorPos(out Point32 cursorPx);
            IntPtr monitor = hasCursor ? MonitorFromPoint(cursorPx, 2 /* MONITOR_DEFAULTTONEAREST */) : IntPtr.Zero;

            if (!IsVisible)
            {
                if (hasCursor)
                {
                    double initScaleX = 1.0;
                    double initScaleY = 1.0;
                    if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint monDpiX, out uint monDpiY) == 0 && monDpiX > 0 && monDpiY > 0)
                    {
                        initScaleX = monDpiX / 96.0;
                        initScaleY = monDpiY / 96.0;
                    }

                    Left = cursorPx.X / initScaleX;
                    Top = cursorPx.Y / initScaleY;
                }

                Show();
                hwnd = new WindowInteropHelper(this).Handle;
            }

            if (hasCursor && hwnd != IntPtr.Zero)
            {
                // Ensure the window is on the target monitor first so PerMonitorV2 updates DPI before layout measurement.
                SetWindowPos(hwnd, IntPtr.Zero, cursorPx.X, cursorPx.Y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }

            UpdateLayout();

            if (hasCursor && hwnd != IntPtr.Zero)
            {
                PositionNearCursor(hwnd, cursorPx, monitor);
            }

            if (!Activate())
            {
                Topmost = false;
                Topmost = true;
            }
        }

        private void Populate(LookupResult result)
        {
            _currentQuery = result.Query;
            _copyResetTimer.Stop();
            CopyIconText.Text = "\uE8C8";
            BodyScroller.ScrollToTop();

            DictEntry? entry = result.ExactEntry ?? result.FallbackSuggestionEntry;
            _currentEntry = entry;

            if (entry is not null)
            {
                WordText.Text = entry.Word;
                PhoneticText.Text = entry.FormattedPhonetic;
                PhoneticText.Visibility = entry.HasPhonetic ? Visibility.Visible : Visibility.Collapsed;
                SpeakButton.Visibility = Visibility.Visible;
                CopyButton.Visibility = Visibility.Visible;

                TranslationsItemsControl.ItemsSource = entry.Translations;
                TranslationsItemsControl.Visibility = entry.HasTranslations ? Visibility.Visible : Visibility.Collapsed;

                bool showDefFallback = !entry.HasTranslations && entry.HasDefinitions;
                DefinitionsItemsControl.ItemsSource = showDefFallback ? entry.Definitions : null;
                DefinitionsItemsControl.Visibility = showDefFallback ? Visibility.Visible : Visibility.Collapsed;

                if (!string.IsNullOrEmpty(entry.LemmaWord))
                {
                    LemmaRun.Text = entry.LemmaWord;
                    LemmaButton.Tag = entry.LemmaWord;
                    LemmaPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    LemmaPanel.Visibility = Visibility.Collapsed;
                }

                CompoundItemsControl.Visibility = Visibility.Collapsed;
                EmptyText.Visibility = !entry.HasTranslations && !entry.HasDefinitions
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                return;
            }

            WordText.Text = result.Query;
            PhoneticText.Visibility = Visibility.Collapsed;
            SpeakButton.Visibility = Visibility.Visible;
            CopyButton.Visibility = Visibility.Collapsed;
            TranslationsItemsControl.Visibility = Visibility.Collapsed;
            DefinitionsItemsControl.Visibility = Visibility.Collapsed;
            LemmaPanel.Visibility = Visibility.Collapsed;

            if (result.CompoundParts.Count > 0)
            {
                CompoundItemsControl.ItemsSource = result.CompoundParts;
                CompoundItemsControl.Visibility = Visibility.Visible;
                EmptyText.Visibility = Visibility.Collapsed;
            }
            else
            {
                CompoundItemsControl.Visibility = Visibility.Collapsed;
                EmptyText.Visibility = Visibility.Visible;
            }
        }

        private static void PositionNearCursor(IntPtr hwnd, Point32 cursorPx, IntPtr monitor)
        {
            var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
            {
                return;
            }

            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            int popupW = (int)Math.Round(360 * scale);
            int popupH = (int)Math.Round(180 * scale);
            if (GetWindowRect(hwnd, out Rect32 winRect))
            {
                int rectW = winRect.Right - winRect.Left;
                int rectH = winRect.Bottom - winRect.Top;
                if (rectW > 0) popupW = rectW;
                if (rectH > 0) popupH = rectH;
            }

            int offsetX = (int)Math.Round(24 * scale);
            int offsetYBelow = (int)Math.Round(18 * scale);
            int offsetYAbove = (int)Math.Round(14 * scale);
            int margin = (int)Math.Round(8 * scale);

            int targetX = cursorPx.X - offsetX;
            int targetY = cursorPx.Y + offsetYBelow;

            Rect32 work = monitorInfo.rcWork;
            if (targetY + popupH > work.Bottom - margin)
            {
                targetY = cursorPx.Y - popupH - offsetYAbove;
            }

            int clampedX = Math.Clamp(targetX, work.Left + margin, Math.Max(work.Left + margin, work.Right - popupW - margin));
            int clampedY = Math.Clamp(targetY, work.Top + margin, Math.Max(work.Top + margin, work.Bottom - popupH - margin));

            SetWindowPos(hwnd, IntPtr.Zero, clampedX, clampedY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.GetPosition(HeaderDivider).Y < 0)
            {
                DragMove();
            }
        }

        private void SpeakButton_Click(object sender, RoutedEventArgs e) =>
            SpeechService.Speak(_currentEntry?.Word ?? _currentQuery);

        private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyCurrentTranslation();

        private void CopyCurrentTranslation()
        {
            if (_currentEntry is null)
            {
                return;
            }

            string content = !string.IsNullOrWhiteSpace(_currentEntry.RawTranslation)
                ? _currentEntry.RawTranslation
                : string.Join(Environment.NewLine, _currentEntry.Definitions);

            if (string.IsNullOrWhiteSpace(content))
            {
                content = _currentEntry.Word;
            }

            try
            {
                Clipboard.SetDataObject(content, copy: true);
                CopyIconText.Text = "\uE73E";
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
            }
            catch (COMException)
            {
            }
        }

        private void LemmaButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: string lemma } && !string.IsNullOrWhiteSpace(lemma))
            {
                LookupResult next = _dictService.Query(lemma, maxSuggestions: 3, includePhrases: false);
                Populate(next);
            }
        }

        private void OpenMain_Click(object sender, RoutedEventArgs e)
        {
            string target = _currentEntry?.Word ?? _currentQuery;
            Hide();
            if (!string.IsNullOrWhiteSpace(target))
            {
                _openInMainCallback(target);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Hide();

        private void Window_Deactivated(object sender, EventArgs e) => Hide();

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
            {
                SpeechService.Speak(_currentEntry?.Word ?? _currentQuery);
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
            {
                CopyCurrentTranslation();
                e.Handled = true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point32
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect32
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int cbSize;
            public Rect32 rcMonitor;
            public Rect32 rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StyleStruct
        {
            public int StyleOld;
            public int StyleNew;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point32 lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point32 pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect32 lpRect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
    }
}
