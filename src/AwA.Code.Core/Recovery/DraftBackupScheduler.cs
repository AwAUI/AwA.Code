namespace AwA.Code.Core.Recovery;

public sealed record DraftBackupSchedulerOptions(
    TimeSpan? DebounceDelay = null,
    TimeSpan? MaxWaitDelay = null)
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(750);
    public static readonly TimeSpan DefaultMaxWaitDelay = TimeSpan.FromSeconds(5);

    public TimeSpan EffectiveDebounceDelay => DebounceDelay ?? DefaultDebounceDelay;
    public TimeSpan EffectiveMaxWaitDelay => MaxWaitDelay ?? DefaultMaxWaitDelay;

    internal void Validate()
    {
        if (EffectiveDebounceDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(DebounceDelay), "DebounceDelay cannot be negative.");
        if (EffectiveMaxWaitDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MaxWaitDelay), "MaxWaitDelay cannot be negative.");
        if (EffectiveMaxWaitDelay < EffectiveDebounceDelay)
            throw new ArgumentOutOfRangeException(nameof(MaxWaitDelay), "MaxWaitDelay cannot be less than DebounceDelay.");
    }
}

public sealed record DraftBackupErrorEvent(
    string DocumentId,
    long? Revision,
    string ErrorMessage,
    Exception? Exception = null);

public sealed record DraftBackupDocumentStatus(
    string DocumentId,
    bool IsWriting,
    bool HasPendingDraft,
    long? PendingRevision,
    long HighestScheduledRevision,
    long LastCommittedRevision,
    bool HasPendingRemoval);

/// <summary>
/// Per-document debounced backup scheduler with max-wait cap, coalescing (at most 1 in-flight + 1 pending),
/// monotonic revision protection, and injectable <see cref="TimeProvider"/> for deterministic testing.
/// </summary>
public sealed class DraftBackupScheduler : IAsyncDisposable, IDisposable
{
    private sealed class DocumentSlot(string documentId)
    {
        public string DocumentId { get; } = documentId;
        public ITimer? Timer;
        public DraftBackupInput? PendingDraft;
        public DateTimeOffset? FirstPendingEditAtUtc;
        public DateTimeOffset? LastPendingEditAtUtc;
        public DateTimeOffset? NextDueAtUtc;
        public bool PendingReadyToFlush;
        public bool IsWriting;
        public Task? ActiveLoopTask;
        public long HighestScheduledRevision;
        public long LastCommittedRevision;
        public bool HasPendingRemoval;
        public long? PendingRemovalMaxRevision;
        public bool SettledByRemoval;
        public bool Removed;
    }

    private readonly IDraftBackupWriter writer;
    private readonly string workspaceId;
    private readonly string workspaceRoot;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan debounceDelay;
    private readonly TimeSpan maxWaitDelay;
    private readonly Lock sync = new();
    private readonly Dictionary<string, DocumentSlot> slots = new(StringComparer.Ordinal);
    private bool disposed;

    public DraftBackupScheduler(
        IDraftBackupWriter writer,
        string workspaceId,
        string workspaceRoot,
        TimeProvider? timeProvider = null,
        DraftBackupSchedulerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        var effectiveOptions = options ?? new DraftBackupSchedulerOptions();
        effectiveOptions.Validate();

        this.writer = writer;
        this.workspaceId = workspaceId;
        this.workspaceRoot = workspaceRoot ?? string.Empty;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        debounceDelay = effectiveOptions.EffectiveDebounceDelay;
        maxWaitDelay = effectiveOptions.EffectiveMaxWaitDelay;
    }

    public event Action<DraftBackupErrorEvent>? BackupFailed;
    public event Action<string, long>? BackupCommitted;

    public DraftBackupErrorEvent? LastError
    {
        get
        {
            lock (sync)
                return lastError;
        }
    }

    private DraftBackupErrorEvent? lastError;

    internal int ActiveSlotCount
    {
        get
        {
            lock (sync)
                return slots.Count;
        }
    }

    /// <summary>
    /// Schedules a dirty draft for debounced backup. Coalesces rapid edits into at most one pending entry
    /// per document, enforces the 5s max-wait cap, and ignores stale out-of-order revisions.
    /// </summary>
    public void ScheduleDirty(DraftBackupInput draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.DocumentId);

        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            var slot = GetOrCreateSlotLocked(draft.DocumentId);

