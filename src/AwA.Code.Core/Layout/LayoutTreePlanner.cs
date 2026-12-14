using System.Collections.Immutable;

namespace AwA.Code.Core.Layout;

public closed record class LayoutOperation
{
    private protected LayoutOperation()
    {
    }
}

public sealed record class OpenInputOperation(
    EditorInputRef Input,
    string? TargetGroupId = null,
    bool AsPreview = false,
    bool Activate = true,
    bool PinIfExisting = false,
    bool IsCurrentPreviewDirty = false,
    EditorViewSnapshot? InitialViewState = null,
    int? InsertIndex = null,
    string? RequestedViewId = null) : LayoutOperation;

public sealed record class PinViewOperation(string ViewId) : LayoutOperation;

public sealed record class SelectViewOperation(string ViewId, bool FocusGroup = true) : LayoutOperation;

public sealed record class FocusGroupOperation(string GroupId) : LayoutOperation;

public sealed record class ToggleMaximizeGroupOperation(string? GroupId = null) : LayoutOperation;

public sealed record class UpdateViewStateOperation(string ViewId, EditorViewSnapshot ViewState) : LayoutOperation;

public sealed record class SplitGroupOperation(
    string SourceViewId,
    string TargetGroupId,
    LayoutDropEdge Edge,
    bool Move = false,
    string? RequestedGroupId = null,
    string? RequestedSplitId = null,
    string? RequestedViewId = null) : LayoutOperation;

public sealed record class ReorderViewInGroupOperation(
    string GroupId,
    string ViewId,
    int TargetIndex) : LayoutOperation;

public sealed record class MoveViewToGroupOperation(
    string ViewId,
    string TargetGroupId,
    int? TargetIndex = null) : LayoutOperation;

public sealed record class CloseViewOperation(string ViewId) : LayoutOperation;

public sealed record class CloseGroupOperation(string GroupId) : LayoutOperation;

public sealed record class ResizeSplitOperation(string SplitId, double NewShare) : LayoutOperation;

public sealed record class EqualizeSplitOperation(string SplitId) : LayoutOperation;

