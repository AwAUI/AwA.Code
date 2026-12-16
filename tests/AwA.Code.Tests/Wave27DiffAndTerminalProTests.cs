using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave27DiffAndTerminalProTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Pure GitHunkPatchBuilder Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void GitHunkPatchBuilder_ComputeHunks_HandlesMultiHunkInsertDeleteModifyAndCrLf()
    {
        // Multi-hunk: modify line 2 (expanding to 2 lines), delete line 6, insert after line 9.
        var orig = "L1\nL2\nL3\nL4\nL5\nL6\nL7\nL8\nL9\nL10\n";
        var mod = "L1\nL2a\nL2b\nL3\nL4\nL5\nL7\nL8\nL9\nINS1\nINS2\nL10\n";

        var hunks = GitHunkPatchBuilder.ComputeHunks(orig, mod);
        Assert.Equal(3, hunks.Count);

        // Hunk 0: modification at line 2 -> lines 2..3
        Assert.Equal(0, hunks[0].Index);
        Assert.Equal(2, hunks[0].OriginalStartLine);
        Assert.Equal(1, hunks[0].OriginalLineCount);
        Assert.Equal(2, hunks[0].ModifiedStartLine);
        Assert.Equal(2, hunks[0].ModifiedLineCount);
        Assert.Equal(["L2"], hunks[0].RemovedLines);
        Assert.Equal(["L2a", "L2b"], hunks[0].AddedLines);

        // Hunk 1: pure deletion of L6 (orig line 6, anchor mod line 6 = L5)
        Assert.Equal(1, hunks[1].Index);
        Assert.Equal(6, hunks[1].OriginalStartLine);
        Assert.Equal(1, hunks[1].OriginalLineCount);
        Assert.Equal(6, hunks[1].ModifiedStartLine);
        Assert.Equal(0, hunks[1].ModifiedLineCount);
        Assert.Equal(["L6"], hunks[1].RemovedLines);
        Assert.Empty(hunks[1].AddedLines);

        // Hunk 2: pure insertion after L9 (orig anchor 9, mod lines 10..11)
        Assert.Equal(2, hunks[2].Index);
        Assert.Equal(9, hunks[2].OriginalStartLine);
        Assert.Equal(0, hunks[2].OriginalLineCount);
        Assert.Equal(10, hunks[2].ModifiedStartLine);
        Assert.Equal(2, hunks[2].ModifiedLineCount);
        Assert.Empty(hunks[2].RemovedLines);
        Assert.Equal(["INS1", "INS2"], hunks[2].AddedLines);

        // BuildUnifiedPatch uses exact standalone anchors for forward & reverse patches.
        var forwardInsPatch = GitHunkPatchBuilder.BuildUnifiedPatch(@"src\Demo.cs", hunks[2], reverse: false);
        Assert.Contains("diff --git a/src/Demo.cs b/src/Demo.cs\n", forwardInsPatch, StringComparison.Ordinal);
        Assert.Contains("@@ -9,0 +10,2 @@\n+INS1\n+INS2\n", forwardInsPatch, StringComparison.Ordinal);

        var reverseInsPatch = GitHunkPatchBuilder.BuildUnifiedPatch("src/Demo.cs", hunks[2], reverse: true);
        Assert.Contains("@@ -10,2 +9,0 @@\n-INS1\n-INS2\n", reverseInsPatch, StringComparison.Ordinal);

        // Pure insertion into empty file -> @@ -0,0 +1,2 @@
        var emptyToTwo = GitHunkPatchBuilder.ComputeHunks("", "alpha\nbeta\n");
        var insHunk = Assert.Single(emptyToTwo);
        Assert.Equal(0, insHunk.OriginalStartLine);
        Assert.Equal(0, insHunk.OriginalLineCount);
        Assert.Equal(1, insHunk.ModifiedStartLine);
        Assert.Equal(2, insHunk.ModifiedLineCount);
        Assert.Contains("@@ -0,0 +1,2 @@\n+alpha\n+beta\n", GitHunkPatchBuilder.BuildUnifiedPatch("new.txt", insHunk), StringComparison.Ordinal);

        // Pure deletion of entire file -> @@ -1,2 +0,0 @@
        var twoToEmpty = GitHunkPatchBuilder.ComputeHunks("alpha\nbeta\n", "");
        var delHunk = Assert.Single(twoToEmpty);
        Assert.Equal(1, delHunk.OriginalStartLine);
        Assert.Equal(2, delHunk.OriginalLineCount);
        Assert.Equal(0, delHunk.ModifiedStartLine);
        Assert.Equal(0, delHunk.ModifiedLineCount);
        Assert.Contains("@@ -1,2 +0,0 @@\n-alpha\n-beta\n", GitHunkPatchBuilder.BuildUnifiedPatch("old.txt", delHunk), StringComparison.Ordinal);
        Assert.Equal("alpha\nbeta\n", GitHunkPatchBuilder.ApplyRevertHunkToText("", delHunk));

        // CRLF preservation in ComputeHunks & ApplyRevertHunkToText
        var origCrLf = "one\r\ntwo\r\nthree\r\nfour\r\nfive\r\n";
        var modCrLf = "one\r\ntwo-edited\r\nthree\r\nfour-edited\r\nfive\r\n";
        var crlfHunks = GitHunkPatchBuilder.ComputeHunks(origCrLf, modCrLf);
        Assert.Equal(2, crlfHunks.Count);
        Assert.True(crlfHunks[0].UseCrLf);
        Assert.Equal("one\r\ntwo-edited\r\nthree\r\nfour\r\nfive\r\n", GitHunkPatchBuilder.ApplyRevertHunkToText(modCrLf, crlfHunks[1]));
        Assert.Equal("one\r\ntwo\r\nthree\r\nfour-edited\r\nfive\r\n", GitHunkPatchBuilder.ApplyRevertHunkToText(modCrLf, crlfHunks[0]));
    }

    // -------------------------------------------------------------------------
    // 2. Real Git Repository Per-Hunk Stage / Unstage / Revert E2E
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GitRepositoryService_RealRepo_PerHunkStageUnstageRevert_E2E()
    {
        var repoRoot = InitTempRepo("main");
        var initial = string.Join('\n',
        [
            "line 1",
            "line 2",
            "line 3",
            "line 4",
            "line 5",
            "line 6",
            "line 7",
            "line 8",
            "line 9",
            "line 10",
            "",
        ]);
        var filePath = WriteRepoFile(repoRoot, "src/App.cs", initial);
        RunGitRaw(repoRoot, "add", "src/App.cs");
        RunGitRaw(repoRoot, "commit", "-m", "initial commit");

        // Create 2 distinct hunks; hunk 0 expands line 2 into 2 lines (+1 shift), hunk 1 modifies line 9.
        var modified = string.Join('\n',
        [
            "line 1",
            "line 2 alpha",
            "line 2 beta",
            "line 3",
            "line 4",
            "line 5",
            "line 6",
            "line 7",
            "line 8",
            "line 9 CHANGED",
            "line 10",
            "",
        ]);
        WriteRepoFile(repoRoot, "src/App.cs", modified);

        var git = new GitRepositoryService();
        var hunks = GitHunkPatchBuilder.ComputeHunks(initial, modified);
        Assert.Equal(2, hunks.Count);

        // 1) Stage ONLY hunk 0 -> index contains hunk 0, working tree still retains hunk 1 unstaged.
        var stageRes = await git.StageHunkAsync(repoRoot, "src/App.cs", hunks[0]);
        Assert.True(stageRes.Succeeded, stageRes.ErrorMessage);
        Assert.NotNull(stageRes.UpdatedSnapshot);
        Assert.Single(stageRes.UpdatedSnapshot!.StagedChanges);
        Assert.Single(stageRes.UpdatedSnapshot.WorkingTreeChanges);

        var indexAfterStage0 = await git.ReadIndexFileAsync(repoRoot, "src/App.cs");
        Assert.True(indexAfterStage0.Exists);
        Assert.Contains("line 2 alpha\nline 2 beta\n", indexAfterStage0.Text, StringComparison.Ordinal);
        Assert.Contains("line 9\n", indexAfterStage0.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("line 9 CHANGED", indexAfterStage0.Text, StringComparison.Ordinal);

        // 2) Unstage hunk 0 -> index returns cleanly to HEAD!
        var stagedHunks = GitHunkPatchBuilder.ComputeHunks(initial, indexAfterStage0.Text);
        var stagedHunk0 = Assert.Single(stagedHunks);
        var unstageRes = await git.UnstageHunkAsync(repoRoot, "src/App.cs", stagedHunk0);
        Assert.True(unstageRes.Succeeded, unstageRes.ErrorMessage);
        Assert.Empty(unstageRes.UpdatedSnapshot!.StagedChanges);
        Assert.Single(unstageRes.UpdatedSnapshot.WorkingTreeChanges);
        Assert.Equal(initial, (await git.ReadIndexFileAsync(repoRoot, "src/App.cs")).Text);

        // 3) Stage ALL, then unstage ONLY hunk 1 (testing shifted-line reverse patch!)
        Assert.True((await git.StageAsync(repoRoot, ["src/App.cs"])).Succeeded);
        var allStagedHunks = GitHunkPatchBuilder.ComputeHunks(initial, modified);
        var unstageHunk1Res = await git.UnstageHunkAsync(repoRoot, "src/App.cs", allStagedHunks[1]);
        Assert.True(unstageHunk1Res.Succeeded, unstageHunk1Res.ErrorMessage);
        var indexAfterUnstage1 = await git.ReadIndexFileAsync(repoRoot, "src/App.cs");
        Assert.Contains("line 2 alpha\nline 2 beta\n", indexAfterUnstage1.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("line 9 CHANGED", indexAfterUnstage1.Text, StringComparison.Ordinal);

        // Unstage remaining hunk so index matches HEAD again.
        Assert.True((await git.UnstageAsync(repoRoot, ["src/App.cs"])).Succeeded);

        // 4) Revert ONLY hunk 1 on working tree -> hunk 0 preserved, hunk 1 restored to "line 9"!
        var revertRes = await git.RevertHunkAsync(repoRoot, "src/App.cs", hunks[1]);
        Assert.True(revertRes.Succeeded, revertRes.ErrorMessage);
        var diskAfterRevert = File.ReadAllText(filePath);
        Assert.Contains("line 2 alpha\nline 2 beta\n", diskAfterRevert, StringComparison.Ordinal);
        Assert.Contains("line 9\n", diskAfterRevert, StringComparison.Ordinal);
        Assert.DoesNotContain("line 9 CHANGED", diskAfterRevert, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 3. Editable DiffEditor + HideUnchangedRegions + Save + Per-Hunk Toolbar
    // -------------------------------------------------------------------------

    [Fact]
    public Task WorkbenchDiffEditor_EditableWorkingTree_HideUnchangedRegions_SaveAndPerHunkActions() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var baseLines = new string[20];
            for (int i = 0; i < baseLines.Length; i++)
                baseLines[i] = $"var value{i + 1} = {i + 1};";
            var originalText = string.Join('\n', baseLines) + "\n";

            var filePath = WriteRepoFile(repoRoot, "Service.cs", originalText);
            RunGitRaw(repoRoot, "add", "Service.cs");
            RunGitRaw(repoRoot, "commit", "-m", "base 20 lines");

            // Modify line 2 and line 18 (two well-separated hunks so HideUnchangedRegions has unchanged context).
            var modLines = (string[])baseLines.Clone();
            modLines[1] = "var value2 = 200;";
            modLines[17] = "var value18 = 1800;";
            var modifiedText = string.Join('\n', modLines) + "\n";
            WriteRepoFile(repoRoot, "Service.cs", modifiedText);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            _ = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // 1) Open working-tree diff on clean open document -> editable (IsReadOnly == false)!
            var wtDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitWorkingTreeDiffAsync("Service.cs"));
            Assert.NotNull(wtDiff);
            Assert.Equal(GitDiffKind.WorkingTree, wtDiff!.Kind);
            Assert.False(wtDiff.IsReadOnly);
            await ui.DrainUiAsync(host, shell);

            var diffView = Assert.Single(host.FindAllBySlot("git-diff-view"));
            Assert.Equal("false", diffView.GetAttribute("data-diff-readonly"));
            Assert.Equal("false", diffView.GetAttribute("data-diff-hide-unchanged"));
            Assert.Single(host.FindAllBySlot("git-diff-editable-badge"));
            Assert.Single(host.FindAllBySlot("git-diff-stage-hunk"));
            Assert.Single(host.FindAllBySlot("git-diff-revert-hunk"));
            Assert.Empty(host.FindAllBySlot("git-diff-save"));

            // 2) Toggle HideUnchangedRegions via toolbar button.
            var hideBtn = Assert.Single(host.FindAllBySlot("git-diff-hide-unchanged"));
            host.Click(hideBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.GitDiffHideUnchangedRegions);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("git-diff-view")).GetAttribute("data-diff-hide-unchanged"));

            host.Click(Assert.Single(host.FindAllBySlot("git-diff-hide-unchanged")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.GitDiffHideUnchangedRegions);

            // 3) Simulate editing the right-hand pane via OnGitDiffModifiedTextChangedOnUi -> dirty + save button appears.
            modLines[1] = "var value2 = 222;";
            var editedInDiff = string.Join('\n', modLines) + "\n";
            shell.OnGitDiffModifiedTextChangedOnUi(editedInDiff);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsGitDiffDirty);
            Assert.Equal(editedInDiff, shell.ActiveGitDiff!.RightText);
            Assert.Single(host.FindAllBySlot("git-diff-save"));

            // 4) SaveActiveGitDiffAsync -> writes disk, clears gitDiffDirty, hides Save button.
            var saveRes = await ui.PumpWhileWaitingAsync(host, shell.SaveActiveGitDiffAsync());
            Assert.True(saveRes.Succeeded, saveRes.Message);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsGitDiffDirty);
            Assert.Equal(editedInDiff, File.ReadAllText(filePath));
            Assert.Empty(host.FindAllBySlot("git-diff-save"));

            // 5) Per-hunk Stage hunk 0 -> hunk 0 staged into index, hunk 1 remains in working-tree diff!
            var stageHunkRes = await ui.PumpWhileWaitingAsync(host, shell.StageActiveGitDiffHunkAsync(0));
            Assert.True(stageHunkRes.Succeeded, stageHunkRes.Message);
            await ui.DrainUiAsync(host, shell);

            Assert.Single(shell.GitStatus.StagedChanges);
            Assert.Single(shell.GitStatus.WorkingTreeChanges);
            Assert.NotNull(shell.ActiveGitDiff);
            var remainingWtHunks = GitHunkPatchBuilder.ComputeHunks(shell.ActiveGitDiff!.LeftText, shell.ActiveGitDiff.RightText);
            var onlyRemainingWt = Assert.Single(remainingWtHunks);
            Assert.Equal(18, onlyRemainingWt.OriginalStartLine);

            // 6) Open Staged diff -> read-only with git-diff-unstage-hunk -> unstage hunk 0 closes diff cleanly!
            var stagedDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitStagedDiffAsync("Service.cs"));
            Assert.NotNull(stagedDiff);
            Assert.True(stagedDiff!.IsReadOnly);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("git-diff-unstage-hunk"));

            var unstageHunkRes = await ui.PumpWhileWaitingAsync(host, shell.UnstageActiveGitDiffHunkAsync(0));
            Assert.True(unstageHunkRes.Succeeded, unstageHunkRes.Message);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.Null(shell.ActiveGitDiff);

            // 7) Re-open WorkingTree diff & Revert hunk 1 -> hunk 0 ("222") preserved, hunk 1 restored to "18"!
            wtDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitWorkingTreeDiffAsync("Service.cs"));
            Assert.NotNull(wtDiff);
            var revertHunkRes = await ui.PumpWhileWaitingAsync(host, shell.RevertActiveGitDiffHunkAsync(1));
            Assert.True(revertHunkRes.Succeeded, revertHunkRes.Message);
            await ui.DrainUiAsync(host, shell);

            var diskAfterRevert = File.ReadAllText(filePath);
            Assert.Contains("var value2 = 222;", diskAfterRevert, StringComparison.Ordinal);
            Assert.Contains("var value18 = 18;", diskAfterRevert, StringComparison.Ordinal);
            Assert.DoesNotContain("var value18 = 1800;", diskAfterRevert, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Split Terminal + Inline Rename + Right-Click Context Menu
    // -------------------------------------------------------------------------

    [Fact]
    public Task WorkbenchTerminal_SplitPanes_InlineRename_ContextMenu_AndZeroLeakedSessions() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-wave27-term-");
            var filePath = WriteRepoFile(dir.FullName, "Program.cs", "Console.WriteLine(42);\n");

            var createdFakes = new ConcurrentBag<FakeTerminalSession>();
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                var fake = new FakeTerminalSession(opts);
                createdFakes.Add(fake);
                return fake;
            });

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            // Header has split button right beside '+'.
            Assert.Single(host.FindAllBySlot("terminal-action-new"));
            Assert.Single(host.FindAllBySlot("terminal-split"));

            // Create 1st terminal -> single pane, no terminal-split-row.
            var term1 = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("arc-terminal"));
            Assert.Empty(host.FindAllBySlot("terminal-split-row"));

            // 1) SplitActiveTerminalAsync -> 2 side-by-side arc-terminal panes in terminal-split-row!
            var term2 = await shell.SplitActiveTerminalAsync();
            Assert.NotNull(term2);
            await ui.DrainUiAsync(host, shell);

            var splitRow = Assert.Single(host.FindAllBySlot("terminal-split-row"));
            Assert.Equal("2", splitRow.GetAttribute("data-pane-count"));
            Assert.Equal(2, host.FindAllBySlot("arc-terminal").Count);
            Assert.Equal(2, host.FindAllBySlot("terminal-split-pane").Count);
            Assert.Equal(term2, shell.ActiveTerminalId);

            // Verify active pane highlight & same working directory.
            var pane1El = host.FindAllBySlot("terminal-split-pane").Single(e => e.GetAttribute("data-terminal-id") == term1);
            var pane2El = host.FindAllBySlot("terminal-split-pane").Single(e => e.GetAttribute("data-terminal-id") == term2);
            Assert.Equal("false", pane1El.GetAttribute("data-active"));
            Assert.Equal("true", pane2El.GetAttribute("data-active"));
            Assert.Equal(
                shell.TerminalSessions.Single(s => s.TerminalId == term1).WorkingDirectory,
                shell.TerminalSessions.Single(s => s.TerminalId == term2).WorkingDirectory);

            // 2) Switch focus back to pane 1 by clicking its viewport.
            var viewport1 = host.FindAllBySlot("terminal-viewport").Single(e => e.GetAttribute("data-terminal-id") == term1);
            host.Click(viewport1);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(term1, shell.ActiveTerminalId);
            Assert.Equal("true", host.FindAllBySlot("terminal-split-pane").Single(e => e.GetAttribute("data-terminal-id") == term1).GetAttribute("data-active"));

            // 3) RenameTerminalOnUi pins custom title against OSC overwrites.
            shell.RenameTerminalOnUi(term1, "Build Server");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Build Server", shell.TerminalSessions.Single(s => s.TerminalId == term1).Title);
            var fake1 = createdFakes.Single(f => f.TerminalId == term1);
            fake1.EmitOutput("\x1b]0;osc-should-not-override\x07HELLO_COPY_LINE\r\n");
            await ui.WaitUntilAsync(host, () => shell.CaptureTerminalText(term1).Contains("HELLO_COPY_LINE", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Build Server", shell.TerminalSessions.Single(s => s.TerminalId == term1).Title);

            // 4) Right-click pane 1 viewport -> opens terminal-context-menu with all VS Code menu items!
            var pane1Rect = host.FindAllBySlot("terminal-viewport")
                .Single(e => e.GetAttribute("data-terminal-id") == term1)
                .GetBoundingClientRect();
            host.PointerDown(pane1Rect.Center, PointerButtons.Right);
            host.PointerUp(pane1Rect.Center, PointerButtons.Right);
            await ui.DrainUiAsync(host, shell);

            var ctxMenu = Assert.Single(host.FindAllBySlot("terminal-context-menu"));
            Assert.Equal(term1, ctxMenu.GetAttribute("data-terminal-id"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-copy"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-paste"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-select-all"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-split"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-rename"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-clear"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-find"));
            Assert.Single(host.FindAllBySlot("terminal-ctx-kill"));

            // 4a) Copy via context menu captures active output line into LastCopiedClipboardText and closes menu.
            host.Click(Assert.Single(host.FindAllBySlot("terminal-ctx-copy")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("terminal-context-menu"));
            Assert.Contains("HELLO_COPY_LINE", shell.LastCopiedClipboardText ?? string.Empty, StringComparison.Ordinal);

            // 4b) Clear via context menu wipes screen buffer.
            shell.OpenTerminalContextMenuOnUi(term1, pane1Rect.Center);
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("terminal-ctx-clear")));
            await ui.DrainUiAsync(host, shell);
            Assert.DoesNotContain("HELLO_COPY_LINE", shell.CaptureTerminalText(term1), StringComparison.Ordinal);

            // 4c) Rename via context menu opens inline rename input & commits new title.
            shell.OpenTerminalContextMenuOnUi(term1, pane1Rect.Center);
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("terminal-ctx-rename")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(term1, shell.RenamingTerminalId);
            Assert.Single(host.FindAllBySlot("terminal-rename-input"));
            shell.SetRenamingTerminalDraftOnUi("API Watch");
            shell.CommitRenameTerminalOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.RenamingTerminalId);
            Assert.Equal("API Watch", shell.TerminalSessions.Single(s => s.TerminalId == term1).Title);

            // 4d) Split via context menu creates 3rd pane in the same split group; cap at 4 panes.
            shell.OpenTerminalContextMenuOnUi(term1, pane1Rect.Center);
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("terminal-ctx-split")));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 3);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("3", Assert.Single(host.FindAllBySlot("terminal-split-row")).GetAttribute("data-pane-count"));

            var term4 = await shell.SplitActiveTerminalAsync();
            Assert.NotNull(term4);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("4", Assert.Single(host.FindAllBySlot("terminal-split-row")).GetAttribute("data-pane-count"));

            // 5th split in the same group is safely capped at 4 panes.
            Assert.Null(await shell.SplitActiveTerminalAsync());

            // 4e) Opening context menu and pressing Escape closes it cleanly.
            shell.OpenTerminalContextMenuOnUi(term4!, pane1Rect.Center);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("terminal-context-menu"));
            var menuEl = Assert.Single(host.FindAllBySlot("terminal-context-menu"));
            menuEl.Focus();
            host.KeyDown(menuEl, PhysicalKey.Escape, "Escape");
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("terminal-context-menu"));

            // 4f) Kill via context menu disposes target pane and activates adjacent sibling pane in the split group!
            shell.OpenTerminalContextMenuOnUi(term4!, pane1Rect.Center);
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("terminal-ctx-kill")));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count == 3);
            await ui.DrainUiAsync(host, shell);
            Assert.True(createdFakes.Single(f => f.TerminalId == term4).IsDisposed);
            Assert.NotNull(shell.ActiveTerminalId);
            Assert.Equal("3", Assert.Single(host.FindAllBySlot("terminal-split-row")).GetAttribute("data-pane-count"));

            // Close down to 1 pane -> split row collapses back to single-pane viewport!
            foreach (var s in shell.TerminalSessions.Where(s => s.TerminalId != term1).ToArray())
            {
                Assert.True(await shell.CloseTerminalAsync(s.TerminalId));
            }
            await ui.DrainUiAsync(host, shell);
            Assert.Single(shell.TerminalSessions);
            Assert.Equal(term1, shell.ActiveTerminalId);
            Assert.Empty(host.FindAllBySlot("terminal-split-row"));
            Assert.Single(host.FindAllBySlot("arc-terminal"));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.All(createdFakes, f => Assert.True(f.IsDisposed));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-wave27-")
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private string InitTempRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory();
        RunGitRaw(dir.FullName, "init", "-b", initialBranch);
        RunGitRaw(dir.FullName, "config", "user.name", "AwA Test");
        RunGitRaw(dir.FullName, "config", "user.email", "test@awacode.local");
        RunGitRaw(dir.FullName, "config", "commit.gpgsign", "false");
        RunGitRaw(dir.FullName, "config", "tag.gpgsign", "false");
        return dir.FullName;
    }

    private static string WriteRepoFile(string repoRoot, string relativePath, string content)
    {
        var fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    private static string RunGitRaw(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable();
        Assert.False(string.IsNullOrWhiteSpace(gitPath), "Platform git executable must be installed.");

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
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}\n{stdout}");

        return stdout;
    }

    private Workbench CreateTestWorkbench(string initialPath)
    {
        var profileDir = CreateTempDirectory("awacode-wave27-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "changes",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
            IsWorkspaceTrusted = true,
        });
    }

    public void Dispose()
    {
        for (int i = tempDirectories.Count - 1; i >= 0; i--)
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

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = new UiTestContext();
            var prevSync = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui.Dispatcher;
            try
            {
                var task = body(ui);
                while (!task.IsCompleted)
                    ui.Pump(10);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSync);
                Reactive.CurrentThreadDispatcher = prevDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave27DiffTerminalUiTest",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext
    {
        private readonly BlockingCollection<Action> queue = new();

        public UiTestContext()
        {
            Dispatcher = new QueueDispatcher(queue, Environment.CurrentManagedThreadId);
            SyncContext = new QueueSyncContext(queue);
        }

        public IDispatcher Dispatcher { get; }
        public SynchronizationContext SyncContext { get; }

        public void Pump(int maxWaitMs = 0)
        {
            if (maxWaitMs > 0 && queue.TryTake(out var first, maxWaitMs))
                first();

            while (queue.TryTake(out var work))
                work();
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 15000)
        {
            var sw = Stopwatch.StartNew();
            while (!task.IsCompleted)
            {
                if (sw.ElapsedMilliseconds > timeoutMs)
                    throw new TimeoutException("Timed out waiting for async operation on UI test thread.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
            return await task;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, TimeSpan? timeout = null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var sw = Stopwatch.StartNew();
            while (!predicate())
            {
                if (sw.Elapsed > limit)
                    throw new TimeoutException("Timed out waiting for UI predicate.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
        }

        private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
        {
            public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
            public void Post(Action action) => queue.Add(action);
        }

        private sealed class QueueSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
            public override void Send(SendOrPostCallback d, object? state) => d(state);
        }
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly ConcurrentQueue<string> written = new();
        private TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;

        public string TerminalId { get; } = options.TerminalId ?? $"fake-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "zsh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public TerminalSessionState State => state;
        public int? ExitCode => exitCode;
        public int? ProcessId { get; } = Random.Shared.Next(20000, 50000);
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsDisposed { get; private set; }
        public IReadOnlyCollection<string> WrittenText => written;

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            state = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (state == TerminalSessionState.Running)
                written.Enqueue(Encoding.UTF8.GetString(data.Span));
            return ValueTask.CompletedTask;
        }

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public void EmitOutput(string text)
        {
            if (state == TerminalSessionState.Running)
                OutputReceived?.Invoke(Encoding.UTF8.GetBytes(text));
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
            IsDisposed = true;
            state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }
}
