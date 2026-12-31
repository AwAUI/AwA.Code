using System.Globalization;
using AwA.Code.Core.Git;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Computed visual geometry for a single diff hunk on <see cref="DiffOverviewRuler"/>.
/// Coordinates are in ruler-local CSS pixels within <c>[0, RulerHeight]</c>.
/// </summary>
internal readonly record struct DiffOverviewMarker(
    int HunkIndex,
    int OriginalStartLine,
    int OriginalLineCount,
    int ModifiedStartLine,
    int ModifiedLineCount,
    int TargetOriginalLine,
    int TargetModifiedLine,
    int VisualStartRow,
    int VisualRowCount,
    bool HasDeletion,
    float DeletionTop,
    float DeletionHeight,
    bool HasAddition,
    float AdditionTop,
    float AdditionHeight,
    float CombinedTop,
    float CombinedBottom)
{
    public bool IsPureDeletion => OriginalLineCount > 0 && ModifiedLineCount == 0;
    public float CombinedCenterY => (CombinedTop + CombinedBottom) * 0.5f;
}

/// <summary>
/// Complete scroll-space layout snapshot for <see cref="DiffOverviewRuler"/>.
/// Matches VS Code / Monaco's <c>DecorationsOverviewRuler</c> and <c>CodeEditor</c>'s
/// <c>ViewLayout.GetScrollHeight()</c> so markers align with the editor scrollbar track
/// for both short files (that fit inside the viewport) and tall scrollable files.
/// </summary>
internal sealed class DiffOverviewLayout
{
    public required float RulerHeight { get; init; }
    public required int OriginalLineCount { get; init; }
    public required int ModifiedLineCount { get; init; }
    public required int TotalVisualRows { get; init; }
    public required double LineHeightPx { get; init; }
    public required double TopPaddingPx { get; init; }
    public required double BottomPaddingPx { get; init; }
    public required double TotalScrollHeight { get; init; }
    public required double Scale { get; init; }
    public required bool RenderSideBySide { get; init; }
    public required IReadOnlyList<DiffOverviewMarker> Markers { get; init; }
}

/// <summary>
/// Resolved navigation target for a pointer click on <see cref="DiffOverviewRuler"/>.
/// </summary>
internal readonly record struct DiffOverviewClickTarget(
    int HunkIndex,
    int NearestHunkIndex,
    bool HitMarkerDirectly,
    int TargetVisualRow,
    int TargetOriginalLine,
    int TargetModifiedLine,
    double TargetScrollTop,
    bool IsPureDeletion);

