using System.Buffers;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable reactive snapshot of a VS Code extension output channel for UI binding.
/// Stores bounded <see cref="Lines"/> directly and materializes <see cref="Content"/> lazily on demand.
/// </summary>
public sealed record ExtensionOutputChannelSnapshot
{
    private string? cachedContent;

    public string ChannelId { get; init; }
    public string Label { get; init; }
    public IReadOnlyList<string> Lines { get; init; }
    public long Version { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }

    public ExtensionOutputChannelSnapshot(
        string ChannelId,
        string Label,
        string Content,
        long Version,
        DateTimeOffset UpdatedAtUtc)
    {
        this.ChannelId = ChannelId;
        this.Label = Label;
        this.Version = Version;
        this.UpdatedAtUtc = UpdatedAtUtc;
        cachedContent = Content ?? string.Empty;
        Lines = string.IsNullOrEmpty(cachedContent)
            ? []
            : cachedContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }

    internal ExtensionOutputChannelSnapshot(
        string channelId,
        string label,
        IReadOnlyList<string> lines,
        long version,
        DateTimeOffset updatedAtUtc)
    {
        ChannelId = channelId;
        Label = label;
        Lines = lines ?? [];
        Version = version;
        UpdatedAtUtc = updatedAtUtc;
    }

    private ExtensionOutputChannelSnapshot(ExtensionOutputChannelSnapshot original)
    {
        ChannelId = original.ChannelId;
        Label = original.Label;
        Lines = original.Lines;
        Version = original.Version;
        UpdatedAtUtc = original.UpdatedAtUtc;
        cachedContent = null;
    }

    /// <summary>Lazily materialized full channel content (computed only when explicitly accessed).</summary>
    public string Content => cachedContent ??= Lines.Count == 0 ? string.Empty : string.Join('\n', Lines);

    public IReadOnlyList<string> GetLines() => Lines;
}

/// <summary>
/// Bounded line ring buffer for VS Code extension output channels.
/// Caps both line count and total characters, and immediately releases its backing array on <see cref="Clear"/>.
/// </summary>
internal sealed class ExtensionOutputLineRingBuffer
{
    internal const int DefaultMaxLines = 10_000;
    internal const int DefaultMaxChars = 1024 * 1024;

    private static readonly SearchValues<char> LineBreakChars = SearchValues.Create(['\r', '\n']);

    private readonly int maxLines;
    private readonly int maxChars;
    private string[] buffer = [];
    private int head;
    private int count;
    private int totalChars;
    private bool pendingCr;

    public ExtensionOutputLineRingBuffer(int maxLines = DefaultMaxLines, int maxChars = DefaultMaxChars)
    {
        this.maxLines = Math.Max(1, maxLines);
        this.maxChars = Math.Max(1, maxChars);
    }

    public int Count => count;
    public int Capacity => buffer.Length;
    public int TotalChars => totalChars;

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        ReadOnlySpan<char> remaining = text.AsSpan();
        if (pendingCr)
        {
            pendingCr = false;
            if (remaining[0] == '\n')
            {
                remaining = remaining[1..];
                if (remaining.IsEmpty)
                    return;
            }
        }

