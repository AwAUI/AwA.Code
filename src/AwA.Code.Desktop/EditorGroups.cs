using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Horizontal drop target inside an editor group's tab strip during tab drag-to-reorder.
/// </summary>
internal readonly record struct TabReorderTarget(
    EditorGroup Group,
    EditorTab TargetTab,
    bool InsertAfter);

public sealed partial class Workbench
{
    private const double TabStripHitHeightPx = 36.0;
    private const double TabDragActivationThresholdPx = 5.0;

    private enum Edge { Left, Right, Top, Bottom, Center }
    private sealed record DropTarget(EditorGroup Group, Edge Edge);

    /// <summary>
    /// Zero-boxing C# 15 union for high-frequency pointer-move hover resolution during tab drag:
    /// distinguishes intra-strip horizontal <see cref="TabReorderTarget"/> from group-level
    /// split/move <see cref="DropTarget"/> with zero heap boxing.
    /// </summary>
    [Union]
    private readonly struct EditorDragHoverState : IUnion
    {
        private const byte TagNone = 0;
        private const byte TagReorder = 1;
        private const byte TagDrop = 2;

        private readonly byte tag;
        private readonly TabReorderTarget reorderTarget;
        private readonly DropTarget? dropTarget;

        public EditorDragHoverState(TabReorderTarget target)
        {
            tag = TagReorder;
            reorderTarget = target;
            dropTarget = null;
        }

        public EditorDragHoverState(DropTarget target)
        {
            tag = TagDrop;
            reorderTarget = default;
            dropTarget = target;
        }

        public object? Value => tag switch
        {
            TagReorder => reorderTarget,
            TagDrop => dropTarget,
            _ => null,
        };

        public bool HasValue => tag != TagNone;

        public bool TryGetValue(out TabReorderTarget value)
        {
            value = reorderTarget;
            return tag == TagReorder;
        }

        public bool TryGetValue(out DropTarget value)
        {
            if (tag == TagDrop && dropTarget is not null)
            {
                value = dropTarget;
                return true;
            }
            value = null!;
            return false;
        }
    }

    private readonly State<bool> stacked = new(false);
    private readonly State<double> fraction = new(0.5);
    private readonly State<DropTarget?> drop = new((DropTarget?)null);
    private readonly State<TabReorderTarget?> tabReorderDrop = new((TabReorderTarget?)null);
    private readonly Dictionary<EditorTab, Ref<Element>> tabElementRefs = new(ReferenceEqualityComparer.Instance);
    private readonly Ref<Element> grid = new();
    private (EditorTab Tab, long Id, Point Start)? drag;

    internal State<TabReorderTarget?> TabReorderDropState => tabReorderDrop;

    partial void QueryTabPinnedForOrderOnUi(EditorTab tab, ref bool isPinned);

