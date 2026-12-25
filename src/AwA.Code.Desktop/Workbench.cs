using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Foundation;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// Exact 1-based cursor location entry stored in the workbench Back/Forward navigation stack.
/// </summary>
public readonly record struct NavigationHistoryEntry(string FilePath, int LineNumber, int Column);

public sealed partial class Workbench : Component
{
    private enum View { Files, Search, Changes, Debug, Testing, Extensions, Settings }
    private enum CloseRequestKind { Tab = 0, Window = 1, Folder = 2 }
    private sealed record CloseRequest(EditorTab[] Targets, bool Window, CloseRequestKind Kind = CloseRequestKind.Tab);
    private sealed record Comparison(EditorTab Tab, string Original, bool Conflict);

    private readonly WorkbenchOptions options;
    private readonly WorkbenchComposition composition;
    private readonly UiDispatcherGate uiDispatcher;
    private readonly Documents documents;
    private readonly ExtensionRuntime extensions;
    private readonly string initialPath;
    private readonly bool hasExplicitInitialView;
    private readonly string? initialOverlayView;
    private readonly Dictionary<string, EditorSession> backgroundSessions = new(StringComparer.Ordinal);
    private readonly State<EditorTab[]> tabs = new([]);
    private readonly State<EditorGroup[]> groups = new([new EditorGroup()]);
    private readonly State<EditorTab?> current = new((EditorTab?)null);
    private readonly State<Comparison?> comparison = new((Comparison?)null);
    private readonly State<CloseRequest?> prompt = new((CloseRequest?)null);
    private readonly State<View?> sidebar;
    private readonly State<bool> minimap = new(true);
    private readonly State<bool> wrap = new(false);
    private readonly State<bool> busy = new(false);
    private readonly State<string?> error = new((string?)null);
    private readonly Lock navHistoryGate = new();
    private readonly List<NavigationHistoryEntry> navHistory = [];
    private int navHistoryIndex = -1;
    private NavigationHistoryEntry? pendingHistoryNavigationTarget;
    private int activeNavigationJumpDepth;
    private readonly State<long> navHistoryRevision = new(0);
    private readonly State<IReadOnlyList<string>> recentFilePaths = new(Array.Empty<string>());
    private IDispatcher? dispatcher;
    private Window? window;
    private UIRoot? attachedUiRoot;
    private bool allowExit;

    public Workbench(string? path = null, ITextFiles? files = null)
        : this(WorkbenchOptions.ForBareWorkbench(path, files))
    {
    }

    public Workbench(WorkbenchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        untitledRecoveryDocuments = new(new UntitledRecoveryTextFiles(this));
        composition = WorkbenchCompositionRoot.ComposeWindow(options);
        Localizer = composition.ApplicationScope.Localizer ??
            new(composition.ApplicationScope.DisplayLocale, Localization.WorkbenchCatalog.Instance);
        uiDispatcher = composition.UiDispatcher;
        initialPath = composition.ResolvedInitialPath;
        documents = composition.Documents;

        extensions = new ExtensionRuntime(
            this,
            options,
            composition.ExtensionManager,
            composition.TrustStore,
            composition.OwnsExtensionManager);

        // Register reverse-order teardown resources on WindowScope:
        // 1) Ephemeral profile directory cleanup (registered first -> runs LAST after extension runtime/manager dispose).
        if (composition.OwnsEphemeralProfile)
        {
            var ephemeralDir = extensions.ProfileDirectory;
            composition.WindowScope.RegisterCleanup(() =>
            {
                if (Directory.Exists(ephemeralDir))
                {
                    try { Directory.Delete(ephemeralDir, recursive: true); } catch { }
                }
            }, "ephemeral_profile_dir");
        }

        // 2) ExtensionRuntime async teardown (runs off UI thread, after UiDispatcherGate invalidation).
        composition.WindowScope.RegisterAsyncDisposable(extensions, "extension_runtime");

        // 3) Built-in dirty-documents close participant for staged cancellable close.
        composition.WindowScope.RegisterCloseParticipant(new DirtyDocumentsCloseParticipant(this));

        // 4) Initialize P0-E lease-backed DocumentSessionRegistry.
        EnsureDocumentSessionsInitialized();

        extensionCatalog = new(extensions.ProjectDisplayCatalog(composition.ExtensionManager.GetSnapshot()));
        extensionHostStatus = new(extensions.GetStatusSnapshot());
        var parsedView = ParseInitialView(options.InitialSidebarView);
        initialOverlayView = ParseInitialOverlayView(options.InitialSidebarView);
        hasExplicitInitialView = parsedView.HasValue;
        sidebar = new(parsedView ?? View.Files);

        // 5) Initialize P1-A layered configuration service, extension schema sync, and profile/keybindings.json watcher.
        //    Must run AFTER extensionCatalog and extensionHostStatus are constructed.
        InitializeConfiguration();

        // 6) Optional L-track language services (LSP) lifecycle hook.
        InitializeLanguageServices();
        OnBeforeNavigationJump = (path, line, col) => RecordNavigationLocation(path, line, col, isPreJump: true);
        OnAfterNavigationJump = (path, line, col) => RecordNavigationLocation(path, line, col, isPreJump: false);

        // 7) Initialize Wave 7 workbench services (Tasks, Nested Layout Tree & Crash Recovery, Settings & Explorer)
        //    and connect Debug preLaunchTask execution to the integrated Task runner by default.
        DefaultPreLaunchTaskRunner ??= RunPreLaunchTaskAsync;
        EnsureSettingsAndExplorerLifecycleHooked();
        InitializeSettingsNotificationBridge();
        InitializeExtensionUiBridge();
        InitializeTaskService();
        InitializeLayoutTreeAndRecovery();
        InitializeUpdates();
    }