        while (true)
        {
            int breakIdx = remaining.IndexOfAny(LineBreakChars);
            ReadOnlySpan<char> segment = breakIdx < 0 ? remaining : remaining[..breakIdx];

            if (count == 0)
            {
                PushLine(segment.IsEmpty ? string.Empty : segment.ToString());
            }
            else if (!segment.IsEmpty)
            {
                int tailIdx = (head + count - 1) % buffer.Length;
                string existing = buffer[tailIdx];
                buffer[tailIdx] = existing.Length == 0
                    ? segment.ToString()
                    : string.Concat(existing, segment);
                totalChars += segment.Length;
                EnforceCharBound();
            }

            if (breakIdx < 0)
                break;

            int nextStart = breakIdx + 1;
            if (remaining[breakIdx] == '\r')
            {
                if (nextStart < remaining.Length && remaining[nextStart] == '\n')
                    nextStart++;
                else if (nextStart == remaining.Length)
                    pendingCr = true;
            }

            PushLine(string.Empty);
            EnforceCharBound();

            remaining = remaining[nextStart..];
            if (remaining.IsEmpty)
                break;
        }
    }

    public void Clear()
    {
        buffer = [];
        head = 0;
        count = 0;
        totalChars = 0;
        pendingCr = false;
    }

    public string[] SnapshotLines()
    {
        if (count == 0)
            return [];

        var result = new string[count];
        int firstPart = Math.Min(count, buffer.Length - head);
        Array.Copy(buffer, head, result, 0, firstPart);
        int secondPart = count - firstPart;
        if (secondPart > 0)
            Array.Copy(buffer, 0, result, firstPart, secondPart);
        return result;
    }

    private void PushLine(string line)
    {
        if (count == maxLines)
            DropOldestLine();

        if (buffer.Length == 0)
        {
            buffer = new string[Math.Min(16, maxLines)];
            head = 0;
        }
        else if (count == buffer.Length)
        {
            int newCap = Math.Min(maxLines, buffer.Length * 2);
            var resized = new string[newCap];
            int firstPart = Math.Min(count, buffer.Length - head);
            Array.Copy(buffer, head, resized, 0, firstPart);
            int secondPart = count - firstPart;
            if (secondPart > 0)
                Array.Copy(buffer, 0, resized, firstPart, secondPart);
            buffer = resized;
            head = 0;
        }

        int tailIdx = (head + count) % buffer.Length;
        buffer[tailIdx] = line;
        if (count > 0)
            totalChars++;
        totalChars += line.Length;
        count++;
    }

    private void EnforceCharBound()
    {
        while (count > 1 && totalChars > maxChars)
            DropOldestLine();

        if (count == 1 && totalChars > maxChars)
        {
            string only = buffer[head];
            int excess = only.Length - maxChars;
            if (excess > 0)
            {
                buffer[head] = only[excess..];
                totalChars = buffer[head].Length;
            }
        }
    }

    private void DropOldestLine()
    {
        if (count == 0)
            return;

        string removed = buffer[head];
        buffer[head] = null!;
        head = (head + 1) % buffer.Length;
        count--;
        totalChars -= removed.Length + (count > 0 ? 1 : 0);
        if (totalChars < 0)
            totalChars = 0;
    }
}

