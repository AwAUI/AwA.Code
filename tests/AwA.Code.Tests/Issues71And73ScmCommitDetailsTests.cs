using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Issues71And73ScmCommitDetailsTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // =========================================================================
    // Issue #71: Hover stats loading stability (0 full SCM rebuilds, fixed height)
    // =========================================================================

    [Fact]
    public Task Issue71_RecentCommitHoverStats_DoesNotTriggerFullScmRebuilds_AndKeepsReservedStatsHeight() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var appPath = WriteRepoFile(repoRoot, "App.cs", "line1\nline2\nline3\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial commit");

            WriteRepoFile(repoRoot, "App.cs", "line1\nline2-updated\nline3\nline4\nline5\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "feat: stabilize recent commit hover card");

            var innerGit = new GitRepositoryService();
            var statsGate = new TaskCompletionSource<GitCommitStats?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var statsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayedGit = new DelayedStatsGitService(innerGit, statsStarted, statsGate.Task);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(appPath);
            shell.ConfigureGitService(delayedGit);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 2);

            for (int f = 0; f < 20; f++)
                host.AdvanceClock(25);
            host.Frame();

            int expansionRevBeforeHover = shell.RecentCommitExpansionRevisionState.Peek();
            int statsRevBeforeHover = shell.RecentCommitStatsRevisionState.Peek();

            // Hover over top commit row to open HoverCard while GetCommitStatsAsync is still pending.
            var commitItem = host.FindAllBySlot("scm-commit-item")[0];
            host.PointerMove(CenterOf(commitItem), PointerButtons.None);
            for (int f = 0; f < 25; f++)
                host.AdvanceClock(25);
            host.Frame();

            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("scm-commit-hover-card").Count == 1 &&
                statsStarted.Task.IsCompleted);
            await ui.DrainUiAsync(host, shell);

            // Opening hover + starting stats load must NOT bump recentCommitExpansionRevision (no full SCM rebuild!)
            // and must NOT double-bump recentCommitStatsRevision on load start.
            Assert.Equal(expansionRevBeforeHover, shell.RecentCommitExpansionRevisionState.Peek());
            Assert.Equal(statsRevBeforeHover, shell.RecentCommitStatsRevisionState.Peek());

            // Reserved stats row must ALREADY exist in loading state with stable height before stats arrive.
            var loadingStatsRow = Assert.Single(host.FindAllBySlot("scm-commit-hover-stats"));
            Assert.Equal("loading", loadingStatsRow.GetAttribute("data-state"));
            var loadingContent = Assert.Single(
                host.FindAllBySlot("arc-hover-card-content"),
                e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal));

            float statsHeightLoading = loadingStatsRow.BoundingRect.Height;
            float contentHeightLoading = loadingContent.BoundingRect.Height;
            float contentYLoading = loadingContent.BoundingRect.Y;
            Assert.True(statsHeightLoading >= 18f, $"Expected reserved stats row height >= 18px, got {statsHeightLoading}");

            // Complete stats load -> only isolated stats revision increments ONCE; expansion revision stays unchanged!
            statsGate.TrySetResult(new GitCommitStats(FilesChanged: 2, Insertions: 15, Deletions: 4));
            await ui.WaitUntilAsync(host, () =>
            {
                var rows = host.FindAllBySlot("scm-commit-hover-stats");
                return rows.Count == 1 && string.Equals(rows[0].GetAttribute("data-state"), "loaded", StringComparison.Ordinal);
            });
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(expansionRevBeforeHover, shell.RecentCommitExpansionRevisionState.Peek());
            Assert.Equal(statsRevBeforeHover + 1, shell.RecentCommitStatsRevisionState.Peek());

            var loadedStatsRow = Assert.Single(host.FindAllBySlot("scm-commit-hover-stats"));
            var loadedContent = Assert.Single(
                host.FindAllBySlot("arc-hover-card-content"),
                e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal));

            // Height and vertical position remain rock-solid (zero jitter!).
            Assert.InRange(Math.Abs(loadedStatsRow.BoundingRect.Height - statsHeightLoading), 0f, 0.5f);
            Assert.InRange(Math.Abs(loadedContent.BoundingRect.Height - contentHeightLoading), 0f, 0.5f);
            Assert.InRange(Math.Abs(loadedContent.BoundingRect.Y - contentYLoading), 0f, 0.5f);

            Assert.Contains("+15", CollectText(loadedStatsRow), StringComparison.Ordinal);
            Assert.Contains("-4", CollectText(loadedStatsRow), StringComparison.Ordinal);
            Assert.Empty(host.Diagnostics);

            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Issue #71 (+ #57): No nested text overflow clipping; outer container scrolls
    // =========================================================================

    [Fact]
    public Task Issue71_RecentCommitHoverCard_NoNestedTextOverflowClipping_AndOuterScrollContainerScrollsCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var readmePath = WriteRepoFile(repoRoot, "README.md", "initial\n");
            RunGitRaw(repoRoot, "add", "README.md");

            var bodyBuilder = new StringBuilder();
            for (int i = 1; i <= 45; i++)
            {
                bodyBuilder.Append(CultureInfo.InvariantCulture, $"Body line {i:D2}: verifying single outer scroll container without mid-line clipping.\n");
            }
            bodyBuilder.Append("FINAL_BODY_MARKER_ISSUE_71");

            RunGitRaw(repoRoot, "commit", "-m", "feat: very long commit body hover scrolling test", "-m", bodyBuilder.ToString());

            using var host = new ArcTestHost(1360, 760);
            var shell = CreateTestWorkbench(readmePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 1);

            for (int f = 0; f < 20; f++)
                host.AdvanceClock(25);
            host.Frame();

            var commitItem = Assert.Single(host.FindAllBySlot("scm-commit-item"));
            host.PointerMove(CenterOf(commitItem), PointerButtons.None);
            for (int f = 0; f < 25; f++)
                host.AdvanceClock(25);
            host.Frame();

            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("scm-commit-hover-card").Count == 1 &&
                host.FindAllBySlot("scm-commit-hover-body").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var hoverContent = Assert.Single(
                host.FindAllBySlot("arc-hover-card-content"),
                e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal));
            var outerStyle = hoverContent.GetAttribute("style") ?? string.Empty;
            Assert.Contains("overflow-y:auto", outerStyle, StringComparison.Ordinal);

            // Inner body wrapper and its Text child must NOT have nested overflow-y:auto or max-height:220px.
            var bodyWrap = Assert.Single(host.FindAllBySlot("scm-commit-hover-body"));
            var bodyWrapStyle = bodyWrap.GetAttribute("style") ?? string.Empty;
            Assert.DoesNotContain("overflow-y:auto", bodyWrapStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("max-height:220px", bodyWrapStyle, StringComparison.Ordinal);

            var bodyTextEl = Assert.Single(bodyWrap.Children, c => c is TextElement);
            var bodyTextStyle = bodyTextEl.GetAttribute("style") ?? string.Empty;
            Assert.DoesNotContain("overflow-y:auto", bodyTextStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("max-height:220px", bodyTextStyle, StringComparison.Ordinal);

            var bodyText = CollectText(bodyWrap);
            Assert.Contains("Body line 01", bodyText, StringComparison.Ordinal);
            Assert.Contains("FINAL_BODY_MARKER_ISSUE_71", bodyText, StringComparison.Ordinal);
            Assert.True(
                bodyWrap.BoundingRect.Height > 250f,
                $"Expected full unclipped body height > 250px (not clipped at 220px), got {bodyWrap.BoundingRect.Height}");

            // Action buttons at bottom must keep full unshrunk height (not squished by flex-shrink).
            var copyHashBtn = Assert.Single(host.FindAllBySlot("scm-commit-hover-copy-hash"));
            var copyMsgBtn = Assert.Single(host.FindAllBySlot("scm-commit-hover-copy-message"));
            Assert.True(copyHashBtn.BoundingRect.Height >= 20f, $"Expected copyHashBtn height >= 20px, got {copyHashBtn.BoundingRect.Height}");
            Assert.True(copyMsgBtn.BoundingRect.Height >= 20f, $"Expected copyMsgBtn height >= 20px, got {copyMsgBtn.BoundingRect.Height}");

            // Outer HoverCardContent must provide a working vertical scroll controller to reach the bottom.
            Assert.NotNull(hoverContent.ScrollController);
            Assert.True(
                hoverContent.ScrollController!.MaxOffset.Y > 0,
                $"Expected scrollable outer HoverCardContent (MaxOffset.Y > 0), got {hoverContent.ScrollController.MaxOffset.Y}");
            hoverContent.ScrollController.JumpTo(0, hoverContent.ScrollController.MaxOffset.Y);
            await ui.DrainUiAsync(host, shell);
            Assert.True(hoverContent.ScrollController.OffsetY > 0);
            Assert.Empty(host.Diagnostics);

            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Issue #73 (Part 1): Recent Commits HoverCard green/red stats & alignment
    // =========================================================================

    [Fact]
    public Task Issue73_RecentCommitHoverCard_StylesDiffStatsInThemeGreenRed_AndAlignsWithFilesChanged() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var appPath = WriteRepoFile(repoRoot, "App.cs", "a\nb\nc\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Base commit");

            WriteRepoFile(repoRoot, "App.cs", "a\nb-edited\nc\nd\ne\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "feat: colored aligned diff stats");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(appPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 2);

            for (int f = 0; f < 20; f++)
                host.AdvanceClock(25);
            host.Frame();

            var commitItem = host.FindAllBySlot("scm-commit-item")[0];
            host.PointerMove(CenterOf(commitItem), PointerButtons.None);
            for (int f = 0; f < 25; f++)
                host.AdvanceClock(25);
            host.Frame();

            await ui.WaitUntilAsync(host, () =>
            {
                var rows = host.FindAllBySlot("scm-commit-hover-stats");
                return rows.Count == 1 && string.Equals(rows[0].GetAttribute("data-state"), "loaded", StringComparison.Ordinal);
            });
            await ui.DrainUiAsync(host, shell);

            // Verify Dark theme explicit green/red colors (no unresolved .wb-root CSS variables in portaled HoverCard).
            var insEl = Assert.Single(host.FindAllBySlot("scm-commit-hover-insertions"));
            var delEl = Assert.Single(host.FindAllBySlot("scm-commit-hover-deletions"));
            var filesEl = Assert.Single(host.FindAllBySlot("scm-commit-hover-files-changed"));

            Assert.Equal("+3", CollectText(insEl));
            Assert.Equal("-1", CollectText(delEl));
            Assert.Contains("1 file(s) changed", CollectText(filesEl), StringComparison.Ordinal);

            var insText = Assert.Single(insEl.Children, c => c is TextElement);
            var delText = Assert.Single(delEl.Children, c => c is TextElement);
            var insStyleDark = insText.GetAttribute("style") ?? string.Empty;
            var delStyleDark = delText.GetAttribute("style") ?? string.Empty;
            Assert.DoesNotContain("var(--wb-", insStyleDark, StringComparison.Ordinal);
            Assert.DoesNotContain("var(--wb-", delStyleDark, StringComparison.Ordinal);
            Assert.Contains("#73c991", insStyleDark, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#f14c4c", delStyleDark, StringComparison.OrdinalIgnoreCase);

            // Verify vertical center alignment across +N, -M, and trailing changed-file label.
            float insMidY = insEl.BoundingRect.Y + insEl.BoundingRect.Height * 0.5f;
            float delMidY = delEl.BoundingRect.Y + delEl.BoundingRect.Height * 0.5f;
            float filesMidY = filesEl.BoundingRect.Y + filesEl.BoundingRect.Height * 0.5f;
            Assert.InRange(Math.Abs(insMidY - filesMidY), 0f, 1.5f);
            Assert.InRange(Math.Abs(delMidY - filesMidY), 0f, 1.5f);

            // Switch to Light theme -> live color update to accessible light-theme green/red!
            shell.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);

            var insElLight = Assert.Single(host.FindAllBySlot("scm-commit-hover-insertions"));
            var delElLight = Assert.Single(host.FindAllBySlot("scm-commit-hover-deletions"));
            var insStyleLight = Assert.Single(insElLight.Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            var delStyleLight = Assert.Single(delElLight.Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            Assert.Contains("#1a7f37", insStyleLight, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#cf222e", delStyleLight, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(host.Diagnostics);

            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Issue #73 (Part 2): Git Commit History Graph details panel diff stats
    // =========================================================================

    [Fact]
    public Task Issue73_GitGraphInspector_LoadsAndDisplaysStyledDiffLineStats_AlongsideChangedFiles() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var firstPath = WriteRepoFile(repoRoot, "Alpha.cs", "line1\nline2\nline3\n");
            WriteRepoFile(repoRoot, "Beta.cs", "old1\nold2\n");
            RunGitRaw(repoRoot, "add", "Alpha.cs", "Beta.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial graph commit");

            // Modify Alpha (+2 / -1) and Beta (+2 / -1) => total +4 / -2 across 2 files.
            WriteRepoFile(repoRoot, "Alpha.cs", "line1\nline2-mod\nline3\nline4\n");
            WriteRepoFile(repoRoot, "Beta.cs", "old1\nnew2\nnew3\n");
            RunGitRaw(repoRoot, "add", "Alpha.cs", "Beta.cs");
            RunGitRaw(repoRoot, "commit", "-m", "feat: show diff line stats in git graph details");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(firstPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            using var graphHost = new ArcTestHost(1120, 740);
            graphHost.Mount(new GitGraphProbeHost(shell));

            shell.OpenGitGraphOnUi();
            await ui.WaitUntilAsync(graphHost, () =>
                !shell.IsGitGraphLoading &&
                shell.GitGraphSnapshot.Rows.Count == 2 &&
                graphHost.FindAllBySlot("git-graph-row").Count == 2);
            await ui.DrainUiAsync(graphHost, shell);

            // Click top commit row -> loads changed files AND diff stats asynchronously without blocking UI.
            var topRow = graphHost.FindAllBySlot("git-graph-row")[0];
            graphHost.Click(topRow);
            await ui.WaitUntilAsync(graphHost, () =>
                graphHost.FindAllBySlot("git-graph-inspector").Count == 1 &&
                graphHost.FindAllBySlot("git-graph-inspector-stats").Count == 1 &&
                graphHost.FindAllBySlot("git-graph-file-row").Count == 2);
            await ui.DrainUiAsync(graphHost, shell);

            Assert.NotNull(shell.GitGraphSelectedStats);
            Assert.Equal(2, shell.GitGraphSelectedStats!.FilesChanged);
            Assert.Equal(4, shell.GitGraphSelectedStats.Insertions);
            Assert.Equal(2, shell.GitGraphSelectedStats.Deletions);

            var filesHeader = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-files-header"));
            var statsEl = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-stats"));
            var insEl = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-insertions"));
            var delEl = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-deletions"));

            Assert.Equal("4", statsEl.GetAttribute("data-insertions"));
            Assert.Equal("2", statsEl.GetAttribute("data-deletions"));
            Assert.Equal("2", statsEl.GetAttribute("data-files-changed"));
            Assert.Equal("+4", CollectText(insEl));
            Assert.Equal("-2", CollectText(delEl));

            // Theme green/red styling in Dark theme.
            var insStyleDark = Assert.Single(insEl.Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            var delStyleDark = Assert.Single(delEl.Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            Assert.Contains("#73c991", insStyleDark, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#f14c4c", delStyleDark, StringComparison.OrdinalIgnoreCase);

            // Vertically centered alongside Changed Files count.
            float headerMidY = filesHeader.BoundingRect.Y + filesHeader.BoundingRect.Height * 0.5f;
            float insMidY = insEl.BoundingRect.Y + insEl.BoundingRect.Height * 0.5f;
            float delMidY = delEl.BoundingRect.Y + delEl.BoundingRect.Height * 0.5f;
            Assert.InRange(Math.Abs(insMidY - headerMidY), 0f, 1.5f);
            Assert.InRange(Math.Abs(delMidY - headerMidY), 0f, 1.5f);

            // Switch to Light theme -> stats adapt to light-theme green/red.
            shell.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            await ui.DrainUiAsync(graphHost, shell);

            var insStyleLight = Assert.Single(Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-insertions")).Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            var delStyleLight = Assert.Single(Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-deletions")).Children, c => c is TextElement).GetAttribute("style") ?? string.Empty;
            Assert.Contains("#1a7f37", insStyleLight, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#cf222e", delStyleLight, StringComparison.OrdinalIgnoreCase);

            // Clearing selection resets GitGraphSelectedStats cleanly.
            shell.ClearGitGraphSelectionOnUi();
            Assert.Null(shell.GitGraphSelectedStats);

            Assert.Empty(graphHost.Diagnostics);
            Assert.Empty(host.Diagnostics);

            shell.DisposeGitGraphOnTeardown();
            shell.DetachSourceControlOnTeardown();
            graphHost.Dispose();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Helpers
    // =========================================================================

    private sealed class DelayedStatsGitService(
        GitRepositoryService inner,
        TaskCompletionSource statsStarted,
        Task<GitCommitStats?> statsTask) : IGitRepositoryService
    {
        public bool IsGitAvailable => inner.IsGitAvailable;
        public string? GitExecutablePath => inner.GitExecutablePath;

        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default) =>
            inner.DiscoverRepositoryRootAsync(workspacePath, ct);

        public Task<IReadOnlyList<string>> DiscoverRepositoriesAsync(string workspacePath, int maxDepth = 1, CancellationToken ct = default) =>
            inner.DiscoverRepositoriesAsync(workspacePath, maxDepth, ct);

        public Task<GitRepositorySnapshot> GetStatusAsync(string repoRoot, CancellationToken ct = default) =>
            inner.GetStatusAsync(repoRoot, ct);

        public Task<GitBlobSnapshot> ReadHeadFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            inner.ReadHeadFileAsync(repoRoot, relativePath, ct);

        public Task<GitBlobSnapshot> ReadIndexFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            inner.ReadIndexFileAsync(repoRoot, relativePath, ct);

        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string repoRoot, string relativePath, int stage, CancellationToken ct = default) =>
            inner.ReadIndexStageFileAsync(repoRoot, relativePath, stage, ct);

        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repoRoot, int maxCount = 20, CancellationToken ct = default) =>
            inner.GetRecentCommitsAsync(repoRoot, maxCount, ct);

        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repoRoot, int maxCount, int skip, CancellationToken ct = default) =>
            inner.GetRecentCommitsAsync(repoRoot, maxCount, skip, ct);

        public Task<IReadOnlyList<GitCommitFileChange>> GetCommitFilesAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
            inner.GetCommitFilesAsync(repoRoot, commitHash, ct);

        public Task<GitCommitStats?> GetCommitStatsAsync(string repoRoot, string commitHash, CancellationToken ct = default)
        {
            statsStarted.TrySetResult();
            return statsTask.WaitAsync(ct);
        }

        public Task<GitOperationResult> StageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            inner.StageAsync(repoRoot, relativePaths, ct);

        public Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken ct = default) =>
            inner.StageAllAsync(repoRoot, ct);

        public Task<GitOperationResult> UnstageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            inner.UnstageAsync(repoRoot, relativePaths, ct);

        public Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default) =>
            inner.UnstageAllAsync(repoRoot, ct);

        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            inner.DiscardWorkingTreeChangesAsync(repoRoot, relativePaths, ct);

        public Task<GitOperationResult> DeleteUntrackedFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
            inner.DeleteUntrackedFileAsync(repoRoot, relativePath, ct);

        public Task<GitOperationResult> CommitAsync(string repoRoot, string message, CancellationToken ct = default) =>
            inner.CommitAsync(repoRoot, message, ct);
    }

    private sealed partial class GitGraphProbeHost(Workbench shell) : Component
    {
        protected override Node Build() => new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;",
            Children = [shell.BuildGitGraphTabHostOnUi()],
        };
    }

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-issues71-73-")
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
        for (int i = 0; i < args.Length; i++)
            psi.ArgumentList.Add(args[i]);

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
        var profileDir = CreateTempDirectory("awacode-issues71-73-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            EnableWorkspaceTrustStartupPrompt = false,
            EnableFirstRunImportPrompt = false,
            EnableAutoUpdateChecks = false,
            IsWorkspaceTrusted = true,
            DisplayLocaleOverride = "en",
            ProfileDirectory = profileDir,
        });
    }

    private static Point CenterOf(Element el)
    {
        var r = el.BoundingRect;
        return new Point(r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f);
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
            else if (node is TextNodeElement tn && !string.IsNullOrEmpty(tn.Text))
                target.Append(tn.Text);
            foreach (var child in node.Children)
                Collect(child, target);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadPump, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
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
            Name = "Issues71And73ScmCommitDetailsTests-UI",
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
