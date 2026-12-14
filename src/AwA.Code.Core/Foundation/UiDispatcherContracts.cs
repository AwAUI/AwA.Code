namespace AwA.Code.Core.Foundation;

/// <summary>
/// Epoch- and lifetime-guarded UI thread dispatcher gate.
/// Rejects stale-epoch or post-unmount callbacks and immediately cancels any pending
/// <see cref="InvokeAsync{T}"/> waiters when the window begins teardown so shutdown cannot deadlock.
/// </summary>
public interface IUiDispatcherGate
{
    WindowId WindowId { get; }
    long CurrentEpoch { get; }
    bool IsAlive { get; }
    CancellationToken LifetimeToken { get; }
    bool CheckAccess();

    /// <summary>
    /// Schedules <paramref name="action"/> onto the UI thread if the gate is alive and
    /// <paramref name="expectedEpoch"/> (when supplied) matches <see cref="CurrentEpoch"/>.
    /// Returns false without running if stale or invalidated.
    /// </summary>
    bool TryPost(
        Action action,
        long? expectedEpoch = null,
        string? category = null,
        string? operationName = null);

    Task InvokeAsync(
        Action action,
        long? expectedEpoch = null,
        CancellationToken cancellation = default,
        string? category = null,
        string? operationName = null);

    Task<T> InvokeAsync<T>(
        Func<T> func,
        long? expectedEpoch = null,
        CancellationToken cancellation = default,
        string? category = null,
        string? operationName = null);

    /// <summary>
    /// Advances <see cref="CurrentEpoch"/> so queued callbacks from an older epoch are dropped.
    /// </summary>
    long AdvanceEpoch();

    /// <summary>
    /// Permanently invalidates the gate on unmount/close and cancels all pending waiters immediately.
    /// </summary>
    void Invalidate();
}

/// <summary>
/// Read-only per-window foundation context passed to window services (commands, documents, extension runtime)
/// without relying on static singletons or service locators.
/// </summary>
public interface IWindowFoundationContext
{
    ApplicationScope ApplicationScope { get; }
    ProfileScope ProfileScope { get; }
    WindowScope WindowScope { get; }
    WorkspaceScope? WorkspaceScope { get; }
    WindowId WindowId { get; }
    long WindowEpoch { get; }
    long WorkspaceEpoch { get; }
    IUiDispatcherGate UiDispatcher { get; }
    ObservedTaskRunner Tasks { get; }
    IDiagnosticSink Diagnostics { get; }
    ActivationCoordinator Activation { get; }
}
