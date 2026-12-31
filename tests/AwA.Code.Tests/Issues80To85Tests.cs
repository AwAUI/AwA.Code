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
public sealed class Issues80To85Tests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<string> tempDirs = [];

    // =========================================================================
    // Issue #85: Untitled buffer / tabstrip / walkthrough i18n routing
    // =========================================================================

    [Fact]
    public void Issue85_UntitledBufferHint_AndOnboardingPrefixes_LocalizeInZhAndEn()
    {
        var profileZh = CreateTempDir("issue85-zh-");
        using var hostZh = new ArcTestHost(1280, 760);
        var shellZh = new Workbench(new WorkbenchOptions
        {
            ProfileDirectory = profileZh,
            DisplayLocaleOverride = "zh-CN",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        hostZh.Mount(shellZh);
        shellZh.CreateNewUntitledFileOnUi();
        hostZh.Frame();

        var hintZh = Assert.Single(hostZh.FindAllBySlot("untitled-editor-hint"));
        SaveVerificationPng(hostZh, "85_untitled_zh.png");
        var hintZhText = CollectText(hintZh);
        Assert.Contains("开始键入", hintZhText, StringComparison.Ordinal);
        Assert.Contains("选择语言", hintZhText, StringComparison.Ordinal);
        Assert.DoesNotContain("untitled.hintPrefix", hintZhText, StringComparison.Ordinal);
        Assert.DoesNotContain("untitled.selectLanguage", hintZhText, StringComparison.Ordinal);
        Assert.DoesNotContain("untitled.hintSuffix", hintZhText, StringComparison.Ordinal);

        // Also verify tabstrip.* and walkthrough.* route to OnboardingHolder properly.
        Assert.NotEqual("tabstrip.doubleClickNewUntitled", shellZh.L("tabstrip.doubleClickNewUntitled"));
        Assert.NotEqual("walkthrough.back", shellZh.L("walkthrough.back"));

        var profileEn = CreateTempDir("issue85-en-");
        using var hostEn = new ArcTestHost(1280, 760);
        var shellEn = new Workbench(new WorkbenchOptions
        {
            ProfileDirectory = profileEn,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        hostEn.Mount(shellEn);
        shellEn.CreateNewUntitledFileOnUi();
        hostEn.Frame();

        var hintEn = Assert.Single(hostEn.FindAllBySlot("untitled-editor-hint"));
        var hintEnText = CollectText(hintEn);
        Assert.Contains("Start typing", hintEnText, StringComparison.Ordinal);
        Assert.Contains("select a language", hintEnText, StringComparison.Ordinal);
        Assert.DoesNotContain("untitled.hintPrefix", hintEnText, StringComparison.Ordinal);
    }

    // =========================================================================
    // Issue #83: Windows custom titlebar caption buttons span full titlebar height
    // =========================================================================

    [Fact]
    public void Issue83_WindowsTitlebarCaptionButtons_FillFullTitlebarHeight()
    {
        var profile = CreateTempDir("issue83-win-");
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            ProfileDirectory = profile,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            UseCustomWindowChrome = true,
            UseMacWindowControlsOverride = false,
            ShowResizeGripsOverride = false,
        });
        host.Mount(shell);
        host.Frame();

        var titleBar = Assert.Single(host.FindAllBySlot("workbench-titlebar"));
        var closeBtn = Assert.Single(host.FindAllBySlot("window-chrome-close"));
        var minBtn = Assert.Single(host.FindAllBySlot("window-chrome-minimize"));
        var maxBtn = Assert.Single(host.FindAllBySlot("window-chrome-maximize"));

        var titleRect = titleBar.GetBoundingClientRect();
        SaveVerificationPng(host, "83_win_titlebar.png");
        var closeRect = closeBtn.GetBoundingClientRect();
        var minRect = minBtn.GetBoundingClientRect();
        var maxRect = maxBtn.GetBoundingClientRect();

        // Titlebar is 36px with a 1px bottom border (35px content height); buttons must flush-fill without top/bottom gaps.
        Assert.InRange(closeRect.Height, titleRect.Height - 2f, titleRect.Height + 1f);
        Assert.InRange(minRect.Height, titleRect.Height - 2f, titleRect.Height + 1f);
        Assert.InRange(maxRect.Height, titleRect.Height - 2f, titleRect.Height + 1f);
        Assert.InRange(MathF.Abs(closeRect.Y - titleRect.Y), 0f, 1.5f);
    }

    // =========================================================================
    // Issue #84: Terminal + / profiles grouped, split tree order, toggle auto-create
    // =========================================================================

    [Fact]
    public Task Issue84_TerminalSplitGroupOrdering_GroupedNewControls_AndToggleAutoCreate() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var wsDir = CreateTempDir("issue84-term-ws-");
            var profile = CreateTempDir("issue84-term-prof-");
            var filePath = Path.Combine(wsDir, "App.cs");
            File.WriteAllText(filePath, "class App {}\n", Utf8NoBom);

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            try
            {
                // 1) Open terminal panel and verify + and profiles chevron are grouped together inside terminal-new-group.
                shell.OpenTerminalPanel();
                await ui.DrainUiAsync(host, shell);

                var newGroup = Assert.Single(host.FindAllBySlot("terminal-new-group"));
                var newBtn = Assert.Single(host.FindAllBySlot("terminal-action-new"));
                var profilesBtn = Assert.Single(host.FindAllBySlot("terminal-action-profiles"));
                var splitBtn = Assert.Single(host.FindAllBySlot("terminal-split"));
                Assert.True(IsDescendantOf(newBtn, newGroup));
                Assert.True(IsDescendantOf(profilesBtn, newGroup));
                Assert.True(newBtn.GetBoundingClientRect().X < profilesBtn.GetBoundingClientRect().X);
                Assert.True(profilesBtn.GetBoundingClientRect().X < splitBtn.GetBoundingClientRect().X);

                // 2) Create terminal 1 and terminal 2, then split terminal 1 -> new split must appear adjacent to terminal 1 (index 1, NOT index 2!).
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
                var term1Split = await shell.SplitTerminalAsync(term1);
                Assert.NotNull(term1Split);
                await ui.DrainUiAsync(host, shell);

                var rows = host.FindAllBySlot("terminal-session-row");
                SaveVerificationPng(host, "84_terminal_split.png");
                Assert.Equal(3, rows.Count);
                Assert.Equal(term1, rows[0].GetAttribute("data-terminal-id"));
                Assert.Equal(term1Split, rows[1].GetAttribute("data-terminal-id"));
                Assert.Equal(term2, rows[2].GetAttribute("data-terminal-id"));

                Assert.Equal("0", rows[0].GetAttribute("data-split-group"));
                Assert.Equal("first", rows[0].GetAttribute("data-split-position"));
                Assert.Equal("0", rows[1].GetAttribute("data-split-group"));
                Assert.Equal("last", rows[1].GetAttribute("data-split-position"));
                Assert.Equal("1", rows[2].GetAttribute("data-split-group"));
                Assert.Equal("single", rows[2].GetAttribute("data-split-position"));
                Assert.Equal(2, host.FindAllBySlot("terminal-split-connector").Count);

                // 3) Kill all terminals -> bottom panel hides; reopening via ToggleBottomPanel() auto-creates a fresh terminal instead of staying on terminal-empty.
                await shell.KillTerminalSessionAsync(term1Split!);
                await shell.KillTerminalSessionAsync(term2);
                shell.TriggerKillTerminalFromUi(term1);
                await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 0 && !shell.IsBottomPanelOpen, TimeSpan.FromSeconds(5));

                shell.ToggleBottomPanel();
                await ui.WaitUntilAsync(host, () => shell.IsBottomPanelOpen && shell.TerminalSessions.Count == 1, TimeSpan.FromSeconds(5));
                Assert.Empty(host.FindAllBySlot("terminal-empty"));
            }
            finally
            {
                await shell.DisposeAsync();
            }
        });

    // =========================================================================
    // Issue #82: Testing view actions sit on the same row as the "测试" heading
    // =========================================================================

    [Fact]
    public Task Issue82_TestingViewToolbarActions_RenderInSidebarHeadingRow() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDir("issue82-test-ws-");
            var profile = CreateTempDir("issue82-test-prof-");
            var filePath = Path.Combine(wsDir, "UnitTest1.cs");
            File.WriteAllText(filePath, "class UnitTest1 {}\n", Utf8NoBom);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                InitialSidebarView = "testing",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            try
            {
                var headingActions = Assert.Single(host.FindAllBySlot("testing-heading-actions"));
                var refreshBtn = Assert.Single(host.FindAllBySlot("testing-refresh-btn"));
                var runAllBtn = Assert.Single(host.FindAllBySlot("testing-run-all-btn"));
                var testingView = Assert.Single(host.FindAllBySlot("testing-view"));
                SaveVerificationPng(host, "82_testing_header.png");

                Assert.True(IsDescendantOf(refreshBtn, headingActions));
                Assert.True(IsDescendantOf(runAllBtn, headingActions));
                // Heading actions sit ABOVE the TestingView body (aligned with the sidebar heading row).
                Assert.True(refreshBtn.GetBoundingClientRect().Y < testingView.GetBoundingClientRect().Y);
            }
            finally
            {
                await shell.DisposeAsync();
            }
        });

    // =========================================================================
    // Issue #81: Run & Debug dropdown config selector + no duplicate refresh buttons
    // =========================================================================

    [Fact]
    public Task Issue81_DebugConfigSelector_OpensDropdownAndRemovesDuplicateRefreshButtons() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDir("issue81-debug-ws-");
            var profile = CreateTempDir("issue81-debug-prof-");
            var vscodeDir = Path.Combine(wsDir, ".vscode");
            Directory.CreateDirectory(vscodeDir);
            File.WriteAllText(Path.Combine(vscodeDir, "launch.json"), """
                {
                  "version": "0.2.0",
                  "configurations": [
                    { "name": "Launch API", "type": "coreclr", "request": "launch", "program": "${workspaceFolder}/api.dll" },
                    { "name": "Launch Worker", "type": "coreclr", "request": "launch", "program": "${workspaceFolder}/worker.dll" }
                  ]
                }
                """, Utf8NoBom);
            var filePath = Path.Combine(wsDir, "Program.cs");
            File.WriteAllText(filePath, "class Program {}\n", Utf8NoBom);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                InitialSidebarView = "debug",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadLaunchConfigurationsAsync());
            await ui.DrainUiAsync(host, shell);

            try
            {
                // Duplicate refresh buttons must be gone.
                Assert.Empty(host.FindAllBySlot("debug-action-refresh"));
                Assert.Empty(host.FindAllBySlot("debug-launch-refresh"));

                // Clicking config selector opens a searchable dropdown with configs + Add Configuration.
                var selector = Assert.Single(host.FindAllBySlot("debug-config-selector"));
                Assert.Empty(host.FindAllBySlot("debug-config-dropdown"));
                host.Click(selector);
                await ui.DrainUiAsync(host, shell);

                var dropdown = Assert.Single(host.FindAllBySlot("debug-config-dropdown"));
                SaveVerificationPng(host, "81_debug_dropdown.png");
                Assert.NotNull(dropdown);
                Assert.Single(host.FindAllBySlot("debug-config-dropdown-filter"));
                var options = host.FindAllBySlot("debug-config-option");
                Assert.Equal(2, options.Count);
                Assert.Single(host.FindAllBySlot("debug-config-dropdown-add"));

                // Selecting "Launch Worker" updates selection and closes the dropdown.
                var workerOpt = Assert.Single(options, o => o.GetAttribute("data-config-name") == "Launch Worker");
                host.Click(workerOpt);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal("Launch Worker", shell.SelectedLaunchConfigName.Peek());
                Assert.Empty(host.FindAllBySlot("debug-config-dropdown"));
            }
            finally
            {
                await shell.DisposeAsync();
            }
        });

    // =========================================================================
    // Issue #80: SCM commit split dropdown, hide empty unsaved section, Info -> Toast
    // =========================================================================

    [Fact]
    public Task Issue80_ScmCommitSplitDropdown_HidesEmptyUnsavedInGitRepo_AndRoutesInfoToToast() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repo = InitTempRepo();
            var profile = CreateTempDir("issue80-scm-prof-");
            var filePath = Path.Combine(repo, "README.md");
            File.WriteAllText(filePath, "hello\n", Utf8NoBom);
            RunGit(repo, "add", "README.md");
            RunGit(repo, "commit", "-m", "initial");
            File.WriteAllText(filePath, "hello modified\n", Utf8NoBom);

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                InitialSidebarView = "changes",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            try
            {
                // 1) In a real Git repo with 0 dirty buffers, redundant "未保存的更改 0" section is hidden.
                Assert.Empty(host.FindAllBySlot("scm-section-unsaved"));

                // 2) Commit split dropdown opens and exposes Commit & Push / Commit & Sync / Sync Changes.
                var trigger = Assert.Single(host.FindAllBySlot("scm-commit-menu-trigger"));
                host.Click(trigger);
                await ui.DrainUiAsync(host, shell);

                Assert.Single(host.FindAllBySlot("scm-commit-dropdown"));
                SaveVerificationPng(host, "80_scm_dropdown.png");
                Assert.Single(host.FindAllBySlot("scm-commit-menu-commit-push"));
                Assert.Single(host.FindAllBySlot("scm-commit-menu-commit-sync"));
                Assert.Single(host.FindAllBySlot("scm-commit-menu-sync"));

                // Close dropdown.
                host.Click(trigger);
                await ui.DrainUiAsync(host, shell);
                Assert.Empty(host.FindAllBySlot("scm-commit-dropdown"));

                // 3) Hovering the change row reveals inline actions; clicking discard opens a centered modal Dialog.
                var changeRow = Assert.Single(host.FindAllBySlot("scm-item-change"));
                host.PointerMove(changeRow.GetBoundingClientRect().Center, PointerButtons.None);
                await ui.DrainUiAsync(host, shell);
                var discardBtn = Assert.Single(host.FindAllBySlot("scm-discard-file"));
                host.Click(discardBtn);
                await ui.DrainUiAsync(host, shell);

                var confirmModal = Assert.Single(host.FindAllBySlot("scm-discard-confirm"));
                // Confirm dialog must render inside a centered modal dialog (NOT inline inside the left sidebar).
                bool insideDialogRole = false;
                for (var cur = confirmModal; cur is not null; cur = cur.Parent)
                {
                    if (string.Equals(cur.GetAttribute("role"), "dialog", StringComparison.Ordinal))
                    {
                        insideDialogRole = true;
                        break;
                    }
                }
                Assert.True(insideDialogRole);
                var modalRect = confirmModal.GetBoundingClientRect();
                var modalCenterX = modalRect.X + modalRect.Width / 2f;
                Assert.InRange(modalCenterX, 1360f / 2f - 120f, 1360f / 2f + 120f);
                Assert.Empty(host.FindAllBySlot("scm-feedback"));
                host.Click(Assert.Single(host.FindAllBySlot("scm-discard-confirm-cancel")));
                await ui.DrainUiAsync(host, shell);
                Assert.Empty(host.FindAllBySlot("scm-discard-confirm"));

                // 4) Committing staged changes routes commitSucceeded Info to bottom-right Toast (NOT permanent inline scm-feedback).
                await ui.PumpWhileWaitingAsync(host, shell.StageGitFilesAsync(["README.md"]));
                await ui.DrainUiAsync(host, shell);
                var commitRes = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync("test toast commit"));
                await ui.DrainUiAsync(host, shell);
                Assert.True(commitRes.Succeeded);
                Assert.Empty(host.FindAllBySlot("scm-feedback"));
                Assert.Null(shell.GitFeedbackMessage);
                Assert.Contains(shell.Notifications, n => n.Severity == NotificationSeverity.Info && n.Source == "Git");

                // 5) Discarding changes also routes Info notification to bottom-right Toast (NOT permanent inline scm-feedback).
                File.WriteAllText(filePath, "hello modified again\n", Utf8NoBom);
                await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
                await ui.DrainUiAsync(host, shell);
                var discardRes = await ui.PumpWhileWaitingAsync(host, shell.DiscardGitWorkingTreeChangesAsync(["README.md"], confirmDiscard: true));
                await ui.DrainUiAsync(host, shell);
                Assert.True(discardRes.Succeeded);
                Assert.Empty(host.FindAllBySlot("scm-feedback"));
                Assert.Contains(shell.Notifications, n => n.Severity == NotificationSeverity.Info && n.Source == "Git");
            }
            finally
            {
                shell.DetachSourceControlOnTeardown();
                await shell.DisposeAsync();
            }
        });

    [Fact]
    public Task Issue84_TerminalSelectionDragOutside_StopsTrackingAfterPointerUpOutside() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var wsDir = CreateTempDir("issue84-sel-ws-");
            var profile = CreateTempDir("issue84-sel-prof-");
            var filePath = Path.Combine(wsDir, "App.cs");
            File.WriteAllText(filePath, "class App {}\n", Utf8NoBom);

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            try
            {
                shell.OpenTerminalPanel();
                var termId = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
                {
                    ShellPath = TestShell.Interactive,
                    Args = TestShell.InteractiveArgs,
                });
                await ui.DrainUiAsync(host, shell);

                var inst = shell.GetActiveTerminalInstance();
                Assert.NotNull(inst);
                Assert.Equal(termId, inst!.TerminalId);

                inst.Backend.Feed("\x1b[2J\x1b[HLINE_ONE_ALPHA_1111111111\r\nLINE_TWO_BETA_2222222222\r\nLINE_THREE_GAMMA_3333333333\r\n");
                await ui.DrainUiAsync(host, shell);

                var surface = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
                var rect = surface.GetBoundingClientRect();
                Assert.True(rect.Width > 80 && rect.Height > 60);

                var startPt = new Point(rect.X + 20, rect.Y + 14);
                var dragPt = new Point(rect.X + 120, rect.Y + 14);
                var outsidePt = new Point(rect.X + 120, Math.Max(8, rect.Y - 80));
                var laterInsidePt = new Point(rect.X + 200, rect.Y + 56);

                // Press inside terminal, drag across text, leave terminal bounds, release outside.
                host.PointerDown(startPt, PointerButtons.Left);
                host.Frame();
                host.PointerMove(dragPt, PointerButtons.Left);
                host.Frame();
                host.PointerMove(outsidePt, PointerButtons.Left);
                host.Frame();
                host.PointerUp(outsidePt, PointerButtons.Left);
                host.Frame();

                var selectedAfterRelease = inst.Backend.GetSelectedText(AwA.Arc.Terminal.TextFormat.Plain);
                Assert.False(string.IsNullOrEmpty(selectedAfterRelease));

                // Moving back into the terminal with NO mouse button pressed must NOT keep mutating selection!
                host.PointerMove(laterInsidePt, PointerButtons.None);
                host.Frame();

                var selectedAfterHoverBack = inst.Backend.GetSelectedText(AwA.Arc.Terminal.TextFormat.Plain);
                Assert.Equal(selectedAfterRelease, selectedAfterHoverBack);
            }
            finally
            {
                await shell.DisposeAsync();
            }
        });

    [Fact]
    public Task Issue84_TerminalRecoveryAndZenMode_NeverStrandsEmptyTerminalState() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!TerminalSessionFactory.IsNativePtySupported)
                return;

            var wsDir = CreateTempDir("issue84-rec-ws-");
            var profile = CreateTempDir("issue84-rec-prof-");
            var filePath = Path.Combine(wsDir, "App.cs");
            File.WriteAllText(filePath, "class App {}\n", Utf8NoBom);

            // Seed a saved recovery manifest with BottomPanelVisible=true and ActiveBottomPanelTab="terminal".
            var normalizedWsDir = Path.GetFullPath(wsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var store = new AwA.Code.Core.Recovery.WorkspaceRecoveryStore(profile);
            var wsId = AwA.Code.Core.Foundation.WorkspaceId.FromCanonicalKey(normalizedWsDir).Value;
            var layoutJson = AwA.Code.Core.Layout.LayoutTreeSerializer.Serialize(
                AwA.Code.Core.Layout.EditorGridState.CreateInitial("g1"));
            var chrome = new AwA.Code.Core.Recovery.WorkspaceChromeSnapshot(
                "explorer",
                SidebarVisible: true,
                BottomPanelVisible: true,
                ActiveBottomPanelTab: "terminal",
                BottomPanelHeight: 240.0);
            var saveRes = await store.SaveSnapshotAsync(new AwA.Code.Core.Recovery.WorkspaceRecoverySnapshotInput(
                wsId, normalizedWsDir, layoutJson, [], chrome));
            Assert.True(saveRes.Succeeded);

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = normalizedWsDir,
                ProfileDirectory = profile,
                DisplayLocaleOverride = "zh-CN",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            var restoreTask = shell.WaitForAutoRestoreAsync();
            await ui.WaitUntilAsync(host, () => restoreTask.IsCompleted && !shell.IsWorkspaceAutoRestoreInFlight, TimeSpan.FromSeconds(5));
            await restoreTask;
            await ui.DrainUiAsync(host, shell);

            try
            {
                // Recovery must NOT expose an empty Terminal tab with 0 sessions; it preserves tab="terminal"
                // while keeping the bottom panel collapsed until the user toggles it.
                Assert.Equal("terminal", shell.ActiveBottomPanelTab);
                Assert.False(shell.IsBottomPanelOpen);
                Assert.Empty(host.FindAllBySlot("terminal-empty"));

                // Toggling bottom panel immediately opens Terminal and auto-creates a live session.
                shell.ToggleBottomPanel();
                await ui.WaitUntilAsync(host, () => shell.IsBottomPanelOpen && shell.TerminalSessions.Count == 1, TimeSpan.FromSeconds(5));
                Assert.Empty(host.FindAllBySlot("terminal-empty"));

                // Enter Zen Mode while terminal is open, kill the terminal while in Zen Mode, then exit Zen Mode:
                // exiting Zen Mode restores the terminal tab and auto-creates a fresh terminal instead of stranding empty state.
                shell.ToggleZenModeOnUi();
                await ui.DrainUiAsync(host, shell);
                var existingId = shell.TerminalSessions[0].TerminalId;
                await shell.KillTerminalSessionAsync(existingId);
                await ui.DrainUiAsync(host, shell);
                Assert.Empty(shell.TerminalSessions);

                shell.ToggleZenModeOnUi();
                await ui.WaitUntilAsync(host, () => shell.IsBottomPanelOpen && shell.TerminalSessions.Count == 1, TimeSpan.FromSeconds(5));
                Assert.Empty(host.FindAllBySlot("terminal-empty"));
            }
            finally
            {
                await shell.DisposeAsync();
            }
        });

    // ---- Helpers ----

    private static void SaveVerificationPng(ArcTestHost host, string fileName)
    {
        var dir = Environment.GetEnvironmentVariable("AWACODE_SAVE_ISSUES80_85_PNG_DIR");
        if (string.IsNullOrWhiteSpace(dir))
            return;
        Directory.CreateDirectory(dir);
        host.SavePng(Path.Combine(dir, fileName));
    }

    private string CreateTempDir(string prefix)
    {
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        tempDirs.Add(dir);
        return dir;
    }

    private string InitTempRepo()
    {
        var dir = CreateTempDir("issue80-repo-");
        RunGit(dir, "init", "-b", "main");
        RunGit(dir, "config", "user.email", "test@example.com");
        RunGit(dir, "config", "user.name", "Tester");
        return dir;
    }

    private static void RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {proc.StandardError.ReadToEnd()}");
    }

    private static bool IsDescendantOf(Element node, Element ancestor)
    {
        for (var cur = node; cur is not null; cur = cur.Parent)
        {
            if (ReferenceEquals(cur, ancestor))
                return true;
        }
        return false;
    }

    private static string CollectText(Element el)
    {
        var sb = new StringBuilder();
        Collect(el, sb);
        return sb.ToString();

        static void Collect(Element current, StringBuilder dst)
        {
            if (current is TextElement te && !string.IsNullOrEmpty(te.Content))
                dst.Append(te.Content);
            for (int i = 0; i < current.Children.Count; i++)
                Collect(current.Children[i], dst);
        }
    }

    private sealed class UiTestContext(SynchronizationContext syncContext, Action pumpQueue)
    {
        public Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            SynchronizationContext.SetSynchronizationContext(syncContext);
            for (int i = 0; i < 6; i++)
            {
                pumpQueue();
                host.Frame();
            }
            return Task.CompletedTask;
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                SynchronizationContext.SetSynchronizationContext(syncContext);
                pumpQueue();
                host.Frame();
                await Task.Delay(15);
            }
            SynchronizationContext.SetSynchronizationContext(syncContext);
            pumpQueue();
            host.Frame();
            return await task;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!condition() && DateTime.UtcNow < deadline)
            {
                SynchronizationContext.SetSynchronizationContext(syncContext);
                pumpQueue();
                host.Frame();
                await Task.Delay(15);
            }
            SynchronizationContext.SetSynchronizationContext(syncContext);
            pumpQueue();
            host.Frame();
            Assert.True(condition(), $"Timed out waiting for condition after {timeout.TotalSeconds:0.#}s.");
        }
    }

    private sealed class DedicatedUiSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();

        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue((d, state));

        public void PumpAll()
        {
            while (queue.TryDequeue(out var item))
                item.Callback(item.State);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var syncCtx = new DedicatedUiSyncContext();
            SynchronizationContext.SetSynchronizationContext(syncCtx);
            var ctx = new UiTestContext(syncCtx, syncCtx.PumpAll);
            try
            {
                var task = body(ctx);
                while (!task.IsCompleted)
                {
                    syncCtx.PumpAll();
                    Thread.Sleep(5);
                }
                syncCtx.PumpAll();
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
            Name = "Issues80To85-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        for (int i = 0; i < tempDirs.Count; i++)
        {
            try
            {
                if (Directory.Exists(tempDirs[i]))
                    Directory.Delete(tempDirs[i], recursive: true);
            }
            catch
            {
            }
        }
    }
}