public sealed record LayoutPlanEffects
{
    public string? CreatedGroupId { get; init; }
    public string? CreatedSplitId { get; init; }
    public string? CreatedViewId { get; init; }
    public string? ActivatedGroupId { get; init; }
    public string? ActivatedViewId { get; init; }
    public IReadOnlyList<string> ClosedGroupIds { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyList<string> ClosedViewIds { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyList<string> ReplacedPreviewViewIds { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyList<string> AcquiredDocumentIds { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyList<string> ReleasedDocumentIds { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyList<string> LastReferenceDocuments { get; init; } = ImmutableArray<string>.Empty;
    public IReadOnlyDictionary<string, int> RemainingDocumentReferenceCounts { get; init; } =
        ImmutableDictionary<string, int>.Empty;
    public bool TreeStructureChanged { get; init; }
}

public sealed record LayoutPlanResult(
    bool IsAccepted,
    EditorGridState? NextState,
    LayoutPlanEffects? Effects,
    string? RejectionReason)
{
    public static LayoutPlanResult Accepted(EditorGridState nextState, LayoutPlanEffects effects) =>
        new(true, nextState, effects, null);

    public static LayoutPlanResult Rejected(string reason) =>
        new(false, null, null, reason);
}

/// <summary>
/// Pure-function immutable planner for binary-tree editor layout transitions.
/// </summary>
public sealed class LayoutTreePlanner
{
    public const int DefaultMaxDepth = 32;

    public static LayoutTreePlanner Default { get; } = new();

    public LayoutSizeOptions SizeOptions { get; }
    public int MaxDepth { get; }

    public LayoutTreePlanner(LayoutSizeOptions? sizeOptions = null, int maxDepth = DefaultMaxDepth)
    {
        SizeOptions = sizeOptions ?? LayoutSizeOptions.Default;
        SizeOptions.Validate();
        if (maxDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "MaxDepth must be at least 1.");
        MaxDepth = maxDepth;
    }

    public static LayoutPlanResult Plan(
        EditorGridState state,
        LayoutOperation operation,
        LayoutBounds? bounds = null) =>
        Default.PlanOperation(state, operation, bounds);

    public LayoutPlanResult PlanOperation(
        EditorGridState state,
        LayoutOperation operation,
        LayoutBounds? bounds = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(operation);

        return operation switch
        {
            OpenInputOperation op => PlanOpenInput(state, op),
            PinViewOperation op => PlanPinView(state, op),
            SelectViewOperation op => PlanSelectView(state, op),
            FocusGroupOperation op => PlanFocusGroup(state, op),
            ToggleMaximizeGroupOperation op => PlanToggleMaximizeGroup(state, op),
            UpdateViewStateOperation op => PlanUpdateViewState(state, op),
            SplitGroupOperation op => PlanSplitGroup(state, op, bounds),
            ReorderViewInGroupOperation op => PlanReorderViewInGroup(state, op),
            MoveViewToGroupOperation op => PlanMoveViewToGroup(state, op),
            CloseViewOperation op => PlanCloseView(state, op),
            CloseGroupOperation op => PlanCloseGroup(state, op),
            ResizeSplitOperation op => PlanResizeSplit(state, op, bounds),
            EqualizeSplitOperation op => PlanEqualizeSplit(state, op),
        };
    }

    private LayoutPlanResult PlanOpenInput(EditorGridState state, OpenInputOperation op)
    {
        if (op.Input is null || !op.Input.HasIdentity)
            return LayoutPlanResult.Rejected("Editor input must have a valid identity.");

        var targetGroupId = op.TargetGroupId ?? state.ActiveGroupId;
        if (!state.Groups.TryGetValue(targetGroupId, out var targetGroup))
            return LayoutPlanResult.Rejected($"Target group '{targetGroupId}' does not exist.");

        var groups = ToImmutableDictionary(state.Groups);
        var views = ToImmutableDictionary(state.Views);

        // Reuse existing matching input in the same group (always enforced for Text; also deduplicates matching Diff/Custom).
        EditorViewRecord? existingView = null;
        for (int i = 0; i < targetGroup.OrderedViewIds.Count; i++)
        {
            var candidateId = targetGroup.OrderedViewIds[i];
            if (views.TryGetValue(candidateId, out var candidate) && candidate.Input.Equals(op.Input))
            {
                existingView = candidate;
                break;
            }
        }

        if (existingView is not null)
        {
            bool shouldPin = !op.AsPreview || op.PinIfExisting;
            var updatedView = existingView with
            {
                IsPinned = existingView.IsPinned || shouldPin,
                ViewState = op.InitialViewState ?? existingView.ViewState,
            };
            views = views.SetItem(existingView.ViewId, updatedView);

            var previewId = targetGroup.PreviewViewId;
            if (updatedView.IsPinned && string.Equals(previewId, existingView.ViewId, StringComparison.Ordinal))
                previewId = null;

            var selectedId = op.Activate ? existingView.ViewId : (targetGroup.SelectedViewId ?? existingView.ViewId);
            var mru = op.Activate
                ? MoveToFrontOfMru(targetGroup.MruViewIds, existingView.ViewId, targetGroup.OrderedViewIds)
                : EnsureMruInvariant(targetGroup.MruViewIds, selectedId, targetGroup.OrderedViewIds);

            var updatedGroup = targetGroup with
            {
                SelectedViewId = selectedId,
                PreviewViewId = previewId,
                MruViewIds = mru,
            };
            groups = groups.SetItem(targetGroupId, updatedGroup);

            var nextActiveGroup = op.Activate ? targetGroupId : state.ActiveGroupId;
            var nextState = state with
            {
                Revision = state.Revision + 1,
                ActiveGroupId = nextActiveGroup,
                Groups = groups,
                Views = views,
            };

            return LayoutPlanResult.Accepted(nextState, new LayoutPlanEffects
            {
                ActivatedGroupId = op.Activate ? targetGroupId : null,
                ActivatedViewId = op.Activate ? existingView.ViewId : null,
            });
        }

        // Opening a new view in targetGroup.
        if (!TryResolveNewId(op.RequestedViewId, "v", views.Keys, out var newViewId, out var idError))
            return LayoutPlanResult.Rejected(idError!);

        List<string> ordered = [with(capacity: targetGroup.OrderedViewIds.Count + 1), .. targetGroup.OrderedViewIds];
        List<string> mruList = [with(capacity: targetGroup.MruViewIds.Count + 1), .. targetGroup.MruViewIds];
        string? nextPreviewId = targetGroup.PreviewViewId;
        List<string> closedViews = [];
        List<string> replacedPreviewViews = [];

        int? replaceIndex = null;
        if (op.AsPreview && targetGroup.PreviewViewId is not null)
        {
            int previewIdx = ordered.FindIndex(id => string.Equals(id, targetGroup.PreviewViewId, StringComparison.Ordinal));
            if (previewIdx >= 0)
            {
                if (!op.IsCurrentPreviewDirty)
                {
                    // Replace clean preview view in-place.
                    var oldPreviewId = ordered[previewIdx];
                    ordered.RemoveAt(previewIdx);
                    mruList.RemoveAll(id => string.Equals(id, oldPreviewId, StringComparison.Ordinal));
                    views = views.Remove(oldPreviewId);
                    closedViews.Add(oldPreviewId);
                    replacedPreviewViews.Add(oldPreviewId);
                    replaceIndex = previewIdx;
                }
                else
                {
                    // Never drop dirty preview content: auto-pin the dirty preview tab instead.
                    if (views.TryGetValue(targetGroup.PreviewViewId, out var dirtyPreview))
                        views = views.SetItem(dirtyPreview.ViewId, dirtyPreview with { IsPinned = true });
                    nextPreviewId = null;
                }
            }
            else
            {
                nextPreviewId = null;
            }
        }

        int insertAt;
        if (replaceIndex.HasValue)
        {
            insertAt = replaceIndex.Value;
        }
        else if (op.InsertIndex.HasValue)
        {
            if (op.InsertIndex.Value < 0 || op.InsertIndex.Value > ordered.Count)
                return LayoutPlanResult.Rejected($"InsertIndex {op.InsertIndex.Value} is out of range [0..{ordered.Count}].");
            insertAt = op.InsertIndex.Value;
        }
        else
        {
            insertAt = ordered.Count;
        }

        var createdView = new EditorViewRecord(
            ViewId: newViewId,
            Input: op.Input,
            IsPinned: !op.AsPreview,
            ViewState: op.InitialViewState);
        views = views.Add(newViewId, createdView);
        ordered.Insert(insertAt, newViewId);

        if (op.AsPreview)
            nextPreviewId = newViewId;

        string nextSelectedId;
        if (op.Activate || targetGroup.SelectedViewId is null || !ordered.Contains(targetGroup.SelectedViewId, StringComparer.Ordinal))
            nextSelectedId = newViewId;
        else
            nextSelectedId = targetGroup.SelectedViewId;

        var finalOrdered = ordered.ToImmutableArray();
        var finalMru = op.Activate || string.Equals(nextSelectedId, newViewId, StringComparison.Ordinal)
            ? MoveToFrontOfMru(mruList, nextSelectedId, finalOrdered)
            : EnsureMruInvariant(mruList, nextSelectedId, finalOrdered);

        groups = groups.SetItem(targetGroupId, targetGroup with
        {
            OrderedViewIds = finalOrdered,
            SelectedViewId = nextSelectedId,
            PreviewViewId = nextPreviewId,
            MruViewIds = finalMru,
        });

        var nextGrid = state with
        {
            Revision = state.Revision + 1,
            ActiveGroupId = op.Activate ? targetGroupId : state.ActiveGroupId,
            Groups = groups,
            Views = views,
        };

        var effects = BuildDocumentEffects(state, nextGrid, [newViewId], closedViews) with
        {
            CreatedViewId = newViewId,
            ActivatedGroupId = op.Activate ? targetGroupId : null,
            ActivatedViewId = op.Activate ? newViewId : null,
            ClosedViewIds = closedViews.ToImmutableArray(),
            ReplacedPreviewViewIds = replacedPreviewViews.ToImmutableArray(),
        };

        return LayoutPlanResult.Accepted(nextGrid, effects);
    }

    private LayoutPlanResult PlanPinView(EditorGridState state, PinViewOperation op)
    {
        if (!state.Views.TryGetValue(op.ViewId, out var view))
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not exist.");

        var group = state.FindGroupContainingView(op.ViewId);
        if (group is null)
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not belong to any group.");

        var views = ToImmutableDictionary(state.Views).SetItem(op.ViewId, view with { IsPinned = true });
        var groups = ToImmutableDictionary(state.Groups);
        if (string.Equals(group.PreviewViewId, op.ViewId, StringComparison.Ordinal))
        {
            groups = groups.SetItem(group.GroupId, group with { PreviewViewId = null });
        }

        var next = state with
        {
            Revision = state.Revision + 1,
            Groups = groups,
            Views = views,
        };

        return LayoutPlanResult.Accepted(next, new LayoutPlanEffects());
    }

    private LayoutPlanResult PlanSelectView(EditorGridState state, SelectViewOperation op)
    {
        if (!state.Views.ContainsKey(op.ViewId))
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not exist.");

        var group = state.FindGroupContainingView(op.ViewId);
        if (group is null)
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not belong to any group.");

        var mru = MoveToFrontOfMru(group.MruViewIds, op.ViewId, group.OrderedViewIds);
        var groups = ToImmutableDictionary(state.Groups).SetItem(
            group.GroupId,
            group with { SelectedViewId = op.ViewId, MruViewIds = mru });

        var next = state with
        {
            Revision = state.Revision + 1,
            ActiveGroupId = op.FocusGroup ? group.GroupId : state.ActiveGroupId,
            Groups = groups,
        };

        return LayoutPlanResult.Accepted(next, new LayoutPlanEffects
        {
            ActivatedGroupId = op.FocusGroup ? group.GroupId : null,
            ActivatedViewId = op.ViewId,
        });
    }

    private LayoutPlanResult PlanFocusGroup(EditorGridState state, FocusGroupOperation op)
    {
        if (!state.Groups.TryGetValue(op.GroupId, out var group))
            return LayoutPlanResult.Rejected($"Group '{op.GroupId}' does not exist.");

        string? selected = null;
        ImmutableArray<string> mru = ImmutableArray<string>.Empty;
        if (group.OrderedViewIds.Count > 0)
        {
            if (group.SelectedViewId is not null &&
                group.OrderedViewIds.Contains(group.SelectedViewId, StringComparer.Ordinal))
            {
                selected = group.SelectedViewId;
            }
            else
            {
                foreach (var candidate in group.MruViewIds)
                {
                    if (group.OrderedViewIds.Contains(candidate, StringComparer.Ordinal))
                    {
                        selected = candidate;
                        break;
                    }
                }
                selected ??= group.OrderedViewIds[0];
            }

            mru = MoveToFrontOfMru(group.MruViewIds, selected, group.OrderedViewIds);
        }

        var groups = ToImmutableDictionary(state.Groups).SetItem(
            group.GroupId,
            group with { SelectedViewId = selected, MruViewIds = mru });

        var next = state with
        {
            Revision = state.Revision + 1,
            ActiveGroupId = group.GroupId,
            Groups = groups,
        };

        return LayoutPlanResult.Accepted(next, new LayoutPlanEffects
        {
            ActivatedGroupId = group.GroupId,
            ActivatedViewId = selected,
        });
    }

    private LayoutPlanResult PlanToggleMaximizeGroup(EditorGridState state, ToggleMaximizeGroupOperation op)
    {
        var targetGroupId = op.GroupId ?? state.ActiveGroupId;
        if (!state.Groups.ContainsKey(targetGroupId))
            return LayoutPlanResult.Rejected($"Group '{targetGroupId}' does not exist.");

        bool unmaximize = string.Equals(state.MaximizedGroupId, targetGroupId, StringComparison.Ordinal);
        string? nextMaximized = unmaximize ? null : targetGroupId;

        var next = state with
        {
            Revision = state.Revision + 1,
            ActiveGroupId = targetGroupId,
            MaximizedGroupId = nextMaximized,
        };

        return LayoutPlanResult.Accepted(next, new LayoutPlanEffects
        {
            ActivatedGroupId = targetGroupId,
            ActivatedViewId = state.Groups[targetGroupId].SelectedViewId,
        });
    }

    private LayoutPlanResult PlanUpdateViewState(EditorGridState state, UpdateViewStateOperation op)
    {
        if (!state.Views.TryGetValue(op.ViewId, out var view))
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not exist.");
        if (op.ViewState is null)
            return LayoutPlanResult.Rejected("ViewState cannot be null.");

        var normalized = new EditorViewSnapshot(
            Math.Max(1, op.ViewState.LineNumber),
            Math.Max(1, op.ViewState.Column),
            op.ViewState.TopLineNumber.HasValue ? Math.Max(1, op.ViewState.TopLineNumber.Value) : null);

        var views = ToImmutableDictionary(state.Views).SetItem(op.ViewId, view with { ViewState = normalized });
        var next = state with
        {
            Revision = state.Revision + 1,
            Views = views,
        };

        return LayoutPlanResult.Accepted(next, new LayoutPlanEffects());
    }

    private LayoutPlanResult PlanSplitGroup(EditorGridState state, SplitGroupOperation op, LayoutBounds? bounds)
    {
        if (!state.Views.TryGetValue(op.SourceViewId, out var sourceView))
            return LayoutPlanResult.Rejected($"Source view '{op.SourceViewId}' does not exist.");

        var sourceGroup = state.FindGroupContainingView(op.SourceViewId);
        if (sourceGroup is null)
            return LayoutPlanResult.Rejected($"Source view '{op.SourceViewId}' does not belong to any group.");

        if (!state.Groups.TryGetValue(op.TargetGroupId, out var targetGroup))
            return LayoutPlanResult.Rejected($"Target group '{op.TargetGroupId}' does not exist.");

        // If dragging the sole tab of a group to its own edge, duplicate instead of collapsing the target.
        bool actuallyMove = op.Move &&
            !(string.Equals(sourceGroup.GroupId, targetGroup.GroupId, StringComparison.Ordinal) &&
              sourceGroup.OrderedViewIds.Count <= 1);

        if (!actuallyMove && !sourceView.Input.IsSplittable)
            return LayoutPlanResult.Rejected($"Input for view '{op.SourceViewId}' cannot be duplicated into a split group.");

        HashSet<string> existingSplitIds = [with(capacity: Math.Max(0, state.Groups.Count - 1), comparer: StringComparer.Ordinal)];
        state.Root.CollectSplitIds(existingSplitIds);

        if (!TryResolveNewId(op.RequestedGroupId, "g", state.Groups.Keys, out var newGroupId, out var groupErr))
            return LayoutPlanResult.Rejected(groupErr!);
        if (!TryResolveNewId(op.RequestedSplitId, "s", existingSplitIds, out var newSplitId, out var splitErr))
            return LayoutPlanResult.Rejected(splitErr!);

        var axis = op.Edge is LayoutDropEdge.Left or LayoutDropEdge.Right
            ? SplitAxis.Horizontal
            : SplitAxis.Vertical;
        bool newGroupFirst = op.Edge is LayoutDropEdge.Left or LayoutDropEdge.Top;

        var newLeaf = new LeafLayoutNode(newGroupId);
        var targetLeaf = new LeafLayoutNode(targetGroup.GroupId);
        var splitNode = new SplitLayoutNode(
            SplitId: newSplitId,
            Axis: axis,
            FirstShare: 0.5,
            First: newGroupFirst ? newLeaf : targetLeaf,
            Second: newGroupFirst ? targetLeaf : newLeaf);

        var treeAfterSplit = ReplaceLeaf(state.Root, targetGroup.GroupId, splitNode, out bool replaced);
        if (!replaced)
            return LayoutPlanResult.Rejected($"Target group '{targetGroup.GroupId}' was not found in the layout tree.");

        var groups = ToImmutableDictionary(state.Groups);
        var views = ToImmutableDictionary(state.Views);
        var closedGroups = new List<string>();
        var createdViews = new List<string>();

        string placedViewId;
        bool placedIsPreview;

        if (actuallyMove)
        {
            placedViewId = sourceView.ViewId;
            placedIsPreview = !sourceView.IsPinned;

            // Remove source view from sourceGroup.
            var remainingOrdered = sourceGroup.OrderedViewIds
                .Where(id => !string.Equals(id, sourceView.ViewId, StringComparison.Ordinal))
                .ToImmutableArray();

            if (remainingOrdered.Length == 0)
            {
                // Source group became empty: promote its sibling (which preserves the newly split subtree!).
                if (!CollapseLeaf(treeAfterSplit, sourceGroup.GroupId, out var collapsedTree, out _) || collapsedTree is null)
                    return LayoutPlanResult.Rejected($"Failed to collapse emptied source group '{sourceGroup.GroupId}'.");

                treeAfterSplit = collapsedTree;
                groups = groups.Remove(sourceGroup.GroupId);
                closedGroups.Add(sourceGroup.GroupId);
            }
            else
            {
                int oldIdx = IndexOfView(sourceGroup.OrderedViewIds, sourceView.ViewId);
                var updatedSource = BuildGroupAfterViewRemoval(sourceGroup, sourceView.ViewId, oldIdx, remainingOrdered);
                groups = groups.SetItem(sourceGroup.GroupId, updatedSource);
            }
        }
        else
        {
            if (!TryResolveNewId(op.RequestedViewId, "v", views.Keys, out var duplicatedViewId, out var viewErr))
                return LayoutPlanResult.Rejected(viewErr!);

            // Copy initial cursor/scroll view state; subsequent edits/scrolls are independent.
            var duplicatedView = new EditorViewRecord(
                ViewId: duplicatedViewId,
                Input: sourceView.Input,
                IsPinned: true,
                ViewState: sourceView.ViewState);
            views = views.Add(duplicatedViewId, duplicatedView);
            createdViews.Add(duplicatedViewId);
            placedViewId = duplicatedViewId;
            placedIsPreview = false;
        }

        // Validate resulting tree depth and container bounds BEFORE accepting.
        int resultingDepth = treeAfterSplit.GetDepth();
        if (resultingDepth > MaxDepth)
            return LayoutPlanResult.Rejected($"Split rejected: layout tree depth {resultingDepth} exceeds maximum depth {MaxDepth}.");

        if (bounds.HasValue && !LayoutSizeSolver.CanFit(treeAfterSplit, bounds.Value, SizeOptions))
        {
            var required = LayoutSizeSolver.ComputeMinimumSize(treeAfterSplit, SizeOptions);
            return LayoutPlanResult.Rejected(
                $"Split rejected: bounds {bounds.Value.Width:0.##}x{bounds.Value.Height:0.##} cannot fit minimum required size {required.Width:0.##}x{required.Height:0.##}.");
        }

        var createdGroup = new EditorGroupRecord(
            GroupId: newGroupId,
            OrderedViewIds: ImmutableArray.Create(placedViewId),
            SelectedViewId: placedViewId,
            PreviewViewId: placedIsPreview ? placedViewId : null,
            MruViewIds: ImmutableArray.Create(placedViewId));
        groups = groups.Add(newGroupId, createdGroup);

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = treeAfterSplit,
            ActiveGroupId = newGroupId,
            MaximizedGroupId = null,
            Groups = groups,
            Views = views,
        };

        var effects = BuildDocumentEffects(state, nextState, createdViews, []) with
        {
            CreatedGroupId = newGroupId,
            CreatedSplitId = newSplitId,
            CreatedViewId = createdViews.Count > 0 ? createdViews[0] : null,
            ActivatedGroupId = newGroupId,
            ActivatedViewId = placedViewId,
            ClosedGroupIds = closedGroups.ToImmutableArray(),
            TreeStructureChanged = true,
        };

        return LayoutPlanResult.Accepted(nextState, effects);
    }

    private LayoutPlanResult PlanReorderViewInGroup(EditorGridState state, ReorderViewInGroupOperation op)
    {
        if (!state.Groups.TryGetValue(op.GroupId, out var group))
            return LayoutPlanResult.Rejected($"Group '{op.GroupId}' does not exist.");

        int currentIndex = IndexOfView(group.OrderedViewIds, op.ViewId);
        if (currentIndex < 0)
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' is not in group '{op.GroupId}'.");

        if (op.TargetIndex < 0 || op.TargetIndex >= group.OrderedViewIds.Count)
            return LayoutPlanResult.Rejected(
                $"TargetIndex {op.TargetIndex} is out of range [0..{group.OrderedViewIds.Count - 1}].");

        if (op.TargetIndex == currentIndex)
            return LayoutPlanResult.Rejected("View is already at the target index.");

        List<string> reordered = [with(capacity: group.OrderedViewIds.Count), .. group.OrderedViewIds];
        reordered.RemoveAt(currentIndex);
        reordered.Insert(op.TargetIndex, op.ViewId);

        var groups = ToImmutableDictionary(state.Groups).SetItem(
            group.GroupId,
            group with { OrderedViewIds = reordered.ToImmutableArray() });

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Groups = groups,
        };

        return LayoutPlanResult.Accepted(nextState, new LayoutPlanEffects
        {
            ActivatedGroupId = state.ActiveGroupId,
            ActivatedViewId = group.SelectedViewId,
        });
    }

    private LayoutPlanResult PlanMoveViewToGroup(EditorGridState state, MoveViewToGroupOperation op)
    {
        if (!state.Views.TryGetValue(op.ViewId, out var sourceView))
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not exist.");

        var sourceGroup = state.FindGroupContainingView(op.ViewId);
        if (sourceGroup is null)
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not belong to any group.");

        if (!state.Groups.TryGetValue(op.TargetGroupId, out var targetGroup))
            return LayoutPlanResult.Rejected($"Target group '{op.TargetGroupId}' does not exist.");

        // Same-group move reduces to same-group reorder.
        if (string.Equals(sourceGroup.GroupId, targetGroup.GroupId, StringComparison.Ordinal))
        {
            int targetIdx = op.TargetIndex ?? (targetGroup.OrderedViewIds.Count - 1);
            return PlanReorderViewInGroup(state, new ReorderViewInGroupOperation(targetGroup.GroupId, op.ViewId, targetIdx));
        }

        var groups = ToImmutableDictionary(state.Groups);
        var views = ToImmutableDictionary(state.Views);
        var nextRoot = state.Root;
        string? nextMaximized = state.MaximizedGroupId;
        var closedGroups = new List<string>();
        var closedViews = new List<string>();
        bool treeChanged = false;

        // Check if targetGroup already contains an equivalent ordinary Text input.
        EditorViewRecord? existingTextInTarget = null;
        if (sourceView.Input.Kind == EditorInputKind.Text)
        {
            for (int i = 0; i < targetGroup.OrderedViewIds.Count; i++)
            {
                var candidateId = targetGroup.OrderedViewIds[i];
                if (views.TryGetValue(candidateId, out var candidate) &&
                    candidate.Input.Kind == EditorInputKind.Text &&
                    candidate.Input.Equals(sourceView.Input))
                {
                    existingTextInTarget = candidate;
                    break;
                }
            }
        }

        string activatedViewId;
        if (existingTextInTarget is not null)
        {
            if (op.TargetIndex.HasValue && (op.TargetIndex.Value < 0 || op.TargetIndex.Value > targetGroup.OrderedViewIds.Count))
                return LayoutPlanResult.Rejected(
                    $"TargetIndex {op.TargetIndex.Value} is out of range [0..{targetGroup.OrderedViewIds.Count}].");

            // Focus existing target view (pinning it if source view was pinned) and remove source view without dropping doc reference.
            var updatedTargetView = existingTextInTarget with
            {
                IsPinned = existingTextInTarget.IsPinned || sourceView.IsPinned,
            };
            views = views.SetItem(existingTextInTarget.ViewId, updatedTargetView);
            views = views.Remove(sourceView.ViewId);
            closedViews.Add(sourceView.ViewId);

            List<string> targetOrdered = [with(capacity: targetGroup.OrderedViewIds.Count), .. targetGroup.OrderedViewIds];
            if (op.TargetIndex.HasValue && targetOrdered.Count > 1)
            {
                int existingIdx = targetOrdered.FindIndex(id => string.Equals(id, existingTextInTarget.ViewId, StringComparison.Ordinal));
                int clampedIdx = Math.Clamp(op.TargetIndex.Value, 0, targetOrdered.Count - 1);
                if (existingIdx >= 0 && existingIdx != clampedIdx)
                {
                    targetOrdered.RemoveAt(existingIdx);
                    targetOrdered.Insert(clampedIdx, existingTextInTarget.ViewId);
                }
            }

            var targetPreview = targetGroup.PreviewViewId;
            if (updatedTargetView.IsPinned && string.Equals(targetPreview, existingTextInTarget.ViewId, StringComparison.Ordinal))
                targetPreview = null;

            var finalTargetOrdered = targetOrdered.ToImmutableArray();
            groups = groups.SetItem(targetGroup.GroupId, targetGroup with
            {
                OrderedViewIds = finalTargetOrdered,
                SelectedViewId = existingTextInTarget.ViewId,
                PreviewViewId = targetPreview,
                MruViewIds = MoveToFrontOfMru(targetGroup.MruViewIds, existingTextInTarget.ViewId, finalTargetOrdered),
            });

            activatedViewId = existingTextInTarget.ViewId;
        }
        else
        {
            int insertAt = op.TargetIndex ?? targetGroup.OrderedViewIds.Count;
            if (insertAt < 0 || insertAt > targetGroup.OrderedViewIds.Count)
                return LayoutPlanResult.Rejected(
                    $"TargetIndex {insertAt} is out of range [0..{targetGroup.OrderedViewIds.Count}].");

            var movedView = sourceView;
            var targetPreview = targetGroup.PreviewViewId;
            if (!movedView.IsPinned)
            {
                if (targetPreview is not null)
                {
                    // Target already has a preview tab: pin the moved view rather than dropping target's preview.
                    movedView = movedView with { IsPinned = true };
                    views = views.SetItem(movedView.ViewId, movedView);
                }
                else
                {
                    targetPreview = movedView.ViewId;
                }
            }

            List<string> targetOrdered = [with(capacity: targetGroup.OrderedViewIds.Count + 1), .. targetGroup.OrderedViewIds];
            targetOrdered.Insert(insertAt, movedView.ViewId);
            var finalTargetOrdered = targetOrdered.ToImmutableArray();

            groups = groups.SetItem(targetGroup.GroupId, targetGroup with
            {
                OrderedViewIds = finalTargetOrdered,
                SelectedViewId = movedView.ViewId,
                PreviewViewId = targetPreview,
                MruViewIds = MoveToFrontOfMru(targetGroup.MruViewIds, movedView.ViewId, finalTargetOrdered),
            });

            activatedViewId = movedView.ViewId;
        }

        // Remove sourceView from sourceGroup and collapse if emptied.
        var remainingSource = sourceGroup.OrderedViewIds
            .Where(id => !string.Equals(id, sourceView.ViewId, StringComparison.Ordinal))
            .ToImmutableArray();

        if (remainingSource.Length == 0)
        {
            if (!CollapseLeaf(nextRoot, sourceGroup.GroupId, out var collapsed, out _) || collapsed is null)
                return LayoutPlanResult.Rejected($"Failed to collapse emptied source group '{sourceGroup.GroupId}'.");

            nextRoot = collapsed;
            groups = groups.Remove(sourceGroup.GroupId);
            closedGroups.Add(sourceGroup.GroupId);
            treeChanged = true;

            if (string.Equals(nextMaximized, sourceGroup.GroupId, StringComparison.Ordinal))
                nextMaximized = null;
        }
        else
        {
            int oldIdx = IndexOfView(sourceGroup.OrderedViewIds, sourceView.ViewId);
            groups = groups.SetItem(
                sourceGroup.GroupId,
                BuildGroupAfterViewRemoval(sourceGroup, sourceView.ViewId, oldIdx, remainingSource));
        }

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
            ActiveGroupId = targetGroup.GroupId,
            MaximizedGroupId = nextMaximized,
            Groups = groups,
            Views = views,
        };

        var effects = BuildDocumentEffects(state, nextState, [], closedViews) with
        {
            ActivatedGroupId = targetGroup.GroupId,
            ActivatedViewId = activatedViewId,
            ClosedGroupIds = closedGroups.ToImmutableArray(),
            ClosedViewIds = closedViews.ToImmutableArray(),
            TreeStructureChanged = treeChanged,
        };

        return LayoutPlanResult.Accepted(nextState, effects);
    }

    private LayoutPlanResult PlanCloseView(EditorGridState state, CloseViewOperation op)
    {
        if (!state.Views.ContainsKey(op.ViewId))
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not exist.");

        var group = state.FindGroupContainingView(op.ViewId);
        if (group is null)
            return LayoutPlanResult.Rejected($"View '{op.ViewId}' does not belong to any group.");

        var views = ToImmutableDictionary(state.Views).Remove(op.ViewId);
        var groups = ToImmutableDictionary(state.Groups);
        var nextRoot = state.Root;
        var nextActiveGroup = state.ActiveGroupId;
        var nextMaximized = state.MaximizedGroupId;
        var closedGroups = new List<string>();
        bool treeChanged = false;

        int oldIdx = IndexOfView(group.OrderedViewIds, op.ViewId);
        var remaining = group.OrderedViewIds
            .Where(id => !string.Equals(id, op.ViewId, StringComparison.Ordinal))
            .ToImmutableArray();

        if (remaining.Length > 0)
        {
            var updatedGroup = BuildGroupAfterViewRemoval(group, op.ViewId, oldIdx, remaining);
            groups = groups.SetItem(group.GroupId, updatedGroup);
        }
        else if (groups.Count == 1)
        {
            // Sole root leaf is allowed to remain empty.
            groups = groups.SetItem(group.GroupId, group with
            {
                OrderedViewIds = ImmutableArray<string>.Empty,
                SelectedViewId = null,
                PreviewViewId = null,
                MruViewIds = ImmutableArray<string>.Empty,
            });
        }
        else
        {
            if (!CollapseLeaf(nextRoot, group.GroupId, out var collapsed, out var promotedSibling) || collapsed is null)
                return LayoutPlanResult.Rejected($"Failed to collapse emptied group '{group.GroupId}'.");

            nextRoot = collapsed;
            groups = groups.Remove(group.GroupId);
            closedGroups.Add(group.GroupId);
            treeChanged = true;

            if (string.Equals(nextActiveGroup, group.GroupId, StringComparison.Ordinal))
            {
                nextActiveGroup = promotedSibling?.GetFirstLeafGroupId() ?? nextRoot.GetFirstLeafGroupId();
            }

            if (string.Equals(nextMaximized, group.GroupId, StringComparison.Ordinal))
                nextMaximized = null;
        }

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
            ActiveGroupId = nextActiveGroup,
            MaximizedGroupId = nextMaximized,
            Groups = groups,
            Views = views,
        };

        var effects = BuildDocumentEffects(state, nextState, [], [op.ViewId]) with
        {
            ActivatedGroupId = nextActiveGroup,
            ActivatedViewId = nextState.Groups[nextActiveGroup].SelectedViewId,
            ClosedGroupIds = closedGroups.ToImmutableArray(),
            ClosedViewIds = ImmutableArray.Create(op.ViewId),
            TreeStructureChanged = treeChanged,
        };

        return LayoutPlanResult.Accepted(nextState, effects);
    }

    private LayoutPlanResult PlanCloseGroup(EditorGridState state, CloseGroupOperation op)
    {
        if (!state.Groups.TryGetValue(op.GroupId, out var group))
            return LayoutPlanResult.Rejected($"Group '{op.GroupId}' does not exist.");

        if (state.Groups.Count == 1 && group.OrderedViewIds.Count == 0)
            return LayoutPlanResult.Rejected("Cannot close the sole empty root group.");

        var views = ToImmutableDictionary(state.Views);
        var closedViews = group.OrderedViewIds.ToImmutableArray();
        foreach (var viewId in closedViews)
            views = views.Remove(viewId);

        var groups = ToImmutableDictionary(state.Groups);
        var nextRoot = state.Root;
        var nextActiveGroup = state.ActiveGroupId;
        var nextMaximized = state.MaximizedGroupId;
        var closedGroups = new List<string>();
        bool treeChanged = false;

        if (groups.Count == 1)
        {
            groups = groups.SetItem(group.GroupId, group with
            {
                OrderedViewIds = ImmutableArray<string>.Empty,
                SelectedViewId = null,
                PreviewViewId = null,
                MruViewIds = ImmutableArray<string>.Empty,
            });
        }
        else
        {
            if (!CollapseLeaf(nextRoot, group.GroupId, out var collapsed, out var promotedSibling) || collapsed is null)
                return LayoutPlanResult.Rejected($"Failed to collapse group '{group.GroupId}'.");

            nextRoot = collapsed;
            groups = groups.Remove(group.GroupId);
            closedGroups.Add(group.GroupId);
            treeChanged = true;

            if (string.Equals(nextActiveGroup, group.GroupId, StringComparison.Ordinal))
            {
                nextActiveGroup = promotedSibling?.GetFirstLeafGroupId() ?? nextRoot.GetFirstLeafGroupId();
            }

            if (string.Equals(nextMaximized, group.GroupId, StringComparison.Ordinal))
                nextMaximized = null;
        }

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
            ActiveGroupId = nextActiveGroup,
            MaximizedGroupId = nextMaximized,
            Groups = groups,
            Views = views,
        };

        var effects = BuildDocumentEffects(state, nextState, [], closedViews) with
        {
            ActivatedGroupId = nextActiveGroup,
            ActivatedViewId = nextState.Groups[nextActiveGroup].SelectedViewId,
            ClosedGroupIds = closedGroups.ToImmutableArray(),
            ClosedViewIds = closedViews,
            TreeStructureChanged = treeChanged,
        };

        return LayoutPlanResult.Accepted(nextState, effects);
    }

