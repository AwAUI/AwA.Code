using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchGitProTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-gitpro-ui-")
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

    private string InitBareRemoteRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory("awacode-gitpro-remote-");
        RunGitRaw(dir.FullName, "init", "--bare", "-b", initialBranch);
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

    private Workbench CreateTestWorkbench(string initialPath, string sidebarView = "changes")
    {
        var profileDir = CreateTempDirectory("awacode-gitpro-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
    }

    // -------------------------------------------------------------------------
    // 1. Live Editor Git Gutter Hunks + git.enabled = false Clearing
    // -------------------------------------------------------------------------

    [Fact]
    public Task EditorGitGutter_PopulatesAddedModifiedDeletedHunks_AndClearsWhenGitDisabled() =>
        RunOnSingleUiThreadAsync(async ui =>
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
            var filePath = WriteRepoFile(repoRoot, "App.cs", initial);
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Base commit");

            // Modify line 2, delete line 5 (anchor 4), add 2 lines at 8..9.
            var modified = string.Join('\n',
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
            WriteRepoFile(repoRoot, "App.cs", modified);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitGutterAsync(shell.ActiveTabState.Peek()!));
            await ui.DrainUiAsync(host, shell);

            var changes = shell.ActiveEditor!.GetGitLineChanges();
            Assert.Equal(3, changes.Count);
            Assert.Equal(new CodeEditorGitLineChange(2, 2, CodeEditorGitChangeKind.Modified), changes[0]);
            Assert.Equal(new CodeEditorGitLineChange(4, 4, CodeEditorGitChangeKind.Deleted), changes[1]);
            Assert.Equal(new CodeEditorGitLineChange(8, 9, CodeEditorGitChangeKind.Added), changes[2]);

            // SCM Pro toolbar controls are mounted cleanly.
            Assert.Single(host.FindAllBySlot("scm-branch-picker"));
            Assert.Single(host.FindAllBySlot("scm-action-pull"));
            Assert.Single(host.FindAllBySlot("scm-action-push"));
            Assert.Single(host.FindAllBySlot("scm-action-fetch"));
            Assert.Single(host.FindAllBySlot("scm-action-stash"));
            Assert.Single(host.FindAllBySlot("scm-action-amend"));
            Assert.Single(host.FindAllBySlot("scm-action-undo-commit"));

            // Disabling git.enabled immediately clears editor Git gutter hunks and status-bar blame.
            await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("git.enabled", false, SettingsScope.User));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.ActiveEditor!.GetGitLineChanges());
            Assert.Null(shell.ActiveGitBlameLine);
            Assert.Empty(host.FindAllBySlot("status-git-blame"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Branch Create, Checkout, Switch, & Remote Push/Fetch Against Bare Remote
    // -------------------------------------------------------------------------

    [Fact]
    public Task Branches_CreateCheckoutSwitch_AndPushFetch_UpdateGitStatusAndUi() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var remoteDir = InitBareRemoteRepo("main");
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Program.cs", "Console.WriteLine(1);\n");
            RunGitRaw(repoRoot, "add", "Program.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial commit");
            RunGitRaw(repoRoot, "remote", "add", "origin", remoteDir);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("main", shell.GitStatus.BranchName);

            // Push initial branch with upstream + fetch against real local bare remote.
            var pushRes = await ui.PumpWhileWaitingAsync(host, shell.PushGitAsync(setUpstream: true));
            Assert.True(pushRes.Succeeded, pushRes.Message);
            var fetchRes = await ui.PumpWhileWaitingAsync(host, shell.FetchGitAsync(prune: true));
            Assert.True(fetchRes.Succeeded, fetchRes.Message);

            // Create and checkout a new feature branch.
            var createRes = await ui.PumpWhileWaitingAsync(host, shell.CreateAndCheckoutGitBranchAsync("feature/pro-ui"));
            Assert.True(createRes.Succeeded, createRes.Message);
            Assert.Equal("feature/pro-ui", shell.GitStatus.BranchName);
            await ui.DrainUiAsync(host, shell);

            var statusBranchBtn = Assert.Single(host.FindAllBySlot("status-git-branch"));
            Assert.Contains("feature/pro-ui", CollectText(statusBranchBtn));
            var scmBranchPicker = Assert.Single(host.FindAllBySlot("scm-branch-picker"));
            Assert.Contains("feature/pro-ui", CollectText(scmBranchPicker));

            var branches = await ui.PumpWhileWaitingAsync(host, shell.GetGitBranchesAsync());
            Assert.Contains(branches, b => !b.IsRemote && b.Name == "main" && !b.IsCurrent);
            Assert.Contains(branches, b => !b.IsRemote && b.Name == "feature/pro-ui" && b.IsCurrent);

            // Switch back to main.
            var checkoutMain = await ui.PumpWhileWaitingAsync(host, shell.CheckoutGitBranchAsync("main"));
            Assert.True(checkoutMain.Succeeded, checkoutMain.Message);
            Assert.Equal("main", shell.GitStatus.BranchName);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Stash Push (with Untracked) & Pop Round-Trip
    // -------------------------------------------------------------------------

    [Fact]
    public Task Stash_PushAndPop_RoundTripsDirtyWorkingTreeChangesCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "App.cs", "int v = 1;\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial");

            // Create tracked working-tree edit and an untracked file.
            WriteRepoFile(repoRoot, "App.cs", "int v = 2; // stashed\n");
            var untrackedPath = WriteRepoFile(repoRoot, "Scratch.cs", "// untracked\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.GitStatus.HasChanges);

            // Stash with includeUntracked: true.
            var pushRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.CreateGitStashAsync("WIP: Desktop stash", includeUntracked: true));
            Assert.True(pushRes.Succeeded, pushRes.Message);
            Assert.False(shell.GitStatus.HasChanges);
            Assert.False(File.Exists(untrackedPath));
            Assert.Equal("int v = 1;\n", File.ReadAllText(filePath));

            var stashes = await ui.PumpWhileWaitingAsync(host, shell.GetGitStashesAsync());
            var entry = Assert.Single(stashes);
            Assert.Equal("stash@{0}", entry.RefName);
            Assert.Contains("WIP: Desktop stash", entry.Message, StringComparison.Ordinal);

            // Pop stash@{0} restores tracked edit + untracked file cleanly.
            var popRes = await ui.PumpWhileWaitingAsync(host, shell.PopGitStashAsync("stash@{0}"));
            Assert.True(popRes.Succeeded, popRes.Message);
            Assert.Equal("int v = 2; // stashed\n", File.ReadAllText(filePath));
            Assert.True(File.Exists(untrackedPath));
            Assert.Empty(await ui.PumpWhileWaitingAsync(host, shell.GetGitStashesAsync()));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Live Status Bar Git Blame (Committed Line vs Uncommitted Edited Line)
    // -------------------------------------------------------------------------

    [Fact]
    public Task GitBlame_PopulatesActiveGitBlameLineState_ForCommittedAndUncommittedLines() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "BlameDemo.cs", "int a = 1;\nint b = 2;\nint c = 3;\n");
            RunGitRaw(repoRoot, "add", "BlameDemo.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial blame commit");

            // Add uncommitted local line 4 on disk.
            WriteRepoFile(repoRoot, "BlameDemo.cs", "int a = 1;\nint b = 2;\nint c = 3;\nint d = 4;\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitBlameAsync(shell.ActiveTabState.Peek()!, lineNumber: 1, invalidateCache: true));
            await ui.DrainUiAsync(host, shell);

            var line1Blame = shell.ActiveGitBlameLine;
            Assert.NotNull(line1Blame);
            Assert.Equal(1, line1Blame!.LineNumber);
            Assert.False(line1Blame.IsUncommitted);
            Assert.Equal("AwA Test", line1Blame.Author);
            Assert.Equal("Initial blame commit", line1Blame.Summary);

            var statusBlameEl = Assert.Single(host.FindAllBySlot("status-git-blame"));
            Assert.Equal("false", statusBlameEl.GetAttribute("data-uncommitted"));
            Assert.Contains("AwA Test", CollectText(statusBlameEl));
            Assert.Contains("Initial blame commit", CollectText(statusBlameEl));

            // Move cursor to uncommitted line 4 -> blame updates immediately from cache to IsUncommitted = true!
            shell.OnEditorCursorLineChangedForGitBlameOnUi(shell.ActiveTabState.Peek()!, 4);
            await ui.DrainUiAsync(host, shell);

            var line4Blame = shell.ActiveGitBlameLine;
            Assert.NotNull(line4Blame);
            Assert.Equal(4, line4Blame!.LineNumber);
            Assert.True(line4Blame.IsUncommitted);

            var uncommittedEl = Assert.Single(host.FindAllBySlot("status-git-blame"));
            Assert.Equal("true", uncommittedEl.GetAttribute("data-uncommitted"));
            Assert.Contains("未提交的更改", CollectText(uncommittedEl));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. Merge Conflict Action Bar + One-Click Resolution
    // -------------------------------------------------------------------------

    [Fact]
    public Task MergeConflict_SurfacesActionBar_AndOneClickResolutionRemovesMarkersCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "Merge.cs", "int top = 0;\nint value = 1;\nint bottom = 9;\n");
            RunGitRaw(repoRoot, "add", "Merge.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Base merge file");

            RunGitRaw(repoRoot, "checkout", "-b", "incoming-branch");
            WriteRepoFile(repoRoot, "Merge.cs", "int top = 0;\nint value = 200;\nint bottom = 9;\n");
            RunGitRaw(repoRoot, "add", "Merge.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Incoming value 200");

            RunGitRaw(repoRoot, "checkout", "main");
            WriteRepoFile(repoRoot, "Merge.cs", "int top = 0;\nint value = 100;\nint bottom = 9;\n");
            RunGitRaw(repoRoot, "add", "Merge.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Main value 100");

            // Create a REAL git merge conflict!
            int mergeExit = RunGitRawAllowFailure(repoRoot, "merge", "incoming-branch");
            Assert.NotEqual(0, mergeExit);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.GitStatus.HasConflicts);
            Assert.Single(host.FindAllBySlot("scm-section-conflicts"));
            Assert.Single(host.FindAllBySlot("scm-conflict-open-file"));

            var conflictBar = Assert.Single(host.FindAllBySlot("merge-conflict-bar"));
            Assert.Equal("1", conflictBar.GetAttribute("data-conflict-count"));
            Assert.Single(host.FindAllBySlot("merge-conflict-accept-current"));
            Assert.Single(host.FindAllBySlot("merge-conflict-accept-incoming"));
            Assert.Single(host.FindAllBySlot("merge-conflict-accept-both"));

            // Resolve conflict 0 with AcceptIncoming -> zero leftover markers and conflict bar disappears!
            var activeTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.ResolveGitConflictOnUi(activeTab, 0, GitConflictResolutionKind.AcceptIncoming));
            await ui.DrainUiAsync(host, shell);

            var resolvedText = activeTab.Session.Buffer.GetText();
            Assert.Equal("int top = 0;\nint value = 200;\nint bottom = 9;\n", resolvedText);
            Assert.Empty(GitMergeConflictParser.ParseConflicts(resolvedText));
            Assert.Empty(host.FindAllBySlot("merge-conflict-bar"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 6. Timeline Commit Inspection Opens Real Parent ↔ Commit Diff
    // -------------------------------------------------------------------------

    [Fact]
    public Task TimelineCommitInspection_ReadsCommitFilesAndOpensRealParentVsCommitDiff() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "History.cs", "int version = 1;\n");
            RunGitRaw(repoRoot, "add", "History.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Version 1");

            WriteRepoFile(repoRoot, "History.cs", "int version = 2;\n");
            RunGitRaw(repoRoot, "add", "History.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Version 2");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            shell.ToggleTimelineExpandedOnUi();
            await ui.WaitUntilAsync(host, () => shell.ActiveTimelineCommits.Count >= 2);
            await ui.DrainUiAsync(host, shell);

            var latestCommit = shell.ActiveTimelineCommits[0];
            Assert.Equal("Version 2", latestCommit.Subject);

            var commitFiles = await ui.PumpWhileWaitingAsync(host, shell.GetGitCommitFilesAsync(latestCommit.Oid));
            Assert.Contains(commitFiles, f => f.RelativePath == "History.cs" && f.Kind == GitFileChangeKind.Modified);

            var diff = await ui.PumpWhileWaitingAsync(host, shell.OpenTimelineCommitDiffAsync(latestCommit));
            Assert.NotNull(diff);
            Assert.Same(diff, shell.ActiveGitDiff);
            Assert.Equal(GitDiffKind.Commit, diff!.Kind);
            Assert.Equal("int version = 1;\n", diff.LeftText);
            Assert.Equal("int version = 2;\n", diff.RightText);
            Assert.Single(host.FindAllBySlot("git-diff-view"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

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

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();

        static void Collect(Element element, StringBuilder builder)
        {
            if (element is TextElement te && !string.IsNullOrEmpty(te.Content))
                builder.Append(te.Content);
            foreach (var child in element.Children)
                Collect(child, builder);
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
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.GitPro.UI",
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
