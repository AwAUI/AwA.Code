using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Search;

namespace AwA.Code.Tests;

public sealed class CorePerformanceAndMemoryTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-perf-mem-");

    private string WriteTextFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return Path.GetFullPath(fullPath);
    }

    private string WriteBinaryFile(string relativePath, byte[] bytes)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
        return Path.GetFullPath(fullPath);
    }

    [Fact]
    public async Task StreamingSearch_Across400Files_Skips5MbBinaryAndBuildDirectories_MatchesAccuratelyAndFast()
    {
        const int totalSourceFiles = 400;
        const string token = "PERF_SEARCH_TOKEN";

        // 1. Create 400 synthetic source files across 10 folders (100 files contain 2 matches each = 200 matches).
        for (int i = 0; i < totalSourceFiles; i++)
        {
            int bucket = i / 40;
            bool hasMatch = (i % 4) == 0;
            string eol = (i % 2) == 0 ? "\r\n" : "\n";
            string content = hasMatch
                ? $"// synthetic source file {i}{eol}const first = \"{token}_{i}\";{eol}const 中😀 = \"{token}_second\";{eol}"
                : $"// synthetic source file {i}{eol}export const value = {i};{eol}";
            WriteTextFile($"src/mod_{bucket:D2}/file_{i:D3}.ts", content);
        }

        // 2. Create a 5MB binary blob (exceeds default 2MB MaxFileSizeBytes AND contains NUL bytes)
        //    plus a 128KB binary blob (under MaxFileSizeBytes, caught by the 4KB binary probe).
        var fiveMbBinary = new byte[5 * 1024 * 1024];
        Encoding.UTF8.GetBytes($"{token} inside 5mb binary").CopyTo(fiveMbBinary, 0);
        fiveMbBinary[64] = 0x00;
        WriteBinaryFile("assets/huge_5mb.bin", fiveMbBinary);

        var midBinary = new byte[128 * 1024];
        Encoding.UTF8.GetBytes($"{token} inside 128kb binary").CopyTo(midBinary, 0);
        midBinary[128] = 0x00;
        WriteBinaryFile("assets/mid_128kb.bin", midBinary);

        // 3. Populate heavy ignored build/cache directories with matching text that MUST be pruned before recursing.
        string[] ignoredDirs =
        [
            ".git",
            "node_modules",
            "bin",
            "obj",
            ".vs",
            "TestResults",
            "artifacts",
            "__pycache__",
            ".venv",
        ];
        foreach (var dir in ignoredDirs)
        {
            for (int j = 0; j < 5; j++)
                WriteTextFile($"{dir}/sub_{j}/ignored_{j}.cs", $"// {token} should never be scanned");
        }

        var service = new WorkspaceSearchService();
        var sw = Stopwatch.StartNew();
        var result = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: token,
                MatchCase: true,
                UseDefaultExcludes: true,
                UseIgnoreFiles: true));
        sw.Stop();

        Assert.False(result.HasError);
        Assert.False(result.IsTruncated);
        Assert.Equal(100, result.MatchedFileCount);
        Assert.Equal(200, result.TotalMatchCount);
        Assert.Equal(totalSourceFiles, result.SearchedFileCount);
        Assert.Equal(1, result.SkippedLargeFileCount);  // huge_5mb.bin skipped by MaxFileSizeBytes
        Assert.Equal(1, result.SkippedBinaryFileCount); // mid_128kb.bin rejected by 4KB NUL probe
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast streaming search, took {sw.Elapsed.TotalMilliseconds:F0} ms");

        // Ensure zero files from any pruned build/cache directory entered the result set.
        foreach (var file in result.Files)
        {
            Assert.StartsWith("src/", file.RelativePath, StringComparison.Ordinal);
            Assert.Equal(2, file.MatchCount);
            Assert.Equal(2, file.Matches[0].StartLineNumber);
            Assert.Equal(3, file.Matches[1].StartLineNumber);
            // "const 中😀 = \"" -> 6 + 1 + 2 + 4 = 13 UTF-16 code units -> col 14
            Assert.Equal(14, file.Matches[1].StartColumn);
            Assert.Equal(token, file.Matches[1].MatchedText);
        }

        // Verify the 4KB binary probe also rejects the 5MB binary file immediately when MaxFileSizeBytes allows >5MB.
        var swProbe = Stopwatch.StartNew();
        var largeLimitResult = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: token,
                MatchCase: true,
                MaxFileSizeBytes: 10 * 1024 * 1024,
                UseDefaultExcludes: true));
        swProbe.Stop();

        Assert.Equal(200, largeLimitResult.TotalMatchCount);
        Assert.Equal(0, largeLimitResult.SkippedLargeFileCount);
        Assert.Equal(2, largeLimitResult.SkippedBinaryFileCount);
        Assert.True(swProbe.Elapsed < TimeSpan.FromSeconds(5), $"4KB binary probe search took {swProbe.Elapsed.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public async Task SimdRareBytePrefilter_HandlesNonLetterAnchor_AllLetterAnchor_SingleChar_MixedEol_ChunkBoundary_AndInvalidUtf8()
    {
        // 1. Mixed EOL (CRLF, LF, standalone CR) + multi-byte UTF-8 prefix before ASCII matches.
        WriteTextFile(
            "src/mixed_eol.ts",
            "const header = 1;\r\nconst 中文😀 = 'bench_token_123';\nconst q = 'QuAnTuMfLuX';\rconst single = 'z';\n");

        // 2. Large file (> 256 KiB whole-buffer threshold) with matches right across the 64 KiB chunk boundary.
        var largeSb = new StringBuilder(320 * 1024);
        int expectedBoundaryLine = 0;
        for (int line = 1; line <= 5000; line++)
        {
            if (largeSb.Length >= 65528 && expectedBoundaryLine == 0)
            {
                // Pad so "BENCH_TOKEN_123" straddles 65536 bytes!
                int pad = Math.Max(0, 65532 - largeSb.Length);
                largeSb.Append(new string('a', pad));
                largeSb.Append("BENCH_TOKEN_123");
                largeSb.Append('\n');
                expectedBoundaryLine = line;
            }
            else if (line == 4990)
            {
                largeSb.Append("export const tail = 'quantumflux_tail';\n");
            }
            else
            {
                largeSb.Append("export const filler_line_content_padding_0123456789abcdef = ");
                largeSb.Append(line);
                largeSb.Append(";\n");
            }
        }
        WriteTextFile("src/large_chunk_boundary.ts", largeSb.ToString());

        // 3. Non-matching file (exercises zero-alloc whole-buffer rejection).
        WriteTextFile("src/no_match.ts", "export const nothingInterestingHere = 42;\n");

        // 4. Invalid UTF-8 file (must be counted as SkippedBinaryFileCount, never matched).
        WriteBinaryFile("src/invalid_utf8.ts", [0xFF, 0xFE, (byte)'b', (byte)'e', (byte)'n', (byte)'c', (byte)'h', (byte)'_', (byte)'t', (byte)'o', (byte)'k', (byte)'e', (byte)'n', (byte)'_', (byte)'1', (byte)'2', (byte)'3']);

        var service = new WorkspaceSearchService();

        // A. Case-insensitive non-letter rare-byte anchor ('_' / '1') across whole-buffer AND >256 KiB chunk boundary.
        var nonLetterRes = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(Pattern: "bench_token_123", MatchCase: false));
        Assert.False(nonLetterRes.HasError);
        Assert.Equal(2, nonLetterRes.MatchedFileCount);
        Assert.Equal(2, nonLetterRes.TotalMatchCount);
        Assert.Equal(1, nonLetterRes.SkippedBinaryFileCount);

        var mixedHit = Assert.Single(nonLetterRes.Files, static f => f.RelativePath == "src/mixed_eol.ts");
        var mixedMatch = Assert.Single(mixedHit.Matches);
        Assert.Equal(2, mixedMatch.StartLineNumber);
        // "const 中文😀 = '" -> 6 + 2 + 2 + 4 = 14 UTF-16 code units -> 1-based col 15
        Assert.Equal(15, mixedMatch.StartColumn);

        var largeHit = Assert.Single(nonLetterRes.Files, static f => f.RelativePath == "src/large_chunk_boundary.ts");
        var largeMatch = Assert.Single(largeHit.Matches);
        Assert.Equal(expectedBoundaryLine, largeMatch.StartLineNumber);
        Assert.Equal("BENCH_TOKEN_123", largeMatch.MatchedText);

        // B. Case-insensitive all-letter rare-byte 2-byte anchor ('q'/'Q' or 'x'/'X').
        var allLetterRes = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(Pattern: "QuantumFlux", MatchCase: false));
        Assert.Equal(2, allLetterRes.MatchedFileCount);
        Assert.Equal(2, allLetterRes.TotalMatchCount);
        var mixedLetterHit = Assert.Single(allLetterRes.Files, static f => f.RelativePath == "src/mixed_eol.ts");
        Assert.Equal(3, Assert.Single(mixedLetterHit.Matches).StartLineNumber);
        var largeLetterHit = Assert.Single(allLetterRes.Files, static f => f.RelativePath == "src/large_chunk_boundary.ts");
        Assert.Equal(4990, Assert.Single(largeLetterHit.Matches).StartLineNumber);

        // C. Single-character case-insensitive ASCII search (standalone '\r' line counting).
        var singleCharRes = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(Pattern: "Z", MatchCase: false));
        var singleCharHit = Assert.Single(singleCharRes.Files, static f => f.RelativePath == "src/mixed_eol.ts");
        Assert.Equal(4, Assert.Single(singleCharHit.Matches).StartLineNumber);
    }

    [Fact]
    public async Task StreamingSearch_CatastrophicRegex_TimesOutSafelyWithoutHanging()
    {
        // Classic catastrophic backtracking input (2^45 paths for "(a+)+$").
        var evilLine = new string('a', 45) + "!";
        WriteTextFile("a_pathological.txt", string.Join('\n', Enumerable.Repeat(evilLine, 12)));
        WriteTextFile("b_healthy.txt", "aaaaaaaaaaaa\nnot-matching!");

        var service = new WorkspaceSearchService();
        var sw = Stopwatch.StartNew();
        var result = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: "(a+)+$",
                UseRegex: true));
        sw.Stop();

        Assert.False(result.HasError);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Catastrophic regex should time out promptly, took {sw.Elapsed.TotalMilliseconds:F0} ms");

        // Healthy file still produces its valid match cleanly.
        var healthyFile = Assert.Single(result.Files, static f => f.RelativePath == "b_healthy.txt");
        var match = Assert.Single(healthyFile.Matches);
        Assert.Equal(1, match.StartLineNumber);
        Assert.Equal("aaaaaaaaaaaa", match.MatchedText);
    }

    [Fact]
    public void WorkspaceFiles_FindPrunesBuildDirs_WhileChildrenListsAllTopLevelFoldersAccurately()
    {
        string[] prunedFolders = [".git", "bin", "obj", "node_modules", "TestResults", "__pycache__", ".vs", ".venv"];
        string[] realSourceFolders = ["src", "docs"];

        foreach (var dir in prunedFolders)
            WriteTextFile($"{dir}/TargetWidget.cs", "// generated");

        WriteTextFile("src/TargetWidget.cs", "// source root");
        WriteTextFile("src/Features/TargetWidgetHelper.cs", "// source nested");
        WriteTextFile("docs/TargetWidgetGuide.md", "# docs");
        WriteTextFile("README.md", "# root");

        // 1. WorkspaceFiles.Find prunes heavy build/cache dirs while preserving all real source files.
        var found = WorkspaceFiles.Find(tempRoot.FullName, "TargetWidget", CancellationToken.None);
        var foundRelative = found
            .Select(e => Path.GetRelativePath(tempRoot.FullName, e.Path).Replace('\\', '/'))
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "docs/TargetWidgetGuide.md",
                "src/Features/TargetWidgetHelper.cs",
                "src/TargetWidget.cs",
            ],
            foundRelative);

        // 2. WorkspaceFiles.Children still lists ALL top-level folders (including .git/bin/obj/node_modules/TestResults/__pycache__) accurately!
        var topChildren = WorkspaceFiles.Children(tempRoot.FullName);
        var childDirs = topChildren.Where(static e => e.IsDirectory).Select(static e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var childFiles = topChildren.Where(static e => !e.IsDirectory).Select(static e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in prunedFolders.Concat(realSourceFolders))
            Assert.Contains(dir, childDirs);
        Assert.Contains("README.md", childFiles);

        // Directories must appear before files in Children().
        int lastDirIndex = Array.FindLastIndex(topChildren, static e => e.IsDirectory);
        int firstFileIndex = Array.FindIndex(topChildren, static e => !e.IsDirectory);
        Assert.True(lastDirIndex >= 0 && firstFileIndex > lastDirIndex);
    }

    [Fact]
    public async Task WorkingCopyAndDocuments_AvoidDuplicateMaterializationAndReleaseClosedMemoryCleanly()
    {
        // Part 1: Verify WorkingCopy.EditSnapshot & ContentEquals avoid unnecessary GetText() allocations.
        var store = new InMemoryTextFiles("line1\nline2");
        var documents = new Documents(store);
        var docPath = Path.Combine(tempRoot.FullName, "snapshot_audit.cs");

        using (var lease = await documents.AcquireLeaseAsync(docPath, DocumentLeaseKind.View))
        {
            var doc = lease.Document;
            Assert.Equal(1, documents.OpenCount);

            var editedSnap = new TrackingWorkingCopyText("line1\nline2\nline3");
            doc.EditSnapshot(editedSnap);
            Assert.True(doc.Dirty);
            Assert.Equal(2, doc.Version);
            Assert.Equal(17, doc.TextLength);
            Assert.Equal(0, editedSnap.GetTextCallCount);
            Assert.True(doc.ContentEquals("line1\nline2\nline3"));
            Assert.Equal(0, editedSnap.GetTextCallCount);

            // Re-submitting an equal snapshot is a no-op without materializing full text.
            var duplicateSnap = new TrackingWorkingCopyText("line1\nline2\nline3");
            doc.EditSnapshot(duplicateSnap);
            Assert.Equal(2, doc.Version);
            Assert.Equal(0, editedSnap.GetTextCallCount);
            Assert.Equal(0, duplicateSnap.GetTextCallCount);

            // Reverting back to saved text clears dirty flag and shares saved.Text without duplicating strings.
            var revertedSnap = new TrackingWorkingCopyText("line1\nline2");
            doc.EditSnapshot(revertedSnap);
            Assert.False(doc.Dirty);
            Assert.Equal(0, revertedSnap.GetTextCallCount);
            Assert.Same(doc.Saved.Text, doc.Text);

            Assert.Equal(DocumentReleaseStatus.Released, lease.Release());
            Assert.Equal(0, documents.OpenCount);
        }

        // Part 2: Verify closing a document releases large text & deferred snapshot references so GC reclaims them.
        var (textWeak, snapshotWeak, closedDoc) = await OpenEditAndCloseLargeDocumentAsync(Path.Combine(tempRoot.FullName, "large_release.txt"));

        Assert.True(closedDoc.IsReleased);
        Assert.Equal(0, documents.OpenCount);

        ForceFullGc();

        // Even while the caller still holds closedDoc, its large text and deferred snapshot are already GC-collected!
        Assert.False(textWeak.IsAlive, "Closed WorkingCopy should not retain its previous large saved/current text string.");
        Assert.False(snapshotWeak.IsAlive, "Closed WorkingCopy should not retain its deferred IWorkingCopyText snapshot.");
        GC.KeepAlive(closedDoc);

        // Part 3: Verify dropping all handles lets the closed WorkingCopy itself be reclaimed from Documents.
        var docWeak = await OpenAndCloseDocumentReturningWeakRefAsync(documents, Path.Combine(tempRoot.FullName, "gc_working_copy.txt"));
        ForceFullGc();
        Assert.False(docWeak.TryGetTarget(out _), "Documents must not retain strong references to closed WorkingCopy instances.");
    }

    [Fact]
    public void MemoryTrimCoordinator_RegistersUnregistersIsolatesExceptionsAndCapturesValidSnapshot()
    {
        var sink = new InMemoryDiagnosticSink();
        var coordinator = new MemoryTrimCoordinator(sink);

        var counts = new RuntimeResourceCounts(
            OpenDocumentCount: 5,
            OpenEditorCount: 3,
            RunningLanguageServerCount: 2,
            RunningTerminalCount: 1,
            RunningDebugSessionCount: 1);

        var initialSnapshot = coordinator.CaptureSnapshot(counts);
        Assert.True(initialSnapshot.WorkingSetBytes > 0, $"Expected positive WorkingSetBytes, got {initialSnapshot.WorkingSetBytes}");
        Assert.True(initialSnapshot.ManagedHeapBytes > 0, $"Expected positive ManagedHeapBytes, got {initialSnapshot.ManagedHeapBytes}");
        Assert.True(initialSnapshot.Gen0Collections >= 0);
        Assert.True(initialSnapshot.Gen1Collections >= 0);
        Assert.True(initialSnapshot.Gen2Collections >= 0);
        Assert.Equal(5, initialSnapshot.OpenDocumentCount);
        Assert.Equal(3, initialSnapshot.OpenEditorCount);
        Assert.Equal(2, initialSnapshot.RunningLanguageServerCount);
        Assert.Equal(1, initialSnapshot.RunningTerminalCount);
        Assert.Equal(1, initialSnapshot.RunningDebugSessionCount);
        Assert.Equal(0, initialSnapshot.TrimInvocationCount);
        Assert.Null(initialSnapshot.LastTrimUtc);
        Assert.Contains("Docs=5", initialSnapshot.FormatSummary(), StringComparison.Ordinal);
        Assert.Contains("Editors=3", initialSnapshot.FormatSummary(), StringComparison.Ordinal);

        int cacheACalls = 0;
        int cacheBCalls = 0;
        int removedCalls = 0;

        using var regA = coordinator.RegisterTrimmer("editor-cache-a", () => cacheACalls++);
        using var regThrow = coordinator.RegisterTrimmer("faulty-trimmer", () => throw new InvalidOperationException("boom"));
        using var regB = coordinator.RegisterTrimmer("search-cache-b", () => cacheBCalls++);
        var regRemoved = coordinator.RegisterTrimmer("removed-trimmer", () => removedCalls++);

        Assert.Equal(4, coordinator.RegisteredTrimmerCount);
        regRemoved.Dispose();
        regRemoved.Dispose(); // Idempotent double-dispose must not remove other trimmers.
        Assert.Equal(3, coordinator.RegisteredTrimmerCount);

        var report1 = coordinator.TrimNow(compactGc: false);
        Assert.Equal(1, cacheACalls);
        Assert.Equal(1, cacheBCalls);
        Assert.Equal(0, removedCalls);
        Assert.False(report1.CompactGcRequested);
        Assert.Equal(3, report1.ExecutedTrimmerCount);
        Assert.Equal(2, report1.SucceededTrimmerCount);
        Assert.Equal(1, report1.FailedTrimmerCount);
        Assert.Equal(["editor-cache-a", "faulty-trimmer", "search-cache-b"], report1.ExecutedTrimmers);
        var failure = Assert.Single(report1.Failures);
        Assert.Equal("faulty-trimmer", failure.TrimmerName);
        Assert.Equal(nameof(InvalidOperationException), failure.ErrorKind);
        Assert.True(report1.ManagedHeapBytesBefore > 0);
        Assert.True(report1.ManagedHeapBytesAfter > 0);
        Assert.True(report1.WorkingSetBytesBefore > 0);
        Assert.True(report1.WorkingSetBytesAfter > 0);
        Assert.Equal(1, coordinator.TrimInvocationCount);
        Assert.Equal(report1.TimestampUtc, coordinator.LastTrimUtc);

        // Trim again with compactGc: true and verify metrics & snapshot update cleanly.
        var report2 = coordinator.TrimNow(compactGc: true);
        Assert.True(report2.CompactGcRequested);
        Assert.Equal(2, cacheACalls);
        Assert.Equal(2, cacheBCalls);
        Assert.Equal(2, coordinator.TrimInvocationCount);
        Assert.Equal(report2.TimestampUtc, coordinator.LastTrimUtc);

        var postSnapshot = coordinator.CaptureSnapshot(counts);
        Assert.Equal(2, postSnapshot.TrimInvocationCount);
        Assert.Equal(report2.TimestampUtc, postSnapshot.LastTrimUtc);
        Assert.True(postSnapshot.TimestampUtc >= initialSnapshot.TimestampUtc);
        Assert.True(sink.Count >= 2);
    }

    [Fact]
    public async Task MemoryTrimCoordinator_IsThreadSafeUnderConcurrentRegisterTrimAndSnapshot()
    {
        var coordinator = new MemoryTrimCoordinator();
        int totalTrimCalls = 0;

        var workers = Enumerable.Range(0, 6).Select(workerId => Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                using var reg = coordinator.RegisterTrimmer($"worker-{workerId}", () => Interlocked.Increment(ref totalTrimCalls));
                if ((i & 3) == 0)
                    _ = coordinator.TrimNow(compactGc: false);
                var snap = coordinator.CaptureSnapshot(new RuntimeResourceCounts(OpenDocumentCount: i));
                Assert.True(snap.ManagedHeapBytes > 0);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Equal(0, coordinator.RegisteredTrimmerCount);
        Assert.True(coordinator.TrimInvocationCount >= 60);
        Assert.True(totalTrimCalls > 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference TextWeak, WeakReference SnapshotWeak, WorkingCopy ClosedDoc)> OpenEditAndCloseLargeDocumentAsync(
        string path)
    {
        // Build a freshly allocated large string (not interned) and a large deferred snapshot.
        string initialPayload = new string('A', 2 * 1024 * 1024) + Guid.NewGuid().ToString("N");
        var textWeak = new WeakReference(initialPayload);
        var localDocs = new Documents(new OneShotTextFiles(initialPayload));
        initialPayload = null!;

        var lease = await localDocs.AcquireLeaseAsync(path, DocumentLeaseKind.View);
        var doc = lease.Document;

        var deferredSnapshot = new TrackingWorkingCopyText(new string('B', 2 * 1024 * 1024) + Guid.NewGuid().ToString("N"));
        var snapshotWeak = new WeakReference(deferredSnapshot);
        doc.EditSnapshot(deferredSnapshot);
        deferredSnapshot = null!;

        Assert.Equal(DocumentReleaseStatus.Released, lease.Release(discard: true));
        Assert.Equal(0, localDocs.OpenCount);
        return (textWeak, snapshotWeak, doc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference<WorkingCopy>> OpenAndCloseDocumentReturningWeakRefAsync(
        Documents documents,
        string path)
    {
        var lease = await documents.AcquireLeaseAsync(path, DocumentLeaseKind.View);
        var weak = new WeakReference<WorkingCopy>(lease.Document);
        lease.Document.Edit("temporary edit");
        Assert.Equal(DocumentReleaseStatus.Released, lease.Release(discard: true));
        return weak;
    }

    private static void ForceFullGc()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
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

    private sealed class InMemoryTextFiles(string initialText) : ITextFiles
    {
        private readonly string text = initialText;

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile(text, new UTF8Encoding(false), "\n", "fp-mem"));

        public Task<TextFile> WriteAsync(string path, TextFile baseline, string newText, CancellationToken cancellation = default) =>
            Task.FromResult(baseline with { Text = newText, Fingerprint = $"fp-{newText.Length}" });
    }

    private sealed class OneShotTextFiles(string initialText) : ITextFiles
    {
        private string? payload = initialText;

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default)
        {
            var value = Interlocked.Exchange(ref payload, null) ?? string.Empty;
            return Task.FromResult(new TextFile(value, new UTF8Encoding(false), "\n", "fp-oneshot"));
        }

        public Task<TextFile> WriteAsync(string path, TextFile baseline, string newText, CancellationToken cancellation = default) =>
            Task.FromResult(baseline with { Text = newText });
    }

    private sealed class TrackingWorkingCopyText(string backingText) : IWorkingCopyText
    {
        private readonly string backing = backingText;
        public int GetTextCallCount { get; private set; }
        public int Length => backing.Length;

        public string GetText()
        {
            GetTextCallCount++;
            return backing;
        }

        public bool ContentEquals(string value) => string.Equals(backing, value, StringComparison.Ordinal);

        public bool ContentEquals(IWorkingCopyText value) =>
            value is TrackingWorkingCopyText other
                ? string.Equals(backing, other.backing, StringComparison.Ordinal)
                : string.Equals(backing, value.GetText(), StringComparison.Ordinal);
    }
}
