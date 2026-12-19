using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Foundation;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// P15F-KEYBINDINGS-UI-AND-WELCOME-RECENT partial coordinator for <see cref="Workbench"/>:
/// - Persisted Recent Workspaces store backed by <c>&lt;ProfileDirectory&gt;/recent-workspaces.json</c>,
///   reactive UI state, pin/remove/clear actions, and "Open Recent" QuickPick.
/// - Visual Keyboard Shortcuts Editor (<c>⌘K ⌘S</c>) reactive tab state, catalog snapshot, atomic
///   <c>keybindings.json</c> mutations (save/remove/reset), live conflict reporting, and hot-reload into
///   <see cref="CommandService"/>.
/// </summary>
public sealed partial class Workbench
{
    private const int DefaultKeybindingsVisibleLimit = 120;
    private const int QuickPickClearRecentHandle = 900_001;

    // ---- Recent Workspaces state ----
    private readonly Lock recentWorkspacesLock = new();
    private RecentWorkspacesStore? recentWorkspacesStore;
    private int recentWorkspacesDisposed;
    private State<IReadOnlyList<RecentWorkspaceEntry>>? recentWorkspacesState;

    // ---- Visual Keyboard Shortcuts Editor state ----
    private readonly State<bool> keybindingsEditorTabOpen = new(false);
    private readonly State<string> keybindingsSearchQuery = new("");
    private readonly State<int> keybindingsUiRevision = new(0);
    private readonly State<string?> keybindingsEditingCommandId = new((string?)null);
    private readonly State<string> keybindingsCapturedChord = new("");
    private readonly State<string?> keybindingsEditorStatusMessage = new((string?)null);
    private readonly State<bool> keybindingsEditorStatusIsError = new(false);
    private readonly State<int> keybindingsVisibleLimit = new(DefaultKeybindingsVisibleLimit);
    private readonly SemaphoreSlim keybindingsMutationGate = new(1, 1);
    private int keybindingsInitialDiskHydrated;

    // ---- Reactive State Accessors (Wave 15.3 & UI views) ----

    internal State<IReadOnlyList<RecentWorkspaceEntry>> RecentWorkspacesState
    {
        get
        {
            InitializeRecentWorkspaces();
            return recentWorkspacesState!;
        }
    }

    public IReadOnlyList<RecentWorkspaceEntry> RecentWorkspaces =>
        EnsureRecentWorkspacesStore().LoadSnapshot();

    internal State<bool> KeybindingsEditorTabOpenState => keybindingsEditorTabOpen;
    internal State<string> KeybindingsSearchQueryState => keybindingsSearchQuery;
    internal State<int> KeybindingsUiRevisionState => keybindingsUiRevision;
    internal State<long> KeybindingsRevisionState => keybindingsRevision;
    internal State<string?> KeybindingsEditingCommandIdState => keybindingsEditingCommandId;
    internal State<string> KeybindingsCapturedChordState => keybindingsCapturedChord;
    internal State<string?> KeybindingsEditorStatusMessageState => keybindingsEditorStatusMessage;
    internal State<bool> KeybindingsEditorStatusIsErrorState => keybindingsEditorStatusIsError;
    internal State<int> KeybindingsVisibleLimitState => keybindingsVisibleLimit;

    // =========================================================================
    // Recent Workspaces Lifecycle & Actions
    // =========================================================================

    internal void InitializeRecentWorkspaces()
    {
        _ = EnsureRecentWorkspacesStore();
    }

    private RecentWorkspacesStore EnsureRecentWorkspacesStore()
    {
        RecentWorkspacesStore? existing;
        bool created = false;
        lock (recentWorkspacesLock)
        {
            existing = recentWorkspacesStore;
            if (existing is null)
            {
                existing = new RecentWorkspacesStore(ProfileDirectory);
                existing.Changed += OnRecentWorkspacesStoreChanged;
                recentWorkspacesStore = existing;
                recentWorkspacesState ??= new State<IReadOnlyList<RecentWorkspaceEntry>>(existing.LoadSnapshot());
                created = true;
            }
        }

        if (created)
        {
            WindowScope.RegisterCleanup(DisposeRecentWorkspacesOnTeardown, "recent_workspaces_store");
            SyncWindowsJumpList(existing.LoadSnapshot());
        }

        return existing;
    }

