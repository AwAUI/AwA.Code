using System.Globalization;
using AwA.Code.Core.Git;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code-style diff overview ruler docked on the right edge of diff editors (#61).
/// Renders theme-aware colored change preview blocks (green for additions/modifications,
/// red for deletions) alongside the active hunk indicator, supports wider display via
/// <c>diffEditor.overviewRulerWidth</c>, and jumps to the clicked diff hunk on click.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal sealed class DiffOverviewRuler : Component
{
    public const int DefaultWidthPx = 14;
    public const int MinWidthPx = 10;
    public const int MaxWidthPx = 36;

    private readonly Ref<Element> surfaceRef = new();
    private string? cachedOriginal;
    private string? cachedModified;
    private int cachedOrigLineCount = 1;
    private int cachedModLineCount = 1;
    private IReadOnlyList<GitDiffHunk> cachedHunks = [];

    public string OriginalText { get; set; } = string.Empty;
    public string ModifiedText { get; set; } = string.Empty;
    public IReadOnlyList<GitDiffHunk>? PrecomputedHunks { get; set; }
    public int ActiveHunkIndex { get; set; } = -1;
    public int WidthPx { get; set; } = DefaultWidthPx;
    public bool IsLightTheme { get; set; }
    public Action<int>? OnSelectHunk { get; set; }

    protected override bool CanAdoptProps(Component other) => other is DiffOverviewRuler;

    protected override void AdoptProps(Component other)
    {
        var next = (DiffOverviewRuler)other;
        OriginalText = next.OriginalText;
        ModifiedText = next.ModifiedText;
        PrecomputedHunks = next.PrecomputedHunks;
        ActiveHunkIndex = next.ActiveHunkIndex;
        WidthPx = next.WidthPx;
        IsLightTheme = next.IsLightTheme;
        OnSelectHunk = next.OnSelectHunk;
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

    private void RenderOverview(DrawingSurfacePaintContext paint)
    {
        var dc = paint.DrawingContext;
        var size = paint.ContentBox.Size;
        if (size.Width <= 1f || size.Height <= 1f)
            return;

        EnsureHunksComputed();

        var bg = IsLightTheme ? ColorFromByteRgba(0xF5, 0xF5, 0xF5, 0xFF) : ColorFromByteRgba(0x1E, 0x1E, 0x1E, 0xFF);
        var border = IsLightTheme ? ColorFromByteRgba(0xE0, 0xE0, 0xE0, 0xFF) : ColorFromByteRgba(0x2D, 0x2D, 0x30, 0xFF);
        var addedColor = IsLightTheme ? ColorFromByteRgba(0x2D, 0xA4, 0x4E, 0xCC) : ColorFromByteRgba(0x3F, 0xB9, 0x50, 0xCC);
        var deletedColor = IsLightTheme ? ColorFromByteRgba(0xCF, 0x22, 0x2E, 0xCC) : ColorFromByteRgba(0xF8, 0x51, 0x49, 0xCC);
        var activeBandColor = IsLightTheme ? ColorFromByteRgba(0x00, 0x00, 0x00, 0x28) : ColorFromByteRgba(0xFF, 0xFF, 0xFF, 0x36);
        var activeLineColor = IsLightTheme ? ColorFromByteRgba(0x60, 0x60, 0x60, 0xCC) : ColorFromByteRgba(0xA8, 0xA8, 0xA8, 0xCC);

        dc.FillRect(new Rect(0f, 0f, size.Width, size.Height), bg);
        dc.FillRect(new Rect(0f, 0f, 1f, size.Height), border);

        if (cachedHunks.Count == 0)
            return;

        float usableWidth = MathF.Max(4f, size.Width - 3f);
        float leftLaneX = 2f;
        float laneW = MathF.Max(2f, usableWidth * 0.5f);
        float rightLaneX = leftLaneX + laneW;
        double origTotal = Math.Max(1, cachedOrigLineCount);
        double modTotal = Math.Max(1, cachedModLineCount);

        // Draw active hunk translucent viewport highlight first (behind markers, like VS Code).
        if (ActiveHunkIndex >= 0 && ActiveHunkIndex < cachedHunks.Count)
        {
            var active = cachedHunks[ActiveHunkIndex];
            int anchorLine = active.ModifiedLineCount > 0
                ? Math.Max(1, active.ModifiedStartLine)
                : Math.Max(1, active.OriginalStartLine);
            double denom = active.ModifiedLineCount > 0 ? modTotal : origTotal;
            float centerY = (float)((anchorLine - 0.5) / denom * size.Height);
            float bandH = Math.Clamp(size.Height * 0.14f, 22f, 84f);
            float bandY = Math.Clamp(centerY - bandH * 0.5f, 0f, MathF.Max(0f, size.Height - bandH));
            dc.FillRect(new Rect(1f, bandY, size.Width - 1f, bandH), activeBandColor);

            float indicatorY = Math.Clamp(centerY, 1f, MathF.Max(1f, size.Height - 2f));
            dc.FillRect(new Rect(2f, indicatorY, MathF.Max(3f, laneW), 2f), activeLineColor);
        }

        // Draw red deletion markers (left lane) and green addition/modification markers (right lane).
        for (int i = 0; i < cachedHunks.Count; i++)
        {
            var hunk = cachedHunks[i];
            if (hunk.OriginalLineCount > 0)
            {
                float y = (float)((Math.Max(1, hunk.OriginalStartLine) - 1) / origTotal * size.Height);
                float h = MathF.Max(3f, (float)(hunk.OriginalLineCount / origTotal * size.Height));
                dc.FillRect(new Rect(leftLaneX, y, laneW, h), deletedColor);
            }

            if (hunk.ModifiedLineCount > 0)
            {
                float y = (float)((Math.Max(1, hunk.ModifiedStartLine) - 1) / modTotal * size.Height);
                float h = MathF.Max(3f, (float)(hunk.ModifiedLineCount / modTotal * size.Height));
                dc.FillRect(new Rect(rightLaneX, y, MathF.Max(2f, size.Width - rightLaneX - 1f), h), addedColor);
            }
        }
    }

    private void HandlePointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left || OnSelectHunk is null || cachedHunks.Count == 0)
            return;

        if (surfaceRef.Current is not { } el)
            return;

        var rect = el.GetBoundingClientRect();
        if (rect.Height <= 1f)
            return;

        e.StopPropagation();
        float localY = (float)(e.Position.Y - rect.Y);
        float height = rect.Height;
        double ratio = Math.Clamp(localY / height, 0.0, 1.0);
        double modTotal = Math.Max(1, cachedModLineCount);
        double targetLine = 1.0 + ratio * Math.Max(0.0, modTotal - 1.0);

        int nearestIndex = 0;
        double nearestDist = double.MaxValue;
        for (int i = 0; i < cachedHunks.Count; i++)
        {
            var h = cachedHunks[i];
            double hunkLine = h.ModifiedLineCount > 0
                ? Math.Max(1, h.ModifiedStartLine)
                : Math.Max(1, h.OriginalStartLine);
            double dist = Math.Abs(hunkLine - targetLine);
            if (dist < nearestDist)
            {
                nearestDist = dist;
                nearestIndex = i;
            }
        }

        OnSelectHunk(nearestIndex);
    }

    private static Color ColorFromByteRgba(byte r, byte g, byte b, byte a) =>
        new Color(r / 255f, g / 255f, b / 255f).WithAlpha(a / 255f);

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 1;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines++;
        }
        return lines;
    }
}
