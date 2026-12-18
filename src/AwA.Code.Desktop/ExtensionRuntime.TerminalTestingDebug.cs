using AwA.Code.Core;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable reactive snapshot of a registered extension TestController for Testing UI binding.
/// </summary>
public sealed record ExtensionTestControllerSnapshot(
    string ControllerId,
    string Label,
    bool CanRefresh,
    IReadOnlyList<ExtensionTestRunProfile> Profiles,
    int ItemCount);

/// <summary>
/// Latest observed execution state for a specific extension test item.
/// </summary>
public sealed record ExtensionTestStateEntry(
    string RunId,
    string TaskId,
    string TestId,
    ExtensionTestResultState State,
    double? DurationMs,
    string? Message,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Generation-fenced TerminalService, Testing, and DebugService coordinator for <see cref="ExtensionRuntime"/>.
/// Bridges <c>MainThreadTerminalService</c>, <c>MainThreadTesting</c>, and <c>MainThreadDebugService</c>
/// from the MIT Code OSS Extension Host into thread-safe state, events, and test-run orchestration.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    private const int MaxRetainedTestRunOutputs = 512;

    private sealed class MutableTestController(string controllerId, string label, bool canRefresh, int order)
    {
        public string ControllerId { get; } = controllerId;
        public string Label { get; set; } = label;
        public bool CanRefresh { get; set; } = canRefresh;
        public int Order { get; } = order;
        public Dictionary<string, ExtensionTestItemData> ItemsById { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, ExtensionTestRunProfile> ProfilesById { get; } = new();

        public ExtensionTestControllerSnapshot ToSnapshot()
        {
            ExtensionTestRunProfile[] profiles;
            if (ProfilesById.Count == 0)
            {
                profiles = [];
            }
            else
            {
                List<ExtensionTestRunProfile> sorted = [with(capacity: ProfilesById.Count)];
                foreach (var p in ProfilesById.Values)
                    sorted.Add(p);
                sorted.Sort(static (a, b) =>
                {
                    int defCmp = b.IsDefault.CompareTo(a.IsDefault);
                    if (defCmp != 0)
                        return defCmp;
                    int kindCmp = ((int)a.Kind).CompareTo((int)b.Kind);
                    if (kindCmp != 0)
                        return kindCmp;
                    return a.ProfileId.CompareTo(b.ProfileId);
                });
                profiles = [.. sorted];
            }

            return new ExtensionTestControllerSnapshot(
                ControllerId,
                Label,
                CanRefresh,
                profiles,
                ItemsById.Count);
        }
    }

    private readonly Lock ttdLock = new();
    private readonly Dictionary<string, MutableTestController> testControllersById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExtensionTestStateEntry> latestTestStatesById = new(StringComparer.Ordinal);
    private readonly Queue<ExtensionTestRunOutputEvent> recentTestOutputs = new();
    private readonly HashSet<string> registeredDebugTypes = new(StringComparer.Ordinal);

    private ExtensionHostClient? attachedTtdClient;
    private Func<bool>? attachedTtdIsStopping;
    private long activeTtdGeneration;
    private long testingRevisionCounter;
    private int nextTestControllerOrder;

    // ---- Terminal events ----

    public event Action<ExtensionTerminalCreatedEvent>? ExtensionTerminalCreated;
    public event Action<ExtensionTerminalSendTextEvent>? ExtensionTerminalSendText;
    public event Action<ExtensionTerminalShowEvent>? ExtensionTerminalShow;
    public event Action<ExtensionTerminalHideEvent>? ExtensionTerminalHide;
    public event Action<ExtensionTerminalDisposedEvent>? ExtensionTerminalDisposed;
    public event Action<ExtensionTerminalRenamedEvent>? ExtensionTerminalRenamed;

    // ---- Testing reactive state & events ----

    public State<IReadOnlyList<ExtensionTestControllerSnapshot>> RegisteredTestControllers { get; } =
        new(Array.Empty<ExtensionTestControllerSnapshot>());

    public State<long> TestingRevision { get; } = new(0);

    public event Action<ExtensionTestRunStartedEvent>? ExtensionTestRunStarted;
    public event Action<ExtensionTestStateUpdatedEvent>? ExtensionTestStateUpdated;
    public event Action<ExtensionTestRunOutputEvent>? ExtensionTestRunOutput;
    public event Action<ExtensionTestRunFinishedEvent>? ExtensionTestRunFinished;

    // ---- Debug events & state ----

    public event Action<ExtensionDebugStartRequestedEvent>? ExtensionDebugStartRequested;
    public event Action<ExtensionDebugStopRequestedEvent>? ExtensionDebugStopRequested;
    public event Action<ExtensionDebugConsoleAppendEvent>? ExtensionDebugConsoleAppended;

    public State<IReadOnlyList<string>> RegisteredExtensionDebugTypesState { get; } =
        new(Array.Empty<string>());

    public IReadOnlyList<string> RegisteredExtensionDebugTypes
    {
        get
        {
            lock (ttdLock)
                return BuildSortedDebugTypesLocked();
        }
    }

    /// <summary>
    /// Attaches TerminalService, Testing, and DebugService bridge subscriptions to a newly created
    /// <see cref="HostSession"/>. Invoked by <c>ExtensionRuntime.cs</c> during host startup.
    /// </summary>
    private void AttachTerminalTestingDebugBridge(HostSession session) =>
        AttachTerminalTestingDebugClient(session.Client, session.Generation, () => session.Stopping);

    /// <summary>
    /// Attaches TerminalService, Testing, and DebugService subscriptions to the currently active host
    /// session if present and not already attached for that generation.
    /// </summary>
    internal bool AttachTerminalTestingDebugToActiveHost()
    {
        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
            return false;

        lock (ttdLock)
        {
            if (activeTtdGeneration == host.Generation && ReferenceEquals(attachedTtdClient, host.Client))
                return true;
        }

        AttachTerminalTestingDebugBridge(host);
        return true;
    }

    /// <summary>
    /// Attaches TerminalService, Testing, and DebugService event routing to a specific
    /// <see cref="ExtensionHostClient"/> generation.
    /// </summary>
    internal void AttachTerminalTestingDebugClient(
        ExtensionHostClient client,
        long generation,
        Func<bool>? isStopping = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        bool hadTesting;
        bool hadDebugTypes;
        lock (ttdLock)
        {
            hadTesting = testControllersById.Count > 0 || latestTestStatesById.Count > 0 || recentTestOutputs.Count > 0;
            hadDebugTypes = registeredDebugTypes.Count > 0;

            activeTtdGeneration = generation;
            attachedTtdClient = client;
            attachedTtdIsStopping = isStopping;
            ClearTtdMapsLocked();

            if (hadTesting)
                testingRevisionCounter++;
        }

        if (hadTesting)
            PublishTestingSnapshotsOnUi();
        if (hadDebugTypes)
            PublishDebugTypesOnUi();

        // TerminalService
        client.TerminalCreated += evt => OnHostTerminalCreated(generation, isStopping, evt);
        client.TerminalSendText += evt => OnHostTerminalSendText(generation, isStopping, evt);
        client.TerminalShow += evt => OnHostTerminalShow(generation, isStopping, evt);
        client.TerminalHide += evt => OnHostTerminalHide(generation, isStopping, evt);
        client.TerminalDisposed += evt => OnHostTerminalDisposed(generation, isStopping, evt);
        client.TerminalRenamed += evt => OnHostTerminalRenamed(generation, isStopping, evt);

        // Testing
        client.TestControllerRegistered += reg => OnHostTestControllerRegistered(generation, isStopping, reg);
        client.TestControllerUnregistered += ctrlId => OnHostTestControllerUnregistered(generation, isStopping, ctrlId);
        client.TestItemsChanged += evt => OnHostTestItemsChanged(generation, isStopping, evt);
        client.TestProfilePublished += profile => OnHostTestProfilePublished(generation, isStopping, profile);
        client.TestProfileRemoved += (ctrlId, profileId) => OnHostTestProfileRemoved(generation, isStopping, ctrlId, profileId);
        client.TestRunStarted += evt => OnHostTestRunStarted(generation, isStopping, evt);
        client.TestStateUpdated += evt => OnHostTestStateUpdated(generation, isStopping, evt);
        client.TestRunOutput += evt => OnHostTestRunOutput(generation, isStopping, evt);
        client.TestRunFinished += evt => OnHostTestRunFinished(generation, isStopping, evt);

        // DebugService
        client.DebugTypesRegistered += evt => OnHostDebugTypesRegistered(generation, isStopping, evt);
        client.DebugStartRequested += evt => OnHostDebugStartRequested(generation, isStopping, evt);
        client.DebugStopRequested += evt => OnHostDebugStopRequested(generation, isStopping, evt);
        client.DebugConsoleAppended += evt => OnHostDebugConsoleAppended(generation, isStopping, evt);
    }

    /// <summary>
    /// Clears all generation-fenced TerminalService, Testing, and DebugService state when a host
    /// generation stops, disconnects, or fails startup.
    /// </summary>
    internal void ResetTerminalTestingDebugForGeneration(long generation)
    {
        bool hadTesting;
        bool hadDebugTypes;

        lock (ttdLock)
        {
            if (activeTtdGeneration != generation)
                return;

            hadTesting = testControllersById.Count > 0 || latestTestStatesById.Count > 0 || recentTestOutputs.Count > 0;
            hadDebugTypes = registeredDebugTypes.Count > 0;

            activeTtdGeneration = 0;
            attachedTtdClient = null;
            attachedTtdIsStopping = null;
            ClearTtdMapsLocked();

            if (hadTesting)
                testingRevisionCounter++;
        }

        if (hadTesting)
            PublishTestingSnapshotsOnUi();
        if (hadDebugTypes)
            PublishDebugTypesOnUi();
    }

    // ---- Testing snapshots & runner API ----

    public IReadOnlyList<ExtensionTestItemData> GetTestItemsSnapshot(string controllerId)
    {
        if (string.IsNullOrWhiteSpace(controllerId))
            return [];

        lock (ttdLock)
        {
            if (!testControllersById.TryGetValue(controllerId, out var ctrl) || ctrl.ItemsById.Count == 0)
                return [];

            List<ExtensionTestItemData> list = [with(capacity: ctrl.ItemsById.Count)];
            foreach (var item in ctrl.ItemsById.Values)
                list.Add(item);

            list.Sort(static (a, b) =>
            {
                var aKey = a.SortText ?? a.Label;
                var bKey = b.SortText ?? b.Label;
                int cmp = StringComparer.Ordinal.Compare(aKey, bKey);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
            });
            return list;
        }
    }

    public IReadOnlyDictionary<string, ExtensionTestStateEntry> GetLatestTestStatesSnapshot()
    {
        lock (ttdLock)
        {
            if (latestTestStatesById.Count == 0)
                return new Dictionary<string, ExtensionTestStateEntry>(StringComparer.Ordinal);

            return new Dictionary<string, ExtensionTestStateEntry>(latestTestStatesById, StringComparer.Ordinal);
        }
    }

    public IReadOnlyList<ExtensionTestRunOutputEvent> GetRecentTestRunOutputsSnapshot()
    {
        lock (ttdLock)
        {
            if (recentTestOutputs.Count == 0)
                return [];
            return [.. recentTestOutputs];
        }
    }

    public Task<ExtensionTestRunResult?> RunExtensionTestsAsync(
        string controllerId,
        int profileId,
        IReadOnlyList<string>? includeIds = null,
        CancellationToken ct = default) =>
        RunExtensionTestsAsync(controllerId, profileId, includeIds, excludeIds: null, ct);

    public async Task<ExtensionTestRunResult?> RunExtensionTestsAsync(
        string controllerId,
        int profileId,
        IReadOnlyList<string>? includeIds,
        IReadOnlyList<string>? excludeIds,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerId);

        ExtensionHostClient? client = null;
        var host = Volatile.Read(ref activeHost);
        if (host is not null && !host.Stopping && host.Client.IsConnected)
        {
            client = host.Client;
        }
        else
        {
            lock (ttdLock)
            {
                if (attachedTtdClient is { IsConnected: true } direct && !(attachedTtdIsStopping?.Invoke() ?? false))
                    client = direct;
            }
        }

        if (client is null || !(client.Info?.SupportsCapability(ExtensionHostCapabilities.Testing) ?? false))
            return null;

        try
        {
            return await client.RunExtensionTestsAsync(controllerId, profileId, includeIds, excludeIds, ct)
                .ConfigureAwait(false);
        }
        catch (ExtensionHostDisconnectedException)
        {
            return null;
        }
    }

    // ---- Internal generation checks & handlers ----

    private void ClearTtdMapsLocked()
    {
        testControllersById.Clear();
        latestTestStatesById.Clear();
        recentTestOutputs.Clear();
        registeredDebugTypes.Clear();
        nextTestControllerOrder = 0;
    }

    private bool IsCurrentTtdGeneration(long generation, Func<bool>? isStopping) =>
        !disposed
        && !(isStopping?.Invoke() ?? false)
        && Volatile.Read(ref activeTtdGeneration) == generation;

    private void OnHostTerminalCreated(long generation, Func<bool>? isStopping, ExtensionTerminalCreatedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalCreated, evt);
    }

    private void OnHostTerminalSendText(long generation, Func<bool>? isStopping, ExtensionTerminalSendTextEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalSendText, evt);
    }

    private void OnHostTerminalShow(long generation, Func<bool>? isStopping, ExtensionTerminalShowEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalShow, evt);
    }

    private void OnHostTerminalHide(long generation, Func<bool>? isStopping, ExtensionTerminalHideEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalHide, evt);
    }

    private void OnHostTerminalDisposed(long generation, Func<bool>? isStopping, ExtensionTerminalDisposedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalDisposed, evt);
    }

    private void OnHostTerminalRenamed(long generation, Func<bool>? isStopping, ExtensionTerminalRenamedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionTerminalRenamed, evt);
    }

    private void OnHostTestControllerRegistered(long generation, Func<bool>? isStopping, ExtensionTestControllerRegistration reg)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            if (testControllersById.TryGetValue(reg.ControllerId, out var existing))
            {
                existing.Label = reg.Label;
                existing.CanRefresh = reg.CanRefresh;
            }
            else
            {
                testControllersById[reg.ControllerId] = new MutableTestController(
                    reg.ControllerId,
                    reg.Label,
                    reg.CanRefresh,
                    nextTestControllerOrder++);
            }
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
    }

    private void OnHostTestControllerUnregistered(long generation, Func<bool>? isStopping, string controllerId)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping) || string.IsNullOrEmpty(controllerId))
            return;

        bool changed;
        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            changed = testControllersById.Remove(controllerId);
            if (changed)
            {
                var prefix = controllerId + '\0';
                List<string>? staleStateKeys = null;
                foreach (var key in latestTestStatesById.Keys)
                {
                    if (string.Equals(key, controllerId, StringComparison.Ordinal)
                        || key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        (staleStateKeys ??= []).Add(key);
                    }
                }
                if (staleStateKeys is not null)
                {
                    for (int i = 0; i < staleStateKeys.Count; i++)
                        latestTestStatesById.Remove(staleStateKeys[i]);
                }
                testingRevisionCounter++;
            }
        }

        if (changed)
            PublishTestingSnapshotsOnUi();
    }

    private void OnHostTestItemsChanged(long generation, Func<bool>? isStopping, ExtensionTestItemsChangedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            if (!testControllersById.TryGetValue(evt.ControllerId, out var ctrl))
            {
                ctrl = new MutableTestController(evt.ControllerId, evt.ControllerId, false, nextTestControllerOrder++);
                testControllersById[evt.ControllerId] = ctrl;
            }

            for (int i = 0; i < evt.RemovedIds.Count; i++)
            {
                var removedId = evt.RemovedIds[i];
                ctrl.ItemsById.Remove(removedId);
                latestTestStatesById.Remove(removedId);
            }

            for (int i = 0; i < evt.AddedOrUpdated.Count; i++)
            {
                var item = evt.AddedOrUpdated[i];
                ctrl.ItemsById[item.Id] = item;
            }

            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
    }

    private void OnHostTestProfilePublished(long generation, Func<bool>? isStopping, ExtensionTestRunProfile profile)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            if (!testControllersById.TryGetValue(profile.ControllerId, out var ctrl))
            {
                ctrl = new MutableTestController(profile.ControllerId, profile.ControllerId, false, nextTestControllerOrder++);
                testControllersById[profile.ControllerId] = ctrl;
            }

            ctrl.ProfilesById[profile.ProfileId] = profile;
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
    }

    private void OnHostTestProfileRemoved(long generation, Func<bool>? isStopping, string controllerId, int profileId)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        bool changed;
        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            changed = testControllersById.TryGetValue(controllerId, out var ctrl)
                && ctrl.ProfilesById.Remove(profileId);
            if (changed)
                testingRevisionCounter++;
        }

        if (changed)
            PublishTestingSnapshotsOnUi();
    }

    private void OnHostTestRunStarted(long generation, Func<bool>? isStopping, ExtensionTestRunStartedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
        InvokeSafely(ExtensionTestRunStarted, evt);
    }

    private void OnHostTestStateUpdated(long generation, Func<bool>? isStopping, ExtensionTestStateUpdatedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        var entry = new ExtensionTestStateEntry(
            evt.RunId,
            evt.TaskId,
            evt.TestId,
            evt.State,
            evt.DurationMs,
            evt.Message,
            DateTimeOffset.UtcNow);

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            latestTestStatesById[evt.TestId] = entry;
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
        InvokeSafely(ExtensionTestStateUpdated, evt);
    }

    private void OnHostTestRunOutput(long generation, Func<bool>? isStopping, ExtensionTestRunOutputEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            recentTestOutputs.Enqueue(evt);
            while (recentTestOutputs.Count > MaxRetainedTestRunOutputs)
                recentTestOutputs.Dequeue();
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
        InvokeSafely(ExtensionTestRunOutput, evt);
    }

    private void OnHostTestRunFinished(long generation, Func<bool>? isStopping, ExtensionTestRunFinishedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;
            testingRevisionCounter++;
        }

        PublishTestingSnapshotsOnUi();
        InvokeSafely(ExtensionTestRunFinished, evt);
    }

    private void OnHostDebugTypesRegistered(long generation, Func<bool>? isStopping, ExtensionDebugTypesRegisteredEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;

        lock (ttdLock)
        {
            if (!IsCurrentTtdGeneration(generation, isStopping))
                return;

            for (int i = 0; i < evt.DebugTypes.Count; i++)
            {
                var t = evt.DebugTypes[i];
                if (!string.IsNullOrWhiteSpace(t))
                    registeredDebugTypes.Add(t);
            }
        }

        PublishDebugTypesOnUi();
    }

    private void OnHostDebugStartRequested(long generation, Func<bool>? isStopping, ExtensionDebugStartRequestedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionDebugStartRequested, evt);
    }

    private void OnHostDebugStopRequested(long generation, Func<bool>? isStopping, ExtensionDebugStopRequestedEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionDebugStopRequested, evt);
    }

    private void OnHostDebugConsoleAppended(long generation, Func<bool>? isStopping, ExtensionDebugConsoleAppendEvent evt)
    {
        if (!IsCurrentTtdGeneration(generation, isStopping))
            return;
        InvokeSafely(ExtensionDebugConsoleAppended, evt);
    }

    private void PublishTestingSnapshotsOnUi()
    {
        DispatchToUi("exthost.ttd.testing", () =>
        {
            IReadOnlyList<ExtensionTestControllerSnapshot> controllers;
            long revision;
            lock (ttdLock)
            {
                controllers = BuildOrderedTestControllersLocked();
                revision = testingRevisionCounter;
            }
            RegisteredTestControllers.Value = controllers;
            TestingRevision.Value = revision;
        });
    }

    private void PublishDebugTypesOnUi()
    {
        DispatchToUi("exthost.ttd.debug_types", () =>
        {
            IReadOnlyList<string> types;
            lock (ttdLock)
                types = BuildSortedDebugTypesLocked();
            RegisteredExtensionDebugTypesState.Value = types;
        });
    }

    private IReadOnlyList<ExtensionTestControllerSnapshot> BuildOrderedTestControllersLocked()
    {
        if (testControllersById.Count == 0)
            return Array.Empty<ExtensionTestControllerSnapshot>();

        List<MutableTestController> ordered = [with(capacity: testControllersById.Count)];
        foreach (var ctrl in testControllersById.Values)
            ordered.Add(ctrl);
        ordered.Sort(static (a, b) => a.Order.CompareTo(b.Order));

        var result = new ExtensionTestControllerSnapshot[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
            result[i] = ordered[i].ToSnapshot();
        return result;
    }

    private IReadOnlyList<string> BuildSortedDebugTypesLocked()
    {
        if (registeredDebugTypes.Count == 0 && nativeDebugTypes.Count == 0)
            return Array.Empty<string>();

        var set = new HashSet<string>(registeredDebugTypes, StringComparer.Ordinal);
        foreach (var types in nativeDebugTypes.Values)
            set.UnionWith(types);
        List<string> list = [.. set];
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static void InvokeSafely<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
            return;

        try
        {
            handler(arg);
        }
        catch
        {
            // Protect extension host event pump from subscriber exceptions.
        }
    }
}
