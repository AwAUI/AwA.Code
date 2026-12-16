using System.Diagnostics;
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
    private int cascadeCounter;

    public MultiWindowCoordinator(
        ApplicationScope applicationScope,
        WorkbenchOptions baseOptions,
        Func<Bitmap?>? windowIconProvider = null,
        Action<Window>? configureWindowOpened = null)
    {
        this.applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        this.baseOptions = baseOptions ?? throw new ArgumentNullException(nameof(baseOptions));
        this.windowIconProvider = windowIconProvider;
        this.configureWindowOpened = configureWindowOpened;
    }

    public ApplicationScope ApplicationScope => applicationScope;

    public WorkbenchOptions BaseOptions => baseOptions;

    /// <summary>
    /// Optional custom window-spawning delegate used by headless tests (or custom hosts) to instantiate
    /// and mount child <see cref="Workbench"/> instances without requiring a live OS desktop lifetime.
    /// </summary>
    public Func<WorkbenchOptions, Task<Workbench?>>? WindowSpawnerOverride { get; set; }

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
    public WorkbenchOptions CreateChildWorkbenchOptions(string? requestedPath = null)
    {
        string? normalizedPath = null;
        if (!string.IsNullOrWhiteSpace(requestedPath))
            normalizedPath = Path.GetFullPath(requestedPath.Trim());

        return new WorkbenchOptions
        {
            InitialPath = normalizedPath,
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
            EnableWorkspaceTrustStartupPrompt = string.IsNullOrWhiteSpace(requestedPath) ? false : baseOptions.EnableWorkspaceTrustStartupPrompt,
            EnableFirstRunImportPrompt = false,
            StartEmptyWindow = string.IsNullOrWhiteSpace(requestedPath),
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
    public async Task<Workbench?> OpenNewWindowAsync(string? requestedPath = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!applicationScope.IsActive)
            return null;

        var childOptions = CreateChildWorkbenchOptions(requestedPath);

        if (WindowSpawnerOverride is { } customSpawner)
        {
            var spawned = await customSpawner(childOptions).ConfigureAwait(false);
            if (spawned is not null)
                RegisterWindow(spawned, window: null);
            return spawned;
        }

        if (Application.Current?.Lifetime is not DesktopApplicationLifetime desktop)
            return null;

        var uiDispatcher = Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (uiDispatcher is not null && !uiDispatcher.CheckAccess())
        {
            var tcs = new TaskCompletionSource<Workbench?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(static state => ((TaskCompletionSource<Workbench?>)state!).TrySetCanceled(), tcs);
            uiDispatcher.Post(() =>
            {
                if (ct.IsCancellationRequested || !applicationScope.IsActive)
                {
                    tcs.TrySetResult(null);
                    return;
                }
                try
                {
                    tcs.TrySetResult(SpawnDesktopWindowOnUi(desktop, childOptions));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        return SpawnDesktopWindowOnUi(desktop, childOptions);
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
            Decorations = useCustomChrome ? WindowDecorations.None : WindowDecorations.System,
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
