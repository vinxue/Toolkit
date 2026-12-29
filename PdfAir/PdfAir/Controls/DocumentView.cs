using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfAir.Core;
using PdfAir.Core.Pdfium;

namespace PdfAir.Controls;

public enum ZoomMode { Custom, FitWidth, FitPage }

/// <summary>
/// Virtualized page surface hosted in a ScrollViewer. Visible pages and an idle-time lookahead
/// are rendered on the PDFium thread; stale bitmaps are stretched until fresh ones arrive.
/// </summary>
public sealed class DocumentView : FrameworkElement, IScrollInfo
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 8;
    private static readonly double[] ZoomSteps =
        [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6.4, 8];

    private const double PageGap = 12;
    private const double OuterMargin = 16;
    private const double LineStep = 48;
    private const double MinThumbLength = 30;
    // Pages up to ~3.2 MP (including FitPage on 4K) render directly in one crisp pass;
    // larger surfaces use exact-sized frozen 768x768 BitmapSource tiles (no PushClip, static GPU textures).
    private const long DirectRenderPixelLimit = 3_200_000;
    private const long TiledPreviewPixelLimit = 650_000;
    private const long BaseCacheBudgetBytes = 32L << 20;
    private const long TileCacheBudgetBytes = 64L << 20;
    private const int MaxPendingBaseRenders = 2;
    private const int TileSize = 768;
    private const int MaxPendingTileRenders = 3;
    private const int MaxLinksCachePages = 64;
    private const int MaxSearchResults = 10000;
    private const int SearchPublishBatchSize = 128;

    private static readonly Brush ShadowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x16, 0, 0, 0)));
    private static readonly Brush ShadowBrush2 = Freeze(new SolidColorBrush(Color.FromArgb(0x0C, 0, 0, 0)));
    private static readonly Brush HitBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xD0, 0x00)));
    private static readonly Brush CurrentHitBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0x80, 0x00)));
    private static readonly Brush SelectionBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x78, 0xD4)));
    private static readonly Pen SelectionBorderPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x78, 0xD4))), 1.5));

    private readonly record struct RenderKey(int Width, int Height, int Rotation);
    private readonly record struct TileId(int Page, RenderKey Key, int TileX, int TileY);
    private readonly record struct TextPos(int Page, int Index);
    private readonly record struct Anchor(int Page, double FX, double FY, Point ViewPoint);

    private sealed class RenderLayer : FrameworkElement
    {
        private readonly Action<DrawingContext> _render;

        public RenderLayer(Action<DrawingContext> render)
        {
            _render = render;
            IsHitTestVisible = false;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
        }

        protected override void OnRender(DrawingContext dc) => _render(dc);
    }

    private sealed class PageImage(BitmapSource bitmap, RenderKey key, Int32Rect region)
    {
        public BitmapSource Bitmap { get; } = bitmap;
        public RenderKey Key { get; } = key;
        public Int32Rect Region { get; } = region;
        public long LastUse { get; set; }
        public long Bytes => (long)Region.Width * Region.Height * 4;
    }

    private sealed class PendingRender(RenderKey key)
    {
        public RenderKey Key { get; } = key;
        public CancellationTokenSource Cts { get; } = new();
    }

    private sealed class TileEntry(TileId id, BitmapSource bitmap, Int32Rect region)
    {
        public TileId Id { get; } = id;
        public BitmapSource Bitmap { get; } = bitmap;
        public Int32Rect Region { get; } = region;
        public long LastUse { get; set; }
        public long Bytes => (long)Region.Width * Region.Height * 4;
    }

    private sealed class PendingTile
    {
        public CancellationTokenSource Cts { get; } = new();
    }

    private enum DragMode { None, Select, Pan, Link }

    private PdfDocument? _doc;
    private Size[] _pagePts = [];
    private Rect[] _pageRects = [];
    private List<int[]> _spreads = [];
    private int[] _spreadOfPage = [];
    private double[] _spreadTop = [];
    private double[] _spreadBottom = [];
    private double[] _spreadWidth = [];
    private double[] _spreadZoom = [];
    private int _currentSpread;

    private double _zoom = 1;
    private ZoomMode _zoomMode = ZoomMode.FitWidth;
    private int _rotation;
    private bool _twoPage;
    private bool _continuous = true;
    private Size _extent;
    private Size _viewport;
    private Vector _offset;
    private int _currentPage;
    private int _pinnedPage = -1;
    private int? _pendingInitialPage;

    private readonly RenderLayer _pageLayer;
    private readonly RenderLayer _overlayLayer;

    private readonly Dictionary<int, PageImage> _images = [];
    private readonly Dictionary<int, PendingRender> _pendingBase = [];
    private readonly Dictionary<int, RenderKey> _failed = [];
    private readonly Dictionary<TileId, TileEntry> _tiles = [];
    private readonly Dictionary<TileId, PendingTile> _pendingTiles = [];
    private readonly HashSet<TileId> _failedTiles = [];
    private long _tileCacheBytes;
    private long _tileBytesInFlight;
    private long _useTick;
    private bool _renderScheduled;
    private bool _renderDeferred;
    private bool _debounceDetailNeeded;
    private int _renderJobsInFlight;
    private long _renderBytesInFlight;
    private int _prefetchDirection = 1;
    private readonly DispatcherTimer _idlePrefetchDelay;
    private readonly DispatcherTimer _coalesceFlushTimer;
    private readonly DispatcherTimer _navigationTimer;
    private CancellationTokenSource? _navigationCancellation;
    private TaskCompletionSource<bool>? _navigationCompletion;
    private DrawingGroup? _navigationPageDrawing;
    private DrawingGroup? _navigationOverlayDrawing;
    private (int Page, double Fraction)? _navigationOrigin;
    private bool _navigationTargetResolved;
    private bool _preparingPresentation;
    private long _navigationStarted;

    private readonly Dictionary<int, PdfLink[]> _links = [];
    private readonly HashSet<int> _linksRequested = [];
    private readonly Dictionary<int, PdfImageInfo[]> _pageImages = [];
    private readonly Dictionary<int, Task<PdfImageInfo[]>> _pageImageRequests = [];
    private readonly Dictionary<PdfImageInfo, Task<PdfImageInfo?>> _imageVisibilityRequests = [];
    private readonly HashSet<int> _textLayoutsRequested = [];

    private TextPos? _selAnchor;
    private TextPos? _selActive;
    private PdfImageInfo? _selectedImage;
    private Point? _pendingImageClick;
    private Dictionary<int, Rect[]> _selRects = [];
    private readonly HashSet<int> _selRequested = [];
    private int _selVersion;
    private int _selSession;
    private bool _selQueryBusy;
    private Point? _selQueryPending;

    private readonly ObservableCollection<SearchMatch> _hits = [];
    private readonly Dictionary<int, List<SearchMatch>> _hitsByPage = [];
    private int _currentHit = -1;
    private CancellationTokenSource? _searchCts;
    private bool _publishingSearchResults;

    private DragMode _drag;
    private Point _downPoint;
    private Vector _downOffset;
    private bool _dragMoved;
    private bool _clearSelectionOnPanClick;
    private PdfLink? _pressedLink;
    private bool _hoverBusy;
    private Point? _hoverPending;
    private readonly DispatcherTimer _autoScroll;
    private double _flipAccumulator;
    private long _lastFlipTick;
    private readonly List<(int Page, double Fraction)> _history = [];
    private readonly List<(int Page, double Fraction)> _forward = [];
    private bool _handTool;
    private bool _coverPage;
    private bool _spaceHeld;
    private bool _spacePanned;

    public DocumentView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        _pageLayer = new RenderLayer(RenderPages);
        _overlayLayer = new RenderLayer(RenderOverlay);
        RenderOptions.SetBitmapScalingMode(_pageLayer, BitmapScalingMode.Linear);
        AddVisualChild(_pageLayer);
        AddVisualChild(_overlayLayer);

        _autoScroll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScroll.Tick += (_, _) => AutoScrollTick();
        _idlePrefetchDelay = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _idlePrefetchDelay.Tick += (_, _) =>
        {
            _idlePrefetchDelay.Stop();
            ProcessTileRenders();
        };
        _coalesceFlushTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _coalesceFlushTimer.Tick += (_, _) =>
        {
            _coalesceFlushTimer.Stop();
            InvalidatePages();
        };
        _navigationTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _navigationTimer.Tick += (_, _) =>
        {
            if (_navigationCompletion == null) return;
            if (Environment.TickCount64 - _navigationStarted >= 10000)
            {
                CancelNavigation();
                ScheduleRender();
            }
            else
            {
                IsNavigationLoading = true;
                UpdateNavigationPresentation();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) ScheduleRender();
            else ReleaseCache();
        };
    }

    protected override int VisualChildrenCount => 2;

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _pageLayer,
        1 => _overlayLayer,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        var p = hitTestParameters.HitPoint;
        return p.X >= 0 && p.Y >= 0 && p.X <= RenderSize.Width && p.Y <= RenderSize.Height
            ? new PointHitTestResult(this, p)
            : null;
    }

    private void InvalidateAllLayers()
    {
        _pageLayer.InvalidateVisual();
        _overlayLayer.InvalidateVisual();
    }

    private void InvalidatePages() => _pageLayer.InvalidateVisual();

    private void SchedulePageRedraw()
    {
        if (_navigationCompletion != null)
        {
            UpdateNavigationPresentation();
            return;
        }
        if (!_coalesceFlushTimer.IsEnabled) _coalesceFlushTimer.Start();
    }

    private void InvalidateOverlay() => _overlayLayer.InvalidateVisual();

    public event EventHandler? CurrentPageChanged;
    public event EventHandler? ZoomChanged;
    public event EventHandler? ViewModeChanged;
    public event EventHandler? SearchChanged;
    public event EventHandler? HistoryChanged;
    public event EventHandler? Scrolled;
    public event Action<string>? ImageOperationFailed;

    public static readonly DependencyProperty IsNavigationLoadingProperty = DependencyProperty.Register(
        nameof(IsNavigationLoading), typeof(bool), typeof(DocumentView), new PropertyMetadata(false));

    public bool IsNavigationLoading
    {
        get => (bool)GetValue(IsNavigationLoadingProperty);
        private set => SetValue(IsNavigationLoadingProperty, value);
    }

    /// <summary>Vertical scroll position, 0 (top) to 1 (bottom).</summary>
    public double VerticalFraction => ScrollRange > 0 ? _offset.Y / ScrollRange : 0;

    public PdfDocument? Document => _doc;
    public int PageCount => _pagePts.Length;
    public int CurrentPage => _currentPage;
    public double Zoom => _zoom;
    public ZoomMode ZoomMode => _zoomMode;
    public int Rotation => _rotation;
    public bool CanGoBack => _history.Count > 0;
    public bool CanGoForward => _forward.Count > 0;
    public bool HasTextSelection => _selAnchor != null && _selActive != null;
    public bool HasImageSelection => _selectedImage != null;
    public bool HasSelection => HasTextSelection || HasImageSelection;
    public PdfImageInfo? SelectedImage => _selectedImage;
    public int SearchMatchCount => _hits.Count;
    public int SearchCurrentIndex => _currentHit;
    public bool IsSearching { get; private set; }
    public IReadOnlyList<SearchMatch> SearchResults => _hits;
    public SearchMatch? CurrentSearchMatch => (uint)_currentHit < (uint)_hits.Count ? _hits[_currentHit] : null;
    public bool SearchResultsTruncated { get; private set; }
    public bool SearchFailed { get; private set; }
    internal int SearchVersion { get; private set; }

    public bool IsTwoPage
    {
        get => _twoPage;
        set
        {
            if (_twoPage == value) return;
            ChangeLayout(() =>
            {
                _twoPage = value;
                BuildSpreads();
                _currentSpread = _spreadOfPage.Length > 0 ? _spreadOfPage[_currentPage] : 0;
            });
            ViewModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>In two-page view, show page 1 alone so book spreads pair up as printed.</summary>
    public bool IsCoverPage
    {
        get => _coverPage;
        set
        {
            if (_coverPage == value) return;
            ChangeLayout(() =>
            {
                _coverPage = value;
                BuildSpreads();
                _currentSpread = _spreadOfPage.Length > 0 ? _spreadOfPage[_currentPage] : 0;
            });
            ViewModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsContinuous
    {
        get => _continuous;
        set
        {
            if (_continuous == value) return;
            int page = _currentPage;
            _continuous = value;
            if (_spreadOfPage.Length > 0) _currentSpread = _spreadOfPage[page];
            Relayout();
            GoToPage(page);
            InvalidateAllLayers();
            ScheduleRender();
            ViewModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsHandTool
    {
        get => _handTool;
        set
        {
            _handTool = value;
            Cursor = value ? HandCursors.Open(this) : null;
            ViewModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // ================================================================ document

    public void Load(PdfDocument document, int initialPage, ZoomMode zoomMode, double zoom, bool twoPage, bool coverPage, bool continuous)
    {
        Unload();
        _doc = document;
        _pagePts = document.PageSizes;
        _zoomMode = zoomMode;
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        _twoPage = twoPage;
        _coverPage = coverPage;
        _continuous = continuous;
        _rotation = 0;
        _currentPage = Math.Clamp(initialPage, 0, Math.Max(0, PageCount - 1));
        BuildSpreads();
        _currentSpread = PageCount > 0 ? _spreadOfPage[_currentPage] : 0;
        _pendingInitialPage = _currentPage;
        if (_viewport.Width > 0 && _viewport.Height > 0) ApplyViewport(_viewport, force: true);
        InvalidateMeasure();
        InvalidateAllLayers();
    }

    public void Unload()
    {
        CancelNavigation();
        _hoverPending = null;
        _clearSelectionOnPanClick = false;
        _idlePrefetchDelay.Stop();
        _coalesceFlushTimer.Stop();
        _renderDeferred = false;
        _debounceDetailNeeded = false;
        _prefetchDirection = 1;
        InvalidateSelectionQueries();
        CancelSearch();
        _hits.Clear();
        _hitsByPage.Clear();
        _currentHit = -1;
        foreach (var p in _pendingBase.Values) p.Cts.Cancel();
        foreach (var p in _pendingTiles.Values) p.Cts.Cancel();
        _pendingBase.Clear();
        _pendingTiles.Clear();
        _images.Clear();
        _tiles.Clear();
        _tileCacheBytes = 0;
        _failed.Clear();
        _failedTiles.Clear();
        _links.Clear();
        _linksRequested.Clear();
        _pageImages.Clear();
        _pageImageRequests.Clear();
        _imageVisibilityRequests.Clear();
        _textLayoutsRequested.Clear();
        _selAnchor = _selActive = null;
        _selectedImage = null;
        _pendingImageClick = null;
        _selRects = [];
        _selRequested.Clear();
        _history.Clear();
        _forward.Clear();
        _doc = null;
        _pagePts = [];
        _spreads = [];
        _pageRects = [];
        _spreadOfPage = [];
        _offset = default;
        _extent = default;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateAllLayers();
        MemoryTrim.Request();
    }

    // ================================================================ layout

    private void BuildSpreads()
    {
        int n = _pagePts.Length;
        _spreads = new List<int[]>(n);
        _spreadOfPage = new int[n];
        for (int i = 0; i < n;)
        {
            bool alone = !_twoPage || i + 1 >= n || (_coverPage && i == 0);
            int[] spread = alone ? [i] : [i, i + 1];
            foreach (var p in spread) _spreadOfPage[p] = _spreads.Count;
            _spreads.Add(spread);
            i += spread.Length;
        }
        _spreadTop = new double[_spreads.Count];
        _spreadBottom = new double[_spreads.Count];
        _spreadWidth = new double[_spreads.Count];
        _spreadZoom = new double[_spreads.Count];
        _pageRects = new Rect[n];
    }

    private Size PageSizeAt(int page, double zoom)
    {
        var s = _pagePts[page];
        double k = zoom * 96.0 / 72.0;
        return (_rotation & 1) == 0 ? new Size(s.Width * k, s.Height * k) : new Size(s.Height * k, s.Width * k);
    }

    private double PageZoom(int page) =>
        page < _spreadOfPage.Length && _spreadZoom.Length > 0 ? _spreadZoom[_spreadOfPage[page]] : _zoom;

    private (int Width, int Height) PixelSize(int page, DpiScale dpi)
    {
        var s = PageSizeAt(page, PageZoom(page));
        return (Math.Max(1, (int)Math.Round(s.Width * dpi.DpiScaleX)), Math.Max(1, (int)Math.Round(s.Height * dpi.DpiScaleY)));
    }

    // Fit modes size every spread on its own, so a few landscape pages don't shrink the portrait ones.
    private double FitZoom(int spread)
    {
        double availW = Math.Max(40, _viewport.Width - 2 * OuterMargin);
        double availH = Math.Max(40, _viewport.Height - 2 * OuterMargin);
        double w = 0, h = 0;
        foreach (var p in _spreads[spread])
        {
            var size = PageSizeAt(p, 1);
            w += size.Width;
            h = Math.Max(h, size.Height);
        }
        double z = (availW - PageGap * (_spreads[spread].Length - 1)) / w;
        if (_zoomMode == ZoomMode.FitPage) z = Math.Min(z, availH / h);
        return Math.Clamp(z, MinZoom, MaxZoom);
    }

    private void Relayout()
    {
        if (_doc == null || _spreads.Count == 0)
        {
            _extent = default;
            _offset = default;
            ScrollOwner?.InvalidateScrollInfo();
            return;
        }

        for (int s = 0; s < _spreads.Count; s++)
            _spreadZoom[s] = _zoomMode == ZoomMode.Custom ? _zoom : FitZoom(s);
        if (_zoomMode != ZoomMode.Custom) _zoom = PageZoom(_currentPage);
        Array.Fill(_pageRects, Rect.Empty);

        int first = _continuous ? 0 : _currentSpread, last = _continuous ? _spreads.Count - 1 : _currentSpread;
        double y = OuterMargin, maxW = 0;
        for (int s = first; s <= last; s++)
        {
            double w = PageGap * (_spreads[s].Length - 1), h = 0;
            foreach (var p in _spreads[s])
            {
                var size = PageSizeAt(p, _spreadZoom[s]);
                w += size.Width;
                h = Math.Max(h, size.Height);
            }
            _spreadTop[s] = y;
            _spreadBottom[s] = y + h;
            _spreadWidth[s] = w;
            y += h + PageGap;
            maxW = Math.Max(maxW, w);
        }

        double extentW = maxW + 2 * OuterMargin;
        double extentH = y - PageGap + OuterMargin;
        double contentW = Math.Max(extentW, _viewport.Width);
        double shiftY = !_continuous && extentH < _viewport.Height ? (_viewport.Height - extentH) / 2 : 0;

        for (int s = first; s <= last; s++)
        {
            _spreadTop[s] += shiftY;
            _spreadBottom[s] += shiftY;
            double rowH = _spreadBottom[s] - _spreadTop[s];
            double x = (contentW - _spreadWidth[s]) / 2;
            foreach (var p in _spreads[s])
            {
                var size = PageSizeAt(p, _spreadZoom[s]);
                _pageRects[p] = new Rect(x, _spreadTop[s] + (rowH - size.Height) / 2, size.Width, size.Height);
                x += size.Width + PageGap;
            }
        }

        _extent = new Size(extentW, extentH);
        _offset = new Vector(
            Math.Clamp(_offset.X, 0, Math.Max(0, _extent.Width - _viewport.Width)),
            Math.Clamp(_offset.Y, 0, Math.Max(0, _extent.Height - _viewport.Height)));
        ScrollOwner?.InvalidateScrollInfo();
    }

    private (int First, int Last) VisibleSpreads()
    {
        int count = _spreads.Count;
        if (count == 0) return (0, -1);
        if (!_continuous) return (_currentSpread, _currentSpread);

        double top = _offset.Y, bottom = _offset.Y + _viewport.Height;
        int lo = 0, hi = count - 1, first = count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_spreadBottom[mid] >= top) { first = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        int last = first;
        while (last + 1 < count && _spreadTop[last + 1] <= bottom) last++;
        return (first, last);
    }

    private IEnumerable<int> VisiblePages()
    {
        var (first, last) = VisibleSpreads();
        for (int s = first; s <= last; s++)
            foreach (var p in _spreads[s]) yield return p;
    }

    private bool IsPageVisible(int page)
    {
        var r = _pageRects[page];
        return !r.IsEmpty && r.Bottom > _offset.Y && r.Top < _offset.Y + _viewport.Height;
    }

    private void UpdateCurrentPage()
    {
        if (_doc == null || _spreads.Count == 0) return;
        int page;
        if (_pinnedPage >= 0 && _pinnedPage < PageCount && IsPageVisible(_pinnedPage))
        {
            page = _pinnedPage;
        }
        else
        {
            _pinnedPage = -1;
            page = _currentPage;
            if (!_continuous)
            {
                page = _spreads[_currentSpread][0];
            }
            else
            {
                var (first, last) = VisibleSpreads();
                double best = -1;
                for (int s = first; s <= last; s++)
                {
                    double visible = Math.Min(_spreadBottom[s], _offset.Y + _viewport.Height) - Math.Max(_spreadTop[s], _offset.Y);
                    if (visible > best + 0.5)
                    {
                        best = visible;
                        page = _spreads[s][0];
                    }
                }
            }
        }

        if (page != _currentPage)
        {
            _currentPage = page;
            CurrentPageChanged?.Invoke(this, EventArgs.Empty);
            // In fit modes the reported zoom follows the page being read.
            if (_zoomMode != ZoomMode.Custom && PageZoom(page) != _zoom)
            {
                _zoom = PageZoom(page);
                ZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private Anchor? CaptureAnchor(Point viewPoint)
    {
        if (_doc == null || _spreads.Count == 0) return null;
        double ax = viewPoint.X + _offset.X, ay = viewPoint.Y + _offset.Y;
        int spread = _continuous ? SpreadAtY(ay) : _currentSpread;
        int page = _spreads[spread][^1];
        foreach (var p in _spreads[spread])
        {
            if (_pageRects[p].Right + PageGap / 2 >= ax)
            {
                page = p;
                break;
            }
        }
        var r = _pageRects[page];
        if (r.IsEmpty) return null;
        return new Anchor(page, (ax - r.X) / r.Width, (ay - r.Y) / r.Height, viewPoint);
    }

    private void RestoreAnchor(Anchor? anchor)
    {
        if (anchor is not { } a || _pageRects.Length <= a.Page || _pageRects[a.Page].IsEmpty)
        {
            SetOffset(_offset.X, _offset.Y, user: false);
            return;
        }
        var r = _pageRects[a.Page];
        SetOffset(r.X + a.FX * r.Width - a.ViewPoint.X, r.Y + a.FY * r.Height - a.ViewPoint.Y, user: false);
    }

    private int SpreadAtY(double y)
    {
        int lo = 0, hi = _spreads.Count - 1, result = _spreads.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_spreadBottom[mid] + PageGap / 2 >= y) { result = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        return result;
    }

    private void ChangeLayout(Action change, Point? anchorPoint = null)
    {
        CancelNavigation();
        var anchor = CaptureAnchor(anchorPoint ?? new Point(_viewport.Width / 2, _viewport.Height / 2));
        double oldZoom = _zoom;
        var oldMode = _zoomMode;
        change();
        Relayout();
        RestoreAnchor(anchor);
        _debounceDetailNeeded = true;
        InvalidateAllLayers();
        UpdateCurrentPage();
        ScheduleRender();
        if (oldZoom != _zoom || oldMode != _zoomMode) ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyViewport(Size size, bool force = false)
    {
        if (!force && size == _viewport) return;
        var anchor = _pendingInitialPage == null ? CaptureAnchor(new Point(0, 0)) : null;
        double oldZoom = _zoom;
        _viewport = size;
        Relayout();
        if (_pendingInitialPage is int page && size.Width > 0 && size.Height > 0 && _doc != null)
        {
            _pendingInitialPage = null;
            GoToPage(page);
        }
        else
        {
            RestoreAnchor(anchor);
        }
        _debounceDetailNeeded = true;
        InvalidateAllLayers();
        ScheduleRender();
        if (oldZoom != _zoom) ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
        ApplyViewport(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = new Rect(finalSize);
        _pageLayer.Arrange(bounds);
        _overlayLayer.Arrange(bounds);
        ApplyViewport(finalSize);
        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_preparingPresentation) CancelNavigation();
        if (_drag == DragMode.Pan) Cursor = HandCursors.Grab(this);
        else if (_handTool) Cursor = HandCursors.Open(this);
        _debounceDetailNeeded = true;
        InvalidateAllLayers();
        ScheduleRender();
    }

    // ================================================================ zoom / rotate / navigate

    public void SetZoom(double zoom, Point? anchor = null)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (_zoomMode == ZoomMode.Custom && Math.Abs(zoom - _zoom) < 1e-4) return;
        ChangeLayout(() =>
        {
            _zoomMode = ZoomMode.Custom;
            _zoom = zoom;
        }, anchor);
    }

    public void SetZoomMode(ZoomMode mode)
    {
        if (mode == ZoomMode.Custom) return;
        ChangeLayout(() => _zoomMode = mode);
    }

    public void ZoomIn(Point? anchor = null) =>
        SetZoom(ZoomSteps.FirstOrDefault(z => z > _zoom + 0.001, MaxZoom), anchor);

    public void ZoomOut(Point? anchor = null) =>
        SetZoom(ZoomSteps.LastOrDefault(z => z < _zoom - 0.001, MinZoom), anchor);

    public void Rotate(int quarterTurns)
    {
        ChangeLayout(() => _rotation = ((_rotation + quarterTurns) % 4 + 4) % 4);
        ViewModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void GoToPage(int page, Point? norm = null, bool recordHistory = false)
    {
        CancelNavigation();
        GoToPageCore(page, norm, recordHistory);
    }

    private void GoToPageCore(int page, Point? norm, bool recordHistory)
    {
        if (_doc == null || PageCount == 0) return;
        page = Math.Clamp(page, 0, PageCount - 1);
        if (page != _currentPage) _prefetchDirection = page > _currentPage ? 1 : -1;
        if (recordHistory) PushHistory();

        if (!_continuous && _spreadOfPage[page] != _currentSpread)
        {
            _currentSpread = _spreadOfPage[page];
            double oldZoom = _zoom;
            Relayout();
            if (oldZoom != _zoom) ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        var r = _pageRects[page];
        if (r.IsEmpty) return;
        double x = _offset.X;
        double y = _spreadOfPage[page] == 0 || !_continuous ? 0 : r.Y - PageGap / 2;
        if (norm is Point n)
        {
            var target = MapPoint(r, n);
            y = target.Y - 8;
            if (target.X < _offset.X || target.X > _offset.X + _viewport.Width) x = target.X - 16;
        }
        SetOffset(x, y, user: false);
        _pinnedPage = page;
        BeginDirectJump();
        InvalidateAllLayers();
        UpdateCurrentPage();
        ScheduleRender();
    }

    public void NextPage()
    {
        if (PageCount == 0) return;
        int spread = _spreadOfPage[_currentPage];
        if (spread + 1 < _spreads.Count) GoToPage(_spreads[spread + 1][0]);
    }

    public void PreviousPage()
    {
        if (PageCount == 0) return;
        int spread = _spreadOfPage[_currentPage];
        if (spread > 0) GoToPage(_spreads[spread - 1][0]);
    }

    public void FirstPage() => GoToPage(0);

    public void LastPage()
    {
        if (PageCount == 0) return;
        GoToPage(PageCount - 1);
        SetOffset(_offset.X, double.MaxValue, user: false);
        _pinnedPage = PageCount - 1;
        UpdateCurrentPage();
    }

    internal bool IsReadyForPresentation => IsMeasureValid && IsArrangeValid && IsViewportSharp(out _);

    internal async Task<bool> PrepareForPresentationAsync(CancellationToken cancellationToken)
    {
        CancelNavigation();
        if (_doc == null || !IsVisible || cancellationToken.IsCancellationRequested) return false;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigationCompletion = completion;
        _navigationTargetResolved = true;
        _preparingPresentation = true;
        _navigationStarted = Environment.TickCount64;
        _navigationTimer.Start();
        _coalesceFlushTimer.Stop();
        ScheduleRender();
        UpdateNavigationPresentation();
        try { return await completion.Task.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
        finally
        {
            if (ReferenceEquals(_navigationCompletion, completion)) FinishNavigationPresentation(false);
        }
    }

    public Task NavigateAsync(PdfDestination destination) => NavigateAsync(destination, presentWhenReady: false);

    public async Task<bool> NavigateAsync(PdfDestination destination, bool presentWhenReady)
    {
        if (_doc is not { } doc) return false;
        _navigationCancellation?.Cancel();
        var request = new CancellationTokenSource();
        _navigationCancellation = request;
        TaskCompletionSource<bool>? completion = null;
        if (presentWhenReady && IsVisible)
        {
            if (_navigationCompletion == null)
            {
                _navigationPageDrawing = VisualTreeHelper.GetDrawing(_pageLayer);
                _navigationOverlayDrawing = VisualTreeHelper.GetDrawing(_overlayLayer);
                _navigationOrigin = CurrentViewPosition();
            }
            _navigationCompletion?.TrySetResult(false);
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _navigationCompletion = completion;
            _navigationTargetResolved = false;
            _navigationStarted = Environment.TickCount64;
            _navigationTimer.Start();
            _coalesceFlushTimer.Stop();
            _hoverPending = null;
            InvalidateSelectionQueries();
            _drag = DragMode.None;
            _pressedLink = null;
            _autoScroll.Stop();
            if (IsMouseCaptured) ReleaseMouseCapture();
            Cursor = Cursors.Arrow;
            foreach (var pending in _pendingBase.Values) pending.Cts.Cancel();
            foreach (var pending in _pendingTiles.Values) pending.Cts.Cancel();
            _pendingBase.Clear();
            _pendingTiles.Clear();
        }
        else
        {
            FinishNavigationPresentation(false);
        }
        try
        {
            Point? point = null;
            try { point = await doc.GetDestinationPointAsync(destination).WaitAsync(request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            if (request.IsCancellationRequested || doc != _doc) return false;
            _navigationTargetResolved = completion != null;
            GoToPageCore(destination.PageIndex, point, recordHistory: completion == null);
            if (completion == null) return true;
            UpdateNavigationPresentation();
            return await completion.Task;
        }
        finally
        {
            if (ReferenceEquals(_navigationCancellation, request))
            {
                _navigationCancellation = null;
                if (_navigationCompletion != null) FinishNavigationPresentation(false);
            }
            request.Dispose();
        }
    }

    private void CancelNavigation()
    {
        _navigationCancellation?.Cancel();
        FinishNavigationPresentation(false);
    }

    private void FinishNavigationPresentation(bool presented)
    {
        var completion = _navigationCompletion;
        if (completion == null) return;
        var origin = _navigationOrigin;
        _navigationCompletion = null;
        _navigationPageDrawing = null;
        _navigationOverlayDrawing = null;
        _navigationOrigin = null;
        _navigationTargetResolved = false;
        _preparingPresentation = false;
        _navigationTimer.Stop();
        IsNavigationLoading = false;
        Cursor = _handTool || _spaceHeld ? HandCursors.Open(this) : null;
        if (presented && origin != null) PushHistory(origin);
        InvalidateAllLayers();
        completion.TrySetResult(presented);
        if (presented) ScheduleRender();
    }

    private void UpdateNavigationPresentation()
    {
        if (_navigationCompletion == null || !_navigationTargetResolved) return;
        if (IsViewportSharp(out bool failed))
            InvalidateAllLayers();
        else if (failed)
        {
            FinishNavigationPresentation(false);
            ScheduleRender();
        }
    }

    private bool IsViewportSharp(out bool failed)
    {
        failed = false;
        if (_doc == null || _viewport.Width <= 0 || _viewport.Height <= 0) return false;
        var dpi = VisualTreeHelper.GetDpi(this);
        bool any = false;
        foreach (int page in VisiblePages())
        {
            any = true;
            if (!IsPageSharp(page, dpi, out failed)) return false;
        }
        return any;
    }

    private bool IsPageSharp(int page, DpiScale dpi, out bool failed)
    {
        failed = false;
        var (width, height) = PixelSize(page, dpi);
        var key = new RenderKey(width, height, _rotation);
        if ((long)width * height <= DirectRenderPixelLimit)
        {
            if (_images.TryGetValue(page, out var image) && image.Key == key) return true;
            failed = _failed.TryGetValue(page, out var failedKey) && failedKey == key;
            return false;
        }
        var rectangle = DrawRect(page, dpi);
        var visible = Rect.Intersect(rectangle, new Rect(_viewport));
        if (visible.IsEmpty || !TryGetVisibleTileBounds(visible, rectangle, dpi, width, height,
                out int firstColumn, out int firstRow, out int lastColumn, out int lastRow)) return true;
        bool ready = true;
        for (int row = firstRow; row <= lastRow; row++)
            for (int column = firstColumn; column <= lastColumn; column++)
            {
                var id = new TileId(page, key, column, row);
                if (_tiles.ContainsKey(id)) continue;
                ready = false;
                failed |= _failedTiles.Contains(id);
            }
        return ready;
    }

    private void PushHistory((int Page, double Fraction)? origin = null)
    {
        if ((origin ?? CurrentViewPosition()) is not { } position) return;
        _history.Add(position);
        if (_history.Count > 100) _history.RemoveAt(0);
        _forward.Clear();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private (int Page, double Fraction)? CurrentViewPosition() =>
        CaptureAnchor(new Point(0, 0)) is { } a ? (a.Page, a.FY) : null;

    /// <summary>Page and normalized Y (0 = top, 1 = bottom) at the reading baseline near the top of the viewport.</summary>
    public (int Page, double NormY) ReadingPosition
    {
        get
        {
            if (CaptureAnchor(new Point(_viewport.Width / 2, Math.Min(80, _viewport.Height * 0.15))) is { } a)
                return (a.Page, Math.Clamp(a.FY, 0, 1));
            return (_currentPage, 0);
        }
    }

    internal void RestoreReadingPosition(int page, double normY, double horizontalFraction)
    {
        GoToPage(page);
        if (_doc == null || PageCount == 0 || _viewport.Height <= 0) return;
        page = Math.Clamp(page, 0, PageCount - 1);
        var rectangle = _pageRects[page];
        if (rectangle.IsEmpty) return;
        double horizontalRange = Math.Max(0, _extent.Width - _viewport.Width);
        double baseline = Math.Min(80, _viewport.Height * 0.15);
        SetOffset(Math.Clamp(horizontalFraction, 0, 1) * horizontalRange,
            rectangle.Y + Math.Clamp(normY, 0, 1) * rectangle.Height - baseline, user: false);
        _pinnedPage = page;
        UpdateCurrentPage();
    }

    /// <summary>Projects an unrotated normalized page point into the displayed vertical fraction (0 = top, 1 = bottom).</summary>
    public double ProjectToViewY(Point norm) => _rotation switch
    {
        1 => norm.X,
        2 => 1 - norm.Y,
        3 => 1 - norm.X,
        _ => norm.Y,
    };

    public void GoBack() => StepHistory(_history, _forward);

    public void GoForward() => StepHistory(_forward, _history);

    private void StepHistory(List<(int Page, double Fraction)> from, List<(int Page, double Fraction)> to)
    {
        if (from.Count == 0) return;
        if (CurrentViewPosition() is { } current) to.Add(current);
        var (page, fraction) = from[^1];
        from.RemoveAt(from.Count - 1);
        GoToPage(page);
        var r = _pageRects[page];
        if (!r.IsEmpty) SetOffset(_offset.X, r.Y + fraction * r.Height, user: false);
        _pinnedPage = page;
        UpdateCurrentPage();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowSpread(int spread, bool top)
    {
        if (spread != _currentSpread) _prefetchDirection = spread > _currentSpread ? 1 : -1;
        _currentSpread = spread;
        double oldZoom = _zoom;
        Relayout();
        _pinnedPage = -1;
        SetOffset(_offset.X, top ? 0 : double.MaxValue, user: false);
        BeginDirectJump();
        InvalidateAllLayers();
        UpdateCurrentPage();
        ScheduleRender();
        if (oldZoom != _zoom) ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BeginDirectJump()
    {
        _debounceDetailNeeded = false;
        _idlePrefetchDelay.Stop();
    }

    // ================================================================ scrolling (IScrollInfo)

    private void SetOffset(double x, double y, bool user = true)
    {
        if (user) CancelNavigation();
        x = Math.Clamp(x, 0, Math.Max(0, _extent.Width - _viewport.Width));
        y = Math.Clamp(y, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (user) _pinnedPage = -1;
        if (x == _offset.X && y == _offset.Y)
        {
            UpdateCurrentPage();
            return;
        }
        if (user && y != _offset.Y) _prefetchDirection = y > _offset.Y ? 1 : -1;
        _offset = new Vector(x, y);
        if (user) _debounceDetailNeeded = true;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateAllLayers();
        UpdateCurrentPage();
        ScheduleRender();
        Scrolled?.Invoke(this, EventArgs.Empty);
    }

    private void ScrollVertical(double dy, bool immediateFlip)
    {
        if (!_continuous && _spreads.Count > 1)
        {
            double max = Math.Max(0, _extent.Height - _viewport.Height);
            bool atEnd = dy > 0 && _offset.Y >= max - 0.5;
            bool atStart = dy < 0 && _offset.Y <= 0.5;
            if (atEnd || atStart)
            {
                _flipAccumulator += dy;
                long now = Environment.TickCount64;
                if (immediateFlip || (Math.Abs(_flipAccumulator) >= 100 && now - _lastFlipTick > 300))
                {
                    _flipAccumulator = 0;
                    _lastFlipTick = now;
                    if (atEnd && _currentSpread + 1 < _spreads.Count) ShowSpread(_currentSpread + 1, top: true);
                    else if (atStart && _currentSpread > 0) ShowSpread(_currentSpread - 1, top: false);
                }
                return;
            }
            _flipAccumulator = 0;
        }
        SetOffset(_offset.X, _offset.Y + dy);
    }

    private double WheelAmount(int delta)
    {
        int lines = SystemParameters.WheelScrollLines;
        if (lines < 0) return Math.Sign(delta) * Math.Max(LineStep, _viewport.Height - LineStep);
        return delta / 120.0 * lines * 40;
    }

    public void ScrollHorizontalWheel(int delta) => SetOffset(_offset.X + WheelAmount(delta), _offset.Y);

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => ScrollRange + ScrollViewportHeight;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => ScrollViewportHeight;

    private double ScrollRange => Math.Max(0, _extent.Height - _viewport.Height);

    // Long documents would get a sliver of a thumb; inflate the reported viewport so the
    // thumb keeps a usable length while the scrollable range (and offsets) stay real.
    private double ScrollViewportHeight
    {
        get
        {
            double f = Math.Min(0.5, MinThumbLength / Math.Max(1, _viewport.Height));
            return Math.Max(_viewport.Height, ScrollRange * f / (1 - f));
        }
    }
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => ScrollVertical(-LineStep, true);
    public void LineDown() => ScrollVertical(LineStep, true);
    public void LineLeft() => SetOffset(_offset.X - LineStep, _offset.Y);
    public void LineRight() => SetOffset(_offset.X + LineStep, _offset.Y);
    public void PageUp() => ScrollVertical(-Math.Max(LineStep, _viewport.Height - LineStep), true);
    public void PageDown() => ScrollVertical(Math.Max(LineStep, _viewport.Height - LineStep), true);
    public void PageLeft() => SetOffset(_offset.X - _viewport.Width * 0.9, _offset.Y);
    public void PageRight() => SetOffset(_offset.X + _viewport.Width * 0.9, _offset.Y);
    public void MouseWheelUp() => ScrollVertical(-WheelAmount(120), false);
    public void MouseWheelDown() => ScrollVertical(WheelAmount(120), false);
    public void MouseWheelLeft() => SetOffset(_offset.X - WheelAmount(120), _offset.Y);
    public void MouseWheelRight() => SetOffset(_offset.X + WheelAmount(120), _offset.Y);
    public void SetHorizontalOffset(double offset) => SetOffset(offset, _offset.Y);
    public void SetVerticalOffset(double offset) => SetOffset(_offset.X, offset);
    public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

    // ================================================================ rendering

    private void ScheduleRender()
    {
        if (_renderScheduled || _doc == null) return;
        _renderScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ProcessRender);
    }

    private void ProcessRender()
    {
        _renderScheduled = false;
        _renderDeferred = false;
        var doc = _doc;
        if (doc == null || _spreads.Count == 0 || _viewport.Width < 1 || _viewport.Height < 1 || !IsVisible) return;
        if (_navigationCompletion != null && !_navigationTargetResolved) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var visible = VisiblePages().ToList();
        var visibleSet = new HashSet<int>(visible);
        var keep = new HashSet<int>(visible);
        keep.UnionWith(PrefetchPages());
        CancelPendingBase(keep);
        PrunePendingTiles(dpi, visibleSet);

        foreach (var page in visible)
            EnsureRendered(doc, page, dpi, visible: true);

        EnsureSelectionRects(visible);
        EvictBaseImages(visibleSet);

        if (_debounceDetailNeeded)
        {
            _debounceDetailNeeded = false;
            _idlePrefetchDelay.Stop();
            _idlePrefetchDelay.Start();
        }
        else
        {
            _idlePrefetchDelay.Stop();
        }
        ProcessTileRenders();
        foreach (int page in PrefetchPages()) EnsureRendered(doc, page, dpi, visible: false);
    }

    private int[] PrefetchPages()
    {
        var (first, last) = VisibleSpreads();
        int spread = _prefetchDirection > 0 ? last + 1 : first - 1;
        return spread >= 0 && spread < _spreads.Count ? _spreads[spread] : [];
    }

    private void CancelPendingBase(HashSet<int> keep)
    {
        foreach (var page in _pendingBase.Keys.Where(p => !keep.Contains(p)).ToList())
        {
            _pendingBase[page].Cts.Cancel();
            _pendingBase.Remove(page);
        }
    }

    private void PrunePendingTiles(DpiScale dpi, HashSet<int> visiblePages)
    {
        if (_pendingTiles.Count == 0) return;
        var viewportRect = new Rect(new Point(_offset.X, _offset.Y), _viewport);
        foreach (var id in _pendingTiles.Keys.ToList())
        {
            bool keep = false;
            if (visiblePages.Contains(id.Page))
            {
                var (pw, ph) = PixelSize(id.Page, dpi);
                if (id.Key == new RenderKey(pw, ph, _rotation) && (long)pw * ph > DirectRenderPixelLimit)
                {
                    var r = _pageRects[id.Page];
                    var vis = Rect.Intersect(r, viewportRect);
                    if (!vis.IsEmpty && TryGetVisibleTileBounds(vis, r, dpi, pw, ph, out int tx0, out int ty0, out int tx1, out int ty1))
                    {
                        int minTy = _prefetchDirection < 0 ? ty0 - 1 : ty0;
                        int maxTy = _prefetchDirection > 0 ? ty1 + 1 : ty1;
                        keep = id.TileX >= tx0 && id.TileX <= tx1 && id.TileY >= minTy && id.TileY <= maxTy;
                    }
                }
            }
            if (!keep && _pendingTiles.Remove(id, out var stale))
                stale.Cts.Cancel();
        }
    }

    private static bool TryGetVisibleTileBounds(Rect visible, Rect page, DpiScale dpi, int pw, int ph,
        out int tx0, out int ty0, out int tx1, out int ty1)
    {
        int vx0 = Math.Clamp((int)Math.Floor((visible.Left - page.Left) * dpi.DpiScaleX), 0, pw);
        int vy0 = Math.Clamp((int)Math.Floor((visible.Top - page.Top) * dpi.DpiScaleY), 0, ph);
        int vx1 = Math.Clamp((int)Math.Ceiling((visible.Right - page.Left) * dpi.DpiScaleX), 0, pw);
        int vy1 = Math.Clamp((int)Math.Ceiling((visible.Bottom - page.Top) * dpi.DpiScaleY), 0, ph);
        if (vx1 <= vx0 || vy1 <= vy0)
        {
            tx0 = ty0 = 0;
            tx1 = ty1 = -1;
            return false;
        }
        tx0 = vx0 / TileSize;
        ty0 = vy0 / TileSize;
        tx1 = (vx1 - 1) / TileSize;
        ty1 = (vy1 - 1) / TileSize;
        return true;
    }

    private static Int32Rect TilePixelRegion(int pw, int ph, int tx, int ty)
    {
        int x = tx * TileSize;
        int y = ty * TileSize;
        return new Int32Rect(x, y, Math.Max(1, Math.Min(TileSize, pw - x)), Math.Max(1, Math.Min(TileSize, ph - y)));
    }

    private RenderKey TargetBaseKey(int pw, int ph)
    {
        long full = (long)pw * ph;
        if (full <= DirectRenderPixelLimit) return new RenderKey(pw, ph, _rotation);
        double f = Math.Sqrt(TiledPreviewPixelLimit / (double)full);
        return new RenderKey(Math.Max(1, (int)Math.Round(pw * f)), Math.Max(1, (int)Math.Round(ph * f)), _rotation);
    }

    private void EnsureRendered(PdfDocument doc, int page, DpiScale dpi, bool visible)
    {
        var (pw, ph) = PixelSize(page, dpi);
        bool tiled = (long)pw * ph > DirectRenderPixelLimit;
        if (_navigationCompletion != null && (!visible || tiled)) return;
        var baseKey = TargetBaseKey(pw, ph);

        bool haveBase = _images.TryGetValue(page, out var image) && image.Key == baseKey;
        bool pendingBase = _pendingBase.TryGetValue(page, out var pb) && pb.Key == baseKey;
        bool failed = _failed.TryGetValue(page, out var failedKey) && failedKey == baseKey;
        if (!haveBase && !pendingBase && !failed)
        {
            var priority = !visible || (tiled && IsPageSharp(page, dpi, out _)) ? WorkPriority.Low
                : _navigationCompletion != null ? WorkPriority.High : WorkPriority.Normal;
            StartBaseRender(doc, page, baseKey, priority);
        }
    }

    private void ProcessTileRenders()
    {
        var doc = _doc;
        if (doc == null || _spreads.Count == 0 || _viewport.Width < 1 || _viewport.Height < 1 || !IsVisible) return;
        if (_navigationCompletion != null && !_navigationTargetResolved) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var viewportRect = new Rect(new Point(_offset.X, _offset.Y), _viewport);
        var keepPending = new HashSet<TileId>();
        var visibleQueue = new List<(TileId Id, Int32Rect Region, double Score)>();
        var prefetchQueue = new List<(TileId Id, Int32Rect Region)>();
        long visibleBytes = 0;

        double viewCenterX = _offset.X + _viewport.Width * 0.5;
        double viewCenterY = _offset.Y + _viewport.Height * 0.5;

        foreach (var page in VisiblePages())
        {
            var (pw, ph) = PixelSize(page, dpi);
            if ((long)pw * ph <= DirectRenderPixelLimit) continue;
            var r = _pageRects[page];
            if (r.IsEmpty) continue;
            var vis = Rect.Intersect(r, viewportRect);
            if (vis.IsEmpty || !TryGetVisibleTileBounds(vis, r, dpi, pw, ph, out int tx0, out int ty0, out int tx1, out int ty1))
                continue;

            var key = new RenderKey(pw, ph, _rotation);
            double centerPxX = (viewCenterX - r.Left) * dpi.DpiScaleX;
            double centerPxY = (viewCenterY - r.Top) * dpi.DpiScaleY;

            for (int ty = ty0; ty <= ty1; ty++)
            {
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    var id = new TileId(page, key, tx, ty);
                    keepPending.Add(id);
                    var region = TilePixelRegion(pw, ph, tx, ty);
                    visibleBytes += (long)region.Width * region.Height * 4;
                    if (_tiles.ContainsKey(id) || _pendingTiles.ContainsKey(id) || _failedTiles.Contains(id)) continue;
                    double dx = region.X + region.Width * 0.5 - centerPxX;
                    double dy = region.Y + region.Height * 0.5 - centerPxY;
                    visibleQueue.Add((id, region, dx * dx + dy * dy));
                }
            }

            int maxTy = (ph - 1) / TileSize;
            int prefetchTy = _prefetchDirection > 0 ? ty1 + 1 : ty0 - 1;
            if (prefetchTy >= 0 && prefetchTy <= maxTy)
            {
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    var id = new TileId(page, key, tx, prefetchTy);
                    prefetchQueue.Add((id, TilePixelRegion(pw, ph, tx, prefetchTy)));
                }
            }
        }

        long desiredBytes = visibleBytes;
        foreach (var item in prefetchQueue)
        {
            long bytes = (long)item.Region.Width * item.Region.Height * 4;
            if (_failedTiles.Contains(item.Id) || desiredBytes + bytes > TileCacheBudgetBytes) continue;
            desiredBytes += bytes;
            keepPending.Add(item.Id);
        }

        foreach (var id in _pendingTiles.Keys.Where(k => !keepPending.Contains(k)).ToList())
        {
            if (_pendingTiles.Remove(id, out var stale)) stale.Cts.Cancel();
        }

        visibleQueue.Sort(static (a, b) => a.Score.CompareTo(b.Score));
        foreach (var item in visibleQueue)
        {
            if (_pendingTiles.Count >= MaxPendingTileRenders) break;
            StartTileRender(doc, item.Id, item.Region, _navigationCompletion != null ? WorkPriority.High : WorkPriority.Normal);
        }

        if (_navigationCompletion != null)
        {
            UpdateNavigationPresentation();
            return;
        }
        if (visibleQueue.Count == 0 && _pendingTiles.Count == 0 && !_idlePrefetchDelay.IsEnabled)
        {
            EvictTiles(dpi, viewportRect);

            var visibleList = VisiblePages().ToList();
            var visibleSet = new HashSet<int>(visibleList);
            foreach (int page in visibleList)
            {
                EnsureTextLayout(doc, page);
                EnsureLinks(doc, page, visibleSet);
                EnsurePageImages(doc, page, visibleSet);
            }

            foreach (var item in prefetchQueue)
            {
                if (_pendingTiles.Count >= 2) break;
                if (!keepPending.Contains(item.Id) || _tiles.ContainsKey(item.Id) ||
                    _pendingTiles.ContainsKey(item.Id) || _failedTiles.Contains(item.Id)) continue;
                long bytes = (long)item.Region.Width * item.Region.Height * 4;
                if (!EvictTiles(dpi, viewportRect, bytes, keepPending)) continue;
                StartTileRender(doc, item.Id, item.Region, WorkPriority.Low);
            }

            foreach (int page in PrefetchPages()) EnsureRendered(doc, page, dpi, visible: false);
        }
    }

    private async void StartBaseRender(PdfDocument doc, int page, RenderKey key, WorkPriority priority)
    {
        if (_pendingBase.Remove(page, out var old)) old.Cts.Cancel();
        long bytes = (long)key.Width * key.Height * 4;
        var keep = VisiblePages().ToHashSet();
        bool visible = keep.Contains(page);
        if (!visible) keep.UnionWith(PrefetchPages());
        if (bytes > BaseCacheBudgetBytes || _renderJobsInFlight >= MaxPendingBaseRenders ||
            !EvictBaseImages(keep, bytes))
        {
            if (visible) _renderDeferred = true;
            return;
        }
        var region = new Int32Rect(0, 0, key.Width, key.Height);
        var job = new PendingRender(key);
        _pendingBase[page] = job;
        _renderJobsInFlight++;
        _renderBytesInFlight += bytes;
        bool reserved = true;
        bool IsCurrentJob() => doc == _doc && IsVisible && !job.Cts.IsCancellationRequested &&
            _pendingBase.TryGetValue(page, out var current) && current == job;
        try
        {
            var bitmap = await doc.RenderAsync(page, key.Width, key.Height, key.Rotation, null,
                false, priority, job.Cts.Token);
            if (!IsCurrentJob()) return;
            _renderBytesInFlight -= bytes;
            reserved = false;
            _images[page] = new PageImage(bitmap, key, region) { LastUse = ++_useTick };
            _failed.Remove(page);
            EvictBaseImages(VisiblePages().ToHashSet());
            if (IsPageVisible(page)) SchedulePageRedraw();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (IsCurrentJob()) _failed[page] = key;
        }
        finally
        {
            if (reserved) _renderBytesInFlight -= bytes;
            _renderJobsInFlight--;
            if (_pendingBase.TryGetValue(page, out var current) && current == job) _pendingBase.Remove(page);
            job.Cts.Dispose();
            if (_renderDeferred && IsVisible) ScheduleRender();
            UpdateNavigationPresentation();
        }
    }

    private async void StartTileRender(PdfDocument doc, TileId id, Int32Rect region, WorkPriority priority)
    {
        var job = new PendingTile();
        _pendingTiles[id] = job;
        long bytes = (long)region.Width * region.Height * 4;
        _tileBytesInFlight += bytes;
        bool reserved = true;
        bool IsCurrentJob() => doc == _doc && IsVisible && !job.Cts.IsCancellationRequested &&
            _pendingTiles.TryGetValue(id, out var current) && current == job;
        try
        {
            var bitmap = await doc.RenderAsync(id.Page, id.Key.Width, id.Key.Height, id.Key.Rotation, region,
                false, priority, job.Cts.Token);
            if (!IsCurrentJob()) return;
            _tileBytesInFlight -= bytes;
            reserved = false;

            if (_tiles.Remove(id, out var prev))
                _tileCacheBytes -= prev.Bytes;

            var entry = new TileEntry(id, bitmap, region) { LastUse = ++_useTick };
            _tiles[id] = entry;
            _tileCacheBytes += entry.Bytes;
            var dpi = VisualTreeHelper.GetDpi(this);
            var viewportRect = new Rect(new Point(_offset.X, _offset.Y), _viewport);
            EvictTiles(dpi, viewportRect);
            if (IsTileVisibleNow(id, dpi, viewportRect, out _)) SchedulePageRedraw();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (IsCurrentJob())
            {
                if (_failedTiles.Count > 256) _failedTiles.Clear();
                _failedTiles.Add(id);
            }
        }
        finally
        {
            if (reserved) _tileBytesInFlight -= bytes;
            if (_pendingTiles.TryGetValue(id, out var current) && current == job) _pendingTiles.Remove(id);
            job.Cts.Dispose();
            if (doc == _doc && IsVisible)
                ProcessTileRenders();
        }
    }

    private bool IsTileVisibleNow(TileId id, DpiScale dpi, Rect viewportRect, out bool staleKey)
    {
        int p = id.Page;
        if ((uint)p >= (uint)PageCount || !IsPageVisible(p))
        {
            staleKey = true;
            return false;
        }
        var (pw, ph) = PixelSize(p, dpi);
        if (id.Key != new RenderKey(pw, ph, _rotation))
        {
            staleKey = true;
            return false;
        }
        staleKey = false;
        var r = _pageRects[p];
        var vis = Rect.Intersect(r, viewportRect);
        return !vis.IsEmpty &&
            TryGetVisibleTileBounds(vis, r, dpi, pw, ph, out int tx0, out int ty0, out int tx1, out int ty1) &&
            id.TileX >= tx0 && id.TileX <= tx1 && id.TileY >= ty0 && id.TileY <= ty1;
    }

    private bool EvictTiles(DpiScale dpi, Rect viewportRect, long additionalBytes = 0, HashSet<TileId>? keep = null)
    {
        long total = _tileCacheBytes + _tileBytesInFlight + additionalBytes;
        if (total <= TileCacheBudgetBytes) return true;
        var candidates = new List<(TileEntry Entry, int Tier)>();
        foreach (var entry in _tiles.Values)
        {
            bool visible = IsTileVisibleNow(entry.Id, dpi, viewportRect, out bool staleKey);
            if (visible || keep?.Contains(entry.Id) == true)
                continue;
            candidates.Add((entry, staleKey ? 0 : 1));
        }
        candidates.Sort(static (a, b) =>
        {
            int cmp = a.Tier.CompareTo(b.Tier);
            return cmp != 0 ? cmp : a.Entry.LastUse.CompareTo(b.Entry.LastUse);
        });

        foreach (var (entry, _) in candidates)
        {
            if (total <= TileCacheBudgetBytes) break;
            if (_tiles.Remove(entry.Id))
            {
                _tileCacheBytes -= entry.Bytes;
                total -= entry.Bytes;
            }
        }
        return total <= TileCacheBudgetBytes;
    }

    private bool EvictBaseImages(HashSet<int> keep, long additionalBytes = 0)
    {
        long total = _images.Values.Sum(i => i.Bytes) + _renderBytesInFlight + additionalBytes;
        if (total <= BaseCacheBudgetBytes) return true;
        foreach (var (page, image) in _images.Where(p => !keep.Contains(p.Key)).OrderBy(p => p.Value.LastUse).ToList())
        {
            _images.Remove(page);
            total -= image.Bytes;
            if (total <= BaseCacheBudgetBytes) break;
        }
        return total <= BaseCacheBudgetBytes;
    }

    /// <summary>Background tabs release cached bitmaps and re-render when shown again.</summary>
    private void ReleaseCache()
    {
        CancelNavigation();
        InvalidateSelectionQueries();
        _renderDeferred = false;
        _debounceDetailNeeded = false;
        _idlePrefetchDelay.Stop();
        _coalesceFlushTimer.Stop();
        foreach (var p in _pendingBase.Values) p.Cts.Cancel();
        foreach (var p in _pendingTiles.Values) p.Cts.Cancel();
        _pendingBase.Clear();
        _pendingTiles.Clear();
        _failed.Clear();
        _failedTiles.Clear();
        _textLayoutsRequested.Clear();
        _links.Clear();
        _linksRequested.Clear();
        _pageImages.Clear();
        _pageImageRequests.Clear();
        _imageVisibilityRequests.Clear();
        _doc?.TrimCache();
        if (_images.Count == 0 && _tiles.Count == 0) return;
        _images.Clear();
        _tiles.Clear();
        _tileCacheBytes = 0;
        InvalidatePages();
        MemoryTrim.Request();
    }

    private void RenderPages(DrawingContext dc)
    {
        _coalesceFlushTimer.Stop();
        if (_navigationCompletion != null)
        {
            if (!_navigationTargetResolved || !IsViewportSharp(out _))
            {
                if (_navigationPageDrawing != null) dc.DrawDrawing(_navigationPageDrawing);
                return;
            }
            FinishNavigationPresentation(true);
        }
        if (_doc == null || _spreads.Count == 0) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var viewBounds = new Rect(_viewport);
        foreach (var page in VisiblePages())
        {
            var r = _pageRects[page];
            if (r.IsEmpty) continue;

            var (pw, ph) = PixelSize(page, dpi);
            long pxOriginX = (long)Math.Round((r.X - _offset.X) * dpi.DpiScaleX);
            long pxOriginY = (long)Math.Round((r.Y - _offset.Y) * dpi.DpiScaleY);
            var rect = new Rect(
                pxOriginX / dpi.DpiScaleX,
                pxOriginY / dpi.DpiScaleY,
                pw / dpi.DpiScaleX,
                ph / dpi.DpiScaleY);

            var pageGuidelines = new GuidelineSet([rect.Left, rect.Right], [rect.Top, rect.Bottom]);
            pageGuidelines.Freeze();
            dc.PushGuidelineSet(pageGuidelines);

            dc.DrawRectangle(ShadowBrush2, null, new Rect(rect.X - 2, rect.Y - 1, rect.Width + 4, rect.Height + 4));
            dc.DrawRectangle(ShadowBrush, null, new Rect(rect.X - 1, rect.Y, rect.Width + 2, rect.Height + 2));
            dc.DrawRectangle(Brushes.White, null, rect);

            var fullKey = new RenderKey(pw, ph, _rotation);
            bool usesTiles = (long)pw * ph > DirectRenderPixelLimit;
            bool allVisibleTilesReady = false;
            int tx0 = 0, ty0 = 0, tx1 = -1, ty1 = -1;

            if (usesTiles)
            {
                var visDip = Rect.Intersect(rect, viewBounds);
                if (!visDip.IsEmpty && TryGetVisibleTileBounds(visDip, rect, dpi, pw, ph, out tx0, out ty0, out tx1, out ty1))
                {
                    allVisibleTilesReady = true;
                    for (int ty = ty0; ty <= ty1 && allVisibleTilesReady; ty++)
                    {
                        for (int tx = tx0; tx <= tx1; tx++)
                        {
                            if (!_tiles.ContainsKey(new TileId(page, fullKey, tx, ty)))
                            {
                                allVisibleTilesReady = false;
                                break;
                            }
                        }
                    }
                }
            }

            if (!allVisibleTilesReady && _images.TryGetValue(page, out var image))
            {
                image.LastUse = ++_useTick;
                dc.DrawImage(image.Bitmap, rect);
            }

            dc.Pop();

            if (usesTiles && tx1 >= tx0 && ty1 >= ty0)
            {
                var gx = new double[tx1 - tx0 + 2];
                for (int i = 0; i < gx.Length; i++)
                    gx[i] = (pxOriginX + (long)Math.Min(pw, (tx0 + i) * TileSize)) / dpi.DpiScaleX;

                var gy = new double[ty1 - ty0 + 2];
                for (int i = 0; i < gy.Length; i++)
                    gy[i] = (pxOriginY + (long)Math.Min(ph, (ty0 + i) * TileSize)) / dpi.DpiScaleY;

                var tileGuidelines = new GuidelineSet(gx, gy);
                tileGuidelines.Freeze();
                dc.PushGuidelineSet(tileGuidelines);

                for (int ty = ty0; ty <= ty1; ty++)
                {
                    double top = gy[ty - ty0];
                    double bottom = gy[ty - ty0 + 1];
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        if (!_tiles.TryGetValue(new TileId(page, fullKey, tx, ty), out var tile)) continue;
                        tile.LastUse = ++_useTick;
                        double left = gx[tx - tx0];
                        double right = gx[tx - tx0 + 1];
                        dc.DrawImage(tile.Bitmap, new Rect(left, top, right - left, bottom - top));
                    }
                }

                dc.Pop();
            }
        }
    }

    private void RenderOverlay(DrawingContext dc)
    {
        if (_navigationCompletion != null)
        {
            if (_navigationOverlayDrawing != null) dc.DrawDrawing(_navigationOverlayDrawing);
            return;
        }
        if (_doc == null || _spreads.Count == 0) return;
        if (_hitsByPage.Count == 0 && _selRects.Count == 0 && _selectedImage == null) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var current = _currentHit >= 0 && _currentHit < _hits.Count ? _hits[_currentHit] : null;
        foreach (var page in VisiblePages())
        {
            bool hasHits = _hitsByPage.TryGetValue(page, out var hits) && hits.Count > 0;
            bool hasSel = _selRects.TryGetValue(page, out var selection) && selection.Length > 0;
            bool hasImageSel = _selectedImage is { } selImage && selImage.Page == page;
            if (!hasHits && !hasSel && !hasImageSel) continue;

            var rect = DrawRect(page, dpi);
            if (rect.IsEmpty) continue;

            if (hasHits)
            {
                foreach (var hit in hits!)
                {
                    var brush = ReferenceEquals(hit, current) ? CurrentHitBrush : HitBrush;
                    foreach (var r in hit.Rects) dc.DrawRectangle(brush, null, MapRect(rect, r));
                }
            }
            if (hasImageSel)
            {
                dc.DrawRectangle(SelectionBrush, SelectionBorderPen, MapRect(rect, _selectedImage!.Rect));
            }
            if (hasSel)
            {
                dc.DrawGeometry(SelectionBrush, null, BuildOverlayGeometry(rect, selection!));
            }
        }
    }

    private StreamGeometry BuildOverlayGeometry(Rect pageRect, Rect[] normRects)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geometry.Open())
        {
            foreach (var nr in normRects)
            {
                var r = MapRect(pageRect, nr);
                if (r.Width <= 0 || r.Height <= 0) continue;
                ctx.BeginFigure(r.TopLeft, isFilled: true, isClosed: true);
                ctx.LineTo(r.TopRight, isStroked: false, isSmoothJoin: false);
                ctx.LineTo(r.BottomRight, isStroked: false, isSmoothJoin: false);
                ctx.LineTo(r.BottomLeft, isStroked: false, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private Rect DrawRect(int page, DpiScale dpi)
    {
        var r = _pageRects[page];
        if (r.IsEmpty) return r;
        var (pw, ph) = PixelSize(page, dpi);
        double x = Math.Round((r.X - _offset.X) * dpi.DpiScaleX) / dpi.DpiScaleX;
        double y = Math.Round((r.Y - _offset.Y) * dpi.DpiScaleY) / dpi.DpiScaleY;
        return new Rect(x, y, pw / dpi.DpiScaleX, ph / dpi.DpiScaleY);
    }

    private Rect ViewRect(int page)
    {
        var r = _pageRects[page];
        return r.IsEmpty ? r : new Rect(r.X - _offset.X, r.Y - _offset.Y, r.Width, r.Height);
    }

    private Point MapPoint(Rect pageRect, Point n)
    {
        var (u, v) = _rotation switch
        {
            1 => (1 - n.Y, n.X),
            2 => (1 - n.X, 1 - n.Y),
            3 => (n.Y, 1 - n.X),
            _ => (n.X, n.Y),
        };
        return new Point(pageRect.X + u * pageRect.Width, pageRect.Y + v * pageRect.Height);
    }

    private Point UnmapPoint(Rect pageRect, Point p)
    {
        double u = (p.X - pageRect.X) / pageRect.Width, v = (p.Y - pageRect.Y) / pageRect.Height;
        return _rotation switch
        {
            1 => new Point(v, 1 - u),
            2 => new Point(1 - u, 1 - v),
            3 => new Point(1 - v, u),
            _ => new Point(u, v),
        };
    }

    private Rect MapRect(Rect pageRect, Rect n) => new(MapPoint(pageRect, n.TopLeft), MapPoint(pageRect, n.BottomRight));

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    // ================================================================ hit testing & links

    private bool TryHitPage(Point viewPoint, out int page, out Point norm)
    {
        foreach (var p in VisiblePages())
        {
            var r = ViewRect(p);
            if (!r.IsEmpty && r.Contains(viewPoint))
            {
                page = p;
                norm = UnmapPoint(r, viewPoint);
                return true;
            }
        }
        page = -1;
        norm = default;
        return false;
    }

    private bool TryNearestPage(Point viewPoint, out int page, out Point norm)
    {
        page = -1;
        norm = default;
        double best = double.MaxValue;
        foreach (var p in VisiblePages())
        {
            var r = ViewRect(p);
            if (r.IsEmpty) continue;
            var clamped = new Point(Math.Clamp(viewPoint.X, r.Left, r.Right), Math.Clamp(viewPoint.Y, r.Top, r.Bottom));
            double d = (clamped - viewPoint).LengthSquared;
            if (d < best)
            {
                best = d;
                page = p;
                norm = UnmapPoint(r, clamped);
            }
        }
        return page >= 0;
    }

    private async void EnsureTextLayout(PdfDocument doc, int page)
    {
        if (doc.TryGetTextLayout(page, out _) || !_textLayoutsRequested.Add(page)) return;
        try
        {
            await doc.GetTextLayoutAsync(page, WorkPriority.Normal);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            _textLayoutsRequested.Remove(page);
        }
    }

    private async void EnsureLinks(PdfDocument doc, int page, HashSet<int> visibleSet)
    {
        if (!_linksRequested.Add(page)) return;
        try
        {
            var links = await doc.GetLinksAsync(page);
            if (doc != _doc) return;
            if (_links.Count >= MaxLinksCachePages)
            {
                foreach (int stalePage in _links.Keys.Where(p => !visibleSet.Contains(p)).Take(16).ToList())
                {
                    _links.Remove(stalePage);
                    _linksRequested.Remove(stalePage);
                }
            }
            _links[page] = links;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _linksRequested.Remove(page);
        }
    }

    private PdfLink? LinkAt(int page, Point norm) =>
        _links.TryGetValue(page, out var links) ? links.FirstOrDefault(l => l.Rects.Any(r => r.Contains(norm))) : null;

    private async void EnsurePageImages(PdfDocument doc, int page, HashSet<int>? visibleSet = null)
    {
        if (_pageImages.ContainsKey(page) || _pageImageRequests.ContainsKey(page)) return;
        try { await GetPageImagesAsync(doc, page, visibleSet); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private async Task<PdfImageInfo[]> GetPageImagesAsync(PdfDocument doc, int page, HashSet<int>? visibleSet = null)
    {
        if (_pageImages.TryGetValue(page, out var cached)) return cached;
        if (!_pageImageRequests.TryGetValue(page, out var request))
        {
            request = doc.GetImagesAsync(page);
            _pageImageRequests[page] = request;
        }
        try
        {
            var images = await request;
            if (doc != _doc) return [];
            if (_pageImages.Count >= MaxLinksCachePages)
            {
                var keep = visibleSet ?? new HashSet<int>(VisiblePages());
                foreach (int stalePage in _pageImages.Keys.Where(p => !keep.Contains(p)).Take(16).ToList())
                {
                    _pageImages.Remove(stalePage);
                    foreach (var stale in _imageVisibilityRequests.Keys.Where(image => image.Page == stalePage).ToList())
                        _imageVisibilityRequests.Remove(stale);
                }
            }
            _pageImages[page] = images;
            return images;
        }
        finally
        {
            if (_pageImageRequests.TryGetValue(page, out var current) && current == request)
                _pageImageRequests.Remove(page);
        }
    }

    private PdfImageInfo? ImageAt(int page, Point norm)
    {
        if (!_pageImages.TryGetValue(page, out var images))
        {
            if (_doc != null) EnsurePageImages(_doc, page);
            return null;
        }
        for (int i = images.Length - 1; i >= 0; i--)
        {
            var image = images[i];
            if (!image.IsVisibilityResolved && _imageVisibilityRequests.TryGetValue(image, out var request) && request.IsCompletedSuccessfully)
                image = request.Result;
            if (image?.Contains(norm) == true) return image;
        }
        return null;
    }

    /// <summary>The embedded raster image under a point in this control's coordinates, if any.</summary>
    public PdfImageInfo? ImageAtPoint(Point viewPoint) =>
        _navigationCompletion == null && TryHitPage(viewPoint, out int page, out var norm) ? ImageAt(page, norm) : null;

    public async Task<PdfImageInfo?> ImageAtPointAsync(Point viewPoint)
    {
        if (_doc is not { } doc || _navigationCompletion != null || !TryHitPage(viewPoint, out int page, out var norm)) return null;
        int session = _selSession;
        try
        {
            var images = await GetPageImagesAsync(doc, page);
            if (doc != _doc || session != _selSession) return null;
            for (int index = images.Length - 1; index >= 0; index--)
            {
                var candidate = images[index];
                if (!candidate.Rect.Contains(norm)) continue;
                PdfImageInfo? visible = candidate;
                if (!candidate.IsVisibilityResolved)
                {
                    if (!_imageVisibilityRequests.TryGetValue(candidate, out var request))
                    {
                        request = doc.GetVisibleImageAsync(candidate);
                        _imageVisibilityRequests[candidate] = request;
                    }
                    try { visible = await request; }
                    catch
                    {
                        if (_imageVisibilityRequests.TryGetValue(candidate, out var current) && current == request)
                            _imageVisibilityRequests.Remove(candidate);
                        throw;
                    }
                }
                if (doc != _doc || session != _selSession) return null;
                if (visible?.Contains(norm) == true) return visible;
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (doc == _doc && session == _selSession) ImageOperationFailed?.Invoke(ex.Message);
        }
        return null;
    }

    public bool IsPointInTextSelection(Point viewPoint) =>
        HasTextSelection && _navigationCompletion == null &&
        TryHitPage(viewPoint, out int page, out var norm) &&
        _selRects.TryGetValue(page, out var rects) && rects.Any(rect => rect.Contains(norm));

    public void SelectImage(PdfImageInfo image)
    {
        if (!image.IsVisibilityResolved)
            throw new ArgumentException("Image visibility must be verified before selecting it.", nameof(image));
        InvalidateSelectionQueries();
        _selVersion++;
        bool changed = _selAnchor != null || _selActive != null || !ReferenceEquals(_selectedImage, image);
        _selAnchor = _selActive = null;
        _selRects = [];
        _selRequested.Clear();
        _selectedImage = image;
        if (changed) InvalidateOverlay();
    }

    public async Task<BitmapSource?> GetImageBitmapAsync(PdfImageInfo image)
    {
        if (_doc is not { } doc) return null;
        try
        {
            var bitmap = await doc.GetImageBitmapAsync(image);
            return doc == _doc ? bitmap : null;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (doc == _doc) ImageOperationFailed?.Invoke(ex.Message);
            return null;
        }
    }

    public async void CopyImage(PdfImageInfo image)
    {
        var doc = _doc;
        var bitmap = await GetImageBitmapAsync(image);
        if (bitmap == null || doc != _doc) return;
        try { Clipboard.SetImage(bitmap); }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            ImageOperationFailed?.Invoke("The image could not be copied to the clipboard. " + ex.Message);
        }
    }

    /// <summary>The link under a point in this control's coordinates, if any.</summary>
    public PdfLink? LinkAtPoint(Point viewPoint) =>
        _navigationCompletion == null && TryHitPage(viewPoint, out int page, out var norm) ? LinkAt(page, norm) : null;

    public void OpenLink(PdfLink link) => ActivateLink(link);

    private async void ActivateLink(PdfLink link)
    {
        if (link.Destination is { } destination)
        {
            await NavigateAsync(destination);
            return;
        }
        if (link.Uri is { } text && Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
    }

    // ================================================================ selection

    private (TextPos Start, TextPos End)? OrderedSelection()
    {
        if (_selAnchor is not { } a || _selActive is not { } b) return null;
        return a.Page < b.Page || (a.Page == b.Page && a.Index <= b.Index) ? (a, b) : (b, a);
    }

    private List<TextRange> SelectionRanges(IEnumerable<int> pages, (TextPos Start, TextPos End) sel) =>
        pages.Where(p => p >= sel.Start.Page && p <= sel.End.Page)
            .Select(p => new TextRange(p, p == sel.Start.Page ? sel.Start.Index : 0,
                p == sel.End.Page ? sel.End.Index : int.MaxValue))
            .ToList();

    private void InvalidateSelectionQueries()
    {
        _selSession++;
        _selQueryPending = null;
        if (_drag != DragMode.Select) return;
        _drag = DragMode.None;
        _autoScroll.Stop();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    internal void CancelPendingSelection() => InvalidateSelectionQueries();

    private void OnSelectionChanged()
    {
        _selectedImage = null;
        _selVersion++;
        _selRects = [];
        _selRequested.Clear();
        EnsureSelectionRects(VisiblePages().ToList());
        InvalidateOverlay();
    }

    private async void EnsureSelectionRects(List<int> pages)
    {
        if (_doc is not { } doc || OrderedSelection() is not { } sel) return;
        var ranges = SelectionRanges(pages.Where(p => !_selRequested.Contains(p)), sel);
        if (ranges.Count == 0) return;

        List<TextRange>? uncached = null;
        bool addedSync = false;
        foreach (var r in ranges)
        {
            _selRequested.Add(r.Page);
            if (doc.TryGetTextLayout(r.Page, out var layout))
            {
                _selRects[r.Page] = layout.GetSelectionRects(r.Start, r.End);
                addedSync = true;
            }
            else
            {
                (uncached ??= []).Add(r);
            }
        }
        if (addedSync) InvalidateOverlay();
        if (uncached == null) return;

        int version = _selVersion;
        try
        {
            var result = await doc.GetTextRectsAsync(uncached);
            if (version != _selVersion || doc != _doc) return;
            foreach (var (page, rects) in result) _selRects[page] = rects;
            InvalidateOverlay();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    public void ClearSelection()
    {
        InvalidateSelectionQueries();
        if (_selAnchor == null && _selActive == null && _selectedImage == null) return;
        _selAnchor = _selActive = null;
        _selectedImage = null;
        OnSelectionChanged();
    }

    public void SelectAll()
    {
        if (PageCount == 0) return;
        InvalidateSelectionQueries();
        _selectedImage = null;
        _selAnchor = new TextPos(0, 0);
        _selActive = new TextPos(PageCount - 1, int.MaxValue);
        OnSelectionChanged();
    }

    public async void CopySelection()
    {
        if (_selectedImage is { } image)
        {
            CopyImage(image);
            return;
        }
        var text = await GetSelectedTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    public async Task<string?> GetSelectedTextAsync()
    {
        if (_doc is not { } doc || OrderedSelection() is not { } sel) return null;
        var ranges = SelectionRanges(Enumerable.Range(sel.Start.Page, sel.End.Page - sel.Start.Page + 1), sel);
        try
        {
            return await doc.GetTextAsync(ranges);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async void StartSelection(int page, Point norm)
    {
        if (_doc is not { } doc) return;
        if (doc.TryGetTextLayout(page, out var cachedLayout))
        {
            int idx = cachedLayout.HitTestChar(norm, nearest: true);
            if (idx >= 0) _selAnchor = new TextPos(page, idx);
            return;
        }

        int session = _selSession;
        try
        {
            var layout = await doc.GetTextLayoutAsync(page, WorkPriority.High);
            int index = layout.HitTestChar(norm, nearest: true);
            if (doc == _doc && session == _selSession && index >= 0)
            {
                _selAnchor = new TextPos(page, index);
                if (_selQueryPending is Point pending)
                {
                    _selQueryPending = null;
                    UpdateSelectionEnd(pending);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private bool TryUpdateSelectionSync(PdfDocument doc, TextPos anchor, Point viewPoint)
    {
        if (!TryNearestPage(viewPoint, out int page, out var norm)) return true;
        if (!doc.TryGetTextLayout(page, out var hitLayout)) return false;

        int index = hitLayout.HitTestChar(norm, nearest: true);
        if (index < 0) return true;

        var active = new TextPos(page, index);
        bool forward = anchor.Page < page || (anchor.Page == page && anchor.Index <= index);
        int startPage = forward ? anchor.Page : page;
        int startIndex = forward ? anchor.Index : index;
        int endPage = forward ? page : anchor.Page;
        int endIndex = forward ? index : anchor.Index;

        var visible = VisiblePages().ToList();
        bool missingVisibleRects = false;
        foreach (int p in visible)
        {
            if (p < startPage || p > endPage) continue;
            if (!doc.TryGetTextLayout(p, out _)) return false;
            if (!_selRects.ContainsKey(p)) missingVisibleRects = true;
        }
        if (active == _selActive && _selRects.Count > 0 && !missingVisibleRects) return true;

        var prevOrdered = OrderedSelection();
        var nextRects = new Dictionary<int, Rect[]>(visible.Count);
        foreach (int p in visible)
        {
            if (p < startPage || p > endPage) continue;
            if (p > startPage && p < endPage &&
                prevOrdered is { } prev && p > prev.Start.Page && p < prev.End.Page &&
                _selRects.TryGetValue(p, out var existingFull))
            {
                nextRects[p] = existingFull;
                continue;
            }
            doc.TryGetTextLayout(p, out var pLayout);
            int s = p == startPage ? startIndex : 0;
            int e = p == endPage ? endIndex : int.MaxValue;
            nextRects[p] = pLayout!.GetSelectionRects(s, e);
        }

        _selActive = active;
        _selVersion++;
        _selRects = nextRects;
        _selRequested.Clear();
        foreach (int p in nextRects.Keys) _selRequested.Add(p);
        InvalidateOverlay();
        return true;
    }

    private async void UpdateSelectionEnd(Point viewPoint)
    {
        if (_doc is not { } doc) return;
        if (_selAnchor is { } readyAnchor && !_selQueryBusy && TryUpdateSelectionSync(doc, readyAnchor, viewPoint))
            return;

        if (_selAnchor == null || _selQueryBusy)
        {
            _selQueryPending = viewPoint;
            return;
        }
        _selQueryBusy = true;
        int session = _selSession;
        try
        {
            while (true)
            {
                if (_selAnchor is { } anchor && !TryUpdateSelectionSync(doc, anchor, viewPoint) &&
                    TryNearestPage(viewPoint, out int page, out var norm))
                {
                    var visible = VisiblePages().ToList();
                    var previous = _selActive;
                    if (OrderedSelection() is not { } selection || visible.Any(selectedPage =>
                        selectedPage >= selection.Start.Page && selectedPage <= selection.End.Page && !_selRects.ContainsKey(selectedPage)))
                        previous = null;
                    var (index, rects) = await doc.UpdateDragSelectionAsync(page, norm, anchor.Page, anchor.Index, visible,
                        previous?.Page ?? -1, previous?.Index ?? -1);
                    if (doc != _doc || session != _selSession || _selAnchor != anchor) return;
                    if (index >= 0 && rects != null)
                    {
                        var active = new TextPos(page, index);
                        if (active != _selActive || _selRects.Count == 0)
                        {
                            _selActive = active;
                            _selVersion++;
                            _selRects = rects;
                            _selRequested.Clear();
                            foreach (int p in rects.Keys) _selRequested.Add(p);
                            EnsureSelectionRects(VisiblePages().ToList());
                            InvalidateOverlay();
                        }
                    }
                }
                if (_selQueryPending is not Point next) break;
                _selQueryPending = null;
                viewPoint = next;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            _selQueryBusy = false;
            if (_selAnchor != null && _selQueryPending is Point pending)
            {
                _selQueryPending = null;
                UpdateSelectionEnd(pending);
            }
        }
    }

    private async void SelectWordAt(int page, Point norm)
    {
        if (_doc is not { } doc) return;
        InvalidateSelectionQueries();
        if (doc.TryGetTextLayout(page, out var cachedLayout))
        {
            int idx = cachedLayout.HitTestChar(norm, nearest: false);
            if (idx < 0) return;
            var (s, e) = cachedLayout.GetWordRange(idx);
            if (s < 0) return;
            _selAnchor = new TextPos(page, s);
            _selActive = new TextPos(page, e);
            OnSelectionChanged();
            return;
        }

        int session = _selSession;
        try
        {
            var layout = await doc.GetTextLayoutAsync(page, WorkPriority.High);
            if (doc != _doc || session != _selSession) return;
            int index = layout.HitTestChar(norm, nearest: false);
            if (index < 0) return;
            var (start, end) = layout.GetWordRange(index);
            if (start < 0) return;
            _selAnchor = new TextPos(page, start);
            _selActive = new TextPos(page, end);
            OnSelectionChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    // ================================================================ search

    public void Search(string query, bool matchCase, bool wholeWord)
    {
        CancelSearch();
        _hits.Clear();
        _hitsByPage.Clear();
        _currentHit = -1;
        SearchResultsTruncated = false;
        SearchFailed = false;
        InvalidateOverlay();
        if (_doc is { } doc && !string.IsNullOrEmpty(query))
        {
            _searchCts = new CancellationTokenSource();
            RunSearch(doc, query, matchCase, wholeWord, _searchCts.Token);
        }
        SearchChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSearch() => Search(string.Empty, false, false);

    private void CancelSearch()
    {
        SearchVersion++;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        IsSearching = false;
    }

    private async void RunSearch(PdfDocument doc, string query, bool matchCase, bool wholeWord, CancellationToken token)
    {
        IsSearching = true;
        int count = doc.PageCount, start = _currentPage;
        try
        {
            for (int k = 0; k < count; k++)
            {
                int page = (start + k) % count;
                int remaining = MaxSearchResults - _hits.Count;
                var matches = await doc.SearchPageAsync(page, query, matchCase, wholeWord, token, remaining + 1);
                if (token.IsCancellationRequested || doc != _doc) return;
                if (matches.Count > remaining)
                {
                    matches.RemoveRange(remaining, matches.Count - remaining);
                    SearchResultsTruncated = true;
                }
                if (matches.Count == 0 && SearchResultsTruncated) break;
                if (matches.Count == 0) continue;

                int insertAt = 0;
                while (insertAt < _hits.Count && _hits[insertAt].Page < page) insertAt++;
                var pageHits = new List<SearchMatch>(matches.Count);
                _hitsByPage[page] = pageHits;
                long publishStarted = Stopwatch.GetTimestamp();
                for (int index = 0; index < matches.Count;)
                {
                    int batchCount = Math.Min(SearchPublishBatchSize, matches.Count - index);
                    bool first = _currentHit < 0;
                    _publishingSearchResults = true;
                    try
                    {
                        for (int offset = 0; offset < batchCount; offset++)
                        {
                            var match = matches[index + offset];
                            _hits.Insert(insertAt + index + offset, match);
                            pageHits.Add(match);
                        }
                        if (first) _currentHit = insertAt + index;
                        else if (insertAt + index <= _currentHit) _currentHit += batchCount;
                    }
                    finally
                    {
                        _publishingSearchResults = false;
                    }
                    index += batchCount;
                    if (!first && index < matches.Count && Stopwatch.GetElapsedTime(publishStarted).TotalMilliseconds < 8)
                        continue;
                    if (first) ShowCurrentHit();
                    InvalidateOverlay();
                    SearchChanged?.Invoke(this, EventArgs.Empty);
                    if (index < matches.Count)
                    {
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        if (token.IsCancellationRequested || doc != _doc) return;
                        publishStarted = Stopwatch.GetTimestamp();
                    }
                }
                if (SearchResultsTruncated) break;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested && doc == _doc) SearchFailed = true;
        }

        if (!token.IsCancellationRequested && doc == _doc)
        {
            IsSearching = false;
            SearchChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void FindNext()
    {
        if (_hits.Count == 0) return;
        _currentHit = (_currentHit + 1) % _hits.Count;
        ShowCurrentHit();
    }

    public void FindPrevious()
    {
        if (_hits.Count == 0) return;
        _currentHit = (_currentHit - 1 + _hits.Count) % _hits.Count;
        ShowCurrentHit();
    }

    public void SelectSearchResult(SearchMatch match)
    {
        if (_publishingSearchResults) return;
        int index = _hits.IndexOf(match);
        if (index < 0) return;
        _currentHit = index;
        ShowCurrentHit();
    }

    private void ShowCurrentHit()
    {
        CancelNavigation();
        var hit = _hits[_currentHit];
        if (hit.Rects.Length > 0)
        {
            var bounds = hit.Rects[0];
            foreach (var r in hit.Rects) bounds.Union(r);
            ScrollIntoView(hit.Page, bounds);
        }
        else
        {
            GoToPage(hit.Page);
        }
        InvalidateOverlay();
        SearchChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScrollIntoView(int page, Rect norm)
    {
        if (!_continuous && _spreadOfPage[page] != _currentSpread) ShowSpread(_spreadOfPage[page], top: true);
        var r = _pageRects[page];
        if (r.IsEmpty) return;
        var target = MapRect(r, norm);
        double x = _offset.X, y = _offset.Y;
        if (target.Top < y + 8 || target.Bottom > y + _viewport.Height - 8) y = target.Top - _viewport.Height / 3;
        if (target.Left < x || target.Right > x + _viewport.Width) x = target.Left - _viewport.Width / 3;
        SetOffset(x, y, user: false);
        _pinnedPage = page;
        UpdateCurrentPage();
    }

    // ================================================================ input

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle || _doc == null) return;
        CancelNavigation();
        Focus();
        BeginPan(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle && _drag == DragMode.Pan) EndDrag(e.GetPosition(this));
    }

    private void BeginPan(Point point, bool clearSelectionOnClick = false)
    {
        InvalidateSelectionQueries();
        _drag = DragMode.Pan;
        _clearSelectionOnPanClick = clearSelectionOnClick;
        _downPoint = point;
        _downOffset = _offset;
        CaptureMouse();
        Cursor = HandCursors.Grab(this);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_navigationCompletion != null)
        {
            if (_spaceHeld) CancelNavigation();
            else
            {
                e.Handled = true;
                return;
            }
        }
        Focus();
        if (_doc == null) return;
        InvalidateSelectionQueries();
        var point = e.GetPosition(this);
        _downPoint = point;
        _dragMoved = false;
        _pendingImageClick = null;
        e.Handled = true;

        if (_spaceHeld)
        {
            _spacePanned = true;
            BeginPan(point);
            return;
        }
        bool hitPage = TryHitPage(point, out int page, out var norm);
        if (hitPage && e.ClickCount == 1 && LinkAt(page, norm) is { } link)
        {
            _drag = DragMode.Link;
            _pressedLink = link;
            CaptureMouse();
            return;
        }
        bool overText = false;
        if (hitPage && (!_handTool || AppSettings.Current.HandToolSelectsText))
        {
            if (_doc.TryGetTextLayout(page, out var layout))
                overText = layout.HitTestChar(norm, nearest: false) >= 0;
            else
                EnsureTextLayout(_doc, page);
        }
        if (_handTool)
        {
            if (!overText)
            {
                if (AppSettings.Current.HandToolSelectsText && hitPage && e.ClickCount == 1)
                    _pendingImageClick = point;
                BeginPan(point, clearSelectionOnClick: true);
                return;
            }
            Cursor = Cursors.IBeam;
        }
        if (!hitPage)
        {
            ClearSelection();
            return;
        }
        if (e.ClickCount == 1 && !overText)
            _pendingImageClick = point;
        if (e.ClickCount == 2)
        {
            SelectWordAt(page, norm);
            return;
        }
        if (e.ClickCount >= 3)
        {
            InvalidateSelectionQueries();
            _selAnchor = new TextPos(page, 0);
            _selActive = new TextPos(page, int.MaxValue);
            OnSelectionChanged();
            return;
        }

        bool extendSelection = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _selAnchor != null;
        if (!extendSelection) ClearSelection();
        _drag = DragMode.Select;
        CaptureMouse();
        if (extendSelection)
        {
            _dragMoved = true;
            UpdateSelectionEnd(point);
        }
        else
        {
            StartSelection(page, norm);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_navigationCompletion != null)
        {
            Cursor = IsNavigationLoading ? Cursors.AppStarting : Cursors.Arrow;
            return;
        }
        var point = e.GetPosition(this);
        switch (_drag)
        {
            case DragMode.Pan:
                var delta = point - _downPoint;
                if (delta.Length > 4) _dragMoved = true;
                SetOffset(_downOffset.X - delta.X, _downOffset.Y - delta.Y);
                break;
            case DragMode.Select:
                if (!_dragMoved && (point - _downPoint).Length < 3) break;
                _dragMoved = true;
                UpdateSelectionEnd(point);
                bool outside = point.Y < 0 || point.Y > _viewport.Height || point.X < 0 || point.X > _viewport.Width;
                if (outside) _autoScroll.Start();
                else _autoScroll.Stop();
                break;
            case DragMode.Link:
                if ((point - _downPoint).Length > 4)
                {
                    _dragMoved = true;
                    if (_handTool)
                    {
                        _pressedLink = null;
                        BeginPan(_downPoint);
                        var panDelta = point - _downPoint;
                        SetOffset(_downOffset.X - panDelta.X, _downOffset.Y - panDelta.Y);
                    }
                }
                break;
            default:
                UpdateHoverCursor(point);
                break;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag(e.GetPosition(this));
    }

    private async void EndDrag(Point point)
    {
        var drag = _drag;
        var link = _pressedLink;
        var pendingImage = _pendingImageClick;
        bool moved = _dragMoved || (point - _downPoint).Length > 4;
        bool clearSelection = drag == DragMode.Pan && _clearSelectionOnPanClick && !moved;
        _drag = DragMode.None;
        _clearSelectionOnPanClick = false;
        _pressedLink = null;
        _pendingImageClick = null;
        _autoScroll.Stop();
        if (drag == DragMode.Select && (moved || (point - _downPoint).Length >= 3)) UpdateSelectionEnd(point);
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (clearSelection) ClearSelection();
        if (drag == DragMode.Link && !moved && link != null) ActivateLink(link);
        Cursor = _handTool || _spaceHeld ? HandCursors.Open(this) : null;
        UpdateHoverCursor(point);
        if (!moved && pendingImage is Point imagePoint)
        {
            int session = _selSession;
            var doc = _doc;
            var image = await ImageAtPointAsync(imagePoint);
            if (image != null && doc == _doc && session == _selSession)
            {
                SelectImage(image);
                UpdateHoverCursor(Mouse.GetPosition(this));
            }
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag == DragMode.Select) InvalidateSelectionQueries();
        _drag = DragMode.None;
        _clearSelectionOnPanClick = false;
        _pendingImageClick = null;
        _autoScroll.Stop();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPending = null;
        if (_drag == DragMode.None) Cursor = _handTool || _spaceHeld ? HandCursors.Open(this) : null;
    }

    private void AutoScrollTick()
    {
        if (_drag != DragMode.Select)
        {
            _autoScroll.Stop();
            return;
        }
        var point = Mouse.GetPosition(this);
        double dy = point.Y < 0 ? point.Y : point.Y > _viewport.Height ? point.Y - _viewport.Height : 0;
        double dx = point.X < 0 ? point.X : point.X > _viewport.Width ? point.X - _viewport.Width : 0;
        SetOffset(_offset.X + Math.Clamp(dx, -60, 60), _offset.Y + Math.Clamp(dy, -60, 60));
        UpdateSelectionEnd(point);
    }

    private async void UpdateHoverCursor(Point point)
    {
        if (_doc is not { } doc || _drag != DragMode.None || _navigationCompletion != null) return;
        _hoverPending = point;
        if (_spaceHeld)
        {
            Cursor = HandCursors.Open(this);
            return;
        }
        if (!TryHitPage(point, out int hitPage, out var hitNorm))
        {
            Cursor = _handTool ? HandCursors.Open(this) : null;
            return;
        }
        if (LinkAt(hitPage, hitNorm) != null)
        {
            Cursor = Cursors.Hand;
            return;
        }
        if (_handTool && !AppSettings.Current.HandToolSelectsText)
        {
            Cursor = HandCursors.Open(this);
            return;
        }
        if (doc.TryGetTextLayout(hitPage, out var cachedLayout))
        {
            Cursor = cachedLayout.HitTestChar(hitNorm, nearest: false) >= 0
                ? Cursors.IBeam
                : _handTool && ImageAt(hitPage, hitNorm) == null ? HandCursors.Open(this) : null;
            return;
        }

        Cursor = _handTool && ImageAt(hitPage, hitNorm) == null ? HandCursors.Open(this) : null;
        if (_hoverBusy) return;
        _hoverBusy = true;
        try
        {
            while (doc == _doc && _drag == DragMode.None && !_spaceHeld && _navigationCompletion == null && _hoverPending is Point pendingPoint)
            {
                if (!TryHitPage(pendingPoint, out int page, out var norm))
                {
                    Cursor = _handTool ? HandCursors.Open(this) : null;
                    break;
                }
                if (LinkAt(page, norm) != null)
                {
                    Cursor = Cursors.Hand;
                    break;
                }
                if (_handTool && !AppSettings.Current.HandToolSelectsText)
                {
                    Cursor = HandCursors.Open(this);
                    break;
                }
                if (doc.TryGetTextLayout(page, out var layout))
                {
                    Cursor = layout.HitTestChar(norm, nearest: false) >= 0
                        ? Cursors.IBeam
                        : _handTool && ImageAt(page, norm) == null ? HandCursors.Open(this) : null;
                    break;
                }
                await doc.GetTextLayoutAsync(page, WorkPriority.High);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            _hoverBusy = false;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_doc == null) return;
        e.Handled = true;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            SetZoom(_zoom * Math.Pow(1.2, e.Delta / 120.0), e.GetPosition(this));
            return;
        }
        double amount = WheelAmount(e.Delta);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) SetOffset(_offset.X - amount, _offset.Y);
        else ScrollVertical(-amount, immediateFlip: false);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool noHorizontalScroll = _extent.Width <= _viewport.Width + 0.5;
        switch (e.Key)
        {
            case Key.Home:
                FirstPage();
                break;
            case Key.End:
                LastPage();
                break;
            case Key.Space:
                // Like Acrobat: hold Space and drag to pan; a plain tap still pages on release.
                if (!e.IsRepeat && !_spaceHeld)
                {
                    _spaceHeld = true;
                    _spacePanned = false;
                    if (_drag == DragMode.None) Cursor = HandCursors.Open(this);
                }
                break;
            case Key.Left when noHorizontalScroll && Keyboard.Modifiers == ModifierKeys.None:
                PreviousPage();
                break;
            case Key.Right when noHorizontalScroll && Keyboard.Modifiers == ModifierKeys.None:
                NextPage();
                break;
            case Key.Escape when _navigationCompletion != null:
                CancelNavigation();
                ScheduleRender();
                break;
            case Key.Escape when HasSelection:
                ClearSelection();
                break;
            default:
                base.OnKeyDown(e);
                return;
        }
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key != Key.Space || !_spaceHeld) return;
        _spaceHeld = false;
        if (!_spacePanned && _drag == DragMode.None)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) PageUp();
            else PageDown();
        }
        if (_drag == DragMode.None) Cursor = _handTool ? HandCursors.Open(this) : null;
        e.Handled = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (!_spaceHeld) return;
        _spaceHeld = false;
        if (_drag == DragMode.None) Cursor = _handTool ? HandCursors.Open(this) : null;
    }
}