    public CodeEditor? ActiveEditor => comparison.Peek() is null ? current.Peek()?.View : null;
    public WorkingCopy? ActiveDocument => current.Peek()?.Document;
    internal EditorTab? ActiveTab => current.Peek();
    public bool IsBusy => busy.Peek();
    public int TabCount => tabs.Peek().Length;
    public int GroupCount => groups.Peek().Length;
    public string ProfileDirectory => extensions.ProfileDirectory;
    public ExtensionCatalogSnapshot ExtensionCatalog => extensionCatalog.Peek();
    public bool IsExtensionHostRunning => extensions.IsHostRunning;
    /// <summary>Extension ids running in a live native (C#) extension host.</summary>
    public IReadOnlyList<string> RunningNativeExtensions => extensions.RunningNativeExtensions;
    public long ActiveExtensionHostGeneration => extensions.ActiveGeneration;
    public IReadOnlyList<string> RegisteredDynamicCommands => extensions.DynamicCommands;
    public string? LastError => error.Peek();
    public bool CanNavigateBack { get { lock (navHistoryGate) return navHistoryIndex > 0; } }
    public bool CanNavigateForward { get { lock (navHistoryGate) return navHistoryIndex >= 0 && navHistoryIndex < navHistory.Count - 1; } }
    public IReadOnlyList<NavigationHistoryEntry> NavigationHistorySnapshot { get { lock (navHistoryGate) return navHistory.ToArray(); } }
    public int NavigationHistoryIndex { get { lock (navHistoryGate) return navHistoryIndex; } }
    internal State<long> NavHistoryRevisionState => navHistoryRevision;
    internal State<IReadOnlyList<string>> RecentFilePathsState => recentFilePaths;
    internal string? WorkspaceFolderPath => folder.Peek() is { Length: > 0 } root ? root : null;
    public bool HasOpenWorkspace => HasOpenWorkspaceForTopMenuOnUi();
    internal string? InitialWorkspaceTargetPathForReuse =>
        !options.StartEmptyWindow &&
        !IsWorkspaceExplicitlyClosed &&
        !string.IsNullOrWhiteSpace(initialPath) &&
        (Directory.Exists(initialPath) || IsCodeWorkspaceFile(initialPath))
            ? initialPath
            : null;
    private IEnumerable<EditorTab> UniqueFiles => tabs.Value.DistinctBy(t => t.Session);

    private static View? ParseInitialView(string? name) => name?.ToLowerInvariant() switch
    {
        "files" or "explorer" => View.Files,
        "search" => View.Search,
        "changes" or "scm" => View.Changes,
        "debug" or "run" => View.Debug,
        "testing" or "test" => View.Testing,
        "extensions" or "ext" => View.Extensions,
        "settings" => View.Settings,
        _ => null,
    };

    private static string? ParseInitialOverlayView(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "settings-modal" => "settings-modal",
        "manage-menu" => "manage-menu",
        "settings-tab" => "settings-tab",
        _ => null,
    };

