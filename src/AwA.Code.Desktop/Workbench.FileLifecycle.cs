using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Workspace;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Non-boxing C# 15 union holding non-text tab payload descriptors (image, binary or extension webview).
/// </summary>
[Union]
internal readonly struct NonTextTabPayload : IUnion
{
    private readonly object? value;

    public NonTextTabPayload(ImagePreviewDescriptor value) =>
        this.value = value ?? throw new ArgumentNullException(nameof(value));

    public NonTextTabPayload(BinaryPlaceholderDescriptor value) =>
        this.value = value ?? throw new ArgumentNullException(nameof(value));

    public NonTextTabPayload(ExtensionDiff value) =>
        this.value = value ?? throw new ArgumentNullException(nameof(value));

    public static implicit operator NonTextTabPayload(ExtensionDiff value) => new(value);
    public NonTextTabPayload(ExtensionWebview value) =>
        this.value = value ?? throw new ArgumentNullException(nameof(value));

    public static implicit operator NonTextTabPayload(ExtensionWebview value) => new(value);
    public object? Value => value;
    public bool HasValue => value is not null;

    public bool TryGetValue(out ImagePreviewDescriptor descriptor)
    {
        if (value is ImagePreviewDescriptor img)
        {
            descriptor = img;
            return true;
        }
        descriptor = null!;
        return false;
    }

    public bool TryGetValue(out BinaryPlaceholderDescriptor descriptor)
    {
        if (value is BinaryPlaceholderDescriptor bin)
        {
            descriptor = bin;
            return true;
        }
        descriptor = null!;
        return false;
    }

    public static implicit operator NonTextTabPayload(ImagePreviewDescriptor value) => new(value);
    public static implicit operator NonTextTabPayload(BinaryPlaceholderDescriptor value) => new(value);
}

internal sealed record ExternalFileConflictInfo(string FilePath, TextFile FreshDisk);

internal sealed record LargeFileWindowState(
    string FilePath,
    LargeFileWindow Window,
    bool IsLoading,
    int LoadGeneration);

internal sealed record ClosedTabHistoryEntry(
    string FilePath,
    IReadOnlyList<ExtensionSelection> Selections,
    int? RevealLineNumber,
    bool WasPinned,
    EditorGroup? PreferredGroup);

/// <summary>
/// Wave 26 daily-driver file lifecycle, workspace FSW auto-refresh, Image/Binary/Large-file viewing,
/// Untitled/SaveAs/Revert/Reopen-Closed tabs, Pin &amp; Preview tabs, resizable primary sidebar sash,
/// and OS external file/folder drag-and-drop coordinator for <see cref="Workbench"/>.
/// </summary>
public sealed partial class Workbench
{
    internal const double DefaultPrimarySidebarWidthPx = 248.0;
    internal const double MinPrimarySidebarWidthPx = 170.0;
    internal const double MaxPrimarySidebarWidthPx = 760.0;

    private const int MaxClosedTabHistoryCount = 32;
    private const int FileHeaderProbeBytes = 16 * 1024;
    private const long SelfSaveWatcherSuppressMs = 900;
    private const long SidebarSashDoubleClickMs = 350;
    private const long TabPromoteDoubleClickMs = 450;

    private static ReadOnlySpan<byte> Utf32BeBom => [0x00, 0x00, 0xFE, 0xFF];
    private static readonly SearchValues<byte> ProbeNulByteSearch = SearchValues.Create([(byte)0]);

    private readonly record struct StandardUtfFastPath;

    [Union]
    private readonly struct FileOpenProbeOutcome : IUnion
    {
        private readonly object? value;

        public FileOpenProbeOutcome(StandardUtfFastPath _) => value = Sentinel;
        public FileOpenProbeOutcome(FileOpenPayload payload) => value = payload ?? throw new ArgumentNullException(nameof(payload));

        private static readonly object Sentinel = new();

        public object? Value => ReferenceEquals(value, Sentinel) ? default(StandardUtfFastPath) : value;
        public bool HasValue => value is not null;

        public bool TryGetValue(out StandardUtfFastPath fastPath)
        {
            fastPath = default;
            return ReferenceEquals(value, Sentinel);
        }

        public bool TryGetValue(out FileOpenPayload payload)
        {
            if (value is FileOpenPayload p)
            {
                payload = p;
                return true;
            }
            payload = null!;
            return false;
        }

        public static implicit operator FileOpenProbeOutcome(StandardUtfFastPath value) => new(value);
        public static implicit operator FileOpenProbeOutcome(FileOpenPayload value) => new(value);
    }

    private long singleReadUtfFastPathCount;
    private long fullInspectReadFallbackCount;

    internal long SingleReadUtfFastPathCountForTesting => Interlocked.Read(ref singleReadUtfFastPathCount);
    internal long FullInspectReadFallbackCountForTesting => Interlocked.Read(ref fullInspectReadFallbackCount);

