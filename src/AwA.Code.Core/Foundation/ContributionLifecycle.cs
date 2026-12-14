using System.Collections.Immutable;
using System.Diagnostics;

namespace AwA.Code.Core.Foundation;

public readonly record struct ContributionKey(string Kind, string Id);

public sealed record ContributionRegistration<T>(
    ContributionKey Key,
    string ScopeId,
    string OwnerId,
    long Generation,
    T Descriptor);

public interface IRevocableHandle : IDisposable
{
    string ScopeId { get; }
    string OwnerId { get; }
    long Generation { get; }
    bool IsRevoked { get; }
}

public sealed class ContributionConflictException : InvalidOperationException
{
    public ContributionConflictException(
        ContributionKey key,
        string existingOwnerId,
        long existingGeneration,
        string incomingOwnerId,
        long incomingGeneration)
        : base($"Contribution conflict for ({key.Kind}, '{key.Id}'): already owned by '{existingOwnerId}' (gen {existingGeneration}), rejected incoming '{incomingOwnerId}' (gen {incomingGeneration}).")
    {
        Key = key;
        ExistingOwnerId = existingOwnerId;
        ExistingGeneration = existingGeneration;
        IncomingOwnerId = incomingOwnerId;
        IncomingGeneration = incomingGeneration;
    }

    public ContributionKey Key { get; }
    public string ExistingOwnerId { get; }
    public long ExistingGeneration { get; }
    public string IncomingOwnerId { get; }
    public long IncomingGeneration { get; }
}

/// <summary>
/// Thread-safe contribution registry enforcing unique (Kind, Id) ownership, generation-safe revocation,
/// and deterministic conflict reporting naming both owners.
/// </summary>
public sealed class ContributionRegistry<T>
{
    private readonly Lock gate = new();
    private readonly Dictionary<ContributionKey, ContributionRegistration<T>> entries = [];
    private readonly string scopeId;
    private readonly IDiagnosticSink diagnostics;

    public ContributionRegistry(string scopeId, IDiagnosticSink? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        this.scopeId = scopeId;
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
    }

    public string ScopeId => scopeId;

    public event Action? Changed;

    public int Count
    {
        get
        {
            lock (gate)
                return entries.Count;
        }
    }

    public IRevocableHandle Register(ContributionKey key, string ownerId, long generation, T descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        if (generation <= 0)
            throw new ArgumentOutOfRangeException(nameof(generation), "Generation must be positive.");

        var registration = new ContributionRegistration<T>(key, scopeId, ownerId, generation, descriptor);
        lock (gate)
        {
            if (entries.TryGetValue(key, out var existing))
            {
                diagnostics.RecordEvent(
                    DiagnosticCategories.Contribution,
                    "contribution.conflict",
                    DiagnosticSeverity.Warning,
                    scopeId,
                    generation,
                    errorKind: nameof(ContributionConflictException),
                    anonymousTargetId: DiagnosticSanitizer.SanitizeToken(key.Kind));
                throw new ContributionConflictException(
                    key,
                    existing.OwnerId,
                    existing.Generation,
                    ownerId,
                    generation);
            }

            entries[key] = registration;
        }

        diagnostics.RecordEvent(
            DiagnosticCategories.Contribution,
            "contribution.registered",
            DiagnosticSeverity.Debug,
            scopeId,
            generation,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(ownerId));

        Changed?.Invoke();
        return new RegistryHandle(this, key, ownerId, generation);
    }

    public bool TryGet(ContributionKey key, out ContributionRegistration<T>? registration)
    {
        lock (gate)
            return entries.TryGetValue(key, out registration);
    }

    public IReadOnlyList<ContributionRegistration<T>> Snapshot(string? kind = null)
    {
        lock (gate)
        {
            if (kind is null)
                return [.. entries.Values];
            var list = new List<ContributionRegistration<T>>();
            foreach (var item in entries.Values)
            {
                if (string.Equals(item.Key.Kind, kind, StringComparison.Ordinal))
                    list.Add(item);
            }
            return list;
        }
    }

