using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Git;
using AwA.Code.Core.Search;
using AwA.Code.Core.Testing;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issues60To65Tests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issues-60-65-");

    // =========================================================================
    // Issue #64: Async / static lambda must NOT produce bogus "99+ references"
    // =========================================================================

    [Fact]
    public void Issue64_ReferenceCodeLens_DoesNotTreatAsyncOrStaticLambdaAsMethodDeclaration()
    {
        var source = string.Join('\n',
        [
            "namespace Demo;",
            "public sealed class DesktopOperationRunner",
            "{",
            "    public async Task ExecuteAsync(Func<Task> action)",
            "    {",
            "        await _operations.ExecuteClassifiedAsync(",
            "            async () => { await action(); return 0; },",
            "            static () => 42,",
            "            static async (x) => { await Task.Yield(); return x; });",
            "    }",
            "}",
        ]) + "\n";

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        Assert.Contains(decls, d => d.SymbolName == "DesktopOperationRunner");
        Assert.Contains(decls, d => d.SymbolName == "ExecuteAsync");
        Assert.DoesNotContain(decls, d => d.SymbolName == "async");
        Assert.DoesNotContain(decls, d => d.SymbolName == "static");
    }

    // =========================================================================
    // Issue #65: Clicking a search result opens the file and jumps to location
    //            (even when a Git Diff overlay is currently open!)
    // =========================================================================

    [Fact]
    public Task Issue65_SearchPanel_ClickingMatchRowOpensFileAndJumpsEvenWhenGitDiffIsOpen() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue65-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue65-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            var seedPath = WriteFile(wsDir, "Seed.cs", "class Seed {}\n");
            var targetPath = WriteFile(wsDir, "Target.cs", string.Join('\n',
            [
                "namespace Demo;",
                "public class Target",
                "{",
                "    public void Alpha() {}",
                "    public void UniqueSearchNeedle() {}",
                "}",
            ]) + "\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = seedPath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                InitialSidebarView = "search",
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

                // Open a Git Diff view on top of the editor stage (regression: Activate previously left gitDiff open).
                shell.GitDiffState.Value = new GitDiffSnapshot(
                    RepositoryRoot: wsDir,
                    RelativePath: "Seed.cs",
                    FullPath: seedPath,
                    Title: "Seed.cs (Working Tree)",
                    Kind: GitDiffKind.WorkingTree,
                    LanguageId: "csharp",
                    LeftLabel: "HEAD",
                    RightLabel: "Working Tree",
                    LeftText: "class Seed {}\n",
                    RightText: "class Seed { int x; }\n",
                    IsReadOnly: false,
                    IsBinary: false,
                    HasUnsavedBufferWarning: false);
                await ui.DrainUiAsync(host, shell);
                Assert.Single(host.FindAllBySlot("git-diff-view"));

                // Run a real workspace search and click the rendered search-match-item row.
                var searchResult = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.SearchWorkspaceAsync("UniqueSearchNeedle"));
                Assert.Equal(1, searchResult.TotalMatchCount);
                await ui.DrainUiAsync(host, shell);

                var matchEl = Assert.Single(host.FindAllBySlot("search-match-item"));
                host.Click(matchEl);

                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is not null &&
                          string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "Target.cs", StringComparison.OrdinalIgnoreCase) &&
                          shell.ActiveGitDiff is null);
                await ui.DrainUiAsync(host, shell);

                Assert.Empty(host.FindAllBySlot("git-diff-view"));
                Assert.Equal(5, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // Issue #62: SCM History Graph commit details panel default height & sash
    // =========================================================================

    [Fact]
    public Task Issue62_GitGraphInspector_HasGenerousDefaultHeightAndResizableSash() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue62-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue62-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            var seedPath = WriteFile(wsDir, "App.cs", "class App {}\n");

            var commit = new GitGraphCommit(
                Hash: "0123456789abcdef0123456789abcdef01234567",
                ShortHash: "0123456",
                ParentHashes: [],
                AuthorName: "Tester",
                AuthorEmail: "tester@example.com",
                AuthoredAt: DateTimeOffset.UtcNow,
                Subject: "feat: resize commit details panel",
                Refs: [new GitRefDecoration("main", GitRefDecorationKind.LocalBranch, IsCurrentHead: true)],
                Body: "Detailed body line 1\nDetailed body line 2");
            var row = new GitGraphRow(commit, Column: 0, ColorIndex: 0, LaneCount: 1, PassThroughLanes: [], IncomingEdges: [], OutgoingEdges: [], IsMergeCommit: false);
            var snapshot = new GitGraphSnapshot(wsDir, [row], MaxLanes: 1, HasMore: false);

            using var host = new ArcTestHost(1280, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = seedPath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.GitGraphLoaderOverrideForTesting = (_, _, _, _, _) => Task.FromResult(snapshot);

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                shell.OpenGitGraphOnUi();
                shell.GitGraphSnapshotState.Value = snapshot;
                shell.GitGraphSelectedHashState.Value = commit.Hash;
                shell.GitGraphSelectedFilesState.Value = [new GitCommitFileChange("App.cs", null, GitFileChangeKind.Modified)];
                await ui.DrainUiAsync(host, shell);

                var sash = Assert.Single(host.FindAllBySlot("git-graph-inspector-sash"));
                Assert.Equal("horizontal", sash.GetAttribute("aria-orientation"));

                var inspector = Assert.Single(host.FindAllBySlot("git-graph-inspector"));
                Assert.Equal(Workbench.DefaultGitGraphInspectorHeightPx, shell.GitGraphInspectorHeightPx);
                Assert.Equal("320", inspector.GetAttribute("data-height"));

                // Resize via API (same path invoked by sash drag) and verify live DOM updates & clamping.
                shell.SetGitGraphInspectorHeightPxOnUi(460);
                await ui.DrainUiAsync(host, shell);
                inspector = Assert.Single(host.FindAllBySlot("git-graph-inspector"));
                Assert.Equal(460, shell.GitGraphInspectorHeightPx);
                Assert.Equal("460", inspector.GetAttribute("data-height"));

                shell.ResetGitGraphInspectorHeightPxOnUi();
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(Workbench.DefaultGitGraphInspectorHeightPx, shell.GitGraphInspectorHeightPx);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // Issue #60: Editor context menu "Copy Path with Line Range"
    // =========================================================================

    [Fact]
    public Task Issue60_CopyPathWithLineRange_FormatsSingleLineAndMultiLineSelection_AndAppearsInEditorContextMenu() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue60-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue60-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            var lines = Enumerable.Range(1, 30).Select(i => $"// line {i}").ToArray();
            var filePath = WriteFile(wsDir, "src/Demo.cs", string.Join('\n', lines) + "\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.OpenDocumentCore(filePath);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                // Verify command is present in EditorContext menu.
                var activeTab = shell.ActiveEditorTabOnUi!;
                var resolvedMenu = shell.CommandService.ResolveEditorContextMenuOnUi(activeTab, out _);
                Assert.Contains(
                    resolvedMenu.Groups.SelectMany(g => g.Items),
                    item => item.Id == "editor.action.copyPathWithLineRange");

                var editor = shell.ActiveEditor!;

                // 1. Single-line cursor position -> src/Demo.cs:10
                editor.SetSelection(new EditorSelection(10, 3, 10, 3));
                await ui.DrainUiAsync(host, shell);
                var singleCopied = shell.CopyActiveEditorPathWithLineRangeOnUi();
                Assert.Equal("src/Demo.cs:10", singleCopied);
                Assert.Equal("src/Demo.cs:10", shell.LastCopiedClipboardText);

                // 2. Multi-line selection -> src/Demo.cs:10-25
                editor.SetSelection(new EditorSelection(10, 1, 25, 8));
                await ui.DrainUiAsync(host, shell);
                var multiCopied = shell.CopyActiveEditorPathWithLineRangeOnUi();
                Assert.Equal("src/Demo.cs:10-25", multiCopied);

                // 3. Full-line selection ending at col 1 of next line -> src/Demo.cs:10-25 (not 26)
                editor.SetSelection(new EditorSelection(10, 1, 26, 1));
                await ui.DrainUiAsync(host, shell);
                var fullLineCopied = shell.CopyActiveEditorPathWithLineRangeOnUi();
                Assert.Equal("src/Demo.cs:10-25", fullLineCopied);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // Issue #61: Diff Overview Ruler change markers + configurable wider width
    // =========================================================================

    [Fact]
    public Task Issue61_DiffOverviewRuler_RendersChangeMarkersAndHonorsOverviewRulerWidthSetting() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue61-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue61-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            var filePath = WriteFile(wsDir, "Sample.cs", "line1\nline2\nline3\n");
            WriteFile(profileDir, "settings.json", """
                {
                  "diffEditor.overviewRulerWidth": 26
                }
                """);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                Assert.Equal(26, shell.CurrentDiffOverviewRulerWidthPx);

                shell.GitDiffState.Value = new GitDiffSnapshot(
                    RepositoryRoot: wsDir,
                    RelativePath: "Sample.cs",
                    FullPath: filePath,
                    Title: "Sample.cs",
                    Kind: GitDiffKind.WorkingTree,
                    LanguageId: "csharp",
                    LeftLabel: "HEAD",
                    RightLabel: "Working Tree",
                    LeftText: "a\nremoved\nc\nd\n",
                    RightText: "a\nc\nd\nadded1\nadded2\n",
                    IsReadOnly: false,
                    IsBinary: false,
                    HasUnsavedBufferWarning: false);
                await ui.DrainUiAsync(host, shell);

                var ruler = Assert.Single(host.FindAllBySlot("diff-overview-ruler"));
                Assert.Equal("26", ruler.GetAttribute("data-width"));
                Assert.Equal("2", ruler.GetAttribute("data-marker-count"));
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // Issue #63: Testing multi-select batch execution + resizable custom sidebar
    // =========================================================================

    [Fact]
    public Task Issue63_TestingPanel_SupportsMultiSelectBatchExecution_AndCustomActivitySidebarResizes() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue63-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue63-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            var csprojPath = WriteFile(wsDir, "UnitTests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup></Project>");
            var testFilePath = WriteFile(wsDir, "MathTests.cs", string.Join('\n',
            [
                "using Xunit;",
                "public class MathTests",
                "{",
                "    [Fact] public void TestOne() {}",
                "    [Fact] public void TestTwo() {}",
                "    [Fact] public void TestThree() {}",
                "}",
            ]) + "\n");

            var executedArgs = new ConcurrentQueue<string>();

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                InitialSidebarView = "testing",
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.TestProcessRunnerOverrideForTesting = new StubTestProcessRunner(args =>
            {
                executedArgs.Enqueue(string.Join(' ', args));
                return new TestProcessResult(0, "Passed! - Failed: 0, Passed: 2, Skipped: 0, Total: 2", string.Empty, TimeSpan.FromMilliseconds(25));
            });

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);

                var leaf1 = new WorkspaceTestNode(
                    Id: "native:dotnet:MathTests.TestOne",
                    Label: "TestOne",
                    Detail: null,
                    Framework: WorkspaceTestFramework.DotNet,
                    ProjectOrSuitePath: csprojPath,
                    FilePath: testFilePath,
                    LineNumber: 4,
                    FullyQualifiedName: "MathTests.TestOne",
                    IsContainer: false,
                    Children: []);
                var leaf2 = leaf1 with { Id = "native:dotnet:MathTests.TestTwo", Label = "TestTwo", FullyQualifiedName = "MathTests.TestTwo", LineNumber = 5 };
                var leaf3 = leaf1 with { Id = "native:dotnet:MathTests.TestThree", Label = "TestThree", FullyQualifiedName = "MathTests.TestThree", LineNumber = 6 };
                var suite = new WorkspaceTestNode(
                    Id: "native:dotnet:MathTests",
                    Label: "MathTests",
                    Detail: "3 tests",
                    Framework: WorkspaceTestFramework.DotNet,
                    ProjectOrSuitePath: csprojPath,
                    FilePath: testFilePath,
                    LineNumber: 2,
                    FullyQualifiedName: "MathTests",
                    IsContainer: true,
                    Children: [leaf1, leaf2, leaf3]);

                shell.NativeTestSnapshotState.Value = new WorkspaceTestSnapshot(
                    wsDir,
                    [suite],
                    WorkspaceTestRunSummary.FromRoots([suite]),
                    DateTimeOffset.UtcNow);
                await ui.DrainUiAsync(host, shell);

                // Multi-select TestOne and TestThree via checkboxes.
                var cb1 = host.FindAllBySlot("testing-node-checkbox").Single(e => e.GetAttribute("data-test-id") == leaf1.Id);
                var cb3 = host.FindAllBySlot("testing-node-checkbox").Single(e => e.GetAttribute("data-test-id") == leaf3.Id);
                host.Click(cb1);
                await ui.DrainUiAsync(host, shell);
                host.Click(cb3);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(2, shell.SelectedTestNodeCount);
                var runSelectedBtn = Assert.Single(host.FindAllBySlot("testing-run-selected-btn"));
                Assert.Equal("2", runSelectedBtn.GetAttribute("data-selected-count"));

                // Run both selected tests in a single batch!
                await ui.PumpWhileWaitingAsync(host, shell.RunWorkspaceTestNodesAsync([leaf1.Id, leaf3.Id]));
                Assert.NotEmpty(executedArgs);
                var combinedArgs = string.Join('\n', executedArgs);
                Assert.Contains("TestOne", combinedArgs, StringComparison.Ordinal);
                Assert.Contains("TestThree", combinedArgs, StringComparison.Ordinal);
                Assert.DoesNotContain("TestTwo", combinedArgs, StringComparison.Ordinal);

                // Primary sidebar width supports wider range up to 760px for long C# test names.
                shell.SetPrimarySidebarWidthPxOnUi(640);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(640, shell.PrimarySidebarWidthPx);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // ---- Helpers ----

    private sealed class StubTestProcessRunner(Func<IReadOnlyList<string>, TestProcessResult> handler) : ITestProcessRunner
    {
        public Task<TestProcessResult> RunAsync(
            TestProcessRequest request,
            Action<string>? onOutputLine,
            CancellationToken ct)
        {
            var res = handler(request.Arguments);
            if (!string.IsNullOrEmpty(res.StandardOutput))
                onOutputLine?.Invoke(res.StandardOutput);
            return Task.FromResult(res);
        }
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Task RunOnDedicatedUiThreadAsync(Func<UiHarness, Task> body)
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
                var harness = new UiHarness(queue);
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
                Reactive.CurrentThreadDispatcher = previousDispatcher;
                SynchronizationContext.SetSynchronizationContext(previousSync);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Issues60To65Tests.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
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

    private sealed class UiHarness(BlockingCollection<Action> queue)
    {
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

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 10000)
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
            Assert.True(condition(), $"Condition did not become true within {timeoutMs}ms.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> pending, int timeoutMs = 10000)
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
}
