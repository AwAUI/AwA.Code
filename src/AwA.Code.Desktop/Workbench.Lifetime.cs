using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Recovery;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Foundation;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench : IAsyncDisposable
{
    private readonly Lock teardownLock = new();
    private readonly Lock workspaceSwitchLock = new();
    private readonly Lock recentRecordGate = new();
    private readonly State<CodeWorkspaceDocument?> currentCodeWorkspace = new((CodeWorkspaceDocument?)null);
    private CodeWorkspaceDocument? activeCodeWorkspace;
    private string? lastRecordedRecentWorkspaceKey;
    private int workspaceClosedToEmpty;
    private Task? teardownTask;
    private int resourcesDetached;
    private int uiVisualsDetached;

    internal bool IsWorkspaceExplicitlyClosed =>
        Volatile.Read(ref workspaceClosedToEmpty) != 0 ||
        Volatile.Read(ref activeWorkspaceTarget) is EmptyWorkspaceConfigurationTarget;

    internal State<CodeWorkspaceDocument?> CurrentCodeWorkspaceState => currentCodeWorkspace;
    public CodeWorkspaceDocument? CurrentCodeWorkspace =>
        Volatile.Read(ref activeCodeWorkspace) ?? currentCodeWorkspace.Peek();

    public ApplicationScope ApplicationScope => composition.ApplicationScope;
    public ProfileScope ProfileScope => composition.ProfileScope;
    public WindowScope WindowScope => composition.WindowScope;
    public WorkspaceScope? WorkspaceScope => composition.WorkspaceScope;
    public WindowId WindowId => composition.WindowId;
    public long WindowEpoch => composition.WindowEpoch;
    public long WorkspaceEpoch => composition.WorkspaceEpoch;
    public IUiDispatcherGate UiDispatcher => uiDispatcher;
    public IWindowFoundationContext Foundation => composition;
    public ObservedTaskRunner Tasks => composition.Tasks;
    public IDiagnosticSink Diagnostics => composition.Diagnostics;
    public WindowClosePhase ClosePhase => composition.WindowScope.ClosePhase;
    public bool IsTeardownStarted => Volatile.Read(ref teardownTask) is not null;
    public Task TeardownTask => Volatile.Read(ref teardownTask) ?? composition.WindowScope.DisposalTask;

    /// <summary>
    /// Advances the UI dispatcher epoch, causing any queued or late callbacks bound to a prior epoch
    /// to be dropped cleanly without mutating UI state.
    /// </summary>
    public long AdvanceUiEpoch() => uiDispatcher.AdvanceEpoch();

    /// <summary>
    /// Posts an action to the UI thread if this window is alive and mounted.
    /// </summary>
    private void Post(Action action) =>
        uiDispatcher.TryPost(action);

    /// <summary>
    /// Posts an action to the UI thread only if this window is still alive, mounted, and at <paramref name="expectedEpoch"/>.
    /// </summary>
    internal bool PostForEpoch(long expectedEpoch, Action action, string? category = null, string? operationName = null) =>
        uiDispatcher.TryPost(action, expectedEpoch, category, operationName);

    internal Task<T> InvokeOnUiAsync<T>(Func<T> func, CancellationToken cancellation = default) =>
        uiDispatcher.InvokeAsync(func, expectedEpoch: null, cancellation, DiagnosticCategories.UiDispatcher, "ui.invoke");

    internal Task<T> InvokeOnUiForEpochAsync<T>(
        long expectedEpoch,
        Func<T> func,
        CancellationToken cancellation = default,
        string? category = null,
        string? operationName = null) =>
        uiDispatcher.InvokeAsync(func, expectedEpoch, cancellation, category, operationName);

    internal StorageProvider? StorageProviderOverrideForTesting { get; set; }

    private StorageProvider? ResolveSupportedStorageProviderOnUi()
    {
        var candidate = StorageProviderOverrideForTesting ?? Root?.Platform.Files;
        return candidate is { IsSupported: true } ? candidate : null;
    }

    internal async Task<StorageFile?> SaveFileDialogOnUiAsync(
        StorageProvider storage,
        FilePickerOptions options,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        var dialogTask = uiDispatcher.CheckAccess()
            ? storage.SaveFileAsync(options)
            : await InvokeOnUiAsync(() => storage.SaveFileAsync(options), cancellation).ConfigureAwait(false);
        return await dialogTask.ConfigureAwait(false);
    }

    internal async Task<StorageFile?> OpenFileDialogOnUiAsync(
        StorageProvider storage,
        FilePickerOptions options,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        var dialogTask = uiDispatcher.CheckAccess()
            ? storage.OpenFileAsync(options)
            : await InvokeOnUiAsync(() => storage.OpenFileAsync(options), cancellation).ConfigureAwait(false);
        return await dialogTask.ConfigureAwait(false);
    }

    internal async Task<StorageFolder?> OpenFolderDialogOnUiAsync(
        StorageProvider storage,
        FilePickerOptions options,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(options);
        var dialogTask = uiDispatcher.CheckAccess()
            ? storage.OpenFolderAsync(options)
            : await InvokeOnUiAsync(() => storage.OpenFolderAsync(options), cancellation).ConfigureAwait(false);
        return await dialogTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels any pending window-close confirmation without revoking window resources, commands, or subscriptions.
    /// </summary>
    public bool CancelPendingWindowClose()
    {
        if (prompt.Peek() is { Window: true })
            prompt.Value = null;
        return WindowScope.CancelPendingClose();
    }

    /// <summary>
    /// Runs the full staged close protocol (RequestClose -> Prepare -> Confirm -> Commit -> Dispose).
    /// Cancelling never revokes commands, subscriptions, sessions, or host resources.
    /// </summary>
    public async Task<bool> RequestCloseAsync(
        Func<WindowCloseContext, ValueTask<bool>>? confirmAsync = null,
        bool force = false,
        CancellationToken cancellation = default)
    {
        var committed = await WindowScope.RequestCloseAsync(confirmAsync, force, cancellation).ConfigureAwait(false);
        if (!committed)
            return false;

        DetachAllForTeardown();
        await BeginTeardownAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Parses a VS Code <c>.code-workspace</c> manifest via <see cref="CodeWorkspaceFile.LoadFromFileAsync"/>,
    /// switches this window's active workspace root to its primary folder, records it in
    /// <see cref="RecentWorkspacesStore"/>, and exposes the loaded manifest via <see cref="CurrentCodeWorkspace"/>.
    /// Also cleanly opens a plain directory path when passed directly.
    /// </summary>
    public async Task<CodeWorkspaceDocument?> OpenCodeWorkspaceFileAsync(
        string workspaceFilePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceFilePath);
        ct.ThrowIfCancellationRequested();

        if (IsTeardownStarted || !WindowScope.IsActive)
            return null;

        var fullPath = Path.GetFullPath(workspaceFilePath.Trim());
        if (Directory.Exists(fullPath))
        {
            await SwitchWorkspaceAsync(fullPath, ct).ConfigureAwait(false);
            return null;
        }

        if (!File.Exists(fullPath))
        {
            NotifyCodeWorkspaceWarning(L("lifetime.workspaceFileNotFound", fullPath));
            return null;
        }

        var doc = await CodeWorkspaceFile.LoadFromFileAsync(fullPath, ct).ConfigureAwait(false);
        if (doc.Folders.Count == 0 && doc.Diagnostics.Count > 0)
        {
            NotifyCodeWorkspaceWarning(L("lifetime.workspaceFileParseFailed", doc.Diagnostics[0]));
            return null;
        }

        var primaryFolder = ResolvePrimaryFolderFromCodeWorkspace(doc);
        if (string.IsNullOrWhiteSpace(primaryFolder))
        {
            NotifyCodeWorkspaceWarning(L("lifetime.workspaceFileNoFolders", doc.FilePath));
            return null;
        }

        await SwitchWorkspaceCoreAsync(doc.FilePath, preloadedCodeWorkspace: doc, ct).ConfigureAwait(false);

        if (!ct.IsCancellationRequested && WindowScope.IsActive && !IsTeardownStarted)
        {
            try
            {
                await RecordWorkspaceOrFileOpenedAsync(doc.FilePath, RecentEntryKind.WorkspaceFile, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort recent workspace persistence.
            }
        }

        return doc;
    }

    private void NotifyCodeWorkspaceWarning(string message)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (uiDispatcher.CheckAccess())
            ShowNotificationOnUi(NotificationSeverity.Warning, message, source: L("workbench.workspace"));
        else if (uiDispatcher.IsAlive)
            Post(() => ShowNotificationOnUi(NotificationSeverity.Warning, message, source: L("workbench.workspace")));
    }

    private static string? ResolvePrimaryFolderFromCodeWorkspace(CodeWorkspaceDocument? doc)
    {
        if (doc is null)
            return null;

        for (int i = 0; i < doc.Folders.Count; i++)
        {
            var candidate = doc.Folders[i].ResolvedPath;
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                return Path.TrimEndingDirectorySeparator(candidate);
        }

        var parentDir = Path.GetDirectoryName(doc.FilePath);
        return !string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir)
            ? Path.TrimEndingDirectorySeparator(parentDir)
            : null;
    }

    /// <summary>
    /// Switches this window's active workspace lease atomically, captures the target workspace identity and
    /// UI/workspace epochs BEFORE any async release, invalidates stale in-flight queries/operations,
    /// releases the previous lease, and re-verifies identity and epochs before committing to the UI.
    /// </summary>
    public Task SwitchWorkspaceAsync(string workspaceRootPath) =>
        SwitchWorkspaceAsync(workspaceRootPath, CancellationToken.None);

    public Task SwitchWorkspaceAsync(string workspaceRootPath, CancellationToken cancellation) =>
        SwitchWorkspaceCoreAsync(workspaceRootPath, preloadedCodeWorkspace: null, cancellation);

    private async Task SwitchWorkspaceCoreAsync(
        string workspaceRootPath,
        CodeWorkspaceDocument? preloadedCodeWorkspace,
        CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRootPath);
        cancellation.ThrowIfCancellationRequested();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var fullPath = Path.GetFullPath(workspaceRootPath);
        CodeWorkspaceDocument? parsedCodeWorkspace = preloadedCodeWorkspace;
        string? codeWorkspacePrimaryFolder = null;
        if (IsCodeWorkspaceFile(fullPath) && File.Exists(fullPath))
        {
            parsedCodeWorkspace ??= await CodeWorkspaceFile.LoadFromFileAsync(fullPath, cancellation)
                .ConfigureAwait(false);
            codeWorkspacePrimaryFolder = ResolvePrimaryFolderFromCodeWorkspace(parsedCodeWorkspace);
        }

        var resolvedRoot = !string.IsNullOrWhiteSpace(codeWorkspacePrimaryFolder)
            ? codeWorkspacePrimaryFolder
            : WorkbenchCompositionRoot.ResolveWorkspaceRoot(fullPath);

        WorkspaceRecoverySnapshotInput? outgoingSnapshot = null;
        bool isDifferentWorkspace = false;
        if (!string.IsNullOrWhiteSpace(resolvedRoot))
        {
            if (uiDispatcher.CheckAccess())
            {
                outgoingSnapshot = TryCaptureOutgoingWorkspaceRecoverySnapshotForSwitch(
                    resolvedRoot,
                    onUiThread: true,
                    out isDifferentWorkspace);
            }
            else if (uiDispatcher.IsAlive)
            {
                try
                {
                    var captured = await InvokeOnUiAsync(
                        () =>
                        {
                            var snap = TryCaptureOutgoingWorkspaceRecoverySnapshotForSwitch(
                                resolvedRoot,
                                onUiThread: true,
                                out bool different);
                            return (Snapshot: snap, Different: different);
                        },
                        cancellation).ConfigureAwait(false);
                    outgoingSnapshot = captured.Snapshot;
                    isDifferentWorkspace = captured.Different;
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    // Window unmounted concurrently while capturing outgoing workspace snapshot.
                    return;
                }
            }
            else
            {
                outgoingSnapshot = TryCaptureOutgoingWorkspaceRecoverySnapshotForSwitch(
                    resolvedRoot,
                    onUiThread: false,
                    out isDifferentWorkspace);
            }
        }

        WorkspaceLease? previousLease;
        WorkspaceId? targetWorkspaceId;
        long targetWorkspaceEpoch;
        long targetUiEpoch;

        // Atomically swap lease, advance workspace epoch, advance UI epoch, and cancel active search
        // BEFORE awaiting old lease disposal so concurrent A -> B -> C switches can never let B capture C's epoch.
        lock (workspaceSwitchLock)
        {
            if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                return;

            Volatile.Write(ref workspaceClosedToEmpty, 0);
            var nextLease = ApplicationScope.AcquireWorkspaceLease(resolvedRoot, WindowId.Value);
            (previousLease, targetWorkspaceEpoch, targetWorkspaceId) = WindowScope.SwapWorkspaceLeaseAtomic(nextLease);
            if (targetWorkspaceId is null)
                return;

            targetUiEpoch = uiDispatcher.AdvanceEpoch();
            CancelActiveSearchToken();
        }

        if (previousLease is not null)
        {
            try
            {
                await previousLease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Workspace,
                    "workspace.previous_lease_dispose_failed",
                    ex,
                    WindowId.Value,
                    targetWorkspaceEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(fullPath));
            }
        }

        if (cancellation.IsCancellationRequested ||
            !IsCurrentWorkspaceTransition(targetWorkspaceId.Value, targetWorkspaceEpoch, targetUiEpoch))
        {
            Diagnostics.RecordEvent(
                DiagnosticCategories.Workspace,
                "workspace.switch_dropped_stale",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
                WindowId.Value,
                targetWorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.AnonymizePath(fullPath));
            return;
        }

        // Update layered configuration (including .code-workspace / folder settings & watchers)
        // strictly bound to targetWorkspaceEpoch before applying UI state.
        var updatedConfigSnapshot = await UpdateConfigurationWorkspaceAsync(fullPath, targetWorkspaceEpoch, cancellation)
            .ConfigureAwait(false);

        if (cancellation.IsCancellationRequested ||
            updatedConfigSnapshot is null ||
            !IsCurrentWorkspaceTransition(targetWorkspaceId.Value, targetWorkspaceEpoch, targetUiEpoch))
        {
            Diagnostics.RecordEvent(
                DiagnosticCategories.Workspace,
                "workspace.switch_dropped_stale",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
                WindowId.Value,
                targetWorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.AnonymizePath(fullPath));
            return;
        }

        Volatile.Write(ref activeCodeWorkspace, parsedCodeWorkspace);
        var explorerPath = !string.IsNullOrWhiteSpace(codeWorkspacePrimaryFolder)
            ? codeWorkspacePrimaryFolder
            : ResolveExplorerPathForWorkspace(fullPath, updatedConfigSnapshot);
        NotifyLanguageServicesWorkspaceChanged(targetWorkspaceEpoch);
        OnDebugWorkspaceChanged();
        OnTasksWorkspaceChanged();
        if (outgoingSnapshot is not null)
        {
            await PersistCapturedWorkspaceRecoverySnapshotAsync(outgoingSnapshot, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (cancellation.IsCancellationRequested ||
            !IsCurrentWorkspaceTransition(targetWorkspaceId.Value, targetWorkspaceEpoch, targetUiEpoch))
        {
            Diagnostics.RecordEvent(
                DiagnosticCategories.Workspace,
                "workspace.switch_dropped_stale",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
                WindowId.Value,
                targetWorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.AnonymizePath(fullPath));
            return;
        }

        if (!string.IsNullOrWhiteSpace(resolvedRoot))
            OnLayoutRecoveryWorkspaceChanged(resolvedRoot);
        PostForEpoch(
            targetUiEpoch,
            () =>
            {
                if (cancellation.IsCancellationRequested ||
                    !IsCurrentWorkspaceTransition(targetWorkspaceId.Value, targetWorkspaceEpoch, targetUiEpoch))
                {
                    Diagnostics.RecordEvent(
                        DiagnosticCategories.Workspace,
                        "workspace.switch_dropped_stale",
                        AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
                        WindowId.Value,
                        targetWorkspaceEpoch,
                        anonymousTargetId: DiagnosticSanitizer.AnonymizePath(fullPath));
                    return;
                }

                if (isDifferentWorkspace)
                    CloseTabsForWorkspaceSwitchOnUi();
                ResetTransientWorkspaceUiStateOnUi();
                Volatile.Write(ref activeCodeWorkspace, parsedCodeWorkspace);
                currentCodeWorkspace.Value = parsedCodeWorkspace;
                ResetWorkspaceTrustBannerForSwitchOnUi();
                ApplyConfigurationToUiOnUiThread(updatedConfigSnapshot, change: null, forceApplyWindowGlobals: true);
                RecordWorkspaceOpenedForLifecycle(
                    explorerPath,
                    fullPath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase) ? fullPath : null);
                LoadWorkspace(explorerPath);
            },
            DiagnosticCategories.Workspace,
            "workspace.switch");

        await EvaluateWorkspaceTrustPolicyAfterConfigLoadAsync(
            updatedConfigSnapshot,
            targetWorkspaceEpoch,
            targetUiEpoch,
            isInteractiveFolderSwitch: false,
            cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the currently open folder or multi-root workspace and returns this window to a clean
    /// Empty Workspace / Welcome state. When unsaved dirty documents exist and <paramref name="discardDirty"/>
    /// is <see langword="false"/>, opens the standard save confirmation dialog without silently discarding edits.
    /// </summary>
    public async Task<bool> CloseFolderAsync(bool discardDirty = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        var preCheck = await RunOnUiOrInlineAsync(() =>
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return (CanProceed: false, NeedsConfirmation: false, OutgoingSnapshot: (WorkspaceRecoverySnapshotInput?)null);

            if (!HasOpenWorkspaceForTopMenuOnUi())
                return (CanProceed: false, NeedsConfirmation: false, OutgoingSnapshot: (WorkspaceRecoverySnapshotInput?)null);

            if (busy.Peek() || HasPendingSavesCore())
                return (CanProceed: false, NeedsConfirmation: false, OutgoingSnapshot: (WorkspaceRecoverySnapshotInput?)null);

            var dirty = GetDirtyOpenTabsCore();
            if (!discardDirty && dirty.Length > 0)
            {
                prompt.Value = new CloseRequest(dirty, Window: false, Kind: CloseRequestKind.Folder);
                return (CanProceed: false, NeedsConfirmation: true, OutgoingSnapshot: (WorkspaceRecoverySnapshotInput?)null);
            }

            // Capture outgoing workspace tabs, split layout, cursor state, and chrome BEFORE closing tabs
            // and clearing folder state. When the user explicitly chose "Don't Save" (discardDirty=true),
            // preserve open tab layout without resurrecting discarded dirty drafts on reopen.
            var capturedOutgoing = TryCaptureCurrentWorkspaceRecoverySnapshot(
                onUiThread: true,
                includeDirtyDrafts: !discardDirty);

            CloseTopMenuOnUi();
            CloseManageMenuOnUi();
            CloseEditorContextMenu(restoreFocus: false);
            CloseExplorerOrTabContextMenuOnUi();
            CloseSettingsModalOnUi();
            CloseSettingsEditorTabOnUi();
            CloseKeybindingsEditorTabOnUi();
            CloseGitGraphOnUi();
            CloseExtensionDetailTabOnUi();
            CloseWorkspaceTrustPromptOnUi();
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            if (!CloseAllTabsForCloseFolderOnUi(discardDirty))
                return (CanProceed: false, NeedsConfirmation: prompt.Peek() is not null, OutgoingSnapshot: (WorkspaceRecoverySnapshotInput?)null);

            StopWorkspaceFileWatcherOnUi();
            StopAllAdditionalRootWatchers();

            explorerDrag = default;
            if (explorerDragTargetFolder.Peek() is not null)
                explorerDragTargetFolder.Value = null;
            explorerDropTargetRefs.Clear();
            ClearExplorerFilterOnUi();
            ClearExplorerFileClipboardOnUi();
            if (selectedFileForComparePath.Peek() is not null)
                selectedFileForComparePath.Value = null;

            Volatile.Write(ref activeCodeWorkspace, null);
            currentCodeWorkspace.Value = null;
            folder.Value = string.Empty;
            expanded.Value = new(Documents.PathComparer);
            workspaceRoots.Value = Array.Empty<WorkspaceRootFolder>();
            restrictedBannerDismissed.Value = false;
            workspaceTrustBannerRequested.Value = false;
            InvalidateQuickOpenFileIndex();
            Volatile.Write(ref workspaceClosedToEmpty, 1);

            return (CanProceed: true, NeedsConfirmation: false, OutgoingSnapshot: capturedOutgoing);
        }, cancellation).ConfigureAwait(false);

        if (!preCheck.CanProceed)
            return false;

        if (preCheck.OutgoingSnapshot is not null)
        {
            await PersistCapturedWorkspaceRecoverySnapshotAsync(preCheck.OutgoingSnapshot, cancellation)
                .ConfigureAwait(false);
        }

        lock (recentRecordGate)
            lastRecordedRecentWorkspaceKey = null;

        WorkspaceLease? previousLease;
        WorkspaceId? targetWorkspaceId;
        long targetWorkspaceEpoch;
        long targetUiEpoch;

        lock (workspaceSwitchLock)
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return false;

            Volatile.Write(ref workspaceClosedToEmpty, 1);
            var emptyLease = ApplicationScope.AcquireWorkspaceLease(workspaceRootPath: null, ownerWindowId: WindowId.Value);
            (previousLease, targetWorkspaceEpoch, targetWorkspaceId) = WindowScope.SwapWorkspaceLeaseAtomic(emptyLease);
            if (targetWorkspaceId is null)
                return false;

            targetUiEpoch = uiDispatcher.AdvanceEpoch();
            CancelActiveSearchToken();
        }

        if (previousLease is not null)
        {
            try
            {
                await previousLease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Workspace,
                    "workspace.close_folder_lease_dispose_failed",
                    ex,
                    WindowId.Value,
                    targetWorkspaceEpoch);
            }
        }

        if (cancellation.IsCancellationRequested ||
            IsTeardownStarted ||
            !WindowScope.IsActive ||
            WindowScope.WorkspaceEpoch != targetWorkspaceEpoch ||
            WorkspaceScope?.Id != targetWorkspaceId)
        {
            return false;
        }

        var updatedConfigSnapshot = await UpdateConfigurationWorkspaceAsync(string.Empty, targetWorkspaceEpoch, cancellation)
            .ConfigureAwait(false);

        if (cancellation.IsCancellationRequested ||
            updatedConfigSnapshot is null ||
            IsTeardownStarted ||
            !WindowScope.IsActive ||
            WindowScope.WorkspaceEpoch != targetWorkspaceEpoch ||
            WorkspaceScope?.Id != targetWorkspaceId)
        {
            return false;
        }

        NotifyLanguageServicesWorkspaceChanged(targetWorkspaceEpoch);
        OnDebugWorkspaceChanged();
        OnTasksWorkspaceChanged();
        OnLayoutRecoveryWorkspaceChanged(string.Empty);

        void ApplyEmptyWorkspaceOnUi()
        {
            if (IsTeardownStarted ||
                !WindowScope.IsActive ||
                WindowScope.WorkspaceEpoch != targetWorkspaceEpoch ||
                WorkspaceScope?.Id != targetWorkspaceId)
            {
                return;
            }

            ResetTransientWorkspaceUiStateOnUi();
            CloseWorkspaceTrustPromptOnUi();
            Volatile.Write(ref activeCodeWorkspace, null);
            currentCodeWorkspace.Value = null;
            if (folder.Peek().Length > 0)
                folder.Value = string.Empty;
            if (workspaceRoots.Peek().Count > 0)
                workspaceRoots.Value = Array.Empty<WorkspaceRootFolder>();
            if (expanded.Peek().Count > 0)
                expanded.Value = new(Documents.PathComparer);
            restrictedBannerDismissed.Value = false;
            workspaceTrustBannerRequested.Value = false;
            ApplyConfigurationToUiOnUiThread(updatedConfigSnapshot, change: null, forceApplyWindowGlobals: true);
            workspaceTrustRevision.Value = workspaceTrustRevision.Peek() + 1;
            extensions.NotifyWorkbenchLayoutChanged();
        }

        if (uiDispatcher.IsAlive)
        {
            try
            {
                await InvokeOnUiForEpochAsync(
                    targetUiEpoch,
                    () =>
                    {
                        ApplyEmptyWorkspaceOnUi();
                        return true;
                    },
                    cancellation,
                    DiagnosticCategories.Workspace,
                    "workspace.close_folder").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // Window unmounted or epoch advanced while completing close folder.
            }
        }
        else if (uiDispatcher.CheckAccess() || !IsMounted)
        {
            ApplyEmptyWorkspaceOnUi();
        }

        return true;
    }

    private bool CloseAllTabsForCloseFolderOnUi(bool discardDirty)
    {
        var openTabs = tabs.Peek();
        if (openTabs.Length == 0)
        {
            comparison.Value = null;
            current.Value = null;
            return true;
        }

        if (!discardDirty && GetDirtyOpenTabsCore().Length > 0)
        {
            prompt.Value = new CloseRequest(GetDirtyOpenTabsCore(), Window: false, Kind: CloseRequestKind.Folder);
            return false;
        }

        suppressClosedTabHistoryRecording = true;
        try
        {
            var snapshotGroups = groups.Peek();
            for (int i = snapshotGroups.Length - 1; i >= 0; i--)
            {
                var group = snapshotGroups[i];
                if (groups.Peek().Contains(group) && !CloseGroupNestedOnUi(group, discard: discardDirty))
                    return false;
            }
        }
        finally
        {
            suppressClosedTabHistoryRecording = false;
        }

        if (tabs.Peek().Length == 0)
        {
            comparison.Value = null;
            current.Value = null;
            var remainingGroups = groups.Peek();
            if (remainingGroups.Length > 1)
            {
                var primaryGroup = remainingGroups[0];
                primaryGroup.Selected.Value = null;
                groups.Value = [primaryGroup];
                SyncLayoutTreeWithLegacyGroupsOnUi();
            }
            else if (remainingGroups.Length == 1)
            {
                remainingGroups[0].Selected.Value = null;
            }
        }

        return tabs.Peek().Length == 0;
    }

    /// <summary>
    /// Closes outgoing workspace tabs cleanly on workspace switch after the outgoing workspace's recovery
    /// snapshot (including any dirty Hot Exit drafts) has already been captured, without recording closed-tab
    /// history or discarding the outgoing workspace's saved Hot Exit drafts.
    /// </summary>
    private void CloseTabsForWorkspaceSwitchOnUi()
    {
        var openTabs = tabs.Peek();
        if (openTabs.Length > 0)
        {
            suppressClosedTabHistoryRecording = true;
            try
            {
                List<EditorSession>? unleasedSessions = null;
                for (int i = 0; i < openTabs.Length; i++)
                {
                    var tab = openTabs[i];
                    tab.SelectionsChanged -= OnTabSelectionsChanged;
                    OnTabClosingForFileLifecycleOnUi(tab);
                    if (tab.Lease is { } lease)
                    {
                        lease.Release(discard: true);
                        tab.Lease = null;
                    }
                    else
                    {
                        unleasedSessions ??= [with(capacity: 4)];
                        unleasedSessions.Add(tab.Session);
                    }
                }

                if (unleasedSessions is not null)
                {
                    for (int i = 0; i < unleasedSessions.Count; i++)
                    {
                        var session = unleasedSessions[i];
                        if (session.IsDisposed)
                            continue;
                        if (IsUntitledRecoverySession(session))
                        {
                            DisposeUntitledRecoverySessionOnUi(session);
                        }
                        else if (IsStandaloneLifecycleSession(session))
                        {
                            DisposeStandaloneLifecycleSessionOnUi(session);
                        }
                        else
                        {
                            documents.TryClose(session.Document, discard: true);
                            var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri);
                            if (backgroundSessions.TryGetValue(key, out var bg) && ReferenceEquals(bg, session))
                                backgroundSessions.Remove(key);
                            DisposeSession(session);
                        }
                    }
                }
            }
            finally
            {
                suppressClosedTabHistoryRecording = false;
            }
        }

        tabs.Value = [];
        comparison.Value = null;
        current.Value = null;
        if (gitDiff.Peek() is not null)
            CloseGitDiff();
        if (welcomeTabActive.Peek())
            DeactivateWelcomeTabOnUi();
        if (welcomeDismissedWhenEmpty.Peek())
            welcomeDismissedWhenEmpty.Value = false;

        var remainingGroups = groups.Peek();
        var primaryGroup = remainingGroups.Length > 0 ? remainingGroups[0] : new EditorGroup();
        primaryGroup.Selected.Value = null;
        groups.Value = [primaryGroup];
        ResetLayoutTreeToSingleGroupOnUi(primaryGroup);
    }

    /// <summary>
    /// Starts idempotent, non-blocking off-UI teardown for this window (and its owned ApplicationScope if standalone).
    /// Safe to invoke synchronously from <see cref="OnUnmount"/> or from any non-UI thread without deadlocking or leaking subscriptions/documents.
    /// </summary>
    public Task BeginTeardownAsync()
    {
        DetachAllForTeardown();

        lock (teardownLock)
        {
            if (teardownTask is not null)
                return teardownTask;

            teardownTask = RunTeardownAsync();
            return teardownTask;
        }
    }

    public Task WaitForTeardownAsync(CancellationToken cancellation = default) =>
        BeginTeardownAsync().WaitAsync(cancellation);

    public ValueTask DisposeAsync()
    {
        DetachAllForTeardown();
        return new ValueTask(BeginTeardownAsync());
    }

    private void DetachUiSynchronously() => DetachAllForTeardown();

    /// <summary>
    /// Detaches window/session/search/QuickPick resources safely regardless of whether teardown was triggered
    /// from the UI thread (<see cref="OnUnmount"/>) or from a non-UI thread (<see cref="DisposeAsync"/>).
    /// </summary>
    private void DetachAllForTeardown()
    {
        bool onUiThread = uiDispatcher.CheckAccess();

        // 0. Capture workspace recovery snapshot BEFORE visual resets, UI dispatcher invalidation,
        //    recovery scheduler teardown, or session disposal so open tabs, split layout, cursor/scroll,
        //    chrome, and Hot Exit dirty drafts are flushed cleanly in RunTeardownAsync().
        CaptureRecoverySnapshotForTeardown(onUiThread);

        // 1. UI-thread-only visual state resets (only touch AwAUI State<T> setters when on UI thread).
        if (onUiThread && Interlocked.Exchange(ref uiVisualsDetached, 1) == 0)
        {
            CloseEditorContextMenu(restoreFocus: false);
            CloseExplorerOrTabContextMenuOnUi();
            CloseTopMenuOnUi();
            CloseTerminalContextMenuOnUi();
            CloseManageMenuOnUi();
            CloseNotificationDrawerOnUi();
            CancelAllAutoSaveTimers();
            CloseSettingsModalOnUi();
            CloseKeybindingsEditorTabOnUi();
            CloseGitGraphOnUi();
            CloseHierarchyViewOnUi();
            CloseWorkspaceTrustPromptOnUi();
            CloseVsCodeImportDialogOnUi();
            ClearTransientPreviewColorThemeOnUi();
            if (IsZenModeActive)
                ExitZenModeOnUi();
            CloseGitGutterPeekOnUi(restoreEditorFocus: false);
            CloseGutterBreakpointEditorOnUi(restoreEditorFocus: false);
            ClosePeekViewOnUi(restoreEditorFocus: false);
            DisposeMarkdownPreviewOnUi();
            pendingMiddleClickCloseTab = null;
            CancelAllQuickPicks();
        }

        // 2. Always invalidate UI dispatcher gate FIRST so pending InvokeOnUiAsync waiters unblock immediately.
        uiDispatcher.Invalidate();

        // 3. Thread-safe detachment of window event, search CTS, active QuickPick completion,
        //    configuration subscriptions, tab event subscriptions, and DocumentSessionRegistry / EditorSessions.
        if (Interlocked.Exchange(ref resourcesDetached, 1) != 0)
            return;

        DetachConfigurationSubscriptions();

        var detachedRoot = Interlocked.Exchange(ref attachedUiRoot, null);
        if (detachedRoot is not null)
            detachedRoot.Input.PreviewKeyDown -= OnRootPreviewKeyDown;

        var attachedWindow = Interlocked.Exchange(ref window, null);
        if (attachedWindow is not null)
        {
            attachedWindow.ClosingRequested -= OnClosing;
            DetachWindowChromeEvents(attachedWindow);
        }

        CancelActiveSearchToken();
        CancelAllNotificationAutoDismissTimers();

        // Complete any active QuickPick from host even when invoked off the UI thread.
        quickPick.Peek()?.CancelFromHost();

        DetachLanguageServicesForTeardown();
        DetachDebugServiceOnTeardown();
        DisposeTestingOnTeardown();
        DisposeHierarchyOnTeardown();
        DisposeGitGraphOnTeardown();
        UnregisterMemoryTrimmerOnTeardown();
        DetachTaskServiceOnTeardown();
        DetachLayoutTreeAndRecoveryOnTeardown();
        DetachOpenVsxOnTeardown();
        DetachExtensionUiBridgeOnTeardown();
        DetachExtensionLanguageBridgeOnTeardown();
        DetachExtensionTerminalTestingDebugBridgeOnTeardown();
        StopAllAdditionalRootWatchers();
        DetachFileLifecycleForTeardown();
        DetachAndDisposeSessions();
    }

    private void CancelActiveSearchToken()
    {
        var activeSearch = Interlocked.Exchange(ref search, null);
        if (activeSearch is null)
            return;
        try { activeSearch.Cancel(); } catch { }
        try { activeSearch.Dispose(); } catch { }
    }

    private void ResetTransientWorkspaceUiStateOnUi()
    {
        CancelActiveSearchToken();
        searching.Value = false;
        matches.Value = [];
        lock (navHistoryGate)
        {
            navHistory.Clear();
            navHistoryIndex = -1;
        }
        pendingHistoryNavigationTarget = null;
        pendingMiddleClickCloseTab = null;
        startupReadmeAttempted = false;
        navHistoryRevision.Value = navHistoryRevision.Peek() + 1;
        timelineLoading.Value = false;
        timelineCommitsByHash = new Dictionary<string, AwA.Code.Core.Git.GitCommitSummary>(StringComparer.Ordinal);
        timelineCommits.Value = Array.Empty<AwA.Code.Core.Git.GitCommitSummary>();
        timelineEntries.Value = Array.Empty<UnifiedTimelineEntry>();
        CloseMarkdownPreviewOnUi();
        ResetTestingStateForWorkspaceSwitchOnUi();
        CloseHierarchyViewOnUi();
        CloseGitGraphOnUi();
        CloseGitGutterPeekOnUi(restoreEditorFocus: false);
        CloseGutterBreakpointEditorOnUi(restoreEditorFocus: false);
        ClosePeekViewOnUi(restoreEditorFocus: false);
        ResetFileLifecycleTransientStateOnUi();
        // Any in-flight Run<T> from the previous workspace was invalidated by the UI epoch bump,
        // so clear busy before starting the new workspace load.
        busy.Value = false;
        error.Value = null;
    }

    private bool IsCurrentWorkspaceTransition(WorkspaceId expectedWorkspaceId, long expectedWorkspaceEpoch, long expectedUiEpoch) =>
        uiDispatcher.IsAlive
        && WindowScope.IsActive
        && uiDispatcher.CurrentEpoch == expectedUiEpoch
        && WindowScope.WorkspaceEpoch == expectedWorkspaceEpoch
        && WorkspaceScope?.Id == expectedWorkspaceId;

    private bool IsCurrentWorkspaceAndUi(WorkspaceId? expectedWorkspaceId, long expectedWorkspaceEpoch, long expectedUiEpoch) =>
        uiDispatcher.IsAlive
        && WindowScope.IsActive
        && uiDispatcher.CurrentEpoch == expectedUiEpoch
        && WindowScope.WorkspaceEpoch == expectedWorkspaceEpoch
        && WorkspaceScope?.Id == expectedWorkspaceId;

    private void DetachAndDisposeSessions()
    {
        foreach (var tab in tabs.Peek())
            tab.SelectionsChanged -= OnTabSelectionsChanged;

        DisposeDocumentSessionsCore();
    }

    private async Task RunTeardownAsync()
    {
        var timed = Diagnostics.BeginTimed(DiagnosticCategories.Window, "window.teardown", WindowId.Value, WindowEpoch);
        try
        {
            await FlushCapturedTeardownRecoverySnapshotAsync().ConfigureAwait(false);

            if (composition.OwnsApplicationScope)
            {
                await ApplicationScope.BeginDisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await WindowScope.BeginDisposeAsync().ConfigureAwait(false);
            }

            timed.Complete();
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
        }
    }

    private void SwitchWorkspaceLeaseForFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var fullPath = Path.GetFullPath(path);
        if (!IsCodeWorkspaceFile(fullPath))
        {
            Volatile.Write(ref activeCodeWorkspace, null);
            currentCodeWorkspace.Value = null;
        }
        var resolvedRoot = WorkbenchCompositionRoot.ResolveWorkspaceRoot(fullPath);
        RecordWorkspaceOpenedForLifecycle(
            resolvedRoot,
            fullPath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase) ? fullPath : null);
        if (string.Equals(
            WorkspaceScope?.WorkspaceRootPath,
            resolvedRoot,
            Documents.PathComparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        WorkspaceRecoverySnapshotInput? outgoingSnapshot = null;
        bool isDifferentWorkspace = false;
        if (!string.IsNullOrWhiteSpace(resolvedRoot))
        {
            outgoingSnapshot = TryCaptureOutgoingWorkspaceRecoverySnapshotForSwitch(
                resolvedRoot,
                onUiThread: uiDispatcher.CheckAccess(),
                out isDifferentWorkspace);
            if (isDifferentWorkspace)
            {
                OnLayoutRecoveryWorkspaceChanged(resolvedRoot);
                if (uiDispatcher.CheckAccess())
                    CloseTabsForWorkspaceSwitchOnUi();
                if (outgoingSnapshot is not null)
                    StartBackgroundOutgoingWorkspaceSave(outgoingSnapshot);
            }
        }

        WorkspaceLease? previousLease;
        long nextEpoch;
        lock (workspaceSwitchLock)
        {
            if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                return;

            Volatile.Write(ref workspaceClosedToEmpty, 0);
            var nextLease = ApplicationScope.AcquireWorkspaceLease(resolvedRoot, WindowId.Value);
            (previousLease, nextEpoch, _) = WindowScope.SwapWorkspaceLeaseAtomic(nextLease);
            uiDispatcher.AdvanceEpoch();
            ResetTransientWorkspaceUiStateOnUi();
        }

        if (previousLease is not null)
        {
            Tasks.Run(
                DiagnosticCategories.Workspace,
                "workspace.release_previous_lease",
                async _ => await previousLease.DisposeAsync().ConfigureAwait(false),
                epoch: nextEpoch);
        }

        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.configuration_switch",
            async ct =>
            {
                var updated = await UpdateConfigurationWorkspaceAsync(fullPath, nextEpoch, ct).ConfigureAwait(false);
                if (updated is null || !WindowScope.IsActive || WorkspaceEpoch != nextEpoch)
                    return;
                NotifyLanguageServicesWorkspaceChanged(nextEpoch);
                OnDebugWorkspaceChanged();
                OnTasksWorkspaceChanged();
                if (!string.IsNullOrWhiteSpace(resolvedRoot))
                    OnLayoutRecoveryWorkspaceChanged(resolvedRoot);
                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (WindowScope.IsActive && WorkspaceEpoch == nextEpoch)
                        {
                            ResetWorkspaceTrustBannerForSwitchOnUi(isInteractiveFolderSwitch: true);
                            ApplyConfigurationToUiOnUiThread(updated, change: null, forceApplyWindowGlobals: true);
                        }
                    },
                    DiagnosticCategories.Workspace,
                    "configuration.workspace_switch_apply");

                await EvaluateWorkspaceTrustPolicyAfterConfigLoadAsync(
                    updated,
                    nextEpoch,
                    capturedUiEpoch,
                    isInteractiveFolderSwitch: true,
                    ct).ConfigureAwait(false);
            },
            epoch: nextEpoch);
    }

    internal void RecordWorkspaceOpenedForLifecycle(
        string? workspacePath,
        string? workspaceFilePath = null,
        bool skipIfEmptyDirectory = false)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        string? rawTarget = null;
        RecentEntryKind kind = RecentEntryKind.Folder;

        if (!string.IsNullOrWhiteSpace(workspaceFilePath) &&
            workspaceFilePath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
        {
            rawTarget = workspaceFilePath;
            kind = RecentEntryKind.WorkspaceFile;
        }
        else if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            rawTarget = workspacePath;
            kind = workspacePath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)
                ? RecentEntryKind.WorkspaceFile
                : RecentEntryKind.Folder;
        }

        if (string.IsNullOrWhiteSpace(rawTarget))
            return;

        string canonical;
        try
        {
            canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawTarget.Trim()));
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(canonical))
            return;

        if (skipIfEmptyDirectory && kind == RecentEntryKind.Folder)
        {
            try
            {
                if (!Directory.Exists(canonical) || !Directory.EnumerateFileSystemEntries(canonical).Any())
                    return;
            }
            catch
            {
                return;
            }
        }

        lock (recentRecordGate)
        {
            if (lastRecordedRecentWorkspaceKey is not null &&
                Documents.PathComparer.Equals(lastRecordedRecentWorkspaceKey, canonical))
            {
                return;
            }
            lastRecordedRecentWorkspaceKey = canonical;
        }

        InitializeRecentWorkspaces();
        RecordWorkspaceOrFileOpened(canonical, kind);
    }

    private bool HasDirtyDocuments() =>
        GetDirtyOpenTabsCore().Length > 0;

    private sealed class DirtyDocumentsCloseParticipant(Workbench owner) : IWindowCloseParticipant
    {
        public string ParticipantId => "workbench.dirty_documents";

        public ValueTask<WindowCloseDecision> PrepareCloseAsync(WindowCloseContext context)
        {
            if (context.Force)
                return ValueTask.FromResult(WindowCloseDecision.Proceed);

            if (owner.HasPendingSavesCore())
                return ValueTask.FromResult(WindowCloseDecision.Cancel);

            return ValueTask.FromResult(owner.HasDirtyDocuments()
                ? WindowCloseDecision.NeedsConfirmation
                : WindowCloseDecision.Proceed);
        }

        public void OnCloseCancelled(WindowCloseContext context)
        {
            // Keep all open documents, sessions, tabs, and subscriptions intact.
        }

        public ValueTask OnCloseCommittedAsync(WindowCloseContext context) => ValueTask.CompletedTask;
    }

    // Optional partial hooks implemented by Workbench.LanguageServices.cs (L-track LSP lifecycle).
    partial void InitializeLanguageServices();
    partial void StartLanguageServicesOnMount();
    partial void DetachLanguageServicesForTeardown();
    partial void NotifyLanguageServicesWorkspaceChanged(long workspaceEpoch);
    partial void NotifyLanguageServicesConfigurationOrTrustChanged();
}
