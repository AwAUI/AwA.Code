using System.Globalization;
using System.Runtime;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Terminal;

namespace AwA.Code.Desktop;

/// <summary>
/// Track P14D / P23B background-tab <see cref="AwA.Arc.CodeEditor.TrimMemoryCaches"/> automation,
/// LRU bounded mounted-tab eviction, AwAUI GPU/Text host cache trimming, window-blur/startup
/// automatic reclamation, window-scoped <see cref="MemoryTrimCoordinator"/> registration, and
/// Developer memory commands.
/// </summary>
public sealed partial class Workbench
{
    /// <summary>
    /// Maximum mounted <see cref="EditorPane"/> instances retained per <see cref="EditorGroup"/>
    /// (active tab + up to 3 most-recently-used hidden tabs). Older hidden tabs unmount cleanly
    /// while preserving full <c>ViewState</c> and <c>EditorSession</c> undo/redo history.
    /// </summary>
    internal const int MaxMountedTabsPerGroup = 4;

    private static readonly TimeSpan PostStartupTrimDelay = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan WindowBlurTrimDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinimumAutoGcInterval = TimeSpan.FromSeconds(15);

    /// <summary>Quiet period after the last editor mount before the load-settle GC runs (debounced).</summary>
    private static readonly TimeSpan EditorLoadSettleDelay = TimeSpan.FromSeconds(2.5);

    /// <summary>Load-settle GCs are already debounced, so they only need a short throttle against other automatic GCs.</summary>
    private static readonly TimeSpan EditorLoadSettleMinimumGcInterval = TimeSpan.FromSeconds(2.5);

    /// <summary>Skip the load-settle GC unless at least this much was allocated since the previous automatic GC.</summary>
    private const long EditorLoadSettleMinimumAllocatedBytes = 8L * 1024 * 1024;

    private IDisposable? memoryTrimRegistration;
    private int memoryTrimRegistered;
    private long backgroundTabTrimCount;
    private long hostMemoryTrimCount;
    private long tabMruSequence;
    private long lastAutoGcTimestampTicks;
    private long lastAutoGcAllocatedBytes;
    private long editorLoadSettleGcCount;
    private CancellationTokenSource? pendingPostStartupTrimCts;
    private CancellationTokenSource? pendingAutoMemoryTrimCts;
    private CancellationTokenSource? pendingEditorLoadSettleCts;
    private readonly Dictionary<string, long> tabMruOrder = new(StringComparer.Ordinal);

    /// <summary>Total number of background-tab <c>CodeEditor.TrimMemoryCaches()</c> invocations performed by this window.</summary>
    internal long BackgroundTabTrimCount => Interlocked.Read(ref backgroundTabTrimCount);

    /// <summary>Total number of AwAUI host GPU/text <c>TrimMemory</c> invocations performed by this window.</summary>
    internal long HostMemoryTrimCount => Interlocked.Read(ref hostMemoryTrimCount);

    /// <summary>Total number of debounced post-editor-load GCs performed by this window.</summary>
    internal long EditorLoadSettleGcCount => Interlocked.Read(ref editorLoadSettleGcCount);

    /// <summary>True while this window's trimmer is actively registered with <see cref="MemoryTrimCoordinator.Shared"/>.</summary>
    internal bool IsMemoryTrimmerRegistered => Volatile.Read(ref memoryTrimRegistration) is not null;

    internal void TouchTabMruOnUi(EditorTab? tab)
    {
        if (tab is null)
            return;

        tabMruOrder[tab.EditorId] = ++tabMruSequence;
        if (TryGetNonTextTabPayloadOnUi(tab, out var nonText) &&
            nonText.TryGetValue(out ImagePreviewDescriptor img))
        {
            ImagePreviewView.EnsureVisibleBitmapsLoadedOnUi(img.FilePath);
        }
        if (tabMruOrder.Count > 64)
            PruneClosedTabMruEntriesOnUi();
    }

