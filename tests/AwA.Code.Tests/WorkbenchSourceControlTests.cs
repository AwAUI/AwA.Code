using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchSourceControlTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-scm-ui-")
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
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    private static string RunGitRaw(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable();
        Assert.False(string.IsNullOrWhiteSpace(gitPath), "Platform git executable must be installed to run Git UI tests.");

        var psi = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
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

    private static int RunGitRawAllowFailure(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable()!;
        var psi = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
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

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        _ = stdoutTask.GetAwaiter().GetResult();
        _ = stderrTask.GetAwaiter().GetResult();
        return process.ExitCode;
    }

    private static Workbench CreateTestWorkbench(string initialPath, string? displayLocale = "zh-CN") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "changes",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            DisplayLocaleOverride = displayLocale,
        });

    [Fact]
    public Task SourceControlSidebar_UsesEnglishChromeInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repo = InitTempRepo();
            WriteRepoFile(repo, "App.cs", "class App {}\n");
            RunGitRaw(repo, "add", "App.cs");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repo, displayLocale: "en");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () => shell.GitStatus.StagedChanges.Count == 1 &&
                host.FindAllBySlot("scm-commit-input").Count == 1);
            var commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            Assert.Equal("Message (Ctrl+Enter to commit)", commitInput.GetAttribute("placeholder"));
            Assert.Contains("Commit (1)", CollectText(Assert.Single(host.FindAllBySlot("scm-commit-button"))), StringComparison.Ordinal);
            Assert.Contains("Staged Changes", CollectText(Assert.Single(host.FindAllBySlot("scm-section-staged"))), StringComparison.Ordinal);
            var sidebarText = CollectText(host.Root.RootElement);
            Assert.DoesNotContain("暂存的更改", sidebarText, StringComparison.Ordinal);
            Assert.DoesNotContain("消息（按 Ctrl+Enter 提交）", sidebarText, StringComparison.Ordinal);
        });

    [Fact]
    public Task NonGitDirectory_ShowsNoFakeBranch_AndEditingAndSavingRemainUnaffected() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var nonGitDir = CreateTempDirectory("awacode-nongit-ui-");
            var filePath = WriteRepoFile(nonGitDir.FullName, "Notes.cs", "int count = 1;\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var status = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.True(status.IsGitAvailable);
            Assert.False(status.IsRepository);
            Assert.Null(status.BranchName);
            Assert.False(shell.GitStatus.IsRepository);

            // Status bar must NEVER show a simulated/fake branch value for non-Git directories.
            Assert.Empty(host.FindAllBySlot("status-git-branch"));
            var emptyBranchSlot = Assert.Single(host.FindAllBySlot("status-git-branch-empty"));
            Assert.Equal(string.Empty, CollectText(emptyBranchSlot).Trim());

            // Sidebar cleanly shows non-repository notice.
            var notRepoBox = Assert.Single(host.FindAllBySlot("scm-not-repository"));
            Assert.Contains("当前文件夹不是 Git 仓库", CollectText(notRepoBox));

            // Editing and saving work normally, and bottom "未保存的更改" section tracks dirty state.
            Assert.NotNull(shell.ActiveEditor);
            host.TypeText("// edit\n");
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.ActiveDocument!.Dirty);
            Assert.Equal("1", CollectText(Assert.Single(host.FindAllBySlot("scm-unsaved-badge"))).Trim());

            var editedText = shell.ActiveDocument.Text;
            host.KeyDown(host.Focused, PhysicalKey.KeyS, "s", Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.ActiveDocument.Dirty);
            Assert.Equal(editedText, File.ReadAllText(filePath));
            Assert.Equal("0", CollectText(Assert.Single(host.FindAllBySlot("scm-unsaved-badge"))).Trim());

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task FourVersionsCoexisting_StagedAndWorkingTreeDiffsAreExact_AndDirtyMemoryIsWarnedNeverWritten() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            const string v1Head = "int version = 1;\n";
            const string v2Index = "int version = 2;\n";
            const string v3WorkTree = "int version = 3;\n";

            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Program.cs", v1Head);
            RunGitRaw(repoRoot, "add", "Program.cs");
            RunGitRaw(repoRoot, "commit", "-m", "initial v1");

            // Stage v2 into Index.
            WriteRepoFile(repoRoot, "Program.cs", v2Index);
            RunGitRaw(repoRoot, "add", "Program.cs");

            // Write v3 into disk Working Tree.
            WriteRepoFile(repoRoot, "Program.cs", v3WorkTree);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(shell.ActiveEditor);
            Assert.Equal(v3WorkTree, shell.ActiveDocument!.Text);

            // Create unsaved v4 in editor memory WITHOUT saving to disk.
            host.TypeText("// v4-memory\n");
            await ui.DrainUiAsync(host, shell);

            var v4Memory = shell.ActiveDocument.Text;
            Assert.True(shell.ActiveDocument.Dirty);
            Assert.NotEqual(v3WorkTree, v4Memory);
            Assert.Equal(v3WorkTree, File.ReadAllText(filePath));

            // RefreshGitStatusAsync must report Program.cs in BOTH StagedChanges and WorkingTreeChanges.
            var status = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.True(status.IsRepository);
            Assert.Equal("main", status.BranchName);
            var stagedEntry = Assert.Single(status.StagedChanges);
            var wtEntry = Assert.Single(status.WorkingTreeChanges);
            Assert.Equal("Program.cs", stagedEntry.RelativePath);
            Assert.Equal("Program.cs", wtEntry.RelativePath);

            // Status bar shows real branch "main".
            var branchBtn = Assert.Single(host.FindAllBySlot("status-git-branch"));
            Assert.Contains("main", CollectText(branchBtn));

            // 1) Staged diff: Left = HEAD (v1), Right = Index (v2).
            var stagedDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitStagedDiffAsync("Program.cs"));
            Assert.NotNull(stagedDiff);
            Assert.Same(stagedDiff, shell.ActiveGitDiff);
            Assert.Equal(GitDiffKind.Staged, stagedDiff.Kind);
            Assert.True(stagedDiff.IsReadOnly);
            Assert.Equal(v1Head, stagedDiff.LeftText);
            Assert.Equal(v2Index, stagedDiff.RightText);

            var stagedDiffEl = Assert.Single(host.FindAllBySlot("git-diff-view"));
            Assert.Equal("staged", stagedDiffEl.GetAttribute("data-diff-kind"));
            Assert.Single(host.FindAllBySlot("git-diff-close"));

            // 2) Working tree diff: Left = Index (v2), Right = Disk (v3) with explicit unsaved memory warning!
            var wtDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitWorkingTreeDiffAsync("Program.cs"));
            Assert.NotNull(wtDiff);
            Assert.Same(wtDiff, shell.ActiveGitDiff);
            Assert.Equal(GitDiffKind.WorkingTree, wtDiff.Kind);
            Assert.True(wtDiff.IsReadOnly);
            Assert.Equal(v2Index, wtDiff.LeftText);
            Assert.Equal(v3WorkTree, wtDiff.RightText);
            Assert.True(wtDiff.HasUnsavedBufferWarning);
            Assert.Contains("尚未保存", wtDiff.WarningMessage ?? string.Empty);

            var wtWarningBanner = Assert.Single(host.FindAllBySlot("git-diff-warning"));
            Assert.Equal("true", wtWarningBanner.GetAttribute("data-unsaved-warning"));
            Assert.Contains("尚未保存", CollectText(wtWarningBanner));

            // Disk and Index must remain completely untouched (v4 never silently written!).
            Assert.Equal(v3WorkTree, File.ReadAllText(filePath));
            var gitService = new GitRepositoryService();
            Assert.Equal(v2Index, (await gitService.ReadIndexFileAsync(repoRoot, "Program.cs")).Text);
            Assert.Equal(v4Memory, shell.ActiveDocument.Text);
            Assert.True(shell.ActiveDocument.Dirty);

            // 3) Staging while dirty warns HasUnsavedDirtyWarning and stages ONLY disk v3 (never v4!).
            var stageResult = await ui.PumpWhileWaitingAsync(host, shell.StageGitFilesAsync(["Program.cs"]));
            Assert.True(stageResult.Succeeded);
            Assert.True(stageResult.HasUnsavedDirtyWarning);
            Assert.NotNull(stageResult.DirtyRelativePaths);
            Assert.Contains("Program.cs", stageResult.DirtyRelativePaths!);
            Assert.Equal(v3WorkTree, (await gitService.ReadIndexFileAsync(repoRoot, "Program.cs")).Text);
            Assert.Equal(v3WorkTree, File.ReadAllText(filePath));
            Assert.Equal(v4Memory, shell.ActiveDocument.Text);
            Assert.True(shell.ActiveDocument.Dirty);

            // Close Git diff via public API & verify diff view disappears.
            shell.CloseGitDiff();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));
            Assert.Null(shell.BuildGitDiffViewOnUi());

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task StageUnstageAndCommitChineseMessage_UpdatesRealGitLogAndRecentCommits() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var readmePath = WriteRepoFile(repoRoot, "README.md", "# AwA.Code\n");
            RunGitRaw(repoRoot, "add", "README.md");
            RunGitRaw(repoRoot, "commit", "-m", "chore: initial commit");

            // Modify tracked file + add untracked file.
            WriteRepoFile(repoRoot, "README.md", "# AwA.Code\n第二行更新\n");
            var newFilePath = WriteRepoFile(repoRoot, "src/功能.cs", "public class Feature { }\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(readmePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var status = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.Empty(status.StagedChanges);
            Assert.Single(status.WorkingTreeChanges);
            Assert.Single(status.UntrackedFiles);

            // Empty commit message and committing with nothing staged are both safely rejected.
            var emptyMsgCommit = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync("   "));
            Assert.False(emptyMsgCommit.Succeeded);

            var noStagedCommit = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync("提交空暂存"));
            Assert.False(noStagedCommit.Succeeded);

            // Stage both files via StageAllGitChangesAsync.
            var stageAll = await ui.PumpWhileWaitingAsync(host, shell.StageAllGitChangesAsync());
            Assert.True(stageAll.Succeeded);
            Assert.Equal(2, shell.GitStatus.StagedChanges.Count);
            Assert.Empty(shell.GitStatus.WorkingTreeChanges);
            Assert.Empty(shell.GitStatus.UntrackedFiles);

            // Sidebar Commit button shows real staged count "提交 (2)".
            var commitBtn = Assert.Single(host.FindAllBySlot("scm-commit-button"));
            Assert.Contains("提交 (2)", CollectText(commitBtn));

            // Make a dirty in-memory edit on README.md, then Unstage README.md:
            // unstaging must only alter the Git index and NEVER drop working tree or memory edits.
            host.TypeText("// unsaved note\n");
            await ui.DrainUiAsync(host, shell);
            var dirtyContent = shell.ActiveDocument!.Text;
            Assert.True(shell.ActiveDocument.Dirty);

            var unstageOne = await ui.PumpWhileWaitingAsync(host, shell.UnstageGitFilesAsync(["README.md"]));
            Assert.True(unstageOne.Succeeded);
            Assert.Single(shell.GitStatus.StagedChanges);
            Assert.Equal("src/功能.cs", shell.GitStatus.StagedChanges[0].RelativePath);
            Assert.Single(shell.GitStatus.WorkingTreeChanges);
            Assert.Equal("# AwA.Code\n第二行更新\n", File.ReadAllText(readmePath));
            Assert.Equal(dirtyContent, shell.ActiveDocument.Text);
            Assert.True(shell.ActiveDocument.Dirty);

            // Commit staged src/功能.cs with a Chinese commit message.
            const string chineseCommitMsg = "feat(scm): 支持中文提交信息与真实历史记录";
            var commitResult = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync(chineseCommitMsg));
            Assert.True(commitResult.Succeeded);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.Single(shell.GitStatus.WorkingTreeChanges); // README.md still unstaged!
            Assert.True(File.Exists(newFilePath));

            // Verify against both LoadRecentGitCommitsAsync and real `git log`.
            var commits = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync(10));
            Assert.Equal(2, commits.Count);
            Assert.Equal(chineseCommitMsg, commits[0].Subject);
            Assert.Equal("AwA Test", commits[0].AuthorName);
            Assert.Equal(commits[0].Subject, shell.RecentGitCommits[0].Subject);

            var rawGitLogSubject = RunGitRaw(repoRoot, "-c", "i18n.logOutputEncoding=utf-8", "log", "-n", "1", "--format=%s").Trim();
            Assert.Equal(chineseCommitMsg, rawGitLogSubject);

            // "最近提交" is expanded by default (#24) and declutters inline short hash while showing the Chinese subject.
            var commitsSection = Assert.Single(host.FindAllBySlot("scm-section-commits"));
            Assert.Equal("true", commitsSection.GetAttribute("data-expanded"));
            await ui.DrainUiAsync(host, shell);
            var commitItems = host.FindAllBySlot("scm-commit-item");
            Assert.Equal(2, commitItems.Count);
            var firstCommitText = CollectText(commitItems[0]);
            Assert.Equal(commits[0].ShortOid, commitItems[0].GetAttribute("data-short-oid"));
            Assert.DoesNotContain(commits[0].ShortOid, firstCommitText);
            Assert.Contains(chineseCommitMsg, firstCommitText);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RecentCommits_ExpandToShowChangedFiles_AndOpenClickedCommitFileDiffWithoutUsingUnrelatedActiveTab() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var unrelatedPath = WriteRepoFile(repoRoot, "Active.cs", "int active = 1;\n");
            RunGitRaw(repoRoot, "add", "Active.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Add Active.cs");

            WriteRepoFile(repoRoot, "FeatureA.cs", "int a = 1;\n");
            RunGitRaw(repoRoot, "add", "FeatureA.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Add FeatureA.cs");

            WriteRepoFile(repoRoot, "FeatureB.cs", "int b = 1;\n");
            RunGitRaw(repoRoot, "add", "FeatureB.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Add FeatureB.cs");

            using var host = new ArcTestHost(1360, 840);
            // Keep Active.cs open as the active editor tab while inspecting commits that touched FeatureA.cs / FeatureB.cs.
            var shell = CreateTestWorkbench(unrelatedPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            var commits = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync(10));
            Assert.Equal(3, commits.Count);

            // Issue #16: OpenTimelineCommitDiffAsync must not blindly diff Active.cs for a commit that only modified FeatureB.cs.
            var commitB = commits[0];
            Assert.Equal("Add FeatureB.cs", commitB.Subject);
            var fallbackDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenTimelineCommitDiffAsync(commitB));
            Assert.NotNull(fallbackDiff);
            Assert.Equal("FeatureB.cs", fallbackDiff!.RelativePath);
            Assert.Equal("int b = 1;\n", fallbackDiff.RightText);

            // Issue #17 & #24: Recent Commits is expanded by default; clicking a commit row renders its changed files and clicking a file opens its diff.
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("scm-section-commits")).GetAttribute("data-expanded"));
            await ui.DrainUiAsync(host, shell);
            for (int f = 0; f < 40; f++)
                host.AdvanceClock(25);
            host.Frame();

            var commitButtons = host.FindAllBySlot("scm-commit-item");
            Assert.Equal(3, commitButtons.Count);
            Assert.Equal("false", commitButtons[1].GetAttribute("data-expanded"));

            // Click second commit ("Add FeatureA.cs") to expand its changed files.
            host.Click(commitButtons[1]);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-file-item").Count == 1);
            await ui.DrainUiAsync(host, shell);
            for (int f = 0; f < 20; f++)
                host.AdvanceClock(25);
            host.Frame();

            var fileItems = host.FindAllBySlot("scm-commit-file-item");
            Assert.Single(fileItems);
            Assert.Equal("FeatureA.cs", fileItems[0].GetAttribute("data-path"));
            Assert.Equal("A", fileItems[0].GetAttribute("data-status-letter"));

            // Click the changed file row inside the expanded commit to open its commit diff.
            host.Click(fileItems[0].FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.RelativePath == "FeatureA.cs");
            Assert.Equal(GitDiffKind.Commit, shell.ActiveGitDiff!.Kind);
            Assert.Equal("int a = 1;\n", shell.ActiveGitDiff.RightText);

            // Clicking the commit row again collapses its changed files.
            var updatedCommitButtons = host.FindAllBySlot("scm-commit-item");
            Assert.Equal("true", updatedCommitButtons[1].GetAttribute("data-expanded"));
            host.Click(updatedCommitButtons[1]);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("scm-commit-file-item"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DiscardWorkingTreeChanges_RefusesUnconfirmedOrDirty_AndRestoresCleanBufferToIndex() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            const string v1Head = "line1\n";
            const string v2Index = "line1\nline2-indexed\n";
            const string v3WorkTree = "line1\nline2-indexed\nline3-worktree\n";

            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Data.txt", v1Head);
            RunGitRaw(repoRoot, "add", "Data.txt");
            RunGitRaw(repoRoot, "commit", "-m", "v1");

            WriteRepoFile(repoRoot, "Data.txt", v2Index);
            RunGitRaw(repoRoot, "add", "Data.txt");

            WriteRepoFile(repoRoot, "Data.txt", v3WorkTree);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.Single(shell.GitStatus.StagedChanges);
            Assert.Single(shell.GitStatus.WorkingTreeChanges);

            // Make in-memory dirty edit v4.
            host.TypeText("dirty-in-memory\n");
            await ui.DrainUiAsync(host, shell);
            var v4Memory = shell.ActiveDocument!.Text;
            Assert.True(shell.ActiveDocument.Dirty);

            // 1) Refused when confirmDiscard == false.
            var unconfirmed = await ui.PumpWhileWaitingAsync(
                host,
                shell.DiscardGitWorkingTreeChangesAsync(["Data.txt"], confirmDiscard: false));
            Assert.False(unconfirmed.Succeeded);
            Assert.True(unconfirmed.RequiresConfirmation);
            Assert.Equal(v3WorkTree, File.ReadAllText(filePath));
            Assert.Equal(v4Memory, shell.ActiveDocument.Text);

            // 2) Refused when confirmDiscard == true BUT file has unsaved dirty buffer in memory!
            var blockedByDirty = await ui.PumpWhileWaitingAsync(
                host,
                shell.DiscardGitWorkingTreeChangesAsync(["Data.txt"], confirmDiscard: true));
            Assert.False(blockedByDirty.Succeeded);
            Assert.True(blockedByDirty.HasUnsavedDirtyWarning);
            Assert.NotNull(blockedByDirty.DirtyRelativePaths);
            Assert.Contains("Data.txt", blockedByDirty.DirtyRelativePaths!);
            Assert.Equal(v3WorkTree, File.ReadAllText(filePath));
            Assert.Equal(v4Memory, shell.ActiveDocument.Text);
            Assert.True(shell.ActiveDocument.Dirty);

            // Hovering the change row reveals inline discard action; confirmation arms and cancels cleanly without mutating files.
            var dataChangeRow = Assert.Single(host.FindAllBySlot("scm-item-change"));
            host.PointerMove(dataChangeRow.GetBoundingClientRect().Center, PointerButtons.None);
            await ui.DrainUiAsync(host, shell);
            var discardRowBtn = Assert.Single(host.FindAllBySlot("scm-discard-file"));
            host.Click(discardRowBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("scm-discard-confirm"));
            host.Click(Assert.Single(host.FindAllBySlot("scm-discard-confirm-cancel")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("scm-discard-confirm"));

            // Undo memory edits so buffer is clean (matches disk v3).
            while (shell.ActiveEditor!.Undo()) { }
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.ActiveDocument.Dirty);
            Assert.Equal(v3WorkTree, shell.ActiveDocument.Text);

            // 3) Confirmed discard on clean buffer restores working tree to exact Index version (v2)
            //    and reloads the open clean editor buffer to v2!
            var discarded = await ui.PumpWhileWaitingAsync(
                host,
                shell.DiscardGitWorkingTreeChangesAsync(["Data.txt"], confirmDiscard: true));
            Assert.True(discarded.Succeeded);
            Assert.Equal(v2Index, File.ReadAllText(filePath));
            Assert.Empty(shell.GitStatus.WorkingTreeChanges);
            Assert.Single(shell.GitStatus.StagedChanges);

            // Open editor buffer reloaded cleanly to v2 (not dirty!).
            Assert.NotNull(shell.ActiveDocument);
            Assert.False(shell.ActiveDocument!.Dirty);
            Assert.Equal(v2Index, shell.ActiveDocument.Text);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MergeConflict_DisplaysConflictStageReadOnly_AndRefusesFakeResolution() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var conflictFile = WriteRepoFile(repoRoot, "Shared.txt", "base line\n");
            RunGitRaw(repoRoot, "add", "Shared.txt");
            RunGitRaw(repoRoot, "commit", "-m", "base");

            RunGitRaw(repoRoot, "checkout", "-b", "feature");
            WriteRepoFile(repoRoot, "Shared.txt", "theirs feature line\n");
            RunGitRaw(repoRoot, "add", "Shared.txt");
            RunGitRaw(repoRoot, "commit", "-m", "feature change");

            RunGitRaw(repoRoot, "checkout", "main");
            WriteRepoFile(repoRoot, "Shared.txt", "ours main line\n");
            RunGitRaw(repoRoot, "add", "Shared.txt");
            RunGitRaw(repoRoot, "commit", "-m", "main change");

            int mergeExit = RunGitRawAllowFailure(repoRoot, "merge", "feature");
            Assert.NotEqual(0, mergeExit);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(conflictFile);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var status = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.True(status.HasConflicts);
            var conflict = Assert.Single(status.MergeConflicts);
            Assert.Equal("Shared.txt", conflict.RelativePath);
            Assert.Equal("UU", conflict.Conflict?.StatusCode);

            // Sidebar renders red conflict group and stage code badge.
            Assert.Single(host.FindAllBySlot("scm-section-conflicts"));
            var conflictRow = Assert.Single(host.FindAllBySlot("scm-item-conflict"));
            Assert.Equal("UU", conflictRow.GetAttribute("data-conflict-code"));

            // Conflict diff opens read-only preserving Base, Ours, and Theirs stages.
            var diff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitConflictDiffAsync("Shared.txt"));
            Assert.NotNull(diff);
            Assert.Equal(GitDiffKind.Conflict, diff.Kind);
            Assert.True(diff.IsReadOnly);
            Assert.Equal("base line\n", diff.BaseText);
            Assert.Equal("ours main line\n", diff.OursText);
            Assert.Equal("theirs feature line\n", diff.TheirsText);
            Assert.Equal("ours main line\n", diff.LeftText);
            Assert.Equal("theirs feature line\n", diff.RightText);
            Assert.Contains("UU", diff.WarningMessage ?? string.Empty);

            // Staging or committing unresolved conflicts is refused — never pretending resolved!
            var stageConflict = await ui.PumpWhileWaitingAsync(host, shell.StageGitFilesAsync(["Shared.txt"]));
            Assert.False(stageConflict.Succeeded);
            var stageAll = await ui.PumpWhileWaitingAsync(host, shell.StageAllGitChangesAsync());
            Assert.False(stageAll.Succeeded);
            var commitConflict = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync("should fail"));
            Assert.False(commitConflict.Succeeded);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task CustomGitServiceInjection_StaleWorkspaceEpochIsDropped_AndAheadBehindDetachedBranchRender() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsA = CreateTempDirectory("awacode-scm-wsa-");
            var wsB = CreateTempDirectory("awacode-scm-wsb-");
            var fileA = WriteRepoFile(wsA.FullName, "A.cs", "class A {}\n");
            WriteRepoFile(wsB.FullName, "B.cs", "class B {}\n");

            var releaseSlowA = new TaskCompletionSource<GitRepositorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fakeGit = new StubGitRepositoryService(wsA.FullName, wsB.FullName, startedA, releaseSlowA);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(fileA);
            shell.ConfigureGitService(fakeGit);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Start a slow refresh on workspace A.
            var staleRefreshTask = shell.RefreshGitStatusAsync();
            await startedA.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Switch workspace to workspace B before workspace A's refresh returns.
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsB.FullName));
            shell.OnSourceControlWorkspaceChanged();
            await ui.DrainUiAsync(host, shell);

            var statusB = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.True(statusB.IsRepository);
            Assert.Equal("feature/b", statusB.BranchName);
            Assert.Equal(2, statusB.AheadCount);
            Assert.Equal(1, statusB.BehindCount);

            // Status bar displays ahead/behind indicators accurately ("feature/b ↑2 ↓1").
            var branchBtn = Assert.Single(host.FindAllBySlot("status-git-branch"));
            Assert.Contains("feature/b ↑2 ↓1", CollectText(branchBtn));

            // Now release the stale workspace A status result — WorkspaceEpoch guard must drop it!
            releaseSlowA.TrySetResult(new GitRepositorySnapshot(
                IsGitAvailable: true,
                IsRepository: true,
                RepositoryRoot: wsA.FullName,
                BranchName: "stale-branch-a",
                HeadOid: "1111111111111111111111111111111111111111",
                UpstreamBranch: null,
                AheadCount: 0,
                BehindCount: 0,
                StagedChanges: [],
                WorkingTreeChanges: [],
                UntrackedFiles: [],
                MergeConflicts: []));
            await ui.PumpWhileWaitingAsync(host, staleRefreshTask);

            // Workspace B's branch must remain intact; stale workspace A snapshot was discarded!
            Assert.Equal("feature/b", shell.GitStatus.BranchName);
            Assert.DoesNotContain("stale-branch-a", CollectText(Assert.Single(host.FindAllBySlot("status-git-branch"))));

            // Detached HEAD formatting renders cleanly without fake branch names.
            fakeGit.SetWorkspaceBDetached("abcdef1234567890abcdef1234567890abcdef12");
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            var detachedBtn = Assert.Single(host.FindAllBySlot("status-git-branch"));
            Assert.Equal("true", detachedBtn.GetAttribute("data-detached"));
            Assert.Contains("HEAD (detached", CollectText(detachedBtn));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task UnbornHeadRepo_StagedDiffUsesEmptyHead_UnstageAllKeepsWorktree_AndInitialCommitSucceeds() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Init.cs", "Console.WriteLine(\"hello\");\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var initial = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.True(initial.IsRepository);
            Assert.False(initial.HasHead);
            Assert.True(initial.IsInitialBranch);
            Assert.Single(initial.UntrackedFiles);

            // Stage untracked file before any HEAD commit exists.
            var staged = await ui.PumpWhileWaitingAsync(host, shell.StageGitFilesAsync(["Init.cs"]));
            Assert.True(staged.Succeeded);
            Assert.Single(shell.GitStatus.StagedChanges);

            // HEAD ↔ Index diff before initial commit must safely use empty LeftText rather than failing.
            var stagedDiff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitStagedDiffAsync("Init.cs"));
            Assert.NotNull(stagedDiff);
            Assert.Equal(GitDiffKind.Staged, stagedDiff.Kind);
            Assert.Equal(string.Empty, stagedDiff.LeftText);
            Assert.Equal("Console.WriteLine(\"hello\");\n", stagedDiff.RightText);

            // UnstageAll before initial commit removes only from index and preserves disk file.
            var unstagedAll = await ui.PumpWhileWaitingAsync(host, shell.UnstageAllGitChangesAsync());
            Assert.True(unstagedAll.Succeeded);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.Single(shell.GitStatus.UntrackedFiles);
            Assert.Equal("Console.WriteLine(\"hello\");\n", File.ReadAllText(filePath));

            // Re-stage and perform initial commit.
            await ui.PumpWhileWaitingAsync(host, shell.StageAllGitChangesAsync());
            var commit = await ui.PumpWhileWaitingAsync(host, shell.CommitGitChangesAsync("首次提交"));
            Assert.True(commit.Succeeded);
            Assert.True(shell.GitStatus.HasHead);
            Assert.Single(shell.RecentGitCommits);
            Assert.Equal("首次提交", shell.RecentGitCommits[0].Subject);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MissingGitExecutable_DegradesCleanlyWithoutBlockingEditingOrRendering() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Code.cs", "int x = 1;\n");
            var missingGit = Path.Combine(repoRoot, "nonexistent-git-binary");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            shell.ConfigureGitService(new GitRepositoryService(new GitServiceOptions { GitExecutablePath = missingGit }));
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var status = await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.False(status.IsGitAvailable);
            Assert.False(status.IsRepository);
            Assert.Empty(host.FindAllBySlot("status-git-branch"));
            Assert.Single(host.FindAllBySlot("scm-git-unavailable"));

            // Editing and saving still work normally.
            host.TypeText("// safe\n");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);
            host.KeyDown(host.Focused, PhysicalKey.KeyS, "s", Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.ActiveDocument.Dirty);
            Assert.Contains("// safe", File.ReadAllText(filePath));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SidebarAndDiffViewInteractiveClicks_StageOpenDiffCloseDiffAndDeleteUntracked() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var appPath = WriteRepoFile(repoRoot, "App.cs", "int a = 1;\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "init");

            WriteRepoFile(repoRoot, "App.cs", "int a = 2;\n");
            var tempUntrackedPath = WriteRepoFile(repoRoot, "Scratch.txt", "temp\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(appPath);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Wave 5 lifecycle hook InitializeSourceControl is idempotent and populates status.
            shell.InitializeSourceControl();
            shell.InitializeSourceControl();
            await ui.WaitUntilAsync(host, () => shell.GitStatus.IsRepository && shell.GitStatus.WorkingTreeChanges.Count == 1);

            // Click modified working-tree item -> opens WorkingTree read-only diff.
            var changeRow = Assert.Single(host.FindAllBySlot("scm-item-change"));
            host.Click(changeRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.Kind == GitDiffKind.WorkingTree);
            Assert.Single(host.FindAllBySlot("git-diff-view"));

            // Click "关闭比较" button -> closes diff cleanly.
            host.Click(Assert.Single(host.FindAllBySlot("git-diff-close")));
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));

            // Hover App.cs row to reveal per-file "+" button -> stages App.cs via UI.
            var appChangeRow = host.FindAllBySlot("scm-item-change").Single(el => el.GetAttribute("data-path") == "App.cs");
            host.PointerMove(appChangeRow.GetBoundingClientRect().Center, PointerButtons.None);
            await ui.DrainUiAsync(host, shell);
            var stageAppBtn = host.FindAllBySlot("scm-stage-file").Single(el => el.GetAttribute("data-path") == "App.cs");
            host.Click(stageAppBtn);
            await ui.WaitUntilAsync(host, () => shell.GitStatus.StagedChanges.Count == 1 && shell.GitStatus.WorkingTreeChanges.Count == 0);

            // Click staged item -> opens Staged diff (HEAD ↔ Index).
            var stagedRow = Assert.Single(host.FindAllBySlot("scm-item-staged"));
            host.Click(stagedRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.Kind == GitDiffKind.Staged);
            Assert.Equal("int a = 1;\n", shell.ActiveGitDiff!.LeftText);
            Assert.Equal("int a = 2;\n", shell.ActiveGitDiff.RightText);

            // Hover Scratch.txt row to reveal per-file trash/discard -> shows explicit confirmation -> confirm deletes file.
            var untrackedRow = host.FindAllBySlot("scm-item-untracked").Single(el => el.GetAttribute("data-path") == "Scratch.txt");
            host.PointerMove(untrackedRow.GetBoundingClientRect().Center, PointerButtons.None);
            await ui.DrainUiAsync(host, shell);
            var discardUntrackedBtn = host.FindAllBySlot("scm-discard-file").Single(el => el.GetAttribute("data-path") == "Scratch.txt");
            host.Click(discardUntrackedBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("scm-discard-confirm"));
            host.Click(Assert.Single(host.FindAllBySlot("scm-discard-confirm-accept")));
            await ui.WaitUntilAsync(host, () => !File.Exists(tempUntrackedPath) && shell.GitStatus.UntrackedFiles.Count == 0);

            // Save hook refreshes GitStatus after modifying and saving an open tracked file.
            host.Click(Assert.Single(host.FindAllBySlot("git-diff-close")));
            await ui.DrainUiAsync(host, shell);
            shell.ActiveEditor!.FocusEditor();
            await ui.DrainUiAsync(host, shell);
            host.TypeText("// saved-trigger\n");
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(host.Focused, PhysicalKey.KeyS, "s", Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            shell.NotifySourceControlDocumentSaved();
            await ui.WaitUntilAsync(host, () => shell.GitStatus.WorkingTreeChanges.Count == 1);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    public void Dispose()
    {
        foreach (var dir in tempDirectories)
        {
            try
            {
                if (dir.Exists)
                {
                    ClearReadOnlyAttributes(dir);
                    dir.Delete(recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of temp git directories.
            }
        }
    }

    private static void ClearReadOnlyAttributes(DirectoryInfo root)
    {
        foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                    file.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch
            {
            }
        }
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
                acc.Append(t.Content);
            foreach (var child in el.Children)
                Walk(child, acc);
        }
    }

    private sealed class StubGitRepositoryService(
        string workspaceA,
        string workspaceB,
        TaskCompletionSource startedA,
        TaskCompletionSource<GitRepositorySnapshot> releaseSlowA) : IGitRepositoryService
    {
        private string? detachedHeadOidB;

        public bool IsGitAvailable => true;
        public string? GitExecutablePath => "/usr/bin/git";

        public void SetWorkspaceBDetached(string oid) => detachedHeadOidB = oid;

        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default)
        {
            var key = Workbench.NormalizeRealPathKey(workspacePath);
            if (key.StartsWith(Workbench.NormalizeRealPathKey(workspaceA), StringComparison.Ordinal))
                return Task.FromResult<string?>(workspaceA);
            if (key.StartsWith(Workbench.NormalizeRealPathKey(workspaceB), StringComparison.Ordinal))
                return Task.FromResult<string?>(workspaceB);
            return Task.FromResult<string?>(null);
        }

        public async Task<GitRepositorySnapshot> GetStatusAsync(string repoRoot, CancellationToken ct = default)
        {
            if (string.Equals(Workbench.NormalizeRealPathKey(repoRoot), Workbench.NormalizeRealPathKey(workspaceA), StringComparison.Ordinal))
            {
                startedA.TrySetResult();
                return await releaseSlowA.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            if (detachedHeadOidB is { } oid)
            {
                return new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: workspaceB,
                    BranchName: $"HEAD (detached at {oid[..7]})",
                    HeadOid: oid,
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: [],
                    WorkingTreeChanges: [],
                    UntrackedFiles: [],
                    MergeConflicts: [],
                    IsDetachedHead: true);
            }

            return new GitRepositorySnapshot(
                IsGitAvailable: true,
                IsRepository: true,
                RepositoryRoot: workspaceB,
                BranchName: "feature/b",
                HeadOid: "2222222222222222222222222222222222222222",
                UpstreamBranch: "origin/feature/b",
                AheadCount: 2,
                BehindCount: 1,
                StagedChanges: [],
                WorkingTreeChanges: [],
                UntrackedFiles: [],
                MergeConflicts: []);
        }

        public Task<GitBlobSnapshot> ReadHeadFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string repoRoot, string relativePath, int stage, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repoRoot, int maxCount = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GitCommitSummary>>([]);

        public Task<GitOperationResult> StageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> UnstageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> DeleteUntrackedFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));

        public Task<GitOperationResult> CommitAsync(string repoRoot, string message, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Failure("Not supported in stub."));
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
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.SourceControl.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = [];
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
            while ((shell.IsBusy || shell.IsGitBusy) && Environment.TickCount64 < deadline)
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
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(8)).TotalMilliseconds;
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

file static class ElementTestExtensions
{
    public static Element FindFirstButton(this Element root)
    {
        if (root is ButtonElement)
            return root;
        foreach (var child in root.Children)
        {
            if (child is ButtonElement)
                return child;
            foreach (var grand in child.Children)
            {
                if (grand is ButtonElement)
                    return grand;
            }
        }
        return root;
    }
}
