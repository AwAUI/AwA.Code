using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issues80_86_87P0P1Tests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<string> tempDirs = [];
    private TestDispatcher? activeQueue;

    private IDisposable UseTestDispatcher()
    {
        var previous = Reactive.CurrentThreadDispatcher;
        var dispatcher = new TestDispatcher();
        activeQueue = dispatcher;
        Reactive.CurrentThreadDispatcher = dispatcher;
        return new CallbackDisposable(() =>
        {
            dispatcher.Drain();
            Reactive.CurrentThreadDispatcher = previous;
            if (ReferenceEquals(activeQueue, dispatcher))
                activeQueue = null;
        });
    }

    private static ExtensionHostBundleLocation RequireRealHost()
    {
        if (ExtensionHostLocator.TryLocate(out var bundle) && bundle is not null)
            return bundle;

        Assert.Fail("Real Extension Host bundle not found. Build it with: node src/AwA.Code.ExtensionHost/build.mjs");
        throw new InvalidOperationException();
    }

    // =========================================================================
    // P0-1 (#80 comment): MainThreadSecretState ($getPassword/$setPassword/$deletePassword/$getKeys + persistence)
    // =========================================================================

    [RealExtensionHostFact]
    public async Task Issue80_MainThreadSecretState_RoundTripsPersistsAndFiresChangeEvents()
    {
        var bundle = RequireRealHost();
        var extDir = CreateTempDir("secret-ext-");
        var dataDir = CreateTempDir("secret-data-");

        File.WriteAllText(Path.Combine(extDir, "package.json"), """
            {
              "name": "secret-state-probe",
              "publisher": "awacode",
              "version": "1.0.0",
              "engines": { "vscode": "^1.80.0" },
              "main": "./extension.js",
              "activationEvents": ["onCommand:secretProbe.get", "onCommand:secretProbe.store", "onCommand:secretProbe.delete", "onCommand:secretProbe.keys", "onCommand:secretProbe.events"],
              "contributes": {
                "commands": [
                  { "command": "secretProbe.get", "title": "Get" },
                  { "command": "secretProbe.store", "title": "Store" },
                  { "command": "secretProbe.delete", "title": "Delete" },
                  { "command": "secretProbe.keys", "title": "Keys" },
                  { "command": "secretProbe.events", "title": "Events" }
                ]
              }
            }
            """, Utf8NoBom);

        File.WriteAllText(Path.Combine(extDir, "extension.js"), """
            const vscode = require('vscode');
            function activate(context) {
              const changedKeys = [];
              context.subscriptions.push(
                context.secrets.onDidChange(e => changedKeys.push(e.key)),
                vscode.commands.registerCommand('secretProbe.get', key => context.secrets.get(key)),
                vscode.commands.registerCommand('secretProbe.store', async (key, val) => {
                  await context.secrets.store(key, val);
                  return true;
                }),
                vscode.commands.registerCommand('secretProbe.delete', async key => {
                  await context.secrets.delete(key);
                  return true;
                }),
                vscode.commands.registerCommand('secretProbe.keys', () => context.secrets.keys()),
                vscode.commands.registerCommand('secretProbe.events', () => [...changedKeys])
              );
            }
            module.exports = { activate, deactivate() {} };
            """, Utf8NoBom);

        // Session 1: store, read, keys, change event, verify no unsupported RPC
        await using (var client1 = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            DataDirectory = dataDir,
            IsWorkspaceTrusted = true,
        }))
        {
            var init = await client1.StartAsync();
            Assert.NotNull(init.Capabilities);
            Assert.Contains(ExtensionHostCapabilities.SecretState, init.Capabilities!);

            var before = await client1.ExecuteCommandAsync("secretProbe.get", ["apiKey"]);
            Assert.True(before.Result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null);

            var keysBefore = await client1.ExecuteCommandAsync("secretProbe.keys");
            Assert.Empty(keysBefore.Result.EnumerateArray());

            await client1.ExecuteCommandAsync("secretProbe.store", ["apiKey", "sk-test-token-42"]);
            var after = await client1.ExecuteCommandAsync("secretProbe.get", ["apiKey"]);
            Assert.Equal("sk-test-token-42", after.Result.GetString());

            var keysAfter = await client1.ExecuteCommandAsync("secretProbe.keys");
            Assert.Equal(new[] { "apiKey" }, keysAfter.Result.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray());

            var deadline = DateTime.UtcNow.AddSeconds(3);
            string[] events = [];
            while (DateTime.UtcNow < deadline)
            {
                var ev = await client1.ExecuteCommandAsync("secretProbe.events");
                events = ev.Result.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();
                if (events.Contains("apiKey"))
                    break;
                await Task.Delay(30);
            }
            Assert.Contains("apiKey", events);

            var diag = await client1.GetDiagnosticsAsync();
            var unsupported = diag.GetProperty("unsupportedMainThreadCalls")
                .EnumerateArray()
                .Select(e => e.GetString() ?? string.Empty)
                .ToArray();
            Assert.DoesNotContain(unsupported, c => c.Contains("MainThreadSecretState", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(dataDir, "secret-storage.json")));
        }

        // Session 2 (cold restart with same DataDirectory): persisted secret survives restart & delete removes it
        await using (var client2 = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            DataDirectory = dataDir,
            IsWorkspaceTrusted = true,
        }))
        {
            await client2.StartAsync();

            var restored = await client2.ExecuteCommandAsync("secretProbe.get", ["apiKey"]);
            Assert.Equal("sk-test-token-42", restored.Result.GetString());

            await client2.ExecuteCommandAsync("secretProbe.delete", ["apiKey"]);
            var afterDelete = await client2.ExecuteCommandAsync("secretProbe.get", ["apiKey"]);
            Assert.True(afterDelete.Result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null);

            var keysAfterDelete = await client2.ExecuteCommandAsync("secretProbe.keys");
            Assert.Empty(keysAfterDelete.Result.EnumerateArray());
        }
    }

    // =========================================================================
    // P0-2 (#87-2): editor.formatOnSave invokes extension DocumentFormattingEditProvider without native LSP
    // =========================================================================

    [RealExtensionHostFact]
    public void Issue87_FormatOnSave_InvokesExtensionFormatter_WhenNoNativeLspExists()
    {
        using var _ = UseTestDispatcher();
        var bundle = RequireRealHost();
        var workspaceDir = CreateTempDir("fmt-save-ws-");
        var profileDir = CreateTempDir("fmt-save-profile-");
        var vsixPath = Path.Combine(CreateTempDir("fmt-save-vsix-"), "ext-formatter-1.0.0.vsix");

        var vscodeDir = Path.Combine(workspaceDir, ".vscode");
        Directory.CreateDirectory(vscodeDir);
        File.WriteAllText(Path.Combine(vscodeDir, "settings.json"), """
            {
              "editor.formatOnSave": true
            }
            """, Utf8NoBom);

        var shaderFile = Path.Combine(workspaceDir, "demo.myshader");
        File.WriteAllText(shaderFile, "float4   main(){return 0;}\n", Utf8NoBom);

        CreateVsix(
            vsixPath,
            packageJson: """
                {
                  "name": "shader-fmt-probe",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "main": "./extension.js",
                  "activationEvents": ["onLanguage:myshader"],
                  "contributes": {
                    "languages": [
                      { "id": "myshader", "extensions": [".myshader"] }
                    ]
                  }
                }
                """,
            extensionJs: """
                const vscode = require('vscode');
                function activate(context) {
                  context.subscriptions.push(
                    vscode.languages.registerDocumentFormattingEditProvider({ language: 'myshader' }, {
                      provideDocumentFormattingEdits(document) {
                        const firstLine = document.lineAt(0);
                        return [vscode.TextEdit.replace(firstLine.range, 'float4 main() { return 0; }')];
                      }
                    })
                  );
                }
                module.exports = { activate, deactivate() {} };
                """);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
            Assert.True(install.Succeeded, install.FailureMessage);
            var trusted = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
            Assert.True(trusted.Succeeded, trusted.FailureMessage);

            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(shaderFile)));
            var tab = RunAndPump(host, () => shell.ShowDocumentFromExtensionAsync(canonicalUri, null, false, null, CancellationToken.None));
            DrainUi(host);
            Assert.Equal("myshader", tab.Language);

            WaitUntil(host, () => shell.HasExtensionDocumentFormattingProvider(tab.Session.CanonicalUri, tab.Language), timeoutMs: 12000);

            bool formatted = RunAndPump(host, () => shell.FormatTabBeforeSaveIfEnabledAsync(tab));
            DrainUi(host);

            Assert.True(formatted);
            Assert.StartsWith("float4 main() { return 0; }", tab.Session.Buffer.GetText(), StringComparison.Ordinal);
        }
        finally
        {
            host.Dispose();
            WaitForTask(shell.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P0-3 (#80 comments): SCM View as Tree persistence + hover-only row actions
    // =========================================================================

    [Fact]
    public void Issue80_ScmViewAsTree_PersistsAcrossRestart_AndRowActionsRevealOnHover()
    {
        using var _ = UseTestDispatcher();
        var repo = InitTempRepo();
        var profileDir = CreateTempDir("scm-tree-profile-");
        var nestedDir = Path.Combine(repo, "src", "Shaders");
        Directory.CreateDirectory(nestedDir);
        var fileA = Path.Combine(nestedDir, "VeryLongShaderFileNameForTruncationCheck.hlsl");
        File.WriteAllText(fileA, "// shader v1\n", Utf8NoBom);
        RunGit(repo, "add", ".");
        RunGit(repo, "commit", "-m", "init");
        File.WriteAllText(fileA, "// shader v2\n", Utf8NoBom);

        // Session 1: verify unhovered actions take 0 width, hover reveals actions, toggle Tree View, close cleanly.
        using (var host1 = new ArcTestHost(1280, 760))
        {
            var shell1 = new Workbench(new WorkbenchOptions
            {
                InitialPath = repo,
                ProfileDirectory = profileDir,
                InitialSidebarView = "changes",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host1.Mount(shell1);
            DrainUi(host1);
            RunAndPump(host1, () => shell1.RefreshGitStatusAsync());
            DrainUi(host1);

            Assert.False(shell1.IsGitScmTreeView);

            // Unhovered row actions are display:none (zero layout width -> full filename visible).
            var changeRow = Assert.Single(host1.FindAllBySlot("scm-item-change"));
            var actionsWrap = Assert.Single(host1.FindAllBySlot("scm-row-actions"));
            Assert.Contains("wb-scm-row-actions", actionsWrap.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(0f, actionsWrap.GetBoundingClientRect().Width);

            // Hovering the row reveals inline actions with positive width.
            host1.PointerMove(changeRow.GetBoundingClientRect().Center, PointerButtons.None);
            DrainUi(host1);
            Assert.True(actionsWrap.GetBoundingClientRect().Width > 0f);

            // Toggle to Tree View and verify folder rows also wrap actions inside wb-scm-row-actions.
            shell1.ToggleGitScmTreeViewOnUi();
            DrainUi(host1);
            Assert.True(shell1.IsGitScmTreeView);
            Assert.NotEmpty(host1.FindAllBySlot("scm-tree-folder"));

            host1.Dispose();
            WaitForTask(shell1.WaitForTeardownAsync());
        }

        // Session 2: new Workbench pointing at same repo + profile automatically restores View as Tree.
        using (var host2 = new ArcTestHost(1280, 760))
        {
            var shell2 = new Workbench(new WorkbenchOptions
            {
                InitialPath = repo,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host2.Mount(shell2);
            WaitUntil(host2, () => shell2.IsGitScmTreeView, timeoutMs: 5000);
            Assert.True(shell2.IsGitScmTreeView);

            host2.Dispose();
            WaitForTask(shell2.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P1-1 (#86): Explorer vertical section splitters resize and persist heights
    // =========================================================================

    [Fact]
    public void Issue86_ExplorerVerticalSplitters_ResizeSectionsAndPersistAcrossRestart()
    {
        using var _ = UseTestDispatcher();
        var workspaceDir = CreateTempDir("exp-split-ws-");
        var profileDir = CreateTempDir("exp-split-profile-");
        var filePath = Path.Combine(workspaceDir, "App.cs");
        File.WriteAllText(filePath, "public class App { public void Run() {} }\n", Utf8NoBom);

        double openHeightAfterDrag;
        double outlineHeightAfterDrag;

        using (var host1 = new ArcTestHost(1280, 820))
        {
            var shell1 = new Workbench(new WorkbenchOptions
            {
                InitialPath = workspaceDir,
                ProfileDirectory = profileDir,
                InitialSidebarView = "explorer",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host1.Mount(shell1);
            DrainUi(host1);

            var openEditorsHeader = Assert.Single(host1.FindAllBySlot("explorer-open-editors-header"));
            if (openEditorsHeader.GetAttribute("aria-expanded") != "true")
            {
                host1.Click(openEditorsHeader);
                DrainUi(host1);
            }

            var outlineSection = Assert.Single(host1.FindAllBySlot("outline-section"));
            if (outlineSection.GetAttribute("data-expanded") != "true")
            {
                host1.Click(Assert.Single(host1.FindAllBySlot("outline-header")));
                DrainUi(host1);
            }

            var timelineSection = Assert.Single(host1.FindAllBySlot("timeline-section"));
            if (timelineSection.GetAttribute("data-expanded") != "true")
            {
                host1.Click(Assert.Single(host1.FindAllBySlot("timeline-header")));
                DrainUi(host1);
            }

            var sashes = host1.FindAllBySlot("explorer-section-sash");
            var openEditorsSash = Assert.Single(sashes, s => s.GetAttribute("data-explorer-sash-target") == Workbench.ExplorerOpenEditorsSectionId);
            var outlineSash = Assert.Single(sashes, s => s.GetAttribute("data-explorer-sash-target") == Workbench.ExplorerOutlineViewId);
            Assert.Single(sashes, s => s.GetAttribute("data-explorer-sash-target") == Workbench.ExplorerTimelineViewId);

            // Drag Open Editors sash DOWN by 60px -> grows Open Editors body height.
            var openStart = openEditorsSash.GetBoundingClientRect().Center;
            host1.PointerDown(openStart);
            host1.PointerMove(new Point(openStart.X, openStart.Y + 60f), PointerButtons.Left);
            host1.PointerUp(new Point(openStart.X, openStart.Y + 60f));
            DrainUi(host1);

            var openH = shell1.PeekExplorerSectionBodyHeight(Workbench.ExplorerOpenEditorsSectionId);
            Assert.NotNull(openH);
            Assert.True(openH!.Value >= Workbench.MinExplorerSectionBodyHeight);
            openHeightAfterDrag = openH.Value;

            // Drag Outline sash UP by 70px -> grows Outline body height.
            var outlineStart = outlineSash.GetBoundingClientRect().Center;
            host1.PointerDown(outlineStart);
            host1.PointerMove(new Point(outlineStart.X, outlineStart.Y - 70f), PointerButtons.Left);
            host1.PointerUp(new Point(outlineStart.X, outlineStart.Y - 70f));
            DrainUi(host1);

            var outH = shell1.PeekExplorerSectionBodyHeight(Workbench.ExplorerOutlineViewId);
            Assert.NotNull(outH);
            Assert.True(outH!.Value > 100);
            outlineHeightAfterDrag = outH.Value;

            host1.Dispose();
            WaitForTask(shell1.WaitForTeardownAsync());
        }

        // Session 2 restores both persisted Explorer section heights automatically.
        using (var host2 = new ArcTestHost(1280, 820))
        {
            var shell2 = new Workbench(new WorkbenchOptions
            {
                InitialPath = workspaceDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host2.Mount(shell2);
            WaitUntil(host2, () =>
                shell2.PeekExplorerSectionBodyHeight(Workbench.ExplorerOpenEditorsSectionId) == openHeightAfterDrag &&
                shell2.PeekExplorerSectionBodyHeight(Workbench.ExplorerOutlineViewId) == outlineHeightAfterDrag,
                timeoutMs: 5000);

            host2.Dispose();
            WaitForTask(shell2.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P1-2 (#87-5): Unified Node eager activation (onStartupFinished + workspaceContains:*)
    // =========================================================================

    [RealExtensionHostFact]
    public void Issue87_NodeExtensions_EagerActivation_StartsOnStartupFinishedAndWorkspaceContains()
    {
        using var _ = UseTestDispatcher();
        var bundle = RequireRealHost();
        var workspaceDir = CreateTempDir("node-eager-ws-");
        var profileDir = CreateTempDir("node-eager-profile-");
        var vsixDir = CreateTempDir("node-eager-vsix-");

        File.WriteAllText(Path.Combine(workspaceDir, "lit.shaderlab"), "Shader \"Lit\" {}\n", Utf8NoBom);

        var startupVsix = Path.Combine(vsixDir, "startup-ext-1.0.0.vsix");
        CreateVsix(
            startupVsix,
            packageJson: """
                {
                  "name": "startup-eager-probe",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "main": "./extension.js",
                  "activationEvents": ["onStartupFinished"]
                }
                """,
            extensionJs: """
                const vscode = require('vscode');
                function activate(context) {
                  context.subscriptions.push(
                    vscode.commands.registerCommand('eagerProbe.fromStartupFinished', () => 'ok-startup')
                  );
                }
                module.exports = { activate, deactivate() {} };
                """);

        var containsVsix = Path.Combine(vsixDir, "contains-ext-1.0.0.vsix");
        CreateVsix(
            containsVsix,
            packageJson: """
                {
                  "name": "contains-eager-probe",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "main": "./extension.js",
                  "activationEvents": ["workspaceContains:*.shaderlab"]
                }
                """,
            extensionJs: """
                const vscode = require('vscode');
                function activate(context) {
                  context.subscriptions.push(
                    vscode.commands.registerCommand('eagerProbe.fromWorkspaceContains', () => 'ok-contains')
                  );
                }
                module.exports = { activate, deactivate() {} };
                """);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var r1 = RunAndPump(host, () => shell.InstallVsixAsync(startupVsix));
            Assert.True(r1.Succeeded, r1.FailureMessage);
            var t1 = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(r1.Extension!.ExtensionId));
            Assert.True(t1.Succeeded, t1.FailureMessage);

            var r2 = RunAndPump(host, () => shell.InstallVsixAsync(containsVsix));
            Assert.True(r2.Succeeded, r2.FailureMessage);
            var t2 = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(r2.Extension!.ExtensionId));
            Assert.True(t2.Succeeded, t2.FailureMessage);

            // Neither command is declared in package.json contributes.commands, and no file was opened:
            // both dynamic commands only appear if unified eager Node activation fired automatically!
            WaitUntil(host, () =>
            {
                var status = shell.GetCurrentHostStatusSnapshot();
                return status.IsRunning &&
                    status.DynamicCommands.Contains("eagerProbe.fromStartupFinished") &&
                    status.DynamicCommands.Contains("eagerProbe.fromWorkspaceContains");
            }, timeoutMs: 15000);
        }
        finally
        {
            host.Dispose();
            WaitForTask(shell.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P1-3 (#87-4): Extension DocumentSemanticTokensProvider wired to AwA.Arc CodeEditor
    // =========================================================================

    [RealExtensionHostFact]
    public void Issue87_ExtensionSemanticTokensProvider_WiresLegendSuperTypeAndPopulatesEditor()
    {
        using var _ = UseTestDispatcher();
        var bundle = RequireRealHost();
        var workspaceDir = CreateTempDir("sem-tok-ws-");
        var profileDir = CreateTempDir("sem-tok-profile-");
        var vsixPath = Path.Combine(CreateTempDir("sem-tok-vsix-"), "sem-tok-probe-1.0.0.vsix");

        var shaderFile = Path.Combine(workspaceDir, "surface.semtest");
        File.WriteAllText(shaderFile, "shader main() { return 1; }\n", Utf8NoBom);

        CreateVsix(
            vsixPath,
            packageJson: """
                {
                  "name": "sem-tok-probe",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "main": "./extension.js",
                  "activationEvents": ["onLanguage:semtest"],
                  "contributes": {
                    "languages": [
                      { "id": "semtest", "extensions": [".semtest"] }
                    ],
                    "semanticTokenTypes": [
                      { "id": "shaderKeyword", "superType": "keyword", "description": "Custom shader keyword" }
                    ]
                  }
                }
                """,
            extensionJs: """
                const vscode = require('vscode');
                function activate(context) {
                  const legend = new vscode.SemanticTokensLegend(['shaderKeyword', 'function'], ['declaration']);
                  context.subscriptions.push(
                    vscode.languages.registerDocumentSemanticTokensProvider({ language: 'semtest' }, {
                      provideDocumentSemanticTokens(document) {
                        const builder = new vscode.SemanticTokensBuilder(legend);
                        builder.push(0, 0, 6, 0, 0); // 'shader' -> shaderKeyword (superType: keyword)
                        builder.push(0, 7, 4, 1, 1); // 'main' -> function (declaration)
                        return builder.build();
                      }
                    }, legend)
                  );
                }
                module.exports = { activate, deactivate() {} };
                """);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
            Assert.True(install.Succeeded, install.FailureMessage);
            var trusted = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
            Assert.True(trusted.Succeeded, trusted.FailureMessage);

            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(shaderFile)));
            var tab = RunAndPump(host, () => shell.ShowDocumentFromExtensionAsync(canonicalUri, null, false, null, CancellationToken.None));
            DrainUi(host);
            Assert.Equal("semtest", tab.Language);

            // 1. Custom token type superType chain resolves 'shaderKeyword' -> 'keyword'
            WaitUntil(host, () =>
                shell.ResolveExtensionSemanticTokensLegend(tab.Session.CanonicalUri, tab.Language) is { } legend &&
                legend.TokenTypes.Count == 2 &&
                legend.TokenTypes[0] == "keyword" &&
                legend.TokenTypes[1] == "function",
                timeoutMs: 12000);

            // 2. EditorDocument receives the semantic tokens from the extension provider and populates semantic highlighting
            var tokens = RunAndPump(host, () =>
                shell.QueryExtensionDocumentSemanticTokensForEditorAsync(tab.Session.CanonicalUri, tab.Language));
            Assert.NotNull(tokens);
            Assert.Equal(10, tokens!.Data.Length); // 2 tokens * 5 uint values

            WaitUntil(host, () => shell.ActiveEditor is { HasSemanticTokens: true }, timeoutMs: 8000);
            Assert.True(shell.ActiveEditor!.HasSemanticTokens);
        }
        finally
        {
            host.Dispose();
            WaitForTask(shell.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P2-1 (#87-1): Full MainThreadLanguageFeatures providers (DocumentSymbols, References,
    //               TypeDefinition, Implementation, Declaration, SignatureHelp, Rename)
    // =========================================================================

    [RealExtensionHostFact]
    public void Issue87_ExtensionLanguageProviders_SymbolsReferencesNavigationSignatureHelpAndRename_WorkEndToEnd()
    {
        using var _ = UseTestDispatcher();
        var bundle = RequireRealHost();
        var workspaceDir = CreateTempDir("lang-hub-ws-");
        var profileDir = CreateTempDir("lang-hub-profile-");
        var vsixPath = Path.Combine(CreateTempDir("lang-hub-vsix-"), "lang-hub-probe-1.0.0.vsix");

        var shaderFile = Path.Combine(workspaceDir, "compute.hlslprobe");
        File.WriteAllText(shaderFile, "float computeLight(float intensity) {\n  return computeLight(intensity);\n}\n", Utf8NoBom);

        CreateVsix(
            vsixPath,
            packageJson: """
                {
                  "name": "lang-hub-probe",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "main": "./extension.js",
                  "activationEvents": ["onLanguage:hlslprobe"],
                  "contributes": {
                    "languages": [
                      { "id": "hlslprobe", "extensions": [".hlslprobe"] }
                    ]
                  }
                }
                """,
            extensionJs: """
                const vscode = require('vscode');
                function activate(context) {
                  const sel = { language: 'hlslprobe' };
                  context.subscriptions.push(
                    vscode.languages.registerDocumentSymbolProvider(sel, {
                      provideDocumentSymbols(document) {
                        const fullRange = new vscode.Range(0, 0, 2, 1);
                        const nameRange = new vscode.Range(0, 6, 0, 18);
                        const fnSym = new vscode.DocumentSymbol('computeLight', 'float(float)', vscode.SymbolKind.Function, fullRange, nameRange);
                        const paramSym = new vscode.DocumentSymbol('intensity', 'float', vscode.SymbolKind.Variable, new vscode.Range(0, 25, 0, 34), new vscode.Range(0, 25, 0, 34));
                        fnSym.children = [paramSym];
                        return [fnSym];
                      }
                    }),
                    vscode.languages.registerReferenceProvider(sel, {
                      provideReferences(document) {
                        return [
                          new vscode.Location(document.uri, new vscode.Range(0, 6, 0, 18)),
                          new vscode.Location(document.uri, new vscode.Range(1, 9, 1, 21))
                        ];
                      }
                    }),
                    vscode.languages.registerTypeDefinitionProvider(sel, {
                      provideTypeDefinition(document) {
                        return [new vscode.Location(document.uri, new vscode.Range(0, 0, 0, 5))];
                      }
                    }),
                    vscode.languages.registerImplementationProvider(sel, {
                      provideImplementation(document) {
                        return [new vscode.Location(document.uri, new vscode.Range(0, 6, 0, 18))];
                      }
                    }),
                    vscode.languages.registerDeclarationProvider(sel, {
                      provideDeclaration(document) {
                        return [new vscode.Location(document.uri, new vscode.Range(0, 6, 0, 18))];
                      }
                    }),
                    vscode.languages.registerSignatureHelpProvider(sel, {
                      provideSignatureHelp() {
                        const sig = new vscode.SignatureInformation('computeLight(intensity: float): float', 'Computes lighting');
                        sig.parameters = [new vscode.ParameterInformation('intensity: float')];
                        const help = new vscode.SignatureHelp();
                        help.signatures = [sig];
                        help.activeSignature = 0;
                        help.activeParameter = 0;
                        return help;
                      }
                    }, '('),
                    vscode.languages.registerRenameProvider(sel, {
                      prepareRename(document) {
                        return { range: new vscode.Range(0, 6, 0, 18), placeholder: 'computeLight' };
                      },
                      provideRenameEdits(document, position, newName) {
                        const edit = new vscode.WorkspaceEdit();
                        edit.replace(document.uri, new vscode.Range(0, 6, 0, 18), newName);
                        edit.replace(document.uri, new vscode.Range(1, 9, 1, 21), newName);
                        return edit;
                      }
                    })
                  );
                }
                module.exports = { activate, deactivate() {} };
                """);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host);

        try
        {
            var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
            Assert.True(install.Succeeded, install.FailureMessage);
            var trusted = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
            Assert.True(trusted.Succeeded, trusted.FailureMessage);

            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(shaderFile)));
            var tab = RunAndPump(host, () => shell.ShowDocumentFromExtensionAsync(canonicalUri, null, false, null, CancellationToken.None));
            DrainUi(host);
            Assert.Equal("hlslprobe", tab.Language);

            WaitUntil(host, () => shell.HasExtensionRenameProvider(tab.Session.CanonicalUri, tab.Language), timeoutMs: 12000);

            // 1. Document symbols (with 0-based VS Code SymbolKind.Function=11 -> 1-based LSP Function=12)
            var symbols = RunAndPump(host, () => shell.RequestLspDocumentSymbolsAsync(tab.Session.CanonicalUri));
            var fn = Assert.Single(symbols);
            Assert.Equal("computeLight", fn.Name);
            Assert.Equal(12, fn.Kind);
            var param = Assert.Single(fn.Children);
            Assert.Equal("intensity", param.Name);

            // 2. References, TypeDefinition, Implementation, Declaration
            var refs = RunAndPump(host, () => shell.RequestLspReferencesAsync(tab.Session.CanonicalUri, 1, 8));
            Assert.Equal(2, refs.Count);

            var typeDefs = RunAndPump(host, () => shell.RequestLspTypeDefinitionAsync(tab.Session.CanonicalUri, 1, 8));
            Assert.Single(typeDefs);

            var impls = RunAndPump(host, () => shell.RequestLspImplementationAsync(tab.Session.CanonicalUri, 1, 8));
            Assert.Single(impls);

            var decls = RunAndPump(host, () => shell.RequestLspDeclarationAsync(tab.Session.CanonicalUri, 1, 8));
            Assert.Single(decls);

            // 3. Signature help
            var sigHelp = RunAndPump(host, () => shell.RequestLspSignatureHelpAsync(tab.Session.CanonicalUri, 2, 22, "("));
            Assert.NotNull(sigHelp);
            var sig = Assert.Single(sigHelp!.Signatures);
            Assert.Contains("computeLight", sig.Label, StringComparison.Ordinal);
            Assert.Equal(new[] { "intensity: float" }, sig.Parameters);

            // 4. PrepareRename + ApplyRename edits across all occurrences
            var prepared = RunAndPump(host, () => shell.RequestLspPrepareRenameAsync(tab.Session.CanonicalUri, 1, 8));
            Assert.NotNull(prepared);
            Assert.True(prepared!.CanRename);
            Assert.Equal("computeLight", prepared.Placeholder);

            var renameResult = RunAndPump(host, () => shell.ApplyLspRenameAsync(tab.Session.CanonicalUri, 1, 8, "shadeLight"));
            DrainUi(host);
            Assert.True(renameResult.Applied, renameResult.RejectReason);
            Assert.Equal(2, renameResult.TotalEditCount);
            var updatedText = tab.Session.Buffer.GetText();
            Assert.Contains("float shadeLight(", updatedText, StringComparison.Ordinal);
            Assert.Contains("return shadeLight(", updatedText, StringComparison.Ordinal);
        }
        finally
        {
            host.Dispose();
            WaitForTask(shell.WaitForTeardownAsync());
        }
    }

    // =========================================================================
    // P2-2 & P2-3 (#87-3, #87-6, #87-7): TextMate grammar wired to AwA.Arc + invalid grammar diagnostics
    // =========================================================================

    [Fact]
    public void Issue87_TextMateGrammar_RegistersInArcEditor_AndRecordsInvalidGrammarDiagnostics()
    {
        using var _ = UseTestDispatcher();
        var workspaceDir = CreateTempDir("tm-grammar-ws-");
        var profileDir = CreateTempDir("tm-grammar-profile-");
        var vsixPath = Path.Combine(CreateTempDir("tm-grammar-vsix-"), "custom-wgsl-1.0.0.vsix");

        var shaderFile = Path.Combine(workspaceDir, "tri.cwgsl");
        File.WriteAllText(shaderFile, "fn main() -> vec4<f32> {\n  // hello\n  return vec4<f32>(1.0);\n}\n", Utf8NoBom);

        using (var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "extension/package.json", """
                {
                  "name": "custom-wgsl-syntax",
                  "publisher": "awacode",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.80.0" },
                  "contributes": {
                    "languages": [
                      {
                        "id": "customwgsl",
                        "aliases": ["Custom WGSL"],
                        "extensions": [".cwgsl"],
                        "configuration": "./language-configuration.json"
                      }
                    ],
                    "grammars": [
                      {
                        "language": "customwgsl",
                        "scopeName": "source.customwgsl",
                        "path": "./syntaxes/customwgsl.tmLanguage.json"
                      },
                      {
                        "scopeName": "source.broken.wgsl",
                        "path": "./syntaxes/broken.tmLanguage.json"
                      }
                    ]
                  }
                }
                """);
            WriteEntry(archive, "extension/language-configuration.json", """
                {
                  "comments": { "lineComment": "//", "blockComment": ["/*", "*/"] },
                  "brackets": [["{", "}"], ["(", ")"]]
                }
                """);
            WriteEntry(archive, "extension/syntaxes/customwgsl.tmLanguage.json", """
                {
                  "scopeName": "source.customwgsl",
                  "patterns": [
                    { "name": "comment.line.double-slash.customwgsl", "match": "//.*$" },
                    { "name": "keyword.control.customwgsl", "match": "\\b(fn|return)\\b" },
                    { "name": "constant.numeric.customwgsl", "match": "\\b[0-9]+(\\.[0-9]+)?\\b" }
                  ]
                }
                """);
            WriteEntry(archive, "extension/syntaxes/broken.tmLanguage.json", "{ not valid json !!!");
        }

        Assert.False(CodeEditorLanguages.HasCustomRegistration("customwgsl"));

        using (var host = new ArcTestHost(1280, 760))
        {
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = workspaceDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);
            DrainUi(host);

            try
            {
                var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
                Assert.True(install.Succeeded, install.FailureMessage);
                var trusted = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
                Assert.True(trusted.Succeeded, trusted.FailureMessage);
                DrainUi(host);

                // Valid grammar is registered live into AwA.Arc.CodeEditorLanguages
                Assert.True(CodeEditorLanguages.HasCustomRegistration("customwgsl"));

                // Grammar load diagnostics record both success and explicit invalid-JSON failure
                var diags = shell.GetExtensionGrammarDiagnostics();
                var okDiag = Assert.Single(diags, d => d.ScopeName == "source.customwgsl");
                Assert.True(okDiag.Loaded);
                Assert.Null(okDiag.FailureReason);

                var badDiag = Assert.Single(diags, d => d.ScopeName == "source.broken.wgsl");
                Assert.False(badDiag.Loaded);
                Assert.Contains("Invalid JSON grammar", badDiag.FailureReason ?? string.Empty, StringComparison.Ordinal);

                // Opening the custom language file assigns 'customwgsl' cleanly
                var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(shaderFile)));
                var tab = RunAndPump(host, () => shell.ShowDocumentFromExtensionAsync(canonicalUri, null, false, null, CancellationToken.None));
                DrainUi(host);
                Assert.Equal("customwgsl", tab.Language);
            }
            finally
            {
                host.Dispose();
                WaitForTask(shell.WaitForTeardownAsync());
            }
        }

        // Disposing the Workbench revokes the TextMate grammar & language registrations cleanly
        Assert.False(CodeEditorLanguages.HasCustomRegistration("customwgsl"));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        tempDirs.Add(path);
        return path;
    }

    private string InitTempRepo()
    {
        var dir = CreateTempDir("scm-repo-");
        RunGit(dir, "init");
        RunGit(dir, "config", "user.email", "test@awacode.local");
        RunGit(dir, "config", "user.name", "AwA Test");
        return dir;
    }

    private static void RunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
    }

    private static void CreateVsix(string vsixPath, string packageJson, string extensionJs)
    {
        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.js", extensionJs);
    }

    private static void WriteEntry(ZipArchive archive, string entryPath, string text)
    {
        var entry = archive.CreateEntry(entryPath);
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(text);
    }

    private void DrainUi(ArcTestHost host)
    {
        for (int i = 0; i < 6; i++)
        {
            activeQueue?.Drain();
            host.Frame();
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> action, int timeoutMs = 15000)
    {
        var task = action();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            activeQueue?.Drain();
            host.AdvanceClock(20);
            host.Frame();
            Thread.Sleep(15);
        }
        activeQueue?.Drain();
        host.Frame();
        Assert.True(task.IsCompleted, $"Timed out after {timeoutMs}ms.");
        return task.GetAwaiter().GetResult();
    }

    private void WaitForTask(Task task, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            activeQueue?.Drain();
            Thread.Sleep(15);
        }
        activeQueue?.Drain();
        Assert.True(task.IsCompleted, $"Task timed out after {timeoutMs}ms.");
    }

    private void WaitUntil(ArcTestHost host, Func<bool> predicate, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            activeQueue?.Drain();
            host.AdvanceClock(50);
            host.Frame();
            if (predicate())
                return;
            Thread.Sleep(25);
        }
        activeQueue?.Drain();
        host.AdvanceClock(50);
        host.Frame();
        Assert.True(predicate(), $"Condition not met within {timeoutMs}ms.");
    }

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { }
        }
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private Action? callback = onDispose;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly ConcurrentQueue<Action> pending = new();
        private readonly int ownerThreadId = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == ownerThreadId;

        public void Post(Action action)
        {
            if (action is not null)
                pending.Enqueue(action);
        }

        public void Drain()
        {
            int guard = 0;
            while (guard++ < 256 && pending.TryDequeue(out var act))
                act();
        }
    }
}
