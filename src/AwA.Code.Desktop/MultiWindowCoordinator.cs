using System.Diagnostics;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Coordinates true multi-window desktop sessions sharing a single <see cref="ApplicationScope"/>:
/// spawns cascaded independent <see cref="Window"/> / <see cref="Workbench"/> instances,
/// tracks live windows thread-safely, tears down closed windows individually without disturbing
/// sibling windows or the shared <see cref="ApplicationScope"/>, and drains all open windows cleanly on exit.
/// </summary>
public sealed class MultiWindowCoordinator
{
    private readonly record struct TrackedWindowEntry(Window? Window, Workbench Workbench);

    private const float CascadeStepPx = 28f;
    private const float DefaultCascadeBaseX = 80f;
    private const float DefaultCascadeBaseY = 60f;
    private const int MaxCascadeCycle = 8;

    private readonly Lock gate = new();
    private readonly List<TrackedWindowEntry> entries = [with(capacity: 4)];
    private readonly ApplicationScope applicationScope;
    private readonly WorkbenchOptions baseOptions;
    private readonly Func<Bitmap?>? windowIconProvider;
    private readonly Action<Window>? configureWindowOpened;
    private IDispatcher? uiDispatcher;
    private int cascadeCounter;

    public MultiWindowCoordinator(
        ApplicationScope applicationScope,
        WorkbenchOptions baseOptions,
        Func<Bitmap?>? windowIconProvider = null,
        Action<Window>? configureWindowOpened = null,
        IDispatcher? uiDispatcher = null)
    {
        this.applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        this.baseOptions = baseOptions ?? throw new ArgumentNullException(nameof(baseOptions));
        this.windowIconProvider = windowIconProvider;
        this.configureWindowOpened = configureWindowOpened;
        this.uiDispatcher = uiDispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
    }

    internal IDispatcher? AttachedUiDispatcher => Volatile.Read(ref uiDispatcher);

    internal void AttachUiDispatcher(IDispatcher? dispatcher)
    {
        if (dispatcher is not null)
            Volatile.Write(ref uiDispatcher, dispatcher);
    }

    public ApplicationScope ApplicationScope => applicationScope;

    public WorkbenchOptions BaseOptions => baseOptions;

    /// <summary>
    /// Optional custom window-spawning delegate used by headless tests (or custom hosts) to instantiate
    /// and mount child <see cref="Workbench"/> instances without requiring a live OS desktop lifetime.
    /// </summary>
    public Func<WorkbenchOptions, Task<Workbench?>>? WindowSpawnerOverride { get; set; }

    /// <summary>
    /// Optional test hook invoked on the UI dispatcher when exercising the real non-<see cref="WindowSpawnerOverride"/>
    /// desktop spawn dispatch path without a live OS window lifetime.
    /// </summary>
    internal Func<WorkbenchOptions, Workbench?>? DesktopWindowSpawnerOnUiForTesting { get; set; }

    /// <summary>
    /// Optional hook invoked whenever the coordinator activates/focuses an existing window (for testing).
    /// </summary>
    internal Action<Workbench, Window?>? WindowFocusOverride { get; set; }

    /// <summary>Number of currently tracked open workbench windows.</summary>
    public int OpenWindowCount
    {
        get
        {
            lock (gate)
                return entries.Count;
        }
    }

