using System.Text;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable reactive snapshot of a VS Code extension output channel for UI binding.
/// </summary>
public sealed record ExtensionOutputChannelSnapshot(
    string ChannelId,
    string Label,
    string Content,
    long Version,
    DateTimeOffset UpdatedAtUtc)
{
    public IReadOnlyList<string> GetLines() =>
        string.IsNullOrEmpty(Content)
            ? []
            : Content.Replace("\r\n", "\n").Split('\n');
}

/// <summary>
/// Reactive Desktop UI contributions coordinator for <see cref="ExtensionRuntime"/>.
/// Bridges StatusBar, TreeViews, Messages, Progress, and OutputChannels from the MIT Code OSS
/// Extension Host onto thread-safe, generation-fenced UI-dispatched <see cref="State{T}"/> properties.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    private const int MaxOutputChannelChars = 2 * 1024 * 1024;

    private sealed class MutableOutputChannel(string channelId, string label)
    {
        public string ChannelId { get; } = channelId;
        public string Label { get; set; } = label;
        public StringBuilder Buffer { get; } = new();
        public long Version { get; set; } = 1;
        public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

        public ExtensionOutputChannelSnapshot ToSnapshot() =>
            new(ChannelId, Label, Buffer.ToString(), Version, UpdatedAtUtc);
    }

    private readonly Lock uiContribLock = new();
    private readonly Dictionary<string, ExtensionStatusBarEntry> statusBarByEntryId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Order, ExtensionTreeViewRegistration Registration)> treeViewsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> treeViewVersionsById = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ExtensionProgressUpdate> activeProgressByHandle = new();
    private readonly Dictionary<string, MutableOutputChannel> outputChannelsById = new(StringComparer.Ordinal);

    private long activeUiGeneration;
    private long treeViewRevisionCounter;
    private int nextTreeViewOrder;
    private Func<ExtensionMessageRequest, CancellationToken, Task<int?>>? messagePresenter;

    /// <summary>
    /// Active extension status bar entries sorted by alignment (Left then Right) and priority descending.
    /// </summary>
    public State<IReadOnlyList<ExtensionStatusBarEntry>> ExtensionStatusBarEntries { get; } =
        new(Array.Empty<ExtensionStatusBarEntry>());

    /// <summary>
    /// Currently registered extension tree views.
    /// </summary>
    public State<IReadOnlyList<ExtensionTreeViewRegistration>> RegisteredTreeViews { get; } =
        new(Array.Empty<ExtensionTreeViewRegistration>());

    /// <summary>
    /// Monotonic revision bumped on any tree view register, refresh, metadata update, or dispose.
    /// </summary>
    public State<long> TreeViewRevision { get; } = new(0);

    /// <summary>
    /// Per-tree monotonic revision map keyed by treeViewId.
    /// </summary>
    public State<IReadOnlyDictionary<string, long>> TreeViewVersions { get; } =
        new(new Dictionary<string, long>(StringComparer.Ordinal));

    /// <summary>
    /// Currently active (incomplete) extension progress indicators ordered by handle.
    /// </summary>
    public State<IReadOnlyList<ExtensionProgressUpdate>> ActiveExtensionProgress { get; } =
        new(Array.Empty<ExtensionProgressUpdate>());

    /// <summary>
    /// Live extension output channels keyed by channelId.
    /// </summary>
    public State<IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot>> ExtensionOutputChannels { get; } =
        new(new Dictionary<string, ExtensionOutputChannelSnapshot>(StringComparer.Ordinal));

    /// <summary>
    /// Raised on every extension progress start/report/end update for the active host generation.
    /// </summary>
    public event Action<ExtensionProgressUpdate>? ExtensionProgressUpdated;

    /// <summary>
    /// Optional presenter hook for <c>vscode.window.showInformationMessage</c> / warning / error prompts
    /// (wired to NotificationCenter by the Workbench shell). Returns selected action handle or null if dismissed.
    /// </summary>
    public Func<ExtensionMessageRequest, CancellationToken, Task<int?>>? MessagePresenter
    {
        get => Volatile.Read(ref messagePresenter);
        set => Volatile.Write(ref messagePresenter, value);
    }

    public long GetTreeViewVersion(string treeViewId)
    {
        if (string.IsNullOrWhiteSpace(treeViewId))
            return 0;
        lock (uiContribLock)
            return treeViewVersionsById.TryGetValue(treeViewId, out var version) ? version : 0;
    }

    public async Task<IReadOnlyList<ExtensionTreeItem>> GetTreeViewChildrenAsync(
        string treeViewId,
        string? parentHandle = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(treeViewId);

        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
        {
            if (options.DisableExtensionHost)
                return [];

            var snapshot = manager.GetSnapshot();
            if (!HasTrustedEnabledTreeViewContribution(snapshot, treeViewId))
                return [];

            host = await EnsureHostStartedAsync(snapshot, ct).ConfigureAwait(false);
            await SyncWorkbenchStateAsync(host, ct).ConfigureAwait(false);
            await FlushHostSyncAsync(host, ct).ConfigureAwait(false);
            owner.NotifyExtensionRuntimeChanged();
        }

        if (host is null || host.Stopping || !host.Client.IsConnected)
            return [];

        if (!host.Client.Info?.SupportsCapability(ExtensionHostCapabilities.TreeViews) ?? true)
            return [];

        try
        {
            return await host.Client.GetTreeViewChildrenAsync(treeViewId, parentHandle, ct).ConfigureAwait(false);
        }
        catch (ExtensionHostDisconnectedException)
        {
            return [];
        }
    }

    private bool HasTrustedEnabledTreeViewContribution(ExtensionCatalogSnapshot snapshot, string treeViewId)
    {
        var trustedNode = GetTrustedActivatableNodeExtensions(snapshot);
        var onViewEvent = "onView:" + treeViewId;
        for (int i = 0; i < trustedNode.Count; i++)
        {
            var manifest = trustedNode[i].Manifest;
            for (int v = 0; v < manifest.Views.Count; v++)
            {
                if (string.Equals(manifest.Views[v].Id, treeViewId, StringComparison.Ordinal))
                    return true;
            }
            for (int e = 0; e < manifest.ActivationEvents.Count; e++)
            {
                if (string.Equals(manifest.ActivationEvents[e], onViewEvent, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public async Task CancelExtensionProgressAsync(int handle, CancellationToken ct = default)
    {
        if (disposed)
            return;

        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
            return;

        if (!host.Client.Info?.SupportsCapability(ExtensionHostCapabilities.Progress) ?? true)
            return;

        try
        {
            await host.Client.CancelProgressAsync(handle, ct).ConfigureAwait(false);
        }
        catch (ExtensionHostDisconnectedException)
        {
            // Host already disconnected; nothing left to cancel.
        }
    }

    partial void AttachUiContributionBridge(HostSession session)
    {
        lock (uiContribLock)
        {
            activeUiGeneration = session.Generation;
            ClearUiContributionMapsLocked();
        }

        PublishAllUiSnapshotsOnUi();

        var client = session.Client;
        client.StatusBarEntryChanged += entry => OnHostStatusBarEntryChanged(session, entry);
        client.StatusBarEntryDisposed += entryId => OnHostStatusBarEntryDisposed(session, entryId);
        client.TreeViewRegistered += reg => OnHostTreeViewRegistered(session, reg);
        client.TreeViewDisposed += treeViewId => OnHostTreeViewDisposed(session, treeViewId);
        client.TreeViewRefreshRequested += evt => OnHostTreeViewRefreshRequested(session, evt);
        client.TreeViewMetadataChanged += reg => OnHostTreeViewMetadataChanged(session, reg);
        client.OutputChannelUpdated += update => OnHostOutputChannelUpdated(session, update);
        client.ProgressUpdated += update => OnHostProgressUpdated(session, update);
        client.MessageRequestHandler = (request, ct) => HandleExtensionMessageRequestAsync(session, request, ct);
    }

    partial void ResetUiContributionsForGeneration(long generation)
    {
        bool hadTrees;
        lock (uiContribLock)
        {
            if (activeUiGeneration != generation)
                return;

            hadTrees = treeViewsById.Count > 0 || treeViewVersionsById.Count > 0;
            activeUiGeneration = 0;
            ClearUiContributionMapsLocked();
            if (hadTrees)
                treeViewRevisionCounter++;
        }

        PublishAllUiSnapshotsOnUi();
    }

    private void ClearUiContributionMapsLocked()
    {
        statusBarByEntryId.Clear();
        treeViewsById.Clear();
        treeViewVersionsById.Clear();
        activeProgressByHandle.Clear();
        outputChannelsById.Clear();
        nextTreeViewOrder = 0;
    }

    private bool IsCurrentUiGeneration(HostSession session) =>
        !disposed
        && !session.Stopping
        && Volatile.Read(ref activeUiGeneration) == session.Generation;

    private void OnHostStatusBarEntryChanged(HostSession session, ExtensionStatusBarEntry entry)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;
            statusBarByEntryId[entry.EntryId] = entry;
        }

        PublishStatusBarOnUi();
    }

    private void OnHostStatusBarEntryDisposed(HostSession session, string entryId)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        bool removed;
        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;
            removed = statusBarByEntryId.Remove(entryId);
        }

        if (removed)
            PublishStatusBarOnUi();
    }

    private void OnHostTreeViewRegistered(HostSession session, ExtensionTreeViewRegistration registration)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            int order = treeViewsById.TryGetValue(registration.TreeViewId, out var existing)
                ? existing.Order
                : nextTreeViewOrder++;
            treeViewsById[registration.TreeViewId] = (order, registration);
            treeViewVersionsById[registration.TreeViewId] = treeViewVersionsById.GetValueOrDefault(registration.TreeViewId) + 1;
            treeViewRevisionCounter++;
        }

        PublishTreeViewsOnUi();
    }

    private void OnHostTreeViewDisposed(HostSession session, string treeViewId)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        bool changed;
        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            changed = treeViewsById.Remove(treeViewId);
            treeViewVersionsById.Remove(treeViewId);
            if (changed)
                treeViewRevisionCounter++;
        }

        if (changed)
            PublishTreeViewsOnUi();
    }

    private void OnHostTreeViewRefreshRequested(HostSession session, ExtensionTreeViewRefreshEvent evt)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            treeViewVersionsById[evt.TreeViewId] = treeViewVersionsById.GetValueOrDefault(evt.TreeViewId) + 1;
            treeViewRevisionCounter++;
        }

        PublishTreeViewsOnUi();
    }

    private void OnHostTreeViewMetadataChanged(HostSession session, ExtensionTreeViewRegistration registration)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            int order = treeViewsById.TryGetValue(registration.TreeViewId, out var existing)
                ? existing.Order
                : nextTreeViewOrder++;
            treeViewsById[registration.TreeViewId] = (order, registration);
            treeViewVersionsById[registration.TreeViewId] = treeViewVersionsById.GetValueOrDefault(registration.TreeViewId) + 1;
            treeViewRevisionCounter++;
        }

        PublishTreeViewsOnUi();
    }

    private void OnHostProgressUpdated(HostSession session, ExtensionProgressUpdate update)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            if (update.Completed)
                activeProgressByHandle.Remove(update.Handle);
            else
                activeProgressByHandle[update.Handle] = update;
        }

        PublishProgressOnUi();
        try
        {
            ExtensionProgressUpdated?.Invoke(update);
        }
        catch
        {
            // Protect host event pump from subscriber exceptions.
        }
    }

    private void OnHostOutputChannelUpdated(HostSession session, ExtensionOutputChannelUpdate update)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session))
                return;

            switch (update.Kind)
            {
                case "register":
                {
                    if (!outputChannelsById.TryGetValue(update.ChannelId, out var channel))
                    {
                        channel = new MutableOutputChannel(update.ChannelId, update.Label);
                        outputChannelsById[update.ChannelId] = channel;
                    }
                    else if (!string.IsNullOrEmpty(update.Label))
                    {
                        channel.Label = update.Label;
                    }

                    if (!string.IsNullOrEmpty(update.Content))
                        AppendBounded(channel.Buffer, update.Content);
                    channel.Version++;
                    channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    break;
                }
                case "append":
                {
                    if (!outputChannelsById.TryGetValue(update.ChannelId, out var channel))
                    {
                        channel = new MutableOutputChannel(update.ChannelId, update.Label);
                        outputChannelsById[update.ChannelId] = channel;
                    }
                    if (!string.IsNullOrEmpty(update.Content))
                        AppendBounded(channel.Buffer, update.Content);
                    channel.Version++;
                    channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    break;
                }
                case "clear":
                {
                    if (outputChannelsById.TryGetValue(update.ChannelId, out var channel))
                    {
                        channel.Buffer.Clear();
                        channel.Version++;
                        channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    }
                    break;
                }
                case "dispose":
                {
                    outputChannelsById.Remove(update.ChannelId);
                    break;
                }
            }
        }

        PublishOutputChannelsOnUi();
    }

    private async Task<int?> HandleExtensionMessageRequestAsync(
        HostSession session,
        ExtensionMessageRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentUiGeneration(session))
            return null;

        var presenter = Volatile.Read(ref messagePresenter);
        if (presenter is null)
            return null;

        return await presenter(request, cancellation).ConfigureAwait(false);
    }

    private void PublishAllUiSnapshotsOnUi()
    {
        DispatchToUi("exthost.ui.reset", () =>
        {
            var (statusBar, treeViews, treeVersions, treeRevision, progress, outputs) = CaptureAllSnapshots();
            ExtensionStatusBarEntries.Value = statusBar;
            RegisteredTreeViews.Value = treeViews;
            TreeViewVersions.Value = treeVersions;
            TreeViewRevision.Value = treeRevision;
            ActiveExtensionProgress.Value = progress;
            ExtensionOutputChannels.Value = outputs;
        });
    }

    private void PublishStatusBarOnUi()
    {
        DispatchToUi("exthost.ui.status_bar", () =>
        {
            ExtensionStatusBarEntries.Value = CaptureStatusBarSnapshot();
        });
    }

    private void PublishTreeViewsOnUi()
    {
        DispatchToUi("exthost.ui.tree_views", () =>
        {
            var (treeViews, treeVersions, revision) = CaptureTreeViewSnapshot();
            RegisteredTreeViews.Value = treeViews;
            TreeViewVersions.Value = treeVersions;
            TreeViewRevision.Value = revision;
        });
    }

    private void PublishProgressOnUi()
    {
        DispatchToUi("exthost.ui.progress", () =>
        {
            ActiveExtensionProgress.Value = CaptureProgressSnapshot();
        });
    }

    private void PublishOutputChannelsOnUi()
    {
        DispatchToUi("exthost.ui.output_channels", () =>
        {
            ExtensionOutputChannels.Value = CaptureOutputChannelsSnapshot();
        });
    }

    private void DispatchToUi(string operationName, Action action)
    {
        owner.UiDispatcher.TryPost(
            action,
            expectedEpoch: null,
            category: DiagnosticCategories.ExtensionHost,
            operationName: operationName);
    }

    private (
        IReadOnlyList<ExtensionStatusBarEntry> StatusBar,
        IReadOnlyList<ExtensionTreeViewRegistration> TreeViews,
        IReadOnlyDictionary<string, long> TreeVersions,
        long TreeRevision,
        IReadOnlyList<ExtensionProgressUpdate> Progress,
        IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot> Outputs) CaptureAllSnapshots()
    {
        lock (uiContribLock)
        {
            return (
                BuildSortedStatusBarLocked(),
                BuildOrderedTreeViewsLocked(),
                new Dictionary<string, long>(treeViewVersionsById, StringComparer.Ordinal),
                treeViewRevisionCounter,
                BuildOrderedProgressLocked(),
                BuildOutputChannelsSnapshotLocked());
        }
    }

    private IReadOnlyList<ExtensionStatusBarEntry> CaptureStatusBarSnapshot()
    {
        lock (uiContribLock)
            return BuildSortedStatusBarLocked();
    }

    private (
        IReadOnlyList<ExtensionTreeViewRegistration> TreeViews,
        IReadOnlyDictionary<string, long> TreeVersions,
        long Revision) CaptureTreeViewSnapshot()
    {
        lock (uiContribLock)
        {
            return (
                BuildOrderedTreeViewsLocked(),
                new Dictionary<string, long>(treeViewVersionsById, StringComparer.Ordinal),
                treeViewRevisionCounter);
        }
    }

    private IReadOnlyList<ExtensionProgressUpdate> CaptureProgressSnapshot()
    {
        lock (uiContribLock)
            return BuildOrderedProgressLocked();
    }

    private IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot> CaptureOutputChannelsSnapshot()
    {
        lock (uiContribLock)
            return BuildOutputChannelsSnapshotLocked();
    }

    private IReadOnlyList<ExtensionStatusBarEntry> BuildSortedStatusBarLocked()
    {
        if (statusBarByEntryId.Count == 0)
            return Array.Empty<ExtensionStatusBarEntry>();

        var list = new List<ExtensionStatusBarEntry>(statusBarByEntryId.Values);
        list.Sort(static (a, b) =>
        {
            int alignCmp = ((int)a.Alignment).CompareTo((int)b.Alignment);
            if (alignCmp != 0)
                return alignCmp;

            // Higher priority appears further left (VS Code semantics); unspecified priority sorts after explicit priorities.
            double aPri = a.Priority ?? double.NegativeInfinity;
            double bPri = b.Priority ?? double.NegativeInfinity;
            int priCmp = bPri.CompareTo(aPri);
            if (priCmp != 0)
                return priCmp;

            return string.CompareOrdinal(a.EntryId, b.EntryId);
        });
        return list;
    }

    private IReadOnlyList<ExtensionTreeViewRegistration> BuildOrderedTreeViewsLocked()
    {
        if (treeViewsById.Count == 0)
            return Array.Empty<ExtensionTreeViewRegistration>();

        var ordered = new List<(int Order, ExtensionTreeViewRegistration Registration)>(treeViewsById.Values);
        ordered.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        var result = new ExtensionTreeViewRegistration[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
            result[i] = ordered[i].Registration;
        return result;
    }

    private IReadOnlyList<ExtensionProgressUpdate> BuildOrderedProgressLocked()
    {
        if (activeProgressByHandle.Count == 0)
            return Array.Empty<ExtensionProgressUpdate>();

        var list = new List<ExtensionProgressUpdate>(activeProgressByHandle.Values);
        list.Sort(static (a, b) => a.Handle.CompareTo(b.Handle));
        return list;
    }

    private IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot> BuildOutputChannelsSnapshotLocked()
    {
        if (outputChannelsById.Count == 0)
            return new Dictionary<string, ExtensionOutputChannelSnapshot>(StringComparer.Ordinal);

        var dict = new Dictionary<string, ExtensionOutputChannelSnapshot>(outputChannelsById.Count, StringComparer.Ordinal);
        foreach (var (id, channel) in outputChannelsById)
            dict[id] = channel.ToSnapshot();
        return dict;
    }

    private static void AppendBounded(StringBuilder buffer, string text)
    {
        buffer.Append(text);
        if (buffer.Length > MaxOutputChannelChars)
            buffer.Remove(0, buffer.Length - MaxOutputChannelChars);
    }
}
