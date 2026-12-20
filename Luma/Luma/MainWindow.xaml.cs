using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Luma.Models;
using Luma.Services;
using Luma.Views;

namespace Luma;

public partial class MainWindow : Window
{
    private const string ListViewGlyph = "\uE8FD"; // BulletedList
    private const string GridViewGlyph = "\uF0E2"; // GridView

    private readonly AppStore _store = new();
    private readonly List<AppItem> _allApps = [];
    private readonly ObservableCollection<AppItem> _visibleApps = [];

    private GlobalHotkey? _hotkey;
    private TrayIcon? _trayIcon;
    private HwndSource? _hwndSource;

    private bool _preferListView;
    private int _selectedIndex = -1;
    private bool _isExiting;
    private string? _loadWarning;
    private string? _saveError;
    private string? _hotkeyWarning;
    private string? _activationWarning;
    private AppItem? _removedItem;
    private int _removedIndex;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    private Point _dragStartPoint;
    private AppItem? _dragSourceItem;
    private bool _isDraggingTile;
    private bool _suppressTileClick;

    public MainWindow()
    {
        InitializeComponent();

        GridItemsControl.ItemsSource = _visibleApps;
        ListItemsControl.ItemsSource = _visibleApps;

        _undoTimer.Tick += (_, _) => ClearUndo();
        DwmBackdrop.AttachAcrylic(this);
        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        if (_hwndSource is not null)
        {
            _hwndSource.AddHook(WndProc);
            _activationWarning = App.RegisterMainWindow(_hwndSource.Handle);
            UpdateStatus();
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _hotkey = new GlobalHotkey(this);
        _hotkey.Pressed += ToggleVisibility;
        bool hotkeyRegistered = _hotkey.RegisterCtrlAltSpace();
        UpdateHotkeyStatus(hotkeyRegistered);

        _trayIcon = new TrayIcon(this, hotkeyRegistered ? "Luma (Ctrl+Alt+Space)" : "Luma (shortcut unavailable)");
        _trayIcon.Selected += ShowAndFocus;
        _trayIcon.ContextRequested += ShowTrayMenu;

        LoadApps();
        FocusSearchBox();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)App.ShowWindowMessage && wParam == IntPtr.Zero && lParam == IntPtr.Zero)
        {
            handled = true;
            if (_isExiting)
            {
                return IntPtr.Zero;
            }

            if (IsLoaded)
            {
                ShowAndFocus();
            }
            else
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_isExiting)
                    {
                        ShowAndFocus();
                    }
                }, DispatcherPriority.Loaded);
            }
        }

        return IntPtr.Zero;
    }

    private void ShowTrayMenu(int x, int y)
    {
        var menu = new ContextMenu();

        // Defer until the menu and its foreground host window have closed.
        var openItem = new MenuItem { Header = "Open Luma" };
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowAndFocus, DispatcherPriority.Background);
        menu.Items.Add(openItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(ExitApplication, DispatcherPriority.Background);
        menu.Items.Add(exitItem);

        TrayMenu.Show(menu, x, y);
    }

    private void LoadApps()
    {
        _allApps.Clear();
        foreach (AppItem item in _store.Load())
        {
            item.IconImage = IconExtractor.GetIcon(item.Path);
            _allApps.Add(item);
        }

        _loadWarning = _store.LoadWarning;
        UpdateStatus();
        RefreshView();
    }

    private void UpdateHotkeyStatus(bool registered)
    {
        _hotkeyWarning = registered ? null : "Ctrl+Alt+Space could not be registered. It may be in use by another app. Open Luma from the tray icon.";
        UpdateStatus();
    }

    private bool SaveApps()
    {
        try
        {
            _store.Save(_allApps);
            _saveError = null;
            UpdateStatus();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _saveError = $"Changes have not been saved. {error.Message}";
            UpdateStatus();
            return false;
        }
    }

    private void UpdateStatus()
    {
        string message = string.Join(Environment.NewLine,
            new[] { _saveError, _loadWarning, _hotkeyWarning, _activationWarning }.Where(value => !string.IsNullOrWhiteSpace(value)));
        StatusPanel.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = message;
        StatusText.ToolTip = message;
        RetrySaveButton.Visibility = _saveError is null ? Visibility.Collapsed : Visibility.Visible;
        DismissStatusButton.Visibility = _saveError is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RetrySave_Click(object sender, RoutedEventArgs e) => SaveApps();

    private void DismissStatus_Click(object sender, RoutedEventArgs e)
    {
        _loadWarning = null;
        _hotkeyWarning = null;
        _activationWarning = null;
        UpdateStatus();
    }

    private void RefreshView()
    {
        string query = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        IEnumerable<AppItem> matched;
        if (string.IsNullOrEmpty(query))
        {
            matched = _allApps;
        }
        else
        {
            matched = _allApps
                .Select(a => (App: a, Rank: GetSearchRank(a, query)))
                .Where(m => m.Rank < int.MaxValue)
                .OrderBy(m => m.Rank)
                .ThenByDescending(m => m.App.LaunchCount)
                .Select(m => m.App);
        }

        _visibleApps.Clear();
        foreach (AppItem item in matched)
        {
            item.IsSelected = false;
            _visibleApps.Add(item);
        }

        bool showList = !string.IsNullOrEmpty(query) || _preferListView;
        ViewToggleButton.IsEnabled = string.IsNullOrEmpty(query);
        ViewToggleButton.Content = showList ? GridViewGlyph : ListViewGlyph;
        ViewToggleButton.ToolTip = !string.IsNullOrEmpty(query)
            ? "Search results use List View"
            : showList ? "Switch to Grid View" : "Switch to List View";
        AutomationProperties.SetName(ViewToggleButton, (string)ViewToggleButton.ToolTip);
        GridItemsControl.Visibility = _visibleApps.Count > 0 && !showList ? Visibility.Visible : Visibility.Collapsed;
        ListItemsControl.Visibility = _visibleApps.Count > 0 && showList ? Visibility.Visible : Visibility.Collapsed;
        EmptyStatePanel.Visibility = _visibleApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateText.Text = string.IsNullOrEmpty(query)
            ? "No apps yet. Click + Add or drop files here."
            : $"No apps matching \"{query}\"";

        if (_visibleApps.Count > 0)
        {
            if (!string.IsNullOrEmpty(query))
            {
                _selectedIndex = _selectedIndex < 0 ? 0 : Math.Clamp(_selectedIndex, 0, _visibleApps.Count - 1);
                _visibleApps[_selectedIndex].IsSelected = true;
            }
            else if (_selectedIndex >= 0 && _selectedIndex < _visibleApps.Count)
            {
                _visibleApps[_selectedIndex].IsSelected = true;
            }
            else
            {
                _selectedIndex = -1;
            }
        }
        else
        {
            _selectedIndex = -1;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_selectedIndex >= 0)
            {
                BringSelectionIntoView();
            }
            else
            {
                ContentScrollViewer.ScrollToTop();
            }
        }, DispatcherPriority.Loaded);
    }

    internal static int GetSearchRank(AppItem app, string query)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        static bool AnyWordStartsWith(string text, string query) =>
            text.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith(query, ignoreCase));

        if (app.Name.Equals(query, ignoreCase)) return 0;
        if (app.Name.StartsWith(query, ignoreCase)) return 1;
        if (AnyWordStartsWith(app.Name, query)) return 2;
        if (AnyWordStartsWith(app.Aliases, query)) return 3;
        if (app.Name.Contains(query, ignoreCase)) return 4;
        if (app.Aliases.Contains(query, ignoreCase)) return 5;

        string path = AppItem.NormalizePath(app.Path);
        if (Path.GetFileName(path).StartsWith(query, ignoreCase)) return 6;
        // Full-path matching only for path-like queries; otherwise "Program Files" etc. match everything.
        if (query.IndexOfAny(['\\', '/', ':']) >= 0 && path.Contains(query, ignoreCase)) return 7;
        return int.MaxValue;
    }

    private void ClearSelection()
    {
        if (_selectedIndex >= 0 && _selectedIndex < _visibleApps.Count)
        {
            _visibleApps[_selectedIndex].IsSelected = false;
        }

        _selectedIndex = -1;
    }

    private void UpdateSelection(int newIndex)
    {
        if (_visibleApps.Count == 0)
        {
            return;
        }

        if (_selectedIndex >= 0 && _selectedIndex < _visibleApps.Count)
        {
            _visibleApps[_selectedIndex].IsSelected = false;
        }

        _selectedIndex = Math.Clamp(newIndex, 0, _visibleApps.Count - 1);
        _visibleApps[_selectedIndex].IsSelected = true;

        BringSelectionIntoView();
    }

    private void BringSelectionIntoView()
    {
        ItemsControl activeControl = GridItemsControl.Visibility == Visibility.Visible
            ? GridItemsControl
            : ListItemsControl;
        if (activeControl.ItemContainerGenerator.ContainerFromIndex(_selectedIndex) is FrameworkElement container)
        {
            container.BringIntoView();
        }
    }

    private void ToggleVisibility()
    {
        if (IsVisible && IsActive && WindowState != WindowState.Minimized)
        {
            Hide();
        }
        else
        {
            ShowAndFocus();
        }
    }

    private void ShowAndFocus()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        WindowPlacement.EnsureOnScreen(hwnd);
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
            // Minimized windows are skipped above, so recheck once restored.
            WindowPlacement.EnsureOnScreen(hwnd);
        }
        if (App.TryActivateOwnedPopup(hwnd) || !App.IsWindowEnabled(hwnd))
        {
            return;
        }
        if (!IsActive && !Topmost)
        {
            Topmost = true;
            Topmost = false;
        }
        Activate();
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            ClearSelection();
        }
        FocusSearchBox();
    }

    private void FocusSearchBox()
    {
        Dispatcher.BeginInvoke(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void ExitApplication()
    {
        if (_isExiting)
        {
            return;
        }

        // A modal dialog is running a nested loop; bring it forward instead of tearing it down.
        if (!App.IsWindowEnabled(new WindowInteropHelper(this).Handle))
        {
            ShowAndFocus();
            return;
        }

        if (_saveError is not null && !SaveApps())
        {
            ShowAndFocus();
            if (!MessageDialog.Confirm(this, "Changes could not be saved. Exit and discard the unsaved changes?", "Luma",
                MessageBoxImage.Warning))
            {
                return;
            }
        }

        _isExiting = true;
        Application.Current.Shutdown();
    }

    internal bool PrepareForSessionEnd()
    {
        if (_saveError is not null && !SaveApps())
        {
            ShowAndFocus();
            return false;
        }

        _isExiting = true;
        return true;
    }

    private void LaunchApp(AppItem item, bool asAdmin = false)
    {
        if (AppLauncherService.TryLaunch(item, asAdmin, out string? error))
        {
            item.LaunchCount++;
            SaveApps();
        }
        else if (!string.IsNullOrWhiteSpace(error))
        {
            MessageDialog.Show(this, error, "Luma", MessageBoxImage.Warning);
        }
    }

    private void OpenAddDialog(string? presetName = null)
    {
        var dialog = new EditAppDialog(presetName: presetName) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            var newItem = new AppItem
            {
                Name = dialog.AppName,
                Path = dialog.AppPath,
                Aliases = dialog.AppAliases,
                Arguments = dialog.AppArguments,
                IconImage = IconExtractor.GetIcon(dialog.AppPath)
            };

            _allApps.Add(newItem);
            SaveApps();
            SearchBox.Clear();
            _selectedIndex = -1;
            RefreshView();
        }

        FocusSearchBox();
    }

    private void OpenEditDialog(AppItem item)
    {
        var dialog = new EditAppDialog(existing: item) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            IconExtractor.Invalidate(item.Path);
            item.Name = dialog.AppName;
            item.Path = dialog.AppPath;
            item.Aliases = dialog.AppAliases;
            item.Arguments = dialog.AppArguments;
            item.IconImage = IconExtractor.GetIcon(item.Path);

            SaveApps();
            RefreshView();
        }

        FocusSearchBox();
    }

    private void RemoveApp(AppItem item)
    {
        int index = _allApps.IndexOf(item);
        if (index < 0)
        {
            return;
        }

        _allApps.RemoveAt(index);
        _removedItem = item;
        _removedIndex = index;
        UndoText.Text = $"Removed {item.Name}";
        UndoText.ToolTip = UndoText.Text;
        UndoPanel.Visibility = Visibility.Visible;
        _undoTimer.Stop();
        _undoTimer.Start();
        SaveApps();
        RefreshView();
    }

    private void UndoRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_removedItem is null)
        {
            return;
        }

        int index = Math.Clamp(_removedIndex, 0, _allApps.Count);
        _allApps.Insert(index, _removedItem);
        ClearUndo();
        SearchBox.Clear();
        _selectedIndex = index;
        SaveApps();
        RefreshView();
        FocusSearchBox();
    }

    private void ClearUndo()
    {
        _undoTimer.Stop();
        _removedItem = null;
        UndoPanel.Visibility = Visibility.Collapsed;
    }

    private int GetGridColumns() => (int)FindResource("GridColumns");

    #region Window & Keyboard Events

    private bool CanDragFromContent(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase or TextBoxBase or ScrollBar or Thumb)
            {
                return false;
            }

            if (ReferenceEquals(source, ContentScrollViewer))
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : source is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void ContentScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ButtonState != MouseButtonState.Pressed || _isDraggingTile ||
            !CanDragFromContent(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _dragSourceItem = null;
        e.Handled = true;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Clear();
                FocusSearchBox();
            }
            else
            {
                Hide();
            }
            e.Handled = true;
            return;
        }

        bool searchFocused = SearchBox.IsKeyboardFocusWithin;
        bool itemFocused = Keyboard.FocusedElement is FrameworkElement { DataContext: AppItem };
        if (_visibleApps.Count == 0 || (!searchFocused && !itemFocused))
        {
            return;
        }

        bool isGrid = GridItemsControl.Visibility == Visibility.Visible;
        int cols = isGrid ? GetGridColumns() : 1;

        if (e.Key == Key.Enter && searchFocused)
        {
            if (_selectedIndex >= 0 && _selectedIndex < _visibleApps.Count)
            {
                bool asAdmin = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
                               Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                LaunchApp(_visibleApps[_selectedIndex], asAdmin);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Down)
        {
            UpdateSelection(_selectedIndex < 0 ? 0 : _selectedIndex + cols);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            UpdateSelection(_selectedIndex < 0 ? _visibleApps.Count - 1 : _selectedIndex - cols);
            e.Handled = true;
        }
        else if (isGrid && e.Key == Key.Right && (!SearchBox.IsFocused || SearchBox.CaretIndex == SearchBox.Text.Length))
        {
            UpdateSelection(_selectedIndex < 0 ? 0 : (_selectedIndex + 1) % _visibleApps.Count);
            e.Handled = true;
        }
        else if (isGrid && e.Key == Key.Left && (!SearchBox.IsFocused || SearchBox.CaretIndex == 0))
        {
            UpdateSelection(_selectedIndex < 0 ? _visibleApps.Count - 1 : (_selectedIndex - 1 + _visibleApps.Count) % _visibleApps.Count);
            e.Handled = true;
        }

        if (e.Handled && itemFocused)
        {
            ItemsControl activeControl = isGrid ? GridItemsControl : ListItemsControl;
            if (activeControl.ItemContainerGenerator.ContainerFromIndex(_selectedIndex) is ContentPresenter container)
            {
                container.UpdateLayout();
                if (VisualTreeHelper.GetChildrenCount(container) > 0 && VisualTreeHelper.GetChild(container, 0) is Button button)
                {
                    button.Focus();
                }
            }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _undoTimer.Stop();
        DetachActivationHook();
        _hotkey?.Dispose();
        _trayIcon?.Dispose();
    }

    private void DetachActivationHook()
    {
        if (_hwndSource is not null)
        {
            App.UnregisterMainWindow(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _selectedIndex = string.IsNullOrWhiteSpace(SearchBox.Text) ? -1 : 0;
        RefreshView();
    }

    private void ViewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            return;
        }

        _preferListView = !_preferListView;
        RefreshView();
        FocusSearchBox();
    }

    private void AddApp_Click(object sender, RoutedEventArgs e) => OpenAddDialog();

    private void AddAppFromEmpty_Click(object sender, RoutedEventArgs e) => OpenAddDialog(SearchBox.Text.Trim());

    private void HideWindow_Click(object sender, RoutedEventArgs e) => Hide();

    #endregion

    #region Item Click, Context Menu & Drag-and-Drop

    private void AppItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppItem item })
        {
            _dragStartPoint = e.GetPosition(this);
            _dragSourceItem = item;
            _isDraggingTile = false;
            _suppressTileClick = false;
        }
    }

    private void AppTile_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSourceItem is null || !string.IsNullOrEmpty(SearchBox.Text))
        {
            return;
        }

        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(pos.Y - _dragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            _isDraggingTile = true;
            _suppressTileClick = true;
            try
            {
                DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(AppItem), _dragSourceItem), DragDropEffects.Move);
            }
            finally
            {
                _isDraggingTile = false;
                _dragSourceItem = null;
                Dispatcher.BeginInvoke(() => _suppressTileClick = false, DispatcherPriority.Background);
            }
        }
    }

    private void AppItem_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppItem item })
        {
            int index = _visibleApps.IndexOf(item);
            if (index >= 0)
            {
                UpdateSelection(index);
            }
        }
    }

    private void AppItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isDraggingTile || _suppressTileClick)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: AppItem item })
        {
            int idx = _visibleApps.IndexOf(item);
            if (idx >= 0)
            {
                UpdateSelection(idx);
            }

            bool asAdmin = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
                           Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            LaunchApp(item, asAdmin);
        }
    }

    private void AppTile_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(AppItem)))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void AppTile_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(AppItem)))
        {
            return;
        }

        if (e.Data.GetData(typeof(AppItem)) is AppItem source &&
            sender is FrameworkElement { DataContext: AppItem target } &&
            !ReferenceEquals(source, target))
        {
            int fromIndex = _allApps.IndexOf(source);
            int toIndex = _allApps.IndexOf(target);
            if (fromIndex >= 0 && toIndex >= 0)
            {
                _allApps.RemoveAt(fromIndex);
                _allApps.Insert(toIndex, source);
                SaveApps();
                _selectedIndex = toIndex;
                RefreshView();
            }
        }

        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            int addedCount = 0;
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                string normalized = AppItem.NormalizePath(path);
                if (_allApps.Any(a => string.Equals(AppItem.NormalizePath(a.Path), normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string name = Directory.Exists(normalized)
                    ? new DirectoryInfo(normalized).Name
                    : Path.GetFileNameWithoutExtension(normalized);

                var item = new AppItem
                {
                    Name = string.IsNullOrWhiteSpace(name) ? normalized : name,
                    Path = normalized,
                    IconImage = IconExtractor.GetIcon(normalized)
                };

                _allApps.Add(item);
                addedCount++;
            }

            if (addedCount > 0)
            {
                SaveApps();
                SearchBox.Clear();
                RefreshView();
            }
        }
    }

    private AppItem? GetContextItem(object sender)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: AppItem item } } })
        {
            return item;
        }
        return null;
    }

    private void AppItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppItem item })
        {
            int idx = _visibleApps.IndexOf(item);
            if (idx >= 0)
            {
                UpdateSelection(idx);
            }
        }
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextItem(sender) is { } item) LaunchApp(item);
    }

    private void MenuRunAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextItem(sender) is { } item) LaunchApp(item, asAdmin: true);
    }

    private void MenuOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextItem(sender) is { } item) AppLauncherService.OpenLocation(item);
    }

    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextItem(sender) is { } item) OpenEditDialog(item);
    }

    private void MenuRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextItem(sender) is { } item) RemoveApp(item);
    }

    #endregion
}