            // Older revisions must never overwrite a newer scheduled or committed revision.
            if (draft.Revision < slot.HighestScheduledRevision || draft.Revision < slot.LastCommittedRevision)
                return;
            if (slot.PendingDraft is not null && draft.Revision < slot.PendingDraft.Revision)
                return;

            var now = timeProvider.GetUtcNow();
            slot.HighestScheduledRevision = Math.Max(slot.HighestScheduledRevision, draft.Revision);
            slot.SettledByRemoval = false;

            // If a prior save-removal was queued for an older revision, cancel it because newer dirty edits arrived.
            if (slot.HasPendingRemoval &&
                (!slot.PendingRemovalMaxRevision.HasValue || draft.Revision > slot.PendingRemovalMaxRevision.Value))
            {
                slot.HasPendingRemoval = false;
                slot.PendingRemovalMaxRevision = null;
            }

            slot.PendingDraft = draft;
            slot.FirstPendingEditAtUtc ??= now;
            slot.LastPendingEditAtUtc = now;

            var debounceDue = now + debounceDelay;
            var maxWaitDue = slot.FirstPendingEditAtUtc.Value + maxWaitDelay;
            var targetDue = debounceDue <= maxWaitDue ? debounceDue : maxWaitDue;
            slot.NextDueAtUtc = targetDue;

