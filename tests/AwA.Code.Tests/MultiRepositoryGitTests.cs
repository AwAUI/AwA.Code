using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using Xunit;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class MultiRepositoryGitTests : IDisposable
{
    private readonly List<string> tempDirs = [];

    [Fact]
    public void ConfigurationSchema_DefinesGitRepositoryScanMaxDepthWithVsCodeDefaults()
    {
        var entry = Assert.Single(BuiltInConfigurationDefinitions.All, d => d.Key == "git.repositoryScanMaxDepth");
        Assert.Equal(ConfigurationValueType.Integer, entry.ValueType);
        Assert.True(entry.DefaultValue.HasValue);
        Assert.Equal(1, entry.DefaultValue!.Value.GetInt32());
        Assert.Equal(-1, entry.Minimum);
        Assert.Equal(20, entry.Maximum);
    }

    [Fact]
    public async Task DiscoverRepositoriesAsync_HonorsMaxDepthAndSkipsIgnoredDirectories()
    {
        var workspaceRoot = CreateTempDir("ws");
        var repoA = InitSubRepo(workspaceRoot, "repo-a", "main");
        var repoB = InitSubRepo(workspaceRoot, "repo-b", "develop");
        var repoC = InitSubRepo(workspaceRoot, Path.Combine("group", "repo-c"), "feature");
        _ = InitSubRepo(workspaceRoot, Path.Combine("node_modules", "ignored-repo"), "main");

        var service = new GitRepositoryService();
        Assert.True(service.IsGitAvailable);

        // maxDepth = 0: workspace root itself is not a repo, so nothing is discovered.
        var depth0 = await service.DiscoverRepositoriesAsync(workspaceRoot, maxDepth: 0);
        Assert.Empty(depth0);

        // maxDepth = 1: discovers immediate sub-repos repo-a & repo-b only.
        var depth1 = await service.DiscoverRepositoriesAsync(workspaceRoot, maxDepth: 1);
        Assert.Equal(2, depth1.Count);
        Assert.Contains(depth1, r => PathEquals(r, repoA));
        Assert.Contains(depth1, r => PathEquals(r, repoB));
        Assert.DoesNotContain(depth1, r => PathEquals(r, repoC));

        // maxDepth = 2: discovers repo-a, repo-b, and group/repo-c, while still skipping node_modules.
        var depth2 = await service.DiscoverRepositoriesAsync(workspaceRoot, maxDepth: 2);
        Assert.Equal(3, depth2.Count);
        Assert.Contains(depth2, r => PathEquals(r, repoA));
        Assert.Contains(depth2, r => PathEquals(r, repoB));
        Assert.Contains(depth2, r => PathEquals(r, repoC));

        // maxDepth = -1: deep recursive scan discovers all 3 valid repos and still skips node_modules.
        var unlimited = await service.DiscoverRepositoriesAsync(workspaceRoot, maxDepth: -1);
        Assert.Equal(3, unlimited.Count);
        Assert.Contains(unlimited, r => PathEquals(r, repoC));
    }

    [Fact]
    public Task MultiRepositoryWorkspace_DiscoversMultipleRepos_SwitchesActiveRepo_AndStagesIndependently() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceRoot = CreateTempDir("multi-ui");
            var apiRepo = InitSubRepo(workspaceRoot, "service-api", "main");
            var webRepo = InitSubRepo(workspaceRoot, "web-ui", "develop");

            // Create real changes in both repositories.
            WriteRepoFile(apiRepo, "Program.cs", "// api v1\n");
            RunGitRaw(apiRepo, "add", "Program.cs");
            RunGitRaw(apiRepo, "commit", "-m", "api initial");
            WriteRepoFile(apiRepo, "Program.cs", "// api v2 modified\n");

            WriteRepoFile(webRepo, "index.ts", "export const v = 1;\n");
            RunGitRaw(webRepo, "add", "index.ts");
            RunGitRaw(webRepo, "commit", "-m", "web initial");
            WriteRepoFile(webRepo, "index.ts", "export const v = 2;\n");
            WriteRepoFile(webRepo, "extra.ts", "export const extra = true;\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(workspaceRoot);
            host.Mount(shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Both repositories are discovered and rendered in the Repositories section.
            Assert.Equal(2, shell.GitRepositories.Count);
            var reposHeader = Assert.Single(host.FindAllBySlot("scm-section-repositories"));
            Assert.Equal("true", reposHeader.GetAttribute("data-expanded"));

            var repoItems = host.FindAllBySlot("scm-repo-item");
            Assert.Equal(2, repoItems.Count);
            Assert.NotEmpty(host.FindAllBySlot("scm-active-repo-picker"));

            // Find the web-ui repo row and click it to switch active repository.
            var webItem = Assert.Single(repoItems, el => string.Equals(el.GetAttribute("data-repo-name"), "web-ui", StringComparison.Ordinal));
            Assert.Equal("develop", webItem.GetAttribute("data-branch"));
            Assert.Equal("2", webItem.GetAttribute("data-change-count"));

            host.Click(FindFirstButton(webItem));
            await ui.WaitUntilAsync(host, () =>
                shell.GitStatus.IsRepository &&
                string.Equals(shell.GitStatus.BranchName, "develop", StringComparison.Ordinal) &&
                shell.RecentGitCommits.Any(c => c.Subject == "web initial"));

            Assert.True(PathEquals(shell.ActiveGitRepositoryRoot!, webRepo));
            Assert.Single(shell.GitStatus.WorkingTreeChanges);
            Assert.Single(shell.GitStatus.UntrackedFiles);

            // Stage a file in web-ui and verify service-api remains untouched.
            var stageRes = await ui.PumpWhileWaitingAsync(host, shell.StageGitFilesAsync(["index.ts"]));
            Assert.True(stageRes.Succeeded, stageRes.Message);
            Assert.Contains(shell.GitStatus.StagedChanges, c => c.RelativePath == "index.ts");

            // Switch back to service-api via API and verify its own clean-index / modified working tree state.
            var apiSnap = await ui.PumpWhileWaitingAsync(host, shell.SelectActiveGitRepositoryAsync(apiRepo));
            Assert.NotNull(apiSnap);
            Assert.Equal("main", apiSnap!.BranchName);
            Assert.Empty(apiSnap.StagedChanges);
            Assert.Single(apiSnap.WorkingTreeChanges);
            Assert.Equal("Program.cs", apiSnap.WorkingTreeChanges[0].RelativePath);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RepositoryScanMaxDepthSetting_DynamicallyControlsDiscoveredRepositories() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceRoot = CreateTempDir("depth-setting");
            var repoA = InitSubRepo(workspaceRoot, "repo-a", "main");
            var deepRepo = InitSubRepo(workspaceRoot, Path.Combine("packages", "nested-lib"), "main");

            WriteRepoFile(repoA, "a.txt", "a\n");
            RunGitRaw(repoA, "add", "a.txt");
            RunGitRaw(repoA, "commit", "-m", "a init");

            WriteRepoFile(deepRepo, "lib.txt", "lib\n");
            RunGitRaw(deepRepo, "add", "lib.txt");
            RunGitRaw(deepRepo, "commit", "-m", "lib init");

            // Write workspace .vscode/settings.json with git.repositoryScanMaxDepth = 2
            var vscodeDir = Path.Combine(workspaceRoot, ".vscode");
            Directory.CreateDirectory(vscodeDir);
            File.WriteAllText(
                Path.Combine(vscodeDir, "settings.json"),
                """{"git.repositoryScanMaxDepth": 2}""",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = workspaceRoot,
                ProfileDirectory = CreateTempDir("profile"),
                InitialSidebarView = "changes",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                DisplayLocaleOverride = "en",
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.CurrentGitRepositoryScanMaxDepth);
            Assert.Equal(2, shell.GitRepositories.Count);
            Assert.Contains(shell.GitRepositories, r => r.RepositoryRoot is not null && PathEquals(r.RepositoryRoot, repoA));
            Assert.Contains(shell.GitRepositories, r => r.RepositoryRoot is not null && PathEquals(r.RepositoryRoot, deepRepo));

            // Dynamically change setting to 0 -> ReloadConfigurationAsync triggers automatic Git rescan.
            File.WriteAllText(
                Path.Combine(vscodeDir, "settings.json"),
                """{"git.repositoryScanMaxDepth": 0}""",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await shell.ReloadConfigurationAsync();
            await ui.WaitUntilAsync(host, () => shell.CurrentGitRepositoryScanMaxDepth == 0 && shell.GitRepositories.Count == 0);

            Assert.Empty(host.Diagnostics);
            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // ---- Helpers ----

    private static Workbench CreateTestWorkbench(string initialPath) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "changes",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            DisplayLocaleOverride = "en",
        });

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"awacode-multirepo-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    private static string InitSubRepo(string parentDir, string relativeSubDir, string branchName)
    {
        var dir = Path.Combine(parentDir, relativeSubDir);
        Directory.CreateDirectory(dir);
        RunGitRaw(dir, "init", "-b", branchName);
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

    private static bool PathEquals(string a, string b)
    {
        var normA = Workbench.NormalizeRealPathKey(a);
        var normB = Workbench.NormalizeRealPathKey(b);
        return string.Equals(normA, normB, StringComparison.Ordinal);
    }

    private static Element FindFirstButton(Element root)
    {
        if (root is ButtonElement)
            return root;
        foreach (var child in root.Children)
        {
            var found = FindFirstButton(child);
            if (found is ButtonElement)
                return found;
        }
        return root;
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
            Name = "MultiRepositoryGitUiTestThread",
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