    private void PruneClosedTabMruEntriesOnUi()
    {
        var live = tabs.Peek();
        if (live.Length == 0)
        {
            tabMruOrder.Clear();
            return;
        }

        HashSet<string> liveIds = [with(capacity: live.Length, comparer: StringComparer.Ordinal)];
        for (int i = 0; i < live.Length; i++)
            liveIds.Add(live[i].EditorId);

        List<string>? stale = null;
        foreach (var id in tabMruOrder.Keys)
        {
            if (!liveIds.Contains(id))
                (stale ??= [with(capacity: 8)]).Add(id);
        }

        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
                tabMruOrder.Remove(stale[i]);
        }
    }

    /// <summary>
    /// Selects the bounded subset of tabs in <paramref name="group"/> to keep mounted in the DOM:
    /// always includes <paramref name="active"/> plus up to <see cref="MaxMountedTabsPerGroup"/> - 1
    /// most-recently-used hidden tabs so large tab counts never multiply CodeEditor/Minimap/GPU memory.
    /// </summary>
    private List<EditorTab> SelectMountedTabsForGroupOnUi(EditorGroup group, EditorTab? active)
    {
        var allTabs = tabs.Value;
        List<EditorTab> groupTabs = [with(capacity: Math.Min(allTabs.Length, 8))];
        for (int i = 0; i < allTabs.Length; i++)
        {
            if (allTabs[i].Group == group)
                groupTabs.Add(allTabs[i]);
        }

        if (active is not null)
            TouchTabMruOnUi(active);

        if (groupTabs.Count <= MaxMountedTabsPerGroup)
            return groupTabs;

        // O(N * K) zero-HashSet, zero-Sort top-K MRU selection for small fixed K = MaxMountedTabsPerGroup.
        Span<int> topIndices = stackalloc int[MaxMountedTabsPerGroup];
        Span<long> topRanks = stackalloc long[MaxMountedTabsPerGroup];
        int selectedCount = 0;

        for (int i = 0; i < groupTabs.Count; i++)
        {
            var candidate = groupTabs[i];
            long rank = ReferenceEquals(candidate, active)
                ? long.MaxValue
                : (tabMruOrder.TryGetValue(candidate.EditorId, out var r) ? r : i);

            if (selectedCount < MaxMountedTabsPerGroup)
            {
                topIndices[selectedCount] = i;
                topRanks[selectedCount] = rank;
                selectedCount++;
            }
            else
            {
                int minSlot = 0;
                long minRank = topRanks[0];
                for (int s = 1; s < MaxMountedTabsPerGroup; s++)
                {
                    if (topRanks[s] < minRank)
                    {
                        minRank = topRanks[s];
                        minSlot = s;
                    }
                }

                if (rank > minRank)
                {
                    topIndices[minSlot] = i;
                    topRanks[minSlot] = rank;
                }
            }
        }

        // Restore deterministic tab-strip order by sorting the <= 4 indices in place on stack.
        topIndices[..selectedCount].Sort();
        List<EditorTab> mounted = [with(capacity: selectedCount)];
        for (int i = 0; i < selectedCount; i++)
            mounted.Add(groupTabs[topIndices[i]]);
        return mounted;
    }

    internal void InitializeMemoryTrimCoordinatorOnMount()
    {
        if (Interlocked.Exchange(ref memoryTrimRegistered, 1) != 0 || !WindowScope.IsActive)
            return;

        var trimmerName = $"workbench:{WindowId.Value}";
        var registration = MemoryTrimCoordinator.Shared.RegisterTrimmer(trimmerName, TrimInactiveEditorCachesFromCoordinator);
        Volatile.Write(ref memoryTrimRegistration, registration);
        WindowScope.RegisterCleanup(UnregisterMemoryTrimmerOnTeardown, "memory_trim_coordinator");

        // On real desktop windows, schedule a one-shot post-startup memory settle trim to release
        // transient initialization CSS/font/GPU/GC buffers (skipped in headless ArcTestHost tests).
        // Keep its CTS independent of window-blur trimming so the initial window activation event
        // right after launch does not cancel the post-startup settle compaction.
        if (ActiveHostWindow is not null)
            SchedulePostStartupMemoryTrimOnUi(PostStartupTrimDelay);
    }

    internal void UnregisterMemoryTrimmerOnTeardown()
    {
        CancelPendingPostStartupMemoryTrim();
        CancelPendingAutoMemoryTrim();
        CancelPendingEditorLoadSettle();
        tabMruOrder.Clear();

        var registration = Interlocked.Exchange(ref memoryTrimRegistration, null);
        if (registration is null)
            return;

        try { registration.Dispose(); }
        catch { }
    }

    internal void HandleHostWindowActiveChangedForMemoryOnUi(bool isActive)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        if (isActive)
        {
            CancelPendingAutoMemoryTrim();
            return;
        }

        // Window lost focus / moved to background: aggressively reclaim retained GPU layers,
        // Metal staging buffers, TextEngine shape cache, inactive editor caches, and unused GC segments.
        ScheduleAutomaticMemoryTrimOnUi(WindowBlurTrimDelay, aggressiveHost: true, compactGc: true);
    }

    private void CancelPendingPostStartupMemoryTrim()
    {
        var previous = Interlocked.Exchange(ref pendingPostStartupTrimCts, null);
        if (previous is null)
            return;

        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private void SchedulePostStartupMemoryTrimOnUi(TimeSpan delay)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        CancelPendingPostStartupMemoryTrim();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        Volatile.Write(ref pendingPostStartupTrimCts, cts);
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted)
                    return;

                if (uiDispatcher.IsAlive)
                {
                    Post(() =>
                    {
                        if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted)
                            return;
                        RunAutomaticMemoryTrimOnUi(aggressiveHost: false, compactGc: true);
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly on teardown.
            }
            catch
            {
                // Post-startup memory trim is strictly best-effort.
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref pendingPostStartupTrimCts, null, cts), cts))
                    cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void CancelPendingAutoMemoryTrim()
    {
        var previous = Interlocked.Exchange(ref pendingAutoMemoryTrimCts, null);
        if (previous is null)
            return;

        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private void ScheduleAutomaticMemoryTrimOnUi(TimeSpan delay, bool aggressiveHost, bool compactGc)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        CancelPendingAutoMemoryTrim();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        Volatile.Write(ref pendingAutoMemoryTrimCts, cts);
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted)
                    return;

                if (uiDispatcher.IsAlive)
                {
                    Post(() =>
                    {
                        if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted)
                            return;
                        RunAutomaticMemoryTrimOnUi(aggressiveHost, compactGc);
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly by window reactivation or teardown.
            }
            catch
            {
                // Background memory trim is strictly best-effort.
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref pendingAutoMemoryTrimCts, null, cts), cts))
                    cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void RunAutomaticMemoryTrimOnUi(bool aggressiveHost, bool compactGc)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        TrimInactiveEditorCachesOnUi(includeWorkspaceCaches: true);
        TrimHostRenderAndTextCachesOnUi(aggressive: aggressiveHost);

        if (!compactGc)
            return;

        TryRunAutomaticCompactingGc(MinimumAutoGcInterval);
    }

    private bool TryRunAutomaticCompactingGc(TimeSpan minimumInterval)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Volatile.Read(ref lastAutoGcTimestampTicks);
        if (prevTicks != 0 && nowTicks - prevTicks < minimumInterval.Ticks)
            return false;

        Volatile.Write(ref lastAutoGcTimestampTicks, nowTicks);
        try
        {
            // A compacting collection is blocking either way; Aggressive additionally decommits the freed
            // regions. Forced only returned them to the GC's free list, which left phys_footprint unchanged
            // (measured: same ~20-30 ms pause, but 12-22 MB lower footprint after opening files).
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Volatile.Write(ref lastAutoGcAllocatedBytes, GC.GetTotalAllocatedBytes(precise: false));
            return true;
        }
        catch
        {
            // Automatic background GC compaction is strictly best-effort.
            return false;
        }
    }

    /// <summary>
    /// Debounced GC after editor mount bursts. Opening a document allocates far more than it retains
    /// (text decode, tokenization, bracket-pair trees, CodeLens/folding scans), and once the editor is
    /// idle nothing allocates, so no GC would otherwise run and the garbage stays committed until the
    /// next window blur. Each mount restarts the timer, so opening many files yields one collection
    /// after the burst. Skipped in headless hosts and when little was allocated since the last automatic GC.
    /// </summary>
    internal void ScheduleEditorLoadSettleGcOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted || ActiveHostWindow is null)
            return;

        CancelPendingEditorLoadSettle();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        Volatile.Write(ref pendingEditorLoadSettleCts, cts);
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(EditorLoadSettleDelay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted || !uiDispatcher.IsAlive)
                    return;

                Post(() =>
                {
                    if (token.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted)
                        return;
                    RunEditorLoadSettleGcOnUi();
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer mount or window teardown.
            }
            catch
            {
                // Load-settle GC is strictly best-effort.
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref pendingEditorLoadSettleCts, null, cts), cts))
                    cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void RunEditorLoadSettleGcOnUi()
    {
        long allocatedSinceLastGc = GC.GetTotalAllocatedBytes(precise: false) - Volatile.Read(ref lastAutoGcAllocatedBytes);
        if (allocatedSinceLastGc < EditorLoadSettleMinimumAllocatedBytes)
            return;

        // Release inactive CodeEditor layout/render caches while keeping the active window's hot
        // TextEngine / GPU render caches intact (full aggressive trim + blocking compaction runs on window blur).
        TrimInactiveEditorCachesOnUi(includeWorkspaceCaches: false);

        if (TryRunBackgroundOptimizedGc(EditorLoadSettleMinimumGcInterval))
            Interlocked.Increment(ref editorLoadSettleGcCount);
    }

    private bool TryRunBackgroundOptimizedGc(TimeSpan minimumInterval)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Volatile.Read(ref lastAutoGcTimestampTicks);
        if (prevTicks != 0 && nowTicks - prevTicks < minimumInterval.Ticks)
            return false;

        Volatile.Write(ref lastAutoGcTimestampTicks, nowTicks);
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            Volatile.Write(ref lastAutoGcAllocatedBytes, GC.GetTotalAllocatedBytes(precise: false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void CancelPendingEditorLoadSettle()
    {
        var previous = Interlocked.Exchange(ref pendingEditorLoadSettleCts, null);
        if (previous is null)
            return;

        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    /// <summary>
    /// Trims AwAUI host GPU textures (retained layers, offscreen pool, transient dst copies,
    /// Metal completed command/staging buffers) and <c>TextEngine</c> shape caches cleanly on the UI thread.
    /// </summary>
    internal void TrimHostRenderAndTextCachesOnUi(bool aggressive = true)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        try
        {
            var host = Root?.Host;
            if (host is not null)
            {
                host.TrimMemory(aggressive);
                Interlocked.Increment(ref hostMemoryTrimCount);
            }
        }
        catch
        {
            // Never disrupt workbench interaction if the render host cannot trim.
        }
    }

    private void TrimInactiveEditorCachesFromCoordinator()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        if (uiDispatcher.CheckAccess())
        {
            TrimInactiveEditorCachesOnUi(includeWorkspaceCaches: true);
            TrimHostRenderAndTextCachesOnUi(aggressive: true);
            return;
        }

        if (uiDispatcher.IsAlive)
        {
            Post(() =>
            {
                _ = TrimInactiveEditorCachesOnUi(includeWorkspaceCaches: true);
                TrimHostRenderAndTextCachesOnUi(aggressive: true);
            });
        }
    }

    /// <summary>
    /// Trims transient render caches on all open <see cref="EditorTab"/> views and hidden
    /// <see cref="ImagePreviewView"/> bitmaps across every editor group, while never touching currently
    /// visible tabs in split groups and preserving underlying <c>TextModel</c> and <c>ViewState</c> 100%.
    /// </summary>
    internal int TrimInactiveEditorCachesOnUi(bool includeWorkspaceCaches = false)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
            return 0;

        var allTabs = tabs.Peek();
        var allGroups = groups.Peek();
        var visibleTabs = new HashSet<EditorTab>(allGroups.Length);
        HashSet<string>? visibleImagePaths = null;
        var activeComparison = comparison.Peek();
        for (int i = 0; i < allGroups.Length; i++)
        {
            var selected = allGroups[i].Selected.Peek();
            if (selected is not null && activeComparison?.Tab != selected)
            {
                visibleTabs.Add(selected);
                if (TryGetNonTextTabPayloadOnUi(selected, out var nonText) &&
                    nonText.TryGetValue(out ImagePreviewDescriptor img))
                {
                    visibleImagePaths ??= [with(capacity: allGroups.Length, comparer: Documents.PathComparer)];
                    visibleImagePaths.Add(img.FilePath);
                }
            }
        }

        int trimmed = 0;
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (tab.Session.IsDisposed || visibleTabs.Contains(tab) || tab.View is not { } editor)
                continue;

            try
            {
                editor.TrimMemoryCaches();
                trimmed++;
                Interlocked.Increment(ref backgroundTabTrimCount);
            }
            catch
            {
                // Never allow a transient view cache trim failure to disrupt tab switching.
            }
        }

        // Trim hidden ImagePreviewView decoded bitmaps while preserving visible image tabs.
        trimmed += ImagePreviewView.TrimHiddenBitmaps(visibleImagePaths);

        if (includeWorkspaceCaches)
        {
            LanguageFeatures.WorkspaceSymbolNavigationAnalyzer.TrimFileCache();
            InvalidateQuickOpenFileIndexIfClosedOnUi();
            InvalidateProblemsSnapshotCache();
        }

        return trimmed;
    }

    internal RuntimeResourceCounts CaptureRuntimeResourceCounts()
    {
        int openDocs = GetAllOpenSessionsCore().Count;
        var allTabs = tabs.Peek();
        int openEditors = 0;
        for (int i = 0; i < allTabs.Length; i++)
        {
            if (!allTabs[i].Session.IsDisposed)
                openEditors++;
        }

        int runningLsp = 0;
        if (languageServices is { } lsp)
        {
            var statuses = lsp.GetStatuses();
            for (int i = 0; i < statuses.Count; i++)
            {
                if (statuses[i].State is LanguageServerSessionState.Starting
                    or LanguageServerSessionState.Initializing
                    or LanguageServerSessionState.Ready
                    or LanguageServerSessionState.Reconnecting)
                {
                    runningLsp++;
                }
            }
        }

        int runningTerminals = 0;
        var termSummaries = TerminalSessions;
        for (int i = 0; i < termSummaries.Count; i++)
        {
            if (termSummaries[i].State == TerminalSessionState.Running)
                runningTerminals++;
        }

        int runningDebugSessions = GetActiveDebugSessionCount();

        return new RuntimeResourceCounts(
            OpenDocumentCount: openDocs,
            OpenEditorCount: openEditors,
            RunningLanguageServerCount: runningLsp,
            RunningTerminalCount: runningTerminals,
            RunningDebugSessionCount: runningDebugSessions);
    }

    /// <summary>
    /// Captures a lightweight runtime memory and resource snapshot via <see cref="MemoryTrimCoordinator.Shared"/>.
    /// </summary>
    public RuntimeMemorySnapshot CaptureRuntimeMemorySnapshot() =>
        MemoryTrimCoordinator.Shared.CaptureSnapshot(CaptureRuntimeResourceCounts());

    /// <summary>
    /// Runs all registered memory trimmers via <see cref="MemoryTrimCoordinator.Shared"/> and returns a structured report.
    /// </summary>
    public MemoryTrimReport TrimMemoryNow(bool compactGc = false) =>
        MemoryTrimCoordinator.Shared.TrimNow(compactGc);

    internal RuntimeMemorySnapshot ShowMemoryStatusFromDeveloperCommandOnUi()
    {
        var snapshot = CaptureRuntimeMemorySnapshot();
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            message: snapshot.FormatSummary(),
            source: L("memory.source"),
            actions:
            [
                new WorkbenchNotificationAction(
                    Label: L("memory.trimNow"),
                    IsPrimary: true,
                    OnInvoke: () => TrimMemoryCachesFromDeveloperCommandOnUi()),
            ],
            title: L("memory.statusTitle"));
        return snapshot;
    }

    internal MemoryTrimReport TrimMemoryCachesFromDeveloperCommandOnUi()
    {
        var report = TrimMemoryNow(compactGc: true);
        double managedBeforeMiB = report.ManagedHeapBytesBefore / (1024.0 * 1024.0);
        double managedAfterMiB = report.ManagedHeapBytesAfter / (1024.0 * 1024.0);
        double wsBeforeMiB = report.WorkingSetBytesBefore / (1024.0 * 1024.0);
        double wsAfterMiB = report.WorkingSetBytesAfter / (1024.0 * 1024.0);

        var summary = L(
            "memory.trimSummary",
            report.SucceededTrimmerCount.ToString(CultureInfo.InvariantCulture),
            report.ExecutedTrimmerCount.ToString(CultureInfo.InvariantCulture),
            managedBeforeMiB.ToString("F1", CultureInfo.InvariantCulture),
            managedAfterMiB.ToString("F1", CultureInfo.InvariantCulture),
            wsBeforeMiB.ToString("F1", CultureInfo.InvariantCulture),
            wsAfterMiB.ToString("F1", CultureInfo.InvariantCulture));

        ShowNotificationOnUi(
            NotificationSeverity.Info,
            message: summary,
            source: L("memory.source"),
            title: L("memory.trimTitle"));
        return report;
    }
}
