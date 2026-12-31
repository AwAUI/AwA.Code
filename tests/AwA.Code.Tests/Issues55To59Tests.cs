using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Core.Search;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Issues55To59Tests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // =========================================================================
    // Issue #55: Search results stay visible across query changes & truncation
    // =========================================================================

    [Fact]
    public Task Issue55_SearchResults_RemainVisible_WhenQueryChangesToAndFromTruncated2000Matches() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue55-search");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "ws");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var seedFile = WriteFile(wsDir, "seed.cs", "class Seed {}\n");

                using var host = new ArcTestHost(1280, 760);
                var shell = CreateShell(seedFile, profileDir, sidebarView: "search");
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                var truncatedFiles = BuildSyntheticSearchFiles(wsDir, fileCount: 29, totalMatches: 2000, needle: "re");
                var smallFiles = BuildSyntheticSearchFiles(wsDir, fileCount: 2, totalMatches: 4, needle: "uniqueToken");

                // 1. Query A: truncated 2000 matches across 29 files (warning banner + virtualized results).
                shell.WorkspaceSearchPatternState.Value = "re";
                shell.WorkspaceSearchResultState.Value = new WorkspaceSearchResult(
                    QueryId: 1,
                    WorkspaceEpoch: shell.WorkspaceEpoch,
                    Files: truncatedFiles,
                    TotalMatchCount: 2000,
                    SearchedFileCount: 29,
                    IsTruncated: true,
                    InvalidPatternError: null);
                shell.WorkspaceSearchStreamingFilesState.Value = truncatedFiles;
                shell.WorkspaceSearchRunningState.Value = false;
                shell.WorkspaceSearchTruncatedWarningState.Value = shell.L("search.truncated", 2000, 29);
                await ui.DrainUiAsync(host, shell);

                Assert.Single(host.FindAllBySlot("search-truncated-warning"));
                Assert.Single(host.FindAllBySlot("search-summary"));
                var listA = Assert.Single(host.FindAllBySlot("search-results"));
                Assert.Equal("true", listA.GetAttribute("data-virtualized"));
                Assert.NotEmpty(host.FindAllBySlot("search-file-group"));
                Assert.NotEmpty(host.FindAllBySlot("search-match-item"));

                // Scroll deep down into the virtualized results list.
                Assert.NotNull(listA.ScrollController);
                var sc = listA.ScrollController!;
                sc.JumpTo(0, Math.Max(0, sc.MaxOffset.Y));
                await ui.DrainUiAsync(host, shell);

                // 2. Query B: change to a small non-truncated result (4 matches across 2 files) -> warning banner disappears, scroll resets to top, rows stay visible!
                shell.WorkspaceSearchPatternState.Value = "uniqueToken";
                shell.WorkspaceSearchTruncatedWarningState.Value = null;
                shell.WorkspaceSearchResultState.Value = new WorkspaceSearchResult(
                    QueryId: 2,
                    WorkspaceEpoch: shell.WorkspaceEpoch,
                    Files: smallFiles,
                    TotalMatchCount: 4,
                    SearchedFileCount: 29,
                    IsTruncated: false,
                    InvalidPatternError: null);
                shell.WorkspaceSearchStreamingFilesState.Value = smallFiles;
                await ui.DrainUiAsync(host, shell);

                Assert.Empty(host.FindAllBySlot("search-truncated-warning"));
                var listB = Assert.Single(host.FindAllBySlot("search-results"));
                Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);
                Assert.Equal(4, host.FindAllBySlot("search-match-item").Count);
                Assert.True(listB.ScrollController!.OffsetY <= 1.0, $"Expected scroll offset reset to top on query change, got {listB.ScrollController.OffsetY}");

                // 3. Query C: switch back to truncated 2000 matches (warning banner reappears + virtualization re-engages) -> rows still rendered immediately!
                shell.WorkspaceSearchPatternState.Value = "re";
                shell.WorkspaceSearchResultState.Value = new WorkspaceSearchResult(
                    QueryId: 3,
                    WorkspaceEpoch: shell.WorkspaceEpoch,
                    Files: truncatedFiles,
                    TotalMatchCount: 2000,
                    SearchedFileCount: 29,
                    IsTruncated: true,
                    InvalidPatternError: null);
                shell.WorkspaceSearchStreamingFilesState.Value = truncatedFiles;
                shell.WorkspaceSearchTruncatedWarningState.Value = shell.L("search.truncated", 2000, 29);
                await ui.DrainUiAsync(host, shell);

                Assert.Single(host.FindAllBySlot("search-truncated-warning"));
                var listC = Assert.Single(host.FindAllBySlot("search-results"));
                Assert.Equal("true", listC.GetAttribute("data-virtualized"));
                Assert.Equal("2029", listC.GetAttribute("data-total-rows"));
                Assert.NotEmpty(host.FindAllBySlot("search-file-group"));
                Assert.NotEmpty(host.FindAllBySlot("search-match-item"));
                Assert.True(listC.ScrollController!.OffsetY <= 1.0);

                // 4. Scroll deep down on Query C, then switch directly to another truncated query D and verify
                // the VERY FIRST rendered frame starts at row 0 with NO top spacer flash!
                double maxScrollY = listC.ScrollController!.MaxOffset.Y;
                Assert.True(maxScrollY > 1000.0, $"Expected large scrollable range for 2029 virtualized rows, got maxScrollY={maxScrollY}, viewportH={listC.ScrollController.ViewportSize.Height}, contentH={listC.ScrollController.ContentSize.Height}");
                listC.ScrollController.JumpTo(0, maxScrollY);
                await ui.DrainUiAsync(host, shell);
                var spacers = host.FindAllBySlot("search-spacer-top");
                var listAfterJump = Assert.Single(host.FindAllBySlot("search-results"));
                Assert.True(
                    spacers.Count > 0,
                    $"Expected search-spacer-top after jumping to y={maxScrollY}; actual offsetY={listAfterJump.ScrollController?.OffsetY}, totalRows={listAfterJump.GetAttribute("data-total-rows")}, firstMatch={host.FindAllBySlot("search-match-item").FirstOrDefault()?.GetAttribute("data-match-id")}");

                var otherTruncatedFiles = BuildSyntheticSearchFiles(wsDir, fileCount: 29, totalMatches: 2000, needle: "er");
                shell.WorkspaceSearchPatternState.Value = "er";
                shell.WorkspaceSearchResultState.Value = new WorkspaceSearchResult(
                    QueryId: 4,
                    WorkspaceEpoch: shell.WorkspaceEpoch,
                    Files: otherTruncatedFiles,
                    TotalMatchCount: 2000,
                    SearchedFileCount: 29,
                    IsTruncated: true,
                    InvalidPatternError: null);
                shell.WorkspaceSearchStreamingFilesState.Value = otherTruncatedFiles;
                host.Frame(); // Single frame — do NOT drain posted queue first!

                Assert.Empty(host.FindAllBySlot("search-spacer-top"));
                Assert.NotEmpty(host.FindAllBySlot("search-file-group"));
                Assert.NotEmpty(host.FindAllBySlot("search-match-item"));

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Issue #56: Git Graph parses & displays full commit message (subject + body)
    // =========================================================================

    [Fact]
    public async Task Issue56_GitGraph_ParsesBodyFromRealRepo_MatchesBodySearch_AndDisplaysFullCommitInInspector()
    {
        var tempRoot = CreateTempDirectory("issue56-gitgraph");
        try
        {
            var profileDir = Path.Combine(tempRoot, "profile");
            var repoDir = Path.Combine(tempRoot, "repo");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(repoDir);

            RunGitRaw(repoDir, "init", "-b", "main");
            RunGitRaw(repoDir, "config", "user.name", "AwA Test");
            RunGitRaw(repoDir, "config", "user.email", "test@awacode.local");
            RunGitRaw(repoDir, "config", "commit.gpgsign", "false");

            WriteFile(repoDir, "notes.txt", "line 1\n");
            RunGitRaw(repoDir, "add", "notes.txt");
            var subject = "feat(graph): preserve full multi-line commit message details when selecting a node in history graph";
            var body = "First detail paragraph explaining why this commit exists.\n\nSecond paragraph with marker SPECIAL_BODY_TOKEN_56.";
            RunGitRaw(repoDir, "commit", "-m", subject, "-m", body);

            var service = new GitRepositoryService();
            var snapshot = await service.GetCommitGraphAsync(repoDir, maxCount: 20);
            var row = Assert.Single(snapshot.Rows);
            Assert.Equal(subject, row.Commit.Subject);
            Assert.Contains("First detail paragraph", row.Commit.Body, StringComparison.Ordinal);
            Assert.Contains("SPECIAL_BODY_TOKEN_56", row.Commit.Body, StringComparison.Ordinal);
            Assert.True(GitGraphLayoutEngine.MatchesSearchQuery(row.Commit, "SPECIAL_BODY_TOKEN_56"));

            // Legacy 8-field record without %b must still parse cleanly with empty Body.
            var legacyBytes = Encoding.UTF8.GetBytes(
                "0123456789abcdef0123456789abcdef01234567\u001f0123456\u001f\u001fAuthor\u001fa@b.c\u001f2026-12-22T00:00:00Z\u001fHEAD -> main\u001fLegacy subject\u001e");
            var legacyParsed = GitGraphLayoutEngine.ParseGitLogOutput(legacyBytes);
            Assert.Single(legacyParsed);
            Assert.Equal("Legacy subject", legacyParsed[0].Subject);
            Assert.Equal(string.Empty, legacyParsed[0].Body);

            // NUL-framed record containing a literal 0x1E byte in body must NOT split prematurely.
            var nulBytes = Encoding.UTF8.GetBytes(
                "0123456789abcdef0123456789abcdef01234567\u001f0123456\u001f\u001fAuthor\u001fa@b.c\u001f2026-12-22T00:00:00Z\u001f\u001fSubject\u001fBody before\u001eafter RS\u0000");
            var nulParsed = GitGraphLayoutEngine.ParseGitLogOutput(nulBytes);
            Assert.Single(nulParsed);
            Assert.Contains("before\u001eafter RS", nulParsed[0].Body, StringComparison.Ordinal);

            // Render GitGraphView and select commit -> inspector displays untruncated subject and full body.
            await RunOnDedicatedUiThreadAsync(async ui =>
            {
                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(repoDir, profileDir);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                using var graphHost = new ArcTestHost(1120, 740);
                graphHost.Mount(new GitGraphTestHostHarness(shell));

                shell.OpenGitGraphOnUi();
                await ui.WaitUntilAsync(graphHost, () =>
                    !shell.IsGitGraphLoading &&
                    shell.GitGraphSnapshot.Rows.Count == 1 &&
                    graphHost.FindAllBySlot("git-graph-row").Count == 1);

                shell.TriggerSelectGitGraphCommitFromUi(row.Commit.Hash);
                await ui.WaitUntilAsync(graphHost, () =>
                    graphHost.FindAllBySlot("git-graph-inspector").Count == 1 &&
                    graphHost.FindAllBySlot("git-graph-commit-body").Count == 1);

                var subjectEl = Assert.Single(graphHost.FindAllBySlot("git-graph-inspector-subject"));
                Assert.Contains(subject, CollectText(subjectEl), StringComparison.Ordinal);

                var bodyEl = Assert.Single(graphHost.FindAllBySlot("git-graph-commit-body"));
                var bodyText = CollectText(bodyEl);
                Assert.Contains("First detail paragraph", bodyText, StringComparison.Ordinal);
                Assert.Contains("SPECIAL_BODY_TOKEN_56", bodyText, StringComparison.Ordinal);

                await shell.DisposeAsync();
            });
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // =========================================================================
    // Issue #57 & #58: Commit hover card max-height & duplicate diff scrollbar CSS
    // =========================================================================

    [Fact]
    public void Issue57_And_Issue58_StylesGuardBottomClippingAndDuplicateDiffScrollbar()
    {
        var repoRoot = FindRepositoryRoot();
        var scmSource = File.ReadAllText(Path.Combine(repoRoot, "src/AwA.Code.Desktop/SourceControlView.cs"), Utf8NoBom);
        Assert.Contains("var(--aw-popper-available-height", scmSource, StringComparison.Ordinal);
        Assert.Contains("PopperSticky.Always", scmSource, StringComparison.Ordinal);
        Assert.Contains("CollisionPadding = 8f", scmSource, StringComparison.Ordinal);

        var cssSource = File.ReadAllText(Path.Combine(repoRoot, "src/AwA.Code.Desktop/Workbench.css"), Utf8NoBom);
        Assert.Contains(".wb-scm-diff-view [data-slot=\"arc-diff-overview\"]", cssSource, StringComparison.Ordinal);
        Assert.Contains("[data-slot=\"saved-diff-view\"] [data-slot=\"arc-diff-overview\"]", cssSource, StringComparison.Ordinal);
        Assert.Contains("[data-slot=\"extension-diff-view\"] [data-slot=\"arc-diff-overview\"]", cssSource, StringComparison.Ordinal);
    }

    // =========================================================================
    // Issue #59: Open Folder invokes StorageProvider directly on UI thread
    // =========================================================================

    [Fact]
    public Task Issue59_OpenFolderPicker_StartsNativeDialogSynchronouslyOnUiThread_WithoutBackgroundHop() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue59-openfolder");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "ws");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);

                var pendingFolder = new TaskCompletionSource<StorageFolder?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var storage = new SynchronousTrackingStorageProvider(ui.UiThreadId, pendingFolder.Task);

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(wsDir, profileDir);
                shell.StorageProviderOverrideForTesting = storage;
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                // Invoking OpenFolderPickerFromCommandOnUi() must call storage.OpenFolderAsync synchronously
                // on the UI thread BEFORE returning — zero ThreadPool hop delay before showing NSOpenPanel!
                shell.OpenFolderPickerFromCommandOnUi();
                Assert.Equal(1, storage.OpenFolderCallCount);
                Assert.Equal(ui.UiThreadId, storage.LastCallerThreadId);

                pendingFolder.TrySetResult(null);
                await ui.DrainUiAsync(host, shell);
                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Helpers
    // =========================================================================

    private static List<WorkspaceSearchFileResult> BuildSyntheticSearchFiles(
        string rootDir,
        int fileCount,
        int totalMatches,
        string needle)
    {
        List<WorkspaceSearchFileResult> files = [with(capacity: fileCount)];
        int remaining = totalMatches;
        for (int f = 0; f < fileCount; f++)
        {
            int filesLeft = fileCount - f;
            int countForFile = (int)Math.Ceiling(remaining / (double)filesLeft);
            remaining -= countForFile;

            var rel = string.Create(CultureInfo.InvariantCulture, $"src/File{f:D2}.cs");
            var full = Path.Combine(rootDir, "src", string.Create(CultureInfo.InvariantCulture, $"File{f:D2}.cs"));
            List<WorkspaceSearchMatch> matches = [with(capacity: countForFile)];
            for (int m = 0; m < countForFile; m++)
            {
                var lineNum = m + 1;
                var lineText = string.Create(CultureInfo.InvariantCulture, $"var item{m} = \"{needle}\";");
                int matchIdx = lineText.IndexOf(needle, StringComparison.Ordinal);
                matches.Add(new WorkspaceSearchMatch(
                    MatchId: string.Create(CultureInfo.InvariantCulture, $"{f}:{m}"),
                    StartLineNumber: lineNum,
                    StartColumn: matchIdx + 1,
                    EndLineNumber: lineNum,
                    EndColumn: matchIdx + 1 + needle.Length,
                    LineText: lineText,
                    PreviewMatchStart: matchIdx,
                    PreviewMatchLength: needle.Length,
                    MatchedText: needle));
            }
            files.Add(new WorkspaceSearchFileResult(
                FilePath: full,
                RelativePath: rel,
                WorkspaceRoot: rootDir,
                ResourceUri: new Uri(full),
                Matches: matches));
        }
        return files;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AwA.Code.slnx")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate AwA.Code repository root.");
    }

    private static string CollectText(Element el)
    {
        var sb = new StringBuilder();
        Walk(el);
        return sb.ToString();

        void Walk(Element node)
        {
            if (node is TextElement te && !string.IsNullOrEmpty(te.Content))
                sb.Append(te.Content);
            else if (node is TextNodeElement tn && !string.IsNullOrEmpty(tn.Text))
                sb.Append(tn.Text);
            for (int i = 0; i < node.Children.Count; i++)
                Walk(node.Children[i]);
        }
    }

    private static string RunGitRaw(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable();
        Assert.False(string.IsNullOrWhiteSpace(gitPath));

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
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_MESSAGES"] = "C";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    private static Workbench CreateShell(string initialPath, string profileDir, string? sidebarView = null) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            EnableWorkspaceTrustStartupPrompt = false,
            EnableFirstRunImportPrompt = false,
            EnableAutoUpdateChecks = false,
            IsWorkspaceTrusted = true,
            DisplayLocaleOverride = "en",
        });

    private static string WriteFile(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"awa-issues55-59-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private sealed partial class GitGraphTestHostHarness(Workbench shell) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;",
                Children = [shell.BuildGitGraphTabHostOnUi()],
            };
    }

    private sealed class SynchronousTrackingStorageProvider(int expectedUiThreadId, Task<StorageFolder?> nextFolderTask) : StorageProvider
    {
        public int OpenFolderCallCount { get; private set; }
        public int LastCallerThreadId { get; private set; }

        public override Task<IReadOnlyList<StorageFile>> OpenFilesAsync(FilePickerOptions options) =>
            Task.FromResult<IReadOnlyList<StorageFile>>(Array.Empty<StorageFile>());

        public override Task<StorageFile?> SaveFileAsync(FilePickerOptions options) =>
            Task.FromResult<StorageFile?>(null);

        public override Task<StorageFolder?> OpenFolderAsync(FilePickerOptions options)
        {
            OpenFolderCallCount++;
            LastCallerThreadId = Environment.CurrentManagedThreadId;
            Assert.Equal(expectedUiThreadId, LastCallerThreadId);
            return nextFolderTask;
        }
    }

    private static Task RunOnDedicatedUiThreadAsync(Func<DedicatedUiThreadHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var queue = new BlockingCollection<Action>();
            var uiThreadId = Environment.CurrentManagedThreadId;
            var dispatcher = new QueueDispatcher(queue, uiThreadId);
            var previousSync = SynchronizationContext.Current;
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(new QueuedSyncContext(queue));
            Reactive.CurrentThreadDispatcher = dispatcher;
            try
            {
                var harness = new DedicatedUiThreadHarness(queue, uiThreadId);
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, 10))
                        work();
                }
                while (queue.TryTake(out var remaining))
                    remaining();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                while (queue.TryTake(out var leftover))
                {
                    try { leftover(); } catch { }
                }
                Reactive.CurrentThreadDispatcher = previousDispatcher;
                SynchronizationContext.SetSynchronizationContext(previousSync);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Issues55To59Tests.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (InvalidOperationException) { }
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class DedicatedUiThreadHarness(BlockingCollection<Action> queue, int uiThreadId)
    {
        public int UiThreadId => uiThreadId;

        public void DrainQueue()
        {
            while (queue.TryTake(out var work))
                work();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 4; i++)
            {
                DrainQueue();
                host.Frame();
                await Task.Yield();
            }
            DrainQueue();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                DrainQueue();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            DrainQueue();
            host.Frame();
            Assert.True(condition(), $"Condition was not satisfied within {timeoutMs}ms.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> pending, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!pending.IsCompleted && Environment.TickCount64 < deadline)
            {
                DrainQueue();
                host.Frame();
                await Task.Delay(10);
            }
            DrainQueue();
            host.Frame();
            return await pending.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(200, deadline - Environment.TickCount64)));
        }
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            try { queue.Add(action); }
            catch (InvalidOperationException) { }
        }
    }
}
