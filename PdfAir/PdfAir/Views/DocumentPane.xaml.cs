using System.ComponentModel;
using System.IO;
using System.Printing;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PdfAir.Controls;
using PdfAir.Core;
using PdfAir.Core.Pdfium;

namespace PdfAir.Views;

public sealed class ThumbnailItem(DocumentPane owner, int index, double width, double height) : INotifyPropertyChanged
{
    private ImageSource? _image;

    public int Index { get; } = index;
    public string Label => (Index + 1).ToString();
    public double Width { get; } = width;
    public double Height { get; } = height;
    internal bool Requested { get; set; }

    /// <summary>Reading this from a realized container queues the thumbnail render.</summary>
    public ImageSource? Image
    {
        get
        {
            if (_image == null && !Requested) owner.RequestThumbnail(this);
            return _image;
        }
    }

    internal void SetImage(ImageSource? image)
    {
        _image = image;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => $"Page {Label}";
}

public partial class DocumentPane : UserControl, INotifyPropertyChanged
{
    private const double ThumbnailMaxWidth = 120;
    private const double ThumbnailMaxHeight = 160;
    private const int ThumbnailCacheSize = 40;
    private const int SearchPreviewCacheSize = 200;

    private readonly PdfDocument _document;
    private readonly List<ThumbnailItem> _thumbQueue = [];
    private readonly LinkedList<ThumbnailItem> _thumbCache = new();
    private readonly DispatcherTimer _searchDelay;
    private readonly DispatcherTimer _indicatorHide;
    private readonly DispatcherTimer _scrollSidebarSync;
    private bool _indicatorReady;
    private int _lastIndicatorPage = -1;
    private long _lastIndicatorTimerReset;
    private ThumbnailItem[] _thumbnails = [];
    private bool _thumbBusy;
    private bool _syncingThumbnail;
    private bool _sidebarOpen;
    private bool _showOutline;
    private bool _showSearchResults;
    private bool? _sidebarBeforeSearch;
    private bool _switchingSearchUi;
    private int _searchOpenVersion;
    private (string Text, bool MatchCase, bool WholeWord)? _searchedQuery;
    private int _searchedVersion = -1;
    private bool _syncingSearchResults;
    private SearchMatch? _lastSearchSelection;
    private readonly Dictionary<SearchMatch, SearchPreview> _searchPreviews = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<SearchMatch> _searchPreviewOrder = new();
    private readonly Queue<SearchMatch> _searchPreviewQueue = new();
    private readonly HashSet<SearchMatch> _visibleSearchPreviews = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ListBoxItem> _searchPreviewContainers = [];
    private CancellationTokenSource? _searchPreviewCancellation;
    private SearchMatch? _searchPreviewInFlight;
    private int _searchPreviewVersion = -1;
    private bool _searchPreviewBusy;
    private bool _searchPreviewRefreshScheduled;
    private bool _fullScreen;
    private bool _closed;
    private List<OutlineNode>? _outline;
    private PdfLink? _contextLink;
    private PdfImageInfo? _contextImage;
    private int _contextMenuVersion;
    private FileSystemWatcher? _watcher;

    /// <summary>Raised when the user asks to reload the file from disk.</summary>
    public event EventHandler? ReloadRequested;

