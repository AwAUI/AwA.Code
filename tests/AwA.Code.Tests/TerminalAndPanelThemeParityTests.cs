using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Terminal;
using AwA.Arc.Tests;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class TerminalAndPanelThemeParityTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p18d-theme-parity-");

    [Fact]
    public Task LiveThemeSwitch_UpdatesExistingTerminalPaletteAndRerendersWithoutRestartingSession() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("live-switch");
            var csFile = WriteFile(wsDir, "Program.cs", "Console.WriteLine(\"Hello\");\n");

            int createdCount = 0;
            FakeTerminalSession? activeFake = null;
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                Interlocked.Increment(ref createdCount);
                activeFake = new FakeTerminalSession(opts);
                return activeFake;
            });

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var terminalId = await shell.CreateTerminalSessionAsync();
            Assert.NotNull(activeFake);
            await ui.DrainUiAsync(host, shell);
            // Let initial viewport layout & PTY size sync settle before printing output into the active viewport.
            using (var initialBmp = host.RenderBitmap())
            {
                Assert.True(initialBmp.Width > 0 && initialBmp.Height > 0);
            }
            await ui.DrainUiAsync(host, shell);
            int resizesBeforeThemeSwitch = activeFake!.ResizeCalls.Count;

            activeFake!.EmitOutput("LINE_ONE_PLAIN_OUTPUT\r\n\x1b[32mGREEN_ANSI_OK\x1b[0m\r\n");
            await ui.WaitUntilAsync(
                host,
                () => shell.CaptureTerminalText(terminalId).Contains("GREEN_ANSI_OK", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            var instance = shell.GetActiveTerminalInstance();
            Assert.NotNull(instance);
            var originalBackend = instance!.Backend;
            Assert.Equal(1, Volatile.Read(ref createdCount));

            // 1. Default Dark Modern: dark terminal background (< 40), data-terminal-theme="dark".
            Assert.True(originalBackend.Palette.Background.R < 40, $"Expected dark bg, got {originalBackend.Palette.Background}");
            Assert.True(originalBackend.Palette.Foreground.R > 180, $"Expected light fg on dark, got {originalBackend.Palette.Foreground}");
            var panelEl = Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Equal("dark", panelEl.GetAttribute("data-terminal-theme"));

            using (var darkBmp = host.RenderBitmap())
            {
                var surfaceEl = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
                var (darkPx, lightPx) = SampleSurfaceBrightnessCounts(darkBmp, surfaceEl);
                Assert.True(darkPx > lightPx, $"Expected dark terminal surface in Dark Modern, got dark={darkPx}, light={lightPx}");
            }

            // 2. Switch live to Default Light Modern: zero PTY restart, immediate white bg + dark fg + row cache re-render!
            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, Volatile.Read(ref createdCount));
            Assert.Equal(resizesBeforeThemeSwitch, activeFake.ResizeCalls.Count);
            Assert.Single(shell.TerminalSessions);
            Assert.Equal(terminalId, shell.ActiveTerminalId);
            var afterLightInstance = shell.GetActiveTerminalInstance();
            Assert.Same(instance, afterLightInstance);
            Assert.Same(originalBackend, afterLightInstance!.Backend);
            Assert.Contains("LINE_ONE_PLAIN_OUTPUT", shell.CaptureTerminalText(terminalId), StringComparison.Ordinal);
            Assert.Contains("GREEN_ANSI_OK", shell.CaptureTerminalText(terminalId), StringComparison.Ordinal);

            Assert.Equal(new TerminalRgb(255, 255, 255), originalBackend.Palette.Background);
            Assert.Equal(new TerminalRgb(59, 59, 59), originalBackend.Palette.Foreground);
            Assert.Equal(new TerminalRgb(59, 59, 59), originalBackend.Palette.Cursor);
            Assert.Equal(new TerminalRgb(173, 214, 255), originalBackend.Palette.SelectionBackground);
            Assert.True(originalBackend.Palette.Foreground.R < 80);

            panelEl = Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Equal("light", panelEl.GetAttribute("data-terminal-theme"));

            using (var lightBmp = host.RenderBitmap())
            {
                var surfaceEl = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
                var (darkPx, lightPx) = SampleSurfaceBrightnessCounts(lightBmp, surfaceEl);
                Assert.True(lightPx > darkPx * 4, $"Expected white terminal background in Light Modern, got light={lightPx}, dark={darkPx}");
                Assert.True(darkPx > 20, $"Expected already-printed terminal text to re-render dark on white (cache invalidated), got darkPx={darkPx}");
            }

            // 3. Switch live to Default High Contrast: pure black #000000 bg, white #ffffff fg, data-terminal-theme="hc".
            shell.ApplyLiveThemeOverrideOnUi("Default High Contrast");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, Volatile.Read(ref createdCount));
            Assert.Same(originalBackend, shell.GetActiveTerminalInstance()!.Backend);
            Assert.Equal(new TerminalRgb(0, 0, 0), originalBackend.Palette.Background);
            Assert.Equal(new TerminalRgb(255, 255, 255), originalBackend.Palette.Foreground);
            Assert.Equal(new TerminalRgb(255, 255, 255), originalBackend.Palette.Cursor);

            panelEl = Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Equal("hc", panelEl.GetAttribute("data-terminal-theme"));

            using (var hcBmp = host.RenderBitmap())
            {
                var surfaceEl = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
                var (darkPx, lightPx) = SampleSurfaceBrightnessCounts(hcBmp, surfaceEl);
                Assert.True(darkPx > lightPx * 4, $"Expected pure black terminal background in High Contrast, got dark={darkPx}, light={lightPx}");
            }

            // 4. Switching via persisted workbench.colorTheme configuration also updates live without restart.
            shell.ClearLiveAppearanceOverridesOnUi();
            var updateResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.UpdateSettingValueAsync("workbench.colorTheme", "Default Light Modern", SettingsScope.User));
            Assert.True(updateResult.Succeeded, updateResult.ErrorMessage);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, Volatile.Read(ref createdCount));
            Assert.Equal(new TerminalRgb(255, 255, 255), originalBackend.Palette.Background);
            Assert.Equal("light", Assert.Single(host.FindAllBySlot("terminal-panel")).GetAttribute("data-terminal-theme"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task NewTerminalCreatedInLightModern_InitializesWithLightPaletteAndLightChrome() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("new-in-light");
            var csFile = WriteFile(wsDir, "App.cs", "class App {}\n");

            var fakes = new List<FakeTerminalSession>();
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                var fake = new FakeTerminalSession(opts);
                fakes.Add(fake);
                return fake;
            });

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Switch to Default Light Modern BEFORE creating any terminal.
            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            // Empty onboarding strip renders with Light Modern colors (not dark #1f1f1f).
            var emptyEl = Assert.Single(host.FindAllBySlot("terminal-empty"));
            Assert.Equal("light", emptyEl.GetAttribute("data-terminal-theme"));
            var emptyStyle = emptyEl.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#ffffff", emptyStyle, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#1f1f1f", emptyStyle, StringComparison.OrdinalIgnoreCase);

            // Create two terminals in Light Modern so session sidebar is also mounted.
            var t1 = await shell.CreateTerminalSessionAsync();
            var t2 = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);

            var instances = shell.GetTerminalInstancesSnapshot();
            Assert.Equal(2, instances.Count);
            for (int i = 0; i < instances.Count; i++)
            {
                var p = instances[i].Backend.Palette;
                Assert.Equal(new TerminalRgb(255, 255, 255), p.Background);
                Assert.Equal(new TerminalRgb(59, 59, 59), p.Foreground);
                // Light Modern ANSI colors should be high-contrast dark tones legible on white.
                Assert.True(p.Colors[0].R == 0 && p.Colors[0].G == 0 && p.Colors[0].B == 0);
                Assert.True(p.Colors[7].R <= 0x66, $"ANSI white on Light Modern must be dark gray, got {p.Colors[7]}");
            }

            // Open find bar and verify sidebar + find bar + header toggle use Light Modern chrome.
            shell.OpenTerminalFindOnUi();
            await ui.DrainUiAsync(host, shell);

            var panelEl = Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Equal("light", panelEl.GetAttribute("data-terminal-theme"));
            Assert.Contains("#ffffff", panelEl.GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var sidebarEl = Assert.Single(host.FindAllBySlot("terminal-session-list"));
            var sidebarStyle = sidebarEl.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#f8f8f8", sidebarStyle, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#181818", sidebarStyle, StringComparison.OrdinalIgnoreCase);

            var activeRow = host.FindAllBySlot("terminal-session-row")
                .Single(e => e.GetAttribute("data-terminal-id") == t2);
            var activeRowStyle = activeRow.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#e4e6f1", activeRowStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#1f1f1f", activeRowStyle, StringComparison.OrdinalIgnoreCase);

            var findBar = Assert.Single(host.FindAllBySlot("terminal-find-bar"));
            var findBarStyle = findBar.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#f3f3f3", findBarStyle, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#252526", findBarStyle, StringComparison.OrdinalIgnoreCase);

            var findToggleBtn = Assert.Single(host.FindAllBySlot("terminal-action-find"));
            var findToggleStyle = findToggleBtn.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#e4e6f1", findToggleStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#1f1f1f", findToggleStyle, StringComparison.OrdinalIgnoreCase);

            // Simulate process exit on t2 and verify exited banner also uses Light Modern chrome.
            fakes[1].SimulateExit(0);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("terminal-exited-banner").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var exitedBanner = Assert.Single(host.FindAllBySlot("terminal-exited-banner"));
            var exitedStyle = exitedBanner.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#f3f3f3", exitedStyle, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#252526", exitedStyle, StringComparison.OrdinalIgnoreCase);

            Assert.NotEqual(t1, t2);
            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task LightModern_ActiveBottomPanelTabsAndBadges_RenderCrispDarkTextInsteadOfWhiteOnWhite() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("light-panel-tabs");
            var csFile = WriteFile(wsDir, "Main.cs", "Console.WriteLine(1);\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts => new FakeTerminalSession(opts));

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
            Assert.Contains("wb-theme-light-modern", wbRoot.Classes);

            // Verify every bottom panel tab renders visible dark foreground pixels when active in Light Modern!
            string[] tabIds =
            [
                Workbench.ProblemsBottomPanelTabId,
                Workbench.OutputBottomPanelTabId,
                Workbench.DebugConsoleBottomPanelTabId,
                Workbench.ReferencesBottomPanelTabId,
                Workbench.TerminalBottomPanelTabId,
            ];

            for (int i = 0; i < tabIds.Length; i++)
            {
                var tabId = tabIds[i];
                shell.SelectBottomPanelTab(tabId);
                await ui.DrainUiAsync(host, shell);

                host.AdvanceClock(300);
                var activeTabEl = host.FindAllBySlot("panel-tab")
                    .Single(e => e.GetAttribute("data-panel-tab") == tabId);
                Assert.Contains("wb-panel-tab-active", activeTabEl.Classes);

                using var bmp = host.RenderBitmap();
                var (darkPx, lightPx) = SampleSurfaceBrightnessCounts(bmp, activeTabEl);
                Assert.True(lightPx > 0, $"Tab '{tabId}' should sit on a light panel header background.");
                Assert.True(
                    darkPx > 12,
                    $"Active bottom panel tab '{tabId}' in Default Light Modern must render dark legible text (not white-on-white); got darkPx={darkPx}, lightPx={lightPx}.");
            }

            // Verify embedded Workbench.css defines --wb-text-bright for Light Modern and uses it on .wb-panel-tab-active.
            using var cssStream = typeof(Workbench).Assembly.GetManifestResourceStream("Workbench.css");
            Assert.NotNull(cssStream);
            using var reader = new StreamReader(cssStream!, Encoding.UTF8);
            var css = reader.ReadToEnd();
            Assert.Contains("--wb-text-bright: #1f1f1f;", css, StringComparison.Ordinal);
            Assert.Contains(".wb-panel-tab-active { color: var(--wb-text-bright);", css, StringComparison.Ordinal);
            Assert.Contains(".wb-theme-light-modern .wb-panel-tab-active .wb-panel-badge", css, StringComparison.Ordinal);
            Assert.Contains(".wb-theme-light-modern .wb-output-channel-btn-active", css, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static (int DarkPixels, int LightPixels) SampleSurfaceBrightnessCounts(Bitmap bitmap, Element element)
    {
        var rect = element.GetBoundingClientRect();
        Assert.True(rect.IsFinite && rect.Width > 4f && rect.Height > 4f, $"Element rect invalid: {rect}");

        int x0 = Math.Clamp((int)MathF.Ceiling(rect.Left) + 1, 0, bitmap.Width - 1);
        int x1 = Math.Clamp((int)MathF.Floor(rect.Right) - 1, x0, bitmap.Width);
        int y0 = Math.Clamp((int)MathF.Ceiling(rect.Top) + 1, 0, bitmap.Height - 1);
        int y1 = Math.Clamp((int)MathF.Floor(rect.Bottom) - 1, y0, bitmap.Height);

        int dark = 0;
        int light = 0;
        bool bgra = bitmap.Format == PixelFormat.Bgra8888;
        for (int y = y0; y < y1; y++)
        {
            var row = bitmap.GetRow(y);
            for (int x = x0; x < x1; x++)
            {
                int o = x * 4;
                byte r = bgra ? row[o + 2] : row[o];
                byte g = row[o + 1];
                byte b = bgra ? row[o] : row[o + 2];
                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                if (luma < 100)
                    dark++;
                else if (luma > 215)
                    light++;
            }
        }

        return (dark, light);
    }

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var root = Path.Combine(tempRoot.FullName, name);
        var profile = Path.Combine(root, "profile");
        var ws = Path.Combine(root, "ws");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(ws);
        return (profile, ws);
    }

    private static string WriteFile(string dir, string relPath, string content)
    {
        var full = Path.Combine(dir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(string profileDir, string workspaceDir, string? initialPath) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = new UiTestContext();
            var prevSync = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui.Dispatcher;
            try
            {
                var task = body(ui);
                while (!task.IsCompleted)
                {
                    ui.Pump(10);
                }
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                Reactive.CurrentThreadDispatcher = prevDispatcher;
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        })
        {
            IsBackground = true,
            Name = "p18d-theme-parity-ui",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private volatile TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;

        public string TerminalId { get; } = options.TerminalId ?? "fake-term";
        public string Title { get; } = options.Title ?? "zsh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Path.GetTempPath();
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsPty => true;
        public int? ProcessId => 42424;
        public TerminalSessionState State => state;
        public int? ExitCode => exitCode;

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            state = TerminalSessionState.Running;
            OutputReceived?.Invoke(Encoding.UTF8.GetBytes("zsh% "));
            return Task.CompletedTask;
        }

        public void EmitOutput(string text) =>
            OutputReceived?.Invoke(Encoding.UTF8.GetBytes(text));

        public void SimulateExit(int code)
        {
            state = TerminalSessionState.Exited;
            exitCode = code;
            Exited?.Invoke(code);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default) => ValueTask.CompletedTask;

        private readonly List<(int Cols, int Rows)> resizeCalls = [];
        public IReadOnlyList<(int Cols, int Rows)> ResizeCalls
        {
            get
            {
                lock (resizeCalls)
                    return [.. resizeCalls];
            }
        }

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
            lock (resizeCalls)
                resizeCalls.Add((columns, rows));
        }

        public Task KillAsync(CancellationToken ct = default)
        {
            if (state == TerminalSessionState.Running)
            {
                state = TerminalSessionState.Exited;
                exitCode = 0;
                Exited?.Invoke(0);
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UiTestContext
    {
        private readonly BlockingCollection<Action> queue = new();

        public UiTestContext()
        {
            SyncContext = new QueuedSyncContext(queue);
            Dispatcher = new QueuedDispatcher(queue, Environment.CurrentManagedThreadId);
        }

        public SynchronizationContext SyncContext { get; }
        public IDispatcher Dispatcher { get; }

        public void Pump(int waitMs = 0)
        {
            if (waitMs > 0 && queue.TryTake(out var first, waitMs))
                first();
            while (queue.TryTake(out var action))
                action();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell, int maxMs = 4000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(maxMs);
            do
            {
                Pump();
                host.Frame();
                if (!shell.IsBusy && !shell.IsExtensionBusy && queue.Count == 0)
                    break;
                await Task.Yield();
                Pump(10);
            }
            while (DateTime.UtcNow < deadline);

            Pump();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for async task.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
            return await task;
        }

        private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
            public override void Send(SendOrPostCallback d, object? state) => d(state);
        }

        private sealed class QueuedDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
        {
            public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
            public void Post(Action action) => queue.Add(action);
        }
    }
}