    /// <summary>
    /// Revokes all contributions belonging to <paramref name="ownerId"/> (optionally restricted to <paramref name="generation"/>).
    /// </summary>
    public int RevokeOwner(string ownerId, long? generation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        int removed = 0;
        lock (gate)
        {
            List<ContributionKey>? toRemove = null;
            foreach (var (key, reg) in entries)
            {
                if (!string.Equals(reg.OwnerId, ownerId, StringComparison.Ordinal))
                    continue;
                if (generation is { } expected && reg.Generation != expected)
                    continue;
                toRemove ??= [];
                toRemove.Add(key);
            }

            if (toRemove is not null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    if (entries.Remove(toRemove[i]))
                        removed++;
                }
            }
        }

        if (removed > 0)
        {
            diagnostics.RecordEvent(
                DiagnosticCategories.Contribution,
                "contribution.owner_revoked",
                DiagnosticSeverity.Debug,
                scopeId,
                generation,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(ownerId),
                count: removed);
            Changed?.Invoke();
        }

        return removed;
    }

    internal bool TryRevokeExact(ContributionKey key, string ownerId, long generation)
    {
        bool removed = false;
        lock (gate)
        {
            if (entries.TryGetValue(key, out var current)
                && string.Equals(current.OwnerId, ownerId, StringComparison.Ordinal)
                && current.Generation == generation)
            {
                removed = entries.Remove(key);
            }
        }

        if (removed)
        {
            diagnostics.RecordEvent(
                DiagnosticCategories.Contribution,
                "contribution.revoked",
                DiagnosticSeverity.Debug,
                scopeId,
                generation,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(ownerId));
            Changed?.Invoke();
        }

        return removed;
    }

    private sealed class RegistryHandle(
        ContributionRegistry<T> registry,
        ContributionKey key,
        string ownerId,
        long generation) : IRevocableHandle
    {
        private int revoked;

        public string ScopeId => registry.ScopeId;
        public string OwnerId => ownerId;
        public long Generation => generation;
        public bool IsRevoked => Volatile.Read(ref revoked) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref revoked, 1) != 0)
                return;
            registry.TryRevokeExact(key, ownerId, generation);
        }
    }
}

public enum ActivationState
{
    Declared = 0,
    Starting = 1,
    Active = 2,
    Stopping = 3,
    Stopped = 4,
    Faulted = 5,
}

public sealed record ActivationHandle(
    string ScopeId,
    string OwnerId,
    long Generation,
    ActivationState State);

/// <summary>
/// Passed to an activator so it can stage sync/async resources that are committed atomically on success
/// or rolled back in strict reverse order if activation fails or cancels.
/// </summary>
public sealed class ActivationContext
{
    private readonly Lock stageGate = new();
    private readonly List<object> stagedResources = [];
    private bool sealedForCommit;

    internal ActivationContext(string scopeId, string ownerId, long generation, CancellationToken cancellationToken)
    {
        ScopeId = scopeId;
        OwnerId = ownerId;
        Generation = generation;
        CancellationToken = cancellationToken;
    }

    public string ScopeId { get; }
    public string OwnerId { get; }
    public long Generation { get; }
    public CancellationToken CancellationToken { get; }

    public void Stage(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        StageObject(resource);
    }

    public void Stage(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        StageObject(resource);
    }

    private void StageObject(object resource)
    {
        lock (stageGate)
        {
            if (sealedForCommit)
                throw new InvalidOperationException("Cannot stage resources after activation has completed or rolled back.");
            stagedResources.Add(resource);
        }
    }

    internal object[] DrainStaged()
    {
        lock (stageGate)
        {
            sealedForCommit = true;
            var snapshot = stagedResources.ToArray();
            stagedResources.Clear();
            return snapshot;
        }
    }
}

/// <summary>
/// Coordinates per-(scopeId, ownerId) lazy activation with concurrent request coalescing,
/// independent caller cancellation, re-entrancy deadlock detection, reverse-order rollback on failure,
/// generation-safe deactivation, and clean retry.
/// </summary>
public sealed class ActivationCoordinator : IAsyncDisposable
{
    private static readonly AsyncLocal<ImmutableHashSet<string>?> ActiveCallStack = new();

