using System.Collections.Immutable;
using System.Globalization;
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
    private sealed record ActiveSplitResizeState(
        string SplitId,
        long PointerId,
        Ref<Element> ContainerRef,
        SplitAxis Axis);

    private sealed record SashClickRecord(
        string SplitId,
        TimeSpan Timestamp,
        Point Position);

    private const double SashDoubleClickWindowMs = 500.0;
    private const double SashDoubleClickMaxDistance = 8.0;

    private readonly State<EditorGridState> layoutGridState = new(EditorGridState.CreateInitial());
    private readonly State<LayoutBounds?> measuredNestedGridBounds = new((LayoutBounds?)null);
    private readonly Dictionary<string, EditorGroup> layoutGroupsById = new(StringComparer.Ordinal);
    private readonly Dictionary<EditorGroup, string> layoutGroupIdsByInstance = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Ref<Element>> layoutSplitRefs = new(StringComparer.Ordinal);
    private readonly Ref<Element> nestedGridRootRef = new();

    private ActiveSplitResizeState? activeSplitResize;
    private SashClickRecord? lastSashClick;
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
        var nextState = ComputeSynchronizedGridState(liveGroups, liveTabs, activeTab, mutateMappings: true, out _);

        if (!AreGridStatesEquivalent(layoutGridState.Peek(), nextState))
            layoutGridState.Value = nextState;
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

        if (busy.Peek() || !tabs.Peek().Contains(tab) || tab.Session.IsDisposed)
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
        Activate(destinationTab);
        extensions.NotifyWorkbenchLayoutChanged();
    }

    internal DocumentReleaseStatus CloseTabNestedOnUi(EditorTab tab, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (busy.Peek()) return DocumentReleaseStatus.SaveInProgress;
        if (!tabs.Peek().Contains(tab)) return DocumentReleaseStatus.AlreadyClosed;

        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var groupBefore = tab.Group;
        var session = tab.Session;
        bool lastTabForSession = !tabs.Peek().Any(t => t != tab && t.Session == session);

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
        var siblings = tabs.Peek().Where(t => t.Group == groupBefore).ToArray();
        var oldIndex = Array.IndexOf(siblings, tab);
        tabs.Value = tabs.Peek().Where(t => t != tab).ToArray();

        if (groupBefore.Selected.Peek() == tab)
        {
            // Prefer MRU order from layoutGridState, falling back to neighbor tab.
            EditorTab? nextInGroup = PickNextTabInGroupByMru(groupBefore, tab, siblings, oldIndex);
            groupBefore.Selected.Value = nextInGroup;
        }

        bool groupNowEmpty = !tabs.Peek().Any(t => t.Group == groupBefore);
        if (groupNowEmpty && layoutGroupsById.Count > 1)
        {
            RemoveEmptyGroupFromTreeOnUi(groupBefore);
        }
        else
        {
            if (current.Peek() == tab)
            {
                comparison.Value = null;
                current.Value = groupBefore.Selected.Peek() ?? groups.Peek().Select(g => g.Selected.Peek()).FirstOrDefault(t => t is not null);
            }
            SyncLayoutTreeWithLegacyGroupsOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
        }

        return releaseStatus;
    }

    internal bool CloseGroupNestedOnUi(EditorGroup group, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(group);
        SyncLayoutTreeWithLegacyGroupsOnUi();
        CaptureAllTabViewStatesOnUi();

        var groupTabs = tabs.Peek().Where(t => t.Group == group).ToArray();
        if (groupTabs.Length == 0)
        {
            RemoveEmptyGroupFromTreeOnUi(group);
            return true;
        }

        // Close tabs one by one; if any hits dirty confirmation or save-in-progress, stop cleanly.
        foreach (var tab in groupTabs)
        {
            var status = CloseTabNestedOnUi(tab, discard);
            if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                return false;
        }

        if (layoutGroupIdsByInstance.ContainsKey(group) && !tabs.Peek().Any(t => t.Group == group))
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
        if (tabs.Peek().Any(t => t.Group == emptyGroup))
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
                ?? tabs.Peek().FirstOrDefault(t => t.Group == nextActiveGroup)
                ?? groups.Peek().Select(g => g.Selected.Peek()).FirstOrDefault(t => t is not null);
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
            Groups = state.Groups.Where(kv => !string.Equals(kv.Key, groupId, StringComparison.Ordinal))
                .ToImmutableDictionary(StringComparer.Ordinal),
        };

        layoutGridState.Value = RebuildMetadataPreservingTree(
            collapsedState,
            tabs.Peek(),
            current.Peek(),
            overrideActiveGroupId: nextActiveGroupId,
            overrideMaximizedGroupId: nextMaximizedId);

        extensions.NotifyWorkbenchLayoutChanged();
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
        extensions.NotifyWorkbenchLayoutChanged();
    }

    internal void EqualizeAllSplitsOnUi()
    {
        SyncLayoutTreeWithLegacyGroupsOnUi();
        var state = layoutGridState.Peek();
        var splitIds = new List<string>();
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
        fraction.Value = 0.5;
        extensions.NotifyWorkbenchLayoutChanged();
    }

    internal void EqualizeSplitOnUi(string splitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(splitId);
        SyncLayoutTreeWithLegacyGroupsOnUi();

        var plan = LayoutTreePlanner.Plan(layoutGridState.Peek(), new EqualizeSplitOperation(splitId));
        if (!plan.IsAccepted)
            return;

        layoutGridState.Value = plan.NextState!;
        if (plan.NextState!.Root is SplitLayoutNode rootSplit &&
            string.Equals(rootSplit.SplitId, splitId, StringComparison.Ordinal))
        {
            fraction.Value = rootSplit.FirstShare;
        }
        extensions.NotifyWorkbenchLayoutChanged();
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
        if (plan.NextState!.Root is SplitLayoutNode rootSplit &&
            string.Equals(rootSplit.SplitId, splitId, StringComparison.Ordinal))
        {
            fraction.Value = rootSplit.FirstShare;
        }
    }

    internal string ExportLayoutSnapshotJson()
    {
        SyncLayoutTreeWithLegacyGroupsOnUi();
        return LayoutTreeSerializer.Serialize(layoutGridState.Peek());
    }

    internal async Task<bool> TryApplyLayoutSnapshotAsync(string? layoutJson, CancellationToken cancellationToken = default)
    {
        if (!LayoutTreeSerializer.TryDeserialize(layoutJson, out var parsedState, out _))
            return false;

        var registry = EnsureDocumentSessionsInitialized();

        // Pre-open existing files referenced by views off UI thread.
        var leafIds = parsedState.GetLeafGroupIds();
        var viewOpenTasks = new List<(string GroupId, EditorViewRecord View, Uri Uri)>();
        foreach (var groupId in leafIds)
        {
            if (!parsedState.Groups.TryGetValue(groupId, out var groupRec))
                continue;
            foreach (var viewId in groupRec.OrderedViewIds)
            {
                if (!parsedState.Views.TryGetValue(viewId, out var viewRec))
                    continue;
                if (!TryResolveLocalFilePath(viewRec.Input.ResourceUri, out var filePath) || !File.Exists(filePath))
                    continue;

                var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(filePath)));
                viewOpenTasks.Add((groupId, viewRec, canonicalUri));
            }
        }

        var acquiredPerView = new List<(string GroupId, EditorViewRecord View, DocumentSessionLease Lease)>();
        try
        {
            foreach (var item in viewOpenTasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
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

            await RunOnUiOrDirectAsync(() =>
            {
                ApplyDeserializedLayoutOnUi(parsedState, acquiredPerView);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch
        {
            foreach (var entry in acquiredPerView)
            {
                if (!entry.Lease.IsReleased)
                    entry.Lease.Release(discard: false);
            }
            throw;
        }
    }

    private void ApplyDeserializedLayoutOnUi(
        EditorGridState parsedState,
        List<(string GroupId, EditorViewRecord View, DocumentSessionLease Lease)> acquiredViews)
    {
        // Close existing clean tabs before applying restored layout.
        foreach (var existingTab in tabs.Peek().ToArray())
        {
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
        foreach (var groupId in leafIds)
        {
            var group = new EditorGroup();
            RegisterGroupMapping(groupId, group);
        }

        var newTabs = new List<EditorTab>(acquiredViews.Count);
        var tabsByOldViewId = new Dictionary<string, EditorTab>(StringComparer.Ordinal);
        foreach (var (groupId, viewRec, lease) in acquiredViews)
        {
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
            tabsByOldViewId[viewRec.ViewId] = tab;
        }

        // Collapse any non-root groups that ended up empty (e.g. their files no longer exist on disk).
        var effectiveRoot = parsedState.Root;
        while (layoutGroupsById.Count > 1)
        {
            string? emptyId = null;
            var currentLeaves = new List<string>();
            effectiveRoot.CollectLeafGroupIds(currentLeaves);
            foreach (var gid in currentLeaves)
            {
                var g = layoutGroupsById[gid];
                if (!newTabs.Any(t => t.Group == g))
                {
                    emptyId = gid;
                    break;
                }
            }

            if (emptyId is null)
                break;

            if (CollapseLayoutLeaf(effectiveRoot, emptyId, out var collapsed, out _) && collapsed is not null)
            {
                effectiveRoot = collapsed;
                if (layoutGroupsById.Remove(emptyId, out var removed))
                    layoutGroupIdsByInstance.Remove(removed);
            }
            else
            {
                break;
            }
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
            selected ??= newTabs.FirstOrDefault(t => t.Group == group);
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
        current.Value = activeGroup.Selected.Peek() ?? newTabs.FirstOrDefault();

        var seededState = parsedState with
        {
            Root = effectiveRoot,
            ActiveGroupId = activeGroupId,
            MaximizedGroupId = maximizedGroupId,
        };

        layoutGridState.Value = RebuildMetadataPreservingTree(
            seededState,
            tabs.Peek(),
            current.Peek(),
            overrideActiveGroupId: activeGroupId,
            overrideMaximizedGroupId: maximizedGroupId);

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
        var effectiveState = ComputeSynchronizedGridState(
            liveGroups,
            liveTabs,
            activeTab,
            mutateMappings: false,
            out var renderGroupMap,
            baseStateOverride: baseState);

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
            rootChildren = [RenderNestedLeafSlot(maxGroupId, maxGroup!, "flex:1 1 0px;min-width:0;min-height:0;", dropHint)];
        }
        else if (isDegraded)
        {
            var activeGroupId = effectiveState.ActiveGroupId;
            if (!TryResolveGroupForRender(activeGroupId, liveGroups, renderGroupMap, out var activeGroup))
            {
                activeGroupId = effectiveState.Root.GetFirstLeafGroupId();
                TryResolveGroupForRender(activeGroupId, liveGroups, renderGroupMap, out activeGroup);
            }
            rootChildren = [RenderNestedLeafSlot(activeGroupId, activeGroup!, "flex:1 1 0px;min-width:0;min-height:0;", dropHint)];
        }
        else if (effectiveState.Root is SplitLayoutNode rootSplit)
        {
            // Render the top-level split directly inside nested-grid-root so splitting from 1 -> 2 groups
            // and collapsing 2 -> 1 keeps the existing leaf EditorGroup/CodeEditor mounted at the same
            // tree depth without recreating editor views or losing live editor state.
            double effectiveFirstShare = ResolveEffectiveSplitShare(rootSplit, solved);
            double secondShare = Math.Max(0.0001, 1.0 - effectiveFirstShare);
            string firstFlex = $"flex:{effectiveFirstShare.ToString("0.0000", CultureInfo.InvariantCulture)} 1 0px;min-width:0;min-height:0;";
            string secondFlex = $"flex:{secondShare.ToString("0.0000", CultureInfo.InvariantCulture)} 1 0px;min-width:0;min-height:0;";

            var firstNode = RenderNestedNode(rootSplit.First, solved, liveGroups, renderGroupMap, firstFlex, dropHint);
            var sashNode = RenderNestedSplitSash(rootSplit, nestedGridRootRef, effectiveFirstShare);
            var secondNode = RenderNestedNode(rootSplit.Second, solved, liveGroups, renderGroupMap, secondFlex, dropHint);

            rootClass = rootSplit.Axis == SplitAxis.Vertical ? "wb-grid wb-stacked" : "wb-grid";
            rootSplitId = rootSplit.SplitId;
            rootAxis = rootSplit.Axis == SplitAxis.Horizontal ? "x" : "y";
            rootChildren = [firstNode, sashNode, secondNode];
        }
        else
        {
            rootChildren =
            [
                RenderNestedNode(
                    effectiveState.Root,
                    solved,
                    liveGroups,
                    renderGroupMap,
                    flexStyle: "flex:1 1 0px;min-width:0;min-height:0;",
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
        DropTarget? dropHint)
    {
        switch (node)
        {
            case LeafLayoutNode leaf:
                if (!TryResolveGroupForRender(leaf.GroupId, liveGroups, renderGroupMap, out var group) || group is null)
                    return new Div { Class = "wb-slot", Style = flexStyle };
                return RenderNestedLeafSlot(leaf.GroupId, group, flexStyle, dropHint);

            case SplitLayoutNode split:
            {
                var containerRef = GetOrCreateSplitRef(split.SplitId);
                double effectiveFirstShare = ResolveEffectiveSplitShare(split, solved);
                double secondShare = Math.Max(0.0001, 1.0 - effectiveFirstShare);

                string firstFlex = $"flex:{effectiveFirstShare.ToString("0.0000", CultureInfo.InvariantCulture)} 1 0px;min-width:0;min-height:0;";
                string secondFlex = $"flex:{secondShare.ToString("0.0000", CultureInfo.InvariantCulture)} 1 0px;min-width:0;min-height:0;";

                var firstNode = RenderNestedNode(split.First, solved, liveGroups, renderGroupMap, firstFlex, dropHint);
                var sashNode = RenderNestedSplitSash(split, containerRef, effectiveFirstShare);
                var secondNode = RenderNestedNode(split.Second, solved, liveGroups, renderGroupMap, secondFlex, dropHint);

                var splitContainer = new Div
                {
                    Key = "split:" + split.SplitId,
                    Ref = containerRef,
                    Class = split.Axis == SplitAxis.Vertical ? "wb-grid wb-stacked" : "wb-grid",
                    Style = flexStyle,
                    Children = [firstNode, sashNode, secondNode],
                };
                splitContainer.Attributes["data-slot"] = "editor-split";
                splitContainer.Attributes["data-split-id"] = split.SplitId;
                splitContainer.Attributes["data-axis"] = split.Axis == SplitAxis.Horizontal ? "x" : "y";
                return splitContainer;
            }

            default:
                return new Div { Class = "wb-slot", Style = flexStyle };
        }
    }

    private Node RenderNestedLeafSlot(
        string groupId,
        EditorGroup group,
        string flexStyle,
        DropTarget? dropHint)
    {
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
            Children = [Group(group)],
        };
        slot.Attributes["data-slot"] = "editor-group";
        slot.Attributes["data-group-id"] = groupId;
        if (dropHint is not null && ReferenceEquals(dropHint.Group, group))
            slot.Children.Add(new Div { Class = "wb-drop wb-drop-" + dropHint.Edge.ToString().ToLowerInvariant() });
        return slot;
    }

    private Node RenderNestedSplitSash(
        SplitLayoutNode split,
        Ref<Element> containerRef,
        double effectiveShare)
    {
        bool vertical = split.Axis == SplitAxis.Vertical;
        string splitId = split.SplitId;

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
            Key = "sash:" + splitId,
            Class = vertical ? "wb-sash wb-row-sash" : "wb-sash wb-column-sash",
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left)
                    return;

                // Double-click equalizes this split to 0.5.
                if (lastSashClick is { } prev &&
                    string.Equals(prev.SplitId, splitId, StringComparison.Ordinal) &&
                    Math.Abs((e.Timestamp - prev.Timestamp).TotalMilliseconds) <= SashDoubleClickWindowMs &&
                    Math.Abs(e.Position.X - prev.Position.X) + Math.Abs(e.Position.Y - prev.Position.Y) <= SashDoubleClickMaxDistance)
                {
                    lastSashClick = null;
                    activeSplitResize = null;
                    EqualizeSplitOnUi(splitId);
                    return;
                }

                lastSashClick = new SashClickRecord(splitId, e.Timestamp, e.Position);
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                activeSplitResize = new ActiveSplitResizeState(splitId, e.PointerId, containerRef, split.Axis);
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
                double span = vertical ? area.Height : area.Width;
                double offset = vertical ? e.Position.Y - area.Y : e.Position.X - area.X;
                double available = span - LayoutSizeOptions.DefaultSashThickness;
                if (available <= 0.0)
                    return;

                double desiredShare = Math.Clamp(
                    (offset - LayoutSizeOptions.DefaultSashThickness * 0.5) / available,
                    0.01,
                    0.99);
                ResizeSplitNestedOnUi(splitId, desiredShare);
            },
            OnPointerUp = StopDrag,
            OnPointerCancel = StopDrag,
            OnKeyDown = e =>
            {
                double delta = 0.0;
                if (!vertical && e.PhysicalKey == PhysicalKey.ArrowLeft) delta = -0.05;
                else if (!vertical && e.PhysicalKey == PhysicalKey.ArrowRight) delta = 0.05;
                else if (vertical && e.PhysicalKey == PhysicalKey.ArrowUp) delta = -0.05;
                else if (vertical && e.PhysicalKey == PhysicalKey.ArrowDown) delta = 0.05;
                else if (e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.Home)
                {
                    EqualizeSplitOnUi(splitId);
                    e.PreventDefault();
                    return;
                }

                if (delta != 0.0)
                {
                    var currentShare = layoutGridState.Peek().Root.FindSplit(splitId)?.FirstShare ?? 0.5;
                    ResizeSplitNestedOnUi(splitId, Math.Clamp(currentShare + delta, 0.05, 0.95));
                    e.PreventDefault();
                }
            },
        };
        sash.Attributes["role"] = "separator";
        sash.Attributes["data-slot"] = "editor-sash";
        sash.Attributes["data-split-id"] = splitId;
        sash.Attributes["aria-orientation"] = vertical ? "horizontal" : "vertical";
        sash.Attributes["aria-valuenow"] = Math.Round(effectiveShare * 100.0).ToString(CultureInfo.InvariantCulture);
        sash.Attributes["aria-label"] = "调整编辑器组大小";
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
        var siblings = tabs.Peek().Where(t => t.Group == sourceGroup).ToArray();
        var oldIndex = Array.IndexOf(siblings, tab);
        tabs.Value = tabs.Peek().Where(t => t != tab).ToArray();

        if (sourceGroup.Selected.Peek() == tab)
            sourceGroup.Selected.Value = PickNextTabInGroupByMru(sourceGroup, tab, siblings, oldIndex);
    }

    private EditorTab? PickNextTabInGroupByMru(
        EditorGroup group,
        EditorTab closingTab,
        EditorTab[] siblingsBefore,
        int oldIndex)
    {
        var remaining = siblingsBefore.Where(t => t != closingTab).ToArray();
        if (remaining.Length == 0)
            return null;

        if (layoutGroupIdsByInstance.TryGetValue(group, out var gid) &&
            layoutGridState.Peek().Groups.TryGetValue(gid, out var gRec))
        {
            foreach (var mruViewId in gRec.MruViewIds)
            {
                if (string.Equals(mruViewId, closingTab.EditorId, StringComparison.Ordinal))
                    continue;
                var match = remaining.FirstOrDefault(t => string.Equals(t.EditorId, mruViewId, StringComparison.Ordinal));
                if (match is not null)
                    return match;
            }
        }

        return siblingsBefore.ElementAtOrDefault(oldIndex + 1) ?? siblingsBefore.ElementAtOrDefault(oldIndex - 1);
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
            var liveSet = new HashSet<EditorGroup>(liveGroups, ReferenceEqualityComparer.Instance);

            // Collapse groups removed via legacy paths (e.g. CloseTabCore).
            var currentLeaves = new List<string>();
            root.CollectLeafGroupIds(currentLeaves);
            foreach (var leafId in currentLeaves)
            {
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
            foreach (var group in liveGroups)
            {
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

        foreach (var groupId in leafIds)
        {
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

            var groupTabs = liveTabs.Where(t => ReferenceEquals(t.Group, desktopGroup) && !t.Session.IsDisposed).ToArray();
            var orderedIds = ImmutableArray.CreateBuilder<string>(groupTabs.Length);

            foreach (var tab in groupTabs)
            {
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

            var ordered = orderedIds.ToImmutable();
            if (ordered.Length == 0)
            {
                groupsBuilder[groupId] = new EditorGroupRecord(
                    groupId,
                    ImmutableArray<string>.Empty,
                    null,
                    null,
                    ImmutableArray<string>.Empty);
                continue;
            }

            string? selectedId = desktopGroup.Selected.Peek() is { } sel && ordered.Contains(sel.EditorId, StringComparer.Ordinal)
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
        var leafIds = new List<string>();
        root.CollectLeafGroupIds(leafIds);
        var orderedGroups = new List<EditorGroup>(leafIds.Count);
        foreach (var id in leafIds)
        {
            if (layoutGroupsById.TryGetValue(id, out var g))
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
        var existing = new HashSet<string>(StringComparer.Ordinal);
        root.CollectSplitIds(existing);
        int next = layoutSplitCounter + 1;
        while (existing.Contains($"s{next}"))
            next++;
        if (mutateCounter)
            layoutSplitCounter = next;
        return $"s{next}";
    }

    private Ref<Element> GetOrCreateSplitRef(string splitId)
    {
        if (!layoutSplitRefs.TryGetValue(splitId, out var r))
        {
            r = new Ref<Element>();
            layoutSplitRefs[splitId] = r;
        }
        return r;
    }

    private void PruneUnusedSplitRefs(LayoutNode root)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        root.CollectSplitIds(active);
        foreach (var key in layoutSplitRefs.Keys.ToArray())
        {
            if (!active.Contains(key))
                layoutSplitRefs.Remove(key);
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

        return false;
    }

    private static bool CollapseLayoutLeaf(
        LayoutNode node,
        string removeGroupId,
        out LayoutNode? result,
        out LayoutNode? promotedSibling)
    {
        switch (node)
        {
            case LeafLayoutNode leaf:
                if (string.Equals(leaf.GroupId, removeGroupId, StringComparison.Ordinal))
                {
                    result = null;
                    promotedSibling = null;
                    return true;
                }
                result = node;
                promotedSibling = null;
                return false;

            case SplitLayoutNode split:
                if (CollapseLayoutLeaf(split.First, removeGroupId, out var newFirst, out var firstSibling))
                {
                    if (newFirst is null)
                    {
                        result = split.Second;
                        promotedSibling = split.Second;
                    }
                    else
                    {
                        result = split with { First = newFirst };
                        promotedSibling = firstSibling;
                    }
                    return true;
                }

                if (CollapseLayoutLeaf(split.Second, removeGroupId, out var newSecond, out var secondSibling))
                {
                    if (newSecond is null)
                    {
                        result = split.First;
                        promotedSibling = split.First;
                    }
                    else
                    {
                        result = split with { Second = newSecond };
                        promotedSibling = secondSibling;
                    }
                    return true;
                }

                result = node;
                promotedSibling = null;
                return false;

            default:
                result = node;
                promotedSibling = null;
                return false;
        }
    }

    private static ImmutableArray<string> MoveToFrontOfMru(
        IReadOnlyList<string> currentMru,
        string frontViewId,
        IReadOnlyList<string> validOrdered)
    {
        var validSet = new HashSet<string>(validOrdered, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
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
                !lg.OrderedViewIds.SequenceEqual(rg.OrderedViewIds, StringComparer.Ordinal) ||
                !lg.MruViewIds.SequenceEqual(rg.MruViewIds, StringComparer.Ordinal))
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

    private sealed class NestedEditorGridHost(Workbench owner) : Component
    {
        private Workbench owner = owner;
        private UIRoot? mountedRoot;

        protected override string? GlobalStyleSheet => owner.IsMounted ? null : Styles();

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
                var d = Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
                owner.dispatcher = d;
                owner.uiDispatcher.Attach(d, () => IsMounted);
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
