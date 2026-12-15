using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Recovery;
using AwA.Code.Core.Search;
using AwA.Code.Core.Tasks;
using AwA.Code.Core.Workspace;

namespace AwA.Code.Tests;

public sealed class Wave28CorePerfAndMemoryTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave28-core-");

    private string PathIn(params string[] parts) => Path.Combine([tempRoot.FullName, .. parts]);

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    // -------------------------------------------------------------------------
    // 1. KeybindingPlatform O(1) Compiled Index
    // -------------------------------------------------------------------------

    [Fact]
    public void KeybindingPlatform_CompiledIndex_BuildsOnceAcross1000Lookups_AndPreservesRemovalAndShadowing()
    {
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.MacOS);

        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "workbench.action.files.save", "ctrl+s", "cmd+s", null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.MacOS, ruleId: "b-save"));
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "editor.action.commentLine", "ctrl+k ctrl+c", "cmd+k cmd+c", null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.MacOS, ruleId: "b-chord"));

        for (int i = 0; i < 60; i++)
        {
            kb.Register(KeybindingRule.FromRaw(
                CommandOwner.Extension("ext.bulk", 1), $"ext.cmd.{i}", $"ctrl+alt+f{(i % 12) + 1}", null, null, null, "editorTextFocus",
                KeybindingSource.Extension, KeybindingPlatformKind.MacOS, ruleId: $"e-{i}"));
        }

        // Remove builtin save via user -commandId rule and rebind cmd+s to user.customSave.
        var removalHandle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.User(), "-workbench.action.files.save", "ctrl+s", "cmd+s", null, null, "editorTextFocus",
            KeybindingSource.User, KeybindingPlatformKind.MacOS, ruleId: "u-remove-save"));
        var userHandle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.User(), "user.customSave", "ctrl+s", "cmd+s", null, null, "editorTextFocus",
            KeybindingSource.User, KeybindingPlatformKind.MacOS, ruleId: "u-save"));

        var saveInput = new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Meta, KeyCode.S),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        };

        Assert.Equal(0, kb.CompiledIndexBuildCount);

        for (int i = 0; i < 1000; i++)
        {
            var res = kb.Resolve(saveInput, context);
            Assert.Equal(KeybindingResolutionStatus.Matched, res.Status);
            Assert.Equal("user.customSave", res.MatchedRule!.CommandId);

            var effCustom = kb.GetEffectiveBindingsForCommand("user.customSave", context);
            Assert.Single(effCustom);

            var effRemoved = kb.GetEffectiveBindingsForCommand("workbench.action.files.save", context);
            Assert.Empty(effRemoved);
        }

        // Entire 1000-iteration loop built the compiled index exactly once.
        Assert.Equal(1, kb.CompiledIndexBuildCount);

        // Two-step chord still resolves cleanly from the same compiled index without rebuilding.
        var chordStep1 = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Meta, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.ChordPending, chordStep1.Status);

        var chordStep2 = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Meta, KeyCode.C),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, chordStep2.Status);
        Assert.Equal("editor.action.commentLine", chordStep2.MatchedRule!.CommandId);
        Assert.Equal(1, kb.CompiledIndexBuildCount);

        // Revoking user rules invalidates and rebuilds once, restoring builtin save.
        userHandle.Dispose();
        removalHandle.Dispose();

        var restored = kb.Resolve(saveInput, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, restored.Status);
        Assert.Equal("workbench.action.files.save", restored.MatchedRule!.CommandId);
        Assert.Equal(2, kb.CompiledIndexBuildCount);
    }

    // -------------------------------------------------------------------------
    // 2. MenuPlatform O(1) Compiled Index
    // -------------------------------------------------------------------------

    [Fact]
    public void MenuPlatform_CompiledIndex_BuildsOnceAcrossCommandPaletteAndMenuLookups()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var commands = new WindowCommandPlatform(lifetime, context);
        using var keybindings = new KeybindingPlatform(KeybindingPlatformKind.MacOS);
        using var menus = new MenuPlatform();

        var owner = CommandOwner.Extension("ext.palette", 1);
        for (int i = 0; i < 120; i++)
        {
            var id = $"ext.palette.cmd{i}";
            commands.RegisterLegacy(id, $"Command {i}", "ext", static () => { });
            menus.RegisterItem(MenuContribution.ForCommand(
                owner, MenuIds.CommandPalette, id, when: i % 2 == 0 ? "editorTextFocus" : "false"));
            menus.RegisterItem(MenuContribution.ForCommand(
                owner, MenuIds.EditorContext, id, group: $"group@{i}", when: "editorTextFocus"));
        }

        Assert.Equal(0, menus.CompiledIndexBuildCount);

        for (int round = 0; round < 5; round++)
        {
            for (int i = 0; i < 120; i++)
            {
                bool visible = menus.IsVisibleInCommandPalette($"ext.palette.cmd{i}", context, out _);
                Assert.Equal(i % 2 == 0, visible);
            }

            var resolved = menus.ResolveMenu(MenuIds.EditorContext, context, commands, keybindings);
            Assert.Single(resolved.Groups);
            Assert.Equal(120, resolved.Groups[0].Items.Count);
        }

        Assert.Equal(1, menus.CompiledIndexBuildCount);

        var extraHandle = menus.RegisterItem(MenuContribution.ForCommand(
            CommandOwner.Builtin(), MenuIds.CommandPalette, "ext.palette.cmd1", when: "editorTextFocus"));
        Assert.True(menus.IsVisibleInCommandPalette("ext.palette.cmd1", context, out _));
        Assert.Equal(2, menus.CompiledIndexBuildCount);

        extraHandle.Dispose();
        Assert.False(menus.IsVisibleInCommandPalette("ext.palette.cmd1", context, out _));
        Assert.Equal(3, menus.CompiledIndexBuildCount);
    }

    // -------------------------------------------------------------------------
    // 3. WorkspaceDiagnosticStore Fast Counts, Caching & Empty-Slot Eviction
    // -------------------------------------------------------------------------

    [Fact]
    public void DiagnosticStore_PerFileCountsSnapshot_CachedSnapshot_AndVersionlessEmptySlotEviction()
    {
        var store = new WorkspaceDiagnosticStore();
        var fileA = new Uri(PathIn("diag", "a.cs"));
        var fileB = new Uri(PathIn("diag", "b.cs"));
        var keyA = WorkspaceDiagnosticStore.NormalizeUriKey(fileA);
        var keyB = WorkspaceDiagnosticStore.NormalizeUriKey(fileB);

        store.Publish("roslyn", 1, fileA, documentVersion: null,
        [
            new WorkspaceDiagnosticEntry(1, 1, 1, 5, WorkspaceDiagnosticSeverity.Error, "err-1"),
            new WorkspaceDiagnosticEntry(2, 1, 2, 5, WorkspaceDiagnosticSeverity.Warning, "warn-1"),
        ]);
        store.Publish("analyzer", 1, fileA, documentVersion: null,
        [
            new WorkspaceDiagnosticEntry(3, 1, 3, 5, WorkspaceDiagnosticSeverity.Error, "err-2"),
        ]);
        store.Publish("roslyn", 1, fileB, documentVersion: 5,
        [
            new WorkspaceDiagnosticEntry(1, 1, 1, 3, WorkspaceDiagnosticSeverity.Warning, "warn-b"),
        ]);

        var perFile1 = store.GetPerFileCountsSnapshot();
        var perFile2 = store.GetPerFileCountsSnapshot();
        Assert.Same(perFile1, perFile2);
        Assert.Equal((2, 1), perFile1[keyA]);
        Assert.Equal((0, 1), perFile1[keyB]);

        var snap1 = store.GetSnapshot();
        var snap2 = store.GetSnapshot();
        Assert.Same(snap1, snap2);

        // Versionless empty publish evicts the slot completely.
        Assert.True(store.Publish("roslyn", 1, fileA, documentVersion: null, []));
        Assert.True(store.Publish("analyzer", 1, fileA, documentVersion: null, []));
        Assert.Empty(store.GetDocumentDiagnostics(fileA));

        var perFile3 = store.GetPerFileCountsSnapshot();
        Assert.NotSame(perFile1, perFile3);
        Assert.False(perFile3.ContainsKey(keyA));
        Assert.Equal((0, 1), perFile3[keyB]);
        Assert.Equal(1, store.SlotCount); // Only fileB versioned slot remains!

        // Versioned empty publish retains version watermark so stale older version is still rejected.
        Assert.True(store.Publish("roslyn", 1, fileB, documentVersion: 6, []));
        Assert.Empty(store.GetDocumentDiagnostics(fileB));
        Assert.Empty(store.GetPerFileCountsSnapshot());
        Assert.Equal(1, store.SlotCount);
        Assert.False(store.Publish("roslyn", 1, fileB, documentVersion: 5,
        [
            new WorkspaceDiagnosticEntry(1, 1, 1, 3, WorkspaceDiagnosticSeverity.Error, "stale-v5"),
        ]));

        // ClearDocument removes remaining versioned empty watermark slot in O(1) (returns false when no active items existed).
        Assert.False(store.ClearDocument(fileB));
        Assert.Equal(0, store.SlotCount);

        // Publishing active diagnostics and calling ClearDocument returns true and clears per-file counts in O(1).
        store.Publish("roslyn", 1, fileB, documentVersion: 7,
        [
            new WorkspaceDiagnosticEntry(2, 1, 2, 4, WorkspaceDiagnosticSeverity.Error, "fresh-v7"),
        ]);
        Assert.Equal((1, 0), store.GetPerFileCountsSnapshot()[keyB]);
        Assert.True(store.ClearDocument(fileB));
        Assert.Equal(0, store.SlotCount);
        Assert.Empty(store.GetPerFileCountsSnapshot());
    }

    // -------------------------------------------------------------------------
    // 4. ConfigurationSnapshot Zero-Boxing Get<T> & Fast Diff
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ConfigurationSnapshot_ZeroBoxingPrimitiveGet_AndFastDiffAccuracy()
    {
        var profileDir = PathIn("cfg-profile");
        var wsRoot = PathIn("cfg-ws");
        var folderDir = Path.Combine(wsRoot, "app");
        var workspaceFile = Path.Combine(wsRoot, "demo.code-workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(folderDir, ".vscode"));

        var userSettingsPath = Path.Combine(profileDir, "settings.json");
        var folderSettingsPath = Path.Combine(folderDir, ".vscode", "settings.json");

        await File.WriteAllTextAsync(userSettingsPath, """
            {
              "editor.tabSize": 2,
              "editor.insertSpaces": false,
              "custom.longVal": 9000000000,
              "custom.doubleVal": 3.25,
              "custom.floatVal": 1.5,
              "custom.decimalVal": 42.75,
              "[csharp]": {
                "editor.tabSize": 4
              }
            }
            """, new UTF8Encoding(false));

        await File.WriteAllTextAsync(workspaceFile, """
            {
              "folders": [{ "path": "app" }],
              "settings": {}
            }
            """, new UTF8Encoding(false));

        await File.WriteAllTextAsync(folderSettingsPath, """
            {
              "editor.tabSize": 8
            }
            """, new UTF8Encoding(false));

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new MultiRootWorkspaceFileConfigurationTarget(workspaceFile),
            InitialWorkspaceEpoch = 1,
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(20),
        });
        await service.LoadAsync(startWatching: false);

        var folderFileUri = new Uri(Path.Combine(folderDir, "a.txt"));
        var snap = service.Snapshot;
        Assert.Equal(2, snap.Get<int>("editor.tabSize"));
        Assert.Equal(2, snap.Get<int?>("editor.tabSize"));
        Assert.False(snap.Get<bool>("editor.insertSpaces", fallback: true));
        Assert.False(snap.Get<bool?>("editor.insertSpaces"));
        Assert.Equal(9000000000L, snap.Get<long>("custom.longVal"));
        Assert.Equal(9000000000L, snap.Get<long?>("custom.longVal"));
        Assert.Equal(3.25, snap.Get<double>("custom.doubleVal"), precision: 5);
        Assert.Equal(1.5f, snap.Get<float>("custom.floatVal"), precision: 5);
        Assert.Equal(42.75m, snap.Get<decimal>("custom.decimalVal"));
        Assert.Equal(4, snap.Get<int>("editor.tabSize", languageId: "csharp"));
        Assert.Equal(8, snap.Get<int>("editor.tabSize", resource: folderFileUri));
        Assert.Equal(77, snap.Get<int>("missing.int", fallback: 77));
        Assert.Null(snap.Get<int?>("missing.nullableInt"));

        // Direct internal TryResolveEffectiveValue matches public Get<T>.
        Assert.True(snap.TryResolveEffectiveValue("editor.tabSize", languageId: null, folderIndex: 0, out var folderVal));
        Assert.Equal(8, folderVal.GetInt32());
        Assert.True(snap.TryResolveEffectiveValue("editor.tabSize", languageId: "csharp", folderIndex: -1, out var langVal));
        Assert.Equal(4, langVal.GetInt32());

        // Fast diff reports base & folder changes accurately and ignores shadowed no-op edits.
        ConfigurationChangeEvent? lastChange = null;
        service.Changed += e => lastChange = e;

        await File.WriteAllTextAsync(userSettingsPath, """
            {
              "editor.tabSize": 6,
              "editor.insertSpaces": false,
              "custom.longVal": 9000000000,
              "custom.doubleVal": 3.25,
              "custom.floatVal": 1.5,
              "custom.decimalVal": 42.75,
              "[csharp]": {
                "editor.tabSize": 4
              }
            }
            """, new UTF8Encoding(false));
        await service.ReloadAsync();
        Assert.NotNull(lastChange);
        Assert.True(lastChange!.AffectsConfiguration("editor.tabSize"));
        Assert.Contains("editor.tabSize", lastChange.AffectedKeys);
        // Folder layer (8) and [csharp] layer (4) shadow user base change (2 -> 6) so neither folder nor [csharp] changed.
        Assert.Empty(lastChange.AffectedFolderKeys);
        Assert.Empty(lastChange.AffectedLanguageKeys);

        lastChange = null;
        await File.WriteAllTextAsync(folderSettingsPath, """
            {
              "editor.tabSize": 12
            }
            """, new UTF8Encoding(false));
        await service.ReloadAsync();
        Assert.NotNull(lastChange);
        Assert.True(lastChange!.AffectsConfiguration("editor.tabSize", resource: folderFileUri));
        Assert.Empty(lastChange.AffectedKeys);
        Assert.NotEmpty(lastChange.AffectedFolderKeys);
    }

    // -------------------------------------------------------------------------
    // 5. LanguageServerConfigParser Bounded Real-Path Cache & MemoryTrimCoordinator
    // -------------------------------------------------------------------------

    [Fact]
    public void LanguageServerConfigParser_RealPathCache_CachesDirectoriesAndClearsOnMemoryTrim()
    {
        LanguageServerConfigParser.ClearRealPathCache();
        Assert.Equal(0, LanguageServerConfigParser.RealPathCacheCount);

        var realDir = PathIn("realpath", "actual");
        Directory.CreateDirectory(realDir);
        var file1 = Path.Combine(realDir, "a.cs");
        var file2 = Path.Combine(realDir, "b.cs");
        File.WriteAllText(file1, "// a");
        File.WriteAllText(file2, "// b");

        var norm1 = LanguageServerConfigParser.NormalizePathWithRealTarget(file1);
        var norm2 = LanguageServerConfigParser.NormalizePathWithRealTarget(file2);
        Assert.EndsWith("a.cs", norm1, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("b.cs", norm2, StringComparison.OrdinalIgnoreCase);
        Assert.True(LanguageServerConfigParser.RealPathCacheCount > 0);

        // MemoryTrimCoordinator clears the real-path cache cleanly.
        MemoryTrimCoordinator.Shared.TrimNow();
        Assert.Equal(0, LanguageServerConfigParser.RealPathCacheCount);

        // Leaf symlink created inside an already-cached directory still resolves accurately.
        var targetFile = Path.Combine(realDir, "real_target.cs");
        File.WriteAllText(targetFile, "// target");
        _ = LanguageServerConfigParser.NormalizePathWithRealTarget(file1); // Warm parent dir cache

        var linkFile = Path.Combine(realDir, "sym_link.cs");
        bool createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(linkFile, targetFile);
            createdSymlink = true;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }

        if (createdSymlink)
        {
            var resolvedLink = LanguageServerConfigParser.NormalizePathWithRealTarget(linkFile);
            var resolvedTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(targetFile);
            Assert.Equal(resolvedTarget, resolvedLink);
        }
    }

    // -------------------------------------------------------------------------
    // 6. GitHunkPatchBuilder Equality Fast-Path & Slice Diff/Revert
    // -------------------------------------------------------------------------

    [Fact]
    public void GitHunkPatchBuilder_IdenticalFastPath_AndSliceDiffRevertRoundtrip()
    {
        var sbOrig = new StringBuilder(64 * 1024);
        var sbMod = new StringBuilder(64 * 1024);
        for (int i = 1; i <= 1500; i++)
        {
            var line = $"public static int ComputeLine_{i}(int x) => x + {i};";
            sbOrig.Append(line).Append("\r\n");
            if (i == 420)
                sbMod.Append("public static int ComputeLine_420(int x) => x * 420;\r\n");
            else if (i == 1200)
            {
                sbMod.Append(line).Append("\r\n");
                sbMod.Append("// inserted extra comment\r\n");
            }
            else
            {
                sbMod.Append(line).Append("\r\n");
            }
        }

        string original = sbOrig.ToString();
        string modified = sbMod.ToString();

        // Identical text fast path returns empty immediately.
        Assert.Empty(GitHunkPatchBuilder.ComputeHunks(original, original));
        Assert.Empty(GitHunkPatchBuilder.ComputeHunks(original, new string(original.AsSpan())));

        var hunks = GitHunkPatchBuilder.ComputeHunks(original, modified);
        Assert.Equal(2, hunks.Count);
        Assert.True(hunks[0].UseCrLf);
        Assert.Equal(420, hunks[0].OriginalStartLine);
        Assert.Single(hunks[0].RemovedLines);
        Assert.Single(hunks[0].AddedLines);
        Assert.Equal(0, hunks[1].OriginalLineCount);
        Assert.Equal(1, hunks[1].ModifiedLineCount);

        // Reverting hunks bottom-to-top restores original byte-for-byte including CRLF.
        string reverted = GitHunkPatchBuilder.ApplyRevertHunkToText(modified, hunks[1]);
        reverted = GitHunkPatchBuilder.ApplyRevertHunkToText(reverted, hunks[0]);
        Assert.Equal(original, reverted);

        // Missing trailing newline roundtrip.
        var noNlOrig = "line1\nline2";
        var noNlMod = "line1\nline2-edited\n";
        var noNlHunks = GitHunkPatchBuilder.ComputeHunks(noNlOrig, noNlMod);
        var h = Assert.Single(noNlHunks);
        Assert.True(h.OriginalMissingTrailingNewline);
        Assert.False(h.ModifiedMissingTrailingNewline);
        Assert.Equal(noNlOrig, GitHunkPatchBuilder.ApplyRevertHunkToText(noNlMod, h));
    }

    // -------------------------------------------------------------------------
    // 7. LocalTextFiles Streaming Fingerprint Check & CRLF Streaming Write
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LocalTextFiles_StreamingCrlfWrite_FastFingerprintSave_AndExternalConflictRegression()
    {
        var files = new LocalTextFiles();
        var filePath = PathIn("textfiles", "large_crlf.txt");

        var sb = new StringBuilder(200_000);
        for (int i = 0; i < 4000; i++)
            sb.Append("line-").Append(i).Append("-你好世界\n");
        string initialLfText = sb.ToString();

        var initialBaseline = new TextFile(string.Empty, TextFileEncodings.Utf8Bom, "\r\n", string.Empty);
        var created = await files.WriteNewFileAsync(filePath, initialBaseline, initialLfText);

        // Verify disk actually received UTF-8 BOM + CRLF line endings.
        byte[] rawOnDisk = await File.ReadAllBytesAsync(filePath);
        Assert.True(rawOnDisk.AsSpan().StartsWith(TextFileEncodings.Utf8Bom.Preamble));
        string rawDecoded = Encoding.UTF8.GetString(rawOnDisk, 3, rawOnDisk.Length - 3);
        Assert.Contains("\r\n", rawDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r\n", rawDecoded, StringComparison.Ordinal);

        var loaded = await files.ReadAsync(filePath);
        Assert.Equal(created.Fingerprint, loaded.Fingerprint);
        Assert.Equal("\r\n", loaded.Eol);
        Assert.Equal(initialLfText, loaded.Text);

        // Save with unchanged disk uses streaming SHA-256 fingerprint check and succeeds cleanly.
        string updatedLfText = initialLfText + "appended-final-line\n";
        var saved = await files.WriteAsync(filePath, loaded, updatedLfText);
        Assert.NotEqual(loaded.Fingerprint, saved.Fingerprint);

        var reloaded = await files.ReadAsync(filePath);
        Assert.Equal(updatedLfText, reloaded.Text);
        Assert.Equal(saved.Fingerprint, reloaded.Fingerprint);

        // External disk edit must still trigger FileConflictException with full disk TextFile!
        await File.WriteAllTextAsync(filePath, "external-edit\r\n", TextFileEncodings.Utf8Bom);
        var conflict = await Assert.ThrowsAsync<FileConflictException>(() =>
            files.WriteAsync(filePath, saved, "my-conflicting-save\n"));
        Assert.Equal("external-edit\n", conflict.Disk.Text);
    }

    // -------------------------------------------------------------------------
    // 8. TaskProblemMatcher [GeneratedRegex], Pooled FeedBytes & O(1) Dedup Publisher
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskProblemMatcher_GeneratedRegex_PooledLineBuffer_AndChunkBatchedPublisher()
    {
        var workspace = PathIn("task-matcher");
        Directory.CreateDirectory(workspace);

        // Built-in [GeneratedRegex] matchers work cleanly across tool formats.
        var tsc = TaskProblemMatcher.CreateBuiltIn("$tsc", workspace);
        Assert.True(tsc.TryMatchLine("src/app.ts(12,5): error TS2304: Cannot find name 'foo'.", out var tscProblem));
        Assert.Equal(12, tscProblem!.Entry.StartLineNumber);
        Assert.Equal(5, tscProblem.Entry.StartColumn);
        Assert.Equal("TS2304", tscProblem.Entry.Code);

        var ms = TaskProblemMatcher.CreateBuiltIn("$msCompile", workspace);
        Assert.True(ms.TryMatchLine("Program.cs(42,10): warning CS0168: Variable unused [App.csproj]", out var msProblem));
        Assert.Equal(42, msProblem!.Entry.StartLineNumber);
        Assert.Equal("CS0168", msProblem.Entry.Code);
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, msProblem.Entry.Severity);

        var gcc = TaskProblemMatcher.CreateBuiltIn("$gcc", workspace);
        Assert.True(gcc.TryMatchLine("main.c:9:3: error: expected ';'", out var gccProblem));
        Assert.Equal(9, gccProblem!.Entry.StartLineNumber);

        var eslint = TaskProblemMatcher.CreateBuiltIn("$eslint-compact", workspace);
        Assert.True(eslint.TryMatchLine("src/app.js: line 15, col 2, Warning - Unused var (no-unused-vars)", out var eslintProblem));
        Assert.Equal(15, eslintProblem!.Entry.StartLineNumber);
        Assert.Equal("no-unused-vars", eslintProblem.Entry.Code);

        var py = TaskProblemMatcher.CreateBuiltIn("$python", workspace);
        Assert.True(py.TryMatchLine("  File \"app.py\", line 27, in main", out var pyProblem));
        Assert.Equal(27, pyProblem!.Entry.StartLineNumber);

        // Pooled TaskIncrementalLineBuffer handles split UTF-8 bytes & shrinks oversized buffer cleanly.
        var lineBuffer = new TaskIncrementalLineBuffer();
        var emitted = new List<string>();
        byte[] utf8Payload = Encoding.UTF8.GetBytes("alpha-你好\r\n" + new string('x', 10_000) + "\ntail");
        lineBuffer.FeedBytes(utf8Payload.AsSpan(0, 8), emitted.Add);
        lineBuffer.FeedBytes(utf8Payload.AsSpan(8), emitted.Add);
        lineBuffer.Flush(emitted.Add);

        Assert.Equal(3, emitted.Count);
        Assert.Equal("alpha-你好", emitted[0]);
        Assert.Equal(10_000, emitted[1].Length);
        Assert.Equal("tail", emitted[2]);

        // TaskProblemDiagnosticPublisher deduplicates in O(1) and batches per chunk.
        var diagStore = new WorkspaceDiagnosticStore();
        int changedCount = 0;
        diagStore.Changed += _ => changedCount++;

        var publisher = new TaskProblemDiagnosticPublisher(diagStore, "build-task", initialGeneration: 1, [tsc]);
        string chunk = string.Join('\n',
        [
            "\u001b[31msrc/app.ts(10,2): error TS1001: First error\u001b[0m",
            "src/app.ts(10,2): error TS1001: First error", // exact duplicate -> deduped
            "src/app.ts(20,4): warning TS2002: Second warning",
            "",
        ]);
        publisher.FeedChunk(chunk);
        publisher.FlushChunks();

        Assert.Equal(2, publisher.ProblemCount);
        Assert.Equal(new WorkspaceDiagnosticCounts(Errors: 1, Warnings: 1, Information: 0, Hints: 0), diagStore.GetCounts());
        Assert.Equal(1, changedCount); // Entire chunk published in a single batched update!
    }

    // -------------------------------------------------------------------------
    // 9. SearchGlobFilter Fast-Path Classifier & WorkspaceSearchService UTF-8 Pooled Search
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SearchGlobFilter_FastPathGitignore_AndWorkspaceSearchUtf8PooledLiteral()
    {
        // Fast path compiles 0 regexes for standard default excludes + .gitignore rules!
        var filter = SearchGlobFilter.Create(
            includeGlob: "**/*.cs,*.ts",
            excludeGlob: "**/dist/**,**/*.log,**/*.min.js,temp*,src/gen,**/Makefile",
            useDefaultExcludes: true);

        Assert.False(filter.HasExcludeNegation);
        Assert.Equal(0, filter.CompiledRegexCount);

        Assert.True(filter.ShouldSkipDirectory("node_modules"));
        Assert.True(filter.ShouldSkipDirectory("a/b/dist"));
        Assert.True(filter.ShouldSkipDirectory("src/gen/sub"));
        Assert.False(filter.ShouldSkipDirectory("src/app"));

        Assert.True(filter.MatchesFile("src/app/Program.cs"));
        Assert.True(filter.MatchesFile("index.ts"));
        Assert.False(filter.MatchesFile("src/app/debug.log"));
        Assert.False(filter.MatchesFile("src/app/bundle.min.js"));
        Assert.False(filter.MatchesFile("src/app/temp_cache.cs"));
        Assert.False(filter.MatchesFile("src/gen/Generated.cs"));
        Assert.False(filter.MatchesFile("docs/Makefile"));

        // Zero-allocation NormalizeRelativePath returns exact same string instance when already normalized.
        const string alreadyNormalized = "src/app/Program.cs";
        Assert.Same(alreadyNormalized, SearchGlobFilter.NormalizeRelativePath(alreadyNormalized));
        Assert.Equal("src/app/Program.cs", SearchGlobFilter.NormalizeRelativePath("./src\\app\\Program.cs/"));

        // Negation rules still override excludes faithfully.
        var negated = SearchGlobFilter.Create(null, "*.log,!important.log", useDefaultExcludes: false);
        Assert.True(negated.HasExcludeNegation);
        Assert.False(negated.MatchesFile("a/debug.log"));
        Assert.True(negated.MatchesFile("a/important.log"));

        // WorkspaceSearchService UTF-8 pooled byte scanner (small file, multi-chunk CRLF file, Unicode, binary, UTF-16).
        var ws = PathIn("search-ws");
        Directory.CreateDirectory(ws);

        await File.WriteAllTextAsync(Path.Combine(ws, "small.cs"), "alpha NeedleToken beta\r\nsecond line\r\n", new UTF8Encoding(false));

        // Multi-chunk >20KB UTF-8 file with CRLF and match near end + Café Unicode line.
        var bigSb = new StringBuilder(24_000);
        for (int i = 1; i <= 500; i++)
            bigSb.Append("padding_line_").Append(i).Append("_0123456789abcdefghijklmnopqrstuvwxyz\r\n");
        bigSb.Append("target needletoken Café end\r\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "big.cs"), bigSb.ToString(), new UTF8Encoding(false));

        // UTF-8 BOM file
        await File.WriteAllTextAsync(Path.Combine(ws, "bom.cs"), "bom NeedleToken line\n", new UTF8Encoding(true));

        // UTF-16 LE BOM file (exercises PrebufferedStream fallback without rewind)
        await File.WriteAllTextAsync(Path.Combine(ws, "utf16.cs"), "utf16 NeedleToken line\n", Encoding.Unicode);

        // Invalid UTF-8 & NUL binary files must be skipped cleanly.
        await File.WriteAllBytesAsync(Path.Combine(ws, "badutf8.cs"), [0x61, 0x62, 0xFF, 0xFE, 0x80]);
        await File.WriteAllBytesAsync(Path.Combine(ws, "nul.cs"), Encoding.UTF8.GetBytes("NeedleToken\0binary"));

        var search = WorkspaceSearchService.Default;

        // Case-insensitive ASCII literal search across UTF-8 pooled path + UTF-16 fallback.
        var ciRes = await search.SearchAsync([ws], new WorkspaceSearchQuery("NEEDLETOKEN", MatchCase: false, WholeWord: true));
        Assert.Equal(4, ciRes.Files.Count);
        Assert.Equal(4, ciRes.TotalMatchCount);
        Assert.Equal(2, ciRes.SkippedBinaryFileCount);

        // Case-sensitive exact UTF-8 byte search.
        var csRes = await search.SearchAsync([ws], new WorkspaceSearchQuery("NeedleToken", MatchCase: true));
        Assert.Equal(3, csRes.Files.Count); // big.cs has lowercase "needletoken"

        // Non-ASCII case-insensitive search ("café" matches "Café").
        var unicodeRes = await search.SearchAsync([ws], new WorkspaceSearchQuery("café", MatchCase: false));
        var unicodeFile = Assert.Single(unicodeRes.Files);
        Assert.Equal("big.cs", unicodeFile.RelativePath);
        Assert.Equal(501, unicodeFile.Matches[0].StartLineNumber);
    }

    // -------------------------------------------------------------------------
    // 10. LocalHistoryStore Oversized Zero-Encode Skip & Pooled Roundtrip
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LocalHistoryStore_OversizedFileSkipsEncode_AndPooledRoundtripWorks()
    {
        var historyDir = PathIn("local-history");
        var sourceFile = PathIn("workspace", "demo.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        await File.WriteAllTextAsync(sourceFile, "init");

        using var store = new LocalHistoryStore(historyDir, maxEntriesPerFile: 5, maxFileSizeBytes: 1024);

        // Exceeds by char length (> 1024) -> rejected immediately before UTF-8 encoding.
        var oversizedAscii = new string('A', 2000);
        Assert.Null(await store.RecordSnapshotAsync(sourceFile, oversizedAscii));

        // Char length (400 <= 1024), but UTF-8 byte count (400 * 3 = 1200 > 1024) -> rejected before encoding buffer rent.
        var oversizedCjk = new string('中', 400);
        Assert.Null(await store.RecordSnapshotAsync(sourceFile, oversizedCjk));

        Assert.Empty(await store.ListEntriesAsync(sourceFile));

        // Valid content uses rented ArrayPool buffer and roundtrips accurately.
        const string validText = "public class Demo { // 你好世界\n}\n";
        var e1 = await store.RecordSnapshotAsync(sourceFile, validText, source: "save");
        Assert.NotNull(e1);
        Assert.Equal(Encoding.UTF8.GetByteCount(validText), e1!.ByteLength);
        Assert.Equal(validText, await store.ReadSnapshotTextAsync(e1));

        // Consecutive identical content deduplicates without creating another snapshot.
        var dup = await store.RecordSnapshotAsync(sourceFile, validText, source: "save");
        Assert.Equal(e1.Id, dup!.Id);
        Assert.Single(await store.ListEntriesAsync(sourceFile));
    }

    // -------------------------------------------------------------------------
    // 11. DebugSession O(1) Output Queue, Terminated Session Cap & DAP Framer
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSession_O1OutputQueue_TerminatedCap_AndDapFramerRoundtrip()
    {
        // 1. DAP framer zero-ASCII-string encode/decode roundtrip (including split-byte reads).
        var payloadObj = new JsonObject
        {
            ["seq"] = 1,
            ["type"] = "event",
            ["event"] = "output",
            ["body"] = new JsonObject { ["output"] = "你好 DAP frame\n" },
        };
        byte[] payloadBytes = DapProtocolFramer.SerializeJsonObject(payloadObj);
        byte[] encoded = DapProtocolFramer.EncodeFrame(payloadBytes);

        using (var ms = new MemoryStream())
        {
            await DapProtocolFramer.WriteFrameAsync(ms, payloadBytes);
            Assert.Equal(encoded, ms.ToArray());

            ms.Position = 0;
            var reader = new DapFrameReader(ms);
            byte[]? decoded = await reader.ReadMessageAsync();
            Assert.NotNull(decoded);
            Assert.Equal(payloadBytes, decoded);
        }

        // 2. O(1) output queue cap (> 10_000 events) + DebugSessionManager terminated retention cap.
        var breakpoints = new BreakpointStore();
        var dapWs = PathIn("dap-ws");
        Directory.CreateDirectory(dapWs);

        MinimalPipeDapServer? activeServer = null;
        var createdServers = new List<MinimalPipeDapServer>();
        var transport = new StreamDapTransport((_, _, _) =>
        {
            var srv = new MinimalPipeDapServer();
            createdServers.Add(srv);
            activeServer = srv;
            return Task.FromResult(srv.CreateConnection());
        });

        await using var manager = new DebugSessionManager(breakpoints, transport);
        var adapterDescriptor = new DapAdapterDescriptor("mock", Environment.ProcessPath!, []);

        DebugSessionId? lastSessionId = null;
        try
        {
            for (int s = 0; s < 6; s++)
            {
                var session = await manager.StartSessionAsync(new DebugSessionStartOptions
                {
                    Configuration = new LaunchConfiguration(
                        Name: $"Session-{s}",
                        Type: "mock",
                        Request: "launch",
                        Program: Path.Combine(dapWs, "demo.py")),
                    Adapter = adapterDescriptor,
                    IsWorkspaceTrusted = true,
                    WorkspaceRoot = dapWs,
                });

                lastSessionId = session.Id;

                if (s == 0)
                {
                    // Push 10,020 output events into the O(1) Queue<DapOutputEvent> and verify cap = 10,000 FIFO.
                    for (int i = 0; i < 10_020; i++)
                    {
                        await activeServer!.SendOutputAsync($"line-{i}\n");
                    }

                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    while (DateTime.UtcNow < deadline)
                    {
                        var log = session.OutputLog;
                        if (log.Count == 10_000 && log[^1].Output == "line-10019\n")
                            break;
                        await Task.Delay(10);
                    }

                    var finalLog = session.OutputLog;
                    Assert.Equal(10_000, finalLog.Count);
                    Assert.Equal("line-20\n", finalLog[0].Output);
                    Assert.Equal("line-10019\n", finalLog[^1].Output);
                }

                await manager.StopSessionAsync(session.Id, terminateDebuggeeOverride: true);
            }

            // Terminated session retention is bounded to MaxRetainedTerminatedSessions (4) and keeps latest session.
            Assert.True(manager.GetSessions().Count <= DebugSessionManager.MaxRetainedTerminatedSessions);
            Assert.NotNull(lastSessionId);
            Assert.NotNull(manager.GetSession(lastSessionId!.Value));
        }
        finally
        {
            foreach (var srv in createdServers)
                await srv.DisposeAsync();
        }
    }

    // -------------------------------------------------------------------------
    // 12. DraftBackupScheduler Slot Eviction, RecoveryStore Cache & AotJson Cache
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DraftBackupScheduler_SettledSlotCleanup_RecoveryStoreCache_AndAotJsonCache()
    {
        var clock = new SimpleTimeProvider(new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero));
        var profileDir = PathIn("recovery-perf");
        var store = new WorkspaceRecoveryStore(profileDir, clock);

        await using var scheduler = new DraftBackupScheduler(store, "ws-perf", PathIn("work"), clock);

        scheduler.ScheduleDirty(new DraftBackupInput(
            DocumentId: "doc-1",
            ResourcePath: "/work/a.cs",
            Revision: 1,
            Text: "v1-content-" + new string('z', 20_000),
            EncodingName: "UTF-8",
            HasBom: false,
            Eol: "\n",
            BaseDiskSha256: string.Empty,
            BaseDiskMissing: true));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await scheduler.WaitForIdleAsync();

        Assert.Equal(1, scheduler.ActiveSlotCount);
        Assert.NotNull(scheduler.GetDocumentStatus("doc-1"));

        // Second commit + GC should hit the in-memory cached manifest at least once.
        scheduler.ScheduleDirty(new DraftBackupInput(
            DocumentId: "doc-1",
            ResourcePath: "/work/a.cs",
            Revision: 2,
            Text: "v2-content-" + new string('y', 20_000),
            EncodingName: "UTF-8",
            HasBom: false,
            Eol: "\n",
            BaseDiskSha256: string.Empty,
            BaseDiskMissing: true));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await scheduler.WaitForIdleAsync();
        Assert.True(store.CachedManifestHitCount > 0);

        // After NotifySaved completes and loop settles, the slot + timer are evicted.
        scheduler.NotifySaved("doc-1", savedRevision: 2);
        await scheduler.WaitForIdleAsync();
        Assert.Equal(0, scheduler.ActiveSlotCount);
        Assert.Null(scheduler.GetDocumentStatus("doc-1"));

        // Same for NotifyDiscarded.
        scheduler.ScheduleDirty(new DraftBackupInput(
            DocumentId: "doc-2",
            ResourcePath: "/work/b.cs",
            Revision: 1,
            Text: "discard-content",
            EncodingName: "UTF-8",
            HasBom: false,
            Eol: "\n",
            BaseDiskSha256: string.Empty,
            BaseDiskMissing: true));
        scheduler.NotifyDiscarded("doc-2");
        await scheduler.WaitForIdleAsync();
        Assert.Equal(0, scheduler.ActiveSlotCount);
        Assert.Null(scheduler.GetDocumentStatus("doc-2"));

        // AotJson cached small integers (0..64), empty string, and re-entrant WriteElement.
        for (int i = 0; i <= 64; i++)
        {
            Assert.Equal(i, AotJson.Element(i).GetInt32());
            Assert.Equal((long)i, AotJson.Element((long)i).GetInt64());
            Assert.Equal(i, AotJson.ElementFromObject(i).GetInt32());
        }
        Assert.Equal(-1, AotJson.Element(-1).GetInt32());
        Assert.Equal(65, AotJson.Element(65).GetInt32());
        Assert.Equal(string.Empty, AotJson.Element(string.Empty).GetString());
        Assert.Equal(JsonValueKind.Null, AotJson.Element((string?)null).ValueKind);

        var nested = AotJson.WriteElement(outer =>
        {
            outer.WriteStartObject();
            var inner = AotJson.WriteElement(w =>
            {
                w.WriteStartArray();
                w.WriteNumberValue(10);
                w.WriteStringValue("reentrant");
                w.WriteEndArray();
            });
            outer.WritePropertyName("nested");
            inner.WriteTo(outer);
            outer.WriteEndObject();
        });
        Assert.Equal(10, nested.GetProperty("nested")[0].GetInt32());
        Assert.Equal("reentrant", nested.GetProperty("nested")[1].GetString());
    }

    // -------------------------------------------------------------------------
    // Test Helpers
    // -------------------------------------------------------------------------

    private sealed class SimpleTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset now = startUtc;
        private readonly Lock gate = new();
        private readonly List<SimpleTimer> timers = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
                return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new SimpleTimer(this, callback, state);
            lock (gate)
                timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (gate)
            {
                now += delta;
                for (int i = 0; i < timers.Count; i++)
                {
                    var t = timers[i];
                    if (t.TryCollectDue(now, out var cb, out var st))
                        due.Add((cb, st));
                }
            }

            foreach (var (cb, st) in due)
                cb(st);
        }

        private sealed class SimpleTimer(SimpleTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? dueAtUtc;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.gate)
                {
                    if (disposed)
                        return false;
                    dueAtUtc = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                    return true;
                }
            }

            public bool TryCollectDue(DateTimeOffset currentUtc, out TimerCallback cb, out object? st)
            {
                if (!disposed && dueAtUtc.HasValue && currentUtc >= dueAtUtc.Value)
                {
                    dueAtUtc = null;
                    cb = callback;
                    st = state;
                    return true;
                }

                cb = null!;
                st = null;
                return false;
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    disposed = true;
                    dueAtUtc = null;
                    owner.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class MinimalPipeDapServer : IAsyncDisposable
    {
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream serverRead;
        private readonly Stream serverWrite;
        private readonly Stream clientRead;
        private readonly Stream clientWrite;
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private readonly CancellationTokenSource cts = new();
        private readonly Task loopTask;
        private int seq;

        public MinimalPipeDapServer()
        {
            serverRead = clientToServer.Reader.AsStream();
            serverWrite = serverToClient.Writer.AsStream();
            clientRead = serverToClient.Reader.AsStream();
            clientWrite = clientToServer.Writer.AsStream();
            loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }

        public DapTransportConnection CreateConnection() => new(
            input: clientRead,
            output: clientWrite,
            processId: null,
            disposeAsync: () =>
            {
                try { clientToServer.Writer.Complete(); } catch { }
                try { serverToClient.Reader.Complete(); } catch { }
                return ValueTask.CompletedTask;
            });

        public Task SendOutputAsync(string text) => WriteAsync(new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref seq),
            ["type"] = "event",
            ["event"] = "output",
            ["body"] = new JsonObject
            {
                ["category"] = "stdout",
                ["output"] = text,
            },
        });

        private async Task RunLoopAsync(CancellationToken ct)
        {
            var reader = new DapFrameReader(serverRead);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var payload = await reader.ReadMessageAsync(ct).ConfigureAwait(false);
                    if (payload is null)
                        break;

                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    if (root.GetProperty("type").GetString() != "request")
                        continue;

                    int reqSeq = root.GetProperty("seq").GetInt32();
                    string command = root.GetProperty("command").GetString() ?? string.Empty;

                    if (command == "initialize")
                    {
                        await SendResponseAsync(reqSeq, command, new JsonObject
                        {
                            ["supportsConfigurationDoneRequest"] = true,
                        }).ConfigureAwait(false);
                    }
                    else if (command is "launch" or "attach")
                    {
                        await SendResponseAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                        await WriteAsync(new JsonObject
                        {
                            ["seq"] = Interlocked.Increment(ref seq),
                            ["type"] = "event",
                            ["event"] = "initialized",
                        }).ConfigureAwait(false);
                    }
                    else if (command == "disconnect")
                    {
                        await SendResponseAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                        serverToClient.Writer.Complete();
                        break;
                    }
                    else
                    {
                        await SendResponseAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
        }

        private Task SendResponseAsync(int reqSeq, string command, JsonObject body) => WriteAsync(new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref seq),
            ["type"] = "response",
            ["request_seq"] = reqSeq,
            ["success"] = true,
            ["command"] = command,
            ["body"] = body,
        });

        private async Task WriteAsync(JsonObject obj)
        {
            var payload = DapProtocolFramer.SerializeJsonObject(obj);
            await writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await DapProtocolFramer.WriteFrameAsync(serverWrite, payload).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            try { clientToServer.Writer.Complete(); } catch { }
            try { serverToClient.Reader.Complete(); } catch { }
            try { clientToServer.Reader.Complete(); } catch { }
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            cts.Dispose();
            writeGate.Dispose();
        }
    }
}
