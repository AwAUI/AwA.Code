using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class MultiRootWorkspaceEnhancementTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-multiroot-enh-");

    [Fact]
    public async Task ConfigurationService_MultiRootFoldersTarget_LoadsPerFolderSettingsAndPreservesSourceWorkspaceSettings()
    {
        var baseDir = Path.Combine(tempRoot.FullName, "cfg-dynamic");
        var profileDir = Path.Combine(baseDir, "profile");
        var rootA = Path.Combine(baseDir, "root-a");
        var rootB = Path.Combine(baseDir, "root-b");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        WriteFile(rootA, ".vscode/settings.json", """{ "editor.tabSize": 2 }""");
        WriteFile(rootB, ".vscode/settings.json", """{ "editor.tabSize": 8 }""");

        var wsFile = Path.Combine(baseDir, "demo.code-workspace");
        File.WriteAllText(wsFile, """
            {
              "folders": [{ "path": "./root-a" }],
              "settings": { "editor.fontSize": 19 }
            }
            """, Utf8NoBom);

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new MultiRootWorkspaceFileConfigurationTarget(wsFile),
            IsWorkspaceTrusted = true,
        });
        await service.LoadAsync(startWatching: false);
        Assert.Single(service.Snapshot.WorkspaceFolders);
        Assert.Equal(19, service.Snapshot.Get<int>("editor.fontSize", fallback: 14));

        // Dynamically transition to MultiRootFoldersConfigurationTarget preserving source workspace settings.
        var dynamicTarget = new MultiRootFoldersConfigurationTarget(
            [
                new WorkspaceFolderDescriptor(new Uri(rootA), rootA, "RootA"),
                new WorkspaceFolderDescriptor(new Uri(rootB), rootB, "RootB"),
            ],
            SourceWorkspaceFilePath: wsFile);

        var updated = await service.UpdateWorkspaceAsync(dynamicTarget, newWorkspaceEpoch: 1, trusted: true);
        Assert.Equal(2, updated.WorkspaceFolders.Count);
        Assert.Equal(19, updated.Get<int>("editor.fontSize", fallback: 14));
        Assert.Equal(2, updated.Get<int>("editor.tabSize", resource: new Uri(Path.Combine(rootA, "a.cs")), fallback: 4));
        Assert.Equal(8, updated.Get<int>("editor.tabSize", resource: new Uri(Path.Combine(rootB, "b.cs")), fallback: 4));
    }

    [Fact]
    public Task DynamicAddRemoveAndSave_SynchronizesConfigurationFolders_TopMenuActions_AndRemoveQuickPick() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "topmenu-sync");
            var profileDir = Path.Combine(baseDir, "profile");
            var rootA = Path.Combine(baseDir, "alpha");
            var rootB = Path.Combine(baseDir, "beta");
            var rootC = Path.Combine(baseDir, "gamma");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            Directory.CreateDirectory(rootC);

            WriteFile(rootA, ".vscode/settings.json", """{ "editor.tabSize": 2 }""");
            WriteFile(rootB, ".vscode/settings.json", """{ "editor.tabSize": 6 }""");
            WriteFile(rootA, "a.cs", "class A {}\n");
            WriteFile(rootB, "b.cs", "class B {}\n");
            WriteFile(rootC, "c.cs", "class C {}\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = rootA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.WorkspaceRoots.Count == 1);
            await ui.DrainUiAsync(host, shell);

            // Top menu File -> Add Folder to Workspace directly invokes folder picker (no placeholder notification).
            shell.AddRootFolderOverrideForTesting = () => Task.FromResult<string?>(rootB);
            var fileTrigger = host.FindAllBySlot("top-menu-trigger").Single(e => e.GetAttribute("data-menu-id") == "file");
            host.Click(fileTrigger);
            host.Frame();
            var addItem = host.FindAllBySlot("top-menu-item").Single(e => e.GetAttribute("data-item-id") == "file.addFolderToWorkspace");
            host.Click(addItem);

            await ui.WaitUntilAsync(host, () =>
                shell.WorkspaceRoots.Count == 2 &&
                shell.ConfigurationSnapshot.WorkspaceFolders.Count == 2);
            await ui.DrainUiAsync(host, shell);

            // Configuration layers for both roots are immediately active!
            Assert.Equal(2, shell.GetConfigurationValue<int>("editor.tabSize", new Uri(Path.Combine(rootA, "a.cs")), fallback: 4));
            Assert.Equal(6, shell.GetConfigurationValue<int>("editor.tabSize", new Uri(Path.Combine(rootB, "b.cs")), fallback: 4));

            // Add 3rd folder, then trigger Top Menu File -> Save Workspace As.
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(rootC, "Gamma")));
            Assert.Equal(3, shell.ConfigurationSnapshot.WorkspaceFolders.Count);

            var savedWsPath = Path.Combine(baseDir, "saved-from-menu.code-workspace");
            shell.SaveWorkspaceAsOverrideForTesting = _ => Task.FromResult<string?>(savedWsPath);
            fileTrigger = host.FindAllBySlot("top-menu-trigger").Single(e => e.GetAttribute("data-menu-id") == "file");
            host.Click(fileTrigger);
            host.Frame();
            var saveWsItem = host.FindAllBySlot("top-menu-item").Single(e => e.GetAttribute("data-item-id") == "file.saveWorkspaceAs");
            host.Click(saveWsItem);

            await ui.WaitUntilAsync(host, () =>
                File.Exists(savedWsPath) &&
                shell.CurrentCodeWorkspace is not null &&
                string.Equals(Path.GetFullPath(shell.CurrentCodeWorkspace.FilePath), Path.GetFullPath(savedWsPath), StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            // Execute workbench.action.removeRootFolder -> opens real QuickPick listing all 3 roots, pick rootB (2nd item, not last)!
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("workbench.action.removeRootFolder"));
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen);
            await ui.DrainUiAsync(host, shell);

            // Move selection down to index 1 ("beta") and accept.
            host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.Enter);

            await ui.WaitUntilAsync(host, () =>
                shell.WorkspaceRoots.Count == 2 &&
                shell.ConfigurationSnapshot.WorkspaceFolders.Count == 2);
            await ui.DrainUiAsync(host, shell);

            Assert.DoesNotContain(shell.WorkspaceRoots, r => string.Equals(r.DisplayName, "beta", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(shell.WorkspaceRoots, r => string.Equals(r.DisplayName, "Gamma", StringComparison.Ordinal));

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync());
        });

    [Fact]
    public Task ExplorerFileOperations_WorkInNonPrimaryRoots_AndAcrossRoots() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "explorer-multiroot");
            var profileDir = Path.Combine(baseDir, "profile");
            var rootA = Path.Combine(baseDir, "frontend");
            var rootB = Path.Combine(baseDir, "backend");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);

            var fileInA = WriteFile(rootA, "index.ts", "export const a = 1;\n");
            var nestedInB = WriteFile(rootB, "services/auth.cs", "class Auth {}\n");
            var dirInA = Path.Combine(rootA, "shared-assets");
            Directory.CreateDirectory(dirInA);
            WriteFile(dirInA, "logo.txt", "logo\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = rootA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.WorkspaceRoots.Count == 1);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(rootB, "Backend")));
            await ui.DrainUiAsync(host, shell);

            // 1. IsPathInsideActiveWorkspace & Copy Relative Path work for root #2.
            Assert.True(shell.IsPathInsideActiveWorkspace(nestedInB));
            shell.CopyPathToClipboardOnUi(nestedInB, relative: true);
            Assert.Equal(Path.Combine("services", "auth.cs"), shell.LastCopiedClipboardText);

            // 2. Right-clicking root #2 shows explorer.removeFolderFromWorkspace, and inline create targets root #2.
            shell.OpenExplorerContextMenuOnUi(rootB, isDirectory: true, isWorkspaceRoot: true, isEmptyArea: false, new Point(40, 40));
            await ui.DrainUiAsync(host, shell);
            var root2MenuItems = host.FindAllBySlot("explorer-context-menu-item")
                .Select(static e => e.GetAttribute("data-action-id") ?? string.Empty)
                .ToArray();
            Assert.Contains("explorer.removeFolderFromWorkspace", root2MenuItems);
            shell.CloseExplorerOrTabContextMenuOnUi();

            shell.StartInlineExplorerCreateOnUi(isFolder: false, targetDirectory: rootB);
            await ui.DrainUiAsync(host, shell);
            shell.SetInlineExplorerCreateText("created-in-b.cs");
            var createResult = await ui.PumpWhileWaitingAsync(host, shell.CommitInlineExplorerCreateAsync());
            Assert.True(createResult.Succeeded, createResult.ErrorMessage);
            var createdInB = Path.Combine(rootB, "created-in-b.cs");
            Assert.True(File.Exists(createdInB));

            // 3. Rename & Delete inside root #2 succeed; deleting root #2 itself is blocked.
            var renameResult = await ui.PumpWhileWaitingAsync(host, shell.RenameWorkspaceEntryAsync(createdInB, "renamed-in-b.cs"));
            Assert.True(renameResult.Succeeded, renameResult.ErrorMessage);
            var renamedInB = Path.Combine(rootB, "renamed-in-b.cs");
            Assert.True(File.Exists(renamedInB));

            var deleteRootResult = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync(rootB, recursive: true));
            Assert.False(deleteRootResult.Succeeded);
            Assert.Equal("workspace_root_protected", deleteRootResult.ErrorCode);

            var deleteFileResult = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync(renamedInB));
            Assert.True(deleteFileResult.Succeeded, deleteFileResult.ErrorMessage);
            Assert.False(File.Exists(renamedInB));

            // 4. Cross-root Copy/Paste of directory (root #1 -> root #2) succeeds.
            shell.SetExplorerFileClipboardOnUi(dirInA, isCut: false);
            var pasteDirResult = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(rootB));
            Assert.True(pasteDirResult.Succeeded, pasteDirResult.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(rootB, "shared-assets", "logo.txt")));

            // 5. Cross-root Drag & Drop Move (root #1 file -> root #2) succeeds.
            var moveResult = await ui.PumpWhileWaitingAsync(host, shell.MoveExplorerItemAsync(fileInA, rootB));
            Assert.True(moveResult.Succeeded, moveResult.ErrorMessage);
            Assert.False(File.Exists(fileInA));
            Assert.True(File.Exists(Path.Combine(rootB, "index.ts")));

            // 6. RevealFileInExplorerOnUi expands root #2's subdirectory chain.
            shell.RevealFileInExplorerOnUi(nestedInB);
            await ui.DrainUiAsync(host, shell);
            Assert.Contains(
                host.FindAll(e => e.GetAttribute("data-slot") == "explorer-file-row")
                    .Select(e => e.GetAttribute("data-path") ?? string.Empty),
                p => p.EndsWith("auth.cs", StringComparison.OrdinalIgnoreCase));

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync());
        });

    [Fact]
    public Task WorkspaceTrust_MultiRoot_FailsClosedWhenAddingUntrustedFolder_AndTrustsAllRootsTogether() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "trust-multiroot");
            var profileDir = Path.Combine(baseDir, "profile");
            var trustedRoot = Path.Combine(baseDir, "trusted-repo");
            var untrustedRoot = Path.Combine(baseDir, "untrusted-repo");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(trustedRoot);
            Directory.CreateDirectory(untrustedRoot);

            var preStore = new WorkspaceTrustStore(profileDir);
            await preStore.AddTrustedFolderAsync(trustedRoot);

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = trustedRoot,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = false,
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.WorkspaceRoots.Count == 1);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsWorkspaceTrusted);

            // Adding an untrusted 2nd folder must drop the workspace into Restricted Mode!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(untrustedRoot, "Untrusted")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsWorkspaceTrusted);

            // Removing the untrusted folder restores trust because all remaining roots are trusted.
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.RemoveFolderFromWorkspaceAsync(untrustedRoot)));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsWorkspaceTrusted);

            // Re-add untrusted folder -> untrusted again -> calling SetWorkspaceTrustedAsync(true) trusts ALL roots!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(untrustedRoot, "Untrusted")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsWorkspaceTrusted);

            await ui.PumpWhileWaitingAsync(host, shell.SetWorkspaceTrustedAsync(true));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsWorkspaceTrusted);
            Assert.True(shell.WorkspaceTrustStore.IsFolderTrusted(trustedRoot));
            Assert.True(shell.WorkspaceTrustStore.IsFolderTrusted(untrustedRoot));

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync());
        });

    [Fact]
    public Task MultiRoot_TestingAndTasks_DiscoverAcrossAllMountedRoots() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "testing-tasks-multiroot");
            var profileDir = Path.Combine(baseDir, "profile");
            var rootA = Path.Combine(baseDir, "service-a");
            var rootB = Path.Combine(baseDir, "service-b");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);

            WriteFile(rootA, "test_alpha.py", "def test_alpha_passes():\n    assert True\n");
            WriteFile(rootB, "test_beta.py", "def test_beta_passes():\n    assert True\n");
            WriteFile(rootA, ".vscode/tasks.json", """
                {
                  "version": "2.0.0",
                  "tasks": [
                    { "label": "build-alpha", "type": "shell", "command": "echo alpha" }
                  ]
                }
                """);
            WriteFile(rootB, ".vscode/tasks.json", """
                {
                  "version": "2.0.0",
                  "tasks": [
                    { "label": "build-beta", "type": "shell", "command": "echo beta" }
                  ]
                }
                """);

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = rootA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.WorkspaceRoots.Count == 1);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(rootB, "ServiceB")));
            await ui.DrainUiAsync(host, shell);

            // Testing discovery scans BOTH roots.
            var testSnapshot = await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            var leafNames = CollectLeafLabels(testSnapshot.Roots);
            Assert.Contains("test_alpha_passes", leafNames);
            Assert.Contains("test_beta_passes", leafNames);

            // Tasks discovery scans BOTH roots (including dynamically added rootB).
            var tasks = await ui.PumpWhileWaitingAsync(host, shell.ReloadTasksAsync());
            Assert.Contains(tasks, t => t.Label == "build-alpha");
            Assert.Contains(tasks, t => t.Label == "build-beta");

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync());
        });

    private static List<string> CollectLeafLabels(IReadOnlyList<AwA.Code.Core.Testing.WorkspaceTestNode> nodes)
    {
        var result = new List<string>();
        void Visit(IReadOnlyList<AwA.Code.Core.Testing.WorkspaceTestNode> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (!n.IsContainer)
                    result.Add(n.Label);
                if (n.Children.Count > 0)
                    Visit(n.Children);
            }
        }
        Visit(nodes);
        return result;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousSyncContext = SynchronizationContext.Current;
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            using var ui = new UiTestContext();
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui;
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "MultiRootWorkspaceEnhancementTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> continuationQueue = new();
        private readonly Channel<Action> dispatcherChannel = Channel.CreateUnbounded<Action>();

        public UiTestContext() => SyncContext = new UiContinuationSyncContext(continuationQueue);
        public SynchronizationContext SyncContext { get; }
        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;
        public void Post(Action action) => dispatcherChannel.Writer.TryWrite(action);

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                var action = await dispatcherChannel.Reader.ReadAsync(timeoutCts.Token);
                action();
                host.Frame();
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
            host.AdvanceClock(50);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            await PumpWhileWaitingAsync(host, (Task)task, timeout);
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(8));
            while (!task.IsCompleted)
            {
                var readReady = dispatcherChannel.Reader.WaitToReadAsync(timeoutCts.Token).AsTask();
                await Task.WhenAny(task, readReady);
                if (timeoutCts.IsCancellationRequested && !task.IsCompleted)
                    throw new TimeoutException("Timed out waiting for async operation while pumping UI.");
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!condition())
            {
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
                host.Frame();
                if (condition())
                    return;
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                await Task.Delay(15);
            }
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            bodyTask.ContinueWith(_ => continuationQueue.CompleteAdding(), TaskScheduler.Default);
            foreach (var work in continuationQueue.GetConsumingEnumerable())
                work();
            if (bodyTask.IsFaulted && bodyTask.Exception is { } agg)
                ExceptionDispatchInfo.Capture(agg.InnerExceptions.Count == 1 ? agg.InnerExceptions[0] : agg).Throw();
            bodyTask.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            dispatcherChannel.Writer.TryComplete();
            continuationQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try { queue.Add(() => d(state)); }
                catch (InvalidOperationException) { }
            }
        }
    }
}