    /// <summary>Returns a thread-safe point-in-time snapshot of all currently tracked <see cref="Workbench"/> instances.</summary>
    public IReadOnlyList<Workbench> GetTrackedWorkbenchesSnapshot()
    {
        lock (gate)
        {
            if (entries.Count == 0)
                return Array.Empty<Workbench>();

            var snapshot = new Workbench[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                snapshot[i] = entries[i].Workbench;
            return snapshot;
        }
    }

    /// <summary>
    /// Requests every tracked native window (and any headless workbench without a window) to close cleanly.
    /// Used when applying a staged application update so the host process exits before file handoff.
    /// </summary>
    internal void CloseAllWindowsForUpdateRestartOnUi()
    {
        TrackedWindowEntry[] snapshot;
        lock (gate)
            snapshot = entries.ToArray();

        for (int i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            if (entry.Window is { } nativeWindow)
            {
                nativeWindow.Close();
            }
            else
            {
                _ = entry.Workbench.RequestCloseAsync(force: true);
            }
        }
    }

    /// <summary>
    /// Registers an existing <see cref="Workbench"/> (and optional native <see cref="Window"/>) with this coordinator,
    /// attaches this coordinator back onto the workbench, and hooks automatic unregistration &amp; teardown on close.
    /// </summary>
    public void RegisterWindow(Workbench workbench, Window? window = null)
    {
        ArgumentNullException.ThrowIfNull(workbench);

        AttachUiDispatcher(
            window?.Host?.Dispatcher ??
            workbench.AttachedUiDispatcher ??
            Reactive.CurrentThreadDispatcher ??
            Reactive.DefaultDispatcher);
        workbench.AttachMultiWindowCoordinator(this);

        bool added = false;
        lock (gate)
        {
            bool exists = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (ReferenceEquals(entries[i].Workbench, workbench))
                {
                    if (entries[i].Window is null && window is not null)
                        entries[i] = new TrackedWindowEntry(window, workbench);
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                entries.Add(new TrackedWindowEntry(window, workbench));
                added = true;
            }
        }

        if (added)
        {
            workbench.WindowScope.RegisterCleanup(
                () => UnregisterWorkbench(workbench),
                "multi_window_coordinator_unregister");
        }

        if (window is not null)
        {
            window.Closed += _ => HandleNativeWindowClosed(workbench);
        }
    }

    /// <summary>Removes <paramref name="workbench"/> from the active tracked window list.</summary>
    public bool UnregisterWorkbench(Workbench workbench)
    {
        if (workbench is null)
            return false;

        lock (gate)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(entries[i].Workbench, workbench))
                {
                    entries.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Constructs child <see cref="WorkbenchOptions"/> inheriting shared <see cref="ApplicationScope"/>,
    /// profile, extension host, chrome, and diagnostics settings while assigning an independent window identity
    /// and optional <paramref name="requestedPath"/>.
    /// </summary>
    public WorkbenchOptions CreateChildWorkbenchOptions(string? requestedPath = null) =>
        CreateChildWorkbenchOptions(requestedPath, additionalPaths: null);

    internal WorkbenchOptions CreateChildWorkbenchOptions(
        string? requestedPath,
        IReadOnlyList<string>? additionalPaths,
        (string LeftPath, string RightPath)? initialDiffFiles = null)
    {
        string? normalizedPath = null;
        if (!string.IsNullOrWhiteSpace(requestedPath))
            normalizedPath = Path.GetFullPath(requestedPath.Trim());
        else if (initialDiffFiles is { } diff)
            normalizedPath = Path.GetDirectoryName(diff.RightPath) ?? diff.RightPath;

        string[] normalizedAdditional = Array.Empty<string>();
        if (additionalPaths is { Count: > 0 })
        {
            List<string> list = [with(capacity: additionalPaths.Count)];
            for (int i = 0; i < additionalPaths.Count; i++)
            {
                var p = additionalPaths[i];
                if (!string.IsNullOrWhiteSpace(p))
                    list.Add(Path.GetFullPath(p.Trim()));
            }
            if (list.Count > 0)
                normalizedAdditional = list.ToArray();
        }

        bool isEmptyWindow = string.IsNullOrWhiteSpace(normalizedPath) && initialDiffFiles is null;
        return new WorkbenchOptions
        {
            InitialPath = normalizedPath,
            AdditionalPaths = normalizedAdditional,
            InitialDiffFiles = initialDiffFiles,
            ProfileDirectory = baseOptions.ProfileDirectory,
            ExtensionHostDirectory = baseOptions.ExtensionHostDirectory,
            DisableExtensionHost = baseOptions.DisableExtensionHost,
            InitialSidebarView = null,
            NodeExecutable = baseOptions.NodeExecutable,
            Files = baseOptions.Files,
            ExtensionManager = baseOptions.ExtensionManager,
            HostClientFactory = baseOptions.HostClientFactory,
            ApplicationScope = applicationScope,
            Diagnostics = baseOptions.Diagnostics ?? applicationScope.Diagnostics,
            WindowId = null,
            CloseParticipants = baseOptions.CloseParticipants,
            IsWorkspaceTrusted = baseOptions.IsWorkspaceTrusted,
            EnableWorkspaceTrustStartupPrompt = isEmptyWindow ? false : baseOptions.EnableWorkspaceTrustStartupPrompt,
            EnableFirstRunImportPrompt = false,
            StartEmptyWindow = isEmptyWindow,
            EnableAutoUpdateChecks = false,
            UpdateService = baseOptions.UpdateService,
            ConfigurationService = null,
            ConfigurationDebounceDelay = baseOptions.ConfigurationDebounceDelay,
            DisableConfigurationWatching = baseOptions.DisableConfigurationWatching,
            UseCustomWindowChrome = baseOptions.UseCustomWindowChrome,
            UseMacWindowControlsOverride = baseOptions.UseMacWindowControlsOverride,
            ShowResizeGripsOverride = baseOptions.ShowResizeGripsOverride,
            OwnsEphemeralProfile = false,
        };
    }

    /// <summary>
    /// Spawns and tracks a new independent workbench window (either via <see cref="WindowSpawnerOverride"/>
    /// or via the live <see cref="DesktopApplicationLifetime"/>). Returns <see langword="null"/> gracefully
    /// if the application scope is inactive or no desktop lifetime / spawner override is available.
    /// </summary>
    public Task<Workbench?> OpenNewWindowAsync(string? requestedPath = null, CancellationToken ct = default) =>
        OpenNewWindowAsync(requestedPath, additionalPaths: null, initialDiffFiles: null, ct);

    internal async Task<Workbench?> OpenNewWindowAsync(
        string? requestedPath,
        IReadOnlyList<string>? additionalPaths,
        CancellationToken ct = default) =>
        await OpenNewWindowAsync(requestedPath, additionalPaths, initialDiffFiles: null, ct).ConfigureAwait(false);

    internal async Task<Workbench?> OpenNewWindowAsync(
        string? requestedPath,
        IReadOnlyList<string>? additionalPaths,
        (string LeftPath, string RightPath)? initialDiffFiles,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!applicationScope.IsActive)
            return null;

        var childOptions = CreateChildWorkbenchOptions(requestedPath, additionalPaths, initialDiffFiles);

        if (WindowSpawnerOverride is { } customSpawner)
        {
            var spawned = await customSpawner(childOptions).ConfigureAwait(false);
            if (spawned is not null)
                RegisterWindow(spawned, window: null);
            return spawned;
        }

        DesktopApplicationLifetime? desktop = null;
        Func<Workbench?>? spawnOnUi = null;
        if (DesktopWindowSpawnerOnUiForTesting is { } testOnUiSpawner)
        {
            spawnOnUi = () =>
            {
                var spawned = testOnUiSpawner(childOptions);
                if (spawned is not null)
                    RegisterWindow(spawned, window: null);
                return spawned;
            };
        }
        else if (Application.Current?.Lifetime is DesktopApplicationLifetime liveDesktop)
        {
            desktop = liveDesktop;
            spawnOnUi = () => SpawnDesktopWindowOnUi(liveDesktop, childOptions);
        }

        if (spawnOnUi is null)
            return null;

        var dispatcher = ResolveUiDispatcher(desktop);
        if (dispatcher is null)
        {
            throw new InvalidOperationException(
                "Cannot open a new desktop window because no UI dispatcher is attached.");
        }

        if (!dispatcher.CheckAccess())
        {
            var tcs = new TaskCompletionSource<Workbench?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(static state => ((TaskCompletionSource<Workbench?>)state!).TrySetCanceled(), tcs);
            dispatcher.Post(() =>
            {
                if (ct.IsCancellationRequested || !applicationScope.IsActive)
                {
                    tcs.TrySetResult(null);
                    return;
                }
                try
                {
                    tcs.TrySetResult(spawnOnUi());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        return spawnOnUi();
    }

    /// <summary>
    /// Initiates off-UI teardown on every currently tracked <see cref="Workbench"/> and awaits completion
    /// bounded by <paramref name="timeout"/>. Returns <see langword="true"/> if all workbenches completed teardown
    /// before the deadline, or <see langword="false"/> if the timeout elapsed.
    /// </summary>
    public async Task<bool> DrainAllWorkbenchesAsync(TimeSpan timeout)
    {
        var snapshot = GetTrackedWorkbenchesSnapshot();
        if (snapshot.Count == 0)
            return true;

        List<Task> teardownTasks = [with(capacity: snapshot.Count)];
        for (int i = 0; i < snapshot.Count; i++)
        {
            try
            {
                teardownTasks.Add(snapshot[i].BeginTeardownAsync());
            }
            catch (Exception ex)
            {
                applicationScope.Diagnostics.RecordException(
                    DiagnosticCategories.Lifetime,
                    "multi_window.begin_teardown_failed",
                    ex,
                    applicationScope.ScopeId);
            }
        }

        if (teardownTasks.Count == 0)
            return true;

        var allTask = Task.WhenAll(teardownTasks);
        if (allTask.IsCompleted)
        {
            ObserveFaultedTeardown(allTask);
            return true;
        }

        if (timeout <= TimeSpan.Zero)
            return false;

        using var delayCts = new CancellationTokenSource();
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var winner = await Task.WhenAny(allTask, delayTask).ConfigureAwait(false);
        if (ReferenceEquals(winner, allTask))
        {
            delayCts.Cancel();
            ObserveFaultedTeardown(allTask);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Handles CLI arguments forwarded from a secondary launch of AwA.Code:
    /// - No explicit folder/file/diff targets (or explicit <c>--new-window</c> without a path): opens a new empty window
    ///   instead of duplicating or stealing focus from an already-open workspace window.
    /// - Explicit folder or <c>.code-workspace</c>: reuses and brings to front an existing window with that workspace open,
    ///   or opens a new window if not already open.
    /// - Explicit file(s) / <c>--diff</c>: routes to the owning workspace window or opens a new window.
    /// </summary>
    internal async Task<bool> HandleSecondaryInstanceArgumentsAsync(
        IReadOnlyList<string>? rawArgs,
        Window? preferredActiveWindow = null,
        Workbench? preferredFallbackWorkbench = null,
        CancellationToken ct = default)
    {
        if (!applicationScope.IsActive)
            return false;

        var request = WorkbenchOptions.ParseSecondaryLaunchArguments(rawArgs);
        if (!request.HasExplicitTargets)
        {
            var spawned = await OpenNewWindowAsync(requestedPath: null, ct).ConfigureAwait(false);
            if (spawned is null)
                return false;

            TryGetTrackedWindow(spawned, out var spawnedWindow);
            BringWindowToFront(new TrackedWindowEntry(spawnedWindow, spawned));
            return true;
        }

        if (request.DiffFiles is { } diffFiles)
        {
            var spawned = await OpenNewWindowAsync(requestedPath: null, additionalPaths: null, diffFiles, ct).ConfigureAwait(false);
            if (spawned is null)
                return false;

            TryGetTrackedWindow(spawned, out var spawnedWindow);
            BringWindowToFront(new TrackedWindowEntry(spawnedWindow, spawned));
            return true;
        }

        return await HandleExternalActivationPathsAsync(
            request.Paths,
            preferredActiveWindow: preferredActiveWindow,
            preferredFallbackWorkbench: preferredFallbackWorkbench,
            allowReplacingStartupRestoredWorkspaceForFolder: false,
            forceNewWindowForUnmatchedWorkspace: request.ForceNewWindow,
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// If an alive tracked window already has <paramref name="workspaceOrFolderPath"/> open, restores and activates
    /// that window and returns its <see cref="Workbench"/>; otherwise returns <see langword="null"/>.
    /// </summary>
    internal Workbench? TryFocusExistingWindowForWorkspace(
        string workspaceOrFolderPath,
        Workbench? excludingWorkbench = null)
    {
        var normalized = NormalizeWorkspaceMatchPath(workspaceOrFolderPath);
        if (normalized is null)
            return null;

        if (FindTrackedWindowForWorkspace(normalized, excludingWorkbench) is not { } existing)
            return null;

        BringWindowToFront(existing);
        return existing.Workbench;
    }

    /// <summary>
    /// Routes external OS file/folder/workspace activation requests (such as macOS Finder
    /// "Open With" / Dock drop <c>application:openURLs:</c> or single-instance forwarding)
    /// to the most appropriate existing workbench window or spawns a new window for folders/workspaces.
    /// </summary>
    internal async Task<bool> HandleExternalActivationPathsAsync(
        IReadOnlyList<string> rawPaths,
        Window? preferredActiveWindow = null,
        Workbench? preferredFallbackWorkbench = null,
        bool allowReplacingStartupRestoredWorkspaceForFolder = false,
        bool forceNewWindowForUnmatchedWorkspace = false,
        CancellationToken ct = default)
    {
        if (rawPaths is null || rawPaths.Count == 0 || !applicationScope.IsActive)
            return false;

        var seen = new HashSet<string>(Documents.PathComparer);
        List<string> workspaceTargets = [];
        List<string> fileTargets = [];

        for (int i = 0; i < rawPaths.Count; i++)
        {
            var raw = rawPaths[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string full;
            try
            {
                full = Path.GetFullPath(raw.Trim());
            }
            catch
            {
                continue;
            }

            if (Directory.Exists(full))
            {
                var trimmedDir = Path.TrimEndingDirectorySeparator(full);
                if (trimmedDir.Length > 0)
                    full = trimmedDir;
                if (seen.Add(full))
                    workspaceTargets.Add(full);
                continue;
            }

            if (!File.Exists(full))
                continue;

            if (!seen.Add(full))
                continue;

            if (Workbench.IsCodeWorkspaceFile(full))
                workspaceTargets.Add(full);
            else
                fileTargets.Add(full);
        }

        if (workspaceTargets.Count == 0 && fileTargets.Count == 0)
            return false;

        bool handledAny = false;
        bool reusedTargetWindowForWorkspace = false;
        List<(string TargetPath, TrackedWindowEntry Entry)> batchWorkspaceWindows = [];
        bool[] consumedFileTargets = fileTargets.Count == 0 ? Array.Empty<bool>() : new bool[fileTargets.Count];

        for (int i = 0; i < workspaceTargets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var targetPath = workspaceTargets[i];

            if (FindTrackedWindowForWorkspace(targetPath) is { } existing)
            {
                BringWindowToFront(existing);
                batchWorkspaceWindows.Add((targetPath, existing));
                handledAny = true;
                continue;
            }

            if (!forceNewWindowForUnmatchedWorkspace &&
                !reusedTargetWindowForWorkspace &&
                ResolvePreferredTrackedWindow(preferredActiveWindow, preferredFallbackWorkbench) is { } candidate &&
                ShouldReuseWindowForExternalWorkspace(candidate.Workbench, preferredFallbackWorkbench, allowReplacingStartupRestoredWorkspaceForFolder))
            {
                reusedTargetWindowForWorkspace = true;
                candidate.Workbench.MarkExternalFileActivated();
                if (candidate.Workbench.UiDispatcher.IsAlive && !candidate.Workbench.IsTeardownStarted)
                {
                    await candidate.Workbench.InvokeOnUiAsync(() =>
                    {
                        candidate.Workbench.DismissFirstRunWelcomeForExternalOpenOnUi();
                        return true;
                    }, ct).ConfigureAwait(false);
                }
                await candidate.Workbench.OpenCodeWorkspaceFileAsync(targetPath, ct).ConfigureAwait(false);
                // Flush the deferred workspace.switch UI callback (ResetTransientWorkspaceUiStateOnUi + LoadWorkspace kickoff)
                // before opening any same-batch files so files never race against transient UI resets.
                if (candidate.Workbench.UiDispatcher.IsAlive && !candidate.Workbench.IsTeardownStarted)
                {
                    await candidate.Workbench.InvokeOnUiAsync(() => true, ct).ConfigureAwait(false);
                }
                BringWindowToFront(candidate);
                batchWorkspaceWindows.Add((targetPath, candidate));
                handledAny = true;
                continue;
            }

            List<string>? initialFilesForSpawned = null;
            List<int>? initialFileIndices = null;
            if (fileTargets.Count > 0 && !Workbench.IsCodeWorkspaceFile(targetPath))
            {
                for (int f = 0; f < fileTargets.Count; f++)
                {
                    if (!consumedFileTargets[f] && IsPathWithinDirectory(fileTargets[f], targetPath))
                    {
                        initialFilesForSpawned ??= [];
                        initialFileIndices ??= [];
                        initialFilesForSpawned.Add(fileTargets[f]);
                        initialFileIndices.Add(f);
                    }
                }
            }

            var spawned = await OpenNewWindowAsync(targetPath, initialFilesForSpawned, ct).ConfigureAwait(false);
            if (spawned is not null)
            {
                if (initialFileIndices is not null)
                {
                    for (int k = 0; k < initialFileIndices.Count; k++)
                        consumedFileTargets[initialFileIndices[k]] = true;
                }
                TryGetTrackedWindow(spawned, out var spawnedWindow);
                var spawnedEntry = new TrackedWindowEntry(spawnedWindow, spawned);
                BringWindowToFront(spawnedEntry);
                batchWorkspaceWindows.Add((targetPath, spawnedEntry));
                handledAny = true;
            }
        }

        List<string> remainingFileTargets = [];
        for (int i = 0; i < fileTargets.Count; i++)
        {
            if (!consumedFileTargets[i])
                remainingFileTargets.Add(fileTargets[i]);
        }

        if (remainingFileTargets.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            List<(TrackedWindowEntry Entry, List<string> Files)> routedGroups = [];
            List<string> unmatchedFiles = [];

            for (int i = 0; i < remainingFileTargets.Count; i++)
            {
                var filePath = remainingFileTargets[i];
                var target = ResolveTargetWindowForExternalFile(
                    filePath,
                    batchWorkspaceWindows,
                    preferredActiveWindow,
                    preferredFallbackWorkbench);
                if (target is { } resolved)
                {
                    int groupIndex = -1;
                    for (int g = 0; g < routedGroups.Count; g++)
                    {
                        if (ReferenceEquals(routedGroups[g].Entry.Workbench, resolved.Workbench))
                        {
                            groupIndex = g;
                            break;
                        }
                    }

                    if (groupIndex >= 0)
                        routedGroups[groupIndex].Files.Add(filePath);
                    else
                        routedGroups.Add((resolved, [filePath]));
                }
                else
                {
                    unmatchedFiles.Add(filePath);
                }
            }

            for (int g = 0; g < routedGroups.Count; g++)
            {
                ct.ThrowIfCancellationRequested();
                var (entry, filesForWindow) = routedGroups[g];
                int opened = await entry.Workbench.OpenExternalFilesAsync(filesForWindow, ct).ConfigureAwait(false);
                BringWindowToFront(entry);
                if (opened > 0)
                    handledAny = true;
            }

            if (unmatchedFiles.Count > 0 && applicationScope.IsActive)
            {
                string[]? extraFiles = null;
                if (unmatchedFiles.Count > 1)
                {
                    extraFiles = new string[unmatchedFiles.Count - 1];
                    for (int i = 1; i < unmatchedFiles.Count; i++)
                        extraFiles[i - 1] = unmatchedFiles[i];
                }

                var spawned = await OpenNewWindowAsync(unmatchedFiles[0], extraFiles, ct).ConfigureAwait(false);
                if (spawned is not null)
                {
                    handledAny = true;
                    TryGetTrackedWindow(spawned, out var spawnedWindow);
                    BringWindowToFront(new TrackedWindowEntry(spawnedWindow, spawned));
                }
            }
        }

        return handledAny;
    }

    private bool TryGetTrackedWindow(Workbench workbench, out Window? window)
    {
        lock (gate)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (ReferenceEquals(entries[i].Workbench, workbench))
                {
                    window = entries[i].Window;
                    return true;
                }
            }
        }

        window = null;
        return false;
    }

    private static string? NormalizeWorkspaceMatchPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        try
        {
            var full = Path.GetFullPath(rawPath.Trim());
            var trimmed = Path.TrimEndingDirectorySeparator(full);
            return trimmed.Length > 0 ? trimmed : full;
        }
        catch
        {
            return null;
        }
    }

    private TrackedWindowEntry? FindTrackedWindowForWorkspace(
        string normalizedWorkspacePath,
        Workbench? excludingWorkbench = null)
    {
        var normalizedTarget = NormalizeWorkspaceMatchPath(normalizedWorkspacePath);
        if (normalizedTarget is null)
            return null;

        bool isWorkspaceFile = Workbench.IsCodeWorkspaceFile(normalizedTarget);
        lock (gate)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                if (!IsEntryAlive(entry) || ReferenceEquals(entry.Workbench, excludingWorkbench))
                    continue;

                if (isWorkspaceFile)
                {
                    var loadedWs = NormalizeWorkspaceMatchPath(entry.Workbench.CurrentCodeWorkspace?.FilePath);
                    if (loadedWs is not null && Documents.PathComparer.Equals(loadedWs, normalizedTarget))
                        return entry;

                    var initialWs = NormalizeWorkspaceMatchPath(entry.Workbench.InitialWorkspaceTargetPathForReuse);
                    if (initialWs is not null && Workbench.IsCodeWorkspaceFile(initialWs) &&
                        Documents.PathComparer.Equals(initialWs, normalizedTarget))
                    {
                        return entry;
                    }
                }
                else
                {
                    var folderPath = NormalizeWorkspaceMatchPath(entry.Workbench.WorkspaceFolderPath);
                    if (folderPath is not null && Documents.PathComparer.Equals(folderPath, normalizedTarget))
                        return entry;

                    if (folderPath is null)
                    {
                        var initialFolder = NormalizeWorkspaceMatchPath(entry.Workbench.InitialWorkspaceTargetPathForReuse);
                        if (initialFolder is not null && !Workbench.IsCodeWorkspaceFile(initialFolder) &&
                            Documents.PathComparer.Equals(initialFolder, normalizedTarget))
                        {
                            return entry;
                        }
                    }
                }
            }
        }

        return null;
    }

    private TrackedWindowEntry? ResolveTargetWindowForExternalFile(
        string filePath,
        IReadOnlyList<(string TargetPath, TrackedWindowEntry Entry)> batchWorkspaceWindows,
        Window? preferredActiveWindow,
        Workbench? preferredFallbackWorkbench)
    {
        // Prefer a workspace window opened or reused in the same activation batch when it owns the file,
        // even if its background LoadWorkspace() has not finished updating WorkspaceFolderPath yet.
        for (int i = batchWorkspaceWindows.Count - 1; i >= 0; i--)
        {
            var (targetPath, entry) = batchWorkspaceWindows[i];
            if (!IsEntryAlive(entry))
                continue;

            if (MatchesBatchWorkspaceTarget(targetPath, entry.Workbench, filePath))
                return entry;
        }

        TrackedWindowEntry[] snapshot;
        lock (gate)
            snapshot = entries.ToArray();

        if (snapshot.Length == 0)
            return null;

        TrackedWindowEntry? matchingFallback = null;
        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            if (!IsEntryAlive(entry))
                continue;

            if (!WorkspaceContainsPath(entry.Workbench, filePath))
                continue;

            if (preferredActiveWindow is not null && ReferenceEquals(entry.Window, preferredActiveWindow))
                return entry;

            matchingFallback ??= entry;
        }

        if (matchingFallback is { } matched)
            return matched;

        // If this batch opened/reused a workspace window and no existing window owns the file,
        // open the file in the batch's workspace window rather than jumping back to an older window.
        for (int i = batchWorkspaceWindows.Count - 1; i >= 0; i--)
        {
            if (IsEntryAlive(batchWorkspaceWindows[i].Entry))
                return batchWorkspaceWindows[i].Entry;
        }

        return ResolvePreferredTrackedWindowFromSnapshot(snapshot, preferredActiveWindow, preferredFallbackWorkbench);
    }

    private static bool MatchesBatchWorkspaceTarget(string targetPath, Workbench workbench, string fullFilePath)
    {
        if (WorkspaceContainsPath(workbench, fullFilePath))
            return true;

        if (!Workbench.IsCodeWorkspaceFile(targetPath))
            return IsPathWithinDirectory(fullFilePath, targetPath);

        var parentDir = Path.GetDirectoryName(targetPath);
        return !string.IsNullOrWhiteSpace(parentDir) && IsPathWithinDirectory(fullFilePath, parentDir);
    }

    private TrackedWindowEntry? ResolvePreferredTrackedWindow(
        Window? preferredActiveWindow,
        Workbench? preferredFallbackWorkbench)
    {
        TrackedWindowEntry[] snapshot;
        lock (gate)
            snapshot = entries.ToArray();

        return ResolvePreferredTrackedWindowFromSnapshot(snapshot, preferredActiveWindow, preferredFallbackWorkbench);
    }

    private static TrackedWindowEntry? ResolvePreferredTrackedWindowFromSnapshot(
        TrackedWindowEntry[] snapshot,
        Window? preferredActiveWindow,
        Workbench? preferredFallbackWorkbench)
    {
        if (preferredActiveWindow is not null)
        {
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                if (ReferenceEquals(snapshot[i].Window, preferredActiveWindow) && IsEntryAlive(snapshot[i]))
                    return snapshot[i];
            }
        }

        if (preferredFallbackWorkbench is not null)
        {
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                if (ReferenceEquals(snapshot[i].Workbench, preferredFallbackWorkbench) && IsEntryAlive(snapshot[i]))
                    return snapshot[i];
            }
        }

        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            if (IsEntryAlive(snapshot[i]))
                return snapshot[i];
        }

        return null;
    }

    private static bool IsEntryAlive(TrackedWindowEntry entry) =>
        !entry.Workbench.IsTeardownStarted &&
        entry.Workbench.WindowScope.IsActive &&
        (entry.Window is null || !entry.Window.IsClosed);

    private static bool ShouldReuseWindowForExternalWorkspace(
        Workbench candidate,
        Workbench? startupPrimaryWorkbench,
        bool allowReplacingStartupRestoredWorkspaceForFolder)
    {
        if (candidate.IsEmptyForExternalWorkspaceOpenOnUi)
            return true;

        return allowReplacingStartupRestoredWorkspaceForFolder &&
            startupPrimaryWorkbench is not null &&
            ReferenceEquals(candidate, startupPrimaryWorkbench) &&
            candidate.TabCount == 0;
    }

    private static bool WorkspaceContainsPath(Workbench workbench, string fullFilePath)
    {
        if (workbench.CurrentCodeWorkspace is { Folders.Count: > 0 } codeWorkspace)
        {
            for (int i = 0; i < codeWorkspace.Folders.Count; i++)
            {
                var root = codeWorkspace.Folders[i].ResolvedPath;
                if (!string.IsNullOrWhiteSpace(root) && IsPathWithinDirectory(fullFilePath, root))
                    return true;
            }
        }

        var folderPath = workbench.WorkspaceFolderPath;
        return !string.IsNullOrWhiteSpace(folderPath) && IsPathWithinDirectory(fullFilePath, folderPath);
    }

    internal static bool IsPathWithinDirectory(string fullPath, string directoryPath)
    {
        try
        {
            var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            if (normalizedDir.Length == 0)
                return false;
            if (Documents.PathComparer.Equals(normalizedPath, normalizedDir))
                return true;

            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (Path.EndsInDirectorySeparator(normalizedDir))
                return normalizedPath.StartsWith(normalizedDir, comparison);

            return normalizedPath.Length > normalizedDir.Length &&
                normalizedPath.StartsWith(normalizedDir, comparison) &&
                (normalizedPath[normalizedDir.Length] == Path.DirectorySeparatorChar ||
                 normalizedPath[normalizedDir.Length] == Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }
    }

    private IDispatcher? ResolveUiDispatcher(DesktopApplicationLifetime? desktop = null, Window? window = null)
    {
        if (window?.Host?.Dispatcher is { } windowDispatcher)
        {
            AttachUiDispatcher(windowDispatcher);
            return windowDispatcher;
        }

        desktop ??= Application.Current?.Lifetime as DesktopApplicationLifetime;
        if (desktop?.PlatformBackend?.Dispatcher is { } platformDispatcher)
        {
            AttachUiDispatcher(platformDispatcher);
            return platformDispatcher;
        }

        if (Volatile.Read(ref uiDispatcher) is { } attached)
            return attached;

        lock (gate)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var candidate = entries[i].Window?.Host?.Dispatcher ?? entries[i].Workbench.AttachedUiDispatcher;
                if (candidate is not null)
                {
                    Volatile.Write(ref uiDispatcher, candidate);
                    return candidate;
                }
            }
        }

        return Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
    }