            var remaining = targetDue - now;
            if (remaining <= TimeSpan.Zero)
            {
                slot.PendingReadyToFlush = true;
                StopTimerLocked(slot);
                if (!slot.IsWriting)
                    StartLoopLocked(slot);
            }
            else
            {
                // New edit resets the debounce window (while preserving FirstPendingEditAtUtc for the 5s max-wait cap).
                slot.PendingReadyToFlush = false;
                // Even if a write is currently in flight, arming the timer only sets PendingReadyToFlush without starting a 2nd write.
                ArmTimerLocked(slot, remaining);
            }
        }
    }

    /// <summary>
    /// Notifies the scheduler that a document was saved cleanly at <paramref name="savedRevision"/>.
    /// Drops obsolete pending drafts and schedules removal of the draft backup from the next manifest generation
    /// only when no newer dirty revision exists.
    /// </summary>
    public void NotifySaved(string documentId, long savedRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            var slot = GetOrCreateSlotLocked(documentId);

            // If a newer dirty revision is already pending, keep it — do NOT remove!
            if (slot.PendingDraft is not null)
            {
                if (slot.PendingDraft.Revision <= savedRevision)
                {
                    slot.PendingDraft = null;
                    slot.FirstPendingEditAtUtc = null;
                    slot.LastPendingEditAtUtc = null;
                    slot.NextDueAtUtc = null;
                    slot.PendingReadyToFlush = false;
                    StopTimerLocked(slot);
                }
                else
                {
                    return;
                }
            }

            // If a newer revision was already scheduled (e.g. currently in-flight > savedRevision), keep it.
            if (slot.HighestScheduledRevision > savedRevision)
                return;

            slot.HasPendingRemoval = true;
            slot.PendingRemovalMaxRevision = slot.PendingRemovalMaxRevision.HasValue
                ? Math.Max(slot.PendingRemovalMaxRevision.Value, savedRevision)
                : savedRevision;

            if (!slot.IsWriting)
                StartLoopLocked(slot);
        }
    }

    /// <summary>
    /// Notifies the scheduler that the user explicitly discarded dirty changes for <paramref name="documentId"/>.
    /// Cancels any pending backup and removes the draft in the next generation manifest.
    /// </summary>
    public void NotifyDiscarded(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            var slot = GetOrCreateSlotLocked(documentId);
            slot.PendingDraft = null;
            slot.FirstPendingEditAtUtc = null;
            slot.LastPendingEditAtUtc = null;
            slot.NextDueAtUtc = null;
            slot.PendingReadyToFlush = false;
            StopTimerLocked(slot);

            slot.HasPendingRemoval = true;
            slot.PendingRemovalMaxRevision = null;

            if (!slot.IsWriting)
                StartLoopLocked(slot);
        }
    }

    public DraftBackupDocumentStatus? GetDocumentStatus(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        lock (sync)
        {
            if (!slots.TryGetValue(documentId, out var slot))
                return null;
            return new DraftBackupDocumentStatus(
                slot.DocumentId,
                slot.IsWriting,
                slot.PendingDraft is not null,
                slot.PendingDraft?.Revision,
                slot.HighestScheduledRevision,
                slot.LastCommittedRevision,
                slot.HasPendingRemoval);
        }
    }

    /// <summary>
    /// Immediately flushes all pending debounced drafts and removals, awaiting completion.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        List<Task> tasks;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            tasks = new List<Task>(slots.Count);
            foreach (var slot in slots.Values)
            {
                if (slot.PendingDraft is not null)
                {
                    slot.PendingReadyToFlush = true;
                    StopTimerLocked(slot);
                }

                if (!slot.IsWriting && (slot.PendingDraft is not null || slot.HasPendingRemoval))
                    StartLoopLocked(slot);

                if (slot.ActiveLoopTask is not null)
                    tasks.Add(slot.ActiveLoopTask);
            }
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Awaits all currently running in-flight writes/removals without triggering un-elapsed debounce timers.
    /// </summary>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            List<Task> running;
            lock (sync)
            {
                running = new List<Task>();
                foreach (var slot in slots.Values)
                {
                    if (slot.ActiveLoopTask is not null)
                        running.Add(slot.ActiveLoopTask);
                }
            }

            if (running.Count == 0)
                return;

            await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private DocumentSlot GetOrCreateSlotLocked(string documentId)
    {
        if (!slots.TryGetValue(documentId, out var slot))
        {
            slot = new DocumentSlot(documentId);
            slots[documentId] = slot;
        }
        return slot;
    }

    private void OnTimerFired(object? state)
    {
        if (state is not DocumentSlot slot)
            return;

        lock (sync)
        {
            if (disposed || slot.Removed)
                return;

            if (slot.PendingDraft is null && !slot.HasPendingRemoval)
                return;

            slot.PendingReadyToFlush = true;
            if (!slot.IsWriting)
                StartLoopLocked(slot);
        }
    }

    private void StartLoopLocked(DocumentSlot slot)
    {
        slot.IsWriting = true;
        slot.ActiveLoopTask = RunDocumentLoopAsync(slot);
    }

    private async Task RunDocumentLoopAsync(DocumentSlot slot)
    {
        while (true)
        {
            DraftBackupInput? draftToWrite = null;
            bool doRemove = false;
            long? removeMaxRev = null;
            ITimer? settledTimerToDispose = null;
            bool exitLoop = false;

            lock (sync)
            {
                if (disposed)
                {
                    slot.IsWriting = false;
                    slot.ActiveLoopTask = null;
                    return;
                }

                if (slot.HasPendingRemoval &&
                    (slot.PendingDraft is null || !slot.PendingRemovalMaxRevision.HasValue))
                {
                    doRemove = true;
                    removeMaxRev = slot.PendingRemovalMaxRevision;
                    slot.HasPendingRemoval = false;
                    slot.PendingRemovalMaxRevision = null;
                }
                else if (slot.PendingDraft is not null)
                {
                    var now = timeProvider.GetUtcNow();
                    bool dueNow = slot.PendingReadyToFlush ||
                        (slot.NextDueAtUtc.HasValue && now >= slot.NextDueAtUtc.Value);

                    if (dueNow)
                    {
                        draftToWrite = slot.PendingDraft;
                        slot.PendingDraft = null;
                        slot.FirstPendingEditAtUtc = null;
                        slot.LastPendingEditAtUtc = null;
                        slot.NextDueAtUtc = null;
                        slot.PendingReadyToFlush = false;
                        StopTimerLocked(slot);
                    }
                    else
                    {
                        var remaining = slot.NextDueAtUtc!.Value - now;
                        ArmTimerLocked(slot, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                        slot.IsWriting = false;
                        slot.ActiveLoopTask = null;
                        return;
                    }
                }
                else
                {
                    slot.IsWriting = false;
                    slot.ActiveLoopTask = null;
                    exitLoop = true;

                    if (slot.SettledByRemoval &&
                        slots.TryGetValue(slot.DocumentId, out var current) &&
                        ReferenceEquals(current, slot))
                    {
                        slots.Remove(slot.DocumentId);
                        slot.Removed = true;
                        settledTimerToDispose = slot.Timer;
                        slot.Timer = null;
                    }
                }
            }

            if (exitLoop)
            {
                if (settledTimerToDispose is not null)
                    DisposeTimerAfterLock(settledTimerToDispose);
                return;
            }

            if (doRemove)
            {
                try
                {
                    var result = await writer.RemoveDraftAsync(
                        workspaceId,
                        slot.DocumentId,
                        removeMaxRev,
                        CancellationToken.None).ConfigureAwait(false);

                    if (!result.Succeeded)
                    {
                        RecordError(slot.DocumentId, removeMaxRev, result.ErrorMessage ?? "Failed to remove draft backup.", null);
                    }
                    else
                    {
                        lock (sync)
                        {
                            if (!removeMaxRev.HasValue && slot.PendingDraft is null)
                            {
                                // Explicit discard resets revision floor so future edits to the same doc can be backed up.
                                slot.LastCommittedRevision = 0;
                                slot.HighestScheduledRevision = 0;
                            }

                            if (slot.PendingDraft is null && !slot.HasPendingRemoval)
                                slot.SettledByRemoval = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordError(slot.DocumentId, removeMaxRev, ex.Message, ex);
                }
            }
            else if (draftToWrite is not null)
            {
                try
                {
                    var result = await writer.UpsertDraftAsync(
                        workspaceId,
                        workspaceRoot,
                        draftToWrite,
                        CancellationToken.None).ConfigureAwait(false);

                    if (result.Succeeded)
                    {
                        lock (sync)
                        {
                            slot.LastCommittedRevision = Math.Max(slot.LastCommittedRevision, draftToWrite.Revision);
                        }
                        BackupCommitted?.Invoke(slot.DocumentId, draftToWrite.Revision);
                    }
                    else
                    {
                        RecordError(
                            slot.DocumentId,
                            draftToWrite.Revision,
                            result.ErrorMessage ?? "Draft backup commit failed.",
                            null);
                    }
                }
                catch (Exception ex)
                {
                    RecordError(slot.DocumentId, draftToWrite.Revision, ex.Message, ex);
                }
            }
        }
    }

    private void RecordError(string documentId, long? revision, string message, Exception? exception)
    {
        var evt = new DraftBackupErrorEvent(documentId, revision, message, exception);
        lock (sync)
            lastError = evt;
        BackupFailed?.Invoke(evt);
    }

    private void ArmTimerLocked(DocumentSlot slot, TimeSpan dueTime)
    {
        if (slot.Timer is null)
            slot.Timer = timeProvider.CreateTimer(OnTimerFired, slot, dueTime, Timeout.InfiniteTimeSpan);
        else
            slot.Timer.Change(dueTime, Timeout.InfiniteTimeSpan);
    }

    private static void StopTimerLocked(DocumentSlot slot)
    {
        slot.Timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static void DisposeTimerAfterLock(ITimer timer)
    {
        try
        {
            timer.Dispose();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        List<ITimer> timersToDispose;
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            timersToDispose = [];
            foreach (var slot in slots.Values)
            {
                if (slot.Timer is not null)
                    timersToDispose.Add(slot.Timer);
            }
        }

        foreach (var timer in timersToDispose)
            timer.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        List<ITimer> timersToDispose;
        List<Task> tasksToWait;
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            timersToDispose = [];
            tasksToWait = [];
            foreach (var slot in slots.Values)
            {
                if (slot.Timer is not null)
                    timersToDispose.Add(slot.Timer);
                if (slot.ActiveLoopTask is not null)
                    tasksToWait.Add(slot.ActiveLoopTask);
            }
        }

        foreach (var timer in timersToDispose)
            await timer.DisposeAsync().ConfigureAwait(false);

        if (tasksToWait.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasksToWait).ConfigureAwait(false);
            }
            catch
            {
                // Individual errors are already captured via BackupFailed / LastError.
            }
        }
    }
}
