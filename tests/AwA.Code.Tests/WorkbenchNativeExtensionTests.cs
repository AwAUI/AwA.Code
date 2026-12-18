using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using AwA.Arc.Tests;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Workbench-level native extension host: install → trust → eager activation → status bar / command routing → disable,
/// with the real hello-native sample process and no Node host.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchNativeExtensionTests : IDisposable
{
    private const string ExtensionId = "awacode-samples.hello-native";
    private const string StatusEntryId = ExtensionId + ".hello";

    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-native-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public WorkbenchNativeExtensionTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    [Fact]
    public void NativeExtensionActivatesOnStartupRoutesCommandsAndStopsOnDisable()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            // No Node host bundle: native extensions must not need it.
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNativeMainEntry);
            Assert.Empty(shell.RunningNativeExtensions);

            // Trust + enable reconciles the catalog, which starts onStartupFinished native extensions.
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.Any(static e => e.EntryId == StatusEntryId));
            WaitUntil(host, () => shell.ExtensionOutputChannels.Values.Any(static c => c.Label == "Hello Native"));

            var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
            var pidMatch = Regex.Match(log, @"\[native:awacode-samples\.hello-native\] Native extension host started \(generation=#\d+, pid=(\d+)");
            Assert.True(pidMatch.Success, log);
            int pid = int.Parse(pidMatch.Groups[1].Value);

            // Contributed commands are routed to the native host; the Node host never starts.
            var result = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo", [7, "seven"]));
            Assert.Equal(7, result.Result.GetProperty("args")[0].GetInt32());
            Assert.Equal("onStartupFinished", result.Result.GetProperty("activationReason").GetString());
            Assert.False(shell.IsExtensionHostRunning);

            // Disabling stops the process and removes everything it contributed.
            var disabled = RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId));
            Assert.True(disabled.Succeeded, disabled.FailureMessage);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.All(static e => e.EntryId != StatusEntryId));
            NativeExtensionHostTests.AssertProcessExited(pid);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }

        Assert.Empty(shell.RunningNativeExtensions);
    }

    [Fact]
    public void WindowTeardownStopsRunningNativeHostProcess()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-teardown");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile-teardown"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        int pid;
        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
            pid = int.Parse(Regex.Match(log, @"Native extension host started \(generation=#\d+, pid=(\d+)").Groups[1].Value);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }

        NativeExtensionHostTests.AssertProcessExited(pid);
    }

    [Fact]
    public void NativeHostsDisabledSettingKeepsDualEntryExtensionInNodeHost()
    {
        var vsix = CreateSampleVsix(withNodeMain: true);
        var workspace = tempRoot.CreateSubdirectory("workspace-dual");
        var settingsDir = tempRoot.CreateSubdirectory("profile-dual");
        File.WriteAllText(Path.Combine(settingsDir.FullName, "settings.json"), "{ \"extensions.native.enabled\": false }");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = settingsDir.FullName,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNodeMainEntry);
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);

            // With native hosts disabled the dual-entry extension belongs to the Node host, so nothing native starts
            // and executing its command goes to the (missing) Node host bundle instead.
            DrainUi(host, shell);
            Assert.Empty(shell.RunningNativeExtensions);
            Assert.ThrowsAny<Exception>(() => RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo")));
            Assert.Empty(shell.RunningNativeExtensions);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    private string CreateSampleVsix(bool withNodeMain = false)
    {
        var sample = NativeExtensionHostTests.LocateSampleBuild();
        var packageJson = File.ReadAllText(Path.Combine(sample.ExtensionDirectory, "package.json"));
        if (withNodeMain)
            packageJson = packageJson.Replace("\"activationEvents\"", "\"main\": \"./extension.cjs\",\n  \"activationEvents\"", StringComparison.Ordinal);

        var path = Path.Combine(tempRoot.FullName, withNodeMain ? "hello-native-dual.vsix" : "hello-native.vsix");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", packageJson);
            if (withNodeMain)
                VsixTestWorkspace.WriteTextEntry(zip, "extension/extension.cjs", "exports.activate = () => {};\n");

            // Framework-dependent build output (apphost + managed assemblies) stands in for the NativeAOT binary.
            foreach (var file in Directory.EnumerateFiles(sample.OutputDirectory))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".pdb", StringComparison.Ordinal))
                    continue;
                VsixTestWorkspace.WriteBinaryEntry(zip, "extension/dist/" + name, File.ReadAllBytes(file));
            }
        }
        return path;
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

    private void WaitUntil(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition timed out.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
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
