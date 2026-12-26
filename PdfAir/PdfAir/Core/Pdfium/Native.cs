using System.Runtime.InteropServices;

namespace PdfAir.Core.Pdfium;

[StructLayout(LayoutKind.Sequential)]
internal struct FPDF_FILEACCESS
{
    public uint FileLen;
    public IntPtr GetBlock;
    public IntPtr Param;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FS_SIZEF
{
    public float Width;
    public float Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FS_RECTF
{
    public float Left;
    public float Top;
    public float Right;
    public float Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FS_MATRIX
{
    public float A;
    public float B;
    public float C;
    public float D;
    public float E;
    public float F;
}

[StructLayout(LayoutKind.Sequential)]
internal struct IFSDK_PAUSE
{
    public int Version;
    public IntPtr NeedToPauseNow;
    public IntPtr User;
}

internal static unsafe class Native
{
    private const string Lib = "pdfium";

    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_PRINTING = 0x800;
    public const int FPDFBitmap_BGRx = 3;
    public const int FPDFBitmap_BGRA = 4;
    public const int FPDF_PAGEOBJ_IMAGE = 3;
    public const int FPDF_PAGEOBJ_FORM = 5;
    public const int FPDF_RENDER_READY = 0;
    public const int FPDF_RENDER_TOBECONTINUED = 1;
    public const int FPDF_RENDER_DONE = 2;
    public const int FPDF_RENDER_FAILED = 3;
    public const uint FPDF_ERR_FILE = 2;
    public const uint FPDF_ERR_FORMAT = 3;
    public const uint FPDF_ERR_PASSWORD = 4;
    public const uint FPDF_ERR_SECURITY = 5;
    public const uint FPDF_MATCHCASE = 0x1;
    public const uint FPDF_MATCHWHOLEWORD = 0x2;
    public const uint PDFACTION_GOTO = 1;
    public const uint PDFACTION_URI = 3;

    [DllImport(Lib)] public static extern void FPDF_InitLibrary();
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadCustomDocument(FPDF_FILEACCESS* access, byte* password);
    [DllImport(Lib)] public static extern uint FPDF_GetLastError();
    [DllImport(Lib)] public static extern void FPDF_CloseDocument(IntPtr document);
    [DllImport(Lib)] public static extern int FPDF_GetPageCount(IntPtr document);
    [DllImport(Lib)] public static extern uint FPDF_GetMetaText(IntPtr document, byte* tag, void* buffer, uint length);
    [DllImport(Lib)] public static extern int FPDF_GetFileVersion(IntPtr document, int* version);
    [DllImport(Lib)] public static extern int FPDF_GetPageSizeByIndexF(IntPtr document, int index, FS_SIZEF* size);
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadPage(IntPtr document, int index);
    [DllImport(Lib)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Lib)] public static extern int FPDF_GetPageBoundingBox(IntPtr page, FS_RECTF* bounds);
    [DllImport(Lib)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmapWithMatrix(IntPtr bitmap, IntPtr page, FS_MATRIX* matrix, FS_RECTF* clipping, int flags);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern int FPDF_RenderPageBitmap_Start(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags, IFSDK_PAUSE* pause);
    [DllImport(Lib)] public static extern int FPDF_RenderPage_Continue(IntPtr page, IFSDK_PAUSE* pause);
    [DllImport(Lib)] public static extern void FPDF_RenderPage_Close(IntPtr page);
    [DllImport(Lib)] public static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, int* deviceX, int* deviceY);

    [DllImport(Lib)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);
    [DllImport(Lib)] public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Lib)] public static extern int FPDFBitmap_GetStride(IntPtr bitmap);
    [DllImport(Lib)] public static extern void* FPDFBitmap_GetBuffer(IntPtr bitmap);
    [DllImport(Lib)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);

    [DllImport(Lib)] public static extern int FPDFPage_CountObjects(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetType(IntPtr pageObject);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetIsActive(IntPtr pageObject, int* active);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetIsActive(IntPtr pageObject, int active);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetBounds(IntPtr pageObject, float* left, float* bottom, float* right, float* top);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetMatrix(IntPtr pageObject, FS_MATRIX* matrix);
    [DllImport(Lib)] public static extern int FPDFFormObj_CountObjects(IntPtr formObject);
    [DllImport(Lib)] public static extern IntPtr FPDFFormObj_GetObject(IntPtr formObject, uint index);
    [DllImport(Lib)] public static extern int FPDFImageObj_GetImagePixelSize(IntPtr imageObject, uint* width, uint* height);

    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFText_ClosePage(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_CountChars(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_GetLooseCharBox(IntPtr textPage, int index, FS_RECTF* rect);
    [DllImport(Lib)] public static extern int FPDFText_GetText(IntPtr textPage, int startIndex, int count, ushort* result);
    [DllImport(Lib)] public static extern int FPDFText_CountRects(IntPtr textPage, int startIndex, int count);
    [DllImport(Lib)] public static extern int FPDFText_GetRect(IntPtr textPage, int rectIndex, double* left, double* top, double* right, double* bottom);
    [DllImport(Lib)] public static extern IntPtr FPDFText_FindStart(IntPtr textPage, char* findWhat, uint flags, int startIndex);
    [DllImport(Lib)] public static extern int FPDFText_FindNext(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchResultIndex(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchCount(IntPtr handle);
    [DllImport(Lib)] public static extern void FPDFText_FindClose(IntPtr handle);

    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);
    [DllImport(Lib)] public static extern uint FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, uint length);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    [DllImport(Lib)] public static extern uint FPDFAction_GetType(IntPtr action);
    [DllImport(Lib)] public static extern IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);
    [DllImport(Lib)] public static extern uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, void* buffer, uint length);
    [DllImport(Lib)] public static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);
    [DllImport(Lib)] public static extern int FPDFDest_GetLocationInPage(IntPtr dest, int* hasX, int* hasY, int* hasZoom, float* x, float* y, float* zoom);

    [DllImport(Lib)] public static extern int FPDFLink_Enumerate(IntPtr page, int* startPos, IntPtr* link);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr link);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetAction(IntPtr link);
    [DllImport(Lib)] public static extern int FPDFLink_GetAnnotRect(IntPtr link, FS_RECTF* rect);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_LoadWebLinks(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFLink_CountWebLinks(IntPtr linkPage);
    [DllImport(Lib)] public static extern int FPDFLink_GetURL(IntPtr linkPage, int linkIndex, ushort* buffer, int length);
    [DllImport(Lib)] public static extern int FPDFLink_CountRects(IntPtr linkPage, int linkIndex);
    [DllImport(Lib)] public static extern int FPDFLink_GetRect(IntPtr linkPage, int linkIndex, int rectIndex, double* left, double* top, double* right, double* bottom);
    [DllImport(Lib)] public static extern void FPDFLink_CloseWebLinks(IntPtr linkPage);
}
