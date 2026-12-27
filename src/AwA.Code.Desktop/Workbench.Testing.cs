using System.Globalization;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Testing;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Wave 29 Track 29B Testing Explorer orchestration for <see cref="Workbench"/>:
/// coordinates native multi-language discovery &amp; execution (<see cref="WorkspaceTestDiscoveryService"/>
/// and <see cref="WorkspaceTestRunnerService"/>), unifies registered VS Code extension
/// <c>MainThreadTesting</c> controllers, enforces Workspace Trust fail-closed execution,
/// and provides live reactive state for <see cref="TestingView"/> and the Activity Bar badge.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    private const int MaxRecentNativeTestOutputLines = 200;

    private static readonly SystemTestProcessRunner DefaultTestProcessRunner = new();

    private readonly State<WorkspaceTestSnapshot> nativeTestSnapshot = new(WorkspaceTestSnapshot.Empty(""));
    private readonly State<bool> testingDiscovering = new(false);
    private readonly State<bool> testingRunning = new(false);
    private readonly State<string> testingFilterText = new("");
    private readonly State<string> testingStatusFilter = new("all");
    private readonly State<string?> selectedTestNodeId = new((string?)null);
    private readonly HashSet<string> selectedTestNodeIds = [with(StringComparer.Ordinal)];
    private readonly State<bool> testingMultiSelectMode = new(false);
    private readonly State<int> testingSelectionRevision = new(0);
    private string? testingSelectionAnchorId;
    private readonly State<string> testingStatusMessage = new("");
    private readonly State<int> testingExpandedRevision = new(0);
    private readonly HashSet<string> testingCollapsedNodeIds = [with(StringComparer.Ordinal)];
    private readonly Lock testingRunGate = new();
    private CancellationTokenSource? activeTestingCts;
    private readonly List<string> recentNativeTestOutput = [with(capacity: 128)];
    private int testingDisposed;

    // ---- Pluggable Test Overrides ----

    internal ITestProcessRunner? TestProcessRunnerOverrideForTesting { get; set; }
    internal WorkspaceTestDiscoveryOptions? TestDiscoveryOptionsOverrideForTesting { get; set; }

    internal void AttachExtensionTestingClientForTesting(ExtensionHostClient client, long generation) =>
        extensions.AttachTerminalTestingDebugClient(client, generation);

    internal void ResetExtensionTestingForGenerationForTesting(long generation) =>
        extensions.ResetTerminalTestingDebugForGeneration(generation);

    // ---- Reactive State Accessors for TestingView & Shell Wiring ----

    internal State<WorkspaceTestSnapshot> NativeTestSnapshotState => nativeTestSnapshot;
    internal State<bool> TestingDiscoveringState => testingDiscovering;
    internal State<bool> TestingRunningState => testingRunning;
    internal State<string> TestingFilterTextState => testingFilterText;
    internal State<string> TestingStatusFilterState => testingStatusFilter;
    internal State<string?> SelectedTestNodeIdState => selectedTestNodeId;
    internal State<bool> TestingMultiSelectModeState => testingMultiSelectMode;
    internal State<int> TestingSelectionRevisionState => testingSelectionRevision;
    internal State<string> TestingStatusMessageState => testingStatusMessage;
    internal State<int> TestingExpandedRevisionState => testingExpandedRevision;

    public WorkspaceTestSnapshot NativeTestSnapshot => nativeTestSnapshot.Peek();
    public bool IsTestingDiscovering => testingDiscovering.Peek();
    public bool IsTestingRunning => testingRunning.Peek();
    public string TestingFilterText => testingFilterText.Peek();
    public string TestingStatusFilter => testingStatusFilter.Peek();
    public string? SelectedTestNodeId => selectedTestNodeId.Peek();
    public IReadOnlyCollection<string> SelectedTestNodeIds => selectedTestNodeIds;
    public int SelectedTestNodeCount => selectedTestNodeIds.Count;
    public bool IsTestingMultiSelectMode => testingMultiSelectMode.Peek();
    public bool IsTestingMultiSelectActive => testingMultiSelectMode.Peek() || selectedTestNodeIds.Count > 0;
    public string TestingStatusMessage => testingStatusMessage.Peek();

    public IReadOnlyList<string> RecentNativeTestOutput
    {
        get
        {
            lock (testingRunGate)
            {
                return recentNativeTestOutput.Count == 0
                    ? []
                    : [.. recentNativeTestOutput];
            }
        }
    }

    // ---- Unified Native + Extension Snapshot Projection ----

    /// <summary>
    /// Returns the unified workspace test tree merging native discovered/executed tests with all
    /// currently registered VS Code extension <c>MainThreadTesting</c> controllers, recomputing
    /// leaf-level summary counts across both sources.
    /// </summary>
    public WorkspaceTestSnapshot GetUnifiedTestSnapshotOnUi()
    {
        var native = nativeTestSnapshot.Peek();
        var workspaceRoot = !string.IsNullOrWhiteSpace(native.WorkspaceRoot)
            ? native.WorkspaceRoot
            : (ResolveTestingWorkspaceRoot() ?? string.Empty);

        var extControllers = RegisteredExtensionTestControllers;
        if (extControllers.Count == 0)
        {
            return string.Equals(native.WorkspaceRoot, workspaceRoot, StringComparison.Ordinal)
                ? native
                : native with { WorkspaceRoot = workspaceRoot };
        }

        var extStates = GetExtensionTestStates();
        List<WorkspaceTestNode> mergedRoots = [with(capacity: native.Roots.Count + extControllers.Count), .. native.Roots];

        for (int i = 0; i < extControllers.Count; i++)
        {
            var controller = extControllers[i];
            var extRoot = BuildExtensionControllerRootNode(controller, extStates);
            mergedRoots.Add(extRoot);
        }

        var summary = WorkspaceTestRunSummary.FromRoots(mergedRoots);
        return new WorkspaceTestSnapshot(workspaceRoot, mergedRoots, summary, DateTimeOffset.UtcNow);
    }

    private WorkspaceTestNode BuildExtensionControllerRootNode(
        ExtensionTestControllerSnapshot controller,
        IReadOnlyDictionary<string, ExtensionTestStateEntry> extStates)
    {
        var items = GetExtensionTestItems(controller.ControllerId);
        if (items.Count == 0)
        {
            return new WorkspaceTestNode(
                Id: BuildExtensionControllerNodeId(controller.ControllerId),
                Label: string.IsNullOrWhiteSpace(controller.Label) ? controller.ControllerId : controller.Label,
                Detail: L("testing.detail.extension"),
                Framework: WorkspaceTestFramework.Extension,
                ProjectOrSuitePath: controller.ControllerId,
                FilePath: null,
                LineNumber: 1,
                FullyQualifiedName: controller.ControllerId,
                IsContainer: true,
                Children: [],
                State: WorkspaceTestRunState.Idle);
        }

        Dictionary<string, ExtensionTestItemData> itemsById = [with(capacity: items.Count, StringComparer.Ordinal)];
        for (int i = 0; i < items.Count; i++)
            itemsById[items[i].Id] = items[i];

        List<ExtensionTestItemData> topLevel = [];
        Dictionary<string, List<ExtensionTestItemData>> childrenByParent = [with(StringComparer.Ordinal)];

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var parentId = item.ParentId;
            if (string.IsNullOrEmpty(parentId)
                || string.Equals(parentId, controller.ControllerId, StringComparison.Ordinal)
                || string.Equals(parentId, item.Id, StringComparison.Ordinal)
                || !itemsById.ContainsKey(parentId))
            {
                topLevel.Add(item);
            }
            else
            {
                if (!childrenByParent.TryGetValue(parentId, out var list))
                {
                    list = [];
                    childrenByParent[parentId] = list;
                }
                list.Add(item);
            }
        }

        HashSet<string> visited = [with(capacity: items.Count, StringComparer.Ordinal)];
        List<WorkspaceTestNode> childNodes = [with(capacity: topLevel.Count)];
        for (int i = 0; i < topLevel.Count; i++)
        {
            if (BuildExtensionItemNode(controller.ControllerId, topLevel[i], childrenByParent, extStates, visited) is { } built)
                childNodes.Add(built);
        }

        var aggregateState = AggregateContainerState(childNodes);
        var totalDuration = SumContainerDurationMs(childNodes);
        var label = string.IsNullOrWhiteSpace(controller.Label) ? controller.ControllerId : controller.Label;

        return new WorkspaceTestNode(
            Id: BuildExtensionControllerNodeId(controller.ControllerId),
            Label: label,
            Detail: L("testing.detail.extension"),
            Framework: WorkspaceTestFramework.Extension,
            ProjectOrSuitePath: controller.ControllerId,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: controller.ControllerId,
            IsContainer: true,
            Children: childNodes,
            State: aggregateState,
            DurationMs: totalDuration);
    }

    private static WorkspaceTestNode? BuildExtensionItemNode(
        string controllerId,
        ExtensionTestItemData item,
        Dictionary<string, List<ExtensionTestItemData>> childrenByParent,
        IReadOnlyDictionary<string, ExtensionTestStateEntry> extStates,
        HashSet<string> visited)
    {
        if (!visited.Add(item.Id))
            return null;

        List<WorkspaceTestNode> childNodes = [];
        if (childrenByParent.TryGetValue(item.Id, out var rawChildren) && rawChildren.Count > 0)
        {
            childNodes = [with(capacity: rawChildren.Count)];
            for (int i = 0; i < rawChildren.Count; i++)
            {
                if (BuildExtensionItemNode(controllerId, rawChildren[i], childrenByParent, extStates, visited) is { } child)
                    childNodes.Add(child);
            }
        }

        bool isContainer = childNodes.Count > 0;
        if (!extStates.TryGetValue(item.Id, out var stateEntry) && !string.IsNullOrEmpty(item.LocalId))
            extStates.TryGetValue(item.LocalId, out stateEntry);

        var mappedState = stateEntry is not null
            ? MapExtensionTestState(stateEntry.State)
            : (item.Busy
                ? WorkspaceTestRunState.Running
                : (!string.IsNullOrWhiteSpace(item.Error) ? WorkspaceTestRunState.Errored : WorkspaceTestRunState.Idle));

        if (isContainer && mappedState == WorkspaceTestRunState.Idle)
            mappedState = AggregateContainerState(childNodes);

        double? durationMs = stateEntry?.DurationMs ?? (isContainer ? SumContainerDurationMs(childNodes) : null);
        string? errorMessage = !string.IsNullOrWhiteSpace(stateEntry?.Message)
            ? stateEntry.Message!.Trim()
            : (!string.IsNullOrWhiteSpace(item.Error) ? item.Error!.Trim() : null);

        IReadOnlyList<TestStackFrame>? stackFrames = null;
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            var parsed = WorkspaceTestRunnerService.ParseStackFrames(errorMessage);
            if (parsed.Count > 0)
                stackFrames = parsed;
        }

        string? filePath = item.Uri is { IsFile: true } fileUri ? fileUri.LocalPath : null;
        int lineNumber = item.Range is { } range ? Math.Max(1, range.StartLineNumber) : 1;

        return new WorkspaceTestNode(
            Id: BuildExtensionItemNodeId(controllerId, item.Id),
            Label: string.IsNullOrWhiteSpace(item.Label) ? item.LocalId : item.Label,
            Detail: string.IsNullOrWhiteSpace(item.Description) ? null : item.Description,
            Framework: WorkspaceTestFramework.Extension,
            ProjectOrSuitePath: controllerId,
            FilePath: filePath,
            LineNumber: lineNumber,
            FullyQualifiedName: item.Id,
            IsContainer: isContainer,
            Children: childNodes,
            State: mappedState,
            DurationMs: durationMs,
            ErrorMessage: errorMessage,
            StackFrames: stackFrames);
    }

    private static WorkspaceTestRunState MapExtensionTestState(ExtensionTestResultState state) => state switch
    {
        ExtensionTestResultState.Queued => WorkspaceTestRunState.Queued,
        ExtensionTestResultState.Running => WorkspaceTestRunState.Running,
        ExtensionTestResultState.Passed => WorkspaceTestRunState.Passed,
        ExtensionTestResultState.Failed => WorkspaceTestRunState.Failed,
        ExtensionTestResultState.Skipped => WorkspaceTestRunState.Skipped,
        ExtensionTestResultState.Errored => WorkspaceTestRunState.Errored,
        _ => WorkspaceTestRunState.Idle,
    };

    private static string BuildExtensionControllerNodeId(string controllerId) =>
        $"ext:{controllerId}";

    private static string BuildExtensionItemNodeId(string controllerId, string itemId) =>
        $"ext:{controllerId}:{itemId}";

    // ---- Discovery & Execution APIs ----

    /// <summary>
    /// Discovers native tests across the active workspace off the UI thread, preserving prior run
    /// outcomes for unchanged leaf test IDs in the same workspace. Never throws on missing or empty workspaces.
    /// </summary>
    public async Task<WorkspaceTestSnapshot> RefreshWorkspaceTestsAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted)
            return GetUnifiedTestSnapshotOnUi();

        var workspaceRootsToScan = ResolveTestingWorkspaceRoots();
        if (workspaceRootsToScan.Count == 0)
        {
            var workspaceRoot = ResolveTestingWorkspaceRoot();
            var empty = WorkspaceTestSnapshot.Empty(workspaceRoot ?? string.Empty);
            await CommitTestingUiMutationAsync(() =>
            {
                nativeTestSnapshot.Value = empty;
                testingDiscovering.Value = false;
                testingStatusMessage.Value = string.Empty;
            }, CancellationToken.None).ConfigureAwait(false);
            return GetUnifiedTestSnapshotOnUi();
        }

        var capturedEpoch = WorkspaceEpoch;
        var previousSnapshot = nativeTestSnapshot.Peek();

        await CommitTestingUiMutationAsync(() =>
        {
            testingDiscovering.Value = true;
            testingStatusMessage.Value = L("testing.status.scanning");
        }, ct).ConfigureAwait(false);

        try
        {
            var discovery = new WorkspaceTestDiscoveryService(TestDiscoveryOptionsOverrideForTesting);
            WorkspaceTestSnapshot discovered;
            if (workspaceRootsToScan.Count == 1)
            {
                discovered = await discovery.DiscoverAsync(workspaceRootsToScan[0], ct).ConfigureAwait(false);
            }
            else
            {
                List<WorkspaceTestNode> combinedRoots = [];
                Dictionary<string, int> rootIndexById = [with(StringComparer.Ordinal)];
                for (int r = 0; r < workspaceRootsToScan.Count; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    var rootSnap = await discovery.DiscoverAsync(workspaceRootsToScan[r], ct).ConfigureAwait(false);
                    for (int n = 0; n < rootSnap.Roots.Count; n++)
                    {
                        var node = rootSnap.Roots[n];
                        if (!rootIndexById.TryGetValue(node.Id, out int existingIdx))
                        {
                            rootIndexById[node.Id] = combinedRoots.Count;
                            combinedRoots.Add(node);
                        }
                        else
                        {
                            combinedRoots[existingIdx] = MergeTestContainerChildren(combinedRoots[existingIdx], node);
                        }
                    }
                }

                discovered = new WorkspaceTestSnapshot(
                    workspaceRootsToScan[0],
                    combinedRoots,
                    WorkspaceTestRunSummary.FromRoots(combinedRoots),
                    DateTimeOffset.UtcNow);
            }

            if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted || WorkspaceEpoch != capturedEpoch)
                return GetUnifiedTestSnapshotOnUi();

            var merged = MergePreservedLeafOutcomes(previousSnapshot, discovered);
            await CommitTestingUiMutationAsync(() =>
            {
                nativeTestSnapshot.Value = merged;
                testingDiscovering.Value = false;
                if (string.Equals(testingStatusMessage.Peek(), L("testing.status.scanning"), StringComparison.Ordinal))
                    testingStatusMessage.Value = string.Empty;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CommitTestingUiMutationAsync(() =>
            {
                testingDiscovering.Value = false;
                if (string.Equals(testingStatusMessage.Peek(), L("testing.status.scanning"), StringComparison.Ordinal))
                    testingStatusMessage.Value = string.Empty;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "workbench.testing.discover_failed",
                ex,
                scopeId: WindowId.Value,
                epoch: capturedEpoch);

            await CommitTestingUiMutationAsync(() =>
            {
                testingDiscovering.Value = false;
                testingStatusMessage.Value = L("testing.status.scanFailed", ex.Message);
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return GetUnifiedTestSnapshotOnUi();
    }

    /// <summary>
    /// Runs all discovered native workspace tests and all registered extension test controllers.
    /// Fail-closed in Restricted Mode (never launches any child process when untrusted).
    /// </summary>
    public async Task<WorkspaceTestSnapshot> RunAllWorkspaceTestsAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted)
            return GetUnifiedTestSnapshotOnUi();

        if (!IsWorkspaceTrusted)
            return await RejectUntrustedTestingExecutionAsync().ConfigureAwait(false);

        var currentNative = nativeTestSnapshot.Peek();
        if (currentNative.Roots.Count == 0 && !string.IsNullOrWhiteSpace(ResolveTestingWorkspaceRoot()))
        {
            await RefreshWorkspaceTestsAsync(ct).ConfigureAwait(false);
            currentNative = nativeTestSnapshot.Peek();
        }

        var extControllers = RegisteredExtensionTestControllers;
        if (currentNative.Summary.Total == 0 && extControllers.Count == 0)
        {
            await CommitTestingUiMutationAsync(() =>
            {
                testingRunning.Value = false;
                testingStatusMessage.Value = L("testing.status.noRunnable");
            }, CancellationToken.None).ConfigureAwait(false);
            return GetUnifiedTestSnapshotOnUi();
        }

        using var runScope = BeginTestingRunScope(ct);
        var linkedCt = runScope.Token;
        var capturedEpoch = WorkspaceEpoch;

        await CommitTestingUiMutationAsync(() =>
        {
            testingRunning.Value = true;
            testingStatusMessage.Value = L("testing.status.runningAll");
        }, CancellationToken.None).ConfigureAwait(false);

        WorkspaceTestSnapshot? updatedNative = null;
        try
        {
            if (currentNative.Summary.Total > 0)
            {
                var runner = CreateNativeTestRunner();
                updatedNative = await runner.RunAsync(
                    currentNative,
                    targetNodeIds: null,
                    onProgress: progress => PostTestingProgressSnapshot(progress, capturedEpoch, linkedCt),
                    onOutputLine: AppendNativeTestOutputLine,
                    ct: linkedCt).ConfigureAwait(false);
            }

            if (!linkedCt.IsCancellationRequested && extControllers.Count > 0)
            {
                for (int i = 0; i < extControllers.Count; i++)
                {
                    if (linkedCt.IsCancellationRequested)
                        break;
                    var ctrl = extControllers[i];
                    var profileId = SelectExtensionRunProfileId(ctrl);
                    await RunExtensionTestsAsync(ctrl.ControllerId, profileId, includeIds: null, linkedCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on user cancel or teardown.
        }
        finally
        {
            await FinalizeTestingRunAsync(updatedNative, capturedEpoch, linkedCt.IsCancellationRequested).ConfigureAwait(false);
        }

        return GetUnifiedTestSnapshotOnUi();
    }

    /// <summary>
    /// Re-runs every leaf test currently in <see cref="WorkspaceTestRunState.Failed"/> or
    /// <see cref="WorkspaceTestRunState.Errored"/> state across native and extension test trees.
    /// </summary>
    public async Task<WorkspaceTestSnapshot> RunFailedWorkspaceTestsAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted)
            return GetUnifiedTestSnapshotOnUi();

        if (!IsWorkspaceTrusted)
            return await RejectUntrustedTestingExecutionAsync().ConfigureAwait(false);

        var unified = GetUnifiedTestSnapshotOnUi();
        List<string> nativeFailedIds = [];
        Dictionary<string, List<string>> extFailedByController = [with(StringComparer.Ordinal)];
        CollectFailedLeafIds(unified.Roots, nativeFailedIds, extFailedByController);

        int totalFailedCount = nativeFailedIds.Count;
        foreach (var kv in extFailedByController)
            totalFailedCount += kv.Value.Count;

        if (totalFailedCount == 0)
        {
            await CommitTestingUiMutationAsync(() =>
            {
                testingRunning.Value = false;
                testingStatusMessage.Value = L("testing.status.noFailed");
            }, CancellationToken.None).ConfigureAwait(false);
            return unified;
        }

        using var runScope = BeginTestingRunScope(ct);
        var linkedCt = runScope.Token;
        var capturedEpoch = WorkspaceEpoch;

        await CommitTestingUiMutationAsync(() =>
        {
            testingRunning.Value = true;
            testingStatusMessage.Value = L("testing.status.rerunningFailed", totalFailedCount);
        }, CancellationToken.None).ConfigureAwait(false);

        WorkspaceTestSnapshot? updatedNative = null;
        try
        {
            if (nativeFailedIds.Count > 0)
            {
                var currentNative = nativeTestSnapshot.Peek();
                var runner = CreateNativeTestRunner();
                updatedNative = await runner.RunAsync(
                    currentNative,
                    targetNodeIds: nativeFailedIds,
                    onProgress: progress => PostTestingProgressSnapshot(progress, capturedEpoch, linkedCt),
                    onOutputLine: AppendNativeTestOutputLine,
                    ct: linkedCt).ConfigureAwait(false);
            }

            if (!linkedCt.IsCancellationRequested && extFailedByController.Count > 0)
            {
                foreach (var (controllerId, itemIds) in extFailedByController)
                {
                    if (linkedCt.IsCancellationRequested)
                        break;
                    var profileId = ResolveExtensionRunProfileId(controllerId);
                    await RunExtensionTestsAsync(controllerId, profileId, includeIds: itemIds, linkedCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on user cancel or teardown.
        }
        finally
        {
            await FinalizeTestingRunAsync(updatedNative, capturedEpoch, linkedCt.IsCancellationRequested).ConfigureAwait(false);
        }

        return GetUnifiedTestSnapshotOnUi();
    }

    /// <summary>
    /// Runs a single workspace test node (container or leaf) by its unified <paramref name="nodeId"/>,
    /// dispatching extension nodes (<c>ext:&lt;controllerId&gt;</c> / <c>ext:&lt;controllerId&gt;:&lt;itemId&gt;</c>)
    /// to <see cref="RunExtensionTestsAsync"/> and native nodes to <see cref="WorkspaceTestRunnerService"/>.
    /// Fail-closed in Restricted Mode.
    /// </summary>
    public Task<WorkspaceTestSnapshot> RunWorkspaceTestNodeAsync(string nodeId, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(nodeId)
            ? Task.FromResult(GetUnifiedTestSnapshotOnUi())
            : RunWorkspaceTestNodesAsync([nodeId], ct);

    /// <summary>
    /// Runs one or more selected workspace test nodes (containers or leaves) in a single batch (#63),
    /// dispatching extension nodes to <see cref="RunExtensionTestsAsync"/> and native nodes to
    /// <see cref="WorkspaceTestRunnerService"/>. Fail-closed in Restricted Mode.
    /// </summary>
    public async Task<WorkspaceTestSnapshot> RunWorkspaceTestNodesAsync(
        IReadOnlyList<string> nodeIds,
        CancellationToken ct = default)
    {
        if (nodeIds is null || nodeIds.Count == 0 || Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted)
            return GetUnifiedTestSnapshotOnUi();

        if (!IsWorkspaceTrusted)
            return await RejectUntrustedTestingExecutionAsync().ConfigureAwait(false);

        List<string> nativeIds = [];
        HashSet<string> seenNative = [with(StringComparer.Ordinal)];
        Dictionary<string, List<string>?> extByController = [with(StringComparer.Ordinal)];

        for (int i = 0; i < nodeIds.Count; i++)
        {
            var id = nodeIds[i];
            if (string.IsNullOrWhiteSpace(id))
                continue;

            if (TryParseExtensionTestNodeId(id, out var controllerId, out var extItemId))
            {
                if (string.IsNullOrEmpty(extItemId))
                {
                    // Whole controller root selected: null includeIds runs all tests for that controller.
                    extByController[controllerId] = null;
                }
                else if (!extByController.TryGetValue(controllerId, out var existing))
                {
                    extByController[controllerId] = [extItemId];
                }
                else if (existing is not null && !existing.Contains(extItemId, StringComparer.Ordinal))
                {
                    existing.Add(extItemId);
                }
            }
            else if (seenNative.Add(id))
            {
                nativeIds.Add(id);
            }
        }

        int totalTargets = nativeIds.Count;
        foreach (var kv in extByController)
            totalTargets += kv.Value?.Count ?? 1;

        if (totalTargets == 0)
            return GetUnifiedTestSnapshotOnUi();

        using var runScope = BeginTestingRunScope(ct);
        var linkedCt = runScope.Token;
        var capturedEpoch = WorkspaceEpoch;

        await CommitTestingUiMutationAsync(() =>
        {
            testingRunning.Value = true;
            testingStatusMessage.Value = totalTargets > 1
                ? L("testing.status.runningSelectedCount", totalTargets)
                : L("testing.status.runningSelected");
        }, CancellationToken.None).ConfigureAwait(false);

        WorkspaceTestSnapshot? updatedNative = null;
        try
        {
            if (nativeIds.Count > 0)
            {
                var currentNative = nativeTestSnapshot.Peek();
                var runner = CreateNativeTestRunner();
                updatedNative = await runner.RunAsync(
                    currentNative,
                    targetNodeIds: nativeIds,
                    onProgress: progress => PostTestingProgressSnapshot(progress, capturedEpoch, linkedCt),
                    onOutputLine: AppendNativeTestOutputLine,
                    ct: linkedCt).ConfigureAwait(false);
            }

            if (!linkedCt.IsCancellationRequested && extByController.Count > 0)
            {
                foreach (var (controllerId, itemIds) in extByController)
                {
                    if (linkedCt.IsCancellationRequested)
                        break;
                    var profileId = ResolveExtensionRunProfileId(controllerId);
                    await RunExtensionTestsAsync(controllerId, profileId, itemIds, linkedCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on user cancel or teardown.
        }
        finally
        {
            await FinalizeTestingRunAsync(updatedNative, capturedEpoch, linkedCt.IsCancellationRequested).ConfigureAwait(false);
        }

        return GetUnifiedTestSnapshotOnUi();
    }

    /// <summary>
    /// Cancels any active native or extension workspace test execution and immediately clears running state.
    /// </summary>
    public void CancelWorkspaceTestRunOnUi()
    {
        CancelActiveTestingCtsOnly(clearOutput: false);

        RunTestingUiMutation(() =>
        {
            testingRunning.Value = false;
            testingStatusMessage.Value = L("testing.status.cancelled");
        });
    }

    /// <summary>
    /// Opens <paramref name="filePath"/> in the active editor group and jumps the cursor to
    /// <c>(Math.Max(1, lineNumber), 1)</c>. Resolves relative stack-trace paths against the workspace root
    /// and discovered project directories when needed.
    /// </summary>
    public async Task<bool> NavigateToTestSourceAsync(string filePath, int lineNumber, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted)
            return false;

        var resolvedPath = ResolveExistingTestSourcePath(filePath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return false;

        Uri targetUri;
        try
        {
            targetUri = new Uri(resolvedPath);
        }
        catch
        {
            return false;
        }

        int targetLine = Math.Max(1, lineNumber);
        return await NavigateToFileRangeAsync(
            targetUri,
            startLineNumber: targetLine,
            startColumn: 1,
            endLineNumber: targetLine,
            endColumn: 1,
            selectionSource: "testing",
            ct: ct).ConfigureAwait(false);
    }

    // ---- UI State Mutation Helpers ----

    public void SetTestingFilterTextOnUi(string? text)
    {
        var normalized = text ?? string.Empty;
        RunTestingUiMutation(() =>
        {
            if (!string.Equals(testingFilterText.Peek(), normalized, StringComparison.Ordinal))
                testingFilterText.Value = normalized;
        });
    }

    public void SetTestingStatusFilterOnUi(string statusFilter)
    {
        var normalized = NormalizeTestingStatusFilter(statusFilter);
        RunTestingUiMutation(() =>
        {
            if (!string.Equals(testingStatusFilter.Peek(), normalized, StringComparison.Ordinal))
                testingStatusFilter.Value = normalized;
        });
    }

    public void ToggleTestingNodeExpandedOnUi(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return;

        RunTestingUiMutation(() =>
        {
            if (!testingCollapsedNodeIds.Add(nodeId))
                testingCollapsedNodeIds.Remove(nodeId);
            testingExpandedRevision.Value = testingExpandedRevision.Peek() + 1;
        });
    }

    public void SetTestingMultiSelectModeOnUi(bool enabled)
    {
        RunTestingUiMutation(() =>
        {
            if (testingMultiSelectMode.Peek() != enabled)
                testingMultiSelectMode.Value = enabled;

            if (!enabled && selectedTestNodeIds.Count > 0)
            {
                selectedTestNodeIds.Clear();
                testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
            }
        });
    }

    public void ToggleTestingMultiSelectModeOnUi()
    {
        RunTestingUiMutation(() =>
        {
            if (testingMultiSelectMode.Peek() || selectedTestNodeIds.Count > 0)
            {
                testingMultiSelectMode.Value = false;
                if (selectedTestNodeIds.Count > 0)
                {
                    selectedTestNodeIds.Clear();
                    testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
                }
            }
            else
            {
                testingMultiSelectMode.Value = true;
            }
        });
    }

    public void SelectTestingNodeOnUi(string? nodeId)
    {
        var normalized = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
        RunTestingUiMutation(() =>
        {
            bool clearedMultiSelection = false;
            if (!testingMultiSelectMode.Peek() && selectedTestNodeIds.Count > 0)
            {
                selectedTestNodeIds.Clear();
                clearedMultiSelection = true;
            }

            testingSelectionAnchorId = normalized;
            if (!string.Equals(selectedTestNodeId.Peek(), normalized, StringComparison.Ordinal))
                selectedTestNodeId.Value = normalized;
            if (clearedMultiSelection)
                testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
        });
    }

    public void ToggleTestingNodeSelectionOnUi(string nodeId) =>
        ToggleTestingNodeSelectionCoreOnUi(nodeId, promoteFocusedSelection: false);

    internal void ToggleTestingNodeSelectionFromRowClickOnUi(string nodeId) =>
        ToggleTestingNodeSelectionCoreOnUi(nodeId, promoteFocusedSelection: true);

    private void ToggleTestingNodeSelectionCoreOnUi(string nodeId, bool promoteFocusedSelection)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return;

        RunTestingUiMutation(() =>
        {
            if (promoteFocusedSelection
                && selectedTestNodeIds.Count == 0
                && selectedTestNodeId.Peek() is { Length: > 0 } currentFocused
                && !string.Equals(currentFocused, nodeId, StringComparison.Ordinal))
            {
                selectedTestNodeIds.Add(currentFocused);
            }

            if (!selectedTestNodeIds.Add(nodeId))
                selectedTestNodeIds.Remove(nodeId);

            testingSelectionAnchorId = nodeId;
            if (selectedTestNodeIds.Contains(nodeId))
            {
                selectedTestNodeId.Value = nodeId;
            }
            else
            {
                string? fallback = null;
                foreach (var remaining in selectedTestNodeIds)
                {
                    fallback = remaining;
                    break;
                }
                selectedTestNodeId.Value = fallback;
            }
            testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
        });
    }

    public void SelectTestingNodeRangeOnUi(string targetNodeId, IReadOnlyList<string> visibleOrderedNodeIds)
    {
        if (string.IsNullOrWhiteSpace(targetNodeId))
            return;

        RunTestingUiMutation(() =>
        {
            var anchor = testingSelectionAnchorId ?? selectedTestNodeId.Peek();
            int startIdx = -1;
            int endIdx = -1;
            if (visibleOrderedNodeIds is { Count: > 0 } && !string.IsNullOrWhiteSpace(anchor))
            {
                for (int i = 0; i < visibleOrderedNodeIds.Count; i++)
                {
                    if (string.Equals(visibleOrderedNodeIds[i], anchor, StringComparison.Ordinal))
                        startIdx = i;
                    if (string.Equals(visibleOrderedNodeIds[i], targetNodeId, StringComparison.Ordinal))
                        endIdx = i;
                }
            }

            if (startIdx >= 0 && endIdx >= 0)
            {
                int lo = Math.Min(startIdx, endIdx);
                int hi = Math.Max(startIdx, endIdx);
                for (int i = lo; i <= hi; i++)
                    selectedTestNodeIds.Add(visibleOrderedNodeIds[i]);
            }
            else
            {
                selectedTestNodeIds.Add(targetNodeId);
            }

            testingSelectionAnchorId ??= targetNodeId;
            selectedTestNodeId.Value = targetNodeId;
            testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
        });
    }

    internal bool IsTestingNodeSelectedOnUi(string nodeId) =>
        !string.IsNullOrEmpty(nodeId) && selectedTestNodeIds.Contains(nodeId);

    /// <summary>
    /// Computes the Activity Bar badge count for Testing: returns the failed count when &gt; 0,
    /// otherwise the running count when &gt; 0, otherwise 0.
    /// </summary>
    public int GetTestingActivityBadgeCountOnUi()
    {
        if (uiDispatcher.CheckAccess())
        {
            _ = nativeTestSnapshot.Value;
            _ = RegisteredExtensionTestControllersState.Value;
            _ = ExtensionTestingRevisionState.Value;
            _ = testingRunning.Value;
        }

        var summary = GetUnifiedTestSnapshotOnUi().Summary;
        if (summary.Failed > 0)
            return summary.Failed;
        if (summary.Running > 0)
            return summary.Running;
        return 0;
    }

    internal bool IsTestingNodeCollapsedOnUi(string nodeId) =>
        !string.IsNullOrEmpty(nodeId) && testingCollapsedNodeIds.Contains(nodeId);

    // ---- UI Trigger Entry Points (Workspace Trust Prompt + Background Tracking) ----

    internal void TriggerRefreshWorkspaceTestsFromUi()
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DiagnosticCategories.Workspace,
            "workbench.testing.refresh_ui",
            RefreshWorkspaceTestsAsync(),
            WorkspaceEpoch);
    }

    internal void TriggerRunAllWorkspaceTestsFromUi() =>
        TriggerRunWorkspaceTestsFromUi(nodeId: null, failedOnly: false);

    internal void TriggerRunFailedWorkspaceTestsFromUi() =>
        TriggerRunWorkspaceTestsFromUi(nodeId: null, failedOnly: true);

    internal void TriggerRunWorkspaceTestNodeFromUi(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return;
        TriggerRunWorkspaceTestsFromUi(nodeId: nodeId, failedOnly: false);
    }

    internal void TriggerRunSelectedWorkspaceTestsFromUi()
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        string[] targets = [.. selectedTestNodeIds];
        if (targets.Length == 0 && selectedTestNodeId.Peek() is { Length: > 0 } single)
            targets = [single];
        if (targets.Length == 0)
            return;

        if (!IsWorkspaceTrusted)
        {
            OpenWorkspaceTrustPromptOnUi(
                actionReason: L("testing.restricted.reason"),
                onTrustedAction: TriggerRunSelectedWorkspaceTestsFromUi,
                onDismissedAction: () =>
                {
                    RunTestingUiMutation(() =>
                    {
                        testingRunning.Value = false;
                        testingStatusMessage.Value = L("testing.status.restricted");
                    });
                });
            return;
        }

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Track(
            DiagnosticCategories.TaskRunner,
            "workbench.testing.run_selected_ui",
            RunWorkspaceTestNodesAsync(targets),
            capturedEpoch);
    }

    internal void TriggerRunWorkspaceTestsFromUi(string? nodeId = null, bool failedOnly = false)
    {
        if (Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (!IsWorkspaceTrusted)
        {
            OpenWorkspaceTrustPromptOnUi(
                actionReason: L("testing.restricted.reason"),
                onTrustedAction: () => TriggerRunWorkspaceTestsFromUi(nodeId, failedOnly),
                onDismissedAction: () =>
                {
                    RunTestingUiMutation(() =>
                    {
                        testingRunning.Value = false;
                        testingStatusMessage.Value = L("testing.status.restricted");
                    });
                });
            return;
        }

        var capturedEpoch = WorkspaceEpoch;
        Task<WorkspaceTestSnapshot> runTask = !string.IsNullOrWhiteSpace(nodeId)
            ? RunWorkspaceTestNodeAsync(nodeId!)
            : (failedOnly ? RunFailedWorkspaceTestsAsync() : RunAllWorkspaceTestsAsync());

        Tasks.Track(
            DiagnosticCategories.TaskRunner,
            "workbench.testing.run_ui",
            runTask,
            capturedEpoch);
    }

    internal void TriggerNavigateToTestSourceFromUi(string filePath, int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref testingDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DiagnosticCategories.Document,
            "workbench.testing.navigate_source",
            NavigateToTestSourceAsync(filePath, lineNumber),
            WorkspaceEpoch);
    }

    // ---- Stage 2 Sidebar & Teardown Hooks ----

    internal Node BuildTestingViewOnUi() => new TestingView(this, includeToolbarActions: true) { Key = "testing-view" };

    internal void RenderTestingSidebarOnUi(NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);
        heading.Add(new TestingSidebarHeaderActions(this) { Key = "testing-heading-actions" });
        body.Add(new TestingView(this, includeToolbarActions: false) { Key = "testing-view" });
    }

    internal void ResetTestingStateForWorkspaceSwitchOnUi()
    {
        CancelActiveTestingCtsOnly();
        RunTestingUiMutation(() =>
        {
            nativeTestSnapshot.Value = WorkspaceTestSnapshot.Empty(ResolveTestingWorkspaceRoot() ?? string.Empty);
            testingDiscovering.Value = false;
            testingRunning.Value = false;
            selectedTestNodeId.Value = null;
            selectedTestNodeIds.Clear();
            testingMultiSelectMode.Value = false;
            testingSelectionAnchorId = null;
            testingSelectionRevision.Value = testingSelectionRevision.Peek() + 1;
            testingStatusMessage.Value = string.Empty;
            testingCollapsedNodeIds.Clear();
            testingExpandedRevision.Value = testingExpandedRevision.Peek() + 1;
        });
    }

    /// <summary>
    /// Cancels and disposes any in-flight test run token cleanly on window teardown.
    /// Idempotent and safe to invoke from any thread.
    /// </summary>
    internal void DisposeTestingOnTeardown()
    {
        Interlocked.Exchange(ref testingDisposed, 1);
        CancelActiveTestingCtsOnly();
    }

    // ---- Internal Helpers ----

    private WorkspaceTestRunnerService CreateNativeTestRunner() =>
        new(TestProcessRunnerOverrideForTesting ?? DefaultTestProcessRunner);

    private string? ResolveTestingWorkspaceRoot()
    {
        if (WorkspaceFolderPath is { Length: > 0 } currentFolder)
            return currentFolder;
        if (GetCurrentWorkspaceTrustRoot() is { Length: > 0 } trustRoot)
            return trustRoot;
        if (WorkspaceScope?.WorkspaceRootPath is { Length: > 0 } scopeRoot)
            return scopeRoot;
        return null;
    }

    private static WorkspaceTestNode MergeTestContainerChildren(WorkspaceTestNode existing, WorkspaceTestNode incoming)
    {
        if (incoming.Children.Count == 0)
            return existing;

        List<WorkspaceTestNode> mergedChildren = [with(capacity: existing.Children.Count + incoming.Children.Count), .. existing.Children];
        HashSet<string> seenChildIds = [with(capacity: existing.Children.Count + incoming.Children.Count, StringComparer.Ordinal)];
        for (int i = 0; i < existing.Children.Count; i++)
            seenChildIds.Add(existing.Children[i].Id);

        for (int i = 0; i < incoming.Children.Count; i++)
        {
            var child = incoming.Children[i];
            if (seenChildIds.Add(child.Id))
                mergedChildren.Add(child);
        }

        return existing with
        {
            Children = mergedChildren,
            Detail = $"{mergedChildren.Count} item(s)",
        };
    }

    private IReadOnlyList<string> ResolveTestingWorkspaceRoots()
    {
        List<string> roots = [with(capacity: 4)];
        HashSet<string> seen = [with(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)];

        void TryAdd(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
                return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                var real = LanguageServerConfigParser.NormalizePathWithRealTarget(full);
                if (seen.Add(real))
                    roots.Add(full);
            }
            catch
            {
            }
        }

        var mounted = workspaceRoots.Peek();
        for (int i = 0; i < mounted.Count; i++)
            TryAdd(mounted[i].FullPath);

        var configFolders = ConfigurationSnapshot.WorkspaceFolders;
        for (int i = 0; i < configFolders.Count; i++)
            TryAdd(configFolders[i].FullPath);

        TryAdd(ResolveTestingWorkspaceRoot());
        return roots;
    }

    private string? ResolveExistingTestSourcePath(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (trimmed.Length == 0)
            return null;

        try
        {
            if (Path.IsPathRooted(trimmed))
            {
                var full = Path.GetFullPath(trimmed);
                if (File.Exists(full))
                    return full;
            }
        }
        catch
        {
            // Fall through to workspace-relative resolution.
        }

        var roots = ResolveTestingWorkspaceRoots();
        for (int i = 0; i < roots.Count; i++)
        {
            try
            {
                var combined = Path.GetFullPath(Path.Combine(roots[i], trimmed));
                if (File.Exists(combined))
                    return combined;
            }
            catch
            {
            }
        }

        // Fallback for relative paths emitted by Go / Rust / Python runners scoped to a sub-project directory.
        var snapshot = nativeTestSnapshot.Peek();
        var candidate = FindRelativePathUnderProjectDirs(snapshot.Roots, trimmed);
        return candidate;
    }

    private static string? FindRelativePathUnderProjectDirs(IReadOnlyList<WorkspaceTestNode> nodes, string relativePath)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!string.IsNullOrWhiteSpace(node.ProjectOrSuitePath))
            {
                var baseDir = File.Exists(node.ProjectOrSuitePath)
                    ? Path.GetDirectoryName(node.ProjectOrSuitePath)
                    : node.ProjectOrSuitePath;
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    try
                    {
                        var candidate = Path.GetFullPath(Path.Combine(baseDir, relativePath));
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch
                    {
                    }
                }
            }

            if (node.Children.Count > 0)
            {
                var nested = FindRelativePathUnderProjectDirs(node.Children, relativePath);
                if (nested is not null)
                    return nested;
            }
        }

        return null;
    }

    private async Task<WorkspaceTestSnapshot> RejectUntrustedTestingExecutionAsync()
    {
        await CommitTestingUiMutationAsync(() =>
        {
            testingRunning.Value = false;
            testingStatusMessage.Value = L("testing.status.restricted");
        }, CancellationToken.None).ConfigureAwait(false);
        return GetUnifiedTestSnapshotOnUi();
    }

    private TestingRunScope BeginTestingRunScope(CancellationToken callerCt)
    {
        CancellationTokenSource? previous;
        var next = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        lock (testingRunGate)
        {
            previous = activeTestingCts;
            activeTestingCts = next;
            recentNativeTestOutput.Clear();
        }

        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
        }

        return new TestingRunScope(this, next);
    }

    private void ReleaseTestingRunScope(CancellationTokenSource cts)
    {
        lock (testingRunGate)
        {
            if (ReferenceEquals(activeTestingCts, cts))
                activeTestingCts = null;
        }

        try { cts.Dispose(); } catch { }
    }

    private void CancelActiveTestingCtsOnly(bool clearOutput = true)
    {
        CancellationTokenSource? cts;
        lock (testingRunGate)
        {
            cts = activeTestingCts;
            activeTestingCts = null;
            if (clearOutput)
                recentNativeTestOutput.Clear();
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void AppendNativeTestOutputLine(string line)
    {
        if (line is null)
            return;

        lock (testingRunGate)
        {
            if (recentNativeTestOutput.Count >= MaxRecentNativeTestOutputLines)
                recentNativeTestOutput.RemoveAt(0);
            recentNativeTestOutput.Add(line);
        }
    }

    private void PostTestingProgressSnapshot(WorkspaceTestSnapshot progress, long capturedEpoch, CancellationToken runToken)
    {
        if (Volatile.Read(ref testingDisposed) != 0 || runToken.IsCancellationRequested || WorkspaceEpoch != capturedEpoch)
            return;

        RunTestingUiMutation(() =>
        {
            if (WorkspaceEpoch == capturedEpoch && !runToken.IsCancellationRequested)
                nativeTestSnapshot.Value = progress;
        });
    }

    private async Task FinalizeTestingRunAsync(WorkspaceTestSnapshot? updatedNative, long capturedEpoch, bool wasCancelled)
    {
        if (Volatile.Read(ref testingDisposed) != 0)
            return;

        await CommitTestingUiMutationAsync(() =>
        {
            if (updatedNative is not null && WorkspaceEpoch == capturedEpoch)
                nativeTestSnapshot.Value = updatedNative;

            testingRunning.Value = false;

            if (wasCancelled)
            {
                testingStatusMessage.Value = L("testing.status.cancelled");
            }
            else
            {
                var summary = GetUnifiedTestSnapshotOnUi().Summary;
                testingStatusMessage.Value = L("testing.status.completed", summary.Passed, summary.Failed, summary.Skipped);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private void RunTestingUiMutation(Action mutation)
    {
        if (Volatile.Read(ref testingDisposed) != 0)
            return;

        if (uiDispatcher.CheckAccess() || !IsMounted)
        {
            mutation();
            return;
        }

        if (uiDispatcher.IsAlive)
        {
            Post(() =>
            {
                if (Volatile.Read(ref testingDisposed) == 0)
                    mutation();
            });
        }
    }

    private async Task CommitTestingUiMutationAsync(Action mutation, CancellationToken ct)
    {
        if (Volatile.Read(ref testingDisposed) != 0)
            return;

        if (uiDispatcher.CheckAccess() || !IsMounted)
        {
            mutation();
            return;
        }

        if (!uiDispatcher.IsAlive)
            return;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (Volatile.Read(ref testingDisposed) == 0)
                    mutation();
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref testingDisposed) == 0 && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (Volatile.Read(ref testingDisposed) == 0)
                        mutation();
                });
            }
        }
    }

    private bool TryParseExtensionTestNodeId(string nodeId, out string controllerId, out string? extItemId)
    {
        controllerId = string.Empty;
        extItemId = null;

        if (!nodeId.StartsWith("ext:", StringComparison.Ordinal) || nodeId.Length <= 4)
            return false;

        var remainder = nodeId.AsSpan(4);
        var controllers = RegisteredExtensionTestControllers;

        // First match exact controller root ("ext:<controllerId>").
        for (int i = 0; i < controllers.Count; i++)
        {
            var cid = controllers[i].ControllerId;
            if (remainder.SequenceEqual(cid.AsSpan()))
            {
                controllerId = cid;
                extItemId = null;
                return true;
            }
        }

        // Next match longest known controller prefix ("ext:<controllerId>:<itemId>").
        string? bestMatchController = null;
        for (int i = 0; i < controllers.Count; i++)
        {
            var cid = controllers[i].ControllerId;
            if (remainder.Length > cid.Length
                && remainder.StartsWith(cid.AsSpan(), StringComparison.Ordinal)
                && remainder[cid.Length] == ':')
            {
                if (bestMatchController is null || cid.Length > bestMatchController.Length)
                    bestMatchController = cid;
            }
        }

        if (bestMatchController is not null)
        {
            controllerId = bestMatchController;
            extItemId = remainder[(bestMatchController.Length + 1)..].ToString();
            return true;
        }

        // Fallback split on first ':'.
        int sep = remainder.IndexOf(':');
        if (sep < 0)
        {
            controllerId = remainder.ToString();
            extItemId = null;
        }
        else
        {
            controllerId = remainder[..sep].ToString();
            extItemId = sep + 1 < remainder.Length ? remainder[(sep + 1)..].ToString() : null;
        }

        return controllerId.Length > 0;
    }

    private int ResolveExtensionRunProfileId(string controllerId)
    {
        var controllers = RegisteredExtensionTestControllers;
        for (int i = 0; i < controllers.Count; i++)
        {
            if (string.Equals(controllers[i].ControllerId, controllerId, StringComparison.Ordinal))
                return SelectExtensionRunProfileId(controllers[i]);
        }

        return 0;
    }

    private static int SelectExtensionRunProfileId(ExtensionTestControllerSnapshot controller)
    {
        var profiles = controller.Profiles;
        if (profiles.Count == 0)
            return 0;

        for (int i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].Kind == ExtensionTestRunProfileKind.Run && profiles[i].IsDefault)
                return profiles[i].ProfileId;
        }

        for (int i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].Kind == ExtensionTestRunProfileKind.Run)
                return profiles[i].ProfileId;
        }

        return profiles[0].ProfileId;
    }

    private static void CollectFailedLeafIds(
        IReadOnlyList<WorkspaceTestNode> nodes,
        List<string> nativeFailedIds,
        Dictionary<string, List<string>> extFailedByController)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsContainer)
            {
                if (node.Children.Count > 0)
                    CollectFailedLeafIds(node.Children, nativeFailedIds, extFailedByController);
                continue;
            }

            if (node.State is not (WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored))
                continue;

            if (node.Framework == WorkspaceTestFramework.Extension
                && !string.IsNullOrWhiteSpace(node.ProjectOrSuitePath)
                && !string.IsNullOrWhiteSpace(node.FullyQualifiedName))
            {
                if (!extFailedByController.TryGetValue(node.ProjectOrSuitePath, out var list))
                {
                    list = [];
                    extFailedByController[node.ProjectOrSuitePath] = list;
                }
                list.Add(node.FullyQualifiedName);
            }
            else
            {
                nativeFailedIds.Add(node.Id);
            }
        }
    }

    private static WorkspaceTestSnapshot MergePreservedLeafOutcomes(
        WorkspaceTestSnapshot previous,
        WorkspaceTestSnapshot discovered)
    {
        if (previous.Roots.Count == 0
            || discovered.Roots.Count == 0
            || !string.Equals(previous.WorkspaceRoot, discovered.WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
        {
            return discovered;
        }

        Dictionary<string, WorkspaceTestNode> priorLeaves = [with(StringComparer.Ordinal)];
        CollectNonIdleLeaves(previous.Roots, priorLeaves);
        if (priorLeaves.Count == 0)
            return discovered;

        List<WorkspaceTestNode> updatedRoots = [with(capacity: discovered.Roots.Count)];
        for (int i = 0; i < discovered.Roots.Count; i++)
            updatedRoots.Add(ApplyPriorOutcomes(discovered.Roots[i], priorLeaves));

        return new WorkspaceTestSnapshot(
            discovered.WorkspaceRoot,
            updatedRoots,
            WorkspaceTestRunSummary.FromRoots(updatedRoots),
            discovered.UpdatedAtUtc);
    }

    private static void CollectNonIdleLeaves(
        IReadOnlyList<WorkspaceTestNode> nodes,
        Dictionary<string, WorkspaceTestNode> target)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsContainer)
            {
                if (node.Children.Count > 0)
                    CollectNonIdleLeaves(node.Children, target);
                continue;
            }

            if (node.State != WorkspaceTestRunState.Idle)
                target[node.Id] = node;
        }
    }

    private static WorkspaceTestNode ApplyPriorOutcomes(
        WorkspaceTestNode node,
        Dictionary<string, WorkspaceTestNode> priorLeaves)
    {
        if (!node.IsContainer)
        {
            return priorLeaves.TryGetValue(node.Id, out var prior)
                ? node with
                {
                    State = prior.State,
                    DurationMs = prior.DurationMs,
                    ErrorMessage = prior.ErrorMessage,
                    StackFrames = prior.StackFrames,
                }
                : node;
        }

        if (node.Children.Count == 0)
            return node;

        List<WorkspaceTestNode> updatedChildren = [with(capacity: node.Children.Count)];
        for (int i = 0; i < node.Children.Count; i++)
            updatedChildren.Add(ApplyPriorOutcomes(node.Children[i], priorLeaves));

        return node with
        {
            Children = updatedChildren,
            State = AggregateContainerState(updatedChildren),
            DurationMs = SumContainerDurationMs(updatedChildren),
        };
    }

    private static WorkspaceTestRunState AggregateContainerState(IReadOnlyList<WorkspaceTestNode> children)
    {
        if (children.Count == 0)
            return WorkspaceTestRunState.Idle;

        bool hasRunning = false;
        bool hasQueued = false;
        bool hasErrored = false;
        bool hasFailed = false;
        bool hasPassed = false;
        bool hasSkipped = false;

        for (int i = 0; i < children.Count; i++)
        {
            switch (children[i].State)
            {
                case WorkspaceTestRunState.Running:
                    hasRunning = true;
                    break;
                case WorkspaceTestRunState.Queued:
                    hasQueued = true;
                    break;
                case WorkspaceTestRunState.Errored:
                    hasErrored = true;
                    break;
                case WorkspaceTestRunState.Failed:
                    hasFailed = true;
                    break;
                case WorkspaceTestRunState.Passed:
                    hasPassed = true;
                    break;
                case WorkspaceTestRunState.Skipped:
                    hasSkipped = true;
                    break;
            }
        }

        if (hasRunning) return WorkspaceTestRunState.Running;
        if (hasQueued) return WorkspaceTestRunState.Queued;
        if (hasErrored) return WorkspaceTestRunState.Errored;
        if (hasFailed) return WorkspaceTestRunState.Failed;
        if (hasPassed) return WorkspaceTestRunState.Passed;
        if (hasSkipped) return WorkspaceTestRunState.Skipped;
        return WorkspaceTestRunState.Idle;
    }

    private static double? SumContainerDurationMs(IReadOnlyList<WorkspaceTestNode> children)
    {
        double total = 0;
        bool hasAny = false;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i].DurationMs is { } ms)
            {
                total += ms;
                hasAny = true;
            }
        }

        return hasAny ? total : null;
    }

    private static string NormalizeTestingStatusFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "all";

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "failed", StringComparison.OrdinalIgnoreCase))
            return "failed";
        if (string.Equals(trimmed, "passed", StringComparison.OrdinalIgnoreCase))
            return "passed";
        return "all";
    }

    private readonly struct TestingRunScope(Workbench owner, CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;

        public void Dispose() => owner.ReleaseTestingRunScope(cts);
    }
}
