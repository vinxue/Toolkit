using System.Windows;

namespace PdfReader.Core;

/// <summary>
/// Compact managed snapshot of a page's characters and normalized [0..1] loose bounding boxes.
/// Allows hover cursor checks, hit-testing, word expansion, and drag-selection geometry to run
/// synchronously on the UI thread without waiting on the single-threaded PDFium worker.
/// </summary>
public sealed class PageTextLayout
{
    public readonly record struct NormBox(float Left, float Top, float Right, float Bottom)
    {
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    private readonly float _widthPts;
    private readonly float _heightPts;
    private readonly NormBox[] _boxes;
    private readonly char[] _chars;

    internal PageTextLayout(int pageIndex, Size pageSizePts, NormBox[] boxes, char[] chars)
    {
        PageIndex = pageIndex;
        _widthPts = (float)Math.Max(1.0, pageSizePts.Width);
        _heightPts = (float)Math.Max(1.0, pageSizePts.Height);
        _boxes = boxes;
        _chars = chars;
    }

    public int PageIndex { get; }
    public int CharCount => _boxes.Length;

    public int HitTestChar(Point norm, bool nearest)
    {
        int count = _boxes.Length;
        if (count == 0) return -1;

        double x = norm.X, y = norm.Y;
        double tol = nearest ? 6.0 : 3.0;

        int bestExact = -1;
        double bestExactCenterDist = double.MaxValue;
        int bestTol = -1;
        double bestTolDist = double.MaxValue;

        for (int i = 0; i < count; i++)
        {
            var b = _boxes[i];
            if (b.IsEmpty) continue;

            double dx = (x < b.Left ? b.Left - x : x > b.Right ? x - b.Right : 0.0) * _widthPts;
            if (dx > tol) continue;
            double dy = (y < b.Top ? b.Top - y : y > b.Bottom ? y - b.Bottom : 0.0) * _heightPts;
            if (dy > tol) continue;

            if (dx == 0.0 && dy == 0.0)
            {
                double cx = (b.Left + b.Right) * 0.5;
                double cy = (b.Top + b.Bottom) * 0.5;
                double cdx = (x - cx) * _widthPts;
                double cdy = (y - cy) * _heightPts;
                double distSq = cdx * cdx + cdy * cdy;
                if (distSq < bestExactCenterDist)
                {
                    bestExactCenterDist = distSq;
                    bestExact = i;
                }
            }
            else if (bestExact < 0)
            {
                double dist = dx * dx + dy * dy;
                if (dist < bestTolDist)
                {
                    bestTolDist = dist;
                    bestTol = i;
                }
            }
        }

        if (bestExact >= 0) return bestExact;
        if (bestTol >= 0 || !nearest) return bestTol;

        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var b = _boxes[i];
            if (b.IsEmpty) continue;
            double dx = (x < b.Left ? b.Left - x : x > b.Right ? x - b.Right : 0.0) * _widthPts;
            double dy = (y < b.Top ? b.Top - y : y > b.Bottom ? y - b.Bottom : 0.0) * _heightPts;
            double boxHeight = (b.Bottom - b.Top) * _heightPts;
            double lineBand = Math.Max(4.0, boxHeight * 0.45);
            double effDy = dy <= lineBand ? 0.0 : dy - lineBand;
            double score = effDy * 8.0 + dx + dy * 0.1;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    public (int Start, int End) GetWordRange(int index)
    {
        int count = _chars.Length;
        if ((uint)index >= (uint)count) return (-1, -1);

        bool IsWordChar(int i)
        {
            char c = _chars[i];
            return char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c);
        }

        if (!IsWordChar(index)) return (index, index);
        int start = index, end = index;
        while (start > 0 && IsWordChar(start - 1)) start--;
        while (end < count - 1 && IsWordChar(end + 1)) end++;
        return (start, end);
    }

    /// <summary>
    /// Computes line-coalesced normalized selection rectangles for [startIndex..endIndex].
    /// Merging adjacent glyphs on the same line avoids alpha-overlap seams and reduces draw calls.
    /// </summary>
    public Rect[] GetSelectionRects(int startIndex, int endIndex)
    {
        int count = _boxes.Length;
        if (count == 0) return [];
        int start = Math.Clamp(startIndex, 0, count);
        int end = Math.Min(endIndex, count - 1);
        if (end < start) return [];

        var result = new List<Rect>(32);
        bool hasCur = false;
        NormBox cur = default;
        bool sawBreak = false;

        for (int i = start; i <= end; i++)
        {
            char ch = _chars[i];
            if (ch is '\r' or '\n')
            {
                sawBreak = true;
                continue;
            }

            var b = _boxes[i];
            if (b.IsEmpty) continue;

            if (!hasCur)
            {
                cur = b;
                hasCur = true;
                sawBreak = false;
                continue;
            }

            float curH = cur.Bottom - cur.Top;
            float bH = b.Bottom - b.Top;
            float minH = Math.Min(curH, bH);
            float overlapY = Math.Min(cur.Bottom, b.Bottom) - Math.Max(cur.Top, b.Top);
            float gapX = b.Left > cur.Right ? b.Left - cur.Right : cur.Left > b.Right ? cur.Left - b.Right : 0f;
            double maxGapPts = Math.Max(8.0, Math.Max(curH, bH) * _heightPts * 2.0);

            if (!sawBreak && overlapY > minH * 0.35f && gapX * _widthPts <= maxGapPts)
            {
                cur = new NormBox(
                    Math.Min(cur.Left, b.Left),
                    Math.Min(cur.Top, b.Top),
                    Math.Max(cur.Right, b.Right),
                    Math.Max(cur.Bottom, b.Bottom));
            }
            else
            {
                result.Add(new Rect(cur.Left, cur.Top, cur.Right - cur.Left, cur.Bottom - cur.Top));
                cur = b;
            }
            sawBreak = false;
        }

        if (hasCur)
            result.Add(new Rect(cur.Left, cur.Top, cur.Right - cur.Left, cur.Bottom - cur.Top));

        return [.. result];
    }
}
