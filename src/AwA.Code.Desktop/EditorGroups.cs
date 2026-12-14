using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private enum Edge { Left, Right, Top, Bottom, Center }
    private sealed record DropTarget(EditorGroup Group, Edge Edge);
    private readonly State<bool> stacked = new(false);
    private readonly State<double> fraction = new(0.5);
    private readonly State<DropTarget?> drop = new((DropTarget?)null);
    private readonly Ref<Element> grid = new();
    private (EditorTab Tab, long Id, Point Start)? drag;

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
        drag = (tab, e.PointerId, e.Position);
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private DropTarget? Destination(Point point)
    {
        foreach (var group in groups.Peek())
        {
            if (group.Bounds.Current is not { } el) continue;
            var box = el.GetBoundingClientRect();
            var x = (point.X - box.X) / Math.Max(1, box.Width);
            var y = (point.Y - box.Y) / Math.Max(1, box.Height);
            if (x < 0 || x > 1 || y < 0 || y > 1) continue;
            if (point.Y < box.Y + 35) return null;
            if (x < .25) return new(group, Edge.Left);
            if (x > .75) return new(group, Edge.Right);
            if (y < .25) return new(group, Edge.Top);
            if (y > .75) return new(group, Edge.Bottom);
            return group == drag?.Tab.Group ? null : new(group, Edge.Center);
        }
        return null;
    }

    private void DragTab(PointerEvent e)
    {
        if (drag is not { } state || state.Id != e.PointerId) return;
        if (Math.Abs(state.Start.X - e.Position.X) + Math.Abs(state.Start.Y - e.Position.Y) < 5) return;
        drop.Value = Destination(e.Position);
    }

    private void EndDrag(PointerEvent e, bool cancel)
    {
        if (drag is not { } state || state.Id != e.PointerId) return;
        var target = drop.Peek() is not null && !cancel ? Destination(e.Position) : null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        drag = null;
        drop.Value = null;
        if (target is null || busy.Peek() || !tabs.Peek().Contains(state.Tab) || state.Tab.Session.IsDisposed) return;
        if (target.Edge != Edge.Center)
        {
            if (TryConvertEdge(target.Edge, out var dropEdge))
                SplitTabNestedOnUi(state.Tab, target.Group, dropEdge, move: true);
        }
        else
        {
            var viewState = state.Tab.CaptureViewState();
            bool existedInTarget = tabs.Peek().Any(t => t.Session == state.Tab.Session && t.Group == target.Group);
            // Acquire target group view/lease before releasing source tab.
            var destination = ShowSessionInGroupCore(state.Tab.Session, target.Group);
            if (!existedInTarget)
                destination.RestoreViewState(viewState);
            CloseTabCore(state.Tab);
        }
    }

    private Node Grid() => RenderNestedEditorGridOnUi();
}
