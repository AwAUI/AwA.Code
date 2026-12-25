using AwA.Code.Core.Commands;

namespace AwA.Code.Tests;

public sealed class MenuPlatformTests
{
    [Fact]
    public void MenuResolution_NumericGroupOrdering_14SubmenuItems_AndZeroExtensionActivation()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);
        context.Set(ContextKeyNames.EditorReadonly, false);

        using var commands = new WindowCommandPlatform(lifetime, context);
        using var keybindings = new KeybindingPlatform(KeybindingPlatformKind.MacOS);
        using var menus = new MenuPlatform();

        var owner = CommandOwner.Extension("ext.sorter", generation: 1);
        int activationCalls = 0;

        // Register 14 commands declaratively with activation hooks that must NOT fire during menu resolution.
        for (int i = 1; i <= 14; i++)
        {
            var idx = i;
            commands.Register(
                new CommandDescriptor
                {
                    Id = $"ext.sorter.cmd{idx}",
                    Owner = owner,
                    Title = $"Sort Mode {idx}",
                    IsDeclarativeOnly = true,
                },
                _ => ValueTask.FromResult<object?>(idx),
                activateAsync: _ =>
                {
                    activationCalls++;
                    return ValueTask.CompletedTask;
                });
        }

        // Keybinding on F9 for cmd1 (editorTextFocus only, distinct from menu when).
        keybindings.Register(KeybindingRule.FromRaw(
            owner, "ext.sorter.cmd1", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.MacOS));

        // Builtin navigation item to verify 'navigation' group always sorts first.
        commands.RegisterLegacy("workbench.nav", "Go to Definition", "workbench", () => { });
        menus.RegisterItem(MenuContribution.ForCommand(
            CommandOwner.Builtin(), MenuIds.EditorContext, "workbench.nav", group: "navigation@1"));

        // Direct command at sortLines@1 and submenu at sortLines@2 in editor/context.
        menus.RegisterSubmenu(new SubmenuContribution("sortLines", owner, "Sort Lines"));
        menus.RegisterItem(MenuContribution.ForSubmenu(
            owner, MenuIds.EditorContext, "sortLines", group: "sortLines@2", when: "editorTextFocus && !editorReadonly"));
        menus.RegisterItem(MenuContribution.ForCommand(
            owner, MenuIds.EditorContext, "ext.sorter.cmd1", group: "sortLines@1", when: "editorTextFocus && !editorReadonly"));

        // Register 14 submenu items deliberately out of order to prove numeric (NOT string) sorting.
        int[] scrambled = [10, 2, 14, 1, 11, 3, 13, 12, 4, 9, 5, 8, 6, 7];
        foreach (var n in scrambled)
        {
            menus.RegisterItem(MenuContribution.ForCommand(
                owner, "sortLines", $"ext.sorter.cmd{n}", group: $"sortLines@{n}", when: "editorTextFocus && !editorReadonly"));
        }

        var resolved = menus.ResolveMenu(MenuIds.EditorContext, context, commands, keybindings);

        Assert.Equal(0, activationCalls); // Discovering/resolving menus never activates extensions!
        Assert.Empty(resolved.Diagnostics);
        Assert.Equal(2, resolved.Groups.Count);
        Assert.Equal("navigation", resolved.Groups[0].GroupName);
        Assert.Equal("sortLines", resolved.Groups[1].GroupName);

        var sortGroupItems = resolved.Groups[1].Items;
        Assert.Equal(2, sortGroupItems.Count);
        Assert.Equal(MenuContributionKind.Command, sortGroupItems[0].Kind);
        Assert.Equal("ext.sorter.cmd1", sortGroupItems[0].Id);
        Assert.Equal("F9", sortGroupItems[0].KeybindingLabel);

        Assert.Equal(MenuContributionKind.Submenu, sortGroupItems[1].Kind);
        Assert.Equal("sortLines", sortGroupItems[1].Id);
        var submenuItems = Assert.Single(sortGroupItems[1].SubmenuGroups!).Items;
        Assert.Equal(14, submenuItems.Count);

        var expectedIds = Enumerable.Range(1, 14).Select(i => $"ext.sorter.cmd{i}").ToArray();
        Assert.Equal(expectedIds, submenuItems.Select(i => i.Id).ToArray());

        // When editor becomes readonly: menu hides (!editorReadonly is false), while F9 (editorTextFocus) remains independent!
        context.Set(ContextKeyNames.EditorReadonly, true);
        var readonlyMenu = menus.ResolveMenu(MenuIds.EditorContext, context, commands, keybindings);
        Assert.Single(readonlyMenu.Groups); // only navigation remains
        Assert.Equal("navigation", readonlyMenu.Groups[0].GroupName);

        var f9InReadonly = keybindings.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, f9InReadonly.Status);
    }

    [Fact]
    public void VisibilityAndEnablement_AreStrictlyIndependent_DisabledItemRemainsVisibleWithReason()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);
        context.Set(ContextKeyNames.EditorReadonly, true);

        using var commands = new WindowCommandPlatform(lifetime, context);
        using var menus = new MenuPlatform();

        // Command has enablement '!editorReadonly', menu has visibility 'editorTextFocus'.
        commands.Register(
            new CommandDescriptor
            {
                Id = "editor.format",
                Owner = CommandOwner.Builtin(),
                Title = "Format Document",
                Enablement = WhenExpression.Parse("!editorReadonly"),
            },
            _ => ValueTask.FromResult<object?>(null));

        menus.RegisterItem(MenuContribution.ForCommand(
            CommandOwner.Builtin(), MenuIds.EditorContext, "editor.format", group: "1_modification@1", when: "editorTextFocus"));

        // Visible (when=true) AND disabled (enablement=false) with reason!
        var resolved = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        var item = Assert.Single(Assert.Single(resolved.Groups).Items);
        Assert.Equal("editor.format", item.Id);
        Assert.False(item.IsEnabled);
        Assert.Equal(CommandDiagnosticCode.CommandDisabled, item.DisabledCode);
        Assert.False(string.IsNullOrWhiteSpace(item.DisabledReason));

        // Flip readonly -> false => now enabled!
        context.Set(ContextKeyNames.EditorReadonly, false);
        var enabledResolved = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        var enabledItem = Assert.Single(Assert.Single(enabledResolved.Groups).Items);
        Assert.True(enabledItem.IsEnabled);
        Assert.Null(enabledItem.DisabledCode);
    }

    [Fact]
    public void SubmenuCycles_AreDetectedAndBroken_WhileDiamondDagResolvesCleanly()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var commands = new WindowCommandPlatform(lifetime, context);
        using var menus = new MenuPlatform();

        var owner = CommandOwner.Extension("ext.menus", 1);
        commands.RegisterLegacy("cmd.leaf", "Leaf Action", "ext.menus", () => { });

        // Cycle: editor/context -> subA -> subB -> subA (plus valid leaf in subB)
        menus.RegisterSubmenu(new SubmenuContribution("subA", owner, "Sub A"));
        menus.RegisterSubmenu(new SubmenuContribution("subB", owner, "Sub B"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, MenuIds.EditorContext, "subA", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "subA", "subB", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "subB", "subA", group: "g@1")); // cycle!
        menus.RegisterItem(MenuContribution.ForCommand(owner, "subB", "cmd.leaf", group: "g@2"));

        var cyclic = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        Assert.Contains(cyclic.Diagnostics, d => d.Code == CommandDiagnosticCode.SubmenuCycleDetected);
        var subA = Assert.Single(Assert.Single(cyclic.Groups).Items);
        var subB = Assert.Single(Assert.Single(subA.SubmenuGroups!).Items);
        var leaf = Assert.Single(Assert.Single(subB.SubmenuGroups!).Items);
        Assert.Equal("cmd.leaf", leaf.Id);

        // Diamond DAG: menu -> branch1 -> shared, menu -> branch2 -> shared (NO cycle!)
        menus.RegisterSubmenu(new SubmenuContribution("branch1", owner, "Branch 1"));
        menus.RegisterSubmenu(new SubmenuContribution("branch2", owner, "Branch 2"));
        menus.RegisterSubmenu(new SubmenuContribution("shared", owner, "Shared"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "dag/root", "branch1", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "dag/root", "branch2", group: "g@2"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "branch1", "shared", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner, "branch2", "shared", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForCommand(owner, "shared", "cmd.leaf", group: "g@1"));

        var dag = menus.ResolveMenu("dag/root", context, commands);
        Assert.Empty(dag.Diagnostics);
        Assert.Equal(2, Assert.Single(dag.Groups).Items.Count);
    }

    [Fact]
    public void Duplicates_MissingTargets_Conflicts_GenerationUpgrade_CommandPaletteVisibility_AndUninstall()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var commands = new WindowCommandPlatform(lifetime, context);
        using var menus = new MenuPlatform();

        var owner1 = CommandOwner.Extension("ext.one", generation: 1);
        var owner1Gen2 = CommandOwner.Extension("ext.one", generation: 2);
        var owner2 = CommandOwner.Extension("ext.two", generation: 1);

        commands.RegisterLegacy("ext.one.action", "Action", "ext.one", () => { });

        // Duplicate menu contributions for same command from two owners -> deduplicated with warning.
        var h1 = menus.RegisterItem(MenuContribution.ForCommand(owner1, MenuIds.EditorContext, "ext.one.action", group: "g@1"));
        menus.RegisterItem(MenuContribution.ForCommand(owner2, MenuIds.EditorContext, "ext.one.action", group: "g@2"));

        // Stale/missing command and missing submenu -> skipped with diagnostics.
        menus.RegisterItem(MenuContribution.ForCommand(owner1, MenuIds.EditorContext, "ext.missing.cmd", group: "g@3"));
        menus.RegisterItem(MenuContribution.ForSubmenu(owner1, MenuIds.EditorContext, "ext.missing.sub", group: "g@4"));

        // Invalid when expression -> hidden with diagnostic.
        menus.RegisterItem(MenuContribution.ForCommand(owner1, MenuIds.EditorContext, "ext.one.action", group: "g@5", when: "bad === true"));

        var resolved = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        Assert.Single(Assert.Single(resolved.Groups).Items);
        Assert.Contains(resolved.Diagnostics, d => d.Code == CommandDiagnosticCode.DuplicateMenuContribution);
        Assert.Contains(resolved.Diagnostics, d => d.Code == CommandDiagnosticCode.MissingMenuCommand);
        Assert.Contains(resolved.Diagnostics, d => d.Code == CommandDiagnosticCode.MissingSubmenu);
        Assert.Contains(resolved.Diagnostics, d => d.Code == CommandDiagnosticCode.InvalidWhenExpression);

        // Submenu conflict across different owners reports both owners.
        var subGen1 = menus.RegisterSubmenu(new SubmenuContribution("shared.sub", owner1, "Sub v1"));
        var conflict = menus.TryRegisterSubmenu(new SubmenuContribution("shared.sub", owner2, "Sub Conflict"));
        Assert.False(conflict.Succeeded);
        Assert.Equal(CommandDiagnosticCode.OwnerConflict, conflict.Diagnostic?.Code);
        Assert.Equal(owner1, conflict.ConflictingOwner);

        // Upgrade same owner to gen 2; disposing gen 1 handles MUST NOT remove gen 2!
        var subGen2 = menus.RegisterSubmenu(new SubmenuContribution("shared.sub", owner1Gen2, "Sub v2"));
        var h1Gen2 = menus.RegisterItem(MenuContribution.ForCommand(owner1Gen2, MenuIds.EditorContext, "ext.one.action", group: "g@1", labelOverride: "Action v2"));
        subGen1.Dispose();
        h1.Dispose();

        // Revoke owner2 so owner1Gen2 is the sole contributor; verify v2 survived!
        menus.RevokeOwner("ext.two");
        var afterUpgrade = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        var upgradedItem = Assert.Single(Assert.Single(afterUpgrade.Groups).Items);
        Assert.Equal("Action v2", upgradedItem.Label);
        Assert.Equal(2, upgradedItem.ContributionOwner.Generation);

        // commandPalette visibility rule (e.g., hidden with when: "false")
        Assert.True(menus.IsVisibleInCommandPalette("ext.one.action", context, out _));
        menus.RegisterItem(MenuContribution.ForCommand(owner1Gen2, MenuIds.CommandPalette, "ext.one.action", when: "false"));
        Assert.False(menus.IsVisibleInCommandPalette("ext.one.action", context, out _));

        // Uninstall owner1 removes all its menus and submenus completely.
        menus.RevokeOwner("ext.one");
        var afterUninstall = menus.ResolveMenu(MenuIds.EditorContext, context, commands);
        Assert.True(afterUninstall.IsEmpty);
        Assert.True(menus.IsVisibleInCommandPalette("ext.one.action", context, out _));

        subGen2.Dispose();
        h1Gen2.Dispose();
    }
}