    private LayoutPlanResult PlanResizeSplit(EditorGridState state, ResizeSplitOperation op, LayoutBounds? bounds)
    {
        if (!double.IsFinite(op.NewShare) || op.NewShare <= 0.0 || op.NewShare >= 1.0)
            return LayoutPlanResult.Rejected($"Split share '{op.NewShare}' must be a finite value strictly between 0 and 1.");

        if (state.Root.FindSplit(op.SplitId) is null)
            return LayoutPlanResult.Rejected($"Split '{op.SplitId}' does not exist.");

        double effectiveShare = op.NewShare;
        if (bounds.HasValue)
        {
            if (!LayoutSizeSolver.TryComputeFeasibleShareRange(
                state,
                op.SplitId,
                bounds.Value,
                SizeOptions,
                out double minShare,
                out double maxShare))
            {
                return LayoutPlanResult.Rejected($"Split '{op.SplitId}' cannot be resized within bounds {bounds.Value.Width:0.##}x{bounds.Value.Height:0.##}.");
            }

            effectiveShare = Math.Clamp(op.NewShare, minShare, maxShare);
        }

        var nextRoot = UpdateSplitShare(state.Root, op.SplitId, effectiveShare, out bool updated);
        if (!updated)
            return LayoutPlanResult.Rejected($"Split '{op.SplitId}' does not exist.");

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
        };

