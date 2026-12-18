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
using Xunit;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issues24To30Tests : IDisposable
{
    private readonly List<string> tempDirs = [];

    [Fact]
    public Task ScmProActions_HaveHoverTooltips_AndShowTooltipOnHover_Issue27() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var readmePath = WriteRepoFile(repoRoot, "README.md", "hello\n");
            RunGitRaw(repoRoot, "add", "README.md");
            RunGitRaw(repoRoot, "commit", "-m", "initial commit");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(readmePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            string[] slots =
            [
                "scm-action-pull",
                "scm-action-push",
                "scm-action-fetch",
                "scm-action-stash",
                "scm-action-merge-branch",
                "scm-action-amend",
                "scm-action-undo-commit",
            ];

            foreach (var slot in slots)
            {
                var btn = Assert.Single(host.FindAllBySlot(slot));
                Assert.False(string.IsNullOrWhiteSpace(btn.GetAttribute("aria-label")));
            }

            // Hover over Pull button and advance clock past Tooltip open delay to verify native tooltip renders.
            var pullBtn = Assert.Single(host.FindAllBySlot("scm-action-pull"));
            var pullCenter = CenterOf(pullBtn);
            host.PointerMove(pullCenter, PointerButtons.None);
            for (int i = 0; i < 20; i++)
                host.AdvanceClock(50);
            host.Frame();

            var pullTrigger = pullBtn.Parent;
            Assert.NotNull(pullTrigger);
            Assert.Equal("arc-tooltip-trigger", pullTrigger!.GetAttribute("data-slot"));
            Assert.Equal("open", pullTrigger.GetAttribute("data-state"));
            var describedBy = pullTrigger.GetAttribute("aria-describedby");
            Assert.False(string.IsNullOrWhiteSpace(describedBy));

            var openTooltips = host.FindAllBySlot("arc-tooltip-content")
                .Where(e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal))
                .ToList();
            Assert.NotEmpty(openTooltips);
            var matchedTooltip = Assert.Single(openTooltips, t => string.Equals(t.Id, describedBy, StringComparison.Ordinal));
            var tooltipText = CollectText(matchedTooltip);
            Assert.True(
                tooltipText.Contains("Pull", StringComparison.OrdinalIgnoreCase),
                $"Expected tooltip text to contain 'Pull', got '{tooltipText}', children=[{string.Join(", ", matchedTooltip.Children.Select(c => c.GetType().Name))}]");

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RecentCommits_ExpandedByDefault_DeclutteredRows_AndRichHoverDetails_Issue24() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var appPath = WriteRepoFile(repoRoot, "App.cs", "line1\nline2\nline3\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial commit");

            WriteRepoFile(repoRoot, "App.cs", "line1\nline2-edited\nline3\nline4-added\nline5-added\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "feat: improve commit hover details", "-m", "Detailed body explaining the change across lines.");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(appPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // Recent Commits is expanded by default and auto-loads commit history without clicking the section header.
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 2);
            var commitsSection = Assert.Single(host.FindAllBySlot("scm-section-commits"));
            Assert.Equal("true", commitsSection.GetAttribute("data-expanded"));

            var commitItems = host.FindAllBySlot("scm-commit-item");
            var topCommit = shell.RecentGitCommits[0];
            Assert.Equal("feat: improve commit hover details", topCommit.Subject);
            Assert.Equal(topCommit.Oid, commitItems[0].GetAttribute("data-oid"));
            Assert.Equal(topCommit.ShortOid, commitItems[0].GetAttribute("data-short-oid"));

            // Row is decluttered: inline short hash is no longer rendered inside the row text.
            var rowText = CollectText(commitItems[0]);
            Assert.Contains(topCommit.Subject, rowText);
            Assert.DoesNotContain(topCommit.ShortOid, rowText);

            // Real Git stats query returns accurate +3 / -1 across 1 changed file.
            var stats = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentCommitStatsAsync(topCommit.Oid));
            Assert.NotNull(stats);
            Assert.Equal(1, stats!.FilesChanged);
            Assert.Equal(3, stats.Insertions);
            Assert.Equal(1, stats.Deletions);

            // Hover over the commit row to open the rich hover details popover.
            for (int f = 0; f < 30; f++)
                host.AdvanceClock(25);
            host.Frame();
            var freshCommitItems = host.FindAllBySlot("scm-commit-item");
            host.PointerMove(CenterOf(freshCommitItems[0]), PointerButtons.None);
            for (int f = 0; f < 25; f++)
                host.AdvanceClock(25);
            host.Frame();

            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-hover-card").Count > 0);
            var hoverCard = host.FindAllBySlot("scm-commit-hover-card")[0];
            var hoverText = CollectText(hoverCard);
            Assert.Contains("feat: improve commit hover details", hoverText);
            Assert.Contains("Detailed body explaining the change across lines.", hoverText);
            Assert.Contains("+3", hoverText);
            Assert.Contains("-1", hoverText);
            Assert.Contains(topCommit.Oid, hoverText);

            // Quick copy buttons inside hover card copy hash and full commit message.
            var copyHashBtn = Assert.Single(host.FindAllBySlot("scm-commit-hover-copy-hash"));
            host.Click(copyHashBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(topCommit.Oid, shell.LastCopiedClipboardText);

            var copyMsgBtn = Assert.Single(host.FindAllBySlot("scm-commit-hover-copy-message"));
            host.Click(copyMsgBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("feat: improve commit hover details", shell.LastCopiedClipboardText);
            Assert.Contains("Detailed body explaining the change across lines.", shell.LastCopiedClipboardText);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RecentCommits_RightClickContextMenu_AndCommitGitOperations_Issue25() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var aPath = WriteRepoFile(repoRoot, "a.txt", "v1\n");
            RunGitRaw(repoRoot, "add", "a.txt");
            RunGitRaw(repoRoot, "commit", "-m", "commit one");

            WriteRepoFile(repoRoot, "b.txt", "feature b\n");
            RunGitRaw(repoRoot, "add", "b.txt");
            RunGitRaw(repoRoot, "commit", "-m", "commit two");

            WriteRepoFile(repoRoot, "c.txt", "feature c\n");
            RunGitRaw(repoRoot, "add", "c.txt");
            RunGitRaw(repoRoot, "commit", "-m", "commit three");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(aPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 3);
            for (int f = 0; f < 30; f++)
                host.AdvanceClock(25);
            host.Frame();

            var commitItems = host.FindAllBySlot("scm-commit-item");
            var targetCommit = shell.RecentGitCommits[1]; // "commit two"
            Assert.Equal("commit two", targetCommit.Subject);

            // Right-click on commit row opens the SCM commit context menu with all expected actions.
            var pt = CenterOf(commitItems[1]);
            host.PointerDown(pt, PointerButtons.Right);
            host.PointerUp(pt, PointerButtons.Right);
            await ui.DrainUiAsync(host, shell);

            var menu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("scm-commit", menu.GetAttribute("data-menu-kind"));

            var actionIds = host.FindAllBySlot("explorer-context-menu-item")
                .Select(e => e.GetAttribute("data-action-id"))
                .ToHashSet(StringComparer.Ordinal);

            string[] expectedActions =
            [
                "scm.commit.copyHash",
                "scm.commit.copyShortHash",
                "scm.commit.copyMessage",
                "scm.commit.viewDetails",
                "scm.commit.createBranch",
                "scm.commit.checkout",
                "scm.commit.cherryPick",
                "scm.commit.revert",
                "scm.commit.resetSoft",
                "scm.commit.resetMixed",
                "scm.commit.resetHard",
            ];
            foreach (var actionId in expectedActions)
                Assert.Contains(actionId, actionIds);

            // Click "Copy Short Hash" from the context menu.
            var copyShortItem = host.FindAllBySlot("explorer-context-menu-item")
                .Single(e => e.GetAttribute("data-action-id") == "scm.commit.copyShortHash");
            host.Click(copyShortItem);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(targetCommit.ShortOid, shell.LastCopiedClipboardText);
            Assert.False(shell.IsExplorerOrTabContextMenuOpen);

            // Re-open context menu and click "View Commit Details" -> opens Git Graph focused on that commit.
            host.PointerDown(pt, PointerButtons.Right);
            host.PointerUp(pt, PointerButtons.Right);
            await ui.DrainUiAsync(host, shell);
            var viewDetailsItem = host.FindAllBySlot("explorer-context-menu-item")
                .Single(e => e.GetAttribute("data-action-id") == "scm.commit.viewDetails");
            host.Click(viewDetailsItem);
            await ui.WaitUntilAsync(host, () => shell.IsGitGraphOpen && shell.GitGraphSelectedHash == targetCommit.Oid);
            shell.CloseGitGraphOnUi();
            await ui.DrainUiAsync(host, shell);

            // Exercise real Git commit operations behind the menu:
            var commit1 = shell.RecentGitCommits[2]; // "commit one"
            var commit3 = shell.RecentGitCommits[0]; // "commit three"

            // 1. Create branch from commit one
            var branchRes = await ui.PumpWhileWaitingAsync(host, shell.CreateAndCheckoutGitBranchAsync("from-c1", startPoint: commit1.Oid));
            Assert.True(branchRes.Succeeded, branchRes.Message);
            Assert.Equal("from-c1", shell.GitStatus.BranchName);
            Assert.False(File.Exists(Path.Combine(repoRoot, "c.txt")));

            // 2. Cherry-pick commit three onto from-c1
            var cpRes = await ui.PumpWhileWaitingAsync(host, shell.CherryPickGitCommitAsync(commit3.Oid));
            Assert.True(cpRes.Succeeded, cpRes.Message);
            Assert.True(File.Exists(Path.Combine(repoRoot, "c.txt")));

            // 3. Revert the cherry-picked commit
            var pickedOid = shell.GitStatus.HeadOid!;
            var revertRes = await ui.PumpWhileWaitingAsync(host, shell.RevertGitCommitAsync(pickedOid));
            Assert.True(revertRes.Succeeded, revertRes.Message);
            Assert.False(File.Exists(Path.Combine(repoRoot, "c.txt")));

            // 4. Checkout commit two (Detached HEAD)
            var detachRes = await ui.PumpWhileWaitingAsync(host, shell.CheckoutGitCommitAsync(targetCommit.Oid));
            Assert.True(detachRes.Succeeded, detachRes.Message);
            Assert.True(shell.GitStatus.IsDetachedHead);
            Assert.Equal(targetCommit.Oid, shell.GitStatus.HeadOid);

            // 5. Switch back to main and test Reset (Soft, Mixed, Hard)
            var mainRes = await ui.PumpWhileWaitingAsync(host, shell.CheckoutGitBranchAsync("main"));
            Assert.True(mainRes.Succeeded, mainRes.Message);

            var softRes = await ui.PumpWhileWaitingAsync(host, shell.ResetToGitCommitAsync(targetCommit.Oid, GitResetMode.Soft));
            Assert.True(softRes.Succeeded, softRes.Message);
            Assert.Equal(targetCommit.Oid, shell.GitStatus.HeadOid);
            Assert.Contains(shell.GitStatus.StagedChanges, c => c.RelativePath == "c.txt");

            var mixedRes = await ui.PumpWhileWaitingAsync(host, shell.ResetToGitCommitAsync(targetCommit.Oid, GitResetMode.Mixed));
            Assert.True(mixedRes.Succeeded, mixedRes.Message);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.True(File.Exists(Path.Combine(repoRoot, "c.txt")));

            // Hard reset back to commit one removes b.txt from tracked working tree.
            var hardRes = await ui.PumpWhileWaitingAsync(host, shell.ResetToGitCommitAsync(commit1.Oid, GitResetMode.Hard));
            Assert.True(hardRes.Succeeded, hardRes.Message);
            Assert.Equal(commit1.Oid, shell.GitStatus.HeadOid);
            Assert.False(File.Exists(Path.Combine(repoRoot, "b.txt")));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DiffViewer_AutoScrollsToFirstDiffOnOpen_Issue26() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var lines = Enumerable.Range(1, 120).Select(i => $"line {i:000}").ToList();
            var filePath = WriteRepoFile(repoRoot, "Large.cs", string.Join("\n", lines) + "\n");
            RunGitRaw(repoRoot, "add", "Large.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Add Large.cs");

            lines[94] = "line 095 - modified near bottom";
            WriteRepoFile(repoRoot, "Large.cs", string.Join("\n", lines) + "\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            Assert.Equal(0, shell.AutoScrollToFirstDiffCount);

            var diff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitWorkingTreeDiffAsync("Large.cs"));
            Assert.NotNull(diff);
            await ui.WaitUntilAsync(host, () => shell.AutoScrollToFirstDiffCount >= 1);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public void ExtensionHostBuildScript_EnforcesLfAndAutoRepairsCrlf_Issue30()
    {
        var repoRoot = FindRepoRoot();
        var buildScriptPath = Path.Combine(repoRoot, "src", "AwA.Code.ExtensionHost", "build.mjs");
        Assert.True(File.Exists(buildScriptPath));

        var content = File.ReadAllText(buildScriptPath);
        Assert.Contains("core.autocrlf", content, StringComparison.Ordinal);
        Assert.Contains("core.eol", content, StringComparison.Ordinal);
        Assert.Contains("checkout-index", content, StringComparison.Ordinal);
        Assert.Contains("sha256FileNormalizedLf", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasePackager_SupportsLinuxAppImage_Issue23()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", "package-release.mjs");
        var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "release.yml");

        var scriptContent = File.ReadAllText(scriptPath);
        Assert.Contains("createLinuxAppImagePackage", scriptContent, StringComparison.Ordinal);
        Assert.Contains(".AppImage", scriptContent, StringComparison.Ordinal);
        Assert.Contains("AppRun", scriptContent, StringComparison.Ordinal);

        var workflowContent = File.ReadAllText(workflowPath);
        Assert.Contains("appimagetool", workflowContent, StringComparison.Ordinal);
        Assert.Contains("REQUIRE_APPIMAGE=true", workflowContent, StringComparison.Ordinal);
    }

    // ---- Test Helpers ----

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AwA.Code.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root (AwA.Code.slnx).");
    }

    private static Workbench CreateTestWorkbench(string initialFilePath) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialFilePath,
            InitialSidebarView = "changes",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            DisplayLocaleOverride = "en",
        });

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"awacode-issues24-30-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    private string InitTempRepo(string defaultBranch)
    {
        var dir = CreateTempDir("repo");
        RunGitRaw(dir, "init", "-b", defaultBranch);
        RunGitRaw(dir, "config", "user.name", "AwA Test");
        RunGitRaw(dir, "config", "user.email", "test@awaui.com");
        RunGitRaw(dir, "config", "commit.gpgsign", "false");
        RunGitRaw(dir, "config", "core.autocrlf", "false");
        return dir;
    }

    private static string WriteRepoFile(string repoRoot, string relativePath, string content)
    {
        var fullPath = Path.Combine(repoRoot, relativePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    private static string RunGitRaw(string repoRoot, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
        return stdout;
    }

    private static Point CenterOf(Element el)
    {
        var r = el.BoundingRect;
        return new Point((float)(r.X + r.Width * 0.5), (float)(r.Y + r.Height * 0.5));
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder acc)
        {
            if (node is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(te.Content);
            }
            else if (node is TextNodeElement tne && !string.IsNullOrEmpty(tne.Text))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(tne.Text);
            }
            foreach (var child in node.Children)
                Collect(child, acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiThreadPump, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var pump = new UiThreadPump();
            try
            {
                var bodyTask = body(pump);
                pump.PumpContinuationsUntilDone(bodyTask);
                bodyTask.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Issues24To30UiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class UiThreadPump : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = [];
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private readonly IDispatcher? previousDispatcher;
        private ArcTestHost? activeHost;

        public UiThreadPump()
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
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
