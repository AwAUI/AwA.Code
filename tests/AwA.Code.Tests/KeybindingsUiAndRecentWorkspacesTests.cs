using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class KeybindingsUiAndRecentWorkspacesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p15f-kb-recent-");

    [Fact]
    public Task WelcomeView_PersistedRecentWorkspaces_SupportsPinRemoveQuickPick_AndReloadsAcrossWorkbenchInstances() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-recent");
            var repoAlpha = CreateDir("RepoAlpha");
            var repoBeta = CreateDir("RepoBeta");
            var wsDir = CreateDir("CurrentEmptyWs");
            var notesFile = WriteFile(repoAlpha, "Notes.md", "# Notes\n");

            // ---- Instance 1: empty welcome -> record -> pin -> remove -> QuickPick ----
            using (var host1 = new ArcTestHost(1360, 840))
            {
                var shell1 = CreateWorkbench(profileDir, wsDir, initialPath: wsDir);
                host1.Mount(shell1);
                await ui.DrainUiAsync(host1, shell1);

                Assert.Single(host1.FindAllBySlot("welcome-view"));
                Assert.Single(host1.FindAllBySlot("welcome-recent-section"));
                var emptyHint = Assert.Single(host1.FindAllBySlot("welcome-recent-empty"));
                Assert.Contains("暂无最近打开的工作区", CollectText(emptyHint));

                // Record folders & file through Workbench.RecentAndKeybindings API.
                await ui.PumpWhileWaitingAsync(host1, shell1.RecordWorkspaceOrFileOpenedAsync(repoAlpha, RecentEntryKind.Folder));
                await ui.PumpWhileWaitingAsync(host1, shell1.RecordWorkspaceOrFileOpenedAsync(repoBeta, RecentEntryKind.Folder));
                await ui.PumpWhileWaitingAsync(host1, shell1.RecordWorkspaceOrFileOpenedAsync(notesFile, RecentEntryKind.File));
                await ui.DrainUiAsync(host1, shell1);

                var recentJsonPath = Path.Combine(profileDir, RecentWorkspacesStore.FileName);
                Assert.True(File.Exists(recentJsonPath), "recent-workspaces.json should be persisted in profile directory.");

                var recentItems = host1.FindAllBySlot("welcome-recent-item");
                Assert.Equal(3, recentItems.Count);
                var combined = string.Join(" | ", recentItems.Select(CollectText));
                Assert.Contains("RepoAlpha", combined);
                Assert.Contains("RepoBeta", combined);
                Assert.Contains("Notes.md", combined);
                Assert.Single(host1.FindAllBySlot("welcome-recent-more"));

                // Pin RepoAlpha via rendered pin button -> moves to top with data-pinned="true".
                var pinAlphaBtn = host1.FindAll(e =>
                    e.GetAttribute("data-slot") == "welcome-recent-pin" &&
                    Documents.PathComparer.Equals(e.GetAttribute("data-path") ?? "", repoAlpha)).Single();
                host1.Click(pinAlphaBtn);
                await ui.WaitUntilAsync(host1, () =>
                    shell1.RecentWorkspacesState.Peek().Count == 3 &&
                    Documents.PathComparer.Equals(shell1.RecentWorkspacesState.Peek()[0].Path, repoAlpha) &&
                    shell1.RecentWorkspacesState.Peek()[0].IsPinned);
                await ui.DrainUiAsync(host1, shell1);

                var pinnedItem = host1.FindAllBySlot("welcome-recent-item").First();
                Assert.Equal("true", pinnedItem.GetAttribute("data-pinned"));
                Assert.Contains("RepoAlpha", CollectText(pinnedItem));

                // Remove RepoBeta via rendered remove button.
                var removeBetaBtn = host1.FindAll(e =>
                    e.GetAttribute("data-slot") == "welcome-recent-remove" &&
                    Documents.PathComparer.Equals(e.GetAttribute("data-path") ?? "", repoBeta)).Single();
                host1.Click(removeBetaBtn);
                await ui.WaitUntilAsync(host1, () => shell1.RecentWorkspacesState.Peek().Count == 2);
                await ui.DrainUiAsync(host1, shell1);

                var remainingText = string.Join(" | ", host1.FindAllBySlot("welcome-recent-item").Select(CollectText));
                Assert.Contains("RepoAlpha", remainingText);
                Assert.Contains("Notes.md", remainingText);
                Assert.DoesNotContain("RepoBeta", remainingText);

                // Open Recent QuickPick from Welcome Start link -> opens QuickPick cleanly.
                host1.Click(Assert.Single(host1.FindAllBySlot("welcome-open-recent")));
                await ui.WaitUntilAsync(host1, () => shell1.IsQuickPickOpen);
                await ui.DrainUiAsync(host1, shell1);
                Assert.Contains("打开最近", shell1.ActiveQuickPickTitle ?? string.Empty);

                shell1.CancelAllQuickPicks();
                await ui.DrainUiAsync(host1, shell1);

                Assert.Empty(host1.Diagnostics);
                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // ---- Instance 2: fresh Workbench sharing ProfileDirectory reloads persisted pinned & unpinned recents! ----
            using (var host2 = new ArcTestHost(1360, 840))
            {
                var shell2 = CreateWorkbench(profileDir, wsDir, initialPath: wsDir);
                host2.Mount(shell2);
                await ui.DrainUiAsync(host2, shell2);

                var reloaded = shell2.RecentWorkspacesState.Peek();
                Assert.Equal(2, reloaded.Count);
                Assert.True(Documents.PathComparer.Equals(reloaded[0].Path, repoAlpha));
                Assert.True(reloaded[0].IsPinned);
                Assert.True(Documents.PathComparer.Equals(reloaded[1].Path, notesFile));
                Assert.False(reloaded[1].IsPinned);

                var renderedItems = host2.FindAllBySlot("welcome-recent-item");
                Assert.Equal(2, renderedItems.Count);
                Assert.Equal("true", renderedItems[0].GetAttribute("data-pinned"));
                Assert.Contains("RepoAlpha", CollectText(renderedItems[0]));
                Assert.Contains("Notes.md", CollectText(renderedItems[1]));

                Assert.Empty(host2.Diagnostics);
                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    [Fact]
    public Task KeybindingsEditorView_SearchFilterCaptureConflictSaveRemoveReset_PersistsAndHotReloadsLiveCommands() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-kb-ui");
            var wsDir = CreateDir("ws-kb-ui");
            WriteFile(wsDir, "Program.cs", "class Program {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir);
            host.Mount(new KeybindingsTabHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // 1. Click WelcomeView's Keyboard Shortcuts Walkthrough card -> opens Visual Keybindings Editor Tab!
            var kbCard = host.FindAllBySlot("welcome-walkthrough-card")
                .Single(e => e.GetAttribute("data-card-id") == "welcome-card-keybindings");
            host.Click(kbCard);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.KeybindingsEditorTabOpenState.Peek());
            Assert.Single(host.FindAllBySlot("keybindings-editor-tab-host"));
            Assert.Single(host.FindAllBySlot("keybindings-editor-view"));
            Assert.Single(host.FindAllBySlot("keybindings-search-bar"));
            Assert.NotEmpty(host.FindAllBySlot("keybindings-row"));

            // 2. Filter @source:user initially yields empty list.
            host.Click(Assert.Single(host.FindAllBySlot("keybindings-filter-user")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("@source:user", shell.KeybindingsSearchQueryState.Peek());
            Assert.Empty(host.FindAllBySlot("keybindings-row"));
            Assert.Single(host.FindAllBySlot("keybindings-empty"));

            // Clear filter back to all.
            host.Click(Assert.Single(host.FindAllBySlot("keybindings-filter-all")));
            await ui.DrainUiAsync(host, shell);

            // 3. Search for workbench.action.toggleSidebarVisibility, open inline edit capture box, verify live conflict warning!
            const string targetCmdId = "workbench.action.toggleSidebarVisibility";
            const string quickOpenCmdId = "workbench.action.quickOpen";
            var originalTargetShortcut = shell.GetEffectiveCommandShortcut(targetCmdId);
            var quickOpenShortcut = shell.GetEffectiveCommandShortcut(quickOpenCmdId);
            Assert.False(string.IsNullOrWhiteSpace(originalTargetShortcut));
            Assert.False(string.IsNullOrWhiteSpace(quickOpenShortcut));

            shell.SetKeybindingsSearchQueryOnUi(targetCmdId);
            await ui.DrainUiAsync(host, shell);
            var targetRow = Assert.Single(host.FindAllBySlot("keybindings-row"));
            Assert.Equal(targetCmdId, targetRow.GetAttribute("data-command-id"));

            host.Click(Assert.Single(host.FindAllBySlot("keybindings-edit-btn")));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("keybindings-capture-box"));

            // Enter quickOpen's chord -> live FindConflicts warning appears!
            shell.SetKeybindingsCapturedChordOnUi("primary+p");
            await ui.DrainUiAsync(host, shell);
            var conflictWarn = Assert.Single(host.FindAllBySlot("keybindings-conflict-warning"));
            Assert.True(int.Parse(conflictWarn.GetAttribute("data-conflict-count") ?? "0") >= 1);

            // Capture an actual keydown combination via OnKeyDownCapture (Cmd+Shift+Y on macOS / Ctrl+Shift+Y otherwise)!
            var captureInput = Assert.Single(host.FindAllBySlot("keybindings-capture-input"));
            var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            host.KeyDown(captureInput, PhysicalKey.KeyY, mods: primaryMod | KeyModifiers.Shift);
            await ui.DrainUiAsync(host, shell);

            var captured = shell.KeybindingsCapturedChordState.Peek();
            Assert.Contains("shift+", captured, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("+y", captured, StringComparison.OrdinalIgnoreCase);

            // Click Save button -> writes keybindings.json + reloads live CommandService!
            host.Click(Assert.Single(host.FindAllBySlot("keybindings-save-btn")));
            await ui.WaitUntilAsync(host, () =>
                shell.KeybindingsEditingCommandIdState.Peek() is null &&
                File.Exists(shell.UserKeybindingsFilePath) &&
                !string.Equals(shell.GetEffectiveCommandShortcut(targetCmdId), originalTargetShortcut, StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            var diskJsonAfterSave = File.ReadAllText(shell.UserKeybindingsFilePath, Utf8NoBom);
            Assert.Contains(targetCmdId, diskJsonAfterSave, StringComparison.Ordinal);
            Assert.Contains("-" + targetCmdId, diskJsonAfterSave, StringComparison.Ordinal);

            var newTargetShortcut = shell.GetEffectiveCommandShortcut(targetCmdId);
            Assert.NotNull(newTargetShortcut);
            Assert.Contains("Shift+", newTargetShortcut!, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("+Y", newTargetShortcut!, StringComparison.OrdinalIgnoreCase);

            // Filter @source:user now shows workbench.action.toggleSidebarVisibility as User-modified with Reset button!
            shell.SetKeybindingsSearchQueryOnUi("@source:user");
            await ui.DrainUiAsync(host, shell);
            var userRows = host.FindAllBySlot("keybindings-row");
            var userTargetRow = Assert.Single(userRows);
            Assert.Equal(targetCmdId, userTargetRow.GetAttribute("data-command-id"));
            Assert.Equal("true", userTargetRow.GetAttribute("data-user-modified"));
            Assert.Single(host.FindAllBySlot("keybindings-reset-btn"));

            // 4. Remove default keybinding for workbench.action.quickOpen -> writes "-workbench.action.quickOpen" & unbinds live!
            shell.SetKeybindingsSearchQueryOnUi(quickOpenCmdId);
            await ui.DrainUiAsync(host, shell);
            var quickOpenRow = host.FindAllBySlot("keybindings-row")
                .Single(e => e.GetAttribute("data-command-id") == quickOpenCmdId);
            var removeBtn = host.FindAll(e =>
                e.GetAttribute("data-slot") == "keybindings-remove-btn" &&
                e.GetAttribute("data-command-id") == quickOpenCmdId).Single();
            host.Click(removeBtn);

            await ui.WaitUntilAsync(host, () => shell.GetEffectiveCommandShortcut(quickOpenCmdId) is null);
            await ui.DrainUiAsync(host, shell);

            var diskJsonAfterRemove = File.ReadAllText(shell.UserKeybindingsFilePath, Utf8NoBom);
            Assert.Contains("-" + quickOpenCmdId, diskJsonAfterRemove, StringComparison.Ordinal);
            var quickOpenCatalogEntry = shell.BuildKeybindingsCatalogSnapshot()
                .Single(e => e.CommandId == quickOpenCmdId);
            Assert.True(quickOpenCatalogEntry.IsRemovedByUser);
            Assert.Null(quickOpenCatalogEntry.EffectiveKey);

            // 5. Reset workbench.action.quickOpen back to default via rendered Reset button -> restores live default shortcut!
            var resetBtn = host.FindAll(e =>
                e.GetAttribute("data-slot") == "keybindings-reset-btn" &&
                e.GetAttribute("data-command-id") == quickOpenCmdId).Single();
            host.Click(resetBtn);

            await ui.WaitUntilAsync(host, () =>
                string.Equals(shell.GetEffectiveCommandShortcut(quickOpenCmdId), quickOpenShortcut, StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            var restoredEntry = shell.BuildKeybindingsCatalogSnapshot()
                .Single(e => e.CommandId == quickOpenCmdId);
            Assert.False(restoredEntry.IsUserModified);
            Assert.False(restoredEntry.IsRemovedByUser);
            Assert.Equal(quickOpenShortcut, restoredEntry.EffectiveKey);

            // 6. Click "打开 keybindings.json" -> closes visual tab and opens raw keybindings.json in editor!
            host.Click(Assert.Single(host.FindAllBySlot("keybindings-open-json")));
            await ui.WaitUntilAsync(host, () =>
                !shell.KeybindingsEditorTabOpenState.Peek() &&
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(shell.UserKeybindingsFilePath)));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    // ---- Test Harness & Helpers ----

    /// <summary>
    /// Simulates Wave 15.3 shell wiring that mounts <see cref="Workbench.BuildKeybindingsEditorTabHostOnUi"/>
    /// whenever <see cref="Workbench.KeybindingsEditorTabOpenState"/> is true.
    /// </summary>
    private sealed partial class KeybindingsTabHostHarness(Workbench shell) : Component
    {
        protected override Node Build()
        {
            var children = new NodeList { shell };
            if (shell.KeybindingsEditorTabOpenState.Value)
            {
                var overlayHost = new Div
                {
                    Style = "position:fixed;inset:0;z-index:55;display:flex;flex-direction:column;background:#1f1f1f;",
                    Children = [shell.BuildKeybindingsEditorTabHostOnUi()],
                };
                children.Add(overlayHost);
            }

            return new Div
            {
                Style = "position:relative;width:100%;height:100%;display:flex;flex-direction:column;",
                Children = children,
            };
        }
    }

    private string CreateDir(string name)
    {
        var path = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CollectText(Element el)
    {
        var sb = new StringBuilder();
        Walk(el, sb);
        return sb.ToString();

        static void Walk(Element node, StringBuilder acc)
        {
            if (!string.IsNullOrEmpty(node.TextContent))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(node.TextContent);
            }
            foreach (var child in node.Children)
                Walk(child, acc);
        }
    }

    private static Workbench CreateWorkbench(string profileDir, string workspaceDir, string? initialPath = null) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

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
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "p15f-kb-recent-ui-test",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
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
