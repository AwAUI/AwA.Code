using System.Text.Json;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Tests;

public sealed class VsixContributionsTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-vsix-contrib-");

    [Fact]
    public async Task CommandsEnablementKeybindingsObjectAndArrayPlatformAndArgsAreParsedAndPersisted()
    {
        var singleObjKbVsix = workspace.CreateRawZip("kb-single.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "Acme",
                  "name": "KbSingle",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [
                      {
                        "command": "acme.kb.single",
                        "title": "Single Action",
                        "category": "Acme",
                        "shortTitle": "Single",
                        "enablement": "editorTextFocus && !editorReadonly"
                      }
                    ],
                    "keybindings": {
                      "command": "acme.kb.single",
                      "key": "ctrl+alt+s",
                      "mac": "cmd+alt+s",
                      "win": "ctrl+shift+s",
                      "linux": "ctrl+alt+l",
                      "when": "editorTextFocus",
                      "args": { "mode": "fast", "count": 3 }
                    }
                  }
                }
                """);
        });

        var arrayKbVsix = workspace.CreateRawZip("kb-array.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "Acme",
                  "name": "KbArray",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [
                      { "command": "acme.kb.first", "title": "First" },
                      { "command": "acme.kb.second", "title": "Second" }
                    ],
                    "keybindings": [
                      {
                        "command": "acme.kb.first",
                        "key": "f9",
                        "when": "editorTextFocus",
                        "args": ["alpha", 2, true]
                      },
                      {
                        "command": "acme.kb.second",
                        "mac": "cmd+k cmd+s",
                        "when": "editorHasSelection"
                      }
                    ]
                  }
                }
                """);
        });

        var profileDir = workspace.CreateProfileDirectory("kb-profile");

        using (var manager = CreateManager(profileDir))
        {
            var r1 = await manager.InstallAsync(singleObjKbVsix, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(r1.Succeeded, r1.FailureMessage);

            var r2 = await manager.InstallAsync(arrayKbVsix, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(r2.Succeeded, r2.FailureMessage);

            VerifyKeybindingState(manager.GetSnapshot());
        }

        // Restart recovery must preserve enablement, keybindings, platform bindings, when, args, and generations.
        using (var restarted = CreateManager(profileDir))
        {
            var snap = await restarted.LoadAsync();
            VerifyKeybindingState(snap);
        }

        static void VerifyKeybindingState(ExtensionCatalogSnapshot snap)
        {
            var cmd = snap.FindAvailableCommand("acme.kb.single");
            Assert.NotNull(cmd);
            Assert.Equal("editorTextFocus && !editorReadonly", cmd.Enablement);
            Assert.Equal("Single", cmd.ShortTitle);
            Assert.Equal("Acme: Single Action", cmd.QualifiedTitle);
            Assert.True(cmd.OwnerGeneration > 0);

            var singleKbs = snap.GetAvailableKeybindingsForCommand("acme.kb.single");
            var singleKb = Assert.Single(singleKbs);
            Assert.Equal("acme.kbsingle", singleKb.ExtensionId);
            Assert.Equal("ctrl+alt+s", singleKb.Key);
            Assert.Equal("cmd+alt+s", singleKb.Mac);
            Assert.Equal("ctrl+shift+s", singleKb.Win);
            Assert.Equal("ctrl+alt+l", singleKb.Linux);
            Assert.Equal("cmd+alt+s", singleKb.GetKeyForPlatform("darwin-arm64"));
            Assert.Equal("ctrl+shift+s", singleKb.GetKeyForPlatform("win32-x64"));
            Assert.Equal("ctrl+alt+l", singleKb.GetKeyForPlatform("linux-x64"));
            Assert.Equal("ctrl+alt+l", singleKb.GetKeyForPlatform("alpine-arm64"));
            Assert.Equal("ctrl+alt+s", singleKb.GetKeyForPlatform("universal"));
            Assert.Equal("editorTextFocus", singleKb.When);
            Assert.NotNull(singleKb.ArgsJson);
            using (var argsDoc = JsonDocument.Parse(singleKb.ArgsJson))
            {
                Assert.Equal("fast", argsDoc.RootElement.GetProperty("mode").GetString());
                Assert.Equal(3, argsDoc.RootElement.GetProperty("count").GetInt32());
            }

            var firstKb = Assert.Single(snap.GetAvailableKeybindingsForCommand("acme.kb.first"));
            Assert.Equal("f9", firstKb.Key);
            Assert.Equal("f9", firstKb.GetKeyForPlatform("darwin-arm64"));
            Assert.Equal(0, firstKb.DeclarationOrder);
            Assert.NotNull(firstKb.ArgsJson);
            using (var arrDoc = JsonDocument.Parse(firstKb.ArgsJson))
            {
                Assert.Equal(3, arrDoc.RootElement.GetArrayLength());
                Assert.Equal("alpha", arrDoc.RootElement[0].GetString());
            }

            var secondKb = Assert.Single(snap.GetAvailableKeybindingsForCommand("acme.kb.second"));
            Assert.Null(secondKb.Key);
            Assert.Equal("cmd+k cmd+s", secondKb.Mac);
            Assert.Equal("cmd+k cmd+s", secondKb.GetKeyForPlatform("darwin-arm64"));
            Assert.Null(secondKb.GetKeyForPlatform("win32-x64"));
            Assert.Equal(1, secondKb.DeclarationOrder);
        }
    }

    [Fact]
    public async Task MenusEditorContextCommandPaletteSubmenusAndNumericGroupSortingWorkGenerally()
    {
        // Deliberately declare submenu items out of numeric order (@14, @2, @10, @1, ...) to verify numeric sorting.
        var menuVsix = workspace.CreateRawZip("menus-numeric.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "Acme",
                  "name": "OpsMenu",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [
                      { "command": "ops.item1", "title": "Op 1" },
                      { "command": "ops.item2", "title": "Op 2" },
                      { "command": "ops.item3", "title": "Op 3" },
                      { "command": "ops.item4", "title": "Op 4" },
                      { "command": "ops.item5", "title": "Op 5" },
                      { "command": "ops.item6", "title": "Op 6" },
                      { "command": "ops.item7", "title": "Op 7" },
                      { "command": "ops.item8", "title": "Op 8" },
                      { "command": "ops.item9", "title": "Op 9" },
                      { "command": "ops.item10", "title": "Op 10" },
                      { "command": "ops.item11", "title": "Op 11" },
                      { "command": "ops.item12", "title": "Op 12" },
                      { "command": "ops.item13", "title": "Op 13" },
                      { "command": "ops.item14", "title": "Op 14" },
                      { "command": "ops.nav", "title": "Nav First" },
                      { "command": "ops.unordered", "title": "Unordered Tail" },
                      { "command": "ops.hidden", "title": "Hidden From Palette" }
                    ],
                    "keybindings": [
                      { "command": "ops.item1", "key": "f9", "when": "editorTextFocus" }
                    ],
                    "submenus": [
                      {
                        "id": "ops.submenu",
                        "label": "Operations",
                        "icon": { "light": "./icons/light.svg", "dark": "./icons/dark.svg" }
                      },
                      {
                        "id": "ops.simple",
                        "label": "Simple",
                        "icon": "$(list-ordered)"
                      }
                    ],
                    "menus": {
                      "editor/context": [
                        {
                          "submenu": "ops.submenu",
                          "when": "editorTextFocus && !editorReadonly",
                          "group": "opsGroup@2"
                        },
                        {
                          "command": "ops.item1",
                          "alt": "ops.item2",
                          "when": "editorTextFocus && !editorReadonly",
                          "group": "opsGroup@1"
                        }
                      ],
                      "commandPalette": [
                        {
                          "command": "ops.hidden",
                          "when": "false"
                        }
                      ],
                      "ops.submenu": [
                        { "command": "ops.unordered", "group": "2_ops" },
                        { "command": "ops.item14", "group": "2_ops@14" },
                        { "command": "ops.item2", "group": "2_ops@2" },
                        { "command": "ops.item10", "group": "2_ops@10" },
                        { "command": "ops.item1", "group": "2_ops@1" },
                        { "command": "ops.item11", "group": "2_ops@11" },
                        { "command": "ops.item9", "group": "2_ops@9" },
                        { "command": "ops.item3", "group": "2_ops@3" },
                        { "command": "ops.item12", "group": "2_ops@12" },
                        { "command": "ops.item4", "group": "2_ops@4" },
                        { "command": "ops.item13", "group": "2_ops@13" },
                        { "command": "ops.item5", "group": "2_ops@5" },
                        { "command": "ops.item8", "group": "2_ops@8" },
                        { "command": "ops.item6", "group": "2_ops@6" },
                        { "command": "ops.item7", "group": "2_ops@7" },
                        { "command": "ops.nav", "group": "navigation@1" }
                      ]
                    }
                  }
                }
                """);
        });

        using var manager = CreateManager();

        // Disabled right after install: zero available keybindings/menus/submenus.
        var installed = await manager.InstallAsync(menuVsix);
        Assert.True(installed.Succeeded, installed.FailureMessage);
        Assert.Empty(installed.Snapshot.AvailableKeybindings);
        Assert.Empty(installed.Snapshot.AvailableMenus);
        Assert.Empty(installed.Snapshot.AvailableSubmenus);
        Assert.Empty(installed.Snapshot.GetAvailableMenuItems("editor/context"));

        // Explicit enable publishes all contributions with live OwnerGeneration and exact numeric ordering.
        var enabled = await manager.EnableAsync("acme.opsmenu");
        Assert.True(enabled.Succeeded, enabled.FailureMessage);
        var snap = enabled.Snapshot;
        var ext = enabled.Extension!;

        var f9 = Assert.Single(snap.AvailableKeybindings);
        Assert.Equal("ops.item1", f9.CommandId);
        Assert.Equal("f9", f9.Key);
        Assert.Equal("editorTextFocus", f9.When);
        Assert.Equal(ext.Generation, f9.OwnerGeneration);

        var ctxItems = snap.GetAvailableMenuItems("editor/context");
        Assert.Equal(2, ctxItems.Count);
        Assert.Equal(ExtensionMenuItemKind.Command, ctxItems[0].Kind);
        Assert.Equal("ops.item1", ctxItems[0].CommandId);
        Assert.Equal("ops.item2", ctxItems[0].AltCommandId);
        Assert.Equal("editorTextFocus && !editorReadonly", ctxItems[0].When);
        Assert.Equal("opsGroup", ctxItems[0].GroupName);
        Assert.Equal(1, ctxItems[0].GroupOrder);
        Assert.Equal(ext.Generation, ctxItems[0].OwnerGeneration);

        Assert.Equal(ExtensionMenuItemKind.Submenu, ctxItems[1].Kind);
        Assert.Equal("ops.submenu", ctxItems[1].SubmenuId);
        Assert.Equal("editorTextFocus && !editorReadonly", ctxItems[1].When);
        Assert.Equal("opsGroup", ctxItems[1].GroupName);
        Assert.Equal(2, ctxItems[1].GroupOrder);

        var paletteItems = snap.GetAvailableMenuItems("commandPalette");
        var hiddenPalette = Assert.Single(paletteItems);
        Assert.Equal("ops.hidden", hiddenPalette.CommandId);
        Assert.Equal("false", hiddenPalette.When);

        var submenu = snap.FindAvailableSubmenu("ops.submenu");
        Assert.NotNull(submenu);
        Assert.Equal("Operations", submenu.Label);
        Assert.Equal("./icons/light.svg", submenu.IconLight);
        Assert.Equal("./icons/dark.svg", submenu.IconDark);
        Assert.Equal(ext.Generation, submenu.OwnerGeneration);

        var simpleSub = snap.FindAvailableSubmenu("ops.simple");
        Assert.NotNull(simpleSub);
        Assert.Equal("$(list-ordered)", simpleSub.Icon);

        var subItems = snap.GetAvailableMenuItems("ops.submenu");
        Assert.Equal(16, subItems.Count);
        Assert.Equal("ops.nav", subItems[0].CommandId);
        for (int i = 1; i <= 14; i++)
        {
            Assert.Equal($"ops.item{i}", subItems[i].CommandId);
            Assert.Equal("2_ops", subItems[i].GroupName);
            Assert.Equal(i, subItems[i].GroupOrder);
        }
        Assert.Equal("ops.unordered", subItems[15].CommandId);
        Assert.Null(subItems[15].GroupOrder);
    }

    [Fact]
    public async Task UpgradeRollbackDisableUninstallUpdateOwnerGenerationAndPurgeStaleContributions()
    {
        var v1 = workspace.CreateRawZip("gen-v1.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "genext",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "acme.v1.cmd", "title": "V1", "enablement": "editorTextFocus" }],
                    "keybindings": [{ "command": "acme.v1.cmd", "key": "f8", "when": "editorTextFocus" }],
                    "submenus": [{ "id": "acme.v1.sub", "label": "V1 Sub" }],
                    "menus": {
                      "editor/context": [{ "submenu": "acme.v1.sub", "group": "g@1" }],
                      "acme.v1.sub": [{ "command": "acme.v1.cmd", "group": "g@1" }]
                    }
                  }
                }
                """);
        });

        var v2 = workspace.CreateRawZip("gen-v2.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "genext",
                  "version": "2.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "acme.v2.cmd", "title": "V2", "enablement": "editorHasSelection" }],
                    "keybindings": [{ "command": "acme.v2.cmd", "key": "f9", "when": "editorTextFocus" }],
                    "submenus": [{ "id": "acme.v2.sub", "label": "V2 Sub" }],
                    "menus": {
                      "editor/context": [{ "submenu": "acme.v2.sub", "group": "g@1" }],
                      "acme.v2.sub": [{ "command": "acme.v2.cmd", "group": "g@1" }]
                    }
                  }
                }
                """);
        });

        var profileDir = workspace.CreateProfileDirectory("gen-profile");
        using var manager = CreateManager(profileDir);

        Assert.True((await manager.InstallAsync(v1)).Succeeded);
        var en1 = await manager.EnableAsync("acme.genext");
        Assert.True(en1.Succeeded);
        long g1 = en1.Extension!.Generation;
        Assert.Single(en1.Snapshot.AvailableCommands, c => c.CommandId == "acme.v1.cmd" && c.OwnerGeneration == g1);
        Assert.Single(en1.Snapshot.AvailableKeybindings, k => k.CommandId == "acme.v1.cmd" && k.OwnerGeneration == g1);
        Assert.Single(en1.Snapshot.AvailableSubmenus, s => s.SubmenuId == "acme.v1.sub" && s.OwnerGeneration == g1);
        Assert.Equal(2, en1.Snapshot.AvailableMenus.Count);
        Assert.All(en1.Snapshot.AvailableMenus, m => Assert.Equal(g1, m.OwnerGeneration));

        // Upgrade (hash change => disabled by default): zero v1 or v2 items exposed.
        var up = await manager.UpgradeAsync("acme.genext", v2);
        Assert.True(up.Succeeded);
        Assert.True(up.Extension!.Generation > g1);
        Assert.Empty(up.Snapshot.AvailableCommands);
        Assert.Empty(up.Snapshot.AvailableKeybindings);
        Assert.Empty(up.Snapshot.AvailableMenus);
        Assert.Empty(up.Snapshot.AvailableSubmenus);

        // Enable v2: only v2 items appear with new incremented generation.
        var en2 = await manager.EnableAsync("acme.genext");
        Assert.True(en2.Succeeded);
        long g2 = en2.Extension!.Generation;
        Assert.True(g2 > up.Extension.Generation);
        Assert.Null(en2.Snapshot.FindAvailableCommand("acme.v1.cmd"));
        Assert.Null(en2.Snapshot.FindAvailableSubmenu("acme.v1.sub"));
        Assert.Single(en2.Snapshot.AvailableCommands, c => c.CommandId == "acme.v2.cmd" && c.OwnerGeneration == g2);
        Assert.Single(en2.Snapshot.AvailableKeybindings, k => k.CommandId == "acme.v2.cmd" && k.Key == "f9" && k.OwnerGeneration == g2);
        Assert.Single(en2.Snapshot.AvailableSubmenus, s => s.SubmenuId == "acme.v2.sub" && s.OwnerGeneration == g2);
        Assert.All(en2.Snapshot.AvailableMenus, m => Assert.Equal(g2, m.OwnerGeneration));

        // Rollback to v1: generation increments again, v2 items completely gone, v1 restored.
        var rb = await manager.RollbackAsync("acme.genext");
        Assert.True(rb.Succeeded);
        long g3 = rb.Extension!.Generation;
        Assert.True(g3 > g2);
        Assert.Null(rb.Snapshot.FindAvailableCommand("acme.v2.cmd"));
        Assert.Null(rb.Snapshot.FindAvailableSubmenu("acme.v2.sub"));
        Assert.Single(rb.Snapshot.AvailableCommands, c => c.CommandId == "acme.v1.cmd" && c.OwnerGeneration == g3);
        Assert.Single(rb.Snapshot.AvailableKeybindings, k => k.CommandId == "acme.v1.cmd" && k.Key == "f8" && k.OwnerGeneration == g3);
        Assert.Single(rb.Snapshot.AvailableSubmenus, s => s.SubmenuId == "acme.v1.sub" && s.OwnerGeneration == g3);
        Assert.All(rb.Snapshot.AvailableMenus, m => Assert.Equal(g3, m.OwnerGeneration));

        // Disable: clears all available contributions immediately.
        var dis = await manager.DisableAsync("acme.genext");
        Assert.True(dis.Succeeded);
        Assert.True(dis.Extension!.Generation > g3);
        Assert.Empty(dis.Snapshot.AvailableCommands);
        Assert.Empty(dis.Snapshot.AvailableKeybindings);
        Assert.Empty(dis.Snapshot.AvailableMenus);
        Assert.Empty(dis.Snapshot.AvailableSubmenus);

        // Re-enable then uninstall: clears all contributions persistently across reload.
        Assert.True((await manager.EnableAsync("acme.genext")).Succeeded);
        var un = await manager.UninstallAsync("acme.genext");
        Assert.True(un.Succeeded);
        Assert.Empty(un.Snapshot.AvailableCommands);
        Assert.Empty(un.Snapshot.AvailableKeybindings);
        Assert.Empty(un.Snapshot.AvailableMenus);
        Assert.Empty(un.Snapshot.AvailableSubmenus);

        using var reloaded = CreateManager(profileDir);
        var afterReload = await reloaded.LoadAsync();
        Assert.Empty(afterReload.Extensions);
        Assert.Empty(afterReload.AvailableKeybindings);
        Assert.Empty(afterReload.AvailableMenus);
        Assert.Empty(afterReload.AvailableSubmenus);
    }

    [Theory]
    [InlineData("""{ "command": "cline.generateGitCommitMessage", "when": "scmProvider == git" }""", false)]
    [InlineData("""
        [
          { "command": "cline.generateGitCommitMessage" },
          { "command": "cline.otherCommand", "mac": "cmd+f9" }
        ]
        """, true)]
    public async Task KeybindingWithoutDefaultShortcutDoesNotBlockExtension(string keybindings, bool hasPlatformShortcut)
    {
        var vsix = workspace.CreateRawZip("unbound-cline.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", $$"""
                {
                  "publisher": "acme",
                  "name": "unbound-cline",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "cline.generateGitCommitMessage", "title": "Generate commit message" }],
                    "keybindings": {{keybindings}}
                  }
                }
                """);
        });

        using var manager = CreateManager();
        var inspected = await manager.InspectVsixAsync(vsix);
        Assert.True(inspected.Succeeded, inspected.FailureMessage);
        var installed = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });
        Assert.True(installed.Succeeded, installed.FailureMessage);
        Assert.NotNull(installed.Snapshot.FindAvailableCommand("cline.generateGitCommitMessage"));
        Assert.Empty(installed.Snapshot.GetAvailableKeybindingsForCommand("cline.generateGitCommitMessage"));
        if (hasPlatformShortcut)
        {
            var shortcut = Assert.Single(installed.Snapshot.AvailableKeybindings);
            Assert.Equal("cmd+f9", shortcut.Mac);
            Assert.Equal(1, shortcut.DeclarationOrder);
        }
        else
        {
            Assert.Empty(installed.Snapshot.AvailableKeybindings);
        }
    }

    [Theory]
    [InlineData("bad-enablement", """{ "commands": [{ "command": "a.b", "title": "T", "enablement": 123 }] }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("kb-wrong-type", """{ "keybindings": "f9" }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("kb-empty-key", """{ "keybindings": [{ "command": "a.b", "key": "   " }] }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("kb-bad-when", """{ "keybindings": [{ "command": "a.b", "key": "f9", "when": true }] }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("sub-dup", """{ "submenus": [{ "id": "s1", "label": "A" }, { "id": "s1", "label": "B" }] }""", VsixFailureCode.DuplicateSubmenuContribution)]
    [InlineData("sub-bad-icon", """{ "submenus": [{ "id": "s1", "label": "A", "icon": 42 }] }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-both-cmd-sub", """{ "menus": { "editor/context": [{ "command": "a.b", "submenu": "s1" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-neither-cmd-sub", """{ "menus": { "editor/context": [{ "when": "editorTextFocus" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-palette-sub", """{ "menus": { "commandPalette": [{ "submenu": "s1" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-alt-on-sub", """{ "menus": { "editor/context": [{ "submenu": "s1", "alt": "a.b" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-bad-group-order", """{ "menus": { "editor/context": [{ "command": "a.b", "group": "ops@notanumber" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-empty-group-name", """{ "menus": { "editor/context": [{ "command": "a.b", "group": "@1" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-self-cycle", """{ "menus": { "s1": [{ "submenu": "s1" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    [InlineData("menu-two-cycle", """{ "menus": { "s1": [{ "submenu": "s2" }], "s2": [{ "submenu": "s1" }] } }""", VsixFailureCode.InvalidPackageManifest)]
    public async Task MalformedOrDuplicateContributionsAreRejectedCleanly(
        string caseName,
        string contributesJson,
        VsixFailureCode expectedCode)
    {
        var vsix = workspace.CreateRawZip($"malformed-{caseName}.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                $$"""
                {
                  "publisher": "acme",
                  "name": "bad-{{caseName}}",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {{contributesJson}}
                }
                """);
        });

        using var manager = CreateManager();
        var inspected = await manager.InspectVsixAsync(vsix);
        Assert.False(inspected.Succeeded);
        Assert.Equal(expectedCode, inspected.FailureCode);

        var installed = await manager.InstallAsync(vsix);
        Assert.False(installed.Succeeded);
        Assert.Equal(expectedCode, installed.FailureCode);
        Assert.Empty(manager.GetSnapshot().Extensions);
    }

    [Fact]
    public async Task SubmenuConflictBlocksLaterOwnerAndMultiExtensionKeybindingsPreserveOwnerAndOrder()
    {
        var extA = workspace.CreateRawZip("sub-a.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "exta",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "acme.a.run", "title": "Run A" }],
                    "keybindings": [{ "command": "acme.a.run", "key": "f9", "when": "editorTextFocus" }],
                    "submenus": [{ "id": "shared.submenu", "label": "Owner A Submenu" }],
                    "menus": { "editor/context": [{ "submenu": "shared.submenu", "group": "g@1" }] }
                  }
                }
                """);
        });

        var extB = workspace.CreateRawZip("sub-b.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "extb",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "acme.b.run", "title": "Run B" }],
                    "keybindings": [{ "command": "acme.b.run", "key": "f9", "when": "editorTextFocus" }],
                    "submenus": [{ "id": "shared.submenu", "label": "Owner B Submenu" }],
                    "menus": { "editor/context": [{ "submenu": "shared.submenu", "group": "g@2" }] }
                  }
                }
                """);
        });

        var extC = workspace.CreateRawZip("kb-c.vsix", zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json",
                """
                {
                  "publisher": "acme",
                  "name": "extc",
                  "version": "1.0.0",
                  "engines": { "vscode": "^1.150.0" },
                  "contributes": {
                    "commands": [{ "command": "acme.c.run", "title": "Run C" }],
                    "keybindings": [{ "command": "acme.c.run", "key": "f9", "when": "editorHasSelection" }]
                  }
                }
                """);
        });

        using var manager = CreateManager();
        Assert.True((await manager.InstallAsync(extA, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        Assert.True((await manager.InstallAsync(extB, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);
        Assert.True((await manager.InstallAsync(extC, new VsixInstallOptions { EnableOnInstall = true })).Succeeded);

        var snap = manager.GetSnapshot();
        var bDesc = snap.FindExtension("acme.extb")!;
        Assert.Equal(ExtensionAvailabilityStatus.ConflictBlocked, bDesc.Availability);
        var conflict = Assert.Single(bDesc.AvailabilityReasons);
        Assert.Equal(ExtensionAvailabilityReasonCode.SubmenuConflict, conflict.Code);
        Assert.Equal(["acme.exta", "acme.extb"], conflict.RelatedExtensionIds);
        Assert.Equal("shared.submenu", conflict.Detail);

        // Blocked B must not leak keybindings or menus; A and C both keep their F9 keybindings in enable order.
        Assert.Equal("Owner A Submenu", snap.FindAvailableSubmenu("shared.submenu")!.Label);
        Assert.Equal(["acme.a.run", "acme.c.run"], snap.AvailableKeybindings.Select(k => k.CommandId).ToArray());

        // Disabling A unblocks B cleanly.
        Assert.True((await manager.DisableAsync("acme.exta")).Succeeded);
        var afterDisable = manager.GetSnapshot();
        Assert.Equal(ExtensionAvailabilityStatus.Available, afterDisable.FindExtension("acme.extb")!.Availability);
        Assert.Equal("Owner B Submenu", afterDisable.FindAvailableSubmenu("shared.submenu")!.Label);
        Assert.Equal(["acme.extb", "acme.extc"], afterDisable.AvailableKeybindings.Select(k => k.ExtensionId).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task V2InstalledViewsRecoverThemeIconsConditionsAndWebviewsOnce()
    {
        var profile = workspace.CreateProfileDirectory("legacy-v2-profile");
        var vsix = workspace.CreateRawZip("sessions.vsix", zip =>
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", """
                {"publisher":"sample","name":"sessions","version":"1.0.0","engines":{"vscode":"^1.150.0"},
                 "contributes":{
                   "viewsContainers":{"activitybar":[{"id":"chat","title":"Chat","when":"!secondary",
                     "icon":{"light":"day.svg","dark":"night.svg"}}]},
                   "views":{"chat":[{"id":"chat.list","name":"Sessions","type":"webview"}]}}}
                """));
        using (var manager = CreateManager(profile))
            Assert.True((await manager.InstallAsync(vsix)).Succeeded);

        var state = (await ProfileStateStore.LoadAndRecoverAsync(profile, default)).State;
        var installed = Assert.Single(state.Extensions);
        var manifest = installed.Manifest;
        var oldManifest = manifest with
        {
            ViewContainers = [Assert.Single(manifest.ViewContainers) with { When = null, IconLight = null, IconDark = null }],
            Views = [Assert.Single(manifest.Views) with { Kind = ExtensionViewKind.Tree }],
        };
        await ProfileStateStore.SaveAtomicAsync(profile, state with
        {
            SchemaVersion = 2,
            Extensions = [installed with { Manifest = oldManifest }],
        }, default);

        for (int startup = 0; startup < 2; startup++)
        {
            using var manager = CreateManager(profile);
            var snapshot = await manager.LoadAsync();
            var restored = Assert.Single(snapshot.Extensions);
            Assert.Equal(installed.Generation, restored.Generation);
            Assert.Equal(Assert.Single(manifest.ViewContainers), Assert.Single(restored.Manifest.ViewContainers));
            Assert.Equal(ExtensionViewKind.Webview, Assert.Single(restored.Manifest.Views).Kind);
            Assert.Equal(startup == 0, snapshot.RecoveryNotices.Any(n => n.Contains("v2 to v3", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task LegacyV1ProfileStateWithoutNewContributionFieldsLoadsHydratesAndMigratesCleanly()
    {
        var profileDir = workspace.CreateProfileDirectory("legacy-v1-profile");
        var pkgDir = Path.Combine(profileDir, "packages", "acme.legacy", "1.0.0--111122223333");
        var entryDir = Path.Combine(pkgDir, "extension");
        Directory.CreateDirectory(entryDir);

        // Write a full on-disk package.json containing keybindings/menus/submenus & enablement.
        await File.WriteAllTextAsync(Path.Combine(entryDir, "package.json"),
            """
            {
              "publisher": "acme",
              "name": "legacy",
              "version": "1.0.0",
              "engines": { "vscode": "^1.150.0" },
              "contributes": {
                "commands": [
                  { "command": "acme.legacy.run", "title": "Legacy Run", "enablement": "editorTextFocus" }
                ],
                "keybindings": [
                  { "command": "acme.legacy.run", "key": "f9", "when": "editorTextFocus" }
                ],
                "submenus": [
                  { "id": "acme.legacy.sub", "label": "Legacy Sub" }
                ],
                "menus": {
                  "editor/context": [
                    { "command": "acme.legacy.run", "when": "editorTextFocus && !editorReadonly", "group": "legacy@1" },
                    { "submenu": "acme.legacy.sub", "when": "editorTextFocus && !editorReadonly", "group": "legacy@2" }
                  ],
                  "acme.legacy.sub": [
                    { "command": "acme.legacy.run", "group": "1_legacy@1" }
                  ]
                }
              }
            }
            """);

        // Write a pre-P0-C schemaVersion=1 state.json that completely omits keybindings, menus, submenus, and ownerGeneration,
        // plus a second extension whose files are missing on disk.
        await File.WriteAllTextAsync(Path.Combine(profileDir, "state.json"),
            """
            {
              "schemaVersion": 1,
              "catalogVersion": 3,
              "nextEnableOrder": 3,
              "extensions": [
                {
                  "extensionId": "acme.legacy",
                  "version": "1.0.0",
                  "packageSha256": "1111222233334444555566667777888899990000aaaabbbbccccddddeeeeffff",
                  "relativeInstallDirectory": "packages/acme.legacy/1.0.0--111122223333",
                  "relativeMainEntry": null,
                  "relativeBrowserEntry": null,
                  "isEnabled": true,
                  "enableOrder": 1,
                  "generation": 2,
                  "installedAtUtc": "2026-12-13T10:00:00Z",
                  "updatedAtUtc": "2026-12-13T10:01:00Z",
                  "manifest": {
                    "extensionId": "acme.legacy",
                    "publisher": "acme",
                    "name": "legacy",
                    "version": "1.0.0",
                    "displayName": "Legacy Ext",
                    "description": null,
                    "engineVscodeRange": "^1.150.0",
                    "targetPlatform": "universal",
                    "main": null,
                    "browser": null,
                    "entryPointKind": 0,
                    "activationEvents": [],
                    "extensionKinds": [],
                    "extensionDependencies": [],
                    "extensionPack": [],
                    "enabledApiProposals": [],
                    "commands": [
                      {
                        "extensionId": "acme.legacy",
                        "commandId": "acme.legacy.run",
                        "title": "Legacy Run"
                      }
                    ],
                    "contributedSections": ["commands", "keybindings", "menus", "submenus"],
                    "hasVsixManifest": false
                  }
                },
                {
                  "extensionId": "acme.missing",
                  "version": "0.1.0",
                  "packageSha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "relativeInstallDirectory": "packages/acme.missing/0.1.0--aaaaaaaaaaaa",
                  "relativeMainEntry": null,
                  "relativeBrowserEntry": null,
                  "isEnabled": true,
                  "enableOrder": 2,
                  "generation": 1,
                  "installedAtUtc": "2026-12-13T10:00:00Z",
                  "updatedAtUtc": "2026-12-13T10:00:00Z",
                  "manifest": {
                    "extensionId": "acme.missing",
                    "publisher": "acme",
                    "name": "missing",
                    "version": "0.1.0",
                    "displayName": null,
                    "description": null,
                    "engineVscodeRange": "^1.150.0",
                    "targetPlatform": "universal",
                    "main": null,
                    "browser": null,
                    "entryPointKind": 0,
                    "activationEvents": [],
                    "extensionKinds": [],
                    "extensionDependencies": [],
                    "extensionPack": [],
                    "enabledApiProposals": [],
                    "commands": [],
                    "contributedSections": [],
                    "hasVsixManifest": false
                  }
                }
              ]
            }
            """);

        using (var manager = CreateManager(profileDir))
        {
            var snap = await manager.LoadAsync();
            Assert.Contains(snap.RecoveryNotices, n => n.Contains($"v1 to v{ProfileStateDocument.CurrentSchemaVersion}", StringComparison.OrdinalIgnoreCase));

            var legacy = snap.FindExtension("acme.legacy")!;
            Assert.Equal(ExtensionAvailabilityStatus.Available, legacy.Availability);
            Assert.Equal(2, legacy.Generation);
            Assert.Equal("editorTextFocus", Assert.Single(legacy.Commands).Enablement);
            Assert.Equal(2, Assert.Single(legacy.Commands).OwnerGeneration);

            var kb = Assert.Single(snap.AvailableKeybindings);
            Assert.Equal("f9", kb.Key);
            Assert.Equal("editorTextFocus", kb.When);
            Assert.Equal(2, kb.OwnerGeneration);

            var ctx = snap.GetAvailableMenuItems("editor/context");
            Assert.Equal(2, ctx.Count);
            Assert.Equal("acme.legacy.run", ctx[0].CommandId);
            Assert.Equal("acme.legacy.sub", ctx[1].SubmenuId);
            Assert.Equal("Legacy Sub", snap.FindAvailableSubmenu("acme.legacy.sub")!.Label);

            var missing = snap.FindExtension("acme.missing")!;
            Assert.Equal(ExtensionAvailabilityStatus.Faulted, missing.Availability);
            Assert.Empty(missing.Keybindings);
            Assert.Empty(missing.Menus);
            Assert.Empty(missing.Submenus);
        }

        // The migrated version must be persisted so subsequent loads skip migration.
        var migratedJson = await File.ReadAllTextAsync(Path.Combine(profileDir, "state.json"));
        using (var doc = JsonDocument.Parse(migratedJson))
            Assert.Equal(ProfileStateDocument.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());

        using (var reloaded = CreateManager(profileDir))
        {
            var snap = await reloaded.LoadAsync();
            Assert.Single(snap.AvailableKeybindings);
            Assert.Equal(2, snap.GetAvailableMenuItems("editor/context").Count);
        }
    }

    private LocalVsixExtensionManager CreateManager(string? profileDir = null) =>
        new(new VsixProfileOptions
        {
            ProfileDirectory = profileDir ?? workspace.CreateProfileDirectory($"profile-{Guid.NewGuid():N}"),
            HostEnvironment = new VsixHostEnvironment
            {
                VscodeVersion = "1.150.0",
                TargetPlatform = "darwin-arm64",
            },
        });

    public void Dispose() => workspace.Dispose();
}
