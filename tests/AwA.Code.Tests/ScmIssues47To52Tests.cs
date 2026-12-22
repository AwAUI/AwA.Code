using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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
public sealed class ScmIssues47To52Tests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-scm-47-52-")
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
            StandardOutputEncoding = Encoding.UTF8,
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

    private static Workbench CreateTestWorkbench(string initialPath, string? displayLocale = "en") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "changes",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            DisplayLocaleOverride = displayLocale,
        });

    private static List<GitFileChange> CreateSyntheticChanges(string repoRoot, int count, GitFileChangeKind kind, char indexCode, char workTreeCode, string prefix, bool isStaged = false)
    {
        List<GitFileChange> list = [with(capacity: count)];
        for (int i = 0; i < count; i++)
        {
            var rel = string.Create(CultureInfo.InvariantCulture, $"{prefix}/File{i:D3}.cs");
            var full = Path.Combine(repoRoot, prefix, string.Create(CultureInfo.InvariantCulture, $"File{i:D3}.cs"));
            list.Add(new GitFileChange(rel, full, OriginalRelativePath: null, kind, indexCode, workTreeCode, isStaged));
        }
        return list;
    }

    private static List<GitCommitSummary> CreateSyntheticCommits(int count)
    {
        List<GitCommitSummary> list = [with(capacity: count)];
        var baseTime = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < count; i++)
        {
            var oid = string.Create(CultureInfo.InvariantCulture, $"{i + 1:x40}");
            list.Add(new GitCommitSummary(
                Oid: oid,
                ShortOid: oid[..7],
                AuthorName: "AwA Test",
                AuthorEmail: "test@awacode.local",
                AuthoredAt: baseTime.AddMinutes(-i),
                Subject: string.Create(CultureInfo.InvariantCulture, $"Commit #{count - i}"),
                Body: string.Empty,
                ParentOids: i + 1 < count ? [string.Create(CultureInfo.InvariantCulture, $"{i + 2:x40}")] : []));
        }
        return list;
    }

    // ==================== Issue #47 ====================

    [Fact]
    public Task Issue47_LargeStagedAndChangesSections_CollapseBuildsZeroRows_AndExpandSkipsSpringAnimation() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-issue47-large-");
            var repoRoot = dir.FullName;
            var staged = CreateSyntheticChanges(repoRoot, 60, GitFileChangeKind.Modified, 'M', '.', "staged", isStaged: true);
            var working = CreateSyntheticChanges(repoRoot, 65, GitFileChangeKind.Modified, '.', 'M', "changes");

            var stub = new ConfigurableGitServiceStub(repoRoot)
            {
                Status = new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: repoRoot,
                    BranchName: "main",
                    HeadOid: "1111111111111111111111111111111111111111",
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: staged,
                    WorkingTreeChanges: working,
                    UntrackedFiles: [],
                    MergeConflicts: []),
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot);
            shell.ConfigureGitService(stub);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // Both large sections (> 24 items) skip ArcSpringDisclosure and render immediately.
            var stagedList = Assert.Single(host.FindAllBySlot("scm-list-staged"));
            var changesList = Assert.Single(host.FindAllBySlot("scm-list-changes"));
            Assert.Equal("false", stagedList.GetAttribute("data-animated"));
            Assert.Equal("false", changesList.GetAttribute("data-animated"));
            Assert.Equal(60, host.FindAllBySlot("scm-item-staged").Count);
            Assert.Equal(65, host.FindAllBySlot("scm-item-change").Count);

            // Collapse staged first (bringing changes header into viewport), then collapse changes.
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-staged")).FindFirstButton());
            host.Frame();
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            host.Frame();

            Assert.Empty(host.FindAllBySlot("scm-list-staged"));
            Assert.Empty(host.FindAllBySlot("scm-list-changes"));
            Assert.Empty(host.FindAllBySlot("scm-item-staged"));
            Assert.Empty(host.FindAllBySlot("scm-item-change"));

            // Re-expand changes first (while still in viewport), then re-expand staged -> instant single-frame restore.
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            host.Frame();
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-staged")).FindFirstButton());
            host.Frame();

            Assert.Equal(60, host.FindAllBySlot("scm-item-staged").Count);
            Assert.Equal(65, host.FindAllBySlot("scm-item-change").Count);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Issue47_HugeChangeList_PaginatesInitialRender_ShowMoreLoadsRemaining_AndCollapseResetsLimit() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-issue47-huge-");
            var repoRoot = dir.FullName;
            var working = CreateSyntheticChanges(repoRoot, 230, GitFileChangeKind.Modified, '.', 'M', "src");

            var stub = new ConfigurableGitServiceStub(repoRoot)
            {
                Status = new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: repoRoot,
                    BranchName: "main",
                    HeadOid: "1111111111111111111111111111111111111111",
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: [],
                    WorkingTreeChanges: working,
                    UntrackedFiles: [],
                    MergeConflicts: []),
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot);
            shell.ConfigureGitService(stub);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // Initially bounded to ScmFileSectionPageSize (100) rows + Show More button.
            Assert.Equal(Workbench.ScmFileSectionPageSize, host.FindAllBySlot("scm-item-change").Count);
            var showMore = Assert.Single(host.FindAllBySlot("scm-changes-show-more"));
            Assert.Equal("130", showMore.GetAttribute("data-remaining"));

            // Scroll to bottom so Show More is inside the viewport, then click -> 200 rows + 30 remaining.
            shell.ScmSidebarScrollController.JumpTo(0, shell.ScmSidebarScrollController.MaxOffset.Y);
            host.Frame();
            showMore = Assert.Single(host.FindAllBySlot("scm-changes-show-more"));
            host.Click(showMore);
            host.Frame();
            Assert.Equal(200, host.FindAllBySlot("scm-item-change").Count);
            showMore = Assert.Single(host.FindAllBySlot("scm-changes-show-more"));
            Assert.Equal("30", showMore.GetAttribute("data-remaining"));

            // Scroll to bottom and click Show More again -> all 230 rows rendered, Show More button gone.
            shell.ScmSidebarScrollController.JumpTo(0, shell.ScmSidebarScrollController.MaxOffset.Y);
            host.Frame();
            showMore = Assert.Single(host.FindAllBySlot("scm-changes-show-more"));
            host.Click(showMore);
            host.Frame();
            Assert.Equal(230, host.FindAllBySlot("scm-item-change").Count);
            Assert.Empty(host.FindAllBySlot("scm-changes-show-more"));

            // Scroll back to top, collapse removes all rows and resets visible page limit back to 100 on re-expand.
            shell.ScmSidebarScrollController.JumpTo(0, 0);
            host.Frame();
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            host.Frame();
            Assert.Empty(host.FindAllBySlot("scm-item-change"));

            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            host.Frame();
            Assert.Equal(Workbench.ScmFileSectionPageSize, host.FindAllBySlot("scm-item-change").Count);
            Assert.Single(host.FindAllBySlot("scm-changes-show-more"));

            // Tree view mode also honors the bounded file budget cleanly.
            shell.SetGitScmTreeViewOnUi(true);
            host.Frame();
            Assert.Equal(Workbench.ScmFileSectionPageSize, host.FindAllBySlot("scm-item-change").Count);
            Assert.Single(host.FindAllBySlot("scm-changes-show-more"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Issue47_SmallSection_CollapsedBuildsZeroRows_AndExpandRestoresRows() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-issue47-small-");
            var repoRoot = dir.FullName;
            var working = CreateSyntheticChanges(repoRoot, 4, GitFileChangeKind.Modified, '.', 'M', "small");

            var stub = new ConfigurableGitServiceStub(repoRoot)
            {
                Status = new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: repoRoot,
                    BranchName: "main",
                    HeadOid: "1111111111111111111111111111111111111111",
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: [],
                    WorkingTreeChanges: working,
                    UntrackedFiles: [],
                    MergeConflicts: []),
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot);
            shell.ConfigureGitService(stub);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // Small list uses ArcSpringDisclosure (no instant scm-list-changes slot).
            Assert.Empty(host.FindAllBySlot("scm-list-changes"));
            Assert.Equal(4, host.FindAllBySlot("scm-item-change").Count);

            // Collapsing immediately builds 0 child file rows.
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            host.Frame();
            Assert.Empty(host.FindAllBySlot("scm-item-change"));

            // Re-expanding brings all 4 rows back.
            host.Click(Assert.Single(host.FindAllBySlot("scm-section-changes")).FindFirstButton());
            for (int i = 0; i < 15; i++)
                host.AdvanceClock(25);
            host.Frame();
            Assert.Equal(4, host.FindAllBySlot("scm-item-change").Count);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // ==================== Issue #50 ====================

    [Fact]
    public async Task Issue50_GitRepositoryService_GetRecentCommitsAsync_SupportsSkipPaginationOnRealRepo()
    {
        var repoRoot = InitTempRepo();
        for (int i = 1; i <= 25; i++)
        {
            WriteRepoFile(repoRoot, "counter.txt", string.Create(CultureInfo.InvariantCulture, $"step {i}\n"));
            RunGitRaw(repoRoot, "add", "counter.txt");
            RunGitRaw(repoRoot, "commit", "-m", string.Create(CultureInfo.InvariantCulture, $"Commit {i:D2}"));
        }

        var service = new GitRepositoryService();
        var page1 = await service.GetRecentCommitsAsync(repoRoot, maxCount: 10, skip: 0);
        var page2 = await service.GetRecentCommitsAsync(repoRoot, maxCount: 10, skip: 10);
        var page3 = await service.GetRecentCommitsAsync(repoRoot, maxCount: 10, skip: 20);
        var page4 = await service.GetRecentCommitsAsync(repoRoot, maxCount: 10, skip: 25);

        Assert.Equal(10, page1.Count);
        Assert.Equal("Commit 25", page1[0].Subject);
        Assert.Equal("Commit 16", page1[9].Subject);

        Assert.Equal(10, page2.Count);
        Assert.Equal("Commit 15", page2[0].Subject);
        Assert.Equal("Commit 06", page2[9].Subject);

        Assert.Equal(5, page3.Count);
        Assert.Equal("Commit 05", page3[0].Subject);
        Assert.Equal("Commit 01", page3[4].Subject);

        Assert.Empty(page4);

        // Verify IGitRepositoryService default interface method fallback works on 3-arg-only implementations.
        IGitRepositoryService legacyStub = new LegacyThreeArgCommitsStub(CreateSyntheticCommits(25));
        var legacyPage = await legacyStub.GetRecentCommitsAsync(repoRoot, maxCount: 7, skip: 10);
        Assert.Equal(7, legacyPage.Count);
        Assert.Equal("Commit #15", legacyPage[0].Subject);
        Assert.Equal("Commit #9", legacyPage[6].Subject);
    }

    [Fact]
    public void Issue50_ShouldAutoLoadMoreRecentCommits_EvaluatesScrollThresholdsAccurately()
    {
        // Far from bottom -> false
        Assert.False(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 100, maxOffsetY: 800, contentHeight: 1200, viewportHeight: 400));
        // Within default 120px threshold -> true
        Assert.True(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 690, maxOffsetY: 800, contentHeight: 1200, viewportHeight: 400));
        // At exact bottom -> true
        Assert.True(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 800, maxOffsetY: 800, contentHeight: 1200, viewportHeight: 400));
        // Fallback to contentHeight/viewportHeight when maxOffsetY == 0
        Assert.True(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 700, maxOffsetY: 0, contentHeight: 1200, viewportHeight: 400));
        Assert.False(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 100, maxOffsetY: 0, contentHeight: 1200, viewportHeight: 400));
        // Non-scrollable content -> false
        Assert.False(Workbench.ShouldAutoLoadMoreRecentCommits(offsetY: 0, maxOffsetY: 0, contentHeight: 300, viewportHeight: 400));
    }

    [Fact]
    public Task Issue50_RecentCommits_InfiniteScrollAndFallbackLoadMoreButton_PaginatesAllCommits() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-issue50-paging-");
            var repoRoot = dir.FullName;
            var allCommits = CreateSyntheticCommits(35);

            var stub = new ConfigurableGitServiceStub(repoRoot)
            {
                Status = new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: repoRoot,
                    BranchName: "main",
                    HeadOid: allCommits[0].Oid,
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: [],
                    WorkingTreeChanges: [],
                    UntrackedFiles: [],
                    MergeConflicts: []),
                Commits = allCommits,
            };

            using var host = new ArcTestHost(1360, 480);
            var shell = CreateTestWorkbench(repoRoot, displayLocale: "en");
            shell.ConfigureGitService(stub);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            await ui.WaitUntilAsync(host, () => shell.RecentGitCommits.Count == Workbench.DefaultRecentCommitLimit);
            Assert.True(shell.HasMoreRecentCommits);
            Assert.False(shell.IsLoadingMoreRecentCommits);
            var loadMoreBtn = Assert.Single(host.FindAllBySlot("scm-commits-load-more"));
            Assert.Contains("Load More Commits", CollectText(loadMoreBtn), StringComparison.Ordinal);

            // Trigger automatic infinite scroll via the real SCM sidebar ScrollController near bottom.
            var scrollContainer = Assert.Single(host.FindAllBySlot("scm-sidebar-scroll"));
            var sc = shell.ScmSidebarScrollController;
            Assert.Same(sc, scrollContainer.ScrollController);
            double maxY = sc.MaxOffset.Y;
            Assert.True(maxY > 0.0, $"Expected scrollable SCM sidebar with 15 commits at 480px height, got maxY={maxY}");
            sc.JumpTo(0, maxY);
            host.Frame();

            await ui.WaitUntilAsync(host, () => shell.RecentGitCommits.Count == 30);
            Assert.True(shell.HasMoreRecentCommits);
            Assert.Equal(30, host.FindAllBySlot("scm-commit-item").Count);
            // > 24 commits automatically switches to instant container (no spring animation stutter).
            var commitsList = Assert.Single(host.FindAllBySlot("scm-list-commits"));
            Assert.Equal("false", commitsList.GetAttribute("data-animated"));

            // Trigger automatic infinite scroll again at the new bottom to fetch the final 5 commits.
            sc.JumpTo(0, sc.MaxOffset.Y);
            host.Frame();
            await ui.WaitUntilAsync(host, () => shell.RecentGitCommits.Count == 35);

            Assert.False(shell.HasMoreRecentCommits);
            Assert.False(shell.IsLoadingMoreRecentCommits);
            Assert.Equal(35, host.FindAllBySlot("scm-commit-item").Count);
            Assert.Empty(host.FindAllBySlot("scm-commits-load-more"));

            // Verify zero duplicate OIDs across all loaded pages.
            var uniqueOids = new HashSet<string>(shell.RecentGitCommits.Select(c => c.Oid), StringComparer.Ordinal);
            Assert.Equal(35, uniqueOids.Count);

            // Also verify the fallback "Load More Commits" button works directly in a tall/non-scrolling viewport.
            using var tallHost = new ArcTestHost(1360, 1400);
            var tallShell = CreateTestWorkbench(repoRoot, displayLocale: "en");
            tallShell.ConfigureGitService(stub);
            tallHost.Mount(tallShell);
            await ui.DrainUiAsync(tallHost, tallShell);
            await ui.PumpWhileWaitingAsync(tallHost, tallShell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(tallHost, () => tallShell.RecentGitCommits.Count == Workbench.DefaultRecentCommitLimit);

            var tallLoadMoreBtn = Assert.Single(tallHost.FindAllBySlot("scm-commits-load-more"));
            tallHost.Click(tallLoadMoreBtn);
            await ui.WaitUntilAsync(tallHost, () => tallShell.RecentGitCommits.Count == 30);

            Assert.Empty(tallHost.Diagnostics);
            tallShell.DetachSourceControlOnTeardown();
            tallHost.Dispose();
            await tallShell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Issue50_RecentCommits_PreventsReentrancy_AndDropsStaleLoadMoreAfterRefresh() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dir = CreateTempDirectory("awacode-issue50-race-");
            var repoRoot = dir.FullName;
            var allCommits = CreateSyntheticCommits(40);
            var page2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var page2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int page2Calls = 0;

            var stub = new ConfigurableGitServiceStub(repoRoot)
            {
                Status = new GitRepositorySnapshot(
                    IsGitAvailable: true,
                    IsRepository: true,
                    RepositoryRoot: repoRoot,
                    BranchName: "main",
                    HeadOid: allCommits[0].Oid,
                    UpstreamBranch: null,
                    AheadCount: 0,
                    BehindCount: 0,
                    StagedChanges: [],
                    WorkingTreeChanges: [],
                    UntrackedFiles: [],
                    MergeConflicts: []),
                Commits = allCommits,
                OnGetRecentCommitsAsync = async (maxCount, skip, ct) =>
                {
                    if (skip > 0)
                    {
                        Interlocked.Increment(ref page2Calls);
                        page2Entered.TrySetResult();
                        await page2Gate.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                },
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, displayLocale: "zh-CN");
            shell.ConfigureGitService(stub);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(host, () => shell.RecentGitCommits.Count == 15 && shell.HasMoreRecentCommits);

            // Start first LoadMore and wait until it enters the service call.
            var firstLoadMore = shell.LoadMoreRecentGitCommitsAsync(15);
            await ui.PumpWhileWaitingAsync(host, page2Entered.Task);
            await ui.WaitUntilAsync(host, () => shell.IsLoadingMoreRecentCommits);

            // Loading indicator is rendered in Chinese locale.
            var loadingRow = Assert.Single(host.FindAllBySlot("scm-commits-loading-more"));
            Assert.Contains("正在加载更多提交", CollectText(loadingRow), StringComparison.Ordinal);

            // Re-entrant second LoadMore must return immediately without issuing a second git query.
            var secondLoadMore = await ui.PumpWhileWaitingAsync(host, shell.LoadMoreRecentGitCommitsAsync(15));
            Assert.Empty(secondLoadMore);
            Assert.Equal(1, Volatile.Read(ref page2Calls));

            // Refresh (LoadRecentGitCommitsAsync) resets page 0 while page 2 is still in flight.
            var refreshed = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync(10));
            Assert.Equal(10, refreshed.Count);
            Assert.Equal(10, shell.RecentGitCommits.Count);

            // Release the stale in-flight page 2 -> must be dropped without mutating the refreshed 10 commits!
            page2Gate.TrySetResult();
            var staleAppended = await ui.PumpWhileWaitingAsync(host, firstLoadMore);
            Assert.Empty(staleAppended);
            Assert.Equal(10, shell.RecentGitCommits.Count);
            Assert.False(shell.IsLoadingMoreRecentCommits);
            Assert.True(shell.HasMoreRecentCommits);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // ==================== Issue #51 ====================

    [Fact]
    public void Issue51_ShouldOpenScmFileDirectly_MatchesExpectedChangeKinds()
    {
        Assert.True(Workbench.ShouldOpenScmFileDirectly(
            staged: false,
            new GitFileChange("New.cs", "/repo/New.cs", null, GitFileChangeKind.Untracked, '?', '?', IsStaged: false)));

        Assert.True(Workbench.ShouldOpenScmFileDirectly(
            staged: true,
            new GitFileChange("Added.cs", "/repo/Added.cs", null, GitFileChangeKind.Added, 'A', '.', IsStaged: true)));

        Assert.False(Workbench.ShouldOpenScmFileDirectly(
            staged: true,
            new GitFileChange("Renamed.cs", "/repo/Renamed.cs", "Old.cs", GitFileChangeKind.Renamed, 'R', '.', IsStaged: true)));

        Assert.False(Workbench.ShouldOpenScmFileDirectly(
            staged: false,
            new GitFileChange("Mod.cs", "/repo/Mod.cs", null, GitFileChangeKind.Modified, '.', 'M', IsStaged: false)));

        Assert.False(Workbench.ShouldOpenScmFileDirectly(
            staged: true,
            new GitFileChange("Mod.cs", "/repo/Mod.cs", null, GitFileChangeKind.Modified, 'M', '.', IsStaged: true)));

        Assert.False(Workbench.ShouldOpenScmFileDirectly(
            staged: false,
            new GitFileChange("Del.cs", "/repo/Del.cs", null, GitFileChangeKind.Deleted, '.', 'D', IsStaged: false)));

        Assert.False(Workbench.ShouldOpenScmFileDirectly(
            staged: false,
            new GitFileChange("Conf.cs", "/repo/Conf.cs", null, GitFileChangeKind.Unmerged, 'U', 'U', IsStaged: false, Conflict: new GitConflictInfo("UU"))));
    }

    [Fact]
    public Task Issue51_ClickingUntrackedAndNewlyAddedFiles_OpensEditorDirectly_WhileModifiedAndDeletedKeepDiff() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo();
            var trackedPath = WriteRepoFile(repoRoot, "Tracked.cs", "int tracked = 1;\n");
            var deletedPath = WriteRepoFile(repoRoot, "Deleted.cs", "int deleted = 1;\n");
            var stagedModPath = WriteRepoFile(repoRoot, "StagedMod.cs", "int stagedMod = 1;\n");
            RunGitRaw(repoRoot, "add", ".");
            RunGitRaw(repoRoot, "commit", "-m", "initial commit");

            // Create working-tree Modified, Deleted, Untracked; and Staged Modified + Staged Newly Added.
            WriteRepoFile(repoRoot, "Tracked.cs", "int tracked = 2;\n");
            File.Delete(deletedPath);
            var untrackedPath = WriteRepoFile(repoRoot, "NewUntracked.cs", "int freshUntracked = 42;\n");

            WriteRepoFile(repoRoot, "StagedMod.cs", "int stagedMod = 2;\n");
            RunGitRaw(repoRoot, "add", "StagedMod.cs");

            var newStagedPath = WriteRepoFile(repoRoot, "NewStaged.cs", "int freshStaged = 99;\n");
            RunGitRaw(repoRoot, "add", "NewStaged.cs");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());

            // 1. Clicking Modified working-tree file opens WorkingTree Diff.
            var trackedRow = host.FindAllBySlot("scm-item-change").Single(el => el.GetAttribute("data-path") == "Tracked.cs");
            Assert.Equal("false", trackedRow.GetAttribute("data-open-direct"));
            host.Click(trackedRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.Kind == GitDiffKind.WorkingTree && shell.ActiveGitDiff.RelativePath == "Tracked.cs");

            // 2. Clicking Untracked file closes diff and opens file directly in normal editor.
            var untrackedRow = host.FindAllBySlot("scm-item-untracked").Single(el => el.GetAttribute("data-path") == "NewUntracked.cs");
            Assert.Equal("true", untrackedRow.GetAttribute("data-open-direct"));
            host.Click(untrackedRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveGitDiff is null &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "NewUntracked.cs", StringComparison.Ordinal));
            Assert.Contains("freshUntracked = 42", shell.ActiveDocument!.Text, StringComparison.Ordinal);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));

            // 3. Clicking Staged Modified file opens Staged Diff.
            var stagedModRow = host.FindAllBySlot("scm-item-staged").Single(el => el.GetAttribute("data-path") == "StagedMod.cs");
            Assert.Equal("false", stagedModRow.GetAttribute("data-open-direct"));
            host.Click(stagedModRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.Kind == GitDiffKind.Staged && shell.ActiveGitDiff.RelativePath == "StagedMod.cs");

            // 4. Clicking Staged Newly Added file closes diff and opens file directly in normal editor.
            var newStagedRow = host.FindAllBySlot("scm-item-staged").Single(el => el.GetAttribute("data-path") == "NewStaged.cs");
            Assert.Equal("true", newStagedRow.GetAttribute("data-open-direct"));
            host.Click(newStagedRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveGitDiff is null &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "NewStaged.cs", StringComparison.Ordinal));
            Assert.Contains("freshStaged = 99", shell.ActiveDocument!.Text, StringComparison.Ordinal);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));

            // 5. Clicking Deleted working-tree file still opens WorkingTree Diff.
            var deletedRow = host.FindAllBySlot("scm-item-change").Single(el => el.GetAttribute("data-path") == "Deleted.cs");
            Assert.Equal("false", deletedRow.GetAttribute("data-open-direct"));
            host.Click(deletedRow.FindFirstButton());
            await ui.WaitUntilAsync(host, () => shell.ActiveGitDiff?.Kind == GitDiffKind.WorkingTree && shell.ActiveGitDiff.RelativePath == "Deleted.cs");

            _ = trackedPath;
            _ = untrackedPath;
            _ = newStagedPath;

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // ==================== Issue #52 ====================

    [Fact]
    public void Issue52_ComputeCommitInputMetrics_HandlesSingleLine_MultiLine_SoftWrap_AndMaxHeightScroll()
    {
        var empty = SourceControlView.ComputeCommitInputMetrics("", availableWidthPx: 210);
        Assert.Equal(1, empty.VisualLines);
        Assert.Equal(SourceControlView.CommitInputMinHeightPx, empty.HeightPx);
        Assert.False(empty.NeedsScroll);

        var threeLines = SourceControlView.ComputeCommitInputMetrics("feat: title\n\nbody line", availableWidthPx: 210);
        Assert.Equal(3, threeLines.VisualLines);
        Assert.True(threeLines.HeightPx > SourceControlView.CommitInputMinHeightPx);
        Assert.True(threeLines.HeightPx < SourceControlView.CommitInputMaxHeightPx);
        Assert.False(threeLines.NeedsScroll);

        // Long single line without newlines must soft-wrap and grow height.
        var longSingleLine = SourceControlView.ComputeCommitInputMetrics(new string('a', 95), availableWidthPx: 210);
        Assert.True(longSingleLine.VisualLines >= 3);
        Assert.True(longSingleLine.HeightPx > SourceControlView.CommitInputMinHeightPx);

        // Wide CJK characters count as 2 columns and trigger soft wrapping.
        var cjkLine = SourceControlView.ComputeCommitInputMetrics(new string('中', 40), availableWidthPx: 210);
        Assert.True(cjkLine.VisualLines >= 2);
        Assert.True(cjkLine.HeightPx > SourceControlView.CommitInputMinHeightPx);

        // Many lines cap at CommitInputMaxHeightPx and enable scrolling.
        var fifteenLines = SourceControlView.ComputeCommitInputMetrics(string.Join('\n', Enumerable.Range(1, 15).Select(i => $"line {i}")), availableWidthPx: 210);
        Assert.Equal(15, fifteenLines.VisualLines);
        Assert.Equal(SourceControlView.CommitInputMaxHeightPx, fifteenLines.HeightPx);
        Assert.True(fifteenLines.NeedsScroll);
    }

    [Fact]
    public Task Issue52_CommitTextArea_AutoGrows_EnterInsertsNewline_AndCtrlOrCmdEnterCommits() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo();
            WriteRepoFile(repoRoot, "FeatureA.cs", "class FeatureA {}\n");
            RunGitRaw(repoRoot, "add", "FeatureA.cs");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(repoRoot, displayLocale: "en");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GitStatus.StagedChanges.Count == 1 && host.FindAllBySlot("scm-commit-input").Count == 1);

            var commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            Assert.Equal("Message (type a commit message and press Enter)", commitInput.GetAttribute("placeholder"));
            Assert.Equal("Commit message", commitInput.GetAttribute("aria-label"));
            Assert.Equal(SourceControlView.CommitInputMinHeightPx.ToString(CultureInfo.InvariantCulture), commitInput.GetAttribute("data-input-height-px"));
            Assert.Equal("false", commitInput.GetAttribute("data-scrollable"));
            var initialHeight = commitInput.GetBoundingClientRect().Height;

            // Focus commit TextArea, type line 1, press plain Enter -> inserts newline, does NOT commit.
            host.Click(commitInput);
            host.TypeText("feat: multiline title");
            host.KeyDown(commitInput, PhysicalKey.Enter, "\n", KeyModifiers.None);
            host.TypeText("detail line 2");
            await ui.DrainUiAsync(host, shell);

            Assert.Single(shell.GitStatus.StagedChanges);
            Assert.Contains("\n", shell.GitCommitMessage, StringComparison.Ordinal);
            Assert.Equal("feat: multiline title\ndetail line 2", shell.GitCommitMessage);

            commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            int grownHeightAttr = int.Parse(commitInput.GetAttribute("data-input-height-px")!, CultureInfo.InvariantCulture);
            Assert.True(grownHeightAttr > SourceControlView.CommitInputMinHeightPx, $"Expected grown height > {SourceControlView.CommitInputMinHeightPx}, got {grownHeightAttr}");
            Assert.True(commitInput.GetBoundingClientRect().Height > initialHeight, "Expected laid-out TextArea height to grow on multiline input.");

            // Two-way extension sync with many lines caps height at max and enables vertical scrolling.
            var longMsg = "Line 1: details\n\n" + string.Join('\n', Enumerable.Range(2, 13).Select(i => $"Line {i}: details"));
            shell.SetGitCommitMessageFromExtensionOnUi(repoRoot, longMsg);
            host.Frame();

            commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            Assert.Equal(SourceControlView.CommitInputMaxHeightPx.ToString(CultureInfo.InvariantCulture), commitInput.GetAttribute("data-input-height-px"));
            Assert.Equal("true", commitInput.GetAttribute("data-scrollable"));
            Assert.True(commitInput.GetBoundingClientRect().Height <= SourceControlView.CommitInputMaxHeightPx + 1f);

            // Press Ctrl+Enter -> triggers commit and resets commit message + height.
            host.KeyDown(commitInput, PhysicalKey.Enter, "\n", KeyModifiers.Control);
            await ui.WaitUntilAsync(host, () => shell.GitStatus.StagedChanges.Count == 0 && string.IsNullOrEmpty(shell.GitCommitMessage));

            var commitsAfterCtrlEnter = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync(5));
            Assert.Single(commitsAfterCtrlEnter);
            Assert.Equal("Line 1: details", commitsAfterCtrlEnter[0].Subject);
            Assert.Contains("Line 14: details", commitsAfterCtrlEnter[0].Body, StringComparison.Ordinal);

            commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            Assert.Equal(SourceControlView.CommitInputMinHeightPx.ToString(CultureInfo.InvariantCulture), commitInput.GetAttribute("data-input-height-px"));

            // Also verify Cmd+Enter (KeyModifiers.Meta) triggers commit.
            WriteRepoFile(repoRoot, "FeatureB.cs", "class FeatureB {}\n");
            RunGitRaw(repoRoot, "add", "FeatureB.cs");
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            Assert.Single(shell.GitStatus.StagedChanges);

            shell.SetGitCommitMessage("feat: second commit\n\nwith meta enter");
            host.Frame();
            commitInput = Assert.Single(host.FindAllBySlot("scm-commit-input"));
            host.Click(commitInput);
            host.KeyDown(commitInput, PhysicalKey.Enter, "\n", KeyModifiers.Meta);
            await ui.WaitUntilAsync(host, () => shell.GitStatus.StagedChanges.Count == 0 && string.IsNullOrEmpty(shell.GitCommitMessage));

            var commitsAfterMetaEnter = await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync(5));
            Assert.Equal(2, commitsAfterMetaEnter.Count);
            Assert.Equal("feat: second commit", commitsAfterMetaEnter[0].Subject);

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
                    dir.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    // ==================== Test Stubs & Single-UI-Thread Harness ====================

    private sealed class ConfigurableGitServiceStub(string repoRoot) : IGitRepositoryService
    {
        public bool IsGitAvailable => true;
        public string? GitExecutablePath => "git";
        public GitRepositorySnapshot Status { get; set; } = GitRepositorySnapshot.NotARepository(isGitAvailable: true);
        public IReadOnlyList<GitCommitSummary> Commits { get; set; } = Array.Empty<GitCommitSummary>();
        public Func<int, int, CancellationToken, Task>? OnGetRecentCommitsAsync { get; set; }

        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default) =>
            Task.FromResult<string?>(repoRoot);

        public Task<GitRepositorySnapshot> GetStatusAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(Status);

        public Task<GitBlobSnapshot> ReadHeadFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string root, string relativePath, int stage, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string root, int maxCount = 20, CancellationToken ct = default) =>
            GetRecentCommitsAsync(root, maxCount, skip: 0, ct);

        public async Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string root, int maxCount, int skip, CancellationToken ct = default)
        {
            if (OnGetRecentCommitsAsync is { } hook)
                await hook(maxCount, skip, ct).ConfigureAwait(false);

            if (maxCount <= 0 || skip >= Commits.Count)
                return Array.Empty<GitCommitSummary>();

            int effectiveSkip = Math.Max(0, skip);
            int take = Math.Min(maxCount, Commits.Count - effectiveSkip);
            var page = new GitCommitSummary[take];
            for (int i = 0; i < take; i++)
                page[i] = Commits[effectiveSkip + i];
            return page;
        }

        public Task<GitOperationResult> StageAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> StageAllAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> UnstageAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> UnstageAllAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> DeleteUntrackedFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));

        public Task<GitOperationResult> CommitAsync(string root, string message, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(Status));
    }

    private sealed class LegacyThreeArgCommitsStub(IReadOnlyList<GitCommitSummary> commits) : IGitRepositoryService
    {
        public bool IsGitAvailable => true;
        public string? GitExecutablePath => "git";
        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default) => Task.FromResult<string?>(workspacePath);
        public Task<GitRepositorySnapshot> GetStatusAsync(string repoRoot, CancellationToken ct = default) => Task.FromResult(GitRepositorySnapshot.NotARepository(true));
        public Task<GitBlobSnapshot> ReadHeadFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<GitBlobSnapshot> ReadIndexFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string repoRoot, string relativePath, int stage, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repoRoot, int maxCount = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GitCommitSummary>>(commits.Take(maxCount).ToArray());
        public Task<GitOperationResult> StageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> UnstageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> DeleteUntrackedFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
        public Task<GitOperationResult> CommitAsync(string repoRoot, string message, CancellationToken ct = default) => Task.FromResult(GitOperationResult.Failure("stub"));
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Visit(root, sb);
        return sb.ToString();

        static void Visit(Element el, StringBuilder sb)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(te.Content);
            }
            else if (el is TextNodeElement tn && !string.IsNullOrEmpty(tn.Text))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(tn.Text);
            }
            foreach (var child in el.Children)
                Visit(child, sb);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ctx = new UiTestContext();
            try
            {
                var task = body(ctx);
                ctx.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "ScmIssues47To52UiTest",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = [];
        private readonly QueueSynchronizationContext syncContext;
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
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

file static class Scm47To52ElementExtensions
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