    protected override void OnMount()
    {
        MarkRecoveryMountedOnUi();
        if (Root is { } root)
        {
            ArcTheme.Attach(root);
            attachedUiRoot = root;
            root.Input.PreviewKeyDown += OnRootPreviewKeyDown;
        }
        wrappedByExternalSettingsHarness =
            workbenchRootRef.Current is { Parent: { } parent } el &&
            Root?.RootElement is { } rootEl &&
            !ReferenceEquals(el, rootEl) &&
            !ReferenceEquals(parent, rootEl);
        EnsureSettingsNotificationBridgeOnMount();
        EnsureExtensionUiBridgeOnMount();
        InitializeExtensionLanguageBridge();
        InitializeExtensionTerminalTestingDebugBridge();
        dispatcher = Root?.Host?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        uiDispatcher.Attach(dispatcher, () => IsMounted);
        if (dispatcher is not null)
            MultiWindowCoordinator?.AttachUiDispatcher(dispatcher);
        window = HostWindow;
        if (window != null)
        {
            window.ClosingRequested += OnClosing;
            AttachWindowChromeOnMount(window);
        }

        Diagnostics.RecordEvent(
            DiagnosticCategories.Window,
            "window.mounted",
            AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
            WindowId.Value,
            WindowEpoch,
            anonymousTargetId: WorkspaceScope?.AnonymousWorkspaceId);

        // On real desktop windows, let Frame 1 paint before registering ~200 built-in commands & keybindings
        // (CommandService remains synchronously lazy if accessed earlier by input or tests).
        if (ActiveHostWindow is not null)
        {
            Post(() =>
            {
                if (!IsTeardownStarted && WindowScope.IsActive)
                    _ = CommandService;
            });
        }
        else
        {
            _ = CommandService;
        }
        StartConfigurationOnMount();
        InitializeSecondarySideBarFromConfigOnUi();
        StartLanguageServicesOnMount();
        InitializeDebugService();
        InitializeMemoryTrimCoordinatorOnMount();
        StartUpdatesOnMount();
        if (!options.StartEmptyWindow)
        {
            if (!string.IsNullOrWhiteSpace(initialPath) &&
                IsCodeWorkspaceFile(initialPath) &&
                File.Exists(initialPath))
            {
                var preloaded = CodeWorkspaceFile.LoadFromFileAsync(initialPath, CancellationToken.None).GetAwaiter().GetResult();
                Volatile.Write(ref activeCodeWorkspace, preloaded);
                currentCodeWorkspace.Value = preloaded;
            }
            LoadWorkspace(ResolveExplorerPathForWorkspace(initialPath, ConfigurationSnapshot));
        }
        DispatchBackgroundUiWork(
            DiagnosticCategories.ExtensionHost,
            "catalog.mount_load",
            _ => LoadExtensionsCatalogOnMountAsync(),
            epoch: WindowEpoch);

        if (initialOverlayView == "settings-modal")
            OpenSettingsModalOnUi();
        else if (initialOverlayView == "manage-menu")
            OpenManageMenuOnUi();
        else if (initialOverlayView == "settings-tab")
            PopOutSettingsToEditorTabOnUi();
    }

    /// <summary>
    /// Offloads startup/refresh work onto the ThreadPool whenever a real UI <see cref="IDispatcher"/>
    /// is attached (desktop windows and dispatched UI tests) so synchronous prefixes such as
    /// <c>Process.Start</c> never block the UI thread. In synchronous headless hosts with no
    /// <see cref="IDispatcher"/>, preserves <see cref="ObservedTaskRunner.Track"/> so immediate
    /// completions cannot race <see cref="UIRoot"/> during <c>UIRoot.Commit</c>.
    /// </summary>
    private void DispatchBackgroundUiWork(
        string category,
        string operationName,
        Func<CancellationToken, Task> work,
        long? epoch = null)
    {
        if (dispatcher is not null)
            Tasks.Run(category, operationName, work, epoch: epoch);
        else
            Tasks.Track(category, operationName, work(WindowScope.LifetimeToken), epoch);
    }

    protected override void OnUnmount()
    {
        // Invalidate UI dispatcher gate and detach UI subscriptions synchronously FIRST,
        // then run observable off-UI teardown without blocking the UI thread.
        DetachUiSynchronously();
        _ = BeginTeardownAsync();
    }

    private void OnRootPreviewKeyDown(KeyEvent e)
    {
        if (e.IsPropagationStopped || !WindowScope.IsActive || IsTeardownStarted)
            return;

        // When no descendant holds focus (e.g. Welcome page, after closing the last tab,
        // or clicking blank chrome/sash), InputManager dispatches keys to Root.RootElement,
        // bypassing workbenchRootRef.Current.OnKeyDownCapture. Handle global shortcuts here
        // without double-dispatching when any element inside workbenchRootRef is focused.
        var focused = attachedUiRoot?.FocusManager.FocusedElement;
        if (focused is null || ReferenceEquals(focused, attachedUiRoot?.RootElement))
            KeyDown(e);
    }

    internal void NotifyExtensionRuntimeChanged()
    {
        Post(() =>
        {
            var snap = extensions.Manager.GetSnapshot();
            extensionCatalog.Value = extensions.ProjectDisplayCatalog(snap);
            extensionHostStatus.Value = extensions.GetStatusSnapshot();
            SyncExtensionConfigurationSchemas(snap);
            commandService?.SyncContributions();
            ScheduleContributedViewActivationOnUi(snap);
        });
    }

