using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkspaceTrustTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-ws-trust-");

    // -------------------------------------------------------------------------
    // 1. WorkspaceTrustStore Core Persistence, Canonicalization & Boundary Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WorkspaceTrustStore_BoundarySafeAncestorMatching_PersistenceReload_AndRevokeParent()
    {
        var profileDir = CreateSubdir("profile-store-basic");
        var parentA = CreateSubdir("projects/a");
        var childB = CreateSubdir("projects/a/b");
        var grandChild = CreateSubdir("projects/a/b/c");
        var siblingA2 = CreateSubdir("projects/a2");

        var store = new WorkspaceTrustStore(profileDir);
        Assert.False(store.IsFolderTrusted(parentA));
        Assert.False(store.IsFolderTrusted(childB));
        Assert.Null(store.FindTrustingFolder(childB));

        // Add parentA with trailing separator -> canonicalized and persisted atomically.
        await store.AddTrustedFolderAsync(parentA + Path.DirectorySeparatorChar);
        Assert.True(File.Exists(store.FilePath));
        Assert.True(store.IsFolderTrusted(parentA));
        Assert.True(store.IsFolderTrusted(childB));
        Assert.True(store.IsFolderTrusted(grandChild));
        Assert.False(store.IsFolderTrusted(siblingA2)); // Prefix trap /a vs /a2 must NOT match!

        var canonicalParentA = WorkspaceTrustStore.CanonicalizeFolderPath(parentA);
        Assert.Equal(canonicalParentA, store.FindTrustingFolder(childB));
        Assert.Equal(canonicalParentA, store.FindTrustingFolder(grandChild));
        Assert.Null(store.FindTrustingFolder(siblingA2));

        // Reload in a brand-new WorkspaceTrustStore instance (synchronous frame-0 TryLoadSnapshot).
        var reloaded = new WorkspaceTrustStore(profileDir);
        Assert.True(reloaded.IsFolderTrusted(parentA));
        Assert.True(reloaded.IsFolderTrusted(childB));
        Assert.False(reloaded.IsFolderTrusted(siblingA2));
        Assert.Single(reloaded.GetTrustedFolders());

        // Dismiss siblingA2, verify persisted & cleared when siblingA2 or its parent is trusted.
        await reloaded.MarkFolderDismissedAsync(siblingA2);
        Assert.True(reloaded.IsFolderDismissed(siblingA2));
        var reloaded2 = new WorkspaceTrustStore(profileDir);
        Assert.True(reloaded2.IsFolderDismissed(siblingA2));

        await reloaded2.AddTrustedFolderAsync(Path.GetDirectoryName(siblingA2)!);
        Assert.True(reloaded2.IsFolderTrusted(siblingA2));
        Assert.False(reloaded2.IsFolderDismissed(siblingA2));

        // RevokeTrustForFolderAsync on grandChild removes BOTH parentA and projects/ ancestors so grandChild is untrusted!
        await reloaded2.RevokeTrustForFolderAsync(grandChild);
        Assert.False(reloaded2.IsFolderTrusted(grandChild));
        Assert.False(reloaded2.IsFolderTrusted(childB));
        Assert.False(reloaded2.IsFolderTrusted(parentA));

        var reloaded3 = new WorkspaceTrustStore(profileDir);
        Assert.False(reloaded3.IsFolderTrusted(grandChild));
    }

    [Fact]
    public async Task WorkspaceTrustStore_SymlinkCanonicalization_AndCorruptJsonRecovery()
    {
        var profileDir = CreateSubdir("profile-store-symlink");
        var realTarget = CreateSubdir("real-workspace");
        var symlinkPath = Path.Combine(tempRoot.FullName, "symlink-workspace");

        bool symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(symlinkPath, realTarget);
            symlinkCreated = true;
        }
        catch
        {
            // Platform/permission may disallow symlinks (e.g. non-admin Windows).
        }

        // Write corrupt JSON before loading -> must recover gracefully with empty snapshot.
        var trustFile = Path.Combine(profileDir, "workspace-trust.json");
        Directory.CreateDirectory(profileDir);
        await File.WriteAllTextAsync(trustFile, "{ invalid json ::: not valid", Utf8NoBom);

        var store = new WorkspaceTrustStore(profileDir);
        Assert.Empty(store.GetTrustedFolders());
        Assert.Empty(store.GetDismissedFolders());
        Assert.False(store.IsFolderTrusted(realTarget));

        // Subsequent write succeeds and produces valid schemaVersion=1 JSON.
        await store.AddTrustedFolderAsync(symlinkCreated ? symlinkPath : realTarget);
        Assert.True(store.IsFolderTrusted(realTarget));
        if (symlinkCreated)
        {
            Assert.True(store.IsFolderTrusted(symlinkPath));
            Assert.Equal(
                WorkspaceTrustStore.CanonicalizeFolderPath(realTarget),
                WorkspaceTrustStore.CanonicalizeFolderPath(symlinkPath));
        }

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(trustFile, Utf8NoBom));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("trustedFolders").GetArrayLength());
    }

    [Fact]
    public async Task WorkspaceTrustStore_IsStrictlyIndependentFromExtensionTrustStore()
    {
        var profileDir = CreateSubdir("profile-trust-isolation");
        var wsDir = CreateSubdir("ws-trust-isolation");
        var extEntryDir = CreateSubdir("profile-trust-isolation/extensions/sample.ext-1.0.0");

        var extStore = new ExtensionTrustStore(profileDir);
        var manifest = new ExtensionManifestInfo(
            ExtensionId: "sample.ext",
            Publisher: "sample",
            Name: "ext",
            Version: "1.0.0",
            DisplayName: "Sample Ext",
            Description: null,
            EngineVscodeRange: "^1.85.0",
            TargetPlatform: "universal",
            Main: null,
            Browser: null,
            EntryPointKind: ExtensionEntryPointKind.DeclarativeOnly,
            ActivationEvents: [],
            ExtensionKinds: [],
            ExtensionDependencies: [],
            ExtensionPack: [],
            EnabledApiProposals: [],
            Commands: [],
            ContributedSections: [],
            HasVsixManifest: true);
        var now = DateTimeOffset.UtcNow;
        var extDescriptor = new InstalledExtensionDescriptor(
            ExtensionId: "sample.ext",
            Publisher: "sample",
            Name: "ext",
            Version: "1.0.0",
            DisplayName: "Sample Ext",
            PackageSha256: "deadbeef0123456789abcdef0123456789abcdef0123456789abcdef01234567",
            InstallDirectory: extEntryDir,
            EntryDirectory: extEntryDir,
            ResolvedMainEntryPath: null,
            ResolvedBrowserEntryPath: null,
            EntryPointKind: ExtensionEntryPointKind.DeclarativeOnly,
            Manifest: manifest,
            Commands: [],
            IsEnabled: true,
            Generation: 1,
            Availability: ExtensionAvailabilityStatus.Available,
            AvailabilityReasons: [],
            RollbackTarget: null,
            InstalledAtUtc: now,
            UpdatedAtUtc: now);
        await extStore.TrustAsync(extDescriptor);
        Assert.True(extStore.IsTrusted(extDescriptor));
        Assert.True(File.Exists(Path.Combine(profileDir, "extension-trust.json")));

        var wsStore = new WorkspaceTrustStore(profileDir);
        Assert.NotEqual(Path.Combine(profileDir, "extension-trust.json"), wsStore.FilePath);
        Assert.False(File.Exists(wsStore.FilePath));
        Assert.False(wsStore.IsFolderTrusted(wsDir));
    }

    [Fact]
    public void WorkbenchOptions_WorkspaceTrustStartupPromptFlags_WorkAsExpected()
    {
        var defaultOptions = new WorkbenchOptions();
        Assert.False(defaultOptions.IsWorkspaceTrusted);
        Assert.False(defaultOptions.EnableWorkspaceTrustStartupPrompt);

        var cliDefault = WorkbenchOptions.FromArgs([]);
        Assert.False(cliDefault.IsWorkspaceTrusted);
        Assert.True(cliDefault.EnableWorkspaceTrustStartupPrompt);

        var cliDisabled = WorkbenchOptions.FromArgs(["--no-trust-prompt"]);
        Assert.False(cliDisabled.EnableWorkspaceTrustStartupPrompt);

        var cliTrusted = WorkbenchOptions.FromArgs(["--trust-workspace"]);
        Assert.True(cliTrusted.IsWorkspaceTrusted);
        Assert.True(cliTrusted.EnableWorkspaceTrustStartupPrompt);
    }

    // -------------------------------------------------------------------------
    // 2. Startup Prompt Policy (once / always / never), Status Badge & Banner
    // -------------------------------------------------------------------------

    [Fact]
    public Task StartupPrompt_Deny_PersistsDismissal_HonorsOnceAlwaysNever_AndStatusBadgeReopensModal() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-startup-policy");
            var wsDir = CreateSubdir("ws-policy-alpha");
            WriteFile(wsDir, "README.md", "# Alpha\n");

            // --- Mount #1: default startupPrompt = "once" -> auto-opens Workspace Trust modal ---
            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, enableStartupPrompt: true);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsWorkspaceTrusted);
                Assert.Single(host.FindAllBySlot("workspace-trust-folder-path"));
                Assert.Single(host.FindAllBySlot("workspace-trust-parent-checkbox"));
                Assert.Single(host.FindAllBySlot("status-workspace-trust"));
                Assert.Single(host.FindAllBySlot("restricted-mode-banner"));

                // Click "否，我不信任此作者" -> closes modal, stays in Restricted Mode, records dismissal.
                var denyBtn = host.FindAllBySlot("workspace-trust-deny").Single();
                host.Click(denyBtn);
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 0);
                await ui.WaitUntilAsync(host, () => shell.WorkspaceTrustStore.IsFolderDismissed(wsDir));
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsWorkspaceTrusted);
                Assert.Single(host.FindAllBySlot("status-workspace-trust"));
                Assert.Single(host.FindAllBySlot("restricted-mode-banner"));

                // Clicking status bar "受限模式" badge re-opens Workspace Trust modal!
                host.Click(host.FindAllBySlot("status-workspace-trust").Single());
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);

                // Dismissing top banner hides only the banner, keeping the status bar badge.
                host.Click(host.FindAllBySlot("workspace-trust-deny").Single());
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 0);
                host.Click(host.FindAllBySlot("restricted-banner-dismiss").Single());
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("restricted-mode-banner").Count == 0);
                Assert.Single(host.FindAllBySlot("status-workspace-trust"));
            }

            // --- Mount #2: same folder, same profile, startupPrompt = "once" -> must NOT re-prompt ---
            using (var host2 = new ArcTestHost(1360, 840))
            {
                var shell2 = CreateWorkbench(profileDir, wsDir, enableStartupPrompt: true);
                host2.Mount(shell2);
                await ui.DrainUiAsync(host2, shell2);
                await Task.Delay(120);
                await ui.DrainUiAsync(host2, shell2);

                Assert.False(shell2.IsWorkspaceTrusted);
                Assert.Empty(host2.FindAllBySlot("workspace-trust-dialog"));
                Assert.Single(host2.FindAllBySlot("status-workspace-trust"));
                Assert.Single(host2.FindAllBySlot("restricted-mode-banner"));
            }

            // --- Mount #3: startupPrompt = "always" -> MUST re-prompt even after dismissal ---
            WriteFile(profileDir, "settings.json", """
                {
                  "security.workspace.trust.startupPrompt": "always"
                }
                """);
            using (var host3 = new ArcTestHost(1360, 840))
            {
                var shell3 = CreateWorkbench(profileDir, wsDir, enableStartupPrompt: true);
                host3.Mount(shell3);
                await ui.WaitUntilAsync(host3, () => host3.FindAllBySlot("workspace-trust-dialog").Count == 1);
                Assert.False(shell3.IsWorkspaceTrusted);
            }

            // --- Mount #4: startupPrompt = "never" on a brand-new folder -> must NOT auto-prompt ---
            var wsNever = CreateSubdir("ws-policy-never");
            WriteFile(wsNever, "main.txt", "hello\n");
            WriteFile(profileDir, "settings.json", """
                {
                  "security.workspace.trust.startupPrompt": "never"
                }
                """);
            using (var host4 = new ArcTestHost(1360, 840))
            {
                var shell4 = CreateWorkbench(profileDir, wsNever, enableStartupPrompt: true);
                host4.Mount(shell4);
                await ui.DrainUiAsync(host4, shell4);
                await Task.Delay(120);
                await ui.DrainUiAsync(host4, shell4);

                Assert.False(shell4.IsWorkspaceTrusted);
                Assert.Empty(host4.FindAllBySlot("workspace-trust-dialog"));
                Assert.Single(host4.FindAllBySlot("status-workspace-trust"));
            }
        });

    // -------------------------------------------------------------------------
    // 3. Parent Folder Checkbox, Persistence Across Siblings & Settings Management
    // -------------------------------------------------------------------------

    [Fact]
    public Task ParentFolderTrust_PersistsAndAutoTrustsSibling_AndSettingsCanRevokeTrustedFolder() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-parent-trust");
            var parentDir = CreateSubdir("org-repos");
            var projectA = CreateSubdir("org-repos/project-a");
            var projectB = CreateSubdir("org-repos/project-b");
            WriteFile(projectA, "a.cs", "class A {}\n");
            WriteFile(projectB, "b.cs", "class B {}\n");

            // Mount projectA -> check parent checkbox -> confirm trust.
            using (var host1 = new ArcTestHost(1360, 840))
            {
                var shell1 = CreateWorkbench(profileDir, projectA, enableStartupPrompt: true);
                host1.Mount(shell1);
                await ui.WaitUntilAsync(host1, () => host1.FindAllBySlot("workspace-trust-dialog").Count == 1);

                var parentCheckbox = host1.FindAllBySlot("workspace-trust-parent-checkbox").Single();
                host1.Click(parentCheckbox);
                await ui.DrainUiAsync(host1, shell1);
                Assert.Equal("true", parentCheckbox.GetAttribute("aria-checked"));

                host1.Click(host1.FindAllBySlot("workspace-trust-confirm").Single());
                await ui.WaitUntilAsync(host1, () =>
                    shell1.IsWorkspaceTrusted &&
                    host1.FindAllBySlot("workspace-trust-dialog").Count == 0 &&
                    host1.FindAllBySlot("status-workspace-trust").Count == 0);
                await ui.DrainUiAsync(host1, shell1);

                Assert.Empty(host1.FindAllBySlot("restricted-mode-banner"));
                Assert.True(shell1.WorkspaceTrustStore.IsFolderTrusted(parentDir));
                Assert.True(shell1.WorkspaceTrustStore.IsFolderTrusted(projectB));
            }

            // Mount sibling projectB in the same profile -> starts trusted immediately with ZERO popup!
            using (var host2 = new ArcTestHost(1360, 840))
            {
                var shell2 = CreateWorkbench(profileDir, projectB, enableStartupPrompt: true);
                host2.Mount(shell2);
                await ui.DrainUiAsync(host2, shell2);
                await Task.Delay(120);
                await ui.DrainUiAsync(host2, shell2);

                Assert.True(shell2.IsWorkspaceTrusted);
                Assert.Empty(host2.FindAllBySlot("workspace-trust-dialog"));
                Assert.Empty(host2.FindAllBySlot("status-workspace-trust"));

                // Running workbench.action.manageTrust while already trusted opens Settings Modal filtered to security.workspace.trust.
                await ui.PumpWhileWaitingAsync(host2, shell2.DispatchCommandAsync("workbench.action.manageTrust", CommandOrigin.Palette).AsTask());
                await ui.WaitUntilAsync(host2, () => host2.FindAllBySlot("settings-workspace-trust").Count == 1);
                await ui.DrainUiAsync(host2, shell2);

                Assert.Equal("true", host2.FindAllBySlot("settings-trust-badge").Single().GetAttribute("data-trusted"));
                Assert.Single(host2.FindAllBySlot("settings-trust-ancestor-note"));
                var trustedRows = host2.FindAllBySlot("settings-trusted-folder-row");
                Assert.Single(trustedRows);

                // Click remove ("×") on the parent trusted folder -> revokes trust and downgrades to Restricted Mode!
                var removeBtn = host2.FindAllBySlot("settings-trusted-folder-remove").Single();
                var removeRect = removeBtn.GetBoundingClientRect();
                host2.Click(removeBtn);
                await ui.WaitUntilAsync(
                    host2,
                    () => !shell2.IsWorkspaceTrusted &&
                          host2.FindAllBySlot("settings-trusted-folder-row").Count == 0,
                    failureMessage: () =>
                        $"removeRect=({removeRect.X:F1},{removeRect.Y:F1},{removeRect.Width:F1}x{removeRect.Height:F1}), " +
                        $"IsTrusted={shell2.IsWorkspaceTrusted}, storeCount={shell2.WorkspaceTrustStore.GetTrustedFolders().Count}, " +
                        $"rows={host2.FindAllBySlot("settings-trusted-folder-row").Count}");
                await ui.DrainUiAsync(host2, shell2);

                Assert.Equal("false", host2.FindAllBySlot("settings-trust-badge").Single().GetAttribute("data-trusted"));
                Assert.Single(host2.FindAllBySlot("status-workspace-trust"));
            }
        });

    // -------------------------------------------------------------------------
    // 4. security.workspace.trust.enabled = false Auto-Trusts Without Popup
    // -------------------------------------------------------------------------

    [Fact]
    public Task WorkspaceTrustDisabledSetting_AutoTrustsWithoutPopup() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-trust-disabled");
            var wsDir = CreateSubdir("ws-trust-disabled");
            WriteFile(wsDir, "index.ts", "export const x = 1;\n");
            WriteFile(profileDir, "settings.json", """
                {
                  "security.workspace.trust.enabled": false
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, enableStartupPrompt: true);
            host.Mount(shell);

            await ui.WaitUntilAsync(host, () => shell.IsWorkspaceTrusted);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsWorkspaceTrusted);
            Assert.Empty(host.FindAllBySlot("workspace-trust-dialog"));
            Assert.Empty(host.FindAllBySlot("status-workspace-trust"));
            Assert.Empty(host.FindAllBySlot("restricted-mode-banner"));
        });

    // -------------------------------------------------------------------------
    // 5. Debug & Tasks One-Click Trust + Programmatic Fail-Closed Preservation
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugAndTasks_UiTriggerPromptsWorkspaceTrust_AndConfirmContinues_WhileProgrammaticApiStaysFailClosed() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-debug-tasks-trust");
            var wsDir = CreateSubdir("ws-debug-tasks-trust");
            WriteFile(wsDir, "app.py", "print('ok')\n");
            WriteFile(wsDir, ".vscode/launch.json", """
                {
                  "version": "0.2.0",
                  "configurations": [
                    {
                      "name": "Test: Sample",
                      "type": "trust-test-adapter",
                      "request": "launch",
                      "program": "${workspaceFolder}/app.py"
                    }
                  ]
                }
                """);
            WriteFile(wsDir, ".vscode/tasks.json", """
                {
                  "version": "2.0.0",
                  "tasks": [
                    {
                      "label": "echo-build",
                      "type": "shell",
                      "command": "echo build-ok",
                      "group": { "kind": "build", "isDefault": true }
                    }
                  ]
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, enableStartupPrompt: false, initialSidebarView: "debug");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsWorkspaceTrusted);
            Assert.Empty(host.FindAllBySlot("workspace-trust-dialog"));

            // 1. Programmatic APIs MUST remain 100% fail-closed without popping a modal!
            var debugBlocked = await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync());
            Assert.False(debugBlocked);
            Assert.Empty(host.FindAllBySlot("workspace-trust-dialog"));

            var taskBlocked = await ui.PumpWhileWaitingAsync(host, shell.RunDefaultBuildTaskAsync());
            Assert.False(taskBlocked.Succeeded);
            Assert.Empty(host.FindAllBySlot("workspace-trust-dialog"));

            // 2. Clicking Debug Start in UI opens Workspace Trust dialog; denying reveals inline "信任此工作区" button in feedback banner!
            var startBtn = host.FindAllBySlot("debug-action-start").Single();
            host.Click(startBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);
            Assert.False(shell.IsWorkspaceTrusted);

            host.Click(host.FindAllBySlot("workspace-trust-deny").Single());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 0);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("debug-trust-workspace-btn").Count == 1);

            // 3. Tasks UI command also opens Workspace Trust dialog when untrusted.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.tasks.runTask", CommandOrigin.Palette).AsTask());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);
            host.Click(host.FindAllBySlot("workspace-trust-deny").Single());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 0);

            // 4. Manage Trust command opens Workspace Trust dialog when untrusted.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.manageTrust", CommandOrigin.Palette).AsTask());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);
            host.Click(host.FindAllBySlot("workspace-trust-deny").Single());
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 0);

            // 5. Clicking inline debug "信任此工作区" button -> confirm -> trusts workspace, hides badge, and invokes debug start!
            var inlineTrustBtn = host.FindAllBySlot("debug-trust-workspace-btn").Single();
            host.Click(inlineTrustBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("workspace-trust-dialog").Count == 1);

            host.Click(host.FindAllBySlot("workspace-trust-confirm").Single());
            await ui.WaitUntilAsync(host, () =>
                shell.IsWorkspaceTrusted &&
                host.FindAllBySlot("workspace-trust-dialog").Count == 0 &&
                host.FindAllBySlot("status-workspace-trust").Count == 0);
            // Because onTrustedAction re-invoked TriggerStartDebuggingFromUi after trusting,
            // debug start now proceeds past the Workspace Trust gate and reports the adapter lookup error (not untrusted).
            await ui.WaitUntilAsync(host, () =>
                !string.IsNullOrWhiteSpace(shell.DebugFeedbackMessageState.Peek()) &&
                !shell.DebugFeedbackMessageState.Peek()!.Contains("未受信任", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.WorkspaceTrustStore.IsFolderTrusted(wsDir));
            Assert.Empty(host.FindAllBySlot("debug-trust-workspace-btn"));

            // Clean up any debug session if auto-started.
            if (shell.GetActiveDebugSessionCount() > 0)
                await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync().ContinueWith(_ => true));
        });

    [Fact]
    public Task SingleFileLaunchViaFromArgs_StartsRestrictedWithoutBlockingStartupModal() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-single-file-launch");
            var wsDir = CreateSubdir("ws-single-file-launch");
            var filePath = WriteFile(wsDir, "notes.txt", "hello world\n");

            using var host = new ArcTestHost(1360, 840);
            var opts = WorkbenchOptions.FromArgs(["--profile", profileDir, "--no-ext-host", filePath]) with
            {
                DisableConfigurationWatching = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            };
            Assert.True(opts.EnableWorkspaceTrustStartupPrompt);

            var shell = new Workbench(opts);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await Task.Delay(120);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsWorkspaceTrusted);
            Assert.Empty(host.FindAllBySlot("workspace-trust-dialog"));
            Assert.Single(host.FindAllBySlot("status-workspace-trust"));
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string CreateSubdir(string relativePath)
    {
        var full = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(full);
        return full;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string workspaceDir,
        bool isTrusted = false,
        bool enableStartupPrompt = false,
        string? initialSidebarView = null) =>
        new(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            EnableWorkspaceTrustStartupPrompt = enableStartupPrompt,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "WorkspaceTrustUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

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
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null,
            Func<string>? failureMessage = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            Assert.True(condition(), failureMessage?.Invoke() ?? "Condition did not become true before timeout.");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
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
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
