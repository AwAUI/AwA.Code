using System.Buffers;

namespace AwA.Code.Core.Markdown;

/// <summary>
/// Rendered vertical geometry of a top-level Markdown preview block mapped to its 1-based source line span.
/// </summary>
public readonly record struct MarkdownScrollAnchor(
    int StartLine,
    int EndLine,
    double TopPx,
    double BottomPx);

/// <summary>
/// Piecewise-linear bidirectional scroll-position mapper between a Markdown source editor
/// (1-based fractional top visible line) and its rendered preview viewport (vertical scroll offset in px).
/// </summary>
public static class MarkdownScrollSyncMapper
{
    private readonly record struct ControlPoint(double Line, double Y);

    /// <summary>
    /// Maps a 1-based fractional top visible source line to the corresponding preview vertical scroll offset.
    /// </summary>
    public static double MapSourceLineToPreviewScrollTop(
        double sourceTopLine,
        int totalSourceLines,
        ReadOnlySpan<MarkdownScrollAnchor> anchors,
        double contentHeightPx,
        double viewportHeightPx)
    {
        double maxScrollY = ComputeMaxScrollY(contentHeightPx, viewportHeightPx);
        if (maxScrollY <= 0.0 || !double.IsFinite(sourceTopLine))
            return 0.0;

        int safeTotalLines = Math.Max(1, totalSourceLines);
        if (sourceTopLine <= 1.0)
            return 0.0;
        if (safeTotalLines > 1 && sourceTopLine >= safeTotalLines)
            return maxScrollY;

        int maxPoints = anchors.Length * 2 + 2;
        ControlPoint[]? rented = maxPoints > 64 ? ArrayPool<ControlPoint>.Shared.Rent(maxPoints) : null;
        Span<ControlPoint> points = rented is not null ? rented.AsSpan(0, maxPoints) : stackalloc ControlPoint[64];
        try
        {
            int count = BuildControlPoints(safeTotalLines, anchors, contentHeightPx, maxScrollY, points);
            if (count < 2)
                return ProportionalLineToY(sourceTopLine, safeTotalLines, maxScrollY);

            double clampedLine = Math.Clamp(sourceTopLine, points[0].Line, points[count - 1].Line);
            for (int i = 0; i < count - 1; i++)
            {
                var p0 = points[i];
                var p1 = points[i + 1];
                if (clampedLine <= p1.Line)
                {
                    double lineSpan = p1.Line - p0.Line;
                    double t = lineSpan > 0.0 ? (clampedLine - p0.Line) / lineSpan : 0.0;
                    return Math.Clamp(p0.Y + t * (p1.Y - p0.Y), 0.0, maxScrollY);
                }
            }

            return maxScrollY;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<ControlPoint>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Maps a preview vertical scroll offset in logical pixels to the corresponding 1-based fractional source line.
    /// </summary>
    public static double MapPreviewScrollTopToSourceLine(
        double previewScrollTopPx,
        int totalSourceLines,
        ReadOnlySpan<MarkdownScrollAnchor> anchors,
        double contentHeightPx,
        double viewportHeightPx)
    {
        int safeTotalLines = Math.Max(1, totalSourceLines);
        double maxScrollY = ComputeMaxScrollY(contentHeightPx, viewportHeightPx);
        if (!double.IsFinite(previewScrollTopPx) || previewScrollTopPx <= 0.5 || maxScrollY <= 0.0 || safeTotalLines <= 1)
            return 1.0;

        if (previewScrollTopPx >= maxScrollY - 0.5)
            return safeTotalLines;

        int maxPoints = anchors.Length * 2 + 2;
        ControlPoint[]? rented = maxPoints > 64 ? ArrayPool<ControlPoint>.Shared.Rent(maxPoints) : null;
        Span<ControlPoint> points = rented is not null ? rented.AsSpan(0, maxPoints) : stackalloc ControlPoint[64];
        try
        {
            int count = BuildControlPoints(safeTotalLines, anchors, contentHeightPx, maxScrollY, points);
            if (count < 2)
                return ProportionalYToLine(previewScrollTopPx, safeTotalLines, maxScrollY);

            double clampedY = Math.Clamp(previewScrollTopPx, points[0].Y, points[count - 1].Y);
            for (int i = 0; i < count - 1; i++)
            {
                var p0 = points[i];
                var p1 = points[i + 1];
                if (clampedY <= p1.Y)
                {
                    double ySpan = p1.Y - p0.Y;
                    double t = ySpan > 0.0 ? (clampedY - p0.Y) / ySpan : 0.0;
                    return Math.Clamp(p0.Line + t * (p1.Line - p0.Line), 1.0, safeTotalLines);
                }
            }

            return safeTotalLines;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<ControlPoint>.Shared.Return(rented);
        }
    }

    private static int BuildControlPoints(
        int safeTotalLines,
        ReadOnlySpan<MarkdownScrollAnchor> anchors,
        double contentHeightPx,
        double maxScrollY,
        Span<ControlPoint> dest)
    {
        if (anchors.Length == 0 || !double.IsFinite(contentHeightPx) || contentHeightPx <= 0.0)
            return 0;

        int count = 0;
        dest[count++] = new ControlPoint(1.0, 0.0);

        for (int i = 0; i < anchors.Length && count + 2 <= dest.Length; i++)
        {
            var a = anchors[i];
            if (a.StartLine < 1 || !double.IsFinite(a.TopPx) || !double.IsFinite(a.BottomPx))
                continue;

            double startLine = Math.Clamp(a.StartLine, 1, safeTotalLines);
            double endLine = Math.Clamp(Math.Max(a.StartLine, a.EndLine), 1, safeTotalLines);
            double topY = Math.Clamp(a.TopPx, 0.0, maxScrollY);
            double bottomY = Math.Clamp(Math.Max(a.TopPx, a.BottomPx), topY, maxScrollY);

            var prev = dest[count - 1];
            if (startLine > prev.Line && topY >= prev.Y)
            {
                dest[count++] = new ControlPoint(startLine, topY);
                prev = dest[count - 1];
            }

            double nextLine = Math.Min(safeTotalLines + 1.0, endLine + 1.0);
            if (nextLine > prev.Line && bottomY > prev.Y && count < dest.Length - 1)
            {
                dest[count++] = new ControlPoint(nextLine, bottomY);
            }
        }

        double tailLine = Math.Max(safeTotalLines, dest[count - 1].Line);
        if (dest[count - 1].Y < maxScrollY || tailLine > dest[count - 1].Line)
        {
            if (tailLine <= dest[count - 1].Line)
                tailLine = dest[count - 1].Line + 1.0;

            dest[count++] = new ControlPoint(tailLine, maxScrollY);
        }

        return count;
    }

    private static double ComputeMaxScrollY(double contentHeightPx, double viewportHeightPx)
    {
        if (!double.IsFinite(contentHeightPx) || !double.IsFinite(viewportHeightPx))
            return 0.0;
        return Math.Max(0.0, contentHeightPx - Math.Max(0.0, viewportHeightPx));
    }

    private static double ProportionalLineToY(double sourceTopLine, int totalSourceLines, double maxScrollY)
    {
        if (totalSourceLines <= 1)
            return 0.0;
        double ratio = Math.Clamp((sourceTopLine - 1.0) / (totalSourceLines - 1.0), 0.0, 1.0);
        return ratio * maxScrollY;
    }

    private static double ProportionalYToLine(double previewScrollTopPx, int totalSourceLines, double maxScrollY)
    {
        if (totalSourceLines <= 1 || maxScrollY <= 0.0)
            return 1.0;
        double ratio = Math.Clamp(previewScrollTopPx / maxScrollY, 0.0, 1.0);
        return 1.0 + ratio * (totalSourceLines - 1.0);
    }
}
