using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal const string ExplorerOpenEditorsSectionId = "openEditors";
    internal const string ExplorerOutlineViewId = "outline";
    internal const string ExplorerTimelineViewId = "timeline";
    internal const double MinExplorerSectionBodyHeight = 56;
    internal const double MaxExplorerSectionBodyHeight = 640;
    internal const double DefaultExplorerSectionResizeStartHeight = 160;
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

    private readonly Dictionary<string, double> explorerSectionBodyHeights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> explorerSectionBodyRefs = new(StringComparer.Ordinal);
    private readonly Ref<Element> explorerSplitRef = new();
    private readonly State<int> explorerSectionHeightRevision = new(0);
    private readonly State<string?> activeExplorerResizeSectionId = new((string?)null);
    private long? explorerSectionResizePointer;
    private string? explorerSectionResizeTargetId;
    private bool explorerSectionResizeGrowsDown;
    private double explorerSectionResizeStartY;
    private double explorerSectionResizeStartHeight;

    internal Ref<Element> GetExplorerSectionBodyRef(string sectionId)
    {
        if (!explorerSectionBodyRefs.TryGetValue(sectionId, out var bodyRef))
        {
            bodyRef = new Ref<Element>();
            explorerSectionBodyRefs[sectionId] = bodyRef;
        }
        return bodyRef;
    }

    internal double? GetExplorerSectionBodyHeightOnUi(string sectionId)
    {
        _ = explorerSectionHeightRevision.Value;
        return explorerSectionBodyHeights.TryGetValue(sectionId, out var h) ? h : null;
    }

    internal double? PeekExplorerSectionBodyHeight(string sectionId) =>
        explorerSectionBodyHeights.TryGetValue(sectionId, out var h) ? h : null;

    internal void SetExplorerSectionBodyHeightOnUi(string sectionId, double? heightPx)
    {
        if (string.IsNullOrWhiteSpace(sectionId))
            return;

        if (!heightPx.HasValue)
        {
            if (explorerSectionBodyHeights.Remove(sectionId))
            {
                explorerSectionHeightRevision.Value = explorerSectionHeightRevision.Peek() + 1;
                ScheduleLayoutRecoverySave();
            }
            return;
        }

        double maxAllowed = ResolveMaxExplorerSectionBodyHeight();
        double clamped = Math.Clamp(Math.Round(heightPx.Value), MinExplorerSectionBodyHeight, maxAllowed);
        if (!explorerSectionBodyHeights.TryGetValue(sectionId, out var existing) || Math.Abs(existing - clamped) >= 0.5)
        {
            explorerSectionBodyHeights[sectionId] = clamped;
            explorerSectionHeightRevision.Value = explorerSectionHeightRevision.Peek() + 1;
            ScheduleLayoutRecoverySave();
        }
    }

    internal Dictionary<string, double>? CaptureExplorerSectionHeightsOnUi()
    {
        if (explorerSectionBodyHeights.Count == 0)
            return null;
        return new Dictionary<string, double>(explorerSectionBodyHeights, StringComparer.Ordinal);
    }

    internal void ApplyRestoredExplorerSectionHeightsOnUi(Dictionary<string, double>? savedHeights)
    {
        if (savedHeights is null || savedHeights.Count == 0)
            return;

        bool changed = false;
        foreach (var (sectionId, rawHeight) in savedHeights)
        {
            if (string.IsNullOrWhiteSpace(sectionId) || !double.IsFinite(rawHeight) || rawHeight <= 0)
                continue;
            double clamped = Math.Clamp(Math.Round(rawHeight), MinExplorerSectionBodyHeight, MaxExplorerSectionBodyHeight);
            if (!explorerSectionBodyHeights.TryGetValue(sectionId, out var existing) || Math.Abs(existing - clamped) >= 0.5)
            {
                explorerSectionBodyHeights[sectionId] = clamped;
                changed = true;
            }
        }

        if (changed)
            explorerSectionHeightRevision.Value = explorerSectionHeightRevision.Peek() + 1;
    }

    internal Div BuildExplorerSectionSashOnUi(string sectionId, bool growsDown)
    {
        bool dragging = string.Equals(activeExplorerResizeSectionId.Value, sectionId, StringComparison.Ordinal);
        string capturedSectionId = sectionId;
        bool capturedGrowsDown = growsDown;

        // CRITICAL: Never set role="separator" so editor split sash queries remain unique.
        var sash = new Div
        {
            Key = "explorer-sash:" + sectionId,
            Class = dragging
                ? "wb-sash wb-explorer-section-sash wb-explorer-section-sash-active"
                : "wb-sash wb-explorer-section-sash",
            OnPointerDown = e => StartExplorerSectionResizeOnUi(e, capturedSectionId, capturedGrowsDown),
            OnPointerMove = MoveExplorerSectionResizeOnUi,
            OnPointerUp = EndExplorerSectionResizeOnUi,
            OnPointerCancel = EndExplorerSectionResizeOnUi,
            OnDoubleClick = _ => SetExplorerSectionBodyHeightOnUi(capturedSectionId, null),
        };
        sash.Attributes["data-slot"] = "explorer-section-sash";
        sash.Attributes["data-explorer-sash-target"] = sectionId;
        sash.Attributes["data-grows-down"] = growsDown ? "true" : "false";
        sash.Attributes["aria-orientation"] = "horizontal";
        return sash;
    }

    private void StartExplorerSectionResizeOnUi(PointerEvent e, string sectionId, bool growsDown)
    {
        if (e.Button != PointerButtons.Left)
            return;

        e.StopPropagation();
        e.PreventDefault();

        double startHeight = DefaultExplorerSectionResizeStartHeight;
        if (explorerSectionBodyRefs.TryGetValue(sectionId, out var bodyRef) &&
            bodyRef.Current is { } bodyEl &&
            bodyEl.GetBoundingClientRect().Height > 0)
        {
            startHeight = bodyEl.GetBoundingClientRect().Height;
        }
        else if (explorerSectionBodyHeights.TryGetValue(sectionId, out var storedHeight))
        {
            startHeight = storedHeight;
        }

        explorerSectionResizePointer = e.PointerId;
        explorerSectionResizeTargetId = sectionId;
        explorerSectionResizeGrowsDown = growsDown;
        explorerSectionResizeStartY = e.Position.Y;
        explorerSectionResizeStartHeight = startHeight;
        activeExplorerResizeSectionId.Value = sectionId;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void MoveExplorerSectionResizeOnUi(PointerEvent e)
    {
        if (explorerSectionResizePointer != e.PointerId || explorerSectionResizeTargetId is not { } targetId)
            return;

        double deltaY = explorerSectionResizeGrowsDown
            ? e.Position.Y - explorerSectionResizeStartY
            : explorerSectionResizeStartY - e.Position.Y;
        double maxAllowed = ResolveMaxExplorerSectionBodyHeight();
        double nextHeight = Math.Clamp(
            Math.Round(explorerSectionResizeStartHeight + deltaY),
            MinExplorerSectionBodyHeight,
            maxAllowed);

        if (!explorerSectionBodyHeights.TryGetValue(targetId, out var existing) || Math.Abs(existing - nextHeight) >= 0.5)
        {
            explorerSectionBodyHeights[targetId] = nextHeight;
            explorerSectionHeightRevision.Value = explorerSectionHeightRevision.Peek() + 1;
        }
    }

    private void EndExplorerSectionResizeOnUi(PointerEvent e)
    {
        if (explorerSectionResizePointer != e.PointerId)
            return;

        explorerSectionResizePointer = null;
        explorerSectionResizeTargetId = null;
        activeExplorerResizeSectionId.Value = null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        ScheduleLayoutRecoverySave();
    }

    private double ResolveMaxExplorerSectionBodyHeight()
    {
        if (explorerSplitRef.Current is { } splitEl)
        {
            var rect = splitEl.GetBoundingClientRect();
            if (rect.Height > MinExplorerSectionBodyHeight + 120)
                return Math.Clamp(Math.Round(rect.Height - 120), MinExplorerSectionBodyHeight, MaxExplorerSectionBodyHeight);
        }
        return MaxExplorerSectionBodyHeight;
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
