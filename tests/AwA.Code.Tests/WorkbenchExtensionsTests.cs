using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchExtensionsTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-ext-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchExtensionsTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void LocalVsixUiLifecycleEnforcesDefaultDisabledExplicitTrustDigestAndCommandDedup()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "sample.txt");
        File.WriteAllText(sampleFile, "a😀中\nline2\n");

        var vsixV1 = CreateSampleVsix("demo.v1.vsix", "awacode", "local-demo", "1.0.0", "awacode.demo.hello", "Demo: Hello v1", "module.exports = { activate() {} };");
        var vsixV2 = CreateSampleVsix("demo.v2.vsix", "awacode", "local-demo", "2.0.0", "awacode.demo.hello", "Demo: Hello v2", "module.exports = { activate() { /* v2 */ } };");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
        shell.SetOpenVsxClientForTesting(registry);
        host.Mount(shell);
        DrainUi(host, shell);

        // Open Extensions sidebar via activity rail.
        Click(host, shell, "扩展");

        // Install v1 via real B manager through Workbench -> installed disabled by default, untrusted, host NOT started.
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixV1));
        Assert.True(install.Succeeded, install.FailureMessage);
        Assert.NotNull(install.Extension);
        var extV1 = install.Extension!;
        Assert.False(extV1.IsEnabled);
        Assert.False(shell.IsExtensionTrusted(extV1.ExtensionId));
        Assert.False(shell.IsExtensionHostRunning);
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");

        // Click "信任并启用" in sidebar -> opens explicit Trust Confirmation Dialog showing SHA-256 and entry dir.
        Click(host, shell, $"信任并启用 {extV1.ExtensionId}");
        Assert.NotNull(FindByAriaLabel(host, "确认信任并启用"));
        Click(host, shell, "确认信任并启用");
        WaitUntil(host, () => shell.IsExtensionTrusted(extV1.ExtensionId) && shell.ExtensionCatalog.FindExtension(extV1.ExtensionId)?.IsEnabled == true);

        // Command appears in Command Palette deduplicated by stable ID; host still NOT started until first command execution.
        var cmdAfterEnable = Assert.Single(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");
        Assert.Equal("Demo: Hello v1", cmdAfterEnable.Label);
        Assert.Equal(extV1.ExtensionId, cmdAfterEnable.Owner);
        Assert.False(shell.IsExtensionHostRunning);

        // Disable via UI (Gear manage menu) -> command immediately removed.
        Click(host, shell, $"管理 {extV1.ExtensionId}");
        Click(host, shell, $"禁用 {extV1.ExtensionId}");
        WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extV1.ExtensionId)?.IsEnabled == false);
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");

        // Re-trust & enable before upgrade.
        Click(host, shell, $"信任并启用 {extV1.ExtensionId}");
        Click(host, shell, "确认信任并启用");
        WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extV1.ExtensionId)?.IsEnabled == true);

        // Upgrade to v2 -> SHA-256 and entry directory change, so v2 MUST NOT be trusted automatically!
        var upgrade = RunAndPump(host, () => shell.UpgradeExtensionAsync(extV1.ExtensionId, vsixV2));
        Assert.True(upgrade.Succeeded, upgrade.FailureMessage);
        Assert.Equal("2.0.0", upgrade.Extension!.Version);
        Assert.NotEqual(extV1.PackageSha256, upgrade.Extension.PackageSha256);
        Assert.False(shell.IsExtensionTrusted(extV1.ExtensionId));
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");

        // Executing an untrusted upgraded extension's command must be rejected without launching any host.
        Assert.Throws<InvalidOperationException>(() =>
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.demo.hello")));
        Assert.False(shell.IsExtensionHostRunning);

        // Rollback to v1 via UI (Gear manage menu) -> restores v1 (which matches the previously trusted SHA-256 + entry directory).
        Click(host, shell, $"管理 {extV1.ExtensionId}");
        Click(host, shell, $"回退 {extV1.ExtensionId}");
        WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extV1.ExtensionId)?.Version == "1.0.0");
        Assert.True(shell.IsExtensionTrusted(extV1.ExtensionId));
        Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");

        // Uninstall via UI (Gear manage menu) -> removed from catalog, trust revoked, command gone.
        Click(host, shell, $"管理 {extV1.ExtensionId}");
        Click(host, shell, $"卸载 {extV1.ExtensionId}");
        WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extV1.ExtensionId) is null);
        Assert.False(shell.IsExtensionTrusted(extV1.ExtensionId));
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.demo.hello");

        // Trust persistence stayed strictly inside isolated ProfileDir.
        Assert.True(File.Exists(Path.Combine(ProfileDir, "extension-trust.json")));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void MissingHostAndWorkspaceHostRejectionKeepEditorFullyFunctional()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "notes.txt");
        File.WriteAllText(sampleFile, "hello\n");

        // Place a decoy host bundle INSIDE the workspace to verify Workbench never auto-resolves from workspace.
        File.WriteAllText(Path.Combine(WorkspaceDir, "bridge.mjs"), "process.exit(99);");
        File.WriteAllText(Path.Combine(WorkspaceDir, "extHostProcess.mjs"), "process.exit(99);");

        var vsix = CreateSampleVsix("demo.missing.vsix", "awacode", "missing-host-test", "1.0.0", "awacode.missing.run", "Missing Host: Run", "module.exports = { activate() {} };");
        var missingHostDir = Path.Combine(tempRoot.FullName, "nonexistent-host-bundle");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = missingHostDir,
        });
        using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
        shell.SetOpenVsxClientForTesting(registry);
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);

        // First execution attempts to start host -> fails cleanly because bundle is missing.
        Assert.Throws<FileNotFoundException>(() =>
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.missing.run")));
        Assert.False(shell.IsExtensionHostRunning);

        // Editor remains completely intact: typing, undo, redo, save, and close all succeed!
        var editor = shell.ActiveEditor;
        Assert.NotNull(editor);
        editor.FocusEditor();
        host.TypeText("OK");
        Assert.Equal("OKhello\n", shell.ActiveDocument!.Text);
        Assert.True(shell.ActiveDocument.Dirty);
        Assert.True(editor.Undo());
        host.Frame();
        Assert.Equal("hello\n", shell.ActiveDocument.Text);
        Assert.True(editor.Redo());
        host.Frame();
        Assert.Equal("OKhello\n", shell.ActiveDocument.Text);

        Click(host, shell, "保存");
        Assert.Equal("OKhello\n", File.ReadAllText(sampleFile));
        Assert.False(shell.ActiveDocument.Dirty);
        Click(host, shell, "关闭 notes.txt");
        Assert.Equal(0, shell.TabCount);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void WorkbenchOptionsParsesIsolatedCliFlags()
    {
        var opts = WorkbenchOptions.FromArgs([
            "--profile", ProfileDir,
            "--ext-host-dir=/tmp/custom-host",
            "--view=extensions",
            "--no-ext-host",
            "--software",
            WorkspaceDir,
        ]);

        Assert.Equal(Path.GetFullPath(ProfileDir), opts.ProfileDirectory);
        Assert.Equal(Path.GetFullPath("/tmp/custom-host"), opts.ExtensionHostDirectory);
        Assert.Equal("extensions", opts.InitialSidebarView);
        Assert.True(opts.DisableExtensionHost);
        Assert.Equal(WorkspaceDir, opts.InitialPath);
    }

    [Fact]
    public void TrustDialogBindsDisplayedDigestAndDirectoryAndRejectsStaleConfirmationOrSwappedHash()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "trust.txt");
        File.WriteAllText(sampleFile, "hello\n");

        var vsixV1 = CreateSampleVsix("trust.v1.vsix", "awacode", "trust-race", "1.0.0", "awacode.trust.run", "Trust: Run v1", "module.exports = { activate() {} };");
        var vsixV2 = CreateSampleVsix("trust.v2.vsix", "awacode", "trust-race", "2.0.0", "awacode.trust.run", "Trust: Run v2", "module.exports = { activate() { /* v2 modified */ } };");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
        shell.SetOpenVsxClientForTesting(registry);
        host.Mount(shell);
        DrainUi(host, shell);

        Click(host, shell, "扩展");

        var installV1 = RunAndPump(host, () => shell.InstallVsixAsync(vsixV1));
        Assert.True(installV1.Succeeded, installV1.FailureMessage);
        var extV1 = installV1.Extension!;

        // Open Trust Dialog while v1 is displayed (captures v1 ID + SHA-256 + EntryDirectory).
        Click(host, shell, $"信任并启用 {extV1.ExtensionId}");
        Assert.NotNull(FindByAriaLabel(host, "确认信任并启用"));

        // Package changes to v2 (different SHA-256 & entry directory) BEFORE the user clicks confirm!
        var upgradedBeforeConfirm = RunAndPump(host, () => shell.UpgradeExtensionAsync(extV1.ExtensionId, vsixV2));
        Assert.True(upgradedBeforeConfirm.Succeeded, upgradedBeforeConfirm.FailureMessage);
        var extV2 = upgradedBeforeConfirm.Extension!;
        Assert.NotEqual(extV1.PackageSha256, extV2.PackageSha256);

        // Confirming the stale dialog bound to v1 MUST be rejected and prompt re-confirmation.
        Click(host, shell, "确认信任并启用");
        WaitUntil(host, () => shell.LastError is not null && shell.LastError.Contains("摘要已变更", StringComparison.Ordinal));
        Assert.False(shell.IsExtensionTrusted(extV1.ExtensionId));
        Assert.False(shell.ExtensionCatalog.FindExtension(extV1.ExtensionId)!.IsEnabled);

        // Direct API bound confirmation with stale digest or stale directory also rejects cleanly.
        var staleShaResult = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extV1.ExtensionId, extV1.PackageSha256, extV2.EntryDirectory));
        Assert.False(staleShaResult.Succeeded);
        Assert.Equal(VsixFailureCode.VsixManifestMismatch, staleShaResult.FailureCode);

        var staleDirResult = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extV1.ExtensionId, extV2.PackageSha256, extV1.EntryDirectory));
        Assert.False(staleDirResult.Succeeded);
        Assert.Equal(VsixFailureCode.VsixManifestMismatch, staleDirResult.FailureCode);
        Assert.False(shell.IsExtensionTrusted(extV1.ExtensionId));

        // Re-opening Trust Dialog now shows v2's digest/dir -> confirming trusts and enables v2.
        Click(host, shell, $"信任并启用 {extV2.ExtensionId}");
        Click(host, shell, "确认信任并启用");
        WaitUntil(host, () => shell.IsExtensionTrusted(extV2.ExtensionId) && shell.ExtensionCatalog.FindExtension(extV2.ExtensionId)?.IsEnabled == true);

        // Now install a v3 swap over enabled v2 -> new hash MUST NOT be trusted or executable!
        var vsixV3 = CreateSampleVsix("trust.v3.vsix", "awacode", "trust-race", "3.0.0", "awacode.trust.run", "Trust: Run v3", "module.exports = { activate() { /* v3 swapped */ } };");
        var swapped = RunAndPump(host, () => shell.UpgradeExtensionAsync(extV2.ExtensionId, vsixV3));
        Assert.True(swapped.Succeeded, swapped.FailureMessage);
        Assert.NotEqual(extV2.PackageSha256, swapped.Extension!.PackageSha256);
        Assert.False(shell.IsExtensionTrusted(extV2.ExtensionId));
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.trust.run");
        Assert.Throws<InvalidOperationException>(() =>
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.trust.run")));
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void RapidUiExtensionEnableDisableTransitionsClearBusyAtomicallyWithCatalogAndNeverDropClicks()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "rapid.txt");
        File.WriteAllText(sampleFile, "hello\n");

        var vsix = CreateSampleVsix("demo.rapid.vsix", "awacode", "rapid-toggle", "1.0.0", "awacode.rapid.run", "Rapid: Run", "module.exports = { activate() {} };");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
        shell.SetOpenVsxClientForTesting(registry);
        host.Mount(shell);
        DrainUi(host, shell);

        Click(host, shell, "扩展");

        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(install.Succeeded, install.FailureMessage);
        var extId = install.Extension!.ExtensionId;

        // Repeat 8 rapid Trust+Enable -> immediate Disable transitions without any sleep or extra drain,
        // asserting that IsExtensionBusy is ALREADY false the exact instant ExtensionCatalog updates.
        for (int round = 0; round < 8; round++)
        {
            Click(host, shell, $"信任并启用 {extId}");
            Click(host, shell, "确认信任并启用");
            WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extId)?.IsEnabled == true);
            Assert.False(shell.IsExtensionBusy);
            Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "awacode.rapid.run");

            // Immediately open manage menu & click "禁用" -> must NEVER be dropped by stale extensionBusy!
            Click(host, shell, $"管理 {extId}");
            Click(host, shell, $"禁用 {extId}");
            WaitUntil(host, () => shell.ExtensionCatalog.FindExtension(extId)?.IsEnabled == false);
            Assert.False(shell.IsExtensionBusy);
            Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.rapid.run");
        }

        Assert.False(shell.IsExtensionHostRunning);
        Assert.Empty(host.Diagnostics);
    }

    private string CreateSampleVsix(
        string fileName,
        string publisher,
        string name,
        string version,
        string commandId,
        string commandTitle,
        string entryJs)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = JsonSerializer.Serialize(new
        {
            name,
            publisher,
            version,
            displayName = $"{name} {version}",
            description = "Self-owned test VSIX for WorkbenchExtensionsTests",
            engines = new { vscode = "^1.150.0" },
            main = "./extension.cjs",
            contributes = new
            {
                commands = new[]
                {
                    new { command = commandId, title = commandTitle },
                },
            },
        });

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", entryJs);
        return vsixPath;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(50)))
            {
                action();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Async Workbench operation timed out.");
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
        return task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Condition timed out.");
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

    private static Element? FindByAriaLabel(ArcTestHost host, string label) =>
        host.FindAll(e => e.GetAttribute("aria-label") == label).LastOrDefault();

    private void Click(ArcTestHost host, Workbench shell, string label)
    {
        var target = FindByAriaLabel(host, label);
        Assert.NotNull(target);
        host.Click(target);
        DrainUi(host, shell);
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

// Local VSIX lifecycle tests must not pull a live marketplace page or remote icons.
internal sealed class EmptyRegistryHandler : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
        System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("""{"offset":0,"totalSize":0,"extensions":[]}""", System.Text.Encoding.UTF8, "application/json"),
        });
}
