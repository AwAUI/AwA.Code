using AwA.Code.Core;

namespace AwA.Code.Desktop;

/// <summary>
/// TerminalService and DebugService events of native hosts. The Node bridge is fenced to one active generation;
/// native hosts run beside it, so their events are forwarded while the owning session is live and their debug types
/// are tracked per session (see <see cref="BuildSortedDebugTypesLocked"/>).
/// </summary>
internal sealed partial class ExtensionRuntime
{
    /// <summary>Debug types registered by native hosts (guarded by <see cref="ttdLock"/>).</summary>
    private readonly Dictionary<HostSession, HashSet<string>> nativeDebugTypes = new(ReferenceEqualityComparer.Instance);

    private void AttachNativeTerminalDebugBridge(HostSession session)
    {
        var client = session.Client;
        bool Live() => !disposed && !session.Stopping;

        client.TerminalCreated += evt => { if (Live()) InvokeSafely(ExtensionTerminalCreated, evt); };
        client.TerminalSendText += evt => { if (Live()) InvokeSafely(ExtensionTerminalSendText, evt); };
        client.TerminalShow += evt => { if (Live()) InvokeSafely(ExtensionTerminalShow, evt); };
        client.TerminalHide += evt => { if (Live()) InvokeSafely(ExtensionTerminalHide, evt); };
        client.TerminalDisposed += evt => { if (Live()) InvokeSafely(ExtensionTerminalDisposed, evt); };
        client.TerminalRenamed += evt => { if (Live()) InvokeSafely(ExtensionTerminalRenamed, evt); };

        client.DebugTypesRegistered += evt =>
        {
            if (!Live())
                return;
            lock (ttdLock)
            {
                if (!nativeDebugTypes.TryGetValue(session, out var types))
                    nativeDebugTypes[session] = types = new HashSet<string>(StringComparer.Ordinal);
                foreach (var t in evt.DebugTypes)
                {
                    if (!string.IsNullOrWhiteSpace(t))
                        types.Add(t);
                }
            }
            PublishDebugTypesOnUi();
        };
        client.DebugStartRequested += evt => { if (Live()) InvokeSafely(ExtensionDebugStartRequested, evt); };
        client.DebugStopRequested += evt => { if (Live()) InvokeSafely(ExtensionDebugStopRequested, evt); };
        client.DebugConsoleAppended += evt => { if (Live()) InvokeSafely(ExtensionDebugConsoleAppended, evt); };
    }

    /// <summary>
    /// Forgets the debug types of a stopped native host. Terminals it created stay open (they are real shells),
    /// matching the Node host reset behavior.
    /// </summary>
    private void ResetNativeTerminalDebug(HostSession session)
    {
        bool hadTypes;
        lock (ttdLock)
            hadTypes = nativeDebugTypes.Remove(session);
        if (hadTypes)
            PublishDebugTypesOnUi();
    }
}
