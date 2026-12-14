using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;

namespace AwA.Code.Desktop;

/// <summary>
/// Idempotent handle representing a counted lease on an <see cref="EditorSession"/> managed by
/// <see cref="DocumentSessionRegistry"/>.
/// </summary>
internal sealed class DocumentSessionLease : IDisposable
{
    private readonly DocumentSessionRegistry registry;
    private int released;

    internal DocumentSessionLease(
        DocumentSessionRegistry registry,
        EditorSession session,
        DocumentLease innerLease)
    {
        this.registry = registry;
        Session = session;
        InnerLease = innerLease;
    }

    public long LeaseId => InnerLease.LeaseId;
    public EditorSession Session { get; }
    public DocumentLeaseKind Kind => InnerLease.Kind;
    public bool IsReleased => Volatile.Read(ref released) != 0 || InnerLease.IsReleased;
    internal DocumentSessionRegistry Owner => registry;
    internal DocumentLease InnerLease { get; }

    internal bool MarkReleased() => Interlocked.Exchange(ref released, 1) == 0;

    public DocumentReleaseStatus Release(bool discard = false) => registry.ReleaseLease(this, discard);

    public void Dispose() => Release(discard: false);
}

internal sealed record DocumentSessionSaveOutcome(
    bool Saved,
    bool Dirty,
    DocumentReleaseStatus? PostSaveReleaseStatus,
    Exception? Error = null);

/// <summary>
/// UI-thread owner of all <see cref="EditorSession"/> instances in a window.
/// Guarantees a single shared <see cref="WorkingCopy"/> and <see cref="EditorDocument"/> per
/// canonical URI across foreground tabs, split views, background extension leases, and in-flight saves.
/// </summary>
internal sealed class DocumentSessionRegistry
{
    private readonly Documents documents;
    private readonly Func<Func<object?>, CancellationToken, Task<object?>>? uiInvoker;
    private readonly Dictionary<string, EditorSession> sessionsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<EditorSession, HashSet<DocumentSessionLease>> leasesBySession = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, DocumentSessionLease> backgroundLeasesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<EditorSession>> inflightByKey = new(StringComparer.Ordinal);
    private readonly Lock stateLock = new();
    private readonly Lock inflightLock = new();
    private bool shuttingDown;

    public DocumentSessionRegistry(
        Documents documents,
        Func<Func<EditorSession>, CancellationToken, Task<EditorSession>>? uiInvoker = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        this.documents = documents;
        if (uiInvoker is not null)
        {
            this.uiInvoker = async (fn, ct) =>
            {
                object? boxed = null;
                await uiInvoker(() =>
                {
                    boxed = fn();
                    return null!;
                }, ct).ConfigureAwait(false);
                return boxed;
            };
        }
    }

    public bool IsShuttingDown => Volatile.Read(ref shuttingDown);

    public event Action<EditorSession>? SessionCreated;
    public event Action<EditorSession>? SessionDisposed;
    public event Action<EditorSession, EditorDocumentContentChangedEvent>? SessionContentChanged;
    public event Action<EditorSession, WorkingCopySave>? SessionSaved;

    public IReadOnlyList<EditorSession> GetOpenSessions()
    {
        lock (stateLock)
        {
            var list = new List<EditorSession>(sessionsByKey.Count);
            foreach (var session in sessionsByKey.Values)
            {
                if (!session.IsDisposed)
                    list.Add(session);
            }
            return list;
        }
    }

    public EditorSession? FindByUri(Uri canonicalUri)
    {
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
        lock (stateLock)
            return sessionsByKey.TryGetValue(key, out var session) && !session.IsDisposed ? session : null;
    }

