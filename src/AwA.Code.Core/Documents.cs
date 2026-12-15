namespace AwA.Code.Core;

public sealed record WorkingCopySnapshot(string Text, int Version, bool Dirty);
public sealed record WorkingCopyChange(string PreviousText, string CurrentText, int Version, bool Dirty);
public sealed record WorkingCopySave(int Version, bool Dirty);

public enum DocumentLeaseKind
{
    View = 0,
    Background = 1,
    Save = 2,
}

public enum DocumentReleaseStatus
{
    Released = 0,
    StillLeased = 1,
    Dirty = 2,
    SaveInProgress = 3,
    AlreadyClosed = 4,
}

/// <summary>
/// Idempotent reference lease on an open <see cref="WorkingCopy"/> owned by <see cref="Documents"/>.
/// Disposing or releasing a lease more than once never decrements another owner's lease.
/// </summary>
public sealed class DocumentLease : IDisposable
{
    private readonly Documents owner;
    private int released;

    internal DocumentLease(Documents owner, WorkingCopy document, DocumentLeaseKind kind, long leaseId)
    {
        this.owner = owner;
        Document = document;
        Kind = kind;
        LeaseId = leaseId;
    }

    public long LeaseId { get; }
    public WorkingCopy Document { get; }
    public DocumentLeaseKind Kind { get; }
    public bool IsReleased => Volatile.Read(ref released) != 0;
    internal Documents Owner => owner;

    internal bool MarkReleased() => Interlocked.Exchange(ref released, 1) == 0;

    public DocumentReleaseStatus Release(bool discard = false) => owner.TryReleaseLease(this, discard);

    public void Dispose() => Release(discard: false);
}

/// <summary>Immutable, LF-normalized text, readable from a save thread after the view closes.</summary>
public interface IWorkingCopyText
{
    int Length { get; }
    string GetText();
    bool ContentEquals(string value);
    bool ContentEquals(IWorkingCopyText value);
}

public sealed class WorkingCopy
{
    private static long s_nextDocumentId;
    private readonly ITextFiles files;
    private readonly string? displayName;
    private readonly SemaphoreSlim saves = new(1, 1);
    private readonly Lock sync = new();
    private TextFile saved;
    private string? text;
    private IWorkingCopyText? deferred;
    private bool dirty;
    private int version = 1;
    private int pending;
    private bool released;
    private string? preferredEol;

    internal WorkingCopy(string path, TextFile initial, ITextFiles files)
        : this(path, initial, files, displayName: null, isUntitled: false, isLargeFileReadOnly: false)
    {
    }

    private WorkingCopy(
        string path,
        TextFile initial,
        ITextFiles files,
        string? displayName,
        bool isUntitled,
        bool isLargeFileReadOnly)
    {
        DocumentId = Interlocked.Increment(ref s_nextDocumentId);
        Path = path;
        this.displayName = displayName;
        IsUntitled = isUntitled;
        IsLargeFileReadOnly = isLargeFileReadOnly;
        saved = initial;
        text = initial.Text;
        this.files = files;
    }

    public static WorkingCopy CreateUntitled(string virtualPath, string displayName, ITextFiles files)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(files);