    // Only one foreground operation at a time. Editing itself stays enabled while writes run.
    private void Run<T>(Func<Task<T>> operation, Action<T> then, Action<Exception>? failed = null)
    {
        if (busy.Peek() || !uiDispatcher.IsAlive) return;
        busy.Value = true;
        error.Value = null;

        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var capturedWorkspaceEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var timed = Diagnostics.BeginTimed(DiagnosticCategories.Window, "ui.operation", WindowId.Value, capturedUiEpoch);

        Tasks.Run(
            DiagnosticCategories.Window,
            "ui.operation",
            async _ =>
            {
                try
                {
                    var result = await operation().ConfigureAwait(false);
                    timed.Complete();
                    PostForEpoch(
                        capturedUiEpoch,
                        () =>
                        {
                            if (!IsCurrentWorkspaceAndUi(capturedWorkspaceId, capturedWorkspaceEpoch, capturedUiEpoch))
                            {
                                Diagnostics.RecordEvent(
                                    DiagnosticCategories.Window,
                                    "ui.operation.dropped_stale_workspace",
                                    AwA.Code.Core.Foundation.DiagnosticSeverity.Debug,
                                    WindowId.Value,
                                    capturedWorkspaceEpoch);
                                return;
                            }
                            busy.Value = false;
                            then(result);
                        },
                        DiagnosticCategories.Window,
                        "ui.operation.apply");
                }
                catch (Exception ex)
                {
                    timed.Fail(ex);
                    PostForEpoch(
                        capturedUiEpoch,
                        () =>
                        {
                            if (!IsCurrentWorkspaceAndUi(capturedWorkspaceId, capturedWorkspaceEpoch, capturedUiEpoch))
                            {
                                Diagnostics.RecordEvent(
                                    DiagnosticCategories.Window,
                                    "ui.operation.dropped_stale_workspace",
                                    AwA.Code.Core.Foundation.DiagnosticSeverity.Debug,
                                    WindowId.Value,
                                    capturedWorkspaceEpoch);
                                return;
                            }
                            busy.Value = false;
                            error.Value = ex.Message;
                            failed?.Invoke(ex);
                        },
                        DiagnosticCategories.Window,
                        "ui.operation.fail");
                }
            },
            epoch: capturedUiEpoch);
    }

    private EditorSession CreateSession(WorkingCopy doc)
    {
        var session = new EditorSession(doc);
        session.ContentChanged += OnSessionContentChanged;
        session.Saved += OnSessionSaved;
        return session;
    }

    private void DisposeSession(EditorSession session)
    {
        if (session.IsDisposed) return;
        CancelAutoSaveForSession(session.SessionId);
        session.ContentChanged -= OnSessionContentChanged;
        session.Saved -= OnSessionSaved;
        session.Dispose();
    }

    private void OnSessionContentChanged(EditorSession session, EditorDocumentContentChangedEvent e)
    {
        extensions.NotifySessionContentChanged(session, e);
        if (sessionRegistry?.FindByUri(session.CanonicalUri) != session)
        {
            if (session.Document.Dirty)
                NotifyRecoveryDocumentDirty(session);
            else
                NotifyRecoveryDocumentSaved(session);
        }

        if (!IsSessionReloadingFromDisk(session.SessionId))
        {
            PromotePreviewTabsForSessionOnUi(session);
            if (!session.Document.IsUntitled && !session.Document.IsLargeFileReadOnly)
                ScheduleAutoSaveForSessionOnUi(session);
        }
    }

    private void OnSessionSaved(EditorSession session, WorkingCopySave save)
    {
        RecordSelfSavedPathForWatcher(session.Document.Path);
        CancelAutoSaveForSession(session.SessionId);
        extensions.NotifySessionSaved(session, save);
        if (sessionRegistry?.FindByUri(session.CanonicalUri) != session)
        {
            if (!save.Dirty)
                NotifyRecoveryDocumentSaved(session);
            else
                NotifyRecoveryDocumentDirty(session);
        }
    }

    private void OnTabSelectionsChanged(EditorTab tab, IReadOnlyList<ExtensionSelection> selections, string? source) =>
        extensions.NotifyTabSelectionsChanged(tab, selections, source);

    private void Pick(bool folder)
    {
        if (!uiDispatcher.CheckAccess())
        {
            Post(() => Pick(folder));
            return;
        }
        if (ResolveSupportedStorageProviderOnUi() is not { } storage)
        {
            error.Value = L("misc.noFilePicker");
            return;
        }
        if (busy.Peek() || !uiDispatcher.IsAlive)
            return;

        // Start native OS file/folder pickers directly on the UI thread to eliminate the extra
        // UI -> ThreadPool -> UI round-trip before presenting NSOpenPanel / Win32 dialog (cf. #59).
        var options = new FilePickerOptions { Title = folder ? L("explorer.openFolder") : L("explorer.openFile") };
        Task<string?> dialogTask = folder
            ? PickFolderPathDirectlyAsync(storage, options)
            : PickFilePathDirectlyAsync(storage, options);

        Run(() => dialogTask, path =>
        {
            if (string.IsNullOrEmpty(path)) return;
            if (folder)
            {
                if (MultiWindowCoordinator?.TryFocusExistingWindowForWorkspace(path, excludingWorkbench: this) is not null)
                    return;
                SwitchWorkspaceLeaseForFolder(path);
                LoadWorkspace(path);
            }
            else Open(path);
        });
    }

