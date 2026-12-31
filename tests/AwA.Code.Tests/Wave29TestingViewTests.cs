using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Testing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave29TestingViewTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Multi-Language Native Discovery -> TestingView Tree & Summary Counts
    // -------------------------------------------------------------------------

    [Fact]
    public Task MultiLanguageDiscovery_ProjectsDotNetVitestAndPytestIntoTestingViewTreeAndSummary() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-multi-").FullName;

            WriteWorkspaceFile(wsDir, "dotnet/Demo.Tests/Demo.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup>
                </Project>
                """);
            WriteWorkspaceFile(wsDir, "dotnet/Demo.Tests/MathTests.cs", """
                namespace Demo.Tests;

                public sealed class MathTests
                {
                    [Fact]
                    public void Add_ReturnsSum()
                    {
                    }

                    [Theory]
                    [InlineData(1, 2)]
                    public void Multiply_Works(int a, int b)
                    {
                    }
                }
                """);

            WriteWorkspaceFile(wsDir, "web/package.json", """{"devDependencies":{"vitest":"^2.0.0"}}""");
            WriteWorkspaceFile(wsDir, "web/calc.test.ts", """
                describe('Calc', () => {
                  it('adds numbers', () => {});
                  it('subtracts numbers', () => {});
                });
                """);

            WriteWorkspaceFile(wsDir, "py/test_math.py", """
                def test_py_add():
                    assert 1 + 1 == 2

                def test_py_fail():
                    assert False
                """);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);
            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Initially empty state renders before scanning.
            var emptyState = Assert.Single(host.FindAllBySlot("testing-empty-state"));
            Assert.Contains("未发现测试。支持 .NET (xUnit/NUnit/MSTest)、JS/TS、Python、Go、Rust 与测试扩展。", CollectText(emptyState), StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("testing-empty-rescan-btn"));

            var snapshot = await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(6, snapshot.Summary.Total);
            Assert.Equal(0, snapshot.Summary.Passed);
            Assert.Equal(0, snapshot.Summary.Failed);
            Assert.Equal(0, snapshot.Summary.Skipped);
            Assert.Equal(0, shell.GetTestingActivityBadgeCountOnUi());

            var summaryEl = Assert.Single(host.FindAllBySlot("testing-summary"));
            var summaryText = CollectText(summaryEl);
            Assert.Contains("通过 0", summaryText, StringComparison.Ordinal);
            Assert.Contains("失败 0", summaryText, StringComparison.Ordinal);
            Assert.Contains("跳过 0", summaryText, StringComparison.Ordinal);
            Assert.Contains("总计 6", summaryText, StringComparison.Ordinal);

            var rows = host.FindAllBySlot("testing-node-row");
            Assert.NotEmpty(rows);

            var leafRows = rows.Where(static r => r.GetAttribute("data-test-kind") == "leaf").ToList();
            Assert.Equal(6, leafRows.Count);
            Assert.Contains(leafRows, r => CollectText(r).Contains("Add_ReturnsSum", StringComparison.Ordinal));
            Assert.Contains(leafRows, r => CollectText(r).Contains("Multiply_Works", StringComparison.Ordinal));
            Assert.Contains(leafRows, r => CollectText(r).Contains("adds numbers", StringComparison.Ordinal));
            Assert.Contains(leafRows, r => CollectText(r).Contains("subtracts numbers", StringComparison.Ordinal));
            Assert.Contains(leafRows, r => CollectText(r).Contains("test_py_add", StringComparison.Ordinal));
            Assert.Contains(leafRows, r => CollectText(r).Contains("test_py_fail", StringComparison.Ordinal));

            // Collapsing a framework root hides its descendants; expanding restores them.
            var dotnetRootRow = rows.Single(static r => r.GetAttribute("data-test-id") == "framework:dotnet");
            Assert.Equal("true", dotnetRootRow.GetAttribute("aria-expanded"));

            shell.ToggleTestingNodeExpandedOnUi("framework:dotnet");
            await ui.DrainUiAsync(host, shell);

            var collapsedLeafRows = host.FindAllBySlot("testing-node-row")
                .Where(static r => r.GetAttribute("data-test-kind") == "leaf")
                .ToList();
            Assert.Equal(4, collapsedLeafRows.Count);
            Assert.DoesNotContain(collapsedLeafRows, r => CollectText(r).Contains("Add_ReturnsSum", StringComparison.Ordinal));

            shell.ToggleTestingNodeExpandedOnUi("framework:dotnet");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(6, host.FindAllBySlot("testing-node-row").Count(static r => r.GetAttribute("data-test-kind") == "leaf"));

            // Clicking a leaf row selects it and navigates editor directly to its declaration line.
            var addRow = host.FindAllBySlot("testing-node-row")
                .Single(r => r.GetAttribute("data-test-kind") == "leaf" && CollectText(r).Contains("Add_ReturnsSum", StringComparison.Ordinal));
            host.Click(addRow);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null
                && shell.ActiveDocument.Path.EndsWith("MathTests.cs", StringComparison.OrdinalIgnoreCase)
                && shell.ActiveTabState.Peek()?.CursorLine.Peek() == 6);

            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    [Fact]
    public Task TestingView_UsesEnglishChromeInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-testing-english-").FullName;
            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true, displayLocale: "en");
            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            var view = Assert.Single(host.FindAllBySlot("testing-view"));
            var text = CollectText(view);
            Assert.Contains("Passed 0", text, StringComparison.Ordinal);
            Assert.Contains("Failed 0", text, StringComparison.Ordinal);
            Assert.Contains("Skipped 0", text, StringComparison.Ordinal);
            Assert.Contains("Total 0", text, StringComparison.Ordinal);
            Assert.Contains("No tests found.", text, StringComparison.Ordinal);
            Assert.Contains("All", text, StringComparison.Ordinal);
            Assert.Contains("Rescan", text, StringComparison.Ordinal);
            Assert.DoesNotContain("通过", text, StringComparison.Ordinal);
            Assert.DoesNotContain("失败", text, StringComparison.Ordinal);
            Assert.DoesNotContain("重新扫描", text, StringComparison.Ordinal);
            Assert.Equal("Refresh Tests", Assert.Single(host.FindAllBySlot("testing-refresh-btn")).GetAttribute("aria-label"));
            Assert.Equal("Filter tests...", Assert.Single(host.FindAllBySlot("testing-filter-input")).GetAttribute("placeholder"));

            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 2. Mock .NET TRX Run -> States, Duration Badges, Badge Count, Failure Panel & Stack Frame Jump
    // -------------------------------------------------------------------------

    [Fact]
    public Task DotNetTrxRun_UpdatesStatesDurationBadgeFailurePanelAndNavigatesStackFrameToExactLine() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-trx-").FullName;

            WriteWorkspaceFile(wsDir, "App.Tests/App.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup>
                </Project>
                """);
            var mathTestsPath = WriteWorkspaceFile(wsDir, "App.Tests/MathTests.cs", """
                namespace App.Tests;

                public sealed class MathTests
                {
                    [Fact]
                    public void Pass_Case()
                    {
                        var x = 1 + 1;
                    }

                    [Fact]
                    public void Fail_Case()
                    {
                        var expected = 42;
                        var actual = 0;
                    }

                    [Fact]
                    public void Skip_Case()
                    {
                    }
                }
                """);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);

            var runCount = 0;
            var failOnNextRun = true;
            List<TestProcessRequest> requests = [];

            shell.TestProcessRunnerOverrideForTesting = new FakeTestProcessRunner((req, onLine, _) =>
            {
                runCount++;
                requests.Add(req);
                onLine?.Invoke("Running App.Tests...");

                var loggerArg = req.Arguments.First(static a => a.StartsWith("trx;LogFileName=", StringComparison.Ordinal));
                var trxPath = loggerArg["trx;LogFileName=".Length..];

                if (failOnNextRun)
                {
                    var trx = $$"""
                        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                          <Results>
                            <UnitTestResult testId="1" testName="Pass_Case" outcome="Passed" duration="00:00:00.0120000" />
                            <UnitTestResult testId="2" testName="Fail_Case" outcome="Failed" duration="00:00:00.0250000">
                              <Output>
                                <ErrorInfo>
                                  <Message>Assert.Equal() Failure: Expected 42, Actual 0</Message>
                                  <StackTrace>   at App.Tests.MathTests.Fail_Case() in {{mathTestsPath}}:line 15</StackTrace>
                                </ErrorInfo>
                              </Output>
                            </UnitTestResult>
                            <UnitTestResult testId="3" testName="Skip_Case" outcome="NotExecuted" duration="00:00:00.0000000" />
                          </Results>
                          <TestDefinitions>
                            <UnitTest id="1" name="Pass_Case"><TestMethod className="App.Tests.MathTests, App.Tests" name="Pass_Case" /></UnitTest>
                            <UnitTest id="2" name="Fail_Case"><TestMethod className="App.Tests.MathTests, App.Tests" name="Fail_Case" /></UnitTest>
                            <UnitTest id="3" name="Skip_Case"><TestMethod className="App.Tests.MathTests, App.Tests" name="Skip_Case" /></UnitTest>
                          </TestDefinitions>
                        </TestRun>
                        """;
                    File.WriteAllText(trxPath, trx, Utf8NoBom);
                    return Task.FromResult(new TestProcessResult(1, "Failed: 1", string.Empty, TimeSpan.FromMilliseconds(37)));
                }
                else
                {
                    var trx = """
                        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                          <Results>
                            <UnitTestResult testId="2" testName="Fail_Case" outcome="Passed" duration="00:00:00.0080000" />
                          </Results>
                          <TestDefinitions>
                            <UnitTest id="2" name="Fail_Case"><TestMethod className="App.Tests.MathTests, App.Tests" name="Fail_Case" /></UnitTest>
                          </TestDefinitions>
                        </TestRun>
                        """;
                    File.WriteAllText(trxPath, trx, Utf8NoBom);
                    return Task.FromResult(new TestProcessResult(0, "Passed: 1", string.Empty, TimeSpan.FromMilliseconds(8)));
                }
            });

            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            var result = await ui.PumpWhileWaitingAsync(host, shell.RunAllWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, runCount);
            Assert.Equal(3, result.Summary.Total);
            Assert.Equal(1, result.Summary.Passed);
            Assert.Equal(1, result.Summary.Failed);
            Assert.Equal(1, result.Summary.Skipped);
            Assert.Equal(1, shell.GetTestingActivityBadgeCountOnUi());
            Assert.Contains("Running App.Tests...", shell.RecentNativeTestOutput);

            var leafRows = host.FindAllBySlot("testing-node-row")
                .Where(static r => r.GetAttribute("data-test-kind") == "leaf")
                .ToList();

            var passRow = leafRows.Single(r => CollectText(r).Contains("Pass_Case", StringComparison.Ordinal));
            var failRow = leafRows.Single(r => CollectText(r).Contains("Fail_Case", StringComparison.Ordinal));
            var skipRow = leafRows.Single(r => CollectText(r).Contains("Skip_Case", StringComparison.Ordinal));

            Assert.Equal("Passed", passRow.GetAttribute("data-test-state"));
            Assert.Contains("12 ms", CollectText(passRow), StringComparison.Ordinal);
            Assert.Equal("Failed", failRow.GetAttribute("data-test-state"));
            Assert.Contains("25 ms", CollectText(failRow), StringComparison.Ordinal);
            Assert.Equal("Skipped", skipRow.GetAttribute("data-test-state"));

            // Even without explicit selection, failure panel automatically shows the first failed test + clickable stack frame!
            var failurePanel = Assert.Single(host.FindAllBySlot("testing-failure-panel"));
            Assert.Contains("Assert.Equal() Failure: Expected 42, Actual 0", CollectText(failurePanel), StringComparison.Ordinal);

            var stackFrameBtn = Assert.Single(host.FindAllBySlot("testing-stack-frame"));
            Assert.Equal("15", stackFrameBtn.GetAttribute("data-line-number"));
            Assert.Contains("MathTests.cs:15", CollectText(stackFrameBtn), StringComparison.Ordinal);

            // Clicking the stack frame opens MathTests.cs and jumps cursor directly to line 15!
            host.Click(stackFrameBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null
                && shell.ActiveDocument.Path.EndsWith("MathTests.cs", StringComparison.OrdinalIgnoreCase)
                && shell.ActiveTabState.Peek()?.CursorLine.Peek() == 15);

            // Re-running only failed tests targets only Fail_Case via --filter and updates summary to 2 passed, 0 failed.
            failOnNextRun = false;
            var rerunResult = await ui.PumpWhileWaitingAsync(host, shell.RunFailedWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, runCount);
            Assert.Contains("--filter", requests[1].Arguments);
            Assert.Equal(2, rerunResult.Summary.Passed);
            Assert.Equal(0, rerunResult.Summary.Failed);
            Assert.Equal(0, shell.GetTestingActivityBadgeCountOnUi());
            Assert.Empty(host.FindAllBySlot("testing-failure-panel"));

            // Re-running failed when 0 tests are failed updates status message without spawning a process.
            await ui.PumpWhileWaitingAsync(host, shell.RunFailedWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, runCount);
            Assert.Equal("当前没有失败的测试。", shell.TestingStatusMessage);

            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 3. Search Text & Status Filtering (All / Failed / Passed) + Ancestor Retention
    // -------------------------------------------------------------------------

    [Fact]
    public Task Filtering_BySearchTextAndStatusFilterKeepsMatchingAncestorsAndSupportsReset() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-filter-").FullName;

            WriteWorkspaceFile(wsDir, "web/package.json", """{"devDependencies":{"vitest":"^2.0.0"}}""");
            WriteWorkspaceFile(wsDir, "web/calc.test.ts", """
                describe('Calculator', () => {
                  it('alpha_passes', () => {});
                  it('beta_fails', () => {});
                  it('gamma_passes', () => {});
                });
                """);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);
            shell.TestProcessRunnerOverrideForTesting = new FakeTestProcessRunner((_, _, _) =>
                Task.FromResult(new TestProcessResult(
                    1,
                    " ✓ Calculator alpha_passes (4 ms)\n × Calculator beta_fails (11 ms)\n ✓ Calculator gamma_passes (6 ms)\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(21))));

            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RunAllWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            // Baseline: all 3 leaves visible.
            Assert.Equal(3, host.FindAllBySlot("testing-node-row").Count(static r => r.GetAttribute("data-test-kind") == "leaf"));

            // Filter by status "failed" via UI pill click -> only beta_fails leaf + its ancestor containers stay visible.
            var failedFilterBtn = Assert.Single(host.FindAllBySlot("testing-filter-failed"));
            host.Click(failedFilterBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("failed", shell.TestingStatusFilter);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("testing-filter-failed")).GetAttribute("data-active"));

            var failedVisibleRows = host.FindAllBySlot("testing-node-row");
            var failedVisibleLeaves = failedVisibleRows.Where(static r => r.GetAttribute("data-test-kind") == "leaf").ToList();
            Assert.Single(failedVisibleLeaves);
            Assert.Contains("beta_fails", CollectText(failedVisibleLeaves[0]), StringComparison.Ordinal);
            // Ancestor containers are retained!
            Assert.True(failedVisibleRows.Count > failedVisibleLeaves.Count);

            // Filter by status "passed" -> alpha_passes & gamma_passes visible.
            var passedFilterBtn = Assert.Single(host.FindAllBySlot("testing-filter-passed"));
            host.Click(passedFilterBtn);
            await ui.DrainUiAsync(host, shell);

            var passedVisibleLeaves = host.FindAllBySlot("testing-node-row")
                .Where(static r => r.GetAttribute("data-test-kind") == "leaf")
                .ToList();
            Assert.Equal(2, passedVisibleLeaves.Count);
            Assert.Contains(passedVisibleLeaves, r => CollectText(r).Contains("alpha_passes", StringComparison.Ordinal));
            Assert.Contains(passedVisibleLeaves, r => CollectText(r).Contains("gamma_passes", StringComparison.Ordinal));

            // Combine status filter ("passed") + search text ("gamma") -> only gamma_passes visible.
            shell.SetTestingFilterTextOnUi("gamma");
            await ui.DrainUiAsync(host, shell);

            var combinedLeaves = host.FindAllBySlot("testing-node-row")
                .Where(static r => r.GetAttribute("data-test-kind") == "leaf")
                .ToList();
            Assert.Single(combinedLeaves);
            Assert.Contains("gamma_passes", CollectText(combinedLeaves[0]), StringComparison.Ordinal);

            // Non-matching filter shows filtered empty state with one-click reset button.
            shell.SetTestingFilterTextOnUi("nonexistent_test_xyz");
            await ui.DrainUiAsync(host, shell);

            Assert.Single(host.FindAllBySlot("testing-filtered-empty"));
            var clearBtn = Assert.Single(host.FindAllBySlot("testing-clear-filter-btn"));
            host.Click(clearBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(string.Empty, shell.TestingFilterText);
            Assert.Equal("all", shell.TestingStatusFilter);
            Assert.Equal(3, host.FindAllBySlot("testing-node-row").Count(static r => r.GetAttribute("data-test-kind") == "leaf"));

            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 4. Unified Merge of Extension MainThreadTesting Controller + Native Tests
    // -------------------------------------------------------------------------

    [Fact]
    public Task UnifiedSnapshot_MergesNativeAndExtensionTestControllersAndRunsExtensionNode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-ext-").FullName;
            WriteWorkspaceFile(wsDir, "py/test_native.py", """
                def test_native_ok():
                    assert True
                """);
            var extSpecFile = WriteWorkspaceFile(wsDir, "ext/ext_suite.ts", """
                // line 1
                // line 2
                // line 3
                export function extFailSpec() { throw new Error('ext boom'); }
                """);

            var stubBridgePath = WriteStubTestingBridgeScript(wsDir, extSpecFile);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);
            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            Assert.Equal(1, shell.GetUnifiedTestSnapshotOnUi().Summary.Total);

            var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
            {
                BridgeScriptPath = stubBridgePath,
                WorkspaceFolder = wsDir,
                RequiredCapabilities = [ExtensionHostCapabilities.Testing],
            });

            try
            {
                shell.AttachExtensionTestingClientForTesting(client, client.Generation);
                var hostInfo = await ui.PumpWhileWaitingAsync(host, client.StartAsync());
                Assert.True(hostInfo.SupportsCapability(ExtensionHostCapabilities.Testing));

                await ui.WaitUntilAsync(host, () =>
                    shell.RegisteredExtensionTestControllers.Count == 1
                    && shell.GetExtensionTestItems("ext.vitest").Count == 3);
                await ui.DrainUiAsync(host, shell);

                var unifiedBeforeRun = shell.GetUnifiedTestSnapshotOnUi();
                Assert.Equal(2, unifiedBeforeRun.Roots.Count); // Python native root + Extension root
                Assert.Equal(3, unifiedBeforeRun.Summary.Total); // 1 native + 2 extension leaf tests

                var extRoot = unifiedBeforeRun.Roots.Single(static r => r.Framework == WorkspaceTestFramework.Extension);
                Assert.Equal("ext:ext.vitest", extRoot.Id);
                Assert.Equal("Extension Vitest", extRoot.Label);

                // Run the extension controller root via RunWorkspaceTestNodeAsync("ext:ext.vitest")
                await ui.PumpWhileWaitingAsync(host, shell.RunWorkspaceTestNodeAsync("ext:ext.vitest"));
                await ui.WaitUntilAsync(host, () =>
                {
                    var snap = shell.GetUnifiedTestSnapshotOnUi();
                    return snap.Summary.Passed == 1 && snap.Summary.Failed == 1;
                });
                await ui.DrainUiAsync(host, shell);

                var unifiedAfterRun = shell.GetUnifiedTestSnapshotOnUi();
                Assert.Equal(3, unifiedAfterRun.Summary.Total);
                Assert.Equal(1, unifiedAfterRun.Summary.Passed);
                Assert.Equal(1, unifiedAfterRun.Summary.Failed);
                Assert.Equal(1, shell.GetTestingActivityBadgeCountOnUi());

                // Verify extension node IDs preserve ext:<controllerId>:<itemId> and stack frames are parsed!
                var rows = host.FindAllBySlot("testing-node-row");
                var extFailRow = rows.Single(static r => r.GetAttribute("data-test-id") == "ext:ext.vitest:ext.vitest\0suite\0fail");
                Assert.Equal("Failed", extFailRow.GetAttribute("data-test-state"));
                Assert.Equal("Extension", extFailRow.GetAttribute("data-test-framework"));

                var failurePanel = Assert.Single(host.FindAllBySlot("testing-failure-panel"));
                Assert.Contains("ext boom", CollectText(failurePanel), StringComparison.Ordinal);

                var stackFrameBtn = Assert.Single(host.FindAllBySlot("testing-stack-frame"));
                Assert.Equal("4", stackFrameBtn.GetAttribute("data-line-number"));
                host.Click(stackFrameBtn);
                await ui.WaitUntilAsync(host, () =>
                    shell.ActiveDocument is not null
                    && shell.ActiveDocument.Path.EndsWith("ext_suite.ts", StringComparison.OrdinalIgnoreCase)
                    && shell.ActiveTabState.Peek()?.CursorLine.Peek() == 4);

                await ui.PumpWhileWaitingAsync(host, client.ShutdownAsync());
                shell.ResetExtensionTestingForGenerationForTesting(client.Generation);
                await ui.WaitUntilAsync(host, () => shell.RegisteredExtensionTestControllers.Count == 0);
            }
            finally
            {
                await ui.PumpWhileWaitingAsync(host, client.DisposeAsync().AsTask());
                shell.DisposeTestingOnTeardown();
                await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
            }
        });

    // -------------------------------------------------------------------------
    // 5. Workspace Trust Fail-Closed Enforcement in Restricted Mode
    // -------------------------------------------------------------------------

    [Fact]
    public Task RestrictedMode_RefusesTestExecutionAndShowsTrustBannerAndPrompt() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-restricted-").FullName;
            WriteWorkspaceFile(wsDir, "py/test_secure.py", """
                def test_should_not_execute():
                    assert True
                """);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: false);
            var processExecutions = 0;
            shell.TestProcessRunnerOverrideForTesting = new FakeTestProcessRunner((_, _, _) =>
            {
                Interlocked.Increment(ref processExecutions);
                return Task.FromResult(new TestProcessResult(0, string.Empty, string.Empty, TimeSpan.Zero));
            });

            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsWorkspaceTrusted);

            // Discovery is safe static file scanning and works in Restricted Mode.
            var discovered = await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, discovered.Summary.Total);

            // TestingView renders the Restricted Mode inline trust button.
            Assert.Single(host.FindAllBySlot("testing-restricted-banner"));
            var trustBtn = Assert.Single(host.FindAllBySlot("testing-trust-workspace-btn"));
            Assert.Contains("信任工作区", CollectText(trustBtn), StringComparison.Ordinal);

            // Direct execution APIs fail closed and NEVER launch any process.
            await ui.PumpWhileWaitingAsync(host, shell.RunAllWorkspaceTestsAsync());
            await ui.PumpWhileWaitingAsync(host, shell.RunFailedWorkspaceTestsAsync());
            var leafId = CollectLeaves(discovered).Single().Id;
            await ui.PumpWhileWaitingAsync(host, shell.RunWorkspaceTestNodeAsync(leafId));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(0, Volatile.Read(ref processExecutions));
            Assert.Equal(shell.L("testing.status.restricted"), shell.TestingStatusMessage);
            Assert.False(shell.IsTestingRunning);

            // Clicking the toolbar Run All button in Restricted Mode opens the Workspace Trust prompt!
            var runAllBtn = Assert.Single(host.FindAllBySlot("testing-run-all-btn"));
            host.Click(runAllBtn);
            await ui.WaitUntilAsync(host, () => shell.IsWorkspaceTrustPromptOpenOnUi);
            Assert.Equal(0, Volatile.Read(ref processExecutions));

            shell.DismissWorkspaceTrustPromptOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsWorkspaceTrustPromptOpenOnUi);
            Assert.Equal(0, Volatile.Read(ref processExecutions));

            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 6. Clean Cancellation & Teardown (DisposeTestingOnTeardown + 0 Leaked Processes)
    // -------------------------------------------------------------------------

    [Fact]
    public Task DisposeTestingOnTeardown_CancelsInFlightRunCleanlyWithZeroLeakedProcesses() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-teardown-").FullName;
            WriteWorkspaceFile(wsDir, "py/test_long.py", """
                def test_long_running():
                    assert True
                """);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);

            var runStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            shell.TestProcessRunnerOverrideForTesting = new FakeTestProcessRunner(async (_, _, ct) =>
            {
                runStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    return new TestProcessResult(0, string.Empty, string.Empty, TimeSpan.FromSeconds(30));
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult();
                    return new TestProcessResult(-1, string.Empty, "Cancelled", TimeSpan.FromMilliseconds(5), Cancelled: true);
                }
            });

            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            var inFlightRun = shell.RunAllWorkspaceTestsAsync();
            await ui.PumpWhileWaitingAsync(host, runStarted.Task);
            await ui.WaitUntilAsync(host, () => shell.IsTestingRunning && host.FindAllBySlot("testing-stop-btn").Count == 1);

            // Calling DisposeTestingOnTeardown cancels the active run token immediately and idempotently.
            shell.DisposeTestingOnTeardown();
            shell.DisposeTestingOnTeardown();

            await ui.PumpWhileWaitingAsync(host, cancellationObserved.Task, TimeSpan.FromSeconds(5));
            await ui.PumpWhileWaitingAsync(host, inFlightRun, TimeSpan.FromSeconds(5));
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 7. Theme Awareness Across Built-In Dark, Light, and High Contrast Themes
    // -------------------------------------------------------------------------

    [Fact]
    public Task TestingView_AdaptsLiveAcrossDarkLightAndHighContrastThemes() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-test-themes-").FullName;
            WriteWorkspaceFile(wsDir, "py/test_theme.py", "def test_color(): pass\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, isTrusted: true);
            host.Mount(new TestingViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.RefreshWorkspaceTestsAsync());
            await ui.DrainUiAsync(host, shell);

            string[] themeIds = ["Default Dark Modern", "One Dark Pro", "Default Light Modern", "Default High Contrast"];
            foreach (var themeId in themeIds)
            {
                shell.SetTransientPreviewColorThemeOnUi(themeId);
                await ui.DrainUiAsync(host, shell);

                var viewEl = Assert.Single(host.FindAllBySlot("testing-view"));
                Assert.Equal(themeId, viewEl.GetAttribute("data-theme-id"));
            }

            shell.ClearTransientPreviewColorThemeOnUi();
            shell.DisposeTestingOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // =========================================================================
    // Test Infrastructure & Helpers
    // =========================================================================

    private sealed partial class TestingViewHostHarness(Workbench shell) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "width:100%;height:100%;display:flex;flex-direction:row;overflow:hidden;",
                Children =
                [
                    new Div
                    {
                        Style = "width:340px;height:100%;flex-shrink:0;display:flex;flex-direction:column;overflow:hidden;",
                        Children = [shell.BuildTestingViewOnUi()],
                    },
                    new Div
                    {
                        Style = "flex:1;min-width:0;height:100%;display:flex;flex-direction:column;overflow:hidden;",
                        Children = [shell],
                    },
                ],
            };
    }

    private sealed class FakeTestProcessRunner(
        Func<TestProcessRequest, Action<string>?, CancellationToken, Task<TestProcessResult>> handler)
        : ITestProcessRunner
    {
        public Task<TestProcessResult> RunAsync(
            TestProcessRequest request,
            Action<string>? onOutputLine,
            CancellationToken ct) =>
            handler(request, onOutputLine, ct);
    }

    private static string WriteStubTestingBridgeScript(string directory, string extSpecFilePath)
    {
        var specUri = new Uri(Path.GetFullPath(extSpecFilePath)).AbsoluteUri;
        var escapedSpecPath = extSpecFilePath.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var escapedSpecUri = specUri.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

        var script = $$"""
            import readline from 'node:readline';

            const SPEC_URI = '{{escapedSpecUri}}';
            const SPEC_PATH = '{{escapedSpecPath}}';
            let activeGen = 1;

            function send(obj) {
              process.stdout.write(JSON.stringify(obj) + '\n');
            }

            function emitEvent(event, params) {
              send({ kind: 'event', generation: activeGen, event, params });
            }

            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const req = JSON.parse(line);
              if (req.method === 'initialize') {
                activeGen = req.params?.generation ?? 1;
                const reqCaps = Array.isArray(req.params?.requiredCapabilities) ? req.params.requiredCapabilities : [];
                const caps = Array.from(new Set([...reqCaps, 'testing']));
                send({
                  kind: 'response',
                  generation: activeGen,
                  id: req.id,
                  ok: true,
                  result: {
                    protocolVersion: req.params?.clientProtocolVersion ?? 2,
                    generation: activeGen,
                    hostPid: process.pid,
                    bridgePid: process.pid,
                    commit: 'stub-wave29',
                    version: '1.0.0',
                    nodeVersion: process.version,
                    nodeModulesAbi: '127',
                    proxyIdentifierCount: 1,
                    observedMainThreadCalls: [],
                    unsupportedMainThreadCalls: [],
                    capabilities: caps,
                  },
                });

                emitEvent('testControllerRegistered', {
                  controllerId: 'ext.vitest',
                  label: 'Extension Vitest',
                  canRefresh: true,
                });
                emitEvent('testProfilePublished', {
                  controllerId: 'ext.vitest',
                  profileId: 1,
                  label: 'Run Extension Tests',
                  kind: 1,
                  isDefault: true,
                });
                emitEvent('testItemsChanged', {
                  controllerId: 'ext.vitest',
                  addedOrUpdated: [
                    {
                      id: 'ext.vitest\u0000suite',
                      localId: 'suite',
                      label: 'ExtSuite',
                      parentId: 'ext.vitest',
                      uri: SPEC_URI,
                      range: { startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 1 },
                    },
                    {
                      id: 'ext.vitest\u0000suite\u0000pass',
                      localId: 'pass',
                      label: 'ext passes',
                      parentId: 'ext.vitest\u0000suite',
                      uri: SPEC_URI,
                      range: { startLineNumber: 2, startColumn: 1, endLineNumber: 2, endColumn: 1 },
                    },
                    {
                      id: 'ext.vitest\u0000suite\u0000fail',
                      localId: 'fail',
                      label: 'ext fails',
                      parentId: 'ext.vitest\u0000suite',
                      uri: SPEC_URI,
                      range: { startLineNumber: 4, startColumn: 1, endLineNumber: 4, endColumn: 1 },
                    },
                  ],
                  removedIds: [],
                });
              } else if (req.method === 'runExtensionTests') {
                const controllerId = req.params?.controllerId ?? 'ext.vitest';
                const profileId = req.params?.profileId ?? 1;
                const runId = 'ext-run-1';
                emitEvent('testRunStarted', { runId, controllerId, profileId, includeIds: [], excludeIds: [] });
                emitEvent('testStateUpdated', {
                  runId,
                  taskId: 'task-1',
                  testId: 'ext.vitest\u0000suite\u0000pass',
                  state: 3,
                  duration: 7,
                });
                emitEvent('testStateUpdated', {
                  runId,
                  taskId: 'task-1',
                  testId: 'ext.vitest\u0000suite\u0000fail',
                  state: 4,
                  duration: 19,
                  message: `Error: ext boom\n    at Object.<anonymous> (${SPEC_PATH}:4:5)`,
                });
                emitEvent('testRunFinished', { runId, controllerId, errors: [] });
                send({
                  kind: 'response',
                  generation: activeGen,
                  id: req.id,
                  ok: true,
                  result: { runId, controllerId, profileId, errors: [] },
                });
              } else if (req.method === 'shutdown') {
                send({
                  kind: 'response',
                  generation: activeGen,
                  id: req.id,
                  ok: true,
                  result: {
                    extHostExitCode: 0,
                    extHostSignal: null,
                    observedMainThreadCalls: [],
                    unsupportedMainThreadCalls: [],
                  },
                });
                setImmediate(() => process.exit(0));
              }
            });
            """;

        var path = Path.Combine(directory, "stub-testing-bridge.mjs");
        File.WriteAllText(path, script, Utf8NoBom);
        return path;
    }

    private static List<WorkspaceTestNode> CollectLeaves(WorkspaceTestSnapshot snapshot)
    {
        List<WorkspaceTestNode> leaves = [];
        for (int i = 0; i < snapshot.Roots.Count; i++)
            Collect(snapshot.Roots[i], leaves);
        return leaves;

        static void Collect(WorkspaceTestNode node, List<WorkspaceTestNode> target)
        {
            if (!node.IsContainer)
            {
                target.Add(node);
                return;
            }
            for (int i = 0; i < node.Children.Count; i++)
                Collect(node.Children[i], target);
        }
    }

    private DirectoryInfo CreateTempDirectory(string prefix)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")));
        tempDirectories.Add(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    private Workbench CreateTestWorkbench(string initialPath, bool isTrusted, string? displayLocale = "zh-CN")
    {
        var profileDir = CreateTempDirectory("awacode-wave29-test-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            ProfileDirectory = profileDir,
            DisplayLocaleOverride = displayLocale,
        });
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
            Name = "Wave29TestingViewTests-UI",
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
                    throw new TimeoutException("Timed out waiting for async Workbench testing task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench testing task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            await task;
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
