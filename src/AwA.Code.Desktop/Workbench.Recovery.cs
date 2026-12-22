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

    private WorkspaceRecoveryStore? recoveryStore;
    private DraftBackupScheduler? recoveryScheduler;
    private TimeProvider recoveryTimeProvider = TimeProvider.System;
    private string recoveryWorkspaceRoot = string.Empty;
    private string recoveryWorkspaceId = string.Empty;
    private WorkspaceRecoveryReport? lastRecoveryReport;
    private long draftBackupMaterializeCount;
    private int recoveryInitialized;
    private int recoveryDetached;
    private int restoringWorkspaceState;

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
        lock (recoverySync)
        {
            recoveryTimeProvider = timeProvider;
            timersToDispose = ClearPendingDeferredDraftsLocked();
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
            registry.SessionContentChanged -= OnRecoverySessionContentChanged;
            registry.SessionSaved -= OnRecoverySessionSaved;
        }

        DraftBackupScheduler? schedulerToDispose;
        EditorSession[] untitledToDispose;
        List<ITimer>? timersToDispose;
        lock (recoverySync)
        {
            timersToDispose = ClearPendingDeferredDraftsLocked();
            recoveryDocIdBySessionId.Clear();
            schedulerToDispose = recoveryScheduler;
            recoveryScheduler = null;
            untitledToDispose = [.. untitledRecoverySessions];
            untitledRecoverySessions.Clear();
            untitledRecoverySessionSet.Clear();
        }

        DisposeDeferredTimers(timersToDispose);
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
            try { timers[i].Dispose(); }
            catch { }
        }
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
            SyncLayoutTreeWithLegacyGroupsOnUi();
            var layoutJson = ExportLayoutSnapshotJson();
            var chrome = CaptureWorkspaceChromeSnapshotOnUi();
            var dirtyDrafts = CaptureAllDirtyDraftInputsOnUi();
            var currentRoot = ResolveCurrentRecoveryWorkspaceRoot();
            return (layoutJson, chrome, dirtyDrafts, currentRoot);
        }, ct).ConfigureAwait(false);

        WorkspaceRecoveryStore store;
        DraftBackupScheduler? scheduler;
        string workspaceId;
        string workspaceRoot;
        lock (recoverySync)
        {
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
    public async Task<WorkspaceRecoveryReport?> RestoreWorkspaceStateAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref recoveryDetached) != 0)
            return null;

        EnsureLayoutTreeAndRecoveryInitialized();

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

        var report = await store.RecoverAsync(
            workspaceId,
            ReadDiskSnapshotForRecoveryAsync,
            ct).ConfigureAwait(false);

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

        Interlocked.Exchange(ref restoringWorkspaceState, 1);
        try
        {
            // 1. Restore passive window chrome state (never auto-launch terminals, tasks, or extensions).
            if (report.Manifest.Chrome is { } chrome)
            {
                await RunOnUiOrDirectAsync(() =>
                {
                    ApplyRestoredChromeOnUi(chrome);
                    return true;
                }, ct).ConfigureAwait(false);
            }

            // 2. Restore nested layout tree for files that still exist on disk.
            if (!string.IsNullOrWhiteSpace(report.Manifest.LayoutTreeJson))
            {
                await TryApplyLayoutSnapshotAsync(report.Manifest.LayoutTreeJson, ct).ConfigureAwait(false);
            }

            // 3. Apply three-state Hot Exit draft recovery without ever overwriting disk files.
            var registry = EnsureDocumentSessionsInitialized();
            foreach (var item in report.Drafts)
            {
                ct.ThrowIfCancellationRequested();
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

            await RunOnUiOrDirectAsync(() =>
            {
                SyncLayoutTreeWithLegacyGroupsOnUi();
                extensions.NotifyWorkbenchLayoutChanged();
                return true;
            }, ct).ConfigureAwait(false);

            return report;
        }
        finally
        {
            Interlocked.Exchange(ref restoringWorkspaceState, 0);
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
        if (!chrome.SidebarVisible)
        {
            sidebar.Value = null;
        }
        else if (ParseInitialView(chrome.ActiveSidebarView) is { } parsedView)
        {
            sidebar.Value = parsedView;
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
        bottomPanelOpen.Value = chrome.BottomPanelVisible;
    }

    private WorkspaceChromeSnapshot CaptureWorkspaceChromeSnapshotOnUi()
    {
        var currentSidebar = sidebar.Peek();
        return new WorkspaceChromeSnapshot(
            ActiveSidebarView: FormatSidebarViewName(currentSidebar),
            SidebarVisible: currentSidebar.HasValue,
            BottomPanelVisible: bottomPanelOpen.Peek(),
            ActiveBottomPanelTab: activeBottomPanelTab.Peek(),
            BottomPanelHeight: bottomPanelHeight.Peek());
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
            ?? WorkbenchCompositionRoot.ResolveWorkspaceRoot(initialPath)
            ?? Directory.GetCurrentDirectory();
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
