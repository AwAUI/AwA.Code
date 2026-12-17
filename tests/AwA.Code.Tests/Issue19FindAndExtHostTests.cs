using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue19FindAndExtHostTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue19-fix-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public Issue19FindAndExtHostTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    [Fact]
    public void InFileFindAndReplace_InputBoxesDoNotCollapseToNarrowRect()
    {
        var workspace = tempRoot.CreateSubdirectory("find-workspace");
        var filePath = Path.Combine(workspace.FullName, "sample.cs");
        File.WriteAllText(
            filePath,
            "class Demo\n{\n    void Foo() {}\n    void FooBar() {}\n    void FooBaz() {}\n}\n",
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = filePath,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "find-profile"),
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            Assert.True(editor!.ShowFindReplace());
            host.Frame();

            var editorRoot = host.FindBySlot("arc-code-editor");
            Assert.NotNull(editorRoot);

            var inputWrappers = host.FindAll(e =>
                string.Equals(e.GetAttribute("data-slot"), "arc-input", StringComparison.Ordinal)
                && editorRoot!.IsInclusiveAncestorOf(e));
            Assert.Equal(2, inputWrappers.Count);

            foreach (var wrapper in inputWrappers)
            {
                var rect = wrapper.GetBoundingClientRect();
                Assert.True(rect.Width >= 180f,
                    $"In-file Find/Replace input collapsed: expected >= 180px (w-48 = 192px), got {rect.Width:F1}px");
                var inner = host.FindAll(e =>
                    string.Equals(e.GetAttribute("data-slot"), "arc-input-control", StringComparison.Ordinal)
                    && wrapper.IsInclusiveAncestorOf(e));
                var innerInput = Assert.Single(inner);
                var innerRect = innerInput.GetBoundingClientRect();
                Assert.True(innerRect.Width >= 140f,
                    $"Inner <input> collapsed: expected >= 140px, got {innerRect.Width:F1}px");
            }
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void ExtensionHostStartupFailure_LogsStderrToOutputChannel_AndWarningOpensOutput()
    {
        var realBundle = ExtensionLocalizationTests.LocateHost();
        var workspace = tempRoot.CreateSubdirectory("exthost-fail-workspace");
        var fakeBundleDir = tempRoot.CreateSubdirectory("fake-exthost-bundle");

        // Reuse the real bridge.mjs & node_modules, but replace extHostProcess.mjs with a script
        // that prints a diagnostic error to stderr and exits immediately with code 1.
        File.Copy(realBundle.BridgeScriptPath, Path.Combine(fakeBundleDir.FullName, "bridge.mjs"));
        File.WriteAllText(Path.Combine(fakeBundleDir.FullName, "package.json"), "{\"type\":\"module\"}\n", new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(fakeBundleDir.FullName, "extHostProcess.mjs"),
            "console.error('SIMULATED_EXTHOST_CRASH_DETAIL_ISSUE19');\nprocess.exit(1);\n",
            new UTF8Encoding(false));

        var vsixPath = Path.Combine(tempRoot.FullName, "sample.vsix");
        ExtensionLocalizationTests.WriteSampleVsix(vsixPath);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "exthost-fail-profile"),
            DisplayLocaleOverride = "zh-CN",
            DisableExtensionHost = false,
            ExtensionHostDirectory = fakeBundleDir.FullName,
            InitialSidebarView = "extensions",
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionLocalizationTests.ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);

            var ex = Assert.Throws<ExtensionHostBridgeException>(() =>
                RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("sample.localization.inspect")));
            Assert.Contains("code=1", ex.Message, StringComparison.Ordinal);
            Assert.Contains("SIMULATED_EXTHOST_CRASH_DETAIL_ISSUE19", ex.Message, StringComparison.Ordinal);

            DrainUi(host, shell);

            // The built-in Extension Host Output channel must record startup details + stderr + error.
            var outputLines = shell.GetOutputLines(Workbench.ExtensionHostOutputChannel);
            Assert.NotEmpty(outputLines);
            var joinedOutput = string.Join("\n", outputLines);
            Assert.Contains("Starting extension host", joinedOutput, StringComparison.Ordinal);
            Assert.Contains("SIMULATED_EXTHOST_CRASH_DETAIL_ISSUE19", joinedOutput, StringComparison.Ordinal);
            Assert.Contains("code=1", joinedOutput, StringComparison.Ordinal);

            // The Extensions sidebar warning banner must render and provide a one-click "View Output" button.
            var warningStrip = host.FindBySlot("extensions-host-error");
            Assert.NotNull(warningStrip);
            Assert.Contains("SIMULATED_EXTHOST_CRASH_DETAIL_ISSUE19", warningStrip!.GetAttribute("title") ?? "", StringComparison.Ordinal);

            var viewOutputBtn = host.FindBySlot("extensions-host-error-output-btn");
            Assert.NotNull(viewOutputBtn);
            host.Click(viewOutputBtn!);
            DrainUi(host, shell);

            Assert.Equal(Workbench.ExtensionHostOutputChannel, shell.ActiveOutputChannel);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.OutputBottomPanelTabId, shell.ActiveBottomPanelTab);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void BuiltExtHostBundle_AvoidsStaticNode22OnlyCompileCacheImports()
    {
        var realBundle = ExtensionLocalizationTests.LocateHost();
        var lines = File.ReadAllLines(realBundle.ExtHostScriptPath, Encoding.UTF8);

        foreach (var line in lines)
        {
            if (line.StartsWith("import ", StringComparison.Ordinal) &&
                line.Contains("\"node:module\"", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("enableCompileCache", line, StringComparison.Ordinal);
                Assert.DoesNotContain("flushCompileCache", line, StringComparison.Ordinal);
                Assert.DoesNotContain("getCompileCacheDir", line, StringComparison.Ordinal);
            }
        }

        Assert.Contains(lines, static l => l.Contains("_awaNodeModule.flushCompileCache", StringComparison.Ordinal));
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        for (int i = 0; i < 40; i++)
        {
            while (queue.Actions.TryTake(out var action))
            {
                action();
                host.Frame();
            }
            host.Frame();
            if (!shell.IsBusy && !shell.IsExtensionBusy && !host.Root.NeedsFrame)
                break;
            if (queue.Actions.TryTake(out var delayed, TimeSpan.FromMilliseconds(20)))
            {
                delayed();
                host.Frame();
            }
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
            else
            {
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        host.Frame();
        Assert.True(task.IsCompleted, "Timed out waiting for async workbench operation.");
        return task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}
