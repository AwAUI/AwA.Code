using AwA.Code.Core.Foundation;
using AwAUI.Threading;

namespace AwA.Code.Desktop.Foundation;

/// <summary>
/// Desktop implementation of <see cref="IUiDispatcherGate"/> wrapping AwAUI's <see cref="IDispatcher"/>.
/// Enforces window liveness and monotonic epoch guards on every UI post/invoke and immediately cancels
/// pending <see cref="InvokeAsync{T}"/> waiters on <see cref="Invalidate"/> to prevent close-time deadlocks.
/// </summary>
public sealed class UiDispatcherGate : IUiDispatcherGate
{
    private readonly Lock stateGate = new();
    private readonly CancellationTokenSource gateCts;
    private readonly CancellationTokenRegistration lifetimeReg;
    private readonly IDiagnosticSink diagnostics;
    private IDispatcher? dispatcher;
    private Func<bool>? isMountedCheck;
    private long currentEpoch = 1;
    private int invalidated;

    public UiDispatcherGate(WindowId windowId, CancellationToken windowLifetimeToken, IDiagnosticSink? diagnostics = null)
    {
        WindowId = windowId;
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        gateCts = new CancellationTokenSource();
        LifetimeToken = gateCts.Token;

        if (windowLifetimeToken.IsCancellationRequested)
        {
            Invalidate();
        }
        else if (windowLifetimeToken.CanBeCanceled)
        {
            lifetimeReg = windowLifetimeToken.Register(static state => ((UiDispatcherGate)state!).Invalidate(), this);
        }
    }

    public WindowId WindowId { get; }
    public CancellationToken LifetimeToken { get; }
    public long CurrentEpoch => Interlocked.Read(ref currentEpoch);
    public bool IsAlive => Volatile.Read(ref invalidated) == 0;

    public void Attach(IDispatcher? uiDispatcher, Func<bool>? isMounted = null)
    {
        lock (stateGate)
        {
            if (Volatile.Read(ref invalidated) != 0)
                return;
            dispatcher = uiDispatcher;
            isMountedCheck = isMounted;
        }
    }

    public bool CheckAccess()
    {
        IDispatcher? current;
        lock (stateGate)
            current = dispatcher;
        return current is null || current.CheckAccess();
    }

    public long AdvanceEpoch()
    {
        var next = Interlocked.Increment(ref currentEpoch);
        diagnostics.RecordEvent(
            DiagnosticCategories.UiDispatcher,
            "ui.epoch_advanced",
            DiagnosticSeverity.Debug,
            WindowId.Value,
            next);
        return next;
    }

    public void Invalidate()
    {
        if (Interlocked.Exchange(ref invalidated, 1) != 0)
            return;

        Interlocked.Increment(ref currentEpoch);
        lock (stateGate)
        {
            dispatcher = null;
            isMountedCheck = null;
        }

        try
        {
            lifetimeReg.Dispose();
        }
        catch
        {
            // Safe during teardown.
        }

        try
        {
            gateCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        diagnostics.RecordEvent(
            DiagnosticCategories.UiDispatcher,
            "ui.gate_invalidated",
            DiagnosticSeverity.Debug,
            WindowId.Value,
            CurrentEpoch);
    }

    public bool TryPost(
        Action action,
        long? expectedEpoch = null,
        string? category = null,
        string? operationName = null)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!TryCaptureLiveTarget(expectedEpoch, out var targetDispatcher, out var mountedCheck, out var dropReason))
        {
            RecordDrop(dropReason!, expectedEpoch, category, operationName);
            return false;
        }

        void ExecuteOnUi()
        {
            if (!IsTargetStillValid(expectedEpoch, mountedCheck, out var lateReason))
            {
                RecordDrop(lateReason!, expectedEpoch, category, operationName);
                return;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(
                    category ?? DiagnosticCategories.UiDispatcher,
                    operationName ?? "ui.post_failed",
                    ex,
                    WindowId.Value,
                    CurrentEpoch);
                throw;
            }
        }

        if (targetDispatcher is not null && !targetDispatcher.CheckAccess())
        {
            try
            {
                targetDispatcher.Post(ExecuteOnUi);
                return true;
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(
                    category ?? DiagnosticCategories.UiDispatcher,
                    operationName ?? "ui.post_enqueue_failed",
                    ex,
                    WindowId.Value,
                    CurrentEpoch);
                return false;
            }
        }

