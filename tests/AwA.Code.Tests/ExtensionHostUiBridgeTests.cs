using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class ExtensionHostUiBridgeTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-exthost-uibridge-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public ExtensionHostUiBridgeTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    private static ExtensionHostBundleLocation RequireRealHost()
    {
        if (ExtensionHostLocator.TryLocate(out var bundle) && bundle is not null)
            return bundle;

        Assert.Fail(
            "Real Extension Host test was invoked, but no built Code OSS Extension Host bundle was found. " +
            "Build it with: node src/AwA.Code.ExtensionHost/build.mjs");
        throw new InvalidOperationException();
    }

    [Fact]
    public async Task VsixPackageInspectorParsesViewsContainersViewsAndLanguageServers()
    {
        var vsixPath = Path.Combine(tempRoot.FullName, "ui-contribs-1.0.0.vsix");
        const string packageJson = """
            {
              "publisher": "awacode",
              "name": "ui-contribs-test",
              "version": "1.0.0",
              "displayName": "UI Contribs Test",
              "engines": { "vscode": "^1.85.0" },
              "main": "./extension.cjs",
              "contributes": {
                "viewsContainers": {
                  "activitybar": [
                    { "id": "awa-custom-bar", "title": "AwA Bar", "icon": "media/bar.svg" }
                  ],
                  "panel": [
                    { "id": "awa-custom-panel", "title": "AwA Panel", "icon": { "light": "media/l.svg", "dark": "media/d.svg" } }
                  ]
                },
                "views": {
                  "explorer": [
                    { "id": "awa.explorerView", "name": "Explorer Tree", "contextualTitle": "Workspace Tree", "when": "workspaceFolderCount > 0" }
                  ],
                  "debug": [
                    { "id": "awa.debugView", "name": "Debug Insights" }
                  ],
                  "scm": [
                    { "id": "awa.scmView", "name": "SCM Extras" }
                  ],
                  "awa-custom-bar": [
                    { "id": "awa.customView", "name": "Custom Nodes", "when": "true" }
                  ]
                },
                "awacode": {
                  "languageServers": [
                    {
                      "id": "awa-roslyn",
                      "displayName": "Roslyn LSP",
                      "languageIds": ["csharp", "csx"],
                      "backend": "roslyn",
                      "command": "Microsoft.CodeAnalysis.LanguageServer",
                      "args": ["--stdio", "--logLevel=Information"]
                    }
                  ]
                }
              }
            }
            """;

        using (var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "extension/package.json", packageJson);
            WriteZipEntry(archive, "extension/extension.cjs", "module.exports = { activate() {}, deactivate() {} };");
        }

        using var manager = new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = Path.Combine(tempRoot.FullName, "inspect-profile-1"),
        });

        var inspection = await manager.InspectVsixAsync(vsixPath, CancellationToken.None);

        Assert.True(inspection.Succeeded, inspection.FailureMessage);
        Assert.Equal(VsixFailureCode.None, inspection.FailureCode);
        Assert.Null(inspection.FailureMessage);
        Assert.NotNull(inspection.Manifest);

        var manifest = inspection.Manifest!;
        Assert.Equal(2, manifest.ViewContainers.Count);
        var actContainer = Assert.Single(manifest.ViewContainers, c => c.Location == "activitybar");
        Assert.Equal("awa-custom-bar", actContainer.Id);
        Assert.Equal("AwA Bar", actContainer.Title);
        Assert.Equal("media/bar.svg", actContainer.IconPath);

        var panelContainer = Assert.Single(manifest.ViewContainers, c => c.Location == "panel");
        Assert.Equal("awa-custom-panel", panelContainer.Id);
        Assert.Equal("AwA Panel", panelContainer.Title);
        Assert.Equal("media/d.svg", panelContainer.IconPath);

        Assert.Equal(4, manifest.Views.Count);
        var explorerView = Assert.Single(manifest.Views, v => v.Id == "awa.explorerView");
        Assert.Equal("explorer", explorerView.Location);
        Assert.Equal("Explorer Tree", explorerView.Name);
        Assert.Equal("Workspace Tree", explorerView.ContextualTitle);
        Assert.Equal("workspaceFolderCount > 0", explorerView.When);

        Assert.Contains(manifest.Views, v => v.Location == "debug" && v.Id == "awa.debugView");
        Assert.Contains(manifest.Views, v => v.Location == "scm" && v.Id == "awa.scmView");
        Assert.Contains(manifest.Views, v => v.Location == "awa-custom-bar" && v.Id == "awa.customView");

        var ls = Assert.Single(manifest.LanguageServers);
        Assert.Equal("awa-roslyn", ls.Id);
        Assert.Equal("Roslyn LSP", ls.DisplayName);
        Assert.Equal(["csharp", "csx"], ls.LanguageIds);
        Assert.Equal("roslyn", ls.Backend);
        Assert.Equal("Microsoft.CodeAnalysis.LanguageServer", ls.Command);
        Assert.Equal(["--stdio", "--logLevel=Information"], ls.Args);

        // Also verify keyed object form (used by awacode.csharp VSIX manifests)
        var objVsixPath = Path.Combine(tempRoot.FullName, "ui-contribs-obj-1.0.0.vsix");
        const string objectFormJson = """
            {
              "publisher": "awacode",
              "name": "csharp-obj-test",
              "version": "1.0.0",
              "engines": { "vscode": "^1.85.0" },
              "main": "./extension.cjs",
              "contributes": {
                "awacode": {
                  "languageServers": {
                    "roslyn": {
                      "displayName": "C# Language Server (Roslyn)",
                      "languages": ["csharp"],
                      "executableHint": "Microsoft.CodeAnalysis.LanguageServer",
                      "args": ["--stdio"]
                    },
                    "csharp-ls": {
                      "displayName": "C# Language Server (csharp-ls)",
                      "languages": ["csharp"],
                      "executableHint": "csharp-ls",
                      "args": []
                    }
                  }
                }
              }
            }
            """;

        using (var archive = ZipFile.Open(objVsixPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "extension/package.json", objectFormJson);
            WriteZipEntry(archive, "extension/extension.cjs", "module.exports = { activate() {}, deactivate() {} };");
        }

        var objInspection = await manager.InspectVsixAsync(objVsixPath, CancellationToken.None);
        Assert.True(objInspection.Succeeded, objInspection.FailureMessage);
        Assert.NotNull(objInspection.Manifest);
        Assert.Equal(2, objInspection.Manifest!.LanguageServers.Count);
        var roslyn = Assert.Single(objInspection.Manifest.LanguageServers, s => s.Id == "roslyn");
        Assert.Equal(["csharp"], roslyn.LanguageIds);
        Assert.Equal("roslyn", roslyn.Backend);
        Assert.Equal("Microsoft.CodeAnalysis.LanguageServer", roslyn.Command);
        Assert.Equal(["--stdio"], roslyn.Args);
        Assert.Equal("C# Language Server (Roslyn)", roslyn.DisplayName);
    }

    [Fact]
    public async Task VsixPackageInspectorParsesAwaCodeCSharpArtifactIfPresent()
    {
        string[] candidates =
        [
            "/Users/token/code/AwA.Extensions/artifacts/awacode.csharp-0.2.0.vsix",
            "/Users/token/code/AwA.Extensions/artifacts/awacode.csharp-0.1.0.vsix",
        ];

        var vsixPath = candidates.FirstOrDefault(File.Exists);
        if (vsixPath is null)
            return;

        using var manager = new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = Path.Combine(tempRoot.FullName, "inspect-csharp"),
        });

        var inspection = await manager.InspectVsixAsync(vsixPath, CancellationToken.None);

        Assert.True(inspection.Succeeded, inspection.FailureMessage);
        Assert.Equal(VsixFailureCode.None, inspection.FailureCode);
        Assert.Null(inspection.FailureMessage);
        Assert.NotNull(inspection.Manifest);

        var manifest = inspection.Manifest!;
        Assert.Equal("awacode.csharp", manifest.ExtensionId);
        Assert.NotEmpty(manifest.LanguageServers);
        var roslyn = Assert.Single(manifest.LanguageServers, s => s.Id == "roslyn");
        Assert.Contains("csharp", roslyn.LanguageIds);
        Assert.Equal("Microsoft.CodeAnalysis.LanguageServer", roslyn.Command);
        Assert.Contains("--stdio", roslyn.Args);

        if (vsixPath.EndsWith("0.2.0.vsix", StringComparison.Ordinal))
        {
            Assert.Contains(manifest.ViewContainers, vc => vc.Location == "activitybar" && vc.Id == "awacode-csharp-testing");
            Assert.Contains(manifest.Views, v => v.Location == "explorer" && v.Id == "awacode.csharp.solutionExplorer");
            Assert.Contains(manifest.Views, v => v.Location == "awacode-csharp-testing" && v.Id == "awacode.csharp.testExplorer");
        }
    }

    [Fact]
    public async Task LegacyBridgeWithoutUiCapabilitiesFailsLoudlyForOutboundUiRpcs()
    {
        var scriptPath = Path.Combine(tempRoot.FullName, "legacy-no-ui.mjs");
        File.WriteAllText(scriptPath, """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', line => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({
                  kind: 'response', generation: msg.generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation: msg.generation,
                    capabilities: ['bidirectionalCallbacks','commandLifecycleEvents','documentsAndEditorsDelta','reverseWorkspaceEdit','reverseTextEditorEdit','showTextDocument','requestCancellation'],
                    hostPid: process.pid, bridgePid: process.pid, commit: 'test', version: '1.150.0',
                    nodeVersion: process.version, nodeModulesAbi: process.versions.modules, proxyIdentifierCount: 1,
                    observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                }) + '\n');
              } else if (msg.method === 'shutdown') {
                process.stdout.write(JSON.stringify({ kind: 'response', generation: msg.generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } }) + '\n');
                process.exit(0);
              }
            });
            """);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = scriptPath,
            ExtensionPaths = [],
        });

        var info = await client.StartAsync();
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.StatusBar));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.TreeViews));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.Messages));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.Progress));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.OutputChannels));

        var tvEx = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.GetTreeViewChildrenAsync("test.view"));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", tvEx.ErrorCode);

        var progEx = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.CancelProgressAsync(1));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", progEx.ErrorCode);
    }

    [RealExtensionHostFact]
    public async Task RealHostExtensionHostClientUiBridgeFullEndToEnd()
    {
        var bundle = RequireRealHost();
        var extDir = CreateInlineUiTestExtension(Path.Combine(tempRoot.FullName, "inline-ui-ext"));
        var dataDir = Path.Combine(tempRoot.FullName, "host-data-client");

        var statusBarChanges = new ConcurrentQueue<ExtensionStatusBarEntry>();
        var statusBarDisposes = new ConcurrentQueue<string>();
        var treeRegistrations = new ConcurrentQueue<ExtensionTreeViewRegistration>();
        var treeMetadataUpdates = new ConcurrentQueue<ExtensionTreeViewRegistration>();
        var treeRefreshes = new ConcurrentQueue<ExtensionTreeViewRefreshEvent>();
        var treeDisposes = new ConcurrentQueue<string>();
        var progressUpdates = new ConcurrentQueue<ExtensionProgressUpdate>();
        var outputUpdates = new ConcurrentQueue<ExtensionOutputChannelUpdate>();
        var receivedMessages = new ConcurrentQueue<ExtensionMessageRequest>();

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            WorkspaceFolder = tempRoot.FullName,
            DataDirectory = dataDir,
            RequiredCapabilities =
            [
                .. ExtensionHostCapabilities.CoreV2,
                ExtensionHostCapabilities.StatusBar,
                ExtensionHostCapabilities.TreeViews,
                ExtensionHostCapabilities.Messages,
                ExtensionHostCapabilities.Progress,
                ExtensionHostCapabilities.OutputChannels,
            ],
        });

        client.StatusBarEntryChanged += e => statusBarChanges.Enqueue(e);
        client.StatusBarEntryDisposed += id => statusBarDisposes.Enqueue(id);
        client.TreeViewRegistered += r => treeRegistrations.Enqueue(r);
        client.TreeViewMetadataChanged += r => treeMetadataUpdates.Enqueue(r);
        client.TreeViewRefreshRequested += r => treeRefreshes.Enqueue(r);
        client.TreeViewDisposed += id => treeDisposes.Enqueue(id);
        client.ProgressUpdated += p => progressUpdates.Enqueue(p);
        client.OutputChannelUpdated += o => outputUpdates.Enqueue(o);

        var info = await client.StartAsync();
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.StatusBar));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.TreeViews));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.Messages));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.Progress));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.OutputChannels));

        // 1. StatusBar create, update, and dispose
        var sbCreate = await client.ExecuteCommandAsync("uiBridge.createStatusBar");
        var leftEntryId = sbCreate.Result.GetProperty("leftId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(leftEntryId));

        await WaitUntilAsync(() => statusBarChanges.Any(e => e.Text == "$(beaker) C# Ready"));
        var leftEntry = statusBarChanges.Last(e => e.Text == "$(beaker) C# Ready");
        Assert.Equal(ExtensionStatusBarAlignment.Left, leftEntry.Alignment);
        Assert.Equal(200, leftEntry.Priority);
        Assert.Equal("Tooltip for AwA", leftEntry.Tooltip);
        Assert.Equal("uiBridge.ping", leftEntry.CommandId);
        Assert.Equal("statusBarItem.warningBackground", leftEntry.BackgroundColor);

        await client.ExecuteCommandAsync("uiBridge.disposeStatusBar");
        await WaitUntilAsync(() => statusBarDisposes.Any(id => id == leftEntry.EntryId));

        // 2. TreeView register, metadata, lazy root + children fetch, command args, refresh, dispose
        await client.ExecuteCommandAsync("uiBridge.registerTree");
        await WaitUntilAsync(() => treeRegistrations.Any(r => r.TreeViewId == "uiBridge.tree"));
        var treeReg = treeRegistrations.Last(r => r.TreeViewId == "uiBridge.tree");
        Assert.True(treeReg.ShowCollapseAll);
        Assert.True(treeReg.CanSelectMany);

        await WaitUntilAsync(() => treeMetadataUpdates.Any(r => r.TreeViewId == "uiBridge.tree" && r.BadgeValue == 3));
        var metaReg = treeMetadataUpdates.Last(r => r.TreeViewId == "uiBridge.tree" && r.BadgeValue == 3);
        Assert.Equal("AwA Solution", metaReg.Title);
        Assert.Equal("2 projects", metaReg.Description);
        Assert.Equal("Loaded", metaReg.Message);
        Assert.Equal("3 items", metaReg.BadgeTooltip);

        var roots = await client.GetTreeViewChildrenAsync("uiBridge.tree", null);
        Assert.Equal(2, roots.Count);
        var rootNode = Assert.Single(roots, n => n.Label == "App.csproj");
        Assert.Null(rootNode.ParentHandle);
        Assert.Equal(1, rootNode.CollapsibleState); // Collapsed
        Assert.Equal("net11.0", rootNode.Description);
        Assert.Equal("Project node", rootNode.Tooltip);
        Assert.Equal("project", rootNode.ContextValue);
        Assert.Equal("symbol-class", rootNode.IconId);
        Assert.False(string.IsNullOrWhiteSpace(rootNode.ResourceUri));

        var children = await client.GetTreeViewChildrenAsync("uiBridge.tree", rootNode.Handle);
        var childNode = Assert.Single(children);
        Assert.Equal("Program.cs", childNode.Label);
        Assert.Equal(rootNode.Handle, childNode.ParentHandle);
        Assert.Equal(0, childNode.CollapsibleState); // None
        Assert.False(string.IsNullOrWhiteSpace(childNode.CommandId));
        Assert.Equal("Open Program", childNode.CommandTitle);
        Assert.False(string.IsNullOrWhiteSpace(childNode.CommandArgumentsJson));

        // Execute the normalized tree item's command via ExecuteCommandAsync using CommandArgumentsJson
        using var argsDoc = JsonDocument.Parse(childNode.CommandArgumentsJson!);
        var cmdArgs = argsDoc.RootElement.EnumerateArray().Select(static el => (object?)el.Clone()).ToArray();
        var cmdRes = await client.ExecuteCommandAsync(childNode.CommandId!, cmdArgs);
        Assert.Equal("Program.cs", cmdRes.Result.GetString());

        await client.ExecuteCommandAsync("uiBridge.refreshTree");
        await WaitUntilAsync(() => treeRefreshes.Any(r => r.TreeViewId == "uiBridge.tree"));

        await client.ExecuteCommandAsync("uiBridge.disposeTree");
        await WaitUntilAsync(() => treeDisposes.Any(id => id == "uiBridge.tree"));

        // 3. MessageService: showInformationMessage returns clicked action string; unset handler returns undefined
        client.MessageRequestHandler = (req, _) =>
        {
            receivedMessages.Enqueue(req);
            var install = req.Actions.FirstOrDefault(a => a.Title == "Install");
            return Task.FromResult<int?>(install?.Handle);
        };
        var msgRes = await client.ExecuteCommandAsync("uiBridge.showInfoMessage");
        Assert.Equal("Install", msgRes.Result.GetString());
        var capturedMsg = Assert.Single(receivedMessages);
        Assert.Equal(ExtensionMessageSeverity.Info, capturedMsg.Severity);
        Assert.Equal("msg", capturedMsg.Message);
        Assert.Equal(2, capturedMsg.Actions.Count);
        Assert.Equal("Install", capturedMsg.Actions[0].Title);
        Assert.Equal("Cancel", capturedMsg.Actions[1].Title);

        // No handler -> returns undefined cleanly (no error)
        client.MessageRequestHandler = null;
        var dismissedRes = await client.ExecuteCommandAsync("uiBridge.showInfoMessage");
        Assert.True(dismissedRes.Result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null);

        // 4. Progress: start -> report -> end, AND cancellation via CancelProgressAsync
        var progRes = await client.ExecuteCommandAsync("uiBridge.runProgress");
        Assert.Equal("done", progRes.Result.GetString());
        await WaitUntilAsync(() => progressUpdates.Any(p => p.Title == "Restoring packages" && p.Completed));
        var restoreEvents = progressUpdates.Where(p => p.Title == "Restoring packages").ToArray();
        Assert.Contains(restoreEvents, p => !p.Completed && p.Location == "notification" && p.Cancellable && p.Message is null);
        Assert.Contains(restoreEvents, p => !p.Completed && p.Message == "Step 1" && p.Increment == 40);
        Assert.Contains(restoreEvents, p => p.Completed);

        var cancelTask = client.ExecuteCommandAsync("uiBridge.runCancellableProgress");
        await WaitUntilAsync(() => progressUpdates.Any(p => p.Title == "Long Build" && !p.Completed));
        var buildProgress = progressUpdates.Last(p => p.Title == "Long Build" && !p.Completed);
        await client.CancelProgressAsync(buildProgress.Handle);
        var cancelRes = await cancelTask;
        Assert.True(cancelRes.Result.GetProperty("cancelled").GetBoolean());
        await WaitUntilAsync(() => progressUpdates.Any(p => p.Handle == buildProgress.Handle && p.Completed));

        // 5. OutputChannel: register -> appendLine -> clear -> appendLine -> dispose
        await client.ExecuteCommandAsync("uiBridge.runOutputChannel");
        await WaitUntilAsync(() => outputUpdates.Any(o => o.Label == "AwA Test" && o.Kind == "dispose"));
        var chEvents = outputUpdates.Where(o => o.Label == "AwA Test").ToArray();
        Assert.Contains(chEvents, o => o.Kind == "register");
        Assert.Contains(chEvents, o => o.Kind == "append" && o.Content is not null && o.Content.Contains("hello", StringComparison.Ordinal));
        Assert.Contains(chEvents, o => o.Kind == "clear");
        Assert.Contains(chEvents, o => o.Kind == "append" && o.Content is not null && o.Content.Contains("after-clear", StringComparison.Ordinal));
        Assert.Contains(chEvents, o => o.Kind == "dispose");

        var shutdown = await client.ShutdownAsync();
        Assert.Empty(shutdown.UnsupportedMainThreadCalls);
    }

    [RealExtensionHostFact]
    public void RealHostExtensionRuntimeReactiveUiContributionsAndRestartReset()
    {
        var bundle = RequireRealHost();
        var workspaceDir = Path.Combine(tempRoot.FullName, "rt-workspace");
        var profileDir = Path.Combine(tempRoot.FullName, "rt-profile");
        var vsixPath = Path.Combine(tempRoot.FullName, "ui-runtime-1.0.0.vsix");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(profileDir);

        CreateInlineUiTestVsix(vsixPath);

        using var host = new ArcTestHost(1280, 760);
        var wbOptions = new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
        };
        var shell = new Workbench(wbOptions);
        host.Mount(shell);
        DrainUi(host, shell);

        var manager = new LocalVsixExtensionManager(new VsixProfileOptions
        {
            ProfileDirectory = Path.Combine(tempRoot.FullName, "rt-isolated-profile"),
        });
        var trustStore = new ExtensionTrustStore(Path.Combine(tempRoot.FullName, "rt-isolated-profile"));
        var runtime = new ExtensionRuntime(shell, wbOptions, manager, trustStore, ownsManager: true);

        try
        {
            RunAndPump(host, () => runtime.InitializeAsync());
            var installed = RunAndPump(host, () => runtime.InstallLocalVsixAsync(vsixPath));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            var extId = installed.Extension!.ExtensionId;

            var trusted = RunAndPump(host, () => runtime.TrustAndEnableAsync(extId));
            Assert.True(trusted.Succeeded, trusted.FailureMessage);

            // 1. StatusBar reactive state (sorting: Left high priority -> Left low -> Right high -> Right low)
            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.createStatusBar"));
            WaitUiCondition(host, () => runtime.ExtensionStatusBarEntries.Peek().Count == 2);
            var sbItems = runtime.ExtensionStatusBarEntries.Peek();
            Assert.Equal(ExtensionStatusBarAlignment.Left, sbItems[0].Alignment);
            Assert.Equal("$(beaker) C# Ready", sbItems[0].Text);
            Assert.Equal("Tooltip for AwA", sbItems[0].Tooltip);
            Assert.Equal("uiBridge.ping", sbItems[0].CommandId);
            Assert.Equal(200, sbItems[0].Priority);
            Assert.Equal(ExtensionStatusBarAlignment.Right, sbItems[1].Alignment);
            Assert.Equal("Right Status", sbItems[1].Text);
            Assert.Equal(50, sbItems[1].Priority);

            // 2. TreeView reactive state + lazy GetTreeViewChildrenAsync + refresh revision bump
            long revBeforeTree = runtime.TreeViewRevision.Peek();
            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.registerTree"));
            WaitUiCondition(host, () => runtime.RegisteredTreeViews.Peek().Any(t => t.TreeViewId == "uiBridge.tree" && t.BadgeValue == 3));
            Assert.True(runtime.TreeViewRevision.Peek() > revBeforeTree);
            long treeVerAfterReg = runtime.GetTreeViewVersion("uiBridge.tree");
            Assert.True(treeVerAfterReg > 0);
            Assert.Equal(treeVerAfterReg, runtime.TreeViewVersions.Peek()["uiBridge.tree"]);

            var roots = RunAndPump(host, () => runtime.GetTreeViewChildrenAsync("uiBridge.tree", null));
            Assert.Equal(2, roots.Count);
            var appNode = Assert.Single(roots, n => n.Label == "App.csproj");
            var children = RunAndPump(host, () => runtime.GetTreeViewChildrenAsync("uiBridge.tree", appNode.Handle));
            Assert.Single(children, c => c.Label == "Program.cs");

            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.refreshTree"));
            WaitUiCondition(host, () => runtime.GetTreeViewVersion("uiBridge.tree") > treeVerAfterReg);

            // 3. MessagePresenter round-trip
            runtime.MessagePresenter = (req, _) =>
            {
                var action = req.Actions.FirstOrDefault(a => a.Title == "Install");
                return Task.FromResult<int?>(action?.Handle);
            };
            var msgResult = RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.showInfoMessage"));
            Assert.Equal("Install", msgResult.Result.GetString());

            // 4. ActiveExtensionProgress + CancelExtensionProgressAsync
            var progressLog = new ConcurrentQueue<ExtensionProgressUpdate>();
            runtime.ExtensionProgressUpdated += p => progressLog.Enqueue(p);
            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.runProgress"));
            WaitUiCondition(host, () => progressLog.Any(p => p.Title == "Restoring packages" && p.Completed));
            WaitUiCondition(host, () => runtime.ActiveExtensionProgress.Peek().Count == 0);

            var longTask = Task.Run(() => runtime.ExecuteExtensionCommandAsync("uiBridge.runCancellableProgress"));
            WaitUiCondition(host, () => runtime.ActiveExtensionProgress.Peek().Any(p => p.Title == "Long Build"));
            var activeBuild = Assert.Single(runtime.ActiveExtensionProgress.Peek(), p => p.Title == "Long Build");
            RunAndPump(host, async () =>
            {
                await runtime.CancelExtensionProgressAsync(activeBuild.Handle);
                return true;
            });
            var longRes = RunAndPump(host, () => longTask);
            Assert.True(longRes.Result.GetProperty("cancelled").GetBoolean());
            WaitUiCondition(host, () => runtime.ActiveExtensionProgress.Peek().Count == 0);

            // 5. ExtensionOutputChannels reactive state
            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.appendOutputPersistent"));
            WaitUiCondition(host, () =>
                runtime.ExtensionOutputChannels.Peek().Values.Any(c =>
                    c.Label == "AwA Test" && c.Content.Contains("hello", StringComparison.Ordinal)));
            var chSnap = Assert.Single(runtime.ExtensionOutputChannels.Peek().Values, c => c.Label == "AwA Test");
            Assert.Contains("hello", chSnap.Content, StringComparison.Ordinal);

            // 6. StopHostAsync cleanly resets ALL UI contribution state (zero stale items!)
            long gen1 = runtime.ActiveGeneration;
            Assert.True(gen1 > 0);
            RunAndPump(host, async () =>
            {
                await runtime.StopHostAsync("restart test");
                return true;
            });
            WaitUiCondition(host, () =>
                runtime.ExtensionStatusBarEntries.Peek().Count == 0 &&
                runtime.RegisteredTreeViews.Peek().Count == 0 &&
                runtime.ActiveExtensionProgress.Peek().Count == 0 &&
                runtime.ExtensionOutputChannels.Peek().Count == 0);
            Assert.Empty(runtime.TreeViewVersions.Peek());

            // 7. Restart host (generation 2) populates cleanly with zero stale items from gen1
            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("uiBridge.createStatusBar"));
            Assert.True(runtime.ActiveGeneration > gen1);
            WaitUiCondition(host, () => runtime.ExtensionStatusBarEntries.Peek().Count == 2);
            Assert.Empty(runtime.RegisteredTreeViews.Peek());
            Assert.Empty(runtime.ExtensionOutputChannels.Peek());
        }
        finally
        {
            RunAndPump(host, async () =>
            {
                await runtime.DisposeAsync();
                return true;
            });
        }
    }

    [RealExtensionHostFact]
    public async Task RealHostActivatesAwaCodeCSharpVsixUiContributionsIfPresent()
    {
        var vsixPath = "/Users/token/code/AwA.Extensions/artifacts/awacode.csharp-0.2.0.vsix";
        if (!File.Exists(vsixPath))
            return;

        var bundle = RequireRealHost();
        var extractRoot = Path.Combine(tempRoot.FullName, "csharp-ext");
        ZipFile.ExtractToDirectory(vsixPath, extractRoot);
        var extDir = Path.Combine(extractRoot, "extension");
        var dataDir = Path.Combine(tempRoot.FullName, "host-data-csharp");

        var workspaceDir = Path.Combine(tempRoot.FullName, "csharp-ws");
        Directory.CreateDirectory(workspaceDir);
        File.WriteAllText(Path.Combine(workspaceDir, "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"), "Console.WriteLine(\"Hello\");\n");

        var registeredTrees = new ConcurrentQueue<ExtensionTreeViewRegistration>();
        var statusBarItems = new ConcurrentQueue<ExtensionStatusBarEntry>();
        var outputChannels = new ConcurrentQueue<ExtensionOutputChannelUpdate>();

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            WorkspaceFolder = workspaceDir,
            DataDirectory = dataDir,
        });

        client.TreeViewRegistered += r => registeredTrees.Enqueue(r);
        client.StatusBarEntryChanged += e => statusBarItems.Enqueue(e);
        client.OutputChannelUpdated += o => outputChannels.Enqueue(o);
        client.MessageRequestHandler = (_, _) => Task.FromResult<int?>(null);

        await client.StartAsync();

        // Trigger activation via a lightweight command
        await client.ExecuteCommandAsync("awacode.csharp.solutionExplorer.refresh");

        await WaitUntilAsync(() => registeredTrees.Any(r => r.TreeViewId == "awacode.csharp.solutionExplorer"));
        var roots = await client.GetTreeViewChildrenAsync("awacode.csharp.solutionExplorer", null);
        Assert.NotNull(roots);

        await WaitUntilAsync(() => statusBarItems.Any(s => !string.IsNullOrWhiteSpace(s.Text)));
        await WaitUntilAsync(() => outputChannels.Any(o => o.Kind == "register"));

        await client.ShutdownAsync();
    }

    private static string CreateInlineUiTestExtension(string extDir)
    {
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "package.json"), BuildUiTestPackageJson(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(extDir, "extension.cjs"), BuildUiTestExtensionScript(), new UTF8Encoding(false));
        return extDir;
    }

    private static void CreateInlineUiTestVsix(string vsixPath)
    {
        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "extension/package.json", BuildUiTestPackageJson());
        WriteZipEntry(archive, "extension/extension.cjs", BuildUiTestExtensionScript());
    }

    private static string BuildUiTestPackageJson() => """
        {
          "publisher": "awacode",
          "name": "uibridge-e2e",
          "version": "1.0.0",
          "displayName": "AwA UI Bridge E2E",
          "engines": { "vscode": "^1.85.0" },
          "main": "./extension.cjs",
          "activationEvents": [
            "onCommand:uiBridge.ping",
            "onCommand:uiBridge.createStatusBar",
            "onCommand:uiBridge.disposeStatusBar",
            "onCommand:uiBridge.registerTree",
            "onCommand:uiBridge.refreshTree",
            "onCommand:uiBridge.disposeTree",
            "onCommand:uiBridge.showInfoMessage",
            "onCommand:uiBridge.runProgress",
            "onCommand:uiBridge.runCancellableProgress",
            "onCommand:uiBridge.runOutputChannel",
            "onCommand:uiBridge.appendOutputPersistent"
          ],
          "contributes": {
            "commands": [
              { "command": "uiBridge.ping", "title": "Ping" },
              { "command": "uiBridge.createStatusBar", "title": "Create StatusBar" },
              { "command": "uiBridge.disposeStatusBar", "title": "Dispose StatusBar" },
              { "command": "uiBridge.registerTree", "title": "Register Tree" },
              { "command": "uiBridge.refreshTree", "title": "Refresh Tree" },
              { "command": "uiBridge.disposeTree", "title": "Dispose Tree" },
              { "command": "uiBridge.showInfoMessage", "title": "Show Info Message" },
              { "command": "uiBridge.runProgress", "title": "Run Progress" },
              { "command": "uiBridge.runCancellableProgress", "title": "Run Cancellable Progress" },
              { "command": "uiBridge.runOutputChannel", "title": "Run Output Channel" },
              { "command": "uiBridge.appendOutputPersistent", "title": "Append Persistent Output" }
            ],
            "views": {
              "explorer": [
                { "id": "uiBridge.tree", "name": "UI Bridge Tree" }
              ]
            }
          }
        }
        """;

    private static string BuildUiTestExtensionScript() => """
        const vscode = require('vscode');

        function activate(context) {
          let leftStatus = null;
          let rightStatus = null;
          let treeView = null;
          let emitter = null;
          let persistentOutput = null;

          context.subscriptions.push(
            vscode.commands.registerCommand('uiBridge.ping', (arg) => arg ?? 'pong'),

            vscode.commands.registerCommand('uiBridge.createStatusBar', () => {
              leftStatus = vscode.window.createStatusBarItem('leftStatus', vscode.StatusBarAlignment.Left, 200);
              leftStatus.name = 'AwA Left';
              leftStatus.text = '$(beaker) C# Ready';
              leftStatus.tooltip = new vscode.MarkdownString('Tooltip for AwA');
              leftStatus.command = 'uiBridge.ping';
              leftStatus.backgroundColor = new vscode.ThemeColor('statusBarItem.warningBackground');
              leftStatus.show();

              rightStatus = vscode.window.createStatusBarItem('rightStatus', vscode.StatusBarAlignment.Right, 50);
              rightStatus.name = 'AwA Right';
              rightStatus.text = 'Right Status';
              rightStatus.tooltip = 'Right tooltip';
              rightStatus.show();

              context.subscriptions.push(leftStatus, rightStatus);
              return { leftId: leftStatus.id, rightId: rightStatus.id };
            }),

            vscode.commands.registerCommand('uiBridge.disposeStatusBar', () => {
              if (leftStatus) {
                leftStatus.dispose();
                leftStatus = null;
              }
              return true;
            }),

            vscode.commands.registerCommand('uiBridge.registerTree', () => {
              emitter = new vscode.EventEmitter();
              const rootA = { id: 'root-app', kind: 'project', label: 'App.csproj' };
              const rootB = { id: 'root-lib', kind: 'project', label: 'Lib.csproj' };
              const childA = { id: 'child-prog', kind: 'file', label: 'Program.cs' };

              const provider = {
                onDidChangeTreeData: emitter.event,
                getTreeItem(el) {
                  if (el.kind === 'project') {
                    const item = new vscode.TreeItem(
                      { label: el.label, highlights: [[0, 3]] },
                      vscode.TreeItemCollapsibleState.Collapsed
                    );
                    item.id = el.id;
                    item.description = 'net11.0';
                    item.tooltip = new vscode.MarkdownString('Project node');
                    item.contextValue = 'project';
                    item.iconPath = new vscode.ThemeIcon('symbol-class');
                    item.resourceUri = vscode.Uri.file('/workspace/' + el.label);
                    return item;
                  }
                  const item = new vscode.TreeItem(el.label, vscode.TreeItemCollapsibleState.None);
                  item.id = el.id;
                  item.iconPath = new vscode.ThemeIcon('file-code');
                  item.command = {
                    command: 'uiBridge.ping',
                    title: 'Open Program',
                    arguments: [el.label]
                  };
                  return item;
                },
                getChildren(el) {
                  if (!el) return [rootA, rootB];
                  if (el.id === 'root-app') return [childA];
                  return [];
                }
              };

              treeView = vscode.window.createTreeView('uiBridge.tree', {
                treeDataProvider: provider,
                showCollapseAll: true,
                canSelectMany: true
              });
              treeView.title = 'AwA Solution';
              treeView.description = '2 projects';
              treeView.message = 'Loaded';
              treeView.badge = { value: 3, tooltip: '3 items' };
              context.subscriptions.push(treeView, emitter);
              return true;
            }),

            vscode.commands.registerCommand('uiBridge.refreshTree', () => {
              if (emitter) emitter.fire(undefined);
              return true;
            }),

            vscode.commands.registerCommand('uiBridge.disposeTree', () => {
              if (treeView) {
                treeView.dispose();
                treeView = null;
              }
              return true;
            }),

            vscode.commands.registerCommand('uiBridge.showInfoMessage', async () => {
              return await vscode.window.showInformationMessage('msg', 'Install', 'Cancel');
            }),

            vscode.commands.registerCommand('uiBridge.runProgress', async () => {
              return await vscode.window.withProgress(
                {
                  location: vscode.ProgressLocation.Notification,
                  title: 'Restoring packages',
                  cancellable: true
                },
                async (progress) => {
                  progress.report({ message: 'Step 1', increment: 40 });
                  await new Promise(r => setTimeout(r, 150));
                  progress.report({ message: 'Step 2', increment: 60 });
                  await new Promise(r => setTimeout(r, 50));
                  return 'done';
                }
              );
            }),

            vscode.commands.registerCommand('uiBridge.runCancellableProgress', async () => {
              return await vscode.window.withProgress(
                {
                  location: vscode.ProgressLocation.Notification,
                  title: 'Long Build',
                  cancellable: true
                },
                async (_progress, token) => {
                  await new Promise(resolve => {
                    if (token.isCancellationRequested) {
                      resolve();
                      return;
                    }
                    const sub = token.onCancellationRequested(() => {
                      sub.dispose();
                      resolve();
                    });
                    setTimeout(() => {
                      sub.dispose();
                      resolve();
                    }, 10000);
                  });
                  return { cancelled: token.isCancellationRequested };
                }
              );
            }),

            vscode.commands.registerCommand('uiBridge.runOutputChannel', async () => {
              const ch = vscode.window.createOutputChannel('AwA Test');
              ch.appendLine('hello');
              await new Promise(r => setTimeout(r, 80));
              ch.clear();
              await new Promise(r => setTimeout(r, 50));
              ch.appendLine('after-clear');
              await new Promise(r => setTimeout(r, 80));
              ch.dispose();
              return true;
            }),

            vscode.commands.registerCommand('uiBridge.appendOutputPersistent', async () => {
              if (!persistentOutput) {
                persistentOutput = vscode.window.createOutputChannel('AwA Test');
                context.subscriptions.push(persistentOutput);
              }
              persistentOutput.appendLine('hello');
              await new Promise(r => setTimeout(r, 80));
              return true;
            })
          );
        }

        function deactivate() {}

        module.exports = { activate, deactivate };
        """;

    private static void WriteZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for async UI bridge condition.");
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private void WaitUiCondition(ArcTestHost host, Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for reactive UI contribution state.");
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

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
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
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "Async ExtensionRuntime operation timed out.");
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