    private void BringWindowToFront(TrackedWindowEntry entry)
    {
        var focusOverride = WindowFocusOverride;
        var window = entry.Window;
        var dispatcher = ResolveUiDispatcher(window: window);

        void FocusOnUi()
        {
            focusOverride?.Invoke(entry.Workbench, window);
            if (window is not null && !window.IsClosed)
                window.BringToFront();
        }

        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(FocusOnUi);
            return;
        }

        if (window is not null && dispatcher is null)
            return;

        FocusOnUi();
    }

    private void BringWindowToFront(Window? window)
    {
        if (window is null || window.IsClosed)
            return;

        var dispatcher = ResolveUiDispatcher(window: window);
        if (dispatcher is null)
            return;

        if (!dispatcher.CheckAccess())
        {
            dispatcher.Post(() =>
            {
                if (!window.IsClosed)
                    window.BringToFront();
            });
        }
        else
        {
            window.BringToFront();
        }
    }

    private Workbench SpawnDesktopWindowOnUi(DesktopApplicationLifetime desktop, WorkbenchOptions childOptions)
    {
        var childWorkbench = new Workbench(childOptions);
        childWorkbench.AttachMultiWindowCoordinator(this);

        bool useCustomChrome = childOptions.UseCustomWindowChrome;
        bool preferTransparentRoundedFrame = useCustomChrome && !OperatingSystem.IsWindows();
        var cascadedPosition = ComputeNextCascadedPosition(desktop);
        var windowTitle = BuildInitialWindowTitle(childOptions.InitialPath);

        var childWindow = new Window(new WindowOptions
        {
            Title = windowTitle,
            Size = new Size(1360, 840),
            MinWidth = 720,
            MinHeight = 420,
            Position = cascadedPosition,
            StartupLocation = WindowStartupLocation.Manual,
            Icon = windowIconProvider?.Invoke(),
            AppId = "com.awa.code",
            Decorations = Workbench.ResolveWindowDecorations(
                useCustomChrome,
                OperatingSystem.IsWindows(),
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)),
            TransparentBackground = preferTransparentRoundedFrame,
        })
        {
            Content = childWorkbench,
        };

        if (configureWindowOpened is { } onOpened)
            childWindow.Opened += onOpened;

        RegisterWindow(childWorkbench, childWindow);
        childWindow.Show();
        return childWorkbench;
    }

    private void HandleNativeWindowClosed(Workbench workbench)
    {
        UnregisterWorkbench(workbench);
        try
        {
            _ = workbench.BeginTeardownAsync();
        }
        catch (Exception ex)
        {
            applicationScope.Diagnostics.RecordException(
                DiagnosticCategories.Lifetime,
                "multi_window.close_teardown_failed",
                ex,
                applicationScope.ScopeId);
        }
    }

    private Point ComputeNextCascadedPosition(DesktopApplicationLifetime desktop)
    {
        int step = (Interlocked.Increment(ref cascadeCounter) % MaxCascadeCycle) + 1;

        Window? anchor = desktop.ActiveWindow ?? desktop.MainWindow;
        if (anchor is null || anchor.IsClosed)
        {
            lock (gate)
            {
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (entries[i].Window is { IsClosed: false } candidate)
                    {
                        anchor = candidate;
                        break;
                    }
                }
            }
        }

        if (anchor is not null && !anchor.IsClosed)
        {
            var pos = anchor.Position;
            if (float.IsFinite(pos.X) && float.IsFinite(pos.Y) && (pos.X > 0f || pos.Y > 0f))
                return new Point(pos.X + CascadeStepPx, pos.Y + CascadeStepPx);
        }

        return new Point(
            DefaultCascadeBaseX + step * CascadeStepPx,
            DefaultCascadeBaseY + step * CascadeStepPx);
    }

    private static string BuildInitialWindowTitle(string? initialPath)
    {
        if (string.IsNullOrWhiteSpace(initialPath))
            return "AwA.Code";

        var trimmed = Path.TrimEndingDirectorySeparator(initialPath.Trim());
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? "AwA.Code" : $"{leaf} — AwA.Code";
    }

    private void ObserveFaultedTeardown(Task allTask)
    {
        if (allTask.IsFaulted && allTask.Exception is { } agg)
        {
            applicationScope.Diagnostics.RecordException(
                DiagnosticCategories.Lifetime,
                "multi_window.drain_faulted",
                agg.Flatten().InnerException ?? agg,
                applicationScope.ScopeId);
        }
    }
}

