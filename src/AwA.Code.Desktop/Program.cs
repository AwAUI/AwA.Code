using System.Diagnostics;
using System.Globalization;
using AwA.Arc;
using AwA.Arc.Themes.Corners;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Updates;
using AwA.Code.Desktop.Foundation;
using AwA.Code.Desktop.Localization;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using AwAUI.WebView.Desktop;

namespace AwA.Code.Desktop;

public sealed class CodeApplication : Application
{
    private readonly record struct QueuedExternalActivation(
        IReadOnlyList<string> Paths,
        IReadOnlyList<string>? SecondaryInstanceArgs,
        Window? PreferredActiveWindow,
        Workbench? FallbackWorkbench,
        bool AllowReplaceStartupRestored);

    private WorkbenchOptions options = new();
    private ApplicationScope? applicationScope;
    private MultiWindowCoordinator? multiWindowCoordinator;
    private Workbench? mainWorkbench;
    private Window? mainWindowRef;
    private Bitmap? windowIcon;
    private string? runtimeDiagLogPath;
    private Task<string?>? startupTerminalPathTask;
    private UiLocalizer? startupLocalizer;
    private readonly Lock externalActivationGate = new();
    private readonly Queue<AppActivationArgs> pendingExternalActivations = new();
    private readonly Queue<IReadOnlyList<string>> pendingSecondaryActivations = new();
    private readonly Queue<QueuedExternalActivation> queuedExternalActivations = new();
    private IAppActivationService? externalActivationService;
    private CancellationTokenSource? externalActivationShutdownCts;
    private Task externalActivationPumpTask = Task.CompletedTask;
    private bool externalActivationPumpRunning;
    private bool externalActivationReady;
    private bool initialExternalActivationConsumed;
    private bool externalActivationShuttingDown;
    private long startupTicksMs = Environment.TickCount64;
    private Task lastExternalActivationTask = Task.CompletedTask;

    public ApplicationScope? ApplicationScope => applicationScope;
    internal MultiWindowCoordinator? MultiWindowCoordinator => multiWindowCoordinator;
    internal Task LastExternalActivationTaskForTesting => Volatile.Read(ref lastExternalActivationTask);

    private bool HadExplicitCliPathArgs =>
        !options.RestorePreviousWorkspaceOnStartup &&
        (options.InitialPath is not null || options.InitialDiffFiles is not null);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--export-language-pack-source"])
        {
            CommunityWorkbenchCatalog.WriteSourceCatalog(Console.OpenStandardOutput());
            Console.WriteLine();
            return 0;
        }

#if AWACODE_CHAT_STAGE_B_PROBE
        var opts = args is ["--chat-stage-b-probe", var sandbox]
            ? ChatStageBStartup(sandbox)
            : WorkbenchOptions.FromArgs(args);
#else
        var opts = WorkbenchOptions.FromArgs(args);
#endif
        if (opts.ShowVersion)
        {
            Console.WriteLine(WorkbenchOptions.FormatVersionText());
            return 0;
        }
        if (opts.ShowHelp)
        {
            Console.WriteLine(WorkbenchOptions.FormatHelpText());
            return 0;
        }

        if (opts.InvalidDisplayLocaleArgument)
        {
            Console.Error.WriteLine("Invalid --locale argument. Use 'auto' or a language tag such as 'en' or 'zh-CN'.");
            return 2;
        }

        WindowsJumpListService.InitializeProcessAppUserModelId();

        string profile = opts.ProfileDirectory ?? WorkbenchOptions.DefaultApplicationProfileDirectory;
        var app = new CodeApplication();
        SingleInstanceGuard? singleInstanceGuard = null;
        bool useSingleInstance =
            !WorkbenchOptions.IsSingleInstanceDisabledByEnvironment() &&
            opts.ChatStageBExtensions.Count == 0 &&
            !opts.OwnsEphemeralProfile;
        if (useSingleInstance)
        {
            var channelId = WorkbenchOptions.BuildSingleInstanceAppId(profile);
            var forwardArgs = WorkbenchOptions.PrepareArgumentsForSingleInstanceForwarding(args, Directory.GetCurrentDirectory());
            try
            {
                singleInstanceGuard = SingleInstanceGuard.TryAcquire(
                    channelId,
                    forwardArgs,
                    onSecondaryInstance: app.OnSecondaryInstanceActivated,
                    forwardArguments: true);
                if (!singleInstanceGuard.IsPrimaryInstance && singleInstanceGuard.ForwardedToPrimary)
                {
                    singleInstanceGuard.Dispose();
                    return 0;
                }
            }
            catch
            {
                // Single-instance coordination is best-effort; never block launching the IDE.
                singleInstanceGuard?.Dispose();
                singleInstanceGuard = null;
            }
        }
        using var ownedSingleInstanceGuard = singleInstanceGuard;

