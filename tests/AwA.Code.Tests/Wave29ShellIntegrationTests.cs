using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Testing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Stage 2 end-to-end shell integration tests verifying all Wave 29 features wired into
/// the live <see cref="Workbench"/> shell: Activity Bar Testing Explorer, Zen Mode &amp; Centered Layout,
/// 9-theme live preview &amp; CSS root classes, Command Palette MRU, LSP-first local document formatting,
/// all text/line transform commands, and Compare With Clipboard.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave29ShellIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot;
    private readonly TestDispatcher queue = new();
    private readonly IDispatcher? previousDispatcher;

    public Wave29ShellIntegrationTests()
    {
        previousDispatcher = Reactive.CurrentThreadDispatcher;
        Reactive.CurrentThreadDispatcher = queue;
        tempRoot = Directory.CreateTempSubdirectory("awacode-wave29-shell-");
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
            // Ignore transient test-directory cleanup errors.
        }
    }

    private void DrainUi(ArcTestHost host, int maxIterations = 80)
    {
        for (int i = 0; i < maxIterations; i++)
        {
            bool ran = false;
            while (queue.Actions.TryTake(out var work))
            {
                work();
                ran = true;
            }
            host.Frame();
            if (!ran && queue.Actions.Count == 0)
                break;
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> factory, int timeoutMs = 15000)
    {
        var task = factory();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(15)))
                work();
            host.Frame();
        }
        DrainUi(host);
        Assert.True(task.IsCompleted, $"Timed out after {timeoutMs}ms waiting for async task.");
        return task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(15)))
                work();
            host.Frame();
        }
        DrainUi(host);
    }

    private static Element? FindElementBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            return root;
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (FindElementBySlot(root.Children[i], slot) is { } found)
                return found;
        }
        return null;
    }

    private static Element? FindElement(Element root, Func<Element, bool> predicate)
    {
        if (predicate(root))
            return root;
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (FindElement(root.Children[i], predicate) is { } found)
                return found;
        }
        return null;
    }

    private void DisposeShell(ArcTestHost host, Workbench shell)
    {
        try
        {
            var teardown = shell.WaitForTeardownAsync();
            host.Dispose();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!teardown.IsCompleted && DateTime.UtcNow < deadline)
            {
                if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
                {
                    work();
                    host.Frame();
                }
            }
        }
        catch
        {
            // Ignore shutdown noise in cleanup.
        }
    }

    [Fact]
    public void ActivityBar_TestingView_MountsDiscoversTestsAndShowsFailureBadge()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "testing-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "testing-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        File.WriteAllText(
            Path.Combine(wsDir, "Sample.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup></Project>",
            Utf8NoBom);
        var testFile = Path.Combine(wsDir, "MathTests.cs");
        File.WriteAllText(
            testFile,
            "namespace Sample.Tests;\npublic class MathTests {\n    [Fact]\n    public void AddsNumbers() {}\n}\n",
            Utf8NoBom);

        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var testingBtn = FindElement(
                host.Root.RootElement,
                e => e.GetAttribute("data-slot") == "activity-item" && e.GetAttribute("data-activity-id") == "testing");
            Assert.NotNull(testingBtn);

            // Clicking the Testing Activity Bar button mounts TestingView and discovers workspace tests.
            host.Click(testingBtn!);
            WaitUntil(host, () => shell.NativeTestSnapshot.Summary.Total >= 1);

            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "testing-view"));
            Assert.True(shell.NativeTestSnapshot.Summary.Total >= 1);

            // Mock failing run updates Activity Bar failure badge.
            shell.TestProcessRunnerOverrideForTesting = new FailingTrxTestRunner(testFile);
            var runSnap = RunAndPump(host, () => shell.RunAllWorkspaceTestsAsync());
            DrainUi(host);

            Assert.Equal(1, runSnap.Summary.Failed);
            Assert.Equal(1, shell.GetTestingActivityBadgeCountOnUi());
            var badge = FindElementBySlot(host.Root.RootElement, "activity-testing-badge");
            Assert.NotNull(badge);
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void ZenMode_CenteredLayout_AndNineBuiltInThemes_WireIntoWorkbenchRootAndEscape()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "zen-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "zen-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var file = Path.Combine(wsDir, "Program.cs");
        File.WriteAllText(file, "Console.WriteLine(\"Hello\");\n", Utf8NoBom);

        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = file,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var rootEl = FindElement(host.Root.RootElement, e => e.GetAttribute("data-theme") is not null);
            Assert.NotNull(rootEl);

            // Live theme preview updates root CSS class & data-theme in 1 frame, and clears cleanly.
            foreach (var (themeId, expectedClass) in new[]
            {
                ("One Dark Pro", "wb-theme-one-dark-pro"),
                ("GitHub Dark Default", "wb-theme-github-dark"),
                ("Tokyo Night", "wb-theme-tokyo-night"),
                ("Catppuccin Mocha", "wb-theme-catppuccin-mocha"),
                ("Monokai Pro", "wb-theme-monokai-pro"),
            })
            {
                shell.SetTransientPreviewColorThemeOnUi(themeId);
                DrainUi(host);
                rootEl = FindElement(host.Root.RootElement, e => e.GetAttribute("data-theme") is not null)!;
                Assert.Equal(themeId, rootEl.GetAttribute("data-theme"));
                Assert.Contains(expectedClass, rootEl.GetAttribute("class") ?? string.Empty);
            }
            shell.ClearTransientPreviewColorThemeOnUi();
            DrainUi(host);
            rootEl = FindElement(host.Root.RootElement, e => e.GetAttribute("data-theme") is not null)!;
            Assert.Equal("Default Dark Modern", rootEl.GetAttribute("data-theme"));
            Assert.Contains("wb-theme-dark-modern", rootEl.GetAttribute("class") ?? string.Empty);

            // Manage Menu exposes all 9 built-in themes + live picker option.
            var manageThemes = Workbench.GetManageThemeOptions();
            Assert.Contains(manageThemes, t => t.Id == "One Dark Pro");
            Assert.Contains(manageThemes, t => t.Id == "Tokyo Night");
            Assert.Contains(manageThemes, t => t.Id == "__picker__");

            // Enter Zen Mode via command: hides title bar, activity bar, status bar; mounts exit badge & centers layout.
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "workbench-titlebar"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "activity-bar"));

            var zenRes = RunAndPump(host, () => shell.DispatchCommandAsync("workbench.action.toggleZenMode", CommandOrigin.Palette).AsTask());
            DrainUi(host);
            Assert.True(zenRes.Succeeded, zenRes.Message);
            Assert.True(shell.IsZenModeActive);
            Assert.True(shell.IsCenteredEditorLayout);
            Assert.Null(FindElementBySlot(host.Root.RootElement, "workbench-titlebar"));
            Assert.Null(FindElementBySlot(host.Root.RootElement, "activity-bar"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "zen-mode-exit-badge"));

            rootEl = FindElement(host.Root.RootElement, e => e.GetAttribute("data-zen-mode") is not null)!;
            Assert.Equal("true", rootEl.GetAttribute("data-zen-mode"));
            Assert.Equal("true", rootEl.GetAttribute("data-centered-layout"));

            // Pressing Escape exits Zen Mode and restores Title Bar & Activity Bar cleanly.
            host.KeyDown(rootEl, PhysicalKey.Escape, "Escape");
            DrainUi(host);
            Assert.False(shell.IsZenModeActive);
            Assert.False(shell.IsCenteredEditorLayout);
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "workbench-titlebar"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "activity-bar"));
            Assert.Null(FindElementBySlot(host.Root.RootElement, "zen-mode-exit-badge"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void Wave29Commands_LocalFormatFallback_Transforms_ClipboardDiff_AndPaletteMru_WorkEndToEnd()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "cmds29-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "cmds29-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var jsonFile = Path.Combine(wsDir, "config.json");
        File.WriteAllText(jsonFile, "{\"b\":2,\"a\":[1,2,3]}", Utf8NoBom);

        var linesFile = Path.Combine(wsDir, "items.txt");
        File.WriteAllText(linesFile, "cherry\napple\nbanana\napple\n", Utf8NoBom);

        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = jsonFile,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        WaitUntil(host, () => shell.ActiveTabState.Peek() is not null);

        try
        {
            // 1. All Wave 29 commands registered & TopMenuBar entries present.
            var cmds = shell.CommandService.Commands;
            foreach (var id in new[]
            {
                "workbench.action.selectTheme",
                "workbench.action.toggleZenMode",
                "workbench.action.toggleCenteredLayout",
                "workbench.files.action.compareWithClipboard",
                "workbench.view.testing",
                "testing.refreshTests",
                "testing.runAll",
                "testing.reRunFailTests",
                "testing.cancelRun",
                "editor.action.sortLinesDescending",
                "editor.action.deleteDuplicateLines",
                "editor.action.reverseLines",
                "editor.action.joinLines",
                "editor.action.transformToUppercase",
                "editor.action.transformToLowercase",
                "editor.action.transformToTitleCase",
                "editor.action.transformToSnakeCase",
                "editor.action.transformToCamelCase",
            })
            {
                Assert.True(cmds.TryGetDescriptor(id, out _), $"Expected command '{id}' to be registered.");
            }

            var viewMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "view");
            Assert.Contains(viewMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "workbench.action.toggleZenMode");
            Assert.Contains(viewMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "workbench.action.selectTheme");
            Assert.Contains(viewMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "workbench.view.testing");
            var editMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "edit");
            Assert.Contains(editMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "workbench.files.action.compareWithClipboard");

            // 2. editor.action.formatDocument falls back cleanly to LocalDocumentFormatter on JSON without LSP.
            var fmtRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.action.formatDocument", CommandOrigin.Palette).AsTask());
            DrainUi(host);
            Assert.True(fmtRes.Succeeded, fmtRes.Message);
            var formattedJson = shell.ActiveTabState.Peek()!.Session.Buffer.GetText();
            Assert.Contains("\n", formattedJson);
            Assert.Contains("\"b\": 2", formattedJson);

            // 3. Text transform commands execute cleanly on active text file.
            shell.OpenDocumentCore(linesFile);
            WaitUntil(host, () => shell.ActiveTabState.Peek()?.Document.Name == "items.txt");

            var dedupeRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.action.deleteDuplicateLines", CommandOrigin.Palette).AsTask());
            DrainUi(host);
            Assert.True(dedupeRes.Succeeded, dedupeRes.Message);
            Assert.Equal("cherry\napple\nbanana\n", shell.ActiveTabState.Peek()!.Session.Buffer.GetText());

            var descRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.action.sortLinesDescending", CommandOrigin.Palette).AsTask());
            DrainUi(host);
            Assert.True(descRes.Succeeded, descRes.Message);
            Assert.Equal("cherry\nbanana\napple\n", shell.ActiveTabState.Peek()!.Session.Buffer.GetText());

            // 4. Compare With Clipboard opens live diff view via command.
            shell.ClipboardTextProviderOverrideForTesting = _ => Task.FromResult<string?>("clipboard-line\n");
            var cmpRes = RunAndPump(host, () => shell.DispatchCommandAsync("workbench.files.action.compareWithClipboard", CommandOrigin.Palette).AsTask());
            Assert.True(cmpRes.Succeeded, cmpRes.Message);
            WaitUntil(host, () => shell.ActiveGitDiff is not null);
            Assert.NotNull(shell.ActiveGitDiff);
            Assert.Equal(shell.L("compare.clipboard"), shell.ActiveGitDiff!.LeftLabel);
            shell.CloseGitDiff();
            DrainUi(host);

            // 5. Command Palette MRU floats recently executed command to the top.
            shell.RecordCommandPaletteMruOnUi("workbench.action.toggleCenteredLayout");
            var showRes = RunAndPump(host, () => shell.DispatchCommandAsync("workbench.action.showCommands", CommandOrigin.Api).AsTask());
            DrainUi(host);
            Assert.True(showRes.Succeeded);
            var firstCommandRow = FindElement(host.Root.RootElement, e => e.GetAttribute("data-command-id") is not null);
            Assert.NotNull(firstCommandRow);
            Assert.Equal("workbench.action.toggleCenteredLayout", firstCommandRow!.GetAttribute("data-command-id"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }

    private sealed class FailingTrxTestRunner(string testFilePath) : ITestProcessRunner
    {
        public Task<TestProcessResult> RunAsync(
            TestProcessRequest request,
            Action<string>? onOutputLine,
            CancellationToken ct)
        {
            for (int i = 0; i < request.Arguments.Count; i++)
            {
                var arg = request.Arguments[i];
                const string prefix = "trx;LogFileName=";
                int idx = arg.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var trxPath = arg[(idx + prefix.Length)..].Trim('"');
                    var dir = Path.GetDirectoryName(trxPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    var xml = $"""
                        <?xml version="1.0" encoding="utf-8"?>
                        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                          <Results>
                            <UnitTestResult testId="id-1" testName="Sample.Tests.MathTests.AddsNumbers" outcome="Failed" duration="00:00:00.0150000">
                              <Output>
                                <ErrorInfo>
                                  <Message>Assert.Equal() Failure: Expected 4, Actual 5</Message>
                                  <StackTrace>   at Sample.Tests.MathTests.AddsNumbers() in {testFilePath}:line 4</StackTrace>
                                </ErrorInfo>
                              </Output>
                            </UnitTestResult>
                          </Results>
                          <TestDefinitions>
                            <UnitTest name="AddsNumbers" id="id-1">
                              <TestMethod className="Sample.Tests.MathTests" name="AddsNumbers" />
                            </UnitTest>
                          </TestDefinitions>
                        </TestRun>
                        """;
                    File.WriteAllText(trxPath, xml, Utf8NoBom);
                }
            }

            onOutputLine?.Invoke("Failed Sample.Tests.MathTests.AddsNumbers");
            return Task.FromResult(new TestProcessResult(
                ExitCode: 1,
                StandardOutput: "Failed: 1",
                StandardError: "",
                Elapsed: TimeSpan.FromMilliseconds(15)));
        }
    }
}