        return LayoutPlanResult.Accepted(nextState, new LayoutPlanEffects());
    }

    private LayoutPlanResult PlanEqualizeSplit(EditorGridState state, EqualizeSplitOperation op)
    {
        if (state.Root.FindSplit(op.SplitId) is null)
            return LayoutPlanResult.Rejected($"Split '{op.SplitId}' does not exist.");

        var nextRoot = UpdateSplitShare(state.Root, op.SplitId, 0.5, out bool updated);
        if (!updated)
            return LayoutPlanResult.Rejected($"Split '{op.SplitId}' does not exist.");

        var nextState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
        };

        return LayoutPlanResult.Accepted(nextState, new LayoutPlanEffects());
    }

    private static EditorGroupRecord BuildGroupAfterViewRemoval(
        EditorGroupRecord group,
        string removedViewId,
        int removedIndex,
        ImmutableArray<string> remainingOrdered)
    {
        List<string> remainingMru = [with(capacity: remainingOrdered.Length)];
        for (int i = 0; i < group.MruViewIds.Count; i++)
        {
            var id = group.MruViewIds[i];
            if (!string.Equals(id, removedViewId, StringComparison.Ordinal) &&
                remainingOrdered.Contains(id, StringComparer.Ordinal))
            {
                remainingMru.Add(id);
            }
        }

        string? nextSelected = group.SelectedViewId;
        if (string.Equals(nextSelected, removedViewId, StringComparison.Ordinal) ||
            nextSelected is null ||
            !remainingOrdered.Contains(nextSelected, StringComparer.Ordinal))
        {
            // Prefer MRU first, then nearest neighbor tab.
            nextSelected = remainingMru.Count > 0
                ? remainingMru[0]
                : remainingOrdered[Math.Clamp(removedIndex, 0, remainingOrdered.Length - 1)];
        }

        var nextPreview = string.Equals(group.PreviewViewId, removedViewId, StringComparison.Ordinal)
            ? null
            : group.PreviewViewId;

        var finalMru = MoveToFrontOfMru(remainingMru, nextSelected, remainingOrdered);
        return group with
        {
            OrderedViewIds = remainingOrdered,
            SelectedViewId = nextSelected,
            PreviewViewId = nextPreview,
            MruViewIds = finalMru,
        };
    }

    private static LayoutPlanEffects BuildDocumentEffects(
        EditorGridState before,
        EditorGridState after,
        IReadOnlyList<string> createdViewIds,
        IReadOnlyList<string> closedViewIds)
    {
        if (createdViewIds.Count == 0 && closedViewIds.Count == 0)
            return new LayoutPlanEffects();

        var beforeCounts = before.GetDocumentReferenceCounts();
        var afterCounts = after.GetDocumentReferenceCounts();

        List<string> acquired = [with(capacity: createdViewIds.Count)];
        HashSet<string> acquiredSeen = [with(capacity: createdViewIds.Count, comparer: StringComparer.Ordinal)];
        foreach (var vid in createdViewIds)
        {
            if (after.Views.TryGetValue(vid, out var view) &&
                !string.IsNullOrWhiteSpace(view.Input.DocumentId))
            {
                var docId = view.Input.DocumentId.Trim();
                if (acquiredSeen.Add(docId))
                    acquired.Add(docId);
            }
        }

        List<string> released = [with(capacity: closedViewIds.Count)];
        HashSet<string> releasedSeen = [with(capacity: closedViewIds.Count, comparer: StringComparer.Ordinal)];
        List<string> lastRef = [with(capacity: closedViewIds.Count)];
        var remaining = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);

        foreach (var vid in closedViewIds)
        {
            if (before.Views.TryGetValue(vid, out var view) &&
                !string.IsNullOrWhiteSpace(view.Input.DocumentId))
            {
                var docId = view.Input.DocumentId.Trim();
                if (releasedSeen.Add(docId))
                {
                    released.Add(docId);
                    int afterCount = afterCounts.TryGetValue(docId, out var c) ? c : 0;
                    int beforeCount = beforeCounts.TryGetValue(docId, out var bc) ? bc : 0;
                    remaining[docId] = afterCount;
                    if (beforeCount > 0 && afterCount == 0)
                        lastRef.Add(docId);
                }
            }
        }

        foreach (var docId in acquired)
        {
            if (!remaining.ContainsKey(docId))
                remaining[docId] = afterCounts.TryGetValue(docId, out var c) ? c : 0;
        }

        return new LayoutPlanEffects
        {
            AcquiredDocumentIds = acquired.ToImmutableArray(),
            ReleasedDocumentIds = released.ToImmutableArray(),
            LastReferenceDocuments = lastRef.ToImmutableArray(),
            RemainingDocumentReferenceCounts = remaining.ToImmutable(),
        };
    }

    internal static LayoutNode ReplaceLeaf(
        LayoutNode node,
        string targetGroupId,
        LayoutNode replacement,
        out bool replaced)
    {
        (LayoutNode updated, replaced) = ReplaceLeafCore(node, targetGroupId, replacement);
        return updated;
    }

    private static (LayoutNode Node, bool Replaced) ReplaceLeafCore(
        LayoutNode node,
        string targetGroupId,
        LayoutNode replacement) =>
        node switch
        {
            LeafLayoutNode leaf when string.Equals(leaf.GroupId, targetGroupId, StringComparison.Ordinal) => (replacement, true),
            LeafLayoutNode => (node, false),
            SplitLayoutNode split => ReplaceLeafInSplit(split, targetGroupId, replacement),
        };

    private static (LayoutNode Node, bool Replaced) ReplaceLeafInSplit(
        SplitLayoutNode split,
        string targetGroupId,
        LayoutNode replacement)
    {
        var (newFirst, replacedFirst) = ReplaceLeafCore(split.First, targetGroupId, replacement);
        if (replacedFirst)
            return (split with { First = newFirst }, true);

        var (newSecond, replacedSecond) = ReplaceLeafCore(split.Second, targetGroupId, replacement);
        if (replacedSecond)
            return (split with { Second = newSecond }, true);

        return (split, false);
    }

    internal static bool CollapseLeaf(
        LayoutNode node,
        string removeGroupId,
        out LayoutNode? result,
        out LayoutNode? promotedSibling)
    {
        (bool collapsed, result, promotedSibling) = CollapseLeafCore(node, removeGroupId);
        return collapsed;
    }

    private static (bool Collapsed, LayoutNode? Result, LayoutNode? PromotedSibling) CollapseLeafCore(
        LayoutNode node,
        string removeGroupId) =>
        node switch
        {
            LeafLayoutNode leaf when string.Equals(leaf.GroupId, removeGroupId, StringComparison.Ordinal) => (true, null, null),
            LeafLayoutNode => (false, node, null),
            SplitLayoutNode split => CollapseLeafInSplit(split, removeGroupId),
        };

    private static (bool Collapsed, LayoutNode? Result, LayoutNode? PromotedSibling) CollapseLeafInSplit(
        SplitLayoutNode split,
        string removeGroupId)
    {
        var (collapsedFirst, newFirst, firstSibling) = CollapseLeafCore(split.First, removeGroupId);
        if (collapsedFirst)
        {
            return newFirst is null
                ? (true, split.Second, split.Second)
                : (true, split with { First = newFirst }, firstSibling);
        }

        var (collapsedSecond, newSecond, secondSibling) = CollapseLeafCore(split.Second, removeGroupId);
        if (collapsedSecond)
        {
            return newSecond is null
                ? (true, split.First, split.First)
                : (true, split with { Second = newSecond }, secondSibling);
        }

        return (false, split, null);
    }

    private static LayoutNode UpdateSplitShare(LayoutNode node, string splitId, double newShare, out bool updated)
    {
        (LayoutNode next, updated) = UpdateSplitShareCore(node, splitId, newShare);
        return next;
    }

    private static (LayoutNode Node, bool Updated) UpdateSplitShareCore(
        LayoutNode node,
        string splitId,
        double newShare) =>
        node switch
        {
            LeafLayoutNode => (node, false),
            SplitLayoutNode split when string.Equals(split.SplitId, splitId, StringComparison.Ordinal) =>
                (split with { FirstShare = newShare }, true),
            SplitLayoutNode split => UpdateSplitShareInChildren(split, splitId, newShare),
        };

    private static (LayoutNode Node, bool Updated) UpdateSplitShareInChildren(
        SplitLayoutNode split,
        string splitId,
        double newShare)
    {
        var (newFirst, updatedFirst) = UpdateSplitShareCore(split.First, splitId, newShare);
        if (updatedFirst)
            return (split with { First = newFirst }, true);

        var (newSecond, updatedSecond) = UpdateSplitShareCore(split.Second, splitId, newShare);
        if (updatedSecond)
            return (split with { Second = newSecond }, true);

        return (split, false);
    }

    internal static ImmutableArray<string> MoveToFrontOfMru(
        IReadOnlyList<string> currentMru,
        string frontViewId,
        IReadOnlyList<string> validOrdered)
    {
        HashSet<string> validSet = [with(capacity: validOrdered.Count, comparer: StringComparer.Ordinal), .. validOrdered];
        HashSet<string> seen = [with(capacity: validOrdered.Count, comparer: StringComparer.Ordinal)];
        var builder = ImmutableArray.CreateBuilder<string>(validOrdered.Count);

        if (validSet.Contains(frontViewId) && seen.Add(frontViewId))
            builder.Add(frontViewId);

        for (int i = 0; i < currentMru.Count; i++)
        {
            var id = currentMru[i];
            if (validSet.Contains(id) && seen.Add(id))
                builder.Add(id);
        }

        for (int i = 0; i < validOrdered.Count; i++)
        {
            var id = validOrdered[i];
            if (seen.Add(id))
                builder.Add(id);
        }

        return builder.ToImmutable();
    }

    internal static ImmutableArray<string> EnsureMruInvariant(
        IReadOnlyList<string> currentMru,
        string? selectedViewId,
        IReadOnlyList<string> validOrdered)
    {
        if (validOrdered.Count == 0)
            return ImmutableArray<string>.Empty;

        var front = selectedViewId is not null && validOrdered.Contains(selectedViewId, StringComparer.Ordinal)
            ? selectedViewId
            : validOrdered[0];
        return MoveToFrontOfMru(currentMru, front, validOrdered);
    }

    private static int IndexOfView(IReadOnlyList<string> list, string viewId)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], viewId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool TryResolveNewId(
        string? requestedId,
        string prefix,
        IEnumerable<string> existingIds,
        out string resolvedId,
        out string? error)
    {
        var existingSet = new HashSet<string>(existingIds, StringComparer.Ordinal);
        if (requestedId is not null)
        {
            var trimmed = requestedId.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                resolvedId = string.Empty;
                error = $"Requested {prefix} ID cannot be blank.";
                return false;
            }
            if (existingSet.Contains(trimmed))
            {
                resolvedId = string.Empty;
                error = $"Requested ID '{trimmed}' already exists.";
                return false;
            }

            resolvedId = trimmed;
            error = null;
            return true;
        }

        long maxSuffix = 0;
        foreach (var existing in existingSet)
        {
            if (existing.StartsWith(prefix, StringComparison.Ordinal) &&
                long.TryParse(existing.AsSpan(prefix.Length), out long num) &&
                num > maxSuffix)
            {
                maxSuffix = num;
            }
        }

        long candidate = maxSuffix + 1;
        while (existingSet.Contains($"{prefix}{candidate}"))
            candidate++;

        resolvedId = $"{prefix}{candidate}";
        error = null;
        return true;
    }

    private static ImmutableDictionary<string, T> ToImmutableDictionary<T>(IReadOnlyDictionary<string, T> source)
    {
        if (source is ImmutableDictionary<string, T> imm && ReferenceEquals(imm.KeyComparer, StringComparer.Ordinal))
            return imm;

        var builder = ImmutableDictionary.CreateBuilder<string, T>(StringComparer.Ordinal);
        foreach (var pair in source)
            builder[pair.Key] = pair.Value;
        return builder.ToImmutable();
    }
}

