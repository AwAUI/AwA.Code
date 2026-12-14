using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Configuration;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchConfigurationTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-cfg-");

    [Fact]
    public Task LayeredSettings_ProfileWorkspaceLanguageOverrides_ApplyLiveToArcEditorWithoutRestartOrFileRewrite() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-layered");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-layered");
            Directory.CreateDirectory(Path.Combine(workspaceDir, ".vscode"));
            Directory.CreateDirectory(profileDir);

            var csFile = Path.Combine(workspaceDir, "Sample.cs");
            var mdFile = Path.Combine(workspaceDir, "Notes.md");
            const string originalCsContent = "class Sample {}\n";
            File.WriteAllText(csFile, originalCsContent, new UTF8Encoding(false));
            File.WriteAllText(mdFile, "# Notes\n", new UTF8Encoding(false));

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            const string initialUserJsonc = """
                {
                  // Keep this user comment intact
                  "editor.tabSize": 2,
                  "editor.wordWrap": "on",
                  "editor.minimap.enabled": false,
                  "editor.fontSize": 16,
                  "[markdown]": {
                    "editor.tabSize": 8,
                    "editor.wordWrap": "off",
                  },
                }
                """;
            File.WriteAllText(userSettingsPath, initialUserJsonc, new UTF8Encoding(false));

            var wsSettingsPath = Path.Combine(workspaceDir, ".vscode", "settings.json");
            const string initialWsJsonc = """
                {
                  // Workspace overrides user tabSize and insertSpaces
                  "editor.tabSize": 6,
                  "editor.insertSpaces": false,
                  "files.eol": "\r\n"
                }
                """;
            File.WriteAllText(wsSettingsPath, initialWsJsonc, new UTF8Encoding(false));

            var sink = new InMemoryDiagnosticSink();
            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = csFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                Diagnostics = sink,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            // Verify Sample.cs receives workspace -> user layered values on live Arc CodeEditor.
            var csEditor = shell.ActiveEditor;
            Assert.NotNull(csEditor);
            Assert.Equal(6, csEditor.TabSize);
            Assert.False(csEditor.InsertSpaces);
            Assert.True(csEditor.WordWrap);
            Assert.False(csEditor.ShowMinimap);
            Assert.Equal(16, csEditor.FontSize);

            // Make an unsaved edit to prove hot reload never resets editor buffer or undo history.
            host.TypeText("// draft\n");
            Assert.True(shell.ActiveDocument!.Dirty);
            var editedCsText = csEditor.GetText();

            // Open Notes.md and verify [markdown] language overrides apply specifically to markdown tab.
            var mdTarget = host.FindAll(e => e.GetAttribute("aria-label") == mdFile).LastOrDefault();
            Assert.NotNull(mdTarget);
            host.Click(mdTarget);
            await ui.DrainUiAsync(host, shell);

            var mdEditor = shell.ActiveEditor;
            Assert.NotNull(mdEditor);
            Assert.Equal(mdFile, shell.ActiveDocument?.Path);
            Assert.Equal(8, mdEditor.TabSize);
            Assert.False(mdEditor.WordWrap);

            // Switch back to Sample.cs.
            var csTabButton = host.FindAll(e => e.GetAttribute("aria-label") == "Sample.cs").LastOrDefault();
            Assert.NotNull(csTabButton);
            host.Click(csTabButton);
            await ui.DrainUiAsync(host, shell);
            Assert.Same(csEditor, shell.ActiveEditor);

            // Hot-reload workspace settings without restart.
            const string updatedWsJsonc = """
                {
                  // Updated workspace settings
                  "editor.tabSize": 3,
                  "editor.wordWrap": "off",
                  "editor.minimap.enabled": true,
                  "editor.insertSpaces": true,
                }
                """;
            File.WriteAllText(wsSettingsPath, updatedWsJsonc, new UTF8Encoding(false));
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.Same(csEditor, shell.ActiveEditor);
            Assert.Equal(3, csEditor.TabSize);
            Assert.True(csEditor.InsertSpaces);
            Assert.False(csEditor.WordWrap);
            Assert.True(csEditor.ShowMinimap);
            Assert.Equal(editedCsText, csEditor.GetText());
            Assert.True(csEditor.CanUndo);

            // Never rewrite user/workspace files or existing disk source files on config change.
            Assert.Equal(originalCsContent, File.ReadAllText(csFile));
            Assert.Equal(initialUserJsonc, File.ReadAllText(userSettingsPath));
            Assert.Equal(updatedWsJsonc, File.ReadAllText(wsSettingsPath));

            // Corrupt user JSONC syntax error must retain last-known-good user values (fontSize = 16)
            // and emit sanitized diagnostics without leaking raw paths or file text.
            File.WriteAllText(userSettingsPath, "{ \"editor.fontSize\": ", new UTF8Encoding(false));
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(16, csEditor.FontSize);
            Assert.Equal(3, csEditor.TabSize);
            Assert.NotEmpty(shell.ConfigurationDiagnostics);
            Assert.Contains(shell.ConfigurationDiagnostics, d => d.Code == ConfigurationDiagnosticCode.JsoncSyntaxError);
            foreach (var diag in shell.ConfigurationDiagnostics)
            {
                Assert.DoesNotContain(profileDir, diag.AnonymousSourceId, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("settings.json", diag.AnonymousSourceId, StringComparison.OrdinalIgnoreCase);
            }

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MultiRootCodeWorkspace_FolderSettingsAndWorkspaceSwitch_IsolateOldWorkspaceChanges() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var multiRoot = Path.Combine(tempRoot.FullName, "multi-root");
            var folderA = Path.Combine(multiRoot, "folderA");
            var folderB = Path.Combine(multiRoot, "folderB");
            var dirC = Path.Combine(tempRoot.FullName, "ws-c");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-multi");

            Directory.CreateDirectory(Path.Combine(folderA, ".vscode"));
            Directory.CreateDirectory(Path.Combine(folderB, ".vscode"));
            Directory.CreateDirectory(Path.Combine(dirC, ".vscode"));
            Directory.CreateDirectory(profileDir);

            var fileA = Path.Combine(folderA, "A.cs");
            var fileB = Path.Combine(folderB, "B.cs");
            var fileC = Path.Combine(dirC, "C.cs");
            File.WriteAllText(fileA, "class A {}\n");
            File.WriteAllText(fileB, "class B {}\n");
            File.WriteAllText(fileC, "class C {}\n");

            File.WriteAllText(Path.Combine(folderA, ".vscode", "settings.json"), """{ "editor.tabSize": 2 }""");
            File.WriteAllText(Path.Combine(folderB, ".vscode", "settings.json"), """{ "editor.tabSize": 8 }""");
            File.WriteAllText(Path.Combine(dirC, ".vscode", "settings.json"), """{ "editor.tabSize": 5 }""");

            var workspaceFile = Path.Combine(multiRoot, "demo.code-workspace");
            File.WriteAllText(workspaceFile, """
                {
                  "folders": [
                    { "path": "folderA", "name": "Alpha" },
                    { "path": "folderB", "name": "Beta" }
                  ],
                  "settings": {
                    "editor.tabSize": 4,
                    "editor.wordWrap": "on"
                  }
                }
                """);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = workspaceFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.ConfigurationSnapshot.WorkspaceFolders.Count);

            var uriA = new Uri(Path.GetFullPath(fileA));
            var uriB = new Uri(Path.GetFullPath(fileB));
            var inspectA = shell.InspectConfiguration("editor.tabSize", uriA, "csharp");
            var inspectB = shell.InspectConfiguration("editor.tabSize", uriB, "csharp");
            Assert.Equal(2, inspectA.EffectiveValue?.GetInt32());
            Assert.Equal(ConfigurationLayer.WorkspaceFolder, inspectA.Source?.Layer);
            Assert.Equal(8, inspectB.EffectiveValue?.GetInt32());
            Assert.Equal(ConfigurationLayer.WorkspaceFolder, inspectB.Source?.Layer);

            // Switch to single-folder workspace C and verify old folderA changes do not leak into workspace C.
            var epochBeforeSwitch = shell.WorkspaceEpoch;
            var switchTask = shell.SwitchWorkspaceAsync(dirC);
            await ui.PumpWhileWaitingAsync(host, switchTask);
            await switchTask;
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.WorkspaceEpoch > epochBeforeSwitch);
            Assert.Equal(dirC, shell.WorkspaceFolderPath);
            Assert.Equal(5, shell.GetConfigurationValue<int>("editor.tabSize"));
            Assert.Single(shell.ConfigurationSnapshot.WorkspaceFolders);

            var changesAfterSwitch = 0;
            shell.ConfigurationChanged += _ => Interlocked.Increment(ref changesAfterSwitch);

            // Mutating old folderA's settings after switching away must not affect active workspace C.
            File.WriteAllText(Path.Combine(folderA, ".vscode", "settings.json"), """{ "editor.tabSize": 11 }""");
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(5, shell.GetConfigurationValue<int>("editor.tabSize"));
            Assert.Equal(0, Volatile.Read(ref changesAfterSwitch));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task WorkspaceTrust_RemainsIndependentFromExtensionTrust_AndGatesRestrictedSettings() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-trust");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-trust");
            var vsixDir = Path.Combine(tempRoot.FullName, "vsix-trust");
            Directory.CreateDirectory(Path.Combine(workspaceDir, ".vscode"));
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(vsixDir);

            var sampleFile = Path.Combine(workspaceDir, "index.txt");
            File.WriteAllText(sampleFile, "hello\n");
            File.WriteAllText(Path.Combine(profileDir, "settings.json"), """{ "security.demoRunner": "user-safe" }""");
            File.WriteAllText(Path.Combine(workspaceDir, ".vscode", "settings.json"), """{ "security.demoRunner": "ws-untrusted-cmd" }""");

            var vsixPath = CreateSimpleConfigVsix(
                Path.Combine(vsixDir, "trust-ext.vsix"),
                "awacode",
                "trust-check",
                "1.0.0",
                "awacode.trust.ping",
                "Trust Check: Ping");

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = sampleFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = false,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            using var defReg = shell.Configuration.RegisterDefinitions(
                "test.security",
                1,
                [
                    new SettingDefinition(
                        Key: "security.demoRunner",
                        ValueType: ConfigurationValueType.String,
                        DefaultValue: JsonSerializer.SerializeToElement("default-safe"),
                        Scope: ConfigurationScopeKind.Resource,
                        RequiresTrust: true,
                        OwnerId: "test.security",
                        OwnerGeneration: 1),
                ]);

            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            // Install and explicitly trust+enable a VSIX extension -> MUST NOT make workspace trusted!
            var install = await shell.InstallVsixAsync(vsixPath);
            Assert.True(install.Succeeded, install.FailureMessage);
            var enable = await shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId);
            Assert.True(enable.Succeeded, enable.FailureMessage);
            Assert.True(shell.IsExtensionTrusted(install.Extension.ExtensionId));
            Assert.False(shell.IsWorkspaceTrusted);

            var restrictedInspect = shell.InspectConfiguration("security.demoRunner");
            Assert.True(restrictedInspect.IsRestrictedByUntrustedWorkspace);
            Assert.Equal("user-safe", restrictedInspect.EffectiveValue?.GetString());

            // Explicit workspace trust enables restricted workspace setting.
            await shell.SetWorkspaceTrustedAsync(true);
            Assert.True(shell.IsWorkspaceTrusted);
            var trustedInspect = shell.InspectConfiguration("security.demoRunner");
            Assert.False(trustedInspect.IsRestrictedByUntrustedWorkspace);
            Assert.Equal("ws-untrusted-cmd", trustedInspect.EffectiveValue?.GetString());

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ProfileKeybindingsWatcher_HotReloadsOverrides_RetainsOnError_ClearsOnDelete_AndStopsOnUnmount() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-kb");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-kb");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);

            var sampleFile = Path.Combine(workspaceDir, "main.cs");
            File.WriteAllText(sampleFile, "int x = 1;\n");
            var keybindingsPath = Path.Combine(profileDir, "keybindings.json");

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = sampleFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            var received = new List<UserKeybindingsFileChange>();
            shell.UserKeybindingsFileChanged += change => received.Add(change);

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Must never create keybindings.json on disk when absent.
            Assert.False(File.Exists(keybindingsPath));
            Assert.False(shell.UserKeybindingsSnapshot.HasUserOverrides);

            // Create profile/keybindings.json with JSONC comments & custom override.
            const string validKeybindings = """
                [
                  // Bind Alt+Shift+W to toggle word wrap
                  {
                    "key": "alt+shift+w",
                    "command": "editor.action.toggleWordWrap",
                  },
                ]
                """;
            File.WriteAllText(keybindingsPath, validKeybindings, new UTF8Encoding(false));
            await shell.ReloadUserKeybindingsAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);
            Assert.True(shell.LastUserKeybindingsApplyResult.Applied);
            Assert.Contains(received, c => c.Exists);
            var shortcut = shell.GetEffectiveCommandShortcut("editor.action.toggleWordWrap");
            Assert.NotNull(shortcut);
            Assert.Contains("W", shortcut, StringComparison.OrdinalIgnoreCase);

            // Invalid JSONC syntax preserves previous valid user keybindings without modifying disk file.
            const string brokenKeybindings = "[ { \"key\": ";
            File.WriteAllText(keybindingsPath, brokenKeybindings, new UTF8Encoding(false));
            await shell.ReloadUserKeybindingsAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.LastUserKeybindingsApplyResult.PreservedPreviousSnapshot);
            Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);
            Assert.Equal(brokenKeybindings, File.ReadAllText(keybindingsPath));

            // Deleting keybindings.json clears user overrides back to defaults.
            File.Delete(keybindingsPath);
            await shell.ReloadUserKeybindingsAsync();
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.UserKeybindingsSnapshot.HasUserOverrides);
            Assert.True(shell.LastUserKeybindingsApplyResult.ClearedToDefaults);

            // Unmount tears down watcher cleanly; later file edits cannot fire stale events.
            int countBeforeUnmount = received.Count;
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            File.WriteAllText(keybindingsPath, validKeybindings, new UTF8Encoding(false));
            Assert.Null(await shell.ReloadUserKeybindingsAsync());
            Assert.Equal(countBeforeUnmount, received.Count);
        });

    [RealExtensionHostFact]
    public Task RealHostConfiguration_InitialAndHotReloadPushAndExtensionSchemaDefaults_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
            {
                Assert.Fail("Real Extension Host bundle not present.");
                return;
            }

            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-realhost-cfg");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-realhost-cfg");
            var vsixDir = Path.Combine(tempRoot.FullName, "vsix-realhost-cfg");
            Directory.CreateDirectory(Path.Combine(workspaceDir, ".vscode"));
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(vsixDir);

            var csFile = Path.Combine(workspaceDir, "Demo.cs");
            File.WriteAllText(csFile, "int a = 1;\n", new UTF8Encoding(false));

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            var wsSettingsPath = Path.Combine(workspaceDir, ".vscode", "settings.json");
            File.WriteAllText(userSettingsPath, """
                {
                  "awacodeCfg.mode": "userMode"
                }
                """, new UTF8Encoding(false));
            File.WriteAllText(wsSettingsPath, """
                {
                  "awacodeCfg.mode": "wsMode",
                  "[csharp]": {
                    "awacodeCfg.mode": "csMode"
                  }
                }
                """, new UTF8Encoding(false));

            var vsixPath = CreateRealConfigProbeVsix(Path.Combine(vsixDir, "awacode.cfgprobe-1.0.0.vsix"));

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = csFile,
                ProfileDirectory = profileDir,
                ExtensionHostDirectory = bundle.Directory,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            // Install + trust+enable -> extension contributes.configuration defaults synced into Core Configuration!
            var install = await shell.InstallVsixAsync(vsixPath);
            Assert.True(install.Succeeded, install.FailureMessage);
            var extId = install.Extension!.ExtensionId;
            var enable = await shell.TrustAndEnableExtensionAsync(extId);
            Assert.True(enable.Succeeded, enable.FailureMessage);
            await ui.DrainUiAsync(host, shell);

            var desktopInspect = shell.InspectConfiguration("awacodeCfg.mode", new Uri(Path.GetFullPath(csFile)), "csharp");
            Assert.Equal("defaultMode", desktopInspect.DefaultValue?.GetString());
            Assert.Equal("userMode", desktopInspect.UserValue?.GetString());
            Assert.Equal("wsMode", desktopInspect.WorkspaceValue?.GetString());
            Assert.Equal("csMode", desktopInspect.EffectiveValue?.GetString());
            Assert.Equal(7, shell.GetConfigurationValue<int>("awacodeCfg.count"));

            // First command starts real Code OSS 1.150.0 host with initial layered configuration snapshot.
            var initialExecTask = shell.ExecuteExtensionCommandAsync("awacode.cfg.read", [csFile]);
            await ui.PumpWhileWaitingAsync(host, initialExecTask);
            var initialRes = (await initialExecTask).Result;
            var hostGen = shell.ActiveExtensionHostGeneration;
            Assert.True(hostGen > 0);
            Assert.Equal("wsMode", initialRes.GetProperty("globalMode").GetString());
            Assert.Equal("csMode", initialRes.GetProperty("csMode").GetString());
            Assert.Equal(7, initialRes.GetProperty("count").GetInt32());
            Assert.Equal("defaultMode", initialRes.GetProperty("inspectDefault").GetString());
            Assert.Equal("userMode", initialRes.GetProperty("inspectGlobal").GetString());
            Assert.Equal("wsMode", initialRes.GetProperty("inspectWorkspace").GetString());
            Assert.Equal(JsonValueKind.Null, initialRes.GetProperty("inspectGlobalFolder").ValueKind);
            Assert.Equal("wsMode", initialRes.GetProperty("inspectInsideFolder").GetString());
            Assert.Equal("csMode", initialRes.GetProperty("inspectInsideFolderLang").GetString());

            // Live hot reload workspace settings WITHOUT restarting the extension host!
            File.WriteAllText(wsSettingsPath, """
                {
                  "awacodeCfg.mode": "hotReloadedMode",
                  "[csharp]": {
                    "awacodeCfg.mode": "csHotReloadedMode"
                  }
                }
                """, new UTF8Encoding(false));

            var reloadTask = shell.ReloadConfigurationAsync();
            await ui.PumpWhileWaitingAsync(host, reloadTask);
            await reloadTask;
            await shell.FlushConfigurationHostSyncAsync();

            // Execute again -> SAME host generation, onDidChangeConfiguration fired, new values visible!
            var reloadedExecTask = shell.ExecuteExtensionCommandAsync("awacode.cfg.read", [csFile]);
            await ui.PumpWhileWaitingAsync(host, reloadedExecTask);
            var reloadedRes = (await reloadedExecTask).Result;

            Assert.Equal(hostGen, shell.ActiveExtensionHostGeneration);
            Assert.Equal("hotReloadedMode", reloadedRes.GetProperty("globalMode").GetString());
            Assert.Equal("csHotReloadedMode", reloadedRes.GetProperty("csMode").GetString());
            Assert.True(reloadedRes.GetProperty("didChangeCount").GetInt32() >= 1);
            Assert.True(reloadedRes.GetProperty("lastAffectedMode").GetBoolean());

            // Disabling extension revokes its configuration schema definitions cleanly.
            var disable = await shell.DisableExtensionAsync(extId);
            Assert.True(disable.Succeeded, disable.FailureMessage);
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ConfigurationSnapshot.Schema.FindDefinition("awacodeCfg.mode"));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public async Task ConstructAndDisposeWithoutMount_DoesNotThrowOrLeak()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "ws-unmounted");
        var profileDir = Path.Combine(tempRoot.FullName, "prof-unmounted");
        Directory.CreateDirectory(workspaceDir);

        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });

        Assert.NotNull(shell.Configuration);
        Assert.NotNull(shell.ConfigurationSnapshot);
        Assert.False(shell.IsWorkspaceTrusted);
        Assert.True(WorkbenchOptions.FromArgs(["--trust-workspace"]).IsWorkspaceTrusted);
        var hostSnapshot = shell.CaptureHostConfigurationSnapshot();
        Assert.NotNull(hostSnapshot.Defaults);
        Assert.True(hostSnapshot.Defaults.Values.TryGetValue("editor.tabSize", out var defaultTabSize));
        Assert.Equal(4, defaultTabSize.GetInt32());
        Assert.True(hostSnapshot.Defaults.Values.ContainsKey("files.associations"));
        // Never creates profile directory or settings/keybindings files on construction or disposal.
        Assert.False(Directory.Exists(profileDir));

        await shell.DisposeAsync();
        await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LifetimeState.Disposed, shell.WindowScope.State);
        Assert.False(Directory.Exists(profileDir));
    }

    [Fact]
    public Task RealFileSystemWatcher_CreateFromMissingDir_AtomicReplace_DeleteRecreate_AndRapidSaves_HotReloadAutomatically() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-fsw");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-fsw");
            var missingWsVscodeDir = Path.Combine(workspaceDir, ".vscode");
            Directory.CreateDirectory(workspaceDir);
            var sampleFile = Path.Combine(workspaceDir, "main.cs");
            File.WriteAllText(sampleFile, "class Main {}\n", new UTF8Encoding(false));

            var wsSettingsPath = Path.Combine(missingWsVscodeDir, "settings.json");
            var keybindingsPath = Path.Combine(profileDir, "keybindings.json");
            var userSettingsPath = Path.Combine(profileDir, "settings.json");

            // Also verify ProfileKeybindingsWatcher on a genuinely non-existent directory never creates it
            // and automatically detects directory creation + file creation.
            var missingKeybindingsDir = Path.Combine(tempRoot.FullName, "prof-kb-missing-dir");
            var missingDirKbPath = Path.Combine(missingKeybindingsDir, "keybindings.json");
            await using var standaloneApp = new ApplicationScope();
            var standaloneProfile = standaloneApp.GetOrCreateProfile(missingKeybindingsDir);
            var standaloneWin = standaloneApp.CreateWindowScope(standaloneProfile);
            var standaloneSignal = new ChannelSignal<UserKeybindingsFileChange>();
            await using var standaloneWatcher = new ProfileKeybindingsWatcher(
                missingKeybindingsDir,
                standaloneWin,
                standaloneApp.Diagnostics,
                standaloneSignal.Publish,
                TimeSpan.FromMilliseconds(35));
            await standaloneWatcher.StartAsync(startWatching: true);
            Assert.False(Directory.Exists(missingKeybindingsDir));
            Directory.CreateDirectory(missingKeybindingsDir);
            File.WriteAllText(missingDirKbPath, """[{ "key": "alt+shift+z", "command": "editor.action.toggleWordWrap" }]""", new UTF8Encoding(false));
            var createdFromMissingDir = await standaloneSignal.WaitForAsync(c => c.Exists, TimeSpan.FromSeconds(5));
            Assert.Contains("alt+shift+z", createdFromMissingDir.RawJsoncContent ?? "", StringComparison.Ordinal);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = sampleFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(35),
            });

            var keybindingSignal = new ChannelSignal<UserKeybindingsFileChange>();
            var settingsSignal = new ChannelSignal<ConfigurationChangeEvent>();
            shell.UserKeybindingsFileChanged += keybindingSignal.Publish;
            shell.ConfigurationChanged += settingsSignal.Publish;

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Missing workspace/.vscode directory and settings/keybindings files must NOT be created by startup watching.
            Assert.False(Directory.Exists(missingWsVscodeDir));
            Assert.False(File.Exists(userSettingsPath));
            Assert.False(File.Exists(keybindingsPath));

            // 1. Create previously missing workspace/.vscode directory + settings.json + keybindings.json -> OS watcher fires automatically!
            Directory.CreateDirectory(missingWsVscodeDir);
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(wsSettingsPath, """{ "editor.tabSize": 2 }""", new UTF8Encoding(false));
            File.WriteAllText(keybindingsPath, """[{ "key": "alt+shift+k", "command": "editor.action.toggleWordWrap" }]""", new UTF8Encoding(false));

            await ui.PumpWhileWaitingAsync(host, settingsSignal.WaitForAsync(e => e.Snapshot.Get<int>("editor.tabSize") == 2, TimeSpan.FromSeconds(5)));
            await ui.PumpWhileWaitingAsync(host, keybindingSignal.WaitForAsync(c => c.Exists, TimeSpan.FromSeconds(5)));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.ActiveEditor!.TabSize);
            Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);

            // 2. Atomic rename replacement (write temp file -> File.Move overwrite) -> OS watcher picks up cleanly!
            var tempKb = Path.Combine(profileDir, "keybindings.json.tmp");
            File.WriteAllText(tempKb, """[{ "key": "alt+shift+m", "command": "editor.action.toggleMinimap" }]""", new UTF8Encoding(false));
            File.Move(tempKb, keybindingsPath, overwrite: true);

            await ui.PumpWhileWaitingAsync(host, keybindingSignal.WaitForAsync(c => c.Exists && (c.RawJsoncContent?.Contains("toggleMinimap", StringComparison.Ordinal) ?? false), TimeSpan.FromSeconds(5)));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);
            Assert.Contains("M", shell.GetEffectiveCommandShortcut("editor.action.toggleMinimap") ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. Delete -> automatic clear to defaults, then recreate -> automatic re-apply!
            File.Delete(keybindingsPath);
            await ui.PumpWhileWaitingAsync(host, keybindingSignal.WaitForAsync(c => !c.Exists, TimeSpan.FromSeconds(5)));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.UserKeybindingsSnapshot.HasUserOverrides);

            File.WriteAllText(keybindingsPath, """[{ "key": "alt+shift+r", "command": "editor.action.toggleWordWrap" }]""", new UTF8Encoding(false));
            await ui.PumpWhileWaitingAsync(host, keybindingSignal.WaitForAsync(c => c.Exists && (c.RawJsoncContent?.Contains("alt+shift+r", StringComparison.Ordinal) ?? false), TimeSpan.FromSeconds(5)));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);

            // 4. Rapid consecutive saves -> final state must converge to the LAST write (tabSize = 7, never reverted).
            for (int v = 3; v <= 7; v++)
                File.WriteAllText(wsSettingsPath, $$"""{ "editor.tabSize": {{v}} }""", new UTF8Encoding(false));

            await ui.PumpWhileWaitingAsync(host, settingsSignal.WaitForAsync(e => e.Snapshot.Get<int>("editor.tabSize") == 7, TimeSpan.FromSeconds(5)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(7, shell.ActiveEditor!.TabSize);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static string CreateSimpleConfigVsix(
        string outputPath,
        string publisher,
        string name,
        string version,
        string commandId,
        string commandTitle)
    {
        var packageJson = $$"""
            {
              "name": "{{name}}",
              "publisher": "{{publisher}}",
              "version": "{{version}}",
              "engines": { "vscode": "^1.80.0" },
              "main": "./extension.js",
              "activationEvents": ["onCommand:{{commandId}}"],
              "contributes": {
                "commands": [{ "command": "{{commandId}}", "title": "{{commandTitle}}" }]
              }
            }
            """;

        return WriteVsix(outputPath, publisher, name, version, packageJson, "module.exports = { activate() {} };");
    }

    private static string CreateRealConfigProbeVsix(string outputPath)
    {
        const string packageJson = """
            {
              "name": "cfgprobe",
              "publisher": "awacode",
              "version": "1.0.0",
              "engines": { "vscode": "^1.80.0" },
              "main": "./extension.js",
              "activationEvents": ["onCommand:awacode.cfg.read"],
              "contributes": {
                "commands": [
                  { "command": "awacode.cfg.read", "title": "Config Probe: Read" }
                ],
                "configuration": {
                  "title": "AwA Config Probe",
                  "properties": {
                    "awacodeCfg.mode": {
                      "type": "string",
                      "default": "defaultMode",
                      "scope": "language-overridable"
                    },
                    "awacodeCfg.count": {
                      "type": "number",
                      "default": 7,
                      "scope": "resource"
                    }
                  }
                }
              }
            }
            """;

        const string extensionJs = """
            const vscode = require('vscode');
            function activate(context) {
              let didChangeCount = 0;
              let lastAffectedMode = false;
              context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(e => {
                didChangeCount++;
                if (e.affectsConfiguration('awacodeCfg.mode')) {
                  lastAffectedMode = true;
                }
              }));

              context.subscriptions.push(vscode.commands.registerCommand('awacode.cfg.read', async (filePath) => {
                const uri = filePath ? vscode.Uri.file(filePath) : undefined;
                const doc = uri ? await vscode.workspace.openTextDocument(uri) : undefined;
                const globalCfg = vscode.workspace.getConfiguration('awacodeCfg');
                const langCfg = doc ? vscode.workspace.getConfiguration('awacodeCfg', doc) : globalCfg;
                const inspected = globalCfg.inspect('mode') || {};
                const insideInspected = langCfg.inspect('mode') || {};
                return {
                  globalMode: globalCfg.get('mode'),
                  csMode: langCfg.get('mode'),
                  count: globalCfg.get('count'),
                  inspectDefault: inspected.defaultValue ?? null,
                  inspectGlobal: inspected.globalValue ?? null,
                  inspectWorkspace: inspected.workspaceValue ?? null,
                  inspectGlobalFolder: inspected.workspaceFolderValue ?? null,
                  inspectInsideFolder: insideInspected.workspaceFolderValue ?? null,
                  inspectInsideFolderLang: insideInspected.workspaceFolderLanguageValue ?? null,
                  didChangeCount,
                  lastAffectedMode,
                };
              }));
            }
            module.exports = { activate };
            """;

        return WriteVsix(outputPath, "awacode", "cfgprobe", "1.0.0", packageJson, extensionJs);
    }

    private static string WriteVsix(
        string outputPath,
        string publisher,
        string name,
        string version,
        string packageJson,
        string extensionJs)
    {
        if (File.Exists(outputPath))
            File.Delete(outputPath);

        var vsixManifest = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
              <Metadata>
                <Identity Language="en-US" Id="{name}" Version="{version}" Publisher="{publisher}" />
                <DisplayName>{name}</DisplayName>
              </Metadata>
              <Installation>
                <InstallationTarget Id="Microsoft.VisualStudio.Code" />
              </Installation>
              <Assets>
                <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" />
              </Assets>
            </PackageManifest>
            """;

        using var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension.vsixmanifest", vsixManifest);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.js", extensionJs);
        return outputPath;

        static void WriteEntry(ZipArchive zip, string entryName, string content)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); } catch { }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSyncContext = SynchronizationContext.Current;
            using var ui = new UiTestContext();
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "WorkbenchConfigurationTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            SyncContext = new UiContinuationSyncContext(uiQueue);
        }

        public SynchronizationContext SyncContext { get; }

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
                // Queue completed after test finished.
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                await YieldOnUiAsync();
            }
            await YieldOnUiAsync();
            host.Frame();
            host.AdvanceClock(50);
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SyncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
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

            if (bodyTask.IsFaulted)
            {
                var ex = bodyTask.Exception!.InnerExceptions.Count == 1
                    ? bodyTask.Exception.InnerExceptions[0]
                    : bodyTask.Exception;
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
            if (bodyTask.IsCanceled)
                throw new TaskCanceledException(bodyTask);
        }

        public void Dispose()
        {
            activeHost = null;
            uiQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                    // Queue completed after body finished.
                }
            }
        }
    }

    private sealed class ChannelSignal<T>
    {
        private readonly Channel<T> channel = Channel.CreateUnbounded<T>();

        public void Publish(T item) => channel.Writer.TryWrite(item);

        public async Task<T> WaitForAsync(Func<T, bool> predicate, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            await foreach (var item in channel.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
            {
                if (predicate(item))
                    return item;
            }
            throw new TimeoutException("Timed out waiting for matching event.");
        }
    }
}
