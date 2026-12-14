using System.Text;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class RecentWorkspacesAndKeybindingsCoreTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-recent-kb-core-");

    private string PathIn(string relative) =>
        Path.Combine(tempRoot.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public async Task RecentWorkspacesStore_RecordDedupReorderAndPinnedPruning_PersistsAcrossReload()
    {
        var profileDir = PathIn("profile-1");
        var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        var fakeHome = PathIn("home/dev");

        var folderA = PathIn("home/dev/code/Alpha");
        var fileB = PathIn("home/dev/code/Alpha/Program.cs");
        var wsFileC = PathIn("home/dev/code/App.code-workspace");
        var folderD = PathIn("home/dev/code/Delta");
        var folderE = PathIn("home/dev/code/Echo");

        using var store = new RecentWorkspacesStore(profileDir, maxEntries: 3, timeProvider: clock, homeDirectoryOverride: fakeHome);
        Assert.Empty(store.LoadSnapshot());

        // Record A with trailing slash, then re-record A via "./" alias -> must dedup cleanly and move to top.
        var entryA1 = await store.RecordOpenedAsync(folderA + Path.DirectorySeparatorChar, RecentEntryKind.Folder);
        Assert.Equal("Alpha", entryA1.DisplayName);
        Assert.Equal(Path.Combine("~", "code"), entryA1.ParentDisplayPath);

        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordOpenedAsync(fileB, RecentEntryKind.File);

        clock.Advance(TimeSpan.FromMinutes(1));
        var entryA2 = await store.RecordOpenedAsync(Path.Combine(folderA, "."), RecentEntryKind.Folder);
        Assert.Equal(entryA1.Path, entryA2.Path);

        var afterDedup = store.GetEntries();
        Assert.Equal(2, afterDedup.Count);
        Assert.Equal(entryA1.Path, afterDedup[0].Path);
        Assert.Equal(Path.GetFullPath(fileB), afterDedup[1].Path);

        // Pin A, re-open A (must preserve IsPinned), then add C, D, E exceeding maxEntries=3.
        Assert.True(await store.SetPinnedAsync(folderA, pinned: true));
        clock.Advance(TimeSpan.FromMinutes(1));
        var reopenedPinned = await store.RecordOpenedAsync(folderA, RecentEntryKind.Folder);
        Assert.True(reopenedPinned.IsPinned);

        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordOpenedAsync(wsFileC, RecentEntryKind.WorkspaceFile);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordOpenedAsync(folderD, RecentEntryKind.Folder);
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordOpenedAsync(folderE, RecentEntryKind.Folder);

        // Pinned Alpha must survive pruning; oldest unpinned (fileB, wsFileC) evicted -> [Alpha(pinned), Echo, Delta].
        var pruned = store.GetEntries();
        Assert.Equal(3, pruned.Count);
        Assert.True(pruned[0].IsPinned);
        Assert.Equal("Alpha", pruned[0].DisplayName);
        Assert.Equal("Echo", pruned[1].DisplayName);
        Assert.Equal("Delta", pruned[2].DisplayName);

        // Reload in a brand-new store instance to verify atomic JSON persistence round-trip.
        using var reloadedStore = new RecentWorkspacesStore(profileDir, maxEntries: 3, timeProvider: clock, homeDirectoryOverride: fakeHome);
        var hydrated = reloadedStore.LoadSnapshot();
        Assert.Equal(3, hydrated.Count);
        Assert.Equal(pruned.Select(static e => (e.Path, e.Kind, e.IsPinned, e.DisplayName, e.ParentDisplayPath)),
            hydrated.Select(static e => (e.Path, e.Kind, e.IsPinned, e.DisplayName, e.ParentDisplayPath)));

        var refreshed = await reloadedStore.ReloadAsync();
        Assert.Equal(3, refreshed.Count);
        Assert.Equal("Alpha", refreshed[0].DisplayName);
        Assert.True(refreshed[0].IsPinned);
    }

    [Fact]
    public async Task RecentWorkspacesStore_FormatDisplayParentPath_ExistingOnlyFilterRemoveClearAndCorruptRecovery()
    {
        var fakeHome = PathIn("users/alice");
        var siblingHome = PathIn("users/alice_work/project");

        // Home-tilde parent formatting & prefix boundary safety.
        Assert.Equal(
            Path.Combine("~", "code", "AwA.Code"),
            RecentWorkspacesStore.FormatDisplayParentPath(Path.Combine(fakeHome, "code", "AwA.Code", "README.md"), fakeHome));
        Assert.Equal(
            Path.Combine("~", "code"),
            RecentWorkspacesStore.FormatDisplayParentPath(Path.Combine(fakeHome, "code", "AwA.Code"), fakeHome));
        Assert.Equal(
            "~",
            RecentWorkspacesStore.FormatDisplayParentPath(Path.Combine(fakeHome, "SoloRepo"), fakeHome));
        Assert.Equal(
            Path.GetFullPath(PathIn("users/alice_work")),
            RecentWorkspacesStore.FormatDisplayParentPath(siblingHome, fakeHome));

        // Existing-only filtering & kind filtering.
        var profileDir = PathIn("profile-2");
        var existingDir = PathIn("real-folder");
        var missingDir = PathIn("deleted-folder");
        var existingFile = PathIn("real-folder/file.cs");
        var existingWs = PathIn("real-folder/demo.code-workspace");
        Directory.CreateDirectory(existingDir);
        File.WriteAllText(existingFile, "// hi");
        File.WriteAllText(existingWs, "{}");

        var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        using var store = new RecentWorkspacesStore(profileDir, timeProvider: clock);

        await store.RecordOpenedAsync(existingDir, RecentEntryKind.Folder);
        clock.Advance(TimeSpan.FromSeconds(10));
        await store.RecordOpenedAsync(missingDir, RecentEntryKind.Folder);
        clock.Advance(TimeSpan.FromSeconds(10));
        await store.RecordOpenedAsync(existingFile, RecentEntryKind.File);
        clock.Advance(TimeSpan.FromSeconds(10));
        await store.RecordOpenedAsync(existingWs, RecentEntryKind.WorkspaceFile);

        Assert.Equal(4, store.GetEntries(existingOnly: false).Count);
        var existingOnly = store.GetEntries(existingOnly: true);
        Assert.Equal(3, existingOnly.Count);
        Assert.DoesNotContain(existingOnly, e => e.Path == Path.GetFullPath(missingDir));

        var onlyFolders = store.GetEntries(existingOnly: true, kindFilter: RecentEntryKind.Folder);
        Assert.Single(onlyFolders);
        Assert.Equal(Path.GetFullPath(existingDir), onlyFolders[0].Path);

        var onlyWs = store.GetEntries(existingOnly: true, kindFilter: RecentEntryKind.WorkspaceFile);
        Assert.Single(onlyWs);
        Assert.Equal(Path.GetFullPath(existingWs), onlyWs[0].Path);

        // Pin existingDir, remove missingDir, clear keeping pinned, then clear all.
        Assert.True(await store.SetPinnedAsync(existingDir, true));
        Assert.True(await store.RemoveAsync(missingDir));
        Assert.False(await store.RemoveAsync(PathIn("never-added")));
        Assert.Equal(3, store.GetEntries().Count);

        await store.ClearAsync(keepPinned: true);
        var kept = store.GetEntries();
        Assert.Single(kept);
        Assert.Equal(Path.GetFullPath(existingDir), kept[0].Path);

        await store.ClearAsync(keepPinned: false);
        Assert.Empty(store.GetEntries());

        // Corrupt JSON recovery must never throw and must gracefully return empty list.
        File.WriteAllText(store.StoragePath, "{ \"entries\": [ broken json !!", Encoding.UTF8);
        var recovered = await store.ReloadAsync();
        Assert.Empty(recovered);

        using var corruptOpenStore = new RecentWorkspacesStore(profileDir);
        Assert.Empty(corruptOpenStore.LoadSnapshot());
    }

    [Fact]
    public void UserKeybindingsEditorService_BuildCatalogFilterAndConflicts_WorkAcrossAllSources()
    {
        var platform = KeybindingPlatformKind.MacOS;
        var builtinOwner = CommandOwner.Builtin("workbench");
        var extOwner = CommandOwner.Extension("acme.linter");
        var userOwner = CommandOwner.User(UserKeybindingsConstants.OwnerId, 1);

        CommandDescriptor[] commands =
        [
            new() { Id = "workbench.action.files.save", Owner = builtinOwner, Title = "Save", Category = "File" },
            new() { Id = "workbench.action.files.open", Owner = builtinOwner, Title = "Open File", Category = "File" },
            new() { Id = "editor.action.commentLine", Owner = builtinOwner, Title = "Toggle Line Comment", Category = "Edit" },
            new() { Id = "workbench.action.quickOpen", Owner = builtinOwner, Title = "Go to File", Category = "View" },
            new() { Id = "acme.lint.fixAll", Owner = extOwner, Title = "Fix All Lint Issues", Category = "Linter" },
            new() { Id = "workbench.action.showMemory", Owner = builtinOwner, Title = "Show Memory Monitor", Category = "Developer" },
        ];

        KeybindingRule[] baseRules =
        [
            KeybindingRule.FromRaw(builtinOwner, "workbench.action.files.save", "primary+s", null, null, null, "editorTextFocus", KeybindingSource.Builtin, platform),
            KeybindingRule.FromRaw(builtinOwner, "workbench.action.files.open", "primary+o", null, null, null, null, KeybindingSource.Builtin, platform),
            KeybindingRule.FromRaw(builtinOwner, "editor.action.commentLine", "ctrl+k ctrl+c", null, null, null, "editorTextFocus", KeybindingSource.Builtin, platform),
            KeybindingRule.FromRaw(builtinOwner, "workbench.action.quickOpen", "primary+p", null, null, null, null, KeybindingSource.Builtin, platform),
            KeybindingRule.FromRaw(extOwner, "acme.lint.fixAll", "alt+shift+f", null, null, null, "editorTextFocus", KeybindingSource.Extension, platform),
        ];

        // User overrides save -> f8 (and suppresses cmd+s), removes open (-workbench.action.files.open).
        KeybindingRule[] userRules =
        [
            KeybindingRule.FromRaw(userOwner, "-workbench.action.files.save", "cmd+s", null, null, null, null, KeybindingSource.User, platform),
            KeybindingRule.FromRaw(userOwner, "workbench.action.files.save", "f8", null, null, null, "editorTextFocus", KeybindingSource.User, platform),
            KeybindingRule.FromRaw(userOwner, "-workbench.action.files.open", "cmd+o", null, null, null, null, KeybindingSource.User, platform),
        ];

        var catalog = UserKeybindingsEditorService.BuildCatalog(commands, baseRules, userRules, platform);
        Assert.Equal(6, catalog.Count);

        var save = Assert.Single(catalog, static e => e.CommandId == "workbench.action.files.save");
        Assert.Equal("F8", save.EffectiveKey);
        Assert.Equal("Cmd+S", save.DefaultKey);
        Assert.Equal(KeybindingSourceKind.User, save.Source);
        Assert.True(save.IsUserModified);
        Assert.False(save.IsRemovedByUser);

        var open = Assert.Single(catalog, static e => e.CommandId == "workbench.action.files.open");
        Assert.Null(open.EffectiveKey);
        Assert.Equal("Cmd+O", open.DefaultKey);
        Assert.Equal(KeybindingSourceKind.User, open.Source);
        Assert.True(open.IsUserModified);
        Assert.True(open.IsRemovedByUser);

        var ext = Assert.Single(catalog, static e => e.CommandId == "acme.lint.fixAll");
        Assert.Equal("Option+Shift+F", ext.EffectiveKey);
        Assert.Equal(KeybindingSourceKind.Extension, ext.Source);
        Assert.False(ext.IsUserModified);

        var unassigned = Assert.Single(catalog, static e => e.CommandId == "workbench.action.showMemory");
        Assert.Null(unassigned.EffectiveKey);
        Assert.Null(unassigned.DefaultKey);
        Assert.Equal(KeybindingSourceKind.Default, unassigned.Source);
        Assert.False(unassigned.IsUserModified);
        Assert.False(unassigned.IsRemovedByUser);

        // VS Code search filters:
        var sourceUser = UserKeybindingsEditorService.FilterCatalog(catalog, "@source:user", platform);
        Assert.Equal(
            ["workbench.action.files.open", "workbench.action.files.save"],
            sourceUser.Select(static e => e.CommandId).OrderBy(static id => id, StringComparer.Ordinal).ToArray());

        var sourceDefault = UserKeybindingsEditorService.FilterCatalog(catalog, "@source:default", platform);
        Assert.Equal(
            ["editor.action.commentLine", "workbench.action.quickOpen", "workbench.action.showMemory"],
            sourceDefault.Select(static e => e.CommandId).OrderBy(static id => id, StringComparer.Ordinal).ToArray());

        var sourceExt = UserKeybindingsEditorService.FilterCatalog(catalog, "@source:extension", platform);
        Assert.Single(sourceExt);
        Assert.Equal("acme.lint.fixAll", sourceExt[0].CommandId);

        var assigned = UserKeybindingsEditorService.FilterCatalog(catalog, "@assigned", platform);
        Assert.Equal(4, assigned.Count);
        Assert.All(assigned, static e => Assert.False(string.IsNullOrWhiteSpace(e.EffectiveKey)));

        var unassignedFilter = UserKeybindingsEditorService.FilterCatalog(catalog, "@unassigned", platform);
        Assert.Equal(
            ["workbench.action.files.open", "workbench.action.showMemory"],
            unassignedFilter.Select(static e => e.CommandId).OrderBy(static id => id, StringComparer.Ordinal).ToArray());

        // Quoted keybinding filters (including primary+p alias and chord prefix "ctrl+k").
        var primaryP = UserKeybindingsEditorService.FilterCatalog(catalog, "\"primary+p\"", platform);
        Assert.Single(primaryP);
        Assert.Equal("workbench.action.quickOpen", primaryP[0].CommandId);

        var ctrlKChord = UserKeybindingsEditorService.FilterCatalog(catalog, "\"ctrl+k\"", platform);
        Assert.Single(ctrlKChord);
        Assert.Equal("editor.action.commentLine", ctrlKChord[0].CommandId);

        // Combined token filter (when + category + text).
        var combinedFilter = UserKeybindingsEditorService.FilterCatalog(catalog, "@source:user editorTextFocus save", platform);
        Assert.Single(combinedFilter);
        Assert.Equal("workbench.action.files.save", combinedFilter[0].CommandId);

        // Conflict detection normalizes chords and respects excludeCommandId.
        var conflictsAll = UserKeybindingsEditorService.FindConflicts(catalog, "primary+p", excludeCommandId: null, platform);
        var conflict = Assert.Single(conflictsAll);
        Assert.Equal("workbench.action.quickOpen", conflict.CommandId);
        Assert.Equal("Cmd+P", conflict.Key);

        var conflictsExcludingSelf = UserKeybindingsEditorService.FindConflicts(catalog, "cmd+p", excludeCommandId: "workbench.action.quickOpen", platform);
        Assert.Empty(conflictsExcludingSelf);

        var chordConflict = UserKeybindingsEditorService.FindConflicts(catalog, "CTRL+K CTRL+C", excludeCommandId: null, platform);
        Assert.Single(chordConflict);
        Assert.Equal("editor.action.commentLine", chordConflict[0].CommandId);
    }

    [Fact]
    public async Task UserKeybindingsEditorService_SetRemoveReset_RoundTripsThroughUserKeybindingsParserAndPlatform()
    {
        var keybindingsPath = PathIn("profile-kb/keybindings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(keybindingsPath)!);

        // Seed file with JSONC comments, trailing commas, and an unrelated command with args that must be preserved!
        await File.WriteAllTextAsync(
            keybindingsPath,
            """
            // User custom shortcuts
            [
              /* Keep this rule intact */
              {
                "key": "f9",
                "command": "custom.keepMe",
                "when": "editorFocus",
                "args": { "direction": "right" },
              },
            ]
            """,
            new UTF8Encoding(false));

        var initialRules = await UserKeybindingsEditorService.ReadUserRulesAsync(keybindingsPath);
        Assert.Single(initialRules);
        Assert.Equal("custom.keepMe", initialRules[0].Command);

        var hostPlatform = KeybindingPlatforms.Current();
        var builtinOwner = CommandOwner.Builtin("workbench");
        var keybindingPlatform = new KeybindingPlatform(hostPlatform);
        var saveDefault = KeybindingRule.FromRaw(
            builtinOwner,
            "workbench.action.files.save",
            "primary+s",
            null,
            null,
            null,
            "editorTextFocus",
            KeybindingSource.Builtin,
            hostPlatform);
        var openDefault = KeybindingRule.FromRaw(
            builtinOwner,
            "workbench.action.files.open",
            "primary+o",
            null,
            null,
            null,
            null,
            KeybindingSource.Builtin,
            hostPlatform);
        keybindingPlatform.Register(saveDefault);
        keybindingPlatform.Register(openDefault);

        CommandDescriptor[] commands =
        [
            new() { Id = "workbench.action.files.save", Owner = builtinOwner, Title = "Save", Category = "File" },
            new() { Id = "workbench.action.files.open", Owner = builtinOwner, Title = "Open File", Category = "File" },
        ];

        // 1. Invalid chord is rejected cleanly without touching disk.
        var badChord = await UserKeybindingsEditorService.SetKeybindingAsync(
            keybindingsPath,
            "workbench.action.files.save",
            "ctrl+not_a_real_key",
            when: "editorTextFocus",
            defaultKeyToSuppress: "primary+s");
        Assert.False(badChord.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(badChord.ErrorMessage));

        // 2. SetKeybindingAsync suppresses default primary+s with '-workbench.action.files.save' and binds 'ctrl+k ctrl+s'.
        var setRes = await UserKeybindingsEditorService.SetKeybindingAsync(
            keybindingsPath,
            "workbench.action.files.save",
            "ctrl+k ctrl+s",
            when: "editorTextFocus",
            defaultKeyToSuppress: "primary+s");
        Assert.True(setRes.Succeeded, setRes.ErrorMessage);
        Assert.Equal("ctrl+k ctrl+s", setRes.NormalizedKey);

        // Verify written JSON parses cleanly through UserKeybindingsParser and applies cleanly to KeybindingPlatform!
        var manager = new UserKeybindingsManager(keybindingPlatform);
        var apply1 = manager.ReloadFromFile(keybindingsPath);
        Assert.True(apply1.Applied);
        Assert.DoesNotContain(apply1.Diagnostics, static d => d.Severity == CommandDiagnosticSeverity.Error);

        var parsed1 = UserKeybindingsParser.Parse(await File.ReadAllTextAsync(keybindingsPath), targetPlatform: hostPlatform);
        Assert.True(parsed1.Succeeded);
        var preservedKeepMe = Assert.Single(parsed1.RawEntries, static e => e.Command == "custom.keepMe");
        Assert.Contains("direction", preservedKeepMe.RawArgsJson!, StringComparison.Ordinal);

        var catalogAfterSet = UserKeybindingsEditorService.BuildCatalog(commands, keybindingPlatform.Snapshot(), platform: hostPlatform);
        var saveEntry = Assert.Single(catalogAfterSet, static e => e.CommandId == "workbench.action.files.save");
        Assert.Equal("Ctrl+K Ctrl+S", saveEntry.EffectiveKey);
        Assert.Equal(KeybindingSourceKind.User, saveEntry.Source);
        Assert.True(saveEntry.IsUserModified);
        Assert.False(saveEntry.IsRemovedByUser);

        var effectiveSaveRules = keybindingPlatform.GetEffectiveBindingsForCommand("workbench.action.files.save");
        var onlySaveRule = Assert.Single(effectiveSaveRules);
        Assert.Equal("Ctrl+K Ctrl+S", onlySaveRule.Sequence!.Value.Format(hostPlatform));

        // 3. RemoveKeybindingAsync on default-bound 'open' writes '-workbench.action.files.open' and disables default!
        var removeRes = await UserKeybindingsEditorService.RemoveKeybindingAsync(
            keybindingsPath,
            "workbench.action.files.open",
            activeKey: "primary+o",
            when: null,
            hasDefaultBinding: true);
        Assert.True(removeRes.Succeeded, removeRes.ErrorMessage);

        var apply2 = manager.ReloadFromFile(keybindingsPath);
        Assert.True(apply2.Applied);
        Assert.Empty(keybindingPlatform.GetEffectiveBindingsForCommand("workbench.action.files.open"));

        var catalogAfterRemove = UserKeybindingsEditorService.BuildCatalog(commands, keybindingPlatform.Snapshot(), platform: hostPlatform);
        var openEntry = Assert.Single(catalogAfterRemove, static e => e.CommandId == "workbench.action.files.open");
        Assert.Null(openEntry.EffectiveKey);
        Assert.True(openEntry.IsRemovedByUser);
        Assert.True(openEntry.IsUserModified);
        Assert.Equal(KeybindingSourceKind.User, openEntry.Source);

        // 4. ResetKeybindingAsync removes both positive and negative rules for 'save' and 'open', restoring defaults cleanly!
        var resetSave = await UserKeybindingsEditorService.ResetKeybindingAsync(keybindingsPath, "workbench.action.files.save");
        var resetOpen = await UserKeybindingsEditorService.ResetKeybindingAsync(keybindingsPath, "workbench.action.files.open");
        Assert.True(resetSave.Succeeded);
        Assert.True(resetOpen.Succeeded);

        var apply3 = manager.ReloadFromFile(keybindingsPath);
        Assert.True(apply3.Applied);

        var remaining = await UserKeybindingsEditorService.ReadUserRulesAsync(keybindingsPath);
        var soleRemaining = Assert.Single(remaining);
        Assert.Equal("custom.keepMe", soleRemaining.Command);

        var catalogAfterReset = UserKeybindingsEditorService.BuildCatalog(commands, keybindingPlatform.Snapshot(), platform: hostPlatform);
        var restoredSave = Assert.Single(catalogAfterReset, static e => e.CommandId == "workbench.action.files.save");
        var restoredOpen = Assert.Single(catalogAfterReset, static e => e.CommandId == "workbench.action.files.open");
        Assert.Equal(saveDefault.Sequence!.Value.Format(hostPlatform), restoredSave.EffectiveKey);
        Assert.Equal(KeybindingSourceKind.Default, restoredSave.Source);
        Assert.False(restoredSave.IsUserModified);
        Assert.False(restoredSave.IsRemovedByUser);
        Assert.Equal(openDefault.Sequence!.Value.Format(hostPlatform), restoredOpen.EffectiveKey);
        Assert.Equal(KeybindingSourceKind.Default, restoredOpen.Source);
        Assert.False(restoredOpen.IsUserModified);
        Assert.False(restoredOpen.IsRemovedByUser);
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class SteppingTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset current = startUtc;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan delta) => current += delta;
    }
}