    private static async Task<string?> PickFolderPathDirectlyAsync(StorageProvider storage, FilePickerOptions options) =>
        (await storage.OpenFolderAsync(options).ConfigureAwait(false))?.Path;

    private static async Task<string?> PickFilePathDirectlyAsync(StorageProvider storage, FilePickerOptions options) =>
        (await storage.OpenFileAsync(options).ConfigureAwait(false))?.Path;

    private void Open(string path) => OpenDocumentCore(path);

    private EditorTab ShowInGroup(EditorSession session, EditorGroup group, bool preserveFocus = false) =>
        ShowSessionInGroupCore(session, group, preserveFocus);

    private void Activate(EditorTab tab)
    {
        if (!tabs.Peek().Contains(tab)) return;
        if (gitDiff.Peek() is not null)
            CloseGitDiff();
        if (SettingsEditorTabOpenState.Peek())
            CloseSettingsEditorTabOnUi();
        if (KeybindingsEditorTabOpenState.Peek())
            CloseKeybindingsEditorTabOnUi();
        if (GitGraphOpenState.Peek())
            CloseGitGraphOnUi();
        if (ExtensionDetailTabOpenState.Peek())
            CloseExtensionDetailTabOnUi();
        if (WelcomeTabActiveState.Peek())
            DeactivateWelcomeTabOnUi();
        var previous = current.Peek();
        bool changed = previous != tab;
        if (changed && previous is { Session.IsDisposed: false })
        {
            if (Volatile.Read(ref activeNavigationJumpDepth) == 0 && pendingHistoryNavigationTarget is null)
            {
                var (prevLine, prevCol) = CaptureTabCursorPositionOnUi(previous);
                RecordNavigationLocation(previous.Document.Path, prevLine, prevCol, isPreJump: true);
            }
            TriggerAutoSaveForFocusChangeOnUi(previous);
        }

        tab.Group.Selected.Value = tab;
        TouchTabMruOnUi(tab);
        comparison.Value = null;
        if (!changed && GetFocusedExplorerEntryOnUi() is null)
        {
            if (GetInPlaceMarkdownPreviewOnUi(tab) is not null)
                FocusMountedSlotElementOnUi("markdown-preview-body");
            else
                tab.View?.FocusEditor();
        }
        current.Value = tab;
        TrimInactiveEditorCachesOnUi();

        if (pendingHistoryNavigationTarget is { } pendingTarget &&
            MatchesNormalizedHistoryPath(tab.Document.Path, pendingTarget.FilePath))
        {
            pendingHistoryNavigationTarget = null;
            ApplyHistoryTargetPositionOnUi(tab, pendingTarget);
        }
        else if (Volatile.Read(ref activeNavigationJumpDepth) == 0)
        {
            var (line, col) = CaptureTabCursorPositionOnUi(tab);
            RecordNavigationLocation(tab.Document.Path, line, col, isPreJump: false);
        }

        RecordRecentPathForWelcomeOnUi(tab.Document.Path);
        SyncEditorDebugDecorationsOnUi(tab);
        RevealActiveFileProblemsIfEnabledOnUi(tab);
        if (changed)
        {
            commandService?.NotifyFocusChanged();
            SyncConfigurationContextKeysForActiveTabOnUi();
        }
        extensions.NotifyWorkbenchLayoutChanged();
        extensions.NotifyLanguageEncountered(tab.Language);
    }

    private static bool MatchesNormalizedHistoryPath(string candidatePath, string normalizedFullPath)
    {
        try
        {
            return Documents.PathComparer.Equals(Path.GetFullPath(candidatePath), normalizedFullPath);
        }
        catch
        {
            return false;
        }
    }