    internal Ref<Element> GetOrCreateTabElementRefOnUi(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);

        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(tabElementRefs, tab, out bool exists);
        if (!exists || slot is null)
        {
            slot = new Ref<Element>();
            var liveCount = tabs.Peek().Length;
            if (tabElementRefs.Count > Math.Max(16, liveCount + 8))
                PruneDisposedTabElementRefsOnUi();
        }
        return slot;
    }

    internal void RegisterTabElementRefOnUi(EditorTab tab, Ref<Element> elRef)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(elRef);

        tabElementRefs[tab] = elRef;

        var liveCount = tabs.Peek().Length;
        if (tabElementRefs.Count > Math.Max(16, liveCount + 8))
            PruneDisposedTabElementRefsOnUi();
    }

    internal void UnregisterTabElementRefOnUi(EditorTab tab)
    {
        if (tab is null)
            return;

        tabElementRefs.Remove(tab);
        if (tabReorderDrop.Peek() is { } active && ReferenceEquals(active.TargetTab, tab))
            tabReorderDrop.Value = null;
    }

    private void PruneDisposedTabElementRefsOnUi()
    {
        if (tabElementRefs.Count == 0)
            return;

        var liveTabs = tabs.Peek();
        if (liveTabs.Length == 0)
        {
            tabElementRefs.Clear();
            return;
        }

        HashSet<EditorTab> liveSet = [with(liveTabs.Length, ReferenceEqualityComparer.Instance), .. liveTabs];
        List<EditorTab>? stale = null;
        foreach (var entry in tabElementRefs)
        {
            if (entry.Key.Session.IsDisposed || !liveSet.Contains(entry.Key))
                (stale ??= [with(capacity: 8)]).Add(entry.Key);
        }

        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
                tabElementRefs.Remove(stale[i]);
        }
    }

    internal bool ReorderTabInGroupOnUi(EditorTab dragged, EditorTab target, bool insertAfter)
    {
        if (dragged is null || target is null || ReferenceEquals(dragged, target))
            return false;
        if (busy.Peek() || dragged.Session.IsDisposed || target.Session.IsDisposed)
            return false;

        var group = dragged.Group;
        if (!ReferenceEquals(group, target.Group))
            return false;

        bool draggedPinned = false;
        QueryTabPinnedForOrderOnUi(dragged, ref draggedPinned);
        bool targetPinned = false;
        QueryTabPinnedForOrderOnUi(target, ref targetPinned);
        if (draggedPinned != targetPinned)
            return false;

        var allTabs = tabs.Peek();
        if (allTabs.Length < 2)
            return false;

        List<EditorTab> originalGroupTabs = [with(capacity: allTabs.Length)];
        List<EditorTab> pinnedTabs = [with(capacity: allTabs.Length)];
        List<EditorTab> unpinnedTabs = [with(capacity: allTabs.Length)];

        for (int i = 0; i < allTabs.Length; i++)
        {
            var candidate = allTabs[i];
            if (!ReferenceEquals(candidate.Group, group))
                continue;

            originalGroupTabs.Add(candidate);
            bool candidatePinned = false;
            QueryTabPinnedForOrderOnUi(candidate, ref candidatePinned);
            if (candidatePinned)
                pinnedTabs.Add(candidate);
            else
                unpinnedTabs.Add(candidate);
        }

        var partition = draggedPinned ? pinnedTabs : unpinnedTabs;
        int oldIndex = IndexOfTab(partition, dragged);
        int targetIndex = IndexOfTab(partition, target);
        if (oldIndex < 0 || targetIndex < 0)
            return false;

        partition.RemoveAt(oldIndex);
        if (oldIndex < targetIndex)
            targetIndex--;

        int insertIndex = Math.Clamp(insertAfter ? targetIndex + 1 : targetIndex, 0, partition.Count);
        partition.Insert(insertIndex, dragged);

        List<EditorTab> reorderedGroupTabs = [with(capacity: originalGroupTabs.Count), .. pinnedTabs, .. unpinnedTabs];

        bool changed = false;
        for (int i = 0; i < originalGroupTabs.Count; i++)
        {
            if (!ReferenceEquals(originalGroupTabs[i], reorderedGroupTabs[i]))
            {
                changed = true;
                break;
            }
        }

        if (!changed)
            return false;

        List<EditorTab> nextTabs = [with(capacity: allTabs.Length)];
        int groupCursor = 0;
        for (int i = 0; i < allTabs.Length; i++)
        {
            var t = allTabs[i];
            nextTabs.Add(ReferenceEquals(t.Group, group) ? reorderedGroupTabs[groupCursor++] : t);
        }

        tabs.Value = [.. nextTabs];
        SyncLayoutTreeWithLegacyGroupsOnUi();
        extensions.NotifyWorkbenchLayoutChanged();
        return true;
    }

    private void Split(EditorTab tab, Edge edge, bool move = false) =>
        SplitTabNestedOnUi(tab, edge, move);

    private void SelectGroup(EditorGroup group)
    {
        if (group.Selected.Peek() is { } tab && tab != current.Peek())
        {
            comparison.Value = null;
            current.Value = tab;
            TrimInactiveEditorCachesOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
        }
    }

    private void StartDrag(EditorTab tab, PointerEvent e)
    {
        if (e.Button != PointerButtons.Left || busy.Peek()) return;
        PruneDisposedTabElementRefsOnUi();
        drag = (tab, e.PointerId, e.Position);
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private EditorDragHoverState ResolveDragHoverStateOnUi(Point point, EditorTab draggedTab)
    {
        var liveGroups = groups.Peek();
        for (int g = 0; g < liveGroups.Length; g++)
        {
            var group = liveGroups[g];
            if (group.Bounds.Current is not { } el)
                continue;

            var box = el.GetBoundingClientRect();
            var x = (point.X - box.X) / Math.Max(1, box.Width);
            var y = (point.Y - box.Y) / Math.Max(1, box.Height);
            if (x < 0 || x > 1 || y < 0 || y > 1)
                continue;

            if (point.Y < box.Y + TabStripHitHeightPx)
            {
                return ReferenceEquals(group, draggedTab.Group)
                    ? ResolveTabReorderHoverOnUi(group, draggedTab, point)
                    : default;
            }

            if (x < .25) return new DropTarget(group, Edge.Left);
            if (x > .75) return new DropTarget(group, Edge.Right);
            if (y < .25) return new DropTarget(group, Edge.Top);
            if (y > .75) return new DropTarget(group, Edge.Bottom);
            return ReferenceEquals(group, draggedTab.Group) ? default(EditorDragHoverState) : new DropTarget(group, Edge.Center);
        }

        return default;
    }

    private EditorDragHoverState ResolveTabReorderHoverOnUi(EditorGroup group, EditorTab draggedTab, Point point)
    {
        if (tabElementRefs.Count == 0)
            return default;

        var allTabs = tabs.Peek();
        if (allTabs.Length < 2)
            return default;

        bool draggedPinned = false;
        QueryTabPinnedForOrderOnUi(draggedTab, ref draggedPinned);

        EditorTab? firstTab = null;
        float firstX = float.MaxValue;
        EditorTab? lastTab = null;
        float lastRight = float.MinValue;
        EditorTab? nearestTab = null;
        bool nearestInsertAfter = false;
        float nearestDistance = float.MaxValue;

        for (int i = 0; i < allTabs.Length; i++)
        {
            var candidate = allTabs[i];
            if (!ReferenceEquals(candidate.Group, group) || candidate.Session.IsDisposed)
                continue;

            bool candidatePinned = false;
            QueryTabPinnedForOrderOnUi(candidate, ref candidatePinned);
            if (candidatePinned != draggedPinned)
                continue;

            if (!tabElementRefs.TryGetValue(candidate, out var tabRef) ||
                tabRef.Current is not { IsAttached: true } tabEl)
            {
                continue;
            }

            var rect = tabEl.GetBoundingClientRect();
            if (rect.Width <= 0 || rect.Height <= 0)
                continue;

            float rectRight = rect.X + rect.Width;
            if (rect.X < firstX)
            {
                firstX = rect.X;
                firstTab = candidate;
            }
            if (rectRight > lastRight)
            {
                lastRight = rectRight;
                lastTab = candidate;
            }

            if (point.X >= rect.X && point.X <= rectRight)
            {
                if (ReferenceEquals(candidate, draggedTab))
                    return default;

                bool insertAfter = point.X >= rect.X + rect.Width * 0.5f;
                return WouldReorderChangeOrderOnUi(allTabs, group, draggedTab, candidate, insertAfter, draggedPinned)
                    ? new TabReorderTarget(group, candidate, insertAfter)
                    : default;
            }

            float mid = rect.X + rect.Width * 0.5f;
            float dist = Math.Abs(point.X - mid);
            if (dist < nearestDistance)
            {
                nearestDistance = dist;
                nearestTab = candidate;
                nearestInsertAfter = point.X >= mid;
            }
        }

        if (firstTab is null || lastTab is null)
            return default;

        if (point.X < firstX)
        {
            return !ReferenceEquals(firstTab, draggedTab) &&
                   WouldReorderChangeOrderOnUi(allTabs, group, draggedTab, firstTab, insertAfter: false, draggedPinned)
                ? new TabReorderTarget(group, firstTab, InsertAfter: false)
                : default;
        }

        if (point.X > lastRight)
        {
            return !ReferenceEquals(lastTab, draggedTab) &&
                   WouldReorderChangeOrderOnUi(allTabs, group, draggedTab, lastTab, insertAfter: true, draggedPinned)
                ? new TabReorderTarget(group, lastTab, InsertAfter: true)
                : default;
        }

        if (nearestTab is not null &&
            !ReferenceEquals(nearestTab, draggedTab) &&
            WouldReorderChangeOrderOnUi(allTabs, group, draggedTab, nearestTab, nearestInsertAfter, draggedPinned))
        {
            return new TabReorderTarget(group, nearestTab, nearestInsertAfter);
        }

        return default;
    }

    private bool WouldReorderChangeOrderOnUi(
        EditorTab[] allTabs,
        EditorGroup group,
        EditorTab dragged,
        EditorTab target,
        bool insertAfter,
        bool partitionPinned)
    {
        int oldIndex = -1;
        int targetIndex = -1;
        int partitionCount = 0;

        for (int i = 0; i < allTabs.Length; i++)
        {
            var candidate = allTabs[i];
            if (!ReferenceEquals(candidate.Group, group))
                continue;

            bool candidatePinned = false;
            QueryTabPinnedForOrderOnUi(candidate, ref candidatePinned);
            if (candidatePinned != partitionPinned)
                continue;

            if (ReferenceEquals(candidate, dragged))
                oldIndex = partitionCount;
            else if (ReferenceEquals(candidate, target))
                targetIndex = partitionCount;

            partitionCount++;
        }

        if (oldIndex < 0 || targetIndex < 0)
            return false;

        int adjustedTarget = oldIndex < targetIndex ? targetIndex - 1 : targetIndex;
        int insertIndex = Math.Clamp(insertAfter ? adjustedTarget + 1 : adjustedTarget, 0, partitionCount - 1);
        return insertIndex != oldIndex;
    }

    private void DragTab(PointerEvent e)
    {
        if (drag is not { } state || state.Id != e.PointerId) return;
        if (Math.Abs(state.Start.X - e.Position.X) + Math.Abs(state.Start.Y - e.Position.Y) < TabDragActivationThresholdPx) return;

        var hover = ResolveDragHoverStateOnUi(e.Position, state.Tab);
        switch (hover)
        {
            case TabReorderTarget reorder:
                if (drop.Peek() is not null)
                    drop.Value = null;
                if (tabReorderDrop.Peek() != reorder)
                    tabReorderDrop.Value = reorder;
                break;

            case DropTarget groupDrop:
                if (tabReorderDrop.Peek() is not null)
                    tabReorderDrop.Value = null;
                if (!Equals(drop.Peek(), groupDrop))
                    drop.Value = groupDrop;
                break;

            case null:
                if (drop.Peek() is not null)
                    drop.Value = null;
                if (tabReorderDrop.Peek() is not null)
                    tabReorderDrop.Value = null;
                break;
        }
    }

    private void EndDrag(PointerEvent e, bool cancel)
    {
        if (drag is not { } state || state.Id != e.PointerId) return;

        bool hadActiveTarget = drop.Peek() is not null || tabReorderDrop.Peek() is not null;
        EditorDragHoverState finalHover = !cancel && hadActiveTarget
            ? ResolveDragHoverStateOnUi(e.Position, state.Tab)
            : default;

        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        drag = null;
        if (drop.Peek() is not null)
            drop.Value = null;
        if (tabReorderDrop.Peek() is not null)
            tabReorderDrop.Value = null;

        var liveTabs = tabs.Peek();
        if (busy.Peek() || !ContainsTab(liveTabs, state.Tab) || state.Tab.Session.IsDisposed)
            return;

        switch (finalHover)
        {
            case TabReorderTarget reorder:
                ReorderTabInGroupOnUi(state.Tab, reorder.TargetTab, reorder.InsertAfter);
                break;

            case DropTarget target:
                if (target.Edge != Edge.Center)
                {
                    if (TryConvertEdge(target.Edge, out var dropEdge))
                        SplitTabNestedOnUi(state.Tab, target.Group, dropEdge, move: true);
                }
                else
                {
                    var viewState = state.Tab.CaptureViewState();
                    bool existedInTarget = HasSessionInGroup(liveTabs, state.Tab.Session, target.Group);
                    // Acquire target group view/lease before releasing source tab.
                    var destination = ShowSessionInGroupCore(state.Tab.Session, target.Group);
                    if (!existedInTarget)
                        destination.RestoreViewState(viewState);
                    CloseTabCore(state.Tab);
                }
                break;

            case null:
                break;
        }
    }

    private static bool ContainsTab(EditorTab[] allTabs, EditorTab tab)
    {
        for (int i = 0; i < allTabs.Length; i++)
        {
            if (ReferenceEquals(allTabs[i], tab))
                return true;
        }
        return false;
    }

    private static bool HasSessionInGroup(EditorTab[] allTabs, EditorSession session, EditorGroup group)
    {
        for (int i = 0; i < allTabs.Length; i++)
        {
            var t = allTabs[i];
            if (ReferenceEquals(t.Session, session) && ReferenceEquals(t.Group, group))
                return true;
        }
        return false;
    }

    private static int IndexOfTab(List<EditorTab> list, EditorTab tab)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], tab))
                return i;
        }
        return -1;
    }

    private Node Grid() => RenderNestedEditorGridOnUi();
}
