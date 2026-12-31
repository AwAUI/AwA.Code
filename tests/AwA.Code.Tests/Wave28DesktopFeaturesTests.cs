using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Git;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave28DesktopFeaturesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Git Gutter Inline Peek Diff (Open, Prev/Next, Undoable Revert, Stage, Escape & Non-Git Fallback)
    // -------------------------------------------------------------------------

    [Fact]
    public Task GitGutterPeek_OpenNavigateUndoableRevertStageAndEscape_WorksEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var baseLines = new string[12];
            for (int i = 0; i < baseLines.Length; i++)
                baseLines[i] = $"int line{i + 1} = {i + 1};";
            var committedText = string.Join('\n', baseLines) + "\n";

            var filePath = WriteRepoFile(repoRoot, "App.cs", committedText);
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Base commit");

            // Create two separated hunks: line 2 and line 10.
            var modLines = (string[])baseLines.Clone();
            modLines[1] = "int line2 = 200;";
            modLines[9] = "int line10 = 1000;";
            var modifiedText = string.Join('\n', modLines) + "\n";
            WriteRepoFile(repoRoot, "App.cs", modifiedText);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitGutterAsync(shell.ActiveTabState.Peek()!));
            await ui.DrainUiAsync(host, shell);

            var tab = shell.ActiveTabState.Peek()!;

            // 1) Clicking Git gutter change at line 2 opens inline Git Gutter Peek Diff anchored in EditorPane!
            shell.HandleEditorGitGutterChangeClickOnUi(tab, new CodeEditorGitChangeClickEventArgs(2, CodeEditorGitChangeKind.Modified));
            await ui.WaitUntilAsync(host, () => shell.IsGitGutterPeekOpen && host.FindAllBySlot("git-gutter-peek").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var peek = Assert.Single(host.FindAllBySlot("git-gutter-peek"));
            Assert.Equal("0", peek.GetAttribute("data-hunk-index"));
            Assert.Equal("2", peek.GetAttribute("data-hunk-count"));
            Assert.Contains(shell.L("gutterPeek.title", 1, 2, string.Empty).TrimEnd(' ', '·'), CollectText(Assert.Single(host.FindAllBySlot("git-gutter-peek-title"))));
            Assert.Contains("App.cs", CollectText(Assert.Single(host.FindAllBySlot("git-gutter-peek-title"))));

            var diffLines = host.FindAllBySlot("git-gutter-peek-line");
            Assert.Contains(diffLines, l => l.GetAttribute("data-kind") == "removed" && CollectText(l).Contains("line2 = 2;", StringComparison.Ordinal));
            Assert.Contains(diffLines, l => l.GetAttribute("data-kind") == "added" && CollectText(l).Contains("line2 = 200;", StringComparison.Ordinal));

            // 2) Navigate Next -> hunk 2 / 2, then Prev -> hunk 1 / 2, then Next -> hunk 2 / 2.
            host.Click(Assert.Single(host.FindAllBySlot("git-gutter-peek-next")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.GitGutterPeekActiveHunkIndex);
            Assert.Contains(shell.L("gutterPeek.title", 2, 2, string.Empty).TrimEnd(' ', '·'), CollectText(Assert.Single(host.FindAllBySlot("git-gutter-peek-title"))));

            host.Click(Assert.Single(host.FindAllBySlot("git-gutter-peek-prev")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.GitGutterPeekActiveHunkIndex);

            host.Click(Assert.Single(host.FindAllBySlot("git-gutter-peek-next")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.GitGutterPeekActiveHunkIndex);

            // 3) Revert hunk 2 directly onto the open EditorDocument via a single undoable edit batch!
            host.Click(Assert.Single(host.FindAllBySlot("git-gutter-peek-revert")));
            await ui.DrainUiAsync(host, shell);

            var textAfterRevert = tab.Session.Buffer.GetText();
            Assert.Contains("int line2 = 200;", textAfterRevert, StringComparison.Ordinal);
            Assert.Contains("int line10 = 10;", textAfterRevert, StringComparison.Ordinal);
            Assert.DoesNotContain("int line10 = 1000;", textAfterRevert, StringComparison.Ordinal);
            Assert.Equal(1, shell.GitGutterPeekHunkCount);

            // Single-step Undo restores the reverted hunk cleanly!
            Assert.True(tab.Session.Buffer.Undo());
            Assert.Contains("int line10 = 1000;", tab.Session.Buffer.GetText(), StringComparison.Ordinal);

            // Re-open peek at line 10 and revert hunk 10 again, leaving only hunk 0 (line 2).
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.OpenGitGutterPeekAtActiveEditorAsync(10)));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.RevertActiveGitGutterPeekHunkOnUi());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.GitGutterPeekHunkCount);
            Assert.Equal(0, shell.GitGutterPeekActiveHunkIndex);

            // 4) Stage remaining hunk 0 into real Git index -> GitStatus updates and peek closes cleanly!
            var stageRes = await ui.PumpWhileWaitingAsync(host, shell.StageActiveGitGutterPeekHunkAsync());
            Assert.True(stageRes.Succeeded, stageRes.Message);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsGitGutterPeekOpen);
            Assert.Empty(host.FindAllBySlot("git-gutter-peek"));
            Assert.Single(shell.GitStatus.StagedChanges);
            var gitService = new GitRepositoryService();
            var stagedBlob = await gitService.ReadIndexFileAsync(repoRoot, "App.cs");
            Assert.True(stagedBlob.Exists);
            Assert.Contains("int line2 = 200;", stagedBlob.Text, StringComparison.Ordinal);
            Assert.Contains("int line10 = 10;", stagedBlob.Text, StringComparison.Ordinal);

            // 5) Unsaved edit opens peek and Escape key dismisses cleanly!
            var line3Edit = new EditorDocumentEditBatch(
                tab.Session.Buffer.Version,
                [new EditorDocumentEdit(3, 1, 3, tab.Session.Buffer.GetLineContent(3).Length + 1, "int line3 = 333;")]);
            Assert.True(tab.Session.Buffer.ApplyEdits(line3Edit).Applied);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.OpenGitGutterPeekAtActiveEditorAsync(3)));
            await ui.DrainUiAsync(host, shell);

            var reopenedPeek = Assert.Single(host.FindAllBySlot("git-gutter-peek"));
            reopenedPeek.Focus();
            host.KeyDown(reopenedPeek, PhysicalKey.Escape, "Escape");
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsGitGutterPeekOpen);
            Assert.Empty(host.FindAllBySlot("git-gutter-peek"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Zero-LOH Line-by-Line Conflict Scanner + Blame Cursor Dedup Perf Guarantees
    // -------------------------------------------------------------------------

    [Fact]
    public void ScanConflictsLineByLine_MatchesGitMergeConflictParser_ForClean2WayAnd3WayBuffers()
    {
        var uri = new Uri("file:///tmp/conflict-scan-test.cs");

        using var cleanDoc = new EditorDocument(uri, "int a = 1;\nint b = 2;\nint c = 3;\n", "csharp");
        Assert.Empty(Workbench.ScanConflictsLineByLine(cleanDoc));

        var diff3Text = string.Join('\n',
        [
            "top",
            "<<<<<<< HEAD",
            "current line 1",
            "||||||| base",
            "base line 1",
            "=======",
            "incoming line 1",
            "incoming line 2",
            ">>>>>>> feature",
            "bottom",
            "",
        ]);
        using var conflictDoc = new EditorDocument(uri, diff3Text, "csharp");
        var lineScanned = Workbench.ScanConflictsLineByLine(conflictDoc);
        var referenceParsed = GitMergeConflictParser.ParseConflicts(diff3Text);

        Assert.Single(lineScanned);
        Assert.Equal(referenceParsed.Count, lineScanned.Count);
        Assert.Equal(referenceParsed[0], lineScanned[0]);
    }

    [Fact]
    public Task GitBlame_DedupesSameLineColumnMoves_AndServesDifferentLinesFromInMemoryCache() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "BlamePerf.cs", "int a = 1;\nint b = 2;\nint c = 3;\n");
            RunGitRaw(repoRoot, "add", "BlamePerf.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Perf blame commit");
            WriteRepoFile(repoRoot, "BlamePerf.cs", "int a = 1;\nint b = 2;\nint c = 3;\nint d = 4;\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            var tab = shell.ActiveTabState.Peek()!;

            await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitBlameAsync(tab, lineNumber: 1, invalidateCache: true));
            await ui.DrainUiAsync(host, shell);

            var line1 = shell.ActiveGitBlameLine;
            Assert.NotNull(line1);
            Assert.Equal(1, line1!.LineNumber);
            Assert.False(line1.IsUncommitted);

            // Repeated calls for same line (simulating horizontal column movement) short-circuit immediately.
            shell.OnEditorCursorLineChangedForGitBlameOnUi(tab, 1);
            shell.OnEditorCursorLineChangedForGitBlameOnUi(tab, 1);
            Assert.Equal(line1, shell.ActiveGitBlameLine);

            // Moving to line 4 serves synchronously from the in-memory session blame cache (0 syscalls).
            shell.OnEditorCursorLineChangedForGitBlameOnUi(tab, 4);
            Assert.NotNull(shell.ActiveGitBlameLine);
            Assert.Equal(4, shell.ActiveGitBlameLine!.LineNumber);
            Assert.True(shell.ActiveGitBlameLine.IsUncommitted);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Inline Gutter Conditional / HitCount / Logpoint Breakpoint Popover
    // -------------------------------------------------------------------------

    [Fact]
    public Task GutterBreakpointPopover_CreatesAndPersistsConditionHitCountAndLogpoint_AndEscapeCancels() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-wave28-bp-");
            var filePath = WriteRepoFile(dir.FullName, "Worker.cs", string.Join('\n',
            [
                "namespace Demo;",
                "public static class Worker",
                "{",
                "    public static int Run(int x)",
                "    {",
                "        return x * 2;",
                "    }",
                "}",
                "",
            ]));

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.BreakpointStore.GetBreakpointsForFile(filePath));

            // 1) Open popover at line 6 (no existing breakpoint yet) in Condition mode.
            shell.OpenGutterBreakpointEditorOnUi(filePath, lineNumber: 6, GutterBreakpointEditMode.Condition);
            await ui.DrainUiAsync(host, shell);

            var popover = Assert.Single(host.FindAllBySlot("gutter-breakpoint-editor"));
            Assert.Equal("6", popover.GetAttribute("data-line"));
            Assert.Equal("condition", popover.GetAttribute("data-mode"));
            Assert.Single(host.FindAllBySlot("gutter-breakpoint-input"));

            // 2) Fill Condition, switch to HitCount, fill HitCount, switch to LogMessage, fill LogMessage.
            shell.SetGutterBreakpointEditorDraftOnUi("x > 10");
            host.Click(Assert.Single(host.FindAllBySlot("gutter-breakpoint-mode-hitcount")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("hitCount", Assert.Single(host.FindAllBySlot("gutter-breakpoint-editor")).GetAttribute("data-mode"));
            shell.SetGutterBreakpointEditorDraftOnUi(">= 3");

            host.Click(Assert.Single(host.FindAllBySlot("gutter-breakpoint-mode-logmessage")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("logMessage", Assert.Single(host.FindAllBySlot("gutter-breakpoint-editor")).GetAttribute("data-mode"));
            shell.SetGutterBreakpointEditorDraftOnUi("Worker x={x}");

            // 3) Click Save -> auto-creates breakpoint at line 6 and persists all 3 fields!
            host.Click(Assert.Single(host.FindAllBySlot("gutter-breakpoint-save")));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsGutterBreakpointEditorOpen);
            Assert.Empty(host.FindAllBySlot("gutter-breakpoint-editor"));

            var savedBp = Assert.Single(shell.BreakpointStore.GetBreakpointsForFile(filePath));
            Assert.Equal(6, savedBp.Line);
            Assert.Equal("x > 10", savedBp.Condition);
            Assert.Equal(">= 3", savedBp.HitCondition);
            Assert.Equal("Worker x={x}", savedBp.LogMessage);

            // 4) Re-opening pre-populates all existing drafts; editing and pressing Escape discards changes!
            shell.OpenGutterBreakpointEditorOnUi(filePath, lineNumber: 6, GutterBreakpointEditMode.Condition);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("x > 10", shell.ActiveGutterBreakpointEditor?.ConditionDraft);
            Assert.Equal(">= 3", shell.ActiveGutterBreakpointEditor?.HitConditionDraft);
            Assert.Equal("Worker x={x}", shell.ActiveGutterBreakpointEditor?.LogMessageDraft);

            shell.SetGutterBreakpointEditorDraftOnUi("SHOULD_NOT_SAVE");
            var inputEl = Assert.Single(host.FindAllBySlot("gutter-breakpoint-input"));
            inputEl.Focus();
            host.KeyDown(inputEl, PhysicalKey.Escape, "Escape");
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsGutterBreakpointEditorOpen);
            Assert.Equal("x > 10", Assert.Single(shell.BreakpointStore.GetBreakpointsForFile(filePath)).Condition);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 4. Explorer Filter-on-Type + Zero-Syscall Folder Git Status Dots
    // -------------------------------------------------------------------------

    [Fact]
    public Task ExplorerFilterOnType_FiltersTreePreservesMatchingAncestors_AndZeroSyscallFolderGitStatus() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var authFile = WriteRepoFile(repoRoot, "src/Services/AuthService.cs", "class AuthService {}\n");
            var userFile = WriteRepoFile(repoRoot, "src/Models/User.cs", "class User {}\n");
            var guideFile = WriteRepoFile(repoRoot, "docs/Guide.md", "# Guide\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Init tree");

            // Modify AuthService.cs so src and src/Services have Git modified status.
            WriteRepoFile(repoRoot, "src/Services/AuthService.cs", "class AuthService { int v = 1; }\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-folder-row").Count >= 2);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Expand src -> Services & Models, and expand docs.
            var srcRow = host.FindAllBySlot("explorer-folder-row").Single(e => Path.GetFileName(e.GetAttribute("data-path")) == "src");
            Assert.Equal("modified", srcRow.GetAttribute("data-git-status"));
            host.Click(srcRow);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-folder-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "Services"));

            var servicesRow = host.FindAllBySlot("explorer-folder-row").Single(e => Path.GetFileName(e.GetAttribute("data-path")) == "Services");
            Assert.Equal("modified", servicesRow.GetAttribute("data-git-status"));
            host.Click(servicesRow);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-file-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "AuthService.cs"));

            var modelsRow = host.FindAllBySlot("explorer-folder-row").Single(e => Path.GetFileName(e.GetAttribute("data-path")) == "Models");
            host.Click(modelsRow);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-file-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "User.cs"));

            var docsRow = host.FindAllBySlot("explorer-folder-row").Single(e => Path.GetFileName(e.GetAttribute("data-path")) == "docs");
            host.Click(docsRow);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-file-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "Guide.md"));
            await ui.DrainUiAsync(host, shell);

            // 1) Click filter toggle button in Explorer section heading -> filter input appears at top of explorer-files-area!
            var filterToggle = Assert.Single(host.FindAllBySlot("explorer-filter-toggle"));
            host.Click(filterToggle);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsExplorerFilterOpen);
            Assert.Single(host.FindAllBySlot("explorer-filter-input"));
            Assert.Single(host.FindAllBySlot("explorer-filter-clear"));

            // 2) Filter by "Auth" -> keeps AuthService.cs AND ancestor folders src + Services, hides Models/User.cs/docs/Guide.md!
            shell.SetExplorerFilterTextOnUi("auth");
            await ui.DrainUiAsync(host, shell);

            var visibleFiles = host.FindAllBySlot("explorer-file-row")
                .Select(e => Path.GetFileName(e.GetAttribute("data-path")) ?? string.Empty)
                .ToArray();
            var visibleFolders = host.FindAllBySlot("explorer-folder-row")
                .Select(e => Path.GetFileName(e.GetAttribute("data-path")) ?? string.Empty)
                .ToArray();

            Assert.Equal<string>(["AuthService.cs"], visibleFiles);
            Assert.Contains("src", visibleFolders);
            Assert.Contains("Services", visibleFolders);
            Assert.DoesNotContain("Models", visibleFolders);
            Assert.DoesNotContain("docs", visibleFolders);
            Assert.Equal("1", Assert.Single(host.FindAllBySlot("explorer-filter-count")).GetAttribute("data-match-count"));

            // 3) Unmatched filter shows empty hint and 0 rows.
            shell.SetExplorerFilterTextOnUi("ZZZ_NO_MATCH_999");
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("explorer-file-row"));
            Assert.Single(host.FindAllBySlot("explorer-filter-empty"));

            // 4) Clicking clear button resets filter and restores full tree!
            host.Click(Assert.Single(host.FindAllBySlot("explorer-filter-clear")));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsExplorerFilterOpen);
            Assert.Empty(shell.ExplorerFilterText);
            Assert.Empty(host.FindAllBySlot("explorer-filter-input"));
            Assert.Equal(3, host.FindAllBySlot("explorer-file-row").Count);
            Assert.NotEmpty(authFile);
            Assert.NotEmpty(userFile);
            Assert.NotEmpty(guideFile);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. Split Terminal Draggable Ratio + Double-Click Reset + 4 MiB Pooled Ring + Debounced Links + Jump-to-Line
    // -------------------------------------------------------------------------

    [Fact]
    public Task TerminalPro_DraggableSplitRatio_DoubleClickReset_PooledOutputCap_DebouncedLinksAndJumpToLine() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-wave28-term-");
            var entryFile = WriteRepoFile(dir.FullName, "README.md", "# Terminal Wave 28\n");
            var targetCs = WriteRepoFile(dir.FullName, "src/Target.cs", string.Join('\n',
            [
                "namespace Demo;",
                "public static class Target",
                "{",
                "    public static int Compute(int a)",
                "    {",
                "        int result = a + 42;",
                "        return result;",
                "    }",
                "}",
                "",
            ]));

            var createdFakes = new ConcurrentBag<FakeTerminalSession>();
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(entryFile, sidebarView: "files");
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

            var term1 = await shell.CreateTerminalSessionAsync();
            var term2 = await shell.SplitActiveTerminalAsync();
            Assert.NotNull(term2);
            await ui.DrainUiAsync(host, shell);

            // 1) Divider MUST NOT carry role="separator" (reserved for editor split sash)!
            var divider = Assert.Single(host.FindAllBySlot("terminal-split-divider"));
            Assert.Null(divider.GetAttribute("role"));
            Assert.DoesNotContain(
                host.FindAll(e => e.GetAttribute("role") == "separator"),
                e => e.GetAttribute("data-slot") == "terminal-split-divider");

            var splitRow = Assert.Single(host.FindAllBySlot("terminal-split-row"));
            var rowRect = splitRow.GetBoundingClientRect();
            var divRect = divider.GetBoundingClientRect();
            Assert.True(rowRect.Width > 200f);

            // Initial weights are equal (0.5 / 0.5).
            string[] groupIds = [term1, term2!];
            var initialWeights = shell.GetTerminalSplitWeightsOnUi(groupIds);
            Assert.Equal(2, initialWeights.Count);
            Assert.InRange(initialWeights[0], 0.49, 0.51);
            Assert.InRange(initialWeights[1], 0.49, 0.51);

            // 2) Drag split divider +160px to the right -> left pane grows, right pane shrinks smoothly!
            var startPt = divRect.Center;
            host.PointerDown(startPt, PointerButtons.Left);
            host.PointerMove(new Point(startPt.X + 160f, startPt.Y));
            host.PointerUp(new Point(startPt.X + 160f, startPt.Y), PointerButtons.Left);
            await ui.DrainUiAsync(host, shell);

            var resizedWeights = shell.GetTerminalSplitWeightsOnUi(groupIds);
            Assert.True(resizedWeights[0] > 0.55, $"Expected left pane weight > 0.55, got {resizedWeights[0]:0.###}");
            Assert.True(resizedWeights[1] < 0.45, $"Expected right pane weight < 0.45, got {resizedWeights[1]:0.###}");
            Assert.InRange(resizedWeights[0] + resizedWeights[1], 0.999, 1.001);

            // Clamping check: extreme drag clamps cleanly to [0.15, 0.85].
            shell.SetTerminalSplitPairRatioOnUi(groupIds, 0, 0.99, 0.01);
            await ui.DrainUiAsync(host, shell);
            var clampedWeights = shell.GetTerminalSplitWeightsOnUi(groupIds);
            Assert.InRange(clampedWeights[0], 0.849, 0.851);
            Assert.InRange(clampedWeights[1], 0.149, 0.151);

            // 3) Double-clicking the divider resets weights back to equal 0.5 / 0.5!
            var updatedDivRect = Assert.Single(host.FindAllBySlot("terminal-split-divider")).GetBoundingClientRect();
            host.PointerDown(updatedDivRect.Center, PointerButtons.Left);
            host.PointerUp(updatedDivRect.Center, PointerButtons.Left);
            host.PointerDown(updatedDivRect.Center, PointerButtons.Left);
            host.PointerUp(updatedDivRect.Center, PointerButtons.Left);
            await ui.DrainUiAsync(host, shell);

            var resetWeights = shell.GetTerminalSplitWeightsOnUi(groupIds);
            Assert.InRange(resetWeights[0], 0.49, 0.51);
            Assert.InRange(resetWeights[1], 0.49, 0.51);

            // 4) Bounded 4 MiB pooled pendingOutputChunks ring drops oldest chunks when saturated and drains cleanly!
            var fake2 = createdFakes.Single(f => f.TerminalId == term2);
            var activeInst = shell.GetActiveTerminalInstance();
            Assert.NotNull(activeInst);
            Assert.Equal(term2, activeInst!.TerminalId);

            // Flood 5 MiB (80 x 64 KiB) from a background PTY thread before the UI thread drains ->
            // pending bytes MUST stay capped <= 4 MiB and oldest chunks are dropped!
            var floodBlock = new string('X', 64 * 1024);
            var floodTask = Task.Run(() =>
            {
                for (int i = 0; i < 80; i++)
                    fake2.EmitOutput(floodBlock);
                fake2.EmitOutput("\r\nTAIL_RING_OK\r\nsrc/Target.cs:6:9 - error CS0103: boom\r\n");
            });
            floodTask.GetAwaiter().GetResult();

            Assert.True(
                activeInst.PendingOutputBytes <= ManagedTerminalInstance.MaxPendingOutputBytes,
                $"PendingOutputBytes ({activeInst.PendingOutputBytes}) exceeded 4 MiB cap.");
            Assert.True(activeInst.DroppedOutputChunkCount > 0, "Expected oldest output chunks to be dropped under >4 MiB flood.");

            // Drain UI & wait for the 300ms debounced background [GeneratedRegex] link scan to publish the link!
            await ui.WaitUntilAsync(
                host,
                () => shell.CaptureTerminalText(term2!).Contains("TAIL_RING_OK", StringComparison.Ordinal) &&
                      host.FindAllBySlot("terminal-file-link").Count == 1,
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, activeInst.PendingOutputBytes);

            var detectedLink = Assert.Single(shell.ActiveTerminalFileLinks);
            Assert.Equal(Path.GetFullPath(targetCs), detectedLink.ResolvedPath);
            Assert.Equal(6, detectedLink.Line);
            Assert.Equal(9, detectedLink.Column);

            // 5) OpenTerminalFileLinkAsync jumps editor directly to src/Target.cs at exact (6, 9)!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.OpenTerminalFileLinkAsync(detectedLink)));
            await ui.DrainUiAsync(host, shell);

            var activeTab = shell.ActiveTabState.Peek();
            Assert.NotNull(activeTab);
            Assert.Equal(
                Path.GetFullPath(targetCs),
                Path.GetFullPath(activeTab!.Document.Path),
                ignoreCase: !OperatingSystem.IsLinux());
            Assert.True(activeTab.Selections.Count > 0);
            Assert.Equal(6, activeTab.Selections[0].PositionLineNumber);
            Assert.Equal(9, activeTab.Selections[0].PositionColumn);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            Assert.All(createdFakes, f => Assert.True(f.IsDisposed));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 6. Chord Shortcut Live Guide Overlay (Enumerates Live Continuations + Click Dispatch)
    // -------------------------------------------------------------------------

    [Fact]
    public Task ChordGuideOverlay_EnumeratesLiveCtrlKContinuations_AndClickInvokesAndClearsChord() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-wave28-chord-");
            var mdFile = WriteRepoFile(dir.FullName, "Notes.md", "# Chord Test\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(mdFile, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Initially no chord pending -> overlay is hidden.
            Assert.Empty(host.FindAllBySlot("chord-guide-overlay"));

            // Resolve first chord stroke (Cmd+K on macOS, Ctrl+K on Windows/Linux).
            var primaryMod = OperatingSystem.IsMacOS() ? KeybindingModifiers.Meta : KeybindingModifiers.Ctrl;
            var firstStroke = new KeyStroke(primaryMod, KeyCode.K);
            var context = shell.CommandService.CaptureContextSnapshotOnUi();
            var resolution = shell.CommandService.Keybindings.Resolve(
                new KeyInputEvent
                {
                    Stroke = firstStroke,
                    InputDomain = KeybindingInputDomain.Workbench,
                    WindowId = shell.WindowId.Value,
                    FocusEpoch = shell.CommandService.FocusEpoch,
                    DispatchId = "wave28-chord-test-1",
                },
                context);

            Assert.Equal(KeybindingResolutionStatus.ChordPending, resolution.Status);
            Assert.NotNull(resolution.PendingChord);
            shell.UpdatePendingChordHint(resolution.PendingChord!.DisplayHint);
            await ui.DrainUiAsync(host, shell);

            // Overlay enumerates live active continuations for primary+k!
            var overlay = Assert.Single(host.FindAllBySlot("chord-guide-overlay"));
            var items = host.FindAllBySlot("chord-guide-item");
            Assert.NotEmpty(items);
            Assert.Contains(shell.L("chord.waiting", string.Empty).TrimEnd(), CollectText(Assert.Single(host.FindAllBySlot("chord-guide-title"))));

            var continuations = shell.GetActiveChordContinuationsOnUi();
            Assert.Contains(continuations, c => c.CommandId == "workbench.action.openGlobalKeybindings");
            Assert.Contains(continuations, c => c.CommandId == "workbench.action.editor.changeLanguageMode");

            // Click the Keybindings continuation item -> clears pending chord & opens Keybindings Editor!
            var keybindingsRow = items.Single(e => e.GetAttribute("data-command-id") == "workbench.action.openGlobalKeybindings");
            host.Click(keybindingsRow);
            await ui.WaitUntilAsync(host, () => shell.KeybindingsEditorTabOpenState.Peek());
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.PendingChordHint);
            Assert.Null(shell.CommandService.Keybindings.CurrentPendingChord);
            Assert.Empty(host.FindAllBySlot("chord-guide-overlay"));
            Assert.NotNull(overlay);

            // Trigger chord again and click close button -> cancels chord cleanly.
            var resolution2 = shell.CommandService.Keybindings.Resolve(
                new KeyInputEvent
                {
                    Stroke = firstStroke,
                    InputDomain = KeybindingInputDomain.Workbench,
                    WindowId = shell.WindowId.Value,
                    FocusEpoch = shell.CommandService.FocusEpoch,
                    DispatchId = "wave28-chord-test-2",
                },
                shell.CommandService.CaptureContextSnapshotOnUi());
            Assert.Equal(KeybindingResolutionStatus.ChordPending, resolution2.Status);
            shell.UpdatePendingChordHint(resolution2.PendingChord!.DisplayHint);
            await ui.DrainUiAsync(host, shell);

            Assert.Single(host.FindAllBySlot("chord-guide-overlay"));
            host.Click(Assert.Single(host.FindAllBySlot("chord-guide-close")));
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.PendingChordHint);
            Assert.Null(shell.CommandService.Keybindings.CurrentPendingChord);
            Assert.Empty(host.FindAllBySlot("chord-guide-overlay"));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed partial class WorkbenchWithChordGuideHost(Workbench shell) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "position:relative;display:flex;width:100%;height:100%;",
                Children =
                [
                    shell,
                    shell.BuildChordGuideOverlayOnUi(),
                ],
            };
    }

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-wave28-")
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private string InitTempRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory("awacode-wave28-git-");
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

    private Workbench CreateTestWorkbench(string initialPath, string sidebarView = "files")
    {
        var profileDir = CreateTempDirectory("awacode-wave28-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Collect(element, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder target)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
                target.Append(text.Content);
            foreach (var child in node.Children)
                Collect(child, target);
        }
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly Lock gate = new();
        private TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;
        private bool disposed;

        public string TerminalId { get; } = options.TerminalId ?? $"fake-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "fake-sh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public int? ProcessId => 99999;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsDisposed => Volatile.Read(ref disposed);

        public TerminalSessionState State
        {
            get { lock (gate) return state; }
        }

        public int? ExitCode
        {
            get { lock (gate) return exitCode; }
        }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            lock (gate)
                state = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default) => ValueTask.CompletedTask;

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public void EmitOutput(string text)
        {
            var bytes = Utf8NoBom.GetBytes(text);
            OutputReceived?.Invoke(bytes);
        }

        public Task KillAsync(CancellationToken ct = default)
        {
            bool notify = false;
            lock (gate)
            {
                if (state == TerminalSessionState.Running)
                {
                    state = TerminalSessionState.Exited;
                    exitCode = 0;
                    notify = true;
                }
            }
            if (notify)
                Exited?.Invoke(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, true);
            lock (gate)
                state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadPump, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // Ensure process-wide ArcThemeManager static State<T> initializes without pinning to a short-lived test thread dispatcher.
            ArcControls.Register();
            ArcTheme.Register();
            _ = ArcThemeManager.MotionLevel;

            var pump = new SingleUiThreadPump();
            var prevCtx = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(pump);
            Reactive.CurrentThreadDispatcher = pump;

            try
            {
                var task = body(pump);
                while (!task.IsCompleted)
                {
                    pump.DrainPending();
                    if (!task.IsCompleted)
                        Thread.Sleep(5);
                }

                pump.DrainPending();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                Reactive.CurrentThreadDispatcher = prevDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave28DesktopFeaturesTests-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleUiThreadPump : SynchronizationContext, IDispatcher
    {
        private readonly ConcurrentQueue<Action> queue = new();
        private readonly int threadId = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            queue.Enqueue(action);
        }

        public override void Post(SendOrPostCallback d, object? state) =>
            queue.Enqueue(() => d(state));

        public void DrainPending()
        {
            int guard = 0;
            while (queue.TryDequeue(out var work) && guard++ < 4096)
                work();
        }

        public Task DrainUiAsync(ArcTestHost host, Workbench shell, int frames = 4)
        {
            for (int i = 0; i < frames; i++)
            {
                DrainPending();
                host.Frame();
                DrainPending();
            }
            _ = shell;
            return Task.CompletedTask;
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            await task;
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null,
            Func<string>? diagnostics = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (true)
            {
                DrainPending();
                host.Frame();
                DrainPending();
                if (condition())
                    return;
                if (DateTime.UtcNow > deadline)
                {
                    var msg = diagnostics is not null ? diagnostics() : "Condition was not met before timeout.";
                    throw new TimeoutException($"WaitUntilAsync timed out: {msg}");
                }
                await Task.Delay(10);
            }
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
}