    private void RecordNavigationLocation(string path, int lineNumber, int column, bool isPreJump)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return; }

        var entry = new NavigationHistoryEntry(full, Math.Max(1, lineNumber), Math.Max(1, column));
        bool changed = false;

        lock (navHistoryGate)
        {
            if (navHistoryIndex >= 0 && navHistoryIndex < navHistory.Count)
            {
                var head = navHistory[navHistoryIndex];
                if (Documents.PathComparer.Equals(head.FilePath, entry.FilePath))
                {
                    if (head.LineNumber == entry.LineNumber && head.Column == entry.Column)
                        return;

                    if (isPreJump &&
                        ((head.LineNumber == 1 && head.Column == 1) ||
                         Math.Abs(head.LineNumber - entry.LineNumber) <= 2))
                    {
                        navHistory[navHistoryIndex] = entry;
                        changed = true;
                    }
                    else
                    {
                        if (navHistoryIndex < navHistory.Count - 1)
                            navHistory.RemoveRange(navHistoryIndex + 1, navHistory.Count - (navHistoryIndex + 1));
                        navHistory.Add(entry);
                        if (navHistory.Count > 50)
                            navHistory.RemoveAt(0);
                        navHistoryIndex = navHistory.Count - 1;
                        changed = true;
                    }
                }
                else
                {
                    if (navHistoryIndex < navHistory.Count - 1)
                        navHistory.RemoveRange(navHistoryIndex + 1, navHistory.Count - (navHistoryIndex + 1));
                    navHistory.Add(entry);
                    if (navHistory.Count > 50)
                        navHistory.RemoveAt(0);
                    navHistoryIndex = navHistory.Count - 1;
                    changed = true;
                }
            }
            else
            {
                navHistory.Add(entry);
                navHistoryIndex = navHistory.Count - 1;
                changed = true;
            }
        }

        if (changed)
            BumpNavHistoryRevisionThreadSafe();
    }

    private void BumpNavHistoryRevisionThreadSafe()
    {
        if (uiDispatcher.CheckAccess())
            navHistoryRevision.Value = navHistoryRevision.Peek() + 1;
        else if (uiDispatcher.IsAlive)
            Post(() => navHistoryRevision.Value = navHistoryRevision.Peek() + 1);
    }

    private void RecordRecentPathForWelcomeOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return; }

        var existing = recentFilePaths.Peek();
        if (existing.Count > 0 && Documents.PathComparer.Equals(existing[0], full))
            return;

        var updated = new List<string>(Math.Min(existing.Count + 1, 12)) { full };
        for (int i = 0; i < existing.Count && updated.Count < 12; i++)
        {
            if (!Documents.PathComparer.Equals(existing[i], full))
                updated.Add(existing[i]);
        }
        recentFilePaths.Value = updated;
    }

    public bool NavigateBackOnUi()
    {
        while (true)
        {
            NavigationHistoryEntry target;
            lock (navHistoryGate)
            {
                if (navHistoryIndex <= 0)
                    break;
                navHistoryIndex--;
                target = navHistory[navHistoryIndex];
            }

            if (TryNavigateToHistoryEntryOnUi(target))
            {
                BumpNavHistoryRevisionThreadSafe();
                return true;
            }
        }

        BumpNavHistoryRevisionThreadSafe();
        return false;
    }

    public bool NavigateForwardOnUi()
    {
        while (true)
        {
            NavigationHistoryEntry target;
            lock (navHistoryGate)
            {
                if (navHistoryIndex < 0 || navHistoryIndex >= navHistory.Count - 1)
                    break;
                navHistoryIndex++;
                target = navHistory[navHistoryIndex];
            }

            if (TryNavigateToHistoryEntryOnUi(target))
            {
                BumpNavHistoryRevisionThreadSafe();
                return true;
            }
        }

        BumpNavHistoryRevisionThreadSafe();
        return false;
    }

    private bool TryNavigateToHistoryEntryOnUi(NavigationHistoryEntry target)
    {
        var openTab = tabs.Peek().FirstOrDefault(t => MatchesNormalizedHistoryPath(t.Document.Path, target.FilePath));

        if (openTab is not null)
        {
            pendingHistoryNavigationTarget = target;
            Activate(openTab);
            pendingHistoryNavigationTarget = null;
            return true;
        }

        if (File.Exists(target.FilePath))
        {
            pendingHistoryNavigationTarget = target;
            Open(target.FilePath);
            return true;
        }

        return false;
    }

    private void ApplyHistoryTargetPositionOnUi(EditorTab tab, NavigationHistoryEntry target)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return;

        var (clampedLine, clampedCol) = ClampUtf16Position(tab.Session.Buffer, target.LineNumber, target.Column);
        var applied = tab.ApplySelections(
            [ExtensionSelection.Collapsed(clampedLine, clampedCol)],
            source: "navigation.history");
        extensions.NotifyTabSelectionsChanged(tab, applied, "navigation.history");
        tab.View?.RevealLineInCenterIfOutsideViewport(clampedLine);
        tab.View?.FocusEditor();
    }

    internal void DispatchWelcomeCommandOnUi(string commandId) =>
        DispatchUiCommand(commandId, AwA.Code.Core.Commands.CommandOrigin.Toolbar);

    internal void OpenRecentPathFromWelcomeOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (Directory.Exists(path))
        {
            if (MultiWindowCoordinator?.TryFocusExistingWindowForWorkspace(path, excludingWorkbench: this) is not null)
                return;
            SwitchWorkspaceLeaseForFolder(path);
            LoadWorkspace(path);
            return;
        }

        if (IsCodeWorkspaceFile(path) && File.Exists(path))
        {
            if (MultiWindowCoordinator?.TryFocusExistingWindowForWorkspace(path, excludingWorkbench: this) is not null)
                return;
            _ = OpenCodeWorkspaceFileAsync(path);
            return;
        }

        if (File.Exists(path))
            Open(path);
    }

    private void Compare(EditorTab tab)
    {
        tab.Group.Selected.Value = tab;
        current.Value = tab;
        comparison.Value = new(tab, tab.Document.Saved.Text, false);
        extensions.NotifyWorkbenchLayoutChanged();
    }

    internal IDispatcher? AttachedUiDispatcher => Volatile.Read(ref dispatcher);

    private void Save(EditorTab[] targets, Action? onClean = null, Action? onFailed = null) =>
        SaveTabsCore(targets, onClean, onFailed);

    private void CloseTab(EditorTab tab, bool discard = false) =>
        _ = CloseTabCore(tab, discard);

    private void OnClosing(WindowClosingEventArgs args)
    {
        if (allowExit) return;

        // Reconcile state if a prior close confirmation dialog was dismissed via Cancel.
        if (WindowScope.ClosePhase == WindowClosePhase.Confirming && prompt.Peek() is null)
            WindowScope.CancelPendingClose();

        // Never cancel QuickPicks or revoke window resources while close is blocked or still pending confirmation.
        if (busy.Peek() || HasPendingSavesCore() || prompt.Peek() is not null || trustPrompt.Peek() is not null || IsWorkspaceTrustPromptOpenOnUi)
        {
            args.Cancel = true;
            return;
        }

        WindowScope.TryBeginClosePrepare();
        var dirty = GetDirtyOpenTabsCore();
        if (dirty.Length == 0)
            return;

        WindowScope.TryEnterCloseConfirmation();
        args.Cancel = true;
        prompt.Value = new(dirty, true);
    }

    private void Resolve(CloseRequest request, bool discard)
    {
        prompt.Value = null;
        if (discard) Finish();
        else Save(request.Targets, Finish, onFailed: () =>
        {
            if (request.Window)
                WindowScope.CancelPendingClose();
        });

        void Finish()
        {
            if (request.Window)
            {
                allowExit = discard || !HasDirtyDocuments();
                if (window is not null)
                    window.Close();
                else if (allowExit)
                    _ = BeginTeardownAsync();
            }
            else if (request.Kind == CloseRequestKind.Folder)
            {
                if (discard || !HasDirtyDocuments())
                    _ = CloseFolderAsync(discardDirty: discard);
            }
            else CloseTab(request.Targets[0], discard);
        }
    }

    // ---- Internal helpers for ExtensionRuntime (UI-thread ownership preserved) ----

    internal IReadOnlyList<EditorSession> GetAllOpenSessions() => GetAllOpenSessionsCore();

    internal IReadOnlyList<(EditorTab Tab, int ViewColumn)> GetVisibleTabsWithColumns()
    {
        var list = new List<(EditorTab, int)>();
        var groupList = groups.Peek();
        var diffTab = comparison.Peek()?.Tab;
        for (int i = 0; i < groupList.Length; i++)
        {
            if (groupList[i].Selected.Peek() is { } selected && selected != diffTab && !selected.Session.IsDisposed)
                list.Add((selected, i + 1));
        }
        return list;
    }

    internal EditorTab? GetActiveVisibleTab()
    {
        if (comparison.Peek() is not null)
            return null;
        var active = current.Peek();
        if (active is null || active.Session.IsDisposed)
            return null;
        return active.Group.Selected.Peek() == active ? active : null;
    }

    internal EditorSession? FindOpenSessionByUri(Uri canonicalUri) => FindOpenSessionByUriCore(canonicalUri);

    internal EditorTab? FindTabByEditorId(string editorId) =>
        tabs.Peek().FirstOrDefault(t => string.Equals(t.EditorId, editorId, StringComparison.Ordinal));

    internal void ReleaseHostOnlyDocumentLeases() => ReleaseHostOnlyDocumentLeasesCore();

    internal Task<EditorSession> OpenDocumentLeaseAsync(Uri canonicalUri, CancellationToken cancellation) =>
        OpenDocumentLeaseCoreAsync(canonicalUri, cancellation);

    internal Task<EditorTab> ShowDocumentFromExtensionAsync(
        Uri canonicalUri,
        int? viewColumn,
        bool preserveFocus,
        CoreTextRange? selection,
        CancellationToken cancellation) =>
        ShowDocumentFromExtensionCoreAsync(canonicalUri, viewColumn, preserveFocus, selection, cancellation);

    private EditorGroup ResolveTargetGroup(int? viewColumn)
    {
        var list = groups.Peek();
        var activeGroup = current.Peek()?.Group ?? list[0];

        if (viewColumn is null && activeGroup.LockedByExtensionHost is not null && list.Length > 1)
            return list.FirstOrDefault(g => g.LockedByExtensionHost is null) ?? activeGroup;

        if (viewColumn == ExtensionViewColumn.One)
            return list[0];

        if (viewColumn == ExtensionViewColumn.Two || viewColumn == ExtensionViewColumn.Beside || viewColumn > 1)
        {
            if (list.Length == 1)
            {
                var second = new EditorGroup();
                stacked.Value = false;
                fraction.Value = 0.5;
                groups.Value = [list[0], second];
                SyncLayoutTreeWithLegacyGroupsOnUi();
                return second;
            }

            if (viewColumn == ExtensionViewColumn.Beside)
                return list.FirstOrDefault(g => g != activeGroup) ?? list[1];

            return list[Math.Min(1, list.Length - 1)];
        }

        return activeGroup;
    }

    internal Task<bool> SaveDocumentFromExtensionAsync(Uri canonicalUri, CancellationToken cancellation) =>
        SaveDocumentFromExtensionCoreAsync(canonicalUri, cancellation);

    internal (bool Handled, bool LayoutChanged, bool ContentChanged, string? Reason) TryExecuteExtensionWorkbenchCommandOnUi(
        string command,
        IReadOnlyList<JsonElement> arguments)
    {
        switch (command)
        {
            case "undo":
            case "default:undo":
            {
                var editor = ActiveEditor;
                if (editor is null)
                {
                    if (current.Peek() is { } tab && comparison.Peek() is null && !tab.Session.IsDisposed)
                    {
                        bool undoneDoc = tab.Session.Buffer.Undo();
                        return (true, false, undoneDoc, null);
                    }
                    return (true, false, false, null);
                }

                bool undone = editor.Undo();
                return (true, false, undone, null);
            }

            case "redo":
            case "default:redo":
            {
                var editor = ActiveEditor;
                if (editor is null)
                {
                    if (current.Peek() is { } tab && comparison.Peek() is null && !tab.Session.IsDisposed)
                    {
                        bool redoneDoc = tab.Session.Buffer.Redo();
                        return (true, false, redoneDoc, null);
                    }
                    return (true, false, false, null);
                }

                bool redone = editor.Redo();
                return (true, false, redone, null);
            }

            case "workbench.action.focusFirstEditorGroup":
            {
                var group = groups.Peek().ElementAtOrDefault(0);
                if (group?.Selected.Peek() is { } tab)
                {
                    Activate(tab);
                    return (true, true, false, null);
                }
                return (true, false, false, null);
            }

            case "workbench.action.focusSecondEditorGroup":
            {
                var group = groups.Peek().ElementAtOrDefault(1);
                if (group?.Selected.Peek() is { } tab)
                {
                    Activate(tab);
                    return (true, true, false, null);
                }
                return (true, false, false, null);
            }

            case "workbench.action.closeActiveEditor":
            {
                if (current.Peek() is { } tab)
                {
                    CloseTab(tab);
                    return (true, true, false, null);
                }
                return (true, false, false, null);
            }

            case "workbench.action.splitEditorRight":
            {
                if (current.Peek() is { } tab)
                {
                    Split(tab, Edge.Right);
                    return (true, true, false, null);
                }
                return (true, false, false, null);
            }

            case "workbench.action.splitEditorDown":
            {
                if (current.Peek() is { } tab)
                {
                    Split(tab, Edge.Bottom);
                    return (true, true, false, null);
                }
                return (true, false, false, null);
            }

            default:
                return (false, false, false, $"Unsupported workbench command '{command}'.");
        }
    }

    internal async Task<ShellCommandOperationResult> InstallShellCommandInPathAsync(CancellationToken ct = default)
    {
        var profileDir = ProfileDirectory;
        var localizer = Localizer;
        var result = await Task.Run(
            () => ShellCommandInstaller.Install(profileDirectory: profileDir, localizer: localizer),
            ct).ConfigureAwait(false);

        UpdateOnUiOrInline(() => ShowNotificationOnUi(
            result.Success ? NotificationSeverity.Info : NotificationSeverity.Warning,
            result.Message,
            source: L("misc.shellCommandSource")));

        return result;
    }

    internal async Task<ShellCommandOperationResult> UninstallShellCommandFromPathAsync(CancellationToken ct = default)
    {
        var localizer = Localizer;
        var result = await Task.Run(
            () => ShellCommandInstaller.Uninstall(localizer: localizer),
            ct).ConfigureAwait(false);

        UpdateOnUiOrInline(() => ShowNotificationOnUi(
            result.Success ? NotificationSeverity.Info : NotificationSeverity.Warning,
            result.Message,
            source: L("misc.shellCommandSource")));

        return result;
    }
}
