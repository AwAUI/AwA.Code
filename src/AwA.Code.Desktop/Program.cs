using System.Diagnostics;
using System.Globalization;
using AwA.Arc;
using AwA.Arc.Themes.Corners;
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
    private WorkbenchOptions options = new();
    private ApplicationScope? applicationScope;
    private MultiWindowCoordinator? multiWindowCoordinator;
    private Workbench? mainWorkbench;
    private Bitmap? windowIcon;
    private string? runtimeDiagLogPath;
    private Task<string?>? startupTerminalPathTask;
    private UiLocalizer? startupLocalizer;

    public ApplicationScope? ApplicationScope => applicationScope;
    internal MultiWindowCoordinator? MultiWindowCoordinator => multiWindowCoordinator;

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
        int ignoredMessages = 0;
        var localizer = WorkbenchLocalization.Create(profile, opts.DisplayLocaleOverride,
            reportIgnoredMessages: count => ignoredMessages = count);
        opts = opts.ResolveStartupWorkspaceRestore();
        // Run Unix login-shell environment capture off the UI thread so window creation & first frame never block on zsh/bash startup.
        var terminalPathTask = opts.ChatStageBExtensions.Count == 0
            ? ShellEnvironmentBootstrap.StartDesktopEnvironmentLoadInBackground()
            : null;
        var app = new CodeApplication { options = opts, startupTerminalPathTask = terminalPathTask, startupLocalizer = localizer };
        app.InitializeRuntimeDiagnostics();
        if (ignoredMessages > 0)
            app.AppendRuntimeDiag($"localization.ignored_community_messages count={ignoredMessages}");
        if (localizer.Locale.InvalidProfilePreference)
            app.AppendRuntimeDiag("localization.invalid_profile_preference");
#if AWAUI_WEBVIEW_WIN32
        DesktopWebView.Register("Windows", static () => new AwAUI.WebView.Win32.Win32WebViewBackend());
#elif AWAUI_WEBVIEW_MACOS
        DesktopWebView.Register("macOS", static () => new AwAUI.WebView.MacOS.MacWebViewBackend());
#elif AWAUI_WEBVIEW_LINUX
        DesktopWebView.Register("Linux", static () => new AwAUI.WebView.Linux.LinuxWebViewBackend());
#endif
        // Pre-register Arc + Workbench stylesheets in exact cascade order and pre-parse them (plus system font
        // directories and welcome logo PNG) on background cores while UsePlatformDetect/UseGpuRenderer run on main thread.
        StartStartupPrewarmInBackground();

        try
        {
            var builder = AwAppBuilder.Create()
                .UsePlatformDetect()
                .UseGpuRenderer(!args.Contains("--software"));
#if AWAUI_WEBVIEW_LINUX
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                && AwAUI.Linux.Gtk.GtkPlatform.IsAvailable)
            {
                builder.UsePlatform(new AwAUI.Linux.Gtk.GtkPlatform());
            }
#endif
            builder
                .UseWebView(web => web.RegisterCustomScheme("awaview"))
                .UseDefaultTextEngine();
            return builder.RunApplication(app, args);
        }
        finally
        {
            // Runs after the UI event loop exits: cleanly drains off-UI window/host teardown
            // and records sanitized diagnostics if shutdown times out or faults.
            _ = app.DrainShutdownOnExit(TimeSpan.FromSeconds(5));
        }
    }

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

        // macOS apps use Info.plist / AppIcon.icns; AwAUI.MacOS ignores WindowOptions.Icon, so skip decoding 256x256 PNG on startup.
        if (!OperatingSystem.IsMacOS())
            windowIcon ??= AppBranding.CreateWindowIconBitmap();
        multiWindowCoordinator = new MultiWindowCoordinator(
            applicationScope,
            windowOptions,
            windowIconProvider: () => windowIcon,
            configureWindowOpened: ConfigureOpenedWindow);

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
            Decorations = useCustomChrome ? WindowDecorations.None : WindowDecorations.System,
            TransparentBackground = preferTransparentRoundedFrame,
        }) { Content = mainWorkbench };

        mainWindow.Opened += ConfigureOpenedWindow;
        multiWindowCoordinator.RegisterWindow(mainWorkbench, mainWindow);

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

    internal bool DrainShutdownOnExit(TimeSpan timeout)
    {
        var sink = applicationScope?.Diagnostics ?? options.Diagnostics;
        var scopeId = applicationScope?.ScopeId;
        var timed = sink?.BeginTimed(DiagnosticCategories.Lifetime, "app.exit_shutdown", scopeId);
        var deadlineWatch = Stopwatch.StartNew();

        try
        {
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