public sealed partial class Workbench
{
    private MultiWindowCoordinator? multiWindowCoordinator;

    internal MultiWindowCoordinator? MultiWindowCoordinator
    {
        get => Volatile.Read(ref multiWindowCoordinator);
        set => Volatile.Write(ref multiWindowCoordinator, value);
    }

    /// <summary>
    /// Optional test/host hook overriding <see cref="OpenNewWindowAsync"/> without requiring a desktop lifetime.
    /// </summary>
    public Func<string?, Task<Workbench?>>? OpenNewWindowHandler { get; set; }

    internal void AttachMultiWindowCoordinator(MultiWindowCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        Volatile.Write(ref multiWindowCoordinator, coordinator);
        if (Volatile.Read(ref dispatcher) is { } currentDispatcher)
            coordinator.AttachUiDispatcher(currentDispatcher);
    }

    /// <summary>
    /// Opens a new independent AwA.Code window (optionally targeting <paramref name="initialPath"/>).
    /// Delegates to <see cref="OpenNewWindowHandler"/> or the attached <see cref="MultiWindowCoordinator"/>;
    /// when running headless without a coordinator, notifies cleanly and returns <see langword="null"/>.
    /// </summary>
    public async Task<Workbench?> OpenNewWindowAsync(string? initialPath = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsTeardownStarted || !WindowScope.IsActive)
            return null;

