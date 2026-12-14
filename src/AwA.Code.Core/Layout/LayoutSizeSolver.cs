using System.Collections.Immutable;

namespace AwA.Code.Core.Layout;

public readonly record struct LayoutBounds(double Width, double Height);

public readonly record struct LayoutSize(double Width, double Height);

public readonly record struct LayoutRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
}

public sealed record LayoutSizeOptions(
    double MinLeafWidth = LayoutSizeOptions.DefaultMinLeafWidth,
    double MinLeafHeight = LayoutSizeOptions.DefaultMinLeafHeight,
    double SashThickness = LayoutSizeOptions.DefaultSashThickness)
{
    public const double DefaultMinLeafWidth = 235.0;
    public const double DefaultMinLeafHeight = 156.0;
    public const double DefaultSashThickness = 4.0;

    public static LayoutSizeOptions Default { get; } = new();

    internal void Validate()
    {
        if (!double.IsFinite(MinLeafWidth) || MinLeafWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(MinLeafWidth), "MinLeafWidth must be a positive finite number.");
        if (!double.IsFinite(MinLeafHeight) || MinLeafHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(MinLeafHeight), "MinLeafHeight must be a positive finite number.");
        if (!double.IsFinite(SashThickness) || SashThickness < 0)
            throw new ArgumentOutOfRangeException(nameof(SashThickness), "SashThickness must be a non-negative finite number.");
    }
}

public sealed record LayoutSashPlacement(
    string SplitId,
    SplitAxis Axis,
    LayoutRect Bounds,
    double EffectiveFirstShare,
    double StoredFirstShare);

public sealed record LayoutSolveResult(
    LayoutBounds ContainerBounds,
    LayoutSize MinimumTreeSize,
    bool DegradedToActiveLeaf,
    bool IsMaximizedProjection,
    IReadOnlyDictionary<string, LayoutRect> LeafRects,
    IReadOnlyList<LayoutSashPlacement> Sashes);

/// <summary>
/// Pure two-pass constraint solver (bottom-up min-size aggregation + top-down shared-boundary distribution).
/// Never mutates <see cref="EditorGridState"/> or overwrites user split shares when clamping or degrading.
/// </summary>
public static class LayoutSizeSolver
{
    private const double FitEpsilon = 1e-9;

    public static LayoutSize ComputeMinimumSize(LayoutNode node, LayoutSizeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var effectiveOptions = options ?? LayoutSizeOptions.Default;
        effectiveOptions.Validate();
        var cache = new Dictionary<LayoutNode, LayoutSize>(ReferenceEqualityComparer.Instance);
        return ComputeMinimumSizeCore(node, effectiveOptions, cache);
    }

    public static bool CanFit(LayoutNode node, LayoutBounds bounds, LayoutSizeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width < 0 || bounds.Height < 0)
            return false;

