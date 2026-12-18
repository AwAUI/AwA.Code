using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using Xunit;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class BuiltinGitExtensionTests : IDisposable
{
    private readonly List<string> tempDirs = [];

    [Fact]
    public async Task ExtensionDependingOnVsCodeGit_IsAvailableWithoutMissingDependency()
    {
        var root = CreateTempDir();
        var profileDir = Path.Combine(root, "profile");
        var vsixPath = Path.Combine(root, "codertesla.wtf-commit-1.21.0.vsix");
        CreateGitDependentVsix(
            vsixPath,
            publisher: "codertesla",
            name: "wtf-commit",
            version: "1.21.0",
            dependencies: ["vscode.git", "vscode.git-base"]);

        using var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = profileDir });
        var install = await manager.InstallAsync(vsixPath, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(install.Succeeded, install.FailureMessage);

        var snapshot = manager.GetSnapshot();
        var ext = Assert.Single(snapshot.Extensions, e => e.ExtensionId == "codertesla.wtf-commit");
        Assert.Equal(ExtensionAvailabilityStatus.Available, ext.Availability);
        Assert.True(ext.IsAvailable);
        Assert.True(ext.CanActivateInNodeHost);
        Assert.Empty(ext.AvailabilityReasons);
    }

    [Fact]
    public Task ScmTitleMenuAndGitContextKeys_AndHoverCardBounds_WorkOnRealRepository() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempRepo("main");
            var readmePath = WriteRepoFile(repoRoot, "README.md", "hello\n");
            RunGitRaw(repoRoot, "add", "README.md");
            RunGitRaw(repoRoot, "commit", "-m", "feat: very long commit subject line that should wrap nicely inside the hover card\n\nBody line 1\nBody line 2\nBody line 3");

            var profileDir = Path.Combine(CreateTempDir(), "profile");
            var vsixPath = Path.Combine(CreateTempDir(), "wtf-commit.vsix");
            CreateGitDependentVsix(
                vsixPath,
                publisher: "codertesla",
                name: "wtf-commit",
                version: "1.21.0",
                dependencies: ["vscode.git"],
                includeScmTitleMenu: true);

            using (var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = profileDir }))
            {
                var res = await manager.InstallAsync(vsixPath, new VsixInstallOptions { EnableOnInstall = true });
                Assert.True(res.Succeeded, res.FailureMessage);
            }

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = readmePath,
                InitialSidebarView = "changes",
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                DisplayLocaleOverride = "en",
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.TrustAndEnableExtensionAsync("codertesla.wtf-commit"));
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Context keys reflect open Git repository.
            var ctx = shell.CommandService.CaptureContextSnapshotOnUi();
            Assert.True(ctx.TryGetValue("scmProvider", out var scmProviderVal));
            Assert.True(scmProviderVal.TryGetValue(out string scmProviderStr) && scmProviderStr == "git");
            Assert.True(ctx.TryGetValue("gitOpenRepositoryCount", out var repoCountVal));
            Assert.True(repoCountVal.TryGetValue(out double repoCountNum) && repoCountNum == 1d);
            Assert.True(ctx.TryGetValue("git.enabled", out var gitEnabledVal));
            Assert.True(gitEnabledVal.TryGetValue(out bool gitEnabledBool) && gitEnabledBool);

            // scm/title menu button from trusted extension renders in Source Control heading.
            var scmExtBtn = Assert.Single(host.FindAllBySlot("scm-ext-action:wtf-commit.generate"));
            Assert.Contains("Generate Commit", scmExtBtn.GetAttribute("aria-label") ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Issue #24 follow-up: hover card has explicit width/max-width & scrollable bounds so it never overflows horizontally or clips content.
            await ui.PumpWhileWaitingAsync(host, shell.LoadRecentGitCommitsAsync());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("scm-commit-item").Count == 1);
            var commitRow = Assert.Single(host.FindAllBySlot("scm-commit-item"));
            host.PointerMove(CenterOf(commitRow), PointerButtons.None);
            for (int i = 0; i < 20; i++)
                host.AdvanceClock(50);
            host.Frame();

            var hoverContent = Assert.Single(
                host.FindAllBySlot("arc-hover-card-content"),
                e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal));
            var styleAttr = hoverContent.GetAttribute("style") ?? string.Empty;
            Assert.Contains("max-width:360px", styleAttr, StringComparison.Ordinal);
            Assert.Contains("overflow-y:auto", styleAttr, StringComparison.Ordinal);
            Assert.True(
                hoverContent.BoundingRect.Width > 0f && hoverContent.BoundingRect.Width <= 365f,
                $"Expected bounded HoverCard width <= 365px, got {hoverContent.BoundingRect.Width}");

            shell.DetachSourceControlOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [RealExtensionHostFact]
    public async Task RealExtensionHost_BuiltinVsCodeGitApiV1_SyncsInputBoxDiffStageCommitAndCommands()
    {
        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
            Assert.Fail("Extension host bundle not found.");

        var repoRoot = InitTempRepo("main");
        WriteRepoFile(repoRoot, "app.txt", "v1\n");
        RunGitRaw(repoRoot, "add", "app.txt");
        RunGitRaw(repoRoot, "commit", "-m", "initial commit");
        // Modify tracked file and add untracked file.
        WriteRepoFile(repoRoot, "app.txt", "v1\nv2\n");
        WriteRepoFile(repoRoot, "newfile.txt", "brand new\n");

        var extDir = Path.Combine(CreateTempDir(), "probe-git-ext");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "package.json"), """
            {
              "name": "probe-git-ext",
              "publisher": "acme",
              "version": "1.0.0",
              "engines": { "vscode": "^1.75.0" },
              "main": "./extension.js",
              "extensionDependencies": ["vscode.git"],
              "activationEvents": ["onCommand:probeGit.run"]
            }
            """);
        File.WriteAllText(Path.Combine(extDir, "extension.js"), """
            const vscode = require('vscode');
            const path = require('node:path');

            function activate(context) {
              context.subscriptions.push(
                vscode.commands.registerCommand('probeGit.run', async (targetFile) => {
                  const gitExt = vscode.extensions.getExtension('vscode.git');
                  if (!gitExt) throw new Error('vscode.git extension not found');
                  const exportsObj = gitExt.isActive ? gitExt.exports : await gitExt.activate();
                  const api = exportsObj.getAPI(1);
                  const repo = api.getRepository(vscode.Uri.file(targetFile)) || api.repositories[0];
                  if (!repo) throw new Error('No repository found in vscode.git');

                  const initialBranch = repo.state.HEAD && repo.state.HEAD.name;
                  const workingCountBefore = repo.state.workingTreeChanges.length;
                  const untrackedCountBefore = repo.state.untrackedChanges.length;

                  // Stream commit message into inputBox
                  repo.inputBox.value = 'feat: stream part 1';
                  repo.inputBox.value = 'feat: generated by probe';
                  // Wait briefly for async inputBox sync callback
                  await new Promise(r => setTimeout(r, 80));
                  const inputBoxReadback = repo.inputBox.value;

                  // Stage both working tree & untracked files
                  const stagePaths = [
                    ...repo.state.workingTreeChanges.map(c => c.uri.fsPath),
                    ...repo.state.untrackedChanges.map(c => c.uri.fsPath),
                  ];
                  await repo.add(stagePaths);

                  const stagedDiff = await repo.diff(true);
                  const stagedCountAfterAdd = repo.state.indexChanges.length;

                  // Commit via repository.commit
                  await repo.commit('feat: generated by probe');
                  const commits = await repo.log({ maxEntries: 2 });

                  return {
                    gitPath: api.git.path,
                    repoCount: api.repositories.length,
                    initialBranch,
                    workingCountBefore,
                    untrackedCountBefore,
                    inputBoxReadback,
                    stagedCountAfterAdd,
                    stagedDiffHasV2: stagedDiff.includes('+v2'),
                    stagedDiffHasNewFile: stagedDiff.includes('brand new'),
                    latestCommitMessage: commits[0] && commits[0].message,
                    commitCount: commits.length,
                    inputBoxAfterCommit: repo.inputBox.value,
                    stagedCountAfterCommit: repo.state.indexChanges.length,
                  };
                })
              );
            }

            module.exports = { activate, deactivate() {} };
            """);

        var gitService = new GitRepositoryService();
        var initialStatus = await gitService.GetStatusAsync(repoRoot);
        Assert.True(initialStatus.IsRepository);

        string? syncedInputBox = null;
        var executedActions = new List<string>();

        ExtensionGitStateSnapshot BuildWireState(GitRepositorySnapshot snap, string inputVal) =>
            new(
                GitExecutablePath: gitService.GitExecutablePath,
                ActiveRepositoryRoot: snap.RepositoryRoot,
                Repositories:
                [
                    new ExtensionGitRepositoryState(
                        RootPath: snap.RepositoryRoot!,
                        BranchName: snap.BranchName,
                        HeadOid: snap.HeadOid,
                        UpstreamBranch: snap.UpstreamBranch,
                        AheadCount: snap.AheadCount,
                        BehindCount: snap.BehindCount,
                        IsDetachedHead: snap.IsDetachedHead,
                        InputBoxValue: inputVal,
                        IndexChanges: snap.StagedChanges.Select(c => new ExtensionGitFileChange(c.RelativePath, c.FullPath, c.OriginalRelativePath, 1, true, false, false)).ToArray(),
                        WorkingTreeChanges: snap.WorkingTreeChanges.Select(c => new ExtensionGitFileChange(c.RelativePath, c.FullPath, c.OriginalRelativePath, 5, false, false, false)).ToArray(),
                        UntrackedChanges: snap.UntrackedFiles.Select(c => new ExtensionGitFileChange(c.RelativePath, c.FullPath, c.OriginalRelativePath, 7, false, true, false)).ToArray(),
                        MergeChanges: [])
                ]);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            WorkspaceFolder = repoRoot,
            IsWorkspaceTrusted = true,
            InitialGitState = BuildWireState(initialStatus, string.Empty),
            Callbacks = new ExtensionHostCallbackHandlers
            {
                GitSetInputBoxAsync = (req, _) =>
                {
                    syncedInputBox = req.Value;
                    return Task.CompletedTask;
                },
                ExecuteGitActionAsync = async (req, ct) =>
                {
                    executedActions.Add(req.Action);
                    GitOperationResult op = req.Action switch
                    {
                        "stage" => await gitService.StageAsync(req.RootPath, req.Paths, ct),
                        "commit" => await gitService.CommitAsync(req.RootPath, req.Message ?? "", ct),
                        "status" => GitOperationResult.Success(await gitService.GetStatusAsync(req.RootPath, ct)),
                        _ => GitOperationResult.Failure($"Unsupported {req.Action}"),
                    };
                    var snap = op.UpdatedSnapshot ?? await gitService.GetStatusAsync(req.RootPath, ct);
                    var nextInput = req.Action == "commit" && op.Succeeded ? string.Empty : (syncedInputBox ?? string.Empty);
                    return op.Succeeded
                        ? ExtensionGitActionResult.Ok(BuildWireState(snap, nextInput))
                        : ExtensionGitActionResult.Fail(op.ErrorMessage ?? "failed", BuildWireState(snap, nextInput));
                },
            },
        });

        await client.StartAsync();

        var cmdResult = await client.ExecuteCommandAsync("probeGit.run", [Path.Combine(repoRoot, "app.txt")]);
        var payload = cmdResult.Result;

        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("gitPath").GetString()));
        Assert.Equal(1, payload.GetProperty("repoCount").GetInt32());
        Assert.Equal("main", payload.GetProperty("initialBranch").GetString());
        Assert.Equal(1, payload.GetProperty("workingCountBefore").GetInt32());
        Assert.Equal(1, payload.GetProperty("untrackedCountBefore").GetInt32());
        Assert.Equal("feat: generated by probe", payload.GetProperty("inputBoxReadback").GetString());
        Assert.Equal("feat: generated by probe", syncedInputBox);
        Assert.Equal(2, payload.GetProperty("stagedCountAfterAdd").GetInt32());
        Assert.True(payload.GetProperty("stagedDiffHasV2").GetBoolean());
        Assert.True(payload.GetProperty("stagedDiffHasNewFile").GetBoolean());
        Assert.Equal("feat: generated by probe", payload.GetProperty("latestCommitMessage").GetString());
        Assert.Equal(2, payload.GetProperty("commitCount").GetInt32());
        Assert.Equal(string.Empty, payload.GetProperty("inputBoxAfterCommit").GetString());
        Assert.Equal(0, payload.GetProperty("stagedCountAfterCommit").GetInt32());
        Assert.Contains("stage", executedActions);
        Assert.Contains("commit", executedActions);

        await client.ShutdownAsync();
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"awacode-git-ext-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    private string InitTempRepo(string initialBranch)
    {
        var dir = CreateTempDir();
        RunGitRaw(dir, "init", "-b", initialBranch);
        RunGitRaw(dir, "config", "user.name", "AwA Test");
        RunGitRaw(dir, "config", "user.email", "test@awaui.dev");
        RunGitRaw(dir, "config", "commit.gpgsign", "false");
        return dir;
    }

    private static string WriteRepoFile(string repoRoot, string relativePath, string content)
    {
        var fullPath = Path.Combine(repoRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(false));
        return fullPath;
    }

    private static void RunGitRaw(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stdout}\n{stderr}");
    }

    private static void CreateGitDependentVsix(
        string outputVsixPath,
        string publisher,
        string name,
        string version,
        IReadOnlyList<string> dependencies,
        bool includeScmTitleMenu = false)
    {
        var depsJson = string.Join(", ", dependencies.Select(d => $"\"{d}\""));
        var contributesJson = includeScmTitleMenu
            ? """
              "contributes": {
                "commands": [
                  { "command": "wtf-commit.generate", "title": "Generate Commit Message", "icon": "$(sparkle)" }
                ],
                "menus": {
                  "scm/title": [
                    { "command": "wtf-commit.generate", "group": "navigation", "when": "scmProvider == git" }
                  ]
                },
                "keybindings": [
                  { "command": "wtf-commit.generate", "key": "ctrl+alt+g", "mac": "cmd+alt+g", "when": "gitOpenRepositoryCount != 0" }
                ]
              },
              """
            : string.Empty;

        var pkgJson = $$"""
            {
              "name": "{{name}}",
              "publisher": "{{publisher}}",
              "displayName": "WTF Commit Test",
              "version": "{{version}}",
              "engines": { "vscode": "^1.75.0" },
              "main": "./extension.js",
              "activationEvents": ["onStartupFinished"],
              "extensionDependencies": [{{depsJson}}],
              {{contributesJson}}
              "description": "Test Git AI commit extension"
            }
            """;

        using var archive = ZipFile.Open(outputVsixPath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "extension/package.json", pkgJson);
        WriteZipEntry(archive, "extension/extension.js", "module.exports = { activate() {}, deactivate() {} };\n");
    }

    private static void WriteZipEntry(ZipArchive archive, string entryPath, string text)
    {
        var entry = archive.CreateEntry(entryPath);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static Point CenterOf(Element el)
    {
        var r = el.BoundingRect;
        return new Point((float)(r.X + r.Width * 0.5), (float)(r.Y + r.Height * 0.5));
    }

    private static async Task RunOnSingleUiThreadAsync(Func<TestUiDriver, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var driver = new TestUiDriver();
            var prev = Reactive.CurrentThreadDispatcher;
            Reactive.CurrentThreadDispatcher = driver;
            try
            {
                body(driver).GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                Reactive.CurrentThreadDispatcher = prev;
            }
        })
        {
            IsBackground = true,
            Name = "BuiltinGitExtensionTests-UI",
        };
        thread.Start();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class TestUiDriver : IDispatcher
    {
        private readonly int threadId = Environment.CurrentManagedThreadId;
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> queue = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
        public void Post(Action action) => queue.Enqueue(action);
        public void Drain(ArcTestHost host)
        {
            for (int pass = 0; pass < 30; pass++)
            {
                bool ran = false;
                while (queue.TryDequeue(out var a))
                {
                    ran = true;
                    a();
                }
                host.Frame();
                if (!ran && queue.IsEmpty) break;
            }
        }
        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, int timeoutMs = 6000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                Drain(host);
                if (predicate()) return;
                await Task.Delay(15);
            }
            Drain(host);
            Assert.True(predicate(), "Timed out waiting for UI condition.");
        }
        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, int timeoutMs = 10000)
        {
            var sw = Stopwatch.StartNew();
            while (!task.IsCompleted && sw.ElapsedMilliseconds < timeoutMs)
            {
                Drain(host);
                await Task.Delay(15);
            }
            Drain(host);
            await task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(500, timeoutMs - sw.ElapsedMilliseconds)));
            Drain(host);
        }
        public async Task DrainUiAsync(ArcTestHost host, Workbench _)
        {
            for (int i = 0; i < 6; i++)
            {
                Drain(host);
                await Task.Delay(15);
            }
            Drain(host);
        }
    }

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
