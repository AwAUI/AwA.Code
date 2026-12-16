using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave15ShellWiringTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave15-wiring-");

    [Fact]
    public Task OpenGlobalKeybindingsCommand_MountsInWorkbenchLayout_HidesEditorGrid_AndClosesCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("kb-layout");
            var csFile = WriteFile(wsDir, "App.cs", "public class App { public static void Main() {} }\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Baseline: editor grid is visible; keybindings editor tab host is not rendered.
            Assert.False(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("keybindings-editor-tab-host"));
            var editorGridHost = host.FindAll(e => e.Classes.Contains("wb-editor-stage") && e.GetAttribute("data-slot") is null).FirstOrDefault();
            Assert.NotNull(editorGridHost);

            // 1. Dispatch workbench.action.openGlobalKeybindings -> opens inside Workbench.Layout and hides editor grid.
            var openRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.openGlobalKeybindings", CommandOrigin.Palette).AsTask());
            Assert.True(openRes.Succeeded, openRes.Message);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.Single(host.FindAllBySlot("keybindings-editor-tab-host"));
            Assert.Single(host.FindAllBySlot("keybindings-search-input"));
            Assert.Empty(host.FindAll(e => e.Classes.Contains("wb-editor-stage") && e.GetAttribute("data-slot") is null));

            // 2. Mutual exclusion: opening Settings Editor Tab closes Keybindings Editor Tab cleanly.
            var settingsTabRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.openSettingsEditor", CommandOrigin.Palette).AsTask());
            Assert.True(settingsTabRes.Succeeded, settingsTabRes.Message);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.True(shell.SettingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("keybindings-editor-tab-host"));
            Assert.Single(host.FindAllBySlot("settings-editor-tab-host"));

            // 3. Clicking "键盘快捷方式" in Manage Menu opens the visual Keybindings Editor Tab and closes Settings Editor Tab.
            host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAll(e =>
                e.GetAttribute("data-slot") == "manage-menu-item" &&
                e.GetAttribute("data-action-id") == "open-recent"));
            var kbManageItem = host.FindAll(e =>
                e.GetAttribute("data-slot") == "manage-menu-item" &&
                e.GetAttribute("data-action-id") == "keybindings").Single();
            host.Click(kbManageItem);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.False(shell.SettingsEditorTabOpenState.Peek());
            Assert.Single(host.FindAllBySlot("keybindings-editor-tab-host"));
            Assert.Single(host.FindAllBySlot("keybindings-search-input"));

            // 4. Close Keybindings tab -> returns cleanly to editor grid.
            host.Click(Assert.Single(host.FindAllBySlot("keybindings-editor-tab-close")));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("keybindings-editor-tab-host"));
            Assert.NotNull(host.FindAll(e => e.Classes.Contains("wb-editor-stage") && e.GetAttribute("data-slot") is null).FirstOrDefault());

            // 5. Real 2-step keyboard chord (primary+k primary+s) opens visual Keybindings Editor Tab!
            shell.ActiveEditor!.FocusEditor();
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.KeyK, mods: Shortcuts.PrimaryModifier);
            host.Frame();
            Assert.False(string.IsNullOrWhiteSpace(shell.PendingChordHint));
            host.KeyDown(host.Focused, PhysicalKey.KeyS, mods: Shortcuts.PrimaryModifier);
            await ui.WaitUntilAsync(host, () => shell.KeybindingsEditorTabOpenState.Peek());
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("keybindings-editor-tab-host"));

            // 6. Hot-reloading keybindings.json bumps KeybindingsUiRevisionState cleanly.
            int revBeforeReload = shell.KeybindingsUiRevisionState.Peek();
            var applyRes = shell.ApplyUserKeybindingsJson("""
                [
                  { "key": "ctrl+alt+y", "command": "workbench.action.toggleSidebarVisibility" }
                ]
                """);
            Assert.True(applyRes.Applied);
            await ui.WaitUntilAsync(host, () => shell.KeybindingsUiRevisionState.Peek() > revBeforeReload);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MountingAndSwitchingWorkspace_RecordsRecentWorkspaces_AndOpenRecentCommandOpensPicker() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDirA) = CreateWorkspace("recent-a");
            var wsDirB = Path.Combine(tempRoot.FullName, "recent-b-workspace");
            Directory.CreateDirectory(wsDirB);
            WriteFile(wsDirA, "a.txt", "alpha\n");
            WriteFile(wsDirB, "b.txt", "beta\n");

            var expectedPathA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsDirA));
            var expectedPathB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsDirB));
            var recentJsonPath = Path.Combine(profileDir, RecentWorkspacesStore.FileName);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDirA, initialPath: wsDirA);
            host.Mount(shell);

            // 1. Mounting wsDirA automatically records it into RecentWorkspacesState and persists recent-workspaces.json.
            await ui.WaitUntilAsync(host, () =>
                shell.RecentWorkspacesState.Peek().Any(e => string.Equals(e.Path, expectedPathA, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(recentJsonPath));
            await ui.DrainUiAsync(host, shell);

            var persistedJson = await File.ReadAllTextAsync(recentJsonPath);
            Assert.Contains(Path.GetFileName(expectedPathA), persistedJson, StringComparison.OrdinalIgnoreCase);

            // 2. Switching workspace records wsDirB at the top of RecentWorkspacesState.
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsDirB));
            await ui.WaitUntilAsync(host, () =>
                shell.RecentWorkspacesState.Peek().Count >= 2 &&
                string.Equals(shell.RecentWorkspacesState.Peek()[0].Path, expectedPathB, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            // 3. Dispatching workbench.action.openRecent opens the Recent Workspaces QuickPick!
            var openRecentRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.openRecent", CommandOrigin.Palette).AsTask());
            Assert.True(openRecentRes.Succeeded, openRecentRes.Message);

            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-backdrop").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var overlayText = CollectText(Assert.Single(host.FindAllBySlot("quickpick-backdrop")));
            Assert.Contains(Path.GetFileName(expectedPathB), overlayText, StringComparison.Ordinal);
            Assert.Contains(shell.L("recent.clear"), overlayText, StringComparison.Ordinal);

            // Dismiss picker cleanly with Escape.
            var qpInput = Assert.Single(host.FindAllBySlot("quickpick-input"));
            host.KeyDown(qpInput, PhysicalKey.Escape);
            await ui.WaitUntilAsync(host, () => !shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-backdrop").Count == 0);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ArcProEditorActionCommands_DispatchAndRealKeyDown_ExecuteOnceWithoutDoubleFire() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("arc-pro-actions");
            var source = string.Join('\n',
                "public class Demo",
                "{",
                "    public void Run()",
                "    {",
                "        var alpha = 1;",
                "        var beta = alpha + 2;",
                "        var gamma = alpha + beta;",
                "    }",
                "}",
                "");
            var csFile = WriteFile(wsDir, "Demo.cs", source);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Verify all 22 Arc Pro editor action commands are registered in CommandPlatform.
            string[] expectedEditorCommands =
            [
                "editor.fold",
                "editor.unfold",
                "editor.foldAll",
                "editor.unfoldAll",
                "editor.foldLevel1",
                "editor.foldLevel2",
                "editor.action.addSelectionToNextFindMatch",
                "editor.action.selectHighlights",
                "editor.action.insertCursorAbove",
                "editor.action.insertCursorBelow",
                "cursorUndo",
                "editor.action.commentLine",
                "editor.action.blockComment",
                "editor.action.moveLinesUpAction",
                "editor.action.moveLinesDownAction",
                "editor.action.copyLinesUpAction",
                "editor.action.copyLinesDownAction",
                "editor.action.deleteLines",
                "editor.action.insertLineAfter",
                "editor.action.insertLineBefore",
                "editor.action.sortLinesAscending",
                "editor.action.trimTrailingWhitespace",
            ];
            foreach (var cmdId in expectedEditorCommands)
                Assert.True(shell.CommandService.Commands.TryGetDescriptor(cmdId, out _), $"Expected command '{cmdId}' to be registered.");

            var editor = shell.ActiveEditor!;
            editor.FocusEditor();
            host.Frame();

            static string[] GetLines(Workbench wb) => wb.ActiveDocument!.Text.Split('\n');

            // 1. Comment line via Workbench command dispatch -> executes ONCE.
            editor.SetSelection(new EditorSelection(5, 13, 5, 13));
            host.Frame();
            var commentRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.commentLine", CommandOrigin.Palette).AsTask());
            Assert.True(commentRes.Succeeded, commentRes.Message);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("        // var alpha = 1;", GetLines(shell)[4]);

            // Real keyboard shortcut (primary+/) -> toggles comment OFF exactly ONCE (no double-fire!).
            editor.FocusEditor();
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.Slash, mods: Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("        var alpha = 1;", GetLines(shell)[4]);

            // 2. Copy line down via command dispatch -> adds EXACTLY 1 line.
            int linesBeforeCopy = GetLines(shell).Length;
            editor.SetSelection(new EditorSelection(5, 13, 5, 13));
            host.Frame();
            var copyRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.copyLinesDownAction", CommandOrigin.Palette).AsTask());
            Assert.True(copyRes.Succeeded, copyRes.Message);
            await ui.DrainUiAsync(host, shell);
            var afterCopyLines = GetLines(shell);
            Assert.Equal(linesBeforeCopy + 1, afterCopyLines.Length);
            Assert.Equal("        var alpha = 1;", afterCopyLines[4]);
            Assert.Equal("        var alpha = 1;", afterCopyLines[5]);

            // Undo copy to keep line numbers predictable for move/multi-cursor/fold checks.
            editor.Undo();
            host.Frame();
            Assert.Equal(linesBeforeCopy, GetLines(shell).Length);

            // 3. Move line down via command dispatch -> moves line 5 to line 6 (EXACTLY 1 row).
            editor.SetSelection(new EditorSelection(5, 13, 5, 13));
            host.Frame();
            var moveRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.moveLinesDownAction", CommandOrigin.Palette).AsTask());
            Assert.True(moveRes.Succeeded, moveRes.Message);
            await ui.DrainUiAsync(host, shell);
            var afterMoveDownLines = GetLines(shell);
            Assert.Equal("        var beta = alpha + 2;", afterMoveDownLines[4]);
            Assert.Equal("        var alpha = 1;", afterMoveDownLines[5]);

            // Real keyboard shortcut (Alt+Up) -> moves line 6 back to line 5 (EXACTLY 1 row, no double-fire!).
            editor.FocusEditor();
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.ArrowUp, mods: KeyModifiers.Alt);
            await ui.DrainUiAsync(host, shell);
            var afterMoveUpLines = GetLines(shell);
            Assert.Equal("        var alpha = 1;", afterMoveUpLines[4]);
            Assert.Equal("        var beta = alpha + 2;", afterMoveUpLines[5]);

            // 4. Add selection to next find match (dispatch + real primary+d) -> CursorCount grows by 1 each time (no double-fire!).
            editor.SetSelection(new EditorSelection(5, 14, 5, 14)); // inside "alpha"
            host.Frame();
            var match1Res = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.addSelectionToNextFindMatch", CommandOrigin.Palette).AsTask());
            Assert.True(match1Res.Succeeded, match1Res.Message);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, editor.CursorCount);
            var firstSel = editor.GetSelection();
            Assert.True(firstSel.HasValue && !firstSel.Value.IsEmpty);

            editor.FocusEditor();
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.KeyD, mods: Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, editor.CursorCount);

            // 5. FoldAll & UnfoldAll via Workbench command dispatch.
            editor.SetSelection(new EditorSelection(1, 1, 1, 1));
            host.Frame();
            var foldAllRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.foldAll", CommandOrigin.Palette).AsTask());
            Assert.True(foldAllRes.Succeeded, foldAllRes.Message);
            await ui.DrainUiAsync(host, shell);
            Assert.NotEmpty(editor.GetCollapsedFoldRanges());

            var unfoldAllRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.unfoldAll", CommandOrigin.Palette).AsTask());
            Assert.True(unfoldAllRes.Succeeded, unfoldAllRes.Message);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(editor.GetCollapsedFoldRanges());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task GitProCommandsRegistered_AndStatusBarGitBlameMountsCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = Path.Combine(tempRoot.FullName, "gitpro-profile");
            Directory.CreateDirectory(profileDir);

            var gitPath = GitRepositoryService.DiscoverGitExecutable();
            string wsDir;
            string sampleFile;
            bool hasGitRepo = !string.IsNullOrWhiteSpace(gitPath);
            if (hasGitRepo)
            {
                wsDir = InitTempRepo(gitPath!);
                sampleFile = WriteFile(wsDir, "Program.cs", "public static class Program\n{\n    public static int Value => 42;\n}\n");
                RunGitRaw(gitPath!, wsDir, "add", "Program.cs");
                RunGitRaw(gitPath!, wsDir, "commit", "-m", "Initial Wave 15 commit");
            }
            else
            {
                wsDir = Path.Combine(tempRoot.FullName, "gitpro-nogit-ws");
                Directory.CreateDirectory(wsDir);
                sampleFile = WriteFile(wsDir, "Program.cs", "public static class Program { }\n");
            }

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: sampleFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. All 7 Git Pro commands and Keybindings/Recent commands are registered in CommandPlatform.
            string[] expectedCommands =
            [
                "git.checkout",
                "git.stash",
                "git.fetch",
                "git.pull",
                "git.push",
                "git.commitAmend",
                "git.undoCommit",
                "workbench.action.openGlobalKeybindings",
                "workbench.action.openGlobalKeybindingsFile",
                "workbench.action.openRecent",
            ];
            foreach (var cmdId in expectedCommands)
                Assert.True(shell.CommandService.Commands.TryGetDescriptor(cmdId, out _), $"Expected command '{cmdId}' to be registered.");

            // 2. Status bar mounts StatusBarGitBlameLabel cleanly with zero diagnostics.
            Assert.Single(host.FindAllBySlot("workbench-status-bar"));
            if (hasGitRepo)
            {
                await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
                await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitBlameAsync(shell.ActiveTabState.Peek()!, lineNumber: 1, invalidateCache: true));
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("status-git-blame").Count == 1, timeoutMs: 8000);
                await ui.DrainUiAsync(host, shell);

                var blameSlot = Assert.Single(host.FindAllBySlot("status-git-blame"));
                var blameText = CollectText(blameSlot);
                Assert.Contains("AwA Test", blameText, StringComparison.Ordinal);
                Assert.Contains("Initial Wave 15 commit", blameText, StringComparison.Ordinal);
            }
            else
            {
                Assert.Single(host.FindAllBySlot("status-git-blame-empty"));
            }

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
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });

    private string InitTempRepo(string gitPath)
    {
        var dir = Path.Combine(tempRoot.FullName, "gitpro-repo");
        Directory.CreateDirectory(dir);
        RunGitRaw(gitPath, dir, "init", "-b", "main");
        RunGitRaw(gitPath, dir, "config", "user.name", "AwA Test");
        RunGitRaw(gitPath, dir, "config", "user.email", "test@awacode.local");
        RunGitRaw(gitPath, dir, "config", "commit.gpgsign", "false");
        RunGitRaw(gitPath, dir, "config", "tag.gpgsign", "false");
        return dir;
    }

    private static void RunGitRaw(string gitPath, string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workingDirectory);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment.Remove("GIT_DIR");
        psi.Environment.Remove("GIT_WORK_TREE");
        psi.Environment.Remove("GIT_INDEX_FILE");
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_MESSAGES"] = "C";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}\n{stdout}");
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
            Name = "Wave15ShellWiringTests-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); }
        catch { }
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
                if (!shell.IsBusy && queue.Count == 0)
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

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, int timeoutMs = 8000)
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
            await task;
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