    private readonly Lock gate = new();
    private readonly Dictionary<ActivationKey, OwnerRecord> records = [];
    private readonly IDiagnosticSink diagnostics;
    private bool disposed;

    public ActivationCoordinator(IDiagnosticSink? diagnostics = null)
    {
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
    }

    public ActivationState GetState(string scopeId, string ownerId)
    {
        lock (gate)
        {
            return records.TryGetValue(new ActivationKey(scopeId, ownerId), out var record)
                ? record.State
                : ActivationState.Declared;
        }
    }

    public long GetGeneration(string scopeId, string ownerId)
    {
        lock (gate)
        {
            return records.TryGetValue(new ActivationKey(scopeId, ownerId), out var record)
                ? record.Generation
                : 0;
        }
    }

    public async Task<ActivationHandle> ActivateAsync(
        string scopeId,
        string ownerId,
        Func<ActivationContext, Task> activator,
        CancellationToken callerCancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentNullException.ThrowIfNull(activator);

        callerCancellation.ThrowIfCancellationRequested();

        var key = new ActivationKey(scopeId, ownerId);
        var stackToken = $"{scopeId}|{ownerId}";
        if (ActiveCallStack.Value?.Contains(stackToken) == true)
            throw new InvalidOperationException($"Re-entrant activation deadlock detected for owner '{ownerId}' in scope '{scopeId}'.");

        while (true)
        {
            InFlightActivation? inFlight = null;
            Task? stoppingWait = null;

            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(ActivationCoordinator));

                if (!records.TryGetValue(key, out var record))
                {
                    record = new OwnerRecord(key);
                    records[key] = record;
                }

                if (record.State == ActivationState.Active)
                {
                    return new ActivationHandle(scopeId, ownerId, record.Generation, ActivationState.Active);
                }

                if (record.State == ActivationState.Stopping && record.StoppingTask is not null)
                {
                    stoppingWait = record.StoppingTask;
                }
                else if (record.State == ActivationState.Starting && record.InFlight is not null)
                {
                    inFlight = record.InFlight;
                    inFlight.WaiterCount++;
                }
                else
                {
                    record.Generation++;
                    record.State = ActivationState.Starting;
                    inFlight = new InFlightActivation(record, record.Generation);
                    inFlight.WaiterCount = 1;
                    record.InFlight = inFlight;
                    inFlight.RunTask = RunActivationAsync(record, inFlight, activator, stackToken);
                }
            }

            if (stoppingWait is not null)
            {
                await stoppingWait.WaitAsync(callerCancellation).ConfigureAwait(false);
                continue;
            }