        int ignoredMessages = 0;
        var localizer = WorkbenchLocalization.Create(profile, opts.DisplayLocaleOverride,
            reportIgnoredMessages: count => ignoredMessages = count);
        opts = opts.ResolveStartupWorkspaceRestore();
        // Run Unix login-shell environment capture off the UI thread so window creation & first frame never block on zsh/bash startup.
        var terminalPathTask = opts.ChatStageBExtensions.Count == 0
            ? ShellEnvironmentBootstrap.StartDesktopEnvironmentLoadInBackground()
            : null;
        app.options = opts;
        app.startupTerminalPathTask = terminalPathTask;
        app.startupLocalizer = localizer;
        app.InitializeRuntimeDiagnostics();
        if (ignoredMessages > 0)
            app.AppendRuntimeDiag($"localization.ignored_community_messages count={ignoredMessages}");
        if (localizer.Locale.InvalidProfilePreference)
            app.AppendRuntimeDiag("localization.invalid_profile_preference");
        // Pre-register Arc + Workbench stylesheets in exact cascade order and pre-parse them (plus system font
        // directories and welcome logo PNG) on background cores while platform/GPU setup runs on the main thread.
        StartStartupPrewarmInBackground();

        try
        {
#if AWAUI_WEBVIEW_LINUX
            using var gtk = ShouldPreferGtkHost(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
                Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND")) && AwAUI.Linux.Gtk.GtkPlatform.IsAvailable
                ? new AwAUI.Linux.Gtk.GtkPlatform() : null;
#endif
            using var builder = AwAppBuilder.Create().UseAppId("com.awa.code");
#if AWAUI_WEBVIEW_LINUX
            if (gtk is not null)
                builder.UsePlatform(gtk);
#endif
            builder.UseGpuRenderer(!args.Contains("--software"))
                .UseWebView(static web =>
                {
                    // Keep the host chosen above. WebView registration can otherwise replace it with GTK.
                    web.PreferGtkHostOnWayland = false;
                    web.RegisterCustomScheme("awaview");
                });
            return builder.RunApplication(app, args);
        }
        finally
        {
            // Runs after the UI event loop exits: cleanly drains off-UI window/host teardown
            // and records sanitized diagnostics if shutdown times out or faults.
            _ = app.DrainShutdownOnExit(TimeSpan.FromSeconds(5));
        }
    }

    internal static bool ShouldPreferGtkHost(string? waylandDisplay, string? backend) =>
        !string.IsNullOrEmpty(waylandDisplay)
        && !string.Equals(backend, "wayland", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(backend, "x11", StringComparison.OrdinalIgnoreCase);

#if AWACODE_CHAT_STAGE_B_PROBE
    private static WorkbenchOptions ChatStageBStartup(string path)
    {
        string root = Path.GetFullPath(path);
        if (!Path.GetFileName(root).StartsWith("awa-chat-stage-b-", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(root, "isolated-chat-stage-b")))
            throw new InvalidOperationException("Use the isolated chat-stage-b runner.");
        return new WorkbenchOptions
        {
            InitialPath = Path.Combine(root, "workspace"),
            ProfileDirectory = Path.Combine(root, "profile"),
            ExtensionHostDirectory = Path.Combine(root, "bundle"),
            IsWorkspaceTrusted = true,
            DisplayLocaleOverride = "en",
            ChatStageBExtensions =
            [Path.Combine(root, "extensions", "codex"), Path.Combine(root, "extensions", "fixture")],
        };
    }
#endif

    private void InitializeRuntimeDiagnostics()
    {
        try
        {
            var profileDir = string.IsNullOrWhiteSpace(options.ProfileDirectory)
                ? WorkbenchOptions.DefaultApplicationProfileDirectory
                : options.ProfileDirectory;
            Directory.CreateDirectory(profileDir);
            var logPath = Path.Combine(profileDir, "runtime-diag.log");
            runtimeDiagLogPath = logPath;

            if (OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWAUI_WIN32_LOG")))
                Environment.SetEnvironmentVariable("AWAUI_WIN32_LOG", logPath);
            // AwAUI's Linux backends append backend choice, X11/XI2/visual/SHM state, renderer and a11y status here.
            if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWAUI_LINUX_LOG")))
                Environment.SetEnvironmentVariable("AWAUI_LINUX_LOG", logPath);

            // Truncate oversized diagnostic logs on startup so disk usage stays bounded.
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                File.WriteAllText(logPath, string.Empty);

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                AppendRuntimeDiag($"[UnhandledException] terminating={e.IsTerminating} {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) =>
                AppendRuntimeDiag($"[UnobservedTaskException] {e.Exception}");
        }
        catch
        {
            // Diagnostics are strictly best-effort.
        }
    }

    private void AppendRuntimeDiag(string line)
    {
        var path = runtimeDiagLogPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            File.AppendAllText(path, string.Create(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:O}] {line}{Environment.NewLine}"));
        }
        catch
        {
            // Best-effort only.
        }
    }

    private static void StartStartupPrewarmInBackground()
    {
        try
        {
            AppTheme.Use("arc");
            ArcControls.Register();
            ArcTheme.Register();
            AwA.Arc.GradientMesh.ArcGradientMeshControls.Register();
            AwA.Arc.Terminal.ArcTerminalControls.Register();
            Workbench.RegisterGlobalAppStyleSheet();
        }
        catch
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var sheets = AppStyleSheets.Registered;
                if (sheets.Count > 1)
                {
                    Parallel.For(0, sheets.Count, i => { _ = sheets[i].StyleSheet; });
                }
                else if (sheets.Count == 1)
                {
                    _ = sheets[0].StyleSheet;
                }
            }
            catch
            {
                // Pre-parsing is strictly best-effort; RenderPipeline parses lazily on demand.
            }
        });

