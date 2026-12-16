using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using PdfReader.Core.Pdfium;

namespace PdfReader.Core;

/// <summary>Rasterizes each page at print resolution and fits it into the printable area.</summary>
public sealed class PdfPrintPaginator(PdfDocument document, IReadOnlyList<int> pages, Size pageSize, Rect printableArea)
    : DocumentPaginator
{
    private const double PrintDpi = 300;
    private const int MaxPixels = 4200;

    public override bool IsPageCountValid => true;
    public override int PageCount => pages.Count;
    public override Size PageSize { get; set; } = pageSize;
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        int index = pages[pageNumber];
        var points = document.PageSizes[index];
        double w = points.Width * 96 / 72, h = points.Height * 96 / 72;

        var area = printableArea.IsEmpty ? new Rect(PageSize) : printableArea;
        bool rotate = w > h != area.Width > area.Height && Math.Abs(w - h) > 1;
        if (rotate) (w, h) = (h, w);

        double scale = Math.Min(area.Width / w, area.Height / h);
        double outW = w * scale, outH = h * scale;
        double pixelScale = Math.Min(PrintDpi / 96, MaxPixels / Math.Max(outW, outH));
        int pxW = Math.Max(1, (int)(outW * pixelScale)), pxH = Math.Max(1, (int)(outH * pixelScale));

        // The worker never waits on the UI thread, so blocking here cannot deadlock.
        var bitmap = document.RenderAsync(index, pxW, pxH, rotate ? 1 : 0, null, true, WorkPriority.High)
            .GetAwaiter().GetResult();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(bitmap, new Rect(area.X + (area.Width - outW) / 2, area.Y + (area.Height - outH) / 2, outW, outH));
        }
        var bounds = new Rect(PageSize);
        return new DocumentPage(visual, PageSize, bounds, bounds);
    }
}
