using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Languages;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class UiPolishAndTerminalAutoCreateTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p16b-polish-");

    [Fact]
    public Task ClickingTerminalBottomPanelTab_AutoCreatesAndFocusesTerminal_WhileOpenTerminalPanelKeepsOnboarding() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("term-autocreate");
            var csFile = WriteFile(wsDir, "Program.cs", "Console.WriteLine(\"Hello\");\n");

            int createdCount = 0;
            FakeTerminalSession? createdFake = null;
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                Interlocked.Increment(ref createdCount);
                createdFake = new FakeTerminalSession(opts);
                return createdFake;
            });

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Programmatic OpenTerminalPanel() keeps 0 shells so onboarding test compatibility is preserved.
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            Assert.Equal(0, Volatile.Read(ref createdCount));
            Assert.Empty(shell.TerminalSessions);
            Assert.Single(host.FindAllBySlot("terminal-empty"));

            // 2. Switch to Problems tab, then click the "终端" bottom-panel tab button -> auto-creates & focuses terminal!
            var problemsTab = host.FindAllBySlot("panel-tab").Single(e => e.GetAttribute("data-panel-tab") == "problems");
            host.Click(problemsTab);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("problems", shell.ActiveBottomPanelTab);

            var terminalTab = host.FindAllBySlot("panel-tab").Single(e => e.GetAttribute("data-panel-tab") == "terminal");
            host.Click(terminalTab);
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 1);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, Volatile.Read(ref createdCount));
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Empty(host.FindAllBySlot("terminal-empty"));

            // Verify platform-aware font list, ShowBorder = false, FillContainer = true, and OnViewportSizeChanged -> PTY resize.
            var expectedFontFamily = string.Join(", ", CodeFontPreferences.DefaultFontFamilies);
            var termHostEl = Assert.Single(host.FindAllBySlot("arc-terminal"));
            Assert.Equal(expectedFontFamily, termHostEl.GetAttribute("data-terminal-font-family"));
            var termRootClass = termHostEl.GetAttribute("class") ?? string.Empty;
            Assert.DoesNotContain("rounded-panel", termRootClass, StringComparison.Ordinal);
            Assert.DoesNotContain("border-border", termRootClass, StringComparison.Ordinal);
            Assert.Contains("w-full", termRootClass, StringComparison.Ordinal);
            Assert.Contains("h-full", termRootClass, StringComparison.Ordinal);

            var surfaceEl = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
            var surfRect = surfaceEl.GetBoundingClientRect();
            Assert.True(surfRect.Width > 200f && surfRect.Height > 80f, $"Expected FillContainer surface to stretch, got {surfRect.Width}x{surfRect.Height}");

            Assert.NotNull(createdFake);
            await ui.WaitUntilAsync(host, () => createdFake!.ResizeCalls.Count > 0);
            var lastResize = createdFake!.ResizeCalls[^1];
            Assert.True(lastResize.Cols >= TerminalSessionOptions.MinColumns && lastResize.Rows >= TerminalSessionOptions.MinRows);

            // Terminal surface receives focus directly after auto-creation so typing routes straight to OnData.
            var viewportEl = Assert.Single(host.FindAllBySlot("terminal-viewport"));
            await ui.WaitUntilAsync(host, () => ReferenceEquals(host.Focused, surfaceEl));
            Assert.True(viewportEl.IsInclusiveAncestorOf(host.Focused!));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ClosingLastActiveTerminalViaUi_CollapsesBottomPanelCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("term-close-last");
            var csFile = WriteFile(wsDir, "App.cs", "class App {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts => new FakeTerminalSession(opts));

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Toggle terminal open via command -> auto-creates 1st session.
            var toggleRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.terminal.toggleTerminal", CommandOrigin.Palette).AsTask());
            Assert.True(toggleRes.Succeeded, toggleRes.Message);
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 1);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);

            // Create a 2nd terminal via '+' button.
            host.Click(Assert.Single(host.FindAllBySlot("terminal-action-new")));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 2);
            await ui.DrainUiAsync(host, shell);

            // Kill 1 of 2 sessions via UI -> panel stays OPEN with 1 session remaining.
            host.Click(Assert.Single(host.FindAllBySlot("terminal-action-kill")));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 1);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);

            // Kill the LAST remaining session via UI -> panel collapses cleanly!
            host.Click(Assert.Single(host.FindAllBySlot("terminal-action-kill")));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 0 && !shell.IsBottomPanelOpen);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.TerminalSessions);
            Assert.False(shell.IsBottomPanelOpen);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task StatusBar_HidesZeroUnsavedChangesAndIdleExtensionNoise_ShowsDirtyCountWhenEdited() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("statusbar-clean");
            var txtFile = WriteFile(wsDir, "notes.txt", "hello world\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: txtFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Clean idle state: no "0 项更改" and no noisy "扩展 #N" / "扩展" pill.
            var statusBar = Assert.Single(host.FindAllBySlot("workbench-status-bar"));
            var cleanStatusText = CollectText(statusBar);
            Assert.Empty(host.FindAllBySlot("status-unsaved-changes"));
            Assert.Empty(host.FindAllBySlot("status-extension-host"));
            Assert.DoesNotContain("0 项更改", cleanStatusText, StringComparison.Ordinal);
            Assert.DoesNotContain("扩展 #", cleanStatusText, StringComparison.Ordinal);

            // 2. Edit active document -> "1 项更改" appears cleanly in status bar.
            shell.ActiveEditor!.FocusEditor();
            host.Frame();
            host.TypeText("EDIT:");
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Dirty == true);
            await ui.DrainUiAsync(host, shell);

            var unsavedEl = Assert.Single(host.FindAllBySlot("status-unsaved-changes"));
            Assert.Contains("1 项更改", CollectText(unsavedEl), StringComparison.Ordinal);

            // 3. Save document -> unsaved-changes badge disappears again.
            var saveRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.files.save", CommandOrigin.Toolbar).AsTask());
            Assert.True(saveRes.Succeeded, saveRes.Message);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Dirty == false);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.FindAllBySlot("status-unsaved-changes"));
            Assert.DoesNotContain("项更改", CollectText(Assert.Single(host.FindAllBySlot("workbench-status-bar"))), StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExtensionsSidebar_CollapsesLocalVsixDrawerByDefault_HidesHealthyHostPill_AndDecluttersInstalledCards() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("ext-polish");
            var hostBundleDir = Path.Combine(tempRoot.FullName, "fake-host-bundle");
            Directory.CreateDirectory(hostBundleDir);
            File.WriteAllText(Path.Combine(hostBundleDir, "bridge.mjs"), "// stub\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(hostBundleDir, "extHostProcess.mjs"), "// stub\n", Utf8NoBom);

            var vsixPath = CreateSampleVsix(
                Path.Combine(tempRoot.FullName, "acme.clean-ext-1.2.3.vsix"),
                publisher: "acme",
                name: "clean-ext",
                version: "1.2.3",
                displayName: "Clean Theme Extension",
                description: "Sleek VS Code Dark Modern polish extension",
                commandId: "acme.clean.run",
                commandTitle: "Clean Run");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                InitialSidebarView = "extensions",
                ExtensionHostDirectory = hostBundleDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
            shell.SetOpenVsxClientForTesting(registry);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Local .vsix input drawer is collapsed by default; healthy host has no green pill or error strip.
            Assert.False(shell.ShowLocalVsixInputState.Peek());
            Assert.Empty(host.FindAllBySlot("extensions-vsix-drawer"));
            Assert.Empty(host.FindAllBySlot("extensions-host-error"));
            Assert.Empty(host.FindAll(e => e.Classes.Contains("wb-ext-host-ok")));

            // 2. Opening More (···) menu -> clicking "从 VSIX 安装..." toggles the local .vsix drawer open and closed.
            host.Click(Assert.Single(host.FindAllBySlot("extensions-more-btn")));
            await ui.DrainUiAsync(host, shell);
            var vsixToggleBtn = Assert.Single(host.FindAllBySlot("extensions-vsix-toggle"));
            host.Click(vsixToggleBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.ShowLocalVsixInputState.Peek());
            Assert.Single(host.FindAllBySlot("extensions-vsix-drawer"));
            Assert.Single(host.FindAllBySlot("extensions-vsix-input"));

            host.Click(Assert.Single(host.FindAllBySlot("extensions-more-btn")));
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("extensions-vsix-toggle")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.ShowLocalVsixInputState.Peek());
            Assert.Empty(host.FindAllBySlot("extensions-vsix-drawer"));

            // 3. Install & trust extension -> card is clean (no raw SHA-256 hash or "命令：" dev text in body, kept in tooltip).
            var install = await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(vsixPath));
            Assert.True(install.Succeeded, install.FailureMessage);
            var enabled = await ui.PumpWhileWaitingAsync(host, shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);
            await ui.DrainUiAsync(host, shell);

            var installedCard = Assert.Single(host.FindAllBySlot("extensions-installed-item"));
            var cardText = CollectText(installedCard);
            Assert.Contains("Clean Theme Extension", cardText, StringComparison.Ordinal);
            Assert.Contains("v1.2.3", cardText, StringComparison.Ordinal);
            Assert.Contains("Sleek VS Code Dark Modern polish extension", cardText, StringComparison.Ordinal);
            Assert.Contains("acme", cardText, StringComparison.Ordinal);
            Assert.DoesNotContain("#" + install.Extension.PackageSha256[..12], cardText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("命令：", cardText, StringComparison.Ordinal);
            Assert.DoesNotContain("Node 宿主", cardText, StringComparison.Ordinal);

            // Technical diagnostics remain accessible in hover tooltip.
            var tooltip = installedCard.GetAttribute("title") ?? string.Empty;
            Assert.Contains(install.Extension.PackageSha256[..12], tooltip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("命令：1 项", tooltip, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var profileDir = Path.Combine(tempRoot.FullName, $"{name}-profile");
        var wsDir = Path.Combine(tempRoot.FullName, $"{name}-workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string dir, string relPath, string content)
    {
        var full = Path.Combine(dir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(string profileDir, string wsDir, string initialPath) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static string CreateSampleVsix(
        string vsixPath,
        string publisher,
        string name,
        string version,
        string displayName,
        string description,
        string commandId,
        string commandTitle)
    {
        if (File.Exists(vsixPath))
            File.Delete(vsixPath);

        var packageJson = $$"""
            {
              "publisher": "{{publisher}}",
              "name": "{{name}}",
              "version": "{{version}}",
              "displayName": "{{displayName}}",
              "description": "{{description}}",
              "engines": { "vscode": "^1.80.0" },
              "main": "./extension.js",
              "contributes": {
                "commands": [
                  { "command": "{{commandId}}", "title": "{{commandTitle}}" }
                ]
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "extension/package.json", packageJson);
        WriteZipEntry(archive, "extension/extension.js", "module.exports = { activate() {} };\n");
        return vsixPath;

        static void WriteZipEntry(ZipArchive zip, string path, string text)
        {
            var entry = zip.CreateEntry(path);
            using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
            writer.Write(text);
        }
    }

    private static string CollectText(Element el)
    {
        var sb = new StringBuilder();
        Walk(el, sb);
        return sb.ToString();

        static void Walk(Element node, StringBuilder acc)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(text.Content);
            }
            for (int i = 0; i < node.Children.Count; i++)
                Walk(node.Children[i], acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousSync = SynchronizationContext.Current;
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var ui = new UiTestContext();
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui.Dispatcher;

            try
            {
                var task = body(ui);
                while (!task.IsCompleted)
                    ui.Pump(20);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSync);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "UiPolishAndTerminalAutoCreateTests-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); }
        catch { }
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;

        public string TerminalId { get; } = string.IsNullOrWhiteSpace(options.TerminalId)
            ? $"fake-{Guid.NewGuid():N}"
            : options.TerminalId!;
        public string Title { get; } = string.IsNullOrWhiteSpace(options.Title) ? "zsh" : options.Title!;
        public string WorkingDirectory { get; } = options.WorkingDirectory;
        public bool IsPty => true;
        public int? ProcessId => 42424;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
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

        private readonly List<(int Cols, int Rows)> resizeCalls = [];
        public IReadOnlyList<(int Cols, int Rows)> ResizeCalls
        {
            get
            {
                lock (resizeCalls)
                    return [.. resizeCalls];
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default) => ValueTask.CompletedTask;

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
