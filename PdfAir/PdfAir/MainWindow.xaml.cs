using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using PdfAir.Controls;
using PdfAir.Core;
using PdfAir.Views;

namespace PdfAir;

public partial class MainWindow : Window
{
    private static readonly DependencyPropertyKey IsKeyboardNavigationActivePropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(IsKeyboardNavigationActive), typeof(bool), typeof(MainWindow),
            new PropertyMetadata(false));
    public static readonly DependencyProperty IsKeyboardNavigationActiveProperty = IsKeyboardNavigationActivePropertyKey.DependencyProperty;
    public bool IsKeyboardNavigationActive => (bool)GetValue(IsKeyboardNavigationActiveProperty);

    private const int WM_MOUSEHWHEEL = 0x020E;
    private const int MaxClosedTabs = 20;
    private sealed record ClosedTab(string Path, int Index, int Page, double NormY, double HorizontalFraction,
        ZoomMode ZoomMode, double Zoom, int Rotation, bool TwoPage, bool CoverPage, bool Continuous, bool HandTool);
    private static readonly List<ClosedTab> ClosedTabs = [];
    private static bool s_reopeningClosedTab;
    private static readonly SemaphoreSlim RecentSizeReads = new(3);
    private static readonly Lazy<BitmapFrame[]> RecentPdfIcons = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("PdfAir.PdfFileIcon.ico")
            ?? throw new InvalidOperationException("The PDF file icon resource is missing.");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frames = decoder.Frames.OrderBy(frame => frame.PixelWidth).ToArray();
        foreach (var frame in frames) frame.Freeze();
        return frames;
    });

    private readonly ObservableCollection<DocumentPane> _panes = [];
    private readonly HashSet<string> _opening = new(StringComparer.OrdinalIgnoreCase);
    private DocumentPane? _active;
    private DocumentPane? _pendingPane;
    private CancellationTokenSource? _tabSwitchCancellation;
    private Task _tabSwitchTask = Task.CompletedTask;
    private bool _updatingZoomBox;
    private bool _fullScreen;
    private bool _closing;
    private int _loading;
    private bool _welcomeDropActive;
    private long _welcomeDragVersion;
    private CancellationTokenSource? _recentSizeCancellation;
    private Task _recentSizeTask = Task.CompletedTask;

    // Several files can open at once; keep the busy cursor until the last one finishes.
    private void SetLoading(int delta)
    {
        _loading += delta;
        Mouse.OverrideCursor = _loading > 0 ? Cursors.AppStarting : null;
    }
    private readonly FullscreenWindowController _fullScreenController = new();

    public MainWindow() : this(null)
    {
    }

    /// <summary>Creates a window; <paramref name="bounds"/> places a window torn off from another.</summary>
    public MainWindow(Rect? bounds)
    {
        InitializeComponent();
        CommandBindings.Add(new CommandBinding((RoutedUICommand)Resources["ReopenClosedTabCommand"],
            async (_, args) => { args.Handled = true; await ReopenClosedTabAsync(); },
            (_, args) => { args.CanExecute = !_closing && !s_reopeningClosedTab && ClosedTabs.Count > 0; args.Handled = true; }));
        TabList.ItemsSource = _panes;
        TabListButton.ContextMenu.Closed += (_, _) => TabListButton.ContextMenu.Items.Clear();
        // An .ico used directly as an ImageSource yields its first (smallest) frame.
        var icon = BitmapDecoder.Create(new Uri("pack://application:,,,/AppIcon.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        WelcomeIcon.Source = icon.Frames.MaxBy(f => f.PixelWidth);
        UpdateRecentPdfIcon(VisualTreeHelper.GetDpi(this));
        RestorePlacement();
        if (bounds is Rect b)
        {
            WindowState = WindowState.Normal;
            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top, Width, Height) = (b.Left, b.Top, b.Width, b.Height);
        }
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if (source == null) return;
            source.AddHook(WndProc);
            Closed += (_, _) => source.RemoveHook(WndProc);
            WindowFrame.RefreshFrame(source.Handle);
            UpdateRecentPdfIcon(VisualTreeHelper.GetDpi(this));
            UpdateChromeLayout();
        };
        StateChanged += (_, _) => UpdateChromeLayout();
        SizeChanged += (_, _) => UpdateChromeLayout();
        LocationChanged += (_, _) => UpdateChromeLayout();
        Activated += (_, _) => LastActive = this;
        Closed += (_, _) =>
        {
            CancelTabSwitch();
            CancelRecentSizes();
            if (LastActive == this) LastActive = AllWindows.FirstOrDefault(w => w != this);
        };
        UpdateUi();
    }

    /// <summary>The window files from Explorer (a second instance) should open in.</summary>
    public static MainWindow? LastActive { get; private set; }

    private static IEnumerable<MainWindow> AllWindows => Application.Current.Windows.OfType<MainWindow>();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateRecentPdfIcon(newDpi);
    }

    private void UpdateRecentPdfIcon(DpiScale dpi)
    {
        double pixels = 32 * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        var frames = RecentPdfIcons.Value;
        Resources["RecentPdfIcon"] = frames.FirstOrDefault(frame => frame.PixelWidth >= pixels) ?? frames[^1];
    }

    private void UpdateChromeLayout()
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        chrome.CaptionHeight = _fullScreen ? 0 : TitleBar.Height;
        chrome.ResizeBorderThickness = new Thickness(_fullScreen ? 0 : 4);
    }

    // ================================================================ window placement

    private void RestorePlacement()
    {
        var s = AppSettings.Current;
        Width = Math.Max(MinWidth, s.WindowWidth);
        Height = Math.Max(MinHeight, s.WindowHeight);
        var bounds = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (s.WindowLeft is double left && s.WindowTop is double top &&
            bounds.IntersectsWith(new Rect(left, top, Width, Height)) &&
            bounds.Contains(new Point(left + 40, top + 20)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _closing = true;
        CancelTabSwitch();
        if (_fullScreen) ToggleFullScreen();
        var s = AppSettings.Current;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
        }
        s.WindowMaximized = WindowState == WindowState.Maximized;
        foreach (var pane in _panes) pane.Close();
        AppSettings.Save();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (WindowFrame.TryConstrainMaximizedClient(hwnd, msg, lParam, _fullScreen))
        {
            handled = true;
            return WindowFrame.GetNcCalcSizeResult(wParam);
        }
        if (msg == WM_MOUSEHWHEEL && _active is { } pane && pane.View.IsMouseOver)
        {
            pane.View.ScrollHorizontalWheel((short)((wParam.ToInt64() >> 16) & 0xFFFF));
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ================================================================ opening files

    public void OpenFromOtherInstance(string[] files)
    {
        if (_closing) return;
        if (WindowState == WindowState.Minimized) WindowState = _fullScreen ? WindowState.Maximized : WindowState.Normal;
        Activate();
        foreach (var file in files) OpenFile(file);
    }

    public async void OpenFile(string path) => await OpenFileAsync(path);

    private enum OpenFileResult { Opened, Failed, Canceled, Busy }

    private async Task<OpenFileResult> OpenFileAsync(string path, ClosedTab? restore = null)
    {
        if (_closing) return OpenFileResult.Canceled;
        try { path = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return OpenFileResult.Failed; }

        var existing = AllWindows.Where(w => !w._closing).SelectMany(w => w._panes.Select(p => (Window: w, Pane: p)))
            .FirstOrDefault(x => string.Equals(x.Pane.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing.Pane != null)
        {
            existing.Window.Activate();
            existing.Window.Activate(existing.Pane);
            return OpenFileResult.Opened;
        }
        if (!_opening.Add(path)) return OpenFileResult.Busy;

        try
        {
            if (!File.Exists(path))
            {
                AppSettings.Current.RemoveRecent(path);
                UpdateRecent();
                ShowError($"“{Path.GetFileName(path)}” could not be found.");
                return OpenFileResult.Failed;
            }

            string? password = null;
            PdfDocument document;
            while (true)
            {
                Exception failure;
                SetLoading(+1);
                try
                {
                    document = await PdfDocument.OpenAsync(path, password);
                    break;
                }
                catch (Exception ex) when (ex is PdfPasswordException or PdfOpenException or IOException or UnauthorizedAccessException)
                {
                    failure = ex;
                }
                finally
                {
                    SetLoading(-1);
                }

                if (_closing) return OpenFileResult.Canceled;
                if (failure is PdfPasswordException passwordError)
                {
                    password = PasswordDialog.Ask(this, Path.GetFileName(path), passwordError.WasIncorrect);
                    if (password == null) return OpenFileResult.Canceled;
                }
                else
                {
                    ShowError($"“{Path.GetFileName(path)}” could not be opened.\n\n{failure.Message}");
                    return OpenFileResult.Failed;
                }
            }

            if (_closing)
            {
                document.Close();
                return OpenFileResult.Canceled;
            }

            var pane = CreatePane(document);
            if (restore != null)
            {
                pane.View.Load(document, restore.Page, restore.ZoomMode, restore.Zoom,
                    restore.TwoPage, restore.CoverPage, restore.Continuous);
                if (restore.Rotation != 0) pane.Rotate(restore.Rotation);
                pane.IsHandTool = restore.HandTool;
            }
            PaneHost.Children.Add(pane);
            _panes.Insert(restore == null ? _panes.Count : Math.Clamp(restore.Index, 0, _panes.Count), pane);
            Activate(pane);
            AppSettings.Current.AddRecent(path);
            if (restore != null)
            {
                pane.UpdateLayout();
                pane.View.RestoreReadingPosition(restore.Page, restore.NormY, restore.HorizontalFraction);
                pane.SaveState();
            }
            UpdateRecent();
            AppSettings.Save();
            return OpenFileResult.Opened;
        }
        finally
        {
            _opening.Remove(path);
        }
    }

    private async Task ReopenClosedTabAsync()
    {
        if (_closing || s_reopeningClosedTab || ClosedTabs.Count == 0) return;
        var entry = ClosedTabs[^1];
        s_reopeningClosedTab = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            if (await OpenFileAsync(entry.Path, entry) is OpenFileResult.Opened or OpenFileResult.Failed)
            {
                int index = ClosedTabs.FindIndex(candidate => ReferenceEquals(candidate, entry));
                if (index >= 0) ClosedTabs.RemoveAt(index);
            }
        }
        finally
        {
            s_reopeningClosedTab = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private DocumentPane CreatePane(PdfDocument document)
    {
        var pane = new DocumentPane(document) { Visibility = Visibility.Collapsed };
        pane.PropertyChanged += OnPanePropertyChanged;
        pane.ReloadRequested += OnPaneReloadRequested;
        return pane;
    }

    private void OnPaneReloadRequested(object? sender, EventArgs e)
    {
        if (sender is DocumentPane pane) ReloadPane(pane);
    }

    /// <summary>Reopens the file in place, keeping the tab position, page and zoom.</summary>
    private async void ReloadPane(DocumentPane old)
    {
        if (_closing || !_panes.Contains(old)) return;
        old.SaveState();
        PdfDocument document;
        SetLoading(+1);
        try
        {
            document = await PdfDocument.OpenAsync(old.FilePath, old.Document.Password);
        }
        catch (PdfPasswordException)
        {
            if (_closing || !_panes.Contains(old)) return;
            // The password changed; fall back to the normal open flow, which prompts for it.
            string path = old.FilePath;
            CloseTab(old, remember: false);
            OpenFile(path);
            return;
        }
        catch (Exception ex) when (ex is PdfOpenException or IOException or UnauthorizedAccessException)
        {
            if (_closing || !_panes.Contains(old)) return;
            ShowError($"“{old.Title}” could not be reloaded.\n\n{ex.Message}");
            return;
        }
        finally
        {
            SetLoading(-1);
        }

        int index = _panes.IndexOf(old);
        if (_closing || index < 0)
        {
            document.Close();
            return;
        }
        PreservePendingTab(old);
        bool wasActive = old == _active || old == _pendingPane;
        if (old == _pendingPane) CancelTabSwitch();
        var pane = CreatePane(document);
        var oldView = old.View;
        pane.View.Load(document, oldView.CurrentPage, oldView.ZoomMode, oldView.Zoom,
            oldView.IsTwoPage, oldView.IsCoverPage, oldView.IsContinuous);
        if (oldView.Rotation != 0) pane.Rotate(oldView.Rotation);
        pane.IsHandTool = oldView.IsHandTool;
        PaneHost.Children.Add(pane);
        old.PropertyChanged -= OnPanePropertyChanged;
        old.ReloadRequested -= OnPaneReloadRequested;
        old.Close();
        PaneHost.Children.Remove(old);
        _panes[index] = pane;
        if (wasActive) Activate(pane);
        else UpdateUi();
    }

    private void ShowOpenDialog()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "PDF documents (*.pdf)|*.pdf|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (_active != null) dialog.InitialDirectory = Path.GetDirectoryName(_active.FilePath);
        if (dialog.ShowDialog(this) == true)
        {
            foreach (var file in dialog.FileNames) OpenFile(file);
        }
    }

    private void ShowError(string message) =>
        MessageDialog.Show(this, message, "Unable to complete the action", MessageBoxImage.Warning);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        _welcomeDragVersion++;
        bool isFileDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = e.Data.GetDataPresent(TabDataFormat) ? DragDropEffects.Move
            : isFileDrop ? DragDropEffects.Copy
            : DragDropEffects.None;
        SetWelcomeDropCue(isFileDrop && _active == null);
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        long version = _welcomeDragVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!_closing && version == _welcomeDragVersion) SetWelcomeDropCue(false);
        });
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        _welcomeDragVersion++;
        SetWelcomeDropCue(false);
        if (e.Data.GetData(TabDataFormat) is DocumentPane tab)
        {
            s_tabDropHandled = true;
            DropTab(tab, TabInsertIndex(e.GetPosition(TabList)));
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        Activate();
        foreach (var file in files.Where(File.Exists)) OpenFile(file);
    }

    private void SetWelcomeDropCue(bool active)
    {
        if (_welcomeDropActive == active) return;
        _welcomeDropActive = active;
        if (active)
        {
            DropCue.SetResourceReference(Control.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            DropCueStroke.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentFillColorDefaultBrush");
            DropCueStroke.StrokeThickness = 2;
            DropBannerTitle.Text = "Release to open PDF files";
            EmptyDropCue.SetResourceReference(Control.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            EmptyDropStroke.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentFillColorDefaultBrush");
            EmptyDropStroke.StrokeThickness = 2;
            EmptyDropTitle.Text = "Release to open PDF files";
        }
        else
        {
            DropCue.SetResourceReference(Control.BackgroundProperty, "LayerFillColorDefaultBrush");
            DropCueStroke.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "CardStrokeColorDefaultBrush");
            DropCueStroke.StrokeThickness = 1.25;
            DropBannerTitle.Text = "Drop PDF files anywhere to open";
            EmptyDropCue.SetResourceReference(Control.BackgroundProperty, "LayerFillColorDefaultBrush");
            EmptyDropStroke.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "CardStrokeColorDefaultBrush");
            EmptyDropStroke.StrokeThickness = 1.25;
            EmptyDropTitle.Text = "No recent documents";
        }
    }

    // ================================================================ tab drag & drop between windows

    private const string TabDataFormat = "PdfAir.Tab";
    private static bool s_tabDropHandled;
    private DocumentPane? _tabDragPane;
    private Point _tabDragStart;

    private void OnTabListMouseDown(object sender, MouseButtonEventArgs e)
    {
        _tabDragPane = null;
        for (var element = e.OriginalSource as DependencyObject; element != null && element != TabList; element = VisualTreeHelper.GetParent(element))
        {
            if (element is Button) return;
        }
        if ((e.OriginalSource as FrameworkElement)?.DataContext is DocumentPane pane)
        {
            _tabDragPane = pane;
            _tabDragStart = e.GetPosition(this);
        }
    }

    private void OnTabListMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDragPane is not { } pane) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _tabDragPane = null;
            return;
        }
        var delta = e.GetPosition(this) - _tabDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _tabDragPane = null;
        StartTabDrag(pane);
    }

    private void StartTabDrag(DocumentPane pane)
    {
        s_tabDropHandled = false;
        bool cancelled = false;
        QueryContinueDragEventHandler onQuery = (_, args) => { if (args.EscapePressed) cancelled = true; };
        TabList.QueryContinueDrag += onQuery;
        try
        {
            DragDrop.DoDragDrop(TabList, new DataObject(TabDataFormat, pane), DragDropEffects.Move);
        }
        finally
        {
            TabList.QueryContinueDrag -= onQuery;
        }
        if (cancelled || s_tabDropHandled || !_panes.Contains(pane) || _panes.Count < 2) return;

        // Dropped outside every PDF Air window: tear the tab off into a new window there.
        var cursor = CursorPositionInDips();
        var bounds = new Rect(cursor.X - 120, cursor.Y - 20, ActualWidth, ActualHeight);
        var window = new MainWindow(bounds);
        DetachPane(pane);
        window.Show();
        window.AttachPane(pane, 0);
    }

    private void DropTab(DocumentPane pane, int index)
    {
        if (Window.GetWindow(pane) is not MainWindow source) return;
        if (source == this)
        {
            int from = _panes.IndexOf(pane);
            if (from < 0) return;
            if (index > from) index--;
            if (index != from) _panes.Move(from, Math.Clamp(index, 0, _panes.Count - 1));
            Activate(pane);
            return;
        }
        source.DetachPane(pane);
        AttachPane(pane, index);
        Activate();
    }

    private int TabInsertIndex(Point pointInTabList)
    {
        if (pointInTabList.Y < 0 || pointInTabList.Y > TabList.ActualHeight) return _panes.Count;
        for (int i = 0; i < _panes.Count; i++)
        {
            if (TabList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container) continue;
            double left = container.TranslatePoint(new Point(0, 0), TabList).X;
            if (pointInTabList.X < left + container.ActualWidth / 2) return i;
        }
        return _panes.Count;
    }

    /// <summary>Removes a tab without closing its document, so another window can adopt it.</summary>
    internal void DetachPane(DocumentPane pane)
    {
        int index = _panes.IndexOf(pane);
        if (index < 0) return;
        PreservePendingTab(pane);
        bool wasActive = pane == _active || pane == _pendingPane;
        if (pane == _active || pane == _pendingPane) CancelTabSwitch();
        pane.PropertyChanged -= OnPanePropertyChanged;
        pane.ReloadRequested -= OnPaneReloadRequested;
        PaneHost.Children.Remove(pane);
        _panes.RemoveAt(index);
        if (_panes.Count > 0)
        {
            if (wasActive) Activate(_panes[Math.Min(index, _panes.Count - 1)]);
            else UpdateUi();
        }
        else
        {
            SetActive(null);
            if (AllWindows.Any(w => w != this)) Close();
        }
    }

    internal void AttachPane(DocumentPane pane, int index)
    {
        pane.PropertyChanged += OnPanePropertyChanged;
        pane.ReloadRequested += OnPaneReloadRequested;
        pane.Visibility = Visibility.Collapsed;
        pane.SetFullScreen(_fullScreen);
        PaneHost.Children.Add(pane);
        _panes.Insert(Math.Clamp(index, 0, _panes.Count), pane);
        Activate(pane);
    }

    private Point CursorPositionInDips()
    {
        GetCursorPos(out var p);
        var point = new Point(p.X, p.Y);
        return PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice.Transform(point) ?? point;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    // ================================================================ tabs

    private void OnHomeClick(object sender, RoutedEventArgs args)
    {
        if (_closing) return;
        _active?.SaveState();
        if (_fullScreen) ToggleFullScreen();
        if (TabList.SelectedItem != null) TabList.SelectedItem = null;
        else SetActive(null);
        HomeButton.Focus();
    }

    private void Activate(DocumentPane pane)
    {
        if (TabList.SelectedItem != pane) TabList.SelectedItem = pane;
        else SetActive(pane);
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SetActive(TabList.SelectedItem as DocumentPane);

    private void SetActive(DocumentPane? pane)
    {
        if (_closing || (pane != null && !_panes.Contains(pane))) return;
        if (pane != null && pane == _pendingPane) return;
        CancelTabSwitch();
        if (pane != null && pane != _active && pane.View.PageCount > 0 && pane.View.ViewportWidth > 0 &&
            _active is { IsVisible: true } current && _panes.Contains(current) && current.View.Document != null)
        {
            var request = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            _tabSwitchCancellation = request;
            _pendingPane = pane;
            pane.Opacity = 0;
            pane.IsHitTestVisible = false;
            pane.Visibility = Visibility.Visible;
            PaneHost.IsHitTestVisible = false;
            Toolbar.IsHitTestVisible = false;
            MenuButton.IsHitTestVisible = false;
            TabSwitchProgress.DataContext = pane.View;
            TabList.ScrollIntoView(pane);
            _tabSwitchTask = PrepareTabAsync(pane, request);
            return;
        }
        CommitActive(pane);
    }

    private async Task PrepareTabAsync(DocumentPane pane, CancellationTokenSource request)
    {
        try
        {
            try
            {
                do
                {
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    request.Token.ThrowIfCancellationRequested();
                    pane.UpdateLayout();
                    if (!await pane.View.PrepareForPresentationAsync(request.Token)) break;
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    request.Token.ThrowIfCancellationRequested();
                }
                while (!pane.View.IsReadyForPresentation);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            if (!_closing && ReferenceEquals(_tabSwitchCancellation, request) &&
                _panes.Contains(pane) && TabList.SelectedItem == pane)
                CommitActive(pane);
        }
        finally
        {
            if (ReferenceEquals(_tabSwitchCancellation, request))
            {
                CancelTabSwitch();
                TabList.SelectedItem = _active;
            }
            request.Dispose();
        }
    }

    private void CancelTabSwitch()
    {
        var pending = _pendingPane;
        _pendingPane = null;
        var request = _tabSwitchCancellation;
        _tabSwitchCancellation = null;
        request?.Cancel();
        if (pending != null)
        {
            if (pending != _active) pending.Visibility = Visibility.Collapsed;
            pending.Opacity = 1;
            pending.IsHitTestVisible = true;
        }
        PaneHost.IsHitTestVisible = true;
        Toolbar.IsHitTestVisible = true;
        MenuButton.IsHitTestVisible = true;
        TabSwitchProgress.DataContext = null;
    }

    private void CommitActive(DocumentPane? pane)
    {
        _active = pane;
        CancelTabSwitch();
        foreach (var p in _panes) p.Visibility = p == pane ? Visibility.Visible : Visibility.Collapsed;
        if (pane != null) TabList.ScrollIntoView(pane);
        UpdateUi();
        if (pane != null) Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!_closing && _active == pane) pane.FocusDocument();
        });
    }

    private void PreservePendingTab(DocumentPane removed)
    {
        if (removed == _active && _pendingPane is { } target && target != removed && _panes.Contains(target))
            CommitActive(target);
    }

    private void CloseTab(DocumentPane pane, bool remember = true)
    {
        int index = _panes.IndexOf(pane);
        if (index < 0) return;
        PreservePendingTab(pane);
        bool wasActive = pane == _active || pane == _pendingPane;
        if (wasActive) CancelTabSwitch();
        if (remember && !_closing)
        {
            var view = pane.View;
            var position = view.ReadingPosition;
            double horizontalRange = Math.Max(0, view.ExtentWidth - view.ViewportWidth);
            ClosedTabs.Add(new ClosedTab(pane.FilePath, index, position.Page, position.NormY,
                horizontalRange > 0 ? view.HorizontalOffset / horizontalRange : 0,
                view.ZoomMode, view.Zoom, view.Rotation, view.IsTwoPage, view.IsCoverPage, view.IsContinuous, view.IsHandTool));
            if (ClosedTabs.Count > MaxClosedTabs) ClosedTabs.RemoveAt(0);
            CommandManager.InvalidateRequerySuggested();
        }
        pane.PropertyChanged -= OnPanePropertyChanged;
        pane.ReloadRequested -= OnPaneReloadRequested;
        pane.Close();
        PaneHost.Children.Remove(pane);
        _panes.RemoveAt(index);
        if (_panes.Count > 0)
        {
            if (wasActive) Activate(_panes[Math.Min(index, _panes.Count - 1)]);
            else UpdateUi();
        }
        else SetActive(null);
        AppSettings.Save();
        // Like Edge: closing the last tab of an extra window closes that window.
        if (_panes.Count == 0 && AllWindows.Any(w => w != this)) Close();
    }

    private void OnCloseTabClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DocumentPane pane) CloseTab(pane);
    }

    private void OnTabListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle &&
            (e.OriginalSource as FrameworkElement)?.DataContext is DocumentPane pane)
        {
            CloseTab(pane);
            e.Handled = true;
        }
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        TabList.MaxWidth = Math.Max(0, TitleBar.ActualWidth - 340 - HomeButton.Width - HomeButton.Margin.Left - HomeButton.Margin.Right);
        UpdateTabListButton();
    }

    private void UpdateTabListButton() =>
        TabListButton.Visibility = _panes.Count * TabStripPanel.MinTabWidth > TabList.MaxWidth
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void OnTabListButtonClick(object sender, RoutedEventArgs e)
    {
        var menu = TabListButton.ContextMenu;
        menu.Items.Clear();
        foreach (var pane in _panes)
        {
            var item = new MenuItem
            {
                Header = pane.Title.Replace("_", "__"),
                ToolTip = pane.FilePath,
                IsChecked = pane == _active,
                Tag = new WeakReference<DocumentPane>(pane),
            };
            item.Click += OnTabListItemClick;
            menu.Items.Add(item);
        }
        OpenMenu(TabListButton);
    }

    private void OnTabListItemClick(object sender, RoutedEventArgs e)
    {
        if (!_closing && sender is MenuItem { Tag: WeakReference<DocumentPane> reference } &&
            reference.TryGetTarget(out var pane) && _panes.Contains(pane))
            Activate(pane);
    }

    private void CycleTab(int direction)
    {
        var selected = _pendingPane ?? _active;
        if (_panes.Count == 0 || (_panes.Count == 1 && selected != null)) return;
        int index = selected == null ? (direction < 0 ? _panes.Count - 1 : 0)
            : (_panes.IndexOf(selected) + direction + _panes.Count) % _panes.Count;
        Activate(_panes[index]);
    }

    private static DocumentPane? TabMenuPane(object sender) => (sender as FrameworkElement)?.DataContext as DocumentPane;

    private void OnTabMenuClose(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is { } pane) CloseTab(pane);
    }

    private void OnTabMenuCloseOthers(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is not { } keep) return;
        foreach (var pane in _panes.Where(p => p != keep).ToList()) CloseTab(pane);
        Activate(keep);
    }

    private void OnTabMenuCloseRight(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is not { } keep) return;
        foreach (var pane in _panes.Skip(_panes.IndexOf(keep) + 1).ToList()) CloseTab(pane);
    }

    private void OnTabMenuReload(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is { } pane) ReloadPane(pane);
    }

    private void OnTabMenuShowInFolder(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is { } pane) ShowInFolder(pane.FilePath);
    }

    private void OnTabMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (TabMenuPane(sender) is not { } pane) return;
        try { Clipboard.SetText(pane.FilePath); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    // ================================================================ UI state

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != _active || _active is not { } pane) return;
        if (e.PropertyName == nameof(DocumentPane.CurrentPageNumber))
        {
            if (!PageBox.IsKeyboardFocusWithin) PageBox.Text = pane.CurrentPageNumber.ToString();
            PrevPageButton.IsEnabled = pane.CurrentPageNumber > 1;
            NextPageButton.IsEnabled = pane.CurrentPageNumber < pane.PageCount;
            return;
        }
        if (e.PropertyName == nameof(DocumentPane.ZoomPercent))
        {
            if (!ZoomBox.IsKeyboardFocusWithin) SetZoomBoxText($"{pane.ZoomPercent}%");
            bool fitW = pane.ZoomMode == ZoomMode.FitWidth;
            SetFitButtonIcon(fitW);
            return;
        }
        UpdateUi();
    }

    private void UpdateUi()
    {
        var pane = _active;
        bool hasDoc = pane != null;
        if (hasDoc) CancelRecentSizes();
        bool hasTabs = _panes.Count > 0;
        DocumentTools.IsEnabled = hasDoc;
        SidebarToggle.IsEnabled = hasDoc;
        PrintButton.IsEnabled = hasDoc;
        SearchButton.IsEnabled = hasDoc;
        WelcomePanel.Visibility = hasDoc ? Visibility.Collapsed : Visibility.Visible;
        TitleBar.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        TabList.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        OpenTabButton.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabListButton();
        Toolbar.Visibility = hasDoc && !_fullScreen ? Visibility.Visible : Visibility.Collapsed;
        Title = hasDoc ? $"{pane!.Title} - PDF Air" : "PDF Air";
        if (!hasDoc) UpdateRecent();

        if (pane == null)
        {
            PageBox.Text = string.Empty;
            PageCountText.Text = string.Empty;
            SidebarToggle.Content = "\uEA5B";
            SetZoomBoxText(string.Empty);
            return;
        }

        if (!PageBox.IsKeyboardFocusWithin) PageBox.Text = pane.CurrentPageNumber.ToString();
        PageCountText.Text = $"/ {pane.PageCount}";
        PrevPageButton.IsEnabled = pane.CurrentPageNumber > 1;
        NextPageButton.IsEnabled = pane.CurrentPageNumber < pane.PageCount;
        // The icon itself shows the state (ClosePaneMirrored when open), so no checked highlight.
        SidebarToggle.Content = pane.IsSidebarOpen ? "\uEA49" : "\uEA5B";
        SidebarToggle.ToolTip = pane.IsSidebarOpen ? "Hide sidebar (F4)" : "Show sidebar (F4)";
        if (!ZoomBox.IsKeyboardFocusWithin) SetZoomBoxText($"{pane.ZoomPercent}%");
        bool fitWidth = pane.ZoomMode == ZoomMode.FitWidth;
        SetFitButtonIcon(fitWidth);
        HandToolButton.IsChecked = pane.IsHandTool;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateToolbarLayout);
    }

    private void SetFitButtonIcon(bool showFitPage)
    {
        FitPageGlyph.Visibility = showFitPage ? Visibility.Visible : Visibility.Collapsed;
        FitWidthGlyph.Visibility = showFitPage ? Visibility.Collapsed : Visibility.Visible;
        FitButton.ToolTip = showFitPage ? "Fit to page (Ctrl+0)" : "Fit to width (Ctrl+2)";
    }

    private void SetZoomBoxText(string text)
    {
        _updatingZoomBox = true;
        ZoomBox.SelectedIndex = -1;
        ZoomBox.Text = text;
        _updatingZoomBox = false;
    }

    private sealed record RecentFileItem(
        string FilePath,
        string FileName,
        string Directory,
        string OpenedLabel,
        string OpenedFull,
        string PageBadge,
        bool HasPageBadge,
        bool IsLast) : INotifyPropertyChanged
    {
        public string SizeLabel { get; private set; } = "...";
        public string SizeFull { get; private set; } = "Reading file size";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetFileSize(long? bytes)
        {
            SizeLabel = bytes is long size ? Formatting.FileSize(size) : "--";
            SizeFull = bytes is long exact ? Formatting.FileSize(exact, withExactBytes: true) : "File unavailable";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeFull)));
        }
    }

    private void UpdateRecent()
    {
        CancelRecentSizes();
        var settings = AppSettings.Current;
        var recent = settings.RecentFiles;
        bool hasRecent = recent.Count > 0;
        var culture = CultureInfo.CurrentCulture;
        var items = new List<RecentFileItem>(recent.Count);

        for (int i = 0; i < recent.Count; i++)
        {
            var entry = recent[i];
            string path = entry.Path;
            string openedLabel = string.Empty;
            string openedFull = string.Empty;
            if (entry.LastOpened != default)
            {
                var local = entry.LastOpened.ToLocalTime();
                openedFull = local.ToString("f", culture);
                openedLabel = (DateTime.Today - local.Date).Days switch
                {
                    0 => "Today",
                    1 => "Yesterday",
                    _ => local.ToString("d", culture)
                };
            }
            string pageBadge = entry.Page > 0 ? $"Page {entry.Page + 1}" : string.Empty;

            items.Add(new RecentFileItem(
                FilePath: path,
                FileName: Path.GetFileName(path),
                Directory: Path.GetDirectoryName(path) ?? string.Empty,
                OpenedLabel: openedLabel,
                OpenedFull: openedFull,
                PageBadge: pageBadge,
                HasPageBadge: pageBadge.Length > 0,
                IsLast: i == recent.Count - 1));
        }

        RecentList.ItemsSource = items;
        RecentCountText.Text = recent.Count.ToString();
        CompactDropZone.Visibility = hasRecent ? Visibility.Visible : Visibility.Collapsed;
        RecentSection.Visibility = hasRecent ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Visibility = hasRecent ? Visibility.Collapsed : Visibility.Visible;
        if (hasRecent)
        {
            var request = new CancellationTokenSource();
            _recentSizeCancellation = request;
            _recentSizeTask = LoadRecentSizesAsync(items, request);
        }
        else _recentSizeTask = Task.CompletedTask;
    }

    private void CancelRecentSizes()
    {
        var request = _recentSizeCancellation;
        _recentSizeCancellation = null;
        request?.Cancel();
    }

    private async Task LoadRecentSizesAsync(List<RecentFileItem> items, CancellationTokenSource request)
    {
        try { await Task.WhenAll(items.Select(item => LoadSizeAsync(item))); }
        finally
        {
            if (ReferenceEquals(_recentSizeCancellation, request)) _recentSizeCancellation = null;
            request.Dispose();
        }

        async Task LoadSizeAsync(RecentFileItem item)
        {
            var token = request.Token;
            try
            {
                await RecentSizeReads.WaitAsync(token);
                long? bytes;
                try { bytes = await Task.Run(() => ReadRecentFileSize(item.FilePath), token); }
                finally { RecentSizeReads.Release(); }
                if (!token.IsCancellationRequested && !_closing && ReferenceEquals(RecentList.ItemsSource, items))
                    item.SetFileSize(bytes);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static long? ReadRecentFileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private void OnRecentShowInFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string file) ShowInFolder(file);
    }

    private void OnRecentCopyPathClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string file) return;
        try { Clipboard.SetText(file); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void OnRemoveRecentClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string file) return;
        AppSettings.Current.RemoveRecent(file);
        AppSettings.Save();
        UpdateRecent();
    }

    private void OnClearRecentClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.ClearRecent();
        AppSettings.Save();
        UpdateRecent();
    }

    // ================================================================ toolbar handlers

    private void OnOpenClick(object sender, RoutedEventArgs e) => ShowOpenDialog();
    private void OnPrintClick(object sender, RoutedEventArgs e) => _active?.Print();
    private void OnPrevPageClick(object sender, RoutedEventArgs e) => _active?.PreviousPage();
    private void OnNextPageClick(object sender, RoutedEventArgs e) => _active?.NextPage();
    private void OnZoomInClick(object sender, RoutedEventArgs e) => _active?.ZoomIn();
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => _active?.ZoomOut();
    private void OnRotateRightClick(object sender, RoutedEventArgs e) => _active?.Rotate(1);
    private void OnSearchClick(object sender, RoutedEventArgs e) => _active?.ShowSearch();
    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnSidebarToggleClick(object sender, RoutedEventArgs e)
    {
        if (_active != null) _active.IsSidebarOpen = !_active.IsSidebarOpen;
    }

    private void OnFitClick(object sender, RoutedEventArgs e) =>
        _active?.SetZoomMode(_active.ZoomMode == ZoomMode.FitWidth ? ZoomMode.FitPage : ZoomMode.FitWidth);

    private void OnPageBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (_active == null) return;
        if (e.Key == Key.Enter)
        {
            if (int.TryParse(PageBox.Text.Trim(), out int page)) _active.GoToPage(page);
            PageBox.Text = _active.CurrentPageNumber.ToString();
            _active.FocusDocument();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            PageBox.Text = _active.CurrentPageNumber.ToString();
            _active.FocusDocument();
            e.Handled = true;
        }
    }

    private void OnPageBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, PageBox.SelectAll);

    private void OnPageBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_active != null) PageBox.Text = _active.CurrentPageNumber.ToString();
    }

    private void OnZoomSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingZoomBox || _active == null || ZoomBox.SelectedItem is not ComboBoxItem item) return;
        ApplyZoomText(item.Content as string ?? string.Empty);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            UpdateUi();
            _active?.FocusDocument();
        });
    }

    private void OnZoomBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (_active == null) return;
        if (e.Key == Key.Enter)
        {
            ApplyZoomText(ZoomBox.Text);
            _active.FocusDocument();
            UpdateUi();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _active.FocusDocument();
            UpdateUi();
            e.Handled = true;
        }
    }

    private void OnZoomBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ZoomBox.IsKeyboardFocusWithin) UpdateUi();
    }

    private void ApplyZoomText(string text)
    {
        if (_active == null) return;
        text = text.Trim();
        if (text.Equals("Actual size", StringComparison.OrdinalIgnoreCase)) _active.SetZoom(1);
        else if (text.Equals("Fit width", StringComparison.OrdinalIgnoreCase)) _active.SetZoomMode(ZoomMode.FitWidth);
        else if (text.Equals("Fit page", StringComparison.OrdinalIgnoreCase)) _active.SetZoomMode(ZoomMode.FitPage);
        else if (double.TryParse(text.TrimEnd('%', ' '), NumberStyles.Float, CultureInfo.CurrentCulture, out double percent) && percent > 0)
            _active.SetZoom(percent / 100);
    }

    private void OnViewMenuClick(object sender, RoutedEventArgs e)
    {
        if (_active == null) return;
        SinglePageMenuItem.IsChecked = !_active.IsTwoPage;
        TwoPageMenuItem.IsChecked = _active.IsTwoPage;
        CoverPageMenuItem.IsChecked = _active.IsCoverPage;
        CoverPageMenuItem.IsEnabled = _active.IsTwoPage;
        ContinuousMenuItem.IsChecked = _active.IsContinuous;
        OpenMenu(ViewMenuButton);
    }

    private void OnSinglePageClick(object sender, RoutedEventArgs e) => SetTwoPage(false);
    private void OnTwoPageClick(object sender, RoutedEventArgs e) => SetTwoPage(true);

    private void SetTwoPage(bool twoPage)
    {
        if (_active == null) return;
        _active.IsTwoPage = twoPage;
    }

    private void OnCoverPageClick(object sender, RoutedEventArgs e) => SetCoverPage(CoverPageMenuItem.IsChecked);

    private void SetCoverPage(bool cover)
    {
        if (_active == null) return;
        _active.IsCoverPage = cover;
    }

    private void OnContinuousClick(object sender, RoutedEventArgs e) => SetContinuous(ContinuousMenuItem.IsChecked);

    private void SetContinuous(bool continuous)
    {
        if (_active == null) return;
        _active.IsContinuous = continuous;
    }

    private void OnHandToolButtonClick(object sender, RoutedEventArgs e)
    {
        if (_active != null) _active.IsHandTool = HandToolButton.IsChecked == true;
    }

    // ================================================================ toolbar layout

    private double _secondaryToolsWidth;

    private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateToolbarLayout();

    // A panel's DesiredSize is clipped to the space it was offered; its children's are not.
    private static double NaturalWidth(Panel panel) =>
        panel.Children.OfType<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).Sum(c => c.DesiredSize.Width);

    /// <summary>
    /// Keeps the centre group truly centred when there is room; otherwise lets it shift, and in
    /// narrow windows moves rotate/hand/layout into the overflow menu.
    /// </summary>
    private void UpdateToolbarLayout()
    {
        if (Toolbar.ActualWidth <= 0 || !Toolbar.IsVisible) return;
        if (SecondaryTools.Visibility == Visibility.Visible && NaturalWidth(SecondaryTools) > 0)
            _secondaryToolsWidth = NaturalWidth(SecondaryTools);

        double left = NaturalWidth(LeftTools), right = NaturalWidth(RightTools);
        double center = NaturalWidth(DocumentTools);
        if (SecondaryTools.Visibility != Visibility.Visible) center += _secondaryToolsWidth - OverflowButton.DesiredSize.Width;
        double available = Toolbar.ActualWidth;

        bool showAll = left + center + right <= available;
        SecondaryTools.Visibility = showAll ? Visibility.Visible : Visibility.Collapsed;
        OverflowButton.Visibility = showAll ? Visibility.Collapsed : Visibility.Visible;

        bool symmetric = center + 2 * Math.Max(left, right) <= available;
        var star = new GridLength(1, GridUnitType.Star);
        ToolbarLeftColumn.Width = symmetric ? star : GridLength.Auto;
        ToolbarCenterColumn.Width = symmetric ? GridLength.Auto : star;
        ToolbarRightColumn.Width = symmetric ? star : GridLength.Auto;
    }

    private void OnOverflowClick(object sender, RoutedEventArgs e)
    {
        if (_active is not { } pane) return;
        var menu = OverflowButton.ContextMenu;
        menu.Items.Clear();

        MenuItem Item(string header, string? gesture, Action action, bool? isChecked = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty, IsEnabled = enabled };
            if (isChecked is bool check)
            {
                item.IsCheckable = true;
                item.IsChecked = check;
            }
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(Item("Rotate clockwise", "Ctrl+]", () => pane.Rotate(1)));
        menu.Items.Add(Item("Rotate counterclockwise", "Ctrl+[", () => pane.Rotate(-1)));
        menu.Items.Add(Item("Hand tool", "Ctrl+H", () => pane.IsHandTool = !pane.IsHandTool, pane.IsHandTool));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Single page", null, () => SetTwoPage(false), !pane.IsTwoPage));
        menu.Items.Add(Item("Two pages", null, () => SetTwoPage(true), pane.IsTwoPage));
        menu.Items.Add(Item("Show cover page in two-page view", null, () => SetCoverPage(!pane.IsCoverPage),
            pane.IsCoverPage, pane.IsTwoPage));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Continuous scrolling", null, () => SetContinuous(!pane.IsContinuous), pane.IsContinuous));
        OpenMenu(OverflowButton);
    }

    private void OnMenuClick(object sender, RoutedEventArgs e)
    {
        PrintMenuItem.IsEnabled = _active != null;
        PropertiesMenuItem.IsEnabled = _active != null;
        RecentMenuItem.Items.Clear();
        foreach (var entry in AppSettings.Current.RecentFiles)
        {
            string file = entry.Path;
            var item = new MenuItem { Header = file.Replace("_", "__"), ToolTip = file, Tag = file };
            item.Click += OnRecentClick;
            RecentMenuItem.Items.Add(item);
        }
        if (RecentMenuItem.Items.Count > 0)
        {
            RecentMenuItem.Items.Add(new Separator());
            var clear = new MenuItem { Header = "Clear recent files" };
            clear.Click += OnClearRecentClick;
            RecentMenuItem.Items.Add(clear);
        }
        RecentMenuItem.IsEnabled = RecentMenuItem.Items.Count > 0;
        OpenMenu(MenuButton);
    }

    private static void OpenMenu(Button button)
    {
        var menu = button.ContextMenu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string file) OpenFile(file);
    }

    private void OnPropertiesClick(object sender, RoutedEventArgs e) => ShowProperties();

    private async void ShowProperties()
    {
        if (_active == null) return;
        try
        {
            await PropertiesDialog.ShowAsync(this, _active.Document);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void ShowInFolder(string path)
    {
        if (!File.Exists(path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path } });
    }

    private void OnPreferencesClick(object sender, RoutedEventArgs e) => ShowPreferences();

    private void ShowPreferences() => PreferencesDialog.Show(this, _active == null ? null : ApplyPageDisplaySettings);

    private void ApplyPageDisplaySettings()
    {
        if (_active == null) return;
        var s = AppSettings.Current;
        _active.IsTwoPage = s.TwoPage;
        _active.IsCoverPage = s.CoverPage;
        _active.IsContinuous = s.Continuous;
        var zoom = s.GetDefaultZoom();
        var mode = Enum.Parse<ZoomMode>(zoom.ZoomMode);
        if (mode == ZoomMode.Custom) _active.SetZoom(zoom.Zoom);
        else _active.SetZoomMode(mode);
    }

    private void OnAboutClick(object sender, RoutedEventArgs e) => AboutDialog.Show(this);

    // ================================================================ full screen

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            _fullScreenController.Enter(this);
            SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        }
        else
        {
            _fullScreenController.Exit(this);
            ClearValue(BackgroundProperty);
        }
        UpdateChromeLayout();
        Toolbar.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        FullScreenButton.Content = _fullScreen ? "\uE73F" : "\uE740";
        FullScreenButton.ToolTip = _fullScreen ? "Exit full screen (F11)" : "Full screen (F11)";
        foreach (var pane in _panes) pane.SetFullScreen(_fullScreen);
        UpdateUi();
    }

    // ================================================================ keyboard

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        SetValue(IsKeyboardNavigationActivePropertyKey, false);
        base.OnPreviewMouseDown(e);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        SetValue(IsKeyboardNavigationActivePropertyKey, true);
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool inText = Keyboard.FocusedElement is TextBox or PasswordBox;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var pane = _active;
        bool handled = true;

        if (ctrl && key == Key.O) ShowOpenDialog();
        else if (ctrl && !shift && (key == Key.K || key == Key.OemComma)) ShowPreferences();
        else if (ctrl && shift && key == Key.T) _ = ReopenClosedTabAsync();
        else if (ctrl && (key == Key.W || key == Key.F4) && pane != null) CloseTab(_pendingPane ?? pane);
        else if (ctrl && key == Key.Tab) CycleTab(shift ? -1 : 1);
        else if (ctrl && key == Key.PageUp) CycleTab(-1);
        else if (ctrl && key == Key.PageDown) CycleTab(1);
        else if (key == Key.F11) ToggleFullScreen();
        else if (key == Key.Escape && _pendingPane != null && pane != null) Activate(pane);
        else if (_pendingPane != null) handled = !(key == Key.F4 && mods == ModifierKeys.Alt);
        else if (key == Key.Escape && _fullScreen && !inText &&
                 !(pane?.IsSearchOpen ?? false) && !(pane?.HasSelection ?? false)) ToggleFullScreen();
        else if (pane == null) handled = false;
        else if (key == Key.F5 || (ctrl && key == Key.R)) ReloadPane(pane);
        else if (ctrl && key == Key.P) pane.Print();
        else if (ctrl && key == Key.D) ShowProperties();
        else if (ctrl && key == Key.F) pane.ShowSearch(showResults: shift);
        else if (key == Key.F3) { if (shift) pane.FindPrevious(); else pane.FindNext(); }
        else if (ctrl && key == Key.G) { PageBox.Focus(); }
        else if (ctrl && key is Key.OemPlus or Key.Add) pane.ZoomIn();
        else if (ctrl && key is Key.OemMinus or Key.Subtract) pane.ZoomOut();
        else if (ctrl && key is Key.D0 or Key.NumPad0) pane.SetZoomMode(ZoomMode.FitPage);
        else if (ctrl && key is Key.D1 or Key.NumPad1) pane.SetZoom(1);
        else if (ctrl && key is Key.D2 or Key.NumPad2) pane.SetZoomMode(ZoomMode.FitWidth);
        else if (ctrl && key == Key.OemCloseBrackets) pane.Rotate(1);
        else if (ctrl && key == Key.OemOpenBrackets) pane.Rotate(-1);
        else if (key == Key.F4 && mods == ModifierKeys.None) pane.IsSidebarOpen = !pane.IsSidebarOpen;
        else if (key == Key.Left && mods == ModifierKeys.Alt) pane.GoBack();
        else if (key == Key.Right && mods == ModifierKeys.Alt) pane.GoForward();
        else if (ctrl && key == Key.H) pane.IsHandTool = !pane.IsHandTool;
        else if (inText) handled = false;
        else if (ctrl && key == Key.C) pane.CopySelection();
        else if (ctrl && key == Key.A) pane.SelectAll();
        else handled = false;

        if (handled) e.Handled = true;
    }
}
