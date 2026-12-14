using System.Diagnostics;

namespace AwA.Code.Core.Foundation;

public enum LifetimeState
{
    Active = 0,
    Stopping = 1,
    Disposed = 2,
}

/// <summary>
/// Base class for explicit, cancellable, reverse-order disposable lifetime scopes
/// (Application, Profile, Workspace, Window).
/// </summary>
public abstract class LifetimeScope : IAsyncDisposable, IDisposable
{
    private readonly Lock gate = new();
    private readonly CancellationTokenSource lifetimeCts;
    private readonly List<ResourceEntry> resources = [];
    private readonly List<LifetimeScope> children = [];
    private readonly TaskCompletionSource disposalTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDisposable? parentRegistration;
    private long epoch = 1;
    private LifetimeState state = LifetimeState.Active;
    private Task? disposalTask;
    private long nextResourceId;

    protected LifetimeScope(string scopeId, string scopeKind, LifetimeScope? parent, IDiagnosticSink? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKind);

        ScopeId = scopeId;
        ScopeKind = scopeKind;
        Parent = parent;
        Diagnostics = diagnostics ?? parent?.Diagnostics ?? NullDiagnosticSink.Instance;
        if (parent is null)
        {
            lifetimeCts = new CancellationTokenSource();
        }
        else if (parent.IsDisposingOrDisposed || parent.LifetimeToken.IsCancellationRequested)
        {
            lifetimeCts = new CancellationTokenSource();
            lifetimeCts.Cancel();
        }
        else
        {
            lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(parent.LifetimeToken);
        }
        LifetimeToken = lifetimeCts.Token;
        Tasks = new ObservedTaskRunner(scopeId, LifetimeToken, Diagnostics);

        if (parent is not null)
            parentRegistration = parent.AttachChild(this);