    private void OnRecentWorkspacesStoreChanged(IReadOnlyList<RecentWorkspaceEntry> snapshot)
    {
        if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
            return;

        SyncWindowsJumpList(snapshot);
        UpdateOnUiOrInline(() =>
        {
            if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
                state.Value = snapshot;
        });
    }

    private void SyncWindowsJumpList(IReadOnlyList<RecentWorkspaceEntry> snapshot)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (!string.Equals(ProfileDirectory, WorkbenchOptions.DefaultApplicationProfileDirectory, StringComparison.OrdinalIgnoreCase))
            return;

        WindowsJumpListService.ScheduleSync(
            snapshot,
            recentCategoryTitle: L("welcome.recent"),
            newWindowTitle: L("topMenu.file.newWindow"));
    }

    private void DisposeRecentWorkspacesOnTeardown()
    {
        if (Interlocked.Exchange(ref recentWorkspacesDisposed, 1) != 0)
            return;

        RecentWorkspacesStore? storeToDispose;
        lock (recentWorkspacesLock)
        {
            storeToDispose = recentWorkspacesStore;
            recentWorkspacesStore = null;
        }

        if (storeToDispose is not null)
        {
            storeToDispose.Changed -= OnRecentWorkspacesStoreChanged;
            try { storeToDispose.Dispose(); } catch { }
        }
    }

    internal void RecordWorkspaceOrFileOpened(string path, RecentEntryKind kind)
    {
        if (string.IsNullOrWhiteSpace(path) || Volatile.Read(ref recentWorkspacesDisposed) != 0)
            return;

        var store = EnsureRecentWorkspacesStore();
        var capturedPath = path;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "recent.record_opened",
            async ct =>
            {
                if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
                    return;
                try
                {
                    var snapshot = await RecordAndReturnSnapshotAsync(store, capturedPath, kind, ct).ConfigureAwait(false);
                    if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
                        UpdateOnUiOrInline(() => state.Value = snapshot);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        DiagnosticCategories.Workspace,
                        "recent.record_opened.failed",
                        ex,
                        WindowId.Value,
                        WorkspaceEpoch);
                }
            },
            epoch: WindowEpoch);
    }

    internal async Task<RecentWorkspaceEntry> RecordWorkspaceOrFileOpenedAsync(
        string path,
        RecentEntryKind kind,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var store = EnsureRecentWorkspacesStore();
        var entry = await store.RecordOpenedAsync(path, kind, ct).ConfigureAwait(false);
        var snapshot = store.LoadSnapshot();
        if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
            UpdateOnUiOrInline(() => state.Value = snapshot);
        return entry;
    }

    private static async Task<IReadOnlyList<RecentWorkspaceEntry>> RecordAndReturnSnapshotAsync(
        RecentWorkspacesStore store,
        string path,
        RecentEntryKind kind,
        CancellationToken ct)
    {
        await store.RecordOpenedAsync(path, kind, ct).ConfigureAwait(false);
        return store.LoadSnapshot();
    }

    internal void RemoveRecentWorkspaceOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Volatile.Read(ref recentWorkspacesDisposed) != 0)
            return;

        // Also remove from in-session legacy recentFilePaths so WelcomeView drops it cleanly.
        RemoveFromSessionRecentFilePathsOnUi(path);

        var store = EnsureRecentWorkspacesStore();
        var capturedPath = path;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "recent.remove",
            async ct =>
            {
                if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
                    return;
                try
                {
                    await store.RemoveAsync(capturedPath, ct).ConfigureAwait(false);
                    var snapshot = store.LoadSnapshot();
                    if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
                        UpdateOnUiOrInline(() => state.Value = snapshot);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            },
            epoch: WindowEpoch);
    }

    internal void TogglePinRecentWorkspaceOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Volatile.Read(ref recentWorkspacesDisposed) != 0)
            return;

        var store = EnsureRecentWorkspacesStore();
        var capturedPath = path;
        var currentList = store.LoadSnapshot();
        RecentWorkspaceEntry? existing = null;
        string canonical;
        try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(capturedPath.Trim())); }
        catch { canonical = capturedPath.Trim(); }

        for (int i = 0; i < currentList.Count; i++)
        {
            if (Documents.PathComparer.Equals(currentList[i].Path, canonical))
            {
                existing = currentList[i];
                break;
            }
        }

        bool targetPinned = existing is not null ? !existing.IsPinned : true;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "recent.toggle_pin",
            async ct =>
            {
                if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
                    return;
                try
                {
                    if (existing is null)
                    {
                        var inferredKind = Directory.Exists(canonical)
                            ? RecentEntryKind.Folder
                            : canonical.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)
                                ? RecentEntryKind.WorkspaceFile
                                : RecentEntryKind.File;
                        await store.RecordOpenedAsync(canonical, inferredKind, ct).ConfigureAwait(false);
                    }

                    await store.SetPinnedAsync(canonical, targetPinned, ct).ConfigureAwait(false);
                    var snapshot = store.LoadSnapshot();
                    if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
                        UpdateOnUiOrInline(() => state.Value = snapshot);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            },
            epoch: WindowEpoch);
    }

    internal void ClearRecentWorkspacesOnUi() => ClearRecentWorkspacesCoreOnUi(keepPinned: true);

    internal void ClearRecentWorkspacesCoreOnUi(bool keepPinned)
    {
        if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
            return;

        UpdateOnUiOrInline(() => recentFilePaths.Value = Array.Empty<string>());

        var store = EnsureRecentWorkspacesStore();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "recent.clear",
            async ct =>
            {
                if (Volatile.Read(ref recentWorkspacesDisposed) != 0)
                    return;
                try
                {
                    await store.ClearAsync(keepPinned, ct).ConfigureAwait(false);
                    var snapshot = store.LoadSnapshot();
                    if (Volatile.Read(ref recentWorkspacesDisposed) == 0 && recentWorkspacesState is { } state)
                        UpdateOnUiOrInline(() => state.Value = snapshot);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            },
            epoch: WindowEpoch);
    }

    internal void OpenRecentEntryOnUi(RecentWorkspaceEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Path))
            return;

        UpdateOnUiOrInline(() =>
        {
            if (entry.Kind == RecentEntryKind.Folder || Directory.Exists(entry.Path))
            {
                if (!Directory.Exists(entry.Path))
                {
                    ShowNotificationOnUi(
                        NotificationSeverity.Warning,
                        L("recent.folderMissing", entry.Path),
                        source: L("quickOpen.recentlyOpened"));
                    return;
                }

                if (MultiWindowCoordinator?.TryFocusExistingWindowForWorkspace(entry.Path, excludingWorkbench: this) is not null)
                    return;

                SwitchWorkspaceLeaseForFolder(entry.Path);
                LoadWorkspace(entry.Path);
                RecordWorkspaceOrFileOpened(entry.Path, RecentEntryKind.Folder);
                return;
            }

            if (entry.Kind == RecentEntryKind.WorkspaceFile || IsCodeWorkspaceFile(entry.Path))
            {
                if (!File.Exists(entry.Path))
                {
                    ShowNotificationOnUi(
                        NotificationSeverity.Warning,
                        L("recent.fileMissing", entry.Path),
                        source: L("quickOpen.recentlyOpened"));
                    return;
                }

                if (MultiWindowCoordinator?.TryFocusExistingWindowForWorkspace(entry.Path, excludingWorkbench: this) is not null)
                    return;

                _ = OpenCodeWorkspaceFileAsync(entry.Path);
                return;
            }

            if (!File.Exists(entry.Path))
            {
                ShowNotificationOnUi(
                    NotificationSeverity.Warning,
                    L("recent.fileMissing", entry.Path),
                    source: L("quickOpen.recentlyOpened"));
                return;
            }

            if (keybindingsEditorTabOpen.Peek())
                keybindingsEditorTabOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                settingsEditorTabOpen.Value = false;
            if (GitGraphOpenState.Peek())
                CloseGitGraphOnUi();
            if (ExtensionDetailTabOpenState.Peek())
                CloseExtensionDetailTabOnUi();
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            Open(entry.Path);
            RecordWorkspaceOrFileOpened(entry.Path, entry.Kind);
        });
    }

    internal void OpenRecentQuickPickOnUi()
    {
        InitializeRecentWorkspaces();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "recent.open_quickpick",
            async ct => await OpenRecentQuickPickCoreAsync(ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task OpenRecentQuickPickCoreAsync(CancellationToken ct)
    {
        try
        {
            var store = EnsureRecentWorkspacesStore();
            var persisted = store.LoadSnapshot();
            var merged = BuildMergedRecentEntriesForUi(persisted, recentFilePaths.Peek());

            var items = new List<ExtensionQuickPickItem>(merged.Count + 4);
            var entriesByHandle = new Dictionary<int, RecentWorkspaceEntry>(merged.Count);
            int nextHandle = 1;

            bool addedPinnedSep = false;
            bool addedRecentSep = false;

            for (int i = 0; i < merged.Count; i++)
            {
                var entry = merged[i];
                if (entry.IsPinned && !addedPinnedSep)
                {
                    items.Add(new ExtensionQuickPickItem(
                        Handle: -1,
                        Label: L("recent.pinned"),
                        IsSeparator: true));
                    addedPinnedSep = true;
                }
                else if (!entry.IsPinned && !addedRecentSep)
                {
                    items.Add(new ExtensionQuickPickItem(
                        Handle: -2,
                        Label: L("quickOpen.recentlyOpened"),
                        IsSeparator: true));
                    addedRecentSep = true;
                }

                var kindLabel = entry.Kind switch
                {
                    RecentEntryKind.Folder => L("browse.folder"),
                    RecentEntryKind.WorkspaceFile => L("workbench.workspace"),
                    _ => L("file.source"),
                };
                var labelPrefix = entry.IsPinned ? "★ " : string.Empty;
                int handle = nextHandle++;
                entriesByHandle[handle] = entry;
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: labelPrefix + entry.DisplayName,
                    Description: entry.ParentDisplayPath,
                    Detail: kindLabel));
            }

            if (merged.Count > 0)
            {
                items.Add(new ExtensionQuickPickItem(
                    Handle: -3,
                    Label: L("keybindings.actions"),
                    IsSeparator: true));
            }

            items.Add(new ExtensionQuickPickItem(
                Handle: QuickPickClearRecentHandle,
                Label: L("recent.clear"),
                Description: L("recent.clearDescription"),
                AlwaysShow: true));

            var options = new ExtensionQuickPickOptions(
                Title: L("recent.title"),
                PlaceHolder: L("recent.placeholder"),
                MatchOnDescription: true,
                MatchOnDetail: true);

            var pickResult = await ShowQuickPickAsync(
                options,
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pickResult.Accepted || pickResult.SelectedHandle is not { } selectedHandle)
                return;

            if (selectedHandle == QuickPickClearRecentHandle)
            {
                ClearRecentWorkspacesOnUi();
                return;
            }

            if (entriesByHandle.TryGetValue(selectedHandle, out var chosen))
                OpenRecentEntryOnUi(chosen);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "recent.open_quickpick.failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
            UpdateOnUiOrInline(() => error.Value = L("recent.openFailed", ex.Message));
        }
    }

    internal static IReadOnlyList<RecentWorkspaceEntry> BuildMergedRecentEntriesForUi(
        IReadOnlyList<RecentWorkspaceEntry> persisted,
        IReadOnlyList<string> sessionRecentFiles)
    {
        if (sessionRecentFiles.Count == 0)
            return persisted;

        var seen = new HashSet<string>(Documents.PathComparer);
        var merged = new List<RecentWorkspaceEntry>(persisted.Count + sessionRecentFiles.Count);

        for (int i = 0; i < persisted.Count; i++)
        {
            var e = persisted[i];
            if (seen.Add(e.Path))
                merged.Add(e);
        }

        for (int i = 0; i < sessionRecentFiles.Count; i++)
        {
            var raw = sessionRecentFiles[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string canonical;
            try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim())); }
            catch { continue; }

            if (!seen.Add(canonical))
                continue;

            var name = Path.GetFileName(canonical);
            var kind = Directory.Exists(canonical)
                ? RecentEntryKind.Folder
                : canonical.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)
                    ? RecentEntryKind.WorkspaceFile
                    : RecentEntryKind.File;

            merged.Add(new RecentWorkspaceEntry(
                Path: canonical,
                DisplayName: string.IsNullOrEmpty(name) ? canonical : name,
                ParentDisplayPath: RecentWorkspacesStore.FormatDisplayParentPath(canonical),
                Kind: kind,
                LastOpenedUtc: DateTimeOffset.UtcNow,
                IsPinned: false));
        }

        return merged;
    }

    private void RemoveFromSessionRecentFilePathsOnUi(string path)
    {
        UpdateOnUiOrInline(() =>
        {
            var current = recentFilePaths.Peek();
            if (current.Count == 0)
                return;

            string canonical;
            try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
            catch { canonical = path.Trim(); }

            var updated = new List<string>(current.Count);
            bool removedAny = false;
            for (int i = 0; i < current.Count; i++)
            {
                string itemCanonical;
                try { itemCanonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current[i].Trim())); }
                catch { itemCanonical = current[i]; }

                if (Documents.PathComparer.Equals(itemCanonical, canonical))
                {
                    removedAny = true;
                    continue;
                }
                updated.Add(current[i]);
            }

            if (removedAny)
                recentFilePaths.Value = updated;
        });
    }

    // =========================================================================
    // Visual Keyboard Shortcuts Editor (⌘K ⌘S) State, Hooks & Mutations
    // =========================================================================

    internal void OpenKeybindingsEditorTabOnUi(string? initialQuery = null)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();

        UpdateOnUiOrInline(() =>
        {
            CloseManageMenuOnUi();
            CloseEditorContextMenu(restoreFocus: false);
            CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: false);
            if (settingsModalOpen.Peek())
                settingsModalOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                settingsEditorTabOpen.Value = false;
            if (GitGraphOpenState.Peek())
                CloseGitGraphOnUi();
            if (ExtensionDetailTabOpenState.Peek())
                CloseExtensionDetailTabOnUi();
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            if (initialQuery is not null)
                keybindingsSearchQuery.Value = initialQuery;

            keybindingsEditingCommandId.Value = null;
            keybindingsCapturedChord.Value = string.Empty;
            keybindingsEditorStatusMessage.Value = null;
            keybindingsEditorStatusIsError.Value = false;
            keybindingsVisibleLimit.Value = DefaultKeybindingsVisibleLimit;
            keybindingsEditorTabOpen.Value = true;
            keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1;
        });
    }

    internal void CloseKeybindingsEditorTabOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsEditingCommandId.Value = null;
            keybindingsCapturedChord.Value = string.Empty;
            keybindingsEditorTabOpen.Value = false;
        });
    }

    internal Node RenderKeybindingsEditorPageOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();
        return new KeybindingsEditorView(this) { Key = "keybindings-editor-page" };
    }

    internal Node BuildKeybindingsEditorTabHostOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();

        var tabItems = new NodeList();
        var openTabs = tabs.Value;
        for (int i = 0; i < openTabs.Length; i++)
        {
            var openTab = openTabs[i];
            var name = openTab.Document.Name;
            var btn = ActionButton(
                name,
                "wb-tab-name",
                () =>
                {
                    CloseKeybindingsEditorTabOnUi();
                    Activate(openTab);
                },
                FileIcon(name),
                new Text(name) { Class = "wb-truncate" });
            tabItems.Add(new Div
            {
                Key = $"keybindings-host-code-tab:{openTab.EditorId}",
                Class = "wb-tab",
                Children = [btn],
            });
        }

        var kbTabTitle = L("topMenu.file.keybindings");
        var kbTabLabel = ActionButton(
            kbTabTitle,
            "wb-tab-name",
            () => { },
            Glyph(ArcIcons.Keyboard, 14),
            new Text(kbTabTitle) { Class = "wb-truncate" });
        var kbTabClose = ActionButton(
            L("keybindings.closeTab"),
            "wb-close",
            CloseKeybindingsEditorTabOnUi,
            Glyph(ArcIcons.X, 14));
        kbTabClose.Attributes["data-slot"] = "keybindings-editor-tab-close";

        var kbTabNode = new Div
        {
            Key = "keybindings-editor-tab",
            Class = "wb-tab wb-active",
            Children = [kbTabLabel, kbTabClose],
        };
        kbTabNode.Attributes["data-slot"] = "keybindings-editor-tab";
        tabItems.Add(kbTabNode);

        var openJsonBtn = ActionButton(
            L("keybindings.openJsonTab"),
            "wb-tool",
            OpenKeybindingsJsonFileOnUi,
            Glyph(ArcIcons.FileCode, 14));
        openJsonBtn.Attributes["data-slot"] = "keybindings-tab-open-json";

        var strip = new Div
        {
            Class = "wb-strip",
            Children =
            [
                new Div { Class = "wb-tabs", Children = tabItems },
                new Div { Class = "wb-actions", Children = [openJsonBtn] },
            ],
        };
        strip.Attributes["data-slot"] = "keybindings-editor-tab-strip";

        var pageWrap = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow:hidden;",
            Children = [RenderKeybindingsEditorPageOnUi()],
        };

        var host = new Div
        {
            Key = "keybindings-editor-tab-host",
            Class = "wb-editor-stage wb-keybindings-editor-tab-host",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow:hidden;background:#1f1f1f;",
            Children = [strip, pageWrap],
        };
        host.Attributes["data-slot"] = "keybindings-editor-tab-host";
        return host;
    }

    internal void OpenKeybindingsJsonFileOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsEditingCommandId.Value = null;
            keybindingsCapturedChord.Value = string.Empty;
            keybindingsEditorTabOpen.Value = false;
        });
        OpenKeybindingsJsonInEditorOnUi();
    }

    internal IReadOnlyList<KeybindingCatalogEntry> BuildKeybindingsCatalogSnapshot()
    {
        EnsureUserKeybindingsHydratedOnce();
        var svc = CommandService;
        svc.SyncContributions();
        return UserKeybindingsEditorService.BuildCatalog(svc.Commands, svc.Keybindings);
    }

    internal async Task<KeybindingMutationResult> SaveUserKeybindingAsync(
        string commandId,
        string keyChord,
        string? when,
        string? defaultKeyToSuppress,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();

        await keybindingsMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var platform = CommandService.Keybindings.HostPlatform;
            var result = await UserKeybindingsEditorService.SetKeybindingAsync(
                UserKeybindingsFilePath,
                commandId,
                keyChord,
                when,
                defaultKeyToSuppress,
                platform,
                ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                SetKeybindingsEditorStatusSafe(result.ErrorMessage ?? L("keybindings.saveFailed"), isError: true);
                return result;
            }

            await ReloadAndSyncUserKeybindingsAfterMutationAsync(ct).ConfigureAwait(false);

            var updatedCatalog = BuildKeybindingsCatalogSnapshot();
            var conflicts = UserKeybindingsEditorService.FindConflicts(
                updatedCatalog,
                result.NormalizedKey ?? keyChord,
                excludeCommandId: commandId,
                platform: platform);

            var displayKey = result.NormalizedKey ?? keyChord.Trim();
            var statusMessage = conflicts.Count > 0
                ? L("keybindings.boundWithConflicts", commandId, displayKey, conflicts.Count)
                : L("keybindings.bound", commandId, displayKey);

            UpdateOnUiOrInline(() =>
            {
                if (string.Equals(keybindingsEditingCommandId.Peek(), commandId, StringComparison.Ordinal))
                {
                    keybindingsEditingCommandId.Value = null;
                    keybindingsCapturedChord.Value = string.Empty;
                }
                keybindingsEditorStatusMessage.Value = statusMessage;
                keybindingsEditorStatusIsError.Value = false;
                keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1;
            });

            return result;
        }
        finally
        {
            keybindingsMutationGate.Release();
        }
    }

    internal async Task<KeybindingMutationResult> RemoveUserKeybindingAsync(
        string commandId,
        string? activeKey,
        string? when,
        bool hasDefaultBinding,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();

        await keybindingsMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var platform = CommandService.Keybindings.HostPlatform;
            var result = await UserKeybindingsEditorService.RemoveKeybindingAsync(
                UserKeybindingsFilePath,
                commandId,
                activeKey,
                when,
                hasDefaultBinding,
                platform,
                ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                SetKeybindingsEditorStatusSafe(result.ErrorMessage ?? L("keybindings.removeFailed"), isError: true);
                return result;
            }

            await ReloadAndSyncUserKeybindingsAfterMutationAsync(ct).ConfigureAwait(false);

            UpdateOnUiOrInline(() =>
            {
                if (string.Equals(keybindingsEditingCommandId.Peek(), commandId, StringComparison.Ordinal))
                {
                    keybindingsEditingCommandId.Value = null;
                    keybindingsCapturedChord.Value = string.Empty;
                }
                keybindingsEditorStatusMessage.Value = L("keybindings.removedFor", commandId);
                keybindingsEditorStatusIsError.Value = false;
                keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1;
            });

            return result;
        }
        finally
        {
            keybindingsMutationGate.Release();
        }
    }

    internal async Task<KeybindingMutationResult> ResetUserKeybindingAsync(
        string commandId,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        EnsureUserKeybindingsHydratedOnce();

        await keybindingsMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await UserKeybindingsEditorService.ResetKeybindingAsync(
                UserKeybindingsFilePath,
                commandId,
                ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                SetKeybindingsEditorStatusSafe(result.ErrorMessage ?? L("keybindings.resetFailed"), isError: true);
                return result;
            }

            await ReloadAndSyncUserKeybindingsAfterMutationAsync(ct).ConfigureAwait(false);

            UpdateOnUiOrInline(() =>
            {
                if (string.Equals(keybindingsEditingCommandId.Peek(), commandId, StringComparison.Ordinal))
                {
                    keybindingsEditingCommandId.Value = null;
                    keybindingsCapturedChord.Value = string.Empty;
                }
                keybindingsEditorStatusMessage.Value = L("keybindings.resetDone", commandId);
                keybindingsEditorStatusIsError.Value = false;
                keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1;
            });

            return result;
        }
        finally
        {
            keybindingsMutationGate.Release();
        }
    }

    // ---- KeybindingsEditorView UI action helpers ----

    internal void SetKeybindingsSearchQueryOnUi(string? query)
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsSearchQuery.Value = query ?? string.Empty;
            keybindingsVisibleLimit.Value = DefaultKeybindingsVisibleLimit;
        });
    }

    internal void ApplyKeybindingsFilterPillOnUi(string? filterToken)
    {
        UpdateOnUiOrInline(() =>
        {
            if (string.IsNullOrWhiteSpace(filterToken))
            {
                keybindingsSearchQuery.Value = string.Empty;
            }
            else
            {
                var current = keybindingsSearchQuery.Peek().Trim();
                // Replace any mutually exclusive @source / @assigned / @unassigned prefix cleanly while preserving plain search text.
                var parts = current.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var kept = new List<string>(parts.Length + 1);
                bool alreadyPresent = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i];
                    if (string.Equals(p, filterToken, StringComparison.OrdinalIgnoreCase))
                    {
                        alreadyPresent = true;
                        continue;
                    }
                    if (p.StartsWith("@source:", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p, "@assigned", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p, "@unassigned", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    kept.Add(p);
                }

                if (!alreadyPresent)
                    kept.Insert(0, filterToken);

                keybindingsSearchQuery.Value = string.Join(' ', kept);
            }

            keybindingsVisibleLimit.Value = DefaultKeybindingsVisibleLimit;
        });
    }

    internal void BeginEditKeybindingOnUi(string commandId, string? currentEffectiveKey)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return;

        UpdateOnUiOrInline(() =>
        {
            keybindingsEditingCommandId.Value = commandId;
            keybindingsCapturedChord.Value = currentEffectiveKey ?? string.Empty;
            keybindingsEditorStatusMessage.Value = null;
            keybindingsEditorStatusIsError.Value = false;
        });
    }

    internal void SetKeybindingsCapturedChordOnUi(string? chord)
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsCapturedChord.Value = chord ?? string.Empty;
            if (keybindingsEditorStatusIsError.Peek())
            {
                keybindingsEditorStatusMessage.Value = null;
                keybindingsEditorStatusIsError.Value = false;
            }
        });
    }

    internal void CancelEditKeybindingOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsEditingCommandId.Value = null;
            keybindingsCapturedChord.Value = string.Empty;
        });
    }

    internal void ShowMoreKeybindingsRowsOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsVisibleLimit.Value = keybindingsVisibleLimit.Peek() + DefaultKeybindingsVisibleLimit;
        });
    }

    internal void DismissKeybindingsEditorStatusOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsEditorStatusMessage.Value = null;
            keybindingsEditorStatusIsError.Value = false;
        });
    }

    internal void TriggerSaveKeybindingFromUi(KeybindingCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var chord = keybindingsCapturedChord.Peek().Trim();
        if (string.IsNullOrWhiteSpace(chord))
        {
            SetKeybindingsEditorStatusSafe(L("keybindings.pressFirst"), isError: true);
            return;
        }

        Tasks.Run(
            DiagnosticCategories.Commands,
            "keybindings.save_user_rule",
            async ct => await SaveUserKeybindingAsync(
                entry.CommandId,
                chord,
                entry.When,
                entry.DefaultKey,
                ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    internal void TriggerRemoveKeybindingFromUi(KeybindingCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        bool hasDefault = !string.IsNullOrWhiteSpace(entry.DefaultKey);
        var activeKey = entry.EffectiveKey ?? entry.DefaultKey;

        Tasks.Run(
            DiagnosticCategories.Commands,
            "keybindings.remove_user_rule",
            async ct => await RemoveUserKeybindingAsync(
                entry.CommandId,
                activeKey,
                entry.When,
                hasDefault,
                ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    internal void TriggerResetKeybindingFromUi(KeybindingCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Tasks.Run(
            DiagnosticCategories.Commands,
            "keybindings.reset_user_rule",
            async ct => await ResetUserKeybindingAsync(entry.CommandId, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private void EnsureUserKeybindingsHydratedOnce()
    {
        if (Interlocked.Exchange(ref keybindingsInitialDiskHydrated, 1) != 0)
            return;

        if (File.Exists(UserKeybindingsFilePath) && CommandService.UserKeybindings.Snapshot.Rules.Count == 0)
        {
            try
            {
                ReloadUserKeybindingsFromDisk(UserKeybindingsFilePath);
            }
            catch
            {
                // Ignore unreadable files on initial lazy hydration; diagnostics record it cleanly.
            }
        }
    }

    private async Task ReloadAndSyncUserKeybindingsAfterMutationAsync(CancellationToken ct)
    {
        var watcherChange = await ReloadUserKeybindingsAsync(ct).ConfigureAwait(false);
        if (watcherChange is null)
        {
            ReloadUserKeybindingsFromDisk(UserKeybindingsFilePath);
        }
        else
        {
            // Ensure synchronous consistency even if watcher deferred callback delivery.
            ReloadUserKeybindingsFromDisk(UserKeybindingsFilePath);
        }
    }

    private void SetKeybindingsEditorStatusSafe(string? message, bool isError)
    {
        UpdateOnUiOrInline(() =>
        {
            keybindingsEditorStatusMessage.Value = message;
            keybindingsEditorStatusIsError.Value = isError;
        });
    }
}