/// <summary>
/// Structural invariant checker for <see cref="EditorGridState"/>.
/// </summary>
public static class LayoutTreeValidator
{
    public static IReadOnlyList<string> Validate(EditorGridState state, int maxDepth = LayoutTreePlanner.DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(state);
        var errors = new List<string>();

        if (state.Revision < 0)
            errors.Add($"Revision {state.Revision} must be non-negative.");

        int depth = state.Root.GetDepth();
        if (depth > maxDepth)
            errors.Add($"Tree depth {depth} exceeds max depth {maxDepth}.");

        List<string> leafIds = [with(capacity: state.Groups.Count)];
        HashSet<string> leafSet = [with(capacity: state.Groups.Count, comparer: StringComparer.Ordinal)];
        HashSet<string> splitSet = [with(capacity: Math.Max(0, state.Groups.Count - 1), comparer: StringComparer.Ordinal)];
        _ = ValidateNode(state.Root, leafIds, leafSet, splitSet, errors);

        if (leafSet.Count != state.Groups.Count)
            errors.Add($"Leaf count ({leafSet.Count}) does not match Groups count ({state.Groups.Count}).");

        foreach (var leafId in leafSet)
        {
            if (!state.Groups.ContainsKey(leafId))
                errors.Add($"Leaf '{leafId}' has no corresponding group entry.");
        }

        foreach (var groupId in state.Groups.Keys)
        {
            if (!leafSet.Contains(groupId))
                errors.Add($"Group '{groupId}' is not present as a leaf in the tree.");
        }

        if (!state.Groups.ContainsKey(state.ActiveGroupId))
            errors.Add($"ActiveGroupId '{state.ActiveGroupId}' does not exist in Groups.");

        if (state.MaximizedGroupId is not null && !state.Groups.ContainsKey(state.MaximizedGroupId))
            errors.Add($"MaximizedGroupId '{state.MaximizedGroupId}' does not exist in Groups.");

        HashSet<string> assignedViews = [with(capacity: state.Views.Count, comparer: StringComparer.Ordinal)];
        foreach (var (groupId, group) in state.Groups)
        {
            if (!string.Equals(groupId, group.GroupId, StringComparison.Ordinal))
                errors.Add($"Group dictionary key '{groupId}' does not match Group.GroupId '{group.GroupId}'.");

            if (state.Groups.Count > 1 && group.OrderedViewIds.Count == 0)
                errors.Add($"Non-root group '{groupId}' cannot be empty.");

            HashSet<string> seenInGroup = [with(capacity: group.OrderedViewIds.Count, comparer: StringComparer.Ordinal)];
            HashSet<EditorInputRef> textInputsInGroup = [with(capacity: group.OrderedViewIds.Count)];
            foreach (var viewId in group.OrderedViewIds)
            {
                if (!seenInGroup.Add(viewId))
                    errors.Add($"Group '{groupId}' contains duplicate ViewId '{viewId}'.");
                if (!assignedViews.Add(viewId))
                    errors.Add($"ViewId '{viewId}' belongs to multiple groups.");
                if (!state.Views.TryGetValue(viewId, out var view))
                {
                    errors.Add($"Group '{groupId}' references missing ViewId '{viewId}'.");
                    continue;
                }

                if (!string.Equals(view.ViewId, viewId, StringComparison.Ordinal))
                    errors.Add($"View dictionary key '{viewId}' does not match View.ViewId '{view.ViewId}'.");

                if (view.Input.Kind == EditorInputKind.Text && !textInputsInGroup.Add(view.Input))
                    errors.Add($"Group '{groupId}' contains duplicate Text input '{view.Input.DocumentId ?? view.Input.ResourceUri}'.");
            }

            if (group.OrderedViewIds.Count == 0)
            {
                if (group.SelectedViewId is not null)
                    errors.Add($"Empty group '{groupId}' must have null SelectedViewId.");
                if (group.PreviewViewId is not null)
                    errors.Add($"Empty group '{groupId}' must have null PreviewViewId.");
                if (group.MruViewIds.Count != 0)
                    errors.Add($"Empty group '{groupId}' must have empty MruViewIds.");
            }
            else
            {
                if (group.SelectedViewId is null || !seenInGroup.Contains(group.SelectedViewId))
                    errors.Add($"Group '{groupId}' SelectedViewId '{group.SelectedViewId}' is invalid.");

                if (group.PreviewViewId is not null)
                {
                    if (!seenInGroup.Contains(group.PreviewViewId))
                        errors.Add($"Group '{groupId}' PreviewViewId '{group.PreviewViewId}' is not in group.");
                    else if (state.Views.TryGetValue(group.PreviewViewId, out var pv) && pv.IsPinned)
                        errors.Add($"Group '{groupId}' PreviewViewId '{group.PreviewViewId}' cannot be pinned.");
                }

                if (group.MruViewIds.Count != group.OrderedViewIds.Count)
                    errors.Add($"Group '{groupId}' MruViewIds count ({group.MruViewIds.Count}) does not match OrderedViewIds ({group.OrderedViewIds.Count}).");
                else
                {
                    HashSet<string> mruSet = [with(capacity: group.MruViewIds.Count, comparer: StringComparer.Ordinal), .. group.MruViewIds];
                    if (mruSet.Count != group.OrderedViewIds.Count || !mruSet.SetEquals(seenInGroup))
                        errors.Add($"Group '{groupId}' MruViewIds is not a permutation of OrderedViewIds.");
                    else if (!string.Equals(group.MruViewIds[0], group.SelectedViewId, StringComparison.Ordinal))
                        errors.Add($"Group '{groupId}' MruViewIds[0] '{group.MruViewIds[0]}' must equal SelectedViewId '{group.SelectedViewId}'.");
                }
            }
        }

        foreach (var viewId in state.Views.Keys)
        {
            if (!assignedViews.Contains(viewId))
                errors.Add($"View '{viewId}' in Views dictionary is not assigned to any group.");
        }

        return errors;
    }

