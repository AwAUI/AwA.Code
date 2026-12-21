using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchTerminalTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-terminal-ui-");

    private (string WorkspaceDir, string SampleFilePath) CreateWorkspaceFixture(string name)
    {
        var wsDir = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(wsDir);
        var filePath = Path.Combine(wsDir, "Program.cs");
        File.WriteAllText(filePath, "Console.WriteLine(\"Hello AwA\");\n");
        return (wsDir, filePath);
    }

    [Fact]
    public Task Startup_LaunchesZeroShellProcesses_AndEmptyPanelShowsOnboardingUntilExplicitCreate() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, filePath) = CreateWorkspaceFixture("startup");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Startup invariant: zero terminals spawned silently, bottom panel collapsed.
            Assert.Empty(shell.TerminalSessions);
            Assert.Null(shell.ActiveTerminalId);
            Assert.False(shell.IsBottomPanelOpen);

            // Opening the Terminal tab directly shows the compact onboarding strip + "新建终端" button, still 0 shells.
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            Assert.Empty(shell.TerminalSessions);
            Assert.Single(host.FindAllBySlot("terminal-empty"));
            Assert.Single(host.FindAllBySlot("terminal-header-actions"));
            Assert.Single(host.FindAllBySlot("terminal-action-new"));
            Assert.Single(host.FindAllBySlot("terminal-action-clear"));
            Assert.Single(host.FindAllBySlot("terminal-action-kill"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task TerminalPanel_UsesEnglishChromeInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (wsDir, filePath) = CreateWorkspaceFixture("terminal-english");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                DisplayLocaleOverride = "en",
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            var emptyText = CollectText(Assert.Single(host.FindAllBySlot("terminal-empty")));
            Assert.Contains("New Terminal", emptyText, StringComparison.Ordinal);
            Assert.Contains("No terminal sessions have been created.", emptyText, StringComparison.Ordinal);
            Assert.DoesNotContain("新建终端", emptyText, StringComparison.Ordinal);
            Assert.DoesNotContain("尚未创建终端会话", emptyText, StringComparison.Ordinal);
            Assert.Equal("New Terminal", Assert.Single(host.FindAllBySlot("terminal-action-new")).GetAttribute("aria-label"));
            Assert.Empty(shell.TerminalSessions);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RealKernelPty_EchoUtf8Chinese_CapturedFromManagedVtBackend_AndClearActiveTerminalWorks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (wsDir, filePath) = CreateWorkspaceFixture("pty-echo");
            var cleanZdotDir = Path.Combine(tempRoot.FullName, "zdot-empty");
            Directory.CreateDirectory(cleanZdotDir);

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            // Create a real OS kernel PTY session using an explicit interactive shell.
            var terminalId = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
                Environment = new Dictionary<string, string>
                {
                    ["ZDOTDIR"] = cleanZdotDir,
                    ["AWA_TEST_MESSAGE"] = "HELLO_AWA_中文_123",
                },
            });
            await ui.DrainUiAsync(host, shell);

            var summary = Assert.Single(shell.TerminalSessions);
            Assert.Equal(terminalId, summary.TerminalId);
            Assert.Equal(terminalId, shell.ActiveTerminalId);
            Assert.True(summary.IsActive);
            Assert.True(summary.IsPty);
            Assert.Equal(TerminalSessionState.Running, summary.State);
            Assert.NotNull(summary.ProcessId);
            Assert.True(summary.ProcessId!.Value > 0);
            Assert.Equal(Path.GetFullPath(wsDir), Path.GetFullPath(summary.WorkingDirectory));

            // TerminalView mounts inside the bottom panel with zero diagnostics and renders cleanly.
            Assert.Single(host.FindAllBySlot("terminal-panel"));
            Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
            Assert.Empty(host.FindAllBySlot("terminal-session-list")); // Single terminal does not show right-hand list.

            using (var bmp = host.RenderBitmap())
            {
                Assert.True(bmp.Width > 0 && bmp.Height > 0);
            }

            // Write UTF-8 Chinese echo command and verify ManagedVtBackend renders it into CaptureTerminalText.
            await PrepareViewportAsync(shell, terminalId);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(await shell.WriteToTerminalAsync(terminalId, "chcp 65001 && echo UTF8_^READY\r"));
                await ui.WaitForOutputAsync(host, shell, terminalId, "UTF8_READY", 8);
            }
            var echo = OperatingSystem.IsWindows() ? "powershell.exe -NoProfile -NonInteractive -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::WriteLine($env:AWA_TEST_MESSAGE)\"\r" : "echo \"HELLO_AWA_中文_123\"\n";
            Assert.True(await shell.WriteToTerminalAsync(terminalId, echo));
            await ui.WaitForOutputAsync(host, shell, terminalId, "HELLO_AWA_中文_123", 8);

            var captured = shell.CaptureTerminalText(terminalId);
            Assert.Contains("HELLO_AWA_中文_123", captured, StringComparison.Ordinal);

            // The console may reflow long paths during layout. Read cmd's actual
            // working directory from a relative file in the fixture instead.
            if (OperatingSystem.IsWindows())
            {
                var cwdFile = Path.Combine(wsDir, "terminal-cwd.txt");
                Assert.True(await shell.WriteToTerminalAsync(terminalId, "cd >terminal-cwd.tmp && move /y terminal-cwd.tmp terminal-cwd.txt >nul\r"));
                await ui.WaitUntilAsync(host, () => File.Exists(cwdFile));
                Assert.Equal(Path.GetFullPath(wsDir), File.ReadAllText(cwdFile).Trim(), ignoreCase: true);
            }
            else
            {
                Assert.True(await shell.WriteToTerminalAsync(terminalId, "pwd -P\n"));
                await ui.WaitForOutputAsync(host, shell, terminalId, ResolvePhysicalDirectoryPath(wsDir), 8);
            }

            // Verify ClearActiveTerminal wipes the VT screen buffer while keeping the shell alive.
            shell.ClearActiveTerminal();
            await ui.DrainUiAsync(host, shell);
            Assert.DoesNotContain("HELLO_AWA_中文_123", shell.CaptureTerminalText(terminalId), StringComparison.Ordinal);

            Assert.True(await shell.WriteToTerminalAsync(terminalId, TestShell.Print("AFTER_CLEAR_", "ALIVE")));
            await ui.WaitForOutputAsync(host, shell, terminalId, "AFTER_CLEAR_ALIVE", 8);

            var pid = summary.ProcessId!.Value;
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(await WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(5)), $"Shell PID {pid} leaked after close.");
            host.Dispose();
        });

    [Fact]
    public Task HidingOrSwitchingBottomPanel_PreservesLivePtySessionSamePidAndAccumulatedOutput() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (_, filePath) = CreateWorkspaceFixture("hide-preserve");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            shell.ToggleBottomPanelMaximized();
            await ui.DrainUiAsync(host, shell);

            var terminalId = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
            });
            await ui.DrainUiAsync(host, shell);

            var initialSummary = Assert.Single(shell.TerminalSessions);
            var originalPid = initialSummary.ProcessId!.Value;
            Assert.True(IsOsProcessPresent(originalPid));

            Assert.True(await shell.WriteToTerminalAsync(terminalId, TestShell.Print("BEFORE_HIDE_", "OK")));
            await ui.WaitForOutputAsync(host, shell, terminalId, "BEFORE_HIDE_OK", 6);

            // 1. Switch bottom panel tab from "terminal" to "problems" -> TerminalPanel unmounts, PTY MUST stay alive.
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("problems", shell.ActiveBottomPanelTab);
            Assert.Empty(host.FindAllBySlot("terminal-panel"));
            Assert.True(IsOsProcessPresent(originalPid));

            // Write while on Problems tab.
            Assert.True(await shell.WriteToTerminalAsync(terminalId, TestShell.Print("WHILE_PROBLEMS_", "KEPT")));
            await ui.WaitForOutputAsync(host, shell, terminalId, "WHILE_PROBLEMS_KEPT", 6);

            // 2. Collapse/close bottom panel completely -> PTY MUST stay alive and never receive 0x0 resize.
            shell.CloseBottomPanel();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsBottomPanelOpen);
            Assert.Empty(host.FindAllBySlot("bottom-panel"));
            Assert.True(IsOsProcessPresent(originalPid));

            // Write while completely hidden.
            Assert.True(await shell.WriteToTerminalAsync(terminalId, TestShell.Print("WHILE_HIDDEN_", "SURVIVED")));
            await ui.WaitForOutputAsync(host, shell, terminalId, "WHILE_HIDDEN_SURVIVED", 6);

            // 3. Re-open terminal panel -> same PID still running and all outputs preserved intact on the same ManagedVtBackend.
            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("terminal-panel"));

            var reopened = Assert.Single(shell.TerminalSessions);
            Assert.Equal(terminalId, reopened.TerminalId);
            Assert.Equal(originalPid, reopened.ProcessId);
            Assert.Equal(TerminalSessionState.Running, reopened.State);
            Assert.True(IsOsProcessPresent(originalPid));

            // A resize can move output into scrollback. Search the re-opened backend,
            // not just the rows that happen to be visible in the new viewport.
            var active = shell.GetActiveTerminalInstance()!;
            foreach (var marker in new[] { "BEFORE_HIDE_OK", "WHILE_PROBLEMS_KEPT", "WHILE_HIDDEN_SURVIVED" })
            {
                Assert.True(active.ApplySearchOnUi(marker).TotalMatches > 0,
                    $"Missing {marker} after reopening: {shell.CaptureTerminalText(terminalId)}");
            }
            active.ClearSearchOnUi();

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(await WaitUntilProcessGoneAsync(originalPid, TimeSpan.FromSeconds(5)));
            host.Dispose();
        });

    [Fact]
    public Task MultiSessionSwitchingAndClosingOne_KeepsOtherTerminalAliveAndInteractive() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (_, filePath) = CreateWorkspaceFixture("multi-session");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var term1 = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
            });
            var term2 = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
            });
            await ui.DrainUiAsync(host, shell);

            Assert.NotEqual(term1, term2);
            Assert.Equal(2, shell.TerminalSessions.Count);
            Assert.Equal(term2, shell.ActiveTerminalId);

            // Right-hand VS Code-style session list (140px) renders when >1 terminal exists.
            var listEl = host.FindAllBySlot("terminal-session-list").Single();
            Assert.InRange(listEl.GetBoundingClientRect().Width, 136f, 144f);
            Assert.Equal(2, host.FindAllBySlot("terminal-session-row").Count);

            var pid1 = shell.TerminalSessions.Single(s => s.TerminalId == term1).ProcessId!.Value;
            var pid2 = shell.TerminalSessions.Single(s => s.TerminalId == term2).ProcessId!.Value;
            Assert.NotEqual(pid1, pid2);
            Assert.True(IsOsProcessPresent(pid1));
            Assert.True(IsOsProcessPresent(pid2));

            // Write distinct markers into each terminal.
            Assert.True(await shell.WriteToTerminalAsync(term1, TestShell.Print("TERM_ONE_", "ALPHA")));
            Assert.True(await shell.WriteToTerminalAsync(term2, TestShell.Print("TERM_TWO_", "BETA")));

            await ui.WaitUntilAsync(
                host,
                () => shell.CaptureTerminalText(term1).Contains("TERM_ONE_ALPHA", StringComparison.Ordinal)
                   && shell.CaptureTerminalText(term2).Contains("TERM_TWO_BETA", StringComparison.Ordinal),
                TimeSpan.FromSeconds(6));

            // Switch active terminal back to term1 via UI click on sidebar list row.
            var selectTerm1Btn = host.FindAllBySlot("terminal-session-select")
                .Single(el => el.GetAttribute("data-terminal-id") == term1);
            host.Click(selectTerm1Btn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(term1, shell.ActiveTerminalId);
            Assert.Equal(term1, host.FindAllBySlot("terminal-panel").Single().GetAttribute("data-active-terminal-id"));

            // Switch back to term2 via API.
            shell.SelectTerminalSession(term2);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(term2, shell.ActiveTerminalId);

            // Kill term1 -> pid1 exits cleanly, term2 remains alive and responsive, sidebar collapses back to hidden.
            Assert.True(await shell.KillTerminalSessionAsync(term1));
            await ui.DrainUiAsync(host, shell);

            Assert.True(await WaitUntilProcessGoneAsync(pid1, TimeSpan.FromSeconds(5)), $"Killed terminal PID {pid1} still present.");
            var remaining = Assert.Single(shell.TerminalSessions);
            Assert.Equal(term2, remaining.TerminalId);
            Assert.Equal(term2, shell.ActiveTerminalId);
            Assert.Equal(TerminalSessionState.Running, remaining.State);
            Assert.True(IsOsProcessPresent(pid2));
            Assert.Empty(host.FindAllBySlot("terminal-session-list"));

            Assert.True(await shell.WriteToTerminalAsync(term2, TestShell.Print("STILL_ALIVE_", "TWO")));
            await ui.WaitUntilAsync(host, () =>
                shell.GetActiveTerminalInstance()?.ApplySearchOnUi("STILL_ALIVE_TWO").TotalMatches > 0,
                failure: () => shell.CaptureTerminalText(term2));
            shell.GetActiveTerminalInstance()!.ClearSearchOnUi();

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(await WaitUntilProcessGoneAsync(pid2, TimeSpan.FromSeconds(5)));
            host.Dispose();
        });

    [Fact]
    public Task ProcessExit7_PreservesOutputAndRealExitCode_AndRestartCreatesNewTerminalGeneration() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (_, filePath) = CreateWorkspaceFixture("exit-code-7");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions { InitialPath = filePath, DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var termId = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
            });
            await ui.DrainUiAsync(host, shell);

            Assert.True(await shell.WriteToTerminalAsync(termId, TestShell.Print("EXIT_MARKER_", "SAVED", exit: true)));

            await ui.WaitUntilAsync(
                host,
                () =>
                {
                    var s = shell.TerminalSessions.FirstOrDefault(t => t.TerminalId == termId);
                    return s is not null && s.State == TerminalSessionState.Exited && s.ExitCode == 7;
                },
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            var exited = Assert.Single(shell.TerminalSessions);
            Assert.Equal(TerminalSessionState.Exited, exited.State);
            Assert.Equal(7, exited.ExitCode);
            Assert.Contains("EXIT_MARKER_SAVED", shell.CaptureTerminalText(termId), StringComparison.Ordinal);

            // Exited banner displays real exit code badge "已退出 (7)" and a clickable Restart button.
            var badge = host.FindAllBySlot("terminal-exit-badge").Single();
            Assert.Equal("7", badge.GetAttribute("data-exit-code"));
            Assert.Contains("已退出 (7)", CollectText(badge), StringComparison.Ordinal);

            var restartBtn = host.FindAllBySlot("terminal-action-restart").Single();
            host.Click(restartBtn);

            await ui.WaitUntilAsync(
                host,
                () => shell.TerminalSessions.Count == 1
                   && !string.Equals(shell.ActiveTerminalId, termId, StringComparison.Ordinal)
                   && shell.TerminalSessions[0].State == TerminalSessionState.Running,
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            var restarted = Assert.Single(shell.TerminalSessions);
            Assert.NotEqual(termId, restarted.TerminalId);
            Assert.Equal(TerminalSessionState.Running, restarted.State);
            Assert.Null(restarted.ExitCode);
            Assert.Empty(host.FindAllBySlot("terminal-exited-banner"));

            var restartedPid = restarted.ProcessId!.Value;
            Assert.True(await shell.WriteToTerminalAsync(restarted.TerminalId, TestShell.Print("RESTARTED_", "OK")));
            await ui.WaitUntilAsync(
                host,
                () => shell.CaptureTerminalText(restarted.TerminalId).Contains("RESTARTED_OK", StringComparison.Ordinal),
                TimeSpan.FromSeconds(6));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(await WaitUntilProcessGoneAsync(restartedPid, TimeSpan.FromSeconds(5)));
            host.Dispose();
        });

    [Fact]
    public Task RequestCloseForce_ReapsAllShellProcessGroupsWithZeroResidualProcesses() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (_, filePath) = CreateWorkspaceFixture("teardown-reap");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var term1 = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
                GracefulShutdownTimeout = TimeSpan.FromMilliseconds(400),
            });
            var term2 = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
                GracefulShutdownTimeout = TimeSpan.FromMilliseconds(400),
            });
            await ui.DrainUiAsync(host, shell);

            var pid1 = shell.TerminalSessions.Single(s => s.TerminalId == term1).ProcessId!.Value;
            var pid2 = shell.TerminalSessions.Single(s => s.TerminalId == term2).ProcessId!.Value;
            Assert.True(IsOsProcessPresent(pid1));
            Assert.True(IsOsProcessPresent(pid2));

            // Verify the foreground child independently of screen redraws.
            int childPid;
            if (OperatingSystem.IsWindows())
            {
                var cwd = shell.TerminalSessions.Single(s => s.TerminalId == term1).WorkingDirectory;
                var pidFile = Path.Combine(cwd, "child.pid");
                Assert.True(await shell.WriteToTerminalAsync(term1,
                    "node -e \"require('fs').writeFileSync('child.pid',String(process.pid));setTimeout(()=>{},60000)\"\r"));
                await ui.WaitUntilAsync(host, () => File.Exists(pidFile) && new FileInfo(pidFile).Length > 0);
                childPid = int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                Assert.True(await shell.WriteToTerminalAsync(term1,
                    "/bin/sh -c 'printf \"CHILD_FG_%s=%d\\n\" \"PID\" \"$$\"; exec sleep 60'\n"));
                await ui.WaitForOutputAsync(host, shell, term1, "CHILD_FG_PID=", 6);
                childPid = ParseIntMarker(shell.CaptureTerminalText(term1), "CHILD_FG_PID=");
            }
            Assert.True(childPid > 0 && childPid != pid1, $"Unexpected child PID {childPid}.\n{shell.CaptureTerminalText(term1)}");
            await Task.Delay(150);
            Assert.True(IsOsProcessPresent(childPid));

            // Force-close the workbench -> WindowScope async teardown must terminate and reap EVERY shell & child PID.
            Assert.True(await shell.RequestCloseAsync(force: true));

            Assert.Empty(shell.TerminalSessions);
            Assert.Null(shell.ActiveTerminalId);
            Assert.True(await WaitUntilProcessGoneAsync(pid1, TimeSpan.FromSeconds(5)), $"Shell PID {pid1} leaked.");
            Assert.True(await WaitUntilProcessGoneAsync(pid2, TimeSpan.FromSeconds(5)), $"Shell PID {pid2} leaked.");
            Assert.True(await WaitUntilProcessGoneAsync(childPid, TimeSpan.FromSeconds(5)), $"Child PID {childPid} leaked.");

            Assert.Empty(host.Diagnostics);
            host.Dispose();
        });

    [Fact]
    public Task SingleWriteChannel_ZeroDoubleWrite_OutputReadyAndZeroResizeGuard_WithFakeFactory() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, filePath) = CreateWorkspaceFixture("single-write");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);

            FakeTerminalSession? createdFake = null;
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                createdFake = new FakeTerminalSession(opts);
                return createdFake;
            });

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var termId = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(createdFake);

            // 1. Keyboard input sent to viewport must be written ONCE (zero double-write).
            var viewport = host.FindAllBySlot("terminal-viewport").Single();
            host.KeyDown(viewport, PhysicalKey.KeyX, "x");
            await ui.WaitUntilAsync(host, () => createdFake!.Writes.Count >= 1);
            await Task.Delay(50);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(createdFake!.Writes);
            Assert.Equal("x", Encoding.UTF8.GetString(createdFake.Writes[0]));

            // 2. Keyboard input sent directly to TerminalView surface must also be written ONCE via OnData (no bubble double-write).
            var surface = host.FindAllBySlot("arc-terminal-surface").Single();
            host.KeyDown(surface, PhysicalKey.KeyY, "y");
            await ui.WaitUntilAsync(host, () => createdFake.Writes.Count >= 2);
            await Task.Delay(50);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, createdFake.Writes.Count);
            Assert.Equal("y", Encoding.UTF8.GetString(createdFake.Writes[1]));

            // 3. VT protocol query (CSI 6 n -> DSR/CPR) triggers backend.OutputReady -> written ONCE to the same write pipeline.
            createdFake.EmitOutput("\x1b[6n");
            await ui.WaitUntilAsync(host, () => createdFake.Writes.Count >= 3);
            await Task.Delay(50);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, createdFake.Writes.Count);
            Assert.Equal("\x1b[1;1R", Encoding.ASCII.GetString(createdFake.Writes[2]));

            // 4. OSC title update sanitizes control characters and updates summary title.
            createdFake.EmitOutput("\x1b]2;构建终端\r\n\x07");
            await ui.WaitUntilAsync(
                host,
                () => shell.TerminalSessions.Single().Title == "构建终端");

            // 5. Zero and negative resize dimensions are rejected and NEVER sent to ITerminalSession.Resize.
            int resizeCountBefore = createdFake.ResizeCalls.Count;
            Assert.False(await shell.ResizeTerminalAsync(termId, 0, 0));
            Assert.False(await shell.ResizeTerminalAsync(termId, -5, 24));
            Assert.False(await shell.ResizeTerminalAsync(termId, 80, 0));
            Assert.Equal(resizeCountBefore, createdFake.ResizeCalls.Count);
            Assert.DoesNotContain(createdFake.ResizeCalls, r => r.Cols <= 0 || r.Rows <= 0);

            Assert.True(await shell.ResizeTerminalAsync(termId, 110, 32));
            Assert.Contains((110, 32), createdFake.ResizeCalls);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(createdFake.Disposed);
            host.Dispose();
        });

    [Fact]
    public Task CommandsAndHeaderButtons_ToggleAutoCreatesOnFirstOpen_NewClearKillAndSidebarCloseWork() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var (_, filePath) = CreateWorkspaceFixture("commands-ui");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(filePath);
            // Use an explicit shell for deterministic command-triggered launches while still running real OS kernel PTYs.
            shell.ConfigureTerminalSessionFactory(opts => new TerminalSessionFactory().Create(opts with
            {
                ShellPath = TestShell.Interactive,
                Args = TestShell.InteractiveArgs,
            }));

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsBottomPanelOpen);
            Assert.Empty(shell.TerminalSessions);

            // 1. Toggle Terminal command (Ctrl+`) opens panel to "terminal" and auto-creates 1st real PTY session.
            var toggleOpenRes = await shell.DispatchCommandAsync("workbench.action.terminal.toggleTerminal");
            Assert.True(toggleOpenRes.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 1, TimeSpan.FromSeconds(6));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            var firstId = shell.ActiveTerminalId!;
            var firstPid = shell.TerminalSessions.Single().ProcessId!.Value;
            Assert.True(IsOsProcessPresent(firstPid));

            // 2. Toggle Terminal command again closes bottom panel WITHOUT killing the active PTY.
            var toggleCloseRes = await shell.DispatchCommandAsync("workbench.action.terminal.toggleTerminal");
            Assert.True(toggleCloseRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsBottomPanelOpen);
            Assert.Single(shell.TerminalSessions);
            Assert.True(IsOsProcessPresent(firstPid));

            // 3. New Terminal command re-opens terminal tab and creates a 2nd real PTY session.
            var newCmdRes = await shell.DispatchCommandAsync("workbench.action.terminal.new");
            Assert.True(newCmdRes.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 2, TimeSpan.FromSeconds(6));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("terminal-session-list"));
            var secondId = shell.ActiveTerminalId!;
            Assert.NotEqual(firstId, secondId);
            var secondPid = shell.TerminalSessions.Single(s => s.TerminalId == secondId).ProcessId!.Value;
            Assert.True(IsOsProcessPresent(secondPid));

            // 4. Clicking header '+' button creates a 3rd terminal.
            host.Click(host.FindAllBySlot("terminal-action-new").Single());
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 3, TimeSpan.FromSeconds(6));
            await ui.DrainUiAsync(host, shell);
            var thirdId = shell.ActiveTerminalId!;
            var thirdPid = shell.TerminalSessions.Single(s => s.TerminalId == thirdId).ProcessId!.Value;

            // 5. Clicking sidebar '×' close button closes the 2nd terminal cleanly without harming 1st or 3rd.
            var closeSecondBtn = host.FindAllBySlot("terminal-session-close")
                .Single(el => el.GetAttribute("data-terminal-id") == secondId);
            host.Click(closeSecondBtn);
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 2, TimeSpan.FromSeconds(6));
            await ui.DrainUiAsync(host, shell);

            Assert.True(await WaitUntilProcessGoneAsync(secondPid, TimeSpan.FromSeconds(5)));
            Assert.True(IsOsProcessPresent(firstPid));
            Assert.True(IsOsProcessPresent(thirdPid));

            // 6. Clicking header Clear button clears the active terminal output.
            Assert.True(await shell.WriteToTerminalAsync(thirdId, TestShell.Print("CLEAR_BTN_", "TEST")));
            await ui.WaitForOutputAsync(host, shell, thirdId, "CLEAR_BTN_TEST", 6);
            host.Click(host.FindAllBySlot("terminal-action-clear").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.DoesNotContain("CLEAR_BTN_TEST", shell.CaptureTerminalText(thirdId), StringComparison.Ordinal);

            // 7. Clicking header Kill button terminates active (3rd) terminal; 1st remains alive.
            host.Click(host.FindAllBySlot("terminal-action-kill").Single());
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 1, TimeSpan.FromSeconds(6));
            await ui.DrainUiAsync(host, shell);

            Assert.True(await WaitUntilProcessGoneAsync(thirdPid, TimeSpan.FromSeconds(5)));
            Assert.Equal(firstId, shell.ActiveTerminalId);
            Assert.True(IsOsProcessPresent(firstPid));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.True(await WaitUntilProcessGoneAsync(firstPid, TimeSpan.FromSeconds(5)));
            host.Dispose();
        });

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly Lock gate = new();
        private readonly List<byte[]> writes = [];
        private readonly List<(int Cols, int Rows)> resizeCalls = [];

        public string TerminalId { get; } = string.IsNullOrWhiteSpace(options.TerminalId)
            ? $"fake-{Guid.NewGuid():N}"
            : options.TerminalId!;
        public string Title { get; } = string.IsNullOrWhiteSpace(options.Title) ? "fake-sh" : options.Title!;
        public string WorkingDirectory { get; } = options.WorkingDirectory;
        public bool IsPty => true;
        public int Columns { get; private set; } = TerminalSessionOptions.ClampColumns(options.InitialColumns);
        public int Rows { get; private set; } = TerminalSessionOptions.ClampRows(options.InitialRows);
        public int? ProcessId { get; private set; }
        public TerminalSessionState State { get; private set; } = TerminalSessionState.Created;
        public int? ExitCode { get; private set; }
        public bool Disposed { get; private set; }

        public IReadOnlyList<byte[]> Writes
        {
            get
            {
                lock (gate)
                    return writes.ToArray();
            }
        }

        public IReadOnlyList<(int Cols, int Rows)> ResizeCalls
        {
            get
            {
                lock (gate)
                    return resizeCalls.ToArray();
            }
        }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken cancellation = default)
        {
            ProcessId = 424242;
            State = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default)
        {
            lock (gate)
                writes.Add(data.ToArray());
            return ValueTask.CompletedTask;
        }

        public void Resize(int columns, int rows)
        {
            lock (gate)
                resizeCalls.Add((columns, rows));
            if (columns > 0 && rows > 0)
            {
                Columns = columns;
                Rows = rows;
            }
        }

        public Task KillAsync(CancellationToken cancellation = default)
        {
            if (State == TerminalSessionState.Running)
            {
                State = TerminalSessionState.Exited;
                ExitCode = 143;
                Exited?.Invoke(143);
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            State = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }

        public void EmitOutput(string utf8)
        {
            OutputReceived?.Invoke(Encoding.UTF8.GetBytes(utf8));
        }
    }

    // CaptureTerminalText returns the visible frame. Keep the Windows console's
    // echoed input, prompt and output in view even after the panel changes size.
    private static async Task PrepareViewportAsync(Workbench shell, string id)
    {
        if (OperatingSystem.IsWindows())
            Assert.True(await shell.ResizeTerminalAsync(id, 120, 32));
    }

    private static string ResolvePhysicalDirectoryPath(string path)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/sh",
            ArgumentList = { "-c", "pwd -P" },
            WorkingDirectory = path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        var output = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return string.IsNullOrEmpty(output) ? path : output;
    }

    private static int ParseIntMarker(string text, string prefix)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        foreach (var line in lines)
        {
            var idx = line.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
                continue;

            var tail = line[(idx + prefix.Length)..].Trim();
            var digits = new string(tail.TakeWhile(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, out var value))
                return value;
        }

        return -1;
    }

    private static bool IsOsProcessPresent(int pid)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
        }

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/ps",
            ArgumentList = { "-o", "stat=", "-p", pid.ToString() },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stat = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stat);
    }

    private static async Task<bool> WaitUntilProcessGoneAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsOsProcessPresent(pid))
                return true;
            await Task.Delay(50);
        }

        return !IsOsProcessPresent(pid);
    }

    [Fact]
    public Task TerminalPanel_WiresNativeImeClient_CommitsCjk_AndAvoidsDoubleTyping() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, filePath) = CreateWorkspaceFixture("terminal-ime");
            using var host = new ArcTestHost(1360, 814);
            var ime = new RecordingTextInputMethod();
            host.Root.Input.TextInputMethod = ime;
            var shell = new Workbench(filePath);

            FakeTerminalSession? createdFake = null;
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                createdFake = new FakeTerminalSession(opts);
                return createdFake;
            });

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            _ = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(createdFake);

            var surface = host.FindAllBySlot("arc-terminal-surface").Single();
            Assert.NotNull(surface.CustomTextInputClient);

            // Focusing the terminal surface activates the platform TextInputMethod client so OS IME can switch 中/英.
            host.Click(surface);
            await ui.DrainUiAsync(host, shell);
            Assert.Same(surface.CustomTextInputClient, ime.Client);
            Assert.Same(surface, host.Root.Input.ActiveTextInputElement);
            Assert.True(ime.ShowCount >= 1);

            var client = ime.Client!;
            var caretBefore = client.GetCaretRect();
            Assert.True(caretBefore.Width > 0f && caretBefore.Height > 0f);

            // Composition updates preedit, advances caret rect, and suppresses raw KeyDown to the PTY.
            client.SetComposition("nihao", new TextInputRange(5, 5));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(new TextInputRange(0, 5), client.Composition);
            Assert.Equal("nihao", client.GetText(new TextInputRange(0, 5)));
            Assert.True(client.GetCaretRect().Left > caretBefore.Left);

            host.Root.Input.DispatchKey(new RawKeyEvent(
                RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(10), "Enter"));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(createdFake!.Writes);

            // Committing CJK text sends UTF-8 once and exits composition.
            client.Commit("你好");
            await ui.WaitUntilAsync(host, () => createdFake.Writes.Count >= 1);
            await ui.DrainUiAsync(host, shell);
            Assert.Null(client.Composition);
            Assert.Single(createdFake.Writes);
            Assert.Equal("你好", Encoding.UTF8.GetString(createdFake.Writes[0]));

            // Real platform English key: KeyDown (Text=null) followed by Commit("a") must write "a" ONCE.
            host.Root.Input.DispatchKey(new RawKeyEvent(
                RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(20), "a"));
            client.Commit("a");
            await ui.WaitUntilAsync(host, () => createdFake.Writes.Count >= 2);
            await Task.Delay(50);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, createdFake.Writes.Count);
            Assert.Equal("a", Encoding.UTF8.GetString(createdFake.Writes[1]));

            // Control & special keys still write via KeyDown.
            host.Root.Input.DispatchKey(new RawKeyEvent(
                RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(30), "Enter"));
            host.Root.Input.DispatchKey(new RawKeyEvent(
                RawKeyEventType.Down, PhysicalKey.KeyC, KeyModifiers.Control, false, 0, TimeSpan.FromMilliseconds(40), "c"));
            await ui.WaitUntilAsync(host, () => createdFake.Writes.Count >= 4);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("\r", Encoding.ASCII.GetString(createdFake.Writes[2]));
            Assert.Equal([0x03], createdFake.Writes[3]);

            // Blurring clears active preedit and detaches the platform IME client.
            client.SetComposition("zhong", new TextInputRange(5, 5));
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(client.Composition);
            host.Root.FocusManager.ClearFocus();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(ime.Client);
            Assert.Null(client.Composition);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private sealed class RecordingTextInputMethod : TextInputMethod
    {
        public int ShowCount { get; private set; }
        public int NotifyCount { get; private set; }
        public int ResetCount { get; private set; }

        protected override void OnClientChanged(ITextInputClient? oldClient, ITextInputClient? newClient) { }
        public override void Show() => ShowCount++;
        public override void NotifyStateChanged() => NotifyCount++;
        public override void ResetComposition() => ResetCount++;
    }

    private static string CollectText(Element element)
    {
        var parts = new List<string>();
        Collect(element, parts);
        return string.Concat(parts);

        static void Collect(Element el, List<string> acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Add(te.Content);
            foreach (var child in el.Children)
                Collect(child, acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "WorkbenchTerminalUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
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

        public Task WaitForOutputAsync(ArcTestHost host, Workbench shell, string id, string expected, int seconds) =>
            WaitUntilAsync(host, () => shell.CaptureTerminalText(id).Contains(expected, StringComparison.Ordinal),
                TimeSpan.FromSeconds(seconds), () => $"Expected {expected} in terminal: {shell.CaptureTerminalText(id)}");

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null, Func<string>? failure = null)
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
            Assert.True(condition(), failure?.Invoke() ?? "Condition did not become true before timeout.");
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
