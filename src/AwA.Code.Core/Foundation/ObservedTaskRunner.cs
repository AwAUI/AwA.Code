using System.Diagnostics;

namespace AwA.Code.Core.Foundation;

/// <summary>
/// Tracks and observes scope-owned background tasks so every async operation has an explicit owner,
/// cancellation token, fault sink, and drainable completion boundary.
/// </summary>
public sealed class ObservedTaskRunner
{
    private readonly string scopeId;
    private readonly CancellationToken scopeCancellation;
    private readonly IDiagnosticSink diagnostics;
    private readonly Lock gate = new();
    private readonly HashSet<Task> activeTasks = [];
    private long faultCount;
    private long canceledCount;
    private long completedCount;

    public ObservedTaskRunner(string scopeId, CancellationToken scopeCancellation, IDiagnosticSink diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentNullException.ThrowIfNull(diagnostics);
        this.scopeId = scopeId;
        this.scopeCancellation = scopeCancellation;
        this.diagnostics = diagnostics;
    }

    public string ScopeId => scopeId;
    public long FaultCount => Interlocked.Read(ref faultCount);
    public long CanceledCount => Interlocked.Read(ref canceledCount);
    public long CompletedCount => Interlocked.Read(ref completedCount);

    public int ActiveCount
    {
        get
        {
            lock (gate)
                return activeTasks.Count;
        }
    }

    public Task Run(
        string category,
        string operationName,
        Func<CancellationToken, Task> work,
        CancellationToken externalCancellation = default,
        long? epoch = null,
        string? anonymousTargetId = null,
        Action<Exception>? onFault = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        var opId = OperationId.CreateNew().Value;
        var started = Stopwatch.GetTimestamp();

        var wrapper = RunInternalAsync(
            category,
            operationName,
            work,
            externalCancellation,
            epoch,
            anonymousTargetId,
            opId,
            started,
            onFault);

        RegisterTask(wrapper);
        return wrapper;
    }

    public Task Track(
        string category,
        string operationName,
        Task task,
        long? epoch = null,
        string? anonymousTargetId = null,
        Action<Exception>? onFault = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        var opId = OperationId.CreateNew().Value;
        var started = Stopwatch.GetTimestamp();

        var wrapper = ObserveExistingAsync(task, category, operationName, epoch, anonymousTargetId, opId, started, onFault);
        RegisterTask(wrapper);
        return wrapper;
    }

    /// <summary>
    /// Awaits completion of all currently tracked tasks (and any nested tasks spawned while draining).
    /// Individual task faults are observed and never rethrown from <see cref="DrainAsync"/>.
    /// </summary>
    public async Task DrainAsync(CancellationToken cancellation = default)
    {
        while (true)
        {
            Task[] snapshot;
            lock (gate)
            {
                if (activeTasks.Count == 0)
                    return;
                snapshot = [.. activeTasks];
            }

            await Task.WhenAll(snapshot).WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private void RegisterTask(Task wrapper)
    {
        if (wrapper.IsCompleted)
            return;

        lock (gate)
            activeTasks.Add(wrapper);

        _ = wrapper.ContinueWith(
            static (completed, state) =>
            {
                var self = (ObservedTaskRunner)state!;
                lock (self.gate)
                    self.activeTasks.Remove(completed);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunInternalAsync(
        string category,
        string operationName,
        Func<CancellationToken, Task> work,
        CancellationToken externalCancellation,
        long? epoch,
        string? anonymousTargetId,
        string operationId,
        long started,
        Action<Exception>? onFault)
    {
        using var linked = externalCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(scopeCancellation, externalCancellation)
            : null;
        var token = linked?.Token ?? scopeCancellation;

        if (token.IsCancellationRequested)
        {
            Interlocked.Increment(ref canceledCount);
            diagnostics.RecordEvent(
                category,
                $"{operationName}.canceled",
                DiagnosticSeverity.Debug,
                scopeId,
                epoch,
                Stopwatch.GetElapsedTime(started),
                nameof(OperationCanceledException),
                anonymousTargetId,
                operationId: operationId);
            return;
        }

        try
        {
            await Task.Run(() => work(token), token).ConfigureAwait(false);
            Interlocked.Increment(ref completedCount);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Interlocked.Increment(ref canceledCount);
            diagnostics.RecordEvent(
                category,
                $"{operationName}.canceled",
                DiagnosticSeverity.Debug,
                scopeId,
                epoch,
                Stopwatch.GetElapsedTime(started),
                nameof(OperationCanceledException),
                anonymousTargetId,
                operationId: operationId);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref faultCount);
            diagnostics.RecordException(
                category,
                $"{operationName}.faulted",
                ex,
                scopeId,
                epoch,
                Stopwatch.GetElapsedTime(started),
                anonymousTargetId,
                operationId);
            TryInvokeFaultCallback(onFault, ex, category, operationName, epoch, anonymousTargetId, operationId);
        }
    }

    private async Task ObserveExistingAsync(
        Task task,
        string category,
        string operationName,
        long? epoch,
        string? anonymousTargetId,
        string operationId,
        long started,
        Action<Exception>? onFault)
    {
        try
        {
            await task.ConfigureAwait(false);
            Interlocked.Increment(ref completedCount);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref canceledCount);
            diagnostics.RecordEvent(
                category,
                $"{operationName}.canceled",
                DiagnosticSeverity.Debug,
                scopeId,
                epoch,
                Stopwatch.GetElapsedTime(started),
                nameof(OperationCanceledException),
                anonymousTargetId,
                operationId: operationId);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref faultCount);
            diagnostics.RecordException(
                category,
                $"{operationName}.faulted",
                ex,
                scopeId,
                epoch,
                Stopwatch.GetElapsedTime(started),
                anonymousTargetId,
                operationId);
            TryInvokeFaultCallback(onFault, ex, category, operationName, epoch, anonymousTargetId, operationId);
        }
    }

    private void TryInvokeFaultCallback(
        Action<Exception>? onFault,
        Exception ex,
        string category,
        string operationName,
        long? epoch,
        string? anonymousTargetId,
        string operationId)
    {
        if (onFault is null)
            return;
        try
        {
            onFault(ex);
        }
        catch (Exception callbackEx)
        {
            diagnostics.RecordException(
                category,
                $"{operationName}.fault_callback_failed",
                callbackEx,
                scopeId,
                epoch,
                anonymousTargetId: anonymousTargetId,
                operationId: operationId);
        }
    }
}