        Diagnostics.RecordEvent(
            DiagnosticCategories.Lifetime,
            $"{scopeKind}.created",
            DiagnosticSeverity.Debug,
            scopeId,
            epoch);
    }

    public string ScopeId { get; }
    public string ScopeKind { get; }
    public LifetimeScope? Parent { get; }
    public IDiagnosticSink Diagnostics { get; }
    public ObservedTaskRunner Tasks { get; }
    public CancellationToken LifetimeToken { get; }
    public Task DisposalTask => disposalTcs.Task;

    public LifetimeState State
    {
        get
        {
            lock (gate)
                return state;
        }
    }

    public bool IsActive => State == LifetimeState.Active;
    public bool IsDisposingOrDisposed => State != LifetimeState.Active;
    public long Epoch => Interlocked.Read(ref epoch);

    public long AdvanceEpoch()
    {
        var next = Interlocked.Increment(ref epoch);
        Diagnostics.RecordEvent(
            DiagnosticCategories.Lifetime,
            $"{ScopeKind}.epoch_advanced",
            DiagnosticSeverity.Debug,
            ScopeId,
            next);
        return next;
    }

    public IDisposable RegisterDisposable(IDisposable resource, string? ownerTag = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return RegisterResourceCore(new ResourceEntry(
            Interlocked.Increment(ref nextResourceId),
            ownerTag ?? "disposable",
            resource,
            null));
    }

    public IDisposable RegisterAsyncDisposable(IAsyncDisposable resource, string? ownerTag = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return RegisterResourceCore(new ResourceEntry(
            Interlocked.Increment(ref nextResourceId),
            ownerTag ?? "async_disposable",
            null,
            resource));
    }

    public IDisposable RegisterCleanup(Action cleanup, string? ownerTag = null)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        return RegisterDisposable(new ActionDisposable(cleanup), ownerTag ?? "cleanup");
    }

    public IDisposable RegisterAsyncCleanup(Func<ValueTask> cleanup, string? ownerTag = null)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        return RegisterAsyncDisposable(new AsyncActionDisposable(cleanup), ownerTag ?? "async_cleanup");
    }

    /// <summary>
    /// Synchronously invalidates the scope (cancelling <see cref="LifetimeToken"/> and invoking <see cref="OnStopping"/>)
    /// and returns the idempotent observable teardown task. Safe to call on a UI thread without blocking.
    /// </summary>
    public Task BeginDisposeAsync()
    {
        lock (gate)
        {
            if (disposalTask is not null)
                return disposalTask;

            state = LifetimeState.Stopping;
            disposalTask = DisposeCoreAsync();
            return disposalTask;
        }
    }

    public ValueTask DisposeAsync() => new(BeginDisposeAsync());

    public void Dispose()
    {
        _ = BeginDisposeAsync();
    }

    /// <summary>
    /// Synchronous hook invoked immediately when disposal begins (right after <see cref="LifetimeToken"/> is canceled).
    /// Subclasses use this to detach UI handlers and invalidate UI dispatcher gates without blocking.
    /// </summary>
    protected virtual void OnStopping() { }

    protected virtual ValueTask OnDisposingAsync() => ValueTask.CompletedTask;

    private IDisposable AttachChild(LifetimeScope child)
    {
        bool attach;
        lock (gate)
        {
            attach = state == LifetimeState.Active;
            if (attach)
                children.Add(child);
        }

        if (!attach)
        {
            _ = child.BeginDisposeAsync();
            return NoopDisposable.Instance;
        }

        return new ActionDisposable(() =>
        {
            lock (gate)
                children.Remove(child);
        });
    }

    private IDisposable RegisterResourceCore(ResourceEntry entry)
    {
        bool attached;
        lock (gate)
        {
            attached = state == LifetimeState.Active;
            if (attached)
                resources.Add(entry);
        }

        if (!attached)
        {
            DisposeEntryFallback(entry);
            return NoopDisposable.Instance;
        }

        return new ScopeResourceHandle(this, entry);
    }

    private void DisposeEntryFallback(ResourceEntry entry)
    {
        try
        {
            if (entry.Sync is not null)
            {
                entry.Sync.Dispose();
            }
            else if (entry.Async is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await entry.Async.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Diagnostics.RecordException(
                            DiagnosticCategories.Lifetime,
                            $"{ScopeKind}.late_resource_dispose_failed",
                            ex,
                            ScopeId,
                            Epoch,
                            anonymousTargetId: entry.OwnerTag);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Lifetime,
                $"{ScopeKind}.late_resource_dispose_failed",
                ex,
                ScopeId,
                Epoch,
                anonymousTargetId: entry.OwnerTag);
        }
    }

    private bool TryRevokeResource(ResourceEntry entry)
    {
        lock (gate)
        {
            if (state != LifetimeState.Active)
                return false;
            return resources.Remove(entry);
        }
    }

    private Task DisposeCoreAsync()
    {
        var started = Stopwatch.GetTimestamp();

        // Phase 1 (synchronous, non-blocking): cancel token and notify subclasses immediately.
        try
        {
            lifetimeCts.Cancel();
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Lifetime, $"{ScopeKind}.cancel_failed", ex, ScopeId, Epoch);
        }

        try
        {
            OnStopping();
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Lifetime, $"{ScopeKind}.stopping_hook_failed", ex, ScopeId, Epoch);
        }

        LifetimeScope[] childSnapshot;
        ResourceEntry[] resourceSnapshot;
        lock (gate)
        {
            childSnapshot = [.. children];
            children.Clear();
            resourceSnapshot = [.. resources];
            resources.Clear();
        }

        return Task.Run(() => CompleteDisposeAsync(childSnapshot, resourceSnapshot, started));
    }

    private async Task CompleteDisposeAsync(
        LifetimeScope[] childSnapshot,
        ResourceEntry[] resourceSnapshot,
        long started)
    {
        try
        {
            // Dispose children in strict reverse registration order.
            for (int i = childSnapshot.Length - 1; i >= 0; i--)
            {
                try
                {
                    await childSnapshot[i].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        DiagnosticCategories.Lifetime,
                        $"{ScopeKind}.child_dispose_failed",
                        ex,
                        ScopeId,
                        Epoch,
                        anonymousTargetId: childSnapshot[i].ScopeId);
                }
            }

            try
            {
                await OnDisposingAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(DiagnosticCategories.Lifetime, $"{ScopeKind}.disposing_hook_failed", ex, ScopeId, Epoch);
            }

            // Dispose registered resources in strict reverse registration order.
            for (int i = resourceSnapshot.Length - 1; i >= 0; i--)
            {
                var entry = resourceSnapshot[i];
                try
                {
                    if (entry.Async is not null)
                        await entry.Async.DisposeAsync().ConfigureAwait(false);
                    else
                        entry.Sync?.Dispose();
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        DiagnosticCategories.Lifetime,
                        $"{ScopeKind}.resource_dispose_failed",
                        ex,
                        ScopeId,
                        Epoch,
                        anonymousTargetId: entry.OwnerTag);
                }
            }

            // Drain any observed background tasks owned by this scope.
            try
            {
                await Tasks.DrainAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(DiagnosticCategories.Lifetime, $"{ScopeKind}.task_drain_failed", ex, ScopeId, Epoch);
            }
        }
        finally
        {
            parentRegistration?.Dispose();
            lock (gate)
                state = LifetimeState.Disposed;
            lifetimeCts.Dispose();
            Diagnostics.RecordEvent(
                DiagnosticCategories.Lifetime,
                $"{ScopeKind}.disposed",
                DiagnosticSeverity.Debug,
                ScopeId,
                Epoch,
                Stopwatch.GetElapsedTime(started));
            disposalTcs.TrySetResult();
        }
    }

    private sealed class ResourceEntry(long id, string ownerTag, IDisposable? sync, IAsyncDisposable? async)
    {
        public long Id { get; } = id;
        public string OwnerTag { get; } = ownerTag;
        public IDisposable? Sync { get; } = sync;
        public IAsyncDisposable? Async { get; } = async;
    }

    private sealed class ScopeResourceHandle(LifetimeScope scope, ResourceEntry entry) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            if (scope.TryRevokeResource(entry))
                scope.DisposeEntryFallback(entry);
        }
    }

    internal sealed class ActionDisposable(Action action) : IDisposable
    {
        private Action? callback = action;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }

    internal sealed class AsyncActionDisposable(Func<ValueTask> action) : IAsyncDisposable
    {
        private Func<ValueTask>? callback = action;
        public ValueTask DisposeAsync()
        {
            var fn = Interlocked.Exchange(ref callback, null);
            return fn is null ? ValueTask.CompletedTask : fn();
        }
    }

    internal sealed class NoopDisposable : IDisposable
    {
        public static NoopDisposable Instance { get; } = new();
        private NoopDisposable() { }
        public void Dispose() { }
    }
}