    public EditorSession? FindByPath(string path) =>
        FindByUri(WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path))));

    public int GetLeaseCount(EditorSession session)
    {
        lock (stateLock)
            return leasesBySession.TryGetValue(session, out var set) ? set.Count : 0;
    }

    public int GetLeaseCount(EditorSession session, DocumentLeaseKind kind)
    {
        lock (stateLock)
        {
            if (!leasesBySession.TryGetValue(session, out var set)) return 0;
            int count = 0;
            foreach (var lease in set)
                if (lease.Kind == kind) count++;
            return count;
        }
    }

    public bool HasAnyPendingSaves()
    {
        lock (stateLock)
        {
            foreach (var session in sessionsByKey.Values)
            {
                if (!session.IsDisposed && (session.Document.HasPendingSaves || GetLeaseCountLocked(session, DocumentLeaseKind.Save) > 0))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Checks whether closing the given view lease would close the last view while a save is still in flight.
    /// </summary>
    public bool IsLastViewBlockedBySave(DocumentSessionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this) || lease.IsReleased || lease.Kind != DocumentLeaseKind.View) return false;
        var session = lease.Session;
        if (session.IsDisposed) return false;
        lock (stateLock)
        {
            return GetLeaseCountLocked(session, DocumentLeaseKind.View) <= 1 &&
                   (session.Document.HasPendingSaves || GetLeaseCountLocked(session, DocumentLeaseKind.Save) > 0);
        }
    }

    /// <summary>
    /// Synchronously acquires a counted lease on an already-open session (UI thread).
    /// Used when creating a split view, moving a tab across groups, or starting a save.
    /// </summary>
    public DocumentSessionLease? TryAcquireLease(EditorSession session, DocumentLeaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (stateLock)
        {
            if (IsShuttingDown || session.IsDisposed) return null;
            var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
            if (!sessionsByKey.TryGetValue(key, out var registered) || !ReferenceEquals(registered, session))
                return null;

            var inner = documents.TryAcquireLease(session.Document, kind);
            if (inner is null) return null;

            return TrackLeaseLocked(session, inner);
        }
    }

    /// <summary>
    /// Opens (or joins an existing/in-flight open for) <paramref name="canonicalUri"/> and returns a counted lease.
    /// Concurrent callers share the same <see cref="WorkingCopy"/> and <see cref="EditorSession"/>.
    /// </summary>
    public async Task<DocumentSessionLease> OpenLeaseAsync(
        Uri canonicalUri,
        DocumentLeaseKind kind,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(canonicalUri);
        if (IsShuttingDown) throw new ObjectDisposedException(nameof(DocumentSessionRegistry));

        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(canonicalUri);
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonical);

        // Fast path: already open on UI thread.
        var existingLease = await RunOnUiAsync(() =>
        {
            lock (stateLock)
            {
                if (IsShuttingDown) throw new ObjectDisposedException(nameof(DocumentSessionRegistry));
                if (sessionsByKey.TryGetValue(key, out var existing) && !existing.IsDisposed)
                {
                    var inner = documents.TryAcquireLease(existing.Document, kind);
                    if (inner is not null) return TrackLeaseLocked(existing, inner);
                }
                return null;
            }
        }, cancellation).ConfigureAwait(false);
        if (existingLease is not null)
            return existingLease;

        var fullPath = Path.GetFullPath(canonical.LocalPath);
        var innerLease = await documents.AcquireLeaseAsync(fullPath, kind, cancellation).ConfigureAwait(false);

        try
        {
            return await RunOnUiAsync(() =>
            {
                EditorSession? newlyCreated = null;
                DocumentSessionLease result;
                lock (stateLock)
                {
                    if (IsShuttingDown)
                    {
                        innerLease.Release(discard: false);
                        throw new ObjectDisposedException(nameof(DocumentSessionRegistry));
                    }

                    if (sessionsByKey.TryGetValue(key, out var raced) && !raced.IsDisposed)
                    {
                        if (!ReferenceEquals(raced.Document, innerLease.Document))
                        {
                            innerLease.Release(discard: false);
                            var extra = documents.TryAcquireLease(raced.Document, kind)
                                ?? throw new ObjectDisposedException(nameof(EditorSession));
                            result = TrackLeaseLocked(raced, extra);
                        }
                        else
                        {
                            result = TrackLeaseLocked(raced, innerLease);
                        }
                    }
                    else
                    {
                        newlyCreated = CreateAndRegisterSessionLocked(innerLease.Document);
                        result = TrackLeaseLocked(newlyCreated, innerLease);
                    }
                }

                if (newlyCreated is not null)
                    SessionCreated?.Invoke(newlyCreated);
                return result;
            }, cancellation).ConfigureAwait(false);
        }
        catch
        {
            if (!innerLease.IsReleased)
                innerLease.Release(discard: false);
            throw;
        }
    }

    /// <summary>
    /// Ensures the extension host holds a single deduplicated <see cref="DocumentLeaseKind.Background"/>
    /// lease for <paramref name="canonicalUri"/> without creating duplicate sessions.
    /// </summary>
    public async Task<EditorSession> EnsureBackgroundLeaseAsync(
        Uri canonicalUri,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(canonicalUri);
        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(canonicalUri);
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonical);

        // Coalesce concurrent background opens for the same URI.
        Task<EditorSession> inflight;
        bool owner;
        lock (inflightLock)
        {
            if (inflightByKey.TryGetValue(key, out var existingTask))
            {
                inflight = existingTask;
                owner = false;
            }
            else
            {
                inflight = OpenBackgroundCoreAsync(canonical, key);
                inflightByKey[key] = inflight;
                owner = true;
            }
        }

        try
        {
            return await inflight.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (owner)
            {
                lock (inflightLock)
                {
                    if (inflightByKey.TryGetValue(key, out var current) && ReferenceEquals(current, inflight))
                        inflightByKey.Remove(key);
                }
            }
        }
    }

    private async Task<EditorSession> OpenBackgroundCoreAsync(Uri canonical, string key)
    {
        var existing = await RunOnUiAsync(() =>
        {
            lock (stateLock)
            {
                if (IsShuttingDown) throw new ObjectDisposedException(nameof(DocumentSessionRegistry));
                if (backgroundLeasesByKey.TryGetValue(key, out var bgLease) && !bgLease.IsReleased && !bgLease.Session.IsDisposed)
                    return bgLease.Session;
                if (sessionsByKey.TryGetValue(key, out var open) && !open.IsDisposed)
                {
                    var inner = documents.TryAcquireLease(open.Document, DocumentLeaseKind.Background);
                    if (inner is not null)
                    {
                        backgroundLeasesByKey[key] = TrackLeaseLocked(open, inner);
                        return open;
                    }
                }
                return null;
            }
        }, CancellationToken.None).ConfigureAwait(false);

        if (existing is not null)
            return existing;

        var acquired = await OpenLeaseAsync(canonical, DocumentLeaseKind.Background, CancellationToken.None).ConfigureAwait(false);
        return await RunOnUiAsync(() =>
        {
            bool shouldReleaseAcquired = false;
            EditorSession result;
            lock (stateLock)
            {
                if (IsShuttingDown)
                {
                    shouldReleaseAcquired = true;
                    result = acquired.Session;
                }
                else if (backgroundLeasesByKey.TryGetValue(key, out var existingBg) && !existingBg.IsReleased && !existingBg.Session.IsDisposed)
                {
                    if (!ReferenceEquals(existingBg, acquired))
                        shouldReleaseAcquired = true;
                    result = existingBg.Session;
                }
                else
                {
                    backgroundLeasesByKey[key] = acquired;
                    result = acquired.Session;
                }
            }

            if (shouldReleaseAcquired)
            {
                ReleaseLease(acquired, discard: false);
                if (IsShuttingDown)
                    throw new ObjectDisposedException(nameof(DocumentSessionRegistry));
            }

            return result;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases all <see cref="DocumentLeaseKind.Background"/> leases (e.g. when the extension host disconnects).
    /// Sessions still held by views, in-flight saves, or dirty buffers remain open.
    /// </summary>
    public void ReleaseBackgroundLeases()
    {
        KeyValuePair<string, DocumentSessionLease>[] snapshot;
        lock (stateLock)
            snapshot = backgroundLeasesByKey.ToArray();

        foreach (var (key, lease) in snapshot)
        {
            var status = ReleaseLease(lease, discard: false);
            if (status is DocumentReleaseStatus.Released or DocumentReleaseStatus.StillLeased or DocumentReleaseStatus.AlreadyClosed)
            {
                lock (stateLock)
                {
                    if (backgroundLeasesByKey.TryGetValue(key, out var current) && ReferenceEquals(current, lease))
                        backgroundLeasesByKey.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Releases a single background lease for <paramref name="canonicalUri"/> if one is held.
    /// </summary>
    public DocumentReleaseStatus ReleaseBackgroundLease(Uri canonicalUri, bool discard = false)
    {
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
        DocumentSessionLease? lease;
        lock (stateLock)
        {
            if (!backgroundLeasesByKey.TryGetValue(key, out lease))
                return DocumentReleaseStatus.AlreadyClosed;
        }

        var status = ReleaseLease(lease, discard);
        if (status is DocumentReleaseStatus.Released or DocumentReleaseStatus.StillLeased or DocumentReleaseStatus.AlreadyClosed)
        {
            lock (stateLock)
            {
                if (backgroundLeasesByKey.TryGetValue(key, out var current) && ReferenceEquals(current, lease))
                    backgroundLeasesByKey.Remove(key);
            }
        }
        return status;
    }

    /// <summary>
    /// Executes a save while holding a <see cref="DocumentLeaseKind.Save"/> lease so the session
    /// cannot be prematurely disposed while disk I/O is in flight.
    /// </summary>
    public async Task<DocumentSessionSaveOutcome> SaveSessionAsync(
        EditorSession session,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var saveLease = await RunOnUiAsync(() => TryAcquireLease(session, DocumentLeaseKind.Save), cancellation)
            .ConfigureAwait(false);
        if (saveLease is null)
            return new DocumentSessionSaveOutcome(false, false, DocumentReleaseStatus.AlreadyClosed);

        Exception? failure = null;
        try
        {
            await session.Document.SaveAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        return await RunOnUiAsync(() =>
        {
            bool dirty = !session.IsDisposed && session.Document.Dirty;
            if (!session.IsDisposed)
                session.Dirty.Value = dirty;

            var releaseStatus = ReleaseLease(saveLease, discard: false);
            if (releaseStatus == DocumentReleaseStatus.Dirty && !session.IsDisposed)
            {
                // Keep the dirty session alive under a background lease rather than leaving a stale Save lease.
                var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
                bool retainedNewBg = false;
                lock (stateLock)
                {
                    if (!backgroundLeasesByKey.ContainsKey(key) &&
                        !session.IsDisposed &&
                        documents.TryAcquireLease(session.Document, DocumentLeaseKind.Background) is { } inner)
                    {
                        backgroundLeasesByKey[key] = TrackLeaseLocked(session, inner);
                        retainedNewBg = true;
                    }
                }
                if (retainedNewBg)
                    ReleaseLease(saveLease, discard: false);
            }
            return new DocumentSessionSaveOutcome(
                Saved: failure is null && !dirty,
                Dirty: dirty,
                PostSaveReleaseStatus: releaseStatus,
                Error: failure);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases <paramref name="lease"/> idempotently. Disposes the underlying <see cref="EditorSession"/>
    /// and <see cref="WorkingCopy"/> only when the last lease can be released cleanly (or discarded).
    /// </summary>
    public DocumentReleaseStatus ReleaseLease(DocumentSessionLease lease, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this))
            return DocumentReleaseStatus.AlreadyClosed;
        EditorSession? toDispose = null;
        DocumentReleaseStatus status;

        lock (stateLock)
        {
            if (lease.IsReleased)
                return DocumentReleaseStatus.AlreadyClosed;

            var session = lease.Session;
            status = lease.InnerLease.Release(discard);

            if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                return status;

            lease.MarkReleased();
            if (leasesBySession.TryGetValue(session, out var set))
            {
                set.Remove(lease);
                if (set.Count == 0)
                    leasesBySession.Remove(session);
            }

            if (status == DocumentReleaseStatus.Released)
            {
                var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
                if (sessionsByKey.TryGetValue(key, out var current) && ReferenceEquals(current, session))
                    sessionsByKey.Remove(key);
                if (backgroundLeasesByKey.TryGetValue(key, out var bg) && ReferenceEquals(bg.Session, session))
                    backgroundLeasesByKey.Remove(key);

                toDispose = session;
            }
        }

        if (toDispose is not null)
            DisposeSessionInternal(toDispose);

        return status;
    }

    public void BeginShutdown() => Volatile.Write(ref shuttingDown, true);

    /// <summary>
    /// Marks the registry closed (rejecting late async opens), releases all active leases with discard,
    /// and disposes every session cleanly on the UI thread.
    /// </summary>
    public void DisposeAll()
    {
        BeginShutdown();
        List<EditorSession> toDispose;
        lock (stateLock)
        {
            backgroundLeasesByKey.Clear();
            var seen = new HashSet<EditorSession>(ReferenceEqualityComparer.Instance);
            toDispose = [];

            foreach (var (session, set) in leasesBySession.ToArray())
            {
                foreach (var lease in set.ToArray())
                {
                    lease.InnerLease.Release(discard: true);
                    lease.MarkReleased();
                }
                if (seen.Add(session))
                    toDispose.Add(session);
            }

            leasesBySession.Clear();
            foreach (var session in sessionsByKey.Values)
            {
                if (seen.Add(session))
                    toDispose.Add(session);
            }
            sessionsByKey.Clear();
        }

        foreach (var session in toDispose)
            DisposeSessionInternal(session);
    }

    private int GetLeaseCountLocked(EditorSession session, DocumentLeaseKind kind)
    {
        if (!leasesBySession.TryGetValue(session, out var set)) return 0;
        int count = 0;
        foreach (var lease in set)
            if (lease.Kind == kind) count++;
        return count;
    }

    private EditorSession CreateAndRegisterSessionLocked(WorkingCopy doc)
    {
        var session = new EditorSession(doc);
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
        sessionsByKey[key] = session;
        session.ContentChanged += OnSessionContentChanged;
        session.Saved += OnSessionSaved;
        return session;
    }

    private DocumentSessionLease TrackLeaseLocked(EditorSession session, DocumentLease innerLease)
    {
        if (!leasesBySession.TryGetValue(session, out var set))
            leasesBySession[session] = set = new HashSet<DocumentSessionLease>(ReferenceEqualityComparer.Instance);
        var lease = new DocumentSessionLease(this, session, innerLease);
        set.Add(lease);
        return lease;
    }

    private void DisposeSessionInternal(EditorSession session)
    {
        if (session.IsDisposed) return;
        session.ContentChanged -= OnSessionContentChanged;
        session.Saved -= OnSessionSaved;
        session.Dispose();
        SessionDisposed?.Invoke(session);
    }

    private void OnSessionContentChanged(EditorSession session, EditorDocumentContentChangedEvent e) =>
        SessionContentChanged?.Invoke(session, e);

    private void OnSessionSaved(EditorSession session, WorkingCopySave e) =>
        SessionSaved?.Invoke(session, e);

    private async Task<T> RunOnUiAsync<T>(Func<T> func, CancellationToken cancellation)
    {
        if (uiInvoker is null)
            return func();

        var boxed = await uiInvoker(() => func(), cancellation).ConfigureAwait(false);
        return (T)boxed!;
    }
}
