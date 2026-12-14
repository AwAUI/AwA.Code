using AwA.Code.Core.Foundation;

namespace AwA.Code.Desktop.LanguageServices;

/// <summary>
/// Lightweight <see cref="SynchronizationContext"/> that marshals incoming LSP notifications
/// (<c>textDocument/publishDiagnostics</c>, <c>workspace/applyEdit</c>, disconnect events) onto
/// the window's <see cref="IUiDispatcherGate"/> and silently drops callbacks after window teardown.
/// </summary>
internal sealed class DispatcherSynchronizationContext(
    IUiDispatcherGate dispatcherGate,
    Func<bool> isSessionCurrent) : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (!dispatcherGate.IsAlive || !isSessionCurrent())
            return;

        dispatcherGate.TryPost(
            () =>
            {
                if (!dispatcherGate.IsAlive || !isSessionCurrent())
                    return;
                d(state);
            },
            expectedEpoch: null,
            category: "language.server",
            operationName: "lsp.dispatch");
    }

    public override void Send(SendOrPostCallback d, object? state) => Post(d, state);

    public override SynchronizationContext CreateCopy() =>
        new DispatcherSynchronizationContext(dispatcherGate, isSessionCurrent);
}
