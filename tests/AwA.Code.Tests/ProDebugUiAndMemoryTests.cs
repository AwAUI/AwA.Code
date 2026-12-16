using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class ProDebugUiAndMemoryTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-p14d-")
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    private static Workbench CreateTestWorkbench(
        string initialPath,
        string? profileDirectory = null,
        bool isWorkspaceTrusted = true,
        string initialSidebarView = "debug") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDirectory,
            InitialSidebarView = initialSidebarView,
            IsWorkspaceTrusted = isWorkspaceTrusted,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });

    // -------------------------------------------------------------------------
    // 1. Real Microsoft debugpy 1.8.20: Floating Toolbar, Restart, Debug Hover,
    //    Live SetVariable, and Inline Variable Values
    // -------------------------------------------------------------------------

    [Fact]
    public Task RealDebugpy_FloatingToolbar_DebugHover_SetVariable_InlineValues_AndRestart() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TryVerifyRealDebugpyAvailable(out var pythonExe, out var debugpyLibs))
                return;

            Assert.True(File.Exists(pythonExe));
            Assert.True(Directory.Exists(debugpyLibs));

            var wsDir = CreateTempDirectory("awacode-p14d-debugpy-");
            // Line 1: import os
            // Line 2: (blank)
            // Line 3: def calc(x):
            // Line 4:     y = x * 2
            // Line 5:     print(f"RESULT={y}", flush=True)
            // Line 6:     return y
            // Line 7: (blank)
            // Line 8: print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
            // Line 9: total = calc(15)
            // Line 10: print(f"FINAL={total}", flush=True)
            var scriptContent = string.Join('\n',
            [
                "import os",
                "",
                "def calc(x):",
                "    y = x * 2",
                "    print(f\"RESULT={y}\", flush=True)",
                "    return y",
                "",
                "print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
                "total = calc(15)",
                "print(f\"FINAL={total}\", flush=True)",
                "",
            ]);
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "app.py", scriptContent);

            WriteWorkspaceFile(wsDir.FullName, ".vscode/launch.json", """
                {
                  "version": "0.2.0",
                  "configurations": [
                    {
                      "name": "Python: Pro Debug UI E2E",
                      "type": "debugpy",
                      "request": "launch",
                      "program": "${workspaceFolder}/app.py",
                      "cwd": "${workspaceFolder}",
                      "console": "internalConsole",
                      "justMyCode": true
                    }
                  ]
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            // Explicitly enable debug.inlineValues = "on" in User settings.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "debug.inlineValues": "on" }""",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask());
            await ui.DrainUiAsync(host, shell);

            // Floating Debug Action Toolbar MUST NOT exist before starting a debug session.
            Assert.Empty(host.FindAllBySlot("debug-floating-toolbar"));

            // Set breakpoint at line 4 (`    y = x * 2`).
            var bp = shell.ToggleBreakpoint(scriptPath, 4);
            Assert.True(bp.IsActive);
            host.Frame();

            // Launch real debugpy session.
            var started = await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(), TimeSpan.FromSeconds(25));
            Assert.True(started, $"StartDebuggingAsync failed: {shell.DebugFeedbackMessageState.Peek()}");
            int firstAdapterPid = shell.LastDebugAdapterProcessId!.Value;

            // Wait until paused at line 4 with variables & inline values populated.
            var normalizedScriptKey = BreakpointStore.NormalizeSourceKey(scriptPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused &&
                      shell.ActiveDebugScopes.Count > 0 &&
                      shell.DebugInlineValuesState.Peek().TryGetValue(normalizedScriptKey, out var iv) &&
                      iv.Count > 0,
                TimeSpan.FromSeconds(20));

            // 1) Floating Top-Center Debug Action Toolbar appears with Continue/Pause/Step/Restart/Stop buttons!
            var floatingBar = Assert.Single(host.FindAllBySlot("debug-floating-toolbar"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-continue"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-pause"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-step-over"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-step-into"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-step-out"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-restart"));
            Assert.NotNull(FindElementBySlot(floatingBar, "debug-float-stop"));

            // 2) Live Inline Variable Values populate in state AND render on EditorPane!
            var inlineEntries = shell.DebugInlineValuesState.Peek()[normalizedScriptKey];
            Assert.Contains(inlineEntries, static e => e.Text.Contains("x = 15", StringComparison.Ordinal));
            Assert.NotEmpty(host.FindAllBySlot("debug-inline-values-overlay"));

            // 3) Paused Debug Hover on local variable `x` (line 4, col 9 -> `    y = x * 2`) returns live value from debugpy!
            var hover = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowHoverAsync(new TextPosition(4, 9)),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(hover);
            Assert.Contains("调试求值", hover!.Markdown, StringComparison.Ordinal);
            Assert.Contains("x = 15", hover.Markdown, StringComparison.Ordinal);

            // 4) Live SetVariable mutates `x` from 15 -> 50, updating Variables snapshot, Watch, & program output!
            shell.AddDebugWatchExpression("x * 2");
            await ui.WaitUntilAsync(
                host,
                () => shell.WatchValues.Peek().Any(static w => w.Expression == "x * 2" && w.Value == "30"),
                TimeSpan.FromSeconds(8));

            var localsScope = Assert.Single(shell.ActiveDebugScopes, static s =>
                s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
            var setVarRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.SetDebugVariableValueAsync(localsScope.VariablesReference, "x", "50"),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(setVarRes);
            Assert.Equal("50", setVarRes!.Value);

            var updatedLocals = shell.GetDebugVariables(localsScope.VariablesReference);
            Assert.Equal("50", Assert.Single(updatedLocals, static v => v.Name == "x").Value);
            Assert.Contains(shell.WatchValues.Peek(), static w => w.Expression == "x * 2" && w.Value == "100");
            Assert.Contains(shell.DebugInlineValuesState.Peek()[normalizedScriptKey], static e => e.Text.Contains("x = 50", StringComparison.Ordinal));

            // 5) Restart live session via RestartDebugSessionAsync -> re-hits breakpoint with fresh `x = 15`!
            var restarted = await ui.PumpWhileWaitingAsync(host, shell.RestartDebugSessionAsync(), TimeSpan.FromSeconds(25));
            Assert.True(restarted, $"RestartDebugSessionAsync failed: {shell.DebugFeedbackMessageState.Peek()}");
            int secondAdapterPid = shell.LastDebugAdapterProcessId!.Value;

            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused &&
                      shell.ActiveDebugScopes.Count > 0 &&
                      shell.DebugInlineValuesState.Peek().TryGetValue(normalizedScriptKey, out var iv2) &&
                      iv2.Any(static e => e.Text.Contains("x = 15", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20));

            // Re-mutate `x` to 25 and continue to completion to prove mutated variable affects actual program stdout!
            var restartedLocalsScope = Assert.Single(shell.ActiveDebugScopes, static s =>
                s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
            var setVarRes2 = await ui.PumpWhileWaitingAsync(
                host,
                shell.SetDebugVariableValueAsync(restartedLocalsScope.VariablesReference, "x", "25"),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(setVarRes2);
            Assert.Equal("25", setVarRes2!.Value);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.ContinueDebugAsync(), TimeSpan.FromSeconds(10)));
            await ui.WaitUntilAsync(
                host,
                () => !shell.IsDebugSessionActive &&
                      shell.DebugInlineValuesState.Peek().Count == 0 &&
                      host.FindAllBySlot("debug-floating-toolbar").Count == 0,
                TimeSpan.FromSeconds(15));

            // Verify Floating Toolbar disappeared & Inline Values cleared & stdout reflects mutated `x = 25 -> 50`.
            Assert.Empty(host.FindAllBySlot("debug-floating-toolbar"));
            Assert.Empty(shell.DebugInlineValuesState.Peek());
            Assert.Empty(host.FindAllBySlot("debug-inline-values-overlay"));

            var combinedOutput = string.Concat(shell.DebugConsoleEntries.Select(static e => e.Text));
            Assert.Contains("RESULT=50", combinedOutput, StringComparison.Ordinal);
            Assert.Contains("FINAL=50", combinedOutput, StringComparison.Ordinal);

            // Verify zero orphan processes for all spawned adapters & debuggees.
            await WaitUntilProcessExitedAsync(firstAdapterPid, TimeSpan.FromSeconds(5));
            await WaitUntilProcessExitedAsync(secondAdapterPid, TimeSpan.FromSeconds(5));
            Assert.False(IsProcessAlive(firstAdapterPid), $"First debugpy adapter {firstAdapterPid} leaked!");
            Assert.False(IsProcessAlive(secondAdapterPid), $"Second debugpy adapter {secondAdapterPid} leaked!");

            foreach (var pid in ExtractAllPids(combinedOutput, "DEBUGGEE_PID="))
            {
                await WaitUntilProcessExitedAsync(pid, TimeSpan.FromSeconds(5));
                Assert.False(IsProcessAlive(pid), $"Python debuggee process {pid} leaked!");
            }

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Breakpoint Condition/HitCount/Logpoint Editing, Exception Filters,
    //    Compound Launch Selector, & Atomic Workspace Persistence Round-Trip
    // -------------------------------------------------------------------------

    [Fact]
    public Task BreakpointDetails_ExceptionFilters_Compounds_AndWorkspacePersistenceRoundTrip() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-p14d-bp-ws-");
            var profileDir = CreateTempDirectory("awacode-p14d-bp-profile-");
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "worker.py", "def run(n):\n    total = n + 1\n    return total\n");
            WriteWorkspaceFile(wsDir.FullName, ".vscode/launch.json", """
                {
                  "version": "0.2.0",
                  "configurations": [
                    {
                      "name": "Worker A",
                      "type": "debugpy",
                      "request": "launch",
                      "program": "${workspaceFolder}/worker.py"
                    },
                    {
                      "name": "Worker B",
                      "type": "debugpy",
                      "request": "launch",
                      "program": "${workspaceFolder}/worker.py"
                    }
                  ],
                  "compounds": [
                    {
                      "name": "All Workers",
                      "configurations": ["Worker A", "Worker B"],
                      "stopAll": true
                    }
                  ]
                }
                """);

            string? persistedPath;
            using (var host1 = new ArcTestHost(1280, 800))
            {
                var shell1 = CreateTestWorkbench(scriptPath, profileDirectory: profileDir.FullName, initialSidebarView: "debug");
                host1.Mount(shell1);
                shell1.InitializeDebugService();
                await ui.DrainUiAsync(host1, shell1);

                await ui.PumpWhileWaitingAsync(host1, shell1.ReloadLaunchConfigurationsAsync());
                Assert.Equal(2, shell1.LaunchConfigurations.Count);
                var compound = Assert.Single(shell1.LaunchCompounds);
                Assert.Equal("All Workers", compound.Name);

                var selector = Assert.Single(host1.FindAllBySlot("debug-config-selector"));
                Assert.Equal("3", selector.GetAttribute("data-config-count"));
                Assert.Equal("1", selector.GetAttribute("data-compound-count"));

                // Add breakpoint on line 2 & configure Condition + HitCondition + Logpoint.
                var bp = shell1.ToggleBreakpoint(scriptPath, 2);
                Assert.True(bp.IsActive);

                var updated = shell1.SetDebugBreakpointDetailsOnUi(
                    scriptPath,
                    2,
                    condition: "n > 5",
                    hitCondition: "3",
                    logMessage: "worker hit n={n}",
                    enabled: true);
                Assert.NotNull(updated);
                Assert.Equal("n > 5", updated!.Condition);
                Assert.Equal("3", updated.HitCondition);
                Assert.Equal("worker hit n={n}", updated.LogMessage);

                // Toggle exception filters (`raised` & `uncaught`).
                Assert.True(shell1.SetDebugExceptionFilterEnabledOnUi("raised", true));
                Assert.True(shell1.SetDebugExceptionFilterEnabledOnUi("uncaught", true));
                host1.Frame();

                // Verify cond/hit/log badges and checked exception filter rows render in Debug sidebar.
                Assert.NotEmpty(host1.FindAllBySlot("debug-breakpoint-badge-cond"));
                Assert.NotEmpty(host1.FindAllBySlot("debug-breakpoint-badge-hit"));
                Assert.NotEmpty(host1.FindAllBySlot("debug-breakpoint-badge-log"));

                var raisedRow = Assert.Single(
                    host1.FindAllBySlot("debug-exception-filter-row"),
                    static e => e.GetAttribute("data-filter-id") == "raised");
                Assert.Equal("true", raisedRow.GetAttribute("aria-checked"));

                // Persist explicitly and verify atomic JSON file under <ProfileDirectory>/breakpoints/<hash>.json.
                await ui.PumpWhileWaitingAsync(host1, shell1.SaveWorkspaceBreakpointsAsync());
                persistedPath = shell1.GetWorkspaceBreakpointsPersistencePath();
                Assert.NotNull(persistedPath);
                Assert.True(File.Exists(persistedPath!), $"Expected persisted breakpoints file at '{persistedPath}'.");

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Mount a brand-new Workbench on the same profile + workspace and verify full round-trip restore!
            using (var host2 = new ArcTestHost(1280, 800))
            {
                var shell2 = CreateTestWorkbench(scriptPath, profileDirectory: profileDir.FullName, initialSidebarView: "debug");
                host2.Mount(shell2);
                shell2.InitializeDebugService();
                await ui.DrainUiAsync(host2, shell2);

                await ui.WaitUntilAsync(
                    host2,
                    () => shell2.BreakpointStore.GetBreakpointsForFile(scriptPath).Count == 1 &&
                          shell2.BreakpointStore.GetEnabledExceptionFilters().Count == 2,
                    TimeSpan.FromSeconds(5));

                var restoredBp = Assert.Single(shell2.BreakpointStore.GetBreakpointsForFile(scriptPath));
                Assert.Equal(2, restoredBp.Line);
                Assert.Equal("n > 5", restoredBp.Condition);
                Assert.Equal("3", restoredBp.HitCondition);
                Assert.Equal("worker hit n={n}", restoredBp.LogMessage);
                Assert.True(restoredBp.Enabled);

                var restoredFilters = shell2.BreakpointStore.GetEnabledExceptionFilters();
                Assert.Contains("raised", restoredFilters);
                Assert.Contains("uncaught", restoredFilters);

                // Verify bulk disable all / remove all controls work cleanly.
                shell2.SetAllDebugBreakpointsEnabledOnUi(false);
                Assert.False(Assert.Single(shell2.BreakpointStore.GetBreakpointsForFile(scriptPath)).Enabled);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 3. Background-Tab CodeEditor.TrimMemoryCaches(), Developer Memory Commands,
    //    and Window-Scoped MemoryTrimCoordinator Zero-Leak Teardown
    // -------------------------------------------------------------------------

    [Fact]
    public Task BackgroundTabTrim_DeveloperMemoryCommands_AndZeroLeakTeardown() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-p14d-mem-");
            var fileA = WriteWorkspaceFile(wsDir.FullName, "Alpha.cs", "public sealed class Alpha\n{\n    public int Value => 1;\n}\n");
            var fileB = WriteWorkspaceFile(wsDir.FullName, "Beta.cs", "public sealed class Beta\n{\n    public int Value => 2;\n}\n");
            var fileC = WriteWorkspaceFile(wsDir.FullName, "Gamma.cs", "public sealed class Gamma\n{\n    public int Value => 3;\n}\n");

            int baselineTrimmerCount = MemoryTrimCoordinator.Shared.RegisteredTrimmerCount;

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir.FullName, isWorkspaceTrusted: true, initialSidebarView: "files");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Window mounted -> registered exactly 1 trimmer on MemoryTrimCoordinator.Shared!
            Assert.True(shell.IsMemoryTrimmerRegistered);
            Assert.Equal(baselineTrimmerCount + 1, MemoryTrimCoordinator.Shared.RegisteredTrimmerCount);

            // Open 3 files in the editor group -> switching tabs automatically trims hidden background tabs!
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(new Uri(fileA), ExtensionViewColumn.Active, preserveFocus: false, selection: null, CancellationToken.None));
            await ui.DrainUiAsync(host, shell);

            var editorA = shell.ActiveEditor;
            Assert.NotNull(editorA);
            editorA!.SetPosition(new TextPosition(3, 12));
            host.Frame();

            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(new Uri(fileB), ExtensionViewColumn.Active, preserveFocus: false, selection: null, CancellationToken.None));
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(new Uri(fileC), ExtensionViewColumn.Active, preserveFocus: false, selection: null, CancellationToken.None));
            await ui.DrainUiAsync(host, shell);

            // Background tabs were automatically trimmed while switching tabs, preserving model text & selections 100%!
            Assert.True(shell.BackgroundTabTrimCount >= 1, $"Expected automatic background-tab trim on tab switch, got {shell.BackgroundTabTrimCount}.");
            Assert.Contains("public sealed class Alpha", editorA.GetText(), StringComparison.Ordinal);
            Assert.Equal(new TextPosition(3, 12), editorA.GetPosition());

            // CaptureRuntimeMemorySnapshot reports live resource counts & valid memory telemetry.
            var snapshot = shell.CaptureRuntimeMemorySnapshot();
            Assert.True(snapshot.OpenDocumentCount >= 3, $"Expected >= 3 open docs, got {snapshot.OpenDocumentCount}.");
            Assert.True(snapshot.OpenEditorCount >= 3, $"Expected >= 3 open editors, got {snapshot.OpenEditorCount}.");
            Assert.True(snapshot.WorkingSetBytes > 0);
            Assert.True(snapshot.ManagedHeapBytes > 0);
            Assert.Contains("Docs=", snapshot.FormatSummary(), StringComparison.Ordinal);
            Assert.Contains("Editors=", snapshot.FormatSummary(), StringComparison.Ordinal);

            // Execute `workbench.action.developer.showMemoryStatus` -> posts NotificationCenter toast with summary + primary action!
            var statusObj = await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteCommandAsync("workbench.action.developer.showMemoryStatus"));
            var statusSnapshot = Assert.IsType<RuntimeMemorySnapshot>(statusObj);
            host.Frame();

            var statusToast = shell.ActiveToastNotifications.FirstOrDefault(n =>
                n.Message.Contains("Docs=", StringComparison.Ordinal) &&
                n.Actions.Any(a => a.IsPrimary && a.Label == shell.L("memory.trimNow")));
            Assert.NotNull(statusToast);
            Assert.Equal(statusSnapshot.FormatSummary(), statusToast!.Message);

            // Execute `workbench.action.developer.trimMemory` -> invokes registered trimmer & posts MiB before/after toast!
            long trimsBefore = MemoryTrimCoordinator.Shared.TrimInvocationCount;
            var trimObj = await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteCommandAsync("workbench.action.developer.trimMemory"));
            var trimReport = Assert.IsType<MemoryTrimReport>(trimObj);
            host.Frame();

            Assert.True(MemoryTrimCoordinator.Shared.TrimInvocationCount > trimsBefore);
            Assert.True(trimReport.ExecutedTrimmerCount >= 1);
            Assert.True(trimReport.SucceededTrimmerCount >= 1);
            Assert.Equal(0, trimReport.FailedTrimmerCount);
            Assert.Contains(shell.ActiveToastNotifications, static n =>
                n.Message.Contains("MiB", StringComparison.Ordinal) &&
                n.Message.Contains("修剪器", StringComparison.Ordinal));

            // Teardown unregisters trimmer cleanly -> ZERO leaks!
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(shell.IsMemoryTrimmerRegistered);
            Assert.Equal(baselineTrimmerCount, MemoryTrimCoordinator.Shared.RegisteredTrimmerCount);
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool TryVerifyRealDebugpyAvailable(out string pythonExe, out string debugpyLibs)
    {
        pythonExe = Workbench.DiscoverLocalPythonExecutable() ?? string.Empty;
        debugpyLibs = Workbench.DiscoverLocalDebugpyLibsDirectory() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(pythonExe) && !string.IsNullOrWhiteSpace(debugpyLibs))
            return true;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var vscodeExt = Path.Combine(home, ".vscode", "extensions");
        if (OperatingSystem.IsMacOS() && Directory.Exists(vscodeExt) &&
            Directory.GetDirectories(vscodeExt, "ms-python.debugpy-*").Length > 0)
        {
            Assert.Fail("Expected local python3 + ms-python.debugpy bundled libs to be discovered on this machine.");
        }

        return false;
    }

    private static Element? FindElementBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            return root;
        foreach (var child in root.Children)
        {
            var found = FindElementBySlot(child, slot);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static List<int> ExtractAllPids(string output, string marker)
    {
        var pids = new List<int>();
        int searchFrom = 0;
        while (searchFrom < output.Length)
        {
            int idx = output.IndexOf(marker, searchFrom, StringComparison.Ordinal);
            if (idx < 0)
                break;
            int start = idx + marker.Length;
            int end = start;
            while (end < output.Length && char.IsDigit(output[end]))
                end++;
            if (end > start && int.TryParse(output[start..end], out int pid) && !pids.Contains(pid))
                pids.Add(pid);
            searchFrom = end;
        }
        return pids;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WaitUntilProcessExitedAsync(int pid, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && IsProcessAlive(pid))
            await Task.Delay(40);
    }

    public void Dispose()
    {
        foreach (var dir in tempDirectories)
        {
            try
            {
                if (dir.Exists)
                    dir.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.ProDebugMemoryTest",
        };
        thread.Start();
        return completion.Task;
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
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