        _ = Task.Run(() =>
        {
            try
            {
                _ = AwAUI.Text.SystemFonts.Default.FontFiles;
                _ = AppBranding.LogoImageSource;
            }
            catch
            {
                // Best-effort font & logo prewarm.
            }
        });
    }

    public override void Initialize()
    {
        AppTheme.Use("arc");
        ArcControls.Register();
        ArcTheme.Register();
        AwA.Arc.GradientMesh.ArcGradientMeshControls.Register();
        ArcTheme.Apply(t => t.Dark().Accent("#0078d4").Compact().HalfCorners());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is not DesktopApplicationLifetime desktop) return;

        applicationScope ??= options.ApplicationScope ?? WorkbenchCompositionRoot.CreateApplicationScope(options.Diagnostics, localizer: startupLocalizer);
        var effectiveProfileDir = string.IsNullOrWhiteSpace(options.ProfileDirectory)
            ? WorkbenchOptions.DefaultApplicationProfileDirectory
            : options.ProfileDirectory;
        var sharedUpdateService = options.UpdateService;
        if (sharedUpdateService is null)
        {
            sharedUpdateService = new AppUpdateService(
                effectiveProfileDir,
                diagnostics: applicationScope.Diagnostics,
                localizer: applicationScope.Localizer);
            applicationScope.RegisterAsyncDisposable(sharedUpdateService, "app_update_service");
        }

        var windowOptions = options with
        {
            ApplicationScope = options.ApplicationScope ?? applicationScope,
            UpdateService = sharedUpdateService,
        };

        var platformDispatcher = desktop.PlatformBackend?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (platformDispatcher is not null)
            Reactive.DefaultDispatcher = platformDispatcher;

        // macOS apps use Info.plist / AppIcon.icns; AwAUI.MacOS ignores WindowOptions.Icon, so skip decoding 256x256 PNG on startup.
        if (!OperatingSystem.IsMacOS())
            windowIcon ??= AppBranding.CreateWindowIconBitmap();
        multiWindowCoordinator = new MultiWindowCoordinator(
            applicationScope,
            windowOptions,
            windowIconProvider: () => windowIcon,
            configureWindowOpened: ConfigureOpenedWindow,
            uiDispatcher: platformDispatcher);

        mainWorkbench = new Workbench(windowOptions);
        bool useCustomChrome = windowOptions.UseCustomWindowChrome;
        bool preferTransparentRoundedFrame = useCustomChrome && !OperatingSystem.IsWindows();
        var mainWindow = new Window(new WindowOptions
        {
            Title = "AwA.Code",
            Size = new Size(1360, 840),
            MinWidth = 720,
            MinHeight = 420,
            Icon = windowIcon,
            AppId = "com.awa.code",
            Decorations = Workbench.ResolveWindowDecorations(
                useCustomChrome,
                OperatingSystem.IsWindows(),
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)),
            TransparentBackground = preferTransparentRoundedFrame,
        }) { Content = mainWorkbench };

        mainWindowRef = mainWindow;
        mainWindow.Opened += ConfigureOpenedWindow;
        multiWindowCoordinator.RegisterWindow(mainWorkbench, mainWindow);
        startupTicksMs = Environment.TickCount64;
        AttachExternalActivationService(DesktopServices.Activation);

        if (OperatingSystem.IsMacOS() &&
            string.Equals(effectiveProfileDir, WorkbenchOptions.DefaultApplicationProfileDirectory, StringComparison.Ordinal))
        {
            var workbenchRef = mainWorkbench;
            var pathTask = startupTerminalPathTask;
            _ = Task.Run(async () =>
            {
                try
                {
                    var resolvedPath = pathTask is not null
                        ? await pathTask.ConfigureAwait(false)
                        : null;
                    if (MacShellCommandFirstRun.TryInstall(effectiveProfileDir, resolvedPath, workbenchRef.Localizer) is { } cliResult &&
                        (!cliResult.Success || cliResult.RequiresShellRestart))
                    {
                        workbenchRef.ShowNotificationOnUi(
                            cliResult.Success ? NotificationSeverity.Info : NotificationSeverity.Warning,
                            cliResult.Message, source: workbenchRef.L("misc.shellCommandSource"));
                    }
                }
                catch
                {
                    // First-run CLI symlink installation is strictly best-effort.
                }
            });
        }

        desktop.MainWindow = mainWindow;
    }

    private void ConfigureOpenedWindow(Window openedWindow)
    {
        if (openedWindow.Host?.Dispatcher is { } hostDispatcher)
        {
            Reactive.DefaultDispatcher ??= hostDispatcher;
            multiWindowCoordinator?.AttachUiDispatcher(hostDispatcher);
        }

        if (ReferenceEquals(openedWindow, mainWindowRef))
            MarkExternalActivationReadyAndFlush();

        if (openedWindow.Host is not { } host) return;
        if (openedWindow.Options.TransparentBackground &&
            openedWindow.Capabilities.HasFlag(WindowCapabilities.TransparentBackground))
        {
            host.ClearColor = Color.Transparent;
            host.Root.RootElement.SetStyleOverride("background-color", "transparent");
        }
        else
        {
            host.ClearColor = new Color(24, 24, 24, 255);
        }

        // Match VS Code's sleek auto-fading overlay scrollbars on Windows instead of bright classic bars.
        host.Pipeline.ScrollbarStyle = ScrollbarStyle.Overlay;

        if (OperatingSystem.IsLinux() && host.Root.Input.Clipboard is not LinuxSystemClipboard)
            host.Root.Input.Clipboard = new LinuxSystemClipboard(host.Root.Input.Clipboard, host.Dispatcher);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            bool loggedFirstFrame = false;
            int slowFramesLogged = 0;
            host.FrameCompleted += h =>
            {
                var f = h.LastFrame;
                if (!loggedFirstFrame)
                {
                    loggedFirstFrame = true;
                    AppendRuntimeDiag(string.Create(CultureInfo.InvariantCulture,
                        $"[FirstFrame] backend='{h.BackendName}' total={f.TotalMs:F1}ms build={f.BuildMs:F1}ms raster={f.RasterMs:F1}ms pipe={f.Pipeline}"));
                }
                else if (f.TotalMs >= 250.0 && slowFramesLogged < 32)
                {
                    slowFramesLogged++;
                    AppendRuntimeDiag(string.Create(CultureInfo.InvariantCulture,
                        $"[SlowFrame #{f.Frame}] backend='{h.BackendName}' total={f.TotalMs:F1}ms build={f.BuildMs:F1}ms raster={f.RasterMs:F1}ms pipe={f.Pipeline}"));
                }
            };
        }
    }

    internal void AttachForTesting(ApplicationScope scope, Workbench? workbench = null)
    {
        applicationScope = scope ?? throw new ArgumentNullException(nameof(scope));
        mainWorkbench = workbench;
        if (workbench?.MultiWindowCoordinator is { } existingCoordinator)
            multiWindowCoordinator = existingCoordinator;
    }

    internal void AttachForTesting(ApplicationScope scope, MultiWindowCoordinator coordinator, Workbench? workbench = null)
    {
        applicationScope = scope ?? throw new ArgumentNullException(nameof(scope));
        multiWindowCoordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        mainWorkbench = workbench;
    }

    internal void ConfigureOptionsForTesting(WorkbenchOptions testOptions)
    {
        options = testOptions ?? throw new ArgumentNullException(nameof(testOptions));
        startupTicksMs = Environment.TickCount64;
    }

    internal void AttachExternalActivationForTesting(IAppActivationService service, bool markReady = true)
    {
        AttachExternalActivationService(service);
        if (markReady)
            MarkExternalActivationReadyAndFlush();
    }

    internal void MarkExternalActivationReadyForTesting() => MarkExternalActivationReadyAndFlush();

    internal void DeliverSecondaryInstanceForTesting(IReadOnlyList<string> forwardedArgs) =>
        OnSecondaryInstanceActivated(new SingleInstanceActivation(forwardedArgs ?? Array.Empty<string>(), DateTimeOffset.UtcNow));

    private void OnSecondaryInstanceActivated(SingleInstanceActivation activation)
    {
        if (activation is null)
            return;

        var argsCopy = activation.Arguments is { Count: > 0 } raw
            ? raw.ToArray()
            : Array.Empty<string>();

        lock (externalActivationGate)
        {
            if (externalActivationShuttingDown)
                return;

            if (!externalActivationReady)
            {
                pendingSecondaryActivations.Enqueue(argsCopy);
                return;
            }

            EnqueueReadySecondaryActivationLocked(argsCopy);
        }
    }

    private void AttachExternalActivationService(IAppActivationService service)
    {
        ArgumentNullException.ThrowIfNull(service);

        IAppActivationService? previous;
        lock (externalActivationGate)
        {
            if (ReferenceEquals(externalActivationService, service))
                return;
            previous = externalActivationService;
            externalActivationService = service;
            initialExternalActivationConsumed = false;
            externalActivationShuttingDown = false;
        }

        if (previous is not null)
            previous.Activated -= OnExternalActivationReceived;

        service.Activated += OnExternalActivationReceived;
    }

    private Task DetachExternalActivationService()
    {
        IAppActivationService? service;
        CancellationTokenSource? shutdownCts;
        Task inFlightPump;
        lock (externalActivationGate)
        {
            externalActivationShuttingDown = true;
            service = externalActivationService;
            externalActivationService = null;
            pendingExternalActivations.Clear();
            pendingSecondaryActivations.Clear();
            queuedExternalActivations.Clear();
            externalActivationReady = false;
            shutdownCts = externalActivationShutdownCts;
            inFlightPump = externalActivationPumpTask;
        }

        if (service is not null)
            service.Activated -= OnExternalActivationReceived;

        if (shutdownCts is not null)
        {
            try { shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        return inFlightPump;
    }

    private void MarkExternalActivationReadyAndFlush()
    {
        lock (externalActivationGate)
        {
            if (externalActivationShuttingDown)
                return;

            externalActivationReady = true;
            if (!initialExternalActivationConsumed)
            {
                initialExternalActivationConsumed = true;
                var initialActivation = externalActivationService?.InitialActivation;
                if (initialActivation is not null && !IsCliDerivedInitialActivation(initialActivation))
                    EnqueueReadyExternalActivationLocked(initialActivation);
            }

            while (pendingExternalActivations.Count > 0)
                EnqueueReadyExternalActivationLocked(pendingExternalActivations.Dequeue());

            while (pendingSecondaryActivations.Count > 0)
                EnqueueReadySecondaryActivationLocked(pendingSecondaryActivations.Dequeue());
        }
    }

    private void OnExternalActivationReceived(AppActivationArgs activationArgs)
    {
        if (activationArgs is null)
            return;

        lock (externalActivationGate)
        {
            if (externalActivationShuttingDown)
                return;

            if (!externalActivationReady)
            {
                pendingExternalActivations.Enqueue(activationArgs);
                return;
            }

            EnqueueReadyExternalActivationLocked(activationArgs);
        }
    }

    private bool IsCliDerivedInitialActivation(AppActivationArgs initialActivation)
    {
        if (HadExplicitCliPathArgs)
            return true;

        var cliArgs = options.RawCliArgs;
        if (cliArgs.Count == 0)
            return false;

        var cliParsed = DesktopAppActivationService.ParseArguments(cliArgs);
        if (cliParsed is not null && MatchesActivationPayload(initialActivation, cliParsed))
            return true;

        // Also guard CLI option path values (e.g. --user-data-dir <dir>, --ext-host-dir <dir>,
        // --node <exe>, --native-extension-dev <dir>) if ParseArguments evaluated differently
        // (for instance if a relative path's existence changed between startup and flush).
        var initialPaths = ExtractExternalActivationPaths(initialActivation);
        if (initialPaths.Count == 0)
            return false;

        for (int i = 0; i < initialPaths.Count; i++)
        {
            if (!MatchesAnyCliTokenOrOptionPath(initialPaths[i], cliArgs))
                return false;
        }

        return true;
    }

    private static bool MatchesActivationPayload(AppActivationArgs a, AppActivationArgs b)
    {
        if (a.Kind != b.Kind)
            return false;

        if (a.Kind == AppActivationKind.Uri)
            return a.Uri == b.Uri;

        var aPaths = ExtractExternalActivationPaths(a);
        var bPaths = ExtractExternalActivationPaths(b);
        if (aPaths.Count == 0 || aPaths.Count != bPaths.Count)
            return false;

        for (int i = 0; i < aPaths.Count; i++)
        {
            if (!PathsEqualBestEffort(aPaths[i], bPaths[i]))
                return false;
        }

        return true;
    }

    private bool MatchesAnyCliTokenOrOptionPath(string candidatePath, IReadOnlyList<string> cliArgs)
    {
        if (MatchesOptionalPath(candidatePath, options.ProfileDirectory) ||
            MatchesOptionalPath(candidatePath, options.ExtensionHostDirectory) ||
            MatchesOptionalPath(candidatePath, options.NodeExecutable) ||
            MatchesOptionalPath(candidatePath, options.NativeExtensionDevelopmentPath))
        {
            return true;
        }

        for (int i = 0; i < cliArgs.Count; i++)
        {
            var token = cliArgs[i];
            if (string.IsNullOrWhiteSpace(token))
                continue;
            var trimmed = token.Trim();
            if (trimmed.StartsWith('-'))
                continue;
            if (PathsEqualBestEffort(candidatePath, trimmed))
                return true;
        }

        return false;
    }

    private static bool MatchesOptionalPath(string candidatePath, string? configuredPath) =>
        !string.IsNullOrWhiteSpace(configuredPath) && PathsEqualBestEffort(candidatePath, configuredPath);

    private static bool PathsEqualBestEffort(string left, string right)
    {
        if (Documents.PathComparer.Equals(left, right))
            return true;
        try
        {
            var leftFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim()));
            var rightFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim()));
            return Documents.PathComparer.Equals(leftFull, rightFull);
        }
        catch
        {
            return false;
        }
    }

    private void EnqueueReadyExternalActivationLocked(AppActivationArgs activationArgs)
    {
        var paths = ExtractExternalActivationPaths(activationArgs);
        if (paths.Count == 0 || multiWindowCoordinator is null)
            return;

        bool allowReplaceStartupRestored =
            options.RestorePreviousWorkspaceOnStartup &&
            (Environment.TickCount64 - startupTicksMs) <= 5_000;
        var preferredActiveWindow = (Lifetime as DesktopApplicationLifetime)?.ActiveWindow;
        var fallbackWorkbench = mainWorkbench;

        queuedExternalActivations.Enqueue(new QueuedExternalActivation(
            paths,
            SecondaryInstanceArgs: null,
            preferredActiveWindow,
            fallbackWorkbench,
            allowReplaceStartupRestored));

        EnsureExternalActivationPumpLocked();
    }

    private void EnqueueReadySecondaryActivationLocked(IReadOnlyList<string> secondaryArgs)
    {
        if (multiWindowCoordinator is null)
            return;

        var preferredActiveWindow = (Lifetime as DesktopApplicationLifetime)?.ActiveWindow;
        var fallbackWorkbench = mainWorkbench;

        queuedExternalActivations.Enqueue(new QueuedExternalActivation(
            Paths: Array.Empty<string>(),
            SecondaryInstanceArgs: secondaryArgs,
            PreferredActiveWindow: preferredActiveWindow,
            FallbackWorkbench: fallbackWorkbench,
            AllowReplaceStartupRestored: false));

        EnsureExternalActivationPumpLocked();
    }

    private void EnsureExternalActivationPumpLocked()
    {
        if (!externalActivationPumpRunning)
        {
            externalActivationPumpRunning = true;
            externalActivationShutdownCts ??= new CancellationTokenSource();
            var shutdownToken = externalActivationShutdownCts.Token;
            var pumpTask = Task.Run(() => PumpExternalActivationsAsync(shutdownToken));
            externalActivationPumpTask = pumpTask;
            Volatile.Write(ref lastExternalActivationTask, pumpTask);
        }
    }

    private async Task PumpExternalActivationsAsync(CancellationToken shutdownToken)
    {
        while (true)
        {
            QueuedExternalActivation next;
            MultiWindowCoordinator? coordinator;
            lock (externalActivationGate)
            {
                if (externalActivationShuttingDown || shutdownToken.IsCancellationRequested || queuedExternalActivations.Count == 0)
                {
                    externalActivationPumpRunning = false;
                    return;
                }

                next = queuedExternalActivations.Dequeue();
                coordinator = multiWindowCoordinator;
            }

            if (coordinator is null)
                continue;

            var scope = applicationScope;
            if (scope is not null && !scope.IsActive)
            {
                lock (externalActivationGate)
                {
                    queuedExternalActivations.Clear();
                    externalActivationPumpRunning = false;
                }
                return;
            }

            using var linkedCts = scope is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, scope.LifetimeToken)
                : CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            var ct = linkedCts.Token;

            if (next.SecondaryInstanceArgs is { } secondaryArgs)
            {
                AppendRuntimeDiag($"activation.secondary_instance argc={secondaryArgs.Count}");
                await HandleSecondaryInstanceCoreAsync(
                    coordinator,
                    secondaryArgs,
                    next.PreferredActiveWindow,
                    next.FallbackWorkbench,
                    ct).ConfigureAwait(false);
            }
            else
            {
                AppendRuntimeDiag($"activation.external_paths count={next.Paths.Count}");
                await HandleExternalActivationCoreAsync(
                    coordinator,
                    next.Paths,
                    next.PreferredActiveWindow,
                    next.FallbackWorkbench,
                    next.AllowReplaceStartupRestored,
                    ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleSecondaryInstanceCoreAsync(
        MultiWindowCoordinator coordinator,
        IReadOnlyList<string> secondaryArgs,
        Window? preferredActiveWindow,
        Workbench? fallbackWorkbench,
        CancellationToken ct)
    {
        try
        {
            await coordinator.HandleSecondaryInstanceArgumentsAsync(
                secondaryArgs,
                preferredActiveWindow: preferredActiveWindow,
                preferredFallbackWorkbench: fallbackWorkbench,
                ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected during application shutdown or scope teardown.
        }
        catch (Exception ex)
        {
            applicationScope?.Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "app.secondary_instance_activation_failed",
                ex,
                applicationScope.ScopeId);
            AppendRuntimeDiag(FormatActivationFailureDiag("activation.secondary_instance_failed", ex));
        }
    }

    private async Task HandleExternalActivationCoreAsync(
        MultiWindowCoordinator coordinator,
        IReadOnlyList<string> paths,
        Window? preferredActiveWindow,
        Workbench? fallbackWorkbench,
        bool allowReplaceStartupRestored,
        CancellationToken ct)
    {
        try
        {
            await coordinator.HandleExternalActivationPathsAsync(
                paths,
                preferredActiveWindow: preferredActiveWindow,
                preferredFallbackWorkbench: fallbackWorkbench,
                allowReplacingStartupRestoredWorkspaceForFolder: allowReplaceStartupRestored,
                ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected during application shutdown or scope teardown.
        }
        catch (Exception ex)
        {
            applicationScope?.Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "app.external_activation_failed",
                ex,
                applicationScope.ScopeId);
            AppendRuntimeDiag(FormatActivationFailureDiag("activation.external_paths_failed", ex));
        }
    }

    internal static string FormatActivationFailureDiag(string prefix, Exception ex)
    {
        var message = SanitizeSingleLineDiagText(ex.Message, maxLength: 240);
        if (ex.InnerException is { } inner)
        {
            var innerMessage = SanitizeSingleLineDiagText(inner.Message, maxLength: 160);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{prefix} error={ex.GetType().Name} message=\"{message}\" inner={inner.GetType().Name} innerMessage=\"{innerMessage}\"");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix} error={ex.GetType().Name} message=\"{message}\"");
    }

    private static string SanitizeSingleLineDiagText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        int limit = Math.Min(value.Length, maxLength);
        Span<char> buffer = limit <= 256 ? stackalloc char[limit] : new char[limit];
        int written = 0;
        bool lastWasSpace = false;
        for (int i = 0; i < value.Length && written < limit; i++)
        {
            char c = value[i];
            if (c is '\r' or '\n' or '\t')
                c = ' ';
            else if (c < ' ')
                continue;
            else if (c == '"')
                c = '\'';

            if (c == ' ')
            {
                if (written == 0 || lastWasSpace)
                    continue;
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }

            buffer[written++] = c;
        }

        while (written > 0 && buffer[written - 1] == ' ')
            written--;

        return new string(buffer[..written]);
    }

    internal static IReadOnlyList<string> ExtractExternalActivationPaths(AppActivationArgs activationArgs)
    {
        if (activationArgs is null)
            return Array.Empty<string>();

        if (activationArgs.Kind == AppActivationKind.File && activationArgs.Files.Count > 0)
        {
            List<string> paths = [with(capacity: activationArgs.Files.Count)];
            for (int i = 0; i < activationArgs.Files.Count; i++)
            {
                var path = activationArgs.Files[i]?.Path;
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path);
            }
            return paths;
        }

        if (activationArgs.Kind == AppActivationKind.Uri &&
            activationArgs.Uri is { IsFile: true } fileUri &&
            !string.IsNullOrWhiteSpace(fileUri.LocalPath))
        {
            return [fileUri.LocalPath];
        }

        return Array.Empty<string>();
    }

    internal bool DrainShutdownOnExit(TimeSpan timeout)
    {
        var inFlightActivationTask = DetachExternalActivationService();
        var sink = applicationScope?.Diagnostics ?? options.Diagnostics;
        var scopeId = applicationScope?.ScopeId;
        var timed = sink?.BeginTimed(DiagnosticCategories.Lifetime, "app.exit_shutdown", scopeId);
        var deadlineWatch = Stopwatch.StartNew();

        try
        {
            if (!inFlightActivationTask.IsCompleted)
            {
                var activationRemaining = ComputeRemainingTimeout(timeout, deadlineWatch.Elapsed);
                try
                {
                    _ = inFlightActivationTask.Wait(activationRemaining);
                }
                catch
                {
                    // Cancellation or already-recorded activation errors are expected during teardown.
                }
            }

            bool allWorkbenchesDrained = true;
            var coordinator = multiWindowCoordinator;
            var primary = mainWorkbench;

            if (coordinator is not null)
            {
                // Include mainWorkbench if it was attached outside coordinator tracking.
                if (primary is not null)
                {
                    var tracked = coordinator.GetTrackedWorkbenchesSnapshot();
                    bool primaryTracked = false;
                    for (int i = 0; i < tracked.Count; i++)
                    {
                        if (ReferenceEquals(tracked[i], primary))
                        {
                            primaryTracked = true;
                            break;
                        }
                    }

                    if (!primaryTracked)
                        coordinator.RegisterWindow(primary, window: null);
                }

                var wbRemaining = ComputeRemainingTimeout(timeout, deadlineWatch.Elapsed);
                var drainTask = coordinator.DrainAllWorkbenchesAsync(wbRemaining);
                allWorkbenchesDrained = drainTask.Wait(wbRemaining) && drainTask.Result;
            }
            else if (primary is not null)
            {
                var wbRemaining = ComputeRemainingTimeout(timeout, deadlineWatch.Elapsed);
                allWorkbenchesDrained = primary.BeginTeardownAsync().Wait(wbRemaining);
            }

            if (applicationScope is not null)
            {
                var appDisposeTask = applicationScope.BeginDisposeAsync();
                if (!allWorkbenchesDrained)
                {
                    RecordShutdownTimeout(sink, scopeId, timed, timeout);
                    return false;
                }

                var scopeRemaining = ComputeRemainingTimeout(timeout, deadlineWatch.Elapsed);
                if (!appDisposeTask.Wait(scopeRemaining))
                {
                    RecordShutdownTimeout(sink, scopeId, timed, timeout);
                    return false;
                }
            }
            else if (!allWorkbenchesDrained)
            {
                RecordShutdownTimeout(sink, scopeId, timed, timeout);
                return false;
            }

            timed?.Complete();
            return true;
        }
        catch (Exception ex)
        {
            var errorKind = DiagnosticSanitizer.ClassifyError(ex);
            if (timed is { } activeTimed)
            {
                activeTimed.Fail(ex);
            }
            else
            {
                sink?.RecordException(DiagnosticCategories.Lifetime, "app.exit_shutdown_failed", ex, scopeId);
            }

            try
            {
                Console.Error.WriteLine(
                    $"[AwA.Code] app.exit_shutdown_failed scope={DiagnosticSanitizer.SanitizeToken(scopeId) ?? "none"} errorKind={errorKind}");
            }
            catch
            {
                // Ignore stderr write errors during process teardown.
            }
            return false;
        }
        finally
        {
            CancellationTokenSource? ctsToDispose = null;
            lock (externalActivationGate)
            {
                if (externalActivationPumpTask.IsCompleted)
                {
                    ctsToDispose = externalActivationShutdownCts;
                    externalActivationShutdownCts = null;
                }
            }
            ctsToDispose?.Dispose();
            windowIcon?.Dispose();
            windowIcon = null;
        }
    }

    private static TimeSpan ComputeRemainingTimeout(TimeSpan totalTimeout, TimeSpan elapsed)
    {
        var remaining = totalTimeout - elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static void RecordShutdownTimeout(
        IDiagnosticSink? sink,
        string? scopeId,
        TimedDiagnosticOperation? timed,
        TimeSpan fallbackElapsed)
    {
        var elapsed = timed?.Elapsed ?? fallbackElapsed;
        sink?.RecordEvent(
            DiagnosticCategories.Lifetime,
            "app.exit_shutdown_timeout",
            AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
            scopeId,
            duration: elapsed,
            errorKind: nameof(TimeoutException),
            operationId: timed?.OperationId);
        try
        {
            Console.Error.WriteLine(
                $"[AwA.Code] app.exit_shutdown_timeout scope={DiagnosticSanitizer.SanitizeToken(scopeId) ?? "none"} errorKind={nameof(TimeoutException)} durationMs={(long)elapsed.TotalMilliseconds}");
        }
        catch
        {
            // Ignore stderr write errors during process teardown.
        }
    }
}
