using System.Text;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Search;

namespace AwA.Code.Tests;

public sealed class WorkspaceSearchTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-ws-search-");
    private readonly WorkspaceSearchService service = new();

    private string WriteWorkspaceFile(string relativePath, string content, Encoding? encoding = null)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return Path.GetFullPath(fullPath);
    }

    private string WriteWorkspaceBytes(string relativePath, byte[] bytes)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
        return Path.GetFullPath(fullPath);
    }

    [Fact]
    public async Task LiteralCaseWholeWordAndDeterministicOrdering_WorkAsExpected()
    {
        WriteWorkspaceFile("z_last.cs", "Foo bar foo_bar FOO\n(foo) foo1 myfoo foo-bar");
        WriteWorkspaceFile("a_first.cs", "const foo = 'FOO';");
        WriteWorkspaceFile("sub/m_mid.cs", "中文 foo 中文\n中文foo中文");

        var streamed = new List<string>();
        var query = new WorkspaceSearchQuery(
            Pattern: "foo",
            MatchCase: false,
            WholeWord: false,
            WorkspaceEpoch: 7,
            QueryId: 42);

        var result = await service.SearchAsync(
            [tempRoot.FullName],
            query,
            onFileMatched: f => streamed.Add(f.RelativePath));

        Assert.False(result.HasError);
        Assert.Null(result.InvalidPatternError);
        Assert.False(result.IsTruncated);
        Assert.Equal(42, result.QueryId);
        Assert.Equal(7, result.WorkspaceEpoch);
        Assert.Equal(3, result.SearchedFileCount);
        Assert.Equal(3, streamed.Count);
        Assert.Equal(["a_first.cs", "sub/m_mid.cs", "z_last.cs"], result.Files.Select(static f => f.RelativePath).ToArray());
        Assert.Equal(11, result.TotalMatchCount);

        // Case-sensitive search matches only exact lowercase "foo".
        var caseSensitive = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("foo", MatchCase: true));
        Assert.Equal(8, caseSensitive.TotalMatchCount);
        Assert.All(caseSensitive.Files.SelectMany(static f => f.Matches), static m => Assert.Equal("foo", m.MatchedText));

        // Whole-word case-insensitive search skips foo_bar, foo1, myfoo, 中文foo中文.
        var wholeWord = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("foo", MatchCase: false, WholeWord: true));
        Assert.Equal(7, wholeWord.TotalMatchCount);

        var midFile = Assert.Single(wholeWord.Files, static f => f.RelativePath == "sub/m_mid.cs");
        var midMatch = Assert.Single(midFile.Matches);
        Assert.Equal(1, midMatch.StartLineNumber);
        Assert.Equal(4, midMatch.StartColumn); // "中文 " -> 3 UTF-16 chars before 'f' -> col 4
        Assert.Equal(7, midMatch.EndColumn);

        // Empty pattern returns empty result cleanly without scanning.
        var empty = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery(string.Empty));
        Assert.Empty(empty.Files);
        Assert.Equal(0, empty.TotalMatchCount);
        Assert.Equal(0, empty.SearchedFileCount);
        Assert.False(empty.IsTruncated);
        Assert.False(empty.HasError);
    }

    [Fact]
    public async Task RegexSearchWholeWordCapturePreviewsAndInvalidPatternError()
    {
        WriteWorkspaceFile("src/sample.ts", "export const item_12 = 1;\r\nexport const item_99 = 2;\r\nconst my_item_5 = 3;");

        var regexResult = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: @"item_(\d+)",
                MatchCase: true,
                WholeWord: true,
                UseRegex: true,
                ReplacementPattern: @"id_$$_$1"));

        Assert.False(regexResult.HasError);
        var file = Assert.Single(regexResult.Files);
        Assert.Equal(2, file.MatchCount); // WholeWord excludes my_item_5

        Assert.Equal("item_12", file.Matches[0].MatchedText);
        Assert.Equal("id_$_12", file.Matches[0].ReplacementPreview);
        Assert.Equal(1, file.Matches[0].StartLineNumber);
        Assert.Equal(14, file.Matches[0].StartColumn);
        Assert.Equal(21, file.Matches[0].EndColumn);

        Assert.Equal("item_99", file.Matches[1].MatchedText);
        Assert.Equal("id_$_99", file.Matches[1].ReplacementPreview);
        Assert.Equal(2, file.Matches[1].StartLineNumber);

        // Multiline anchor works even on CRLF files.
        var anchored = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(@"^export const .+?;$", UseRegex: true));
        Assert.Equal(2, anchored.TotalMatchCount);

        // Invalid regex returns structured error instead of throwing.
        var invalid = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("[unclosed(group", UseRegex: true, QueryId: 9, WorkspaceEpoch: 3));

        Assert.True(invalid.HasError);
        Assert.False(string.IsNullOrWhiteSpace(invalid.InvalidPatternError));
        Assert.Empty(invalid.Files);
        Assert.Equal(0, invalid.TotalMatchCount);
        Assert.Equal(9, invalid.QueryId);
        Assert.Equal(3, invalid.WorkspaceEpoch);

        // BuildReplacePlan refuses a search result that had a pattern error.
        var blockedPlan = WorkspaceSearchReplacePlanner.BuildReplacePlan(invalid, "x", useRegex: true, windowId: "win-1");
        Assert.False(blockedPlan.CanExecute);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.SearchHasError, blockedPlan.BlockReason);
        Assert.Null(blockedPlan.EditRequest);
    }

    [Fact]
    public async Task IncludeExcludeGlobsDefaultIgnoresOverridesBinaryAndLargeFiles()
    {
        WriteWorkspaceFile("app.ts", "needle in root ts");
        WriteWorkspaceFile("src/Root.cs", "needle in src root cs");
        WriteWorkspaceFile("src/Deep/Worker.cs", "needle in deep cs");
        WriteWorkspaceFile("src/binary.cs", "needle in binary filename");
        WriteWorkspaceFile("src/distance.ts", "needle in distance filename");
        WriteWorkspaceFile(".gitignore", "needle in gitignore");
        WriteWorkspaceFile("tests/IgnoreMe.cs", "needle in tests");
        WriteWorkspaceFile("src/generated/Auto.cs", "needle in generated");
        WriteWorkspaceFile("src/bundle.min.ts", "needle in minified");

        // Default excluded directories.
        WriteWorkspaceFile(".git/HEAD", "needle in git");
        WriteWorkspaceFile("node_modules/pkg/index.ts", "needle in node_modules");
        WriteWorkspaceFile("bin/Debug/out.cs", "needle in root bin");
        WriteWorkspaceFile("src/App/obj/tmp.cs", "needle in nested obj");
        WriteWorkspaceFile(".vs/state.txt", "needle in vs");
        WriteWorkspaceFile("dist/app.ts", "needle in dist");

        // Binary (contains NUL byte) & UTF-16 LE BOM valid text & oversized text file.
        WriteWorkspaceBytes("src/blob.bin", [0x6E, 0x65, 0x65, 0x64, 0x6C, 0x65, 0x00, 0x41]);
        WriteWorkspaceBytes("src/invalid_utf8.ts", [0x6E, 0x65, 0x65, 0x64, 0x6C, 0x65, 0xFF, 0xFE]);
        WriteWorkspaceFile("src/utf16_bom.cs", "needle in utf16", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        WriteWorkspaceFile("src/huge.cs", "needle " + new string('x', 4096));

        // 1. Default excludes + multi-glob IncludeGlob + ExcludeGlob + MaxFileSizeBytes.
        var filtered = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: "needle",
                IncludeGlob: "*.ts, src/**/*.cs",
                ExcludeGlob: "*.min.ts, src/generated/",
                MaxFileSizeBytes: 1024));

        var relPaths = filtered.Files.Select(static f => f.RelativePath).ToArray();
        Assert.Equal(
            [
                "app.ts",
                "src/binary.cs",
                "src/Deep/Worker.cs",
                "src/distance.ts",
                "src/Root.cs",
                "src/utf16_bom.cs",
            ],
            relPaths);
        Assert.True(filtered.SkippedBinaryFileCount >= 1); // invalid_utf8.ts matched *.ts and failed UTF-8 decoding
        Assert.Equal(1, filtered.SkippedLargeFileCount);    // src/huge.cs exceeded 1024 bytes

        // 2. Verify default excludes skip all 6 directories while preserving .gitignore and similarly named files.
        var defaultOnly = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("needle", MaxFileSizeBytes: 1024));

        var defaultPaths = defaultOnly.Files.Select(static f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(".gitignore", defaultPaths);
        Assert.Contains("src/binary.cs", defaultPaths);
        Assert.Contains("src/distance.ts", defaultPaths);
        Assert.DoesNotContain(".git/HEAD", defaultPaths);
        Assert.DoesNotContain("node_modules/pkg/index.ts", defaultPaths);
        Assert.DoesNotContain("bin/Debug/out.cs", defaultPaths);
        Assert.DoesNotContain("src/App/obj/tmp.cs", defaultPaths);
        Assert.DoesNotContain(".vs/state.txt", defaultPaths);
        Assert.DoesNotContain("dist/app.ts", defaultPaths);
        Assert.DoesNotContain("src/blob.bin", defaultPaths);

        // 3. Override default exclude via negation in ExcludeGlob ("!dist/**").
        var unexcludedDist = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("needle", ExcludeGlob: "!dist/**"));
        var unexcludedPaths = unexcludedDist.Files.Select(static f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("dist/app.ts", unexcludedPaths);
        Assert.DoesNotContain("node_modules/pkg/index.ts", unexcludedPaths);

        // 4. Override default exclude via explicit IncludeGlob ("dist/**/*.ts").
        var explicitIncludeDist = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("needle", IncludeGlob: "dist/**/*.ts"));
        Assert.Equal(["dist/app.ts"], explicitIncludeDist.Files.Select(static f => f.RelativePath).ToArray());

        // 5. Override all default excludes via UseDefaultExcludes = false.
        var noDefaultExcludes = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("needle", UseDefaultExcludes: false));
        var allPaths = noDefaultExcludes.Files.Select(static f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(".git/HEAD", allPaths);
        Assert.Contains("node_modules/pkg/index.ts", allPaths);
        Assert.Contains("bin/Debug/out.cs", allPaths);
        Assert.Contains("src/App/obj/tmp.cs", allPaths);
        Assert.Contains(".vs/state.txt", allPaths);
        Assert.Contains("dist/app.ts", allPaths);
    }

    [Fact]
    public async Task OpenDirtyBuffer_OverridesDiskContentWithoutDuplicates()
    {
        var editedPath = WriteWorkspaceFile("src/edited.cs", "var staleDiskHit = 1;\nvar sharedHit = 10;");
        var diskOnlyPath = WriteWorkspaceFile("src/disk_only.cs", "var staleDiskHit = 2;\nvar sharedHit = 20;");
        var unsavedInWorkspacePath = Path.GetFullPath(Path.Combine(tempRoot.FullName, "src", "unsaved_dirty.cs"));
        var outsideWorkspacePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.cs"));

        var overlays = new Dictionary<string, OpenDocumentSearchOverlay>
        {
            [editedPath] = new OpenDocumentSearchOverlay(
                Text: "var brandNewMemoryHit = 99;\n// sharedHit moved to line 2 col 4",
                Version: 7,
                IsDirty: true,
                SessionId: 55),
            [unsavedInWorkspacePath] = new OpenDocumentSearchOverlay(
                Text: "var brandNewMemoryHit = 100;",
                Version: 2,
                IsDirty: true),
            [outsideWorkspacePath] = new OpenDocumentSearchOverlay(
                Text: "var brandNewMemoryHit = 999;",
                Version: 1,
                IsDirty: true),
        };

        // 1. Deleted hit in dirty buffer MUST NOT appear from disk.
        var staleSearch = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("staleDiskHit"), overlays);
        var onlyDiskFile = Assert.Single(staleSearch.Files);
        Assert.Equal(diskOnlyPath, onlyDiskFile.FilePath);
        Assert.False(onlyDiskFile.IsFromOpenDocument);

        // 2. Added hit in dirty buffer & unsaved workspace buffer appear; external open doc outside workspace does NOT.
        var newHitSearch = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("brandNewMemoryHit"), overlays);
        Assert.Equal(2, newHitSearch.MatchedFileCount);
        Assert.Equal(["src/edited.cs", "src/unsaved_dirty.cs"], newHitSearch.Files.Select(static f => f.RelativePath).ToArray());
        Assert.All(newHitSearch.Files, static f =>
        {
            Assert.True(f.IsFromOpenDocument);
            Assert.True(f.IsDirty);
        });
        Assert.Equal(7, newHitSearch.Files[0].DocumentVersion);
        Assert.Equal(55, newHitSearch.Files[0].SessionId);

        // 3. Shared hit in both disk and dirty buffer produces ONLY ONE file result with memory coordinates!
        var sharedSearch = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("sharedHit"), overlays);
        Assert.Equal(2, sharedSearch.MatchedFileCount);
        var editedResult = Assert.Single(sharedSearch.Files, f => f.FilePath == editedPath);
        Assert.True(editedResult.IsFromOpenDocument);
        var editedMatch = Assert.Single(editedResult.Matches);
        Assert.Equal(2, editedMatch.StartLineNumber);
        Assert.Equal(4, editedMatch.StartColumn); // "// sharedHit" -> col 4 in memory (vs col 5 on disk!)
        Assert.Equal("// sharedHit moved to line 2 col 4", editedMatch.LineText);
    }

    [Fact]
    public async Task NestedMultiRootWorkspace_AssignsLongestRootWithoutDuplicatingFiles()
    {
        var nestedRoot = Path.Combine(tempRoot.FullName, "packages", "sub");
        WriteWorkspaceFile("root_file.cs", "dupToken");
        WriteWorkspaceFile("packages/sub/nested_file.cs", "dupToken");

        var result = await service.SearchAsync(
            [tempRoot.FullName, nestedRoot],
            new WorkspaceSearchQuery("dupToken"));

        Assert.Equal(2, result.TotalMatchCount);
        Assert.Equal(2, result.MatchedFileCount);

        var nestedFile = Assert.Single(result.Files, static f => f.RelativePath == "nested_file.cs");
        Assert.Equal(Path.GetFullPath(nestedRoot), nestedFile.WorkspaceRoot);
    }

    [Fact]
    public async Task MaxResultsTruncation_MarksIsTruncatedAndBlocksFullReplaceByDefault()
    {
        WriteWorkspaceFile("a.txt", "hit hit hit");
        WriteWorkspaceFile("b.txt", "hit hit hit");
        WriteWorkspaceFile("c.txt", "hit hit hit");

        // Exact limit (9 matches, MaxResults = 9) -> NOT truncated!
        var exact = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("hit", MaxResults: 9));
        Assert.Equal(9, exact.TotalMatchCount);
        Assert.False(exact.IsTruncated);

        // Truncated limit (9 matches, MaxResults = 4) -> IsTruncated == true!
        var truncated = await service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("hit", MaxResults: 4, QueryId: 11, WorkspaceEpoch: 2));
        Assert.Equal(4, truncated.TotalMatchCount);
        Assert.True(truncated.IsTruncated);

        // Safety redline: BuildReplacePlan MUST refuse to silently turn truncated set into full WorkspaceEditRequest.
        var blocked = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            truncated,
            replacePattern: "REPLACED",
            useRegex: false,
            windowId: "win-1");

        Assert.False(blocked.CanExecute);
        Assert.True(blocked.IsBlockedByTruncation);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.SearchResultTruncated, blocked.BlockReason);
        Assert.Null(blocked.EditRequest);
        Assert.False(string.IsNullOrWhiteSpace(blocked.WarningMessage));
        Assert.Equal(4, blocked.TotalReplacementCount); // Summary still available for confirmation UI

        // Explicit confirmation opts into partial replacement with warning preserved.
        var confirmedPartial = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            truncated,
            replacePattern: "REPLACED",
            useRegex: false,
            windowId: "win-1",
            allowPartialReplaceWhenTruncated: true);

        Assert.True(confirmedPartial.CanExecute);
        Assert.False(confirmedPartial.IsBlockedByTruncation);
        Assert.True(confirmedPartial.IsPartialReplaceOfTruncatedResults);
        Assert.NotNull(confirmedPartial.EditRequest);
        Assert.Equal(4, confirmedPartial.EditRequest.Operations.Count);
        Assert.True(confirmedPartial.EditRequest.AllowUnopenedTargets);
        Assert.False(string.IsNullOrWhiteSpace(confirmedPartial.WarningMessage));
    }

    [Fact]
    public async Task RegexGroupReplacePlan_ComputesExactUtf16CoordinatesWithCjkAndEmojiAndExecutesThroughTransactionCoordinator()
    {
        // "a😀中" -> 'a'(col 1), '😀'(col 2..4, 2 UTF-16 code units), '中'(col 4..5), ' '(col 5..6)
        var openPath = WriteWorkspaceFile("a_open.ts", "disk placeholder");
        var closedPath = WriteWorkspaceFile("b_closed.ts", "prefix\r\na😀中 token_beta_200 尾\r\ntoken_skip_300");

        var openMemoryText = "a😀中 token_alpha_100 中文\nsecond token_gamma_300 end";
        var overlays = new Dictionary<string, OpenDocumentSearchOverlay>
        {
            [openPath] = new OpenDocumentSearchOverlay(openMemoryText, Version: 5, IsDirty: true, SessionId: 12),
        };

        var searchResult = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: @"token_([a-z]+)_(\d+)",
                MatchCase: true,
                UseRegex: true,
                ReplacementPattern: @"$2:$1:$$"),
            overlays);

        Assert.False(searchResult.HasError);
        Assert.False(searchResult.IsTruncated);
        Assert.Equal(2, searchResult.MatchedFileCount);
        Assert.Equal(4, searchResult.TotalMatchCount);

        // Verify exact 1-based UTF-16 coordinates on the CJK + emoji line.
        var openFile = searchResult.Files[0];
        var firstOpenMatch = openFile.Matches[0];
        Assert.Equal(1, firstOpenMatch.StartLineNumber);
        Assert.Equal(6, firstOpenMatch.StartColumn);   // a(1) + 😀(2) + 中(1) + ' '(1) = 5 UTF-16 units -> col 6
        Assert.Equal(1, firstOpenMatch.EndLineNumber);
        Assert.Equal(21, firstOpenMatch.EndColumn);    // "token_alpha_100" length 15 -> 6 + 15 = 21
        Assert.Equal("100:alpha:$", firstOpenMatch.ReplacementPreview);
        Assert.Equal(
            firstOpenMatch.MatchedText,
            firstOpenMatch.LineText.Substring(firstOpenMatch.PreviewMatchStart, firstOpenMatch.PreviewMatchLength));

        var closedFile = searchResult.Files[1];
        var firstClosedMatch = closedFile.Matches[0];
        Assert.Equal(2, firstClosedMatch.StartLineNumber);
        Assert.Equal(6, firstClosedMatch.StartColumn); // CRLF line 2 after "a😀中 " -> col 6
        Assert.Equal(20, firstClosedMatch.EndColumn);  // "token_beta_200" length 14 -> 6 + 14 = 20

        // Exclude the last match in closedFile ("token_skip_300") before building the replace plan.
        var excludedIds = new HashSet<string>(StringComparer.Ordinal) { closedFile.Matches[1].MatchId };

        var plan = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            searchResult,
            replacePattern: @"$2:$1:$$",
            useRegex: true,
            windowId: "win-main",
            excludedMatchIds: excludedIds);

        Assert.True(plan.CanExecute);
        Assert.NotNull(plan.EditRequest);
        Assert.True(plan.EditRequest.AllowUnopenedTargets);
        Assert.Equal(3, plan.TotalReplacementCount);
        Assert.Equal(1, plan.ExcludedMatchCount);
        Assert.Equal(2, plan.AffectedFileCount);

        // Open file carries ExpectedDocumentVersion=5, closed file has null (unopened target allowed).
        var openSummary = Assert.Single(plan.Files, f => f.FilePath == openPath);
        var closedSummary = Assert.Single(plan.Files, f => f.FilePath == closedPath);
        Assert.Equal(5, openSummary.ExpectedDocumentVersion);
        Assert.Null(closedSummary.ExpectedDocumentVersion);

        // Execute plan directly through unified WorkspaceEditTransactionCoordinator!
        var openDoc = new TestUtf16WorkspaceDocument("win-main", openFile.ResourceUri, openMemoryText, version: 5, wasAlreadyOpen: true, sessionId: 12);
        var closedDoc = new TestUtf16WorkspaceDocument("win-main", closedFile.ResourceUri, "prefix\na😀中 token_beta_200 尾\ntoken_skip_300", version: 1, wasAlreadyOpen: false);
        var resolver = new TestDocumentResolver(openDoc, closedDoc);

        var execResult = WorkspaceEditTransactionCoordinator.Execute(plan.EditRequest, resolver);
        Assert.True(execResult.Applied);
        Assert.True(execResult.Changed);
        Assert.Equal("a😀中 100:alpha:$ 中文\nsecond 300:gamma:$ end", openDoc.Text);
        Assert.Equal("prefix\na😀中 200:beta:$ 尾\ntoken_skip_300", closedDoc.Text);

        // Verify stale open-document version protection rejects the entire batch with zero mutations.
        var staleOpenDoc = new TestUtf16WorkspaceDocument("win-main", openFile.ResourceUri, openMemoryText, version: 6, wasAlreadyOpen: true, sessionId: 12);
        var freshClosedDoc = new TestUtf16WorkspaceDocument("win-main", closedFile.ResourceUri, "prefix\na😀中 token_beta_200 尾\ntoken_skip_300", version: 1, wasAlreadyOpen: false);
        var staleExec = WorkspaceEditTransactionCoordinator.Execute(plan.EditRequest, new TestDocumentResolver(staleOpenDoc, freshClosedDoc));
        Assert.False(staleExec.Applied);
        Assert.Equal(WorkspaceEditFailureReason.VersionMismatch, staleExec.FailureReason);
        Assert.Equal("prefix\na😀中 token_beta_200 尾\ntoken_skip_300", freshClosedDoc.Text);
    }

    [Fact]
    public async Task LiteralReplace_DoesNotExpandDollarSigns_AndLongLinePreviewKeepsSurrogatesIntact()
    {
        var prefix = new string('a', 150) + "😀";
        var suffix = "😀" + new string('z', 200);
        var longLine = $"{prefix}TARGET{suffix}";
        WriteWorkspaceFile("minified.js", longLine);

        var search = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("TARGET", PreviewMaxLength: 100));

        var match = Assert.Single(Assert.Single(search.Files).Matches);
        Assert.True(match.LineText.Length <= 110);
        Assert.False(TextCoordinateConverter.HasUnpairedSurrogate(match.LineText));
        Assert.Equal("TARGET", match.LineText.Substring(match.PreviewMatchStart, match.PreviewMatchLength));

        // Literal replace preserves "$1" and "$$" untouched.
        var plan = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            search,
            replacePattern: "$1_$$_literal",
            useRegex: false,
            windowId: "win-1");

        Assert.True(plan.CanExecute);
        Assert.Equal("$1_$$_literal", plan.Files[0].Edits[0].Text);

        // Replacement containing NUL character is blocked cleanly.
        var invalidPlan = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            search,
            replacePattern: "bad\0text",
            useRegex: false,
            windowId: "win-1");
        Assert.False(invalidPlan.CanExecute);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, invalidPlan.BlockReason);
    }

    [Fact]
    public async Task SearchAsync_AbortsImmediatelyWhenCancellationTokenIsCancelled()
    {
        for (int i = 0; i < 40; i++)
            WriteWorkspaceFile($"file_{i:D2}.txt", $"match token in file {i}");

        // 1. Pre-cancelled token throws immediately.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync([tempRoot.FullName], new WorkspaceSearchQuery("match"), cancellation: preCancelled.Token));

        // 2. Cancelling inside onFileMatched after 1st match aborts before scanning remaining files.
        using var cts = new CancellationTokenSource();
        int callbacks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync(
                [tempRoot.FullName],
                new WorkspaceSearchQuery("match"),
                onFileMatched: _ =>
                {
                    callbacks++;
                    cts.Cancel();
                },
                cancellation: cts.Token));

        Assert.Equal(1, callbacks);
    }

    [Fact]
    public void FuzzyMatcher_RanksCamelCaseBasenameSeparatorsConsecutiveAndShorterPaths()
    {
        // Strict subsequence & non-match checks.
        var empty = FuzzyMatcher.Match("", "anything");
        Assert.True(empty.IsMatch);
        Assert.Equal(0, empty.Score);
        Assert.Empty(empty.MatchedIndices);

        Assert.False(FuzzyMatcher.Match("cba", "abc").IsMatch);
        Assert.False(FuzzyMatcher.Match("xyz", "abxy").IsMatch);

        // CamelCase initials beat mid-word consecutive match.
        var camel = FuzzyMatcher.Match("ws", "WorkspaceSearch");
        var midWord = FuzzyMatcher.Match("ws", "aws");
        Assert.True(camel.IsMatch);
        Assert.Equal([0, 9], camel.MatchedIndices);
        Assert.True(camel.Score > midWord.Score);

        // Acronym boundary ("XMLParser" -> 'X', 'P').
        var acronym = FuzzyMatcher.Match("xp", "XMLParser");
        Assert.True(acronym.IsMatch);
        Assert.Equal([0, 3], acronym.MatchedIndices);

        // Word separator boundaries (_, -, .) beat mid-word matches.
        var underscore = FuzzyMatcher.Match("fb", "foo_bar");
        var hyphen = FuzzyMatcher.Match("fb", "foo-bar");
        var dot = FuzzyMatcher.Match("fb", "foo.bar");
        var plain = FuzzyMatcher.Match("fb", "foobar");
        Assert.Equal([0, 4], underscore.MatchedIndices);
        Assert.True(underscore.Score > plain.Score);
        Assert.True(hyphen.Score > plain.Score);
        Assert.True(dot.Score > plain.Score);

        // Exact case match scores higher than case-mismatched tie.
        var exactCase = FuzzyMatcher.Match("FM", "FuzzyMatcher");
        var lowerTarget = FuzzyMatcher.Match("FM", "fuzzymatcher");
        Assert.True(exactCase.Score > lowerTarget.Score);

        // Consecutive word match beats scattered camelCase initials.
        var consec = FuzzyMatcher.Match("search", "SearchService");
        var scattered = FuzzyMatcher.Match("search", "SomeEasyAndRichClassHelper");
        Assert.Equal([0, 1, 2, 3, 4, 5], consec.MatchedIndices);
        Assert.True(consec.Score > scattered.Score);

        // Path ranking: basename match dominates directory match, and shorter path ranks higher.
        var paths = new[]
        {
            "src/index/helper.ts",
            "src/components/deep/index.ts",
            "src/index.ts",
            "index.ts",
        };

        var ranked = FuzzyMatcher.Rank("index", paths, static p => p, isPath: true);
        Assert.Equal(
            [
                "index.ts",
                "src/index.ts",
                "src/components/deep/index.ts",
                "src/index/helper.ts",
            ],
            ranked.Select(static r => r.Item).ToArray());

        // Path DP places highlights on basename "FuzzyMatcher.cs" rather than greedy directory "format/".
        var pathDp = FuzzyMatcher.MatchPath("fm", "format/FuzzyMatcher.cs");
        Assert.True(pathDp.IsMatch);
        Assert.Equal([7, 12], pathDp.MatchedIndices);

        // Basename camelCase beats scattered directory-segment initials.
        var basenameCamel = FuzzyMatcher.MatchPath("wss", "src/Search/WorkspaceSearchService.cs");
        var dirScattered = FuzzyMatcher.MatchPath("wss", "src/workspace/sub/settings.cs");
        Assert.True(basenameCamel.Score > dirScattered.Score);

        // Command palette matching with category prefix.
        var cmd = FuzzyMatcher.MatchCommand("fso", "Show Output", "File");
        Assert.True(cmd.IsMatch);
        Assert.Equal([0, 6, 11], cmd.MatchedIndices); // "File: Show Output" -> F(0), S(6), O(11)

        var cmdSaveAll = FuzzyMatcher.MatchCommand("fsall", "Save All", "File");
        Assert.True(cmdSaveAll.IsMatch);
        Assert.Equal([0, 6, 11, 12, 13], cmdSaveAll.MatchedIndices); // "File: Save All" -> F(0), S(6), A(11), l(12), l(13)

        // Very long target (> 1024 chars) falls back cleanly without throwing.
        var hugeTarget = new string('x', 1500) + "Needle";
        var hugeMatch = FuzzyMatcher.Match("ndl", hugeTarget);
        Assert.True(hugeMatch.IsMatch);
        Assert.Equal(3, hugeMatch.MatchedIndices.Count);
    }

    [Fact]
    public async Task RegexNamedGroupsMultilineMatchesAndReplacePlanEdgeCases()
    {
        WriteWorkspaceFile("multi.txt", "a😀中\nstart_key\nend_val\nalpha");

        // 1. Named capture groups + optional unmatched group + $& / $+ / $$ / unknown $9.
        var namedSearch = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(
                Pattern: @"(?<head>start)_(?<tail>\w+)(?:_(?<opt>\d+))?",
                UseRegex: true,
                ReplacementPattern: @"${tail}-${head}-${opt}-$&-$+-$$-$9"));

        var namedMatch = Assert.Single(Assert.Single(namedSearch.Files).Matches);
        Assert.Equal(2, namedMatch.StartLineNumber);
        Assert.Equal(1, namedMatch.StartColumn);
        Assert.Equal("key-start--start_key-key-$-$9", namedMatch.ReplacementPreview);

        // 2. Multiline regex match produces accurate cross-line range and valid preview slice.
        var multiSearch = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery(@"start_key\nend_val", UseRegex: true));

        var multiMatch = Assert.Single(Assert.Single(multiSearch.Files).Matches);
        Assert.Equal(2, multiMatch.StartLineNumber);
        Assert.Equal(1, multiMatch.StartColumn);
        Assert.Equal(3, multiMatch.EndLineNumber);
        Assert.Equal(8, multiMatch.EndColumn);
        Assert.Equal("start_key", multiMatch.LineText.Substring(multiMatch.PreviewMatchStart, multiMatch.PreviewMatchLength));

        // 3. Excluding all matches produces NoMatchesToReplace.
        var allExcluded = new HashSet<string>(StringComparer.Ordinal) { multiMatch.MatchId };
        var emptyPlan = WorkspaceSearchReplacePlanner.BuildReplacePlan(multiSearch, "x", useRegex: false, windowId: "win-1", excludedMatchIds: allExcluded);
        Assert.False(emptyPlan.CanExecute);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.NoMatchesToReplace, emptyPlan.BlockReason);
        Assert.Equal(1, emptyPlan.ExcludedMatchCount);

        // 4. Lone CR and unpaired surrogate replacements are blocked safely.
        var loneCrPlan = WorkspaceSearchReplacePlanner.BuildReplacePlan(multiSearch, "a\rb", useRegex: false, windowId: "win-1");
        Assert.False(loneCrPlan.CanExecute);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, loneCrPlan.BlockReason);

        var unpairedSurrogatePlan = WorkspaceSearchReplacePlanner.BuildReplacePlan(multiSearch, "a\uD83Db", useRegex: false, windowId: "win-1");
        Assert.False(unpairedSurrogatePlan.CanExecute);
        Assert.Equal(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, unpairedSurrogatePlan.BlockReason);

        // 5. Malformed glob bracket range never throws unhandled exception.
        var weirdGlob = await service.SearchAsync(
            [tempRoot.FullName],
            new WorkspaceSearchQuery("alpha", IncludeGlob: "[z-a].txt"));
        Assert.False(weirdGlob.HasError);

        // 6. QuickOpen overflow and zero-line edge cases stay safe.
        var overflowGoto = QuickOpenInputParser.Parse(":99999999999999999999");
        Assert.Equal(QuickOpenMode.GoToLine, overflowGoto.Mode);
        Assert.Null(overflowGoto.LineNumber);

        var zeroLineFile = QuickOpenInputParser.Parse("file.cs:0:10");
        Assert.Equal(QuickOpenMode.File, zeroLineFile.Mode);
        Assert.Equal("file.cs:0:10", zeroLineFile.Query);
        Assert.Null(zeroLineFile.LineNumber);
        Assert.Null(zeroLineFile.Column);
    }

    [Fact]
    public void QuickOpenInputParser_ParsesAllVsCodePrefixesAndCoordinates()
    {
        // Empty / whitespace -> File mode with empty query.
        var empty = QuickOpenInputParser.Parse("");
        Assert.Equal(QuickOpenMode.File, empty.Mode);
        Assert.Equal("", empty.Query);
        Assert.Null(empty.LineNumber);
        Assert.Null(empty.Column);

        var spaces = QuickOpenInputParser.Parse("   ");
        Assert.Equal(QuickOpenMode.File, spaces.Mode);
        Assert.Equal("", spaces.Query);

        // Plain file & file:line & file:line:col & in-progress trailing colon.
        var plainFile = QuickOpenInputParser.Parse("src/Program.cs");
        Assert.Equal(QuickOpenMode.File, plainFile.Mode);
        Assert.Equal("src/Program.cs", plainFile.Query);
        Assert.Null(plainFile.LineNumber);
        Assert.Null(plainFile.Column);

        var fileLine = QuickOpenInputParser.Parse("file.cs:42");
        Assert.Equal(QuickOpenMode.File, fileLine.Mode);
        Assert.Equal("file.cs", fileLine.Query);
        Assert.Equal(42, fileLine.LineNumber);
        Assert.Null(fileLine.Column);

        var fileLineCol = QuickOpenInputParser.Parse("src/Search/file.cs:42:10");
        Assert.Equal(QuickOpenMode.File, fileLineCol.Mode);
        Assert.Equal("src/Search/file.cs", fileLineCol.Query);
        Assert.Equal(42, fileLineCol.LineNumber);
        Assert.Equal(10, fileLineCol.Column);

        var fileTrailingColon = QuickOpenInputParser.Parse("file.cs:42:");
        Assert.Equal(QuickOpenMode.File, fileTrailingColon.Mode);
        Assert.Equal("file.cs", fileTrailingColon.Query);
        Assert.Equal(42, fileTrailingColon.LineNumber);
        Assert.Null(fileTrailingColon.Column);

        // Windows drive letters are preserved intact while trailing :line:col is parsed.
        var winPathOnly = QuickOpenInputParser.Parse(@"C:\work\file.cs");
        Assert.Equal(QuickOpenMode.File, winPathOnly.Mode);
        Assert.Equal(@"C:\work\file.cs", winPathOnly.Query);
        Assert.Null(winPathOnly.LineNumber);

        var winPathWithCoords = QuickOpenInputParser.Parse(@"C:\work\file.cs:12:4");
        Assert.Equal(QuickOpenMode.File, winPathWithCoords.Mode);
        Assert.Equal(@"C:\work\file.cs", winPathWithCoords.Query);
        Assert.Equal(12, winPathWithCoords.LineNumber);
        Assert.Equal(4, winPathWithCoords.Column);

        // ":" -> GoToLine mode.
        var gotoLine = QuickOpenInputParser.Parse(":42");
        Assert.Equal(QuickOpenMode.GoToLine, gotoLine.Mode);
        Assert.Equal(42, gotoLine.LineNumber);
        Assert.Null(gotoLine.Column);

        var gotoLineCol = QuickOpenInputParser.Parse(":42:10");
        Assert.Equal(QuickOpenMode.GoToLine, gotoLineCol.Mode);
        Assert.Equal(42, gotoLineCol.LineNumber);
        Assert.Equal(10, gotoLineCol.Column);

        var gotoComma = QuickOpenInputParser.Parse(":15,8");
        Assert.Equal(QuickOpenMode.GoToLine, gotoComma.Mode);
        Assert.Equal(15, gotoComma.LineNumber);
        Assert.Equal(8, gotoComma.Column);

        var gotoInvalid = QuickOpenInputParser.Parse(":0");
        Assert.Equal(QuickOpenMode.GoToLine, gotoInvalid.Mode);
        Assert.Null(gotoInvalid.LineNumber);
        Assert.Null(gotoInvalid.Column);

        // "@" and "@:" -> DocumentSymbol mode.
        var symbol = QuickOpenInputParser.Parse("@SearchAsync");
        Assert.Equal(QuickOpenMode.DocumentSymbol, symbol.Mode);
        Assert.Equal("SearchAsync", symbol.Query);
        Assert.False(symbol.GroupSymbolsByKind);

        var groupedSymbol = QuickOpenInputParser.Parse("@: SearchAsync");
        Assert.Equal(QuickOpenMode.DocumentSymbol, groupedSymbol.Mode);
        Assert.Equal("SearchAsync", groupedSymbol.Query);
        Assert.True(groupedSymbol.GroupSymbolsByKind);

        var groupedEmpty = QuickOpenInputParser.Parse("@:");
        Assert.Equal(QuickOpenMode.DocumentSymbol, groupedEmpty.Mode);
        Assert.Equal("", groupedEmpty.Query);
        Assert.True(groupedEmpty.GroupSymbolsByKind);

        // ">" -> CommandPalette mode.
        var command = QuickOpenInputParser.Parse("> Format Document");
        Assert.Equal(QuickOpenMode.CommandPalette, command.Mode);
        Assert.Equal("Format Document", command.Query);

        var emptyCommand = QuickOpenInputParser.Parse(">");
        Assert.Equal(QuickOpenMode.CommandPalette, emptyCommand.Mode);
        Assert.Equal("", emptyCommand.Query);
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

    private sealed class TestDocumentResolver(params TestUtf16WorkspaceDocument[] docs) : IWorkspaceEditTargetResolver
    {
        private readonly Dictionary<string, TestUtf16WorkspaceDocument> byKey =
            docs.ToDictionary(static d => WorkspaceEditTransactionCoordinator.CanonicalUriKey(d.CanonicalUri), StringComparer.Ordinal);

        public IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri) =>
            byKey.TryGetValue(WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri), out var doc) ? doc : null;

        public IWorkspaceEditDocument? ResolveByEditorId(string editorId) => null;
    }

    private sealed class TestUtf16WorkspaceDocument(
        string windowId,
        Uri canonicalUri,
        string initialText,
        int version,
        bool wasAlreadyOpen,
        long sessionId = 0) : IWorkspaceEditDocument
    {
        public string Text { get; private set; } = initialText;
        public Uri CanonicalUri { get; } = WorkspaceEditTransactionCoordinator.CanonicalizeUri(canonicalUri);
        public string WindowId { get; } = windowId;
        public long SessionId { get; } = sessionId;
        public bool WasAlreadyOpen { get; } = wasAlreadyOpen;
        public bool IsDisposed => false;
        public bool IsWritable => true;
        public int HostMirrorVersion { get; private set; } = version;
        public int WorkingCopyVersion { get; private set; } = version;
        public int EditorDocumentVersion { get; private set; } = version;
        public bool IsMirrorSynchronized => true;
        public WorkspaceEditEndOfLine EndOfLine => WorkspaceEditEndOfLine.Lf;

        public WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch)
        {
            var spans = new List<(int Start, int End, int Index)>(batch.Edits.Count);
            for (int i = 0; i < batch.Edits.Count; i++)
            {
                var edit = batch.Edits[i];
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.Start, out int start, out var startErr))
                    return WorkspaceEditValidationResult.Invalid(MapError(startErr), $"Invalid start: {startErr}", i);
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.End, out int end, out var endErr))
                    return WorkspaceEditValidationResult.Invalid(MapError(endErr), $"Invalid end: {endErr}", i);
                if (end < start)
                    return WorkspaceEditValidationResult.Invalid(WorkspaceEditFailureReason.InvalidRange, "Inverted range", i);
                spans.Add((start, end, i));
            }

            spans.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
            for (int i = 1; i < spans.Count; i++)
            {
                if (spans[i].Start < spans[i - 1].End)
                    return WorkspaceEditValidationResult.Invalid(WorkspaceEditFailureReason.OverlappingRanges, "Overlapping edits", spans[i].Index);
            }

            return WorkspaceEditValidationResult.Valid();
        }

        public WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch)
        {
            var validation = ValidateBatch(batch);
            if (!validation.IsValid)
            {
                return new WorkspaceEditCommitResult(
                    Applied: false,
                    Changed: false,
                    VersionBefore: EditorDocumentVersion,
                    VersionAfter: EditorDocumentVersion,
                    AlternativeVersionAfter: EditorDocumentVersion,
                    FailureReason: validation.FailureReason,
                    Message: validation.Message,
                    FailedEditIndex: validation.FailedEditIndex);
            }

            int beforeVersion = EditorDocumentVersion;
            var resolved = new List<(int Start, int End, string Replacement)>(batch.Edits.Count);
            foreach (var edit in batch.Edits)
            {
                TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.Start, out int start, out _);
                TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.End, out int end, out _);
                resolved.Add((start, end, edit.Text));
            }

            // Apply from end to start so earlier UTF-16 offsets stay valid.
            resolved.Sort(static (a, b) => b.Start.CompareTo(a.Start));
            var sb = new StringBuilder(Text);
            foreach (var (start, end, replacement) in resolved)
            {
                sb.Remove(start, end - start);
                sb.Insert(start, replacement);
            }

            var updated = sb.ToString();
            bool changed = !string.Equals(Text, updated, StringComparison.Ordinal);
            Text = updated;
            if (changed)
            {
                EditorDocumentVersion++;
                WorkingCopyVersion++;
                HostMirrorVersion++;
            }

            return new WorkspaceEditCommitResult(
                Applied: true,
                Changed: changed,
                VersionBefore: beforeVersion,
                VersionAfter: EditorDocumentVersion,
                AlternativeVersionAfter: EditorDocumentVersion);
        }

        private static WorkspaceEditFailureReason MapError(TextCoordinateError error) =>
            error == TextCoordinateError.SurrogatePairBoundary
                ? WorkspaceEditFailureReason.SurrogatePairBoundary
                : WorkspaceEditFailureReason.InvalidRange;
    }
}
