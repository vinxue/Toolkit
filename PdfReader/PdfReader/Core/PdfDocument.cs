using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfReader.Core.Pdfium;

namespace PdfReader.Core;

public sealed class PdfPasswordException(bool wasIncorrect)
    : Exception("A password is required to open this document.")
{
    public bool WasIncorrect { get; } = wasIncorrect;
}

public sealed class PdfOpenException(string message) : Exception(message);

/// <summary>A link/bookmark target. Coordinates are PDF page space and resolved lazily.</summary>
public readonly record struct PdfDestination(int PageIndex, double? PageX, double? PageY);

/// <summary>Rects are normalized (0..1) to the page as displayed with its own /Rotate applied.</summary>
public sealed record PdfLink(Rect[] Rects, PdfDestination? Destination, string? Uri);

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
