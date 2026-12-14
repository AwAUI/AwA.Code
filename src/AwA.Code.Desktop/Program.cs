using System.Globalization;
using AwA.Arc;
using AwA.Arc.Themes.Corners;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Foundation;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed class CodeApplication : Application
{
    private WorkbenchOptions options = new();
    private ApplicationScope? applicationScope;
    private Workbench? mainWorkbench;
    private Bitmap? windowIcon;
    private string? runtimeDiagLogPath;

    public ApplicationScope? ApplicationScope => applicationScope;

    [STAThread]
    public static int Main(string[] args)
    {
        var opts = WorkbenchOptions.FromArgs(args);
        var app = new CodeApplication { options = opts };
        app.InitializeRuntimeDiagnostics();
        try
        {
            return AwAppBuilder.Create()
                .UsePlatformDetect()
                .UseGpuRenderer(!args.Contains("--software"))
                .UseDefaultTextEngine()
                .RunApplication(app, args);
        }
        finally
        {
            // Runs after the UI event loop exits: cleanly drains off-UI window/host teardown
            // and records sanitized diagnostics if shutdown times out or faults.
            _ = app.DrainShutdownOnExit(TimeSpan.FromSeconds(5));
        }
    }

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

    public override void Initialize()
    {
        ArcControls.Register();
        ArcTheme.Register();
        ArcTheme.Apply(t => t.Dark().Accent("#0078d4").Compact().HalfCorners());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is not DesktopApplicationLifetime desktop) return;

        applicationScope ??= WorkbenchCompositionRoot.CreateApplicationScope(options.Diagnostics);
        var windowOptions = options.ApplicationScope is null
            ? options with { ApplicationScope = applicationScope }
            : options;

        mainWorkbench = new Workbench(windowOptions);
        windowIcon ??= AppBranding.CreateWindowIconBitmap();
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

        mainWindow.Opened += openedWindow =>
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

            if (OperatingSystem.IsWindows())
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
        };

        desktop.MainWindow = mainWindow;
    }

    internal void AttachForTesting(ApplicationScope scope, Workbench? workbench = null)
    {
        applicationScope = scope ?? throw new ArgumentNullException(nameof(scope));
        mainWorkbench = workbench;
    }

    internal bool DrainShutdownOnExit(TimeSpan timeout)
    {
        var sink = applicationScope?.Diagnostics ?? options.Diagnostics;
        var scopeId = applicationScope?.ScopeId;
        var timed = sink?.BeginTimed(DiagnosticCategories.Lifetime, "app.exit_shutdown", scopeId);

        try
        {
            var tasks = new List<Task>(2);
            if (mainWorkbench is not null)
                tasks.Add(mainWorkbench.BeginTeardownAsync());
            if (applicationScope is not null)
                tasks.Add(applicationScope.BeginDisposeAsync());

            if (tasks.Count == 0)
            {
                timed?.Complete();
                return true;
            }

            if (!Task.WhenAll(tasks).Wait(timeout))
            {
                var elapsed = timed?.Elapsed ?? timeout;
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
}
