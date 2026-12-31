using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Layout;
using AwA.Code.Core.Recovery;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private readonly record struct ActiveSplitResizeState(
        string SplitId,
        long PointerId,
        Ref<Element> ContainerRef,
        SplitAxis Axis);

    private readonly record struct SashClickRecord(
        string SplitId,
        TimeSpan Timestamp,
        Point Position);

    private sealed class SplitRenderEntry(string splitId)
    {
        public Ref<Element> Ref { get; } = new();
        public string SplitKey { get; } = "split:" + splitId;
        public string SashKey { get; } = "sash:" + splitId;
    }

    internal readonly record struct SashEqualizeAction(string SplitId);

    internal readonly record struct SashResizeAction(string SplitId, double DesiredShare);

    internal readonly record struct SashStartDragAction(string SplitId, long PointerId, SplitAxis Axis);

    /// <summary>
    /// Non-boxing C# 15 union for hot sash pointer/keyboard interactions on every pointer-move and press frame.
    /// </summary>
    [Union]
    internal readonly struct SashInteractionOutcome : IUnion
    {
        private readonly string? splitId;
        private readonly double desiredShare;
        private readonly long pointerId;
        private readonly SplitAxis axis;
        private readonly byte tag; // 0 = none, 1 = equalize, 2 = resize, 3 = start drag

        public SashInteractionOutcome(SashEqualizeAction action)
        {
            splitId = action.SplitId;
            desiredShare = 0.0;
            pointerId = 0;
            axis = SplitAxis.Horizontal;
            tag = 1;
        }

        public SashInteractionOutcome(SashResizeAction action)
        {
            splitId = action.SplitId;
            desiredShare = action.DesiredShare;
            pointerId = 0;
            axis = SplitAxis.Horizontal;
            tag = 2;
        }

        public SashInteractionOutcome(SashStartDragAction action)
        {
            splitId = action.SplitId;
            desiredShare = 0.0;
            pointerId = action.PointerId;
            axis = action.Axis;
            tag = 3;
        }

        public object? Value => tag switch
        {
            1 => new SashEqualizeAction(splitId!),
            2 => new SashResizeAction(splitId!, desiredShare),
            3 => new SashStartDragAction(splitId!, pointerId, axis),
            _ => null,
        };

        public bool HasValue => tag != 0;

        public bool TryGetValue(out SashEqualizeAction value)
        {
            if (tag == 1)
            {
                value = new SashEqualizeAction(splitId!);
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetValue(out SashResizeAction value)
        {
            if (tag == 2)
            {
                value = new SashResizeAction(splitId!, desiredShare);
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetValue(out SashStartDragAction value)
        {
            if (tag == 3)
            {
                value = new SashStartDragAction(splitId!, pointerId, axis);
                return true;
            }
            value = default;
            return false;
        }
    }

    private const double SashDoubleClickWindowMs = 500.0;
    private const double SashDoubleClickMaxDistance = 8.0;
    private const string FullFlexStyle = "flex:1 1 0px;min-width:0;min-height:0;";
    private const string HalfFlexStyle = "flex:0.5000 1 0px;min-width:0;min-height:0;";

    private static readonly string[] PercentValueStrings = CreatePercentValueStrings();

    private static string[] CreatePercentValueStrings()
    {
        var values = new string[101];
        for (int i = 0; i < values.Length; i++)
            values[i] = i.ToString(CultureInfo.InvariantCulture);
        return values;
    }

    private readonly State<EditorGridState> layoutGridState = new(EditorGridState.CreateInitial());
    private readonly State<LayoutBounds?> measuredNestedGridBounds = new((LayoutBounds?)null);
    private readonly Dictionary<string, EditorGroup> layoutGroupsById = new(StringComparer.Ordinal);
    private readonly Dictionary<EditorGroup, string> layoutGroupIdsByInstance = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, SplitRenderEntry> layoutSplitRefs = new(StringComparer.Ordinal);
    private readonly Ref<Element> nestedGridRootRef = new();

    private ActiveSplitResizeState? activeSplitResize;
    private SashClickRecord? lastSashClick;
    private EditorGridState? lastObservedUnsyncedGridState;
    private string? lastLayoutRejectionReason;
    private int layoutGroupCounter;
    private int layoutSplitCounter;

    internal bool IsActiveGroupMaximized => layoutGridState.Peek().MaximizedGroupId is not null;

    internal bool IsNestedGridDegraded
    {
        get
        {
            var state = layoutGridState.Peek();
            if (state.MaximizedGroupId is not null)
                return false;
            var bounds = GetCurrentNestedGridBounds();
            if (!bounds.HasValue)
                return false;
            return LayoutSizeSolver.Solve(state, bounds.Value, LayoutSizeOptions.Default).DegradedToActiveLeaf;
        }
    }

    internal EditorGridState LayoutGridStateSnapshot
    {
        get
        {
            if (uiDispatcher.CheckAccess())
                SyncLayoutTreeWithLegacyGroupsOnUi();
            return layoutGridState.Peek();
        }
    }

    internal string? LastLayoutRejectionReason => lastLayoutRejectionReason;

    internal EditorGroup? FindLayoutGroupById(string groupId) =>
        layoutGroupsById.TryGetValue(groupId, out var group) ? group : null;

    internal string? FindLayoutGroupId(EditorGroup group) =>
        layoutGroupIdsByInstance.TryGetValue(group, out var id) ? id : null;

    internal Node RenderNestedEditorGridOnUi()
    {
        if (!IsMounted && string.IsNullOrEmpty(folder.Peek()))
        {
            var fallbackRoot = ResolveCurrentRecoveryWorkspaceRoot();
            if (!string.IsNullOrEmpty(fallbackRoot))
                folder.Value = fallbackRoot;
        }
        return new NestedEditorGridHost(this) { Key = "nested-editor-grid-host" };
    }

    /// <summary>
    /// Synchronizes the binary layout tree coordinator with the legacy <see cref="groups"/>,
    /// <see cref="tabs"/>, and <see cref="current"/> state without losing nested split topology or shares.
    /// </summary>
    internal void SyncLayoutTreeWithLegacyGroupsOnUi()
    {
        var liveGroups = groups.Peek();
        if (liveGroups.Length == 0)
        {
            var initialGroup = new EditorGroup();
            groups.Value = [initialGroup];
            liveGroups = [initialGroup];
        }

        var liveTabs = tabs.Peek();
        var activeTab = current.Peek();
        var currentState = layoutGridState.Peek();

        // Zero-allocation fast path when layout topology, tabs, selections, and active tab are already synchronized
        // (hit on every pointer move during sash drag and on steady-state layout queries).
        if (IsLayoutStateSynchronized(currentState, liveGroups, liveTabs, activeTab))
            return;

        var nextState = ComputeSynchronizedGridState(liveGroups, liveTabs, activeTab, mutateMappings: true, out _);

        if (!AreGridStatesEquivalent(currentState, nextState))
        {
            layoutGridState.Value = nextState;
            lastObservedUnsyncedGridState = nextState;
            ScheduleLayoutRecoverySave();
        }
    }

    internal void ResetLayoutTreeToSingleGroupOnUi(EditorGroup primaryGroup)
    {
        ArgumentNullException.ThrowIfNull(primaryGroup);
        layoutGroupsById.Clear();
        layoutGroupIdsByInstance.Clear();
        layoutSplitRefs.Clear();
        layoutGroupCounter = 0;
        layoutSplitCounter = 0;
        RegisterGroupMapping("g1", primaryGroup);
        var initial = EditorGridState.CreateInitial("g1");
        layoutGridState.Value = initial;
        lastObservedUnsyncedGridState = initial;
        stacked.Value = false;
        fraction.Value = 0.5;
    }

    private void SplitTabNestedOnUi(EditorTab tab, Edge edge, bool move = false)
    {
        if (!TryConvertEdge(edge, out var dropEdge))
            return;
        SplitTabNestedOnUi(tab, tab.Group, dropEdge, move);
    }

    internal void SplitTabNestedOnUi(EditorTab tab, LayoutDropEdge edge, bool move = false) =>
        SplitTabNestedOnUi(tab, tab.Group, edge, move);

    internal void SplitTabNestedOnUi(EditorTab tab, EditorGroup targetGroup, LayoutDropEdge edge, bool move = false)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(targetGroup);

        if (busy.Peek() || Array.IndexOf(tabs.Peek(), tab) < 0 || tab.Session.IsDisposed)
            return;

        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var stateBefore = layoutGridState.Peek();
        var sourceViewId = tab.EditorId;
        if (!layoutGroupIdsByInstance.TryGetValue(targetGroup, out var targetGroupId) ||
            !stateBefore.Groups.ContainsKey(targetGroupId))
        {
            return;
        }

        var sourceViewState = tab.CaptureViewState();
        var liveBounds = GetCurrentNestedGridBounds();
        var plan = LayoutTreePlanner.Plan(
            stateBefore,
            new SplitGroupOperation(sourceViewId, targetGroupId, edge, move),
            liveBounds);

        if (!plan.IsAccepted)
        {
            lastLayoutRejectionReason = plan.RejectionReason;
            return;
        }

        lastLayoutRejectionReason = null;
        var plannedState = plan.NextState!;
        var effects = plan.Effects!;
        var createdGroupId = effects.CreatedGroupId!;

        var newGroup = new EditorGroup();
        RegisterGroupMapping(createdGroupId, newGroup);

        // Acquire destination view/lease BEFORE removing source view so document refcount never drops to 0.
        var destinationTab = ShowSessionInGroupCore(tab.Session, newGroup, preserveFocus: false);
        destinationTab.RestoreViewState(sourceViewState);

        bool wasMoved = effects.CreatedViewId is null;
        if (wasMoved)
            DetachMovedSourceTabOnUi(tab);

        foreach (var closedGroupId in effects.ClosedGroupIds)
        {
            if (layoutGroupsById.Remove(closedGroupId, out var removedGroup))
                layoutGroupIdsByInstance.Remove(removedGroup);
        }
        if (effects.ClosedGroupIds.Count > 0)
            PruneUnusedSplitRefs(plannedState.Root);

        // Keep legacy groups[] ordered identically to in-order tree leaves so there is only one source of truth.
        SyncLegacyGroupsFromTreeOnUi(plannedState.Root);

        // Rebuild view/group metadata with exact desktop EditorTab.EditorId while preserving planned Root & Revision.
        var liveTabs = tabs.Peek();
        var syncedState = RebuildMetadataPreservingTree(
            plannedState,
            liveTabs,
            destinationTab,
            overrideActiveGroupId: createdGroupId,
            overrideMaximizedGroupId: null);

        layoutGridState.Value = syncedState;
        lastObservedUnsyncedGridState = syncedState;
        Activate(destinationTab);
        extensions.NotifyWorkbenchLayoutChanged();
        ScheduleLayoutRecoverySave();
    }

    internal DocumentReleaseStatus CloseTabNestedOnUi(EditorTab tab, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (busy.Peek()) return DocumentReleaseStatus.SaveInProgress;
        var liveTabsBeforeClose = tabs.Peek();
        if (Array.IndexOf(liveTabsBeforeClose, tab) < 0) return DocumentReleaseStatus.AlreadyClosed;

        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var groupBefore = tab.Group;
        var session = tab.Session;
        bool lastTabForSession = !HasOtherTabForSession(tabs.Peek(), tab, session);

        if (lastTabForSession && (session.HasPendingSaves ||
            (tab.Lease is { } activeLease && sessionRegistry is { } reg && reg.IsLastViewBlockedBySave(activeLease))))
        {
            return DocumentReleaseStatus.SaveInProgress;
        }

        DocumentReleaseStatus releaseStatus;
        if (tab.Lease is { } lease)
        {
            releaseStatus = lease.Release(discard);
            if (releaseStatus == DocumentReleaseStatus.Dirty)
            {
                prompt.Value = new([tab], false);
                return releaseStatus;
            }
            if (releaseStatus == DocumentReleaseStatus.SaveInProgress)
                return releaseStatus;
            tab.Lease = null;
        }
        else if (lastTabForSession)
        {
            if (IsUntitledRecoverySession(session))
            {
                if (!discard && session.Document.Dirty)
                {
                    prompt.Value = new([tab], false);
                    return DocumentReleaseStatus.Dirty;
                }
                DisposeUntitledRecoverySessionOnUi(session);
                releaseStatus = DocumentReleaseStatus.Released;
            }
            else if (IsStandaloneLifecycleSession(session))
            {
                if (!discard && session.Document.Dirty)
                {
                    prompt.Value = new([tab], false);
                    return DocumentReleaseStatus.Dirty;
                }
                DisposeStandaloneLifecycleSessionOnUi(session);
                releaseStatus = DocumentReleaseStatus.Released;
            }
            else
            {
                var docStatus = documents.TryClose(tab.Document, discard);
                if (docStatus == DocumentReleaseStatus.Dirty)
                {
                    prompt.Value = new([tab], false);
                    return docStatus;
                }
                if (docStatus == DocumentReleaseStatus.SaveInProgress)
                    return docStatus;

                var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
                if (backgroundSessions.TryGetValue(key, out var bg) && ReferenceEquals(bg, session))
                    backgroundSessions.Remove(key);
                DisposeSession(session);
                releaseStatus = docStatus;
            }
        }
        else
        {
            releaseStatus = DocumentReleaseStatus.StillLeased;
        }

        if (discard && lastTabForSession && releaseStatus == DocumentReleaseStatus.Released)
            NotifyRecoveryDocumentDiscarded(session);

        tab.SelectionsChanged -= OnTabSelectionsChanged;
        OnTabClosingForFileLifecycleOnUi(tab);
        RemoveTabAndCollectSiblings(tabs.Peek(), tab, groupBefore, out var remainingTabs, out var siblings, out var oldIndex);
        tabs.Value = remainingTabs;

        if (groupBefore.Selected.Peek() == tab)
        {
            // Prefer MRU order from layoutGridState, falling back to neighbor tab.
            EditorTab? nextInGroup = PickNextTabInGroupByMru(groupBefore, tab, siblings, oldIndex);
            groupBefore.Selected.Value = nextInGroup;
        }

        bool groupNowEmpty = !HasAnyTabInGroup(remainingTabs, groupBefore);
        if (groupNowEmpty && layoutGroupsById.Count > 1)
        {
            RemoveEmptyGroupFromTreeOnUi(groupBefore);
        }
        else
        {
            if (current.Peek() == tab)
            {
                comparison.Value = null;
                current.Value = groupBefore.Selected.Peek() ?? FindFirstSelectedTab(groups.Peek());
            }
            SyncLayoutTreeWithLegacyGroupsOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
            ScheduleLayoutRecoverySave();
        }

        return releaseStatus;
    }

    internal bool CloseGroupNestedOnUi(EditorGroup group, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(group);
        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var groupTabs = CollectTabsInGroup(tabs.Peek(), group);
        if (groupTabs.Length == 0)
        {
            RemoveEmptyGroupFromTreeOnUi(group);
            return true;
        }

        // Close tabs one by one; if any hits dirty confirmation or save-in-progress, stop cleanly.
        for (int i = 0; i < groupTabs.Length; i++)
        {
            var status = CloseTabNestedOnUi(groupTabs[i], discard);
            if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                return false;
        }

        if (layoutGroupIdsByInstance.ContainsKey(group) && !HasAnyTabInGroup(tabs.Peek(), group))
            RemoveEmptyGroupFromTreeOnUi(group);

        return true;
    }

    internal void RemoveEmptyGroupFromTreeOnUi(EditorGroup emptyGroup)
    {
        ArgumentNullException.ThrowIfNull(emptyGroup);
        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        if (!layoutGroupIdsByInstance.TryGetValue(emptyGroup, out var groupId))
            return;

        // Only remove if genuinely empty in live tabs.
        if (HasAnyTabInGroup(tabs.Peek(), emptyGroup))
            return;

        var state = layoutGridState.Peek();
        if (state.Groups.Count <= 1)
        {
            emptyGroup.Selected.Value = null;
            if (current.Peek()?.Group == emptyGroup)
            {
                comparison.Value = null;
                current.Value = null;
            }
            SyncLayoutTreeWithLegacyGroupsOnUi();
            return;
        }

        if (!CollapseLayoutLeaf(state.Root, groupId, out var nextRoot, out var promotedSibling) ||
            nextRoot is null)
        {
            return;
        }

        layoutGroupsById.Remove(groupId);
        layoutGroupIdsByInstance.Remove(emptyGroup);
        PruneUnusedSplitRefs(nextRoot);

        string nextActiveGroupId = string.Equals(state.ActiveGroupId, groupId, StringComparison.Ordinal)
            ? (promotedSibling?.GetFirstLeafGroupId() ?? nextRoot.GetFirstLeafGroupId())
            : (nextRoot.ContainsGroup(state.ActiveGroupId) ? state.ActiveGroupId : nextRoot.GetFirstLeafGroupId());

        string? nextMaximizedId = string.Equals(state.MaximizedGroupId, groupId, StringComparison.Ordinal)
            ? null
            : state.MaximizedGroupId;

        SyncLegacyGroupsFromTreeOnUi(nextRoot);

        var nextActiveGroup = layoutGroupsById.TryGetValue(nextActiveGroupId, out var resolvedActive)
            ? resolvedActive
            : groups.Peek()[0];

        if (current.Peek() is null || current.Peek()!.Group == emptyGroup)
        {
            comparison.Value = null;
            var candidateTab = nextActiveGroup.Selected.Peek()
                ?? FindFirstTabInGroup(tabs.Peek(), nextActiveGroup)
                ?? FindFirstSelectedTab(groups.Peek());
            if (candidateTab is not null)
                nextActiveGroup.Selected.Value = candidateTab;
            current.Value = candidateTab;
        }

        var collapsedState = state with
        {
            Revision = state.Revision + 1,
            Root = nextRoot,
            ActiveGroupId = nextActiveGroupId,
            MaximizedGroupId = nextMaximizedId,
            Groups = RemoveGroupRecord(state.Groups, groupId),
        };

        var nextCollapsed = RebuildMetadataPreservingTree(
            collapsedState,
            tabs.Peek(),
            current.Peek(),
            overrideActiveGroupId: nextActiveGroupId,
            overrideMaximizedGroupId: nextMaximizedId);
        layoutGridState.Value = nextCollapsed;
        lastObservedUnsyncedGridState = nextCollapsed;

        extensions.NotifyWorkbenchLayoutChanged();
        ScheduleLayoutRecoverySave();
    }

    internal void ToggleMaximizeActiveGroupOnUi()
    {
        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var state = layoutGridState.Peek();
        string targetGroupId = state.ActiveGroupId;
        if (current.Peek()?.Group is { } activeGroup &&
            layoutGroupIdsByInstance.TryGetValue(activeGroup, out var mappedId) &&
            state.Groups.ContainsKey(mappedId))
        {
            targetGroupId = mappedId;
        }

        var plan = LayoutTreePlanner.Plan(state, new ToggleMaximizeGroupOperation(targetGroupId));
        if (!plan.IsAccepted)
            return;

        layoutGridState.Value = plan.NextState!;
        lastObservedUnsyncedGridState = plan.NextState!;
        extensions.NotifyWorkbenchLayoutChanged();
        ScheduleLayoutRecoverySave();
    }

    internal void EqualizeAllSplitsOnUi()
    {
        SyncLayoutTreeWithLegacyGroupsOnUi();
        var state = layoutGridState.Peek();
        List<string> splitIds = [with(capacity: Math.Max(0, state.Groups.Count - 1))];
        state.Root.CollectSplitIds(splitIds);
        if (splitIds.Count == 0)
            return;

        var next = state;
        foreach (var splitId in splitIds)
        {
            var plan = LayoutTreePlanner.Plan(next, new EqualizeSplitOperation(splitId));
            if (plan.IsAccepted)
                next = plan.NextState!;
        }

        layoutGridState.Value = next;
        lastObservedUnsyncedGridState = next;
        fraction.Value = 0.5;
        extensions.NotifyWorkbenchLayoutChanged();
        ScheduleLayoutRecoverySave();
    }

    internal void EqualizeSplitOnUi(string splitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(splitId);
        SyncLayoutTreeWithLegacyGroupsOnUi();

        var plan = LayoutTreePlanner.Plan(layoutGridState.Peek(), new EqualizeSplitOperation(splitId));
        if (!plan.IsAccepted)
            return;

        layoutGridState.Value = plan.NextState!;
        lastObservedUnsyncedGridState = plan.NextState!;
        if (plan.NextState!.Root is SplitLayoutNode rootSplit &&
            string.Equals(rootSplit.SplitId, splitId, StringComparison.Ordinal))
        {
            fraction.Value = rootSplit.FirstShare;
        }
        extensions.NotifyWorkbenchLayoutChanged();
        ScheduleLayoutRecoverySave();
    }

    internal void ResizeSplitNestedOnUi(string splitId, double newShare)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(splitId);
        SyncLayoutTreeWithLegacyGroupsOnUi();

        var bounds = GetCurrentNestedGridBounds();
        var plan = LayoutTreePlanner.Plan(layoutGridState.Peek(), new ResizeSplitOperation(splitId, newShare), bounds);
        if (!plan.IsAccepted)
            return;

        layoutGridState.Value = plan.NextState!;
        lastObservedUnsyncedGridState = plan.NextState!;
        if (plan.NextState!.Root is SplitLayoutNode rootSplit &&
            string.Equals(rootSplit.SplitId, splitId, StringComparison.Ordinal))
        {
            fraction.Value = rootSplit.FirstShare;
        }
        ScheduleLayoutRecoverySave();
    }

    internal string ExportLayoutSnapshotJson()
    {
        if (uiDispatcher.CheckAccess())
        {
            SyncLayoutTreeWithLegacyGroupsOnUi();
            return LayoutTreeSerializer.Serialize(layoutGridState.Peek());
        }

        try
        {
            var computed = ComputeSynchronizedGridState(
                groups.Peek(),
                tabs.Peek(),
                current.Peek(),
                mutateMappings: false,
                out _);
            return LayoutTreeSerializer.Serialize(computed);
        }
        catch
        {
            return LayoutTreeSerializer.Serialize(layoutGridState.Peek());
        }
    }

    internal Task<bool> TryApplyLayoutSnapshotAsync(string? layoutJson, CancellationToken cancellationToken = default) =>
        TryApplyLayoutSnapshotAsync(layoutJson, skipIfTabsAlreadyOpen: false, canApplyOnUi: null, cancellationToken);

    internal async Task<bool> TryApplyLayoutSnapshotAsync(
        string? layoutJson,
        bool skipIfTabsAlreadyOpen,
        Func<bool>? canApplyOnUi,
        CancellationToken cancellationToken = default)
    {
        if (!LayoutTreeSerializer.TryDeserialize(layoutJson, out var parsedState, out _))
            return false;

        if (canApplyOnUi is not null && !canApplyOnUi())
            return false;

        var registry = EnsureDocumentSessionsInitialized();

        // Pre-open existing files referenced by views off UI thread.
        var leafIds = parsedState.GetLeafGroupIds();
        List<(string GroupId, EditorViewRecord View, Uri Uri)> viewOpenTasks = [with(capacity: parsedState.Views.Count)];
        for (int i = 0; i < leafIds.Count; i++)
        {
            var groupId = leafIds[i];
            if (!parsedState.Groups.TryGetValue(groupId, out var groupRec))
                continue;
            var orderedViewIds = groupRec.OrderedViewIds;
            for (int v = 0; v < orderedViewIds.Count; v++)
            {
                if (!parsedState.Views.TryGetValue(orderedViewIds[v], out var viewRec))
                    continue;
                if (!TryResolveLocalFilePath(viewRec.Input.ResourceUri, out var filePath) || !File.Exists(filePath))
                    continue;

                var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(filePath)));
                viewOpenTasks.Add((groupId, viewRec, canonicalUri));
            }
        }

        List<(string GroupId, EditorViewRecord View, DocumentSessionLease Lease)> acquiredPerView = [with(capacity: viewOpenTasks.Count)];
        try
        {
            foreach (var item in viewOpenTasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (canApplyOnUi is not null && !canApplyOnUi())
                {
                    ReleaseAcquiredViews(acquiredPerView);
                    return false;
                }
                try
                {
                    var lease = await registry.OpenLeaseAsync(item.Uri, DocumentLeaseKind.View, cancellationToken)
                        .ConfigureAwait(false);
                    acquiredPerView.Add((item.GroupId, item.View, lease));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // Skip unreadable/missing files cleanly; recovery drafts handle missing disk targets separately.
                }
            }

            return await RunOnUiOrDirectAsync(() =>
            {
                if ((canApplyOnUi is not null && !canApplyOnUi()) ||
                    (skipIfTabsAlreadyOpen && tabs.Peek().Length > 0))
                {
                    ReleaseAcquiredViews(acquiredPerView);
                    return false;
                }

                ApplyDeserializedLayoutOnUi(parsedState, acquiredPerView);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseAcquiredViews(acquiredPerView);
            throw;
        }
    }

    private static void ReleaseAcquiredViews(
        List<(string GroupId, EditorViewRecord View, DocumentSessionLease Lease)> acquiredPerView)
    {
        for (int i = 0; i < acquiredPerView.Count; i++)
        {
            var lease = acquiredPerView[i].Lease;
            if (!lease.IsReleased)
                lease.Release(discard: false);
        }
    }

    private void ApplyDeserializedLayoutOnUi(
        EditorGridState parsedState,
        List<(string GroupId, EditorViewRecord View, DocumentSessionLease Lease)> acquiredViews)
    {
        // Close existing clean tabs before applying restored layout.
        var existingTabs = tabs.Peek();
        for (int i = 0; i < existingTabs.Length; i++)
        {
            var existingTab = existingTabs[i];
            existingTab.SelectionsChanged -= OnTabSelectionsChanged;
            if (existingTab.Lease is { } existingLease)
            {
                existingLease.Release(discard: false);
                existingTab.Lease = null;
            }
            else if (IsUntitledRecoverySession(existingTab.Session))
            {
                DisposeUntitledRecoverySessionOnUi(existingTab.Session);
            }
        }
        tabs.Value = [];
        current.Value = null;
        comparison.Value = null;

        layoutGroupsById.Clear();
        layoutGroupIdsByInstance.Clear();
        layoutSplitRefs.Clear();

        var leafIds = parsedState.GetLeafGroupIds();
        for (int i = 0; i < leafIds.Count; i++)
        {
            var group = new EditorGroup();
            RegisterGroupMapping(leafIds[i], group);
        }

        List<EditorTab> newTabs = [with(capacity: acquiredViews.Count)];
        var tabsByOldViewId = new Dictionary<string, EditorTab>(acquiredViews.Count, StringComparer.Ordinal);
        HashSet<EditorGroup> occupiedGroups = [with(ReferenceEqualityComparer.Instance)];
        for (int i = 0; i < acquiredViews.Count; i++)
        {
            var (groupId, viewRec, lease) = acquiredViews[i];
            if (!layoutGroupsById.TryGetValue(groupId, out var targetGroup))
            {
                lease.Release(discard: false);
                continue;
            }

            var tab = new EditorTab(lease.Session, targetGroup) { Lease = lease };
            tab.Settings.Value = ResolveEditorSettingsForTab(lease.Session.CanonicalUri, tab.Language);
            tab.SelectionsChanged += OnTabSelectionsChanged;
            if (viewRec.ViewState is { } vs)
            {
                tab.RestoreViewState(new EditorViewStateSnapshot(
                    Selections: [ExtensionSelection.Collapsed(vs.LineNumber, vs.Column)],
                    RevealLineNumber: vs.TopLineNumber ?? vs.LineNumber,
                    ArcViewState: null));
            }
            newTabs.Add(tab);
            occupiedGroups.Add(targetGroup);
            tabsByOldViewId[viewRec.ViewId] = tab;
        }

        // Collapse any non-root groups that ended up empty (e.g. their files no longer exist on disk).
        var effectiveRoot = parsedState.Root;
        List<string> currentLeaves = [with(capacity: Math.Max(1, layoutGroupsById.Count))];
        collapseEmpty: while (layoutGroupsById.Count > 1)
        {
            currentLeaves.Clear();
            effectiveRoot.CollectLeafGroupIds(currentLeaves);
            for (int i = 0; i < currentLeaves.Count; i++)
            {
                var gid = currentLeaves[i];
                var g = layoutGroupsById[gid];
                if (!occupiedGroups.Contains(g))
                {
                    if (CollapseLayoutLeaf(effectiveRoot, gid, out var collapsed, out _) && collapsed is not null)
                    {
                        effectiveRoot = collapsed;
                        if (layoutGroupsById.Remove(gid, out var removed))
                            layoutGroupIdsByInstance.Remove(removed);
                        continue collapseEmpty;
                    }
                    break collapseEmpty;
                }
            }

            break;
        }

        // Restore per-group selected tabs.
        foreach (var (gid, group) in layoutGroupsById)
        {
            EditorTab? selected = null;
            if (parsedState.Groups.TryGetValue(gid, out var gRec) &&
                gRec.SelectedViewId is not null &&
                tabsByOldViewId.TryGetValue(gRec.SelectedViewId, out var mappedSel) &&
                mappedSel.Group == group)
            {
                selected = mappedSel;
            }
            selected ??= FindFirstTabInGroup(newTabs, group);
            group.Selected.Value = selected;
        }

        tabs.Value = [.. newTabs];
        SyncLegacyGroupsFromTreeOnUi(effectiveRoot);

        string activeGroupId = effectiveRoot.ContainsGroup(parsedState.ActiveGroupId)
            ? parsedState.ActiveGroupId
            : effectiveRoot.GetFirstLeafGroupId();
        string? maximizedGroupId = parsedState.MaximizedGroupId is not null && effectiveRoot.ContainsGroup(parsedState.MaximizedGroupId)
            ? parsedState.MaximizedGroupId
            : null;

        var activeGroup = layoutGroupsById[activeGroupId];
        var restoredActiveTab = activeGroup.Selected.Peek() ?? (newTabs.Count > 0 ? newTabs[0] : null);
        current.Value = restoredActiveTab;
        if (restoredActiveTab is not null)
        {
            if (welcomeTabActive.Peek())
                DeactivateWelcomeTabOnUi();
            TouchTabMruOnUi(restoredActiveTab);
        }

        var seededState = parsedState with
        {
            Root = effectiveRoot,
            ActiveGroupId = activeGroupId,
            MaximizedGroupId = maximizedGroupId,
        };

        var rebuiltRestored = RebuildMetadataPreservingTree(
            seededState,
            tabs.Peek(),
            current.Peek(),
            overrideActiveGroupId: activeGroupId,
            overrideMaximizedGroupId: maximizedGroupId);
        layoutGridState.Value = rebuiltRestored;
        lastObservedUnsyncedGridState = rebuiltRestored;

        extensions.NotifyWorkbenchLayoutChanged();
    }

    private Node BuildNestedEditorGridTreeOnUi()
    {
        var liveGroups = groups.Value;
        var liveTabs = tabs.Value;
        var activeTab = current.Value;
        var dropHint = drop.Value;
        var measured = measuredNestedGridBounds.Value;

        var baseState = layoutGridState.Value;
        EditorGridState effectiveState;
        Dictionary<string, EditorGroup> renderGroupMap;
        if (!TryReuseSynchronizedLayoutForRender(baseState, liveGroups, activeTab, out effectiveState, out renderGroupMap))
        {
            effectiveState = ComputeSynchronizedGridState(
                liveGroups,
                liveTabs,
                activeTab,
                mutateMappings: false,
                out renderGroupMap,
                baseStateOverride: baseState);
            if (!AreGridStatesEquivalent(baseState, effectiveState) &&
                (lastObservedUnsyncedGridState is null || !AreGridStatesEquivalent(lastObservedUnsyncedGridState, effectiveState)))
            {
                lastObservedUnsyncedGridState = effectiveState;
                ScheduleLayoutRecoverySave();
            }
        }

        LayoutSolveResult? solved = null;
        if (measured is { Width: > 0, Height: > 0 } bounds)
            solved = LayoutSizeSolver.Solve(effectiveState, bounds, LayoutSizeOptions.Default);

        bool isMaximized = effectiveState.MaximizedGroupId is { } maxId &&
            TryResolveGroupForRender(maxId, liveGroups, renderGroupMap, out _);
        bool isDegraded = !isMaximized && solved is { DegradedToActiveLeaf: true };

        string rootClass = "wb-grid";
        string? rootSplitId = null;
        string? rootAxis = null;
        NodeList rootChildren;

        if (isMaximized)
        {
            var maxGroupId = effectiveState.MaximizedGroupId!;
            TryResolveGroupForRender(maxGroupId, liveGroups, renderGroupMap, out var maxGroup);
            rootChildren = [with(capacity: 1), RenderNestedLeafSlot(maxGroupId, maxGroup!, FullFlexStyle, dropHint)];
        }
        else if (isDegraded)
        {
            var activeGroupId = effectiveState.ActiveGroupId;
            if (!TryResolveGroupForRender(activeGroupId, liveGroups, renderGroupMap, out var activeGroup))
            {
                activeGroupId = effectiveState.Root.GetFirstLeafGroupId();
                TryResolveGroupForRender(activeGroupId, liveGroups, renderGroupMap, out activeGroup);
            }
            rootChildren = [with(capacity: 1), RenderNestedLeafSlot(activeGroupId, activeGroup!, FullFlexStyle, dropHint)];
        }
        else if (effectiveState.Root is SplitLayoutNode rootSplit)
        {
            // Render the top-level split directly inside nested-grid-root so splitting from 1 -> 2 groups
            // and collapsing 2 -> 1 keeps the existing leaf EditorGroup/CodeEditor mounted at the same
            // tree depth without recreating editor views or losing live editor state.
            double effectiveFirstShare = ResolveEffectiveSplitShare(rootSplit, solved);
            double secondShare = Math.Max(0.0001, 1.0 - effectiveFirstShare);
            string firstFlex = FormatSplitFlexStyle(effectiveFirstShare);
            string secondFlex = FormatSplitFlexStyle(secondShare);
            var rootSplitEntry = GetOrCreateSplitEntry(rootSplit.SplitId);

            var firstNode = RenderNestedNode(rootSplit.First, solved, liveGroups, renderGroupMap, firstFlex, dropHint);
            var sashNode = RenderNestedSplitSash(rootSplit, nestedGridRootRef, rootSplitEntry.SashKey, effectiveFirstShare);
            var secondNode = RenderNestedNode(rootSplit.Second, solved, liveGroups, renderGroupMap, secondFlex, dropHint);

            rootClass = rootSplit.Axis == SplitAxis.Vertical ? "wb-grid wb-stacked" : "wb-grid";
            rootSplitId = rootSplit.SplitId;
            rootAxis = rootSplit.Axis == SplitAxis.Horizontal ? "x" : "y";
            rootChildren = [with(capacity: 3), firstNode, sashNode, secondNode];
        }
        else
        {
            rootChildren =
            [
                with(capacity: 1),
                RenderNestedNode(
                    effectiveState.Root,
                    solved,
                    liveGroups,
                    renderGroupMap,
                    flexStyle: FullFlexStyle,
                    dropHint),
            ];
        }

        string rootStyle = IsMounted
            ? "width:100%;height:100%;flex:1 1 0px;min-width:0;min-height:0;"
            : "--wb-chrome:#181818;--wb-editor:#1f1f1f;--wb-border:#2b2b2b;--wb-accent:#0078d4;--wb-text:#cccccc;width:100%;height:100%;flex:1 1 0px;min-width:0;min-height:0;";

        var rootDiv = new Div
        {
            Key = "nested-grid-root",
            Ref = nestedGridRootRef,
            Class = rootClass,
            Style = rootStyle,
            Children = rootChildren,
        };
        rootDiv.Attributes["data-slot"] = "nested-editor-grid";
        rootDiv.Attributes["data-maximized"] = isMaximized ? "true" : "false";
        rootDiv.Attributes["data-degraded"] = isDegraded ? "true" : "false";
        if (rootSplitId is not null)
            rootDiv.Attributes["data-split-id"] = rootSplitId;
        if (rootAxis is not null)
            rootDiv.Attributes["data-axis"] = rootAxis;
        return rootDiv;
    }

    private Node RenderNestedNode(
        LayoutNode node,
        LayoutSolveResult? solved,
        EditorGroup[] liveGroups,
        Dictionary<string, EditorGroup> renderGroupMap,
        string flexStyle,
        DropTarget? dropHint) =>
        node switch
        {
            LeafLayoutNode leaf => RenderNestedLeafNode(leaf, liveGroups, renderGroupMap, flexStyle, dropHint),
            SplitLayoutNode split => RenderNestedSplitNode(split, solved, liveGroups, renderGroupMap, flexStyle, dropHint),
        };

    private Node RenderNestedLeafNode(
        LeafLayoutNode leaf,
        EditorGroup[] liveGroups,
        Dictionary<string, EditorGroup> renderGroupMap,
        string flexStyle,
        DropTarget? dropHint)
    {
        if (!TryResolveGroupForRender(leaf.GroupId, liveGroups, renderGroupMap, out var group) || group is null)
            return new Div { Class = "wb-slot", Style = flexStyle };
        return RenderNestedLeafSlot(leaf.GroupId, group, flexStyle, dropHint);
    }

    private Node RenderNestedSplitNode(
        SplitLayoutNode split,
        LayoutSolveResult? solved,
        EditorGroup[] liveGroups,
        Dictionary<string, EditorGroup> renderGroupMap,
        string flexStyle,
        DropTarget? dropHint)
    {
        var splitEntry = GetOrCreateSplitEntry(split.SplitId);
        double effectiveFirstShare = ResolveEffectiveSplitShare(split, solved);
        double secondShare = Math.Max(0.0001, 1.0 - effectiveFirstShare);

        string firstFlex = FormatSplitFlexStyle(effectiveFirstShare);
        string secondFlex = FormatSplitFlexStyle(secondShare);

        var firstNode = RenderNestedNode(split.First, solved, liveGroups, renderGroupMap, firstFlex, dropHint);
        var sashNode = RenderNestedSplitSash(split, splitEntry.Ref, splitEntry.SashKey, effectiveFirstShare);
        var secondNode = RenderNestedNode(split.Second, solved, liveGroups, renderGroupMap, secondFlex, dropHint);

        var splitContainer = new Div
        {
            Key = splitEntry.SplitKey,
            Ref = splitEntry.Ref,
            Class = split.Axis == SplitAxis.Vertical ? "wb-grid wb-stacked" : "wb-grid",
            Style = flexStyle,
            Children = [with(capacity: 3), firstNode, sashNode, secondNode],
        };
        splitContainer.Attributes["data-slot"] = "editor-split";
        splitContainer.Attributes["data-split-id"] = split.SplitId;
        splitContainer.Attributes["data-axis"] = split.Axis == SplitAxis.Horizontal ? "x" : "y";
        return splitContainer;
    }

    private Node RenderNestedLeafSlot(
        string groupId,
        EditorGroup group,
        string flexStyle,
        DropTarget? dropHint)
    {
        bool hasDropHint = dropHint is not null && ReferenceEquals(dropHint.Group, group);
        NodeList slotChildren = hasDropHint
            ? [with(capacity: 2), Group(group), new Div { Class = GetDropHintClass(dropHint!.Edge) }]
            : [with(capacity: 1), Group(group)];

        var slot = new Div
        {
            Key = group,
            Ref = group.Bounds,
            Class = "wb-slot",
            Style = flexStyle,
            OnPointerDownCapture = e =>
            {
                if (e.Button != PointerButtons.Right)
                    SelectGroupNestedOnUi(group);
            },
            OnFocusIn = _ => SelectGroupNestedOnUi(group),
            Children = slotChildren,
        };
        slot.Attributes["data-slot"] = "editor-group";
        slot.Attributes["data-group-id"] = groupId;
        return slot;
    }

    internal static SashInteractionOutcome EvaluateSashPointerDown(
        string splitId,
        SplitAxis axis,
        PointerButtons button,
        long pointerId,
        TimeSpan timestamp,
        Point position,
        bool hasPreviousClick,
        string? previousSplitId,
        TimeSpan previousTimestamp,
        Point previousPosition)
    {
        if (button != PointerButtons.Left)
            return default;

        if (hasPreviousClick &&
            string.Equals(previousSplitId, splitId, StringComparison.Ordinal) &&
            Math.Abs((timestamp - previousTimestamp).TotalMilliseconds) <= SashDoubleClickWindowMs &&
            Math.Abs(position.X - previousPosition.X) + Math.Abs(position.Y - previousPosition.Y) <= SashDoubleClickMaxDistance)
        {
            return new SashEqualizeAction(splitId);
        }

        return new SashStartDragAction(splitId, pointerId, axis);
    }

    internal static SashInteractionOutcome EvaluateSashDragMove(
        string splitId,
        SplitAxis axis,
        double containerStart,
        double containerSpan,
        double pointerCoord,
        double sashThickness = LayoutSizeOptions.DefaultSashThickness)
    {
        double available = containerSpan - sashThickness;
        if (available <= 0.0)
            return default;

        double offset = pointerCoord - containerStart;
        double desiredShare = Math.Clamp(
            (offset - sashThickness * 0.5) / available,
            0.01,
            0.99);
        return new SashResizeAction(splitId, desiredShare);
    }

    internal static SashInteractionOutcome EvaluateSashKeyDown(
        string splitId,
        SplitAxis axis,
        PhysicalKey key,
        double currentShare)
    {
        bool vertical = axis == SplitAxis.Vertical;
        double delta = 0.0;
        if (!vertical && key == PhysicalKey.ArrowLeft) delta = -0.05;
        else if (!vertical && key == PhysicalKey.ArrowRight) delta = 0.05;
        else if (vertical && key == PhysicalKey.ArrowUp) delta = -0.05;
        else if (vertical && key == PhysicalKey.ArrowDown) delta = 0.05;
        else if (key is PhysicalKey.Enter or PhysicalKey.Home)
            return new SashEqualizeAction(splitId);

        if (delta == 0.0)
            return default;

        return new SashResizeAction(splitId, Math.Clamp(currentShare + delta, 0.05, 0.95));
    }

    private Node RenderNestedSplitSash(
        SplitLayoutNode split,
        Ref<Element> containerRef,
        string sashKey,
        double effectiveShare)
    {
        bool vertical = split.Axis == SplitAxis.Vertical;
        string splitId = split.SplitId;
        var axis = split.Axis;

        void StopDrag(PointerEvent e)
        {
            if (activeSplitResize is not { } currentDrag ||
                currentDrag.PointerId != e.PointerId ||
                !string.Equals(currentDrag.SplitId, splitId, StringComparison.Ordinal))
            {
                return;
            }
            activeSplitResize = null;
            e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        }

        var sash = new Div
        {
            Key = sashKey,
            Class = vertical ? "wb-sash wb-row-sash" : "wb-sash wb-column-sash",
            OnPointerDown = e =>
            {
                var prevClick = lastSashClick;
                var outcome = EvaluateSashPointerDown(
                    splitId,
                    axis,
                    e.Button,
                    e.PointerId,
                    e.Timestamp,
                    e.Position,
                    prevClick.HasValue,
                    prevClick?.SplitId,
                    prevClick?.Timestamp ?? default,
                    prevClick?.Position ?? default);

                switch (outcome)
                {
                    case SashEqualizeAction equalize:
                        lastSashClick = null;
                        activeSplitResize = null;
                        EqualizeSplitOnUi(equalize.SplitId);
                        break;

                    case SashStartDragAction startDrag:
                        lastSashClick = new SashClickRecord(startDrag.SplitId, e.Timestamp, e.Position);
                        e.CurrentTarget?.SetPointerCapture(startDrag.PointerId);
                        activeSplitResize = new ActiveSplitResizeState(startDrag.SplitId, startDrag.PointerId, containerRef, startDrag.Axis);
                        break;

                    case SashResizeAction resize:
                        ResizeSplitNestedOnUi(resize.SplitId, resize.DesiredShare);
                        break;

                    case null:
                        break;
                }
            },
            OnPointerMove = e =>
            {
                if (activeSplitResize is not { } dragState ||
                    dragState.PointerId != e.PointerId ||
                    !string.Equals(dragState.SplitId, splitId, StringComparison.Ordinal) ||
                    dragState.ContainerRef.Current is not { } containerEl)
                {
                    return;
                }

                if (lastSashClick is { } prevClick &&
                    Math.Abs(e.Position.X - prevClick.Position.X) + Math.Abs(e.Position.Y - prevClick.Position.Y) > 2.0)
                {
                    lastSashClick = null;
                }

                var area = containerEl.GetBoundingClientRect();
                var outcome = EvaluateSashDragMove(
                    splitId,
                    axis,
                    vertical ? area.Y : area.X,
                    vertical ? area.Height : area.Width,
                    vertical ? e.Position.Y : e.Position.X);

                switch (outcome)
                {
                    case SashResizeAction resize:
                        ResizeSplitNestedOnUi(resize.SplitId, resize.DesiredShare);
                        break;

                    case SashEqualizeAction equalize:
                        EqualizeSplitOnUi(equalize.SplitId);
                        break;

                    case SashStartDragAction:
                    case null:
                        break;
                }
            },
            OnPointerUp = StopDrag,
            OnPointerCancel = StopDrag,
            OnKeyDown = e =>
            {
                var currentShare = layoutGridState.Peek().Root.FindSplit(splitId)?.FirstShare ?? 0.5;
                var outcome = EvaluateSashKeyDown(splitId, axis, e.PhysicalKey, currentShare);
                switch (outcome)
                {
                    case SashEqualizeAction equalize:
                        EqualizeSplitOnUi(equalize.SplitId);
                        e.PreventDefault();
                        break;

                    case SashResizeAction resize:
                        ResizeSplitNestedOnUi(resize.SplitId, resize.DesiredShare);
                        e.PreventDefault();
                        break;

                    case SashStartDragAction:
                    case null:
                        break;
                }
            },
        };
        sash.Attributes["role"] = "separator";
        sash.Attributes["data-slot"] = "editor-sash";
        sash.Attributes["data-split-id"] = splitId;
        sash.Attributes["aria-orientation"] = vertical ? "horizontal" : "vertical";
        sash.Attributes["aria-valuenow"] = FormatPercentValue(effectiveShare);
        sash.Attributes["aria-label"] = L("misc.resizeEditorGroup");
        return sash;
    }

    private void SelectGroupNestedOnUi(EditorGroup group)
    {
        SelectGroup(group);
        if (layoutGroupIdsByInstance.TryGetValue(group, out var groupId))
        {
            var state = layoutGridState.Peek();
            if (!string.Equals(state.ActiveGroupId, groupId, StringComparison.Ordinal) &&
                state.Groups.ContainsKey(groupId))
            {
                var plan = LayoutTreePlanner.Plan(state, new FocusGroupOperation(groupId));
                if (plan.IsAccepted)
                    layoutGridState.Value = plan.NextState!;
            }
        }
    }

    private void DetachMovedSourceTabOnUi(EditorTab tab)
    {
        tab.SelectionsChanged -= OnTabSelectionsChanged;
        if (tab.Lease is { } lease)
        {
            lease.Release(discard: false);
            tab.Lease = null;
        }

        var sourceGroup = tab.Group;
        RemoveTabAndCollectSiblings(tabs.Peek(), tab, sourceGroup, out var remainingTabs, out var siblings, out var oldIndex);
        tabs.Value = remainingTabs;

        if (sourceGroup.Selected.Peek() == tab)
            sourceGroup.Selected.Value = PickNextTabInGroupByMru(sourceGroup, tab, siblings, oldIndex);
    }

    private EditorTab? PickNextTabInGroupByMru(
        EditorGroup group,
        EditorTab closingTab,
        EditorTab[] siblingsBefore,
        int oldIndex)
    {
        if (siblingsBefore.Length <= 1)
            return null;

        if (layoutGroupIdsByInstance.TryGetValue(group, out var gid) &&
            layoutGridState.Peek().Groups.TryGetValue(gid, out var gRec))
        {
            EditorTab? mruMatch = null;
            var mruIds = gRec.MruViewIds;
            mruLookup: for (int i = 0; i < mruIds.Count; i++)
            {
                var mruViewId = mruIds[i];
                if (string.Equals(mruViewId, closingTab.EditorId, StringComparison.Ordinal))
                    continue;

                for (int j = 0; j < siblingsBefore.Length; j++)
                {
                    var candidate = siblingsBefore[j];
                    if (!ReferenceEquals(candidate, closingTab) &&
                        string.Equals(candidate.EditorId, mruViewId, StringComparison.Ordinal))
                    {
                        mruMatch = candidate;
                        break mruLookup;
                    }
                }
            }

            if (mruMatch is not null)
                return mruMatch;
        }

        if (oldIndex + 1 >= 0 && oldIndex + 1 < siblingsBefore.Length && !ReferenceEquals(siblingsBefore[oldIndex + 1], closingTab))
            return siblingsBefore[oldIndex + 1];
        if (oldIndex - 1 >= 0 && oldIndex - 1 < siblingsBefore.Length && !ReferenceEquals(siblingsBefore[oldIndex - 1], closingTab))
            return siblingsBefore[oldIndex - 1];

        for (int i = 0; i < siblingsBefore.Length; i++)
        {
            if (!ReferenceEquals(siblingsBefore[i], closingTab))
                return siblingsBefore[i];
        }

        return null;
    }

    private void CaptureAllTabViewStatesOnUi()
    {
        foreach (var tab in tabs.Peek())
        {
            if (!tab.Session.IsDisposed)
                tab.CaptureViewState();
        }
    }

    private LayoutBounds? GetCurrentNestedGridBounds()
    {
        if (nestedGridRootRef.Current is { } el)
        {
            var rect = el.GetBoundingClientRect();
            if (rect.Width > 0 && rect.Height > 0)
                return new LayoutBounds(rect.Width, rect.Height);
        }

        var measured = measuredNestedGridBounds.Peek();
        if (measured is { Width: > 0, Height: > 0 })
            return measured;

        if (grid.Current is { } legacyEl)
        {
            var rect = legacyEl.GetBoundingClientRect();
            if (rect.Width > 0 && rect.Height > 0)
                return new LayoutBounds(rect.Width, rect.Height);
        }

        return null;
    }

    private bool TryReuseSynchronizedLayoutForRender(
        EditorGridState baseState,
        EditorGroup[] liveGroups,
        EditorTab? activeTab,
        out EditorGridState effectiveState,
        out Dictionary<string, EditorGroup> renderGroupMap)
    {
        if (liveGroups.Length == 0 ||
            layoutGroupsById.Count != liveGroups.Length ||
            baseState.Groups.Count != liveGroups.Length)
        {
            effectiveState = baseState;
            renderGroupMap = layoutGroupsById;
            return false;
        }

        for (int i = 0; i < liveGroups.Length; i++)
        {
            if (!layoutGroupIdsByInstance.ContainsKey(liveGroups[i]))
            {
                effectiveState = baseState;
                renderGroupMap = layoutGroupsById;
                return false;
            }
        }

        int leafCount = 0;
        if (!ValidateAllLeavesMapped(baseState.Root, layoutGroupsById, baseState.Groups, ref leafCount) ||
            leafCount != liveGroups.Length)
        {
            effectiveState = baseState;
            renderGroupMap = layoutGroupsById;
            return false;
        }

        string activeGroupId = activeTab?.Group is { } ag &&
            layoutGroupIdsByInstance.TryGetValue(ag, out var agId) &&
            baseState.Root.ContainsGroup(agId)
            ? agId
            : (baseState.Root.ContainsGroup(baseState.ActiveGroupId)
                ? baseState.ActiveGroupId
                : baseState.Root.GetFirstLeafGroupId());

        string? maximizedGroupId = baseState.MaximizedGroupId is not null &&
            baseState.Root.ContainsGroup(baseState.MaximizedGroupId)
            ? baseState.MaximizedGroupId
            : null;

        renderGroupMap = layoutGroupsById;
        effectiveState = string.Equals(baseState.ActiveGroupId, activeGroupId, StringComparison.Ordinal) &&
                         string.Equals(baseState.MaximizedGroupId, maximizedGroupId, StringComparison.Ordinal)
            ? baseState
            : baseState with
            {
                ActiveGroupId = activeGroupId,
                MaximizedGroupId = maximizedGroupId,
            };
        return true;
    }

    private bool IsLayoutStateSynchronized(
        EditorGridState state,
        EditorGroup[] liveGroups,
        EditorTab[] liveTabs,
        EditorTab? activeTab)
    {
        if (liveGroups.Length == 0 ||
            layoutGroupsById.Count != liveGroups.Length ||
            state.Groups.Count != liveGroups.Length)
        {
            return false;
        }

        for (int i = 0; i < liveGroups.Length; i++)
        {
            if (!layoutGroupIdsByInstance.ContainsKey(liveGroups[i]))
                return false;
        }

        int leafCount = 0;
        if (!ValidateAllLeavesMapped(state.Root, layoutGroupsById, state.Groups, ref leafCount) ||
            leafCount != liveGroups.Length)
        {
            return false;
        }

        string expectedActiveGroupId = activeTab?.Group is { } ag &&
            layoutGroupIdsByInstance.TryGetValue(ag, out var agId) &&
            state.Root.ContainsGroup(agId)
            ? agId
            : (state.Root.ContainsGroup(state.ActiveGroupId)
                ? state.ActiveGroupId
                : state.Root.GetFirstLeafGroupId());

        if (!string.Equals(state.ActiveGroupId, expectedActiveGroupId, StringComparison.Ordinal))
            return false;

        string? expectedMaximizedId = state.MaximizedGroupId is not null &&
            state.Root.ContainsGroup(state.MaximizedGroupId)
            ? state.MaximizedGroupId
            : null;

        if (!string.Equals(state.MaximizedGroupId, expectedMaximizedId, StringComparison.Ordinal))
            return false;

        int liveActiveViewCount = 0;
        for (int i = 0; i < liveTabs.Length; i++)
        {
            var tab = liveTabs[i];
            if (!tab.Session.IsDisposed && layoutGroupIdsByInstance.ContainsKey(tab.Group))
                liveActiveViewCount++;
        }

        if (liveActiveViewCount != state.Views.Count)
            return false;

        for (int g = 0; g < liveGroups.Length; g++)
        {
            var desktopGroup = liveGroups[g];
            var groupId = layoutGroupIdsByInstance[desktopGroup];
            if (!state.Groups.TryGetValue(groupId, out var gRec) || gRec.PreviewViewId is not null)
                return false;

            var ordered = gRec.OrderedViewIds;
            int orderedIdx = 0;
            for (int t = 0; t < liveTabs.Length; t++)
            {
                var tab = liveTabs[t];
                if (!ReferenceEquals(tab.Group, desktopGroup) || tab.Session.IsDisposed)
                    continue;

                if (orderedIdx >= ordered.Count || !string.Equals(ordered[orderedIdx], tab.EditorId, StringComparison.Ordinal))
                    return false;

                if (!state.Views.TryGetValue(tab.EditorId, out var vRec) ||
                    !vRec.IsPinned ||
                    vRec.Input.Kind != EditorInputKind.Text ||
                    vRec.Input.DocumentId is null ||
                    !string.Equals(vRec.Input.ResourceUri, tab.Session.CanonicalUri.AbsoluteUri, StringComparison.Ordinal) ||
                    !ViewStateMatchesTab(tab, vRec.ViewState))
                {
                    return false;
                }

                orderedIdx++;
            }

            if (orderedIdx != ordered.Count)
                return false;

            if (ordered.Count == 0)
            {
                if (gRec.SelectedViewId is not null || gRec.MruViewIds.Count != 0)
                    return false;
                continue;
            }

            string expectedSelectedId = desktopGroup.Selected.Peek() is { } sel && ContainsOrdinal(ordered, sel.EditorId)
                ? sel.EditorId
                : ordered[0];

            if (!string.Equals(gRec.SelectedViewId, expectedSelectedId, StringComparison.Ordinal))
                return false;

            var mru = gRec.MruViewIds;
            if (mru.Count != ordered.Count || !string.Equals(mru[0], expectedSelectedId, StringComparison.Ordinal))
                return false;

            for (int m = 1; m < mru.Count; m++)
            {
                if (!ContainsOrdinal(ordered, mru[m]))
                    return false;
            }
        }

        return true;
    }

    private static bool ValidateAllLeavesMapped(
        LayoutNode node,
        Dictionary<string, EditorGroup> mapById,
        IReadOnlyDictionary<string, EditorGroupRecord> groups,
        ref int leafCount) =>
        node switch
        {
            LeafLayoutNode leaf => ValidateSingleLeafMapped(leaf, mapById, groups, ref leafCount),
            SplitLayoutNode split => ValidateAllLeavesMapped(split.First, mapById, groups, ref leafCount) &&
                                     ValidateAllLeavesMapped(split.Second, mapById, groups, ref leafCount),
        };

    private static bool ValidateSingleLeafMapped(
        LeafLayoutNode leaf,
        Dictionary<string, EditorGroup> mapById,
        IReadOnlyDictionary<string, EditorGroupRecord> groups,
        ref int leafCount)
    {
        leafCount++;
        return mapById.ContainsKey(leaf.GroupId) && groups.ContainsKey(leaf.GroupId);
    }

    private static IReadOnlyDictionary<string, EditorGroupRecord> RemoveGroupRecord(
        IReadOnlyDictionary<string, EditorGroupRecord> groups,
        string groupId)
    {
        if (groups is ImmutableDictionary<string, EditorGroupRecord> imm)
            return imm.Remove(groupId);

        var builder = ImmutableDictionary.CreateBuilder<string, EditorGroupRecord>(StringComparer.Ordinal);
        foreach (var (key, value) in groups)
        {
            if (!string.Equals(key, groupId, StringComparison.Ordinal))
                builder[key] = value;
        }
        return builder.ToImmutable();
    }

    private static bool ViewStateMatchesTab(EditorTab tab, EditorViewSnapshot? viewState)
    {
        if (tab.Selections.Count == 0)
            return viewState is null;
        if (viewState is null)
            return false;

        var primary = tab.Selections[0];
        int expectedLine = Math.Max(1, primary.PositionLineNumber);
        int expectedCol = Math.Max(1, primary.PositionColumn);
        return viewState.LineNumber == expectedLine &&
               viewState.Column == expectedCol &&
               viewState.TopLineNumber == expectedLine;
    }

    private EditorGridState ComputeSynchronizedGridState(
        EditorGroup[] liveGroups,
        EditorTab[] liveTabs,
        EditorTab? activeTab,
        bool mutateMappings,
        out Dictionary<string, EditorGroup> resolvedGroupsById,
        EditorGridState? baseStateOverride = null)
    {
        var state = baseStateOverride ?? layoutGridState.Peek();
        var root = state.Root;
        var mapById = mutateMappings ? layoutGroupsById : new Dictionary<string, EditorGroup>(layoutGroupsById, StringComparer.Ordinal);
        var mapByInst = mutateMappings ? layoutGroupIdsByInstance : new Dictionary<EditorGroup, string>(layoutGroupIdsByInstance, ReferenceEqualityComparer.Instance);
        resolvedGroupsById = mapById;

        // Initial seed from legacy groups.
        if (mapById.Count == 0 && liveGroups.Length > 0)
        {
            string firstId = "g1";
            RegisterGroupMappingCore(firstId, liveGroups[0], mapById, mapByInst, mutateMappings);
            root = new LeafLayoutNode(firstId);

            for (int i = 1; i < liveGroups.Length; i++)
            {
                string nextId = AllocateGroupId(mapById, mutateMappings);
                RegisterGroupMappingCore(nextId, liveGroups[i], mapById, mapByInst, mutateMappings);
                string splitId = AllocateSplitId(root, mutateMappings);
                var axis = i == 1 && stacked.Peek() ? SplitAxis.Vertical : SplitAxis.Horizontal;
                double share = i == 1 ? Math.Clamp(fraction.Peek(), 0.05, 0.95) : 0.5;
                root = new SplitLayoutNode(splitId, axis, share, root, new LeafLayoutNode(nextId));
            }
        }
        else
        {
            HashSet<EditorGroup> liveSet = [with(liveGroups.Length, ReferenceEqualityComparer.Instance)];
            for (int i = 0; i < liveGroups.Length; i++)
                liveSet.Add(liveGroups[i]);

            // Collapse groups removed via legacy paths (e.g. CloseTabCore).
            List<string> currentLeaves = [with(capacity: Math.Max(1, mapById.Count))];
            root.CollectLeafGroupIds(currentLeaves);
            for (int i = 0; i < currentLeaves.Count; i++)
            {
                var leafId = currentLeaves[i];
                if (!mapById.TryGetValue(leafId, out var group) || !liveSet.Contains(group))
                {
                    if (mapById.Count > 1 && CollapseLayoutLeaf(root, leafId, out var collapsed, out _) && collapsed is not null)
                    {
                        root = collapsed;
                        if (mapById.Remove(leafId, out var removed))
                            mapByInst.Remove(removed);
                    }
                }
            }

            // Append groups added via legacy paths (e.g. ResolveTargetGroup / legacy Split).
            for (int i = 0; i < liveGroups.Length; i++)
            {
                var group = liveGroups[i];
                if (mapByInst.ContainsKey(group))
                    continue;
                string nextId = AllocateGroupId(mapById, mutateMappings);
                RegisterGroupMappingCore(nextId, group, mapById, mapByInst, mutateMappings);
                string splitId = AllocateSplitId(root, mutateMappings);
                var axis = liveGroups.Length == 2 && stacked.Peek() ? SplitAxis.Vertical : SplitAxis.Horizontal;
                double share = liveGroups.Length == 2 ? Math.Clamp(fraction.Peek(), 0.05, 0.95) : 0.5;
                root = new SplitLayoutNode(splitId, axis, share, root, new LeafLayoutNode(nextId));
            }
        }

        string activeGroupId = activeTab?.Group is { } ag && mapByInst.TryGetValue(ag, out var agId) && root.ContainsGroup(agId)
            ? agId
            : (root.ContainsGroup(state.ActiveGroupId) ? state.ActiveGroupId : root.GetFirstLeafGroupId());

        string? maximizedGroupId = state.MaximizedGroupId is not null && root.ContainsGroup(state.MaximizedGroupId)
            ? state.MaximizedGroupId
            : null;

        var seeded = state with
        {
            Root = root,
            ActiveGroupId = activeGroupId,
            MaximizedGroupId = maximizedGroupId,
        };

        return RebuildMetadataPreservingTree(
            seeded,
            liveTabs,
            activeTab,
            overrideActiveGroupId: activeGroupId,
            overrideMaximizedGroupId: maximizedGroupId,
            groupMapOverride: mapById);
    }

    private EditorGridState RebuildMetadataPreservingTree(
        EditorGridState baseState,
        EditorTab[] liveTabs,
        EditorTab? activeTab,
        string overrideActiveGroupId,
        string? overrideMaximizedGroupId,
        Dictionary<string, EditorGroup>? groupMapOverride = null)
    {
        var mapById = groupMapOverride ?? layoutGroupsById;
        var leafIds = baseState.GetLeafGroupIds();
        var groupsBuilder = ImmutableDictionary.CreateBuilder<string, EditorGroupRecord>(StringComparer.Ordinal);
        var viewsBuilder = ImmutableDictionary.CreateBuilder<string, EditorViewRecord>(StringComparer.Ordinal);

        for (int g = 0; g < leafIds.Count; g++)
        {
            var groupId = leafIds[g];
            if (!mapById.TryGetValue(groupId, out var desktopGroup))
            {
                groupsBuilder[groupId] = new EditorGroupRecord(
                    groupId,
                    ImmutableArray<string>.Empty,
                    null,
                    null,
                    ImmutableArray<string>.Empty);
                continue;
            }

            int groupTabCount = 0;
            for (int t = 0; t < liveTabs.Length; t++)
            {
                if (ReferenceEquals(liveTabs[t].Group, desktopGroup) && !liveTabs[t].Session.IsDisposed)
                    groupTabCount++;
            }

            if (groupTabCount == 0)
            {
                groupsBuilder[groupId] = new EditorGroupRecord(
                    groupId,
                    ImmutableArray<string>.Empty,
                    null,
                    null,
                    ImmutableArray<string>.Empty);
                continue;
            }

            var orderedIds = ImmutableArray.CreateBuilder<string>(groupTabCount);
            for (int t = 0; t < liveTabs.Length; t++)
            {
                var tab = liveTabs[t];
                if (!ReferenceEquals(tab.Group, desktopGroup) || tab.Session.IsDisposed)
                    continue;

                var docId = BuildRecoveryDocumentId(tab.Session.CanonicalUri);
                var input = EditorInputRef.Text(docId, tab.Session.CanonicalUri.AbsoluteUri);
                var viewSnapshot = ToLayoutViewSnapshot(tab);
                viewsBuilder[tab.EditorId] = new EditorViewRecord(
                    ViewId: tab.EditorId,
                    Input: input,
                    IsPinned: true,
                    ViewState: viewSnapshot);
                orderedIds.Add(tab.EditorId);
            }

            var ordered = orderedIds.MoveToImmutable();
            string selectedId = desktopGroup.Selected.Peek() is { } sel && ContainsOrdinal(ordered, sel.EditorId)
                ? sel.EditorId
                : ordered[0];

            var prevMru = baseState.Groups.TryGetValue(groupId, out var prevRec)
                ? prevRec.MruViewIds
                : ImmutableArray<string>.Empty;
            var mru = MoveToFrontOfMru(prevMru, selectedId, ordered);

            groupsBuilder[groupId] = new EditorGroupRecord(
                GroupId: groupId,
                OrderedViewIds: ordered,
                SelectedViewId: selectedId,
                PreviewViewId: null,
                MruViewIds: mru);
        }

        string? activeTabGroupId = null;
        if (activeTab?.Group is { } ag)
        {
            if (groupMapOverride is null)
            {
                layoutGroupIdsByInstance.TryGetValue(ag, out activeTabGroupId);
            }
            else
            {
                foreach (var (gid, mappedGroup) in groupMapOverride)
                {
                    if (ReferenceEquals(mappedGroup, ag))
                    {
                        activeTabGroupId = gid;
                        break;
                    }
                }
            }
        }

        string effectiveActiveGroup = groupsBuilder.ContainsKey(overrideActiveGroupId)
            ? overrideActiveGroupId
            : (activeTabGroupId is not null && groupsBuilder.ContainsKey(activeTabGroupId)
                ? activeTabGroupId
                : baseState.Root.GetFirstLeafGroupId());

        string? effectiveMaxGroup = overrideMaximizedGroupId is not null && groupsBuilder.ContainsKey(overrideMaximizedGroupId)
            ? overrideMaximizedGroupId
            : null;

        return baseState with
        {
            ActiveGroupId = effectiveActiveGroup,
            MaximizedGroupId = effectiveMaxGroup,
            Groups = groupsBuilder.ToImmutable(),
            Views = viewsBuilder.ToImmutable(),
        };
    }

    private void SyncLegacyGroupsFromTreeOnUi(LayoutNode root)
    {
        List<string> leafIds = [with(capacity: Math.Max(1, layoutGroupsById.Count))];
        root.CollectLeafGroupIds(leafIds);
        List<EditorGroup> orderedGroups = [with(capacity: leafIds.Count)];
        for (int i = 0; i < leafIds.Count; i++)
        {
            if (layoutGroupsById.TryGetValue(leafIds[i], out var g))
                orderedGroups.Add(g);
        }

        if (orderedGroups.Count == 0)
            return;

        var existing = groups.Peek();
        bool same = existing.Length == orderedGroups.Count;
        if (same)
        {
            for (int i = 0; i < existing.Length; i++)
            {
                if (!ReferenceEquals(existing[i], orderedGroups[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (!same)
            groups.Value = [.. orderedGroups];

        if (root is SplitLayoutNode topSplit && topSplit.First is LeafLayoutNode && topSplit.Second is LeafLayoutNode)
        {
            stacked.Value = topSplit.Axis == SplitAxis.Vertical;
            fraction.Value = topSplit.FirstShare;
        }
    }

    private void RegisterGroupMapping(string groupId, EditorGroup group) =>
        RegisterGroupMappingCore(groupId, group, layoutGroupsById, layoutGroupIdsByInstance, mutateCounter: true);

    private void RegisterGroupMappingCore(
        string groupId,
        EditorGroup group,
        Dictionary<string, EditorGroup> byId,
        Dictionary<EditorGroup, string> byInst,
        bool mutateCounter)
    {
        byId[groupId] = group;
        byInst[group] = groupId;
        if (mutateCounter && groupId.StartsWith('g') && int.TryParse(groupId.AsSpan(1), out int n) && n > layoutGroupCounter)
            layoutGroupCounter = n;
    }

    private string AllocateGroupId(Dictionary<string, EditorGroup> byId, bool mutateCounter)
    {
        int next = layoutGroupCounter + 1;
        while (byId.ContainsKey($"g{next}"))
            next++;
        if (mutateCounter)
            layoutGroupCounter = next;
        return $"g{next}";
    }

    private string AllocateSplitId(LayoutNode root, bool mutateCounter)
    {
        HashSet<string> existing = [with(StringComparer.Ordinal)];
        root.CollectSplitIds(existing);
        int next = layoutSplitCounter + 1;
        while (existing.Contains($"s{next}"))
            next++;
        if (mutateCounter)
            layoutSplitCounter = next;
        return $"s{next}";
    }

    private SplitRenderEntry GetOrCreateSplitEntry(string splitId)
    {
        if (!layoutSplitRefs.TryGetValue(splitId, out var entry))
        {
            entry = new SplitRenderEntry(splitId);
            layoutSplitRefs[splitId] = entry;
        }
        return entry;
    }

    private void PruneUnusedSplitRefs(LayoutNode root)
    {
        if (layoutSplitRefs.Count == 0)
            return;

        HashSet<string> active = [with(layoutSplitRefs.Count, StringComparer.Ordinal)];
        root.CollectSplitIds(active);
        List<string>? toRemove = null;
        foreach (var key in layoutSplitRefs.Keys)
        {
            if (!active.Contains(key))
            {
                toRemove ??= [with(capacity: 2)];
                toRemove.Add(key);
            }
        }

        if (toRemove is not null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                layoutSplitRefs.Remove(toRemove[i]);
        }
    }

    private bool TryResolveGroupForRender(
        string groupId,
        EditorGroup[] liveGroups,
        Dictionary<string, EditorGroup> renderGroupMap,
        out EditorGroup? group)
    {
        if (renderGroupMap.TryGetValue(groupId, out group))
            return true;
        if (layoutGroupsById.TryGetValue(groupId, out group))
            return true;
        if (liveGroups.Length > 0 && string.Equals(groupId, "g1", StringComparison.Ordinal))
        {
            group = liveGroups[0];
            return true;
        }
        group = null;
        return false;
    }

    private static double ResolveEffectiveSplitShare(SplitLayoutNode split, LayoutSolveResult? solved)
    {
        if (solved is not null)
        {
            for (int i = 0; i < solved.Sashes.Count; i++)
            {
                if (string.Equals(solved.Sashes[i].SplitId, split.SplitId, StringComparison.Ordinal))
                    return Math.Clamp(solved.Sashes[i].EffectiveFirstShare, 0.01, 0.99);
            }
        }
        return Math.Clamp(split.FirstShare, 0.01, 0.99);
    }

    private static EditorViewSnapshot? ToLayoutViewSnapshot(EditorTab tab)
    {
        if (tab.Selections.Count == 0)
            return null;
        var primary = tab.Selections[0];
        return new EditorViewSnapshot(
            Math.Max(1, primary.PositionLineNumber),
            Math.Max(1, primary.PositionColumn),
            Math.Max(1, primary.PositionLineNumber));
    }

    private static bool TryConvertEdge(Edge edge, out LayoutDropEdge dropEdge)
    {
        switch (edge)
        {
            case Edge.Left:
                dropEdge = LayoutDropEdge.Left;
                return true;
            case Edge.Right:
                dropEdge = LayoutDropEdge.Right;
                return true;
            case Edge.Top:
                dropEdge = LayoutDropEdge.Top;
                return true;
            case Edge.Bottom:
                dropEdge = LayoutDropEdge.Bottom;
                return true;
            default:
                dropEdge = LayoutDropEdge.Right;
                return false;
        }
    }

    private static bool TryResolveLocalFilePath(string? resourceUri, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(resourceUri))
            return false;

        try
        {
            if (Uri.TryCreate(resourceUri, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                fullPath = Path.GetFullPath(uri.LocalPath);
                return true;
            }

            if (Path.IsPathRooted(resourceUri))
            {
                fullPath = Path.GetFullPath(resourceUri);
                return true;
            }
        }
        catch
        {
            fullPath = string.Empty;
        }

        return false;
    }

    private static string FormatSplitFlexStyle(double share) =>
        share == 0.5
            ? HalfFlexStyle
            : string.Create(CultureInfo.InvariantCulture, $"flex:{share:0.0000} 1 0px;min-width:0;min-height:0;");

    private static string FormatPercentValue(double share)
    {
        int rounded = (int)Math.Round(share * 100.0);
        return (uint)rounded < (uint)PercentValueStrings.Length
            ? PercentValueStrings[rounded]
            : rounded.ToString(CultureInfo.InvariantCulture);
    }

    private static string GetDropHintClass(Edge edge) => edge switch
    {
        Edge.Left => "wb-drop wb-drop-left",
        Edge.Right => "wb-drop wb-drop-right",
        Edge.Top => "wb-drop wb-drop-top",
        Edge.Bottom => "wb-drop wb-drop-bottom",
        Edge.Center => "wb-drop wb-drop-center",
        _ => "wb-drop wb-drop-center",
    };

    private static bool HasOtherTabForSession(EditorTab[] liveTabs, EditorTab excludedTab, EditorSession session)
    {
        for (int i = 0; i < liveTabs.Length; i++)
        {
            var candidate = liveTabs[i];
            if (!ReferenceEquals(candidate, excludedTab) && ReferenceEquals(candidate.Session, session))
                return true;
        }
        return false;
    }

    private static bool HasAnyTabInGroup(EditorTab[] liveTabs, EditorGroup group)
    {
        for (int i = 0; i < liveTabs.Length; i++)
        {
            if (ReferenceEquals(liveTabs[i].Group, group))
                return true;
        }
        return false;
    }

    private static EditorTab? FindFirstTabInGroup(IReadOnlyList<EditorTab> tabList, EditorGroup group)
    {
        for (int i = 0; i < tabList.Count; i++)
        {
            if (ReferenceEquals(tabList[i].Group, group))
                return tabList[i];
        }
        return null;
    }

    private static EditorTab? FindFirstSelectedTab(EditorGroup[] liveGroups)
    {
        for (int i = 0; i < liveGroups.Length; i++)
        {
            if (liveGroups[i].Selected.Peek() is { } selected)
                return selected;
        }
        return null;
    }

    private static EditorTab[] CollectTabsInGroup(EditorTab[] liveTabs, EditorGroup group)
    {
        int count = 0;
        for (int i = 0; i < liveTabs.Length; i++)
        {
            if (ReferenceEquals(liveTabs[i].Group, group))
                count++;
        }

        if (count == 0)
            return [];

        var result = new EditorTab[count];
        int write = 0;
        for (int i = 0; i < liveTabs.Length; i++)
        {
            if (ReferenceEquals(liveTabs[i].Group, group))
                result[write++] = liveTabs[i];
        }
        return result;
    }

    private static void RemoveTabAndCollectSiblings(
        EditorTab[] liveTabs,
        EditorTab removedTab,
        EditorGroup group,
        out EditorTab[] remainingTabs,
        out EditorTab[] siblings,
        out int oldIndex)
    {
        int remainingCount = 0;
        int siblingCount = 0;
        for (int i = 0; i < liveTabs.Length; i++)
        {
            var t = liveTabs[i];
            if (!ReferenceEquals(t, removedTab))
                remainingCount++;
            if (ReferenceEquals(t.Group, group))
                siblingCount++;
        }

        remainingTabs = remainingCount == 0 ? [] : new EditorTab[remainingCount];
        siblings = siblingCount == 0 ? [] : new EditorTab[siblingCount];
        oldIndex = -1;

        int remIdx = 0;
        int sibIdx = 0;
        for (int i = 0; i < liveTabs.Length; i++)
        {
            var t = liveTabs[i];
            if (ReferenceEquals(t.Group, group))
            {
                if (ReferenceEquals(t, removedTab))
                    oldIndex = sibIdx;
                siblings[sibIdx++] = t;
            }
            if (!ReferenceEquals(t, removedTab))
                remainingTabs[remIdx++] = t;
        }
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool AreStringListsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
            return false;

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool CollapseLayoutLeaf(
        LayoutNode node,
        string removeGroupId,
        out LayoutNode? result,
        out LayoutNode? promotedSibling)
    {
        (bool removed, result, promotedSibling) = CollapseLayoutLeafCore(node, removeGroupId);
        return removed;
    }

    private static (bool Removed, LayoutNode? Result, LayoutNode? PromotedSibling) CollapseLayoutLeafCore(
        LayoutNode node,
        string removeGroupId) =>
        node switch
        {
            LeafLayoutNode leaf => string.Equals(leaf.GroupId, removeGroupId, StringComparison.Ordinal)
                ? (true, null, null)
                : (false, node, null),
            SplitLayoutNode split => CollapseLayoutLeafInSplit(split, removeGroupId),
        };

    private static (bool Removed, LayoutNode? Result, LayoutNode? PromotedSibling) CollapseLayoutLeafInSplit(
        SplitLayoutNode split,
        string removeGroupId)
    {
        var (firstRemoved, newFirst, firstSibling) = CollapseLayoutLeafCore(split.First, removeGroupId);
        if (firstRemoved)
        {
            return newFirst is null
                ? (true, split.Second, split.Second)
                : (true, split with { First = newFirst }, firstSibling);
        }

        var (secondRemoved, newSecond, secondSibling) = CollapseLayoutLeafCore(split.Second, removeGroupId);
        if (secondRemoved)
        {
            return newSecond is null
                ? (true, split.First, split.First)
                : (true, split with { Second = newSecond }, secondSibling);
        }

        return (false, split, null);
    }

    private static ImmutableArray<string> MoveToFrontOfMru(
        IReadOnlyList<string> currentMru,
        string frontViewId,
        IReadOnlyList<string> validOrdered)
    {
        int count = validOrdered.Count;
        if (count == 0)
            return ImmutableArray<string>.Empty;

        var builder = ImmutableArray.CreateBuilder<string>(count);

        // Zero-HashSet fast path for typical editor groups (<= 8 tabs).
        if (count <= 8)
        {
            if (ContainsOrdinal(validOrdered, frontViewId))
                builder.Add(frontViewId);

            for (int i = 0; i < currentMru.Count; i++)
            {
                var id = currentMru[i];
                if (ContainsOrdinal(validOrdered, id) && !ContainsOrdinal(builder, id))
                    builder.Add(id);
            }

            for (int i = 0; i < count; i++)
            {
                var id = validOrdered[i];
                if (!ContainsOrdinal(builder, id))
                    builder.Add(id);
            }

            return builder.Count == count ? builder.MoveToImmutable() : builder.ToImmutable();
        }

        HashSet<string> validSet = [with(count, StringComparer.Ordinal)];
        for (int i = 0; i < count; i++)
            validSet.Add(validOrdered[i]);

        HashSet<string> seen = [with(count, StringComparer.Ordinal)];
        if (validSet.Contains(frontViewId) && seen.Add(frontViewId))
            builder.Add(frontViewId);

        for (int i = 0; i < currentMru.Count; i++)
        {
            var id = currentMru[i];
            if (validSet.Contains(id) && seen.Add(id))
                builder.Add(id);
        }

        for (int i = 0; i < count; i++)
        {
            var id = validOrdered[i];
            if (seen.Add(id))
                builder.Add(id);
        }

        return builder.Count == count ? builder.MoveToImmutable() : builder.ToImmutable();
    }

    private static bool AreGridStatesEquivalent(EditorGridState left, EditorGridState right)
    {
        if (!Equals(left.Root, right.Root) ||
            !string.Equals(left.ActiveGroupId, right.ActiveGroupId, StringComparison.Ordinal) ||
            !string.Equals(left.MaximizedGroupId, right.MaximizedGroupId, StringComparison.Ordinal) ||
            left.Groups.Count != right.Groups.Count ||
            left.Views.Count != right.Views.Count)
        {
            return false;
        }

        foreach (var (gid, lg) in left.Groups)
        {
            if (!right.Groups.TryGetValue(gid, out var rg) ||
                !string.Equals(lg.SelectedViewId, rg.SelectedViewId, StringComparison.Ordinal) ||
                !string.Equals(lg.PreviewViewId, rg.PreviewViewId, StringComparison.Ordinal) ||
                !AreStringListsEqual(lg.OrderedViewIds, rg.OrderedViewIds) ||
                !AreStringListsEqual(lg.MruViewIds, rg.MruViewIds))
            {
                return false;
            }
        }

        foreach (var (vid, lv) in left.Views)
        {
            if (!right.Views.TryGetValue(vid, out var rv) || !Equals(lv, rv))
                return false;
        }

        return true;
    }

    private sealed partial class NestedEditorGridHost(Workbench owner) : Component
    {
        private Workbench owner = owner;
        private UIRoot? mountedRoot;

        protected override string? GlobalStyleSheet => (owner.IsMounted || Workbench.IsGlobalAppStyleSheetRegistered) ? null : Styles();

        protected override bool CanAdoptProps(Component other) =>
            other is NestedEditorGridHost host && ReferenceEquals(owner, host.owner);

        protected override void AdoptProps(Component other) =>
            owner = ((NestedEditorGridHost)other).owner;

        protected override void OnMount()
        {
            if (Root is { } root)
            {
                if (!owner.IsMounted)
                    ArcTheme.Attach(root);
                mountedRoot = root;
                root.LayoutCompleted += OnRootLayoutCompleted;
            }

            if (!owner.IsMounted && string.IsNullOrEmpty(owner.folder.Peek()))
            {
                var fallbackRoot = owner.ResolveCurrentRecoveryWorkspaceRoot();
                if (!string.IsNullOrEmpty(fallbackRoot))
                    owner.folder.Value = fallbackRoot;
            }

            if (!owner.IsMounted && owner.dispatcher is null)
            {
                var d = Root?.Host?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
                owner.dispatcher = d;
                owner.uiDispatcher.Attach(d, () => IsMounted);
                if (d is not null)
                    owner.MultiWindowCoordinator?.AttachUiDispatcher(d);
            }
        }

        protected override void OnUnmount()
        {
            if (mountedRoot is { } root)
            {
                root.LayoutCompleted -= OnRootLayoutCompleted;
                mountedRoot = null;
            }
        }

        private void OnRootLayoutCompleted(UIRoot _)
        {
            if (owner.nestedGridRootRef.Current is not { } el)
                return;

            var rect = el.GetBoundingClientRect();
            if (rect.Width <= 0 || rect.Height <= 0)
                return;

            var prev = owner.measuredNestedGridBounds.Peek();
            if (!prev.HasValue ||
                Math.Abs(prev.Value.Width - rect.Width) > 0.5 ||
                Math.Abs(prev.Value.Height - rect.Height) > 0.5)
            {
                owner.measuredNestedGridBounds.Value = new LayoutBounds(rect.Width, rect.Height);
            }
        }

        protected override Node Build() => owner.BuildNestedEditorGridTreeOnUi();
    }
}