    public DocumentPane(PdfDocument document)
    {
        _document = document;
        InitializeComponent();
        View.ImageOperationFailed += OnImageOperationFailed;

        var settings = AppSettings.Current;
        var state = settings.GetFileState(document.FilePath);
        var defaultZoom = settings.GetDefaultZoom();
        var zoomMode = Enum.TryParse<ZoomMode>(state == null ? defaultZoom.ZoomMode : state.ZoomMode, out var mode)
            ? mode : ZoomMode.FitWidth;
        double zoom = state?.Zoom ?? defaultZoom.Zoom;
        View.Load(document, state?.Page ?? 0, zoomMode, zoom, settings.TwoPage, settings.CoverPage, settings.Continuous);

        View.CurrentPageChanged += (_, _) => OnCurrentPageChanged();
        View.ZoomChanged += (_, _) => Notify(nameof(ZoomPercent));
        View.ViewModeChanged += (_, _) => OnViewModeChanged();
        View.SearchChanged += (_, _) => UpdateSearchStatus();
        SearchResultsList.ItemContainerGenerator.StatusChanged += (_, _) => ScheduleSearchPreviewRefresh();
        View.HistoryChanged += (_, _) => Notify(nameof(CanGoBack));
        View.Scrolled += (_, _) =>
        {
            ShowPageIndicator();
            ScheduleSidebarScrollSync();
        };
        OutlineTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler((_, _) => UpdateCurrentChapter()));
        OutlineTree.AddHandler(TreeViewItem.CollapsedEvent, new RoutedEventHandler((_, _) => UpdateCurrentChapter()));
        OutlineTree.MouseLeave += (_, _) => UpdateCurrentChapter(reveal: true);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                UpdateCurrentChapter(reveal: true);
                SyncSelectedThumbnail();
            }
            else
            {
                ClearThumbnailCache(requestMemoryTrim: true);
            }
            UpdateSearchResultsBinding();
        };

        _scrollSidebarSync = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(95) };
        _scrollSidebarSync.Tick += (_, _) =>
        {
            _scrollSidebarSync.Stop();
            UpdateCurrentChapter();
            SyncSelectedThumbnail();
        };

        _indicatorHide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _indicatorHide.Tick += (_, _) =>
        {
            _indicatorHide.Stop();
            PageIndicator.Visibility = Visibility.Collapsed;
        };
        // Skip the scrolls caused by restoring the last-read page on open.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _indicatorReady = true);

        _searchDelay = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(120) };
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            RunSearch();
        };

        _showOutline = true;
        SidebarColumn.Width = new GridLength(Math.Clamp(settings.SidebarWidth, 120, 480));
        BuildThumbnails();
        SetSidebarOpen(settings.SidebarVisible, persist: false);
        UpdateSidebarTab();
        LoadOutline();
        WatchFile();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Title;

    // Esc from anywhere in the pane (e.g. after clicking a result) closes the find bar.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && IsSearchOpen)
        {
            CloseSearch();
            e.Handled = true;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_thumbnails.Length > 0) BuildThumbnails();
    }

    public PdfDocument Document => _document;
    public string FilePath => _document.FilePath;
    public string Title => Path.GetFileName(_document.FilePath);
    public int PageCount => _document.PageCount;
    public int CurrentPageNumber => View.CurrentPage + 1;
    public int ZoomPercent => (int)Math.Round(View.Zoom * 100);
    public ZoomMode ZoomMode => View.ZoomMode;
    public bool CanGoBack => View.CanGoBack;
    public bool CanGoForward => View.CanGoForward;
    public bool IsTwoPage { get => View.IsTwoPage; set => View.IsTwoPage = value; }
    public bool IsCoverPage { get => View.IsCoverPage; set => View.IsCoverPage = value; }
    public bool HasSelection => View.HasSelection;
    public bool IsContinuous { get => View.IsContinuous; set => View.IsContinuous = value; }
    public bool IsHandTool { get => View.IsHandTool; set => View.IsHandTool = value; }

    public bool IsSidebarOpen
    {
        get => _sidebarOpen;
        set
        {
            if (_sidebarBeforeSearch.HasValue) _sidebarBeforeSearch = value;
            SetSidebarOpen(value, persist: true);
        }
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ================================================================ lifecycle

    public void SaveState() =>
        AppSettings.Current.SetFileState(FilePath, View.CurrentPage, View.ZoomMode.ToString(), View.Zoom);

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        UpdateSearchResultsBinding();
        _searchPreviews.Clear();
        _searchPreviewOrder.Clear();
        SaveState();
        _searchDelay.Stop();
        _indicatorHide.Stop();
        _scrollSidebarSync.Stop();
        ClearThumbnailCache();
        _watcher?.Dispose();
        _watcher = null;
        View.Unload();
        _document.Close();
    }

    public void FocusDocument() => View.Focus();

    // ================================================================ commands

    public void GoToPage(int pageNumber) => View.GoToPage(pageNumber - 1, recordHistory: true);
    public void NextPage() => View.NextPage();
    public void PreviousPage() => View.PreviousPage();
    public void FirstPage() => View.FirstPage();
    public void LastPage() => View.LastPage();
    public void GoBack() => View.GoBack();
    public void GoForward() => View.GoForward();
    public void ZoomIn() => View.ZoomIn();
    public void ZoomOut() => View.ZoomOut();
    public void SetZoom(double zoom) => View.SetZoom(zoom);
    public void SetZoomMode(ZoomMode mode) => View.SetZoomMode(mode);
    public void Rotate(int quarterTurns) => View.Rotate(quarterTurns);
    public void CopySelection() => View.CopySelection();
    public void SelectAll() => View.SelectAll();

    public void SetFullScreen(bool fullScreen)
    {
        _fullScreen = fullScreen;
        ApplySidebarVisibility();
        DocumentArea.CornerRadius = new CornerRadius(fullScreen || !_sidebarOpen ? 0 : 8, 0, 0, 0);
        DocumentArea.BorderThickness = fullScreen ? new Thickness(0) : new Thickness(_sidebarOpen ? 1 : 0, 1, 0, 0);
    }

    public void Print()
    {
        var dialog = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            MinPage = 1,
            MaxPage = (uint)PageCount,
            PageRange = new PageRange(1, PageCount),
        };
        if (dialog.ShowDialog() != true) return;

        List<int> pages;
        switch (dialog.PageRangeSelection)
        {
            case PageRangeSelection.CurrentPage:
                pages = [View.CurrentPage];
                break;
            case PageRangeSelection.UserPages:
                int from = Math.Clamp(Math.Min(dialog.PageRange.PageFrom, dialog.PageRange.PageTo), 1, PageCount);
                int to = Math.Clamp(Math.Max(dialog.PageRange.PageFrom, dialog.PageRange.PageTo), 1, PageCount);
                pages = Enumerable.Range(from - 1, to - from + 1).ToList();
                break;
            default:
                pages = Enumerable.Range(0, PageCount).ToList();
                break;
        }

        var printable = Rect.Empty;
        try
        {
            if (dialog.PrintQueue.GetPrintCapabilities(dialog.PrintTicket).PageImageableArea is { } area)
                printable = new Rect(area.OriginWidth, area.OriginHeight, area.ExtentWidth, area.ExtentHeight);
        }
        catch (PrintQueueException)
        {
        }

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var paginator = new PdfPrintPaginator(_document, pages,
                new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight), printable);
            dialog.PrintDocument(paginator, Title);
        }
        catch (Exception ex) when (ex is PrintQueueException or PrintSystemException or InvalidOperationException)
        {
            Mouse.OverrideCursor = null;
            MessageDialog.Show(Window.GetWindow(this), ex.Message, "Printing failed", MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    // ================================================================ view events

    private void ScheduleSidebarScrollSync()
    {
        _scrollSidebarSync.Stop();
        _scrollSidebarSync.Start();
    }

    private void OnCurrentPageChanged()
    {
        Notify(nameof(CurrentPageNumber));
        // Coalesce expensive outline layout / thumbnail realization while scrolling across pages.
        ScheduleSidebarScrollSync();
    }

    private void SyncSelectedThumbnail()
    {
        if (!_sidebarOpen || _fullScreen || _showOutline || _showSearchResults || View.CurrentPage >= _thumbnails.Length) return;
        _syncingThumbnail = true;
        ThumbnailList.SelectedIndex = View.CurrentPage;
        ThumbnailList.ScrollIntoView(_thumbnails[View.CurrentPage]);
        _syncingThumbnail = false;
    }

    private void ShowPageIndicator()
    {
        if (!_indicatorReady || PageCount < 2) return;
        if (View.CurrentPage != _lastIndicatorPage)
        {
            _lastIndicatorPage = View.CurrentPage;
            PageIndicatorText.Text = $"{_lastIndicatorPage + 1} / {PageCount}";
        }
        if (PageIndicator.Visibility != Visibility.Visible)
            PageIndicator.Visibility = Visibility.Visible;

        double height = PageIndicator.ActualHeight > 0 ? PageIndicator.ActualHeight : 26;
        // Stay clear of the find bar, which shares the top-right corner.
        double top = SearchPanel.Visibility == Visibility.Visible ? SearchPanel.Margin.Top + SearchPanel.ActualHeight + 8 : 8;
        double track = Math.Max(0, Scroller.ActualHeight - height - top - 8);
        // Translate on the render thread instead of mutating Margin (which invalidates Grid Arrange every pixel).
        PageIndicatorTransform.Y = Math.Round(top + View.VerticalFraction * track);

        long now = Environment.TickCount64;
        if (!_indicatorHide.IsEnabled || now - _lastIndicatorTimerReset >= 180)
        {
            _lastIndicatorTimerReset = now;
            _indicatorHide.Stop();
            _indicatorHide.Start();
        }
    }

    private void OnViewModeChanged()
    {
        Notify(nameof(IsTwoPage));
        Notify(nameof(IsContinuous));
        Notify(nameof(IsHandTool));
        UpdateCurrentChapter();
        if (_thumbnails.Length > 0 && _thumbnailRotation != View.Rotation) BuildThumbnails();
    }

    private async void OnViewContextMenuOpening(object sender, ContextMenuEventArgs e) =>
        await UpdateContextMenu(e.CursorLeft < 0 ? null : Mouse.GetPosition(View));

    private void OnViewContextMenuClosed(object sender, RoutedEventArgs e)
    {
        _contextMenuVersion++;
        View.CancelPendingSelection();
    }

    private async Task UpdateContextMenu(Point? point)
    {
        int version = ++_contextMenuVersion;
        View.CancelPendingSelection();
        _contextLink = point is { } position ? View.LinkAtPoint(position) : null;
        var linkVisibility = _contextLink != null ? Visibility.Visible : Visibility.Collapsed;
        OpenLinkMenuItem.Visibility = linkVisibility;
        CopyLinkMenuItem.Visibility = _contextLink?.Uri != null ? Visibility.Visible : Visibility.Collapsed;
        LinkSeparator.Visibility = linkVisibility;

        _contextImage = null;
        bool keepTextSelection = View.HasTextSelection &&
            (point == null || View.IsPointInTextSelection(point.Value));
        CopyMenuItem.Header = "Copy";
        CopyMenuItem.IsEnabled = keepTextSelection;
        SaveImageMenuItem.Visibility = Visibility.Collapsed;
        FindSelectionMenuItem.Visibility = keepTextSelection ? Visibility.Visible : Visibility.Collapsed;
        BackMenuItem.IsEnabled = View.CanGoBack;
        ForwardMenuItem.IsEnabled = View.CanGoForward;
        HandToolMenuItem.IsChecked = View.IsHandTool;
        if (!keepTextSelection)
        {
            var hitImage = point is { } imagePoint ? await View.ImageAtPointAsync(imagePoint) : null;
            if (_closed || version != _contextMenuVersion) return;
            if (hitImage != null)
            {
                View.SelectImage(hitImage);
                _contextImage = hitImage;
            }
            else if (point == null && View.SelectedImage is { } selected)
            {
                _contextImage = selected;
            }
        }

        bool hasImage = _contextImage != null;
        CopyMenuItem.Header = hasImage ? "Copy image" : "Copy";
        CopyMenuItem.IsEnabled = View.HasTextSelection || hasImage;
        SaveImageMenuItem.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        FindSelectionMenuItem.Visibility = View.HasTextSelection ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnImageOperationFailed(string message)
    {
        if (!_closed && Window.GetWindow(this) is { } owner)
            MessageDialog.Show(owner, message, "Image operation failed", MessageBoxImage.Error);
    }

    private void OnOpenLinkClick(object sender, RoutedEventArgs e)
    {
        if (_contextLink != null) View.OpenLink(_contextLink);
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        if (_contextLink?.Uri is not { } uri) return;
        try { Clipboard.SetText(uri); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void OnFindSelectionClick(object sender, RoutedEventArgs e) => ShowSearchCore(showResults: false, useSelection: true);
    private void OnHandToolClick(object sender, RoutedEventArgs e) => View.IsHandTool = HandToolMenuItem.IsChecked;

    private async void OnPropertiesClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } owner) return;
        try { await PropertiesDialog.ShowAsync(owner, _document); }
        catch (ObjectDisposedException) { }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (!View.HasTextSelection && _contextImage is { } image) View.CopyImage(image);
        else View.CopySelection();
    }

    private async void OnSaveImageClick(object sender, RoutedEventArgs e)
    {
        if ((_contextImage ?? View.SelectedImage) is not { } image) return;
        var bitmap = await View.GetImageBitmapAsync(image);
        if (_closed || bitmap == null || Window.GetWindow(this) is not { } owner) return;

        var dialog = new SaveFileDialog
        {
            Title = "Save image as",
            Filter = "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP Image (*.bmp)|*.bmp",
            FileName = $"image-page{image.Page + 1}.png",
            DefaultExt = ".png",
        };
        if (dialog.ShowDialog(owner) != true) return;

        try
        {
            var encoder = CreateImageEncoder(bitmap, dialog.FileName);
            using var stream = File.Create(dialog.FileName);
            encoder.Save(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageDialog.Show(owner, ex.Message, "Could not save image", MessageBoxImage.Error);
        }
    }

    private static BitmapEncoder CreateImageEncoder(BitmapSource bitmap, string fileName)
    {
        BitmapEncoder encoder = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        var source = encoder is PngBitmapEncoder ? bitmap : CompositeOnWhite(bitmap);
        encoder.Frames.Add(BitmapFrame.Create(source));
        return encoder;
    }

    private static BitmapSource CompositeOnWhite(BitmapSource bitmap)
    {
        var source = bitmap.Format == PixelFormats.Bgra32
            ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight;
        int stride = checked(width * 3);
        var pixels = new byte[checked(stride * height)];
        var row = new byte[checked(width * 4)];
        for (int rowIndex = 0; rowIndex < height; rowIndex++)
        {
            source.CopyPixels(new Int32Rect(0, rowIndex, width, 1), row, row.Length, 0);
            int output = rowIndex * stride;
            for (int column = 0; column < width; column++)
            {
                int input = column * 4;
                int alpha = row[input + 3];
                int white = 255 * (255 - alpha);
                for (int channel = 0; channel < 3; channel++)
                    pixels[output++] = (byte)((row[input + channel] * alpha + white + 127) / 255);
            }
        }
        var result = BitmapSource.Create(width, height, bitmap.DpiX, bitmap.DpiY, PixelFormats.Bgr24, null, pixels, stride);
        result.Freeze();
        return result;
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => View.SelectAll();
    private void OnBackClick(object sender, RoutedEventArgs e) => View.GoBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => View.GoForward();
    private void OnRotateClockwiseClick(object sender, RoutedEventArgs e) => View.Rotate(1);
    private void OnRotateCounterclockwiseClick(object sender, RoutedEventArgs e) => View.Rotate(-1);

    // ================================================================ sidebar

    private void SetSidebarOpen(bool open, bool persist)
    {
        _sidebarOpen = open;
        ApplySidebarVisibility();
        SetFullScreen(_fullScreen);
        if (open) OnCurrentPageChanged();
        if (persist) AppSettings.Current.SidebarVisible = open;
        Notify(nameof(IsSidebarOpen));
    }

    private void ApplySidebarVisibility()
    {
        bool wasVisible = Sidebar.Visibility == Visibility.Visible;
        bool visible = _sidebarOpen && (!_fullScreen || _showSearchResults);
        Sidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = Sidebar.Visibility;
        SidebarColumn.Width = visible
            ? new GridLength(Math.Clamp(Math.Max(AppSettings.Current.SidebarWidth, _showSearchResults ? 280 : 120), 120, 480))
            : new GridLength(0);
        if (!visible)
        {
            ClearThumbnailCache();
        }
        else if (!wasVisible)
        {
            UpdateCurrentChapter(reveal: true);
            SyncSelectedThumbnail();
        }
    }

    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e) =>
        AppSettings.Current.SidebarWidth = SidebarColumn.ActualWidth;

    private void OnThumbnailsTabChecked(object sender, RoutedEventArgs e)
    {
        if (!_showOutline && !_showSearchResults) return;
        LeaveSidebarSearch();
        _showOutline = false;
        _showSearchResults = false;
        UpdateSidebarTab();
        ApplySidebarVisibility();
        SyncSelectedThumbnail();
    }

    private void OnOutlineTabChecked(object sender, RoutedEventArgs e)
    {
        if (_showOutline && !_showSearchResults) return;
        LeaveSidebarSearch();
        _showOutline = true;
        _showSearchResults = false;
        ClearThumbnailCache();
        UpdateSidebarTab();
        ApplySidebarVisibility();
        UpdateCurrentChapter(reveal: true);
    }

    private void OnSearchResultsTabChecked(object sender, RoutedEventArgs args)
    {
        if (!_showSearchResults) ShowSearchCore(showResults: true, useSelection: false);
    }

    private void LeaveSidebarSearch()
    {
        if (!_showSearchResults) return;
        _searchOpenVersion++;
        _showSearchResults = false;
        SidebarSearchPanel.Visibility = Visibility.Collapsed;
        _sidebarBeforeSearch = null;
        _searchDelay.Stop();
        _searchedQuery = null;
        View.ClearSearch();
    }

    private void UpdateSidebarTab()
    {
        ThumbnailsTab.IsChecked = !_showOutline && !_showSearchResults;
        OutlineTab.IsChecked = _showOutline && !_showSearchResults;
        SearchResultsTab.IsChecked = _showSearchResults;
        SidebarTitle.Text = _showSearchResults ? "Search results" : _showOutline ? "Bookmarks" : "Pages";
        ThumbnailList.Visibility = !_showOutline && !_showSearchResults ? Visibility.Visible : Visibility.Collapsed;
        SidebarSearchPanel.Visibility = _showSearchResults ? Visibility.Visible : Visibility.Collapsed;
        SearchResultsList.Visibility = _showSearchResults ? Visibility.Visible : Visibility.Collapsed;
        bool hasOutline = _outline is { Count: > 0 };
        OutlineTree.Visibility = !_showSearchResults && _showOutline && hasOutline ? Visibility.Visible : Visibility.Collapsed;
        OutlineActions.Visibility = !_showSearchResults && _showOutline && _outline is { } o && o.Any(n => n.Children.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoOutlineText.Visibility = !_showSearchResults && _showOutline && _outline is { Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchStatus();
    }

    private async void LoadOutline()
    {
        try
        {
            _outline = await _document.GetOutlineAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _outline = [];
        }
        if (_closed) return;
        OutlineTree.ItemsSource = _outline;
        BuildOutlineIndex(_outline, []);
        if (_outline.Count == 0) _showOutline = false;
        UpdateSidebarTab();
        UpdateCurrentChapter();
        if (!_showOutline) OnCurrentPageChanged();
    }

    // Bookmarks in document order with their target destination, for highlighting the current chapter.
    private sealed class OutlineEntry(OutlineNode node, PdfDestination destination, Point? fallbackNorm, OutlineNode[] ancestors)
    {
        public OutlineNode Node { get; } = node;
        public PdfDestination Destination { get; } = destination;
        public int Page => Destination.PageIndex;
        public Point? FallbackNorm { get; } = fallbackNorm;
        public Point? ResolvedNorm { get; set; }
        public bool ResolveRequested { get; set; }
        public OutlineNode[] Ancestors { get; } = ancestors;
        public Point? NormPoint => ResolvedNorm ?? FallbackNorm;
    }

    private readonly List<OutlineEntry> _outlineIndex = [];
    private bool _outlinePagesMonotonic = true;
    private OutlineNode? _currentChapter;
    private OutlineNode? _clickedChapter;
    private int _clickedChapterPage = -1;
    private double? _clickedNormY;
    private bool _navigatingOutline;
    private int _outlineNavVersion;

    private void BuildOutlineIndex(List<OutlineNode> nodes, OutlineNode[] ancestors)
    {
        foreach (var node in nodes)
        {
            if (node.Destination is { } destination)
            {
                Point? fallback = null;
                if (destination.PageY is double py &&
                    destination.PageIndex >= 0 && destination.PageIndex < _document.PageSizes.Length)
                {
                    var size = _document.PageSizes[destination.PageIndex];
                    if (size.Width > 0 && size.Height > 0)
                    {
                        double nx = destination.PageX is double px ? Math.Clamp(px / size.Width, 0.0, 1.0) : 0.0;
                        double ny = Math.Clamp(1.0 - py / size.Height, 0.0, 1.0);
                        fallback = new Point(nx, ny);
                    }
                }
                if (_outlineIndex.Count > 0 && destination.PageIndex < _outlineIndex[^1].Page)
                    _outlinePagesMonotonic = false;
                _outlineIndex.Add(new OutlineEntry(node, destination, fallback, ancestors));
            }
            if (node.Children.Count > 0) BuildOutlineIndex(node.Children, [.. ancestors, node]);
        }
    }

    private int UpperBoundOutlinePage(int page)
    {
        int lo = 0, hi = _outlineIndex.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_outlineIndex[mid].Page <= page) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private async void EnsureOutlinePointsResolved(int page)
    {
        List<OutlineEntry>? toResolve = null;
        if (_outlinePagesMonotonic)
        {
            for (int i = UpperBoundOutlinePage(page) - 1; i >= 0 && _outlineIndex[i].Page == page; i--)
            {
                var entry = _outlineIndex[i];
                if (!entry.ResolveRequested && entry.Destination.PageY != null)
                {
                    entry.ResolveRequested = true;
                    (toResolve ??= []).Add(entry);
                }
            }
        }
        else
        {
            foreach (var entry in _outlineIndex)
            {
                if (entry.Page == page && !entry.ResolveRequested && entry.Destination.PageY != null)
                {
                    entry.ResolveRequested = true;
                    (toResolve ??= []).Add(entry);
                }
            }
        }
        if (toResolve == null) return;

        bool changed = false;
        foreach (var entry in toResolve)
        {
            try
            {
                var pt = await _document.GetDestinationPointAsync(entry.Destination);
                if (_closed) return;
                if (pt is Point resolved)
                {
                    entry.ResolvedNorm = new Point(Math.Clamp(resolved.X, 0.0, 1.0), Math.Clamp(resolved.Y, 0.0, 1.0));
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
        if (changed && !_closed) UpdateCurrentChapter();
    }

    private void UpdateCurrentChapter(bool reveal = false, bool expandToCurrent = false)
    {
        if (_closed || _outlineIndex.Count == 0) return;
        var (page, viewY) = View.ReadingPosition;
        EnsureOutlinePointsResolved(page);

        if (!_navigatingOutline && _clickedChapter != null &&
            (_clickedChapterPage != page || (_clickedNormY is double cy && Math.Abs(viewY - cy) > 0.04)))
        {
            _clickedChapter = null;
            _clickedChapterPage = -1;
            _clickedNormY = null;
        }

        const double eps = 0.015;
        OutlineEntry? best = null;
        double? bestViewY = null;
        if (_clickedChapter != null)
        {
            foreach (var entry in _outlineIndex)
            {
                if (entry.Node == _clickedChapter)
                {
                    best = entry;
                    break;
                }
            }
        }

        if (best == null)
        {
            if (_outlinePagesMonotonic)
            {
                int end = UpperBoundOutlinePage(page);
                // Walk backwards from the last bookmark at or before `page`; stop once an earlier page is settled.
                int targetPage = -1;
                int start = end;
                while (start > 0)
                {
                    var cand = _outlineIndex[start - 1];
                    double? candY = cand.NormPoint is Point pt ? View.ProjectToViewY(pt) : null;
                    if (cand.Page == page && candY is double ey && ey > viewY + eps)
                    {
                        start--;
                        continue;
                    }
                    targetPage = cand.Page;
                    break;
                }
                if (targetPage >= 0)
                {
                    int firstOnPage = start - 1;
                    while (firstOnPage > 0 && _outlineIndex[firstOnPage - 1].Page == targetPage)
                        firstOnPage--;

                    for (int i = firstOnPage; i < end && _outlineIndex[i].Page == targetPage; i++)
                    {
                        var entry = _outlineIndex[i];
                        double? entryViewY = entry.NormPoint is Point pt ? View.ProjectToViewY(pt) : null;
                        if (entry.Page == page && entryViewY is double ey && ey > viewY + eps) continue;
                        if (best == null)
                        {
                            best = entry;
                            bestViewY = entryViewY;
                        }
                        else if (entryViewY is double curY && (bestViewY is not double prevY || curY >= prevY - 1e-4))
                        {
                            best = entry;
                            bestViewY = curY;
                        }
                    }
                }
            }
            else
            {
                foreach (var entry in _outlineIndex)
                {
                    if (entry.Page > page) continue;
                    double? entryViewY = entry.NormPoint is Point pt ? View.ProjectToViewY(pt) : null;
                    if (entry.Page == page && entryViewY is double ey && ey > viewY + eps) continue;

                    if (best == null || entry.Page > best.Page)
                    {
                        best = entry;
                        bestViewY = entryViewY;
                    }
                    else if (entry.Page == best.Page)
                    {
                        if (entryViewY is double curY)
                        {
                            if (bestViewY is not double prevY || curY >= prevY - 1e-4)
                            {
                                best = entry;
                                bestViewY = curY;
                            }
                        }
                    }
                }
            }
        }

        // Do not force-expand collapsed branches during normal scrolling: highlight the deepest
        // visible ancestor instead. When explicitly requested, expand the path to the active bookmark.
        OutlineNode? visibleTarget = null;
        OutlineNode[] visibleAncestors = [];
        if (best != null)
        {
            if (expandToCurrent)
            {
                foreach (var ancestor in best.Ancestors) ancestor.IsExpanded = true;
                if (best.Node.Children.Count > 0) best.Node.IsExpanded = true;
            }
            visibleTarget = best.Node;
            visibleAncestors = best.Ancestors;
            for (int i = 0; i < best.Ancestors.Length; i++)
            {
                if (!best.Ancestors[i].IsExpanded)
                {
                    visibleTarget = best.Ancestors[i];
                    visibleAncestors = best.Ancestors[..i];
                    break;
                }
            }
        }

        if (visibleTarget != _currentChapter)
        {
            if (_currentChapter != null) _currentChapter.IsCurrent = false;
            _currentChapter = visibleTarget;
            if (visibleTarget != null) visibleTarget.IsCurrent = true;
        }
        else if (!reveal && !expandToCurrent) return;

        if (visibleTarget != null && _showOutline && _sidebarOpen && OutlineTree.IsVisible &&
            (expandToCurrent || !OutlineTree.IsMouseOver))
            RevealOutlineNode(visibleTarget, visibleAncestors, force: expandToCurrent);
    }

    private void RevealOutlineNode(OutlineNode node, OutlineNode[] ancestors, bool force = false)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_closed || !OutlineTree.IsVisible || (!force && OutlineTree.IsMouseOver) || _currentChapter != node) return;
            ItemsControl parent = OutlineTree;
            foreach (var item in ancestors.Append(node))
            {
                var container = parent.ItemContainerGenerator.ContainerFromItem(item) as TreeViewItem;
                if (container == null)
                {
                    int index = parent.Items.IndexOf(item);
                    if (index < 0) return;
                    if (FindItemsPanel(parent) is { } panel)
                    {
                        panel.BringIndexIntoViewPublic(index);
                        parent.UpdateLayout();
                        container = parent.ItemContainerGenerator.ContainerFromItem(item) as TreeViewItem;
                    }
                    if (container == null) return;
                }
                if (item == node)
                {
                    container.BringIntoView();
                }
                else
                {
                    container.UpdateLayout();
                }
                parent = container;
            }
        });
    }

    private static VirtualizingPanel? FindItemsPanel(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is VirtualizingPanel panel) return panel;
            if (child is TreeViewItem) continue;
            if (FindItemsPanel(child) is { } found) return found;
        }
        return null;
    }

    private async void NavigateToOutlineNode(OutlineNode node)
    {
        if (node.Destination is not { } destination) return;
        int version = ++_outlineNavVersion;
        _navigatingOutline = true;
        _clickedChapter = node;
        _clickedChapterPage = destination.PageIndex;
        _clickedNormY = null;
        UpdateCurrentChapter();
        bool navigated;
        try
        {
            navigated = await View.NavigateAsync(destination, presentWhenReady: true);
        }
        finally
        {
            if (version == _outlineNavVersion) _navigatingOutline = false;
        }
        if (_closed || version != _outlineNavVersion) return;
        if (!navigated)
        {
            _clickedChapter = null;
            UpdateCurrentChapter();
            return;
        }
        var pos = View.ReadingPosition;
        _clickedChapter = node;
        _clickedChapterPage = pos.Page;
        _clickedNormY = pos.NormY;
        UpdateCurrentChapter();
    }

    private void OnOutlineItemClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is OutlineNode node)
            NavigateToOutlineNode(node);
    }

    private void OnOutlineKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && OutlineTree.SelectedItem is OutlineNode node)
        {
            NavigateToOutlineNode(node);
            e.Handled = true;
        }
    }

    private void OnExpandCurrentBookmarkClick(object sender, RoutedEventArgs e)
    {
        UpdateCurrentChapter(reveal: true, expandToCurrent: true);
    }

    private void OnCollapseAllClick(object sender, RoutedEventArgs e)
    {
        CollapseAll(_outline);
        UpdateCurrentChapter();
    }

    private static void CollapseAll(List<OutlineNode>? nodes)
    {
        if (nodes == null) return;
        foreach (var node in nodes)
        {
            if (node.Children.Count == 0) continue;
            node.IsExpanded = false;
            CollapseAll(node.Children);
        }
    }

    // ================================================================ file change monitoring

    private void WatchFile()
    {
        try
        {
            var folder = Path.GetDirectoryName(FilePath);
            if (string.IsNullOrEmpty(folder)) return;
            _watcher = new FileSystemWatcher(folder, Path.GetFileName(FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler changed = (_, _) => Dispatcher.BeginInvoke(ShowFileChanged);
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(ShowFileChanged);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException)
        {
            // Some network shares don't support change notifications; reload stays available via F5.
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void ShowFileChanged()
    {
        if (!_closed && File.Exists(FilePath)) FileChangedBar.Visibility = Visibility.Visible;
    }

    private void OnReloadClick(object sender, RoutedEventArgs e) => ReloadRequested?.Invoke(this, EventArgs.Empty);

    private void OnDismissFileChangedClick(object sender, RoutedEventArgs e) =>
        FileChangedBar.Visibility = Visibility.Collapsed;

    // ================================================================ thumbnails

    private int _thumbnailRotation;

    private void ClearThumbnailCache(bool requestMemoryTrim = false)
    {
        foreach (var queued in _thumbQueue) queued.Requested = false;
        _thumbQueue.Clear();
        if (_thumbCache.Count == 0) return;
        foreach (var item in _thumbCache)
        {
            item.Requested = false;
            item.SetImage(null);
        }
        _thumbCache.Clear();
        if (requestMemoryTrim) MemoryTrim.Request();
    }

    private void BuildThumbnails()
    {
        _thumbnailRotation = View.Rotation;
        ClearThumbnailCache();
        bool swap = (_thumbnailRotation & 1) == 1;
        _thumbnails = new ThumbnailItem[PageCount];
        for (int i = 0; i < PageCount; i++)
        {
            var size = _document.PageSizes[i];
            double w = swap ? size.Height : size.Width, h = swap ? size.Width : size.Height;
            double scale = Math.Min(ThumbnailMaxWidth / w, ThumbnailMaxHeight / h);
            _thumbnails[i] = new ThumbnailItem(this, i, Math.Round(w * scale), Math.Round(h * scale));
        }
        _syncingThumbnail = true;
        ThumbnailList.ItemsSource = _thumbnails;
        _syncingThumbnail = false;
        OnCurrentPageChanged();
    }

    internal void RequestThumbnail(ThumbnailItem item)
    {
        item.Requested = true;
        _thumbQueue.Add(item);
        if (!_thumbBusy)
        {
            _thumbBusy = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, ProcessThumbnails);
        }
    }

    private async void ProcessThumbnails()
    {
        try
        {
            while (_thumbQueue.Count > 0 && !_closed)
            {
                // Newest first: those are the ones the user is looking at now.
                var item = _thumbQueue[^1];
                _thumbQueue.RemoveAt(_thumbQueue.Count - 1);
                if (!ReferenceEquals(ThumbnailList.ItemsSource, _thumbnails) ||
                    ThumbnailList.ItemContainerGenerator.ContainerFromItem(item) == null)
                {
                    item.Requested = false;
                    continue;
                }

                var dpi = VisualTreeHelper.GetDpi(this);
                int width = Math.Max(1, (int)Math.Round(item.Width * dpi.DpiScaleX));
                int height = Math.Max(1, (int)Math.Round(item.Height * dpi.DpiScaleY));
                try
                {
                    var bitmap = await _document.RenderAsync(item.Index, width, height, _thumbnailRotation, null,
                        false, WorkPriority.Low, cachePage: false);
                    if (_closed) return;
                    item.SetImage(bitmap);
                    _thumbCache.AddFirst(item);
                    while (_thumbCache.Count > ThumbnailCacheSize)
                    {
                        var old = _thumbCache.Last!.Value;
                        _thumbCache.RemoveLast();
                        old.Requested = false;
                        old.SetImage(null);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            }
        }
        finally
        {
            _thumbBusy = false;
        }
    }

    private void OnThumbnailSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingThumbnail || ThumbnailList.SelectedIndex < 0) return;
        if (ThumbnailList.SelectedIndex != View.CurrentPage) View.GoToPage(ThumbnailList.SelectedIndex);
    }

    // ================================================================ search

    public bool IsSearchOpen => SearchPanel.Visibility == Visibility.Visible || SidebarSearchPanel.Visibility == Visibility.Visible;

    private TextBox ActiveSearchBox => _showSearchResults ? SidebarSearchBox : SearchBox;

    private (string Text, bool MatchCase, bool WholeWord) CurrentSearchQuery => _showSearchResults
        ? (SidebarSearchBox.Text, SidebarMatchCaseToggle.IsChecked == true, SidebarWholeWordToggle.IsChecked == true)
        : (SearchBox.Text, MatchCaseToggle.IsChecked == true, WholeWordToggle.IsChecked == true);

    private void OnSearchPanelSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (PageIndicator.Visibility == Visibility.Visible) ShowPageIndicator();
    }

    private void OnDocumentAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SearchInput == null || SearchPanel == null) return;
        SearchInput.MaxWidth = Math.Max(0, e.NewSize.Width
            - DocumentArea.BorderThickness.Left - DocumentArea.BorderThickness.Right
            - SearchPanel.Margin.Left - SearchPanel.Margin.Right
            - SearchPanel.Padding.Left - SearchPanel.Padding.Right
            - SearchPanel.BorderThickness.Left - SearchPanel.BorderThickness.Right);
    }

    public void ShowSearch() => ShowSearch(showResults: false);

    public void ShowSearch(bool showResults) => ShowSearchCore(showResults, useSelection: true);

    private async void ShowSearchCore(bool showResults, bool useSelection)
    {
        if (_closed) return;
        int version = ++_searchOpenVersion;
        _searchDelay.Stop();
        _switchingSearchUi = true;
        try
        {
            SearchPanel.Visibility = showResults ? Visibility.Collapsed : Visibility.Visible;
            if (showResults)
            {
                _sidebarBeforeSearch ??= _sidebarOpen;
                _showSearchResults = true;
                _lastSearchSelection = null;
                ClearThumbnailCache();
                SetSidebarOpen(true, persist: false);
                UpdateSidebarTab();
            }
            else
            {
                _showSearchResults = false;
                UpdateSidebarTab();
                if (_sidebarBeforeSearch is bool open) SetSidebarOpen(open, persist: false);
                _sidebarBeforeSearch = null;
            }
        }
        finally { _switchingSearchUi = false; }
        RunSearch();
        var box = ActiveSearchBox;
        string initialText = box.Text;
        if (View.HasSelection && (useSelection || initialText.Length == 0))
        {
            var selected = await View.GetSelectedTextAsync();
            if (_closed || !IsSearchOpen || version != _searchOpenVersion || box.Text != initialText) return;
            var line = selected?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(line))
            {
                box.Text = line.Length > 100 ? line[..100] : line;
                RunSearch();
            }
        }
        box.Focus();
        box.SelectAll();
    }

    public void CloseSearch()
    {
        _searchOpenVersion++;
        SearchPanel.Visibility = Visibility.Collapsed;
        SidebarSearchPanel.Visibility = Visibility.Collapsed;
        _searchDelay.Stop();
        _showSearchResults = false;
        _searchedQuery = null;
        View.ClearSearch();
        UpdateSidebarTab();
        if (_sidebarBeforeSearch is bool open) SetSidebarOpen(open, persist: false);
        _sidebarBeforeSearch = null;
        View.Focus();
    }

    public void FindNext()
    {
        if (!IsSearchOpen) ShowSearchCore(showResults: false, useSelection: false);
        else if (_searchDelay.IsEnabled) RunSearch();
        else View.FindNext();
    }

    public void FindPrevious()
    {
        if (!IsSearchOpen) ShowSearchCore(showResults: false, useSelection: false);
        else if (_searchDelay.IsEnabled) RunSearch();
        else View.FindPrevious();
    }

    private void RunSearch()
    {
        if (_closed || _switchingSearchUi || !IsSearchOpen) return;
        _searchDelay.Stop();
        var query = CurrentSearchQuery;
        if (_searchedQuery != query || _searchedVersion != View.SearchVersion || View.SearchFailed)
        {
            _searchedQuery = query;
            View.Search(query.Text, query.MatchCase, query.WholeWord);
            _searchedVersion = View.SearchVersion;
        }
        UpdateSearchStatus();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SidebarSearchPlaceholder.Visibility = SidebarSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_switchingSearchUi || !IsSearchOpen || !ReferenceEquals(sender, ActiveSearchBox)) return;
        _searchDelay.Stop();
        if (ActiveSearchBox.Text.Length > 0) _searchDelay.Start();
        View.ClearSearch();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (_searchDelay.IsEnabled)
                {
                    _searchDelay.Stop();
                    RunSearch();
                }
                else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    View.FindPrevious();
                }
                else
                {
                    View.FindNext();
                }
                e.Handled = true;
                break;
            case Key.Escape:
                CloseSearch();
                e.Handled = true;
                break;
        }
    }

    private void OnSearchOptionClick(object sender, RoutedEventArgs e)
    {
        bool sidebar = ReferenceEquals(sender, SidebarMatchCaseToggle) || ReferenceEquals(sender, SidebarWholeWordToggle);
        if (!IsSearchOpen || sidebar != _showSearchResults) return;
        RunSearch();
    }

    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => View.FindPrevious();
    private void OnFindNextClick(object sender, RoutedEventArgs e) => View.FindNext();
    private void OnCloseSearchClick(object sender, RoutedEventArgs e) => CloseSearch();

    private void OnSearchResultSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncingSearchResults && SearchResultsList.SelectedItem is SearchMatch match) View.SelectSearchResult(match);
    }

    private void OnSearchResultClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SearchResultsList, source) is ListBoxItem { DataContext: SearchMatch match })
            View.SelectSearchResult(match);
    }

    private void OnSearchResultsKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && SearchResultsList.SelectedItem is SearchMatch match)
        {
            View.SelectSearchResult(match);
            View.Focus();
            args.Handled = true;
        }
    }

    private bool AreSearchPreviewsActive => !_closed && !_switchingSearchUi && IsVisible && IsSearchOpen && _showSearchResults &&
        _sidebarOpen && SearchResultsList.IsVisible;

    private void OnSearchResultsVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (View != null) UpdateSearchStatus();
    }

    private void OnSearchResultsScrollChanged(object sender, ScrollChangedEventArgs args) => ScheduleSearchPreviewRefresh();

    private void CancelSearchPreviewRequest()
    {
        _searchPreviewCancellation?.Cancel();
        _searchPreviewCancellation?.Dispose();
        _searchPreviewCancellation = null;
    }

    private void UntrackSearchPreviewContainer(ListBoxItem container)
    {
        container.DataContextChanged -= OnSearchPreviewDataContextChanged;
        container.Unloaded -= OnSearchPreviewContainerUnloaded;
        container.Tag = null;
        _searchPreviewContainers.Remove(container);
    }

    private void StopSearchPreviews()
    {
        CancelSearchPreviewRequest();
        _searchPreviewQueue.Clear();
        _visibleSearchPreviews.Clear();
        foreach (var container in _searchPreviewContainers.ToArray()) UntrackSearchPreviewContainer(container);
    }

    private void UpdateSearchResultsBinding()
    {
        if (_searchPreviewVersion != View.SearchVersion)
        {
            StopSearchPreviews();
            _searchPreviews.Clear();
            _searchPreviewOrder.Clear();
            _searchPreviewVersion = View.SearchVersion;
        }
        if (!AreSearchPreviewsActive)
        {
            StopSearchPreviews();
            _syncingSearchResults = true;
            try { SearchResultsList.ItemsSource = null; }
            finally { _syncingSearchResults = false; }
            _lastSearchSelection = null;
            return;
        }
        if (SearchResultsList.ItemsSource == null)
        {
            _syncingSearchResults = true;
            try { SearchResultsList.ItemsSource = View.SearchResults; }
            finally { _syncingSearchResults = false; }
        }
        ScheduleSearchPreviewRefresh();
    }

    private void OnSearchPreviewDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is ListBoxItem container) container.Tag = null;
        ScheduleSearchPreviewRefresh();
    }

    private void OnSearchPreviewContainerUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is ListBoxItem container) UntrackSearchPreviewContainer(container);
        ScheduleSearchPreviewRefresh();
    }

    private static IEnumerable<ListBoxItem> SearchPreviewContainers(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ListBoxItem container) yield return container;
            else
                foreach (var descendant in SearchPreviewContainers(child)) yield return descendant;
        }
    }

    private void ScheduleSearchPreviewRefresh()
    {
        if (_searchPreviewRefreshScheduled || !AreSearchPreviewsActive) return;
        _searchPreviewRefreshScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _searchPreviewRefreshScheduled = false;
            if (!AreSearchPreviewsActive) return;
            _visibleSearchPreviews.Clear();
            _searchPreviewQueue.Clear();
            var realized = SearchPreviewContainers(SearchResultsList).ToHashSet();
            foreach (var stale in _searchPreviewContainers.Where(container => !realized.Contains(container)).ToArray())
                UntrackSearchPreviewContainer(stale);
            foreach (var container in realized)
            {
                if (_searchPreviewContainers.Add(container))
                {
                    container.DataContextChanged += OnSearchPreviewDataContextChanged;
                    container.Unloaded += OnSearchPreviewContainerUnloaded;
                }
                if (container.DataContext is not SearchMatch match) continue;
                container.Tag = _searchPreviews.GetValueOrDefault(match);
                if (!container.IsVisible || container.ActualHeight <= 0) continue;
                var bounds = container.TransformToAncestor(SearchResultsList).TransformBounds(new Rect(container.RenderSize));
                if (bounds.Bottom <= 0 || bounds.Top >= SearchResultsList.ActualHeight) continue;
                _visibleSearchPreviews.Add(match);
                if (container.Tag == null && !ReferenceEquals(match, _searchPreviewInFlight)) _searchPreviewQueue.Enqueue(match);
            }
            if (_searchPreviewInFlight != null && !_visibleSearchPreviews.Contains(_searchPreviewInFlight)) CancelSearchPreviewRequest();
            ProcessSearchPreviews();
        });
    }

    private async void ProcessSearchPreviews()
    {
        if (_searchPreviewBusy || !AreSearchPreviewsActive || _searchPreviewQueue.Count == 0) return;
        _searchPreviewBusy = true;
        int version = View.SearchVersion;
        var cancellation = _searchPreviewCancellation ??= new CancellationTokenSource();
        var token = cancellation.Token;
        try
        {
            while (AreSearchPreviewsActive && version == View.SearchVersion && !token.IsCancellationRequested && _searchPreviewQueue.Count > 0)
            {
                var match = _searchPreviewQueue.Dequeue();
                if (!_visibleSearchPreviews.Contains(match) || _searchPreviews.ContainsKey(match)) continue;
                _searchPreviewInFlight = match;
                SearchPreview preview;
                try { preview = await _document.GetSearchPreviewAsync(match, token).WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    preview = new SearchPreview("Preview unavailable", string.Empty, string.Empty);
                }
                if (token.IsCancellationRequested || version != View.SearchVersion || !AreSearchPreviewsActive) break;
                if (!_visibleSearchPreviews.Contains(match)) continue;
                _searchPreviews.Add(match, preview);
                _searchPreviewOrder.Enqueue(match);
                while (_searchPreviews.Count > SearchPreviewCacheSize) _searchPreviews.Remove(_searchPreviewOrder.Dequeue());
                foreach (var container in _searchPreviewContainers)
                    if (ReferenceEquals(container.DataContext, match)) container.Tag = preview;
            }
        }
        finally
        {
            _searchPreviewInFlight = null;
            _searchPreviewBusy = false;
            if (AreSearchPreviewsActive && _searchPreviewQueue.Count > 0) ProcessSearchPreviews();
        }
    }

    private void UpdateSearchStatus()
    {
        int count = View.SearchMatchCount;
        bool searching = View.IsSearching || _searchDelay.IsEnabled;
        string text = ActiveSearchBox.Text;
        string empty = text.Length == 0 ? string.Empty
            : searching ? "Searching\u2026" : View.SearchFailed ? "Search failed" : "No results";
        string status = text.Length == 0 ? string.Empty
            : count == 0 ? empty
            : $"{View.SearchCurrentIndex + 1:N0} of {count:N0}{(searching || View.SearchResultsTruncated ? "+" : string.Empty)}{(View.SearchFailed ? " (incomplete)" : string.Empty)}";
        var statusText = _showSearchResults ? SidebarSearchStatusText : SearchStatusText;
        statusText.Text = status;
        statusText.Visibility = status.Length == 0 || _showSearchResults && count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchResultsEmpty.Text = empty;
        SearchResultsEmpty.Visibility = _showSearchResults && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchResultsBinding();
        if (SearchResultsList.ItemsSource == null) return;
        var current = View.CurrentSearchMatch;
        bool changed = !ReferenceEquals(current, _lastSearchSelection);
        _syncingSearchResults = true;
        try
        {
            SearchResultsList.SelectedItem = current;
            if (_showSearchResults && changed && current != null) SearchResultsList.ScrollIntoView(current);
        }
        finally { _syncingSearchResults = false; }
        _lastSearchSelection = current;
    }
}
