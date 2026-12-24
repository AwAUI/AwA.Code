using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Foundation;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issues66To70Tests : IDisposable
{
    private readonly List<string> tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class StubPlatformClipboard(bool supported, Func<string, bool>? onSet = null, Func<string?>? onGet = null) : Clipboard
    {
        public override bool IsSupported => supported;
        public override Task<string?> GetTextAsync() => Task.FromResult(onGet?.Invoke());
        public override Task<bool> SetTextAsync(string text) => Task.FromResult(onSet?.Invoke(text) ?? false);
    }

    [Fact]
    public void Issue68_TerminalImeBridge_DeduplicatesWindowsWmCharEcho_WhilePreservingRepeatsAndCjk()
    {
        var received = new List<string>();
        var bridge = new TerminalPanel.TerminalSurfaceImeBridge(
            terminalId: "term-test-68",
            enqueueRawInput: bytes => received.Add(Encoding.UTF8.GetString(bytes)),
            onPreeditChanged: (_, _) => { });

        // 1. Windows English half-width key 'p': TerminalView.OnKeyDown emits OnData("p"), followed by WM_CHAR Commit("p").
        long tick = 1000;
        var pBytes = Encoding.UTF8.GetBytes("p");
        bridge.RecordDirectTerminalData(pBytes, tick);
        received.Add(Encoding.UTF8.GetString(pBytes));
        bridge.CommitAtTick("p", tick + 2);
        Assert.Equal(["p"], received);

        // 2. Rapid second press of 'p' (user typing "pp") must NOT be swallowed because the first WM_CHAR consumed the dedup token.
        bridge.RecordDirectTerminalData(pBytes, tick + 15);
        received.Add(Encoding.UTF8.GetString(pBytes));
        bridge.CommitAtTick("p", tick + 17);
        Assert.Equal(["p", "p"], received);

        // 3. CJK IME composition -> commit must always emit once.
        bridge.SetComposition("nihao", new TextInputRange(5, 5));
        bridge.CommitAtTick("你好", tick + 100);
        Assert.Equal(["p", "p", "你好"], received);

        // 4. IME punctuation without prior KeyDown OnData (VK_PROCESSKEY) must emit once.
        bridge.CommitAtTick("。", tick + 200);
        Assert.Equal(["p", "p", "你好", "。"], received);
    }

    [Fact]
    public void Issue66_CSharpLowercasePartialClassInDifferentFile_ResolvesGoToDefinition()
    {
        var ws = CreateTempDir("awacode-issue66-");
        var modelDir = Path.Combine(ws, "Model", "eqp_dto");
        var serviceDir = Path.Combine(ws, "Services");
        Directory.CreateDirectory(modelDir);
        Directory.CreateDirectory(serviceDir);

        var dtoPath = Path.Combine(modelDir, "equipmentDto.cs");
        File.WriteAllText(dtoPath, """
            namespace Demo.Model;

            [Serializable]
            public partial class equipmentApplication
            {
                public int Id { get; set; }
            }
            """);

        var callerPath = Path.Combine(serviceDir, "EquipmentService.cs");
        var callerText = """
            namespace Demo.Services;

            public sealed class EquipmentService
            {
                public object Build() => new equipmentApplication { Id = 1 };
            }
            """;
        File.WriteAllText(callerPath, callerText);

        var lines = callerText.Replace("\r\n", "\n").Split('\n');
        int lineNum = 5;
        int colStart = lines[lineNum - 1].IndexOf("equipmentApplication", StringComparison.Ordinal) + 1;
        int colEnd = colStart + "equipmentApplication".Length;

        var links = WorkspaceSymbolNavigationAnalyzer.FindDefinitions(
            symbolName: "equipmentApplication",
            originRange: new TextRange(lineNum, colStart, lineNum, colEnd),
            originPos: new TextPosition(lineNum, colStart + 2),
            documentText: callerText,
            documentUri: new Uri(callerPath),
            languageId: "csharp",
            workspaceRoot: ws,
            openDocs: null,
            preferHeadersFirst: false,
            ct: CancellationToken.None);

        Assert.NotEmpty(links);
        Assert.Contains(links, l =>
            string.Equals(Path.GetFileName(l.TargetUri.LocalPath), "equipmentDto.cs", StringComparison.OrdinalIgnoreCase) &&
            l.TargetSelectionRange.StartLineNumber == 4);
    }

    [Fact]
    public async Task Issue70_LinuxSystemClipboard_RoutesToSystemTransportAndNormalizesNewlines()
    {
        string? externalWaylandClipboard = null;
        var unsupportedInner = new StubPlatformClipboard(supported: false);
        var bridge = new LinuxSystemClipboard(
            inner: unsupportedInner,
            customWriteAsync: text =>
            {
                externalWaylandClipboard = text;
                return Task.FromResult(true);
            },
            customReadAsync: () => Task.FromResult(externalWaylandClipboard));

        Assert.True(bridge.IsSupported);
        Assert.True(await bridge.SetTextAsync("hello\r\nwayland"));
        Assert.Equal("hello\r\nwayland", externalWaylandClipboard);

        var pasted = await bridge.GetTextAsync();
        Assert.Equal("hello\nwayland", pasted);

        var waylandWriteCmds = LinuxSystemClipboard.SelectLinuxCliWriteCandidates("wayland-0", ":0");
        Assert.Equal("wl-copy", waylandWriteCmds[0].Command);
        var waylandReadCmds = LinuxSystemClipboard.SelectLinuxCliReadCandidates("wayland-0", ":0");
        Assert.Equal("wl-paste", waylandReadCmds[0].Command);
    }

    [Fact]
    public void Issue69_MacOsLiquidGlassAssetsCar_AndPackageReleasePlist_AreConfigured()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var assetsCarPath = Path.Combine(repoRoot, "assets", "Assets.car");
        var iconComposerPath = Path.Combine(repoRoot, "assets", "AppIcon.icon", "icon.json");
        var packageScriptPath = Path.Combine(repoRoot, "scripts", "package-release.mjs");

        Assert.True(File.Exists(assetsCarPath), $"Expected compiled macOS Assets.car at {assetsCarPath}");
        Assert.True(new FileInfo(assetsCarPath).Length > 10_000, "Assets.car should contain compiled icon assets.");
        Assert.True(File.Exists(iconComposerPath), $"Expected Icon Composer manifest at {iconComposerPath}");

        var scriptText = File.ReadAllText(packageScriptPath);
        Assert.Contains("<key>CFBundleIconName</key>", scriptText);
        Assert.Contains("<string>AppIcon</string>", scriptText);
        Assert.Contains("Assets.car", scriptText);
    }

    [Fact]
    public Task Issue67_WelcomeTab_WalkthroughProgressPersistence_AndTabStripNewUntitledFile_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateTempDir("awacode-issue67-prof-");
            var wsDir = CreateTempDir("awacode-issue67-ws-");
            var samplePath = Path.Combine(wsDir, "App.cs");
            File.WriteAllText(samplePath, "class App {}\n");

            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = new Workbench(new WorkbenchOptions
                {
                    ProfileDirectory = profileDir,
                    InitialPath = wsDir,
                    IsWorkspaceTrusted = true,
                    DisableExtensionHost = true,
                    DisableConfigurationWatching = true,
                });
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);

                // 1. Welcome page renders as a closeable tab in the top tab strip alongside the "+" new untitled button.
                var welcomeTab = Assert.Single(host.FindAllBySlot("welcome-tab"));
                Assert.Equal("true", welcomeTab.GetAttribute("data-active"));
                var newUntitledBtn = Assert.Single(host.FindAllBySlot("tabstrip-new-untitled"));
                Assert.Single(host.FindAllBySlot("editor-tabs-empty-space"));
                Assert.Single(host.FindAllBySlot("welcome-startup-checkbox"));

                // 2. Walkthrough cards start at 0% real progress (not hardcoded fake percentages), can open detail view,
                //    toggle individual step completion, and mark all done.
                var settingsCard = host.FindAllBySlot("welcome-walkthrough-card")
                    .Single(e => e.GetAttribute("data-card-id") == "welcome-card-settings");
                Assert.Equal("0", settingsCard.GetAttribute("data-progress-percent"));

                var configureBtn = host.FindAllBySlot("welcome-card-configure")
                    .Single(e => e.GetAttribute("data-card-id") == "welcome-card-settings");
                host.Click(configureBtn);
                await ui.DrainUiAsync(host, shell);

                Assert.Single(host.FindAllBySlot("welcome-walkthrough-detail"));
                var firstStepToggle = host.FindAllBySlot("walkthrough-step-toggle").First();
                host.Click(firstStepToggle);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal((1, 3, 33), shell.GetWalkthroughProgressOnUi("welcome-card-settings"));

                var markAllDoneBtn = Assert.Single(host.FindAllBySlot("walkthrough-mark-all-done"));
                host.Click(markAllDoneBtn);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal((3, 3, 100), shell.GetWalkthroughProgressOnUi("welcome-card-settings"));

                host.Click(Assert.Single(host.FindAllBySlot("walkthrough-back")));
                await ui.DrainUiAsync(host, shell);
                var updatedSettingsCard = host.FindAllBySlot("welcome-walkthrough-card")
                    .Single(e => e.GetAttribute("data-card-id") == "welcome-card-settings");
                Assert.Equal("100", updatedSettingsCard.GetAttribute("data-progress-percent"));

                // 3. Clicking "+" in top tab strip creates Untitled-1 with VS Code empty-untitled hint.
                host.Click(newUntitledBtn);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(1, shell.TabCount);
                Assert.NotNull(shell.ActiveDocument);
                Assert.True(shell.ActiveDocument!.IsUntitled);
                Assert.Single(host.FindAllBySlot("untitled-editor-hint"));

                // 4. Executing workbench.action.showWelcomePage opens Welcome as a tab even while Untitled-1 is open,
                //    and clicking Welcome's close button returns cleanly to Untitled-1.
                shell.OpenWelcomeTabOnUi();
                await ui.DrainUiAsync(host, shell);
                Assert.Single(host.FindAllBySlot("welcome-view"));
                Assert.Single(host.FindAllBySlot("welcome-tab"));

                host.Click(Assert.Single(host.FindAllBySlot("welcome-tab-close")));
                await ui.DrainUiAsync(host, shell);
                Assert.Empty(host.FindAllBySlot("welcome-view"));
                Assert.Empty(host.FindAllBySlot("welcome-tab"));

                await shell.BeginTeardownAsync();
            }

            // 5. Walkthrough progress persists across Workbench restarts via walkthrough-progress.json.
            using (var host2 = new ArcTestHost(1360, 840))
            {
                var shell2 = new Workbench(new WorkbenchOptions
                {
                    ProfileDirectory = profileDir,
                    InitialPath = wsDir,
                    IsWorkspaceTrusted = true,
                    DisableExtensionHost = true,
                    DisableConfigurationWatching = true,
                });
                host2.Mount(shell2);
                await ui.DrainUiAsync(host2, shell2);

                Assert.Equal((3, 3, 100), shell2.GetWalkthroughProgressOnUi("welcome-card-settings"));
                await shell2.BeginTeardownAsync();
            }
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var queue = new BlockingCollection<Action>();
            var dispatcher = new SingleThreadQueueDispatcher(Thread.CurrentThread.ManagedThreadId, queue);
            var prevSyncCtx = SynchronizationContext.Current;
            var prevDefault = Reactive.DefaultDispatcher;
            var prevThread = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(new QueueSynchronizationContext(queue));
            Reactive.DefaultDispatcher = dispatcher;
            Reactive.CurrentThreadDispatcher = dispatcher;
            var harness = new UiHarness(queue);
            try
            {
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, millisecondsTimeout: 10))
                        work();
                }
                while (queue.TryTake(out var leftover))
                    leftover();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Reactive.CurrentThreadDispatcher = prevThread;
                Reactive.DefaultDispatcher = prevDefault;
            }
        })
        {
            IsBackground = true,
            Name = "AwACode-Issues66To70-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class SingleThreadQueueDispatcher(int uiThreadId, BlockingCollection<Action> queue) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;
        public void Post(Action action)
        {
            try { queue.Add(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class UiHarness(BlockingCollection<Action> queue)
    {
        public void DrainQueue()
        {
            while (queue.TryTake(out var work))
                work();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 4; i++)
            {
                DrainQueue();
                host.Frame();
                await Task.Yield();
            }
            DrainQueue();
            host.Frame();
        }
    }
}
