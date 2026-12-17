using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Wave 30 Track 30B Call Hierarchy &amp; Type Hierarchy orchestration for <see cref="Workbench"/>:
/// resolves symbol hierarchies from the active editor caret (with unsaved in-memory open document overrides),
/// lazily loads and caches child edges per direction with ancestor-path cycle guards for recursive call/type graphs,
/// and provides reactive state + navigation hooks for <see cref="HierarchyView"/>.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    internal const char HierarchyNodePathSeparator = '\u001f';
    private const int MaxHierarchyExpandDepth = 16;
    private const string LocalHierarchyEngineName = "local-workspace";

    private readonly State<bool> hierarchyOpen = new(false);
    private readonly State<HierarchyKind> hierarchyKind = new(HierarchyKind.CallHierarchy);
    private readonly State<HierarchyDirection> hierarchyDirection = new(HierarchyDirection.Incoming);
    private readonly State<HierarchyItem?> hierarchyRoot = new((HierarchyItem?)null);
    private readonly State<bool> hierarchyLoading = new(false);
    private readonly State<string> hierarchyStatusMessage = new("");
    private readonly State<long> hierarchyRevision = new(0);
    private readonly State<string?> hierarchySelectedNodeKey = new((string?)null);

    private readonly Dictionary<string, IReadOnlyList<HierarchyEdge>> hierarchyChildrenByItemId =
        [with(StringComparer.Ordinal)];
    private readonly HashSet<string> hierarchyExpandedKeys =
        [with(StringComparer.Ordinal)];
    private readonly HashSet<string> hierarchyLoadingItemIds =
        [with(StringComparer.Ordinal)];
    private readonly Lock hierarchyGate = new();
    private CancellationTokenSource? activeHierarchyCts;
    private long hierarchyQuerySequence;
    private int hierarchyDisposed;

    // ---- Reactive State Accessors for HierarchyView & Shell Wiring ----

    internal State<bool> HierarchyOpenState => hierarchyOpen;
    internal State<HierarchyKind> HierarchyKindState => hierarchyKind;
    internal State<HierarchyDirection> HierarchyDirectionState => hierarchyDirection;
    internal State<HierarchyItem?> HierarchyRootState => hierarchyRoot;
    internal State<bool> HierarchyLoadingState => hierarchyLoading;
    internal State<string> HierarchyStatusMessageState => hierarchyStatusMessage;
    internal State<long> HierarchyRevisionState => hierarchyRevision;
    internal State<string?> HierarchySelectedNodeKeyState => hierarchySelectedNodeKey;

    public bool IsHierarchyOpen => hierarchyOpen.Peek();
    public HierarchyKind ActiveHierarchyKind => hierarchyKind.Peek();
    public HierarchyDirection ActiveHierarchyDirection => hierarchyDirection.Peek();
    public HierarchyItem? ActiveHierarchyRoot => hierarchyRoot.Peek();
    public bool IsHierarchyLoading => hierarchyLoading.Peek();
    public string HierarchyStatusMessage => hierarchyStatusMessage.Peek();
    public string? SelectedHierarchyNodeKey => hierarchySelectedNodeKey.Peek();

    // ---- Node Path & Ancestor-Path Cycle Guard Helpers ----

    internal static string BuildHierarchyRootNodeKey(HierarchyItem root) =>
        root.Id;

    internal static string BuildHierarchyChildNodeKey(string parentNodeKey, HierarchyItem child) =>
        string.Concat(parentNodeKey, HierarchyNodePathSeparator, child.Id);

    internal static bool IsHierarchyCyclePath(string nodeKey)
    {
        if (string.IsNullOrEmpty(nodeKey))
            return false;

        var span = nodeKey.AsSpan();
        int lastSep = span.LastIndexOf(HierarchyNodePathSeparator);
        if (lastSep < 0)
            return false;

        var leafId = span[(lastSep + 1)..];
        var ancestors = span[..lastSep];
        int start = 0;
        while (start <= ancestors.Length)
        {
            int nextSep = ancestors[start..].IndexOf(HierarchyNodePathSeparator);
            ReadOnlySpan<char> segment = nextSep < 0
                ? ancestors[start..]
                : ancestors.Slice(start, nextSep);

            if (segment.SequenceEqual(leafId))
                return true;

            if (nextSep < 0)
                break;

            start += nextSep + 1;
        }

        return false;
    }

    internal static int GetHierarchyNodeDepth(string nodeKey)
    {
        if (string.IsNullOrEmpty(nodeKey))
            return 0;

        int depth = 0;
        var span = nodeKey.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == HierarchyNodePathSeparator)
                depth++;
        }

        return depth;
    }

    // ---- Public & Internal Hierarchy Query APIs ----

    /// <summary>
    /// Prepares and loads a Call Hierarchy for the symbol under the caret in the active (or target) editor.
    /// </summary>
    public Task<HierarchyQueryResult?> ShowCallHierarchyAtActiveEditorAsync(
        HierarchyDirection direction = HierarchyDirection.Incoming,
        CommandTarget? target = null,
        CancellationToken ct = default)
    {
        var normalizedDirection = NormalizeDirectionForKind(HierarchyKind.CallHierarchy, direction);
        return ShowHierarchyAtActiveEditorCoreAsync(HierarchyKind.CallHierarchy, normalizedDirection, target, ct);
    }

    /// <summary>
    /// Prepares and loads a Type Hierarchy for the type symbol under the caret in the active (or target) editor.
    /// </summary>
    public Task<HierarchyQueryResult?> ShowTypeHierarchyAtActiveEditorAsync(
        HierarchyDirection direction = HierarchyDirection.Subtypes,
        CommandTarget? target = null,
        CancellationToken ct = default)
    {
        var normalizedDirection = NormalizeDirectionForKind(HierarchyKind.TypeHierarchy, direction);
        return ShowHierarchyAtActiveEditorCoreAsync(HierarchyKind.TypeHierarchy, normalizedDirection, target, ct);
    }

    /// <summary>
    /// Fire-and-track UI trigger for showing Call Hierarchy at the active editor caret.
    /// </summary>
    public void TriggerShowCallHierarchyFromUi(
        HierarchyDirection direction = HierarchyDirection.Incoming,
        CommandTarget? target = null)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DiagnosticCategories.Workspace,
            "workbench.hierarchy.call_ui",
            ShowCallHierarchyAtActiveEditorAsync(direction, target),
            WorkspaceEpoch);
    }

    /// <summary>
    /// Fire-and-track UI trigger for showing Type Hierarchy at the active editor caret.
    /// </summary>
    public void TriggerShowTypeHierarchyFromUi(
        HierarchyDirection direction = HierarchyDirection.Subtypes,
        CommandTarget? target = null)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DiagnosticCategories.Workspace,
            "workbench.hierarchy.type_ui",
            ShowTypeHierarchyAtActiveEditorAsync(direction, target),
            WorkspaceEpoch);
    }

    /// <summary>
    /// Collapses an expanded hierarchy node, or expands a collapsed node and lazily loads its children
    /// while enforcing the ancestor-path cycle guard so recursive call/type graphs never loop infinitely.
    /// </summary>
    public async Task<IReadOnlyList<HierarchyEdge>> ToggleOrExpandHierarchyNodeAsync(
        string nodeKey,
        HierarchyItem item,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nodeKey)
            || item is null
            || Volatile.Read(ref hierarchyDisposed) != 0
            || IsTeardownStarted
            || ct.IsCancellationRequested)
        {
            return [];
        }

        var seq = Volatile.Read(ref hierarchyQuerySequence);

        // First handle collapse, cycle guard, or cached expand synchronously on the UI thread.
        var decision = await RunOnUiOrInlineAsync(() =>
        {
            if (Volatile.Read(ref hierarchyDisposed) != 0 || Volatile.Read(ref hierarchyQuerySequence) != seq)
                return (NeedLoad: false, Result: (IReadOnlyList<HierarchyEdge>)[], Kind: hierarchyKind.Peek(), Direction: hierarchyDirection.Peek(), WorkspaceRoot: string.Empty, OpenDocs: (IReadOnlyDictionary<string, string>?)null);

            if (hierarchyExpandedKeys.Contains(nodeKey))
            {
                hierarchyExpandedKeys.Remove(nodeKey);
                BumpHierarchyRevisionOnUi();
                var existing = hierarchyChildrenByItemId.TryGetValue(item.Id, out var c) ? c : [];
                return (false, existing, hierarchyKind.Peek(), hierarchyDirection.Peek(), string.Empty, null);
            }

            if (IsHierarchyCyclePath(nodeKey) || GetHierarchyNodeDepth(nodeKey) >= MaxHierarchyExpandDepth)
            {
                hierarchyStatusMessage.Value = L("hierarchy.cycleDetected", item.Name);
                BumpHierarchyRevisionOnUi();
                return (false, [], hierarchyKind.Peek(), hierarchyDirection.Peek(), string.Empty, null);
            }

            if (string.IsNullOrWhiteSpace(item.FilePath))
            {
                return (false, [], hierarchyKind.Peek(), hierarchyDirection.Peek(), string.Empty, null);
            }

            if (hierarchyChildrenByItemId.TryGetValue(item.Id, out var cached))
            {
                hierarchyExpandedKeys.Add(nodeKey);
                BumpHierarchyRevisionOnUi();
                return (false, cached, hierarchyKind.Peek(), hierarchyDirection.Peek(), string.Empty, null);
            }

            hierarchyExpandedKeys.Add(nodeKey);
            hierarchyLoadingItemIds.Add(item.Id);
            BumpHierarchyRevisionOnUi();

            var wsRoot = ResolveHierarchyWorkspaceRoot(item.FilePath);
            var openDocs = CaptureOpenDocumentsForHierarchyOnUi();
            return (true, [], hierarchyKind.Peek(), hierarchyDirection.Peek(), wsRoot, (IReadOnlyDictionary<string, string>?)openDocs);
        }, ct).ConfigureAwait(false);

        if (!decision.NeedLoad)
            return decision.Result;

        IReadOnlyList<HierarchyEdge> loaded;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
            loaded = await Task.Run(
                () => ComputeHierarchyEdges(decision.WorkspaceRoot, decision.Kind, decision.Direction, item, decision.OpenDocs),
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CommitHierarchyUiMutationAsync(() =>
            {
                hierarchyLoadingItemIds.Remove(item.Id);
                BumpHierarchyRevisionOnUi();
            }, CancellationToken.None).ConfigureAwait(false);
            return [];
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "workbench.hierarchy.expand_failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);

            await CommitHierarchyUiMutationAsync(() =>
            {
                hierarchyLoadingItemIds.Remove(item.Id);
                hierarchyStatusMessage.Value = L("hierarchy.expandFailed", item.Name, ex.Message);
                BumpHierarchyRevisionOnUi();
            }, CancellationToken.None).ConfigureAwait(false);
            return [];
        }

        if (Volatile.Read(ref hierarchyDisposed) != 0 || Volatile.Read(ref hierarchyQuerySequence) != seq)
            return [];

        await CommitHierarchyUiMutationAsync(() =>
        {
            if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                return;

            hierarchyLoadingItemIds.Remove(item.Id);
            hierarchyChildrenByItemId[item.Id] = loaded;
            BumpHierarchyRevisionOnUi();
        }, CancellationToken.None).ConfigureAwait(false);

        return loaded;
    }

    /// <summary>
    /// Switches the active hierarchy traversal direction (e.g. Incoming &lt;-&gt; Outgoing or Supertypes &lt;-&gt; Subtypes)
    /// and reloads edges for the current root symbol.
    /// </summary>
    public async Task SwitchHierarchyDirectionAsync(
        HierarchyDirection nextDirection,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || ct.IsCancellationRequested)
            return;

        var captured = await RunOnUiOrInlineAsync(() =>
        {
            var currentKind = hierarchyKind.Peek();
            var normalizedDir = NormalizeDirectionForKind(currentKind, nextDirection);
            var root = hierarchyRoot.Peek();
            var wsRoot = ResolveHierarchyWorkspaceRoot(root?.FilePath);
            var openDocs = root is not null ? CaptureOpenDocumentsForHierarchyOnUi() : null;
            return (Kind: currentKind, Direction: normalizedDir, Root: root, WorkspaceRoot: wsRoot, OpenDocs: openDocs);
        }, ct).ConfigureAwait(false);

        if (captured.Root is null)
        {
            await CommitHierarchyUiMutationAsync(() =>
            {
                hierarchyDirection.Value = captured.Direction;
                BumpHierarchyRevisionOnUi();
            }, ct).ConfigureAwait(false);
            return;
        }

        var seq = Interlocked.Increment(ref hierarchyQuerySequence);
        using var scope = BeginHierarchyQueryScope(ct);

        await CommitHierarchyUiMutationAsync(() =>
        {
            if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                return;

            hierarchyDirection.Value = captured.Direction;
            hierarchyLoading.Value = true;
            hierarchyStatusMessage.Value = BuildLoadingMessage(captured.Kind, captured.Direction, captured.Root.Name);
            hierarchyChildrenByItemId.Clear();
            hierarchyExpandedKeys.Clear();
            hierarchyLoadingItemIds.Clear();
            var rootKey = BuildHierarchyRootNodeKey(captured.Root);
            hierarchyExpandedKeys.Add(rootKey);
            hierarchySelectedNodeKey.Value = rootKey;
            BumpHierarchyRevisionOnUi();
        }, scope.Token).ConfigureAwait(false);

        try
        {
            var edges = await Task.Run(
                () => ComputeHierarchyEdges(captured.WorkspaceRoot, captured.Kind, captured.Direction, captured.Root, captured.OpenDocs),
                scope.Token).ConfigureAwait(false);

            if (Volatile.Read(ref hierarchyDisposed) != 0 || scope.Token.IsCancellationRequested || Volatile.Read(ref hierarchyQuerySequence) != seq)
                return;

            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                    return;

                hierarchyChildrenByItemId[captured.Root.Id] = edges;
                hierarchyLoading.Value = false;
                hierarchyStatusMessage.Value = BuildResultSummaryMessage(captured.Kind, captured.Direction, captured.Root.Name, edges.Count);
                BumpHierarchyRevisionOnUi();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) == seq)
                {
                    hierarchyLoading.Value = false;
                    BumpHierarchyRevisionOnUi();
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "workbench.hierarchy.switch_direction_failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);

            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) == seq)
                {
                    hierarchyLoading.Value = false;
                    hierarchyStatusMessage.Value = L("hierarchy.switchDirectionFailed", ex.Message);
                    BumpHierarchyRevisionOnUi();
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Toggles between Incoming/Outgoing (for Call Hierarchy) or Supertypes/Subtypes (for Type Hierarchy) on the UI thread.
    /// </summary>
    public void ToggleHierarchyDirectionOnUi()
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        var kind = hierarchyKind.Peek();
        var currentDir = hierarchyDirection.Peek();
        var toggled = kind == HierarchyKind.CallHierarchy
            ? (currentDir == HierarchyDirection.Incoming ? HierarchyDirection.Outgoing : HierarchyDirection.Incoming)
            : (currentDir == HierarchyDirection.Supertypes ? HierarchyDirection.Subtypes : HierarchyDirection.Supertypes);

        TriggerSwitchHierarchyDirectionFromUi(toggled);
    }

    /// <summary>
    /// Opens the source file of <paramref name="item"/> (when present on disk) and reveals the exact target
    /// <paramref name="callSite"/> or declaration line/column in the active editor group.
    /// </summary>
    public async Task<bool> NavigateToHierarchyItemAsync(
        HierarchyItem item,
        HierarchyLocation? callSite = null,
        CancellationToken ct = default)
    {
        if (item is null
            || string.IsNullOrWhiteSpace(item.FilePath)
            || Volatile.Read(ref hierarchyDisposed) != 0
            || IsTeardownStarted
            || ct.IsCancellationRequested)
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(item.FilePath);
        }
        catch
        {
            return false;
        }

        if (!File.Exists(fullPath))
            return false;

        Uri targetUri;
        try
        {
            targetUri = new Uri(fullPath);
        }
        catch
        {
            return false;
        }

        int line;
        int startCol;
        int endCol;

        if (callSite is { } loc)
        {
            line = Math.Max(1, loc.LineNumber);
            startCol = Math.Max(1, loc.Column);
            endCol = startCol;
        }
        else
        {
            line = Math.Max(1, item.LineNumber);
            startCol = Math.Max(1, item.Column);
            endCol = Math.Max(startCol, item.SelectionEndColumn);
        }

        return await NavigateToFileRangeAsync(
            targetUri,
            startLineNumber: line,
            startColumn: startCol,
            endLineNumber: line,
            endColumn: endCol,
            selectionSource: "hierarchy",
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the Hierarchy view and cancels any in-flight hierarchy query cleanly.
    /// </summary>
    public void CloseHierarchyViewOnUi()
    {
        CancelActiveHierarchyCts();
        RunHierarchyUiMutation(() =>
        {
            hierarchyOpen.Value = false;
            hierarchyLoading.Value = false;
            BumpHierarchyRevisionOnUi();
        });
    }

    /// <summary>
    /// Cancels and disposes any in-flight hierarchy query token cleanly on window teardown.
    /// Idempotent and safe to call from any thread.
    /// </summary>
    internal void DisposeHierarchyOnTeardown()
    {
        Interlocked.Exchange(ref hierarchyDisposed, 1);
        CancelActiveHierarchyCts();
    }

    /// <summary>
    /// Stage 2 shell wiring factory building the theme-aware <see cref="HierarchyView"/> component.
    /// </summary>
    internal Node BuildHierarchyViewOnUi() => new HierarchyView(this) { Key = "hierarchy-view" };

    /// <summary>
    /// Returns cached child edges for <paramref name="itemId"/> under the active hierarchy direction,
    /// or <see langword="null"/> if children have not yet been loaded.
    /// </summary>
    internal IReadOnlyList<HierarchyEdge>? TryGetLoadedHierarchyChildrenOnUi(string itemId) =>
        !string.IsNullOrEmpty(itemId) && hierarchyChildrenByItemId.TryGetValue(itemId, out var children)
            ? children
            : null;

    /// <summary>
    /// Returns whether the hierarchy tree node identified by <paramref name="nodeKey"/> is currently expanded.
    /// </summary>
    internal bool IsHierarchyNodeExpandedOnUi(string nodeKey) =>
        !string.IsNullOrEmpty(nodeKey) && hierarchyExpandedKeys.Contains(nodeKey);

    internal bool IsHierarchyItemLoadingOnUi(string itemId) =>
        !string.IsNullOrEmpty(itemId) && hierarchyLoadingItemIds.Contains(itemId);

    // ---- Internal UI Interaction Triggers Used by HierarchyView ----

    internal void SelectHierarchyNodeOnUi(string? nodeKey)
    {
        RunHierarchyUiMutation(() =>
        {
            if (!string.Equals(hierarchySelectedNodeKey.Peek(), nodeKey, StringComparison.Ordinal))
                hierarchySelectedNodeKey.Value = nodeKey;
        });
    }

    internal void TriggerToggleOrExpandHierarchyNodeFromUi(string nodeKey, HierarchyItem item)
    {
        if (string.IsNullOrWhiteSpace(nodeKey)
            || item is null
            || Volatile.Read(ref hierarchyDisposed) != 0
            || IsTeardownStarted
            || !WindowScope.IsActive)
        {
            return;
        }

        Tasks.Track(
            DiagnosticCategories.Workspace,
            "workbench.hierarchy.toggle_expand",
            ToggleOrExpandHierarchyNodeAsync(nodeKey, item),
            WorkspaceEpoch);
    }

    internal void TriggerSwitchHierarchyDirectionFromUi(HierarchyDirection nextDirection)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DiagnosticCategories.Workspace,
            "workbench.hierarchy.switch_direction",
            SwitchHierarchyDirectionAsync(nextDirection),
            WorkspaceEpoch);
    }

    internal void TriggerRefreshHierarchyFromUi()
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        var root = hierarchyRoot.Peek();
        if (root is not null)
        {
            TriggerSwitchHierarchyDirectionFromUi(hierarchyDirection.Peek());
            return;
        }

        if (hierarchyKind.Peek() == HierarchyKind.TypeHierarchy)
            TriggerShowTypeHierarchyFromUi(hierarchyDirection.Peek());
        else
            TriggerShowCallHierarchyFromUi(hierarchyDirection.Peek());
    }

    internal void TriggerNavigateToHierarchyItemFromUi(string nodeKey, HierarchyItem item, HierarchyLocation? callSite = null)
    {
        if (item is null || Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || !WindowScope.IsActive)
            return;

        SelectHierarchyNodeOnUi(nodeKey);
        if (string.IsNullOrWhiteSpace(item.FilePath))
            return;

        Tasks.Track(
            DiagnosticCategories.Document,
            "workbench.hierarchy.navigate",
            NavigateToHierarchyItemAsync(item, callSite),
            WorkspaceEpoch);
    }

    internal string FormatHierarchyRelativePathOnUi(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return string.Empty;

        var wsRoot = ResolveHierarchyWorkspaceRoot(filePath);
        if (!string.IsNullOrWhiteSpace(wsRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(wsRoot, filePath);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
            catch
            {
            }
        }

        return Path.GetFileName(filePath);
    }

    // ---- Core Execution Pipeline & Helpers ----

    private async Task<HierarchyQueryResult?> ShowHierarchyAtActiveEditorCoreAsync(
        HierarchyKind kind,
        HierarchyDirection direction,
        CommandTarget? target,
        CancellationToken ct)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0 || IsTeardownStarted || ct.IsCancellationRequested)
            return null;

        var seq = Interlocked.Increment(ref hierarchyQuerySequence);
        using var scope = BeginHierarchyQueryScope(ct);

        var editorSnapshot = await RunOnUiOrInlineAsync(() =>
        {
            var tab = target is { EditorId.Length: > 0 }
                ? ResolveTabForTargetOnUi(target)
                : ResolveTabForTargetOnUi(target) ?? current.Peek();

            if (tab is null || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return ((string FilePath, string Text, int Line, int Col, string WorkspaceRoot, Dictionary<string, string> OpenDocs)?)null;

            var filePath = tab.Session.CanonicalUri.IsFile
                ? tab.Session.CanonicalUri.LocalPath
                : tab.Document.Path;
            if (string.IsNullOrWhiteSpace(filePath))
                return null;

            var (line, col) = CaptureTabCursorPositionOnUi(tab);
            var text = tab.Session.Buffer.GetText();
            var wsRoot = ResolveHierarchyWorkspaceRoot(filePath);
            var openDocs = CaptureOpenDocumentsForHierarchyOnUi();
            return (filePath, text, line, col, wsRoot, openDocs);
        }, scope.Token).ConfigureAwait(false);

        if (editorSnapshot is not { } snap)
        {
            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                    return;

                hierarchyOpen.Value = true;
                hierarchyKind.Value = kind;
                hierarchyDirection.Value = direction;
                hierarchyRoot.Value = null;
                hierarchyLoading.Value = false;
                hierarchyStatusMessage.Value = L("hierarchy.noEditor");
                hierarchyChildrenByItemId.Clear();
                hierarchyExpandedKeys.Clear();
                hierarchyLoadingItemIds.Clear();
                hierarchySelectedNodeKey.Value = null;
                BumpHierarchyRevisionOnUi();
            }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }

        await CommitHierarchyUiMutationAsync(() =>
        {
            if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                return;

            hierarchyOpen.Value = true;
            hierarchyKind.Value = kind;
            hierarchyDirection.Value = direction;
            hierarchyLoading.Value = true;
            hierarchyStatusMessage.Value = kind == HierarchyKind.CallHierarchy
                ? L("hierarchy.analyzingCalls")
                : L("hierarchy.analyzingTypes");
            hierarchyChildrenByItemId.Clear();
            hierarchyExpandedKeys.Clear();
            hierarchyLoadingItemIds.Clear();
            BumpHierarchyRevisionOnUi();
        }, scope.Token).ConfigureAwait(false);

        try
        {
            var computed = await Task.Run(() =>
            {
                var rootItem = kind == HierarchyKind.CallHierarchy
                    ? LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(
                        snap.WorkspaceRoot,
                        snap.FilePath,
                        snap.Text,
                        snap.Line,
                        snap.Col,
                        snap.OpenDocs)
                    : LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
                        snap.WorkspaceRoot,
                        snap.FilePath,
                        snap.Text,
                        snap.Line,
                        snap.Col,
                        snap.OpenDocs);

                if (rootItem is null)
                    return (HierarchyQueryResult?)null;

                var edges = ComputeHierarchyEdges(snap.WorkspaceRoot, kind, direction, rootItem, snap.OpenDocs);
                return new HierarchyQueryResult(kind, direction, rootItem, edges, LocalHierarchyEngineName);
            }, scope.Token).ConfigureAwait(false);

            if (Volatile.Read(ref hierarchyDisposed) != 0
                || scope.Token.IsCancellationRequested
                || Volatile.Read(ref hierarchyQuerySequence) != seq)
            {
                return null;
            }

            if (computed is null)
            {
                await CommitHierarchyUiMutationAsync(() =>
                {
                    if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                        return;

                    hierarchyRoot.Value = null;
                    hierarchyLoading.Value = false;
                    hierarchySelectedNodeKey.Value = null;
                    hierarchyStatusMessage.Value = kind == HierarchyKind.CallHierarchy
                        ? L("hierarchy.noFunctionAtCursor")
                        : L("hierarchy.noTypeAtCursor");
                    BumpHierarchyRevisionOnUi();
                }, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) != seq)
                    return;

                var rootKey = BuildHierarchyRootNodeKey(computed.Root);
                hierarchyOpen.Value = true;
                hierarchyKind.Value = computed.Kind;
                hierarchyDirection.Value = computed.Direction;
                hierarchyRoot.Value = computed.Root;
                hierarchyChildrenByItemId.Clear();
                hierarchyChildrenByItemId[computed.Root.Id] = computed.Edges;
                hierarchyExpandedKeys.Clear();
                hierarchyExpandedKeys.Add(rootKey);
                hierarchyLoadingItemIds.Clear();
                hierarchySelectedNodeKey.Value = rootKey;
                hierarchyLoading.Value = false;
                hierarchyStatusMessage.Value = BuildResultSummaryMessage(
                    computed.Kind,
                    computed.Direction,
                    computed.Root.Name,
                    computed.Edges.Count);
                BumpHierarchyRevisionOnUi();
            }, CancellationToken.None).ConfigureAwait(false);

            return computed;
        }
        catch (OperationCanceledException)
        {
            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) == seq)
                {
                    hierarchyLoading.Value = false;
                    BumpHierarchyRevisionOnUi();
                }
            }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "workbench.hierarchy.query_failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);

            await CommitHierarchyUiMutationAsync(() =>
            {
                if (Volatile.Read(ref hierarchyQuerySequence) == seq)
                {
                    hierarchyLoading.Value = false;
                    hierarchyStatusMessage.Value = L("hierarchy.analyzeFailed", ex.Message);
                    BumpHierarchyRevisionOnUi();
                }
            }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
    }

    private IReadOnlyList<HierarchyEdge> ComputeHierarchyEdges(
        string workspaceRoot,
        HierarchyKind kind,
        HierarchyDirection direction,
        HierarchyItem item,
        IReadOnlyDictionary<string, string>? openDocuments)
    {
        if (kind == HierarchyKind.CallHierarchy)
        {
            return direction == HierarchyDirection.Outgoing
                ? LocalWorkspaceHierarchyAnalyzer.GetOutgoingCalls(workspaceRoot, item, openDocuments)
                : LocalWorkspaceHierarchyAnalyzer.GetIncomingCalls(workspaceRoot, item, openDocuments);
        }

        return direction == HierarchyDirection.Supertypes
            ? LocalWorkspaceHierarchyAnalyzer.GetSupertypes(workspaceRoot, item, openDocuments, Localizer)
            : LocalWorkspaceHierarchyAnalyzer.GetSubtypes(workspaceRoot, item, openDocuments, Localizer);
    }

    private static HierarchyDirection NormalizeDirectionForKind(HierarchyKind kind, HierarchyDirection direction)
    {
        if (kind == HierarchyKind.CallHierarchy)
            return direction is HierarchyDirection.Incoming or HierarchyDirection.Outgoing
                ? direction
                : HierarchyDirection.Incoming;

        return direction is HierarchyDirection.Supertypes or HierarchyDirection.Subtypes
            ? direction
            : HierarchyDirection.Subtypes;
    }

    private Dictionary<string, string> CaptureOpenDocumentsForHierarchyOnUi()
    {
        var openSessions = GetAllOpenSessionsCore();
        if (openSessions.Count == 0)
            return new Dictionary<string, string>(0, StringComparer.Ordinal);

        Dictionary<string, string> map = [with(capacity: openSessions.Count, StringComparer.Ordinal)];
        for (int i = 0; i < openSessions.Count; i++)
        {
            var s = openSessions[i];
            if (s.IsDisposed || s.Buffer.IsDisposed || !s.CanonicalUri.IsFile)
                continue;
            map[s.CanonicalUri.LocalPath] = s.Buffer.GetText();
        }
        return map;
    }

    private string ResolveHierarchyWorkspaceRoot(string? fallbackFilePath)
    {
        if (WorkspaceFolderPath is { Length: > 0 } currentFolder)
            return currentFolder;
        if (GetCurrentWorkspaceTrustRoot() is { Length: > 0 } trustRoot)
            return trustRoot;
        if (WorkspaceScope?.WorkspaceRootPath is { Length: > 0 } scopeRoot)
            return scopeRoot;
        if (!string.IsNullOrWhiteSpace(fallbackFilePath))
        {
            try
            {
                if (Path.GetDirectoryName(Path.GetFullPath(fallbackFilePath)) is { Length: > 0 } dir)
                    return dir;
            }
            catch
            {
            }
        }
        return string.Empty;
    }

    private string BuildLoadingMessage(HierarchyKind kind, HierarchyDirection direction, string symbolName) =>
        (kind, direction) switch
        {
            (HierarchyKind.CallHierarchy, HierarchyDirection.Incoming) => L("hierarchy.findingIncoming", symbolName),
            (HierarchyKind.CallHierarchy, HierarchyDirection.Outgoing) => L("hierarchy.findingOutgoing", symbolName),
            (HierarchyKind.TypeHierarchy, HierarchyDirection.Supertypes) => L("hierarchy.findingSupertypes", symbolName),
            _ => L("hierarchy.findingSubtypes", symbolName),
        };

    private string BuildResultSummaryMessage(HierarchyKind kind, HierarchyDirection direction, string symbolName, int edgeCount) =>
        (kind, direction) switch
        {
            (HierarchyKind.CallHierarchy, HierarchyDirection.Incoming) =>
                L("hierarchy.summaryIncoming", symbolName, edgeCount),
            (HierarchyKind.CallHierarchy, HierarchyDirection.Outgoing) =>
                L("hierarchy.summaryOutgoing", symbolName, edgeCount),
            (HierarchyKind.TypeHierarchy, HierarchyDirection.Supertypes) =>
                L("hierarchy.summarySupertypes", symbolName, edgeCount),
            _ =>
                L("hierarchy.summarySubtypes", symbolName, edgeCount),
        };

    private void BumpHierarchyRevisionOnUi() =>
        hierarchyRevision.Value = hierarchyRevision.Peek() + 1;

    private HierarchyQueryScope BeginHierarchyQueryScope(CancellationToken callerCt)
    {
        CancellationTokenSource? previous;
        var next = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, callerCt);
        lock (hierarchyGate)
        {
            previous = activeHierarchyCts;
            activeHierarchyCts = next;
        }

        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }

        return new HierarchyQueryScope(this, next);
    }

    private void ReleaseHierarchyQueryScope(CancellationTokenSource cts)
    {
        lock (hierarchyGate)
        {
            if (ReferenceEquals(activeHierarchyCts, cts))
                activeHierarchyCts = null;
        }

        try { cts.Dispose(); } catch { }
    }

    private void CancelActiveHierarchyCts()
    {
        CancellationTokenSource? cts;
        lock (hierarchyGate)
        {
            cts = activeHierarchyCts;
            activeHierarchyCts = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private void RunHierarchyUiMutation(Action mutation)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0)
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
                if (Volatile.Read(ref hierarchyDisposed) == 0)
                    mutation();
            });
        }
    }

    private async Task CommitHierarchyUiMutationAsync(Action mutation, CancellationToken ct)
    {
        if (Volatile.Read(ref hierarchyDisposed) != 0)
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
                if (Volatile.Read(ref hierarchyDisposed) == 0)
                    mutation();
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref hierarchyDisposed) == 0 && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (Volatile.Read(ref hierarchyDisposed) == 0)
                        mutation();
                });
            }
        }
    }

    private readonly struct HierarchyQueryScope(Workbench owner, CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;

        public void Dispose() => owner.ReleaseHierarchyQueryScope(cts);
    }
}