        ExecuteOnUi();
        return true;
    }

    public Task InvokeAsync(
        Action action,
        long? expectedEpoch = null,
        CancellationToken cancellation = default,
        string? category = null,
        string? operationName = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(() =>
        {
            action();
            return true;
        }, expectedEpoch, cancellation, category, operationName);
    }

    public Task<T> InvokeAsync<T>(
        Func<T> func,
        long? expectedEpoch = null,
        CancellationToken cancellation = default,
        string? category = null,
        string? operationName = null)
    {
        ArgumentNullException.ThrowIfNull(func);

        if (cancellation.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellation);

        if (!TryCaptureLiveTarget(expectedEpoch, out var targetDispatcher, out var mountedCheck, out var dropReason))
        {
            RecordDrop(dropReason!, expectedEpoch, category, operationName);
            return Task.FromCanceled<T>(LifetimeToken.IsCancellationRequested ? LifetimeToken : new CancellationToken(canceled: true));
        }

        if (targetDispatcher is null || targetDispatcher.CheckAccess())
        {
            if (!IsTargetStillValid(expectedEpoch, mountedCheck, out var inlineReason))
            {
                RecordDrop(inlineReason!, expectedEpoch, category, operationName);
                return Task.FromCanceled<T>(LifetimeToken.IsCancellationRequested ? LifetimeToken : new CancellationToken(canceled: true));
            }

            try
            {
                return Task.FromResult(func());
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(
                    category ?? DiagnosticCategories.UiDispatcher,
                    operationName ?? "ui.invoke_failed",
                    ex,
                    WindowId.Value,
                    CurrentEpoch);
                return Task.FromException<T>(ex);
            }
        }

        return InvokeQueuedAsync(targetDispatcher, mountedCheck, func, expectedEpoch, cancellation, category, operationName);
    }

    private async Task<T> InvokeQueuedAsync<T>(
        IDispatcher targetDispatcher,
        Func<bool>? mountedCheck,
        Func<T> func,
        long? expectedEpoch,
        CancellationToken cancellation,
        string? category,
        string? operationName)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var lifetimeCancelReg = LifetimeToken.Register(
            static state =>
            {
                var (source, token) = ((TaskCompletionSource<T>, CancellationToken))state!;
                source.TrySetCanceled(token);
            },
            (tcs, LifetimeToken));

        using var callerCancelReg = cancellation.CanBeCanceled
            ? cancellation.Register(
                static state =>
                {
                    var (source, token) = ((TaskCompletionSource<T>, CancellationToken))state!;
                    source.TrySetCanceled(token);
                },
                (tcs, cancellation))
            : default;

        try
        {
            targetDispatcher.Post(() =>
            {
                if (cancellation.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellation);
                    return;
                }

                if (!IsTargetStillValid(expectedEpoch, mountedCheck, out var lateReason))
                {
                    RecordDrop(lateReason!, expectedEpoch, category, operationName);
                    tcs.TrySetCanceled(LifetimeToken.IsCancellationRequested ? LifetimeToken : new CancellationToken(canceled: true));
                    return;
                }

                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    diagnostics.RecordException(
                        category ?? DiagnosticCategories.UiDispatcher,
                        operationName ?? "ui.invoke_failed",
                        ex,
                        WindowId.Value,
                        CurrentEpoch);
                    tcs.TrySetException(ex);
                }
            });
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                category ?? DiagnosticCategories.UiDispatcher,
                operationName ?? "ui.invoke_enqueue_failed",
                ex,
                WindowId.Value,
                CurrentEpoch);
            tcs.TrySetCanceled(LifetimeToken.IsCancellationRequested ? LifetimeToken : new CancellationToken(canceled: true));
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private bool TryCaptureLiveTarget(
        long? expectedEpoch,
        out IDispatcher? targetDispatcher,
        out Func<bool>? mountedCheck,
        out string? dropReason)
    {
        if (Volatile.Read(ref invalidated) != 0)
        {
            targetDispatcher = null;
            mountedCheck = null;
            dropReason = "ui.dropped_disposed";
            return false;
        }

        if (expectedEpoch is { } expected && CurrentEpoch != expected)
        {
            targetDispatcher = null;
            mountedCheck = null;
            dropReason = "ui.dropped_stale_epoch";
            return false;
        }

        lock (stateGate)
        {
            if (Volatile.Read(ref invalidated) != 0)
            {
                targetDispatcher = null;
                mountedCheck = null;
                dropReason = "ui.dropped_disposed";
                return false;
            }

            targetDispatcher = dispatcher;
            mountedCheck = isMountedCheck;
        }

        dropReason = null;
        return true;
    }

    private bool IsTargetStillValid(long? expectedEpoch, Func<bool>? mountedCheck, out string? dropReason)
    {
        if (Volatile.Read(ref invalidated) != 0)
        {
            dropReason = "ui.dropped_disposed";
            return false;
        }

        if (expectedEpoch is { } expected && CurrentEpoch != expected)
        {
            dropReason = "ui.dropped_stale_epoch";
            return false;
        }

        if (mountedCheck is not null && !mountedCheck())
        {
            dropReason = "ui.dropped_unmounted";
            return false;
        }

        dropReason = null;
        return true;
    }

    private void RecordDrop(string eventName, long? expectedEpoch, string? category, string? operationName)
    {
        diagnostics.RecordEvent(
            category ?? DiagnosticCategories.UiDispatcher,
            eventName,
            DiagnosticSeverity.Debug,
            WindowId.Value,
            expectedEpoch ?? CurrentEpoch,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(operationName));
    }
}
