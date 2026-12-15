using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal const string ExplorerOutlineViewId = "outline";
    internal const string ExplorerTimelineViewId = "timeline";
    internal const string ExplorerExtensionViewIdPrefix = "ext:";

    private const double ExplorerViewDragActivationThresholdPx = 5.0;
    private const double ExplorerViewDragActivationThresholdSquaredPx =
        ExplorerViewDragActivationThresholdPx * ExplorerViewDragActivationThresholdPx;
    private const long ExplorerViewDragClickSuppressWindowMs = 250;

    private readonly record struct ExplorerViewDragPending(
        string ViewId,
        long PointerId,
        Point Start);

    private readonly record struct ExplorerViewDragActive(
        string ViewId,
        long PointerId,
        Point Start);

    private readonly record struct ExplorerViewDropTarget(
        string TargetViewId,
        bool InsertAfter);

    /// <summary>
    /// Zero-boxing drag lifecycle for Explorer view headers: idle, pending (below the activation threshold),
    /// or active. Reactive source/drop states mirror the active lifecycle for Build().
    /// </summary>
    [Union]
    private readonly struct ExplorerViewPointerDragState : IUnion
    {
        private const byte TagNone = 0;
        private const byte TagPending = 1;
        private const byte TagActive = 2;

        private readonly byte tag;
        private readonly string? viewId;
        private readonly long pointerId;
        private readonly Point start;

        public ExplorerViewPointerDragState(ExplorerViewDragPending pending)
        {
            tag = TagPending;
            viewId = pending.ViewId;
            pointerId = pending.PointerId;
            start = pending.Start;
        }

        public ExplorerViewPointerDragState(ExplorerViewDragActive active)
        {
            tag = TagActive;
            viewId = active.ViewId;
            pointerId = active.PointerId;
            start = active.Start;
        }

        public object? Value => tag switch
        {
            TagPending when viewId is not null => new ExplorerViewDragPending(viewId, pointerId, start),
            TagActive when viewId is not null => new ExplorerViewDragActive(viewId, pointerId, start),
            _ => null,
        };

        public bool HasValue => tag != TagNone;

        public bool TryGetValue(out ExplorerViewDragPending value)
        {
            if (tag == TagPending && viewId is not null)
            {
                value = new ExplorerViewDragPending(viewId, pointerId, start);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetValue(out ExplorerViewDragActive value)
        {
            if (tag == TagActive && viewId is not null)
            {
                value = new ExplorerViewDragActive(viewId, pointerId, start);
                return true;
            }

            value = default;
            return false;
        }
    }

    private readonly State<string[]> explorerViewOrder = new(
    [
        ExplorerOutlineViewId,
        ExplorerTimelineViewId,
    ]);

    private readonly State<ExplorerViewDropTarget?> explorerViewDropTarget = new((ExplorerViewDropTarget?)null);
    private readonly State<string?> explorerViewDragSource = new((string?)null);
    private ExplorerViewPointerDragState explorerViewDrag;
    private string? suppressedExplorerViewClickId;
    private long suppressedExplorerViewClickTick;

    private static string GetExplorerExtensionViewId(string extensionViewId) =>
        ExplorerExtensionViewIdPrefix + extensionViewId;

    internal static Div? BuildExplorerViewDropOverlayOnUi(bool dropBefore, bool dropAfter)
    {
        if (!dropBefore && !dropAfter)
            return null;

        return new Div
        {
            Class = dropBefore
                ? "wb-explorer-view-drop-overlay wb-explorer-view-drop-overlay-before"
                : "wb-explorer-view-drop-overlay wb-explorer-view-drop-overlay-after",
        };
    }

    private string[] GetOrderedExplorerAccordionViewIdsOnUi(
        IReadOnlyList<ResolvedExtensionViewDescriptor> extensionViews)
    {
        var current = explorerViewOrder.Value;
        var emitted = new HashSet<string>(current.Length + extensionViews.Count + 2, StringComparer.Ordinal);
        var ordered = new List<string>(current.Length + extensionViews.Count + 2);
        for (int i = 0; i < current.Length; i++)
        {
            string id = current[i];
            if (IsExplorerAccordionViewLiveOnUi(id, extensionViews) && emitted.Add(id))
                ordered.Add(id);
        }

        AddIfMissing(ExplorerOutlineViewId);
        AddIfMissing(ExplorerTimelineViewId);
        for (int i = 0; i < extensionViews.Count; i++)
            AddIfMissing(GetExplorerExtensionViewId(extensionViews[i].ViewId));

        return [.. ordered];

        void AddIfMissing(string id)
        {
            if (emitted.Add(id) && IsExplorerAccordionViewLiveOnUi(id, extensionViews))
                ordered.Add(id);
        }
    }

    private static bool IsExplorerAccordionViewLiveOnUi(
        string id,
        IReadOnlyList<ResolvedExtensionViewDescriptor> extensionViews)
    {
        if (string.Equals(id, ExplorerOutlineViewId, StringComparison.Ordinal) ||
            string.Equals(id, ExplorerTimelineViewId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!id.StartsWith(ExplorerExtensionViewIdPrefix, StringComparison.Ordinal))
            return false;

        ReadOnlySpan<char> extensionViewId = id.AsSpan(ExplorerExtensionViewIdPrefix.Length);
        for (int i = 0; i < extensionViews.Count; i++)
        {
            if (extensionViewId.SequenceEqual(extensionViews[i].ViewId))
                return true;
        }

        return false;
    }

    internal bool IsExplorerViewDragSourceOnUi(string viewId) =>
        string.Equals(explorerViewDragSource.Value, viewId, StringComparison.Ordinal);

    internal bool TryGetExplorerViewDropTargetOnUi(string viewId, out bool insertAfter)
    {
        if (explorerViewDropTarget.Value is { } target &&
            string.Equals(target.TargetViewId, viewId, StringComparison.Ordinal))
        {
            insertAfter = target.InsertAfter;
            return true;
        }

        insertAfter = false;
        return false;
    }

    internal void StartExplorerViewDragOnUi(string viewId, PointerEvent e)
    {
        if (e.Button != PointerButtons.Left || busy.Peek() ||
            string.IsNullOrWhiteSpace(viewId))
        {
            return;
        }

        suppressedExplorerViewClickId = null;
        suppressedExplorerViewClickTick = 0;
        explorerViewDrag = new ExplorerViewDragPending(viewId, e.PointerId, e.Position);
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    internal void MoveExplorerViewDragOnUi(PointerEvent e)
    {
        switch (explorerViewDrag)
        {
            case ExplorerViewDragPending pending:
                if (pending.PointerId != e.PointerId)
                    return;

                double dx = e.Position.X - pending.Start.X;
                double dy = e.Position.Y - pending.Start.Y;
                if (dx * dx + dy * dy < ExplorerViewDragActivationThresholdSquaredPx)
                    return;

                explorerViewDrag = new ExplorerViewDragActive(pending.ViewId, pending.PointerId, pending.Start);
                explorerViewDragSource.Value = pending.ViewId;
                break;

            case ExplorerViewDragActive active:
                if (active.PointerId != e.PointerId)
                    return;
                break;

            default:
                return;
        }

        var target = ResolveExplorerViewDropTargetOnUi(e.Position);
        var current = explorerViewDropTarget.Value;
        if (current != target)
            explorerViewDropTarget.Value = target;
    }

    internal void EndExplorerViewDragOnUi(PointerEvent e, bool cancel)
    {
        string? sourceViewId = null;
        bool wasActivated = false;

        switch (explorerViewDrag)
        {
            case ExplorerViewDragPending pending:
                if (pending.PointerId != e.PointerId)
                    return;
                break;

            case ExplorerViewDragActive active:
                if (active.PointerId != e.PointerId)
                    return;
                sourceViewId = active.ViewId;
                wasActivated = true;
                break;

            default:
                return;
        }

        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        explorerViewDrag = default;
        explorerViewDragSource.Value = null;

        ExplorerViewDropTarget? finalTarget = wasActivated && !cancel
            ? ResolveExplorerViewDropTargetOnUi(e.Position)
            : null;

        if (explorerViewDropTarget.Value is not null)
            explorerViewDropTarget.Value = null;

        if (!wasActivated || sourceViewId is null)
            return;

        // A completed drag must not also collapse or expand the section through the click synthesized on release.
        suppressedExplorerViewClickId = sourceViewId;
        suppressedExplorerViewClickTick = Environment.TickCount64;

        if (finalTarget is { } target)
            ReorderExplorerAccordionViewOnUi(sourceViewId, target);
    }

    internal bool HandleExplorerViewHeaderClickOnUi(string viewId, Action toggleAction)
    {
        ArgumentNullException.ThrowIfNull(toggleAction);

        if (string.Equals(suppressedExplorerViewClickId, viewId, StringComparison.Ordinal) &&
            Environment.TickCount64 - suppressedExplorerViewClickTick <= ExplorerViewDragClickSuppressWindowMs)
        {
            suppressedExplorerViewClickId = null;
            suppressedExplorerViewClickTick = 0;
            return false;
        }

        suppressedExplorerViewClickId = null;
        suppressedExplorerViewClickTick = 0;
        toggleAction();
        return true;
    }

    private ExplorerViewDropTarget? ResolveExplorerViewDropTargetOnUi(Point point)
    {
        Element? hit = Root?.Input.HitTester?.HitTest(point);
        string? targetId = null;
        Element? targetElement = null;
        bool insideExplorerViewStack = false;

        for (Element? current = hit; current is not null; current = current.Parent)
        {
            if (targetId is null)
            {
                string? candidateId = current.GetAttribute("data-explorer-view-id");
                if (!string.IsNullOrEmpty(candidateId))
                {
                    targetId = candidateId;
                    targetElement = current;
                }
            }

            if (targetId is not null &&
                string.Equals(current.GetAttribute("data-slot"), "explorer-view-stack", StringComparison.Ordinal))
            {
                insideExplorerViewStack = true;
                break;
            }
        }

        if (!insideExplorerViewStack || targetId is null || targetElement is null)
            return null;

        if (explorerViewDrag is ExplorerViewDragActive active &&
            string.Equals(active.ViewId, targetId, StringComparison.Ordinal))
        {
            return null;
        }

        var rect = targetElement.GetBoundingClientRect();
        if (rect.Width <= 0 || rect.Height <= 0)
            return null;

        return new ExplorerViewDropTarget(targetId, point.Y >= rect.Y + rect.Height * 0.5);
    }

    private void ReorderExplorerAccordionViewOnUi(string sourceViewId, ExplorerViewDropTarget target)
    {
        if (string.Equals(sourceViewId, target.TargetViewId, StringComparison.Ordinal))
            return;

        var extensionViews = GetContributedExplorerViewsOnUi();
        var ordered = GetOrderedExplorerAccordionViewIdsOnUi(extensionViews);
        int sourceIndex = Array.IndexOf(ordered, sourceViewId);
        if (sourceIndex < 0 || Array.IndexOf(ordered, target.TargetViewId) < 0)
            return;

        List<string> reordered = [with(capacity: ordered.Length), .. ordered];
        reordered.RemoveAt(sourceIndex);
        int targetIndex = reordered.IndexOf(target.TargetViewId);
        if (targetIndex < 0)
            return;

        int insertIndex = target.InsertAfter ? targetIndex + 1 : targetIndex;
        if (insertIndex != sourceIndex)
        {
            reordered.Insert(insertIndex, sourceViewId);
            explorerViewOrder.Value = [.. reordered];
        }
    }
}
