using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Layout;
using AwA.Code.Core.Recovery;
using AwA.Code.Desktop.Foundation;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private sealed class PendingDeferredDraftSlot(string documentId)
    {
        public string DocumentId { get; } = documentId;
        public EditorSession? Session;
        public int DocumentVersion;
        public DateTimeOffset? FirstDirtyAtUtc;
        public ITimer? Timer;
        public bool IsPending;
    }

    private const int MaxRecoveryDocumentIdCacheEntries = 1024;
    private static readonly TimeSpan LayoutRecoverySaveDebounceDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan TeardownRecoveryFlushTimeout = TimeSpan.FromSeconds(3);
    private static readonly ConcurrentDictionary<string, string> RecoveryDocumentIdCache = new(StringComparer.Ordinal);
    private static readonly DraftBackupSchedulerOptions ImmediateWriteSchedulerOptions =
        new(DebounceDelay: TimeSpan.Zero, MaxWaitDelay: TimeSpan.Zero);

    private readonly Lock recoverySync = new();
    private readonly List<EditorSession> untitledRecoverySessions = [];
    private readonly HashSet<EditorSession> untitledRecoverySessionSet = new(ReferenceEqualityComparer.Instance);
    private readonly Documents untitledRecoveryDocuments;
    private readonly List<RecoveredDraftItem> recoveredConflictDrafts = [];
    private readonly List<RecoveredDraftItem> recoveredUntitledDrafts = [];
    private readonly Dictionary<string, long> recoveryRevisionFloors = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> recoveryDocIdBySessionId = new();
    private readonly Dictionary<string, PendingDeferredDraftSlot> pendingDeferredDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> pendingWorkspaceSavesById = new(StringComparer.Ordinal);

    private WorkspaceRecoveryStore? recoveryStore;
    private DraftBackupScheduler? recoveryScheduler;
    private TimeProvider recoveryTimeProvider = TimeProvider.System;
    private ITimer? layoutRecoverySaveTimer;
    private bool layoutRecoverySavePending;
    private bool layoutRecoverySaveRequestedWhileInFlight;
    private Task? inFlightLayoutRecoverySaveTask;
    private string recoveryWorkspaceRoot = string.Empty;
    private string recoveryWorkspaceId = string.Empty;
    private string? lastAutoRestoredWorkspaceId;
    private Task? lastAutoRestoreTask;
    private WorkspaceRecoveryReport? lastRecoveryReport;
    private long draftBackupMaterializeCount;
    private int recoveryInitialized;
    private int recoveryMountedOnce;
    private int recoveryDetached;
    private int restoringWorkspaceState;
    private int pendingAutoRestoreCount;
    private int teardownRecoveryCaptured;
    private WorkspaceRecoverySnapshotInput? pendingTeardownRecoverySnapshot;
    private WorkspaceRecoveryStore? pendingTeardownRecoveryStore;
    private DraftBackupScheduler? pendingTeardownRecoveryScheduler;
    private Task? pendingTeardownInFlightLayoutSave;
    private List<Task>? pendingTeardownWorkspaceSaves;

    internal bool IsWorkspaceAutoRestoreInFlight =>
        Volatile.Read(ref pendingAutoRestoreCount) > 0 || Volatile.Read(ref restoringWorkspaceState) > 0;

    internal long DraftBackupMaterializeCountForTesting => Interlocked.Read(ref draftBackupMaterializeCount);

    internal bool HasPendingDeferredDraftForTesting(Uri canonicalUri)
    {
        var docId = BuildRecoveryDocumentId(canonicalUri);
        lock (recoverySync)
            return pendingDeferredDrafts.TryGetValue(docId, out var slot) && slot.IsPending;
    }

    public WorkspaceRecoveryReport? LastRecoveryReport
    {
        get
        {
            lock (recoverySync)
                return lastRecoveryReport;
        }
    }

    public IReadOnlyList<RecoveredDraftItem> RecoveredConflictDrafts
    {
        get
        {
            lock (recoverySync)
                return [.. recoveredConflictDrafts];
        }
    }

    public IReadOnlyList<RecoveredDraftItem> RecoveredUntitledDrafts
    {
        get
        {
            lock (recoverySync)
                return [.. recoveredUntitledDrafts];
        }
    }

    internal bool HasActiveRecoveryConflictComparison => comparison.Peek() is { Conflict: true };

    internal WorkspaceRecoveryStore RecoveryStore
    {
        get
        {
            EnsureLayoutTreeAndRecoveryInitialized();
            lock (recoverySync)
                return recoveryStore!;
        }
    }

    internal string RecoveryWorkspaceId
    {
        get
        {
            EnsureLayoutTreeAndRecoveryInitialized();
            lock (recoverySync)
                return recoveryWorkspaceId;
        }
    }

    internal void SetRecoveryTimeProviderForTesting(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        DraftBackupScheduler? oldScheduler;
        List<ITimer>? timersToDispose;
        ITimer? oldLayoutTimer;
        lock (recoverySync)
        {
            recoveryTimeProvider = timeProvider;
            timersToDispose = ClearPendingDeferredDraftsLocked();
            oldLayoutTimer = layoutRecoverySaveTimer;
            layoutRecoverySaveTimer = null;
            layoutRecoverySavePending = false;
            layoutRecoverySaveRequestedWhileInFlight = false;
            oldScheduler = recoveryScheduler;
            recoveryScheduler = null;
            if (recoveryStore is not null)
            {
                recoveryStore = new WorkspaceRecoveryStore(ProfileDirectory, recoveryTimeProvider);
                if (!string.IsNullOrWhiteSpace(recoveryWorkspaceId))
                {
                    recoveryScheduler = new DraftBackupScheduler(
                        recoveryStore,
                        recoveryWorkspaceId,
                        recoveryWorkspaceRoot,
                        recoveryTimeProvider,
                        ImmediateWriteSchedulerOptions);
                }
            }
        }
        DisposeDeferredTimers(timersToDispose);
        DisposeTimerBestEffort(oldLayoutTimer);
        oldScheduler?.Dispose();
    }

    internal void InitializeLayoutTreeAndRecovery()
    {
        if (Interlocked.Exchange(ref recoveryInitialized, 1) != 0)
            return;

        if (uiDispatcher.CheckAccess())
            SyncLayoutTreeWithLegacyGroupsOnUi();

        var resolvedRoot = ResolveCurrentRecoveryWorkspaceRoot();
        var resolvedWorkspaceId = ComputeRecoveryWorkspaceId(resolvedRoot);

        lock (recoverySync)
        {
            recoveryWorkspaceRoot = resolvedRoot;
            recoveryWorkspaceId = resolvedWorkspaceId;
            recoveryStore ??= new WorkspaceRecoveryStore(ProfileDirectory, recoveryTimeProvider);
            recoveryScheduler ??= new DraftBackupScheduler(
                recoveryStore,
                recoveryWorkspaceId,
                recoveryWorkspaceRoot,
                recoveryTimeProvider,
                ImmediateWriteSchedulerOptions);
        }

        var registry = EnsureDocumentSessionsInitialized();
        registry.SessionCreated += OnRecoverySessionLifecycleChanged;
        registry.SessionDisposed += OnRecoverySessionLifecycleChanged;
        registry.SessionContentChanged += OnRecoverySessionContentChanged;
        registry.SessionSaved += OnRecoverySessionSaved;
        WindowScope.RegisterCleanup(DetachLayoutTreeAndRecoveryOnTeardown, "layout_recovery");
    }

    internal void DetachLayoutTreeAndRecoveryOnTeardown()
    {
        if (Interlocked.Exchange(ref recoveryDetached, 1) != 0)
            return;

        if (sessionRegistry is { } registry)
        {
            registry.SessionCreated -= OnRecoverySessionLifecycleChanged;
            registry.SessionDisposed -= OnRecoverySessionLifecycleChanged;
            registry.SessionContentChanged -= OnRecoverySessionContentChanged;
            registry.SessionSaved -= OnRecoverySessionSaved;
        }

        DraftBackupScheduler? schedulerToDispose;
        EditorSession[] untitledToDispose;
        List<ITimer>? timersToDispose;
        ITimer? layoutTimerToDispose;
        lock (recoverySync)
        {
            timersToDispose = ClearPendingDeferredDraftsLocked();
            layoutTimerToDispose = layoutRecoverySaveTimer;
            layoutRecoverySaveTimer = null;
            layoutRecoverySavePending = false;
            layoutRecoverySaveRequestedWhileInFlight = false;
            recoveryDocIdBySessionId.Clear();
            schedulerToDispose = recoveryScheduler;
            recoveryScheduler = null;
            untitledToDispose = [.. untitledRecoverySessions];
            untitledRecoverySessions.Clear();
            untitledRecoverySessionSet.Clear();
        }

        DisposeDeferredTimers(timersToDispose);
        DisposeTimerBestEffort(layoutTimerToDispose);
        schedulerToDispose?.Dispose();

        foreach (var session in untitledToDispose)
        {
            session.ContentChanged -= OnRecoverySessionContentChanged;
            if (!session.IsDisposed)
                DisposeSession(session);
        }
    }

    internal void OnLayoutRecoveryWorkspaceChanged(string workspaceRoot)
    {
        EnsureLayoutTreeAndRecoveryInitialized();

        var normalizedRoot = NormalizeWorkspaceRootPath(workspaceRoot);
        var nextWorkspaceId = ComputeRecoveryWorkspaceId(normalizedRoot);

        DraftBackupScheduler? oldScheduler = null;
        List<ITimer>? timersToDispose = null;
        lock (recoverySync)
        {
            layoutRecoverySavePending = false;
            layoutRecoverySaveRequestedWhileInFlight = false;
            layoutRecoverySaveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            if (string.IsNullOrWhiteSpace(normalizedRoot))
                lastAutoRestoredWorkspaceId = null;

            if (string.Equals(recoveryWorkspaceId, nextWorkspaceId, StringComparison.Ordinal))
            {
                recoveryWorkspaceRoot = normalizedRoot;
                return;
            }

            recoveryWorkspaceRoot = normalizedRoot;
            recoveryWorkspaceId = nextWorkspaceId;
            recoveryRevisionFloors.Clear();
            recoveryDocIdBySessionId.Clear();
            timersToDispose = ClearPendingDeferredDraftsLocked();
            oldScheduler = recoveryScheduler;
            recoveryStore ??= new WorkspaceRecoveryStore(ProfileDirectory, recoveryTimeProvider);
            recoveryScheduler = new DraftBackupScheduler(
                recoveryStore,
                recoveryWorkspaceId,
                recoveryWorkspaceRoot,
                recoveryTimeProvider,
                ImmediateWriteSchedulerOptions);
        }

        DisposeDeferredTimers(timersToDispose);
        oldScheduler?.Dispose();
    }

    internal void NotifyRecoveryDocumentDirty(EditorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Volatile.Read(ref recoveryDetached) != 0 || Volatile.Read(ref restoringWorkspaceState) != 0)
            return;
        if (session.IsDisposed || !session.Document.Dirty)
            return;

        EnsureLayoutTreeAndRecoveryInitialized();
        DraftBackupScheduler? immediateScheduler = null;
        int currentVersion = session.Document.Version;

        lock (recoverySync)
        {
            if (Volatile.Read(ref recoveryDetached) != 0 || recoveryScheduler is null)
                return;

            var docId = GetOrCacheRecoveryDocumentIdLocked(session);
            if (!pendingDeferredDrafts.TryGetValue(docId, out var slot))
            {
                slot = new PendingDeferredDraftSlot(docId);
                slot.Timer = recoveryTimeProvider.CreateTimer(
                    OnDeferredDraftDebounceTimerFired,
                    slot,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                pendingDeferredDrafts[docId] = slot;
            }

            var now = recoveryTimeProvider.GetUtcNow();
            slot.Session = session;
            slot.DocumentVersion = currentVersion;
            slot.IsPending = true;
            slot.FirstDirtyAtUtc ??= now;

            var debounceDue = now + DraftBackupSchedulerOptions.DefaultDebounceDelay;
            var maxWaitDue = slot.FirstDirtyAtUtc.Value + DraftBackupSchedulerOptions.DefaultMaxWaitDelay;
            var targetDue = debounceDue <= maxWaitDue ? debounceDue : maxWaitDue;
            var remaining = targetDue - now;

            if (remaining <= TimeSpan.Zero)
            {
                slot.IsPending = false;
                slot.Session = null;
                slot.FirstDirtyAtUtc = null;
                slot.Timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                immediateScheduler = recoveryScheduler;
            }
            else
            {
                slot.Timer?.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        if (immediateScheduler is not null && !session.IsDisposed && session.Document.Dirty)
        {
            var input = BuildDraftBackupInput(session);
            lock (recoverySync)
            {
                if (Volatile.Read(ref recoveryDetached) != 0 || !ReferenceEquals(recoveryScheduler, immediateScheduler))
                    return;
            }
            immediateScheduler.ScheduleDirty(input);
        }
    }

    private void OnDeferredDraftDebounceTimerFired(object? state)
    {
        if (state is not PendingDeferredDraftSlot slot)
            return;

        EditorSession? session;
        DraftBackupScheduler? scheduler;
        lock (recoverySync)
        {
            if (Volatile.Read(ref recoveryDetached) != 0 ||
                Volatile.Read(ref restoringWorkspaceState) != 0 ||
                !slot.IsPending ||
                slot.Session is null ||
                recoveryScheduler is null)
            {
                return;
            }

            session = slot.Session;
            scheduler = recoveryScheduler;
            slot.IsPending = false;
            slot.Session = null;
            slot.FirstDirtyAtUtc = null;
        }

        if (session.IsDisposed || !session.Document.Dirty)
            return;

        DraftBackupInput input;
        try
        {
            input = BuildDraftBackupInput(session);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        lock (recoverySync)
        {
            if (Volatile.Read(ref recoveryDetached) != 0 || !ReferenceEquals(recoveryScheduler, scheduler))
                return;
        }

        try
        {
            scheduler.ScheduleDirty(input);
        }
        catch (ObjectDisposedException)
        {
            // Scheduler disposed concurrently during teardown/workspace switch.
        }
    }

    private void CancelPendingDeferredDraftLocked(string docId)
    {
        if (pendingDeferredDrafts.TryGetValue(docId, out var slot))
        {
            slot.IsPending = false;
            slot.Session = null;
            slot.FirstDirtyAtUtc = null;
            slot.Timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private List<ITimer>? ClearPendingDeferredDraftsLocked()
    {
        if (pendingDeferredDrafts.Count == 0)
            return null;

        List<ITimer> timers = [with(capacity: pendingDeferredDrafts.Count)];
        foreach (var slot in pendingDeferredDrafts.Values)
        {
            slot.IsPending = false;
            slot.Session = null;
            slot.FirstDirtyAtUtc = null;
            if (slot.Timer is not null)
                timers.Add(slot.Timer);
            slot.Timer = null;
        }
        pendingDeferredDrafts.Clear();
        return timers;
    }

    private static void DisposeDeferredTimers(List<ITimer>? timers)
    {
        if (timers is null)
            return;

        for (int i = 0; i < timers.Count; i++)
        {
            DisposeTimerBestEffort(timers[i]);
        }
    }

    private static void DisposeTimerBestEffort(ITimer? timer)
    {
        if (timer is null)
            return;

        try { timer.Dispose(); }
        catch { }
    }

    internal void ScheduleLayoutRecoverySave()
    {
        if (Volatile.Read(ref recoveryDetached) != 0 ||
            Volatile.Read(ref restoringWorkspaceState) != 0 ||
            Volatile.Read(ref pendingAutoRestoreCount) != 0 ||
            IsTeardownStarted ||
            IsWorkspaceExplicitlyClosed ||
            composition.OwnsEphemeralProfile)
        {
            return;
        }

        EnsureLayoutTreeAndRecoveryInitialized();
        lock (recoverySync)
        {
            if (Volatile.Read(ref recoveryDetached) != 0 ||
                recoveryStore is null ||
                string.IsNullOrWhiteSpace(recoveryWorkspaceRoot))
            {
                return;
            }

            layoutRecoverySavePending = true;
            layoutRecoverySaveTimer ??= recoveryTimeProvider.CreateTimer(
                OnLayoutRecoverySaveDebounceTimerFired,
                state: null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            layoutRecoverySaveTimer.Change(LayoutRecoverySaveDebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnLayoutRecoverySaveDebounceTimerFired(object? _)
    {
        lock (recoverySync)
        {
            if (Volatile.Read(ref recoveryDetached) != 0 ||
                Volatile.Read(ref restoringWorkspaceState) != 0 ||
                Volatile.Read(ref pendingAutoRestoreCount) != 0 ||
                IsTeardownStarted ||
                IsWorkspaceExplicitlyClosed ||
                !layoutRecoverySavePending)
            {
                layoutRecoverySavePending = false;
                return;
            }

            layoutRecoverySavePending = false;
            if (inFlightLayoutRecoverySaveTask is { IsCompleted: false })
            {
                layoutRecoverySaveRequestedWhileInFlight = true;
                return;
            }

            inFlightLayoutRecoverySaveTask = RunDebouncedLayoutRecoverySaveLoopAsync();
        }
    }

    private async Task RunDebouncedLayoutRecoverySaveLoopAsync()
    {
        while (true)
        {
            try
            {
                if (Volatile.Read(ref recoveryDetached) != 0 ||
                    Volatile.Read(ref restoringWorkspaceState) != 0 ||
                    Volatile.Read(ref pendingAutoRestoreCount) != 0 ||
                    IsTeardownStarted ||
                    IsWorkspaceExplicitlyClosed ||
                    composition.OwnsEphemeralProfile)
                {
                    return;
                }

                if (!uiDispatcher.CheckAccess() && !uiDispatcher.IsAlive)
                    return;

                var ct = WindowScope.LifetimeToken;
                var captured = await RunOnUiOrDirectAsync(() =>
                {
                    if (Volatile.Read(ref recoveryDetached) != 0 ||
                        Volatile.Read(ref restoringWorkspaceState) != 0 ||
                        Volatile.Read(ref pendingAutoRestoreCount) != 0 ||
                        IsTeardownStarted ||
                        IsWorkspaceExplicitlyClosed)
                    {
                        return (Valid: false, LayoutJson: string.Empty, Chrome: (WorkspaceChromeSnapshot?)null, Root: string.Empty);
                    }

                    CaptureAllTabViewStatesOnUi();
                    SyncLayoutTreeWithLegacyGroupsOnUi();
                    var layoutJson = ExportLayoutSnapshotJson();
                    var chrome = CaptureWorkspaceChromeSnapshotOnUi();
                    var currentRoot = ResolveCurrentRecoveryWorkspaceRoot();
                    return (Valid: !string.IsNullOrWhiteSpace(currentRoot), LayoutJson: layoutJson, Chrome: (WorkspaceChromeSnapshot?)chrome, Root: currentRoot);
                }, ct).ConfigureAwait(false);

                if (!captured.Valid)
                    return;

                WorkspaceRecoveryStore? store;
                string workspaceId;
                string workspaceRoot;
                lock (recoverySync)
                {
                    if (Volatile.Read(ref recoveryDetached) != 0 || recoveryStore is null)
                        return;

                    var normalized = NormalizeWorkspaceRootPath(captured.Root);
                    var capturedWorkspaceId = ComputeRecoveryWorkspaceId(normalized);
                    if (!string.Equals(recoveryWorkspaceId, capturedWorkspaceId, StringComparison.Ordinal))
                        return;

                    store = recoveryStore;
                    workspaceId = recoveryWorkspaceId;
                    workspaceRoot = normalized;
                }

                await store.SaveLayoutAsync(
                    workspaceId,
                    workspaceRoot,
                    captured.LayoutJson,
                    captured.Chrome,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Workspace,
                    "recovery.debounced_layout_save_failed",
                    ex,
                    WindowId.Value,
                    WorkspaceEpoch);
            }

            lock (recoverySync)
            {
                if (layoutRecoverySaveRequestedWhileInFlight &&
                    Volatile.Read(ref recoveryDetached) == 0 &&
                    Volatile.Read(ref restoringWorkspaceState) == 0 &&
                    Volatile.Read(ref pendingAutoRestoreCount) == 0 &&
                    !IsTeardownStarted &&
                    !IsWorkspaceExplicitlyClosed)
                {
                    layoutRecoverySaveRequestedWhileInFlight = false;
                    continue;
                }

                inFlightLayoutRecoverySaveTask = null;
                return;
            }
        }
    }

    internal async Task WaitForAllRecoverySavesAsync(CancellationToken ct = default)
    {
        DraftBackupScheduler? scheduler;
        Task? layoutTask;
        Task[] workspaceSaveTasks;
        lock (recoverySync)
        {
            scheduler = recoveryScheduler;
            layoutTask = inFlightLayoutRecoverySaveTask;
            workspaceSaveTasks = pendingWorkspaceSavesById.Count == 0
                ? []
                : [.. pendingWorkspaceSavesById.Values];
        }

        if (scheduler is not null)
            await scheduler.WaitForIdleAsync(ct).ConfigureAwait(false);
        if (layoutTask is not null)
            await layoutTask.WaitAsync(ct).ConfigureAwait(false);
        if (workspaceSaveTasks.Length > 0)
            await Task.WhenAll(workspaceSaveTasks).WaitAsync(ct).ConfigureAwait(false);
    }

    internal Task WaitForAutoRestoreAsync(CancellationToken ct = default)
    {
        Task? restoreTask;
        lock (recoverySync)
            restoreTask = lastAutoRestoreTask;
        return restoreTask is not null ? restoreTask.WaitAsync(ct) : Task.CompletedTask;
    }

    internal WorkspaceRecoverySnapshotInput? TryCaptureCurrentWorkspaceRecoverySnapshot(
        bool onUiThread,
        bool includeDirtyDrafts = true)
    {
        if (Volatile.Read(ref recoveryInitialized) == 0 ||
            Volatile.Read(ref recoveryDetached) != 0 ||
            composition.OwnsEphemeralProfile)
        {
            return null;
        }

        // Never overwrite an existing persisted workspace snapshot with an empty layout while initial
        // auto-restore has not yet completed.
        if (Volatile.Read(ref restoringWorkspaceState) != 0 ||
            (Volatile.Read(ref pendingAutoRestoreCount) > 0 && tabs.Peek().Length == 0))
        {
            return null;
        }

        var currentRoot = ResolveCurrentRecoveryWorkspaceRoot();
        if (string.IsNullOrWhiteSpace(currentRoot))
            return null;

        var normalizedRoot = NormalizeWorkspaceRootPath(currentRoot);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
            return null;

        if (onUiThread)
        {
            CaptureAllTabViewStatesOnUi();
            SyncLayoutTreeWithLegacyGroupsOnUi();
        }

        var layoutJson = ExportLayoutSnapshotJson();
        var chrome = CaptureWorkspaceChromeSnapshotOnUi();
        var dirtyDrafts = includeDirtyDrafts ? CaptureAllDirtyDraftInputsOnUi() : Array.Empty<DraftBackupInput>();
        var workspaceId = ComputeRecoveryWorkspaceId(normalizedRoot);

        return new WorkspaceRecoverySnapshotInput(
            WorkspaceId: workspaceId,
            WorkspaceRoot: normalizedRoot,
            LayoutTreeJson: layoutJson,
            Drafts: dirtyDrafts,
            Chrome: chrome);
    }

    internal WorkspaceRecoverySnapshotInput? TryCaptureOutgoingWorkspaceRecoverySnapshotForSwitch(
        string targetWorkspaceRoot,
        bool onUiThread,
        out bool isDifferentWorkspace)
    {
        EnsureLayoutTreeAndRecoveryInitialized();
        var normalizedTarget = NormalizeWorkspaceRootPath(targetWorkspaceRoot);
        var targetWorkspaceId = ComputeRecoveryWorkspaceId(normalizedTarget);

        string currentRoot = ResolveCurrentRecoveryWorkspaceRoot();
        string currentWorkspaceId;
        lock (recoverySync)
        {
            currentWorkspaceId = string.IsNullOrWhiteSpace(currentRoot)
                ? recoveryWorkspaceId
                : ComputeRecoveryWorkspaceId(currentRoot);
        }

        isDifferentWorkspace = !string.Equals(currentWorkspaceId, targetWorkspaceId, StringComparison.Ordinal);
        if (!isDifferentWorkspace || string.IsNullOrWhiteSpace(currentRoot))
            return null;

        var snapshot = TryCaptureCurrentWorkspaceRecoverySnapshot(onUiThread, includeDirtyDrafts: true);
        if (snapshot is not null)
        {
            lock (recoverySync)
            {
                layoutRecoverySavePending = false;
                layoutRecoverySaveRequestedWhileInFlight = false;
                layoutRecoverySaveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
        return snapshot;
    }

    internal Task PersistCapturedWorkspaceRecoverySnapshotAsync(
        WorkspaceRecoverySnapshotInput snapshot,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        EnsureLayoutTreeAndRecoveryInitialized();

        WorkspaceRecoveryStore? store;
        DraftBackupScheduler? matchingScheduler = null;
        Task? inFlightLayout;
        Task? priorWorkspaceSave;
        lock (recoverySync)
        {
            store = recoveryStore;
            if (store is null)
                return Task.CompletedTask;

            if (string.Equals(recoveryWorkspaceId, snapshot.WorkspaceId, StringComparison.Ordinal))
            {
                matchingScheduler = recoveryScheduler;
                foreach (var slot in pendingDeferredDrafts.Values)
                {
                    slot.IsPending = false;
                    slot.Session = null;
                    slot.FirstDirtyAtUtc = null;
                    slot.Timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }

            inFlightLayout = inFlightLayoutRecoverySaveTask;
            pendingWorkspaceSavesById.TryGetValue(snapshot.WorkspaceId, out priorWorkspaceSave);
        }

        var saveTask = PersistCapturedSnapshotCoreAsync(
            store,
            snapshot,
            matchingScheduler,
            inFlightLayout,
            priorWorkspaceSave,
            ct);

        TrackPendingWorkspaceSave(snapshot.WorkspaceId, saveTask);
        return saveTask;
    }

    internal void StartBackgroundOutgoingWorkspaceSave(WorkspaceRecoverySnapshotInput snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var saveTask = PersistCapturedWorkspaceRecoverySnapshotAsync(snapshot, CancellationToken.None);
        Tasks.Track(DiagnosticCategories.Workspace, "recovery.save_outgoing_workspace", saveTask);
    }

    private void TrackPendingWorkspaceSave(string workspaceId, Task saveTask)
    {
        lock (recoverySync)
            pendingWorkspaceSavesById[workspaceId] = saveTask;

        _ = saveTask.ContinueWith(
            static (completed, state) =>
            {
                var (owner, wsId) = ((Workbench Owner, string WorkspaceId))state!;
                lock (owner.recoverySync)
                {
                    if (owner.pendingWorkspaceSavesById.TryGetValue(wsId, out var current) &&
                        ReferenceEquals(current, completed))
                    {
                        owner.pendingWorkspaceSavesById.Remove(wsId);
                    }
                }
            },
            (this, workspaceId),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task PersistCapturedSnapshotCoreAsync(
        WorkspaceRecoveryStore store,
        WorkspaceRecoverySnapshotInput snapshot,
        DraftBackupScheduler? matchingScheduler,
        Task? inFlightLayout,
        Task? priorWorkspaceSave,
        CancellationToken ct)
    {
        try
        {
            if (priorWorkspaceSave is not null)
            {
                try { await priorWorkspaceSave.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (inFlightLayout is not null)
            {
                try { await inFlightLayout.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (matchingScheduler is not null)
            {
                try { await matchingScheduler.WaitForIdleAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            var commit = await store.SaveSnapshotAsync(snapshot, ct).ConfigureAwait(false);
            if (!commit.Succeeded)
            {
                Diagnostics.RecordEvent(
                    DiagnosticCategories.Workspace,
                    "recovery.snapshot_persist_failed",
                    AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
                    WindowId.Value,
                    WorkspaceEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(snapshot.WorkspaceRoot));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "recovery.snapshot_persist_exception",
                ex,
                WindowId.Value,
                WorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.AnonymizePath(snapshot.WorkspaceRoot));
        }
    }

    internal void MarkRecoveryMountedOnUi() => Volatile.Write(ref recoveryMountedOnce, 1);

    internal void CaptureRecoverySnapshotForTeardown(bool onUiThread)
    {
        if (Interlocked.Exchange(ref teardownRecoveryCaptured, 1) != 0)
            return;

        if (Volatile.Read(ref recoveryInitialized) == 0 ||
            Volatile.Read(ref recoveryDetached) != 0 ||
            composition.OwnsEphemeralProfile)
        {
            return;
        }

        // Do not create profile/recovery directories on disposal when a headless Workbench instance was
        // constructed and disposed without ever mounting or opening/mutating any documents.
        if (Volatile.Read(ref recoveryMountedOnce) == 0 &&
            tabs.Peek().Length == 0 &&
            CaptureAllDirtyDraftInputsOnUi().Count == 0)
        {
            return;
        }

        // If the user explicitly confirmed "Don't Save" on window close, preserve the open tab layout
        // without resurrecting discarded dirty drafts on next launch.
        WorkspaceRecoverySnapshotInput? snapshot = null;
        try
        {
            snapshot = TryCaptureCurrentWorkspaceRecoverySnapshot(onUiThread, includeDirtyDrafts: !allowExit);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "recovery.teardown_capture_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }

        lock (recoverySync)
        {
            pendingTeardownRecoverySnapshot = snapshot;
            pendingTeardownRecoveryStore = recoveryStore;
            pendingTeardownRecoveryScheduler = recoveryScheduler;
            pendingTeardownInFlightLayoutSave = inFlightLayoutRecoverySaveTask;
            if (pendingWorkspaceSavesById.Count > 0)
                pendingTeardownWorkspaceSaves = [with(capacity: pendingWorkspaceSavesById.Count), .. pendingWorkspaceSavesById.Values];
        }
    }

    internal async Task FlushCapturedTeardownRecoverySnapshotAsync()
    {
        WorkspaceRecoverySnapshotInput? snapshot;
        WorkspaceRecoveryStore? store;
        DraftBackupScheduler? scheduler;
        Task? inFlightLayout;
        List<Task>? workspaceSaves;

        lock (recoverySync)
        {
            snapshot = pendingTeardownRecoverySnapshot;
            store = pendingTeardownRecoveryStore;
            scheduler = pendingTeardownRecoveryScheduler;
            inFlightLayout = pendingTeardownInFlightLayoutSave;
            workspaceSaves = pendingTeardownWorkspaceSaves;
            pendingTeardownRecoverySnapshot = null;
            pendingTeardownRecoveryStore = null;
            pendingTeardownRecoveryScheduler = null;
            pendingTeardownInFlightLayoutSave = null;
            pendingTeardownWorkspaceSaves = null;
        }

        if (snapshot is null && scheduler is null && inFlightLayout is null && workspaceSaves is null)
            return;

        using var timeoutCts = new CancellationTokenSource(TeardownRecoveryFlushTimeout);
        var ct = timeoutCts.Token;

        try
        {
            if (workspaceSaves is { Count: > 0 })
            {
                try { await Task.WhenAll(workspaceSaves).WaitAsync(ct).ConfigureAwait(false); }
                catch { }
            }

            if (inFlightLayout is not null)
            {
                try { await inFlightLayout.WaitAsync(ct).ConfigureAwait(false); }
                catch { }
            }

            if (scheduler is not null)
            {
                try { await scheduler.WaitForIdleAsync(ct).ConfigureAwait(false); }
                catch { }
            }

            if (snapshot is not null && store is not null)
            {
                var commit = await store.SaveSnapshotAsync(snapshot, ct).ConfigureAwait(false);
                if (!commit.Succeeded)
                {
                    Diagnostics.RecordEvent(
                        DiagnosticCategories.Workspace,
                        "recovery.teardown_flush_failed",
                        AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
                        WindowId.Value,
                        WorkspaceEpoch,
                        anonymousTargetId: DiagnosticSanitizer.AnonymizePath(snapshot.WorkspaceRoot));
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "recovery.teardown_flush_exception",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    private async Task WaitForPendingWorkspaceSaveAsync(string workspaceId, CancellationToken ct)
    {
        Task? pending;
        lock (recoverySync)
            pendingWorkspaceSavesById.TryGetValue(workspaceId, out pending);

        if (pending is not null)
        {
            try { await pending.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
    }

    internal bool ScheduleAutoRestoreForLoadedWorkspaceOnUi(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            !IsMounted ||
            !WindowScope.IsActive ||
            IsTeardownStarted ||
            Volatile.Read(ref recoveryDetached) != 0)
        {
            return false;
        }

        EnsureLayoutTreeAndRecoveryInitialized();
        var normalizedRoot = NormalizeWorkspaceRootPath(workspaceRoot);
        var targetRecoveryWorkspaceId = ComputeRecoveryWorkspaceId(normalizedRoot);

        WorkspaceRecoveryStore store;
        bool hasPendingSaveForTarget;
        lock (recoverySync)
        {
            if (string.Equals(lastAutoRestoredWorkspaceId, targetRecoveryWorkspaceId, StringComparison.Ordinal))
                return false;

            lastAutoRestoredWorkspaceId = targetRecoveryWorkspaceId;
            store = recoveryStore!;
            hasPendingSaveForTarget = pendingWorkspaceSavesById.ContainsKey(targetRecoveryWorkspaceId);
        }

        // Respect tabs already opened concurrently (e.g., external file activation or explicit CLI args).
        if (tabs.Peek().Length > 0)
            return false;

        // Fast path for brand-new workspaces with no saved recovery manifest: skip background task overhead
        // and immediately honor startupEditor (e.g. README or Welcome).
        bool hasPersistedManifest =
            hasPendingSaveForTarget ||
            File.Exists(store.GetManifestPath(targetRecoveryWorkspaceId)) ||
            File.Exists(store.GetPreviousManifestPath(targetRecoveryWorkspaceId));

        if (!hasPersistedManifest)
        {
            TryOpenStartupReadmeIfConfiguredOnUi(workspaceRoot);
            return false;
        }

        var capturedWorkspaceScopeId = WorkspaceScope?.Id;
        var capturedWorkspaceEpoch = WorkspaceEpoch;
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;

        Interlocked.Increment(ref pendingAutoRestoreCount);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (recoverySync)
            lastAutoRestoreTask = completion.Task;

        DispatchBackgroundUiWork(
            DiagnosticCategories.Workspace,
            "recovery.auto_restore",
            async ct =>
            {
                try
                {
                    await RestoreWorkspaceStateCoreAsync(
                        expectedRecoveryWorkspaceId: targetRecoveryWorkspaceId,
                        expectedWorkspaceScopeId: capturedWorkspaceScopeId,
                        expectedWorkspaceEpoch: capturedWorkspaceEpoch,
                        expectedUiEpoch: capturedUiEpoch,
                        skipIfTabsAlreadyOpen: true,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected during workspace switch or window teardown.
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        DiagnosticCategories.Workspace,
                        "recovery.auto_restore_failed",
                        ex,
                        WindowId.Value,
                        capturedWorkspaceEpoch,
                        anonymousTargetId: DiagnosticSanitizer.AnonymizePath(workspaceRoot));
                }
                finally
                {
                    Interlocked.Decrement(ref pendingAutoRestoreCount);
                    if (uiDispatcher.IsAlive && WindowScope.IsActive && !IsTeardownStarted)
                    {
                        PostForEpoch(
                            capturedUiEpoch,
                            () =>
                            {
                                if (IsCurrentWorkspaceAndUi(capturedWorkspaceScopeId, capturedWorkspaceEpoch, capturedUiEpoch) &&
                                    tabs.Peek().Length == 0)
                                {
                                    TryOpenStartupReadmeIfConfiguredOnUi(workspaceRoot);
                                }
                            },
                            DiagnosticCategories.Workspace,
                            "recovery.auto_restore_post_readme");
                    }
                    completion.TrySetResult();
                }
            },
            epoch: capturedWorkspaceEpoch);

        return true;
    }

    private string GetOrCacheRecoveryDocumentIdLocked(EditorSession session)
    {
        if (recoveryDocIdBySessionId.TryGetValue(session.SessionId, out var cached))
            return cached;

        var computed = BuildRecoveryDocumentId(session.CanonicalUri);
        if (recoveryDocIdBySessionId.Count >= MaxRecoveryDocumentIdCacheEntries)
            recoveryDocIdBySessionId.Clear();
        recoveryDocIdBySessionId[session.SessionId] = computed;
        return computed;
    }

    internal void NotifyRecoveryDocumentSaved(EditorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.IsDisposed)
            return;
        NotifyRecoveryDocumentSavedCore(session, session.Document.Version);
    }

    private void NotifyRecoveryDocumentSavedCore(EditorSession session, long savedDocumentVersion)
    {
        if (Volatile.Read(ref recoveryDetached) != 0)
            return;
        if (session.IsDisposed)
            return;

        EnsureLayoutTreeAndRecoveryInitialized();
        DraftBackupScheduler? scheduler;
        string docId;
        long monotonicRevision;
        lock (recoverySync)
        {
            scheduler = recoveryScheduler;
            if (scheduler is null)
                return;
            docId = GetOrCacheRecoveryDocumentIdLocked(session);
            CancelPendingDeferredDraftLocked(docId);
            monotonicRevision = ComputeMonotonicRecoveryRevisionLocked(docId, savedDocumentVersion);
        }

        scheduler.NotifySaved(docId, monotonicRevision);
    }

    internal Task WaitForRecoverySchedulerIdleAsync(CancellationToken ct = default)
    {
        DraftBackupScheduler? scheduler;
        lock (recoverySync)
            scheduler = recoveryScheduler;
        return scheduler is not null ? scheduler.WaitForIdleAsync(ct) : Task.CompletedTask;
    }

    internal void NotifyRecoveryDocumentDiscarded(EditorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Volatile.Read(ref recoveryDetached) != 0)
            return;

        EnsureLayoutTreeAndRecoveryInitialized();
        DraftBackupScheduler? scheduler;
        string docId;
        lock (recoverySync)
        {
            scheduler = recoveryScheduler;
            if (scheduler is null)
                return;
            docId = GetOrCacheRecoveryDocumentIdLocked(session);
            CancelPendingDeferredDraftLocked(docId);
            recoveryDocIdBySessionId.Remove(session.SessionId);
        }

        scheduler.NotifyDiscarded(docId);
    }

    /// <summary>
    /// Flushes the current nested layout tree, chrome snapshot, and all open dirty drafts atomically
    /// into the profile-isolated recovery store without modifying the workspace directory.
    /// </summary>
    public async Task FlushWorkspaceStateSnapshotAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref recoveryDetached) != 0)
            return;

        EnsureLayoutTreeAndRecoveryInitialized();

        // Capture authoritative UI state first (runs synchronously when already on UI thread).
        var captured = await RunOnUiOrDirectAsync(() =>
        {
            CaptureAllTabViewStatesOnUi();
            SyncLayoutTreeWithLegacyGroupsOnUi();
            var layoutJson = ExportLayoutSnapshotJson();
            var chrome = CaptureWorkspaceChromeSnapshotOnUi();
            var dirtyDrafts = CaptureAllDirtyDraftInputsOnUi();
            var currentRoot = ResolveCurrentRecoveryWorkspaceRoot();
            return (layoutJson, chrome, dirtyDrafts, currentRoot);
        }, ct).ConfigureAwait(false);

        WorkspaceRecoveryStore store;
        DraftBackupScheduler? scheduler;
        Task? inFlightLayout;
        string workspaceId;
        string workspaceRoot;
        lock (recoverySync)
        {
            layoutRecoverySavePending = false;
            layoutRecoverySaveRequestedWhileInFlight = false;
            layoutRecoverySaveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            inFlightLayout = inFlightLayoutRecoverySaveTask;

            foreach (var slot in pendingDeferredDrafts.Values)
            {
                slot.IsPending = false;
                slot.Session = null;
                slot.FirstDirtyAtUtc = null;
                slot.Timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            if (!string.IsNullOrWhiteSpace(captured.currentRoot))
            {
                var normalized = NormalizeWorkspaceRootPath(captured.currentRoot);
                if (!string.Equals(recoveryWorkspaceRoot, normalized, StringComparison.Ordinal))
                {
                    recoveryWorkspaceRoot = normalized;
                    recoveryWorkspaceId = ComputeRecoveryWorkspaceId(normalized);
                }
            }
            store = recoveryStore!;
            scheduler = recoveryScheduler;
            workspaceId = recoveryWorkspaceId;
            workspaceRoot = recoveryWorkspaceRoot;
        }

        // Wait for any in-flight debounced write to finish before publishing the authoritative generation.
        if (inFlightLayout is not null)
        {
            try { await inFlightLayout.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        await WaitForPendingWorkspaceSaveAsync(workspaceId, ct).ConfigureAwait(false);
        if (scheduler is not null)
            await scheduler.WaitForIdleAsync(ct).ConfigureAwait(false);

        var commit = await store.SaveSnapshotAsync(
            new WorkspaceRecoverySnapshotInput(
                WorkspaceId: workspaceId,
                WorkspaceRoot: workspaceRoot,
                LayoutTreeJson: captured.layoutJson,
                Drafts: captured.dirtyDrafts,
                Chrome: captured.chrome),
            ct).ConfigureAwait(false);

        if (!commit.Succeeded)
            throw new IOException(commit.ErrorMessage ?? "Failed to persist workspace recovery snapshot.");
    }

    /// <summary>
    /// Restores workspace chrome, nested editor layout tree, and Hot Exit dirty drafts for the active
    /// profile + workspace without auto-starting terminals, tasks, or extensions.
    /// </summary>
    public Task<WorkspaceRecoveryReport?> RestoreWorkspaceStateAsync(CancellationToken ct = default) =>
        RestoreWorkspaceStateCoreAsync(
            expectedRecoveryWorkspaceId: null,
            expectedWorkspaceScopeId: null,
            expectedWorkspaceEpoch: null,
            expectedUiEpoch: null,
            skipIfTabsAlreadyOpen: false,
            ct);

    private async Task<WorkspaceRecoveryReport?> RestoreWorkspaceStateCoreAsync(
        string? expectedRecoveryWorkspaceId,
        WorkspaceId? expectedWorkspaceScopeId,
        long? expectedWorkspaceEpoch,
        long? expectedUiEpoch,
        bool skipIfTabsAlreadyOpen,
        CancellationToken ct)
    {
        if (Volatile.Read(ref recoveryDetached) != 0 || IsTeardownStarted)
            return null;

        EnsureLayoutTreeAndRecoveryInitialized();

        bool IsRestoreStillValid()
        {
            if (Volatile.Read(ref recoveryDetached) != 0 || IsTeardownStarted || ct.IsCancellationRequested)
                return false;

            if (expectedWorkspaceEpoch.HasValue && expectedUiEpoch.HasValue &&
                !IsCurrentWorkspaceAndUi(expectedWorkspaceScopeId, expectedWorkspaceEpoch.Value, expectedUiEpoch.Value))
            {
                return false;
            }

            if (expectedRecoveryWorkspaceId is not null)
            {
                lock (recoverySync)
                {
                    if (!string.Equals(recoveryWorkspaceId, expectedRecoveryWorkspaceId, StringComparison.Ordinal))
                        return false;
                }
            }

            return true;
        }

        if (!IsRestoreStillValid())
            return null;

        WorkspaceRecoveryStore store;
        string workspaceId;
        lock (recoverySync)
        {
            var resolvedRoot = ResolveCurrentRecoveryWorkspaceRoot();
            if (!string.IsNullOrWhiteSpace(resolvedRoot))
            {
                var normalized = NormalizeWorkspaceRootPath(resolvedRoot);
                if (!string.Equals(recoveryWorkspaceRoot, normalized, StringComparison.Ordinal))
                {
                    recoveryWorkspaceRoot = normalized;
                    recoveryWorkspaceId = ComputeRecoveryWorkspaceId(normalized);
                }
            }

            store = recoveryStore!;
            workspaceId = recoveryWorkspaceId;
        }

        if (expectedRecoveryWorkspaceId is not null &&
            !string.Equals(workspaceId, expectedRecoveryWorkspaceId, StringComparison.Ordinal))
        {
            return null;
        }

        await WaitForPendingWorkspaceSaveAsync(workspaceId, ct).ConfigureAwait(false);
        if (!IsRestoreStillValid())
            return null;

        var report = await store.RecoverAsync(
            workspaceId,
            ReadDiskSnapshotForRecoveryAsync,
            ct).ConfigureAwait(false);

        if (!IsRestoreStillValid())
            return null;

        lock (recoverySync)
        {
            lastRecoveryReport = report;
            recoveredConflictDrafts.Clear();
            recoveredUntitledDrafts.Clear();
            if (report.Manifest is not null)
            {
                foreach (var draft in report.Manifest.Drafts)
                {
                    if (string.IsNullOrWhiteSpace(draft.DocumentId))
                        continue;
                    if (!recoveryRevisionFloors.TryGetValue(draft.DocumentId, out var existingFloor) ||
                        draft.Revision > existingFloor)
                    {
                        recoveryRevisionFloors[draft.DocumentId] = draft.Revision;
                    }
                }
            }
        }

        if (!report.ManifestFound || report.Manifest is null)
            return report;

        if (skipIfTabsAlreadyOpen && tabs.Peek().Length > 0)
            return report;

        Interlocked.Increment(ref restoringWorkspaceState);
        try
        {
            // 1. Restore passive window chrome state (never auto-launch terminals, tasks, or extensions).
            if (report.Manifest.Chrome is { } chrome && IsRestoreStillValid())
            {
                await RunOnUiOrDirectAsync(() =>
                {
                    if (!IsRestoreStillValid())
                        return false;
                    ApplyRestoredChromeOnUi(chrome);
                    return true;
                }, ct).ConfigureAwait(false);
            }

            // 2. Restore nested layout tree for files that still exist on disk.
            if (!string.IsNullOrWhiteSpace(report.Manifest.LayoutTreeJson) && IsRestoreStillValid())
            {
                var appliedLayout = await TryApplyLayoutSnapshotAsync(
                    report.Manifest.LayoutTreeJson,
                    skipIfTabsAlreadyOpen,
                    canApplyOnUi: IsRestoreStillValid,
                    ct).ConfigureAwait(false);

                if (!appliedLayout && (skipIfTabsAlreadyOpen && tabs.Peek().Length > 0 || !IsRestoreStillValid()))
                    return report;
            }

            // 3. Apply three-state Hot Exit draft recovery without ever overwriting disk files.
            var registry = EnsureDocumentSessionsInitialized();
            foreach (var item in report.Drafts)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsRestoreStillValid())
                    return report;

                switch (item.Disposition)
                {
                    case DraftRecoveryDisposition.RestoreDirty:
                        await ApplyRestoreDirtyDraftAsync(registry, item, ct).ConfigureAwait(false);
                        break;

                    case DraftRecoveryDisposition.ConflictWithModifiedDisk:
                        await ApplyConflictDraftAsync(registry, item, ct).ConfigureAwait(false);
                        break;

                    case DraftRecoveryDisposition.MissingDiskRestoreAsUntitled:
                        await ApplyMissingDiskUntitledDraftAsync(item, ct).ConfigureAwait(false);
                        break;

                    case DraftRecoveryDisposition.CorruptedSkipped:
                        // Already explicitly reported in report.Drafts and report.Warnings.
                        break;
                }
            }

            if (IsRestoreStillValid())
            {
                await RunOnUiOrDirectAsync(() =>
                {
                    if (!IsRestoreStillValid())
                        return false;
                    if (tabs.Peek().Length > 0 && welcomeTabActive.Peek())
                        DeactivateWelcomeTabOnUi();
                    SyncLayoutTreeWithLegacyGroupsOnUi();
                    extensions.NotifyWorkbenchLayoutChanged();
                    return true;
                }, ct).ConfigureAwait(false);
            }

            return report;
        }
        finally
        {
            Interlocked.Decrement(ref restoringWorkspaceState);
        }
    }

    internal static string BuildRecoveryDocumentId(Uri canonicalUri)
    {
        ArgumentNullException.ThrowIfNull(canonicalUri);
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
        if (RecoveryDocumentIdCache.TryGetValue(key, out var cached))
            return cached;

        var computed = $"doc-{RecoveryHashing.ComputeUtf8Sha256Hex(key)[..16]}";
        if (RecoveryDocumentIdCache.Count >= MaxRecoveryDocumentIdCacheEntries)
            RecoveryDocumentIdCache.Clear();
        RecoveryDocumentIdCache[key] = computed;
        return computed;
    }

    internal bool IsUntitledRecoverySession(EditorSession session)
    {
        lock (recoverySync)
            return untitledRecoverySessionSet.Contains(session);
    }

    internal void DisposeUntitledRecoverySessionOnUi(EditorSession session)
    {
        session.ContentChanged -= OnRecoverySessionContentChanged;
        lock (recoverySync)
        {
            untitledRecoverySessions.Remove(session);
            untitledRecoverySessionSet.Remove(session);
        }

        untitledRecoveryDocuments.TryClose(session.Document, discard: true);
        if (!session.IsDisposed)
            DisposeSession(session);
    }

    internal Task<T> RunOnUiOrDirectAsync<T>(Func<T> func, CancellationToken cancellationToken)
    {
        if (uiDispatcher.CheckAccess())
            return Task.FromResult(func());
        return InvokeOnUiAsync(func, cancellationToken);
    }

    private void EnsureLayoutTreeAndRecoveryInitialized()
    {
        if (Volatile.Read(ref recoveryInitialized) == 0)
            InitializeLayoutTreeAndRecovery();
    }

    private void OnRecoverySessionLifecycleChanged(EditorSession session)
    {
        if (Volatile.Read(ref restoringWorkspaceState) != 0 ||
            Volatile.Read(ref pendingAutoRestoreCount) != 0 ||
            Volatile.Read(ref recoveryDetached) != 0)
        {
            return;
        }

        ScheduleLayoutRecoverySave();
    }

    private void OnRecoverySessionContentChanged(EditorSession session, EditorDocumentContentChangedEvent _)
    {
        if (Volatile.Read(ref restoringWorkspaceState) != 0 || session.IsDisposed)
            return;

        if (session.Document.Dirty)
            NotifyRecoveryDocumentDirty(session);
        else
            NotifyRecoveryDocumentSaved(session);
    }

    private void OnRecoverySessionSaved(EditorSession session, WorkingCopySave save)
    {
        if (session.IsDisposed)
            return;

        if (!save.Dirty)
            NotifyRecoveryDocumentSavedCore(session, save.Version);
        else
            NotifyRecoveryDocumentDirty(session);
    }

    private async Task ApplyRestoreDirtyDraftAsync(
        DocumentSessionRegistry registry,
        RecoveredDraftItem item,
        CancellationToken ct)
    {
        if (item.DraftText is null || string.IsNullOrWhiteSpace(item.Record.ResourcePath))
            return;

        var fullPath = Path.GetFullPath(item.Record.ResourcePath);
        if (!File.Exists(fullPath) && options.Files is null)
            return;

        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));
        var existing = await RunOnUiOrDirectAsync(() => FindOpenSessionByUriCore(uri), ct).ConfigureAwait(false);
        DocumentSessionLease? acquiredLease = null;
        EditorSession session;

        if (existing is not null)
        {
            session = existing;
        }
        else
        {
            acquiredLease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View, ct).ConfigureAwait(false);
            session = acquiredLease.Session;
        }

        try
        {
            await RunOnUiOrDirectAsync(() =>
            {
                var targetGroup = current.Peek()?.Group ?? groups.Peek()[0];
                bool preserveConflictComparison = comparison.Peek() is { Conflict: true };
                if (acquiredLease is not null)
                {
                    AttachLeaseToGroup(acquiredLease, targetGroup, preserveFocus: preserveConflictComparison);
                    acquiredLease = null;
                }
                else if (!tabs.Peek().Any(t => ReferenceEquals(t.Session, session)))
                {
                    ShowSessionInGroupCore(session, targetGroup, preserveFocus: preserveConflictComparison);
                }

                ApplyRecoveredTextToSessionOnUi(session, item.DraftText);
                return true;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (acquiredLease is not null && !acquiredLease.IsReleased)
                acquiredLease.Release(discard: false);
        }
    }

    private async Task ApplyConflictDraftAsync(
        DocumentSessionRegistry registry,
        RecoveredDraftItem item,
        CancellationToken ct)
    {
        if (item.DraftText is null || string.IsNullOrWhiteSpace(item.Record.ResourcePath))
            return;

        var fullPath = Path.GetFullPath(item.Record.ResourcePath);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));
        var existing = await RunOnUiOrDirectAsync(() => FindOpenSessionByUriCore(uri), ct).ConfigureAwait(false);
        DocumentSessionLease? acquiredLease = null;
        EditorSession session;

        if (existing is not null)
        {
            session = existing;
        }
        else
        {
            acquiredLease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View, ct).ConfigureAwait(false);
            session = acquiredLease.Session;
        }

        try
        {
            await RunOnUiOrDirectAsync(() =>
            {
                var targetGroup = current.Peek()?.Group ?? groups.Peek()[0];
                EditorTab tab;
                if (acquiredLease is not null)
                {
                    tab = AttachLeaseToGroup(acquiredLease, targetGroup, preserveFocus: false);
                    acquiredLease = null;
                }
                else
                {
                    tab = tabs.Peek().FirstOrDefault(t => ReferenceEquals(t.Session, session))
                        ?? ShowSessionInGroupCore(session, targetGroup, preserveFocus: false);
                }

                // Preserve local dirty draft in memory without overwriting disk.
                ApplyRecoveredTextToSessionOnUi(session, item.DraftText);

                // Open built-in conflict comparison view ("磁盘 ↔ 当前") with latest disk content as Original.
                tab.Group.Selected.Value = tab;
                current.Value = tab;
                comparison.Value = new Comparison(
                    Tab: tab,
                    Original: item.CurrentDiskText ?? session.Document.Saved.Text,
                    Conflict: true);
                return true;
            }, ct).ConfigureAwait(false);

            lock (recoverySync)
                recoveredConflictDrafts.Add(item);
        }
        finally
        {
            if (acquiredLease is not null && !acquiredLease.IsReleased)
                acquiredLease.Release(discard: false);
        }
    }

    private async Task ApplyMissingDiskUntitledDraftAsync(
        RecoveredDraftItem item,
        CancellationToken ct)
    {
        if (item.DraftText is null)
            return;

        var suggestedPath = !string.IsNullOrWhiteSpace(item.SuggestedPath)
            ? Path.GetFullPath(item.SuggestedPath)
            : Path.GetFullPath(Path.Combine(ResolveCurrentRecoveryWorkspaceRoot(), $"{item.Record.DocumentId}.txt"));

        // Open an in-memory untitled WorkingCopy that never touches or recreates the deleted path on disk.
        var workingCopy = await untitledRecoveryDocuments.OpenAsync(suggestedPath).ConfigureAwait(false);

        await RunOnUiOrDirectAsync(() =>
        {
            var session = CreateSession(workingCopy);
            session.ContentChanged += OnRecoverySessionContentChanged;
            lock (recoverySync)
            {
                untitledRecoverySessions.Add(session);
                untitledRecoverySessionSet.Add(session);
                recoveredUntitledDrafts.Add(item);
            }

            var targetGroup = current.Peek()?.Group ?? groups.Peek()[0];
            bool preserveConflictComparison = comparison.Peek() is { Conflict: true };
            ShowSessionInGroupCore(session, targetGroup, preserveFocus: preserveConflictComparison);
            ApplyRecoveredTextToSessionOnUi(session, item.DraftText);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private static void ApplyRecoveredTextToSessionOnUi(EditorSession session, string draftText)
    {
        if (session.IsDisposed)
            return;

        var normalized = draftText.Replace("\r\n", "\n").Replace('\r', '\n');
        var buffer = session.Buffer;
        if (!string.Equals(buffer.GetText(), normalized, StringComparison.Ordinal))
        {
            int lastLine = Math.Max(1, buffer.LineCount);
            int lastColumn = buffer.GetLineMaxColumn(lastLine);
            buffer.ApplyEdits(new EditorDocumentEditBatch(
                buffer.Version,
                [new EditorDocumentEdit(1, 1, lastLine, lastColumn, normalized)])
            {
                UndoStopBefore = true,
                UndoStopAfter = true,
                Source = "recovery",
            });
        }

        if (!string.Equals(session.Document.Text, normalized, StringComparison.Ordinal))
            session.Document.Edit(normalized);

        session.Dirty.Value = session.Document.Dirty;
    }

    private void ApplyRestoredChromeOnUi(WorkspaceChromeSnapshot chrome)
    {
        if (!hasExplicitInitialView)
        {
            if (!chrome.SidebarVisible)
            {
                sidebar.Value = null;
            }
            else if (ParseInitialView(chrome.ActiveSidebarView) is { } parsedView)
            {
                sidebar.Value = parsedView;
            }
        }

        if (double.IsFinite(chrome.BottomPanelHeight) && chrome.BottomPanelHeight > 0)
        {
            bottomPanelHeight.Value = Math.Clamp(
                chrome.BottomPanelHeight,
                MinBottomPanelHeight,
                MaxBottomPanelHeight);
        }

        if (!string.IsNullOrWhiteSpace(chrome.ActiveBottomPanelTab))
            activeBottomPanelTab.Value = NormalizeBottomPanelTabId(chrome.ActiveBottomPanelTab);

        // Restoring panel visibility state alone never auto-launches terminals, tasks, or extensions.
        // Keep the bottom panel collapsed if it would otherwise reopen onto an empty Terminal tab
        // with zero sessions (preserving activeBottomPanelTab="terminal" and height so toggling the
        // panel immediately creates a fresh terminal).
        bool wouldOpenEmptyTerminal = chrome.BottomPanelVisible &&
            string.Equals(activeBottomPanelTab.Peek(), TerminalBottomPanelTabId, StringComparison.Ordinal) &&
            GetTerminalSessionCount() == 0;
        bottomPanelOpen.Value = chrome.BottomPanelVisible && !wouldOpenEmptyTerminal;
        ApplyRestoredScmTreeViewOnUi(chrome.ScmTreeView);
        ApplyRestoredExplorerSectionHeightsOnUi(chrome.ExplorerSectionHeights);
    }

    private WorkspaceChromeSnapshot CaptureWorkspaceChromeSnapshotOnUi()
    {
        var currentSidebar = sidebar.Peek();
        return new WorkspaceChromeSnapshot(
            ActiveSidebarView: FormatSidebarViewName(currentSidebar),
            SidebarVisible: currentSidebar.HasValue,
            BottomPanelVisible: bottomPanelOpen.Peek(),
            ActiveBottomPanelTab: activeBottomPanelTab.Peek(),
            BottomPanelHeight: bottomPanelHeight.Peek(),
            ScmTreeView: gitScmTreeView.Peek(),
            ExplorerSectionHeights: CaptureExplorerSectionHeightsOnUi());
    }

    private IReadOnlyList<DraftBackupInput> CaptureAllDirtyDraftInputsOnUi()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<DraftBackupInput>();

        foreach (var session in GetAllOpenSessionsCore())
        {
            if (session.IsDisposed || !session.Document.Dirty)
                continue;
            var docId = BuildRecoveryDocumentId(session.CanonicalUri);
            if (seen.Add(docId))
                list.Add(BuildDraftBackupInput(session));
        }

        EditorSession[] untitledSnapshot;
        lock (recoverySync)
            untitledSnapshot = [.. untitledRecoverySessions];

        foreach (var session in untitledSnapshot)
        {
            if (session.IsDisposed || !session.Document.Dirty)
                continue;
            var docId = BuildRecoveryDocumentId(session.CanonicalUri);
            if (seen.Add(docId))
                list.Add(BuildDraftBackupInput(session));
        }

        return list;
    }

    private DraftBackupInput BuildDraftBackupInput(EditorSession session)
    {
        Interlocked.Increment(ref draftBackupMaterializeCount);
        var doc = session.Document;
        var snap = doc.CaptureSnapshot();
        var saved = doc.Saved;
        bool isUntitled = IsUntitledRecoverySession(session);
        string docId;
        long monotonicRevision;
        lock (recoverySync)
        {
            docId = GetOrCacheRecoveryDocumentIdLocked(session);
            monotonicRevision = ComputeMonotonicRecoveryRevisionLocked(docId, snap.Version);
        }

        return new DraftBackupInput(
            DocumentId: docId,
            ResourcePath: doc.Path,
            Revision: monotonicRevision,
            Text: snap.Text,
            EncodingName: saved.EncodingLabel,
            HasBom: !saved.Encoding.Preamble.IsEmpty,
            Eol: saved.Eol == "\r\n" ? "CRLF" : "LF",
            BaseDiskSha256: isUntitled ? string.Empty : saved.Fingerprint,
            BaseDiskMissing: isUntitled);
    }

    private long ComputeMonotonicRecoveryRevisionLocked(string documentId, long documentVersion)
    {
        long floor = recoveryRevisionFloors.TryGetValue(documentId, out var existing) ? existing : 0;
        return floor + Math.Max(1, documentVersion);
    }

    private async ValueTask<DiskFileSnapshot> ReadDiskSnapshotForRecoveryAsync(
        DraftBackupRecord record,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.ResourcePath))
            return DiskFileSnapshot.Missing();

        var fullPath = Path.GetFullPath(record.ResourcePath);
        var textFiles = options.Files ?? new LocalTextFiles(Localizer);
        if (options.Files is null && !File.Exists(fullPath))
            return DiskFileSnapshot.Missing();

        try
        {
            var diskFile = await textFiles.ReadAsync(fullPath, ct).ConfigureAwait(false);
            return DiskFileSnapshot.Present(diskFile.Text, diskFile.Fingerprint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return DiskFileSnapshot.Missing();
        }
    }

    private string ResolveCurrentRecoveryWorkspaceRoot()
    {
        if (IsWorkspaceExplicitlyClosed)
            return string.Empty;

        var candidate = WorkspaceFolderPath
            ?? WorkspaceScope?.WorkspaceRootPath
            ?? composition.InitialWorkspaceRoot
            ?? WorkbenchCompositionRoot.ResolveWorkspaceRoot(initialPath);
        if (string.IsNullOrWhiteSpace(candidate))
            return options.StartEmptyWindow ? string.Empty : NormalizeWorkspaceRootPath(Directory.GetCurrentDirectory());
        return NormalizeWorkspaceRootPath(candidate);
    }

    private static string NormalizeWorkspaceRootPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private static string ComputeRecoveryWorkspaceId(string normalizedWorkspaceRoot) =>
        WorkspaceId.FromCanonicalKey(string.IsNullOrWhiteSpace(normalizedWorkspaceRoot) ? "empty-workspace" : normalizedWorkspaceRoot).Value;

    private static string? FormatSidebarViewName(View? view) => view switch
    {
        View.Files => "files",
        View.Search => "search",
        View.Changes => "changes",
        View.Debug => "debug",
        View.Testing => "testing",
        View.Extensions => "extensions",
        View.Settings => "settings",
        _ => null,
    };

    private sealed class UntitledRecoveryTextFiles(Workbench owner) : ITextFiles
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile(Text: string.Empty, Encoding: Utf8NoBom, Eol: "\n", Fingerprint: string.Empty));

        public Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default) =>
            Task.FromException<TextFile>(new FileNotFoundException(
                owner.L("recovery.originalFileMissing", Path.GetFileName(path)),
                path));
    }
}