    private static class TabPinIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" " +
            "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.85\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
            "<path d=\"M12 17v5\"/><path d=\"M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z\"/></svg>");
    }

    private static SvgDocument TabPinIcon => TabPinIconHolder.Value;

    private readonly LocalTextFiles localFileInspector = new();
    private readonly Lock fileWatcherGate = new();
    private WorkspaceFileWatcher? workspaceFileWatcher;
    private string? watchedWorkspaceRootPath;
    private readonly Dictionary<string, long> recentSelfSaveTicks = [with(Documents.PathComparer)];
    private int explorerBackgroundRefreshInFlight;
    private int explorerBackgroundRefreshQueued;

    private readonly HashSet<EditorSession> standaloneLifecycleSessions = [with(ReferenceEqualityComparer.Instance)];
    private readonly Dictionary<long, NonTextTabPayload> nonTextPayloadsBySession = [];
    private readonly Dictionary<long, LargeFileWindowState> chunkedLargeFilesBySession = [];
    private readonly Dictionary<long, ExternalFileConflictInfo> externalFileConflictsBySession = [];
    private readonly Dictionary<long, string> dismissedConflictFingerprints = [];
    private readonly HashSet<long> reloadingFromDiskSessionIds = [];

    private readonly HashSet<string> pinnedTabIds = [with(StringComparer.Ordinal)];
    private readonly Dictionary<EditorGroup, EditorTab> previewTabByGroup = [with(ReferenceEqualityComparer.Instance)];
    private readonly List<ClosedTabHistoryEntry> closedTabHistory = [with(capacity: 16)];
    private int nextUntitledFileIndex;
    private bool suppressClosedTabHistoryRecording;

    private readonly State<long> fileLifecycleRevision = new(0);
    private readonly State<double> primarySidebarWidthPx = new(DefaultPrimarySidebarWidthPx);
    private readonly State<bool> primarySidebarSashDragging = new(false);
    private readonly State<bool> externalFileDropActive = new(false);

    private bool isPrimarySidebarSashPointerActive;
    private long primarySidebarSashPointerId;
    private double primarySidebarSashStartX;
    private double primarySidebarSashStartWidth;
    private long lastPrimarySidebarSashClickTicks;
    private EditorTab? lastClickedTabForPromote;
    private long lastClickedTabForPromoteTicks;

    internal State<long> FileLifecycleRevisionState => fileLifecycleRevision;
    internal State<double> PrimarySidebarWidthPxState => primarySidebarWidthPx;
    internal State<bool> ExternalFileDropActiveState => externalFileDropActive;

    public double PrimarySidebarWidthPx => primarySidebarWidthPx.Peek();
    public int ClosedTabHistoryCount => closedTabHistory.Count;
    public bool IsWorkspaceFileWatcherActive
    {
        get
        {
            lock (fileWatcherGate)
                return workspaceFileWatcher is not null;
        }
    }

    internal Func<string?, Task<string?>>? SaveAsTargetPathOverrideForTesting { get; set; }
    internal Action<string>? OpenInSystemOverrideForTesting { get; set; }

    internal bool CurrentEnablePreview =>
        ConfigurationSnapshot.Get<bool>("workbench.editor.enablePreview", fallback: true);

    private void BumpFileLifecycleRevisionOnUi()
    {
        if (uiDispatcher.CheckAccess())
            fileLifecycleRevision.Value = fileLifecycleRevision.Peek() + 1;
        else if (uiDispatcher.IsAlive)
            Post(() => fileLifecycleRevision.Value = fileLifecycleRevision.Peek() + 1);
    }

    // =========================================================================
    // 1. Workspace FileSystemWatcher Auto-Refresh & External Conflict Handling
    // =========================================================================

    internal void StartWorkspaceFileWatcherOnUi(string workspaceRoot)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(workspaceRoot))
            return;

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }
        catch
        {
            return;
        }

        if (!Directory.Exists(normalized))
            return;

        WorkspaceFileWatcher? oldWatcher = null;
        WorkspaceFileWatcher? newWatcher = null;
        long capturedWorkspaceEpoch = WorkspaceEpoch;
        long capturedUiEpoch = uiDispatcher.CurrentEpoch;

        lock (fileWatcherGate)
        {
            if (workspaceFileWatcher is not null &&
                watchedWorkspaceRootPath is not null &&
                Documents.PathComparer.Equals(watchedWorkspaceRootPath, normalized))
            {
                return;
            }

            oldWatcher = workspaceFileWatcher;
            workspaceFileWatcher = null;
            watchedWorkspaceRootPath = null;

            newWatcher = new WorkspaceFileWatcher(normalized);
            newWatcher.BatchReady += batch =>
            {
                if (IsTeardownStarted || !WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                PostForEpoch(
                    capturedUiEpoch,
                    () => HandleWorkspaceFileWatchBatchOnUi(batch, normalized, capturedWorkspaceEpoch, capturedUiEpoch),
                    DiagnosticCategories.Workspace,
                    "workspace.fsw_batch");
            };

            if (newWatcher.Start())
            {
                workspaceFileWatcher = newWatcher;
                watchedWorkspaceRootPath = normalized;
            }
            else
            {
                try { newWatcher.Dispose(); } catch { }
                newWatcher = null;
            }
        }

        if (oldWatcher is not null)
        {
            try { oldWatcher.Dispose(); } catch { }
        }
    }

    internal void StopWorkspaceFileWatcherOnUi()
    {
        WorkspaceFileWatcher? toDispose;
        lock (fileWatcherGate)
        {
            toDispose = workspaceFileWatcher;
            workspaceFileWatcher = null;
            watchedWorkspaceRootPath = null;
            recentSelfSaveTicks.Clear();
        }

        if (toDispose is not null)
        {
            try { toDispose.Dispose(); } catch { }
        }
    }

    internal void RecordSelfSavedPathForWatcher(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string key;
        try { key = Path.GetFullPath(path); }
        catch { return; }

        long now = Environment.TickCount64;
        lock (fileWatcherGate)
        {
            recentSelfSaveTicks[key] = now;
            if (recentSelfSaveTicks.Count > 64)
            {
                List<string>? stale = null;
                foreach (var kv in recentSelfSaveTicks)
                {
                    if (now - kv.Value > SelfSaveWatcherSuppressMs * 4)
                    {
                        stale ??= [with(capacity: 16)];
                        stale.Add(kv.Key);
                    }
                }
                if (stale is not null)
                {
                    for (int i = 0; i < stale.Count; i++)
                        recentSelfSaveTicks.Remove(stale[i]);
                }
            }
        }
    }

    private bool WasRecentlySavedBySelf(string fullPath)
    {
        long now = Environment.TickCount64;
        lock (fileWatcherGate)
        {
            if (recentSelfSaveTicks.TryGetValue(fullPath, out var savedTick))
            {
                if (now - savedTick <= SelfSaveWatcherSuppressMs)
                    return true;
                recentSelfSaveTicks.Remove(fullPath);
            }
        }
        return false;
    }

    private void HandleWorkspaceFileWatchBatchOnUi(
        WorkspaceFileWatchBatch batch,
        string watchedRoot,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || WorkspaceEpoch != expectedWorkspaceEpoch)
            return;

        var activeRoot = folder.Peek();
        if (string.IsNullOrWhiteSpace(activeRoot) || !Documents.PathComparer.Equals(activeRoot, watchedRoot))
            return;

        if (batch.StructureChanged || batch.Overflowed)
            ScheduleBackgroundExplorerRefreshOnUi(activeRoot, expectedWorkspaceEpoch, expectedUiEpoch);

        if (batch.GitMetadataChanged || batch.StructureChanged || batch.Overflowed)
            TriggerRefreshGitStatus();

        // Check modified open documents for silent clean reload or dirty conflict banner.
        var openTabs = tabs.Peek();
        if (openTabs.Length == 0)
            return;

        HashSet<long>? scheduledSessions = null;
        if (batch.Overflowed)
        {
            for (int i = 0; i < openTabs.Length; i++)
            {
                var session = openTabs[i].Session;
                if (CanReloadSessionFromDiskWatcher(session))
                {
                    scheduledSessions ??= [with(capacity: openTabs.Length)];
                    if (scheduledSessions.Add(session.SessionId))
                        ScheduleDiskReloadCheckForSessionOnUi(session, expectedWorkspaceEpoch, expectedUiEpoch);
                }
            }
            return;
        }

        var modified = batch.ModifiedPaths;
        if (modified.Count == 0)
            return;

        for (int m = 0; m < modified.Count; m++)
        {
            var modifiedPath = modified[m];
            if (string.IsNullOrWhiteSpace(modifiedPath))
                continue;

            string fullModified;
            try { fullModified = Path.GetFullPath(modifiedPath); }
            catch { continue; }

            if (WasRecentlySavedBySelf(fullModified))
                continue;

            for (int i = 0; i < openTabs.Length; i++)
            {
                var session = openTabs[i].Session;
                if (!CanReloadSessionFromDiskWatcher(session))
                    continue;

                string openFull;
                try { openFull = Path.GetFullPath(session.Document.Path); }
                catch { continue; }

                if (!Documents.PathComparer.Equals(openFull, fullModified))
                    continue;

                scheduledSessions ??= [with(capacity: 4)];
                if (scheduledSessions.Add(session.SessionId))
                    ScheduleDiskReloadCheckForSessionOnUi(session, expectedWorkspaceEpoch, expectedUiEpoch);
            }
        }
    }

    private bool CanReloadSessionFromDiskWatcher(EditorSession session) =>
        !session.IsDisposed &&
        !session.Document.IsUntitled &&
        !session.HasPendingSaves &&
        !nonTextPayloadsBySession.ContainsKey(session.SessionId) &&
        !chunkedLargeFilesBySession.ContainsKey(session.SessionId);

    private void ScheduleBackgroundExplorerRefreshOnUi(
        string workspaceRoot,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch)
    {
        if (Interlocked.CompareExchange(ref explorerBackgroundRefreshInFlight, 1, 0) != 0)
        {
            Interlocked.Exchange(ref explorerBackgroundRefreshQueued, 1);
            return;
        }

        var currentExpanded = expanded.Peek();
        List<string> dirsToRefresh = [with(capacity: Math.Max(1, currentExpanded.Count))];
        bool hasRoot = false;
        foreach (var dir in currentExpanded.Keys)
        {
            dirsToRefresh.Add(dir);
            if (Documents.PathComparer.Equals(dir, workspaceRoot))
                hasRoot = true;
        }
        if (!hasRoot)
            dirsToRefresh.Add(workspaceRoot);

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.fsw_refresh_explorer",
            async ct =>
            {
                try
                {
                    var refreshed = await Task.Run(() =>
                    {
                        Dictionary<string, Entry[]> map = [with(dirsToRefresh.Count, Documents.PathComparer)];
                        for (int i = 0; i < dirsToRefresh.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var dir = dirsToRefresh[i];
                            if (Directory.Exists(dir))
                                map[dir] = WorkspaceFiles.Children(dir);
                        }
                        return map;
                    }, ct).ConfigureAwait(false);

                    PostForEpoch(
                        expectedUiEpoch,
                        () =>
                        {
                            if (IsTeardownStarted || !WindowScope.IsActive || WorkspaceEpoch != expectedWorkspaceEpoch)
                                return;

                            var liveExpanded = expanded.Peek();
                            Dictionary<string, Entry[]> merged = [with(liveExpanded.Count + 1, Documents.PathComparer)];
                            foreach (var (dir, existingEntries) in liveExpanded)
                            {
                                if (refreshed.TryGetValue(dir, out var freshEntries))
                                    merged[dir] = freshEntries;
                                else if (Directory.Exists(dir))
                                    merged[dir] = existingEntries;
                            }

                            if (!merged.ContainsKey(workspaceRoot) && refreshed.TryGetValue(workspaceRoot, out var rootEntries))
                                merged[workspaceRoot] = rootEntries;

                            expanded.Value = merged;
                        },
                        DiagnosticCategories.Workspace,
                        "workspace.fsw_refresh_explorer_apply");
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref explorerBackgroundRefreshInFlight, 0);
                    if (Interlocked.Exchange(ref explorerBackgroundRefreshQueued, 0) != 0 &&
                        !IsTeardownStarted && WindowScope.IsActive && uiDispatcher.IsAlive)
                    {
                        PostForEpoch(
                            expectedUiEpoch,
                            () =>
                            {
                                if (WorkspaceEpoch == expectedWorkspaceEpoch && !string.IsNullOrWhiteSpace(folder.Peek()))
                                    ScheduleBackgroundExplorerRefreshOnUi(folder.Peek(), expectedWorkspaceEpoch, expectedUiEpoch);
                            },
                            DiagnosticCategories.Workspace,
                            "workspace.fsw_refresh_explorer_requeue");
                    }
                }
            },
            epoch: expectedWorkspaceEpoch);
    }

    private void ScheduleDiskReloadCheckForSessionOnUi(
        EditorSession session,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch)
    {
        var filePath = session.Document.Path;
        var currentSaved = session.Document.Saved;
        var currentFingerprint = currentSaved.Fingerprint;
        var currentEncoding = currentSaved.Encoding;
        var sessionId = session.SessionId;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.fsw_reload_document",
            async ct =>
            {
                if (!File.Exists(filePath))
                    return;

                TextFile fresh;
                try
                {
                    fresh = await localFileInspector.ReadWithEncodingAsync(filePath, currentEncoding, ct).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        var payload = await localFileInspector.InspectAndReadAsync(filePath, cancellation: ct).ConfigureAwait(false);
                        if (payload is TextPayload tp)
                            fresh = tp.File;
                        else
                            return;
                    }
                    catch
                    {
                        return;
                    }
                }

                if (string.Equals(fresh.Fingerprint, currentFingerprint, StringComparison.Ordinal))
                    return;

                PostForEpoch(
                    expectedUiEpoch,
                    () => ApplyExternalDiskUpdateToSessionOnUi(session, sessionId, fresh, expectedWorkspaceEpoch),
                    DiagnosticCategories.Workspace,
                    "workspace.fsw_reload_document_apply");
            },
            epoch: expectedWorkspaceEpoch);
    }

    private void ApplyExternalDiskUpdateToSessionOnUi(
        EditorSession session,
        long sessionId,
        TextFile freshDisk,
        long expectedWorkspaceEpoch)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || WorkspaceEpoch != expectedWorkspaceEpoch ||
            session.IsDisposed || session.Buffer.IsDisposed || session.HasPendingSaves)
        {
            return;
        }

        if (string.Equals(session.Document.Saved.Fingerprint, freshDisk.Fingerprint, StringComparison.Ordinal))
            return;

        if (!session.Document.Dirty)
        {
            if (session.Document.TryReloadFromDisk(freshDisk))
            {
                ReplaceSessionBufferTextPreservingViewStateOnUi(session, freshDisk.Text, freshDisk.Eol, "workspace.externalReload");
                externalFileConflictsBySession.Remove(sessionId);
                dismissedConflictFingerprints.Remove(sessionId);
                session.Dirty.Value = session.Document.Dirty;
                BumpFileLifecycleRevisionOnUi();
                BumpStatusPickerRevisionOnUi();
            }
            return;
        }

        // Dirty open buffer: preserve user edits and surface a non-blocking external conflict banner.
        if (dismissedConflictFingerprints.TryGetValue(sessionId, out var dismissedFp) &&
            string.Equals(dismissedFp, freshDisk.Fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        externalFileConflictsBySession[sessionId] = new ExternalFileConflictInfo(session.Document.Path, freshDisk);
        BumpFileLifecycleRevisionOnUi();
    }

    internal ExternalFileConflictInfo? GetExternalFileConflictForTabOnUi(EditorTab tab)
    {
        _ = fileLifecycleRevision.Value;
        if (tab is null || tab.Session.IsDisposed)
            return null;
        return externalFileConflictsBySession.TryGetValue(tab.Session.SessionId, out var info) ? info : null;
    }

    internal string? GetLargeFileNoticeForTabOnUi(EditorTab tab)
    {
        if (tab is null || tab.Session.IsDisposed || !tab.Document.IsLargeFileReadOnly)
            return null;
        if (chunkedLargeFilesBySession.ContainsKey(tab.Session.SessionId))
            return L("file.largeChunkedReadOnly");
        return L("file.largeReadOnly");
    }

    internal LargeFileWindowState? GetLargeFileWindowStateForTabOnUi(EditorTab tab)
    {
        _ = fileLifecycleRevision.Value;
        if (tab is null || tab.Session.IsDisposed)
            return null;
        return chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state) ? state : null;
    }

    internal bool TryGetLargeFileWindowStateForSessionOnUi(long sessionId, out LargeFileWindowState state) =>
        chunkedLargeFilesBySession.TryGetValue(sessionId, out state!);

    internal string FormatLargeFileWindowSummaryOnUi(LargeFileWindowState state)
    {
        var window = state.Window;
        var startStr = LargeFileWindowReader.FormatByteSize(window.StartOffset);
        var endStr = LargeFileWindowReader.FormatByteSize(window.EndOffset);
        var totalStr = LargeFileWindowReader.FormatByteSize(window.TotalBytes);
        var pctStr = window.EndPercent.ToString("0.0", CultureInfo.InvariantCulture);
        var summary = L("file.largeChunk.summary", startStr, endStr, totalStr, pctStr);
        return state.IsLoading ? $"{summary} · {L("file.largeChunk.loading")}" : summary;
    }

    internal void TriggerNavigateLargeFileStartOnUi(EditorTab tab) =>
        _ = NavigateLargeFileStartAsync(tab, WindowScope.LifetimeToken);

    internal void TriggerNavigateLargeFilePreviousOnUi(EditorTab tab) =>
        _ = NavigateLargeFilePreviousAsync(tab, WindowScope.LifetimeToken);

    internal void TriggerNavigateLargeFileNextOnUi(EditorTab tab) =>
        _ = NavigateLargeFileNextAsync(tab, WindowScope.LifetimeToken);

    internal void TriggerNavigateLargeFileEndOnUi(EditorTab tab) =>
        _ = NavigateLargeFileEndAsync(tab, WindowScope.LifetimeToken);

    internal void TriggerNavigateLargeFileJumpInputOnUi(EditorTab tab, string? rawInput) =>
        _ = NavigateLargeFileJumpInputAsync(tab, rawInput ?? string.Empty, WindowScope.LifetimeToken);

    internal Task<bool> NavigateLargeFileStartAsync(EditorTab tab, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state))
        {
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: state.Window.DataStartOffset,
            endingAt: false,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> NavigateLargeFilePreviousAsync(EditorTab tab, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state) ||
            !state.Window.HasPrevious)
        {
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: state.Window.StartOffset,
            endingAt: true,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> NavigateLargeFileNextAsync(EditorTab tab, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state) ||
            !state.Window.HasNext)
        {
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: state.Window.EndOffset,
            endingAt: false,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> NavigateLargeFileEndAsync(EditorTab tab, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state))
        {
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: long.MaxValue,
            endingAt: true,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> NavigateLargeFileToOffsetAsync(EditorTab tab, long byteOffset, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state))
        {
            return Task.FromResult(false);
        }

        bool jumpToEnd = byteOffset >= state.Window.TotalBytes && state.Window.TotalBytes > state.Window.DataStartOffset;
        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: Math.Max(state.Window.DataStartOffset, byteOffset),
            endingAt: jumpToEnd,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> NavigateLargeFileJumpInputAsync(EditorTab tab, string rawInput, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state))
        {
            return Task.FromResult(false);
        }

        if (!LargeFileWindowReader.TryParseJumpTarget(
                rawInput.AsSpan(),
                state.Window.TotalBytes,
                state.Window.DataStartOffset,
                out long targetOffset,
                out bool jumpToEnd))
        {
            if (!string.IsNullOrWhiteSpace(rawInput))
            {
                UpdateOnUiOrInline(() => ShowNotificationOnUi(
                    NotificationSeverity.Warning,
                    L("file.largeChunk.invalidJump", rawInput.Trim()),
                    source: L("file.source")));
            }
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: targetOffset,
            endingAt: jumpToEnd,
            explicitEncoding: state.Window.Encoding,
            ct: ct);
    }

    internal Task<bool> ReloadLargeFileTabWithEncodingAsync(
        EditorTab tab,
        Encoding encoding,
        CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed ||
            !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var state))
        {
            return Task.FromResult(false);
        }

        return NavigateLargeFileCoreAsync(
            tab,
            targetOffset: state.Window.StartOffset,
            endingAt: false,
            explicitEncoding: encoding,
            ct: ct);
    }

    private async Task<bool> NavigateLargeFileCoreAsync(
        EditorTab tab,
        long targetOffset,
        bool endingAt,
        Encoding? explicitEncoding,
        CancellationToken ct)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        var startInfo = await InvokeOnUiAsync(() =>
        {
            if (IsTeardownStarted || tab.Session.IsDisposed ||
                !chunkedLargeFilesBySession.TryGetValue(tab.Session.SessionId, out var currentState))
            {
                return (Valid: false, SessionId: 0L, FilePath: string.Empty, WindowBytes: LargeFileWindowReader.DefaultWindowBytes, Generation: 0);
            }

            int nextGen = currentState.LoadGeneration + 1;
            chunkedLargeFilesBySession[tab.Session.SessionId] = currentState with
            {
                IsLoading = true,
                LoadGeneration = nextGen,
            };
            BumpFileLifecycleRevisionOnUi();
            return (
                Valid: true,
                SessionId: tab.Session.SessionId,
                FilePath: currentState.FilePath,
                WindowBytes: currentState.Window.WindowBytes,
                Generation: nextGen);
        }, ct).ConfigureAwait(false);

        if (!startInfo.Valid)
            return false;

        LargeFileWindow nextWindow;
        try
        {
            nextWindow = await Task.Run(
                () => endingAt
                    ? LargeFileWindowReader.ReadWindowEndingAtAsync(
                        startInfo.FilePath,
                        targetOffset,
                        startInfo.WindowBytes,
                        explicitEncoding,
                        ct)
                    : LargeFileWindowReader.ReadWindowFromOffsetAsync(
                        startInfo.FilePath,
                        targetOffset,
                        startInfo.WindowBytes,
                        explicitEncoding,
                        ct),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ClearLargeFileLoadingFlagOnUi(startInfo.SessionId, startInfo.Generation);
            return false;
        }
        catch (Exception ex)
        {
            ClearLargeFileLoadingFlagOnUi(startInfo.SessionId, startInfo.Generation);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Error,
                L("file.largeChunk.loadFailed", ex.Message),
                source: L("file.source")));
            return false;
        }

        return await InvokeOnUiAsync(() =>
        {
            if (IsTeardownStarted || tab.Session.IsDisposed ||
                !chunkedLargeFilesBySession.TryGetValue(startInfo.SessionId, out var latestState) ||
                latestState.LoadGeneration != startInfo.Generation)
            {
                return false;
            }

            chunkedLargeFilesBySession[startInfo.SessionId] = new LargeFileWindowState(
                FilePath: startInfo.FilePath,
                Window: nextWindow,
                IsLoading: false,
                LoadGeneration: startInfo.Generation);

            var nextFile = new TextFile(nextWindow.Text, nextWindow.Encoding, nextWindow.Eol, Fingerprint: string.Empty);
            tab.Session.Document.RevertToDisk(nextFile);
            var disposeOldBuffer = tab.Session.ReplaceReadOnlyBuffer(nextWindow.Text);

            var openTabs = tabs.Peek();
            for (int i = 0; i < openTabs.Length; i++)
            {
                if (ReferenceEquals(openTabs[i].Session, tab.Session))
                    openTabs[i].ResetViewStateForWindowChange();
            }

            sessionEncodingLabelOverrides.Remove(startInfo.SessionId);
            BumpFileLifecycleRevisionOnUi();
            BumpStatusPickerRevisionOnUi();

            // Dispose previous EditorDocument after AwAUI unmounts the prior CodeEditor view.
            Post(disposeOldBuffer);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private void ClearLargeFileLoadingFlagOnUi(long sessionId, int expectedGeneration)
    {
        UpdateOnUiOrInline(() =>
        {
            if (chunkedLargeFilesBySession.TryGetValue(sessionId, out var state) &&
                state.LoadGeneration == expectedGeneration &&
                state.IsLoading)
            {
                chunkedLargeFilesBySession[sessionId] = state with { IsLoading = false };
                BumpFileLifecycleRevisionOnUi();
            }
        });
    }

    internal void ReloadExternalConflictOnUi(EditorTab tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return;

        if (externalFileConflictsBySession.TryGetValue(tab.Session.SessionId, out var conflict))
        {
            ApplyRevertedDiskTextToSessionOnUi(tab.Session, conflict.FreshDisk);
            return;
        }

        _ = RevertActiveTabFromDiskAsync(tab);
    }

    internal void CompareExternalConflictOnUi(EditorTab tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return;

        if (externalFileConflictsBySession.TryGetValue(tab.Session.SessionId, out var conflict))
        {
            tab.Group.Selected.Value = tab;
            current.Value = tab;
            comparison.Value = new(tab, conflict.FreshDisk.Text, Conflict: true);
            extensions.NotifyWorkbenchLayoutChanged();
        }
    }

    internal void DismissExternalConflictOnUi(EditorTab tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return;

        if (externalFileConflictsBySession.Remove(tab.Session.SessionId, out var conflict))
        {
            dismissedConflictFingerprints[tab.Session.SessionId] = conflict.FreshDisk.Fingerprint;
            BumpFileLifecycleRevisionOnUi();
        }
    }

    private void ReplaceSessionBufferTextPreservingViewStateOnUi(
        EditorSession session,
        string newLfText,
        string newEol,
        string source)
    {
        if (session.IsDisposed || session.Buffer.IsDisposed)
            return;

        var openTabs = tabs.Peek();
        List<(EditorTab Tab, EditorViewStateSnapshot State)>? savedStates = null;
        for (int i = 0; i < openTabs.Length; i++)
        {
            if (ReferenceEquals(openTabs[i].Session, session))
            {
                savedStates ??= [with(capacity: 2)];
                savedStates.Add((openTabs[i], openTabs[i].CaptureViewState()));
            }
        }

        var buffer = session.Buffer;
        bool wasReadOnly = buffer.IsReadOnly;
        reloadingFromDiskSessionIds.Add(session.SessionId);
        try
        {
            if (wasReadOnly)
                buffer.IsReadOnly = false;

            int lastLine = Math.Max(1, buffer.LineCount);
            int lastCol = buffer.GetLineContent(lastLine).Length + 1;
            var targetEol = newEol == "\r\n" ? EndOfLineSequence.CRLF : EndOfLineSequence.LF;
            var batch = new EditorDocumentEditBatch(
                buffer.Version,
                [new EditorDocumentEdit(1, 1, lastLine, lastCol, newLfText)])
            {
                UndoStopBefore = true,
                UndoStopAfter = true,
                SetEndOfLine = buffer.EndOfLineSequence != targetEol ? targetEol : null,
                Source = source,
            };
            buffer.ApplyEdits(batch);
        }
        finally
        {
            if (wasReadOnly && !buffer.IsDisposed)
                buffer.IsReadOnly = true;
            reloadingFromDiskSessionIds.Remove(session.SessionId);
        }

        if (savedStates is not null)
        {
            for (int i = 0; i < savedStates.Count; i++)
                savedStates[i].Tab.RestoreViewState(savedStates[i].State);
        }
    }

    internal bool IsSessionReloadingFromDisk(long sessionId) =>
        reloadingFromDiskSessionIds.Contains(sessionId);

    // =========================================================================
    // 2. Non-Text Previews (Image / SVG / Binary) & Large-File / Multi-Encoding Open
    // =========================================================================

    internal bool TryGetNonTextTabPayloadOnUi(EditorTab tab, out NonTextTabPayload payload)
    {
        if (tab is not null && !tab.Session.IsDisposed &&
            nonTextPayloadsBySession.TryGetValue(tab.Session.SessionId, out payload))
        {
            return true;
        }
        payload = default;
        return false;
    }

    internal bool IsStandaloneLifecycleSession(EditorSession session) =>
        standaloneLifecycleSessions.Contains(session);

    internal void DisposeStandaloneLifecycleSessionOnUi(EditorSession session)
    {
        standaloneLifecycleSessions.Remove(session);
        if (nonTextPayloadsBySession.Remove(session.SessionId, out var payload) && payload.Value is ExtensionWebview webview)
            ReleaseWebviewOnUi(webview);
        chunkedLargeFilesBySession.Remove(session.SessionId);
        externalFileConflictsBySession.Remove(session.SessionId);
        dismissedConflictFingerprints.Remove(session.SessionId);
        if (!session.IsDisposed)
            DisposeSession(session);
    }

    internal async Task<EditorTab?> OpenFileWithLifecycleAsync(
        Uri canonicalUri,
        int? viewColumn,
        bool preserveFocus,
        AwA.Code.Core.TextRange? selection,
        bool openAsPreview,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(canonicalUri);
        var registry = EnsureDocumentSessionsInitialized();
        if (registry.IsShuttingDown || IsTeardownStarted)
            return null;

        if (options.Files is not null || !canonicalUri.IsFile)
        {
            return await ShowDocumentFromExtensionCoreAsync(
                canonicalUri,
                viewColumn,
                preserveFocus,
                selection,
                cancellation).ConfigureAwait(false);
        }

        var fullPath = Path.GetFullPath(canonicalUri.LocalPath);
        if (!File.Exists(fullPath))
        {
            return await ShowDocumentFromExtensionCoreAsync(
                canonicalUri,
                viewColumn,
                preserveFocus,
                selection,
                cancellation).ConfigureAwait(false);
        }

        var existingTab = await InvokeOnUiAsync(() =>
        {
            if (registry.IsShuttingDown || IsTeardownStarted)
                return null;
            if (FindOpenSessionByUriCore(canonicalUri) is not { } existing)
                return null;

            var targetGroup = ResolveTargetGroup(viewColumn);
            var shown = ShowSessionInGroupCore(existing, targetGroup, preserveFocus);
            if (!openAsPreview)
                PromotePreviewTabOnUi(shown);
            registry.ReleaseBackgroundLease(canonicalUri);
            if (selection is not null)
            {
                var applied = shown.ApplySelections(
                    [new ExtensionSelection(selection.StartLineNumber, selection.StartColumn, selection.EndLineNumber, selection.EndColumn)],
                    source: "api");
                extensions.NotifyTabSelectionsChanged(shown, applied, "api");
            }
            return shown;
        }, cancellation).ConfigureAwait(false);

        if (existingTab is not null)
            return existingTab;

        var probeOutcome = await ProbeFileOpenRouteAsync(
            fullPath,
            allowImagePreview: selection is null,
            cancellation).ConfigureAwait(false);

        // Use typed union TryGetValue accessors to avoid .NET 11 union pattern-match IL issues in Native AOT (cf. #38, #65).
        if (probeOutcome.TryGetValue(out StandardUtfFastPath _))
        {
            try
            {
                return await ShowDocumentFromExtensionCoreAsync(
                    canonicalUri,
                    viewColumn,
                    preserveFocus,
                    selection,
                    cancellation).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                // Late NUL byte or late non-UTF-8 sequence past the 16 KiB header probe: fall back cleanly.
                Interlocked.Increment(ref fullInspectReadFallbackCount);
                var fallbackPayload = await localFileInspector.InspectAndReadAsync(fullPath, cancellation: cancellation)
                    .ConfigureAwait(false);
                return await ApplyInspectedFilePayloadAsync(
                    registry,
                    canonicalUri,
                    fullPath,
                    fallbackPayload,
                    viewColumn,
                    preserveFocus,
                    selection,
                    openAsPreview,
                    cancellation).ConfigureAwait(false);
            }
        }

        if (probeOutcome.TryGetValue(out FileOpenPayload inspectedPayload))
        {
            return await ApplyInspectedFilePayloadAsync(
                registry,
                canonicalUri,
                fullPath,
                inspectedPayload,
                viewColumn,
                preserveFocus,
                selection,
                openAsPreview,
                cancellation).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<EditorTab?> ApplyInspectedFilePayloadAsync(
        DocumentSessionRegistry registry,
        Uri canonicalUri,
        string fullPath,
        FileOpenPayload payload,
        int? viewColumn,
        bool preserveFocus,
        AwA.Code.Core.TextRange? selection,
        bool openAsPreview,
        CancellationToken cancellation)
    {
        return payload switch
        {
            ImagePayload img when selection is null => await InvokeOnUiAsync(() =>
            {
                if (registry.IsShuttingDown || IsTeardownStarted)
                    return null;
                var descriptor = new ImagePreviewDescriptor(
                    FilePath: fullPath,
                    FileName: Path.GetFileName(fullPath),
                    ByteLength: img.ByteLength,
                    FormatLabel: img.FormatLabel,
                    IsSvg: img.IsSvg,
                    SvgSourceText: img.SvgSourceText);
                var targetGroup = ResolveTargetGroup(viewColumn);
                return AttachNonTextPreviewSessionOnUi(fullPath, descriptor, targetGroup, openAsPreview);
            }, cancellation).ConfigureAwait(false),
            ImagePayload => await ShowDocumentFromExtensionCoreAsync(
                canonicalUri,
                viewColumn,
                preserveFocus,
                selection,
                cancellation).ConfigureAwait(false),
            BinaryPayload bin => await InvokeOnUiAsync(() =>
            {
                if (registry.IsShuttingDown || IsTeardownStarted)
                    return null;
                var descriptor = new BinaryPlaceholderDescriptor(
                    FilePath: fullPath,
                    FileName: Path.GetFileName(fullPath),
                    ByteLength: bin.ByteLength,
                    Reason: bin.Kind is BinaryPayloadKind.Oversize ? L("file.oversizePreview") : L("file.binaryPreview"));
                var targetGroup = ResolveTargetGroup(viewColumn);
                return AttachNonTextPreviewSessionOnUi(fullPath, descriptor, targetGroup, openAsPreview);
            }, cancellation).ConfigureAwait(false),
            TextPayload txt when !txt.IsLargeFileReadOnly && txt.File.Encoding.CodePage is 65001 or 1200 or 1201 =>
                await ShowDocumentFromExtensionCoreAsync(
                    canonicalUri,
                    viewColumn,
                    preserveFocus,
                    selection,
                    cancellation).ConfigureAwait(false),
            TextPayload txt => await InvokeOnUiAsync(() =>
            {
                if (registry.IsShuttingDown || IsTeardownStarted)
                    return null;
                var targetGroup = ResolveTargetGroup(viewColumn);
                var tab = AttachPreloadedFileSessionOnUi(
                    fullPath,
                    txt.File,
                    targetGroup,
                    preserveFocus,
                    isLargeReadOnly: txt.IsLargeFileReadOnly,
                    notice: txt.Notice,
                    openAsPreview: openAsPreview,
                    largeFileWindow: txt.Window);
                if (selection is not null)
                {
                    var applied = tab.ApplySelections(
                        [new ExtensionSelection(selection.StartLineNumber, selection.StartColumn, selection.EndLineNumber, selection.EndColumn)],
                        source: "api");
                    extensions.NotifyTabSelectionsChanged(tab, applied, "api");
                }
                return tab;
            }, cancellation).ConfigureAwait(false),
        };
    }

    internal void OpenDocumentWithLifecycleOnUi(
        string path,
        EditorGroup? explicitGroup = null,
        bool openAsPreview = false,
        bool forceTextSource = false)
    {
        var registry = EnsureDocumentSessionsInitialized();
        if (registry.IsShuttingDown || string.IsNullOrWhiteSpace(path))
            return;

        var group = explicitGroup ?? ResolveTargetGroup(null);
        var fullPath = Path.GetFullPath(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));

        if (!forceTextSource && FindOpenSessionByUriCore(uri) is { } existing)
        {
            var shown = ShowSessionInGroupCore(existing, group);
            if (!openAsPreview)
                PromotePreviewTabOnUi(shown);
            registry.ReleaseBackgroundLease(uri);
            return;
        }

        // Preserve 100% compatibility when a test injects a custom ITextFiles mock or forces text mode.
        if (options.Files is not null || forceTextSource || !File.Exists(fullPath))
        {
            OpenViaStandardRegistryOnUi(uri, group, openAsPreview);
            return;
        }

        Run(
            () => Task.Run(() => ProbeFileOpenRouteAsync(fullPath, allowImagePreview: true, WindowScope.LifetimeToken)),
            probeOutcome =>
            {
                if (registry.IsShuttingDown)
                    return;

                if (probeOutcome.TryGetValue(out StandardUtfFastPath _))
                {
                    OpenViaStandardRegistryOnUi(uri, group, openAsPreview, fallbackInspectPath: fullPath);
                }
                else if (probeOutcome.TryGetValue(out FileOpenPayload payload))
                {
                    ApplyInspectedFilePayloadOnUi(fullPath, uri, payload, group, openAsPreview);
                }
            });
    }

    internal void ApplyInspectedFilePayloadOnUi(
        string fullPath,
        Uri uri,
        FileOpenPayload payload,
        EditorGroup group,
        bool openAsPreview)
    {
        // Exhaustive C# 15 switch on closed record class FileOpenPayload (zero unreachable default arm).
        switch (payload)
        {
            case ImagePayload img:
            {
                var descriptor = new ImagePreviewDescriptor(
                    FilePath: fullPath,
                    FileName: Path.GetFileName(fullPath),
                    ByteLength: img.ByteLength,
                    FormatLabel: img.FormatLabel,
                    IsSvg: img.IsSvg,
                    SvgSourceText: img.SvgSourceText);
                AttachNonTextPreviewSessionOnUi(fullPath, descriptor, group, openAsPreview);
                break;
            }
            case BinaryPayload bin:
            {
                var descriptor = new BinaryPlaceholderDescriptor(
                    FilePath: fullPath,
                    FileName: Path.GetFileName(fullPath),
                    ByteLength: bin.ByteLength,
                    Reason: bin.Kind is BinaryPayloadKind.Oversize ? L("file.oversizePreview") : L("file.binaryPreview"));
                AttachNonTextPreviewSessionOnUi(fullPath, descriptor, group, openAsPreview);
                break;
            }
            case TextPayload txt:
            {
                if (txt.IsLargeFileReadOnly)
                {
                    AttachPreloadedFileSessionOnUi(
                        fullPath,
                        txt.File,
                        group,
                        preserveFocus: false,
                        isLargeReadOnly: true,
                        notice: txt.Notice,
                        openAsPreview: openAsPreview,
                        largeFileWindow: txt.Window);
                }
                else if (txt.File.Encoding.CodePage is 65001 or 1200 or 1201)
                {
                    // Standard UTF-8 / UTF-16 <= 4 MiB: use counted DocumentSessionRegistry lease.
                    OpenViaStandardRegistryOnUi(uri, group, openAsPreview);
                }
                else
                {
                    // Non-UTF code page (GB18030, GBK, Big5, Shift JIS, Windows-1252, ISO-8859-1):
                    // attach preloaded session preserving exact encoding for roundtrip save.
                    AttachPreloadedFileSessionOnUi(
                        fullPath,
                        txt.File,
                        group,
                        preserveFocus: false,
                        isLargeReadOnly: false,
                        notice: null,
                        openAsPreview: openAsPreview);
                }
                break;
            }
        }
    }

    private void OpenViaStandardRegistryOnUi(
        Uri uri,
        EditorGroup group,
        bool openAsPreview,
        string? fallbackInspectPath = null)
    {
        var registry = EnsureDocumentSessionsInitialized();
        if (registry.IsShuttingDown)
            return;

        Run(
            () => Task.Run(() => registry.OpenLeaseAsync(uri, DocumentLeaseKind.View)),
            lease =>
            {
                if (registry.IsShuttingDown || lease.Session.IsDisposed)
                {
                    lease.Release(discard: false);
                    return;
                }

                var attached = AttachLeaseToGroup(lease, group, preserveFocus: false);
                if (openAsPreview)
                    MarkTabAsPreviewAndReplacePriorOnUi(attached, group);
                else
                    PromotePreviewTabOnUi(attached);
                registry.ReleaseBackgroundLease(uri);
            },
            ex =>
            {
                if (ex is InvalidDataException && !string.IsNullOrWhiteSpace(fallbackInspectPath) && !registry.IsShuttingDown)
                {
                    // Late NUL byte or non-UTF-8 encoding past the 16 KiB probe header: inspect once and attach.
                    Interlocked.Increment(ref fullInspectReadFallbackCount);
                    Run(
                        () => Task.Run(() => localFileInspector.InspectAndReadAsync(fallbackInspectPath!, cancellation: WindowScope.LifetimeToken)),
                        fallbackPayload =>
                        {
                            if (!registry.IsShuttingDown)
                                ApplyInspectedFilePayloadOnUi(fallbackInspectPath!, uri, fallbackPayload, group, openAsPreview);
                        });
                    return;
                }
                error.Value = ex.Message;
            });
    }

    /// <summary>
    /// Lightweight single-read router: probes only file size and at most the first 16 KiB header
    /// (zero full-file allocation, zero string decode, zero SHA-256) so standard UTF-8 / UTF-16 files
    /// &lt;= 4 MiB go directly to <c>DocumentSessionRegistry.OpenLeaseAsync</c> for a single disk read.
    /// </summary>
    private async Task<FileOpenProbeOutcome> ProbeFileOpenRouteAsync(
        string fullPath,
        bool allowImagePreview,
        CancellationToken cancellation)
    {
        if (LocalTextFiles.IsImageExtension(fullPath.AsSpan()))
        {
            if (!allowImagePreview)
            {
                Interlocked.Increment(ref singleReadUtfFastPathCount);
                return default(StandardUtfFastPath);
            }

            Interlocked.Increment(ref fullInspectReadFallbackCount);
            return await localFileInspector.InspectAndReadAsync(fullPath, cancellation: cancellation)
                .ConfigureAwait(false);
        }

        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                return default(StandardUtfFastPath);
        }
        catch
        {
            return default(StandardUtfFastPath);
        }

        long fileLength;
        bool needsFullInspect = false;
        BinaryPayload? immediateBinary = null;

        await using (var input = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: FileHeaderProbeBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            fileLength = input.Length;
            if (fileLength == 0)
            {
                Interlocked.Increment(ref singleReadUtfFastPathCount);
                return default(StandardUtfFastPath);
            }

            if (fileLength > LocalTextFiles.MaxBytes)
            {
                needsFullInspect = true;
            }
            else
            {
                int probeLen = (int)Math.Min(fileLength, FileHeaderProbeBytes);
                byte[] rented = ArrayPool<byte>.Shared.Rent(probeLen);
                try
                {
                    int totalRead = 0;
                    while (totalRead < probeLen)
                    {
                        int n = await input.ReadAsync(rented.AsMemory(totalRead, probeLen - totalRead), cancellation)
                            .ConfigureAwait(false);
                        if (n == 0)
                            break;
                        totalRead += n;
                    }

                    ReadOnlySpan<byte> header = rented.AsSpan(0, totalRead);
                    bool truncated = fileLength > totalRead;

                    if (header.StartsWith(Encoding.UTF32.Preamble) || header.StartsWith(Utf32BeBom))
                    {
                        immediateBinary = new BinaryPayload(fullPath, fileLength, L("file.binaryPreview"));
                    }
                    else if (header.StartsWith(TextFileEncodings.Utf16Le.Preamble) ||
                             header.StartsWith(TextFileEncodings.Utf16Be.Preamble))
                    {
                        bool isBigEndian = header.StartsWith(TextFileEncodings.Utf16Be.Preamble);
                        ReadOnlySpan<byte> payload = header[2..];
                        if (ContainsUtf16Nul(payload))
                        {
                            immediateBinary = new BinaryPayload(fullPath, fileLength, L("file.binaryPreview"));
                        }
                        else if (!IsValidUtf16Header(payload, isBigEndian, truncated))
                        {
                            needsFullInspect = true;
                        }
                    }
                    else
                    {
                        ReadOnlySpan<byte> payload = header.StartsWith(TextFileEncodings.Utf8Bom.Preamble)
                            ? header[TextFileEncodings.Utf8Bom.Preamble.Length..]
                            : header;

                        if (payload.IndexOfAny(ProbeNulByteSearch) >= 0)
                        {
                            immediateBinary = new BinaryPayload(fullPath, fileLength, L("file.binaryPreview"));
                        }
                        else
                        {
                            ReadOnlySpan<byte> candidate = truncated
                                ? TrimIncompleteTrailingUtf8Sequence(payload)
                                : payload;
                            if (!Utf8.IsValid(candidate))
                                needsFullInspect = true;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        if (immediateBinary is not null)
            return immediateBinary;

        if (needsFullInspect)
        {
            Interlocked.Increment(ref fullInspectReadFallbackCount);
            return await localFileInspector.InspectAndReadAsync(fullPath, cancellation: cancellation)
                .ConfigureAwait(false);
        }

        Interlocked.Increment(ref singleReadUtfFastPathCount);
        return default(StandardUtfFastPath);
    }

    private static bool ContainsUtf16Nul(ReadOnlySpan<byte> utf16Bytes)
    {
        int evenLength = utf16Bytes.Length & ~1;
        if (evenLength == 0)
            return false;

        return MemoryMarshal.Cast<byte, ushort>(utf16Bytes[..evenLength]).IndexOf((ushort)0) >= 0;
    }

    private static bool IsValidUtf16Header(ReadOnlySpan<byte> payload, bool bigEndian, bool truncated)
    {
        ReadOnlySpan<byte> candidate = payload;
        if (truncated)
        {
            int evenLen = candidate.Length & ~1;
            if (evenLen == 0)
                return true;
            candidate = candidate[..evenLen];

            // Avoid false failure if a surrogate pair was split right at the 16 KiB probe boundary.
            ushort lastUnit = bigEndian
                ? (ushort)((candidate[^2] << 8) | candidate[^1])
                : (ushort)(candidate[^2] | (candidate[^1] << 8));
            if (lastUnit is >= 0xD800 and <= 0xDBFF)
                candidate = candidate[..^2];
        }

        if (candidate.IsEmpty)
            return true;

        try
        {
            var encoding = bigEndian ? TextFileEncodings.Utf16Be : TextFileEncodings.Utf16Le;
            _ = encoding.GetCharCount(candidate);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8Sequence(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty)
            return span;

        int len = span.Length;
        int scan = len - 1;
        int continuations = 0;
        while (scan >= 0 && continuations < 3 && (span[scan] & 0b1100_0000) == 0b1000_0000)
        {
            scan--;
            continuations++;
        }

        if (scan < 0)
            return span;

        byte lead = span[scan];
        int expectedLen =
            (lead & 0b1000_0000) == 0 ? 1 :
            (lead & 0b1110_0000) == 0b1100_0000 ? 2 :
            (lead & 0b1111_0000) == 0b1110_0000 ? 3 :
            (lead & 0b1111_1000) == 0b1111_0000 ? 4 : 0;

        if (expectedLen == 0)
            return span;

        int actualLen = len - scan;
        return actualLen < expectedLen ? span[..scan] : span;
    }

    internal EditorTab AttachPreloadedFileSessionOnUi(
        string fullPath,
        TextFile preloadedFile,
        EditorGroup group,
        bool preserveFocus,
        bool isLargeReadOnly,
        string? notice,
        bool openAsPreview,
        string? languageIdOverride = null,
        LargeFileWindow? largeFileWindow = null)
    {
        var doc = isLargeReadOnly
            ? WorkingCopy.CreateReadOnlyLarge(fullPath, preloadedFile, localFileInspector)
            : WorkingCopy.CreateFromFile(fullPath, preloadedFile, localFileInspector);
        var effectiveLang = isLargeReadOnly ? "plaintext" : languageIdOverride;
        var session = CreateStandaloneSession(doc, effectiveLang);
        if (isLargeReadOnly)
        {
            session.Buffer.IsReadOnly = true;
        }
        if (largeFileWindow is not null)
        {
            chunkedLargeFilesBySession[session.SessionId] = new LargeFileWindowState(
                FilePath: fullPath,
                Window: largeFileWindow,
                IsLoading: false,
                LoadGeneration: 0);
        }

        var tab = new EditorTab(session, group);
        tab.Settings.Value = ResolveEditorSettingsForTab(session.CanonicalUri, tab.Language);
        tab.SelectionsChanged += OnTabSelectionsChanged;
        tabs.Value = [.. tabs.Peek(), tab];

        if (openAsPreview)
            MarkTabAsPreviewAndReplacePriorOnUi(tab, group);

        FocusOrSelectTab(tab, group, preserveFocus);
        BumpFileLifecycleRevisionOnUi();
        BumpStatusPickerRevisionOnUi();
        return tab;
    }

    private EditorTab AttachNonTextPreviewSessionOnUi(
        string fullPath,
        NonTextTabPayload payload,
        EditorGroup group,
        bool openAsPreview,
        bool preserveFocus = false)
    {
        string initialText = payload.Value switch
        {
            ExtensionDiff diff => diff.Modified.Text,
            ImagePreviewDescriptor { IsSvg: true, SvgSourceText: { } source } => source,
            _ => string.Empty,
        };
        var placeholderFile = new TextFile(initialText, TextFileEncodings.Utf8, "\n", string.Empty);
        var doc = WorkingCopy.CreateReadOnlyLarge(fullPath, placeholderFile, localFileInspector);
        var language = payload.Value is ExtensionDiff proposal ? EditorTab.LanguageFor(proposal.Modified.Uri) : "plaintext";
        var session = CreateStandaloneSession(doc, languageIdOverride: language);
        session.Buffer.IsReadOnly = true;
        nonTextPayloadsBySession[session.SessionId] = payload;

        var tab = new EditorTab(session, group);
        tab.Settings.Value = ResolveEditorSettingsForTab(session.CanonicalUri, tab.Language);
        tab.SelectionsChanged += OnTabSelectionsChanged;
        tabs.Value = [.. tabs.Peek(), tab];

        if (openAsPreview)
            MarkTabAsPreviewAndReplacePriorOnUi(tab, group);

        FocusOrSelectTab(tab, group, preserveFocus);
        BumpFileLifecycleRevisionOnUi();
        return tab;
    }

    private EditorSession CreateStandaloneSession(WorkingCopy doc, string? languageIdOverride = null)
    {
        var session = new EditorSession(doc, languageIdOverride);
        session.ContentChanged += OnSessionContentChanged;
        session.Saved += OnSessionSaved;
        standaloneLifecycleSessions.Add(session);
        return session;
    }

    internal void OpenSvgSourceFromPreviewOnUi(EditorTab previewTab)
    {
        if (previewTab is null || previewTab.Session.IsDisposed)
            return;

        var filePath = previewTab.Document.Path;
        var targetGroup = previewTab.Group;
        bool wasPinned = IsTabPinnedOnUi(previewTab);

        suppressClosedTabHistoryRecording = true;
        try
        {
            _ = CloseTabCore(previewTab, discard: true);
        }
        finally
        {
            suppressClosedTabHistoryRecording = false;
        }

        if (!File.Exists(filePath))
            return;

        OpenDocumentWithLifecycleOnUi(filePath, targetGroup, openAsPreview: false, forceTextSource: true);
        if (wasPinned && current.Peek() is { } reopened)
            PinTabOnUi(reopened);
    }

    internal void OpenFileInSystemAppOnUi(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var fullPath = Path.GetFullPath(filePath);
        if (OpenInSystemOverrideForTesting is { } testOverride)
        {
            testOverride(fullPath);
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", fullPath) { UseShellExecute = false });
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", fullPath) { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            ShowNotificationOnUi(NotificationSeverity.Warning, L("file.openSystemFailed", ex.Message), source: L("file.source"));
        }
    }

    // =========================================================================
    // 3. Untitled Files (Ctrl+N), Save As (Ctrl+Shift+S), Revert, Reopen Closed (Ctrl+Shift+T)
    // =========================================================================

    internal EditorTab? CreateNewUntitledFileOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return null;

        int index = Interlocked.Increment(ref nextUntitledFileIndex);
        string displayName = string.Create(CultureInfo.InvariantCulture, $"Untitled-{index}");
        string baseDir = !string.IsNullOrWhiteSpace(folder.Peek())
            ? folder.Peek()
            : Path.Combine(ProfileDirectory, ".untitled");
        string virtualPath = Path.Combine(baseDir, displayName);

        var doc = WorkingCopy.CreateUntitled(virtualPath, displayName, localFileInspector);
        var session = CreateStandaloneSession(doc, languageIdOverride: "plaintext");
        var group = current.Peek()?.Group ?? groups.Peek()[0];

        var tab = new EditorTab(session, group);
        tab.Settings.Value = ResolveEditorSettingsForTab(session.CanonicalUri, tab.Language);
        tab.SelectionsChanged += OnTabSelectionsChanged;
        tabs.Value = [.. tabs.Peek(), tab];

        FocusOrSelectTab(tab, group, preserveFocus: false);
        BumpFileLifecycleRevisionOnUi();
        BumpStatusPickerRevisionOnUi();
        return tab;
    }

    internal async Task<bool> SaveActiveTabAsAsync(EditorTab? explicitTab = null, CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        var captured = await InvokeOnUiAsync(() =>
        {
            var tab = explicitTab ?? current.Peek();
            if (tab is null || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed ||
                nonTextPayloadsBySession.ContainsKey(tab.Session.SessionId) ||
                chunkedLargeFilesBySession.ContainsKey(tab.Session.SessionId))
            {
                return (
                    Valid: false,
                    Tab: (EditorTab?)null,
                    Group: (EditorGroup?)null,
                    CurrentPath: string.Empty,
                    DisplayName: string.Empty,
                    IsUntitled: false,
                    WasPinned: false,
                    Text: string.Empty,
                    Baseline: (TextFile?)null,
                    Eol: "\n",
                    ViewState: (EditorViewStateSnapshot?)null,
                    Storage: (StorageProvider?)null);
            }

            var eol = GetEffectiveTabEolOnUi(tab);
            var text = tab.Session.Buffer.GetText().Replace("\r\n", "\n", StringComparison.Ordinal);
            var baseline = tab.Document.Saved with { Eol = eol };
            return (
                Valid: true,
                Tab: tab,
                Group: tab.Group,
                CurrentPath: tab.Document.Path,
                DisplayName: tab.Document.Name,
                IsUntitled: tab.Document.IsUntitled,
                WasPinned: IsTabPinnedOnUi(tab),
                Text: text,
                Baseline: baseline,
                Eol: eol,
                ViewState: tab.CaptureViewState(),
                Storage: ResolveSupportedStorageProviderOnUi());
        }, ct).ConfigureAwait(false);

        if (!captured.Valid || captured.Tab is null || captured.Baseline is null)
            return false;

        string? destinationPath;
        if (SaveAsTargetPathOverrideForTesting is { } testPicker)
        {
            destinationPath = await testPicker(captured.DisplayName).ConfigureAwait(false);
        }
        else if (captured.Storage is { } storage)
        {
            var suggestedName = captured.IsUntitled ? $"{captured.DisplayName}.txt" : captured.DisplayName;
            var ext = Path.GetExtension(suggestedName).TrimStart('.');
            var pickerOpts = new FilePickerOptions
            {
                Title = L("file.saveAs"),
                SuggestedFileName = suggestedName,
                DefaultExtension = string.IsNullOrWhiteSpace(ext) ? null : ext,
            };
            var picked = await SaveFileDialogOnUiAsync(storage, pickerOpts, ct).ConfigureAwait(false);
            destinationPath = picked?.Path;
        }
        else
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("file.noSaveDialog"),
                source: L("file.source")));
            return false;
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
            return false;

        var fullDest = Path.GetFullPath(destinationPath.Trim());
        RecordSelfSavedPathForWatcher(fullDest);

        TextFile written;
        try
        {
            written = await localFileInspector.WriteNewFileAsync(fullDest, captured.Baseline, captured.Text, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Error,
                L("file.saveAsFailed", ex.Message),
                source: L("file.source")));
            return false;
        }

        RecordSelfSavedPathForWatcher(fullDest);
        var destUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullDest));

        return await InvokeOnUiAsync(() =>
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return false;

            var targetGroup = captured.Group is not null && groups.Peek().Contains(captured.Group)
                ? captured.Group
                : groups.Peek()[0];

            // Close original untitled tab cleanly (discarding virtual draft) so it's replaced by the real file.
            if (captured.IsUntitled && tabs.Peek().Contains(captured.Tab))
            {
                suppressClosedTabHistoryRecording = true;
                try
                {
                    _ = CloseTabCore(captured.Tab, discard: true);
                }
                finally
                {
                    suppressClosedTabHistoryRecording = false;
                }
            }
            else if (!captured.IsUntitled &&
                     Documents.PathComparer.Equals(Path.GetFullPath(captured.CurrentPath), fullDest) &&
                     !captured.Tab.Session.IsDisposed)
            {
                ApplyRevertedDiskTextToSessionOnUi(captured.Tab.Session, written);
                return true;
            }

            if (FindOpenSessionByUriCore(destUri) is { } alreadyOpen)
            {
                var shown = ShowSessionInGroupCore(alreadyOpen, targetGroup);
                ApplyRevertedDiskTextToSessionOnUi(alreadyOpen, written);
                if (captured.WasPinned)
                    PinTabOnUi(shown);
            }
            else if (written.Encoding.CodePage is 65001 or 1200 or 1201)
            {
                OpenDocumentWithLifecycleOnUi(fullDest, targetGroup, openAsPreview: false, forceTextSource: true);
            }
            else
            {
                var attached = AttachPreloadedFileSessionOnUi(
                    fullDest,
                    written,
                    targetGroup,
                    preserveFocus: false,
                    isLargeReadOnly: false,
                    notice: null,
                    openAsPreview: false);
                if (captured.ViewState is not null)
                    attached.RestoreViewState(captured.ViewState);
                if (captured.WasPinned)
                    PinTabOnUi(attached);
            }

            if (IsPathInsideActiveWorkspace(fullDest) && !string.IsNullOrWhiteSpace(folder.Peek()))
                ScheduleBackgroundExplorerRefreshOnUi(folder.Peek(), WorkspaceEpoch, uiDispatcher.CurrentEpoch);

            return true;
        }, ct).ConfigureAwait(false);
    }

    internal async Task<bool> RevertActiveTabFromDiskAsync(EditorTab? explicitTab = null, CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        var info = await InvokeOnUiAsync(() =>
        {
            var tab = explicitTab ?? current.Peek();
            if (tab is null || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            {
                return (
                    Valid: false,
                    IsUntitled: false,
                    IsChunkedLarge: false,
                    Path: string.Empty,
                    Encoding: TextFileEncodings.Utf8,
                    Session: (EditorSession?)null,
                    Tab: (EditorTab?)null,
                    Name: string.Empty);
            }

            return (
                Valid: true,
                IsUntitled: tab.Document.IsUntitled,
                IsChunkedLarge: chunkedLargeFilesBySession.ContainsKey(tab.Session.SessionId),
                Path: tab.Document.Path,
                Encoding: tab.Document.Saved.Encoding,
                Session: tab.Session,
                Tab: tab,
                Name: tab.Document.Name);
        }, ct).ConfigureAwait(false);

        if (!info.Valid || info.Session is null || info.Tab is null)
            return false;

        if (info.IsUntitled || !File.Exists(info.Path))
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("file.revertUnavailable"),
                source: L("file.source")));
            return false;
        }

        if (info.IsChunkedLarge)
            return await ReloadLargeFileTabWithEncodingAsync(info.Tab, info.Encoding, ct).ConfigureAwait(false);

        TextFile freshDisk;
        try
        {
            freshDisk = await localFileInspector.ReadWithEncodingAsync(info.Path, info.Encoding, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Error,
                L("file.revertFailed", ex.Message),
                source: L("file.source")));
            return false;
        }

        return await InvokeOnUiAsync(() =>
        {
            if (IsTeardownStarted || info.Session.IsDisposed || info.Session.Buffer.IsDisposed)
                return false;

            ApplyRevertedDiskTextToSessionOnUi(info.Session, freshDisk);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private void ApplyRevertedDiskTextToSessionOnUi(EditorSession session, TextFile freshDisk)
    {
        session.Document.RevertToDisk(freshDisk);
        ReplaceSessionBufferTextPreservingViewStateOnUi(session, freshDisk.Text, freshDisk.Eol, "workbench.action.files.revert");
        session.Dirty.Value = session.Document.Dirty;
        externalFileConflictsBySession.Remove(session.SessionId);
        dismissedConflictFingerprints.Remove(session.SessionId);
        sessionPreferredEolOverrides.Remove(session.SessionId);
        sessionEncodingLabelOverrides.Remove(session.SessionId);
        if (comparison.Peek()?.Tab.Session == session)
            comparison.Value = null;
        BumpFileLifecycleRevisionOnUi();
        BumpStatusPickerRevisionOnUi();
    }

    internal void OnTabClosingForFileLifecycleOnUi(EditorTab tab)
    {
        if (tab is null)
            return;

        bool wasPinned = pinnedTabIds.Remove(tab.EditorId);
        if (previewTabByGroup.TryGetValue(tab.Group, out var previewTab) && ReferenceEquals(previewTab, tab))
            previewTabByGroup.Remove(tab.Group);

        UnregisterTabElementRefOnUi(tab);

        if (!suppressClosedTabHistoryRecording &&
            !tab.Document.IsUntitled &&
            !string.IsNullOrWhiteSpace(tab.Document.Path) &&
            File.Exists(tab.Document.Path))
        {
            var viewState = tab.CaptureViewState();
            var fullPath = Path.GetFullPath(tab.Document.Path);
            // Deduplicate consecutive identical file entries at top of stack.
            if (closedTabHistory.Count == 0 ||
                !Documents.PathComparer.Equals(closedTabHistory[^1].FilePath, fullPath))
            {
                closedTabHistory.Add(new ClosedTabHistoryEntry(
                    FilePath: fullPath,
                    Selections: viewState.Selections,
                    RevealLineNumber: viewState.RevealLineNumber,
                    WasPinned: wasPinned,
                    PreferredGroup: tab.Group));
                if (closedTabHistory.Count > MaxClosedTabHistoryCount)
                    closedTabHistory.RemoveAt(0);
            }
        }

        if (ReferenceEquals(lastClickedTabForPromote, tab))
            lastClickedTabForPromote = null;

        BumpFileLifecycleRevisionOnUi();
    }

    public bool ReopenLastClosedTabOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        while (closedTabHistory.Count > 0)
        {
            int lastIdx = closedTabHistory.Count - 1;
            var entry = closedTabHistory[lastIdx];
            closedTabHistory.RemoveAt(lastIdx);

            if (!File.Exists(entry.FilePath))
                continue;

            var liveGroups = groups.Peek();
            var targetGroup = entry.PreferredGroup is not null && Array.IndexOf(liveGroups, entry.PreferredGroup) >= 0
                ? entry.PreferredGroup
                : current.Peek()?.Group ?? liveGroups[0];

            var existingSession = FindOpenSessionByUriCore(
                WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(entry.FilePath)));

            if (existingSession is not null)
            {
                var shown = ShowSessionInGroupCore(existingSession, targetGroup);
                if (entry.Selections.Count > 0)
                    shown.ApplySelections(entry.Selections, source: "reopenClosedEditor");
                if (entry.WasPinned)
                    PinTabOnUi(shown);
                return true;
            }

            if (entry.Selections.Count > 0)
            {
                var primary = entry.Selections[0];
                pendingHistoryNavigationTarget = new NavigationHistoryEntry(
                    entry.FilePath,
                    primary.PositionLineNumber,
                    primary.PositionColumn);
            }

            OpenDocumentWithLifecycleOnUi(entry.FilePath, targetGroup, openAsPreview: false);
            if (entry.WasPinned)
            {
                var capturedPath = entry.FilePath;
                Post(() =>
                {
                    var open = tabs.Peek();
                    for (int i = 0; i < open.Length; i++)
                    {
                        if (!open[i].Session.IsDisposed &&
                            Documents.PathComparer.Equals(Path.GetFullPath(open[i].Document.Path), capturedPath))
                        {
                            PinTabOnUi(open[i]);
                            break;
                        }
                    }
                });
            }
            return true;
        }

        return false;
    }

    // =========================================================================
    // 4. Tab Pinning & Preview Tabs (Single-click italic preview, Double-click/Edit promote)
    // =========================================================================

    internal bool IsTabPinnedOnUi(EditorTab tab) =>
        tab is not null && pinnedTabIds.Contains(tab.EditorId);

    partial void QueryTabPinnedForOrderOnUi(EditorTab tab, ref bool isPinned)
    {
        isPinned = pinnedTabIds.Contains(tab.EditorId);
    }

    internal bool IsTabPreviewOnUi(EditorTab tab) =>
        tab is not null &&
        previewTabByGroup.TryGetValue(tab.Group, out var previewTab) &&
        ReferenceEquals(previewTab, tab);

    internal bool PinTabOnUi(EditorTab tab)
    {
        if (tab is null || tab.Session.IsDisposed || Array.IndexOf(tabs.Peek(), tab) < 0)
            return false;

        PromotePreviewTabOnUi(tab);
        if (!pinnedTabIds.Add(tab.EditorId))
            return false;

        EnforcePinnedTabOrderingInGroupOnUi(tab.Group, tab, pinnedNow: true);
        BumpFileLifecycleRevisionOnUi();
        return true;
    }

    internal bool UnpinTabOnUi(EditorTab tab)
    {
        if (tab is null || !pinnedTabIds.Remove(tab.EditorId))
            return false;

        if (!tab.Session.IsDisposed && Array.IndexOf(tabs.Peek(), tab) >= 0)
            EnforcePinnedTabOrderingInGroupOnUi(tab.Group, tab, pinnedNow: false);

        BumpFileLifecycleRevisionOnUi();
        return true;
    }

    internal bool TogglePinTabOnUi(EditorTab tab) =>
        IsTabPinnedOnUi(tab) ? UnpinTabOnUi(tab) : PinTabOnUi(tab);

    internal void PinTargetTabFromCommandOnUi(AwA.Code.Core.Commands.CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab)
            PinTabOnUi(tab);
    }

    internal void UnpinTargetTabFromCommandOnUi(AwA.Code.Core.Commands.CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab)
            UnpinTabOnUi(tab);
    }

    private void EnforcePinnedTabOrderingInGroupOnUi(EditorGroup group, EditorTab changedTab, bool pinnedNow)
    {
        var allTabs = tabs.Peek();
        List<EditorTab> pinned = [with(capacity: allTabs.Length)];
        List<EditorTab> unpinned = [with(capacity: allTabs.Length)];

        for (int i = 0; i < allTabs.Length; i++)
        {
            var t = allTabs[i];
            if (!ReferenceEquals(t.Group, group))
                continue;
            if (ReferenceEquals(t, changedTab))
                continue;

            if (pinnedTabIds.Contains(t.EditorId))
                pinned.Add(t);
            else
                unpinned.Add(t);
        }

        if (pinnedNow)
            pinned.Add(changedTab);
        else
            unpinned.Insert(0, changedTab);

        List<EditorTab> reordered = [with(capacity: pinned.Count + unpinned.Count)];
        for (int i = 0; i < pinned.Count; i++)
            reordered.Add(pinned[i]);
        for (int i = 0; i < unpinned.Count; i++)
            reordered.Add(unpinned[i]);

        var nextTabs = new EditorTab[allTabs.Length];
        int groupCursor = 0;
        bool changed = false;
        for (int i = 0; i < allTabs.Length; i++)
        {
            if (ReferenceEquals(allTabs[i].Group, group))
            {
                var replacement = reordered[groupCursor++];
                nextTabs[i] = replacement;
                if (!ReferenceEquals(replacement, allTabs[i]))
                    changed = true;
            }
            else
            {
                nextTabs[i] = allTabs[i];
            }
        }

        if (changed)
        {
            tabs.Value = nextTabs;
            SyncLayoutTreeWithLegacyGroupsOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
        }
    }

    internal void PromotePreviewTabOnUi(EditorTab? tab)
    {
        if (tab is null)
            return;

        if (previewTabByGroup.TryGetValue(tab.Group, out var currentPreview) && ReferenceEquals(currentPreview, tab))
        {
            previewTabByGroup.Remove(tab.Group);
            BumpFileLifecycleRevisionOnUi();
        }
    }

    internal void PromotePreviewTabsForSessionOnUi(EditorSession session)
    {
        if (previewTabByGroup.Count == 0)
            return;

        List<EditorGroup>? toRemove = null;
        foreach (var (grp, tab) in previewTabByGroup)
        {
            if (ReferenceEquals(tab.Session, session))
            {
                toRemove ??= [with(capacity: 2)];
                toRemove.Add(grp);
            }
        }

        if (toRemove is not null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                previewTabByGroup.Remove(toRemove[i]);
            BumpFileLifecycleRevisionOnUi();
        }
    }

    internal void HandleTabButtonClickOnUi(EditorTab tab)
    {
        long now = Environment.TickCount64;
        bool isDoubleClick = ReferenceEquals(lastClickedTabForPromote, tab) &&
            now - lastClickedTabForPromoteTicks <= TabPromoteDoubleClickMs;
        lastClickedTabForPromote = tab;
        lastClickedTabForPromoteTicks = now;

        if (isDoubleClick && IsTabPreviewOnUi(tab))
            PromotePreviewTabOnUi(tab);

        Activate(tab);
    }

    private void MarkTabAsPreviewAndReplacePriorOnUi(EditorTab newPreviewTab, EditorGroup group)
    {
        if (!CurrentEnablePreview || IsTabPinnedOnUi(newPreviewTab))
            return;

        if (previewTabByGroup.TryGetValue(group, out var previousPreview) &&
            !ReferenceEquals(previousPreview, newPreviewTab) &&
            Array.IndexOf(tabs.Peek(), previousPreview) >= 0 &&
            !IsTabPinnedOnUi(previousPreview) &&
            !previousPreview.Session.IsDisposed &&
            !previousPreview.Document.Dirty)
        {
            previewTabByGroup[group] = newPreviewTab;
            suppressClosedTabHistoryRecording = true;
            try
            {
                _ = CloseTabCore(previousPreview, discard: false);
            }
            finally
            {
                suppressClosedTabHistoryRecording = false;
            }
        }
        else
        {
            previewTabByGroup[group] = newPreviewTab;
        }

        BumpFileLifecycleRevisionOnUi();
    }

    partial void HandleExplorerFileRowClickOnUi(string path, bool isDoubleClick, ref bool handled)
    {
        handled = true;
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (gitDiff.Peek() is not null)
            CloseGitDiff();
        if (GitGraphOpenState.Peek())
            CloseGitGraphOnUi();
        if (KeybindingsEditorTabOpenState.Peek())
            CloseKeybindingsEditorTabOnUi();
        if (SettingsEditorTabOpenState.Peek())
            CloseSettingsEditorTabOnUi();
        if (ExtensionDetailTabOpenState.Peek())
            CloseExtensionDetailTabOnUi();

        bool openAsPreview = !isDoubleClick && CurrentEnablePreview;
        OpenDocumentWithLifecycleOnUi(path, explicitGroup: null, openAsPreview: openAsPreview);
    }

    // =========================================================================
    // 5. Resizable Primary Sidebar Sash (170px .. 560px, default 248px, dbl-click reset)
    // =========================================================================

    partial void QuerySidebarWidthPxOnUi(ref double widthPx)
    {
        widthPx = primarySidebarWidthPx.Value;
    }

    public void SetPrimarySidebarWidthPxOnUi(double widthPx)
    {
        double clamped = Math.Clamp(Math.Round(widthPx), MinPrimarySidebarWidthPx, MaxPrimarySidebarWidthPx);
        if (Math.Abs(primarySidebarWidthPx.Peek() - clamped) >= 0.5)
            primarySidebarWidthPx.Value = clamped;
    }

    public void ResetPrimarySidebarWidthPxOnUi()
    {
        primarySidebarWidthPx.Value = DefaultPrimarySidebarWidthPx;
    }

    internal Node? RenderPrimarySidebarSashOnUi()
    {
        bool sidebarVisible = sidebar.Value is not null || activeCustomActivityContainerId.Value is not null;
        if (!sidebarVisible)
            return null;

        bool dragging = primarySidebarSashDragging.Value;
        var sash = new Div
        {
            Key = "primary-sidebar-sash",
            Class = dragging ? "wb-sidebar-sash wb-sidebar-sash-active" : "wb-sidebar-sash",
            OnPointerDown = OnPrimarySidebarSashPointerDown,
            OnPointerMove = OnPrimarySidebarSashPointerMove,
            OnPointerUp = OnPrimarySidebarSashPointerUp,
            OnPointerCancel = OnPrimarySidebarSashPointerCancel,
        };
        sash.Attributes["data-slot"] = "primary-sidebar-sash";
        sash.Attributes["aria-orientation"] = "vertical";
        sash.Attributes["aria-label"] = L("file.resizeSidebarAria");
        sash.Attributes["title"] = L("file.resizeSidebarTitle");
        return sash;
    }

    private void OnPrimarySidebarSashPointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        e.StopPropagation();
        long now = Environment.TickCount64;
        if (now - lastPrimarySidebarSashClickTicks <= SidebarSashDoubleClickMs)
        {
            lastPrimarySidebarSashClickTicks = 0;
            isPrimarySidebarSashPointerActive = false;
            primarySidebarSashDragging.Value = false;
            ResetPrimarySidebarWidthPxOnUi();
            return;
        }
        lastPrimarySidebarSashClickTicks = now;

        isPrimarySidebarSashPointerActive = true;
        primarySidebarSashPointerId = e.PointerId;
        primarySidebarSashStartX = e.Position.X;
        primarySidebarSashStartWidth = primarySidebarWidthPx.Peek();
        primarySidebarSashDragging.Value = true;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void OnPrimarySidebarSashPointerMove(PointerEvent e)
    {
        if (!isPrimarySidebarSashPointerActive || e.PointerId != primarySidebarSashPointerId)
            return;

        double deltaX = e.Position.X - primarySidebarSashStartX;
        SetPrimarySidebarWidthPxOnUi(primarySidebarSashStartWidth + deltaX);
    }

    private void OnPrimarySidebarSashPointerUp(PointerEvent e)
    {
        if (!isPrimarySidebarSashPointerActive || e.PointerId != primarySidebarSashPointerId)
            return;

        isPrimarySidebarSashPointerActive = false;
        primarySidebarSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private void OnPrimarySidebarSashPointerCancel(PointerEvent e)
    {
        if (!isPrimarySidebarSashPointerActive || e.PointerId != primarySidebarSashPointerId)
            return;

        isPrimarySidebarSashPointerActive = false;
        primarySidebarSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    // =========================================================================
    // 6. OS External File & Folder Drag-and-Drop onto Workbench
    // =========================================================================

    internal void HandleWorkbenchDragEnterOnUi(DragEvent e) =>
        HandleWorkbenchDragOverOnUi(e);

    internal void HandleWorkbenchDragOverOnUi(DragEvent e)
    {
        if (!HasExternalDropPayload(e.Data))
            return;

        e.Effect = (e.AllowedEffects & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy
            : e.AllowedEffects != DragDropEffects.None
                ? e.AllowedEffects
                : DragDropEffects.Copy;

        if (!externalFileDropActive.Peek())
            externalFileDropActive.Value = true;
    }

    internal void HandleWorkbenchDragLeaveOnUi(DragEvent e)
    {
        if (externalFileDropActive.Peek())
            externalFileDropActive.Value = false;
    }

    internal void HandleWorkbenchDropOnUi(DragEvent e)
    {
        if (externalFileDropActive.Peek())
            externalFileDropActive.Value = false;

        if (!HasExternalDropPayload(e.Data))
            return;

        List<string> droppedPaths = [with(capacity: e.Data.Files.Count + e.Data.Uris.Count)];
        for (int i = 0; i < e.Data.Files.Count; i++)
        {
            var p = e.Data.Files[i]?.Path;
            if (!string.IsNullOrWhiteSpace(p))
                droppedPaths.Add(p);
        }

        if (droppedPaths.Count == 0)
        {
            for (int i = 0; i < e.Data.Uris.Count; i++)
            {
                var uri = e.Data.Uris[i];
                if (uri is not null && uri.IsFile && !string.IsNullOrWhiteSpace(uri.LocalPath))
                    droppedPaths.Add(uri.LocalPath);
            }
        }

        if (droppedPaths.Count == 0)
            return;

        e.Effect = DragDropEffects.Copy;
        e.StopPropagation();
        HandleExternalDroppedPathsOnUi(droppedPaths);
    }

    internal bool IsEmptyForExternalWorkspaceOpenOnUi =>
        string.IsNullOrWhiteSpace(folder.Peek()) &&
        CurrentCodeWorkspace is null &&
        tabs.Peek().Length == 0;

    private static List<string> NormalizeExistingExternalFilePaths(IReadOnlyList<string> filePaths)
    {
        List<string> normalized = [with(capacity: filePaths.Count)];
        for (int i = 0; i < filePaths.Count; i++)
        {
            var raw = filePaths[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            try
            {
                var full = Path.GetFullPath(raw.Trim());
                if (File.Exists(full))
                    normalized.Add(full);
            }
            catch
            {
                // Skip malformed paths from external OS payloads.
            }
        }
        return normalized;
    }

    internal void OpenExternalFilesOnUi(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0 || !WindowScope.IsActive || IsTeardownStarted)
            return;

        var normalized = NormalizeExistingExternalFilePaths(filePaths);
        if (normalized.Count == 0)
            return;

        MarkExternalFileActivated();
        DismissFirstRunWelcomeForExternalOpenOnUi();

        DispatchBackgroundUiWork(
            DiagnosticCategories.Workspace,
            "external_activation.open_files",
            ct => OpenExternalFilesCoreAsync(normalized, ct),
            epoch: WindowEpoch);
    }

    internal async Task<int> OpenExternalFilesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        if (filePaths is null || filePaths.Count == 0 || !WindowScope.IsActive || IsTeardownStarted)
            return 0;

        var normalized = NormalizeExistingExternalFilePaths(filePaths);
        if (normalized.Count == 0)
            return 0;

        MarkExternalFileActivated();
        if (uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                DismissFirstRunWelcomeForExternalOpenOnUi();
                return true;
            }, ct).ConfigureAwait(false);
        }

        return await OpenExternalFilesCoreAsync(normalized, ct).ConfigureAwait(false);
    }

    private async Task<int> OpenExternalFilesCoreAsync(IReadOnlyList<string> fullPaths, CancellationToken ct)
    {
        int openedCount = 0;
        for (int i = 0; i < fullPaths.Count; i++)
        {
            if (ct.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted || !uiDispatcher.IsAlive)
                break;

            var full = fullPaths[i];
            Uri canonicalUri;
            try
            {
                canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(full));
            }
            catch
            {
                continue;
            }

            try
            {
                if (openedCount == 0)
                {
                    await InvokeOnUiAsync(() =>
                    {
                        if (gitDiff.Peek() is not null)
                            CloseGitDiff();
                        return true;
                    }, ct).ConfigureAwait(false);
                }

                var openedTab = await OpenFileWithLifecycleAsync(
                    canonicalUri,
                    viewColumn: null,
                    preserveFocus: false,
                    selection: null,
                    openAsPreview: false,
                    cancellation: ct).ConfigureAwait(false);
                if (openedTab is not null)
                    openedCount++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || IsTeardownStarted)
            {
                break;
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Workspace,
                    "external_activation.open_file_failed",
                    ex,
                    WindowId.Value,
                    WindowEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(full));
            }
        }

        return openedCount;
    }

    internal void HandleExternalDroppedPathsOnUi(IReadOnlyList<string> rawPaths)
    {
        if (rawPaths is null || rawPaths.Count == 0 || !WindowScope.IsActive || IsTeardownStarted)
            return;

        if (rawPaths.Count == 1)
        {
            var single = rawPaths[0];
            if (!string.IsNullOrWhiteSpace(single))
            {
                string? full = null;
                try
                {
                    full = Path.GetFullPath(single.Trim());
                }
                catch
                {
                    // Skip malformed dropped paths without throwing on the UI thread.
                }

                if (full is not null)
                {
                    if (Directory.Exists(full))
                    {
                        MarkExternalFileActivated();
                        DismissFirstRunWelcomeForExternalOpenOnUi();
                        SwitchWorkspaceLeaseForFolder(full);
                        LoadWorkspace(full);
                        return;
                    }
                    if (IsCodeWorkspaceFile(full) && File.Exists(full))
                    {
                        MarkExternalFileActivated();
                        DismissFirstRunWelcomeForExternalOpenOnUi();
                        _ = OpenCodeWorkspaceFileAsync(full);
                        return;
                    }
                }
            }
        }

        OpenExternalFilesOnUi(rawPaths);
    }

    private static bool HasExternalDropPayload(DataTransfer data)
    {
        if (data.Files.Count > 0)
            return true;

        for (int i = 0; i < data.Uris.Count; i++)
        {
            if (data.Uris[i]?.IsFile == true)
                return true;
        }

        return false;
    }

    internal Node? RenderExternalFileDropOverlayOnUi()
    {
        if (!externalFileDropActive.Value)
            return null;

        var card = new Div
        {
            Class = "wb-external-drop-card",
            Children =
            [
                Glyph(ArcIcons.FolderOpen, 28),
                new Text(L("file.dropTitle")) { Class = "wb-external-drop-title" },
            ],
        };

        var overlay = new Div
        {
            Key = "external-drop-overlay",
            Class = "wb-external-drop-overlay",
            Children = [card],
        };
        overlay.Attributes["data-slot"] = "external-drop-overlay";
        return overlay;
    }

    // =========================================================================
    // 7. Reset & Teardown Cleanup
    // =========================================================================

    internal void ResetFileLifecycleTransientStateOnUi()
    {
        externalFileDropActive.Value = false;
        isPrimarySidebarSashPointerActive = false;
        primarySidebarSashDragging.Value = false;
    }

    internal void DetachFileLifecycleForTeardown()
    {
        StopWorkspaceFileWatcherOnUi();

        foreach (var session in standaloneLifecycleSessions.ToArray())
        {
            if (!session.IsDisposed)
                DisposeSession(session);
        }
        standaloneLifecycleSessions.Clear();
        nonTextPayloadsBySession.Clear();
        chunkedLargeFilesBySession.Clear();
        externalFileConflictsBySession.Clear();
        dismissedConflictFingerprints.Clear();
        reloadingFromDiskSessionIds.Clear();
        pinnedTabIds.Clear();
        previewTabByGroup.Clear();
        closedTabHistory.Clear();
    }
}
