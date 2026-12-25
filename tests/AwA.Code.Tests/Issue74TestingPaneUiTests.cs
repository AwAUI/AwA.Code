using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Testing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue74TestingPaneUiTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue74-testing-");

    // =========================================================================
    // 1. Non-redundant default & single-click row rendering
    // =========================================================================

    [Fact]
    public Task Issue74_DefaultAndSingleClick_DoesNotShowRedundantCheckboxNextToIdleCircle() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "default-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "default-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            var (csprojPath, testFilePath, snapshot, suite, leaf1, leaf2, _) = CreateSampleTestWorkspace(wsDir);

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateTestingWorkbench(wsDir, profileDir);
            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.NativeTestSnapshotState.Value = snapshot;
                await ui.DrainUiAsync(host, shell);

                var view = Assert.Single(host.FindAllBySlot("testing-view"));
                Assert.Equal("false", view.GetAttribute("data-multi-select"));
                Assert.False(shell.IsTestingMultiSelectActive);

                // In default mode, checkboxes are hover-only (opacity 0 until row hover) and overlaid
                // inside the single 16x16 indicator slot — never displayed redundantly next to the circle.
                var rows = host.FindAllBySlot("testing-node-row");
                Assert.Equal(4, rows.Count);
                foreach (var row in rows)
                {
                    Assert.Equal("false", row.GetAttribute("data-multiselect-active"));
                    Assert.Equal("false", row.GetAttribute("data-checked"));

                    var cb = FindDescendantBySlot(row, "testing-node-checkbox");
                    Assert.NotNull(cb);
                    Assert.Equal("hover", cb!.GetAttribute("data-checkbox-visible"));
                    Assert.Equal("false", cb.GetAttribute("aria-checked"));
                    Assert.Contains("wb-testing-node-checkbox-hover-only", cb.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);

                    var statusIcon = FindDescendantBySlot(row, "testing-node-status-icon");
                    Assert.NotNull(statusIcon);
                    Assert.Equal("leading", statusIcon!.GetAttribute("data-status-placement"));
                }

                // Normal single-click on a container row (e.g. AlarmsTest) focuses/highlights the row
                // without turning it into a checked multi-select checkbox next to a hollow circle.
                var leaf1Row = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf1.Id);
                host.Click(leaf1Row);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(leaf1.Id, shell.SelectedTestNodeId);
                Assert.Equal(0, shell.SelectedTestNodeCount);
                Assert.False(shell.IsTestingMultiSelectActive);

                leaf1Row = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf1.Id);
                Assert.Equal("true", leaf1Row.GetAttribute("data-selected"));
                Assert.Equal("false", leaf1Row.GetAttribute("data-checked"));
                var leaf1Cb = FindDescendantBySlot(leaf1Row, "testing-node-checkbox");
                Assert.NotNull(leaf1Cb);
                Assert.Equal("false", leaf1Cb!.GetAttribute("aria-checked"));
                Assert.Equal("hover", leaf1Cb.GetAttribute("data-checkbox-visible"));

                // Verify toolbar multi-select toggle enters multi-select mode cleanly:
                // Idle rows show ONLY the checkbox (no redundant hollow circle beside it).
                var multiToggle = Assert.Single(host.FindAllBySlot("testing-multiselect-toggle-btn"));
                Assert.Equal("false", multiToggle.GetAttribute("aria-pressed"));
                host.Click(multiToggle);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.IsTestingMultiSelectMode);
                Assert.True(shell.IsTestingMultiSelectActive);
                Assert.Equal("true", Assert.Single(host.FindAllBySlot("testing-view")).GetAttribute("data-multi-select"));

                foreach (var row in host.FindAllBySlot("testing-node-row"))
                {
                    var cb = FindDescendantBySlot(row, "testing-node-checkbox");
                    Assert.NotNull(cb);
                    Assert.Equal("always", cb!.GetAttribute("data-checkbox-visible"));
                    // All rows are Idle here, so NO redundant hollow circle icon is rendered beside the checkbox.
                    Assert.Null(FindDescendantBySlot(row, "testing-node-status-icon"));
                }

                // When tests have real outcomes (Passed / Failed), multi-select mode keeps the colored
                // status icon separated on the trailing side while Idle rows remain free of hollow circles.
                var passedLeaf1 = leaf1 with { State = WorkspaceTestRunState.Passed, DurationMs = 12 };
                var failedLeaf2 = leaf2 with { State = WorkspaceTestRunState.Failed, DurationMs = 24, ErrorMessage = "boom" };
                var updatedSuite = suite with
                {
                    State = WorkspaceTestRunState.Failed,
                    Children = [passedLeaf1, failedLeaf2, snapshot.Roots[0].Children[2]],
                };
                shell.NativeTestSnapshotState.Value = new WorkspaceTestSnapshot(
                    wsDir,
                    [updatedSuite],
                    WorkspaceTestRunSummary.FromRoots([updatedSuite]),
                    DateTimeOffset.UtcNow);
                await ui.DrainUiAsync(host, shell);

                var passedRow = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf1.Id);
                var passedStatus = FindDescendantBySlot(passedRow, "testing-node-status-icon");
                Assert.NotNull(passedStatus);
                Assert.Equal("trailing", passedStatus!.GetAttribute("data-status-placement"));
                Assert.Equal("Passed", passedStatus.GetAttribute("data-test-state"));

                var idleLeaf3Row = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == snapshot.Roots[0].Children[2].Id);
                Assert.Null(FindDescendantBySlot(idleLeaf3Row, "testing-node-status-icon"));

                // Toggling multi-select off restores clean default view.
                host.Click(Assert.Single(host.FindAllBySlot("testing-multiselect-toggle-btn")));
                await ui.DrainUiAsync(host, shell);
                Assert.False(shell.IsTestingMultiSelectMode);
                Assert.False(shell.IsTestingMultiSelectActive);
                Assert.Equal("false", Assert.Single(host.FindAllBySlot("testing-view")).GetAttribute("data-multi-select"));
                Assert.Empty(host.Diagnostics);
                _ = csprojPath;
                _ = testFilePath;
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // 2. Dark Mode, Light Mode & High Contrast unchecked checkbox border contrast
    // =========================================================================

    [Fact]
    public Task Issue74_UncheckedCheckboxBorder_HasAccessibleContrastAcrossDarkLightAndHighContrastThemes() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "contrast-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "contrast-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            var (_, _, snapshot, _, leaf1, _, _) = CreateSampleTestWorkspace(wsDir);

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateTestingWorkbench(wsDir, profileDir);
            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.NativeTestSnapshotState.Value = snapshot;
                shell.SetTestingMultiSelectModeOnUi(true);
                await ui.DrainUiAsync(host, shell);

                foreach (var descriptor in BuiltInColorThemeCatalog.All)
                {
                    shell.SetTransientPreviewColorThemeOnUi(descriptor.Id);
                    await ui.DrainUiAsync(host, shell);

                    var view = Assert.Single(host.FindAllBySlot("testing-view"));
                    Assert.Equal(descriptor.Id, view.GetAttribute("data-theme-id"));

                    var uncheckedCb = host.FindAllBySlot("testing-node-checkbox")
                        .Single(e => e.GetAttribute("data-test-id") == leaf1.Id);
                    Assert.Equal("false", uncheckedCb.GetAttribute("aria-checked"));

                    var borderHex = uncheckedCb.GetAttribute("data-checkbox-border");
                    Assert.False(string.IsNullOrWhiteSpace(borderHex));
                    // Regression guard: must never fall back to the barely visible divider colors.
                    Assert.NotEqual("#2b2b2b", borderHex, StringComparer.OrdinalIgnoreCase);
                    Assert.NotEqual("#e0e0e0", borderHex, StringComparer.OrdinalIgnoreCase);

                    var surfaceHex = descriptor.IsHighContrast ? "#000000" : descriptor.Chrome;
                    double contrast = ComputeContrastRatio(borderHex!, surfaceHex);
                    Assert.True(
                        contrast >= 3.0,
                        $"Theme '{descriptor.Id}': unchecked checkbox border {borderHex} on surface {surfaceHex} has contrast {contrast:F2}:1 (< 3.0:1).");
                }

                // Verify Workbench.css carries the testing checkbox hover-reveal and hover-highlight rules.
                var workbenchCss = File.ReadAllText(FindDesktopFilePath("Workbench.css"));
                Assert.Contains(".wb-testing-node-checkbox-hover-only", workbenchCss, StringComparison.Ordinal);
                Assert.Contains(".wb-testing-node-row:hover .wb-testing-node-checkbox-hover-only", workbenchCss, StringComparison.Ordinal);
                Assert.Contains(".wb-testing-node-row:hover .wb-testing-status-wrap", workbenchCss, StringComparison.Ordinal);
                Assert.Contains(".wb-testing-node-checkbox-unchecked:hover", workbenchCss, StringComparison.Ordinal);

                shell.ClearTransientPreviewColorThemeOnUi();
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // 3. End-to-end Multi-Select: Ctrl+Click, Shift+Click, Checkbox Toggle & Run Selected
    // =========================================================================

    [Fact]
    public Task Issue74_MultiSelect_CtrlClickShiftClickCheckboxToggleAndRunSelected_WorkEndToEnd() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "multiselect-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "multiselect-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            var (_, _, snapshot, _, leaf1, leaf2, leaf3) = CreateSampleTestWorkspace(wsDir);
            var executedArgs = new ConcurrentQueue<string>();

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateTestingWorkbench(wsDir, profileDir);
            shell.TestProcessRunnerOverrideForTesting = new StubTestProcessRunner(args =>
            {
                executedArgs.Enqueue(string.Join(' ', args));
                return new TestProcessResult(0, "Passed! - Failed: 0, Passed: 2, Skipped: 0, Total: 2", string.Empty, TimeSpan.FromMilliseconds(15));
            });

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.NativeTestSnapshotState.Value = snapshot;
                await ui.DrainUiAsync(host, shell);

                // A. Click TestOne (focus/anchor), then Ctrl+Click TestThree -> selects both TestOne and TestThree!
                var row1 = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf1.Id);
                host.Click(row1);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(0, shell.SelectedTestNodeCount);

                var row3 = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf3.Id);
                ClickWithModifiers(host, row3, KeyModifiers.Control);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.IsTestingMultiSelectActive);
                Assert.Equal(2, shell.SelectedTestNodeCount);
                Assert.Contains(leaf1.Id, shell.SelectedTestNodeIds);
                Assert.Contains(leaf3.Id, shell.SelectedTestNodeIds);
                Assert.DoesNotContain(leaf2.Id, shell.SelectedTestNodeIds);

                // Clicking the Run Selected toolbar button executes ONLY TestOne and TestThree!
                var runSelectedBtn = Assert.Single(host.FindAllBySlot("testing-run-selected-btn"));
                Assert.Equal("2", runSelectedBtn.GetAttribute("data-selected-count"));
                host.Click(runSelectedBtn);
                await ui.WaitUntilAsync(host, () => !executedArgs.IsEmpty && !shell.IsTestingRunning);
                await ui.DrainUiAsync(host, shell);

                var batch1Args = string.Join('\n', executedArgs);
                Assert.Contains("AddMultipleTestRecords", batch1Args, StringComparison.Ordinal);
                Assert.Contains("UpdateTestRecord", batch1Args, StringComparison.Ordinal);
                Assert.DoesNotContain("DeleteTestRecord", batch1Args, StringComparison.Ordinal);

                // B. Exit multi-select via toolbar toggle, then test Shift+Click range selection (TestOne..TestThree).
                host.Click(Assert.Single(host.FindAllBySlot("testing-multiselect-toggle-btn")));
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(0, shell.SelectedTestNodeCount);
                Assert.False(shell.IsTestingMultiSelectActive);

                row1 = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf1.Id);
                host.Click(row1);
                await ui.DrainUiAsync(host, shell);

                row3 = host.FindAllBySlot("testing-node-row").Single(r => r.GetAttribute("data-test-id") == leaf3.Id);
                ClickWithModifiers(host, row3, KeyModifiers.Shift);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(3, shell.SelectedTestNodeCount);
                Assert.Contains(leaf1.Id, shell.SelectedTestNodeIds);
                Assert.Contains(leaf2.Id, shell.SelectedTestNodeIds);
                Assert.Contains(leaf3.Id, shell.SelectedTestNodeIds);

                // C. Unchecking TestTwo via its checkbox leaves TestOne and TestThree checked.
                var cb2 = host.FindAllBySlot("testing-node-checkbox").Single(e => e.GetAttribute("data-test-id") == leaf2.Id);
                host.Click(cb2);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(2, shell.SelectedTestNodeCount);
                Assert.DoesNotContain(leaf2.Id, shell.SelectedTestNodeIds);

                // Unchecking the remaining two automatically exits implicit multi-select mode.
                host.Click(host.FindAllBySlot("testing-node-checkbox").Single(e => e.GetAttribute("data-test-id") == leaf1.Id));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAllBySlot("testing-node-checkbox").Single(e => e.GetAttribute("data-test-id") == leaf3.Id));
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(0, shell.SelectedTestNodeCount);
                Assert.False(shell.IsTestingMultiSelectActive);
                Assert.Empty(host.FindAllBySlot("testing-run-selected-btn"));
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // ---- Helpers ----

    private static (string CsprojPath, string TestFilePath, WorkspaceTestSnapshot Snapshot, WorkspaceTestNode Suite, WorkspaceTestNode Leaf1, WorkspaceTestNode Leaf2, WorkspaceTestNode Leaf3)
        CreateSampleTestWorkspace(string wsDir)
    {
        var csprojPath = WriteFile(wsDir, "Alarms.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup></Project>");
        var testFilePath = WriteFile(wsDir, "AlarmsTest.cs", string.Join('\n',
        [
            "using Xunit;",
            "public class AlarmsTest",
            "{",
            "    [Fact] public void AddMultipleTestRecords() {}",
            "    [Fact] public void DeleteTestRecord() {}",
            "    [Fact] public void UpdateTestRecord() {}",
            "}",
        ]) + "\n");

        var leaf1 = new WorkspaceTestNode(
            Id: "native:dotnet:AlarmsTest.AddMultipleTestRecords",
            Label: "AddMultipleTestRecords",
            Detail: null,
            Framework: WorkspaceTestFramework.DotNet,
            ProjectOrSuitePath: csprojPath,
            FilePath: testFilePath,
            LineNumber: 4,
            FullyQualifiedName: "AlarmsTest.AddMultipleTestRecords",
            IsContainer: false,
            Children: []);
        var leaf2 = leaf1 with
        {
            Id = "native:dotnet:AlarmsTest.DeleteTestRecord",
            Label = "DeleteTestRecord",
            FullyQualifiedName = "AlarmsTest.DeleteTestRecord",
            LineNumber = 5,
        };
        var leaf3 = leaf1 with
        {
            Id = "native:dotnet:AlarmsTest.UpdateTestRecord",
            Label = "UpdateTestRecord",
            FullyQualifiedName = "AlarmsTest.UpdateTestRecord",
            LineNumber = 6,
        };
        var suite = new WorkspaceTestNode(
            Id: "native:dotnet:AlarmsTest",
            Label: "AlarmsTest",
            Detail: "3 tests",
            Framework: WorkspaceTestFramework.DotNet,
            ProjectOrSuitePath: csprojPath,
            FilePath: testFilePath,
            LineNumber: 2,
            FullyQualifiedName: "AlarmsTest",
            IsContainer: true,
            Children: [leaf1, leaf2, leaf3]);

        var snapshot = new WorkspaceTestSnapshot(
            wsDir,
            [suite],
            WorkspaceTestRunSummary.FromRoots([suite]),
            DateTimeOffset.UtcNow);
        return (csprojPath, testFilePath, snapshot, suite, leaf1, leaf2, leaf3);
    }

    private static Workbench CreateTestingWorkbench(string wsDir, string profileDir) =>
        new(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
            InitialSidebarView = "testing",
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

    private static void ClickWithModifiers(ArcTestHost host, Element element, KeyModifiers modifiers)
    {
        var pt = element.GetBoundingClientRect().Center;
        host.PointerDown(pt, PointerButtons.Left, modifiers);
        host.PointerUp(pt, PointerButtons.Left, modifiers);
    }

    private static Element? FindDescendantBySlot(Element root, string slot)
    {
        for (int i = 0; i < root.Children.Count; i++)
        {
            var child = root.Children[i];
            if (string.Equals(child.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                return child;
            if (FindDescendantBySlot(child, slot) is { } found)
                return found;
        }
        return null;
    }

    private static double ComputeContrastRatio(string hexA, string hexB)
    {
        double l1 = RelativeLuminance(hexA);
        double l2 = RelativeLuminance(hexB);
        double hi = Math.Max(l1, l2);
        double lo = Math.Min(l1, l2);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        Assert.True(hex.Length == 7 && hex[0] == '#', $"Expected #RRGGBB hex color, got '{hex}'.");
        double r = LinearizeChannel(byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        double g = LinearizeChannel(byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        double b = LinearizeChannel(byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
    }

    private static double LinearizeChannel(double c) =>
        c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static string FindDesktopFilePath(string fileName)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "AwA.Code.Desktop", fileName);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException($"Could not locate src/AwA.Code.Desktop/{fileName}.");
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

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
            Name = "AwA.Code.Issue74TestingPaneUiTests.UI",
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
    }
}
