using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Layout;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue78WorkspaceRecoveryWiringTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue78-recovery-");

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

    private string CreateDirectory(string name)
    {
        var dir = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string workspaceDir, string relativePath, string content)
    {
        var full = Path.Combine(workspaceDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static WorkbenchOptions CreateOptions(string? initialPath, string profilePath, bool startEmptyWindow = false) =>
        new()
        {
            InitialPath = initialPath,
            StartEmptyWindow = startEmptyWindow,
            ProfileDirectory = profilePath,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
            EnableAutoUpdateChecks = false,
            EnableFirstRunImportPrompt = false,
            EnableWorkspaceTrustStartupPrompt = false,
        };

    private static async Task<EditorTab> OpenFileInActiveGroupAsync(
        UiTestContext ui,
        ArcTestHost host,
        Workbench shell,
        string filePath)
    {
        var tab = await shell.ShowDocumentFromExtensionAsync(
            CanonicalUri(filePath),
            viewColumn: null,
            preserveFocus: false,
            selection: null,
            CancellationToken.None);
        await ui.DrainUiAsync(host, shell);
        return tab;
    }

    // -------------------------------------------------------------------------
    // 1. Startup restore (via window.restoreWindows + mounted Workbench):
    //    reopens previously open tabs, split layout + share, active tab,
    //    cursor position, and Hot Exit dirty draft without manual Flush/Restore.
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_StartupRestore_ReopensTabsSplitLayoutActiveTabCursorAndHotExitDraft() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-startup-restore");
            var profile = CreateDirectory("profile-startup-restore");
            var alpha = WriteWorkspaceFile(ws, "Alpha.cs", "int alpha = 1;\n");
            var beta = WriteWorkspaceFile(ws, "Beta.cs", "line1\nline2\nline3_target\nline4\n");
            var gamma = WriteWorkspaceFile(ws, "Gamma.cs", "int gamma = 3;\n");

            string expectedDirtyAlpha;

            // Session 1: full mounted Workbench opens 3 files across 2 split groups,
            // moves cursor in Beta.cs, edits Alpha.cs dirty, activates Gamma.cs, and closes cleanly.
            using (var host1 = new ArcTestHost(1280, 800))
            {
                var shell1 = new Workbench(CreateOptions(ws, profile));
                host1.Mount(shell1);
                await ui.WaitUntilAsync(host1, () =>
                    !string.IsNullOrWhiteSpace(shell1.WorkspaceFolderPath) &&
                    !shell1.IsBusy);
                await ui.DrainUiAsync(host1, shell1);

                var tabAlpha = await OpenFileInActiveGroupAsync(ui, host1, shell1, alpha);
                var tabBeta = await OpenFileInActiveGroupAsync(ui, host1, shell1, beta);

                // Move cursor in Beta.cs to line 3, col 5.
                tabBeta.ApplySelections([ExtensionSelection.Collapsed(3, 5)], source: "test.cursor");
                await ui.DrainUiAsync(host1, shell1);

                // Split Beta right to create group 2, open Gamma.cs there, close duplicate Beta in group 2.
                shell1.SplitTabNestedOnUi(tabBeta, LayoutDropEdge.Right, move: false);
                await ui.DrainUiAsync(host1, shell1);
                var dupBeta = shell1.ActiveTab!;
                var tabGamma = await OpenFileInActiveGroupAsync(ui, host1, shell1, gamma);
                Assert.Equal(DocumentReleaseStatus.StillLeased, shell1.CloseTabNestedOnUi(dupBeta));
                await ui.DrainUiAsync(host1, shell1);

                // Resize split to custom share 0.62.
                var outerSplit = Assert.IsType<SplitLayoutNode>(shell1.LayoutGridStateSnapshot.Root);
                shell1.ResizeSplitNestedOnUi(outerSplit.SplitId, 0.62);
                await ui.DrainUiAsync(host1, shell1);

                // Make Alpha.cs dirty (Hot Exit draft) while keeping Gamma.cs active.
                tabAlpha.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                    tabAlpha.Session.Buffer.Version,
                    [new EditorDocumentEdit(1, 1, 1, 1, "// hot-exit-draft\n")]));
                await ui.DrainUiAsync(host1, shell1);
                Assert.True(tabAlpha.Document.Dirty);
                expectedDirtyAlpha = tabAlpha.Document.Text;
                Assert.Equal(Path.GetFullPath(gamma), Path.GetFullPath(shell1.ActiveDocument!.Path));

                // Close window cleanly (teardown flushes recovery snapshot automatically).
                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Disk file for Alpha.cs must remain untouched.
            Assert.Equal("int alpha = 1;\n", File.ReadAllText(alpha, Utf8NoBom));

            // Session 2: simulate implicit restart via window.restoreWindows -> ResolveStartupWorkspaceRestore().
            var startupOpts = new WorkbenchOptions
            {
                ProfileDirectory = profile,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableAutoUpdateChecks = false,
                EnableFirstRunImportPrompt = false,
                EnableWorkspaceTrustStartupPrompt = false,
            }.ResolveStartupWorkspaceRestore();

            Assert.Equal(Path.TrimEndingDirectorySeparator(ws), Path.TrimEndingDirectorySeparator(startupOpts.InitialPath ?? ""));
            Assert.False(startupOpts.StartEmptyWindow);

            using (var host2 = new ArcTestHost(1280, 800))
            {
                var shell2 = new Workbench(startupOpts);
                host2.Mount(shell2);

                await ui.WaitUntilAsync(host2, () =>
                    shell2.TabCount == 3 &&
                    shell2.GroupCount == 2 &&
                    !shell2.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(host2, shell2);

                // Verify split layout & custom share restored.
                var restoredSplit = Assert.IsType<SplitLayoutNode>(shell2.LayoutGridStateSnapshot.Root);
                Assert.Equal(SplitAxis.Horizontal, restoredSplit.Axis);
                Assert.Equal(0.62, restoredSplit.FirstShare, 3);

                // Verify Gamma.cs is active and Welcome is NOT clobbering it.
                Assert.NotNull(shell2.ActiveDocument);
                Assert.Equal(Path.GetFullPath(gamma), Path.GetFullPath(shell2.ActiveDocument!.Path));
                Assert.False(shell2.WelcomeTabActiveState.Peek());

                // Verify Alpha.cs dirty Hot Exit draft restored without modifying disk.
                var restoredAlpha = shell2.FindOpenSessionByUri(CanonicalUri(alpha));
                Assert.NotNull(restoredAlpha);
                Assert.True(restoredAlpha!.Document.Dirty);
                Assert.Equal(expectedDirtyAlpha, restoredAlpha.Document.Text);
                Assert.Equal("int alpha = 1;\n", File.ReadAllText(alpha, Utf8NoBom));

                // Verify Beta.cs cursor position restored (line 3, col 5).
                var restoredBetaTab = shell2.LayoutGridStateSnapshot.Views.Values
                    .SingleOrDefault(v => v.Input.ResourceUri is { } uri && uri.EndsWith("Beta.cs", StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(restoredBetaTab?.ViewState);
                Assert.Equal(3, restoredBetaTab!.ViewState!.LineNumber);
                Assert.Equal(5, restoredBetaTab.ViewState.Column);

                Assert.Empty(host2.Diagnostics);
                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 2. Workspace switch: saves outgoing workspace BEFORE switching scope,
    //    closes outgoing tabs, and automatically restores incoming workspace.
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_WorkspaceSwitch_SavesOutgoingAndRestoresIncomingWorkspace() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profile = CreateDirectory("profile-switch");
            var wsA = CreateDirectory("ws-switch-a");
            var wsB = CreateDirectory("ws-switch-b");
            var a1 = WriteWorkspaceFile(wsA, "A1.cs", "class A1 {}\n");
            var a2 = WriteWorkspaceFile(wsA, "A2.cs", "class A2 {}\n");
            var b1 = WriteWorkspaceFile(wsB, "B1.cs", "class B1 {}\n");
            var b2 = WriteWorkspaceFile(wsB, "B2.cs", "class B2 {}\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = new Workbench(CreateOptions(wsA, profile));
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () =>
                Documents.PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(shell.WorkspaceFolderPath ?? ""),
                    Path.TrimEndingDirectorySeparator(wsA)) &&
                !shell.IsBusy);
            await ui.DrainUiAsync(host, shell);

            // Open A1 (dirty) and A2 (active) in wsA.
            var tabA1 = await OpenFileInActiveGroupAsync(ui, host, shell, a1);
            var tabA2 = await OpenFileInActiveGroupAsync(ui, host, shell, a2);
            tabA1.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                tabA1.Session.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "// dirty-in-wsA\n")]));
            await ui.DrainUiAsync(host, shell);
            var expectedDirtyA1 = tabA1.Document.Text;
            Assert.Equal(Path.GetFullPath(a2), Path.GetFullPath(shell.ActiveDocument!.Path));

            // Switch to wsB (brand new workspace): wsA is saved automatically, wsA tabs close, wsB starts clean.
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsB));
            await ui.WaitUntilAsync(host, () =>
                Documents.PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(shell.WorkspaceFolderPath ?? ""),
                    Path.TrimEndingDirectorySeparator(wsB)) &&
                !shell.IsBusy &&
                !shell.IsWorkspaceAutoRestoreInFlight);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(0, shell.TabCount);
            Assert.Null(shell.FindOpenSessionByUri(CanonicalUri(a1)));
            Assert.Null(shell.FindOpenSessionByUri(CanonicalUri(a2)));

            // Open B1 and split right with B2 in wsB.
            var tabB1 = await OpenFileInActiveGroupAsync(ui, host, shell, b1);
            shell.SplitTabNestedOnUi(tabB1, LayoutDropEdge.Right, move: false);
            await ui.DrainUiAsync(host, shell);
            var dupB1 = shell.ActiveTab!;
            _ = await OpenFileInActiveGroupAsync(ui, host, shell, b2);
            Assert.Equal(DocumentReleaseStatus.StillLeased, shell.CloseTabNestedOnUi(dupB1));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.TabCount);
            Assert.Equal(2, shell.GroupCount);

            // Switch back to wsA -> wsB is saved automatically and wsA restores A1 (dirty) + A2 (active)!
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsA));
            await ui.WaitUntilAsync(host, () =>
                Documents.PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(shell.WorkspaceFolderPath ?? ""),
                    Path.TrimEndingDirectorySeparator(wsA)) &&
                shell.TabCount == 2 &&
                !shell.IsWorkspaceAutoRestoreInFlight);
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.FindOpenSessionByUri(CanonicalUri(b1)));
            Assert.Null(shell.FindOpenSessionByUri(CanonicalUri(b2)));
            var restoredA1 = shell.FindOpenSessionByUri(CanonicalUri(a1));
            Assert.NotNull(restoredA1);
            Assert.True(restoredA1!.Document.Dirty);
            Assert.Equal(expectedDirtyA1, restoredA1.Document.Text);
            Assert.Equal(Path.GetFullPath(a2), Path.GetFullPath(shell.ActiveDocument!.Path));

            // Switch back to wsB -> wsB restores B1 + B2 across 2 split groups!
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsB));
            await ui.WaitUntilAsync(host, () =>
                Documents.PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(shell.WorkspaceFolderPath ?? ""),
                    Path.TrimEndingDirectorySeparator(wsB)) &&
                shell.TabCount == 2 &&
                shell.GroupCount == 2 &&
                !shell.IsWorkspaceAutoRestoreInFlight);
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(shell.FindOpenSessionByUri(CanonicalUri(b1)));
            Assert.NotNull(shell.FindOpenSessionByUri(CanonicalUri(b2)));
            Assert.Equal(Path.GetFullPath(b2), Path.GetFullPath(shell.ActiveDocument!.Path));
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Close Folder -> Reopen Folder restores tabs, and discarding dirty
    //    changes during Close Folder does NOT resurrect discarded drafts.
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_CloseFolderAndReopen_RestoresTabsAndRespectsDiscardDirty() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profile = CreateDirectory("profile-close-reopen");
            var ws = CreateDirectory("ws-close-reopen");
            var one = WriteWorkspaceFile(ws, "One.cs", "int one = 1;\n");
            var two = WriteWorkspaceFile(ws, "Two.cs", "int two = 2;\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = new Workbench(CreateOptions(ws, profile));
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath) && !shell.IsBusy);
            await ui.DrainUiAsync(host, shell);

            _ = await OpenFileInActiveGroupAsync(ui, host, shell, one);
            _ = await OpenFileInActiveGroupAsync(ui, host, shell, two);
            Assert.Equal(2, shell.TabCount);
            Assert.Equal(Path.GetFullPath(two), Path.GetFullPath(shell.ActiveDocument!.Path));

            // Close Folder cleanly -> saves outgoing tabs before closing them.
            var closed = await ui.PumpWhileWaitingAsync(host, shell.CloseFolderAsync(discardDirty: false));
            Assert.True(closed);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.TabCount);
            Assert.Null(shell.WorkspaceFolderPath);

            // Reopen the same workspace -> previously open tabs & active tab restore automatically!
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(ws));
            await ui.WaitUntilAsync(host, () =>
                !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath) &&
                shell.TabCount == 2 &&
                !shell.IsWorkspaceAutoRestoreInFlight);
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(shell.FindOpenSessionByUri(CanonicalUri(one)));
            Assert.NotNull(shell.FindOpenSessionByUri(CanonicalUri(two)));
            Assert.Equal(Path.GetFullPath(two), Path.GetFullPath(shell.ActiveDocument!.Path));

            // Make One.cs dirty, then Close Folder with discardDirty=true (user clicked Don't Save).
            var sessionOne = shell.FindOpenSessionByUri(CanonicalUri(one))!;
            sessionOne.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                sessionOne.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "// discarded-edit\n")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(sessionOne.Document.Dirty);

            var closedDiscarded = await ui.PumpWhileWaitingAsync(host, shell.CloseFolderAsync(discardDirty: true));
            Assert.True(closedDiscarded);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.TabCount);

            // Reopen workspace -> tabs restore cleanly WITHOUT resurrecting the discarded dirty edit!
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(ws));
            await ui.WaitUntilAsync(host, () =>
                !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath) &&
                shell.TabCount == 2 &&
                !shell.IsWorkspaceAutoRestoreInFlight);
            await ui.DrainUiAsync(host, shell);

            var reopenedOne = shell.FindOpenSessionByUri(CanonicalUri(one));
            Assert.NotNull(reopenedOne);
            Assert.False(reopenedOne!.Document.Dirty);
            Assert.Equal("int one = 1;\n", reopenedOne.Document.Text);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Missing-file skipping: deleted files are skipped safely without
    //    failing startup, collapsing empty split groups cleanly.
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_MissingFilesSkippedSafelyOnReopen_WithoutFailingStartup() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profile = CreateDirectory("profile-missing");
            var ws = CreateDirectory("ws-missing");
            var keep = WriteWorkspaceFile(ws, "Keep.cs", "class Keep {}\n");
            var deleted = WriteWorkspaceFile(ws, "Deleted.cs", "class Deleted {}\n");

            // Session 1: open Keep.cs and Deleted.cs in 2 split groups with Deleted.cs active, then close.
            using (var host1 = new ArcTestHost(1280, 800))
            {
                var shell1 = new Workbench(CreateOptions(ws, profile));
                host1.Mount(shell1);
                await ui.WaitUntilAsync(host1, () => !string.IsNullOrWhiteSpace(shell1.WorkspaceFolderPath) && !shell1.IsBusy);
                await ui.DrainUiAsync(host1, shell1);

                var keepTab = await OpenFileInActiveGroupAsync(ui, host1, shell1, keep);
                shell1.SplitTabNestedOnUi(keepTab, LayoutDropEdge.Right, move: false);
                await ui.DrainUiAsync(host1, shell1);
                var dupKeep = shell1.ActiveTab!;
                _ = await OpenFileInActiveGroupAsync(ui, host1, shell1, deleted);
                Assert.Equal(DocumentReleaseStatus.StillLeased, shell1.CloseTabNestedOnUi(dupKeep));
                await ui.DrainUiAsync(host1, shell1);

                Assert.Equal(2, shell1.TabCount);
                Assert.Equal(2, shell1.GroupCount);

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Delete Deleted.cs from disk before Session 2.
            File.Delete(deleted);
            Assert.False(File.Exists(deleted));

            // Session 2: Deleted.cs is skipped, empty split collapses to 1 group, Keep.cs opens cleanly.
            using (var host2 = new ArcTestHost(1280, 800))
            {
                var shell2 = new Workbench(CreateOptions(ws, profile));
                host2.Mount(shell2);
                await ui.WaitUntilAsync(host2, () =>
                    shell2.TabCount == 1 &&
                    !shell2.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(host2, shell2);

                Assert.Equal(1, shell2.GroupCount);
                Assert.NotNull(shell2.ActiveDocument);
                Assert.Equal(Path.GetFullPath(keep), Path.GetFullPath(shell2.ActiveDocument!.Path));
                Assert.Null(shell2.FindOpenSessionByUri(CanonicalUri(deleted)));
                Assert.Null(shell2.LastError);
                Assert.Empty(host2.Diagnostics);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Delete Keep.cs too before Session 3 -> startup succeeds with 0 tabs and Welcome visible!
            File.Delete(keep);
            Assert.False(File.Exists(keep));

            using (var host3 = new ArcTestHost(1280, 800))
            {
                var shell3 = new Workbench(CreateOptions(ws, profile));
                host3.Mount(shell3);
                await ui.WaitUntilAsync(host3, () =>
                    !string.IsNullOrWhiteSpace(shell3.WorkspaceFolderPath) &&
                    !shell3.IsBusy &&
                    !shell3.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(host3, shell3);

                Assert.Equal(0, shell3.TabCount);
                Assert.Equal(1, shell3.GroupCount);
                Assert.Null(shell3.LastError);
                Assert.Empty(host3.Diagnostics);

                host3.Dispose();
                await shell3.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 5. Welcome tab coexistence, explicit single-file CLI startup, and
    //    empty-window startup isolation.
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_WelcomeTabCoexistence_SingleFileStartup_AndEmptyWindowIsolation() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profile = CreateDirectory("profile-welcome-cli");
            var ws = CreateDirectory("ws-welcome-cli");
            var appFile = WriteWorkspaceFile(ws, "App.cs", "class App {}\n");
            var singleFile = WriteWorkspaceFile(ws, "Single.cs", "class Single {}\n");

            // Session 1: open App.cs and explicitly activate Welcome tab before closing.
            using (var host1 = new ArcTestHost(1280, 800))
            {
                var shell1 = new Workbench(CreateOptions(ws, profile));
                host1.Mount(shell1);
                await ui.WaitUntilAsync(host1, () => !string.IsNullOrWhiteSpace(shell1.WorkspaceFolderPath) && !shell1.IsBusy);
                await ui.DrainUiAsync(host1, shell1);

                _ = await OpenFileInActiveGroupAsync(ui, host1, shell1, appFile);
                shell1.OpenWelcomeTabOnUi();
                await ui.DrainUiAsync(host1, shell1);
                Assert.True(shell1.WelcomeTabActiveState.Peek());

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 2: reopen workspace -> App.cs is restored and active (NOT clobbered by Welcome),
            // and explicitly opening Welcome afterwards coexists cleanly with App.cs.
            using (var host2 = new ArcTestHost(1280, 800))
            {
                var shell2 = new Workbench(CreateOptions(ws, profile));
                host2.Mount(shell2);
                await ui.WaitUntilAsync(host2, () =>
                    shell2.TabCount == 1 &&
                    !shell2.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(host2, shell2);

                Assert.False(shell2.WelcomeTabActiveState.Peek());
                Assert.NotNull(shell2.ActiveDocument);
                Assert.Equal(Path.GetFullPath(appFile), Path.GetFullPath(shell2.ActiveDocument!.Path));

                // Opening Welcome explicitly coexists without closing restored tabs.
                shell2.OpenWelcomeTabOnUi();
                await ui.DrainUiAsync(host2, shell2);
                Assert.True(shell2.WelcomeTabActiveState.Peek());
                Assert.Equal(1, shell2.TabCount);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 3: Empty window (StartEmptyWindow = true) must NOT restore ws's tabs
            // and closing it must NOT overwrite ws's persisted recovery snapshot!
            using (var hostEmpty = new ArcTestHost(1280, 800))
            {
                var emptyShell = new Workbench(CreateOptions(initialPath: null, profile, startEmptyWindow: true));
                hostEmpty.Mount(emptyShell);
                await ui.DrainUiAsync(hostEmpty, emptyShell);

                Assert.Equal(0, emptyShell.TabCount);
                Assert.Null(emptyShell.WorkspaceFolderPath);
                Assert.True(emptyShell.ShowWelcomeOnStartup);

                hostEmpty.Dispose();
                await emptyShell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Verify ws's snapshot survived empty-window open/close intact!
            using (var hostVerify = new ArcTestHost(1280, 800))
            {
                var verifyShell = new Workbench(CreateOptions(ws, profile));
                hostVerify.Mount(verifyShell);
                await ui.WaitUntilAsync(hostVerify, () =>
                    verifyShell.TabCount == 1 &&
                    !verifyShell.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(hostVerify, verifyShell);

                Assert.Equal(Path.GetFullPath(appFile), Path.GetFullPath(verifyShell.ActiveDocument!.Path));

                hostVerify.Dispose();
                await verifyShell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 4: Explicit single-file CLI startup (InitialPath = Single.cs) must open Single.cs
            // without being clobbered by App.cs from workspace recovery!
            using (var hostSingle = new ArcTestHost(1280, 800))
            {
                var singleShell = new Workbench(CreateOptions(singleFile, profile));
                hostSingle.Mount(singleShell);
                await ui.WaitUntilAsync(hostSingle, () =>
                    singleShell.ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(singleFile)) &&
                    !singleShell.IsBusy);
                await ui.DrainUiAsync(hostSingle, singleShell);

                Assert.Equal(1, singleShell.TabCount);
                Assert.Equal(Path.GetFullPath(singleFile), Path.GetFullPath(singleShell.ActiveDocument!.Path));
                Assert.Null(singleShell.FindOpenSessionByUri(CanonicalUri(appFile)));

                hostSingle.Dispose();
                await singleShell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 6. Debounced persistence on tab/layout mutations survives hard exit
    //    (even if teardown flush never runs).
    // -------------------------------------------------------------------------

    [Fact]
    public Task Issue78_DebouncedLayoutPersistence_SurvivesAbruptExitWithoutManualFlush() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profile = CreateDirectory("profile-debounced");
            var ws = CreateDirectory("ws-debounced");
            var first = WriteWorkspaceFile(ws, "First.cs", "class First {}\n");
            var second = WriteWorkspaceFile(ws, "Second.cs", "class Second {}\n");

            var fakeTime = new DeterministicTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

            // Session 1: open and split tabs, let debounced timer fire, then detach recovery abruptly
            // (simulating crash where teardown flush does not run).
            using (var host1 = new ArcTestHost(1280, 800))
            {
                var shell1 = new Workbench(CreateOptions(ws, profile));
                shell1.SetRecoveryTimeProviderForTesting(fakeTime);
                host1.Mount(shell1);
                await ui.WaitUntilAsync(host1, () => !string.IsNullOrWhiteSpace(shell1.WorkspaceFolderPath) && !shell1.IsBusy);
                await ui.DrainUiAsync(host1, shell1);

                var tab1 = await OpenFileInActiveGroupAsync(ui, host1, shell1, first);
                shell1.SplitTabNestedOnUi(tab1, LayoutDropEdge.Right, move: false);
                await ui.DrainUiAsync(host1, shell1);
                var dup1 = shell1.ActiveTab!;
                _ = await OpenFileInActiveGroupAsync(ui, host1, shell1, second);
                Assert.Equal(DocumentReleaseStatus.StillLeased, shell1.CloseTabNestedOnUi(dup1));
                await ui.DrainUiAsync(host1, shell1);

                // Advance past the 750ms layout debounce window and wait for background layout save.
                fakeTime.Advance(TimeSpan.FromMilliseconds(900));
                await ui.PumpWhileWaitingAsync(host1, shell1.WaitForAllRecoverySavesAsync());

                Assert.True(File.Exists(shell1.RecoveryStore.GetManifestPath(shell1.RecoveryWorkspaceId)));

                // Simulate abrupt termination (skip teardown snapshot flush by detaching recovery first).
                shell1.DetachLayoutTreeAndRecoveryOnTeardown();
                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 2: reopen workspace -> debounced layout snapshot restores both tabs and split!
            using (var host2 = new ArcTestHost(1280, 800))
            {
                var shell2 = new Workbench(CreateOptions(ws, profile));
                host2.Mount(shell2);
                await ui.WaitUntilAsync(host2, () =>
                    shell2.TabCount == 2 &&
                    shell2.GroupCount == 2 &&
                    !shell2.IsWorkspaceAutoRestoreInFlight);
                await ui.DrainUiAsync(host2, shell2);

                Assert.NotNull(shell2.FindOpenSessionByUri(CanonicalUri(first)));
                Assert.NotNull(shell2.FindOpenSessionByUri(CanonicalUri(second)));
                Assert.Equal(Path.GetFullPath(second), Path.GetFullPath(shell2.ActiveDocument!.Path));
                Assert.Empty(host2.Diagnostics);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // Single UI thread test harness
    // -------------------------------------------------------------------------

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var bodyTask = body(ui);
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
            Name = "AwA.Code.Issue78.UiTest",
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

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, int timeoutMs = 5000)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!predicate() && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            Assert.True(predicate(), $"Condition did not become true within {timeoutMs}ms.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 5000)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            return await task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(100, deadline - Environment.TickCount64)));
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, int timeoutMs = 5000)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            await task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(100, deadline - Environment.TickCount64)));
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

    private sealed class DeterministicTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private sealed class FakeTimer(DeterministicTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? DueAtUtc;
            public TimeSpan Period = Timeout.InfiniteTimeSpan;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.sync)
                {
                    if (Disposed)
                        return false;

                    Period = period;
                    DueAtUtc = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : owner.nowUtc + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner.sync)
                {
                    Disposed = true;
                    DueAtUtc = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly Lock sync = new();
        private readonly List<FakeTimer> timers = [];
        private DateTimeOffset nowUtc = startUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (sync)
                return nowUtc;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (sync)
            {
                timers.Add(timer);
                timer.Change(dueTime, period);
            }
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));

            DateTimeOffset target;
            lock (sync)
                target = nowUtc + delta;

            while (true)
            {
                FakeTimer? nextDue = null;
                DateTimeOffset nextTime = DateTimeOffset.MaxValue;

                lock (sync)
                {
                    foreach (var t in timers)
                    {
                        if (!t.Disposed && t.DueAtUtc.HasValue && t.DueAtUtc.Value <= target && t.DueAtUtc.Value < nextTime)
                        {
                            nextTime = t.DueAtUtc.Value;
                            nextDue = t;
                        }
                    }

                    if (nextDue is null)
                    {
                        nowUtc = target;
                        return;
                    }

                    nowUtc = nextTime;
                    nextDue.DueAtUtc = nextDue.Period == Timeout.InfiniteTimeSpan
                        ? null
                        : nextTime + nextDue.Period;
                }

                nextDue.Callback(nextDue.State);
            }
        }
    }
}