/// <summary>
/// Reactive Desktop UI contributions coordinator for <see cref="ExtensionRuntime"/>.
/// Bridges StatusBar, TreeViews, Messages, Progress, and OutputChannels from the MIT Code OSS
/// Extension Host onto thread-safe, generation-fenced UI-dispatched <see cref="State{T}"/> properties.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    internal const int MaxOutputChannelLines = ExtensionOutputLineRingBuffer.DefaultMaxLines;
    internal const int MaxOutputChannelChars = ExtensionOutputLineRingBuffer.DefaultMaxChars;

    private sealed class MutableOutputChannel(string channelId, string label)
    {
        private ExtensionOutputChannelSnapshot? cachedSnapshot;

        public string ChannelId { get; } = channelId;
        public string Label { get; set; } = label;
        public ExtensionOutputLineRingBuffer Ring { get; } = new(MaxOutputChannelLines, MaxOutputChannelChars);
        public long Version { get; set; } = 1;
        public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

        public void InvalidateSnapshot() => cachedSnapshot = null;

        public ExtensionOutputChannelSnapshot GetOrBuildSnapshot() =>
            cachedSnapshot ??= new ExtensionOutputChannelSnapshot(
                ChannelId,
                Label,
                Ring.SnapshotLines(),
                Version,
                UpdatedAtUtc);
    }

    private readonly Lock uiContribLock = new();
    private readonly Dictionary<string, ExtensionStatusBarEntry> statusBarByEntryId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Order, ExtensionTreeViewRegistration Registration)> treeViewsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> treeViewVersionsById = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ExtensionProgressUpdate> activeProgressByHandle = new();
    private readonly Dictionary<string, MutableOutputChannel> outputChannelsById = new(StringComparer.Ordinal);

    private long activeUiGeneration;
    // Native hosts run beside the Node host; each owns only the entries it created.
    private long[] nativeUiGenerations = [];
    private readonly Dictionary<string, long> statusBarOwnerByEntryId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> outputChannelOwnerById = new(StringComparer.Ordinal);
    private readonly Dictionary<int, long> progressOwnerByHandle = new();
    private readonly Dictionary<string, long> treeViewOwnerById = new(StringComparer.Ordinal);
    // Native progress handles are remapped to negative desktop handles so they never collide with Node handles.
    private readonly Dictionary<(long Generation, int Handle), int> nativeProgressDesktopHandles = new();
    private readonly Dictionary<int, (HostSession Session, int Handle)> nativeProgressByDesktopHandle = new();
    private int nextNativeProgressHandle;
    private long treeViewRevisionCounter;
    private int nextTreeViewOrder;
    private int outputChannelsPublishScheduled;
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

        if (await ResolveNativeTreeViewHostAsync(treeViewId, ct).ConfigureAwait(false) is { } nativeHost)
        {
            try
            {
                return await nativeHost.Client.GetTreeViewChildrenAsync(treeViewId, parentHandle, ct).ConfigureAwait(false);
            }
            catch (ExtensionHostDisconnectedException)
            {
                return [];
            }
        }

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

    /// <summary>
    /// The native host serving <paramref name="treeViewId"/>: the live host that registered it, or the native extension
    /// contributing it, started and activated with <c>onView:&lt;id&gt;</c>. Null when the view belongs to the Node host.
    /// </summary>
    private async Task<HostSession?> ResolveNativeTreeViewHostAsync(string treeViewId, CancellationToken ct)
    {
        long owner;
        lock (uiContribLock)
            owner = treeViewOwnerById.GetValueOrDefault(treeViewId);
        if (owner != 0 && SnapshotLiveNativeHosts().FirstOrDefault(h => h.Generation == owner) is { } registered)
            return registered;

        if (options.DisableExtensionHost)
            return null;

        var snapshot = manager.GetSnapshot();
        var onViewEvent = "onView:" + treeViewId;
        var ext = snapshot.AvailableExtensions.FirstOrDefault(e =>
            IsNativeCandidate(e) &&
            (e.Manifest.Views.Any(v => string.Equals(v.Id, treeViewId, StringComparison.Ordinal)) ||
             e.Manifest.ActivationEvents.Contains(onViewEvent, StringComparer.Ordinal)));
        if (ext is null || IsNativeExtensionFaulted(ext.ExtensionId, out _))
            return null;

        var session = await EnsureNativeHostStartedAsync(ext, onViewEvent, ct).ConfigureAwait(false);
        await ActivateNativeHostAsync(session, onViewEvent, ct).ConfigureAwait(false);
        return session.Client.Info?.SupportsCapability(ExtensionHostCapabilities.TreeViews) == true ? session : null;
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
        int hostHandle = handle;
        if (handle < 0)
        {
            lock (uiContribLock)
            {
                if (!nativeProgressByDesktopHandle.TryGetValue(handle, out var native))
                    return;
                (host, hostHandle) = native;
            }
        }

        if (host is null || host.Stopping || !host.Client.IsConnected)
            return;

        if (!host.Client.Info?.SupportsCapability(ExtensionHostCapabilities.Progress) ?? true)
            return;

        try
        {
            await host.Client.CancelProgressAsync(hostHandle, ct).ConfigureAwait(false);
        }
        catch (ExtensionHostDisconnectedException)
        {
            // Host already disconnected; nothing left to cancel.
        }
    }

    partial void AttachUiContributionBridge(HostSession session)
    {
        if (session.Kind == ExtensionHostKind.Native)
        {
            lock (uiContribLock)
                Volatile.Write(ref nativeUiGenerations, [.. nativeUiGenerations, session.Generation]);
        }
        else
        {
            lock (uiContribLock)
            {
                activeUiGeneration = session.Generation;
                ClearUiContributionMapsLocked();
            }

            PublishAllUiSnapshotsOnUi();
        }

        var client = session.Client;
        client.WebviewChanged += change => DispatchToUi("exthost.ui.webview", () =>
        {
            if (IsCurrentUiGeneration(session)) owner.ApplyWebviewChangeOnUi(client, change);
        });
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
        bool wasNative;
        lock (uiContribLock)
        {
            wasNative = Array.IndexOf(nativeUiGenerations, generation) >= 0;
            if (wasNative)
            {
                Volatile.Write(ref nativeUiGenerations, nativeUiGenerations.Where(g => g != generation).ToArray());
                RemoveEntriesOwnedByLocked(generation);
            }
        }

        if (wasNative)
        {
            DispatchToUi("exthost.ui.webview.reset", () => owner.ResetWebviewsOnUi(generation));
            PublishAllUiSnapshotsOnUi();
            return;
        }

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

        DispatchToUi("exthost.ui.webview.reset", () => owner.ResetWebviewsOnUi(generation));
        PublishAllUiSnapshotsOnUi();
    }

    /// <summary>Clears the Node host's UI state; entries owned by live native hosts survive.</summary>
    private void ClearUiContributionMapsLocked()
    {
        var native = nativeUiGenerations;
        RemoveWhereOwnerLocked(statusBarByEntryId, statusBarOwnerByEntryId, owner => Array.IndexOf(native, owner) < 0);
        RemoveWhereOwnerLocked(activeProgressByHandle, progressOwnerByHandle, owner => Array.IndexOf(native, owner) < 0);
        RemoveWhereOwnerLocked(outputChannelsById, outputChannelOwnerById, owner => Array.IndexOf(native, owner) < 0);
        RemoveTreeViewsLocked(owner => Array.IndexOf(native, owner) < 0);
        if (treeViewsById.Count == 0)
            nextTreeViewOrder = 0;
    }

    /// <summary>Removes tree views (and their versions) whose owner generation matches <paramref name="predicate"/>.</summary>
    private bool RemoveTreeViewsLocked(Func<long, bool> predicate)
    {
        var ids = treeViewsById.Keys.Concat(treeViewVersionsById.Keys)
            .Where(id => predicate(treeViewOwnerById.GetValueOrDefault(id)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var id in ids)
        {
            treeViewsById.Remove(id);
            treeViewVersionsById.Remove(id);
            treeViewOwnerById.Remove(id);
        }
        return ids.Length > 0;
    }

    private void RemoveEntriesOwnedByLocked(long generation)
    {
        RemoveWhereOwnerLocked(statusBarByEntryId, statusBarOwnerByEntryId, owner => owner == generation);
        RemoveWhereOwnerLocked(activeProgressByHandle, progressOwnerByHandle, owner => owner == generation);
        RemoveWhereOwnerLocked(outputChannelsById, outputChannelOwnerById, owner => owner == generation);
        if (RemoveTreeViewsLocked(owner => owner == generation))
            treeViewRevisionCounter++;
        foreach (var key in nativeProgressDesktopHandles.Keys.Where(k => k.Generation == generation).ToArray())
        {
            nativeProgressByDesktopHandle.Remove(nativeProgressDesktopHandles[key]);
            nativeProgressDesktopHandles.Remove(key);
        }
    }

    /// <summary>Removes entries whose owner generation matches <paramref name="predicate"/> (entries without an owner are treated as owner 0).</summary>
    private static void RemoveWhereOwnerLocked<TKey, TValue>(
        Dictionary<TKey, TValue> entries,
        Dictionary<TKey, long> owners,
        Func<long, bool> predicate)
        where TKey : notnull
    {
        List<TKey>? remove = null;
        foreach (var key in entries.Keys)
        {
            if (predicate(owners.GetValueOrDefault(key)))
                (remove ??= []).Add(key);
        }
        if (remove is null)
            return;
        foreach (var key in remove)
        {
            entries.Remove(key);
            owners.Remove(key);
        }
    }

    private bool IsCurrentUiGeneration(HostSession session) =>
        !disposed
        && !session.Stopping
        && (Volatile.Read(ref activeUiGeneration) == session.Generation ||
            Array.IndexOf(Volatile.Read(ref nativeUiGenerations), session.Generation) >= 0);

    /// <summary>True when <paramref name="key"/> is unowned or owned by <paramref name="session"/>.</summary>
    private static bool CanTouchLocked<TKey>(Dictionary<TKey, long> owners, TKey key, HostSession session)
        where TKey : notnull =>
        !owners.TryGetValue(key, out var ownerGeneration) || ownerGeneration == session.Generation;

    private void OnHostStatusBarEntryChanged(HostSession session, ExtensionStatusBarEntry entry)
    {
        if (!IsCurrentUiGeneration(session))
            return;

        lock (uiContribLock)
        {
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(statusBarOwnerByEntryId, entry.EntryId, session))
                return;
            statusBarByEntryId[entry.EntryId] = entry;
            statusBarOwnerByEntryId[entry.EntryId] = session.Generation;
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(statusBarOwnerByEntryId, entryId, session))
                return;
            removed = statusBarByEntryId.Remove(entryId);
            statusBarOwnerByEntryId.Remove(entryId);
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(treeViewOwnerById, registration.TreeViewId, session))
                return;

            int order = treeViewsById.TryGetValue(registration.TreeViewId, out var existing)
                ? existing.Order
                : nextTreeViewOrder++;
            treeViewsById[registration.TreeViewId] = (order, registration);
            treeViewOwnerById[registration.TreeViewId] = session.Generation;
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(treeViewOwnerById, treeViewId, session))
                return;

            changed = treeViewsById.Remove(treeViewId);
            treeViewVersionsById.Remove(treeViewId);
            treeViewOwnerById.Remove(treeViewId);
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(treeViewOwnerById, evt.TreeViewId, session))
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(treeViewOwnerById, registration.TreeViewId, session))
                return;

            int order = treeViewsById.TryGetValue(registration.TreeViewId, out var existing)
                ? existing.Order
                : nextTreeViewOrder++;
            treeViewsById[registration.TreeViewId] = (order, registration);
            treeViewOwnerById[registration.TreeViewId] = session.Generation;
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

            if (session.Kind == ExtensionHostKind.Native)
            {
                var key = (session.Generation, update.Handle);
                if (!nativeProgressDesktopHandles.TryGetValue(key, out var desktopHandle))
                {
                    if (update.Completed)
                        return;
                    desktopHandle = --nextNativeProgressHandle;
                    nativeProgressDesktopHandles[key] = desktopHandle;
                    nativeProgressByDesktopHandle[desktopHandle] = (session, update.Handle);
                }
                else if (update.Completed)
                {
                    nativeProgressDesktopHandles.Remove(key);
                    nativeProgressByDesktopHandle.Remove(desktopHandle);
                }
                update = update with { Handle = desktopHandle };
            }

            if (update.Completed)
            {
                activeProgressByHandle.Remove(update.Handle);
                progressOwnerByHandle.Remove(update.Handle);
            }
            else
            {
                activeProgressByHandle[update.Handle] = update;
                progressOwnerByHandle[update.Handle] = session.Generation;
            }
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
            if (!IsCurrentUiGeneration(session) || !CanTouchLocked(outputChannelOwnerById, update.ChannelId, session))
                return;
            if (update.Kind is "register" or "append")
                outputChannelOwnerById[update.ChannelId] = session.Generation;
            else if (update.Kind == "dispose")
                outputChannelOwnerById.Remove(update.ChannelId);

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
                        channel.Ring.Append(update.Content);
                    channel.Version++;
                    channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    channel.InvalidateSnapshot();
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
                        channel.Ring.Append(update.Content);
                    channel.Version++;
                    channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    channel.InvalidateSnapshot();
                    break;
                }
                case "clear":
                {
                    if (outputChannelsById.TryGetValue(update.ChannelId, out var channel))
                    {
                        channel.Ring.Clear();
                        channel.Version++;
                        channel.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        channel.InvalidateSnapshot();
                    }
                    break;
                }
                case "dispose":
                {
                    if (outputChannelsById.Remove(update.ChannelId, out var removed))
                        removed.Ring.Clear();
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
        Interlocked.Exchange(ref outputChannelsPublishScheduled, 0);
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
        if (Interlocked.Exchange(ref outputChannelsPublishScheduled, 1) != 0)
            return;

        if (!owner.UiDispatcher.TryPost(
            () =>
            {
                Interlocked.Exchange(ref outputChannelsPublishScheduled, 0);
                ExtensionOutputChannels.Value = CaptureOutputChannelsSnapshot();
            },
            expectedEpoch: null,
            category: DiagnosticCategories.ExtensionHost,
            operationName: "exthost.ui.output_channels"))
        {
            Interlocked.Exchange(ref outputChannelsPublishScheduled, 0);
        }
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
            dict[id] = channel.GetOrBuildSnapshot();
        return dict;
    }
}
