using System.Diagnostics;
using System.Text;
using AwA.Code.Core.Git;

namespace AwA.Code.Tests;

public sealed class GitProCoreTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-git-pro-")
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private string InitTempRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory();
        RunGitRaw(dir.FullName, "init", "-b", initialBranch);
        RunGitRaw(dir.FullName, "config", "user.name", "AwA Pro Tester");
        RunGitRaw(dir.FullName, "config", "user.email", "pro@awacode.local");
        RunGitRaw(dir.FullName, "config", "commit.gpgsign", "false");
        RunGitRaw(dir.FullName, "config", "tag.gpgsign", "false");
        return dir.FullName;
    }

    private string InitBareRemoteRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory("awacode-git-remote-");
        RunGitRaw(dir.FullName, "init", "--bare", "-b", initialBranch);
        return dir.FullName;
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

    // -------------------------------------------------------------------------
    // 1. Branches: List, Create+Checkout, Switch, Delete, Ahead/Behind vs Bare Remote
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Branches_ListCreateSwitchDelete_AndAheadBehindAgainstBareRemote()
    {
        var remoteDir = InitBareRemoteRepo("main");
        var repoA = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoA, "README.md", "# Initial\n");
        Assert.True((await service.StageAllAsync(repoA)).Succeeded);
        Assert.True((await service.CommitAsync(repoA, "Initial commit \"quoted\" 中文")).Succeeded);

        RunGitRaw(repoA, "remote", "add", "origin", remoteDir);
        var pushInit = await service.PushAsync(repoA, setUpstream: true);
        Assert.True(pushInit.Succeeded, pushInit.ErrorMessage);

        // Clone a second repo against the same bare remote to create remote commits & a remote-only branch.
        var repoB = CreateTempDirectory("awacode-git-clone-").FullName;
        RunGitRaw(Path.GetDirectoryName(repoB)!, "clone", remoteDir, repoB);
        RunGitRaw(repoB, "config", "user.name", "Peer Dev");
        RunGitRaw(repoB, "config", "user.email", "peer@awacode.local");
        RunGitRaw(repoB, "config", "commit.gpgsign", "false");

        // Create remote commit on main (making repoA behind by 1) and a remote-only branch `feature/remote-only`.
        WriteRepoFile(repoB, "remote.txt", "from remote\n");
        RunGitRaw(repoB, "add", "remote.txt");
        RunGitRaw(repoB, "commit", "-m", "Remote commit on main");
        RunGitRaw(repoB, "push", "origin", "main");

        RunGitRaw(repoB, "checkout", "-b", "feature/remote-only");
        WriteRepoFile(repoB, "remote-branch.txt", "hello remote branch\n");
        RunGitRaw(repoB, "add", "remote-branch.txt");
        RunGitRaw(repoB, "commit", "-m", "Remote feature branch");
        RunGitRaw(repoB, "push", "-u", "origin", "feature/remote-only");

        // Create two local commits on repoA's main so repoA is ahead 2, behind 1 after fetch.
        WriteRepoFile(repoA, "local1.txt", "1\n");
        Assert.True((await service.StageAllAsync(repoA)).Succeeded);
        Assert.True((await service.CommitAsync(repoA, "Local commit 1")).Succeeded);

        WriteRepoFile(repoA, "local2.txt", "2\n");
        Assert.True((await service.StageAllAsync(repoA)).Succeeded);
        Assert.True((await service.CommitAsync(repoA, "Local commit 2")).Succeeded);

        Assert.True((await service.FetchAsync(repoA, prune: true)).Succeeded);

        var branches = await service.GetBranchesAsync(repoA);
        var mainBranch = Assert.Single(branches, b => !b.IsRemote && b.Name == "main");
        Assert.True(mainBranch.IsCurrent);
        Assert.Equal("refs/heads/main", mainBranch.FullRefName);
        Assert.Equal("origin/main", mainBranch.Upstream);
        Assert.Equal(2, mainBranch.Ahead);
        Assert.Equal(1, mainBranch.Behind);
        Assert.Equal("Local commit 2", mainBranch.TipSubject);
        Assert.False(string.IsNullOrWhiteSpace(mainBranch.TipHash));

        // Remote branches are discovered (and symbolic origin/HEAD is filtered out).
        Assert.Contains(branches, b => b.IsRemote && b.Name == "origin/feature/remote-only");
        Assert.DoesNotContain(branches, b => b.FullRefName.EndsWith("/HEAD", StringComparison.Ordinal));

        // Create and checkout a new branch from HEAD~1.
        var createRes = await service.CreateAndCheckoutBranchAsync(repoA, "feature/work", startPoint: "HEAD~1");
        Assert.True(createRes.Succeeded, createRes.ErrorMessage);
        Assert.Equal("feature/work", createRes.UpdatedSnapshot!.BranchName);

        // Refuses deleting the currently checked-out branch cleanly.
        var delCurrent = await service.DeleteBranchAsync(repoA, "feature/work");
        Assert.False(delCurrent.Succeeded);
        Assert.Contains("currently checked-out", delCurrent.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Rejects leading '-' option injection safely.
        var badBranch = await service.CreateAndCheckoutBranchAsync(repoA, "--orphan-evil");
        Assert.False(badBranch.Succeeded);
        Assert.Contains("-", badBranch.ErrorMessage!, StringComparison.Ordinal);

        // Checkout remote-tracking branch auto-creates and tracks local branch.
        var checkoutRemote = await service.CheckoutBranchAsync(repoA, "origin/feature/remote-only");
        Assert.True(checkoutRemote.Succeeded, checkoutRemote.ErrorMessage);
        Assert.Equal("feature/remote-only", checkoutRemote.UpdatedSnapshot!.BranchName);
        Assert.Equal("origin/feature/remote-only", checkoutRemote.UpdatedSnapshot.UpstreamBranch);
        Assert.True(File.Exists(Path.Combine(repoA, "remote-branch.txt")));

        // Switch back to main and delete `feature/work`.
        var switchMain = await service.CheckoutBranchAsync(repoA, "main");
        Assert.True(switchMain.Succeeded, switchMain.ErrorMessage);
        Assert.Equal("main", switchMain.UpdatedSnapshot!.BranchName);

        var deleteWork = await service.DeleteBranchAsync(repoA, "feature/work", force: true);
        Assert.True(deleteWork.Succeeded, deleteWork.ErrorMessage);

        var branchesAfter = await service.GetBranchesAsync(repoA);
        Assert.DoesNotContain(branchesAfter, b => !b.IsRemote && b.Name == "feature/work");
    }

    // -------------------------------------------------------------------------
    // 2. Stash: Push (with Untracked), List, Apply, Pop, Drop
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Stash_CreateWithUntracked_ListApplyPopAndDrop()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoRoot, "app.txt", "v1\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Initial")).Succeeded);

        // Modify tracked file + add untracked file, then stash with includeUntracked: true.
        WriteRepoFile(repoRoot, "app.txt", "v1-stashed\n");
        WriteRepoFile(repoRoot, "scratch.txt", "untracked stash content\n");

        var stash1 = await service.CreateStashAsync(repoRoot, message: "WIP: 保存草稿", includeUntracked: true);
        Assert.True(stash1.Succeeded, stash1.ErrorMessage);
        Assert.False(stash1.UpdatedSnapshot!.HasChanges);
        Assert.False(File.Exists(Path.Combine(repoRoot, "scratch.txt")));
        Assert.Equal("v1\n", File.ReadAllText(Path.Combine(repoRoot, "app.txt")));

        // Create a second stash (tracked change only).
        WriteRepoFile(repoRoot, "app.txt", "v1-second-stash\n");
        var stash2 = await service.CreateStashAsync(repoRoot, message: "Second stash", includeUntracked: false);
        Assert.True(stash2.Succeeded, stash2.ErrorMessage);

        var stashes = await service.GetStashesAsync(repoRoot);
        Assert.Equal(2, stashes.Count);
        Assert.Equal(0, stashes[0].Index);
        Assert.Equal("stash@{0}", stashes[0].RefName);
        Assert.Equal("main", stashes[0].BranchName);
        Assert.Contains("Second stash", stashes[0].Message, StringComparison.Ordinal);
        Assert.NotNull(stashes[0].CreatedAt);

        Assert.Equal(1, stashes[1].Index);
        Assert.Equal("stash@{1}", stashes[1].RefName);
        Assert.Contains("WIP: 保存草稿", stashes[1].Message, StringComparison.Ordinal);

        // Apply stash@{0} (keeps entry in stash list).
        var applyRes = await service.ApplyStashAsync(repoRoot, "stash@{0}");
        Assert.True(applyRes.Succeeded, applyRes.ErrorMessage);
        Assert.Equal("v1-second-stash\n", File.ReadAllText(Path.Combine(repoRoot, "app.txt")));
        Assert.Equal(2, (await service.GetStashesAsync(repoRoot)).Count);

        // Drop stash@{0}, discard working tree change, then Pop the remaining stash (which had untracked file!).
        var dropRes = await service.DropStashAsync(repoRoot, "stash@{0}");
        Assert.True(dropRes.Succeeded, dropRes.ErrorMessage);
        Assert.Single(await service.GetStashesAsync(repoRoot));

        Assert.True((await service.DiscardWorkingTreeChangesAsync(repoRoot, ["app.txt"])).Succeeded);

        var popRes = await service.PopStashAsync(repoRoot, "stash@{0}");
        Assert.True(popRes.Succeeded, popRes.ErrorMessage);
        Assert.Empty(await service.GetStashesAsync(repoRoot));
        Assert.Equal("v1-stashed\n", File.ReadAllText(Path.Combine(repoRoot, "app.txt")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "scratch.txt")));
        Assert.Equal("untracked stash content\n", File.ReadAllText(Path.Combine(repoRoot, "scratch.txt")));

        // Invalid stash ref with leading '-' is cleanly rejected.
        var invalidDrop = await service.DropStashAsync(repoRoot, "--all");
        Assert.False(invalidDrop.Succeeded);
    }

    // -------------------------------------------------------------------------
    // 3. Remote Sync (Push -u / Fetch / Pull), Amend, Undo Last Commit, Commit Files & Blobs
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RemoteSync_Amend_UndoLastCommit_AndCommitFileInspection()
    {
        var remoteDir = InitBareRemoteRepo("main");
        var repoA = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoA, "core.cs", "class Core { int V = 1; }\n");
        WriteRepoFile(repoA, "to_delete.txt", "bye\n");
        Assert.True((await service.StageAllAsync(repoA)).Succeeded);
        Assert.True((await service.CommitAsync(repoA, "Initial commit")).Succeeded);

        // UndoLastCommitAsync MUST fail cleanly on the initial commit (no parent).
        var undoInitial = await service.UndoLastCommitAsync(repoA);
        Assert.False(undoInitial.Succeeded);
        Assert.Contains("initial commit", undoInitial.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Push initial commit with -u.
        RunGitRaw(repoA, "remote", "add", "origin", remoteDir);
        var pushRes = await service.PushAsync(repoA, setUpstream: true);
        Assert.True(pushRes.Succeeded, pushRes.ErrorMessage);

        // Clone repoB, commit & push a change to remote.
        var repoB = CreateTempDirectory("awacode-git-sync-").FullName;
        RunGitRaw(Path.GetDirectoryName(repoB)!, "clone", remoteDir, repoB);
        RunGitRaw(repoB, "config", "user.name", "Remote Author");
        RunGitRaw(repoB, "config", "user.email", "remote@awacode.local");
        RunGitRaw(repoB, "config", "commit.gpgsign", "false");

        WriteRepoFile(repoB, "from_remote.txt", "pulled content\n");
        RunGitRaw(repoB, "add", "from_remote.txt");
        RunGitRaw(repoB, "commit", "-m", "Add remote file");
        RunGitRaw(repoB, "push", "origin", "main");

        // Fetch and Pull into repoA.
        var fetchRes = await service.FetchAsync(repoA);
        Assert.True(fetchRes.Succeeded, fetchRes.ErrorMessage);
        Assert.Equal(1, fetchRes.UpdatedSnapshot!.BehindCount);

        var pullRes = await service.PullAsync(repoA, rebase: false);
        Assert.True(pullRes.Succeeded, pullRes.ErrorMessage);
        Assert.Equal(0, pullRes.UpdatedSnapshot!.BehindCount);
        Assert.True(File.Exists(Path.Combine(repoA, "from_remote.txt")));

        // Create a commit modifying core.cs, adding extra.cs, deleting to_delete.txt, then Amend it.
        WriteRepoFile(repoA, "core.cs", "class Core { int V = 2; }\n");
        WriteRepoFile(repoA, "extra.cs", "class Extra {}\n");
        File.Delete(Path.Combine(repoA, "to_delete.txt"));
        Assert.True((await service.StageAllAsync(repoA)).Succeeded);
        Assert.True((await service.CommitAsync(repoA, "Draft message")).Succeeded);

        // Amend with new message and additional staged tweak.
        WriteRepoFile(repoA, "core.cs", "class Core { int V = 3; }\n");
        Assert.True((await service.StageAsync(repoA, ["core.cs"])).Succeeded);
        var amendMsg = await service.AmendCommitAsync(repoA, "Refined commit message");
        Assert.True(amendMsg.Succeeded, amendMsg.ErrorMessage);

        var commitsAfterAmend = await service.GetRecentCommitsAsync(repoA, 5);
        Assert.Equal("Refined commit message", commitsAfterAmend[0].Subject);
        var headHash = commitsAfterAmend[0].Oid;

        // Amend with --no-edit preserves exact message while folding new staged file.
        WriteRepoFile(repoA, "extra.cs", "class Extra { int X = 42; }\n");
        Assert.True((await service.StageAsync(repoA, ["extra.cs"])).Succeeded);
        var amendNoEdit = await service.AmendCommitAsync(repoA, message: null);
        Assert.True(amendNoEdit.Succeeded, amendNoEdit.ErrorMessage);

        var commitsAfterNoEdit = await service.GetRecentCommitsAsync(repoA, 5);
        Assert.Equal("Refined commit message", commitsAfterNoEdit[0].Subject);
        Assert.NotEqual(headHash, commitsAfterNoEdit[0].Oid);
        var amendedHash = commitsAfterNoEdit[0].Oid;

        // Inspect commit files and read before/after blobs!
        var commitFiles = await service.GetCommitFilesAsync(repoA, amendedHash);
        Assert.Contains(commitFiles, f => f.RelativePath == "core.cs" && f.Kind == GitFileChangeKind.Modified);
        Assert.Contains(commitFiles, f => f.RelativePath == "extra.cs" && f.Kind == GitFileChangeKind.Added);
        Assert.Contains(commitFiles, f => f.RelativePath == "to_delete.txt" && f.Kind == GitFileChangeKind.Deleted);

        var afterCore = await service.ReadCommitFileAsync(repoA, amendedHash, "core.cs");
        var beforeCore = await service.ReadCommitParentFileAsync(repoA, amendedHash, "core.cs");
        Assert.True(afterCore.Exists);
        Assert.True(beforeCore.Exists);
        Assert.Contains("V = 3", afterCore.Text, StringComparison.Ordinal);
        Assert.Contains("V = 1", beforeCore.Text, StringComparison.Ordinal);

        var beforeExtra = await service.ReadCommitParentFileAsync(repoA, amendedHash, "extra.cs");
        Assert.False(beforeExtra.Exists); // Newly added in this commit!

        // UndoLastCommitAsync (`git reset --soft HEAD~1`) keeps changes staged and moves HEAD back!
        var undoRes = await service.UndoLastCommitAsync(repoA);
        Assert.True(undoRes.Succeeded, undoRes.ErrorMessage);
        Assert.True(undoRes.UpdatedSnapshot!.StagedChanges.Count >= 3);
        var commitsAfterUndo = await service.GetRecentCommitsAsync(repoA, 5);
        Assert.Equal("Add remote file", commitsAfterUndo[0].Subject);
    }

    // -------------------------------------------------------------------------
    // 4. Line-Level Diff Hunks (Added, Modified, Deleted, Untracked)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WorkingTreeLineChanges_DetectsAddedModifiedDeletedAndUntrackedLines()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();

        var initialLines = string.Join('\n',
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
        WriteRepoFile(repoRoot, "sample.txt", initialLines);
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Base 10 lines")).Succeeded);

        // Clean tracked file returns empty changes.
        Assert.Empty(await service.GetWorkingTreeLineChangesAsync(repoRoot, "sample.txt"));

        // Edit sample.txt:
        // - Modify line 2 ("line 2" -> "line 2 MODIFIED")
        // - Delete line 5 ("line 5" removed -> anchor at line 4)
        // - Insert 2 added lines after line 8 (new lines 8..9)
        var editedLines = string.Join('\n',
        [
            "line 1",
            "line 2 MODIFIED",
            "line 3",
            "line 4",
            "line 6",
            "line 7",
            "line 8",
            "added A",
            "added B",
            "line 9",
            "line 10",
            "",
        ]);
        WriteRepoFile(repoRoot, "sample.txt", editedLines);

        var hunks = await service.GetWorkingTreeLineChangesAsync(repoRoot, "sample.txt");
        Assert.Equal(3, hunks.Count);
        Assert.Equal(new GitLineChange(2, 2, GitLineChangeKind.Modified), hunks[0]);
        Assert.Equal(new GitLineChange(4, 4, GitLineChangeKind.Deleted), hunks[1]);
        Assert.Equal(new GitLineChange(8, 9, GitLineChangeKind.Added), hunks[2]);

        // Untracked file returns a single Added range covering 1..N.
        WriteRepoFile(repoRoot, "brand_new.cs", "a\nb\nc\nd\n");
        var untrackedChanges = await service.GetWorkingTreeLineChangesAsync(repoRoot, "brand_new.cs");
        var addedRange = Assert.Single(untrackedChanges);
        Assert.Equal(new GitLineChange(1, 4, GitLineChangeKind.Added), addedRange);

        // Also test top-of-file deletion anchor clamping (`@@ -1,2 +0,0 @@` -> line 1) via parser directly.
        var topDelete = GitDiffHunkParser.ParseUnifiedDiff("@@ -1,2 +0,0 @@\n-old1\n-old2\n");
        Assert.Equal([new GitLineChange(1, 1, GitLineChangeKind.Deleted)], topDelete);
    }

    // -------------------------------------------------------------------------
    // 5. Git Blame: Multi-Commit + Repeated Commit Hashes + Uncommitted Local Edit
    // -------------------------------------------------------------------------

    [Fact]
    public async Task FileBlame_MultiCommitWithRepeatedHashesAndUncommittedEdit()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoRoot, "blame_target.cs", "line1\nline2\nline3\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "First blame commit")).Succeeded);

        // Second commit by a different author modifies line 2 and adds line 4.
        RunGitRaw(repoRoot, "config", "user.name", "Second Author");
        RunGitRaw(repoRoot, "config", "user.email", "second@awacode.local");
        WriteRepoFile(repoRoot, "blame_target.cs", "line1\nline2-v2\nline3\nline4-v2\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Second blame commit")).Succeeded);

        // Local uncommitted edit appends line 5.
        WriteRepoFile(repoRoot, "blame_target.cs", "line1\nline2-v2\nline3\nline4-v2\nline5-uncommitted\n");

        var blame = await service.GetFileBlameAsync(repoRoot, "blame_target.cs");
        Assert.Equal(5, blame.Count);

        // Lines 1 & 3 share commit 1 (repeated commit hash!).
        Assert.Equal(1, blame[0].LineNumber);
        Assert.Equal("AwA Pro Tester", blame[0].Author);
        Assert.Equal("pro@awacode.local", blame[0].AuthorEmail);
        Assert.Equal("First blame commit", blame[0].Summary);
        Assert.False(blame[0].IsUncommitted);
        Assert.Equal(7, blame[0].ShortHash.Length);

        Assert.Equal(3, blame[2].LineNumber);
        Assert.Equal(blame[0].CommitHash, blame[2].CommitHash);
        Assert.Equal("AwA Pro Tester", blame[2].Author);
        Assert.Equal("First blame commit", blame[2].Summary);

        // Lines 2 & 4 share commit 2.
        Assert.Equal(2, blame[1].LineNumber);
        Assert.Equal("Second Author", blame[1].Author);
        Assert.Equal("second@awacode.local", blame[1].AuthorEmail);
        Assert.Equal("Second blame commit", blame[1].Summary);
        Assert.False(blame[1].IsUncommitted);

        Assert.Equal(4, blame[3].LineNumber);
        Assert.Equal(blame[1].CommitHash, blame[3].CommitHash);
        Assert.Equal("Second Author", blame[3].Author);

        // Line 5 is uncommitted (all-zero hash).
        Assert.Equal(5, blame[4].LineNumber);
        Assert.True(blame[4].IsUncommitted);
        Assert.Equal(new string('0', 40), blame[4].CommitHash);
        Assert.Equal(GitBlameParser.UncommittedLabel, blame[4].Author);
        Assert.Equal(GitBlameParser.UncommittedLabel, blame[4].Summary);

        // Untracked and binary files gracefully return empty list without throwing.
        WriteRepoFile(repoRoot, "untracked_blame.cs", "x\n");
        Assert.Empty(await service.GetFileBlameAsync(repoRoot, "untracked_blame.cs"));

        WriteRepoBytes(repoRoot, "binary.bin", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02]);
        Assert.True((await service.StageAsync(repoRoot, ["binary.bin"])).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Add binary")).Succeeded);
        Assert.Empty(await service.GetFileBlameAsync(repoRoot, "binary.bin"));

        // Verify omitted-header repeated commit hashes (standard `--porcelain` format) inherit metadata properly.
        const string omittedHeaderPorcelain = """
            1111111111111111111111111111111111111111 1 1 2
            author Alice
            author-mail <alice@example.com>
            author-time 1700000000
            author-tz +0800
            summary Initial porcelain
            filename demo.cs
            	line one
            1111111111111111111111111111111111111111 2 2
            	line two
            0000000000000000000000000000000000000000 3 3 1
            author Not Committed Yet
            author-mail <not.committed.yet>
            author-time 1700000100
            author-tz +0800
            summary Version of demo.cs from worktree
            filename demo.cs
            	line three
            """;
        var parsedPorcelain = GitBlameParser.Parse(omittedHeaderPorcelain);
        Assert.Equal(3, parsedPorcelain.Count);
        Assert.Equal("Alice", parsedPorcelain[1].Author);
        Assert.Equal("alice@example.com", parsedPorcelain[1].AuthorEmail);
        Assert.Equal("Initial porcelain", parsedPorcelain[1].Summary);
        Assert.Equal(TimeSpan.FromHours(8), parsedPorcelain[1].AuthorTime.Offset);
        Assert.True(parsedPorcelain[2].IsUncommitted);
        Assert.Equal(GitBlameParser.UncommittedLabel, parsedPorcelain[2].Summary);
    }

    // -------------------------------------------------------------------------
    // 6. Merge Conflicts: Real `git merge` Conflict + Diff3 + CRLF Preservation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MergeConflicts_RealGitMerge_Diff3_SingleAndAllResolutions_AndCrlfPreservation()
    {
        var repoRoot = InitTempRepo("main");
        var service = new GitRepositoryService();

        WriteRepoFile(repoRoot, "conflict.txt", "top\nshared line\nbottom\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Base conflict file")).Succeeded);

        // Create branch `feature` modifying line 2.
        Assert.True((await service.CreateAndCheckoutBranchAsync(repoRoot, "feature")).Succeeded);
        WriteRepoFile(repoRoot, "conflict.txt", "top\nincoming feature change\nbottom\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Feature change")).Succeeded);

        // Switch back to `main` and make a conflicting edit on line 2.
        Assert.True((await service.CheckoutBranchAsync(repoRoot, "main")).Succeeded);
        WriteRepoFile(repoRoot, "conflict.txt", "top\ncurrent main change\nbottom\n");
        Assert.True((await service.StageAllAsync(repoRoot)).Succeeded);
        Assert.True((await service.CommitAsync(repoRoot, "Main change")).Succeeded);

        // Trigger a REAL `git merge feature` conflict!
        int mergeExit = RunGitRawAllowFailure(repoRoot, "merge", "feature");
        Assert.NotEqual(0, mergeExit);

        var status = await service.GetStatusAsync(repoRoot);
        Assert.True(status.HasConflicts);

        var conflictText = File.ReadAllText(Path.Combine(repoRoot, "conflict.txt"));
        var blocks = GitMergeConflictParser.ParseConflicts(conflictText);
        var block = Assert.Single(blocks);
        Assert.Equal(0, block.Index);
        Assert.Equal(2, block.StartLine);
        Assert.Null(block.BaseSeparatorLine);
        Assert.Null(block.BaseContent);
        Assert.Equal("HEAD", block.CurrentLabel);
        Assert.Equal("feature", block.IncomingLabel);
        Assert.Equal("current main change", block.CurrentContent);
        Assert.Equal("incoming feature change", block.IncomingContent);

        Assert.Equal(
            "top\ncurrent main change\nbottom\n",
            GitMergeConflictParser.ResolveConflict(conflictText, 0, GitConflictResolutionKind.AcceptCurrent));
        Assert.Equal(
            "top\nincoming feature change\nbottom\n",
            GitMergeConflictParser.ResolveConflict(conflictText, 0, GitConflictResolutionKind.AcceptIncoming));
        Assert.Equal(
            "top\ncurrent main change\nincoming feature change\nbottom\n",
            GitMergeConflictParser.ResolveConflict(conflictText, 0, GitConflictResolutionKind.AcceptBoth));

        // 3-way diff3 conflict + multiple conflicts + CRLF + NO trailing newline preservation.
        const string diff3Crlf =
            "header\r\n" +
            "<<<<<<< HEAD\r\n" +
            "ours A1\r\n" +
            "ours A2\r\n" +
            "||||||| base\r\n" +
            "orig A\r\n" +
            "=======\r\n" +
            "theirs A1\r\n" +
            ">>>>>>> branch-x\r\n" +
            "middle\r\n" +
            "<<<<<<< HEAD\r\n" +
            "ours B\r\n" +
            "=======\r\n" +
            "theirs B\r\n" +
            ">>>>>>> branch-x";

        var diff3Blocks = GitMergeConflictParser.ParseConflicts(diff3Crlf);
        Assert.Equal(2, diff3Blocks.Count);

        Assert.Equal(0, diff3Blocks[0].Index);
        Assert.Equal(2, diff3Blocks[0].StartLine);
        Assert.Equal(5, diff3Blocks[0].BaseSeparatorLine);
        Assert.Equal(7, diff3Blocks[0].SeparatorLine);
        Assert.Equal(9, diff3Blocks[0].EndLine);
        Assert.Equal("HEAD", diff3Blocks[0].CurrentLabel);
        Assert.Equal("branch-x", diff3Blocks[0].IncomingLabel);
        Assert.Equal("ours A1\r\nours A2", diff3Blocks[0].CurrentContent);
        Assert.Equal("orig A", diff3Blocks[0].BaseContent);
        Assert.Equal("theirs A1", diff3Blocks[0].IncomingContent);

        Assert.Equal(1, diff3Blocks[1].Index);
        Assert.Equal(11, diff3Blocks[1].StartLine);
        Assert.Null(diff3Blocks[1].BaseSeparatorLine);
        Assert.Equal(13, diff3Blocks[1].SeparatorLine);
        Assert.Equal(15, diff3Blocks[1].EndLine);

        // Resolve only block 0 -> block 1 remains intact, CRLF preserved, no trailing newline added.
        var onlyFirstResolved = GitMergeConflictParser.ResolveConflict(diff3Crlf, 0, GitConflictResolutionKind.AcceptIncoming);
        Assert.Equal(
            "header\r\n" +
            "theirs A1\r\n" +
            "middle\r\n" +
            "<<<<<<< HEAD\r\n" +
            "ours B\r\n" +
            "=======\r\n" +
            "theirs B\r\n" +
            ">>>>>>> branch-x",
            onlyFirstResolved);

        // ResolveAllConflicts preserves CRLF and preserves lack of trailing newline at EOF.
        var allCurrent = GitMergeConflictParser.ResolveAllConflicts(diff3Crlf, GitConflictResolutionKind.AcceptCurrent);
        Assert.Equal("header\r\nours A1\r\nours A2\r\nmiddle\r\nours B", allCurrent);

        var allBoth = GitMergeConflictParser.ResolveAllConflicts(diff3Crlf, GitConflictResolutionKind.AcceptBoth);
        Assert.Equal("header\r\nours A1\r\nours A2\r\ntheirs A1\r\nmiddle\r\nours B\r\ntheirs B", allBoth);
        Assert.Empty(GitMergeConflictParser.ParseConflicts(allBoth));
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