/// <summary>
/// VS Code-style diff overview ruler docked on the right edge of diff editors (#61, #72).
/// Renders theme-aware colored change preview blocks (red for deletions in left lane,
/// green for additions/modifications in right lane) aligned to the diff editor's
/// scroll-space geometry (including short-file viewport height, <c>scrollBeyondLastLine</c>,
/// side-by-side alignment zones, and inline deleted-line zones), alongside a proportional
/// active viewport indicator, and jumps accurately to the clicked marker or line on click.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal sealed partial class DiffOverviewRuler : Component
{
    public const int DefaultWidthPx = 14;
    public const int MinWidthPx = 10;
    public const int MaxWidthPx = 36;

    /// <summary>
    /// Matches <c>AwA.Arc.CodeEditor</c> default <c>FontSize=13.5</c> with <c>lineHeightRatio=1.35</c>
    /// (<c>Math.Ceiling(13.5 * 1.35) == 19.0</c>) and <c>ViewLayoutOptions.LineHeight == 19.0</c>.
    /// </summary>
    public const double DefaultLineHeightPx = 19.0;

    /// <summary>Matches <c>CodeEditorSurface.UpdateConfiguration</c> <c>PaddingOptions(4, 12)</c>.</summary>
    public const double DefaultTopPaddingPx = 4.0;
    public const double DefaultBottomPaddingPx = 12.0;

    /// <summary>Minimum rendered marker height in CSS pixels (clamped within <c>[0, rulerHeight]</c>).</summary>
    public const float MinMarkerHeightPx = 3f;

    /// <summary>Vertical pointer hit-test tolerance in CSS pixels around rendered markers.</summary>
    public const float MarkerHitTolerancePx = 4f;

    /// <summary>Matches <c>DiffEditor</c> unchanged-region collapse thresholds.</summary>
    private const int UnchangedContextLines = 3;
    private const int MinUnchangedHiddenLines = 3;

    private readonly Ref<Element> surfaceRef = new();
    private string? cachedOriginal;
    private string? cachedModified;
    private int cachedOrigLineCount = 1;
    private int cachedModLineCount = 1;
    private IReadOnlyList<GitDiffHunk> cachedHunks = [];
    private DiffOverviewLayout? lastRenderedLayout;
    private double? manualViewportCenterRow;
    private int lastAdoptedActiveHunkIndex = -1;

    public string OriginalText { get; set; } = string.Empty;
    public string ModifiedText { get; set; } = string.Empty;
    public IReadOnlyList<GitDiffHunk>? PrecomputedHunks { get; set; }
    public int ActiveHunkIndex { get; set; } = -1;
    public int WidthPx { get; set; } = DefaultWidthPx;
    public bool IsLightTheme { get; set; }
    public bool RenderSideBySide { get; set; } = true;
    public bool HideUnchangedRegions { get; set; }
    public double LineHeightPx { get; set; } = DefaultLineHeightPx;
    public bool ScrollBeyondLastLine { get; set; } = true;
    public Action<int>? OnSelectHunk { get; set; }
    public Action<DiffOverviewClickTarget, Element?>? OnNavigate { get; set; }

    protected override bool CanAdoptProps(Component other) => other is DiffOverviewRuler;

    protected override void AdoptProps(Component other)
    {
        var next = (DiffOverviewRuler)other;
        bool textChanged = !ReferenceEquals(OriginalText, next.OriginalText) ||
                           !ReferenceEquals(ModifiedText, next.ModifiedText) ||
                           RenderSideBySide != next.RenderSideBySide ||
                           HideUnchangedRegions != next.HideUnchangedRegions;
        bool activeHunkChanged = next.ActiveHunkIndex != lastAdoptedActiveHunkIndex;

        OriginalText = next.OriginalText;
        ModifiedText = next.ModifiedText;
        PrecomputedHunks = next.PrecomputedHunks;
        ActiveHunkIndex = next.ActiveHunkIndex;
        WidthPx = next.WidthPx;
        IsLightTheme = next.IsLightTheme;
        RenderSideBySide = next.RenderSideBySide;
        HideUnchangedRegions = next.HideUnchangedRegions;
        LineHeightPx = next.LineHeightPx;
        ScrollBeyondLastLine = next.ScrollBeyondLastLine;
        OnSelectHunk = next.OnSelectHunk;
        OnNavigate = next.OnNavigate;

        if (textChanged || activeHunkChanged)
        {
            manualViewportCenterRow = null;
            lastAdoptedActiveHunkIndex = next.ActiveHunkIndex;
        }

        lastRenderedLayout = null;
        (surfaceRef.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }

    protected override Node Build()
    {
        EnsureHunksComputed();
        int width = Math.Clamp(WidthPx, MinWidthPx, MaxWidthPx);
        int markerCount = cachedHunks.Count;

        var surface = new DrawingSurface
        {
            Key = "diff-overview-surface",
            Ref = surfaceRef,
            Class = "wb-diff-overview-ruler",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"width:{width}px;height:100%;flex-shrink:0;cursor:pointer;"),
            ClipToBounds = true,
            Draw = RenderOverview,
            OnPointerDown = HandlePointerDown,
        };
        surface.Attributes["data-slot"] = "diff-overview-ruler";
        surface.Attributes["data-width"] = width.ToString(CultureInfo.InvariantCulture);
        surface.Attributes["data-marker-count"] = markerCount.ToString(CultureInfo.InvariantCulture);
        surface.Attributes["data-active-hunk"] = ActiveHunkIndex.ToString(CultureInfo.InvariantCulture);
        surface.Attributes["data-side-by-side"] = RenderSideBySide ? "true" : "false";
        surface.Attributes["aria-label"] = "Diff overview ruler";
        return surface;
    }

    private void EnsureHunksComputed()
    {
        var orig = OriginalText ?? string.Empty;
        var mod = ModifiedText ?? string.Empty;

        if (PrecomputedHunks is { } supplied)
        {
            if (!ReferenceEquals(cachedOriginal, orig))
            {
                cachedOriginal = orig;
                cachedOrigLineCount = CountLines(orig);
            }
            if (!ReferenceEquals(cachedModified, mod))
            {
                cachedModified = mod;
                cachedModLineCount = CountLines(mod);
            }
            cachedHunks = supplied;
            return;
        }

        if (ReferenceEquals(cachedOriginal, orig) && ReferenceEquals(cachedModified, mod))
            return;

        cachedOriginal = orig;
        cachedModified = mod;
        cachedOrigLineCount = CountLines(orig);
        cachedModLineCount = CountLines(mod);
        cachedHunks = string.Equals(orig, mod, StringComparison.Ordinal)
            ? []
            : GitHunkPatchBuilder.ComputeHunks(orig, mod);
    }

    private DiffOverviewLayout BuildCurrentLayout(float rulerHeight)
    {
        EnsureHunksComputed();
        return ComputeLayout(
            cachedOrigLineCount,
            cachedModLineCount,
            cachedHunks,
            rulerHeight,
            renderSideBySide: RenderSideBySide,
            lineHeightPx: LineHeightPx > 0 ? LineHeightPx : DefaultLineHeightPx,
            scrollBeyondLastLine: ScrollBeyondLastLine,
            topPaddingPx: DefaultTopPaddingPx,
            bottomPaddingPx: DefaultBottomPaddingPx,
            hideUnchangedRegions: HideUnchangedRegions);
    }

    /// <summary>
    /// Computes exact VS Code-style scroll-space marker coordinates for a diff document.
    /// </summary>
    internal static DiffOverviewLayout ComputeLayout(
        string originalText,
        string modifiedText,
        IReadOnlyList<GitDiffHunk>? hunks,
        float rulerHeight,
        bool renderSideBySide = true,
        double lineHeightPx = DefaultLineHeightPx,
        bool scrollBeyondLastLine = true,
        double topPaddingPx = DefaultTopPaddingPx,
        double bottomPaddingPx = DefaultBottomPaddingPx,
        bool hideUnchangedRegions = false)
    {
        var orig = originalText ?? string.Empty;
        var mod = modifiedText ?? string.Empty;
        int origLines = CountLines(orig);
        int modLines = CountLines(mod);
        var effectiveHunks = hunks ?? (string.Equals(orig, mod, StringComparison.Ordinal)
            ? []
            : GitHunkPatchBuilder.ComputeHunks(orig, mod));

        return ComputeLayout(
            origLines,
            modLines,
            effectiveHunks,
            rulerHeight,
            renderSideBySide,
            lineHeightPx,
            scrollBeyondLastLine,
            topPaddingPx,
            bottomPaddingPx,
            hideUnchangedRegions);
    }

    internal static DiffOverviewLayout ComputeLayout(
        int originalLineCount,
        int modifiedLineCount,
        IReadOnlyList<GitDiffHunk> hunks,
        float rulerHeight,
        bool renderSideBySide = true,
        double lineHeightPx = DefaultLineHeightPx,
        bool scrollBeyondLastLine = true,
        double topPaddingPx = DefaultTopPaddingPx,
        double bottomPaddingPx = DefaultBottomPaddingPx,
        bool hideUnchangedRegions = false)
    {
        int origLines = Math.Max(1, originalLineCount);
        int modLines = Math.Max(1, modifiedLineCount);
        double effectiveLineHeight = lineHeightPx > 0.0 && double.IsFinite(lineHeightPx)
            ? lineHeightPx
            : DefaultLineHeightPx;
        double effectiveTopPad = Math.Max(0.0, topPaddingPx);
        double effectiveBottomPad = Math.Max(0.0, bottomPaddingPx);
        float effectiveRulerHeight = float.IsFinite(rulerHeight) && rulerHeight > 0f ? rulerHeight : 0f;

        if (hunks.Count == 0)
        {
            int emptyRows = renderSideBySide ? Math.Max(origLines, modLines) : modLines;
            double emptyScrollHeight = ComputeTotalScrollHeight(
                emptyRows, effectiveLineHeight, effectiveRulerHeight,
                scrollBeyondLastLine, effectiveTopPad, effectiveBottomPad);
            double emptyScale = effectiveRulerHeight > 0f && emptyScrollHeight > 0.0
                ? effectiveRulerHeight / emptyScrollHeight
                : 0.0;
            return new DiffOverviewLayout
            {
                RulerHeight = effectiveRulerHeight,
                OriginalLineCount = origLines,
                ModifiedLineCount = modLines,
                TotalVisualRows = emptyRows,
                LineHeightPx = effectiveLineHeight,
                TopPaddingPx = effectiveTopPad,
                BottomPaddingPx = effectiveBottomPad,
                TotalScrollHeight = emptyScrollHeight,
                Scale = emptyScale,
                RenderSideBySide = renderSideBySide,
                Markers = [],
            };
        }

        // First pass: walk sorted hunks to map each hunk into the DiffEditor's aligned visual row space.
        // - Side-by-side: DiffEditor inserts hatched alignment view zones so both panes advance by
        //   max(origCount, modCount) rows at every hunk, keeping deletions and additions aligned.
        // - Inline: DiffEditor inserts deleted original lines as a view zone immediately before the
        //   modified lines, advancing by (origCount + modCount) rows at every hunk.
        var rowSpans = new RawHunkVisualSpan[hunks.Count];
        int visualRow = 0;
        int prevOrigEnd = 1;
        int prevModEnd = 1;

        for (int i = 0; i < hunks.Count; i++)
        {
            var h = hunks[i];
            int origCount = Math.Max(0, h.OriginalLineCount);
            int modCount = Math.Max(0, h.ModifiedLineCount);

            int unchanged;
            if (origCount > 0 && modCount > 0)
            {
                int uOrig = Math.Max(0, h.OriginalStartLine - prevOrigEnd);
                int uMod = Math.Max(0, h.ModifiedStartLine - prevModEnd);
                unchanged = Math.Max(uOrig, uMod);
            }
            else if (origCount > 0)
            {
                unchanged = Math.Max(0, h.OriginalStartLine - prevOrigEnd);
            }
            else if (modCount > 0)
            {
                unchanged = Math.Max(0, h.ModifiedStartLine - prevModEnd);
            }
            else
            {
                unchanged = 0;
            }

            int visualUnchanged = ComputeVisibleUnchangedRowCount(
                unchanged,
                hideUnchangedRegions,
                isLeadingEdge: i == 0,
                isTrailingEdge: false);

            visualRow += visualUnchanged;
            int hunkStartRow = visualRow;

            int delStartRow = hunkStartRow;
            int addStartRow;
            int hunkRowSpan;
            if (renderSideBySide)
            {
                addStartRow = hunkStartRow;
                hunkRowSpan = Math.Max(origCount, modCount);
            }
            else
            {
                addStartRow = hunkStartRow + origCount;
                hunkRowSpan = origCount + modCount;
            }

            // Target 1-based line numbers matching DiffEditor.RevealDiffChange:
            // For pure deletions (modCount == 0), unified diff ModifiedStartLine is the line BEFORE
            // the deletion (0 when deleted at top of file), so ModifiedStartLine + 1 is the exact
            // 1-based anchor line in the modified document.
            int targetOrigLine = origCount > 0
                ? Math.Clamp(h.OriginalStartLine, 1, origLines)
                : Math.Clamp(h.OriginalStartLine + 1, 1, origLines);
            int targetModLine = modCount > 0
                ? Math.Clamp(h.ModifiedStartLine, 1, modLines)
                : Math.Clamp(h.ModifiedStartLine + 1, 1, modLines);

            rowSpans[i] = new RawHunkVisualSpan(
                HunkIndex: i,
                Hunk: h,
                OrigCount: origCount,
                ModCount: modCount,
                TargetOrigLine: targetOrigLine,
                TargetModLine: targetModLine,
                HunkStartRow: hunkStartRow,
                HunkRowSpan: hunkRowSpan,
                DelStartRow: delStartRow,
                AddStartRow: addStartRow);

            visualRow += hunkRowSpan;
            prevOrigEnd = origCount > 0 ? h.OriginalStartLine + origCount : prevOrigEnd + unchanged;
            prevModEnd = modCount > 0 ? h.ModifiedStartLine + modCount : prevModEnd + unchanged;
        }

        int trailingOrig = Math.Max(0, origLines - prevOrigEnd + 1);
        int trailingMod = Math.Max(0, modLines - prevModEnd + 1);
        int trailingDocRows = renderSideBySide ? Math.Max(trailingOrig, trailingMod) : trailingMod;
        int trailingRows = ComputeVisibleUnchangedRowCount(
            trailingDocRows,
            hideUnchangedRegions,
            isLeadingEdge: false,
            isTrailingEdge: true);
        int totalVisualRows = Math.Max(1, visualRow + trailingRows);

        double totalScrollHeight = ComputeTotalScrollHeight(
            totalVisualRows,
            effectiveLineHeight,
            effectiveRulerHeight,
            scrollBeyondLastLine,
            effectiveTopPad,
            effectiveBottomPad);
        double scale = effectiveRulerHeight > 0f && totalScrollHeight > 0.0
            ? effectiveRulerHeight / totalScrollHeight
            : 0.0;

        // Second pass: project visual row spans into [0, effectiveRulerHeight] with centered min-height clamping.
        var markers = new DiffOverviewMarker[hunks.Count];
        for (int i = 0; i < rowSpans.Length; i++)
        {
            ref readonly var span = ref rowSpans[i];
            bool hasDel = span.OrigCount > 0;
            bool hasAdd = span.ModCount > 0;

            float delTop = 0f;
            float delHeight = 0f;
            if (hasDel)
            {
                (delTop, delHeight) = ProjectRowRangeToRuler(
                    span.DelStartRow, span.OrigCount,
                    effectiveLineHeight, effectiveTopPad, scale, effectiveRulerHeight);
            }

            float addTop = 0f;
            float addHeight = 0f;
            if (hasAdd)
            {
                (addTop, addHeight) = ProjectRowRangeToRuler(
                    span.AddStartRow, span.ModCount,
                    effectiveLineHeight, effectiveTopPad, scale, effectiveRulerHeight);
            }

            float combinedTop;
            float combinedBottom;
            if (hasDel && hasAdd)
            {
                combinedTop = MathF.Min(delTop, addTop);
                combinedBottom = MathF.Max(delTop + delHeight, addTop + addHeight);
            }
            else if (hasDel)
            {
                combinedTop = delTop;
                combinedBottom = delTop + delHeight;
            }
            else if (hasAdd)
            {
                combinedTop = addTop;
                combinedBottom = addTop + addHeight;
            }
            else
            {
                (combinedTop, float fallbackH) = ProjectRowRangeToRuler(
                    span.HunkStartRow, 1,
                    effectiveLineHeight, effectiveTopPad, scale, effectiveRulerHeight);
                combinedBottom = combinedTop + fallbackH;
            }

            markers[i] = new DiffOverviewMarker(
                HunkIndex: span.HunkIndex,
                OriginalStartLine: span.Hunk.OriginalStartLine,
                OriginalLineCount: span.OrigCount,
                ModifiedStartLine: span.Hunk.ModifiedStartLine,
                ModifiedLineCount: span.ModCount,
                TargetOriginalLine: span.TargetOrigLine,
                TargetModifiedLine: span.TargetModLine,
                VisualStartRow: span.HunkStartRow,
                VisualRowCount: span.HunkRowSpan,
                HasDeletion: hasDel,
                DeletionTop: delTop,
                DeletionHeight: delHeight,
                HasAddition: hasAdd,
                AdditionTop: addTop,
                AdditionHeight: addHeight,
                CombinedTop: combinedTop,
                CombinedBottom: combinedBottom);
        }

        return new DiffOverviewLayout
        {
            RulerHeight = effectiveRulerHeight,
            OriginalLineCount = origLines,
            ModifiedLineCount = modLines,
            TotalVisualRows = totalVisualRows,
            LineHeightPx = effectiveLineHeight,
            TopPaddingPx = effectiveTopPad,
            BottomPaddingPx = effectiveBottomPad,
            TotalScrollHeight = totalScrollHeight,
            Scale = scale,
            RenderSideBySide = renderSideBySide,
            Markers = markers,
        };
    }

    /// <summary>
    /// Maps a ruler-local click coordinate <c>(localX, localY)</c> back to the exact clicked marker
    /// (with lane preference and small vertical tolerance) or, on empty track space, to the exact
    /// underlying document line and scroll offset.
    /// </summary>
    internal static DiffOverviewClickTarget ResolveClick(
        DiffOverviewLayout layout,
        float localX,
        float localY,
        float rulerWidth)
    {
        ArgumentNullException.ThrowIfNull(layout);

        float clampedY = layout.RulerHeight > 0f
            ? Math.Clamp(localY, 0f, layout.RulerHeight)
            : 0f;

        double scrollY = layout.Scale > 0.0 ? clampedY / layout.Scale : 0.0;
        int visualRow = layout.TotalVisualRows > 0
            ? Math.Clamp(
                (int)Math.Floor((scrollY - layout.TopPaddingPx) / layout.LineHeightPx),
                0,
                layout.TotalVisualRows - 1)
            : 0;

        float usableWidth = MathF.Max(4f, rulerWidth - 3f);
        float laneSplitX = 2f + MathF.Max(2f, usableWidth * 0.5f);
        bool clickedLeftLane = localX < laneSplitX;

        int hitIndex = -1;
        bool hitPreferredLane = false;
        float bestEdgeDist = float.MaxValue;
        float bestCenterDist = float.MaxValue;

        int nearestIndex = -1;
        float nearestDist = float.MaxValue;

        var markers = layout.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            var m = markers[i];

            float delEdge = m.HasDeletion ? DistanceToInterval(clampedY, m.DeletionTop, m.DeletionTop + m.DeletionHeight) : float.MaxValue;
            float addEdge = m.HasAddition ? DistanceToInterval(clampedY, m.AdditionTop, m.AdditionTop + m.AdditionHeight) : float.MaxValue;
            float delCenter = m.HasDeletion ? MathF.Abs(clampedY - (m.DeletionTop + m.DeletionHeight * 0.5f)) : float.MaxValue;
            float addCenter = m.HasAddition ? MathF.Abs(clampedY - (m.AdditionTop + m.AdditionHeight * 0.5f)) : float.MaxValue;

            float combinedEdge = DistanceToInterval(clampedY, m.CombinedTop, m.CombinedBottom);
            if (combinedEdge < nearestDist)
            {
                nearestDist = combinedEdge;
                nearestIndex = i;
            }

            float primaryEdge = clickedLeftLane ? delEdge : addEdge;
            float secondaryEdge = clickedLeftLane ? addEdge : delEdge;
            float primaryCenter = clickedLeftLane ? delCenter : addCenter;
            float secondaryCenter = clickedLeftLane ? addCenter : delCenter;

            bool inPrimary = primaryEdge <= MarkerHitTolerancePx;
            bool inSecondary = !inPrimary && secondaryEdge <= MarkerHitTolerancePx;
            if (!inPrimary && !inSecondary)
                continue;

            float edgeDist = inPrimary ? primaryEdge : secondaryEdge;
            float centerDist = inPrimary ? primaryCenter : secondaryCenter;

            bool better = hitIndex < 0
                || (inPrimary && !hitPreferredLane)
                || (inPrimary == hitPreferredLane && (edgeDist < bestEdgeDist - 0.001f
                    || (MathF.Abs(edgeDist - bestEdgeDist) <= 0.001f && centerDist < bestCenterDist)));

            if (better)
            {
                hitIndex = i;
                hitPreferredLane = inPrimary;
                bestEdgeDist = edgeDist;
                bestCenterDist = centerDist;
            }
        }

        double maxScrollTop = Math.Max(0.0, layout.TotalScrollHeight - layout.RulerHeight);

        if (hitIndex >= 0)
        {
            var hit = markers[hitIndex];
            double markerDocCenterY = layout.TopPaddingPx + (hit.VisualStartRow + Math.Max(1, hit.VisualRowCount) * 0.5) * layout.LineHeightPx;
            double centeredScrollTop = Math.Clamp(markerDocCenterY - layout.RulerHeight * 0.5, 0.0, maxScrollTop);
            return new DiffOverviewClickTarget(
                HunkIndex: hitIndex,
                NearestHunkIndex: hitIndex,
                HitMarkerDirectly: true,
                TargetVisualRow: hit.VisualStartRow,
                TargetOriginalLine: hit.TargetOriginalLine,
                TargetModifiedLine: hit.TargetModifiedLine,
                TargetScrollTop: centeredScrollTop,
                IsPureDeletion: hit.IsPureDeletion);
        }

        (int mappedOrigLine, int mappedModLine) = MapVisualRowToDocumentLines(layout, visualRow);
        double clickedScrollTop = Math.Clamp(scrollY - layout.RulerHeight * 0.5, 0.0, maxScrollTop);
        return new DiffOverviewClickTarget(
            HunkIndex: -1,
            NearestHunkIndex: nearestIndex,
            HitMarkerDirectly: false,
            TargetVisualRow: visualRow,
            TargetOriginalLine: mappedOrigLine,
            TargetModifiedLine: mappedModLine,
            TargetScrollTop: clickedScrollTop,
            IsPureDeletion: false);
    }

    private void RenderOverview(DrawingSurfacePaintContext paint)
    {
        var dc = paint.DrawingContext;
        var size = paint.ContentBox.Size;
        if (size.Width <= 1f || size.Height <= 1f)
            return;

        var layout = BuildCurrentLayout(size.Height);
        lastRenderedLayout = layout;

        var bg = IsLightTheme ? ColorFromByteRgba(0xF5, 0xF5, 0xF5, 0xFF) : ColorFromByteRgba(0x1E, 0x1E, 0x1E, 0xFF);
        var border = IsLightTheme ? ColorFromByteRgba(0xE0, 0xE0, 0xE0, 0xFF) : ColorFromByteRgba(0x2D, 0x2D, 0x30, 0xFF);
        var addedColor = IsLightTheme ? ColorFromByteRgba(0x2D, 0xA4, 0x4E, 0xCC) : ColorFromByteRgba(0x3F, 0xB9, 0x50, 0xCC);
        var deletedColor = IsLightTheme ? ColorFromByteRgba(0xCF, 0x22, 0x2E, 0xCC) : ColorFromByteRgba(0xF8, 0x51, 0x49, 0xCC);
        var activeBandColor = IsLightTheme ? ColorFromByteRgba(0x00, 0x00, 0x00, 0x22) : ColorFromByteRgba(0xFF, 0xFF, 0xFF, 0x28);
        var activeLineColor = IsLightTheme ? ColorFromByteRgba(0x55, 0x55, 0x55, 0xCC) : ColorFromByteRgba(0xB4, 0xB4, 0xB4, 0xCC);

        dc.FillRect(new Rect(0f, 0f, size.Width, size.Height), bg);
        dc.FillRect(new Rect(0f, 0f, 1f, size.Height), border);

        if (layout.Markers.Count == 0 && manualViewportCenterRow is null)
            return;

        float usableWidth = MathF.Max(4f, size.Width - 3f);
        float leftLaneX = 2f;
        float laneW = MathF.Max(2f, usableWidth * 0.5f);
        float rightLaneX = leftLaneX + laneW;
        float rightLaneW = MathF.Max(2f, size.Width - rightLaneX - 1f);

        // Draw proportional viewport band (behind markers, matching VS Code & CodeEditorSurface scrollbar ratio).
        float viewportBandH = layout.TotalScrollHeight > 0.0
            ? Math.Clamp((float)(size.Height * (size.Height / layout.TotalScrollHeight)), 18f, size.Height)
            : size.Height;

        float? activeCenterY = null;
        if (manualViewportCenterRow is { } manualRow)
        {
            double docY = layout.TopPaddingPx + (manualRow + 0.5) * layout.LineHeightPx;
            activeCenterY = Math.Clamp((float)(docY * layout.Scale), 0f, size.Height);
        }
        else if (ActiveHunkIndex >= 0 && ActiveHunkIndex < layout.Markers.Count)
        {
            activeCenterY = layout.Markers[ActiveHunkIndex].CombinedCenterY;
        }

        if (activeCenterY is { } centerY)
        {
            float bandY = Math.Clamp(centerY - viewportBandH * 0.5f, 0f, MathF.Max(0f, size.Height - viewportBandH));
            dc.FillRect(new Rect(1f, bandY, MathF.Max(1f, size.Width - 1f), viewportBandH), activeBandColor);

            float indicatorY = Math.Clamp(centerY - 1f, 0f, MathF.Max(0f, size.Height - 2f));
            dc.FillRect(new Rect(2f, indicatorY, MathF.Max(3f, usableWidth), 2f), activeLineColor);
        }

        // Draw red deletion markers (left lane) and green addition/modification markers (right lane).
        var markers = layout.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            var m = markers[i];
            if (m.HasDeletion && m.DeletionHeight > 0f)
                dc.FillRect(new Rect(leftLaneX, m.DeletionTop, laneW, m.DeletionHeight), deletedColor);

            if (m.HasAddition && m.AdditionHeight > 0f)
                dc.FillRect(new Rect(rightLaneX, m.AdditionTop, rightLaneW, m.AdditionHeight), addedColor);
        }
    }

    private void HandlePointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        if (OnNavigate is null && OnSelectHunk is null)
            return;

        if (surfaceRef.Current is not { } el)
            return;

        var rect = el.GetBoundingClientRect();
        if (rect.Height <= 1f)
            return;

        e.StopPropagation();
        float localX = (float)(e.Position.X - rect.X);
        float localY = (float)(e.Position.Y - rect.Y);

        var layout = lastRenderedLayout is { } cached && MathF.Abs(cached.RulerHeight - rect.Height) < 0.5f
            ? cached
            : BuildCurrentLayout(rect.Height);

        var target = ResolveClick(layout, localX, localY, rect.Width);

        if (target.HitMarkerDirectly && target.HunkIndex >= 0)
        {
            manualViewportCenterRow = null;
        }
        else
        {
            manualViewportCenterRow = target.TargetVisualRow;
            (el as DrawingSurfaceElement)?.InvalidatePaint();
        }

        if (OnNavigate is { } onNavigate)
        {
            onNavigate(target, el.Parent);
            return;
        }

        if (OnSelectHunk is { } onSelectHunk)
        {
            int fallbackIndex = target.HunkIndex >= 0 ? target.HunkIndex : target.NearestHunkIndex;
            if (fallbackIndex >= 0)
                onSelectHunk(fallbackIndex);
        }
    }

    private static double ComputeTotalScrollHeight(
        int totalVisualRows,
        double lineHeightPx,
        double viewportHeight,
        bool scrollBeyondLastLine,
        double topPaddingPx,
        double bottomPaddingPx)
    {
        double linesTotalHeight = topPaddingPx + Math.Max(1, totalVisualRows) * lineHeightPx + bottomPaddingPx;
        if (scrollBeyondLastLine && viewportHeight > 0.0)
        {
            double extra = Math.Max(0.0, viewportHeight - lineHeightPx - bottomPaddingPx);
            return Math.Max(viewportHeight, linesTotalHeight + extra);
        }
        return Math.Max(viewportHeight, linesTotalHeight);
    }

    private static (float Top, float Height) ProjectRowRangeToRuler(
        int startRow,
        int rowCount,
        double lineHeightPx,
        double topPaddingPx,
        double scale,
        float rulerHeight)
    {
        if (rulerHeight <= 0f || scale <= 0.0 || rowCount <= 0)
            return (0f, 0f);

        double docTop = topPaddingPx + Math.Max(0, startRow) * lineHeightPx;
        double docBottom = docTop + rowCount * lineHeightPx;
        float rawTop = (float)(docTop * scale);
        float rawBottom = (float)(docBottom * scale);
        float height = rawBottom - rawTop;

        float minH = MathF.Min(MinMarkerHeightPx, rulerHeight);
        float top;
        if (height < minH)
        {
            float center = (rawTop + rawBottom) * 0.5f;
            float halfMin = minH * 0.5f;
            center = Math.Clamp(center, halfMin, MathF.Max(halfMin, rulerHeight - halfMin));
            top = center - halfMin;
            height = minH;
        }
        else
        {
            top = rawTop;
        }

        top = Math.Clamp(top, 0f, MathF.Max(0f, rulerHeight - height));
        height = Math.Clamp(height, 0f, MathF.Max(0f, rulerHeight - top));
        return (top, height);
    }

    private static int ComputeVisibleUnchangedRowCount(
        int docLineCount,
        bool hideUnchangedRegions,
        bool isLeadingEdge,
        bool isTrailingEdge)
    {
        if (!hideUnchangedRegions || docLineCount <= 0)
            return docLineCount;

        int context = (isLeadingEdge || isTrailingEdge)
            ? UnchangedContextLines
            : UnchangedContextLines * 2;
        if (docLineCount < context + MinUnchangedHiddenLines)
            return docLineCount;

        // Collapsed region renders the retained context lines plus 1 collapsed banner row.
        return context + 1;
    }

    private static (int OrigLine, int ModLine) MapVisualRowToDocumentLines(DiffOverviewLayout layout, int visualRow)
    {
        int clampedRow = Math.Clamp(visualRow, 0, Math.Max(0, layout.TotalVisualRows - 1));
        int prevOrigEnd = 1;
        int prevModEnd = 1;
        int cursorRow = 0;

        var markers = layout.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            var m = markers[i];
            int visualGap = Math.Max(0, m.VisualStartRow - cursorRow);
            int docGapOrig = m.OriginalLineCount > 0 ? Math.Max(0, m.OriginalStartLine - prevOrigEnd) : visualGap;
            int docGapMod = m.ModifiedLineCount > 0 ? Math.Max(0, m.ModifiedStartLine - prevModEnd) : visualGap;
            int docGap = m.OriginalLineCount > 0 && m.ModifiedLineCount > 0
                ? Math.Max(docGapOrig, docGapMod)
                : (m.OriginalLineCount > 0 ? docGapOrig : docGapMod);

            if (clampedRow < m.VisualStartRow)
            {
                int visualDelta = clampedRow - cursorRow;
                int docDelta = visualGap > 0 && docGap != visualGap
                    ? (int)Math.Floor((double)visualDelta / visualGap * docGap)
                    : visualDelta;
                return (
                    Math.Clamp(prevOrigEnd + docDelta, 1, layout.OriginalLineCount),
                    Math.Clamp(prevModEnd + docDelta, 1, layout.ModifiedLineCount));
            }

            int hunkEndRow = m.VisualStartRow + m.VisualRowCount;
            if (clampedRow < hunkEndRow)
            {
                int offsetInHunk = clampedRow - m.VisualStartRow;
                if (layout.RenderSideBySide)
                {
                    int origLine = m.OriginalLineCount > 0
                        ? Math.Clamp(m.OriginalStartLine + Math.Min(offsetInHunk, m.OriginalLineCount - 1), 1, layout.OriginalLineCount)
                        : m.TargetOriginalLine;
                    int modLine = m.ModifiedLineCount > 0
                        ? Math.Clamp(m.ModifiedStartLine + Math.Min(offsetInHunk, m.ModifiedLineCount - 1), 1, layout.ModifiedLineCount)
                        : m.TargetModifiedLine;
                    return (origLine, modLine);
                }
                else
                {
                    if (offsetInHunk < m.OriginalLineCount)
                    {
                        int origLine = Math.Clamp(m.OriginalStartLine + offsetInHunk, 1, layout.OriginalLineCount);
                        return (origLine, m.TargetModifiedLine);
                    }
                    int modOffset = offsetInHunk - m.OriginalLineCount;
                    int modLine = m.ModifiedLineCount > 0
                        ? Math.Clamp(m.ModifiedStartLine + Math.Min(modOffset, m.ModifiedLineCount - 1), 1, layout.ModifiedLineCount)
                        : m.TargetModifiedLine;
                    return (m.TargetOriginalLine, modLine);
                }
            }

            prevOrigEnd = m.OriginalLineCount > 0 ? m.OriginalStartLine + m.OriginalLineCount : prevOrigEnd + docGap;
            prevModEnd = m.ModifiedLineCount > 0 ? m.ModifiedStartLine + m.ModifiedLineCount : prevModEnd + docGap;
            cursorRow = hunkEndRow;
        }

        int trailingVisualGap = Math.Max(0, layout.TotalVisualRows - cursorRow);
        int trailingDocOrig = Math.Max(0, layout.OriginalLineCount - prevOrigEnd + 1);
        int trailingDocMod = Math.Max(0, layout.ModifiedLineCount - prevModEnd + 1);
        int trailingDocGap = layout.RenderSideBySide ? Math.Max(trailingDocOrig, trailingDocMod) : trailingDocMod;
        int trailingVisualDelta = Math.Max(0, clampedRow - cursorRow);
        int trailingDocDelta = trailingVisualGap > 0 && trailingDocGap != trailingVisualGap
            ? (int)Math.Floor((double)trailingVisualDelta / trailingVisualGap * trailingDocGap)
            : trailingVisualDelta;
        return (
            Math.Clamp(prevOrigEnd + trailingDocDelta, 1, layout.OriginalLineCount),
            Math.Clamp(prevModEnd + trailingDocDelta, 1, layout.ModifiedLineCount));
    }

    private static float DistanceToInterval(float value, float min, float max)
    {
        if (value < min)
            return min - value;
        if (value > max)
            return value - max;
        return 0f;
    }

    private static Color ColorFromByteRgba(byte r, byte g, byte b, byte a) =>
        new Color(r / 255f, g / 255f, b / 255f).WithAlpha(a / 255f);

    internal static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 1;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                lines++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else if (ch == '\n')
            {
                lines++;
            }
        }
        return lines;
    }

    private readonly record struct RawHunkVisualSpan(
        int HunkIndex,
        GitDiffHunk Hunk,
        int OrigCount,
        int ModCount,
        int TargetOrigLine,
        int TargetModLine,
        int HunkStartRow,
        int HunkRowSpan,
        int DelStartRow,
        int AddStartRow);
}
