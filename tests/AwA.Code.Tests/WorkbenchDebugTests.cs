using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Debug;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchDebugTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-debug-ui-")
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
        bool isWorkspaceTrusted = true,
        string initialSidebarView = "files",
        string? displayLocale = "zh-CN") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = Path.Combine(Path.GetTempPath(), $"awacode-debug-profile-{Guid.NewGuid():N}"),
            InitialSidebarView = initialSidebarView,
            IsWorkspaceTrusted = isWorkspaceTrusted,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            DisplayLocaleOverride = displayLocale,
        });

    [Fact]
    public Task DebugSidebar_UsesEnglishChromeInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateTempDirectory("awacode-debug-english-");
            WriteWorkspaceFile(ws.FullName, "Program.cs", "class Program { static void Main() {} }\n");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(ws.FullName, initialSidebarView: "debug", displayLocale: "en");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var text = CollectText(host.Root.RootElement);
            Assert.Contains("Create launch.json", text, StringComparison.Ordinal);
            Assert.Contains("Variables", text, StringComparison.Ordinal);
            Assert.Contains("Watch", text, StringComparison.Ordinal);
            Assert.Contains("Call Stack", text, StringComparison.Ordinal);
            Assert.Contains("Breakpoints", text, StringComparison.Ordinal);
            Assert.Contains("No watch expressions", text, StringComparison.Ordinal);
            Assert.Contains("No active debug session", text, StringComparison.Ordinal);
            Assert.DoesNotContain("启动调试", text, StringComparison.Ordinal);
            Assert.DoesNotContain("调用堆栈", text, StringComparison.Ordinal);
            Assert.DoesNotContain("暂无监视表达式", text, StringComparison.Ordinal);
        });

    // -------------------------------------------------------------------------
    // 1. Real Official Microsoft debugpy 1.8.20 + Workbench Dual-Split Editors E2E
    // -------------------------------------------------------------------------

    [Fact]
    public Task RealDebugpy_WorkbenchSplitEditors_BreakpointAndFrameProjection_StackVariablesConsoleStepAndCleanExit() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TryVerifyRealDebugpyAvailable(out var pythonExe, out var debugpyLibs))
                return;

            Assert.True(File.Exists(pythonExe));
            Assert.True(Directory.Exists(debugpyLibs));

            var wsDir = CreateTempDirectory("awacode-debugpy-wb-");
            // Line 1: import os
            // Line 2: (blank)
            // Line 3: def calc(x):
            // Line 4:     y = x * 2
            // Line 5:     msg = f"结果={y}"
            // Line 6:     print(msg, flush=True)
            // Line 7:     return y
            // Line 8: (blank)
            // Line 9: print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
            // Line 10: total = calc(15)
            // Line 11: print(f"完成={total}", flush=True)
            var scriptContent = string.Join('\n',
            [
                "import os",
                "",
                "def calc(x):",
                "    y = x * 2",
                "    msg = f\"结果={y}\"",
                "    print(msg, flush=True)",
                "    return y",
                "",
                "print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
                "total = calc(15)",
                "print(f\"完成={total}\", flush=True)",
                "",
            ]);
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "app.py", scriptContent);

            WriteWorkspaceFile(wsDir.FullName, ".vscode/launch.json", """
                {
                  // Real debugpy configuration parsed by Workbench
                  "version": "0.2.0",
                  "configurations": [
                    {
                      "name": "Python: Workbench E2E",
                      "type": "debugpy",
                      "request": "launch",
                      "program": "${workspaceFolder}/app.py",
                      "cwd": "${workspaceFolder}",
                      "console": "internalConsole",
                      "justMyCode": true,
                    },
                  ],
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            var configs = await ui.PumpWhileWaitingAsync(host, shell.ReloadLaunchConfigurationsAsync());
            var launchCfg = Assert.Single(configs);
            Assert.Equal("Python: Workbench E2E", launchCfg.Name);

            // Split active Python document into Left + Right editors sharing the exact same document session.
            var (handled, _, _, _) = shell.TryExecuteExtensionWorkbenchCommandOnUi("workbench.action.splitEditorRight", []);
            Assert.True(handled);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.GroupCount);
            var visibleTabs = shell.GetVisibleTabsWithColumns();
            Assert.Equal(2, visibleTabs.Count);
            var leftTab = visibleTabs[0].Tab;
            var rightTab = visibleTabs[1].Tab;
            Assert.Same(leftTab.Session, rightTab.Session);
            Assert.NotNull(leftTab.View);
            Assert.NotNull(rightTab.View);
            Assert.NotSame(leftTab.View, rightTab.View);
            var editorLeft = leftTab.View!;
            var editorRight = rightTab.View!;

            // Toggle breakpoint on line 4 via gutter click -> BOTH split CodeEditors must immediately show line 4!
            var clickArgs = new CodeEditorGutterClickEventArgs(4, 4, PointerButtons.Left, KeyModifiers.None);
            shell.HandleEditorGutterClickOnUi(leftTab, clickArgs);
            Assert.True(clickArgs.Handled);
            host.Frame();

            Assert.Equal(1, shell.DebugBreakpointCount);
            var leftBp = Assert.Single(editorLeft.BreakpointMarkers);
            var rightBp = Assert.Single(editorRight.BreakpointMarkers);
            Assert.Equal(4, leftBp.LineNumber);
            Assert.Equal(4, rightBp.LineNumber);

            // Start real official Microsoft debugpy 1.8.20 (using Workbench's built-in Python/debugpy auto-discovery).
            var started = await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(), TimeSpan.FromSeconds(25));
            Assert.True(started, $"StartDebuggingAsync failed: {shell.DebugFeedbackMessageState.Peek()}");
            Assert.NotNull(shell.LastDebugAdapterProcessId);
            int adapterPid = shell.LastDebugAdapterProcessId!.Value;

            // Wait until real breakpoint hit is reflected in call stack, scopes, variables, AND BOTH split editors!
            await ui.WaitUntilAsync(
                host,
                () => shell.DebugState == DebugSessionState.Stopped &&
                      shell.ActiveDebugCallStack.Count >= 2 &&
                      shell.ActiveDebugScopes.Count > 0 &&
                      editorLeft.DebugFrameMarker == new CodeEditorDebugFrameMarker(4, IsTopFrame: true) &&
                      editorRight.DebugFrameMarker == new CodeEditorDebugFrameMarker(4, IsTopFrame: true),
                TimeSpan.FromSeconds(20));

            // Both split editors highlight paused line 4 as top frame AND keep verified breakpoint on line 4.
            Assert.Equal(new CodeEditorDebugFrameMarker(4, IsTopFrame: true), editorLeft.DebugFrameMarker);
            Assert.Equal(new CodeEditorDebugFrameMarker(4, IsTopFrame: true), editorRight.DebugFrameMarker);
            Assert.Equal(CodeEditorBreakpointVisualState.Verified, Assert.Single(editorLeft.BreakpointMarkers).State);
            Assert.Equal(CodeEditorBreakpointVisualState.Verified, Assert.Single(editorRight.BreakpointMarkers).State);

            // Verify real call stack & local variables (`x == 15`).
            var topFrame = shell.ActiveDebugCallStack[0];
            var callerFrame = shell.ActiveDebugCallStack[1];
            Assert.Equal("calc", topFrame.Name);
            Assert.Equal(4, topFrame.Line);
            Assert.Equal(10, callerFrame.Line);

            var localsScope = Assert.Single(shell.ActiveDebugScopes, static s =>
                s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
            var locals = shell.GetDebugVariables(localsScope.VariablesReference);
            var varX = Assert.Single(locals, static v => v.Name == "x");
            Assert.Equal("15", varX.Value);
            Assert.Equal("int", varX.Type);

            // Watch expression evaluates live on paused frame.
            shell.AddDebugWatchExpression("x * 3");
            await ui.WaitUntilAsync(
                host,
                () => shell.WatchValues.Peek().Any(static w => w.Expression == "x * 3" && w.Value == "45"),
                TimeSpan.FromSeconds(8));

            // Evaluate expression in Debug Console and verify result + console entries.
            var evalResult = await ui.PumpWhileWaitingAsync(host, shell.EvaluateDebugExpressionAsync("x + 100"));
            Assert.NotNull(evalResult);
            Assert.Equal("115", evalResult!.Result);
            Assert.Contains(shell.DebugConsoleEntries, static e => e.Kind == DebugConsoleEntryKind.Input && e.Text == "x + 100");
            Assert.Contains(shell.DebugConsoleEntries, static e => e.Kind == DebugConsoleEntryKind.Result && e.Text == "115");

            // Select caller stack frame (<module> at line 10) -> BOTH split editors project secondary frame marker!
            var switchedToCaller = await ui.PumpWhileWaitingAsync(host, shell.SelectDebugStackFrameAsync(callerFrame.Id));
            Assert.True(switchedToCaller);
            Assert.Equal(new CodeEditorDebugFrameMarker(10, IsTopFrame: false), editorLeft.DebugFrameMarker);
            Assert.Equal(new CodeEditorDebugFrameMarker(10, IsTopFrame: false), editorRight.DebugFrameMarker);

            // Switch back to top frame (calc at line 4).
            var switchedBack = await ui.PumpWhileWaitingAsync(host, shell.SelectDebugStackFrameAsync(topFrame.Id));
            Assert.True(switchedBack);
            Assert.Equal(new CodeEditorDebugFrameMarker(4, IsTopFrame: true), editorLeft.DebugFrameMarker);
            Assert.Equal(new CodeEditorDebugFrameMarker(4, IsTopFrame: true), editorRight.DebugFrameMarker);

            // Step over (F10) -> BOTH split editors advance paused highlight to line 5 and variable y = 30 appears!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StepOverDebugAsync()));
            await ui.WaitUntilAsync(
                host,
                () => shell.DebugState == DebugSessionState.Stopped &&
                      editorLeft.DebugFrameMarker == new CodeEditorDebugFrameMarker(5, IsTopFrame: true) &&
                      editorRight.DebugFrameMarker == new CodeEditorDebugFrameMarker(5, IsTopFrame: true) &&
                      shell.ActiveDebugScopes.Count > 0,
                TimeSpan.FromSeconds(15));

            var localsScope2 = Assert.Single(shell.ActiveDebugScopes, static s =>
                s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
            var locals2 = shell.GetDebugVariables(localsScope2.VariablesReference);
            Assert.Equal("30", Assert.Single(locals2, static v => v.Name == "y").Value);

            // Continue to completion -> DebugFrameMarker cleared on BOTH split editors, output captured, zero orphan processes!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.ContinueDebugAsync()));
            await ui.WaitUntilAsync(
                host,
                () => shell.DebugState == DebugSessionState.Terminated &&
                      !shell.IsDebugSessionActive &&
                      editorLeft.DebugFrameMarker is null &&
                      editorRight.DebugFrameMarker is null,
                TimeSpan.FromSeconds(15));

            var combinedOutput = string.Concat(shell.DebugConsoleEntries.Select(static e => e.Text));
            Assert.Contains("结果=30", combinedOutput, StringComparison.Ordinal);
            Assert.Contains("完成=30", combinedOutput, StringComparison.Ordinal);
            Assert.Contains("DEBUGGEE_PID=", combinedOutput, StringComparison.Ordinal);

            int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
            Assert.NotNull(debuggeePid);

            await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
            await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
            Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter process {adapterPid} leaked!");
            Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee process {debuggeePid.Value} leaked!");

            Assert.Empty(host.Diagnostics);

            shell.DetachDebugServiceOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Untrusted Workspace & PreLaunchTask Failure Guardrails
    // -------------------------------------------------------------------------

    [Fact]
    public Task UntrustedWorkspace_RejectsDebugStart_WithoutRunningPreLaunchTaskOrAdapter() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-debug-untrusted-");
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "demo.py", "x = 1\n");

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: false);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            bool preLaunchInvoked = false;
            bool resolverInvoked = false;
            shell.DebugAdapterResolver = _ =>
            {
                resolverInvoked = true;
                return CreateMockAdapterSpec(null);
            };

            var config = new LaunchConfiguration(
                Name: "Untrusted",
                Type: "debugpy",
                Request: "launch",
                Program: scriptPath,
                PreLaunchTask: "build");

            var started = await ui.PumpWhileWaitingAsync(
                host,
                shell.StartDebuggingAsync(config, (_, _) =>
                {
                    preLaunchInvoked = true;
                    return Task.FromResult(true);
                }));

            Assert.False(started);
            Assert.False(preLaunchInvoked);
            Assert.False(resolverInvoked);
            Assert.False(shell.IsDebugSessionActive);
            Assert.Contains(shell.DebugConsoleEntries, static e =>
                e.Kind == DebugConsoleEntryKind.Error && e.Text.Contains("未受信任", StringComparison.Ordinal));
            Assert.Empty(host.Diagnostics);

            shell.DetachDebugServiceOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task PreLaunchTaskFailure_BlocksAdapterStartAndRecordsError() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-debug-prelaunch-");
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "demo.py", "x = 1\n");

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            int transportStartCount = 0;
            string? capturedTaskName = null;
            var countingTransport = new StreamDapTransport((_, _, _) =>
            {
                Interlocked.Increment(ref transportStartCount);
                throw new InvalidOperationException("Adapter must never start when preLaunchTask returns false.");
            });

            shell.DebugAdapterResolver = _ => CreateMockAdapterSpec(countingTransport);

            var config = new LaunchConfiguration(
                Name: "Build First",
                Type: "mock",
                Request: "launch",
                Program: scriptPath,
                PreLaunchTask: "build-app");

            var started = await ui.PumpWhileWaitingAsync(
                host,
                shell.StartDebuggingAsync(config, (taskName, _) =>
                {
                    capturedTaskName = taskName;
                    return Task.FromResult(false);
                }));

            Assert.False(started);
            Assert.Equal("build-app", capturedTaskName);
            Assert.Equal(0, transportStartCount);
            Assert.Equal(DebugSessionState.Failed, shell.DebugState);
            Assert.False(shell.IsDebugSessionActive);
            Assert.Contains(shell.DebugConsoleEntries, static e => e.Kind == DebugConsoleEntryKind.Error);
            Assert.Empty(host.Diagnostics);

            shell.DetachDebugServiceOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. UI Component Rendering & Interaction Verification in ArcTestHost (Zero Diagnostics)
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugSidebarConsoleAndStatusBar_RenderWithZeroDiagnostics_AndSupportInteractiveClicks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-debug-panel-ui-");
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "sample.py", "a = 1\nb = {'k': 42}\nprint(b)\n");

            await using var mockServer = new MockUiDapServer(scriptPath);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.OpenBottomPanelTab(Workbench.DebugConsoleBottomPanelTabId);
            await ui.DrainUiAsync(host, shell);

            shell.DebugAdapterResolver = _ => CreateMockAdapterSpec(mockServer.CreateTransport());

            // Toggle breakpoint on line 2 -> sidebar breakpoint list & status indicator update reactively.
            var bpRec = shell.ToggleBreakpoint(scriptPath, 2);
            Assert.True(bpRec.IsActive);
            host.Frame();

            var bpRow = Assert.Single(host.FindAllBySlot("debug-breakpoint-row"));
            Assert.Equal("2", bpRow.GetAttribute("data-line"));
            Assert.Equal("true", bpRow.GetAttribute("data-enabled"));

            var idleIndicator = Assert.Single(host.FindAllBySlot("status-debug-indicator"));
            Assert.Contains("断点 1", CollectText(idleIndicator));

            // Click breakpoint enable/disable toggle button inside DebugPanel!
            var bpToggleBtn = Assert.Single(host.FindAllBySlot("debug-breakpoint-toggle"));
            host.Click(bpToggleBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.False(Assert.Single(shell.BreakpointStore.GetBreakpointsForFile(scriptPath)).Enabled);
            Assert.Equal(CodeEditorBreakpointVisualState.Disabled, Assert.Single(shell.ActiveEditor!.BreakpointMarkers).State);

            // Re-enable breakpoint before launch.
            bpToggleBtn = Assert.Single(host.FindAllBySlot("debug-breakpoint-toggle"));
            host.Click(bpToggleBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.True(Assert.Single(shell.BreakpointStore.GetBreakpointsForFile(scriptPath)).Enabled);

            // Launch mock DAP session and pause on line 2 with nested expandable variable `data`.
            var launchConfig = new LaunchConfiguration("Mock Launch", "mock", "launch", Program: scriptPath);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig)));

            await mockServer.SendStoppedAsync(threadId: 1, reason: "breakpoint");
            await ui.WaitUntilAsync(
                host,
                () => shell.DebugState == DebugSessionState.Stopped &&
                      shell.ActiveDebugCallStack.Count == 2 &&
                      shell.ActiveDebugScopes.Count == 1 &&
                      host.FindAllBySlot("debug-toolbar").Count == 1 &&
                      host.FindAllBySlot("debug-variable-row").Count >= 1,
                TimeSpan.FromSeconds(8));

            // Active status bar indicator reflects paused state and line 2.
            var activeIndicator = Assert.Single(host.FindAllBySlot("status-debug-indicator"));
            Assert.Equal("stopped", activeIndicator.GetAttribute("data-debug-state"));
            Assert.Contains("已暂停", CollectText(activeIndicator));

            // Toolbar button gating: Continue / StepOver / Stop enabled when Stopped; Pause disabled!
            var continueBtn = Assert.Single(host.FindAllBySlot("debug-btn-continue"));
            var pauseBtn = Assert.Single(host.FindAllBySlot("debug-btn-pause"));
            var stepOverBtn = Assert.Single(host.FindAllBySlot("debug-btn-step-over"));
            var stopBtn = Assert.Single(host.FindAllBySlot("debug-btn-stop"));
            Assert.Null(continueBtn.GetAttribute("aria-disabled"));
            Assert.Equal("true", pauseBtn.GetAttribute("aria-disabled"));
            Assert.Null(stepOverBtn.GetAttribute("aria-disabled"));
            Assert.Null(stopBtn.GetAttribute("aria-disabled"));

            // Click expand chevron on nested variable `data` (variablesReference = 200) -> child variable `k: 42` appears!
            var expandBtn = Assert.Single(host.FindAllBySlot("debug-var-expand"));
            host.Click(expandBtn);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("debug-variable-row").Any(static e => e.GetAttribute("data-var-name") == "k"),
                TimeSpan.FromSeconds(5));

            // Watch expression added & evaluated in Watch section.
            shell.AddDebugWatchExpression("len(data)");
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("debug-watch-row").Any(static r => CollectText(r).Contains("1", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(5));

            // Click second stack frame in Call Stack -> active frame switches to frame 2!
            var frameRows = host.FindAllBySlot("debug-frame-row");
            Assert.Equal(2, frameRows.Count);
            host.Click(frameRows[1]);
            await ui.WaitUntilAsync(
                host,
                () => shell.SelectedFrameId.Peek() == 2 &&
                      shell.ActiveEditor!.DebugFrameMarker == new CodeEditorDebugFrameMarker(3, IsTopFrame: false),
                TimeSpan.FromSeconds(5));

            // Debug Console REPL evaluation + Clear button interaction.
            var evalRes = await ui.PumpWhileWaitingAsync(host, shell.EvaluateDebugExpressionAsync("1 + 2"));
            Assert.NotNull(evalRes);
            Assert.Equal("3", evalRes!.Result);
            host.Frame();

            Assert.NotEmpty(host.FindAllBySlot("debug-console-entry"));
            var clearConsoleBtn = Assert.Single(host.FindAllBySlot("debug-console-action-clear"));
            host.Click(clearConsoleBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(shell.DebugConsoleEntries);
            Assert.Single(host.FindAllBySlot("debug-console-empty"));

            // Click Stop button on debug toolbar -> session stops cleanly.
            stopBtn = Assert.Single(host.FindAllBySlot("debug-btn-stop"));
            host.Click(stopBtn);
            await ui.WaitUntilAsync(
                host,
                () => !shell.IsDebugSessionActive && host.FindAllBySlot("debug-toolbar").Count == 0,
                TimeSpan.FromSeconds(5));

            Assert.Empty(host.Diagnostics);

            shell.DetachDebugServiceOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Teardown Cleanup (No Dangling Subscriptions, Zero Process Leaks)
    // -------------------------------------------------------------------------

    [Fact]
    public Task Teardown_WhilePausedInRealDebugpy_CleansSubscriptionsAndReapsAdapterAndDebuggeeProcesses() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TryVerifyRealDebugpyAvailable(out _, out _))
                return;

            var wsDir = CreateTempDirectory("awacode-debugpy-teardown-");
            var scriptPath = WriteWorkspaceFile(wsDir.FullName, "stay_paused.py", string.Join('\n',
            [
                "import os",
                "print(f'PID={os.getpid()}', flush=True)",
                "x = 123",
                "y = x + 1",
                "",
            ]));

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(scriptPath, isWorkspaceTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            shell.ToggleBreakpoint(scriptPath, 3);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(), TimeSpan.FromSeconds(25)));
            int adapterPid = shell.LastDebugAdapterProcessId!.Value;

            await ui.WaitUntilAsync(
                host,
                () => shell.DebugState == DebugSessionState.Stopped &&
                      shell.DebugConsoleEntries.Any(static e => e.Text.Contains("PID=", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20));

            var combinedOutput = string.Concat(shell.DebugConsoleEntries.Select(static e => e.Text));
            int? debuggeePid = TryExtractPid(combinedOutput, "PID=");
            Assert.NotNull(debuggeePid);

            // Tear down the window while paused (without calling StopDebugAsync explicitly!).
            shell.DetachDebugServiceOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(8));

            // Both adapter & paused child Python process MUST be cleanly reaped!
            await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
            await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
            Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter PID {adapterPid} leaked after teardown!");
            Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee PID {debuggeePid.Value} leaked after teardown!");

            // Mutating BreakpointStore after teardown must NOT throw or touch disposed UI state.
            shell.BreakpointStore.ToggleBreakpoint(scriptPath, 4);
        });

    // -------------------------------------------------------------------------
    // Helpers & Harness
    // -------------------------------------------------------------------------

    private static DebugAdapterLaunchSpec CreateMockAdapterSpec(IDapTransport? transport) =>
        new(
            AdapterType: "mock",
            Command: OperatingSystem.IsWindows() ? @"C:\Program Files\MockDap\adapter.exe" : "/opt/awacode-mock/dap-adapter",
            Args: ["--stdio"],
            CustomTransport: transport);

    private static bool TryVerifyRealDebugpyAvailable(out string pythonExe, out string debugpyLibs)
    {
        pythonExe = Workbench.DiscoverLocalPythonExecutable() ?? string.Empty;
        debugpyLibs = Workbench.DiscoverLocalDebugpyLibsDirectory() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(pythonExe) && !string.IsNullOrWhiteSpace(debugpyLibs))
            return true;

        if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
        {
            Assert.Fail("Expected real local python3 and Microsoft debugpy extension on this machine.");
        }
        return false;
    }

    private static int? TryExtractPid(string output, string prefix)
    {
        int idx = output.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0)
            return null;
        idx += prefix.Length;
        int end = idx;
        while (end < output.Length && char.IsAsciiDigit(output[end]))
            end++;
        return int.TryParse(output.AsSpan(idx, end - idx), out var pid) ? pid : null;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task WaitUntilProcessExitedAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && IsProcessAlive(pid))
            await Task.Delay(50);
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder target)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                target.Append(te.Content);
            foreach (var child in el.Children)
                Walk(child, target);
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < tempDirectories.Count; i++)
        {
            try
            {
                if (tempDirectories[i].Exists)
                    tempDirectories[i].Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class MockUiDapServer : IAsyncDisposable
    {
        private readonly string scriptPath;
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream serverReadStream;
        private readonly Stream serverWriteStream;
        private readonly Stream clientReadStream;
        private readonly Stream clientWriteStream;
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly CancellationTokenSource cts = new();
        private readonly Task loopTask;

        private int serverSeq;
        private int? deferredStartSeq;
        private string? deferredStartCmd;
        private int nextBpId = 1;

        public MockUiDapServer(string scriptPath)
        {
            this.scriptPath = scriptPath;
            serverReadStream = clientToServer.Reader.AsStream();
            serverWriteStream = serverToClient.Writer.AsStream();
            clientReadStream = serverToClient.Reader.AsStream();
            clientWriteStream = clientToServer.Writer.AsStream();
            loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }

        public IDapTransport CreateTransport() => new StreamDapTransport(
            input: clientReadStream,
            output: clientWriteStream,
            disposeAsync: () =>
            {
                try { clientToServer.Writer.Complete(); } catch { }
                try { serverToClient.Reader.Complete(); } catch { }
                return ValueTask.CompletedTask;
            });

        public Task SendStoppedAsync(int threadId, string reason) => SendEventAsync("stopped", new JsonObject
        {
            ["reason"] = reason,
            ["threadId"] = threadId,
            ["allThreadsStopped"] = true,
        });

        private Task SendEventAsync(string eventName, JsonObject? body = null)
        {
            var ev = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "event",
                ["event"] = eventName,
            };
            if (body is not null)
                ev["body"] = body;
            return WriteAsync(ev);
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            var reader = new DapFrameReader(serverReadStream);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var payload = await reader.ReadMessageAsync(ct).ConfigureAwait(false);
                    if (payload is null)
                        break;

                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement.Clone();
                    if (root.GetProperty("type").GetString() != "request")
                        continue;

                    int reqSeq = root.GetProperty("seq").GetInt32();
                    string command = root.GetProperty("command").GetString() ?? string.Empty;
                    JsonElement? args = root.TryGetProperty("arguments", out var ap) ? ap : null;
                    await HandleRequestAsync(reqSeq, command, args).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private async Task HandleRequestAsync(int reqSeq, string command, JsonElement? args)
        {
            switch (command)
            {
                case "initialize":
                    await RespondAsync(reqSeq, command, new JsonObject
                    {
                        ["supportsConfigurationDoneRequest"] = true,
                        ["supportsConditionalBreakpoints"] = true,
                        ["supportsTerminateRequest"] = true,
                        ["supportTerminateDebuggee"] = true,
                    }).ConfigureAwait(false);
                    break;

                case "launch":
                case "attach":
                    deferredStartSeq = reqSeq;
                    deferredStartCmd = command;
                    await SendEventAsync("initialized").ConfigureAwait(false);
                    break;

                case "setBreakpoints":
                {
                    var verified = new JsonArray();
                    if (args is { ValueKind: JsonValueKind.Object } ao &&
                        ao.TryGetProperty("breakpoints", out var bps) &&
                        bps.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bp in bps.EnumerateArray())
                        {
                            verified.Add(new JsonObject
                            {
                                ["id"] = Interlocked.Increment(ref nextBpId),
                                ["verified"] = true,
                                ["line"] = bp.GetProperty("line").GetInt32(),
                                ["source"] = new JsonObject { ["path"] = scriptPath },
                            });
                        }
                    }
                    await RespondAsync(reqSeq, command, new JsonObject { ["breakpoints"] = verified }).ConfigureAwait(false);
                    break;
                }

                case "configurationDone":
                    await RespondAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                    if (deferredStartSeq is { } sSeq && deferredStartCmd is { } sCmd)
                    {
                        deferredStartSeq = null;
                        deferredStartCmd = null;
                        await RespondAsync(sSeq, sCmd, new JsonObject()).ConfigureAwait(false);
                    }
                    break;

                case "threads":
                    await RespondAsync(reqSeq, command, new JsonObject
                    {
                        ["threads"] = new JsonArray { new JsonObject { ["id"] = 1, ["name"] = "MainThread" } },
                    }).ConfigureAwait(false);
                    break;

                case "stackTrace":
                    await RespondAsync(reqSeq, command, new JsonObject
                    {
                        ["stackFrames"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = 1,
                                ["name"] = "inner",
                                ["line"] = 2,
                                ["column"] = 1,
                                ["source"] = new JsonObject { ["name"] = "sample.py", ["path"] = scriptPath },
                            },
                            new JsonObject
                            {
                                ["id"] = 2,
                                ["name"] = "<module>",
                                ["line"] = 3,
                                ["column"] = 1,
                                ["source"] = new JsonObject { ["name"] = "sample.py", ["path"] = scriptPath },
                            },
                        },
                        ["totalFrames"] = 2,
                    }).ConfigureAwait(false);
                    break;

                case "scopes":
                {
                    int frameId = args is { ValueKind: JsonValueKind.Object } ao && ao.TryGetProperty("frameId", out var fp)
                        ? fp.GetInt32()
                        : 1;
                    await RespondAsync(reqSeq, command, new JsonObject
                    {
                        ["scopes"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "Locals",
                                ["variablesReference"] = frameId == 1 ? 100 : 101,
                                ["expensive"] = false,
                            },
                        },
                    }).ConfigureAwait(false);
                    break;
                }

                case "variables":
                {
                    int vref = args is { ValueKind: JsonValueKind.Object } ao && ao.TryGetProperty("variablesReference", out var vp)
                        ? vp.GetInt32()
                        : 0;
                    JsonArray vars = vref switch
                    {
                        100 => new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "data",
                                ["value"] = "{'k': 42}",
                                ["type"] = "dict",
                                ["variablesReference"] = 200,
                            },
                        },
                        200 => new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "k",
                                ["value"] = "42",
                                ["type"] = "int",
                                ["variablesReference"] = 0,
                            },
                        },
                        _ => new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "a",
                                ["value"] = "1",
                                ["type"] = "int",
                                ["variablesReference"] = 0,
                            },
                        },
                    };
                    await RespondAsync(reqSeq, command, new JsonObject { ["variables"] = vars }).ConfigureAwait(false);
                    break;
                }

                case "evaluate":
                {
                    var expr = args is { ValueKind: JsonValueKind.Object } ao && ao.TryGetProperty("expression", out var ep)
                        ? ep.GetString() ?? string.Empty
                        : string.Empty;
                    var resultStr = expr switch
                    {
                        "1 + 2" => "3",
                        "len(data)" => "1",
                        _ => $"eval({expr})",
                    };
                    await RespondAsync(reqSeq, command, new JsonObject
                    {
                        ["result"] = resultStr,
                        ["type"] = "int",
                        ["variablesReference"] = 0,
                    }).ConfigureAwait(false);
                    break;
                }

                case "disconnect":
                    await RespondAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                    serverToClient.Writer.Complete();
                    break;

                default:
                    await RespondAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                    break;
            }
        }

        private Task RespondAsync(int requestSeq, string command, JsonObject body) => WriteAsync(new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref serverSeq),
            ["type"] = "response",
            ["request_seq"] = requestSeq,
            ["success"] = true,
            ["command"] = command,
            ["body"] = body,
        });

        private async Task WriteAsync(JsonObject obj)
        {
            var payload = DapProtocolFramer.SerializeJsonObject(obj);
            await writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await DapProtocolFramer.WriteFrameAsync(serverWriteStream, payload).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            try { clientToServer.Writer.Complete(); } catch { }
            try { serverToClient.Reader.Complete(); } catch { }
            try { clientToServer.Reader.Complete(); } catch { }
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            cts.Dispose();
            writeLock.Dispose();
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
            Name = "AwA.Code.DebugUiTest",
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