        if (OpenNewWindowHandler is { } handler)
            return await handler(initialPath).ConfigureAwait(false);

        if (Volatile.Read(ref multiWindowCoordinator) is { } coordinator)
        {
            var opened = await coordinator.OpenNewWindowAsync(initialPath, ct).ConfigureAwait(false);
            if (opened is not null)
                return opened;
        }

        NotifyWindowMessageThreadSafe(
            NotificationSeverity.Info,
            L("multiWindow.unsupported"));
        return null;
    }

    /// <summary>
    /// Validates <paramref name="folderPath"/> and opens it in a new independent AwA.Code window.
    /// </summary>
    public Task<Workbench?> OpenFolderInNewWindowAsync(string folderPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            NotifyWindowMessageThreadSafe(NotificationSeverity.Warning, L("multiWindow.folderPathRequired"));
            return Task.FromResult<Workbench?>(null);
        }

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim()));
        }
        catch (Exception ex)
        {
            NotifyWindowMessageThreadSafe(NotificationSeverity.Warning, L("multiWindow.invalidFolderPath", ex.Message));
            return Task.FromResult<Workbench?>(null);
        }

        if (!Directory.Exists(fullPath))
        {
            NotifyWindowMessageThreadSafe(NotificationSeverity.Warning, L("multiWindow.folderNotFound", fullPath));
            return Task.FromResult<Workbench?>(null);
        }

        if (Volatile.Read(ref multiWindowCoordinator) is { } coordinator &&
            coordinator.TryFocusExistingWindowForWorkspace(fullPath) is { } existingWindow)
        {
            return Task.FromResult<Workbench?>(existingWindow);
        }

        return OpenNewWindowAsync(fullPath, ct);
    }

    private void NotifyWindowMessageThreadSafe(NotificationSeverity severity, string message)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (uiDispatcher.CheckAccess())
            ShowNotificationOnUi(severity, message, source: L("multiWindow.source"));
        else if (uiDispatcher.IsAlive)
            Post(() => ShowNotificationOnUi(severity, message, source: L("multiWindow.source")));
    }
}
