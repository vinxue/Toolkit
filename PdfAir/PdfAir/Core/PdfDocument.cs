using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfAir.Core.Pdfium;

namespace PdfAir.Core;

public sealed class PdfPasswordException(bool wasIncorrect)
    : Exception("A password is required to open this document.")
{
    public bool WasIncorrect { get; } = wasIncorrect;
}

public sealed class PdfOpenException(string message) : Exception(message);

public sealed class PdfImageException(string message) : Exception(message);

/// <summary>A link/bookmark target. Coordinates are PDF page space and resolved lazily.</summary>
public readonly record struct PdfDestination(int PageIndex, double? PageX, double? PageY);

/// <summary>Rects are normalized (0..1) to the page as displayed with its own /Rotate applied.</summary>
public sealed record PdfLink(Rect[] Rects, PdfDestination? Destination, string? Uri);

/// <summary>An embedded raster image on a page; Rect is normalized (0..1) to the displayed page.</summary>
public sealed record PdfImageInfo(int Page, int[] ObjectPath, Rect Rect)
{
    internal bool IsVisibilityResolved { get; init; }
    internal PdfImageHitMask? HitMask { get; init; }
    internal bool Contains(Point point) => IsVisibilityResolved && Rect.Contains(point) && (HitMask?.Contains(point) ?? true);
}

internal sealed class PdfImageHitMask(Rect bounds, int width, int height, byte[] bits)
{
    public bool Contains(Point point)
    {
        if (!bounds.Contains(point)) return false;
        int column = Math.Min(width - 1, (int)((point.X - bounds.X) / bounds.Width * width));
        int row = Math.Min(height - 1, (int)((point.Y - bounds.Y) / bounds.Height * height));
        int index = row * width + column;
        return (bits[index >> 3] & (1 << (index & 7))) != 0;
    }
}

public sealed record SearchMatch(int Page, int CharIndex, int Length, Rect[] Rects)
{
    public int PageNumber => Page + 1;
}

internal sealed record SearchPreview(string ContextBefore, string MatchedText, string ContextAfter)
{
    public string Preview => ContextBefore + MatchedText + ContextAfter;
}

/// <summary>Inclusive character range on one page; End may exceed the page's character count.</summary>
public readonly record struct TextRange(int Page, int Start, int End);

/// <summary>Document information dictionary plus a few file-level facts.</summary>
public sealed record PdfProperties(
    string? Title, string? Author, string? Subject, string? Keywords, string? Creator, string? Producer,
    DateTimeOffset? Created, DateTimeOffset? Modified, string? Version, bool FastWebView);

public sealed class OutlineNode : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isCurrent;

    public required string Title { get; init; }
    public PdfDestination? Destination { get; init; }
    public List<OutlineNode> Children { get; init; } = [];

    /// <summary>Bound to the tree item so expand/collapse all works with virtualization.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }

    /// <summary>True for the bookmark of the chapter that contains the current page.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Title;
}

/// <summary>
/// A PDFium document. All native work is marshalled to <see cref="PdfiumWorker"/>;
/// public members are either immutable after open or return tasks.
/// </summary>
public sealed unsafe class PdfDocument
{
    private const long MaxImageBitmapBytes = 64L << 20;
    private const int MaxImageDimension = 16_384;
    private const int NormScale = 1_000_000;
    private const int PageCacheSize = 4;
    private const int TextLayoutCacheSize = 32;
    private const int InlineCompactVisitedPages = 120;
    private const int IdleCompactVisitedPages = 60;
    private const int NativeIdleMilliseconds = 4000;
    private const long MaxRetainedScratchBytes = 16L << 20;
    private const int ScratchIdleMilliseconds = 1000;
    private const int RenderSliceMilliseconds = 10;

    private static byte* s_scratch;
    private static long s_scratchSize;
    private static long s_scratchLastUse;
    private static readonly Timer s_scratchTrimTimer = new(
        static state => { _ = PdfiumWorker.Run(TrimScratchIfIdle, WorkPriority.Low); },
        null, Timeout.Infinite, Timeout.Infinite);

    private sealed class PageEntry
    {
        public int Index;
        public IntPtr Page;
        public IntPtr Text;
    }

    private IntPtr _doc;
    private FileStream? _stream;
    private GCHandle _streamHandle;
    private FPDF_FILEACCESS* _access;
    private byte[]? _passwordBytes;
    private readonly LinkedList<PageEntry> _lru = new();
    private readonly Dictionary<int, LinkedListNode<PageEntry>> _pages = [];
    private readonly HashSet<int> _visitedNativePages = [];
    private long _lastNativeUse;
    private readonly Timer _nativeTrimTimer;
    private readonly object _textLayoutGate = new();
    private readonly LinkedList<PageTextLayout> _textLayoutLru = new();
    private readonly Dictionary<int, LinkedListNode<PageTextLayout>> _textLayouts = [];
    private volatile bool _closed;

    private PdfDocument(string path)
    {
        FilePath = path;
        _nativeTrimTimer = new Timer(
            state => { _ = PdfiumWorker.Run(((PdfDocument)state!).TrimNativeIfIdle, WorkPriority.Low); },
            this, Timeout.Infinite, Timeout.Infinite);
    }

    public string FilePath { get; }
    public int PageCount { get; private set; }
    public long FileSize { get; private set; }

    /// <summary>The password that opened the document, so a reload doesn't ask again.</summary>
    public string? Password { get; private set; }

    /// <summary>Page sizes in points (1/72 inch) with the page's /Rotate applied.</summary>
    public Size[] PageSizes { get; private set; } = [];

