using System.Text;
using System.Text.Json;
using AwA.Code.Core.Git;
using AwA.Code.Core.Workspace;

namespace AwA.Code.Tests;

public sealed class CodeWorkspaceAndLocalHistoryTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-ws-history-");

    private string PathIn(string relative) =>
        Path.Combine(tempRoot.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

    private string CreateSubdir(string relative)
    {
        var full = PathIn(relative);
        Directory.CreateDirectory(full);
        return full;
    }

    [Fact]
    public void CodeWorkspaceFile_ParseJsonc_ResolvesDeduplicatesAndExtractsAllSections()
    {
        var wsDir = CreateSubdir("ws");
        var alphaDir = CreateSubdir("ws/apps/alpha");
        var betaDir = CreateSubdir("shared/beta");
        var externalDir = CreateSubdir("external-lib");

        var alphaLink = Path.Combine(wsDir, "alpha-link");
        bool symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(alphaLink, alphaDir);
            symlinkCreated = true;
        }
        catch
        {
            // Platform/permission may disallow symlinks (e.g. non-admin Windows).
        }

        var workspaceFilePath = Path.Combine(wsDir, "multi-root.code-workspace");
        var externalEscaped = JsonEncodedText.Encode(externalDir).ToString();
        var symlinkEntryJson = symlinkCreated
            ? "{ \"path\": \"./alpha-link\", \"name\": \"Symlink Duplicate\" },"
            : string.Empty;

        var jsonc = $$"""
            // Leading single-line comment
            /* Multi-line
               block comment */
            {
              "folders": [
                { "path": "apps/alpha", "name": "Alpha App" }, // inline comment
                { "path": "./apps/../apps/alpha", "name": "Relative Duplicate" },
                {{symlinkEntryJson}}
                { "path": "../shared/beta" },
                { "path": "{{externalEscaped}}", "name": "External Lib" }, // trailing comma!
              ],
              "settings": {
                // Comment inside settings, plus comment-like URL inside string literal
                "editor.tabSize": 2,
                "custom.docsUrl": "https://example.com/a/*not-a-comment*/b",
              },
              "launch": {
                "version": "0.2.0",
                "configurations": [
                  { "name": "Run Alpha", "type": "coreclr", "request": "launch" },
                ],
              },
              "tasks": {
                "version": "2.0.0",
                "tasks": [
                  { "label": "build", "type": "shell", "command": "dotnet build" },
                ],
              },
              "extensions": {
                "recommendations": [
                  "ms-dotnettools.csharp",
                  "MS-DOTNETTOOLS.CSHARP",
                  "eamodio.gitlens",
                ],
                "unwantedRecommendations": [
                  "legacy.unused",
                ],
              },
            }
            """;

        // Prefix UTF-8 BOM to verify BOM stripping as well.
        var doc = CodeWorkspaceFile.Parse(workspaceFilePath, "\uFEFF" + jsonc);

        Assert.Empty(doc.Diagnostics);
        Assert.Equal(Path.GetFullPath(workspaceFilePath), doc.FilePath);
        Assert.Equal(3, doc.Folders.Count);

        // First-seen order & deduplication preserved (relative duplicate & symlink alias ignored).
        Assert.Equal("apps/alpha", doc.Folders[0].RawPath);
        Assert.Equal(CodeWorkspaceFile.CanonicalizePath(alphaDir), doc.Folders[0].ResolvedPath);
        Assert.Equal("Alpha App", doc.Folders[0].DisplayName);
        Assert.Equal("Alpha App", doc.Folders[0].ExplicitName);

        Assert.Equal("../shared/beta", doc.Folders[1].RawPath);
        Assert.Equal(CodeWorkspaceFile.CanonicalizePath(betaDir), doc.Folders[1].ResolvedPath);
        Assert.Equal("beta", doc.Folders[1].DisplayName);
        Assert.Null(doc.Folders[1].ExplicitName);

        Assert.Equal(externalDir, doc.Folders[2].RawPath);
        Assert.Equal(CodeWorkspaceFile.CanonicalizePath(externalDir), doc.Folders[2].ResolvedPath);
        Assert.Equal("External Lib", doc.Folders[2].DisplayName);
        Assert.Equal("External Lib", doc.Folders[2].ExplicitName);

        // settings/launch/tasks are extracted as valid strict JSON with string literals intact.
        Assert.NotNull(doc.SettingsRawJson);
        using (var settingsJson = JsonDocument.Parse(doc.SettingsRawJson))
        {
            Assert.Equal(2, settingsJson.RootElement.GetProperty("editor.tabSize").GetInt32());
            Assert.Equal(
                "https://example.com/a/*not-a-comment*/b",
                settingsJson.RootElement.GetProperty("custom.docsUrl").GetString());
        }

        Assert.NotNull(doc.LaunchRawJson);
        using (var launchJson = JsonDocument.Parse(doc.LaunchRawJson))
        {
            Assert.Equal("0.2.0", launchJson.RootElement.GetProperty("version").GetString());
            Assert.Equal(1, launchJson.RootElement.GetProperty("configurations").GetArrayLength());
        }

        Assert.NotNull(doc.TasksRawJson);
        using (var tasksJson = JsonDocument.Parse(doc.TasksRawJson))
        {
            Assert.Equal("2.0.0", tasksJson.RootElement.GetProperty("version").GetString());
            Assert.Equal("build", tasksJson.RootElement.GetProperty("tasks")[0].GetProperty("label").GetString());
        }

        // Extensions deduplicated case-insensitively preserving first-seen casing.
        Assert.Equal(["ms-dotnettools.csharp", "eamodio.gitlens"], doc.Extensions.Recommendations);
        Assert.Equal(["legacy.unused"], doc.Extensions.UnwantedRecommendations);
    }

    [Fact]
    public async Task CodeWorkspaceFile_AddRemoveReorderAndAtomicSaveRoundTrip_PreservesAllSections()
    {
        var wsDir = CreateSubdir("roundtrip");
        var dirA = CreateSubdir("roundtrip/alpha");
        var dirB = CreateSubdir("roundtrip/beta");
        var dirC = CreateSubdir("roundtrip/gamma");
        var dirAbs = CreateSubdir("outside-abs");
        var wsPath = Path.Combine(wsDir, "team.code-workspace");

        var initialJson = """
            {
              "folders": [
                { "path": "alpha", "name": "Alpha Core" },
                { "path": "beta" }
              ],
              "settings": {
                "files.autoSave": "afterDelay",
                "editor.fontSize": 14
              },
              "launch": {
                "version": "0.2.0",
                "configurations": []
              },
              "tasks": {
                "version": "2.0.0",
                "tasks": [
                  { "label": "test", "type": "shell", "command": "dotnet test" }
                ]
              },
              "extensions": {
                "recommendations": ["ms-dotnettools.csharp"],
                "unwantedRecommendations": ["bad.ext"]
              }
            }
            """;

        var doc = CodeWorkspaceFile.Parse(wsPath, initialJson);
        Assert.Equal(2, doc.Folders.Count);

        // Add gamma (relative) and outside-abs (absolute), plus duplicate add of alpha (no-op).
        doc = CodeWorkspaceFile.AddFolder(doc, dirC, explicitName: "Gamma UI", preferRelative: true);
        doc = CodeWorkspaceFile.AddFolder(doc, dirAbs, explicitName: null, preferRelative: false);
        doc = CodeWorkspaceFile.AddFolder(doc, dirA, explicitName: null, preferRelative: true);
        Assert.Equal(4, doc.Folders.Count);
        Assert.Equal("gamma", doc.Folders[2].RawPath);
        Assert.Equal("Gamma UI", doc.Folders[2].ExplicitName);
        Assert.Equal(CodeWorkspaceFile.CanonicalizePath(dirAbs), doc.Folders[3].RawPath);

        // Reorder: move outside-abs (index 3) to index 0; out-of-range reorder is a clean no-op.
        doc = CodeWorkspaceFile.ReorderFolder(doc, 3, 0);
        doc = CodeWorkspaceFile.ReorderFolder(doc, -1, 1);
        doc = CodeWorkspaceFile.ReorderFolder(doc, 0, 99);
        Assert.Equal(["outside-abs", "Alpha Core", "beta", "Gamma UI"], doc.Folders.Select(static f => f.DisplayName));

        // Remove beta by absolute path.
        doc = CodeWorkspaceFile.RemoveFolder(doc, dirB);
        Assert.Equal(["outside-abs", "Alpha Core", "Gamma UI"], doc.Folders.Select(static f => f.DisplayName));

        // Atomic save and reload via both LoadFromFileAsync and LoadFromFile.
        await CodeWorkspaceFile.SaveToFileAsync(doc);

        // Ensure no leftover temp files remain next to the workspace file.
        var leftoverTemps = Directory.GetFiles(wsDir, "*.tmp");
        Assert.Empty(leftoverTemps);

        var reloadedAsync = await CodeWorkspaceFile.LoadFromFileAsync(wsPath);
        var reloadedSync = CodeWorkspaceFile.LoadFromFile(wsPath);

        foreach (var reloaded in new[] { reloadedAsync, reloadedSync })
        {
            Assert.Empty(reloaded.Diagnostics);
            Assert.Equal(3, reloaded.Folders.Count);
            Assert.Equal(["outside-abs", "Alpha Core", "Gamma UI"], reloaded.Folders.Select(static f => f.DisplayName));
            Assert.Equal("Alpha Core", reloaded.Folders[1].ExplicitName);
            Assert.Null(reloaded.Folders[0].ExplicitName);
            Assert.Equal("gamma", reloaded.Folders[2].RawPath);

            Assert.NotNull(reloaded.SettingsRawJson);
            using (var s = JsonDocument.Parse(reloaded.SettingsRawJson))
            {
                Assert.Equal("afterDelay", s.RootElement.GetProperty("files.autoSave").GetString());
                Assert.Equal(14, s.RootElement.GetProperty("editor.fontSize").GetInt32());
            }

            Assert.NotNull(reloaded.LaunchRawJson);
            using (var l = JsonDocument.Parse(reloaded.LaunchRawJson))
                Assert.Equal("0.2.0", l.RootElement.GetProperty("version").GetString());

            Assert.NotNull(reloaded.TasksRawJson);
            using (var t = JsonDocument.Parse(reloaded.TasksRawJson))
                Assert.Equal("test", t.RootElement.GetProperty("tasks")[0].GetProperty("label").GetString());

            Assert.Equal(["ms-dotnettools.csharp"], reloaded.Extensions.Recommendations);
            Assert.Equal(["bad.ext"], reloaded.Extensions.UnwantedRecommendations);
        }

        // Verify Serialize produces clean indented strict JSON directly parseable without JSONC options.
        var serialized = CodeWorkspaceFile.Serialize(doc);
        using var strictDoc = JsonDocument.Parse(serialized);
        Assert.Equal(3, strictDoc.RootElement.GetProperty("folders").GetArrayLength());
    }

    [Fact]
    public async Task CodeWorkspaceFile_MalformedInputsAndMissingFile_RecoverWithDiagnosticsWithoutThrowing()
    {
        var wsDir = CreateSubdir("malformed");
        var validDir = CreateSubdir("malformed/good");
        var wsPath = Path.Combine(wsDir, "broken.code-workspace");

        // 1. Broken JSON syntax.
        var syntaxBad = CodeWorkspaceFile.Parse(wsPath, "{ \"folders\": [ { \"path\": \"good\" ");
        Assert.Empty(syntaxBad.Folders);
        Assert.NotEmpty(syntaxBad.Diagnostics);

        // 2. Unterminated block comment.
        var unterminatedComment = CodeWorkspaceFile.Parse(wsPath, "/* unclosed comment { \"folders\": [] }");
        Assert.Empty(unterminatedComment.Folders);
        Assert.NotEmpty(unterminatedComment.Diagnostics);

        // 3. Non-object JSON root (array).
        var arrayRoot = CodeWorkspaceFile.Parse(wsPath, "[ { \"path\": \"good\" } ]");
        Assert.Empty(arrayRoot.Folders);
        Assert.NotEmpty(arrayRoot.Diagnostics);

        // 4. Empty / comment-only workspace file -> valid empty workspace, no throw.
        var commentOnly = CodeWorkspaceFile.Parse(wsPath, "// just a comment\n/* nothing here */");
        Assert.Empty(commentOnly.Folders);
        Assert.Empty(commentOnly.Diagnostics);

        // 5. Partially malformed entries -> records non-fatal diagnostics while keeping valid folders and recommendations.
        var partialJson = """
            {
              "folders": [
                "not-an-object",
                { "name": "Missing Path" },
                { "path": "   " },
                { "path": "good", "name": 12345 }
              ],
              "settings": "not-an-object",
              "launch": [1, 2, 3],
              "tasks": 42,
              "extensions": {
                "recommendations": [123, "   ", "valid.ext"],
                "unwantedRecommendations": "wrong-type"
              }
            }
            """;
        var partial = CodeWorkspaceFile.Parse(wsPath, partialJson);
        Assert.Single(partial.Folders);
        Assert.Equal(CodeWorkspaceFile.CanonicalizePath(validDir), partial.Folders[0].ResolvedPath);
        Assert.Equal("good", partial.Folders[0].DisplayName);
        Assert.Null(partial.Folders[0].ExplicitName);
        Assert.Null(partial.SettingsRawJson);
        Assert.Null(partial.LaunchRawJson);
        Assert.Null(partial.TasksRawJson);
        Assert.Equal(["valid.ext"], partial.Extensions.Recommendations);
        Assert.Empty(partial.Extensions.UnwantedRecommendations);
        Assert.True(partial.Diagnostics.Count >= 8);

        // 6. Missing file on disk -> diagnostic instead of throwing.
        var missingPath = Path.Combine(wsDir, "does-not-exist.code-workspace");
        var missingSync = CodeWorkspaceFile.LoadFromFile(missingPath);
        var missingAsync = await CodeWorkspaceFile.LoadFromFileAsync(missingPath);
        Assert.Empty(missingSync.Folders);
        Assert.NotEmpty(missingSync.Diagnostics);
        Assert.Empty(missingAsync.Folders);
        Assert.NotEmpty(missingAsync.Diagnostics);
    }

    [Fact]
    public async Task LocalHistoryStore_RecordListReadAndMissingSnapFiltering_UsesSchemaV1Layout()
    {
        var historyRoot = CreateSubdir("history-basic");
        var sourceFile = PathIn("project/Program.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        await File.WriteAllTextAsync(sourceFile, "Console.WriteLine(\"v3\");", Utf8NoBom);

        using var store = new LocalHistoryStore(historyRoot);

        var t1 = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 14, 10, 5, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 14, 10, 10, 0, TimeSpan.Zero);

        var e1 = await store.RecordSnapshotAsync(sourceFile, "v1\nline2", source: "save", timestampUtc: t1);
        var e2 = await store.RecordSnapshotAsync(sourceFile, "v2\n中文内容", source: "rename", label: "Renamed", timestampUtc: t2);
        var e3 = await store.RecordSnapshotAsync(sourceFile, "v3\nfinal", source: "restore", timestampUtc: t3);

        Assert.NotNull(e1);
        Assert.NotNull(e2);
        Assert.NotNull(e3);

        // Verify directory layout: <rootDirectory>/<fileHash16>/entries.json (schemaVersion 1) + <entryId>.snap
        var bucketDir = store.GetFileHistoryDirectory(sourceFile);
        Assert.Equal(16, Path.GetFileName(bucketDir).Length);
        var indexPath = Path.Combine(bucketDir, "entries.json");
        Assert.True(File.Exists(indexPath));
        Assert.True(File.Exists(e1.SnapshotPath));
        Assert.True(File.Exists(e2.SnapshotPath));
        Assert.True(File.Exists(e3.SnapshotPath));
        Assert.EndsWith(".snap", e3.SnapshotPath, StringComparison.Ordinal);

        using (var indexDoc = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath, Utf8NoBom)))
        {
            Assert.Equal(1, indexDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(3, indexDoc.RootElement.GetProperty("entries").GetArrayLength());
        }

        // ListEntriesAsync returns newest-first order.
        var listed = await store.ListEntriesAsync(sourceFile);
        Assert.Equal(3, listed.Count);
        Assert.Equal([e3.Id, e2.Id, e1.Id], listed.Select(static e => e.Id));
        Assert.Equal("Program.cs", listed[0].FileName);
        Assert.Equal("Renamed", listed[1].Label);
        Assert.Equal(Utf8NoBom.GetByteCount("v2\n中文内容"), listed[1].ByteLength);

        // ReadSnapshotTextAsync returns exact UTF-8 text.
        Assert.Equal("v1\nline2", await store.ReadSnapshotTextAsync(e1));
        Assert.Equal("v2\n中文内容", await store.ReadSnapshotTextAsync(e2));
        Assert.Equal("v3\nfinal", await store.ReadSnapshotTextAsync(e3));

        // If a .snap disappears on disk externally, ListEntriesAsync filters it out and ReadSnapshotTextAsync returns null.
        File.Delete(e2.SnapshotPath);
        var afterMissingSnap = await store.ListEntriesAsync(sourceFile);
        Assert.Equal([e3.Id, e1.Id], afterMissingSnap.Select(static e => e.Id));
        Assert.Null(await store.ReadSnapshotTextAsync(e2));
    }

    [Fact]
    public async Task LocalHistoryStore_Sha256Deduplication_SkipsConsecutiveIdenticalSavesButAllowsRevert()
    {
        var historyRoot = CreateSubdir("history-dedup");
        var sourceFile = PathIn("project/Service.cs");

        using var store = new LocalHistoryStore(historyRoot);
        var bucketDir = store.GetFileHistoryDirectory(sourceFile);

        var t1 = new DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(1);
        var t3 = t1.AddMinutes(2);
        var t4 = t1.AddMinutes(3);

        var first = await store.RecordSnapshotAsync(sourceFile, "content-A", timestampUtc: t1);
        var duplicate = await store.RecordSnapshotAsync(sourceFile, "content-A", timestampUtc: t2);

        Assert.NotNull(first);
        Assert.NotNull(duplicate);
        Assert.Equal(first.Id, duplicate.Id);
        Assert.Equal(first.ContentSha256, duplicate.ContentSha256);
        Assert.Single(Directory.GetFiles(bucketDir, "*.snap"));

        var listedAfterDup = await store.ListEntriesAsync(sourceFile);
        Assert.Single(listedAfterDup);

        // Modifying to B and then reverting back to A MUST record both B and the reverted A.
        var second = await store.RecordSnapshotAsync(sourceFile, "content-B", timestampUtc: t3);
        var revertedToA = await store.RecordSnapshotAsync(sourceFile, "content-A", source: "restore", timestampUtc: t4);

        Assert.NotNull(second);
        Assert.NotNull(revertedToA);
        Assert.NotEqual(first.Id, revertedToA.Id);
        Assert.Equal(first.ContentSha256, revertedToA.ContentSha256);

        var listedAfterRevert = await store.ListEntriesAsync(sourceFile);
        Assert.Equal(3, listedAfterRevert.Count);
        Assert.Equal([revertedToA.Id, second.Id, first.Id], listedAfterRevert.Select(static e => e.Id));
        Assert.Equal(3, Directory.GetFiles(bucketDir, "*.snap").Length);
    }

    [Fact]
    public async Task LocalHistoryStore_RetentionEvictionAndMaxFileSizeSkip_EnforcesBoundsOnDisk()
    {
        var historyRoot = CreateSubdir("history-bounds");
        var sourceFile = PathIn("project/BigOrMany.cs");

        // Cap at 3 entries per file and 32 UTF-8 bytes per snapshot.
        using var store = new LocalHistoryStore(historyRoot, maxEntriesPerFile: 3, maxFileSizeBytes: 32);
        var bucketDir = store.GetFileHistoryDirectory(sourceFile);

        var baseTime = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var recorded = new List<LocalHistoryEntry>();
        for (int i = 1; i <= 5; i++)
        {
            var entry = await store.RecordSnapshotAsync(
                sourceFile,
                $"version-{i}",
                timestampUtc: baseTime.AddMinutes(i));
            Assert.NotNull(entry);
            recorded.Add(entry);
        }

        // Only the 3 newest snapshots (v5, v4, v3) survive; oldest .snap files (v1, v2) are deleted on disk.
        var listed = await store.ListEntriesAsync(sourceFile);
        Assert.Equal(3, listed.Count);
        Assert.Equal([recorded[4].Id, recorded[3].Id, recorded[2].Id], listed.Select(static e => e.Id));
        Assert.False(File.Exists(recorded[0].SnapshotPath));
        Assert.False(File.Exists(recorded[1].SnapshotPath));
        Assert.True(File.Exists(recorded[2].SnapshotPath));
        Assert.True(File.Exists(recorded[3].SnapshotPath));
        Assert.True(File.Exists(recorded[4].SnapshotPath));
        Assert.Equal(3, Directory.GetFiles(bucketDir, "*.snap").Length);

        // Exact 32-byte payload succeeds; 33-byte payload & multi-byte UTF-8 > 32 bytes are skipped cleanly.
        var exact32 = new string('x', 32);
        var over33 = new string('y', 33);
        var multiByteOver32 = new string('汉', 11); // 11 * 3 = 33 UTF-8 bytes > 32

        var exactEntry = await store.RecordSnapshotAsync(sourceFile, exact32, timestampUtc: baseTime.AddMinutes(10));
        Assert.NotNull(exactEntry);
        Assert.Equal(32, exactEntry.ByteLength);

        var skippedAscii = await store.RecordSnapshotAsync(sourceFile, over33, timestampUtc: baseTime.AddMinutes(11));
        var skippedUtf8 = await store.RecordSnapshotAsync(sourceFile, multiByteOver32, timestampUtc: baseTime.AddMinutes(12));
        Assert.Null(skippedAscii);
        Assert.Null(skippedUtf8);

        // Ensure oversize skips did not alter surviving entries.
        var finalEntries = await store.ListEntriesAsync(sourceFile);
        Assert.Equal(3, finalEntries.Count);
        Assert.Equal(exactEntry.Id, finalEntries[0].Id);
        Assert.Equal(3, Directory.GetFiles(bucketDir, "*.snap").Length);
    }

    [Fact]
    public async Task LocalHistoryStore_DeleteClearCorruptRecoveryAndConcurrency_RemainSafeAndClean()
    {
        var historyRoot = CreateSubdir("history-ops");
        var fileA = PathIn("project/Alpha.cs");
        var fileB = PathIn("project/Beta.cs");

        using var store = new LocalHistoryStore(historyRoot);
        var baseTime = new DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.Zero);

        var a1 = await store.RecordSnapshotAsync(fileA, "alpha-1", timestampUtc: baseTime.AddMinutes(1));
        var a2 = await store.RecordSnapshotAsync(fileA, "alpha-2", timestampUtc: baseTime.AddMinutes(2));
        var a3 = await store.RecordSnapshotAsync(fileA, "alpha-3", timestampUtc: baseTime.AddMinutes(3));
        var b1 = await store.RecordSnapshotAsync(fileB, "beta-1", timestampUtc: baseTime.AddMinutes(1));
        Assert.NotNull(a1);
        Assert.NotNull(a2);
        Assert.NotNull(a3);
        Assert.NotNull(b1);

        // Delete a2 -> removes from index and disk; non-existent ID returns false.
        Assert.True(await store.DeleteEntryAsync(fileA, a2.Id));
        Assert.False(await store.DeleteEntryAsync(fileA, "non-existent-id"));
        Assert.False(File.Exists(a2.SnapshotPath));

        var remainingA = await store.ListEntriesAsync(fileA);
        Assert.Equal([a3.Id, a1.Id], remainingA.Select(static e => e.Id));

        // Corrupt entries.json for fileA -> ListEntriesAsync returns empty without throwing,
        // and subsequent RecordSnapshotAsync resets cleanly and cleans up orphaned .snap files.
        var bucketA = store.GetFileHistoryDirectory(fileA);
        var indexA = Path.Combine(bucketA, "entries.json");
        await File.WriteAllTextAsync(indexA, "{ corrupt ::: not valid json", Utf8NoBom);

        var listedCorrupt = await store.ListEntriesAsync(fileA);
        Assert.Empty(listedCorrupt);

        var recovered = await store.RecordSnapshotAsync(fileA, "alpha-recovered", timestampUtc: baseTime.AddMinutes(10));
        Assert.NotNull(recovered);
        var listedRecovered = await store.ListEntriesAsync(fileA);
        Assert.Single(listedRecovered);
        Assert.Equal(recovered.Id, listedRecovered[0].Id);
        Assert.Equal("alpha-recovered", await store.ReadSnapshotTextAsync(listedRecovered[0]));
        Assert.Single(Directory.GetFiles(bucketA, "*.snap"));

        // ClearFileHistoryAsync wipes fileA completely without touching fileB.
        await store.ClearFileHistoryAsync(fileA);
        Assert.Empty(await store.ListEntriesAsync(fileA));
        Assert.False(Directory.Exists(bucketA));

        var survivingB = await store.ListEntriesAsync(fileB);
        Assert.Single(survivingB);
        Assert.Equal(b1.Id, survivingB[0].Id);

        // Concurrent saves are serialized safely by the store SemaphoreSlim.
        var concurrentTasks = Enumerable.Range(0, 8)
            .Select(i => store.RecordSnapshotAsync(
                fileB,
                $"beta-concurrent-{i}",
                timestampUtc: baseTime.AddMinutes(20 + i)))
            .ToArray();
        var concurrentResults = await Task.WhenAll(concurrentTasks);
        Assert.All(concurrentResults, static r => Assert.NotNull(r));

        var finalB = await store.ListEntriesAsync(fileB);
        Assert.Equal(9, finalB.Count);
        for (int i = 1; i < finalB.Count; i++)
            Assert.True(finalB[i - 1].TimestampUtc >= finalB[i].TimestampUtc);
    }

    [Fact]
    public void UnifiedTimelineMerger_InterleavesGitCommitsAndLocalHistoryNewestFirstWithEnglishFallbackLabels()
    {
        var t1 = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 14, 17, 30, 0, TimeSpan.FromHours(8)); // 09:30 UTC
        var t3 = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        var t4 = new DateTimeOffset(2026, 12, 14, 5, 15, 0, TimeSpan.FromHours(-5)); // 10:15 UTC
        var t5 = new DateTimeOffset(2026, 12, 14, 10, 45, 0, TimeSpan.Zero);

        var gitCommits = new List<GitCommitSummary>
        {
            new(
                Oid: "1111111111111111111111111111111111111111",
                ShortOid: "1111111",
                Subject: "Initial workspace parser",
                AuthorName: "Alice",
                AuthorEmail: "alice@example.com",
                AuthoredAt: t1,
                ParentOids: []),
            new(
                Oid: "2222222222222222222222222222222222222222",
                ShortOid: "2222222",
                Subject: "Add local history retention",
                AuthorName: "Bob",
                AuthorEmail: "bob@example.com",
                AuthoredAt: t3,
                ParentOids: ["1111111111111111111111111111111111111111"]),
        };

        var localEntries = new List<LocalHistoryEntry>
        {
            new("snap-save", "/repo/Program.cs", "Program.cs", "/hist/snap-save.snap", t2, "save", "aaa", 512),
            new("snap-rename", "/repo/Program.cs", "Program.cs", "/hist/snap-rename.snap", t4, "rename", "bbb", 2048),
            new("snap-restore", "/repo/Program.cs", "Program.cs", "/hist/snap-restore.snap", t5, "restore", "ccc", 1024, "还原至稳定版本"),
        };

        var merged = UnifiedTimelineMerger.Merge(gitCommits, localEntries);

        Assert.Equal(5, merged.Count);

        // Expected newest-first chronological order: t5 (restore), t4 (rename), t3 (git 2222222), t2 (save), t1 (git 1111111).
        Assert.Equal(UnifiedTimelineEntryKind.LocalHistory, merged[0].Kind);
        Assert.Equal("local:snap-restore", merged[0].Id);
        Assert.Contains("Restored", merged[0].Title, StringComparison.Ordinal);
        Assert.Contains("还原至稳定版本", merged[0].Title, StringComparison.Ordinal);
        Assert.Null(merged[0].CommitHash);
        Assert.Equal(localEntries[2], merged[0].LocalHistory);
        Assert.Equal(t5.ToUniversalTime(), merged[0].TimestampUtc);

        Assert.Equal(UnifiedTimelineEntryKind.LocalHistory, merged[1].Kind);
        Assert.Equal("local:snap-rename", merged[1].Id);
        Assert.Equal("Renamed", merged[1].Title);
        Assert.Contains("Local History", merged[1].Subtitle, StringComparison.Ordinal);
        Assert.Equal(t4.ToUniversalTime(), merged[1].TimestampUtc);

        Assert.Equal(UnifiedTimelineEntryKind.GitCommit, merged[2].Kind);
        Assert.Equal("git:2222222222222222222222222222222222222222", merged[2].Id);
        Assert.Contains("2222222", merged[2].Title, StringComparison.Ordinal);
        Assert.Contains("Add local history retention", merged[2].Title, StringComparison.Ordinal);
        Assert.Contains("Bob", merged[2].Subtitle, StringComparison.Ordinal);
        Assert.Equal("2222222222222222222222222222222222222222", merged[2].CommitHash);
        Assert.Null(merged[2].LocalHistory);
        Assert.Equal(t3.ToUniversalTime(), merged[2].TimestampUtc);

        Assert.Equal(UnifiedTimelineEntryKind.LocalHistory, merged[3].Kind);
        Assert.Equal("Saved", merged[3].Title);
        Assert.Equal(t2.ToUniversalTime(), merged[3].TimestampUtc);

        Assert.Equal(UnifiedTimelineEntryKind.GitCommit, merged[4].Kind);
        Assert.Contains("1111111", merged[4].Title, StringComparison.Ordinal);
        Assert.Contains("Initial workspace parser", merged[4].Title, StringComparison.Ordinal);
        Assert.Equal(t1.ToUniversalTime(), merged[4].TimestampUtc);

        // Empty / null inputs produce an empty list cleanly.
        Assert.Empty(UnifiedTimelineMerger.Merge([], []));
        Assert.Empty(UnifiedTimelineMerger.Merge(null, null));
    }

    [Fact]
    public async Task LocalHistoryStore_SymlinkCanonicalizationAndEmptyContent_AndWorkspaceExplicitTargetSave()
    {
        var historyRoot = CreateSubdir("history-symlink");
        var realDir = CreateSubdir("real-src");
        var realFile = Path.Combine(realDir, "EmptyAndLink.cs");
        await File.WriteAllTextAsync(realFile, string.Empty, Utf8NoBom);

        var linkDir = PathIn("link-src");
        bool symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, realDir);
            symlinkCreated = true;
        }
        catch
        {
            // Platform/permission may disallow symlinks.
        }

        using var store = new LocalHistoryStore(historyRoot);
        var t1 = new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(1);

        // Empty content (0 bytes) is recorded and read back cleanly.
        var emptySnap = await store.RecordSnapshotAsync(realFile, string.Empty, timestampUtc: t1);
        Assert.NotNull(emptySnap);
        Assert.Equal(0, emptySnap.ByteLength);
        Assert.Equal(string.Empty, await store.ReadSnapshotTextAsync(emptySnap));

        if (symlinkCreated)
        {
            var viaLink = Path.Combine(linkDir, "EmptyAndLink.cs");
            Assert.Equal(store.GetFileHistoryDirectory(realFile), store.GetFileHistoryDirectory(viaLink));

            // Deduplication works across symlink alias for the same file.
            var dupViaLink = await store.RecordSnapshotAsync(viaLink, string.Empty, timestampUtc: t2);
            Assert.NotNull(dupViaLink);
            Assert.Equal(emptySnap.Id, dupViaLink.Id);

            var editedViaLink = await store.RecordSnapshotAsync(viaLink, "class A {}", timestampUtc: t2);
            Assert.NotNull(editedViaLink);
            var listedViaReal = await store.ListEntriesAsync(realFile);
            Assert.Equal([editedViaLink.Id, emptySnap.Id], listedViaReal.Select(static e => e.Id));
        }

        // SaveToFileAsync with explicit targetPath in a non-existent directory creates directory atomically,
        // and AddFolder with a new explicitName updates the existing folder entry in place.
        var wsSource = PathIn("ws-src/origin.code-workspace");
        var wsTarget = PathIn("ws-exported/nested/saved.code-workspace");
        var doc = CodeWorkspaceFile.Parse(wsSource, "{ \"folders\": [] }");
        doc = CodeWorkspaceFile.AddFolder(doc, realDir, explicitName: "Initial");
        doc = CodeWorkspaceFile.AddFolder(doc, realDir, explicitName: "Renamed");
        Assert.Single(doc.Folders);
        Assert.Equal("Renamed", doc.Folders[0].ExplicitName);
        Assert.Equal("Renamed", doc.Folders[0].DisplayName);

        await CodeWorkspaceFile.SaveToFileAsync(doc, targetPath: wsTarget);
        Assert.True(File.Exists(wsTarget));
        var loaded = await CodeWorkspaceFile.LoadFromFileAsync(wsTarget);
        Assert.Empty(loaded.Diagnostics);
        Assert.Single(loaded.Folders);
        Assert.Equal("Renamed", loaded.Folders[0].DisplayName);
    }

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
}
