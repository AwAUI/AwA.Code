using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Svg;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave30GitGraphTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Git Log %x1f / %x1e Byte Parsing & All 4 Ref Decoration Kinds
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseGitLogOutput_ParsesRecordsParentsAndAllFourRefDecorationKinds()
    {
        const string record1 =
            "1111111111111111111111111111111111111111\x1f" +
            "1111111\x1f" +
            "2222222222222222222222222222222222222222 3333333333333333333333333333333333333333\x1f" +
            "Alice Dev\x1f" +
            "alice@example.com\x1f" +
            "2026-04-10T12:30:00+08:00\x1f" +
            "HEAD -> main, tag: v1.0, origin/main, develop\x1f" +
            "Merge branch 'feature/graph'\x1e\n";

        const string record2 =
            "2222222222222222222222222222222222222222\x1f" +
            "\x1f" + // blank short hash should fallback to 7-char prefix of full hash
            "\x1f" + // root commit (0 parents)
            "Bob Ops\x1f" +
            "bob@example.com\x1f" +
            "2026-04-09T08:00:00Z\x1f" +
            "HEAD, upstream/dev\x1f" +
            "Initial commit\x1e\n";

        var bytes = Utf8NoBom.GetBytes(record1 + record2);
        var commits = GitGraphLayoutEngine.ParseGitLogOutput(bytes);

        Assert.Equal(2, commits.Count);

        var c1 = commits[0];
        Assert.Equal("1111111111111111111111111111111111111111", c1.Hash);
        Assert.Equal("1111111", c1.ShortHash);
        Assert.Equal(
            ["2222222222222222222222222222222222222222", "3333333333333333333333333333333333333333"],
            c1.ParentHashes);
        Assert.Equal("Alice Dev", c1.AuthorName);
        Assert.Equal("alice@example.com", c1.AuthorEmail);
        Assert.Equal(new DateTimeOffset(2026, 4, 10, 12, 30, 0, TimeSpan.FromHours(8)), c1.AuthoredAt);
        Assert.Equal("Merge branch 'feature/graph'", c1.Subject);

        Assert.Equal(4, c1.Refs.Count);
        Assert.Equal(new GitRefDecoration("main", GitRefDecorationKind.LocalBranch, IsCurrentHead: true), c1.Refs[0]);
        Assert.Equal(new GitRefDecoration("v1.0", GitRefDecorationKind.Tag, IsCurrentHead: false), c1.Refs[1]);
        Assert.Equal(new GitRefDecoration("origin/main", GitRefDecorationKind.RemoteBranch, IsCurrentHead: false), c1.Refs[2]);
        Assert.Equal(new GitRefDecoration("develop", GitRefDecorationKind.LocalBranch, IsCurrentHead: false), c1.Refs[3]);

        var c2 = commits[1];
        Assert.Equal("2222222222222222222222222222222222222222", c2.Hash);
        Assert.Equal("2222222", c2.ShortHash);
        Assert.Empty(c2.ParentHashes);
        Assert.Equal("Bob Ops", c2.AuthorName);
        Assert.Equal("Initial commit", c2.Subject);
        Assert.Equal(2, c2.Refs.Count);
        Assert.Equal(new GitRefDecoration("HEAD", GitRefDecorationKind.Head, IsCurrentHead: true), c2.Refs[0]);
        Assert.Equal(new GitRefDecoration("upstream/dev", GitRefDecorationKind.RemoteBranch, IsCurrentHead: false), c2.Refs[1]);

        // Search helper matches subject, author, hash, short hash, and ref names case-insensitively.
        Assert.True(GitGraphLayoutEngine.MatchesSearchQuery(c1, "FEATURE/GRAPH"));
        Assert.True(GitGraphLayoutEngine.MatchesSearchQuery(c1, "alice"));
        Assert.True(GitGraphLayoutEngine.MatchesSearchQuery(c1, "v1.0"));
        Assert.True(GitGraphLayoutEngine.MatchesSearchQuery(c1, "1111111"));
        Assert.False(GitGraphLayoutEngine.MatchesSearchQuery(c1, "nonexistent-token"));
    }

    // -------------------------------------------------------------------------
    // 2. Topological Layout: Linear Chain, Branch + Merge Diamond, Octopus Merge
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputeLayout_LinearChain_StaysOnSingleLaneWithCleanConnections()
    {
        var commits = new GitGraphCommit[]
        {
            MakeCommit("c3", ["c2"], "Third commit", [new GitRefDecoration("main", GitRefDecorationKind.LocalBranch, true)]),
            MakeCommit("c2", ["c1"], "Second commit"),
            MakeCommit("c1", [], "Root commit"),
        };

        var snapshot = GitGraphLayoutEngine.ComputeLayout("/repo", commits);

        Assert.Equal(1, snapshot.MaxLanes);
        Assert.Equal(3, snapshot.Rows.Count);

        // Tip commit: no incoming edges, straight outgoing (0 -> 0).
        var r0 = snapshot.Rows[0];
        Assert.Equal(0, r0.Column);
        Assert.Equal(0, r0.ColorIndex);
        Assert.Equal(1, r0.LaneCount);
        Assert.Empty(r0.IncomingEdges);
        Assert.Empty(r0.PassThroughLanes);
        Assert.Single(r0.OutgoingEdges, new GitGraphEdge(0, 0, 0, IsMerge: false));
        Assert.False(r0.IsMergeCommit);

        // Middle commit: incoming (0 -> 0), outgoing (0 -> 0).
        var r1 = snapshot.Rows[1];
        Assert.Equal(0, r1.Column);
        Assert.Single(r1.IncomingEdges, new GitGraphEdge(0, 0, 0, IsMerge: false));
        Assert.Single(r1.OutgoingEdges, new GitGraphEdge(0, 0, 0, IsMerge: false));

        // Root commit: incoming (0 -> 0), no outgoing edges.
        var r2 = snapshot.Rows[2];
        Assert.Equal(0, r2.Column);
        Assert.Single(r2.IncomingEdges, new GitGraphEdge(0, 0, 0, IsMerge: false));
        Assert.Empty(r2.OutgoingEdges);
    }

    [Fact]
    public void ComputeLayout_BranchAndMergeDiamond_AssignsDistinctLanesMergeEdgesAndCompactsAfterMerge()
    {
        // Diamond:
        //   M (parents: A, B)
        //   A (parent: Root)
        //   B (parent: Root)
        //   Root (parents: [])
        var commits = new GitGraphCommit[]
        {
            MakeCommit("M", ["A", "B"], "Merge feature into main", [new GitRefDecoration("main", GitRefDecorationKind.LocalBranch, true)]),
            MakeCommit("A", ["Root"], "Work on main"),
            MakeCommit("B", ["Root"], "Work on feature", [new GitRefDecoration("feature", GitRefDecorationKind.LocalBranch)]),
            MakeCommit("Root", [], "Initial commit"),
        };

        var snapshot = GitGraphLayoutEngine.ComputeLayout("/repo", commits);

        Assert.Equal(2, snapshot.MaxLanes);
        Assert.Equal(4, snapshot.Rows.Count);

        var rowM = snapshot.Rows[0];
        Assert.True(rowM.IsMergeCommit);
        Assert.Equal(0, rowM.Column);
        Assert.Equal(2, rowM.LaneCount);
        Assert.Equal(2, rowM.OutgoingEdges.Count);
        Assert.Equal(new GitGraphEdge(0, 0, 0, IsMerge: false), rowM.OutgoingEdges[0]);
        Assert.Equal(new GitGraphEdge(0, 1, 1, IsMerge: true), rowM.OutgoingEdges[1]);

        var rowA = snapshot.Rows[1];
        Assert.Equal(0, rowA.Column);
        Assert.Single(rowA.PassThroughLanes, (1, 1));
        Assert.Single(rowA.OutgoingEdges, new GitGraphEdge(0, 0, 0, IsMerge: false));

        var rowB = snapshot.Rows[2];
        Assert.Equal(1, rowB.Column);
        Assert.Equal(1, rowB.ColorIndex);
        Assert.Single(rowB.PassThroughLanes, (0, 0));
        // B's parent Root is already expected on column 0 -> converges 1 -> 0 and frees lane 1!
        Assert.Single(rowB.OutgoingEdges, new GitGraphEdge(1, 0, 1, IsMerge: false));

        // Root compacts back to 1 lane after lane 1 closed!
        var rowRoot = snapshot.Rows[3];
        Assert.Equal(0, rowRoot.Column);
        Assert.Equal(1, rowRoot.LaneCount);
        Assert.Empty(rowRoot.PassThroughLanes);
        Assert.Empty(rowRoot.OutgoingEdges);

        // Verify generated inline SVG parses cleanly with zero diagnostics across dark, light, and high-contrast themes.
        int width = GitGraphView.ComputeGraphColumnWidth(snapshot.MaxLanes);
        foreach (var row in snapshot.Rows)
        {
            var darkSvg = GitGraphView.BuildLaneSvgMarkup(row, width, isLightTheme: false, isHighContrast: false, dotInnerFill: "#1f1f1f");
            var lightSvg = GitGraphView.BuildLaneSvgMarkup(row, width, isLightTheme: true, isHighContrast: false, dotInnerFill: "#ffffff");
            var hcSvg = GitGraphView.BuildLaneSvgMarkup(row, width, isLightTheme: false, isHighContrast: true, dotInnerFill: "#000000");

            Assert.Empty(SvgDocument.Parse(darkSvg).Diagnostics);
            Assert.Empty(SvgDocument.Parse(lightSvg).Diagnostics);
            Assert.Empty(SvgDocument.Parse(hcSvg).Diagnostics);
        }
    }

    [Fact]
    public void ComputeLayout_OctopusMerge_AllocatesDistinctMergeLanesAndCompactsToRoot()
    {
        var commits = new GitGraphCommit[]
        {
            MakeCommit("Octo", ["P1", "P2", "P3"], "Octopus merge"),
            MakeCommit("P1", ["Base"], "Branch 1"),
            MakeCommit("P2", ["Base"], "Branch 2"),
            MakeCommit("P3", ["Base"], "Branch 3"),
            MakeCommit("Base", [], "Base commit"),
        };

        var snapshot = GitGraphLayoutEngine.ComputeLayout("/repo", commits);

        Assert.Equal(3, snapshot.MaxLanes);
        Assert.Equal(5, snapshot.Rows.Count);

        var octo = snapshot.Rows[0];
        Assert.True(octo.IsMergeCommit);
        Assert.Equal(0, octo.Column);
        Assert.Equal(3, octo.OutgoingEdges.Count);
        Assert.Equal(new GitGraphEdge(0, 0, 0, IsMerge: false), octo.OutgoingEdges[0]);
        Assert.Equal(new GitGraphEdge(0, 1, 1, IsMerge: true), octo.OutgoingEdges[1]);
        Assert.Equal(new GitGraphEdge(0, 2, 2, IsMerge: true), octo.OutgoingEdges[2]);

        Assert.Equal(0, snapshot.Rows[1].Column);
        Assert.Equal(1, snapshot.Rows[2].Column);
        Assert.Equal(2, snapshot.Rows[3].Column);

        // Converges back to 1 lane on Base!
        var baseRow = snapshot.Rows[4];
        Assert.Equal(0, baseRow.Column);
        Assert.Equal(1, baseRow.LaneCount);
        Assert.Empty(baseRow.PassThroughLanes);
    }

    // -------------------------------------------------------------------------
    // 3. Real Temporary git init Repository Integration (Merge, Tag, Branch Filter)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GetCommitGraphAsync_RealGitRepo_LoadsMergeGraphRefsPaginationAndBranchFilter()
    {
        var repoRoot = InitTempRepo("main");

        // 1) Initial commit on main
        WriteRepoFile(repoRoot, "README.md", "# Git Graph Repo\n");
        RunGitRaw(repoRoot, "add", "README.md");
        RunGitRaw(repoRoot, "commit", "-m", "Initial commit on main");

        // 2) Branch feature/graph and commit
        RunGitRaw(repoRoot, "checkout", "-b", "feature/graph");
        WriteRepoFile(repoRoot, "Feature.cs", "public static class Feature { public static int Value => 42; }\n");
        RunGitRaw(repoRoot, "add", "Feature.cs");
        RunGitRaw(repoRoot, "commit", "-m", "Add feature graph engine");

        // 3) Commit on main in parallel
        RunGitRaw(repoRoot, "checkout", "main");
        WriteRepoFile(repoRoot, "Main.cs", "Console.WriteLine(\"main\");\n");
        RunGitRaw(repoRoot, "add", "Main.cs");
        RunGitRaw(repoRoot, "commit", "-m", "Update main entry");

        // 4) Merge feature/graph --no-ff and tag v1.0
        RunGitRaw(repoRoot, "merge", "--no-ff", "feature/graph", "-m", "Merge branch 'feature/graph'");
        RunGitRaw(repoRoot, "tag", "v1.0");

        // 5) Also create an unmerged side branch to verify branchOrRef filtering!
        RunGitRaw(repoRoot, "checkout", "-b", "side/unmerged");
        WriteRepoFile(repoRoot, "Side.cs", "// unmerged side work\n");
        RunGitRaw(repoRoot, "add", "Side.cs");
        RunGitRaw(repoRoot, "commit", "-m", "Unmerged side experiment");
        RunGitRaw(repoRoot, "checkout", "main");

        var git = new GitRepositoryService();
        Assert.True(git.IsGitAvailable);

        // Full --all graph should contain all 5 commits, merge commit, v1.0 tag, and >= 2 lanes.
        var allSnapshot = await git.GetCommitGraphAsync(repoRoot, maxCount: 50);
        Assert.Equal(5, allSnapshot.Rows.Count);
        Assert.False(allSnapshot.HasMore);
        Assert.True(allSnapshot.MaxLanes >= 2, $"Expected at least 2 lanes for merged graph, got {allSnapshot.MaxLanes}.");

        var mergeRow = Assert.Single(allSnapshot.Rows, r => r.Commit.Subject.Contains("Merge branch 'feature/graph'", StringComparison.Ordinal));
        Assert.True(mergeRow.IsMergeCommit);
        Assert.Equal(2, mergeRow.Commit.ParentHashes.Count);
        Assert.Contains(mergeRow.OutgoingEdges, e => e.IsMerge);
        Assert.Contains(mergeRow.Commit.Refs, r => r.Kind == GitRefDecorationKind.LocalBranch && r.Name == "main" && r.IsCurrentHead);
        Assert.Contains(mergeRow.Commit.Refs, r => r.Kind == GitRefDecorationKind.Tag && r.Name == "v1.0");
        Assert.Contains(allSnapshot.Rows, r => r.Commit.Subject == "Unmerged side experiment");

        // Pagination check: maxCount = 2 -> HasMore == true and exact slice of 2 rows.
        var pagedSnapshot = await git.GetCommitGraphAsync(repoRoot, maxCount: 2);
        Assert.Equal(2, pagedSnapshot.Rows.Count);
        Assert.True(pagedSnapshot.HasMore);

        // Branch filter: branchOrRef = "main" -> excludes unmerged side branch commit!
        var mainOnlySnapshot = await git.GetCommitGraphAsync(repoRoot, maxCount: 50, branchOrRef: "main");
        Assert.Equal("main", mainOnlySnapshot.ActiveBranchFilter);
        Assert.Equal(4, mainOnlySnapshot.Rows.Count);
        Assert.DoesNotContain(mainOnlySnapshot.Rows, r => r.Commit.Subject == "Unmerged side experiment");
        Assert.Contains(mainOnlySnapshot.Rows, r => r.Commit.Subject == "Add feature graph engine");
        Assert.Contains(mainOnlySnapshot.Rows, r => r.Commit.Subject == "Initial commit on main");
    }

    // -------------------------------------------------------------------------
    // 4. Security: Rejects Malicious --exec=... Branch Filters Without Invoking Git
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GetCommitGraphAsync_RejectsMaliciousBranchFilterFlagsSafelyWithoutInvokingGit()
    {
        var repoRoot = InitTempRepo("main");
        WriteRepoFile(repoRoot, "App.cs", "Console.WriteLine(1);\n");
        RunGitRaw(repoRoot, "add", "App.cs");
        RunGitRaw(repoRoot, "commit", "-m", "Base");

        var sentinelPath = Path.Combine(repoRoot, "injected-output.txt");
        var diagnostics = new RecordingDiagnosticSink();
        var git = new GitRepositoryService(diagnostics: diagnostics);

        string[] maliciousRefs =
        [
            "--exec=echo pwned",
            $"--output={sentinelPath}",
            "-n1",
            "--all",
            "main --exec=whoami",
            "main\n--all",
        ];

        foreach (var badRef in maliciousRefs)
        {
            var result = await git.GetCommitGraphAsync(repoRoot, maxCount: 20, branchOrRef: badRef);
            Assert.Empty(result.Rows);
            Assert.Equal(0, result.MaxLanes);
            Assert.False(result.HasMore);
        }

        Assert.False(File.Exists(sentinelPath), "Injected --output flag must never reach git.");
        Assert.Equal(maliciousRefs.Length, diagnostics.InvalidRefWarningCount);
        Assert.Equal(0, diagnostics.GitGraphInvocationCount);
    }

    // -------------------------------------------------------------------------
    // 5. Headless ArcTestHost GitGraphView UI, Search, Inspector, & Commit Diff
    // -------------------------------------------------------------------------

    [Fact]
    public Task GitGraphView_RendersSvgLanesRefPills_FiltersSearch_InspectsCommitFiles_AndOpensCommitDiff() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var readmePath = WriteRepoFile(repoRoot, "README.md", "# Base\n");
            RunGitRaw(repoRoot, "add", "README.md");
            RunGitRaw(repoRoot, "commit", "-m", "Initial base commit");

            RunGitRaw(repoRoot, "checkout", "-b", "feature/graph");
            WriteRepoFile(repoRoot, "Feature.cs", "public sealed class FeatureGraph { public const int Version = 30; }\n");
            RunGitRaw(repoRoot, "add", "Feature.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Implement feature graph lanes");

            RunGitRaw(repoRoot, "checkout", "main");
            WriteRepoFile(repoRoot, "README.md", "# Base\nUpdated on main\n");
            RunGitRaw(repoRoot, "add", "README.md");
            RunGitRaw(repoRoot, "commit", "-m", "Update readme on main");

            RunGitRaw(repoRoot, "merge", "--no-ff", "feature/graph", "-m", "Merge feature/graph into main");
            RunGitRaw(repoRoot, "tag", "v1.0");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(readmePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            using var graphHost = new ArcTestHost(1120, 740);
            graphHost.Mount(new GitGraphProbeHost(shell));

            // Open Git Graph via Workbench API and wait for commits to load.
            shell.OpenGitGraphOnUi();
            Assert.True(shell.IsGitGraphOpen);

            await ui.WaitUntilAsync(
                graphHost,
                () => !shell.IsGitGraphLoading &&
                      shell.GitGraphSnapshot.Rows.Count == 4 &&
                      graphHost.FindAllBySlot("git-graph-row").Count == 4,
                diagnostics: () => $"loading={shell.IsGitGraphLoading}, rows={shell.GitGraphSnapshot.Rows.Count}, err={shell.GitGraphError}");
            await ui.DrainUiAsync(graphHost, shell);

            // Verify root view, header, rows, SVG lane diagrams, and ref decoration pills!
            Assert.Single(graphHost.FindAllBySlot("git-graph-view"));
            Assert.Single(graphHost.FindAllBySlot("git-graph-header"));
            Assert.Single(graphHost.FindAllBySlot("git-graph-list"));

            var rows = graphHost.FindAllBySlot("git-graph-row");
            Assert.Equal(4, rows.Count);
            Assert.Equal(4, graphHost.FindAllBySlot("git-graph-lane-svg").Count);

            var refBadges = graphHost.FindAllBySlot("git-graph-ref-badge");
            Assert.True(refBadges.Count >= 2, $"Expected HEAD and tag ref pills, found {refBadges.Count}.");
            Assert.Contains(refBadges, b => CollectText(b).Contains("HEAD → main", StringComparison.Ordinal));
            Assert.Contains(refBadges, b => CollectText(b).Contains("v1.0", StringComparison.Ordinal));

            // Live client-side search filter narrows rendered rows immediately and restores on clear.
            shell.SetGitGraphSearchQueryOnUi("lanes");
            await ui.DrainUiAsync(graphHost, shell);

            var filteredRows = graphHost.FindAllBySlot("git-graph-row");
            Assert.Single(filteredRows);
            Assert.Contains("Implement feature graph lanes", CollectText(filteredRows[0]), StringComparison.Ordinal);

            // Click the filtered commit row -> loads bottom commit detail inspector + changed file rows!
            graphHost.Click(filteredRows[0]);
            await ui.WaitUntilAsync(
                graphHost,
                () => graphHost.FindAllBySlot("git-graph-inspector").Count == 1 &&
                      graphHost.FindAllBySlot("git-graph-file-row").Count == 1,
                diagnostics: () => $"selected={shell.GitGraphSelectedHash}, files={shell.GitGraphSelectedFiles.Count}");
            await ui.DrainUiAsync(graphHost, shell);

            var inspector = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector"));
            Assert.Contains("Implement feature graph lanes", CollectText(inspector), StringComparison.Ordinal);

            var fileRow = Assert.Single(graphHost.FindAllBySlot("git-graph-file-row"));
            Assert.Equal("Feature.cs", fileRow.GetAttribute("data-path"));
            Assert.Equal("A", fileRow.GetAttribute("data-change-kind"));

            // Click the changed file row -> opens live side-by-side Commit Diff via Workbench.GitPro!
            Assert.Null(shell.ActiveGitDiff);
            graphHost.Click(fileRow);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveGitDiff is not null,
                diagnostics: () => "Expected clicking git-graph-file-row to open Commit Diff.");
            await ui.DrainUiAsync(host, shell);

            var diff = shell.ActiveGitDiff!;
            Assert.Equal(GitDiffKind.Commit, diff.Kind);
            Assert.Equal("Feature.cs", diff.RelativePath);
            Assert.Contains("FeatureGraph", diff.RightText, StringComparison.Ordinal);
            Assert.Equal(string.Empty, diff.LeftText);

            // Clear search restores all 4 rows, and switching theme updates GitGraphView cleanly.
            shell.SetGitGraphSearchQueryOnUi(string.Empty);
            shell.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            await ui.DrainUiAsync(graphHost, shell);

            Assert.Equal(4, graphHost.FindAllBySlot("git-graph-row").Count);
            Assert.Equal("Default Light Modern", Assert.Single(graphHost.FindAllBySlot("git-graph-view")).GetAttribute("data-theme-id"));

            // Verify LoadMoreGitGraphCommitsAsync increases limit by +120 via test override.
            int observedLimit = 0;
            shell.GitGraphLoaderOverrideForTesting = (path, limit, _, _, _) =>
            {
                observedLimit = limit;
                return Task.FromResult(shell.GitGraphSnapshot);
            };
            await ui.PumpWhileWaitingAsync(graphHost, shell.LoadMoreGitGraphCommitsAsync());
            Assert.Equal(240, observedLimit);
            Assert.Equal(240, shell.GitGraphLimit);

            // Close and clean teardown with zero diagnostics.
            shell.CloseGitGraphOnUi();
            Assert.False(shell.IsGitGraphOpen);

            Assert.Empty(graphHost.Diagnostics);
            Assert.Empty(host.Diagnostics);

            shell.DisposeGitGraphOnTeardown();
            shell.DetachSourceControlOnTeardown();
            graphHost.Dispose();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static GitGraphCommit MakeCommit(
        string hash,
        IReadOnlyList<string> parents,
        string subject,
        IReadOnlyList<GitRefDecoration>? refs = null) =>
        new(
            Hash: hash,
            ShortHash: hash.Length > 7 ? hash[..7] : hash,
            ParentHashes: parents,
            AuthorName: "AwA Test",
            AuthorEmail: "test@awacode.local",
            AuthoredAt: DateTimeOffset.UtcNow,
            Subject: subject,
            Refs: refs ?? []);

    private DirectoryInfo CreateTempDirectory(string prefix = "awacode-wave30-graph-")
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
        var profileDir = CreateTempDirectory("awacode-wave30-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
    }

    private sealed partial class GitGraphProbeHost(Workbench shell) : Component
    {
        protected override Node Build() => new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;",
            Children = [shell.BuildGitGraphTabHostOnUi()],
        };
    }

    private sealed class RecordingDiagnosticSink : IDiagnosticSink
    {
        private int invalidRefWarnings;
        private int gitGraphInvocations;

        public int InvalidRefWarningCount => Volatile.Read(ref invalidRefWarnings);
        public int GitGraphInvocationCount => Volatile.Read(ref gitGraphInvocations);

        public void Record(DiagnosticEntry entry)
        {
            if (string.Equals(entry.EventName, "git.graph.invalid_ref", StringComparison.Ordinal))
                Interlocked.Increment(ref invalidRefWarnings);
            else if (string.Equals(entry.EventName, "git.graph", StringComparison.Ordinal))
                Interlocked.Increment(ref gitGraphInvocations);
        }

        public IReadOnlyList<DiagnosticEntry> Snapshot() => [];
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
            Name = "Wave30GitGraphTests-UI",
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
