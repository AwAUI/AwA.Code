using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave26DailyDriverParityTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave26-parity-");

    [Fact]
    public Task WorkspaceFileWatcher_LiveAutoRefresh_CleanAutoReload_AndDirtyConflictBanner() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("fsw-live");
            var targetFile = WriteFile(wsDir, "notes.txt", "line1\nline2\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateShell(targetFile, profileDir);
            host.Mount(shell);

            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null && shell.IsWorkspaceFileWatcherActive);
            await ui.DrainUiAsync(host, shell);

            // 1. External file creation -> Explorer auto-refreshes without manual reload.
            var createdExternally = WriteFile(wsDir, "fresh-from-disk.txt", "hello external\n");
            await ui.WaitUntilAsync(
                host,
                () => host.FindAll(e => CollectText(e).Contains("fresh-from-disk.txt", StringComparison.Ordinal)).Count > 0,
                timeoutMs: 6000);

            // 2. External modification of a CLEAN open tab -> silently reloads buffer while remaining clean.
            await Task.Delay(100);
            File.WriteAllText(targetFile, "updated-externally-v2\nline2\n", Utf8NoBom);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument is { Dirty: false } doc &&
                      doc.Text.Contains("updated-externally-v2", StringComparison.Ordinal),
                timeoutMs: 6000);
            Assert.Empty(host.FindAllBySlot("external-conflict-banner"));

            // 3. External modification of a DIRTY open tab -> preserves local edit & shows conflict banner.
            var dirtyBuf = shell.ActiveEditor!.Document!;
            dirtyBuf.ApplyEdits(new EditorDocumentEditBatch(
                dirtyBuf.Version,
                [new EditorDocumentEdit(1, 1, dirtyBuf.LineCount, dirtyBuf.GetLineContent(dirtyBuf.LineCount).Length + 1, "local-unsaved-edit\n")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);

            await Task.Delay(100);
            File.WriteAllText(targetFile, "disk-conflict-v3\n", Utf8NoBom);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("external-conflict-banner").Count == 1,
                timeoutMs: 6000);
            Assert.Contains("local-unsaved-edit", shell.ActiveDocument.Text, StringComparison.Ordinal);

            // 4. Click "从磁盘重新加载" -> discards local edit, loads v3, clears banner & dirty state.
            var reloadBtn = Assert.Single(host.FindAllBySlot("external-conflict-reload"));
            host.Click(reloadBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument is { Dirty: false } d &&
                      d.Text.Contains("disk-conflict-v3", StringComparison.Ordinal) &&
                      host.FindAllBySlot("external-conflict-banner").Count == 0,
                timeoutMs: 4000);

            await shell.DisposeAsync();
        });

    [Fact]
    public Task ImagePreview_SvgSourceToggle_BinaryPlaceholder_Gb18030Encoding_AndLargeFileReadOnly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("media-enc-large");
            var readmePath = WriteFile(wsDir, "README.md", "# Wave 26\n");

            // Minimal valid 1x1 PNG
            byte[] pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            var pngPath = Path.Combine(wsDir, "pixel.png");
            File.WriteAllBytes(pngPath, pngBytes);

            // Valid SVG
            var svgPath = WriteFile(wsDir, "badge.svg",
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\"><circle cx=\"12\" cy=\"12\" r=\"10\" fill=\"#0078d4\"/></svg>");

            // Binary file with NUL bytes
            var binPath = Path.Combine(wsDir, "payload.bin");
            File.WriteAllBytes(binPath, [0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01, 0x02, 0x00, 0xFF]);

            // GB18030 Chinese file
            Assert.True(TextFileEncodings.TryGetById("gb18030", out var gb18030));
            var gbPath = Path.Combine(wsDir, "chinese-gb18030.txt");
            const string gbText = "你好，世界！\r\n这是 GB18030 自动识别测试。\r\n";
            File.WriteAllBytes(gbPath, gb18030!.Encoding.GetBytes(gbText));

            // > 4 MiB large text file
            var largePath = Path.Combine(wsDir, "huge.log");
            var lineChunk = new string('A', 120) + "\n";
            using (var sw = new StreamWriter(largePath, append: false, Utf8NoBom))
            {
                for (int i = 0; i < 36_500; i++)
                    sw.Write(lineChunk);
            }
            Assert.True(new FileInfo(largePath).Length > LocalTextFiles.MaxBytes);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateShell(readmePath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

            // 1. PNG opens ImagePreviewView
            shell.OpenDocumentWithLifecycleOnUi(pngPath);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("image-preview-view").Count == 1);
            Assert.Single(host.FindAllBySlot("image-preview-toolbar"));

            // 2. SVG opens ImagePreviewView with "查看源码" toggle -> switches to editable CodeEditor!
            shell.OpenDocumentWithLifecycleOnUi(svgPath);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument?.Name == "badge.svg" &&
                host.FindAll(e => CollectText(e).Contains("查看源码", StringComparison.Ordinal)).Count > 0);
            var svgTab = shell.ActiveDocument;
            Assert.NotNull(svgTab);

            var viewSourceBtn = host.FindAll(e =>
                e.Tag == "button" && CollectText(e).Contains("查看源码", StringComparison.Ordinal)).First();
            host.Click(viewSourceBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument?.Name == "badge.svg" &&
                shell.ActiveEditor is not null &&
                !shell.ActiveDocument.IsLargeFileReadOnly);
            Assert.Contains("<svg", shell.ActiveDocument!.Text, StringComparison.Ordinal);

            // 3. Binary file opens BinaryFilePlaceholderView
            shell.OpenDocumentWithLifecycleOnUi(binPath);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("binary-file-placeholder").Count == 1);

            // 4. GB18030 file opens cleanly, shows GB18030 in status bar, and saves back in GB18030!
            shell.OpenDocumentWithLifecycleOnUi(gbPath);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument?.Name == "chinese-gb18030.txt" &&
                shell.ActiveEditor is not null);
            Assert.Contains("你好，世界！", shell.ActiveDocument!.Text, StringComparison.Ordinal);
            var encBtn = Assert.Single(host.FindAllBySlot("status-encoding"));
            Assert.Equal("GB18030", CollectText(encBtn).Trim());

            // 5. > 4 MiB large file opens in read-only mode with large-file banner & disabled minimap.
            shell.OpenDocumentWithLifecycleOnUi(largePath);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument?.Name == "huge.log" &&
                host.FindAllBySlot("large-file-readonly-banner").Count == 1,
                timeoutMs: 8000);
            Assert.True(shell.ActiveDocument!.IsLargeFileReadOnly);
            Assert.True(shell.ActiveEditor!.IsReadOnly);

            await shell.DisposeAsync();
        });

    [Fact]
    public Task UntitledDraft_SaveAs_Revert_AndReopenClosedEditor_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("untitled-saveas-revert");
            var existingFile = WriteFile(wsDir, "app.cs", "Console.WriteLine(1);\n");
            var savedAsTarget = Path.Combine(wsDir, "draft-saved.txt");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateShell(existingFile, profileDir);
            shell.SaveAsTargetPathOverrideForTesting = _ => Task.FromResult<string?>(savedAsTarget);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

            // 1. Ctrl+N -> Create Untitled-1 draft, type content, Save As -> creates real file & replaces untitled tab.
            var untitledTab = shell.CreateNewUntitledFileOnUi();
            Assert.NotNull(untitledTab);
            Assert.True(untitledTab!.Document.IsUntitled);
            Assert.Equal("Untitled-1", untitledTab.Document.Name);
            await ui.DrainUiAsync(host, shell);

            untitledTab.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                untitledTab.Session.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "hello untitled draft\n")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(untitledTab.Document.Dirty);

            bool saved = await ui.PumpWhileWaitingAsync(host, shell.SaveActiveTabAsAsync());
            Assert.True(saved);
            await ui.WaitUntilAsync(host, () =>
                File.Exists(savedAsTarget) &&
                shell.ActiveDocument is { IsUntitled: false } d &&
                d.Name == "draft-saved.txt");
            Assert.Equal("hello untitled draft\n", File.ReadAllText(savedAsTarget, Utf8NoBom));

            // 2. Edit disk file in buffer, then Revert -> restores disk contents & clears dirty.
            var activeBuf = shell.ActiveEditor!.Document!;
            activeBuf.ApplyEdits(new EditorDocumentEditBatch(
                activeBuf.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "TEMP ")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);

            bool reverted = await ui.PumpWhileWaitingAsync(host, shell.RevertActiveTabFromDiskAsync());
            Assert.True(reverted);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.ActiveDocument!.Dirty);
            Assert.Equal("hello untitled draft\n", shell.ActiveDocument.Text);

            // 3. Close tab -> Ctrl+Shift+T ReopenLastClosedTabOnUi restores it cleanly!
            int beforeCloseCount = shell.TabCount;
            var closeResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.closeActiveEditor").AsTask());
            Assert.True(closeResult.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.TabCount == beforeCloseCount - 1);
            Assert.True(shell.ClosedTabHistoryCount >= 1);

            bool reopened = shell.ReopenLastClosedTabOnUi();
            Assert.True(reopened);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "draft-saved.txt");

            await shell.DisposeAsync();
        });

    [Fact]
    public Task TabPinning_PreviewTabPromotion_SidebarSash_ExplorerMove_AndExternalDrop_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("pin-preview-sash-drop");
            var fileA = WriteFile(wsDir, "a.txt", "alpha\n");
            var fileB = WriteFile(wsDir, "b.txt", "beta\n");
            var fileC = WriteFile(wsDir, "c.txt", "gamma\n");
            var subDir = Directory.CreateDirectory(Path.Combine(wsDir, "sub")).FullName;

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateShell(wsDir, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("primary-sidebar-sash").Count == 1);

            // 0. Global shortcuts (e.g. Ctrl/Cmd+N) work even when Welcome view is open and FocusedElement is null!
            host.Root.FocusManager.ClearFocus();
            host.KeyDown(element: null, PhysicalKey.KeyN, "n", Shortcuts.PrimaryModifier);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument is { IsUntitled: true, Name: "Untitled-1" });
            var closeUntitled = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.closeActiveEditor").AsTask());
            Assert.True(closeUntitled.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.TabCount == 0);

            // 1. Preview Tabs: single-click A opens italic preview tab; single-click B reuses & replaces A!
            shell.OpenDocumentWithLifecycleOnUi(fileA, openAsPreview: true);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "a.txt");
            var tabAEl = Assert.Single(host.FindAllBySlot("editor-tab"));
            Assert.Equal("true", tabAEl.GetAttribute("data-preview"));

            shell.OpenDocumentWithLifecycleOnUi(fileB, openAsPreview: true);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "b.txt" && shell.TabCount == 1);
            var tabBEl = Assert.Single(host.FindAllBySlot("editor-tab"));
            Assert.Equal("true", tabBEl.GetAttribute("data-preview"));

            // Double-click / permanent open promotes B and keeps it when opening C.
            shell.OpenDocumentWithLifecycleOnUi(fileB, openAsPreview: false);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("editor-tab")).GetAttribute("data-preview"));

            shell.OpenDocumentWithLifecycleOnUi(fileC, openAsPreview: false);
            await ui.WaitUntilAsync(host, () => shell.TabCount == 2 && shell.ActiveDocument?.Name == "c.txt");

            // 2. Pin C -> moves left of B, gets data-pinned="true", and is skipped by Close Others!
            var pinRes = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.pinEditor").AsTask());
            Assert.True(pinRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            var tabsAfterPin = host.FindAllBySlot("editor-tab");
            Assert.Equal(2, tabsAfterPin.Count);
            Assert.EndsWith("c.txt", tabsAfterPin[0].GetAttribute("data-tab-path")!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("true", tabsAfterPin[0].GetAttribute("data-pinned"));

            // Activate B and invoke Close Others -> pinned C MUST remain open!
            shell.OpenDocumentWithLifecycleOnUi(fileB, openAsPreview: false);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "b.txt");
            var bTab = host.FindAllBySlot("editor-tab")
                .Single(t => t.GetAttribute("data-tab-path")!.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(bTab);
            // Open A as well, then CloseOthers keeping B -> A closes, pinned C stays!
            shell.OpenDocumentWithLifecycleOnUi(fileA, openAsPreview: false);
            await ui.WaitUntilAsync(host, () => shell.TabCount == 3);
            shell.OpenDocumentWithLifecycleOnUi(fileB, openAsPreview: false);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "b.txt");
            var activeTabForCloseOthers = shell.GetActiveVisibleTab()!;
            shell.CloseOtherTabsOnUi(activeTabForCloseOthers);
            await ui.WaitUntilAsync(host, () => shell.TabCount == 2);
            Assert.Contains(host.FindAllBySlot("editor-tab"), t => t.GetAttribute("data-pinned") == "true");

            // 3. Resizable Primary Sidebar Sash: clamp [170..560] and reset to 248.
            Assert.Equal(248.0, shell.PrimarySidebarWidthPx);
            shell.SetPrimarySidebarWidthPxOnUi(360);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(360.0, shell.PrimarySidebarWidthPx);
            shell.SetPrimarySidebarWidthPxOnUi(999);
            Assert.Equal(560.0, shell.PrimarySidebarWidthPx);
            shell.SetPrimarySidebarWidthPxOnUi(50);
            Assert.Equal(170.0, shell.PrimarySidebarWidthPx);
            shell.ResetPrimarySidebarWidthPxOnUi();
            Assert.Equal(248.0, shell.PrimarySidebarWidthPx);

            // 4. Explorer internal drag-move moves file into subfolder on disk.
            var movableFile = WriteFile(wsDir, "move-me.txt", "movable\n");
            var moveRes = await ui.PumpWhileWaitingAsync(host, shell.MoveExplorerItemAsync(movableFile, subDir));
            Assert.True(moveRes.Succeeded);
            Assert.False(File.Exists(movableFile));
            Assert.True(File.Exists(Path.Combine(subDir, "move-me.txt")));

            // 5. External OS file drop opens dropped file cleanly.
            var droppedExternal = WriteFile(wsDir, "dropped-by-os.txt", "os drop ok\n");
            shell.HandleExternalDroppedPathsOnUi([droppedExternal]);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "dropped-by-os.txt");

            await shell.DisposeAsync();
        });

    private static Workbench CreateShell(string initialPath, string profileDir) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Walk(element, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Append(te.Content);
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var queue = new BlockingCollection<Action>();
            var syncContext = new QueuedSyncContext(queue);
            var dispatcher = new QueueDispatcher(queue, Thread.CurrentThread.ManagedThreadId);
            var prevSync = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            Reactive.CurrentThreadDispatcher = dispatcher;
            var ctx = new SingleUiThreadContext(queue);

            try
            {
                var task = body(ctx);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, 10))
                        work();
                }
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                while (queue.TryTake(out var leftover))
                    try { leftover(); } catch { }
                Reactive.CurrentThreadDispatcher = prevDispatcher;
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        })
        {
            IsBackground = true,
            Name = "Wave26ParityUiThread",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
        public void Post(Action action) => queue.Add(action);
        public void PostDelayed(Action action, TimeSpan delay)
        {
            _ = Task.Delay(delay).ContinueWith(_ =>
            {
                try { queue.Add(action); } catch { }
            }, TaskScheduler.Default);
        }
    }

    private sealed class SingleUiThreadContext(BlockingCollection<Action> queue)
    {
        public void Pump(ArcTestHost host, int maxItems = 64)
        {
            int count = 0;
            while (count++ < maxItems && queue.TryTake(out var action))
                action();
            host.Frame();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell, int frames = 4)
        {
            for (int i = 0; i < frames; i++)
            {
                Pump(host);
                await Task.Delay(10);
            }
            Pump(host);
            _ = shell.TabCount;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, int timeoutMs = 4000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Pump(host);
                if (predicate())
                    return;
                await Task.Delay(15);
            }
            Pump(host);
            Assert.True(predicate(), $"Timed out after {timeoutMs}ms waiting for condition.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 6000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                Pump(host);
                await Task.Delay(10);
            }
            Pump(host);
            return await task;
        }
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch { }
    }
}