        var initial = new TextFile(string.Empty, TextFileEncodings.Utf8, "\n", string.Empty);
        return new WorkingCopy(virtualPath, initial, files, displayName, isUntitled: true, isLargeFileReadOnly: false);
    }

    public static WorkingCopy CreateFromFile(string path, TextFile file, ITextFiles files)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(files);

        return new WorkingCopy(path, file, files, displayName: null, isUntitled: false, isLargeFileReadOnly: false);
    }

    public static WorkingCopy CreateReadOnlyLarge(string path, TextFile file, ITextFiles files)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(files);

        return new WorkingCopy(path, file, files, displayName: null, isUntitled: false, isLargeFileReadOnly: true);
    }

    public long DocumentId { get; }
    public string Path { get; }
    public string Name => displayName ?? System.IO.Path.GetFileName(Path);
    public bool IsUntitled { get; }
    public bool IsLargeFileReadOnly { get; }
    public TextFile Saved { get { lock (sync) return saved; } }
    public string Text { get { lock (sync) return ReadText(); } }
    public int TextLength { get { lock (sync) return text?.Length ?? deferred?.Length ?? 0; } }
    public int Version { get { lock (sync) return version; } }
    public bool Dirty { get { lock (sync) return dirty; } }
    public int PendingSaveCount { get { lock (sync) return pending; } }
    public bool HasPendingSaves { get { lock (sync) return pending > 0; } }
    public bool IsReleased { get { lock (sync) return released; } }
    public event Action<WorkingCopyChange>? Changed;
    public event Action<WorkingCopySave>? DidSave;

    /// <summary>
    /// Compares current text against <paramref name="value"/> without forcing materialization
    /// of a deferred <see cref="IWorkingCopyText"/> snapshot when length or <see cref="IWorkingCopyText.ContentEquals(string)"/> suffices.
    /// </summary>
    public bool ContentEquals(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            return Matches(value);
        }
    }

    /// <summary>
    /// Overrides the line ending sequence written on save (<c>"\n"</c> or <c>"\r\n"</c>),
    /// or resets to automatic baseline preservation when <see langword="null"/>.
    /// </summary>
    public void SetPreferredEol(string? eol)
    {
        var normalized = eol is "\n" or "\r\n" ? eol : null;
        lock (sync)
        {
            preferredEol = normalized;
        }
    }

    public WorkingCopySnapshot CaptureSnapshot()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            return new(ReadText(), version, dirty);
        }
    }

    private string ReadText()
    {
        if (text is null)
        {
            if (deferred is null)
                return string.Empty;
            text = deferred.GetText();
            deferred = null;
        }
        return text;
    }

    private bool Matches(string value)
    {
        if (text is not null)
        {
            return ReferenceEquals(text, value) ||
                (text.Length == value.Length && string.Equals(text, value, StringComparison.Ordinal));
        }

        return deferred is not null &&
            deferred.Length == value.Length &&
            deferred.ContentEquals(value);
    }

    private bool MatchesSnapshot(IWorkingCopyText snapshot)
    {
        if (ReferenceEquals(deferred, snapshot))
            return true;

        if (text is not null)
            return snapshot.Length == text.Length && snapshot.ContentEquals(text);

        return deferred is not null &&
            snapshot.Length == deferred.Length &&
            snapshot.ContentEquals(deferred);
    }

    private static string NormalizeLf(string value) =>
        LocalTextFiles.NormalizeLineEndings(value).NormalizedLf;

    public bool TryReloadFromDisk(TextFile freshDisk)
    {
        ArgumentNullException.ThrowIfNull(freshDisk);
        WorkingCopyChange? change = null;
        Action<WorkingCopyChange>? handler;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            saved = freshDisk;
            if (dirty)
                return false;

            handler = Changed;
            var previous = handler is null ? null : ReadText();
            text = freshDisk.Text;
            deferred = null;
            version++;
            if (handler is not null)
                change = new(previous!, text, version, Dirty: false);
        }

        if (change is not null)
            handler!(change);
        return true;
    }

    public void RevertToDisk(TextFile freshDisk)
    {
        ArgumentNullException.ThrowIfNull(freshDisk);
        WorkingCopyChange? change = null;
        Action<WorkingCopyChange>? handler;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            handler = Changed;
            var previous = handler is null ? null : ReadText();
            saved = freshDisk;
            text = freshDisk.Text;
            deferred = null;
            dirty = false;
            preferredEol = null;
            version++;
            if (handler is not null)
                change = new(previous!, text, version, Dirty: false);
        }

        if (change is not null)
            handler!(change);
    }

    public void Edit(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        SetText(NormalizeLf(value), null);
    }

    public void EditSnapshot(IWorkingCopyText value)
    {
        ArgumentNullException.ThrowIfNull(value);
        SetText(null, value);
    }

    private void SetText(string? normalized, IWorkingCopyText? snapshot)
    {
        WorkingCopyChange? change = null;
        Action<WorkingCopyChange>? handler;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            if (snapshot is null ? Matches(normalized!) : MatchesSnapshot(snapshot))
                return;

            handler = Changed;
            var previous = handler is null ? null : ReadText();
            text = normalized;
            deferred = snapshot;
            version++;
            dirty = !Matches(saved.Text);
            if (!dirty)
            {
                text = saved.Text;
                deferred = null;
            }
            if (handler is not null)
                change = new(previous!, ReadText(), version, dirty);
        }
        if (change is not null) handler!(change);
    }

    public async Task SaveAsync(CancellationToken cancellation = default)
    {
        string snapshot;
        string? targetEol;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(released, this);
            targetEol = preferredEol;
            var effectiveEol = targetEol is "\n" or "\r\n" ? targetEol : saved.Eol;
            if (pending == 0 && !dirty && string.Equals(effectiveEol, saved.Eol, StringComparison.Ordinal))
                return;

            snapshot = ReadText();
            pending++;
        }
        try
        {
            await saves.WaitAsync(cancellation).ConfigureAwait(false);
            WorkingCopySave? saveEvent = null;
            try
            {
                var baseline = Saved;
                var effectiveEol = targetEol is "\n" or "\r\n" ? targetEol : baseline.Eol;
                bool eolChanged = !string.Equals(effectiveEol, baseline.Eol, StringComparison.Ordinal);
                if (snapshot == baseline.Text && !eolChanged) return;
                var writeBaseline = eolChanged ? baseline with { Eol = effectiveEol } : baseline;
                var written = await files.WriteAsync(Path, writeBaseline, snapshot, cancellation).ConfigureAwait(false);
                // Newer edits remain in text, even when the just-written snapshot is stale.
                lock (sync)
                {
                    saved = written;
                    dirty = !Matches(saved.Text);
                    if (!dirty)
                    {
                        text = saved.Text;
                        deferred = null;
                    }
                    saveEvent = new(version, dirty);
                }
            }
            finally { saves.Release(); }
            if (saveEvent is not null) DidSave?.Invoke(saveEvent);
        }
        finally { lock (sync) pending--; }
    }

    internal DocumentReleaseStatus TryReleaseDetailed(bool discard)
    {
        bool didRelease;
        lock (sync)
        {
            if (released) return DocumentReleaseStatus.AlreadyClosed;
            if (pending != 0) return DocumentReleaseStatus.SaveInProgress;
            if (!discard && dirty) return DocumentReleaseStatus.Dirty;
            released = true;

            // Drop all document text buffers, deferred snapshots, and event delegates immediately
            // so closed files become GC-eligible even if a stale handle is still briefly referenced.
            text = string.Empty;
            deferred = null;
            saved = saved with { Text = string.Empty };
            dirty = false;
            preferredEol = null;
            Changed = null;
            DidSave = null;
            didRelease = true;
        }

        if (didRelease)
            saves.Dispose();

        return DocumentReleaseStatus.Released;
    }

    internal bool TryRelease(bool discard) => TryReleaseDetailed(discard) == DocumentReleaseStatus.Released;
}