            return await AwaitCoalescedActivationAsync(inFlight!, callerCancellation).ConfigureAwait(false);
        }
    }

    public async Task DeactivateAsync(string scopeId, string ownerId, long? expectedGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);

        var key = new ActivationKey(scopeId, ownerId);
        Task? stopTask = null;

        lock (gate)
        {
            if (!records.TryGetValue(key, out var record))
                return;

            if (expectedGeneration is { } expected && record.Generation != expected)
                return;

            stopTask = BeginStopLocked(record);
        }

        if (stopTask is not null)
            await stopTask.ConfigureAwait(false);
    }

    public async Task DeactivateScopeAsync(string scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);

        List<Task> stopTasks = [];
        lock (gate)
        {
            foreach (var record in records.Values)
            {
                if (!string.Equals(record.Key.ScopeId, scopeId, StringComparison.Ordinal))
                    continue;
                if (BeginStopLocked(record) is { } task)
                    stopTasks.Add(task);
            }
        }

        if (stopTasks.Count > 0)
            await Task.WhenAll(stopTasks).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<Task> stopTasks = [];
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            foreach (var record in records.Values)
            {
                if (BeginStopLocked(record) is { } task)
                    stopTasks.Add(task);
            }
        }

        if (stopTasks.Count > 0)
            await Task.WhenAll(stopTasks).ConfigureAwait(false);
    }

    private Task? BeginStopLocked(OwnerRecord record)
    {
        if (record.State == ActivationState.Stopping && record.StoppingTask is not null)
            return record.StoppingTask;

        if (record.State == ActivationState.Starting && record.InFlight is { } inFlight)
        {
            record.State = ActivationState.Stopping;
            inFlight.CancelActivation();
            var stopping = WaitForStopAfterInFlightAsync(record, inFlight);
            record.StoppingTask = stopping;
            return stopping;
        }

        if (record.State == ActivationState.Active)
        {
            record.State = ActivationState.Stopping;
            var resourcesToDispose = record.CommittedResources;
            record.CommittedResources = [];
            var generation = record.Generation;
            var stopping = DisposeCommittedResourcesAsync(record, generation, resourcesToDispose);
            record.StoppingTask = stopping;
            return stopping;
        }

        return null;
    }

    private async Task<ActivationHandle> AwaitCoalescedActivationAsync(
        InFlightActivation inFlight,
        CancellationToken callerCancellation)
    {
        try
        {
            return await inFlight.Completion.Task.WaitAsync(callerCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellation.IsCancellationRequested)
        {
            bool cancelShared = false;
            lock (gate)
            {
                inFlight.WaiterCount--;
                if (inFlight.WaiterCount <= 0 && ReferenceEquals(inFlight.Record.InFlight, inFlight))
                    cancelShared = true;
            }

            if (cancelShared)
                inFlight.CancelActivation();

            throw;
        }
    }

    private async Task RunActivationAsync(
        OwnerRecord record,
        InFlightActivation inFlight,
        Func<ActivationContext, Task> activator,
        string stackToken)
    {
        var started = Stopwatch.GetTimestamp();
        var context = new ActivationContext(record.Key.ScopeId, record.Key.OwnerId, inFlight.Generation, inFlight.Token);
        var previousStack = ActiveCallStack.Value;
        ActiveCallStack.Value = (previousStack ?? ImmutableHashSet<string>.Empty).Add(stackToken);

        try
        {
            await activator(context).ConfigureAwait(false);
            inFlight.Token.ThrowIfCancellationRequested();

            var staged = context.DrainStaged();
            bool committed = false;
            lock (gate)
            {
                if (!disposed && ReferenceEquals(record.InFlight, inFlight) && record.State == ActivationState.Starting)
                {
                    record.CommittedResources = staged;
                    record.State = ActivationState.Active;
                    record.InFlight = null;
                    committed = true;
                }
            }

            if (!committed)
            {
                await DisposeObjectsReverseAsync(staged, record.Key, inFlight.Generation, "activation.post_stop_rollback").ConfigureAwait(false);
                inFlight.Completion.TrySetCanceled(inFlight.Token);
                return;
            }

            diagnostics.RecordEvent(
                DiagnosticCategories.Activation,
                "activation.succeeded",
                DiagnosticSeverity.Info,
                record.Key.ScopeId,
                inFlight.Generation,
                Stopwatch.GetElapsedTime(started),
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(record.Key.OwnerId),
                count: staged.Length);

            inFlight.Completion.TrySetResult(new ActivationHandle(
                record.Key.ScopeId,
                record.Key.OwnerId,
                inFlight.Generation,
                ActivationState.Active));
        }
        catch (OperationCanceledException oce) when (inFlight.Token.IsCancellationRequested)
        {
            var staged = context.DrainStaged();
            await DisposeObjectsReverseAsync(staged, record.Key, inFlight.Generation, "activation.cancel_rollback").ConfigureAwait(false);

            lock (gate)
            {
                if (ReferenceEquals(record.InFlight, inFlight))
                {
                    record.InFlight = null;
                    if (record.State != ActivationState.Stopping)
                        record.State = ActivationState.Stopped;
                }
            }

            diagnostics.RecordEvent(
                DiagnosticCategories.Activation,
                "activation.canceled",
                DiagnosticSeverity.Info,
                record.Key.ScopeId,
                inFlight.Generation,
                Stopwatch.GetElapsedTime(started),
                nameof(OperationCanceledException),
                DiagnosticSanitizer.SanitizeToken(record.Key.OwnerId));

            inFlight.Completion.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : inFlight.Token);
        }
        catch (Exception ex)
        {
            var staged = context.DrainStaged();
            await DisposeObjectsReverseAsync(staged, record.Key, inFlight.Generation, "activation.failure_rollback").ConfigureAwait(false);

            lock (gate)
            {
                if (ReferenceEquals(record.InFlight, inFlight))
                {
                    record.InFlight = null;
                    if (record.State != ActivationState.Stopping)
                        record.State = ActivationState.Faulted;
                }
            }

            diagnostics.RecordException(
                DiagnosticCategories.Activation,
                "activation.faulted",
                ex,
                record.Key.ScopeId,
                inFlight.Generation,
                Stopwatch.GetElapsedTime(started),
                DiagnosticSanitizer.SanitizeToken(record.Key.OwnerId));

            inFlight.Completion.TrySetException(ex);
        }
        finally
        {
            ActiveCallStack.Value = previousStack;
            inFlight.DisposeCts();
        }
    }

    private async Task WaitForStopAfterInFlightAsync(OwnerRecord record, InFlightActivation inFlight)
    {
        try
        {
            if (inFlight.RunTask is not null)
                await inFlight.RunTask.ConfigureAwait(false);
        }
        catch
        {
            // RunActivationAsync already logged and rolled back staged resources.
        }

        object[] leftover;
        long generation;
        lock (gate)
        {
            leftover = record.CommittedResources;
            record.CommittedResources = [];
            generation = record.Generation;
        }

        if (leftover.Length > 0)
            await DisposeObjectsReverseAsync(leftover, record.Key, generation, "activation.deactivate_dispose").ConfigureAwait(false);

        lock (gate)
        {
            record.State = ActivationState.Stopped;
            record.StoppingTask = null;
        }
    }

    private async Task DisposeCommittedResourcesAsync(OwnerRecord record, long generation, object[] resourcesToDispose)
    {
        try
        {
            await DisposeObjectsReverseAsync(resourcesToDispose, record.Key, generation, "activation.deactivate_dispose").ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                record.State = ActivationState.Stopped;
                record.StoppingTask = null;
            }
        }
    }

    private async Task DisposeObjectsReverseAsync(object[] items, ActivationKey key, long generation, string eventName)
    {
        for (int i = items.Length - 1; i >= 0; i--)
        {
            try
            {
                if (items[i] is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (items[i] is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(
                    DiagnosticCategories.Activation,
                    eventName,
                    ex,
                    key.ScopeId,
                    generation,
                    anonymousTargetId: DiagnosticSanitizer.SanitizeToken(key.OwnerId));
            }
        }
    }

    private readonly record struct ActivationKey(string ScopeId, string OwnerId);

    private sealed class OwnerRecord(ActivationKey key)
    {
        public ActivationKey Key { get; } = key;
        public ActivationState State { get; set; } = ActivationState.Declared;
        public long Generation { get; set; }
        public InFlightActivation? InFlight { get; set; }
        public Task? StoppingTask { get; set; }
        public object[] CommittedResources { get; set; } = [];
    }

    private sealed class InFlightActivation
    {
        private readonly Lock ctsLock = new();
        private readonly CancellationTokenSource cts = new();
        private bool ctsDisposed;

        public InFlightActivation(OwnerRecord record, long generation)
        {
            Record = record;
            Generation = generation;
            Token = cts.Token;
        }

        public OwnerRecord Record { get; }
        public long Generation { get; }
        public CancellationToken Token { get; }
        public int WaiterCount { get; set; }
        public Task? RunTask { get; set; }
        public TaskCompletionSource<ActivationHandle> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CancelActivation()
        {
            lock (ctsLock)
            {
                if (!ctsDisposed)
                    cts.Cancel();
            }
        }

        public void DisposeCts()
        {
            lock (ctsLock)
            {
                if (!ctsDisposed)
                {
                    ctsDisposed = true;
                    cts.Dispose();
                }
            }
        }
    }
}
