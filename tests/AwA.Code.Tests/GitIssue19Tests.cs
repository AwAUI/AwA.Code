using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class GitIssue19Tests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-issue19-")
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private string InitTempRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory();
        RunGitRaw(dir.FullName, "init", "-b", initialBranch);
        RunGitRaw(dir.FullName, "config", "user.name", "AwA Issue19");
        RunGitRaw(dir.FullName, "config", "user.email", "issue19@awacode.local");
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

    private Workbench CreateTestWorkbench(string initialPath, string sidebarView = "changes")
    {
        var profileDir = CreateTempDirectory("awacode-issue19-profile-").FullName;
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
    // 1. Core & Workbench Branch Merge + Conflict Detection + Abort Merge
    // -------------------------------------------------------------------------

    [Fact]
    public Task MergeBranch_CleanAndConflictingWithAbort_UpdatesRepoAndUiState() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            WriteRepoFile(repoRoot, "app.txt", "base line\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Initial commit");

            // Create clean feature branch
            RunGitRaw(repoRoot, "checkout", "-b", "feature/clean");
            WriteRepoFile(repoRoot, "feature.txt", "hello from feature\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Add feature file");

            // Create conflicting branch from main
            RunGitRaw(repoRoot, "checkout", "main");
            RunGitRaw(repoRoot, "checkout", "-b", "feature/conflict");
            WriteRepoFile(repoRoot, "app.txt", "incoming conflict line\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Conflict change on branch");

            // Advance main on the same line
            RunGitRaw(repoRoot, "checkout", "main");
            WriteRepoFile(repoRoot, "app.txt", "main conflict line\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Conflict change on main");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, sidebarView: "changes");
            host.Mount(shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Single(host.FindAllBySlot("scm-action-merge-branch"));
            Assert.False(shell.IsGitMergeInProgress);

            // Clean merge succeeds
            var cleanRes = await ui.PumpWhileWaitingAsync(host, shell.MergeGitBranchAsync("feature/clean"));
            await ui.DrainUiAsync(host, shell);
            Assert.True(cleanRes.Succeeded, cleanRes.Message);
            Assert.True(File.Exists(Path.Combine(repoRoot, "feature.txt")));
            Assert.False(shell.IsGitMergeInProgress);

            // Conflicting merge sets merge-in-progress and renders Abort Merge button
            var conflictRes = await ui.PumpWhileWaitingAsync(host, shell.MergeGitBranchAsync("feature/conflict"));
            await ui.DrainUiAsync(host, shell);
            Assert.False(conflictRes.Succeeded);
            Assert.True(conflictRes.Snapshot.HasConflicts);
            Assert.True(shell.IsGitMergeInProgress);
            Assert.NotEmpty(host.FindAllBySlot("scm-action-abort-merge"));

            // Abort merge restores pre-merge clean state
            var abortRes = await ui.PumpWhileWaitingAsync(host, shell.AbortGitMergeAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.True(abortRes.Succeeded, abortRes.Message);
            Assert.False(abortRes.Snapshot.HasConflicts);
            Assert.False(shell.IsGitMergeInProgress);
            Assert.Empty(host.FindAllBySlot("scm-action-abort-merge"));
            Assert.Equal("main conflict line\n", File.ReadAllText(Path.Combine(repoRoot, "app.txt")));
        });

    // -------------------------------------------------------------------------
    // 2. Source Control Tree View + Compact Folders + Folder Collapse & Batch Stage
    // -------------------------------------------------------------------------

    [Fact]
    public void BuildCompactChangeTree_CompactsSingleChildDirectoriesAndSortsDeterministically()
    {
        var changes = new GitFileChange[]
        {
            new("src/App/Core/Alpha.cs", "/repo/src/App/Core/Alpha.cs", null, GitFileChangeKind.Modified, ' ', 'M', false),
            new("src/App/Core/Beta.cs", "/repo/src/App/Core/Beta.cs", null, GitFileChangeKind.Modified, ' ', 'M', false),
            new("src/App/Ui/View.cs", "/repo/src/App/Ui/View.cs", null, GitFileChangeKind.Untracked, '?', '?', false),
            new("README.md", "/repo/README.md", null, GitFileChangeKind.Modified, ' ', 'M', false),
        };

        var root = SourceControlView.BuildCompactChangeTree(changes);

        Assert.Single(root.Files);
        Assert.Equal("README.md", root.Files[0].RelativePath);
        Assert.Single(root.Subfolders);
        Assert.Equal("src/App", root.Subfolders[0].Name);
        Assert.Equal("src/App", root.Subfolders[0].FullPath);
        Assert.Equal(2, root.Subfolders[0].Subfolders.Count);
        Assert.Equal("Core", root.Subfolders[0].Subfolders[0].Name);
        Assert.Equal("Ui", root.Subfolders[0].Subfolders[1].Name);
        Assert.Equal(2, root.Subfolders[0].Subfolders[0].Files.Count);
    }

    [Fact]
    public Task SourceControlTreeView_ToggleCollapseAndFolderBatchStage_WorksEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            WriteRepoFile(repoRoot, "src/App/Core/A.cs", "class A {}\n");
            WriteRepoFile(repoRoot, "src/App/Core/B.cs", "class B {}\n");
            WriteRepoFile(repoRoot, "docs/Guide.md", "# Guide\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Init");

            WriteRepoFile(repoRoot, "src/App/Core/A.cs", "class A { int X; }\n");
            WriteRepoFile(repoRoot, "src/App/Core/B.cs", "class B { int Y; }\n");
            WriteRepoFile(repoRoot, "docs/Guide.md", "# Guide v2\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, sidebarView: "changes");
            host.Mount(shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsGitScmTreeView);
            Assert.Empty(host.FindAllBySlot("scm-tree-folder"));

            // Switch to tree view
            shell.ToggleGitScmTreeViewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsGitScmTreeView);

            var folders = host.FindAllBySlot("scm-tree-folder");
            Assert.Equal(2, folders.Count);
            Assert.Contains(folders, f => f.GetAttribute("data-folder-label") == "src/App/Core");
            Assert.Contains(folders, f => f.GetAttribute("data-folder-label") == "docs");

            // Collapse src/App/Core folder hides its two children
            shell.ToggleScmFolderCollapsedOnUi("working:src/App/Core");
            await ui.DrainUiAsync(host, shell);
            var visibleChangesAfterCollapse = host.FindAllBySlot("scm-item-change");
            Assert.Single(visibleChangesAfterCollapse);
            Assert.Equal("docs/Guide.md", visibleChangesAfterCollapse[0].GetAttribute("data-path"));

            // Expand back
            shell.ToggleScmFolderCollapsedOnUi("working:src/App/Core");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, host.FindAllBySlot("scm-item-change").Count);

            // Hovering the folder row reveals its inline stage button; clicking it stages both files in src/App/Core.
            var coreFolderRow = host.FindAllBySlot("scm-tree-folder")
                .Single(r => r.GetAttribute("data-folder-path") == "src/App/Core");
            host.PointerMove(coreFolderRow.GetBoundingClientRect().Center, PointerButtons.None);
            await ui.DrainUiAsync(host, shell);
            var stageFolderBtn = host.FindAllBySlot("scm-folder-stage")
                .Single(b => b.GetAttribute("data-folder-path") == "src/App/Core");
            host.Click(stageFolderBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.GitStatus.StagedChanges.Count);
            Assert.Single(shell.GitStatus.WorkingTreeChanges);
            Assert.Equal("docs/Guide.md", shell.GitStatus.WorkingTreeChanges[0].RelativePath);
        });

    // -------------------------------------------------------------------------
    // 3. Multi-Select Batch Operations + Discard All Two-Step Confirmation
    // -------------------------------------------------------------------------

    [Fact]
    public Task SourceControlMultiSelectAndDiscardAll_StagesUnstagesAndDiscardsWithDirtyGuard() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            WriteRepoFile(repoRoot, "a.txt", "a1\n");
            WriteRepoFile(repoRoot, "b.txt", "b1\n");
            WriteRepoFile(repoRoot, "c.txt", "c1\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Init");

            WriteRepoFile(repoRoot, "a.txt", "a2\n");
            WriteRepoFile(repoRoot, "b.txt", "b2\n");
            WriteRepoFile(repoRoot, "c.txt", "c2\n");
            WriteRepoFile(repoRoot, "untracked.txt", "temp\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, sidebarView: "changes");
            host.Mount(shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Multi-select a.txt and range-select to b.txt
            shell.ToggleScmSelectionOnUi(staged: false, "a.txt");
            shell.SelectScmRangeOnUi(staged: false, "b.txt", ["a.txt", "b.txt", "c.txt", "untracked.txt"]);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.SelectedWorkingGitPathCount);
            var batchBar = Assert.Single(host.FindAllBySlot("scm-batch-bar"));
            Assert.Equal("2", batchBar.GetAttribute("data-selected-working"));

            // Stage selected via batch bar button
            host.Click(Assert.Single(host.FindAllBySlot("scm-batch-stage")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.GitStatus.StagedChanges.Count);
            Assert.Equal(0, shell.SelectedWorkingGitPathCount);

            // Multi-select staged files and unstage selected
            shell.ToggleScmSelectionOnUi(staged: true, "a.txt");
            shell.ToggleScmSelectionOnUi(staged: true, "b.txt");
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("scm-batch-unstage")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.Equal(3, shell.GitStatus.WorkingTreeChanges.Count);
            Assert.Single(shell.GitStatus.UntrackedFiles);

            // Discard All arms explicit two-step confirmation bar with batch count = 4
            host.Click(Assert.Single(host.FindAllBySlot("scm-group-discard-all")));
            await ui.DrainUiAsync(host, shell);
            var confirmBar = Assert.Single(host.FindAllBySlot("scm-discard-confirm"));
            Assert.Equal("4", confirmBar.GetAttribute("data-batch-count"));

            // Confirm discards both tracked modifications and deletes untracked file
            host.Click(Assert.Single(host.FindAllBySlot("scm-discard-confirm-accept")));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.GitStatus.WorkingTreeChanges);
            Assert.Empty(shell.GitStatus.UntrackedFiles);
            Assert.False(File.Exists(Path.Combine(repoRoot, "untracked.txt")));
            Assert.Equal("a1\n", File.ReadAllText(Path.Combine(repoRoot, "a.txt")));
        });

    // -------------------------------------------------------------------------
    // 4. Inline Git Blame Inlay Hints & Toggle Command
    // -------------------------------------------------------------------------

    [Fact]
    public Task InlineGitBlame_EmitsEndOfLineHintForActiveLine_AndRespectsToggle() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "BlameSample.cs", "var first = 1;\nvar second = 2;\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Add BlameSample");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RefreshEditorGitBlameAsync(shell.ActiveTabState.Peek()!, lineNumber: 1, invalidateCache: true));
            await ui.DrainUiAsync(host, shell);

            var activeTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.IsGitInlineBlameEnabled);

            var fullRange = new TextRange(1, 1, activeTab.Session.Buffer.LineCount, 1);
            var hints = shell.ComputeInlineBlameHintsForDocument(activeTab.Session, activeTab.Session.Buffer, fullRange);
            var hint = Assert.Single(hints);
            Assert.Equal(1, hint.Position.LineNumber);
            Assert.Equal("var first = 1;".Length + 1, hint.Position.Column);
            Assert.Contains("AwA Issue19", hint.Label, StringComparison.Ordinal);
            Assert.Contains("Add BlameSample", hint.Label, StringComparison.Ordinal);

            // Toggle inline blame off immediately suppresses inline hints
            shell.ToggleGitInlineBlameOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsGitInlineBlameEnabled);
            Assert.Empty(shell.ComputeInlineBlameHintsForDocument(activeTab.Session, activeTab.Session.Buffer, fullRange));

            // Toggle back on restores hints
            shell.ToggleGitInlineBlameOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsGitInlineBlameEnabled);
            Assert.Single(shell.ComputeInlineBlameHintsForDocument(activeTab.Session, activeTab.Session.Buffer, fullRange));
        });

    // -------------------------------------------------------------------------
    // 5. File History Discoverability (Explorer Context Menu + SCM Row + Timeline)
    // -------------------------------------------------------------------------

    [Fact]
    public Task FileHistoryEntryPoints_ExistInExplorerAndScm_AndRevealTimelineCommits() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var filePath = WriteRepoFile(repoRoot, "HistoryTarget.cs", "// v1\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Commit v1");

            WriteRepoFile(repoRoot, "HistoryTarget.cs", "// v2\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "Commit v2");

            WriteRepoFile(repoRoot, "HistoryTarget.cs", "// v3 working\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, sidebarView: "changes");
            host.Mount(shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // SCM row renders a File History button
            var historyBtn = Assert.Single(host.FindAllBySlot("scm-row-history"));
            Assert.Equal("HistoryTarget.cs", historyBtn.GetAttribute("data-path"));

            // Explorer file context menu includes "explorer.viewFileHistory"
            shell.OpenExplorerContextMenuOnUi(filePath, isDirectory: false, isWorkspaceRoot: false, isEmptyArea: false, new Point(40, 40));
            await ui.DrainUiAsync(host, shell);
            var menuSession = shell.ExplorerOrTabContextMenuState.Peek();
            Assert.NotNull(menuSession);
            Assert.Contains(menuSession!.Items, item => item.Id == "explorer.viewFileHistory");
            shell.CloseExplorerOrTabContextMenuOnUi();

            // Clicking File History opens the file, switches to Explorer, expands Timeline, and loads commits
            Assert.False(shell.IsTimelineSectionExpanded);
            shell.OpenFileHistoryForPathOnUi(filePath);
            await ui.WaitUntilAsync(host, () => shell.IsTimelineSectionExpanded && shell.ActiveTimelineCommits.Count >= 2);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsTimelineSectionExpanded);
            Assert.Contains(shell.ActiveTimelineCommits, c => c.Subject == "Commit v2");
            Assert.Contains(shell.ActiveTimelineCommits, c => c.Subject == "Commit v1");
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

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var ctx = new UiTestContext();
                var task = body(ctx);
                ctx.PumpContinuationsUntilDone(task);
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
            Name = "AwA.Code.Issue19.UI",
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