    private static int ValidateNode(
        LayoutNode node,
        List<string> leafIds,
        HashSet<string> leafSet,
        HashSet<string> splitSet,
        List<string> errors) =>
        node switch
        {
            LeafLayoutNode leaf => ValidateLeaf(leaf, leafIds, leafSet, errors),
            SplitLayoutNode split => ValidateSplit(split, leafIds, leafSet, splitSet, errors),
        };

    private static int ValidateLeaf(
        LeafLayoutNode leaf,
        List<string> leafIds,
        HashSet<string> leafSet,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(leaf.GroupId))
            errors.Add("LeafLayoutNode has blank GroupId.");
        else if (!leafSet.Add(leaf.GroupId))
            errors.Add($"Duplicate leaf GroupId '{leaf.GroupId}'.");
        leafIds.Add(leaf.GroupId);
        return 1;
    }

    private static int ValidateSplit(
        SplitLayoutNode split,
        List<string> leafIds,
        HashSet<string> leafSet,
        HashSet<string> splitSet,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(split.SplitId))
            errors.Add("SplitLayoutNode has blank SplitId.");
        else if (!splitSet.Add(split.SplitId))
            errors.Add($"Duplicate SplitId '{split.SplitId}'.");

        if (!double.IsFinite(split.FirstShare) || split.FirstShare <= 0.0 || split.FirstShare >= 1.0)
            errors.Add($"Split '{split.SplitId}' has invalid FirstShare '{split.FirstShare}'.");

        return 1
            + ValidateNode(split.First, leafIds, leafSet, splitSet, errors)
            + ValidateNode(split.Second, leafIds, leafSet, splitSet, errors);
    }
}