// One writable document per canonical path. Opening the same resource joins the in-flight load.
public sealed class Documents(ITextFiles files)
{
    private const int EmptyTrimThreshold = 64;

    private sealed class OpenEntry(Task<WorkingCopy> task)
    {
        public Task<WorkingCopy> Task { get; } = task;
        public int PendingLeaseWaiters;
        public bool HasLegacyOpener;
    }

    public static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, OpenEntry> open = new(PathComparer);
    private readonly Dictionary<WorkingCopy, HashSet<DocumentLease>> leases = new(ReferenceEqualityComparer.Instance);
    private readonly Lock sync = new();
    private long nextLeaseId;

    public int OpenCount
    {
        get
        {
            lock (sync)
                return open.Count;
        }
    }

    public async Task<WorkingCopy> OpenAsync(string path)
    {
        var key = Path.GetFullPath(path);
        OpenEntry entry;
        lock (sync)
        {
            if (!open.TryGetValue(key, out entry!) || IsDeadEntryLocked(entry))
                entry = StartLoadLocked(key, legacyOpener: true, initialLeaseWaiters: 0);
            else
                entry.HasLegacyOpener = true;
        }
        return await entry.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Opens (or joins an existing/in-flight open for) <paramref name="path"/> and atomically acquires a
    /// counted lease. Cancelling one caller does not cancel the shared load for concurrent callers, and
    /// cancelling the sole waiter cleans up any unowned open entry once the load settles.
    /// </summary>
    public async Task<DocumentLease> AcquireLeaseAsync(
        string path,
        DocumentLeaseKind kind = DocumentLeaseKind.View,
        CancellationToken cancellation = default)
    {
        var key = Path.GetFullPath(path);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            OpenEntry entry;
            lock (sync)
            {
                if (!open.TryGetValue(key, out entry!) || IsDeadEntryLocked(entry))
                    entry = StartLoadLocked(key, legacyOpener: false, initialLeaseWaiters: 1);
                else
                    entry.PendingLeaseWaiters++;
            }

            bool waiterReleased = false;
            try
            {
                var document = await entry.Task.WaitAsync(cancellation).ConfigureAwait(false);

                lock (sync)
                {
                    entry.PendingLeaseWaiters--;
                    waiterReleased = true;
                    if (!open.TryGetValue(key, out var current) || !ReferenceEquals(current, entry) || document.IsReleased)
                    {
                        CleanupOrphanedEntryLocked(key, entry);
                        continue;
                    }

                    return RegisterLeaseLocked(document, kind);
                }
            }
            finally
            {
                if (!waiterReleased)
                {
                    lock (sync)
                    {
                        entry.PendingLeaseWaiters--;
                        CleanupOrphanedEntryLocked(key, entry);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Atomically acquires an additional lease on an already-open, non-released <see cref="WorkingCopy"/>
    /// (e.g. split view, tab move, or in-flight save). Returns null if the document is already closed.
    /// </summary>
    public DocumentLease? TryAcquireLease(WorkingCopy document, DocumentLeaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (sync)
        {
            if (document.IsReleased || !open.TryGetValue(document.Path, out var entry) ||
                !entry.Task.IsCompletedSuccessfully || !ReferenceEquals(entry.Task.Result, document))
                return null;

            return RegisterLeaseLocked(document, kind);
        }
    }

    public int GetActiveLeaseCount(WorkingCopy document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (sync) return leases.TryGetValue(document, out var set) ? set.Count : 0;
    }

    public int GetActiveLeaseCount(WorkingCopy document, DocumentLeaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (sync)
        {
            if (!leases.TryGetValue(document, out var set)) return 0;
            int count = 0;
            foreach (var lease in set)
                if (lease.Kind == kind) count++;
            return count;
        }
    }

    public DocumentReleaseStatus TryReleaseLease(DocumentLease lease, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this))
            return DocumentReleaseStatus.AlreadyClosed;

        lock (sync)
        {
            if (lease.IsReleased) return DocumentReleaseStatus.AlreadyClosed;
            var document = lease.Document;
            if (!leases.TryGetValue(document, out var set) || !set.Contains(lease))
                return DocumentReleaseStatus.AlreadyClosed;

            if (set.Count > 1)
            {
                set.Remove(lease);
                lease.MarkReleased();
                return DocumentReleaseStatus.StillLeased;
            }

            // Last active lease: only drop the lease if the document itself can be released.
            var status = document.TryReleaseDetailed(discard);
            if (status != DocumentReleaseStatus.Released)
                return status;

            set.Remove(lease);
            leases.Remove(document);
            lease.MarkReleased();
            if (open.TryGetValue(document.Path, out var entry) && entry.Task.IsCompletedSuccessfully &&
                ReferenceEquals(entry.Task.Result, document))
            {
                open.Remove(document.Path);
            }
            TrimCollectionsIfEmptyLocked();
            return DocumentReleaseStatus.Released;
        }
    }

    public DocumentReleaseStatus TryClose(WorkingCopy document, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (sync)
        {
            if (document.IsReleased) return DocumentReleaseStatus.AlreadyClosed;
            if (!open.TryGetValue(document.Path, out var entry) || !entry.Task.IsCompletedSuccessfully ||
                !ReferenceEquals(entry.Task.Result, document))
                return DocumentReleaseStatus.AlreadyClosed;
            if (leases.TryGetValue(document, out var set) && set.Count > 0)
                return DocumentReleaseStatus.StillLeased;

            var status = document.TryReleaseDetailed(discard);
            if (status == DocumentReleaseStatus.Released)
            {
                leases.Remove(document);
                open.Remove(document.Path);
                TrimCollectionsIfEmptyLocked();
            }
            return status;
        }
    }

    private static bool IsDeadEntryLocked(OpenEntry entry) =>
        entry.Task.IsFaulted ||
        entry.Task.IsCanceled ||
        (entry.Task.IsCompletedSuccessfully && entry.Task.Result.IsReleased);

    private void CleanupOrphanedEntryLocked(string key, OpenEntry entry)
    {
        if (!open.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            return;

        if (entry.Task.IsFaulted || entry.Task.IsCanceled)
        {
            open.Remove(key);
            TrimCollectionsIfEmptyLocked();
            return;
        }

        if (!entry.Task.IsCompletedSuccessfully)
            return;

        var doc = entry.Task.Result;
        if (doc.IsReleased)
        {
            leases.Remove(doc);
            open.Remove(key);
            TrimCollectionsIfEmptyLocked();
            return;
        }

        if (!entry.HasLegacyOpener &&
            entry.PendingLeaseWaiters == 0 &&
            (!leases.TryGetValue(doc, out var set) || set.Count == 0))
        {
            if (doc.TryRelease(discard: false))
            {
                leases.Remove(doc);
                open.Remove(key);
                TrimCollectionsIfEmptyLocked();
            }
        }
    }

    private void TrimCollectionsIfEmptyLocked()
    {
        if (open.Count == 0 && open.Capacity > EmptyTrimThreshold)
            open.TrimExcess(0);
        if (leases.Count == 0 && leases.Capacity > EmptyTrimThreshold)
            leases.TrimExcess(0);
    }

    private DocumentLease RegisterLeaseLocked(WorkingCopy document, DocumentLeaseKind kind)
    {
        if (!leases.TryGetValue(document, out var set))
            leases[document] = set = new HashSet<DocumentLease>(ReferenceEqualityComparer.Instance);
        var lease = new DocumentLease(this, document, kind, Interlocked.Increment(ref nextLeaseId));
        set.Add(lease);
        return lease;
    }

    private OpenEntry StartLoadLocked(string key, bool legacyOpener, int initialLeaseWaiters)
    {
        var created = LoadAsync(key);
        var entry = new OpenEntry(created)
        {
            HasLegacyOpener = legacyOpener,
            PendingLeaseWaiters = initialLeaseWaiters,
        };
        if (created.IsFaulted || created.IsCanceled)
        {
            open.Remove(key);
            return entry;
        }

        open[key] = entry;
        _ = created.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                    _ = t.Exception;
                lock (sync)
                    CleanupOrphanedEntryLocked(key, entry);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return entry;
    }

    private async Task<WorkingCopy> LoadAsync(string path) =>
        new(path, await files.ReadAsync(path).ConfigureAwait(false), files);

    public bool Close(WorkingCopy document, bool discard = false) =>
        TryClose(document, discard) == DocumentReleaseStatus.Released;
}
