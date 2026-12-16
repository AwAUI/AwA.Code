using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Tasks;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchTasksTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-tasks-ui-");

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string CreateWorkspace(string name)
    {
        var dir = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string workspaceDir, string relativePath, string content)
    {
        var full = Path.Combine(workspaceDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        return full;
    }

    private Workbench CreateWorkbench(string workspacePath, bool trusted) =>
        new(new WorkbenchOptions
        {
            InitialPath = workspacePath,
            ProfileDirectory = Path.Combine(tempRoot.FullName, $"profile-{Guid.NewGuid():N}"),
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = trusted,
        });

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    // -------------------------------------------------------------------------
    // 1 & 2. Default Build Task -> Problems Panel, LSP Isolation, Re-run Clear, & Output Channel "任务"
    // -------------------------------------------------------------------------

    [Fact]
    public Task DefaultBuildTask_PopulatesProblemsAndTaskOutputChannel_AndRerunPreservesLspDiagnostics() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateWorkspace("build-problems");
            var csFile = WriteWorkspaceFile(ws, "src/Program.cs", "class Program { void M() { var x = missing; } }\n");
            var tsFile = WriteWorkspaceFile(ws, "src/app.ts", "const n: number = 'oops';\n");

            var emitScript = WriteWorkspaceFile(
                ws,
                "build_fail.sh",
                """
                #!/bin/sh
                echo "REAL_TASK_OUTPUT_HEADER"
                echo "src/Program.cs(1,36): error CS0103: The name 'missing' does not exist"
                echo "src/app.ts(1,7): error TS2322: Type 'string' is not assignable to type 'number'."
                echo "REAL_TASK_OUTPUT_FOOTER"
                exit 0
                """);

            WriteWorkspaceFile(
                ws,
                ".vscode/tasks.json",
                $$"""
                {
                    // Real build task with both $msCompile and $tsc matchers
                    "version": "2.0.0",
                    "tasks": [
                        {
                            "label": "Build Workspace",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "sh \"{{emitScript.Replace("\\", "\\\\")}}\"",
                            "group": {
                                "kind": "build",
                                "isDefault": true,
                            },
                            "problemMatcher": ["$msCompile", "$tsc"],
                        },
                    ],
                }
                """);

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(ws, trusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Seed an existing LSP diagnostic on src/app.ts BEFORE running the task.
            var tsUri = CanonicalUri(tsFile);
            var csUri = CanonicalUri(csFile);
            Assert.True(shell.DiagnosticStore.Publish(
                providerId: "typescript",
                sessionGeneration: 1,
                documentUri: tsUri,
                documentVersion: 1,
                diagnostics:
                [
                    new WorkspaceDiagnosticEntry(
                        StartLineNumber: 1,
                        StartColumn: 1,
                        EndLineNumber: 1,
                        EndColumn: 6,
                        Severity: WorkspaceDiagnosticSeverity.Warning,
                        Message: "Pre-existing LSP warning",
                        Source: "ts-lsp",
                        Code: "LSP900"),
                ]));

            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.ProblemCounts.Errors);
            Assert.Equal(1, shell.ProblemCounts.Warnings);

            // Execute default build task through Workbench.
            var run1 = await shell.RunDefaultBuildTaskAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.True(run1.Succeeded, run1.ErrorMessage);
            Assert.Equal("Build Workspace", shell.LastExecutedTaskLabel);
            Assert.Single(shell.WorkspaceTasks);

            // Problems panel store updated with real errors while preserving LSP warning.
            Assert.Equal(2, shell.ProblemCounts.Errors);
            Assert.Equal(1, shell.ProblemCounts.Warnings);

            var snap1 = shell.GetProblemsSnapshot();
            var taskProviderId = TaskProblemDiagnosticPublisher.GetProviderId(shell.WorkspaceTasks[0].Id);
            Assert.Contains(snap1.FlatItems, i => i.ProviderId == taskProviderId && i.Code == "CS0103" && i.CanonicalUriKey == WorkspaceDiagnosticStore.NormalizeUriKey(csUri));
            Assert.Contains(snap1.FlatItems, i => i.ProviderId == taskProviderId && i.Code == "TS2322" && i.CanonicalUriKey == WorkspaceDiagnosticStore.NormalizeUriKey(tsUri));
            Assert.Contains(snap1.FlatItems, i => i.ProviderId == "typescript" && i.Code == "LSP900");

            // Output channel "任务" received real stdout lines and bottom panel opened on Output tab.
            Assert.Contains(Workbench.TasksOutputChannel, shell.OutputChannels);
            var outputLines = shell.GetOutputLines(Workbench.TasksOutputChannel);
            Assert.Contains(outputLines, l => l.Contains("REAL_TASK_OUTPUT_HEADER", StringComparison.Ordinal));
            Assert.Contains(outputLines, l => l.Contains("CS0103", StringComparison.Ordinal));
            Assert.Contains(outputLines, l => l.Contains("REAL_TASK_OUTPUT_FOOTER", StringComparison.Ordinal));
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.OutputBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.Equal(Workbench.TasksOutputChannel, shell.ActiveOutputChannel);

            // Now update build script to emit ZERO compiler errors and re-run last task.
            WriteWorkspaceFile(
                ws,
                "build_fail.sh",
                """
                #!/bin/sh
                echo "CLEAN_BUILD_OK"
                exit 0
                """);

            var run2 = await shell.ReRunLastTaskAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(run2);
            Assert.True(run2!.Succeeded, run2.ErrorMessage);
            Assert.Equal(0, shell.ProblemCounts.Errors);
            Assert.Equal(1, shell.ProblemCounts.Warnings);

            // Task diagnostics cleared cleanly while LSP diagnostic remains 100% intact.
            var snap2 = shell.GetProblemsSnapshot();
            Assert.DoesNotContain(snap2.FlatItems, i => i.ProviderId == taskProviderId);
            var remainingLsp = Assert.Single(snap2.FlatItems);
            Assert.Equal("typescript", remainingLsp.ProviderId);
            Assert.Equal("LSP900", remainingLsp.Code);
            Assert.Contains(shell.GetOutputLines(Workbench.TasksOutputChannel), l => l.Contains("CLEAN_BUILD_OK", StringComparison.Ordinal));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. RunPreLaunchTaskAsync: Succeeded -> true, Non-Zero Exit -> false, Background Ready -> true
    // -------------------------------------------------------------------------

    [Fact]
    public Task RunPreLaunchTaskAsync_HandlesSuccessFailureAndBackgroundReadyWithoutBlocking() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateWorkspace("prelaunch");
            WriteWorkspaceFile(
                ws,
                ".vscode/tasks.json",
                $$"""
                {
                    "version": "2.0.0",
                    "tasks": [
                        {
                            "label": "pre-ok",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "echo PRELAUNCH_OK",
                        },
                        {
                            "label": "pre-fail",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "echo PRELAUNCH_FAIL; exit 7",
                        },
                        {
                            "label": "pre-watch",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "echo 'Starting compilation in watch mode...'; sleep 0.05; echo 'Found 0 errors. Watching for file changes.'; sleep 60",
                            "isBackground": true,
                            "problemMatcher": "$tsc-watch",
                        },
                    ],
                }
                """);

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(ws, trusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.True(await shell.RunPreLaunchTaskAsync("pre-ok"));
            Assert.False(await shell.RunPreLaunchTaskAsync("pre-fail"));
            Assert.False(await shell.RunPreLaunchTaskAsync("does-not-exist"));

            var sw = Stopwatch.StartNew();
            bool bgReady = await shell.RunPreLaunchTaskAsync("pre-watch");
            sw.Stop();

            Assert.True(bgReady);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Background preLaunchTask blocked too long: {sw.Elapsed}");

            var activeRun = Assert.Single(shell.ActiveTaskRuns);
            Assert.Equal("pre-watch", activeRun.Label);
            Assert.Equal(TaskRunState.Ready, activeRun.State);
            Assert.NotNull(activeRun.ProcessId);
            int bgPid = activeRun.ProcessId!.Value;
            Assert.True(IsProcessAlive(bgPid));

            await shell.TerminateActiveTasksAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.ActiveTaskRuns);
            Assert.True(await WaitUntilProcessDeadAsync(bgPid, TimeSpan.FromSeconds(3)));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Untrusted Workspace Refuses Execution with Zero Child Processes
    // -------------------------------------------------------------------------

    [Fact]
    public Task UntrustedWorkspace_RefusesDefaultBuildAndPreLaunch_WithZeroProcessesSpawned() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateWorkspace("untrusted");
            var sentinelFile = Path.Combine(ws, "must-never-exist.txt");

            WriteWorkspaceFile(
                ws,
                ".vscode/tasks.json",
                $$"""
                {
                    "version": "2.0.0",
                    "tasks": [
                        {
                            "label": "Dangerous Build",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "touch \"{{sentinelFile.Replace("\\", "\\\\")}}\"",
                            "group": {
                                "kind": "build",
                                "isDefault": true,
                            },
                        },
                    ],
                }
                """);

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(ws, trusted: false);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsWorkspaceTrusted);

            var buildRes = await shell.RunDefaultBuildTaskAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.False(buildRes.Succeeded);
            Assert.Equal(TaskFailureKind.UntrustedWorkspace, buildRes.FailureKind);
            Assert.False(File.Exists(sentinelFile));
            Assert.Empty(shell.ActiveTaskRuns);

            var byLabelRes = await shell.RunTaskByLabelAsync("Dangerous Build");
            Assert.False(byLabelRes.Succeeded);
            Assert.Equal(TaskFailureKind.UntrustedWorkspace, byLabelRes.FailureKind);
            Assert.False(File.Exists(sentinelFile));

            Assert.False(await shell.RunPreLaunchTaskAsync("Dangerous Build"));
            Assert.False(File.Exists(sentinelFile));
            Assert.Contains(shell.GetOutputLines(Workbench.TasksOutputChannel), l => l.Contains(shell.L("taskRun.rejectedUntrusted", "Dangerous Build"), StringComparison.Ordinal));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. StatusBarTaskIndicator + RunTask QuickPick Render Zero Diagnostics & Teardown Leaves Zero Processes
    // -------------------------------------------------------------------------

    [Fact]
    public Task StatusBarTaskIndicatorAndQuickPick_RenderWithZeroDiagnostics_AndTeardownKillsAllProcesses() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateWorkspace("indicator-and-teardown");
            WriteWorkspaceFile(
                ws,
                ".vscode/tasks.json",
                $$"""
                {
                    "version": "2.0.0",
                    "tasks": [
                        {
                            "label": "Compile App",
                            "detail": "Default build step",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "echo COMPILED",
                            "group": { "kind": "build", "isDefault": true },
                        },
                        {
                            "label": "Run Unit Tests",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.Sh)}}, "args": ["-c"] } },
                            "command": "echo TESTS_OK",
                            "group": "test",
                        },
                        {
                            "label": "Dev Watch Server",
                            "type": "shell",
                            "options": { "shell": { "executable": {{System.Text.Json.JsonSerializer.Serialize(TestShell.ChildShell)}}, "args": ["{{TestShell.ChildFlag}}"] } },
                            "command": {{System.Text.Json.JsonSerializer.Serialize(TestShell.StartChild("BG_CHILD_PID", "SERVER_READY_OK"))}},
                            "isBackground": true,
                            "problemMatcher": {
                                "owner": "dev-server",
                                "pattern": {
                                    "regexp": "^ERROR:(.+):(\\d+):(.*)$",
                                    "file": 1,
                                    "line": 2,
                                    "message": 3,
                                },
                                "background": {
                                    "activeOnStart": true,
                                    "endsPattern": "^SERVER_READY_OK$",
                                },
                            },
                        },
                    ],
                }
                """);

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(ws, trusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Initially 0 active tasks -> BuildStatusBarTaskIndicator renders wb-hidden placeholder.
            var emptySlot = Assert.Single(host.FindAllBySlot("status-tasks-empty"));
            Assert.Contains("wb-hidden", emptySlot.Classes);
            Assert.Empty(host.FindAllBySlot("status-tasks"));

            // Open native Run Task QuickPick and verify items + badges render cleanly.
            shell.OpenRunTaskQuickPickOnUi();
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 3);

            Assert.Equal(shell.L("tasks.runTaskTitle"), shell.ActiveQuickPickTitle);
            var qpItems = host.FindAllBySlot("quickpick-item");
            var itemTexts = qpItems.Select(CollectText).ToArray();
            Assert.Contains(itemTexts, t => t.Contains("Compile App", StringComparison.Ordinal) && t.Contains(shell.L("tasks.defaultBuild"), StringComparison.Ordinal));
            Assert.Contains(itemTexts, t => t.Contains("Run Unit Tests", StringComparison.Ordinal) && t.Contains(shell.L("tasks.test"), StringComparison.Ordinal));
            Assert.Contains(itemTexts, t => t.Contains("Dev Watch Server", StringComparison.Ordinal) && t.Contains(shell.L("tasks.background"), StringComparison.Ordinal));

            using (var bmp = host.RenderBitmap())
                Assert.True(bmp.Width > 0 && bmp.Height > 0);

            // Click "Dev Watch Server" in QuickPick -> starts real background process and updates StatusBarTaskIndicator.
            var bgItem = qpItems.Single(el => CollectText(el).Contains("Dev Watch Server", StringComparison.Ordinal));
            host.Click(bgItem);

            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveTaskRuns.Any(r => r.Label == "Dev Watch Server" && r.State == TaskRunState.Ready) &&
                      host.FindAllBySlot("status-tasks").Count == 1,
                TimeSpan.FromSeconds(8));

            var activeSlot = Assert.Single(host.FindAllBySlot("status-tasks"));
            Assert.Equal("1", activeSlot.GetAttribute("data-active-count"));
            Assert.Equal("Dev Watch Server", activeSlot.GetAttribute("data-task-label"));
            Assert.Contains("Dev Watch Server", CollectText(activeSlot), StringComparison.Ordinal);

            using (var bmp = host.RenderBitmap())
                Assert.True(bmp.Width > 0 && bmp.Height > 0);

            var activeRun = Assert.Single(shell.ActiveTaskRuns);
            int shellPid = activeRun.ProcessId!.Value;
            Assert.True(IsProcessAlive(shellPid));

            int? grandchildPid = TryExtractChildPid(shell.GetOutputLines(Workbench.TasksOutputChannel));
            Assert.NotNull(grandchildPid);
            Assert.True(IsProcessAlive(grandchildPid!.Value));

            // Clicking the status bar task indicator opens the active-task output/terminate QuickPick menu.
            host.Click(activeSlot);
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && shell.ActiveQuickPickTitle == shell.L("tasks.activeTitle"));
            var menuTexts = host.FindAllBySlot("quickpick-item").Select(CollectText).ToArray();
            Assert.Contains(menuTexts, t => t.Contains(shell.L("tasks.viewOutput"), StringComparison.Ordinal));
            Assert.Contains(menuTexts, t => t.Contains(shell.L("tasks.terminateTask", "Dev Watch Server"), StringComparison.Ordinal));

            Assert.Empty(host.Diagnostics);

            // Teardown MUST kill BOTH the background shell process and its child sleep process cleanly!
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await WaitUntilProcessDeadAsync(shellPid, TimeSpan.FromSeconds(3)), $"Shell PID {shellPid} lingered after teardown!");
            Assert.True(await WaitUntilProcessDeadAsync(grandchildPid.Value, TimeSpan.FromSeconds(3)), $"Child PID {grandchildPid.Value} lingered after teardown!");
        });

    // -------------------------------------------------------------------------
    // OS Process Helpers
    // -------------------------------------------------------------------------

    private static int? TryExtractChildPid(IReadOnlyList<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var idx = lines[i].IndexOf("BG_CHILD_PID=", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var raw = lines[i][(idx + "BG_CHILD_PID=".Length)..].Trim();
                if (int.TryParse(raw, out var pid) && pid > 0)
                    return pid;
            }
        }
        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Append(te.Content);
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            int rc = OperatingSystem.IsMacOS() ? MacKill(pid, 0) : LinuxKill(pid, 0);
            if (rc == 0)
                return true;
            return Marshal.GetLastPInvokeError() == 1;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntilProcessDeadAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
                return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return !IsProcessAlive(pid);
    }

    [DllImport("libSystem.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int MacKill(int pid, int sig);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int LinuxKill(int pid, int sig);

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            Task? bodyTask = null;
            try
            {
                bodyTask = body(ui);
                ui.PumpContinuationsUntilDone(bodyTask);
                bodyTask.GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Tasks.UiTest",
        };
        thread.Start();
        return done.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            try
            {
                uiQueue.Add(() =>
                {
                    action();
                    activeHost?.Frame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + 5000;
            while (shell.IsBusy && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            Assert.True(condition(), "Condition did not become true before timeout.");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            return tcs.Task;
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                uiQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in uiQueue.GetConsumingEnumerable())
                work();
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}