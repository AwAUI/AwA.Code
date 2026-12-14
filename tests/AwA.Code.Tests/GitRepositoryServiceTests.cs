using System.Diagnostics;
using System.Text;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;

namespace AwA.Code.Tests;

public sealed class GitRepositoryServiceTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-git-")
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

    private static string RunGitRaw(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable();
        Assert.False(string.IsNullOrWhiteSpace(gitPath), "Platform git executable must be installed to run Git integration tests.");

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

    private static string WriteRepoFile(string repoRoot, string relativePath, string content)
    {
        var fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    private static string WriteRepoBytes(string repoRoot, string relativePath, byte[] bytes)
    {
        var fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllBytes(fullPath, bytes);
        return fullPath;
    }

    [Fact]
    public async Task NonGitDirectory_ReturnsSafeNotRepositorySnapshot_WithoutThrowing()
    {
        var nonGitDir = CreateTempDirectory("awacode-nongit-");
        WriteRepoFile(nonGitDir.FullName, "notes.txt", "hello");

        var service = new GitRepositoryService();
        Assert.True(service.IsGitAvailable);
        Assert.False(string.IsNullOrWhiteSpace(service.GitExecutablePath));
        Assert.True(Path.IsPathFullyQualified(service.GitExecutablePath!));

        var discovered = await service.DiscoverRepositoryRootAsync(nonGitDir.FullName);
        Assert.Null(discovered);

        var status = await service.GetStatusAsync(nonGitDir.FullName);
        Assert.True(status.IsGitAvailable);
        Assert.False(status.IsRepository);
        Assert.Null(status.RepositoryRoot);
        Assert.Empty(status.StagedChanges);
        Assert.Empty(status.WorkingTreeChanges);
        Assert.Empty(status.UntrackedFiles);
        Assert.Empty(status.MergeConflicts);

        var headBlob = await service.ReadHeadFileAsync(nonGitDir.FullName, "notes.txt");
        Assert.False(headBlob.Exists);
        Assert.Equal(string.Empty, headBlob.Text);
        Assert.False(headBlob.IsBinary);

        var indexBlob = await service.ReadIndexFileAsync(nonGitDir.FullName, "notes.txt");
        Assert.False(indexBlob.Exists);
        Assert.Equal(string.Empty, indexBlob.Text);

        var commits = await service.GetRecentCommitsAsync(nonGitDir.FullName);
        Assert.Empty(commits);

        var stageResult = await service.StageAllAsync(nonGitDir.FullName);
        Assert.False(stageResult.Succeeded);
        Assert.NotNull(stageResult.UpdatedSnapshot);
        Assert.False(stageResult.UpdatedSnapshot!.IsRepository);
    }

    [Fact]
    public async Task MissingGitExecutable_DegradesSafely_WithoutThrowing()
    {
        var repoRoot = InitTempRepo();
        var missingGitPath = Path.Combine(repoRoot, "definitely-missing-git-binary");
        var service = new GitRepositoryService(new GitServiceOptions { GitExecutablePath = missingGitPath });

        Assert.False(service.IsGitAvailable);
        Assert.Null(service.GitExecutablePath);

        Assert.Null(await service.DiscoverRepositoryRootAsync(repoRoot));

        var status = await service.GetStatusAsync(repoRoot);
        Assert.False(status.IsGitAvailable);
        Assert.False(status.IsRepository);

        var blob = await service.ReadHeadFileAsync(repoRoot, "README.md");
        Assert.False(blob.Exists);
        Assert.Equal(string.Empty, blob.Text);
        Assert.False(blob.IsBinary);

        var commits = await service.GetRecentCommitsAsync(repoRoot);
        Assert.Empty(commits);

        var stageResult = await service.StageAllAsync(repoRoot);
        Assert.False(stageResult.Succeeded);
        Assert.NotNull(stageResult.UpdatedSnapshot);
        Assert.False(stageResult.UpdatedSnapshot!.IsGitAvailable);
    }

    [Fact]
    public async Task UnbornHeadLifecycle_StageReadIndexUnstageKeepWorktreeAndCommitChineseMessage()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();
        var filePath = WriteRepoFile(repoRoot, "README.md", "初始内容 v1\n第二行\n");

        var initialStatus = await service.GetStatusAsync(repoRoot);
        Assert.True(initialStatus.IsGitAvailable);
        Assert.True(initialStatus.IsRepository);
        Assert.Equal("main", initialStatus.BranchName);
        Assert.Null(initialStatus.HeadOid);
        Assert.True(initialStatus.IsInitialBranch);
        Assert.False(initialStatus.HasHead);
        Assert.Empty(initialStatus.StagedChanges);
        Assert.Empty(initialStatus.WorkingTreeChanges);
        var untracked = Assert.Single(initialStatus.UntrackedFiles);
        Assert.Equal("README.md", untracked.RelativePath);
        Assert.Equal(GitFileChangeKind.Untracked, untracked.Kind);
        Assert.False(untracked.IsStaged);

        // Before initial commit, HEAD does not exist and index has no entry yet.
        var headBeforeStage = await service.ReadHeadFileAsync(repoRoot, "README.md");
        Assert.False(headBeforeStage.Exists);
        Assert.Equal(string.Empty, headBeforeStage.Text);
        Assert.False(headBeforeStage.IsBinary);
        Assert.Null(headBeforeStage.ErrorMessage);

        var indexBeforeStage = await service.ReadIndexFileAsync(repoRoot, "README.md");
        Assert.False(indexBeforeStage.Exists);
        Assert.Equal(string.Empty, indexBeforeStage.Text);
        Assert.Null(indexBeforeStage.ErrorMessage);

        Assert.Empty(await service.GetRecentCommitsAsync(repoRoot));

        // Stage the new file.
        var stageResult = await service.StageAsync(repoRoot, ["README.md"]);
        Assert.True(stageResult.Succeeded);
        Assert.NotNull(stageResult.UpdatedSnapshot);
        var staged = Assert.Single(stageResult.UpdatedSnapshot!.StagedChanges);
        Assert.Equal("README.md", staged.RelativePath);
        Assert.Equal(GitFileChangeKind.Added, staged.Kind);
        Assert.Equal('A', staged.IndexCode);
        Assert.Equal('.', staged.WorkTreeCode);
        Assert.True(staged.IsStaged);
        Assert.Empty(stageResult.UpdatedSnapshot.UntrackedFiles);

        // Index snapshot returns staged v1 while HEAD still cleanly reports Exists=false.
        var indexStaged = await service.ReadIndexFileAsync(repoRoot, "README.md");
        Assert.True(indexStaged.Exists);
        Assert.False(indexStaged.IsBinary);
        Assert.Equal("初始内容 v1\n第二行\n", indexStaged.Text);

        var headWhileUnborn = await service.ReadHeadFileAsync(repoRoot, "README.md");
        Assert.False(headWhileUnborn.Exists);
        Assert.Equal(string.Empty, headWhileUnborn.Text);
        Assert.Null(headWhileUnborn.ErrorMessage);

        // Edit working tree AFTER staging (AM state on unborn HEAD), then unstage —
        // unstage must only touch the index and preserve the working tree v2 content!
        WriteRepoFile(repoRoot, "README.md", "未提交工作树修改 v2\n");
        var unstageResult = await service.UnstageAsync(repoRoot, ["README.md"]);
        Assert.True(unstageResult.Succeeded, unstageResult.ErrorMessage);
        Assert.Empty(unstageResult.UpdatedSnapshot!.StagedChanges);
        Assert.Single(unstageResult.UpdatedSnapshot.UntrackedFiles);
        Assert.True(File.Exists(filePath));
        Assert.Equal("未提交工作树修改 v2\n", await File.ReadAllTextAsync(filePath));

        // Re-stage and commit with multi-line Chinese message (passed via stdin -F -).
        var reStage = await service.StageAllAsync(repoRoot);
        Assert.True(reStage.Succeeded);

        const string commitMessage = "feat(git): 首次提交中文说明\n\n包含多行正文与特殊符号 `\"$HOME\"` 和 --flag";
        var commitResult = await service.CommitAsync(repoRoot, commitMessage);
        Assert.True(commitResult.Succeeded, commitResult.ErrorMessage);
        Assert.NotNull(commitResult.UpdatedSnapshot);
        Assert.False(commitResult.UpdatedSnapshot!.IsInitialBranch);
        Assert.True(commitResult.UpdatedSnapshot.HasHead);
        Assert.NotNull(commitResult.UpdatedSnapshot.HeadOid);
        Assert.Empty(commitResult.UpdatedSnapshot.StagedChanges);
        Assert.Empty(commitResult.UpdatedSnapshot.WorkingTreeChanges);
        Assert.Empty(commitResult.UpdatedSnapshot.UntrackedFiles);

        // Verify HEAD snapshot and commit history.
        var headAfterCommit = await service.ReadHeadFileAsync(repoRoot, "README.md");
        Assert.True(headAfterCommit.Exists);
        Assert.Equal("未提交工作树修改 v2\n", headAfterCommit.Text);

        var commits = await service.GetRecentCommitsAsync(repoRoot, maxCount: 10);
        var commit = Assert.Single(commits);
        Assert.Equal(commitResult.UpdatedSnapshot.HeadOid, commit.Oid);
        Assert.Equal("feat(git): 首次提交中文说明", commit.Subject);
        Assert.Equal("包含多行正文与特殊符号 `\"$HOME\"` 和 --flag", commit.Body);
        Assert.Equal("AwA Test", commit.AuthorName);
        Assert.Equal("test@awacode.local", commit.AuthorEmail);
        Assert.Empty(commit.ParentOids);
    }

    [Fact]
    public async Task ThreeVersionsCoexist_HeadV1_IndexV2_WorkingTreeV3_AndDiscardRestoresIndexV2()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();
        const string relPath = "src/App.cs";

        // v1 -> commit into HEAD
        var fullPath = WriteRepoFile(repoRoot, relPath, "version-1-head\n");
        Assert.True((await service.StageAsync(repoRoot, [relPath])).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "commit v1")).Succeeded);

        // v2 -> stage into Index
        WriteRepoFile(repoRoot, relPath, "version-2-staged-index\n");
        Assert.True((await service.StageAsync(repoRoot, [relPath])).Succeeded);

        // v3 -> leave in Working Tree (unstaged)
        WriteRepoFile(repoRoot, relPath, "version-3-working-tree\n");

        var status = await service.GetStatusAsync(repoRoot);
        Assert.True(status.IsRepository);

        // File must appear accurately in BOTH StagedChanges and WorkingTreeChanges!
        var stagedChange = Assert.Single(status.StagedChanges);
        Assert.Equal(relPath, stagedChange.RelativePath);
        Assert.Equal(GitFileChangeKind.Modified, stagedChange.Kind);
        Assert.Equal('M', stagedChange.IndexCode);
        Assert.Equal('M', stagedChange.WorkTreeCode);
        Assert.True(stagedChange.IsStaged);
        Assert.Equal(Path.GetFullPath(fullPath), Path.GetFullPath(stagedChange.FullPath));

        var workTreeChange = Assert.Single(status.WorkingTreeChanges);
        Assert.Equal(relPath, workTreeChange.RelativePath);
        Assert.Equal(GitFileChangeKind.Modified, workTreeChange.Kind);
        Assert.Equal('M', workTreeChange.IndexCode);
        Assert.Equal('M', workTreeChange.WorkTreeCode);
        Assert.False(workTreeChange.IsStaged);

        // Verify all 3 versions simultaneously: HEAD = v1, Index = v2, Disk = v3.
        var headSnapshot = await service.ReadHeadFileAsync(repoRoot, relPath);
        var indexSnapshot = await service.ReadIndexFileAsync(repoRoot, relPath);
        var diskText = await File.ReadAllTextAsync(fullPath);

        Assert.True(headSnapshot.Exists);
        Assert.False(headSnapshot.IsBinary);
        Assert.Equal("version-1-head\n", headSnapshot.Text);

        Assert.True(indexSnapshot.Exists);
        Assert.False(indexSnapshot.IsBinary);
        Assert.Equal("version-2-staged-index\n", indexSnapshot.Text);

        Assert.Equal("version-3-working-tree\n", diskText);

        // Discard working tree changes: MUST restore exact Index version (v2), NOT overwrite staged v2 with HEAD v1!
        var discardResult = await service.DiscardWorkingTreeChangesAsync(repoRoot, [relPath]);
        Assert.True(discardResult.Succeeded, discardResult.ErrorMessage);
        Assert.NotNull(discardResult.UpdatedSnapshot);

        Assert.Empty(discardResult.UpdatedSnapshot!.WorkingTreeChanges);
        var stillStaged = Assert.Single(discardResult.UpdatedSnapshot.StagedChanges);
        Assert.Equal(relPath, stillStaged.RelativePath);
        Assert.Equal('M', stillStaged.IndexCode);
        Assert.Equal('.', stillStaged.WorkTreeCode);

        Assert.Equal("version-2-staged-index\n", await File.ReadAllTextAsync(fullPath));
        Assert.Equal("version-2-staged-index\n", (await service.ReadIndexFileAsync(repoRoot, relPath)).Text);
        Assert.Equal("version-1-head\n", (await service.ReadHeadFileAsync(repoRoot, relPath)).Text);

        // Unstage now: index returns to HEAD (v1), working tree stays at v2!
        var unstageResult = await service.UnstageAsync(repoRoot, [relPath]);
        Assert.True(unstageResult.Succeeded, unstageResult.ErrorMessage);
        Assert.Empty(unstageResult.UpdatedSnapshot!.StagedChanges);
        var nowWorkTreeOnly = Assert.Single(unstageResult.UpdatedSnapshot.WorkingTreeChanges);
        Assert.Equal(relPath, nowWorkTreeOnly.RelativePath);
        Assert.Equal('.', nowWorkTreeOnly.IndexCode);
        Assert.Equal('M', nowWorkTreeOnly.WorkTreeCode);
        Assert.Equal("version-2-staged-index\n", await File.ReadAllTextAsync(fullPath));
        Assert.Equal("version-1-head\n", (await service.ReadIndexFileAsync(repoRoot, relPath)).Text);
    }

    [Fact]
    public async Task ChineseAndSpacePaths_RenameAndDelete_AreTrackedAndReadable()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();

        const string originalPath = "中文 目录/原始 文件.txt";
        const string renamedPath = "中文 目录/重命名 后 文件.txt";
        const string deleteTargetPath = "space folder/to delete.txt";

        WriteRepoFile(repoRoot, originalPath, "第一行内容\n第二行内容\n第三行内容\n");
        WriteRepoFile(repoRoot, deleteTargetPath, "bye\n");

        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "初始化中文与空格路径")).Succeeded);

        // Rename via git mv (staged rename R.)
        RunGitRaw(repoRoot, "mv", "--", originalPath, renamedPath);

        // Delete tracked file in working tree (.D)
        File.Delete(Path.Combine(repoRoot, deleteTargetPath.Replace('/', Path.DirectorySeparatorChar)));

        var status = await service.GetStatusAsync(repoRoot);
        var renamed = Assert.Single(status.StagedChanges);
        Assert.Equal(GitFileChangeKind.Renamed, renamed.Kind);
        Assert.Equal(renamedPath, renamed.RelativePath);
        Assert.Equal(originalPath, renamed.OriginalRelativePath);
        Assert.Equal('R', renamed.IndexCode);
        Assert.Equal('.', renamed.WorkTreeCode);
        Assert.True(renamed.IsStaged);

        var deletedInWorkTree = Assert.Single(status.WorkingTreeChanges);
        Assert.Equal(GitFileChangeKind.Deleted, deletedInWorkTree.Kind);
        Assert.Equal(deleteTargetPath, deletedInWorkTree.RelativePath);
        Assert.Equal('.', deletedInWorkTree.IndexCode);
        Assert.Equal('D', deletedInWorkTree.WorkTreeCode);
        Assert.False(deletedInWorkTree.IsStaged);

        // Verify HEAD still has original path, Index has renamed path.
        var headOld = await service.ReadHeadFileAsync(repoRoot, originalPath);
        Assert.True(headOld.Exists);
        Assert.Equal("第一行内容\n第二行内容\n第三行内容\n", headOld.Text);

        var headNew = await service.ReadHeadFileAsync(repoRoot, renamedPath);
        Assert.False(headNew.Exists);

        var indexNew = await service.ReadIndexFileAsync(repoRoot, renamedPath);
        Assert.True(indexNew.Exists);
        Assert.Equal("第一行内容\n第二行内容\n第三行内容\n", indexNew.Text);

        var indexOld = await service.ReadIndexFileAsync(repoRoot, originalPath);
        Assert.False(indexOld.Exists);

        // Stage the working-tree deletion via StageAsync, then verify D. in StagedChanges.
        var stageDeletion = await service.StageAsync(repoRoot, [deleteTargetPath]);
        Assert.True(stageDeletion.Succeeded, stageDeletion.ErrorMessage);
        Assert.Empty(stageDeletion.UpdatedSnapshot!.WorkingTreeChanges);
        var stagedDeletion = Assert.Single(
            stageDeletion.UpdatedSnapshot.StagedChanges,
            c => c.RelativePath == deleteTargetPath);
        Assert.Equal(GitFileChangeKind.Deleted, stagedDeletion.Kind);
        Assert.Equal('D', stagedDeletion.IndexCode);
    }

    [Fact]
    public async Task MergeConflict_IsPreservedInMergeConflictsWithStageCodes_AndBlocksCommit()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();
        const string file = "conflict 冲突.txt";

        WriteRepoFile(repoRoot, file, "base line\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "base commit")).Succeeded);

        RunGitRaw(repoRoot, "checkout", "-b", "feature");
        WriteRepoFile(repoRoot, file, "theirs line\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "feature commit")).Succeeded);

        RunGitRaw(repoRoot, "checkout", "main");
        WriteRepoFile(repoRoot, file, "ours line\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "main commit")).Succeeded);

        // Trigger real merge conflict.
        int mergeExit = RunGitRawAllowFailure(repoRoot, "merge", "feature");
        Assert.NotEqual(0, mergeExit);

        var status = await service.GetStatusAsync(repoRoot);
        Assert.True(status.HasConflicts);
        Assert.Empty(status.StagedChanges);
        Assert.Empty(status.WorkingTreeChanges);

        var conflict = Assert.Single(status.MergeConflicts);
        Assert.Equal(file, conflict.RelativePath);
        Assert.Equal(GitFileChangeKind.Unmerged, conflict.Kind);
        Assert.Equal('U', conflict.IndexCode);
        Assert.Equal('U', conflict.WorkTreeCode);
        Assert.Equal("UU", conflict.StatusCode);
        Assert.False(conflict.IsStaged);
        Assert.True(conflict.IsConflict);
        Assert.NotNull(conflict.Conflict);
        Assert.Equal("UU", conflict.Conflict!.StatusCode);
        Assert.False(string.IsNullOrEmpty(conflict.Conflict.BaseOid));
        Assert.False(string.IsNullOrEmpty(conflict.Conflict.OursOid));
        Assert.False(string.IsNullOrEmpty(conflict.Conflict.TheirsOid));

        // Verify stage 0 is absent while stages 1/2/3 return base/ours/theirs cleanly.
        var stage0 = await service.ReadIndexFileAsync(repoRoot, file);
        Assert.False(stage0.Exists);
        Assert.Null(stage0.ErrorMessage);

        Assert.Equal("base line\n", (await service.ReadIndexStageFileAsync(repoRoot, file, 1)).Text);
        Assert.Equal("ours line\n", (await service.ReadIndexStageFileAsync(repoRoot, file, 2)).Text);
        Assert.Equal("theirs line\n", (await service.ReadIndexStageFileAsync(repoRoot, file, 3)).Text);

        // Commit and DiscardWorkingTreeChanges must refuse while unresolved conflict exists.
        var commitAttempt = await service.CommitAsync(repoRoot, "should not commit conflict");
        Assert.False(commitAttempt.Succeeded);
        Assert.NotNull(commitAttempt.UpdatedSnapshot);
        Assert.Single(commitAttempt.UpdatedSnapshot!.MergeConflicts);

        var discardAttempt = await service.DiscardWorkingTreeChangesAsync(repoRoot, [file]);
        Assert.False(discardAttempt.Succeeded);
        Assert.Single(discardAttempt.UpdatedSnapshot!.MergeConflicts);
    }

    [Fact]
    public async Task CommitValidation_RejectsEmptyMessageAndNoStagedChanges()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();
        WriteRepoFile(repoRoot, "a.txt", "content\n");

        // No staged changes -> rejected.
        var noStaged = await service.CommitAsync(repoRoot, "valid message");
        Assert.False(noStaged.Succeeded);
        Assert.Contains("no staged changes", noStaged.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(noStaged.UpdatedSnapshot!.UntrackedFiles);

        // Stage file, then try empty / whitespace messages -> rejected without clearing staged changes!
        Assert.True((await service.StageAsync(repoRoot, ["a.txt"])).Succeeded);

        var emptyMsg = await service.CommitAsync(repoRoot, "");
        Assert.False(emptyMsg.Succeeded);
        Assert.Single(emptyMsg.UpdatedSnapshot!.StagedChanges);

        var whitespaceMsg = await service.CommitAsync(repoRoot, "   \r\n\t  ");
        Assert.False(whitespaceMsg.Succeeded);
        Assert.Single(whitespaceMsg.UpdatedSnapshot!.StagedChanges);
    }

    [Fact]
    public async Task UntrackedFiles_AreNotSilentlyDeletedByDiscard_AndRequireExplicitDeleteUntrackedFile()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();
        var trackedPath = WriteRepoFile(repoRoot, "tracked.txt", "v1\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "init")).Succeeded);

        var untrackedPath = WriteRepoFile(repoRoot, "scratch.txt", "do not lose me\n");

        // DiscardWorkingTreeChangesAsync must refuse untracked file and preserve it on disk.
        var discardUntracked = await service.DiscardWorkingTreeChangesAsync(repoRoot, ["scratch.txt"]);
        Assert.False(discardUntracked.Succeeded);
        Assert.True(File.Exists(untrackedPath));
        Assert.Single(discardUntracked.UpdatedSnapshot!.UntrackedFiles);

        // DeleteUntrackedFileAsync must refuse to delete a tracked file!
        var deleteTracked = await service.DeleteUntrackedFileAsync(repoRoot, "tracked.txt");
        Assert.False(deleteTracked.Succeeded);
        Assert.True(File.Exists(trackedPath));

        // DeleteUntrackedFileAsync deletes confirmed untracked file and refreshes real status.
        var deleteUntracked = await service.DeleteUntrackedFileAsync(repoRoot, "scratch.txt");
        Assert.True(deleteUntracked.Succeeded, deleteUntracked.ErrorMessage);
        Assert.False(File.Exists(untrackedPath));
        Assert.Empty(deleteUntracked.UpdatedSnapshot!.UntrackedFiles);
    }

    [Fact]
    public async Task NestedRepositories_DiscoverRepositoryRoot_PrefersLongestInnerMatch()
    {
        var outerRoot = InitTempRepo();
        var innerDir = Path.Combine(outerRoot, "packages", "inner-repo");
        Directory.CreateDirectory(innerDir);
        RunGitRaw(innerDir, "init", "-b", "main");
        RunGitRaw(innerDir, "config", "user.name", "AwA Test");
        RunGitRaw(innerDir, "config", "user.email", "test@awacode.local");

        var outerFile = WriteRepoFile(outerRoot, "src/Outer.cs", "// outer\n");
        var innerFile = WriteRepoFile(innerDir, "src/Inner.cs", "// inner\n");
        var innerNonExistentChild = Path.Combine(innerDir, "future-dir", "NewFile.cs");

        var service = new GitRepositoryService();

        var discoveredOuter = await service.DiscoverRepositoryRootAsync(outerFile);
        var discoveredInner = await service.DiscoverRepositoryRootAsync(innerFile);
        var discoveredFutureInner = await service.DiscoverRepositoryRootAsync(innerNonExistentChild);

        Assert.NotNull(discoveredOuter);
        Assert.NotNull(discoveredInner);
        Assert.Equal(Path.GetFullPath(RunGitRaw(outerRoot, "rev-parse", "--show-toplevel").Trim()), discoveredOuter);
        Assert.Equal(Path.GetFullPath(RunGitRaw(innerDir, "rev-parse", "--show-toplevel").Trim()), discoveredInner);
        Assert.Equal(discoveredInner, discoveredFutureInner);
        Assert.StartsWith(discoveredOuter + Path.DirectorySeparatorChar, discoveredInner, StringComparison.Ordinal);

        // Also validate pure longest-path segment boundary matcher (including symlinked /var vs /private/var roots).
        var siblingDir = Path.Combine(outerRoot, "packages", "inner-repo-extra");
        var roots = new[] { discoveredOuter!, discoveredInner!, siblingDir };

        Assert.Equal(discoveredInner, GitRepositoryService.MatchLongestRepositoryRoot(innerFile, roots));
        Assert.Equal(
            Path.GetFullPath(siblingDir),
            GitRepositoryService.MatchLongestRepositoryRoot(Path.Combine(siblingDir, "a.cs"), roots));
        Assert.Equal(discoveredOuter, GitRepositoryService.MatchLongestRepositoryRoot(outerFile, roots));
        Assert.Null(GitRepositoryService.MatchLongestRepositoryRoot(Path.Combine(Path.GetTempPath(), "unrelated.cs"), roots));
    }

    [Fact]
    public async Task DetachedHead_UpstreamAheadBehind_AndBinaryOrEmptyBlobs()
    {
        // Setup bare remote + local clone in isolated temp dirs to test upstream + ahead/behind.
        var remoteDir = CreateTempDirectory("awacode-git-remote-");
        RunGitRaw(remoteDir.FullName, "init", "--bare", "-b", "main");

        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoRoot, "empty.txt", string.Empty);
        WriteRepoBytes(repoRoot, "image.bin", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
        WriteRepoFile(repoRoot, "utf8bom.txt", "hello");
        File.WriteAllBytes(
            Path.Combine(repoRoot, "utf8bom.txt"),
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("带BOM文本\n")]);

        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "first")).Succeeded);

        RunGitRaw(repoRoot, "remote", "add", "origin", remoteDir.FullName);
        RunGitRaw(repoRoot, "push", "-u", "origin", "main");

        // Make 2 local commits ahead of origin/main.
        WriteRepoFile(repoRoot, "ahead.txt", "1\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "ahead 1")).Succeeded);

        WriteRepoFile(repoRoot, "ahead.txt", "2\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "ahead 2")).Succeeded);

        var statusWithUpstream = await service.GetStatusAsync(repoRoot);
        Assert.Equal("main", statusWithUpstream.BranchName);
        Assert.False(statusWithUpstream.IsDetachedHead);
        Assert.Equal("origin/main", statusWithUpstream.UpstreamBranch);
        Assert.Equal(2, statusWithUpstream.AheadCount);
        Assert.Equal(0, statusWithUpstream.BehindCount);

        // Verify empty text blob, binary blob, and UTF-8 BOM text blob.
        var emptyBlob = await service.ReadHeadFileAsync(repoRoot, "empty.txt");
        Assert.True(emptyBlob.Exists);
        Assert.False(emptyBlob.IsBinary);
        Assert.Equal(string.Empty, emptyBlob.Text);

        var binaryBlob = await service.ReadHeadFileAsync(repoRoot, "image.bin");
        Assert.True(binaryBlob.Exists);
        Assert.True(binaryBlob.IsBinary);
        Assert.Equal(string.Empty, binaryBlob.Text);

        var bomBlob = await service.ReadHeadFileAsync(repoRoot, "utf8bom.txt");
        Assert.True(bomBlob.Exists);
        Assert.False(bomBlob.IsBinary);
        Assert.Equal("带BOM文本\n", bomBlob.Text);

        // Verify detached HEAD handling.
        RunGitRaw(repoRoot, "checkout", "--detach", "HEAD");
        var detachedStatus = await service.GetStatusAsync(repoRoot);
        Assert.True(detachedStatus.IsDetachedHead);
        Assert.NotNull(detachedStatus.HeadOid);
        Assert.NotNull(detachedStatus.BranchName);
        Assert.Contains("detached", detachedStatus.BranchName!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(detachedStatus.HeadOid![..7], detachedStatus.BranchName!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArgumentInjectionPaths_PathTraversalRejection_AndConcurrentWriteSerialization()
    {
        var repoRoot = InitTempRepo();
        var diagnosticSink = new InMemoryDiagnosticSink();
        var service = new GitRepositoryService(diagnostics: diagnosticSink);

        // Dash-prefixed filename must be handled safely via `--` separator without option injection.
        const string dashFile = "-flag-like.txt";
        WriteRepoFile(repoRoot, dashFile, "safe dash content\n");

        var stageDash = await service.StageAsync(repoRoot, [dashFile]);
        Assert.True(stageDash.Succeeded, stageDash.ErrorMessage);
        Assert.Single(stageDash.UpdatedSnapshot!.StagedChanges, c => c.RelativePath == dashFile);

        var dashIndex = await service.ReadIndexFileAsync(repoRoot, dashFile);
        Assert.True(dashIndex.Exists);
        Assert.Equal("safe dash content\n", dashIndex.Text);

        Assert.True((await service.CommitAsync(repoRoot, "add dash file")).Succeeded);
        var dashHead = await service.ReadHeadFileAsync(repoRoot, dashFile);
        Assert.True(dashHead.Exists);
        Assert.Equal("safe dash content\n", dashHead.Text);

        // Path traversal and .git metadata paths must be rejected.
        Assert.False((await service.StageAsync(repoRoot, ["../outside.txt"])).Succeeded);
        Assert.False((await service.StageAsync(repoRoot, [".git/config"])).Succeeded);
        Assert.False((await service.DeleteUntrackedFileAsync(repoRoot, "../outside.txt")).Succeeded);
        Assert.False((await service.ReadHeadFileAsync(repoRoot, "../outside.txt")).Exists);

        // Concurrent write serialization: staging 8 distinct files simultaneously must never hit index.lock races.
        var parallelFiles = Enumerable.Range(1, 8).Select(i => $"concurrent-{i}.txt").ToArray();
        foreach (var f in parallelFiles)
            WriteRepoFile(repoRoot, f, $"payload-{f}\n");

        var results = await Task.WhenAll(parallelFiles.Select(f => service.StageAsync(repoRoot, [f])));
        Assert.All(results, r => Assert.True(r.Succeeded, r.ErrorMessage));

        var finalStatus = await service.GetStatusAsync(repoRoot);
        Assert.Equal(parallelFiles.Length, finalStatus.StagedChanges.Count);

        // UnstageAllAsync works cleanly after HEAD exists too.
        var unstageAll = await service.UnstageAllAsync(repoRoot);
        Assert.True(unstageAll.Succeeded, unstageAll.ErrorMessage);
        Assert.Empty(unstageAll.UpdatedSnapshot!.StagedChanges);
        Assert.Equal(parallelFiles.Length, unstageAll.UpdatedSnapshot.UntrackedFiles.Count);

        // Verify diagnostics were captured under the sanitized "git" category.
        var entries = diagnosticSink.Snapshot();
        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.Equal(GitRepositoryService.DiagnosticCategory, e.Category));
    }

    [Fact]
    public void PorcelainV2Parser_ParsesAllRecordTypesBranchMetadataConflictsRenamesAndSpaces()
    {
        var repoRoot = Path.Combine(Path.GetTempPath(), "awacode-parser-virtual-repo");
        var zeroPayload = string.Join('\0',
        [
            "# branch.oid 0123456789abcdef0123456789abcdef01234567",
            "# branch.head feature/中文分支",
            "# branch.upstream origin/feature/中文分支",
            "# branch.ab +3 -2",
            "1 MM N... 100644 100644 100644 1111111 2222222  leading and inner spaces/文件.cs",
            "2 RM N... 100644 100644 100644 3333333 4444444 R095 new dir/新 名称.txt",
            "? old name starting like untracked.txt",
            "2 C. N... 100644 100644 100644 5555555 6666666 C100 copied/file.txt",
            "origin/file.txt",
            "u AA N... 000000 100644 100644 100644 0000000000000000000000000000000000000000 aaaaaaa bbbbbbb conflicts/both added.txt",
            "? untracked dir/未跟踪 文件.md",
            "! ignored/output.bin",
            string.Empty,
        ]);

        var snapshot = GitPorcelainV2Parser.Parse(repoRoot, Encoding.UTF8.GetBytes(zeroPayload));

        Assert.True(snapshot.IsGitAvailable);
        Assert.True(snapshot.IsRepository);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", snapshot.HeadOid);
        Assert.Equal("feature/中文分支", snapshot.BranchName);
        Assert.Equal("origin/feature/中文分支", snapshot.UpstreamBranch);
        Assert.Equal(3, snapshot.AheadCount);
        Assert.Equal(2, snapshot.BehindCount);
        Assert.False(snapshot.IsDetachedHead);
        Assert.False(snapshot.IsInitialBranch);

        // Staged: MM file, RM rename, C. copy = 3
        Assert.Equal(3, snapshot.StagedChanges.Count);
        Assert.Equal(" leading and inner spaces/文件.cs", snapshot.StagedChanges[0].RelativePath);
        Assert.Equal(GitFileChangeKind.Modified, snapshot.StagedChanges[0].Kind);
        Assert.True(snapshot.StagedChanges[0].IsStaged);

        Assert.Equal("new dir/新 名称.txt", snapshot.StagedChanges[1].RelativePath);
        Assert.Equal("? old name starting like untracked.txt", snapshot.StagedChanges[1].OriginalRelativePath);
        Assert.Equal(GitFileChangeKind.Renamed, snapshot.StagedChanges[1].Kind);

        Assert.Equal("copied/file.txt", snapshot.StagedChanges[2].RelativePath);
        Assert.Equal("origin/file.txt", snapshot.StagedChanges[2].OriginalRelativePath);
        Assert.Equal(GitFileChangeKind.Copied, snapshot.StagedChanges[2].Kind);

        // Working tree: MM file + RM worktree edit = 2
        Assert.Equal(2, snapshot.WorkingTreeChanges.Count);
        Assert.Equal(" leading and inner spaces/文件.cs", snapshot.WorkingTreeChanges[0].RelativePath);
        Assert.Equal("new dir/新 名称.txt", snapshot.WorkingTreeChanges[1].RelativePath);
        Assert.Null(snapshot.WorkingTreeChanges[1].OriginalRelativePath);
        Assert.Equal(GitFileChangeKind.Modified, snapshot.WorkingTreeChanges[1].Kind);

        // Untracked: only the real `?` entry (NOT the rename's origPath!)
        var untracked = Assert.Single(snapshot.UntrackedFiles);
        Assert.Equal("untracked dir/未跟踪 文件.md", untracked.RelativePath);

        // Conflict: AA with null base OID (all-zero) and preserved ours/theirs OIDs.
        var conflict = Assert.Single(snapshot.MergeConflicts);
        Assert.Equal("conflicts/both added.txt", conflict.RelativePath);
        Assert.Equal(GitFileChangeKind.Unmerged, conflict.Kind);
        Assert.Equal("AA", conflict.StatusCode);
        Assert.NotNull(conflict.Conflict);
        Assert.Null(conflict.Conflict!.BaseOid);
        Assert.Equal("aaaaaaa", conflict.Conflict.OursOid);
        Assert.Equal("bbbbbbb", conflict.Conflict.TheirsOid);
    }

    [Fact]
    public async Task UnbornHead_UnstageAll_PreservesAllWorkingTreeFiles()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();

        var fileA = WriteRepoFile(repoRoot, "a.txt", "alpha\n");
        var fileB = WriteRepoFile(repoRoot, "sub/b.txt", "beta\n");

        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        WriteRepoFile(repoRoot, "a.txt", "alpha-modified-after-stage\n");

        var unstageAll = await service.UnstageAllAsync(repoRoot);
        Assert.True(unstageAll.Succeeded, unstageAll.ErrorMessage);
        Assert.Empty(unstageAll.UpdatedSnapshot!.StagedChanges);
        Assert.Equal(2, unstageAll.UpdatedSnapshot.UntrackedFiles.Count);
        Assert.Equal("alpha-modified-after-stage\n", await File.ReadAllTextAsync(fileA));
        Assert.Equal("beta\n", await File.ReadAllTextAsync(fileB));
    }

    [Fact]
    public async Task DiscardWorkingTreeChanges_RestoresDeletedTrackedFile_FromIndex()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();
        var fullPath = WriteRepoFile(repoRoot, "keep.txt", "v1\n");

        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "init")).Succeeded);

        // Stage v2 in index, then delete file from disk -> index has v2, worktree deleted (.D).
        WriteRepoFile(repoRoot, "keep.txt", "v2-staged\n");
        Assert.True((await service.StageAsync(repoRoot, ["keep.txt"])).Succeeded);
        File.Delete(fullPath);

        var beforeDiscard = await service.GetStatusAsync(repoRoot);
        Assert.Single(beforeDiscard.StagedChanges, c => c.RelativePath == "keep.txt" && c.Kind == GitFileChangeKind.Modified);
        Assert.Single(beforeDiscard.WorkingTreeChanges, c => c.RelativePath == "keep.txt" && c.Kind == GitFileChangeKind.Deleted);

        var discard = await service.DiscardWorkingTreeChangesAsync(repoRoot, ["keep.txt"]);
        Assert.True(discard.Succeeded, discard.ErrorMessage);
        Assert.True(File.Exists(fullPath));
        Assert.Equal("v2-staged\n", await File.ReadAllTextAsync(fullPath));
        Assert.Empty(discard.UpdatedSnapshot!.WorkingTreeChanges);
        Assert.Single(discard.UpdatedSnapshot.StagedChanges, c => c.RelativePath == "keep.txt");
    }

    [Fact]
    public async Task CoalescedConcurrentStatusReads_AndCancellation_BehaveDeterministically()
    {
        var repoRoot = InitTempRepo();
        var service = new GitRepositoryService();
        WriteRepoFile(repoRoot, "one.txt", "1\n");
        WriteRepoFile(repoRoot, "two.txt", "2\n");

        var snapshots = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => service.GetStatusAsync(repoRoot)));

        Assert.All(snapshots, s =>
        {
            Assert.True(s.IsGitAvailable);
            Assert.True(s.IsRepository);
            Assert.Equal(2, s.UntrackedFiles.Count);
        });

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetStatusAsync(repoRoot, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DiscoverRepositoryRootAsync(repoRoot, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadHeadFileAsync(repoRoot, "one.txt", cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StageAllAsync(repoRoot, cancelled.Token));
    }

    public void Dispose()
    {
        foreach (var dir in tempDirectories)
        {
            if (!dir.Exists)
                continue;

            try
            {
                ClearReadOnlyAttributes(dir);
                dir.Delete(recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void ClearReadOnlyAttributes(DirectoryInfo root)
    {
        foreach (var info in root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                info.Attributes &= ~FileAttributes.ReadOnly;
        }
    }
}