        var minSize = ComputeMinimumSize(node, options);
        return bounds.Width + FitEpsilon >= minSize.Width
            && bounds.Height + FitEpsilon >= minSize.Height;
    }

    public static LayoutSolveResult Solve(
        EditorGridState state,
        LayoutBounds bounds,
        LayoutSizeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var effectiveOptions = options ?? LayoutSizeOptions.Default;
        effectiveOptions.Validate();

        double width = double.IsFinite(bounds.Width) ? Math.Max(0.0, bounds.Width) : 0.0;
        double height = double.IsFinite(bounds.Height) ? Math.Max(0.0, bounds.Height) : 0.0;
        var sanitizedBounds = new LayoutBounds(width, height);
        var fullRect = new LayoutRect(0.0, 0.0, width, height);

        if (state.MaximizedGroupId is not null && state.Groups.ContainsKey(state.MaximizedGroupId))
        {
            var leafMin = new LayoutSize(effectiveOptions.MinLeafWidth, effectiveOptions.MinLeafHeight);
            var leafRects = ImmutableDictionary<string, LayoutRect>.Empty.Add(state.MaximizedGroupId, fullRect);
            return new LayoutSolveResult(
                ContainerBounds: sanitizedBounds,
                MinimumTreeSize: leafMin,
                DegradedToActiveLeaf: false,
                IsMaximizedProjection: true,
                LeafRects: leafRects,
                Sashes: ImmutableArray<LayoutSashPlacement>.Empty);
        }

        int leafCount = Math.Max(1, state.Groups.Count);
        var minCache = new Dictionary<LayoutNode, LayoutSize>((leafCount * 2) - 1, ReferenceEqualityComparer.Instance);
        var rootMin = ComputeMinimumSizeCore(state.Root, effectiveOptions, minCache);

        if (width + FitEpsilon < rootMin.Width || height + FitEpsilon < rootMin.Height)
        {
            var activeId = state.Groups.ContainsKey(state.ActiveGroupId)
                ? state.ActiveGroupId
                : state.Root.GetFirstLeafGroupId();
            var degradedLeaves = ImmutableDictionary<string, LayoutRect>.Empty.Add(activeId, fullRect);
            return new LayoutSolveResult(
                ContainerBounds: sanitizedBounds,
                MinimumTreeSize: rootMin,
                DegradedToActiveLeaf: true,
                IsMaximizedProjection: false,
                LeafRects: degradedLeaves,
                Sashes: ImmutableArray<LayoutSashPlacement>.Empty);
        }

        var leavesBuilder = ImmutableDictionary.CreateBuilder<string, LayoutRect>(StringComparer.Ordinal);
        List<LayoutSashPlacement> sashes = [with(capacity: Math.Max(0, leafCount - 1))];
        _ = DistributeTopDown(state.Root, fullRect, effectiveOptions, minCache, leavesBuilder, sashes);

        return new LayoutSolveResult(
            ContainerBounds: sanitizedBounds,
            MinimumTreeSize: rootMin,
            DegradedToActiveLeaf: false,
            IsMaximizedProjection: false,
            LeafRects: leavesBuilder.ToImmutable(),
            Sashes: sashes);
    }

    internal static bool TryComputeFeasibleShareRange(
        EditorGridState state,
        string splitId,
        LayoutBounds bounds,
        LayoutSizeOptions options,
        out double minShare,
        out double maxShare)
    {
        minShare = 0.0;
        maxShare = 1.0;

        var solved = Solve(state, bounds, options);
        if (solved.DegradedToActiveLeaf || solved.IsMaximizedProjection)
            return false;

        var minCache = new Dictionary<LayoutNode, LayoutSize>(Math.Max(1, (state.Groups.Count * 2) - 1), ReferenceEqualityComparer.Instance);
        ComputeMinimumSizeCore(state.Root, options, minCache);

        double width = double.IsFinite(bounds.Width) ? Math.Max(0.0, bounds.Width) : 0.0;
        double height = double.IsFinite(bounds.Height) ? Math.Max(0.0, bounds.Height) : 0.0;
        return TryFindSplitShareBounds(
            state.Root,
            new LayoutRect(0.0, 0.0, width, height),
            splitId,
            options,
            minCache,
            out minShare,
            out maxShare);
    }

    private static bool TryFindSplitShareBounds(
        LayoutNode node,
        LayoutRect rect,
        string targetSplitId,
        LayoutSizeOptions options,
        Dictionary<LayoutNode, LayoutSize> minCache,
        out double minShare,
        out double maxShare)
    {
        minShare = 0.0;
        maxShare = 1.0;

        if (node is not SplitLayoutNode split)
            return false;

        var minFirst = minCache[split.First];
        var minSecond = minCache[split.Second];
        var sash = options.SashThickness;

        double span = split.Axis == SplitAxis.Horizontal ? rect.Width : rect.Height;
        double available = span - sash;
        double firstMinAxis = split.Axis == SplitAxis.Horizontal ? minFirst.Width : minFirst.Height;
        double secondMinAxis = split.Axis == SplitAxis.Horizontal ? minSecond.Width : minSecond.Height;

        if (string.Equals(split.SplitId, targetSplitId, StringComparison.Ordinal))
        {
            if (available <= 0 || available + FitEpsilon < firstMinAxis + secondMinAxis)
                return false;

            minShare = Math.Clamp(firstMinAxis / available, 1e-6, 1.0 - 1e-6);
            maxShare = Math.Clamp((available - secondMinAxis) / available, minShare, 1.0 - 1e-6);
            return true;
        }

        var (firstRect, _, secondRect, _) = SplitRect(rect, split, minFirst, minSecond, sash);
        if (TryFindSplitShareBounds(split.First, firstRect, targetSplitId, options, minCache, out minShare, out maxShare))
            return true;
        return TryFindSplitShareBounds(split.Second, secondRect, targetSplitId, options, minCache, out minShare, out maxShare);
    }

    private static LayoutSize ComputeMinimumSizeCore(
        LayoutNode node,
        LayoutSizeOptions options,
        Dictionary<LayoutNode, LayoutSize> cache)
    {
        if (cache.TryGetValue(node, out var existing))
            return existing;

        LayoutSize size = node switch
        {
            LeafLayoutNode => new LayoutSize(options.MinLeafWidth, options.MinLeafHeight),
            SplitLayoutNode split => CombineSplitMinSize(
                split.Axis,
                ComputeMinimumSizeCore(split.First, options, cache),
                ComputeMinimumSizeCore(split.Second, options, cache),
                options.SashThickness),
        };

        cache[node] = size;
        return size;
    }

    private static LayoutSize CombineSplitMinSize(
        SplitAxis axis,
        LayoutSize first,
        LayoutSize second,
        double sashThickness)
    {
        return axis == SplitAxis.Horizontal
            ? new LayoutSize(first.Width + sashThickness + second.Width, Math.Max(first.Height, second.Height))
            : new LayoutSize(Math.Max(first.Width, second.Width), first.Height + sashThickness + second.Height);
    }

    private static int DistributeTopDown(
        LayoutNode node,
        LayoutRect rect,
        LayoutSizeOptions options,
        Dictionary<LayoutNode, LayoutSize> minCache,
        ImmutableDictionary<string, LayoutRect>.Builder leaves,
        List<LayoutSashPlacement> sashes) =>
        node switch
        {
            LeafLayoutNode leaf => AssignLeafRect(leaf, rect, leaves),
            SplitLayoutNode split => DistributeSplitTopDown(split, rect, options, minCache, leaves, sashes),
        };

    private static int AssignLeafRect(
        LeafLayoutNode leaf,
        LayoutRect rect,
        ImmutableDictionary<string, LayoutRect>.Builder leaves)
    {
        leaves[leaf.GroupId] = rect;
        return 1;
    }

    private static int DistributeSplitTopDown(
        SplitLayoutNode split,
        LayoutRect rect,
        LayoutSizeOptions options,
        Dictionary<LayoutNode, LayoutSize> minCache,
        ImmutableDictionary<string, LayoutRect>.Builder leaves,
        List<LayoutSashPlacement> sashes)
    {
        var minFirst = minCache[split.First];
        var minSecond = minCache[split.Second];
        var (firstRect, sashRect, secondRect, effectiveShare) =
            SplitRect(rect, split, minFirst, minSecond, options.SashThickness);

        sashes.Add(new LayoutSashPlacement(
            split.SplitId,
            split.Axis,
            sashRect,
            effectiveShare,
            split.FirstShare));

        return DistributeTopDown(split.First, firstRect, options, minCache, leaves, sashes)
            + DistributeTopDown(split.Second, secondRect, options, minCache, leaves, sashes);
    }

    private static (LayoutRect First, LayoutRect Sash, LayoutRect Second, double EffectiveShare) SplitRect(
        LayoutRect rect,
        SplitLayoutNode split,
        LayoutSize minFirst,
        LayoutSize minSecond,
        double sashThickness)
    {
        if (split.Axis == SplitAxis.Horizontal)
        {
            double available = Math.Max(0.0, rect.Width - sashThickness);
            double maxFirst = Math.Max(minFirst.Width, available - minSecond.Width);
            double rounded = Math.Round(available * split.FirstShare, MidpointRounding.AwayFromZero);
            double firstWidth = Math.Clamp(rounded, minFirst.Width, maxFirst);

            // Share exact boundary coordinates so adjacent leaf/sash/leaf have zero gap.
            double sashX = rect.X + firstWidth;
            double secondX = sashX + sashThickness;
            double secondWidth = Math.Max(0.0, rect.Right - secondX);

            var firstRect = new LayoutRect(rect.X, rect.Y, sashX - rect.X, rect.Height);
            var sashRect = new LayoutRect(sashX, rect.Y, secondX - sashX, rect.Height);
            var secondRect = new LayoutRect(secondX, rect.Y, secondWidth, rect.Height);
            double effectiveShare = available > 0.0 ? firstRect.Width / available : split.FirstShare;
            return (firstRect, sashRect, secondRect, effectiveShare);
        }
        else
        {
            double available = Math.Max(0.0, rect.Height - sashThickness);
            double maxFirst = Math.Max(minFirst.Height, available - minSecond.Height);
            double rounded = Math.Round(available * split.FirstShare, MidpointRounding.AwayFromZero);
            double firstHeight = Math.Clamp(rounded, minFirst.Height, maxFirst);

            // Share exact boundary coordinates so adjacent leaf/sash/leaf have zero gap.
            double sashY = rect.Y + firstHeight;
            double secondY = sashY + sashThickness;
            double secondHeight = Math.Max(0.0, rect.Bottom - secondY);

            var firstRect = new LayoutRect(rect.X, rect.Y, rect.Width, sashY - rect.Y);
            var sashRect = new LayoutRect(rect.X, sashY, rect.Width, secondY - sashY);
            var secondRect = new LayoutRect(rect.X, secondY, rect.Width, secondHeight);
            double effectiveShare = available > 0.0 ? firstRect.Height / available : split.FirstShare;
            return (firstRect, sashRect, secondRect, effectiveShare);
        }
    }
}