    public static Task<PdfDocument> OpenAsync(string path, string? password) =>
        PdfiumWorker.Run(() =>
        {
            var document = new PdfDocument(path);
            document.Load(password);
            return document;
        }, WorkPriority.High);

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _nativeTrimTimer.Dispose();
        ClearTextLayouts();
        PdfiumWorker.Run(() =>
        {
            CloseAllCachedPages();
            _visitedNativePages.Clear();
            if (_doc != IntPtr.Zero)
            {
                Native.FPDF_CloseDocument(_doc);
                _doc = IntPtr.Zero;
            }
            ReleaseFile();
            ReleaseScratchBuffer();
        });
    }

    /// <summary>Closes parsed pages and compacts PDFium's document-level object/stream caches for a background tab.</summary>
    public void TrimCache()
    {
        if (_closed) return;
        ClearTextLayouts();
        PdfiumWorker.Run(() =>
        {
            if (_closed || _doc == IntPtr.Zero) return;
            CloseAllCachedPages();
            if (_visitedNativePages.Count > 0) CompactNativeDocument();
        }, WorkPriority.Low);
    }

    private void ClearTextLayouts()
    {
        lock (_textLayoutGate)
        {
            _textLayouts.Clear();
            _textLayoutLru.Clear();
        }
    }

    // ---------------------------------------------------------------- public async API

    public Task<BitmapSource> RenderAsync(int page, int width, int height, int rotation, Int32Rect? region,
        bool printing, WorkPriority priority, CancellationToken token = default, bool cachePage = true) =>
        PdfiumWorker.Run(() => Render(page, width, height, rotation, region, printing, cachePage, token), priority, token);

    /// <summary>Synchronously retrieves a cached managed text layout on any thread without blocking on PDFium.</summary>
    public bool TryGetTextLayout(int page, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PageTextLayout? layout)
    {
        lock (_textLayoutGate)
        {
            if (_textLayouts.TryGetValue(page, out var node))
            {
                _textLayoutLru.Remove(node);
                _textLayoutLru.AddFirst(node);
                layout = node.Value;
                return true;
            }
        }
        layout = null;
        return false;
    }

    public Task<PageTextLayout> GetTextLayoutAsync(int page, WorkPriority priority = WorkPriority.High,
        CancellationToken token = default)
    {
        if (TryGetTextLayout(page, out var cached)) return Task.FromResult(cached);
        return PdfiumWorker.Run(() => GetOrLoadTextLayout(page), priority, token);
    }

    /// <summary>Atomically hit-tests the drag point and computes selection rects for visible pages in one worker hop.</summary>
    internal Task<(int Index, Dictionary<int, Rect[]>? Rects)> UpdateDragSelectionAsync(
        int page, Point norm, int anchorPage, int anchorIndex, IReadOnlyList<int> visiblePages,
        int previousPage, int previousIndex) =>
        PdfiumWorker.Run<(int, Dictionary<int, Rect[]>?)>(() =>
        {
            int index = HitTestChar(page, norm, nearest: true);
            if (index < 0) return (-1, null);
            if (page == previousPage && index == previousIndex) return (index, null);
            bool forward = anchorPage < page || (anchorPage == page && anchorIndex <= index);
            int startPage = forward ? anchorPage : page;
            int startIndex = forward ? anchorIndex : index;
            int endPage = forward ? page : anchorPage;
            int endIndex = forward ? index : anchorIndex;
            var rects = new Dictionary<int, Rect[]>();
            foreach (int p in visiblePages)
            {
                if (p < startPage || p > endPage) continue;
                int s = p == startPage ? startIndex : 0;
                int e = p == endPage ? endIndex : int.MaxValue;
                rects[p] = GetTextRects(new TextRange(p, s, e));
            }
            return (index, rects);
        }, WorkPriority.High);

    public Task<Dictionary<int, Rect[]>> GetTextRectsAsync(IReadOnlyList<TextRange> ranges) =>
        PdfiumWorker.Run(() =>
        {
            var result = new Dictionary<int, Rect[]>();
            foreach (var range in ranges) result[range.Page] = GetTextRects(range);
            return result;
        }, WorkPriority.High);

    public Task<string> GetTextAsync(IReadOnlyList<TextRange> ranges) =>
        PdfiumWorker.Run(() =>
        {
            var sb = new StringBuilder();
            foreach (var range in ranges)
            {
                if (sb.Length > 0 && !EndsWithNewLine(sb)) sb.Append("\r\n");
                sb.Append(GetText(range));
            }
            return sb.ToString();
        }, WorkPriority.Normal);

    public Task<List<SearchMatch>> SearchPageAsync(int page, string query, bool matchCase, bool wholeWord,
        CancellationToken token) =>
        SearchPageAsync(page, query, matchCase, wholeWord, token, 10000);

    internal Task<List<SearchMatch>> SearchPageAsync(int page, string query, bool matchCase, bool wholeWord,
        CancellationToken token, int maxMatches) =>
        PdfiumWorker.Run(() => SearchPage(page, query, matchCase, wholeWord, token, Math.Clamp(maxMatches, 1, 10001)), WorkPriority.Low, token);

    internal Task<SearchPreview> GetSearchPreviewAsync(SearchMatch match, CancellationToken token) =>
        PdfiumWorker.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var text = GetTextPage(GetEntry(match.Page));
            token.ThrowIfCancellationRequested();
            int characters = Native.FPDFText_CountChars(text);
            int index = Math.Clamp(match.CharIndex, 0, characters);
            int count = Math.Clamp(match.Length, 0, characters - index);
            int before = Math.Max(0, index - 36);
            int end = index + count;
            int after = Math.Min(36, characters - end);
            return new SearchPreview(
                (before > 0 ? "\u2026" : string.Empty) + ReadSearchFragment(text, before, index - before).TrimStart(),
                ReadSearchFragment(text, index, Math.Min(count, 80)) + (count > 80 ? "\u2026" : string.Empty),
                ReadSearchFragment(text, end, after).TrimEnd() + (end + after < characters ? "\u2026" : string.Empty));
        }, WorkPriority.Low, token);

    public Task<PdfLink[]> GetLinksAsync(int page) =>
        PdfiumWorker.Run(() => GetLinks(page), WorkPriority.Normal);

    public Task<PdfImageInfo[]> GetImagesAsync(int page) =>
        PdfiumWorker.Run(() => GetImages(page), WorkPriority.Normal);

    public Task<PdfImageInfo?> GetVisibleImageAsync(PdfImageInfo image) =>
        PdfiumWorker.Run(() =>
        {
            var entry = GetEntry(image.Page);
            var obj = GetImageObject(entry.Page, image.ObjectPath, out _);
            if (obj == IntPtr.Zero) throw new PdfImageException("The image could not be found.");
            GetImagePixelSize(obj);
            return CreateVisibleImage(entry.Page, image.Page, image.ObjectPath, image.Rect);
        }, WorkPriority.High);

    public Task<BitmapSource?> GetImageBitmapAsync(PdfImageInfo image) =>
        PdfiumWorker.Run<BitmapSource?>(() => GetImageBitmap(image) ??
            throw new PdfImageException("The image could not be rendered."), WorkPriority.High);

    /// <summary>Resolves a destination to a normalized point, or null to mean "top of page".</summary>
    public Task<Point?> GetDestinationPointAsync(PdfDestination destination) =>
        PdfiumWorker.Run<Point?>(() =>
        {
            if (destination.PageY is not double y) return null;
            var entry = GetEntry(destination.PageIndex);
            return PageToNorm(entry.Page, destination.PageX ?? 0, y);
        }, WorkPriority.High);

    public Task<PdfProperties> GetPropertiesAsync() =>
        PdfiumWorker.Run(() =>
        {
            if (_closed || _doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfDocument));
            int version;
            string? versionText = Native.FPDF_GetFileVersion(_doc, &version) != 0 && version > 0
                ? $"{version / 10}.{version % 10}"
                : null;
            return new PdfProperties(
                MetaText("Title"), MetaText("Author"), MetaText("Subject"), MetaText("Keywords"),
                MetaText("Creator"), MetaText("Producer"),
                ParsePdfDate(MetaText("CreationDate")), ParsePdfDate(MetaText("ModDate")),
                versionText, IsLinearized());
        }, WorkPriority.High);

    private string? MetaText(string tag)
    {
        var tagBytes = Encoding.ASCII.GetBytes(tag + "\0");
        fixed (byte* t = tagBytes)
        {
            uint length = Native.FPDF_GetMetaText(_doc, t, null, 0);
            if (length <= 2) return null;
            var buffer = new byte[length];
            fixed (byte* p = buffer) Native.FPDF_GetMetaText(_doc, t, p, length);
            var text = Encoding.Unicode.GetString(buffer, 0, (int)length - 2).Trim();
            return text.Length == 0 ? null : text;
        }
    }

    // Linearized ("fast web view") files must declare it in the first object, within 1 KB.
    private bool IsLinearized()
    {
        if (_stream is null) return false;
        var head = new byte[(int)Math.Min(1024, _stream.Length)];
        _stream.Position = 0;
        _stream.ReadExactly(head);
        return Encoding.ASCII.GetString(head).Contains("/Linearized", StringComparison.Ordinal);
    }

    /// <summary>Parses "D:YYYYMMDDHHmmSSOHH'mm'" where everything after the year is optional.</summary>
    internal static DateTimeOffset? ParsePdfDate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var s = value.StartsWith("D:", StringComparison.Ordinal) ? value[2..] : value;
        int Part(int index, int length, int fallback) =>
            s.Length >= index + length && int.TryParse(s.AsSpan(index, length), NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        int year = Part(0, 4, -1);
        if (year < 1) return null;
        try
        {
            var local = new DateTime(year, Math.Max(1, Part(4, 2, 1)), Math.Max(1, Part(6, 2, 1)),
                Part(8, 2, 0), Part(10, 2, 0), Part(12, 2, 0));
            // Without a zone the spec leaves it unknown; showing it as local time matches other viewers.
            var offset = TimeZoneInfo.Local.GetUtcOffset(local);
            if (s.Length > 14 && s[14] is '+' or '-' or 'Z')
            {
                offset = new TimeSpan(Part(15, 2, 0), Part(18, 2, 0), 0);
                if (s[14] == '-') offset = -offset;
            }
            return new DateTimeOffset(local, offset);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public Task<List<OutlineNode>> GetOutlineAsync() =>
        PdfiumWorker.Run(() =>
        {
            int total = 0;
            return ReadOutline(IntPtr.Zero, 0, [], ref total);
        }, WorkPriority.Normal);

    // ---------------------------------------------------------------- open / close

    private void Load(string? password)
    {
        Password = password;
        FileStream stream;
        try
        {
            stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PdfOpenException(ex.Message);
        }

        if (stream.Length > uint.MaxValue)
        {
            stream.Dispose();
            throw new PdfOpenException("Files larger than 4 GB are not supported.");
        }

        _stream = stream;
        FileSize = stream.Length;
        _streamHandle = GCHandle.Alloc(stream);
        _access = (FPDF_FILEACCESS*)NativeMemory.Alloc((nuint)sizeof(FPDF_FILEACCESS));
        _access->FileLen = (uint)stream.Length;
        _access->GetBlock = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, uint, byte*, uint, int>)&ReadBlock;
        _access->Param = GCHandle.ToIntPtr(_streamHandle);

        _passwordBytes = password is null ? null : Encoding.UTF8.GetBytes(password + "\0");
        fixed (byte* p = _passwordBytes)
            _doc = Native.FPDF_LoadCustomDocument(_access, p);

        if (_doc == IntPtr.Zero)
        {
            uint error = Native.FPDF_GetLastError();
            ReleaseFile();
            throw error switch
            {
                Native.FPDF_ERR_PASSWORD => new PdfPasswordException(password != null),
                Native.FPDF_ERR_FILE => new PdfOpenException("The file could not be read."),
                Native.FPDF_ERR_FORMAT => new PdfOpenException("The file is not a PDF document or is damaged."),
                Native.FPDF_ERR_SECURITY => new PdfOpenException("The document uses an unsupported security handler."),
                _ => new PdfOpenException("The document could not be opened."),
            };
        }

        PageCount = Native.FPDF_GetPageCount(_doc);
        var sizes = new Size[PageCount];
        for (int i = 0; i < sizes.Length; i++)
        {
            FS_SIZEF size;
            if (Native.FPDF_GetPageSizeByIndexF(_doc, i, &size) == 0 || size.Width < 1 || size.Height < 1)
                size = new FS_SIZEF { Width = 612, Height = 792 };
            sizes[i] = new Size(size.Width, size.Height);
        }
        PageSizes = sizes;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadBlock(IntPtr param, uint position, byte* buffer, uint size)
    {
        try
        {
            var stream = (FileStream)GCHandle.FromIntPtr(param).Target!;
            stream.Position = position;
            stream.ReadExactly(new Span<byte>(buffer, checked((int)size)));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private void ReleaseFile()
    {
        if (_access != null)
        {
            NativeMemory.Free(_access);
            _access = null;
        }
        if (_streamHandle.IsAllocated) _streamHandle.Free();
        _stream?.Dispose();
        _stream = null;
    }

    // ---------------------------------------------------------------- page cache

    private void TouchNativeActivity()
    {
        _lastNativeUse = Environment.TickCount64;
        if (!_closed) _nativeTrimTimer.Change(NativeIdleMilliseconds, Timeout.Infinite);
    }

    private void TrimNativeIfIdle()
    {
        if (_closed || _doc == IntPtr.Zero) return;
        if (Environment.TickCount64 - _lastNativeUse < NativeIdleMilliseconds) return;
        CloseAllCachedPages();
        if (_visitedNativePages.Count >= IdleCompactVisitedPages)
            CompactNativeDocument();
    }

    private void CloseAllCachedPages()
    {
        foreach (var entry in _lru) ClosePageEntry(entry);
        _lru.Clear();
        _pages.Clear();
    }

    /// <summary>
    /// Reopens the native document against the same FileStream to release document-owned caches.
    /// Subsequent native operations may need to parse resources again.
    /// </summary>
    private void CompactNativeDocument()
    {
        if (_closed || _doc == IntPtr.Zero || _access == null) return;
        CloseAllCachedPages();
        Native.FPDF_CloseDocument(_doc);
        fixed (byte* p = _passwordBytes)
            _doc = Native.FPDF_LoadCustomDocument(_access, p);
        _visitedNativePages.Clear();
    }

    private IntPtr LoadTemporaryPage(int index)
    {
        TouchNativeActivity();
        if (!_visitedNativePages.Contains(index) && _visitedNativePages.Count >= InlineCompactVisitedPages)
            CompactNativeDocument();
        if (_doc == IntPtr.Zero) throw new InvalidOperationException("Document handle is unavailable.");
        var page = Native.FPDF_LoadPage(_doc, index);
        if (page != IntPtr.Zero) _visitedNativePages.Add(index);
        return page;
    }

    private PageEntry GetEntry(int index)
    {
        if (_closed || _doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfDocument));
        if ((uint)index >= (uint)PageCount) throw new ArgumentOutOfRangeException(nameof(index));
        TouchNativeActivity();

        if (_pages.TryGetValue(index, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value;
        }

        if (!_visitedNativePages.Contains(index) && _visitedNativePages.Count >= InlineCompactVisitedPages)
            CompactNativeDocument();

        // Evict before loading another page to keep the cached native page-handle count bounded.
        while (_lru.Count >= PageCacheSize)
        {
            var last = _lru.Last!.Value;
            _lru.RemoveLast();
            _pages.Remove(last.Index);
            ClosePageEntry(last);
        }

        if (_doc == IntPtr.Zero) throw new InvalidOperationException("Document handle is unavailable.");
        var page = Native.FPDF_LoadPage(_doc, index);
        if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {index + 1} could not be loaded.");
        _visitedNativePages.Add(index);

        var entry = new PageEntry { Index = index, Page = page };
        _pages[index] = _lru.AddFirst(entry);
        return entry;
    }

    private static IntPtr GetTextPage(PageEntry entry)
    {
        if (entry.Text == IntPtr.Zero)
        {
            entry.Text = Native.FPDFText_LoadPage(entry.Page);
            if (entry.Text == IntPtr.Zero) throw new InvalidOperationException("Text could not be loaded.");
        }
        return entry.Text;
    }

    private static void ClosePageEntry(PageEntry entry)
    {
        if (entry.Text != IntPtr.Zero) Native.FPDFText_ClosePage(entry.Text);
        if (entry.Page != IntPtr.Zero) Native.FPDF_ClosePage(entry.Page);
        entry.Text = entry.Page = IntPtr.Zero;
    }

    // ---------------------------------------------------------------- coordinates

    private static Point PageToNorm(IntPtr page, double x, double y)
    {
        int dx, dy;
        Native.FPDF_PageToDevice(page, 0, 0, NormScale, NormScale, 0, x, y, &dx, &dy);
        return new Point(dx / (double)NormScale, dy / (double)NormScale);
    }

    private static Rect NormRect(IntPtr page, double left, double top, double right, double bottom) =>
        new(PageToNorm(page, left, top), PageToNorm(page, right, bottom));

    // ---------------------------------------------------------------- rendering

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NeedToPause(IFSDK_PAUSE* pause) =>
        Environment.TickCount64 >= (long)pause->User ? 1 : 0;

    private static void RenderPageToBitmap(IntPtr bitmap, IntPtr page, int startX, int startY,
        int width, int height, int rotation, bool printing, CancellationToken token)
    {
        int flags = Native.FPDF_ANNOT | (printing ? Native.FPDF_PRINTING : 0);
        if (printing)
        {
            Native.FPDF_RenderPageBitmap(bitmap, page, startX, startY, width, height, rotation & 3, flags);
            return;
        }

        IFSDK_PAUSE pause = new()
        {
            Version = 1,
            NeedToPauseNow = (IntPtr)(delegate* unmanaged[Cdecl]<IFSDK_PAUSE*, int>)&NeedToPause,
            User = (IntPtr)(Environment.TickCount64 + RenderSliceMilliseconds),
        };
        try
        {
            int status = Native.FPDF_RenderPageBitmap_Start(bitmap, page, startX, startY, width, height, rotation & 3, flags, &pause);
            while (status == Native.FPDF_RENDER_TOBECONTINUED)
            {
                token.ThrowIfCancellationRequested();
                pause.User = (IntPtr)(Environment.TickCount64 + RenderSliceMilliseconds);
                status = Native.FPDF_RenderPage_Continue(page, &pause);
            }
            if (status == Native.FPDF_RENDER_FAILED)
                throw new InvalidOperationException("Page could not be rendered.");
        }
        finally
        {
            Native.FPDF_RenderPage_Close(page);
        }
    }

    private BitmapSource Render(int pageIndex, int width, int height, int rotation, Int32Rect? region,
        bool printing, bool cachePage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || _doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfDocument));
        if ((uint)pageIndex >= (uint)PageCount) throw new ArgumentOutOfRangeException(nameof(pageIndex));

        var r = region ?? new Int32Rect(0, 0, width, height);
        int stride = r.Width * 4;
        long size = (long)stride * r.Height;
        if (r.Width <= 0 || r.Height <= 0 || size > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(region));

        IntPtr pageHandle;
        bool temporaryPage = false;
        if (cachePage)
        {
            pageHandle = GetEntry(pageIndex).Page;
        }
        else if (_pages.TryGetValue(pageIndex, out var cachedNode))
        {
            pageHandle = cachedNode.Value.Page;
        }
        else
        {
            pageHandle = LoadTemporaryPage(pageIndex);
            if (pageHandle == IntPtr.Zero) throw new InvalidOperationException($"Page {pageIndex + 1} could not be loaded.");
            temporaryPage = true;
        }

        var bitmap = IntPtr.Zero;
        try
        {
            token.ThrowIfCancellationRequested();
            if (size > s_scratchSize)
            {
                ReleaseScratchBuffer();
                s_scratch = (byte*)NativeMemory.Alloc((nuint)size);
                s_scratchSize = size;
            }

            bitmap = Native.FPDFBitmap_CreateEx(r.Width, r.Height, Native.FPDFBitmap_BGRx, s_scratch, stride);
            if (bitmap == IntPtr.Zero) throw new OutOfMemoryException();
            Native.FPDFBitmap_FillRect(bitmap, 0, 0, r.Width, r.Height, 0xFFFFFFFF);
            token.ThrowIfCancellationRequested();
            RenderPageToBitmap(bitmap, pageHandle, -r.X, -r.Y, width, height, rotation, printing, token);
            token.ThrowIfCancellationRequested();
            var source = BitmapSource.Create(r.Width, r.Height, 96, 96, PixelFormats.Bgr32, null,
                (IntPtr)s_scratch, (int)size, stride);
            source.Freeze();
            token.ThrowIfCancellationRequested();
            return source;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) Native.FPDFBitmap_Destroy(bitmap);
            if (temporaryPage) Native.FPDF_ClosePage(pageHandle);
            s_scratchLastUse = Environment.TickCount64;
            if (s_scratchSize > MaxRetainedScratchBytes) ReleaseScratchBuffer();
            else s_scratchTrimTimer.Change(ScratchIdleMilliseconds, Timeout.Infinite);
        }
    }

    private static void TrimScratchIfIdle()
    {
        if (Environment.TickCount64 - s_scratchLastUse >= ScratchIdleMilliseconds) ReleaseScratchBuffer();
    }

    private static void ReleaseScratchBuffer()
    {
        s_scratchTrimTimer.Change(Timeout.Infinite, Timeout.Infinite);
        NativeMemory.Free(s_scratch);
        s_scratch = null;
        s_scratchSize = 0;
    }

    // ---------------------------------------------------------------- text

    private PageTextLayout GetOrLoadTextLayout(int pageIndex)
    {
        if (TryGetTextLayout(pageIndex, out var existing)) return existing;

        var entry = GetEntry(pageIndex);
        var text = GetTextPage(entry);
        int count = Math.Max(0, Native.FPDFText_CountChars(text));

        var boxes = new PageTextLayout.NormBox[count];
        var chars = new char[count];
        if (count > 0)
        {
            // FPDF_PageToDevice is strictly affine; sample 3 basis points once instead of 2*N P/Invokes.
            const double Basis = 1000.0;
            int ox, oy, xx, xy, yx, yy;
            Native.FPDF_PageToDevice(entry.Page, 0, 0, NormScale, NormScale, 0, 0, 0, &ox, &oy);
            Native.FPDF_PageToDevice(entry.Page, 0, 0, NormScale, NormScale, 0, Basis, 0, &xx, &xy);
            Native.FPDF_PageToDevice(entry.Page, 0, 0, NormScale, NormScale, 0, 0, Basis, &yx, &yy);

            double u0 = ox / (double)NormScale;
            double v0 = oy / (double)NormScale;
            double ux = (xx - ox) / (Basis * NormScale);
            double vx = (xy - oy) / (Basis * NormScale);
            double uy = (yx - ox) / (Basis * NormScale);
            double vy = (yy - oy) / (Basis * NormScale);

            for (int i = 0; i < count; i++)
            {
                FS_RECTF r;
                if (Native.FPDFText_GetLooseCharBox(text, i, &r) != 0 && r.Right != r.Left && r.Top != r.Bottom)
                {
                    double u1 = u0 + ux * r.Left + uy * r.Top;
                    double v1 = v0 + vx * r.Left + vy * r.Top;
                    double u2 = u0 + ux * r.Right + uy * r.Bottom;
                    double v2 = v0 + vx * r.Right + vy * r.Bottom;
                    float left = (float)Math.Min(u1, u2);
                    float right = (float)Math.Max(u1, u2);
                    float top = (float)Math.Min(v1, v2);
                    float bottom = (float)Math.Max(v1, v2);
                    if (float.IsFinite(left) && float.IsFinite(right) && float.IsFinite(top) && float.IsFinite(bottom) &&
                        right > left && bottom > top)
                        boxes[i] = new PageTextLayout.NormBox(left, top, right, bottom);
                }
            }

            var textBuf = new char[count + 1];
            fixed (char* p = textBuf)
            {
                int written = Native.FPDFText_GetText(text, 0, count, (ushort*)p);
                int copyLen = Math.Clamp(written - 1, 0, count);
                Array.Copy(textBuf, 0, chars, 0, copyLen);
            }
        }

        var layout = new PageTextLayout(pageIndex, PageSizes[pageIndex], boxes, chars);
        lock (_textLayoutGate)
        {
            if (_textLayouts.TryGetValue(pageIndex, out var raceNode))
            {
                _textLayoutLru.Remove(raceNode);
                _textLayoutLru.AddFirst(raceNode);
                return raceNode.Value;
            }
            _textLayouts[pageIndex] = _textLayoutLru.AddFirst(layout);
            while (_textLayoutLru.Count > TextLayoutCacheSize)
            {
                var oldest = _textLayoutLru.Last!.Value;
                _textLayoutLru.RemoveLast();
                _textLayouts.Remove(oldest.PageIndex);
            }
        }
        return layout;
    }

    private int HitTestChar(int pageIndex, Point norm, bool nearest) =>
        GetOrLoadTextLayout(pageIndex).HitTestChar(norm, nearest);

    private (IntPtr Page, IntPtr Text, int Start, int Count) ResolveRange(TextRange range)
    {
        var entry = GetEntry(range.Page);
        var text = GetTextPage(entry);
        int chars = Native.FPDFText_CountChars(text);
        int start = Math.Clamp(range.Start, 0, chars);
        int end = Math.Min(range.End, chars - 1);
        return (entry.Page, text, start, Math.Max(0, end - start + 1));
    }

    private Rect[] GetTextRects(TextRange range) =>
        GetOrLoadTextLayout(range.Page).GetSelectionRects(range.Start, range.End);

    private static Rect[] RectsFor(IntPtr page, IntPtr text, int start, int count)
    {
        int n = Native.FPDFText_CountRects(text, start, count);
        if (n <= 0) return [];
        var rects = new Rect[n];
        for (int i = 0; i < n; i++)
        {
            double l, t, r, b;
            Native.FPDFText_GetRect(text, i, &l, &t, &r, &b);
            rects[i] = NormRect(page, l, t, r, b);
        }
        return rects;
    }

    private string GetText(TextRange range)
    {
        var (_, text, start, count) = ResolveRange(range);
        if (count == 0) return string.Empty;
        var buffer = new char[count + 1];
        fixed (char* p = buffer)
        {
            int written = Native.FPDFText_GetText(text, start, count, (ushort*)p);
            return new string(p, 0, Math.Clamp(written - 1, 0, count));
        }
    }

    private static bool EndsWithNewLine(StringBuilder sb) => sb[^1] is '\n' or '\r';

    private static string ReadSearchFragment(IntPtr text, int start, int count)
    {
        if (count <= 0) return string.Empty;
        var buffer = new char[count * 2 + 1];
        int length;
        fixed (char* pointer = buffer)
            length = Math.Clamp(Native.FPDFText_GetText(text, start, count, (ushort*)pointer) - 1, 0, buffer.Length);
        var result = new StringBuilder(length);
        for (int index = 0; index < length; index++)
        {
            char character = char.IsWhiteSpace(buffer[index]) || char.IsControl(buffer[index]) ? ' ' : buffer[index];
            if (character != ' ' || result.Length == 0 || result[^1] != ' ') result.Append(character);
        }
        return result.ToString();
    }

    private List<SearchMatch> SearchPage(int pageIndex, string query, bool matchCase, bool wholeWord,
        CancellationToken token, int maxMatches)
    {
        if (_closed || _doc == IntPtr.Zero) throw new ObjectDisposedException(nameof(PdfDocument));
        if ((uint)pageIndex >= (uint)PageCount) throw new ArgumentOutOfRangeException(nameof(pageIndex));

        var matches = new List<SearchMatch>();
        IntPtr page = IntPtr.Zero, text = IntPtr.Zero;
        bool temporary = false;
        if (_pages.TryGetValue(pageIndex, out var cached))
        {
            page = cached.Value.Page;
            text = GetTextPage(cached.Value);
        }
        else
        {
            page = LoadTemporaryPage(pageIndex);
            if (page == IntPtr.Zero) return matches;
            text = Native.FPDFText_LoadPage(page);
            if (text == IntPtr.Zero)
            {
                Native.FPDF_ClosePage(page);
                return matches;
            }
            temporary = true;
        }

        try
        {
            int characters = Native.FPDFText_CountChars(text);
            uint flags = (matchCase ? Native.FPDF_MATCHCASE : 0) | (wholeWord ? Native.FPDF_MATCHWHOLEWORD : 0);
            fixed (char* q = query)
            {
                var handle = Native.FPDFText_FindStart(text, q, flags, 0);
                if (handle == IntPtr.Zero) return matches;
                try
                {
                    while (matches.Count < maxMatches && Native.FPDFText_FindNext(handle) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int index = Native.FPDFText_GetSchResultIndex(handle);
                        int count = Native.FPDFText_GetSchCount(handle);
                        if (index < 0 || index >= characters || count <= 0) continue;
                        matches.Add(new SearchMatch(pageIndex, index, count, RectsFor(page, text, index, count)));
                    }
                }
                finally
                {
                    Native.FPDFText_FindClose(handle);
                }
            }
            return matches;
        }
        finally
        {
            if (temporary)
            {
                Native.FPDFText_ClosePage(text);
                Native.FPDF_ClosePage(page);
            }
        }
    }

    // ---------------------------------------------------------------- links & outline

    private PdfLink[] GetLinks(int pageIndex)
    {
        var entry = GetEntry(pageIndex);
        var links = new List<PdfLink>();

        int pos = 0;
        IntPtr link;
        while (Native.FPDFLink_Enumerate(entry.Page, &pos, &link) != 0)
        {
            FS_RECTF r;
            if (Native.FPDFLink_GetAnnotRect(link, &r) == 0) continue;
            PdfDestination? destination = null;
            string? uri = null;
            var dest = Native.FPDFLink_GetDest(_doc, link);
            if (dest != IntPtr.Zero) destination = ReadDest(dest);
            else (destination, uri) = ReadAction(Native.FPDFLink_GetAction(link));
            if (destination != null || uri != null)
                links.Add(new PdfLink([NormRect(entry.Page, r.Left, r.Top, r.Right, r.Bottom)], destination, uri));
        }

        var webLinks = Native.FPDFLink_LoadWebLinks(GetTextPage(entry));
        if (webLinks != IntPtr.Zero)
        {
            try
            {
                int count = Native.FPDFLink_CountWebLinks(webLinks);
                for (int i = 0; i < count; i++)
                {
                    int length = Native.FPDFLink_GetURL(webLinks, i, null, 0);
                    if (length <= 1) continue;
                    var buffer = new char[length];
                    fixed (char* p = buffer) Native.FPDFLink_GetURL(webLinks, i, (ushort*)p, length);
                    var url = new string(buffer, 0, length - 1);

                    int rectCount = Native.FPDFLink_CountRects(webLinks, i);
                    var rects = new List<Rect>(rectCount);
                    for (int j = 0; j < rectCount; j++)
                    {
                        double l, t, rr, b;
                        if (Native.FPDFLink_GetRect(webLinks, i, j, &l, &t, &rr, &b) != 0)
                            rects.Add(NormRect(entry.Page, l, t, rr, b));
                    }
                    if (rects.Count > 0) links.Add(new PdfLink([.. rects], null, url));
                }
            }
            finally
            {
                Native.FPDFLink_CloseWebLinks(webLinks);
            }
        }
        return [.. links];
    }

    private PdfImageInfo[] GetImages(int pageIndex)
    {
        var entry = GetEntry(pageIndex);
        var images = new List<PdfImageInfo>();
        var path = new List<int>(4);
        var identity = new FS_MATRIX { A = 1, D = 1 };
        int count = Native.FPDFPage_CountObjects(entry.Page);
        for (int i = 0; i < count; i++)
        {
            var obj = Native.FPDFPage_GetObject(entry.Page, i);
            if (obj == IntPtr.Zero) continue;
            path.Add(i);
            CollectImages(entry.Page, pageIndex, obj, identity, path, images, depth: 0);
            path.RemoveAt(path.Count - 1);
        }
        return [.. images];
    }

    private void CollectImages(IntPtr page, int pageIndex, IntPtr obj, FS_MATRIX parentMatrix,
        List<int> path, List<PdfImageInfo> results, int depth)
    {
        if (depth > 16 || results.Count >= 512) return;
        int type = Native.FPDFPageObj_GetType(obj);
        if (type is Native.FPDF_PAGEOBJ_IMAGE or Native.FPDF_PAGEOBJ_FORM)
        {
            int active;
            if (Native.FPDFPageObj_GetIsActive(obj, &active) == 0 || active == 0) return;
        }
        if (type == Native.FPDF_PAGEOBJ_IMAGE)
        {
            float left, bottom, right, top;
            if (Native.FPDFPageObj_GetBounds(obj, &left, &bottom, &right, &top) == 0) return;

            var rect = depth == 0
                ? NormRect(page, left, top, right, bottom)
                : TransformedNormRect(page, left, bottom, right, top, parentMatrix);

            rect.Intersect(new Rect(0, 0, 1, 1));
            if (!rect.IsEmpty && rect.Width >= 0.005 && rect.Height >= 0.005)
                results.Add(new PdfImageInfo(pageIndex, [.. path], rect));
        }
        else if (type == Native.FPDF_PAGEOBJ_FORM)
        {
            FS_MATRIX local;
            if (Native.FPDFPageObj_GetMatrix(obj, &local) == 0)
                local = new FS_MATRIX { A = 1, D = 1 };
            var combined = MultiplyMatrix(local, parentMatrix);
            int childCount = Native.FPDFFormObj_CountObjects(obj);
            for (int i = 0; i < childCount; i++)
            {
                var child = Native.FPDFFormObj_GetObject(obj, (uint)i);
                if (child == IntPtr.Zero) continue;
                path.Add(i);
                CollectImages(page, pageIndex, child, combined, path, results, depth + 1);
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    private PdfImageInfo? CreateVisibleImage(IntPtr page, int pageIndex, int[] path, Rect bounds)
    {
        var pageSize = PageSizes[pageIndex];
        double displayedWidth = bounds.Width * pageSize.Width;
        double displayedHeight = bounds.Height * pageSize.Height;
        if (!double.IsFinite(displayedWidth) || !double.IsFinite(displayedHeight) ||
            displayedWidth <= 0 || displayedHeight <= 0) return null;
        double scale = 128 / Math.Max(displayedWidth, displayedHeight);
        int width = Math.Clamp((int)Math.Ceiling(displayedWidth * scale), 1, 128);
        int height = Math.Clamp((int)Math.Ceiling(displayedHeight * scale), 1, 128);
        var matrix = new FS_MATRIX
        {
            A = (float)(width / displayedWidth), D = (float)(height / displayedHeight),
            E = (float)(-bounds.X * width / bounds.Width), F = (float)(-bounds.Y * height / bounds.Height),
        };
        var bitmap = RenderIsolatedImage(page, path, matrix, width, height);
        if (bitmap == null) throw new PdfImageException("The image could not be inspected.");
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        var bits = new byte[(width * height + 7) / 8];
        int left = width, top = height, right = -1, bottom = -1, visible = 0;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                int index = row * width + column;
                if (pixels[index * 4 + 3] == 0) continue;
                bits[index >> 3] |= (byte)(1 << (index & 7));
                left = Math.Min(left, column);
                top = Math.Min(top, row);
                right = Math.Max(right, column);
                bottom = Math.Max(bottom, row);
                visible++;
            }
        }
        if (visible == 0) return null;
        var visibleBounds = new Rect(bounds.X + bounds.Width * left / width, bounds.Y + bounds.Height * top / height,
            bounds.Width * (right - left + 1) / width, bounds.Height * (bottom - top + 1) / height);
        return new PdfImageInfo(pageIndex, path, visibleBounds)
        {
            IsVisibilityResolved = true,
            HitMask = visible == width * height ? null : new PdfImageHitMask(bounds, width, height, bits),
        };
    }

    private static FS_MATRIX MultiplyMatrix(FS_MATRIX m1, FS_MATRIX m2) => new()
    {
        A = m1.A * m2.A + m1.B * m2.C,
        B = m1.A * m2.B + m1.B * m2.D,
        C = m1.C * m2.A + m1.D * m2.C,
        D = m1.C * m2.B + m1.D * m2.D,
        E = m1.E * m2.A + m1.F * m2.C + m2.E,
        F = m1.E * m2.B + m1.F * m2.D + m2.F,
    };

    private static Rect TransformedNormRect(IntPtr page, float left, float bottom, float right, float top, FS_MATRIX m)
    {
        static (double X, double Y) Apply(double x, double y, FS_MATRIX m) =>
            (m.A * x + m.C * y + m.E, m.B * x + m.D * y + m.F);

        var p1 = Apply(left, bottom, m);
        var p2 = Apply(right, bottom, m);
        var p3 = Apply(left, top, m);
        var p4 = Apply(right, top, m);

        double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
        double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
        double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
        double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
        return NormRect(page, minX, maxY, maxX, minY);
    }

    private static IntPtr GetImageObject(IntPtr page, int[] objectPath, out FS_MATRIX imageMatrix)
    {
        imageMatrix = new FS_MATRIX { A = 1, D = 1 };
        if (objectPath.Length == 0) return IntPtr.Zero;
        IntPtr obj = Native.FPDFPage_GetObject(page, objectPath[0]);
        for (int depth = 0; depth < objectPath.Length; depth++)
        {
            FS_MATRIX local;
            if (obj == IntPtr.Zero || Native.FPDFPageObj_GetMatrix(obj, &local) == 0) return IntPtr.Zero;
            imageMatrix = MultiplyMatrix(local, imageMatrix);
            if (depth == objectPath.Length - 1) break;
            if (Native.FPDFPageObj_GetType(obj) != Native.FPDF_PAGEOBJ_FORM) return IntPtr.Zero;
            obj = Native.FPDFFormObj_GetObject(obj, (uint)objectPath[depth + 1]);
        }
        return obj != IntPtr.Zero && Native.FPDFPageObj_GetType(obj) == Native.FPDF_PAGEOBJ_IMAGE ? obj : IntPtr.Zero;
    }

    private static (int Width, int Height) GetImagePixelSize(IntPtr obj)
    {
        uint pixelWidth, pixelHeight;
        if (Native.FPDFImageObj_GetImagePixelSize(obj, &pixelWidth, &pixelHeight) == 0 ||
            pixelWidth == 0 || pixelHeight == 0)
            throw new PdfImageException("The image dimensions could not be read.");
        if (pixelWidth > MaxImageDimension || pixelHeight > MaxImageDimension ||
            (ulong)pixelWidth * pixelHeight > MaxImageBitmapBytes / 4)
            throw new PdfImageException("This image is too large to process. The limit is 64 MiB of pixel data and 16,384 pixels per side.");
        return ((int)pixelWidth, (int)pixelHeight);
    }

    private BitmapSource? GetImageBitmap(PdfImageInfo image)
    {
        var entry = GetEntry(image.Page);
        var obj = GetImageObject(entry.Page, image.ObjectPath, out var imageMatrix);
        if (obj == IntPtr.Zero || !TryGetPageDisplayMatrix(entry.Page, out var pageMatrix)) return null;
        var (pixelWidth, pixelHeight) = GetImagePixelSize(obj);
        var displayed = MultiplyMatrix(imageMatrix, pageMatrix);
        var toPixels = new Matrix(displayed.A, displayed.B, displayed.C, displayed.D, displayed.E, displayed.F);
        if (!toPixels.HasInverse) return null;
        toPixels.Invert();
        toPixels.Scale(pixelWidth, -(double)pixelHeight);
        toPixels.Translate(0, pixelHeight);
        var renderingMatrix = new FS_MATRIX
        {
            A = (float)toPixels.M11, B = (float)toPixels.M12,
            C = (float)toPixels.M21, D = (float)toPixels.M22,
            E = (float)toPixels.OffsetX, F = (float)toPixels.OffsetY,
        };
        return RenderIsolatedImage(entry.Page, image.ObjectPath, renderingMatrix, (int)pixelWidth, (int)pixelHeight);
    }

    private static bool TryGetPageDisplayMatrix(IntPtr page, out FS_MATRIX matrix)
    {
        FS_RECTF bounds;
        if (Native.FPDF_GetPageBoundingBox(page, &bounds) == 0)
        {
            matrix = default;
            return false;
        }
        matrix = Native.FPDFPage_GetRotation(page) switch
        {
            1 => new FS_MATRIX { B = 1, C = 1, E = -bounds.Bottom, F = -bounds.Left },
            2 => new FS_MATRIX { A = -1, D = 1, E = bounds.Right, F = -bounds.Bottom },
            3 => new FS_MATRIX { B = -1, C = -1, E = bounds.Top, F = bounds.Right },
            _ => new FS_MATRIX { A = 1, D = -1, E = -bounds.Left, F = bounds.Top },
        };
        return true;
    }

    private static BitmapSource? RenderIsolatedImage(IntPtr page, int[] objectPath, FS_MATRIX matrix, int width, int height)
    {
        if (objectPath.Length == 0 || width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4) return null;
        var hidden = new List<IntPtr>();
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            IntPtr parent = page;
            for (int depth = 0; depth < objectPath.Length; depth++)
            {
                int count = depth == 0 ? Native.FPDFPage_CountObjects(parent) : Native.FPDFFormObj_CountObjects(parent);
                if ((uint)objectPath[depth] >= (uint)count || count < 0) return null;
                IntPtr selected = IntPtr.Zero;
                for (int index = 0; index < count; index++)
                {
                    var candidate = depth == 0 ? Native.FPDFPage_GetObject(parent, index)
                        : Native.FPDFFormObj_GetObject(parent, (uint)index);
                    if (candidate == IntPtr.Zero) continue;
                    int active;
                    if (Native.FPDFPageObj_GetIsActive(candidate, &active) == 0) return null;
                    if (index == objectPath[depth])
                    {
                        if (active == 0) return null;
                        selected = candidate;
                    }
                    else if (active != 0)
                    {
                        if (Native.FPDFPageObj_SetIsActive(candidate, 0) == 0) return null;
                        hidden.Add(candidate);
                    }
                }
                if (selected == IntPtr.Zero) return null;
                if (depth < objectPath.Length - 1 && Native.FPDFPageObj_GetType(selected) != Native.FPDF_PAGEOBJ_FORM) return null;
                parent = selected;
            }
            if (Native.FPDFPageObj_GetType(parent) != Native.FPDF_PAGEOBJ_IMAGE) return null;

            bitmap = Native.FPDFBitmap_CreateEx(width, height, Native.FPDFBitmap_BGRA, null, 0);
            if (bitmap == IntPtr.Zero) return null;
            Native.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0);
            var clipping = new FS_RECTF { Right = width, Bottom = height };
            Native.FPDF_RenderPageBitmapWithMatrix(bitmap, page, &matrix, &clipping, 0);
            int stride = Native.FPDFBitmap_GetStride(bitmap);
            void* buffer = Native.FPDFBitmap_GetBuffer(bitmap);
            long bytes = (long)stride * height;
            if (stride <= 0 || buffer == null || bytes > int.MaxValue) return null;
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, (IntPtr)buffer, (int)bytes, stride);
            source.Freeze();
            return source;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) Native.FPDFBitmap_Destroy(bitmap);
            foreach (var candidate in hidden) Native.FPDFPageObj_SetIsActive(candidate, 1);
        }
    }

    private (PdfDestination?, string?) ReadAction(IntPtr action)
    {
        if (action == IntPtr.Zero) return (null, null);
        switch (Native.FPDFAction_GetType(action))
        {
            case Native.PDFACTION_GOTO:
                var dest = Native.FPDFAction_GetDest(_doc, action);
                return (dest == IntPtr.Zero ? null : ReadDest(dest), null);
            case Native.PDFACTION_URI:
                uint length = Native.FPDFAction_GetURIPath(_doc, action, null, 0);
                if (length <= 1) return (null, null);
                var buffer = new byte[length];
                fixed (byte* p = buffer) Native.FPDFAction_GetURIPath(_doc, action, p, length);
                return (null, Encoding.UTF8.GetString(buffer, 0, (int)length - 1));
            default:
                return (null, null);
        }
    }

    private PdfDestination? ReadDest(IntPtr dest)
    {
        int page = Native.FPDFDest_GetDestPageIndex(_doc, dest);
        if (page < 0 || page >= PageCount) return null;
        int hasX, hasY, hasZoom;
        float x, y, zoom;
        if (Native.FPDFDest_GetLocationInPage(dest, &hasX, &hasY, &hasZoom, &x, &y, &zoom) != 0)
            return new PdfDestination(page, hasX != 0 ? x : null, hasY != 0 ? y : null);
        return new PdfDestination(page, null, null);
    }

    private List<OutlineNode> ReadOutline(IntPtr parent, int depth, HashSet<IntPtr> seen, ref int total)
    {
        var nodes = new List<OutlineNode>();
        if (depth > 32) return nodes;

        var bookmark = Native.FPDFBookmark_GetFirstChild(_doc, parent);
        while (bookmark != IntPtr.Zero && total < 20000 && seen.Add(bookmark))
        {
            total++;
            var dest = Native.FPDFBookmark_GetDest(_doc, bookmark);
            var destination = dest != IntPtr.Zero
                ? ReadDest(dest)
                : ReadAction(Native.FPDFBookmark_GetAction(bookmark)).Item1;
            nodes.Add(new OutlineNode
            {
                Title = ReadBookmarkTitle(bookmark),
                Destination = destination,
                Children = ReadOutline(bookmark, depth + 1, seen, ref total),
            });
            bookmark = Native.FPDFBookmark_GetNextSibling(_doc, bookmark);
        }
        return nodes;
    }

    private static string ReadBookmarkTitle(IntPtr bookmark)
    {
        uint length = Native.FPDFBookmark_GetTitle(bookmark, null, 0);
        if (length <= 2) return string.Empty;
        var buffer = new byte[length];
        fixed (byte* p = buffer) Native.FPDFBookmark_GetTitle(bookmark, p, length);
        var title = Encoding.Unicode.GetString(buffer, 0, (int)length - 2);
        // Some generators put U+2028 / control chars in titles; WPF would render them as line breaks.
        var chars = title.Select(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c);
        return string.Join(' ', new string(chars.ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
