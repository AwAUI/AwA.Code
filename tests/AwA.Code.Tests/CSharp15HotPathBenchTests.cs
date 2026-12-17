using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Git;
using AwA.Code.Desktop.LanguageFeatures;
using Xunit.Abstractions;

namespace AwA.Code.Tests;

public sealed class CSharp15HotPathBenchTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-cs15-bench-");

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    // -------------------------------------------------------------------------
    // 1. WorkspaceReferenceCodeLensAnalyzer: Parity + 99+ Cap + Allocation Budget
    // -------------------------------------------------------------------------

    [Fact]
    public void CodeLens_AnalyzeDocument_MultiLanguageParity_CommentsRawStringsAnd99PlusCap()
    {
        // A. C# multi-file with line comments, multi-line block comments, raw strings, verbatim strings, and >99 refs cap.
        var csWorkspace = Path.Combine(tempRoot.FullName, "cs-ws");
        Directory.CreateDirectory(csWorkspace);

        var csMainPath = WriteFile("cs-ws/Service.cs", """"
            namespace Demo;

            // Comment mentioning WidgetService and ComputeTotal should be ignored
            public interface IWidgetEngine
            {
                int ComputeTotal(int seed);
            }

            /*
             * Multi-line block comment mentioning IWidgetEngine, ComputeTotal, WidgetService, HotSymbol
             */
            public sealed class WidgetService : IWidgetEngine
            {
                public const string Banner = "WidgetService IWidgetEngine ComputeTotal";
                public const string Verbatim = @"WidgetService ""quoted""
                    ComputeTotal IWidgetEngine";
                public const string RawDoc = """
                    WidgetService ComputeTotal IWidgetEngine
                    // fake comment inside raw string
                    """;

                public int ComputeTotal(int seed) => seed + 1;
                public static int HotSymbol() => 42;
            }
            """");

        // Ignored directories must NEVER be scanned!
        WriteFile("cs-ws/bin/Generated.cs", "class G { void M() { WidgetService x = null!; x.ComputeTotal(1); } }");
        WriteFile("cs-ws/obj/Generated.cs", "class G { void M() { WidgetService x = null!; x.ComputeTotal(1); } }");
        WriteFile("cs-ws/.git/Hook.cs", "class G { void M() { WidgetService x = null!; } }");
        WriteFile("cs-ws/node_modules/Pkg.cs", "class G { void M() { WidgetService x = null!; } }");

        // Consumer file with exact known reference counts + 105 references to HotSymbol (must format as "99+ 个引用").
        var consumerSb = new StringBuilder();
        consumerSb.AppendLine("namespace Demo;");
        consumerSb.AppendLine("public sealed class Consumer");
        consumerSb.AppendLine("{");
        consumerSb.AppendLine("    public int Run(IWidgetEngine engine, WidgetService svc)");
        consumerSb.AppendLine("    {");
        consumerSb.AppendLine("        // WidgetService ComputeTotal in comment");
        consumerSb.AppendLine("        /* IWidgetEngine in block comment */");
        consumerSb.AppendLine("        var s = \"WidgetService\";");
        consumerSb.AppendLine("        return engine.ComputeTotal(1) + svc.ComputeTotal(2);");
        consumerSb.AppendLine("    }");
        consumerSb.AppendLine("    public int ManyCalls()");
        consumerSb.AppendLine("    {");
        consumerSb.AppendLine("        int sum = 0;");
        for (int i = 0; i < 105; i++)
            consumerSb.AppendLine("        sum += WidgetService.HotSymbol();");
        consumerSb.AppendLine("        return sum;");
        consumerSb.AppendLine("    }");
        consumerSb.AppendLine("}");
        WriteFile("cs-ws/src/Consumer.cs", consumerSb.ToString());

        var csMainText = File.ReadAllText(csMainPath);
        var csMainUri = new Uri(Path.GetFullPath(csMainPath));

        var csEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
            csMainText,
            csMainUri,
            "csharp",
            csWorkspace,
            openDocumentsByRealPath: null,
            CancellationToken.None);

        // IWidgetEngine: 1 in Service.cs (`: IWidgetEngine`) + 1 in Consumer.cs (`IWidgetEngine engine`) = 2
        var ifaceEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "IWidgetEngine");
        Assert.Equal(2, ifaceEntry.ReferenceCount);
        Assert.Equal("2 references", ifaceEntry.Label);

        // WidgetService: 1 in Consumer.cs param + 105 calls to WidgetService.HotSymbol() = 106 -> "99+ 个引用"
        var svcEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "WidgetService");
        Assert.Equal(106, svcEntry.ReferenceCount);
        Assert.Equal("99+ references", svcEntry.Label);

        // ComputeTotal: declared twice (interface + class), excluded at both declaration sites;
        // referenced twice in Consumer.cs -> 2
        var computeEntries = csEntries.Where(static e => e.Declaration.SymbolName == "ComputeTotal").ToArray();
        Assert.Equal(2, computeEntries.Length);
        Assert.All(computeEntries, static e =>
        {
            Assert.Equal(2, e.ReferenceCount);
            Assert.Equal("2 references", e.Label);
        });

        // HotSymbol: 105 calls in Consumer.cs -> capped at "99+ 个引用"
        var hotEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "HotSymbol");
        Assert.Equal(105, hotEntry.ReferenceCount);
        Assert.Equal("99+ references", hotEntry.Label);

        // FindReferenceLocations must also ignore comments, strings, raw strings, and ignored directories.
        var ifaceLocations = WorkspaceReferenceCodeLensAnalyzer.FindReferenceLocations(
            "IWidgetEngine",
            csMainText,
            csMainUri,
            "csharp",
            csWorkspace,
            openDocumentsByRealPath: null,
            CancellationToken.None);
        // 1 declaration + 2 references = 3 total occurrences
        Assert.Equal(3, ifaceLocations.Count);

        // Exact boundary checks on FormatReferenceLabel
        Assert.Equal("0 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(0));
        Assert.Equal("99 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(99));
        Assert.Equal("99+ references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(100));

        // B. TypeScript parity with comments and strings
        var tsPath = WriteFile("ts-ws/app.ts", """
            // AuthClient comment should not count
            export interface AuthClient {
                verify(token: string): boolean;
            }
            /* block comment AuthClient buildClient */
            export function buildClient(): AuthClient {
                const label = "AuthClient buildClient";
                return { verify: () => label.length > 0 };
            }
            const client = buildClient();
            """);

        var tsEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
            File.ReadAllText(tsPath),
            new Uri(Path.GetFullPath(tsPath)),
            "typescript",
            Path.GetDirectoryName(tsPath),
            openDocumentsByRealPath: null,
            CancellationToken.None);

        Assert.Equal("1 reference", Assert.Single(tsEntries, static e => e.Declaration.SymbolName == "AuthClient").Label);
        Assert.Equal("1 reference", Assert.Single(tsEntries, static e => e.Declaration.SymbolName == "buildClient").Label);

        // C. Python parity with # comments and triple-quoted multi-line docstrings
        var pyPath = WriteFile("py-ws/pipeline.py", """"
            # PipelineWorker execute_job in line comment
            class PipelineWorker:
                '''
                Multi-line docstring mentioning PipelineWorker and execute_job
                def fake_inside_docstring():
                    pass
                '''
                def run_step(self):
                    msg = "PipelineWorker run_step"
                    return msg

            def execute_job():
                """
                Another docstring mentioning PipelineWorker and run_step
                """
                worker = PipelineWorker()
                return worker.run_step()

            async def async_runner():
                return execute_job()

            out_val = async_runner()
            """");

        var pyEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
            File.ReadAllText(pyPath),
            new Uri(Path.GetFullPath(pyPath)),
            "python",
            Path.GetDirectoryName(pyPath),
            openDocumentsByRealPath: null,
            CancellationToken.None);

        Assert.DoesNotContain(pyEntries, static e => e.Declaration.SymbolName == "fake_inside_docstring");
        Assert.Equal("1 reference", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "PipelineWorker").Label);
        Assert.Equal("1 reference", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "run_step").Label);
        Assert.Equal("1 reference", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "execute_job").Label);
        Assert.Equal("1 reference", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "async_runner").Label);
    }

    [Fact]
    public void CodeLens_AnalyzeDocument_MultiFileScan_StaysWithinLowAllocationBudget()
    {
        var docText = """
            namespace Bench;
            public interface IOrderProcessor
            {
                int ProcessOrder(int id);
            }
            public sealed class OrderProcessor : IOrderProcessor
            {
                public const string DefaultCurrency = "USD";
                public int ProcessOrder(int id) => id * 2;
                public int ValidateOrder(int id) => ProcessOrder(id);
            }
            """;

        var peerBodySb = new StringBuilder();
        peerBodySb.AppendLine("namespace Bench;");
        peerBodySb.AppendLine("// comment line with OrderProcessor and ProcessOrder");
        peerBodySb.AppendLine("/* block comment\n   IOrderProcessor DefaultCurrency ValidateOrder */");
        peerBodySb.AppendLine("public sealed class PeerConsumer");
        peerBodySb.AppendLine("{");
        for (int line = 0; line < 80; line++)
        {
            peerBodySb.AppendLine($"    public int Call{line}(IOrderProcessor p, OrderProcessor o) => p.ProcessOrder({line}) + o.ValidateOrder({line}); // DefaultCurrency");
        }
        peerBodySb.AppendLine("}");
        var peerBody = peerBodySb.ToString();

        var openDocs60 = new Dictionary<string, string>(60, StringComparer.Ordinal);
        for (int i = 0; i < 60; i++)
            openDocs60[$"/virtual/bench/peer_{i:D3}.cs"] = peerBody;

        var openDocs120 = new Dictionary<string, string>(120, StringComparer.Ordinal);
        for (int i = 0; i < 120; i++)
            openDocs120[$"/virtual/bench/peer_{i:D3}.cs"] = peerBody;

        var docUri = new Uri("file:///virtual/bench/OrderProcessor.cs");

        // Warmup JIT
        var warm = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(docText, docUri, "csharp", null, openDocs60, CancellationToken.None);
        Assert.Equal(6, warm.Count);

        long before60 = GC.GetAllocatedBytesForCurrentThread();
        var entries60 = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(docText, docUri, "csharp", null, openDocs60, CancellationToken.None);
        long alloc60 = GC.GetAllocatedBytesForCurrentThread() - before60;

        long before120 = GC.GetAllocatedBytesForCurrentThread();
        var entries120 = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(docText, docUri, "csharp", null, openDocs120, CancellationToken.None);
        long alloc120 = GC.GetAllocatedBytesForCurrentThread() - before120;

        long deltaFor60ExtraFiles = alloc120 - alloc60;

        output.WriteLine($"[CodeLens 60-file scan (~4,800 lines)] Allocated: {alloc60:N0} bytes");
        output.WriteLine($"[CodeLens 120-file scan (~9,600 lines)] Allocated: {alloc120:N0} bytes (delta for +60 files: {deltaFor60ExtraFiles:N0} bytes)");

        Assert.Equal(6, entries60.Count);
        Assert.Equal(6, entries120.Count);
        Assert.Equal("99+ references", Assert.Single(entries60, static e => e.Declaration.SymbolName == "OrderProcessor").Label);
        Assert.Equal("99+ references", Assert.Single(entries60, static e => e.Declaration.SymbolName == "IOrderProcessor").Label);
        // Baseline was 6,060,944 bytes for 60 files; zero-copy span + AlternateLookup stays well under 32 KB!
        Assert.True(alloc60 < 32 * 1024, $"Expected CodeLens 60-file scan < 32 KB, actual: {alloc60:N0} bytes.");
        // Scanning 60 MORE files (~4,800 more lines) should add negligible bytes (only scannedPaths table sizing, zero token/line allocations)!
        Assert.True(deltaFor60ExtraFiles < 8 * 1024, $"Expected +60 peer files scan delta < 8 KB, actual: {deltaFor60ExtraFiles:N0} bytes.");
    }

    // -------------------------------------------------------------------------
    // 2. Git Hot-Path Parsers: Parity & Allocation Budgets
    // -------------------------------------------------------------------------

    [Fact]
    public void GitPorcelainV2Parser_LargeStatus_AccuracyAndAllocationBudget()
    {
        var sb = new StringBuilder();
        sb.Append("# branch.oid 0123456789abcdef0123456789abcdef01234567\0");
        sb.Append("# branch.head feature/perf-span\0");
        sb.Append("# branch.upstream origin/feature/perf-span\0");
        sb.Append("# branch.ab +12 -4\0");

        for (int i = 0; i < 300; i++)
            sb.Append($"1 MM N... 100644 100644 100644 1111111 2222222 src/Module{i % 10}/File_{i:D3}.cs\0");
        for (int i = 0; i < 40; i++)
            sb.Append($"2 R. N... 100644 100644 100644 3333333 4444444 R100 src/New_{i:D2}.cs\0src/Old_{i:D2}.cs\0");
        for (int i = 0; i < 10; i++)
            sb.Append($"u UU N... 100644 100644 100644 100644 0000000000000000000000000000000000000000 aaaaaaa bbbbbbb conflicts/file_{i}.cs\0");
        for (int i = 0; i < 100; i++)
            sb.Append($"? untracked/item_{i:D3}.txt\0");
        for (int i = 0; i < 100; i++)
            sb.Append($"! bin/ignored_{i:D3}.dll\0");

        string payloadStr = sb.ToString();
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadStr);
        string repoRoot = Path.Combine(tempRoot.FullName, "git-virtual");

        // Warmup
        _ = GitPorcelainV2Parser.Parse(repoRoot, payloadBytes);
        _ = GitPorcelainV2Parser.Parse(repoRoot, payloadStr);

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        var snapFromBytes = GitPorcelainV2Parser.Parse(repoRoot, payloadBytes);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        long beforeStr = GC.GetAllocatedBytesForCurrentThread();
        var snapFromStr = GitPorcelainV2Parser.Parse(repoRoot, payloadStr);
        long allocStr = GC.GetAllocatedBytesForCurrentThread() - beforeStr;

        output.WriteLine($"[GitPorcelainV2 550 records] Bytes overload: {allocBytes:N0} bytes | String overload: {allocStr:N0} bytes");

        foreach (var snap in new[] { snapFromBytes, snapFromStr })
        {
            Assert.Equal("feature/perf-span", snap.BranchName);
            Assert.Equal("origin/feature/perf-span", snap.UpstreamBranch);
            Assert.Equal(12, snap.AheadCount);
            Assert.Equal(4, snap.BehindCount);
            Assert.Equal(340, snap.StagedChanges.Count);
            Assert.Equal(300, snap.WorkingTreeChanges.Count);
            Assert.Equal(100, snap.UntrackedFiles.Count);
            Assert.Equal(10, snap.MergeConflicts.Count);
            Assert.Equal("src/Old_00.cs", snap.StagedChanges[300].OriginalRelativePath);
            Assert.Null(snap.MergeConflicts[0].Conflict!.BaseOid);
            Assert.Equal("UU", snap.MergeConflicts[0].Conflict!.StatusCode);
            Assert.Equal("aaaaaaa", snap.MergeConflicts[0].Conflict!.OursOid);
            Assert.Equal("bbbbbbb", snap.MergeConflicts[0].Conflict!.TheirsOid);
        }

        // Detached HEAD & initial unborn branch edge cases
        var detached = GitPorcelainV2Parser.Parse(
            repoRoot,
            "# branch.oid abcdef1234567890abcdef1234567890abcdef12\0# branch.head (detached)\0");
        Assert.True(detached.IsDetachedHead);
        Assert.Equal("HEAD (detached at abcdef1)", detached.BranchName);

        var initial = GitPorcelainV2Parser.Parse(
            repoRoot,
            "# branch.oid (initial)\0# branch.head main\0");
        Assert.True(initial.IsInitialBranch);
        Assert.Null(initial.HeadOid);
        Assert.Equal("main", initial.BranchName);

        // Baseline was 435,648 bytes; span streaming eliminates all intermediate record & field string[] allocations.
        Assert.True(allocBytes < 260 * 1024, $"Expected GitPorcelainV2 bytes overload < 260 KB, actual: {allocBytes:N0} bytes.");
        Assert.True(allocStr < 260 * 1024, $"Expected GitPorcelainV2 string overload < 260 KB, actual: {allocStr:N0} bytes.");
    }

    [Fact]
    public void GitDiffHunkParser_LargeDiff_AccuracyAndAllocationBudget()
    {
        var sb = new StringBuilder();
        sb.AppendLine("diff --git a/src/Big.cs b/src/Big.cs");
        sb.AppendLine("--- a/src/Big.cs");
        sb.AppendLine("+++ b/src/Big.cs");
        for (int i = 0; i < 200; i++)
        {
            int line = i * 20 + 1;
            if (i % 3 == 0)
            {
                sb.AppendLine($"@@ -{line},0 +{line},3 @@ public void Method{i}()");
                sb.AppendLine("+line a");
                sb.AppendLine("+line b");
                sb.AppendLine("+line c");
            }
            else if (i % 3 == 1)
            {
                sb.AppendLine($"@@ -{line},2 +{line},2 @@");
                sb.AppendLine("-old 1");
                sb.AppendLine("-old 2");
                sb.AppendLine("+new 1");
                sb.AppendLine("+new 2");
            }
            else
            {
                sb.AppendLine($"@@ -{line},2 +{line},0 @@");
                sb.AppendLine("-removed 1");
                sb.AppendLine("-removed 2");
            }
        }

        string diffText = sb.ToString();
        const string noHunkDiff = "diff --git a/a.bin b/a.bin\nBinary files a/a.bin and b/a.bin differ\n";

        // Warmup
        _ = GitDiffHunkParser.ParseUnifiedDiff(diffText);
        _ = GitDiffHunkParser.ParseUnifiedDiff(noHunkDiff);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var hunks = GitDiffHunkParser.ParseUnifiedDiff(diffText);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        long beforeNoHunk = GC.GetAllocatedBytesForCurrentThread();
        var emptyHunks = GitDiffHunkParser.ParseUnifiedDiff(noHunkDiff);
        long allocNoHunk = GC.GetAllocatedBytesForCurrentThread() - beforeNoHunk;

        output.WriteLine($"[GitDiffHunkParser 200 hunks] Allocated: {allocated:N0} bytes | No-hunk diff: {allocNoHunk:N0} bytes");

        Assert.Equal(200, hunks.Count);
        Assert.Empty(emptyHunks);
        Assert.Equal(new GitLineChange(1, 3, GitLineChangeKind.Added), hunks[0]);
        Assert.Equal(GitLineChangeKind.Modified, hunks[1].Kind);
        Assert.Equal(GitLineChangeKind.Deleted, hunks[2].Kind);
        Assert.Equal(804, GitDiffHunkParser.CountTextLines(diffText));
        Assert.Equal(0, GitDiffHunkParser.CountTextLines(string.Empty));
        Assert.Equal(3, GitDiffHunkParser.CountTextLines("a\nb\nc"));
        Assert.Equal(3, GitDiffHunkParser.CountTextLines("a\nb\nc\n"));
        Assert.Equal(0, allocNoHunk);
        Assert.True(allocated < 12 * 1024, $"Expected GitDiffHunkParser 200 hunks < 12 KB, actual: {allocated:N0} bytes.");
    }

    [Fact]
    public void GitBlameParser_LargeLinePorcelain_AccuracyAndAllocationBudget()
    {
        string[] hashes = Enumerable.Range(1, 15)
            .Select(static i => $"{i:x2}" + new string((char)('a' + (i % 6)), 38))
            .ToArray();
        string zeroHash = new('0', 40);

        var sb = new StringBuilder();
        for (int line = 1; line <= 1000; line++)
        {
            bool uncommitted = line > 980;
            string hash = uncommitted ? zeroHash : hashes[line % hashes.Length];
            int authorIdx = line % hashes.Length;
            sb.AppendLine($"{hash} {line} {line} 1");
            sb.AppendLine(uncommitted ? "author Not Committed Yet" : $"author Developer {authorIdx}");
            sb.AppendLine(uncommitted ? "author-mail <not.committed.yet>" : $"author-mail <dev{authorIdx}@example.com>");
            sb.AppendLine($"author-time {1700000000 + authorIdx * 3600}");
            sb.AppendLine("author-tz +0800");
            sb.AppendLine($"summary Commit summary for change #{authorIdx}");
            sb.AppendLine("filename src/LargeFile.cs");
            sb.AppendLine($"\tvar lineValue{line} = {line};");
        }

        string blameOutput = sb.ToString();
        _ = GitBlameParser.Parse(blameOutput);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var lines = GitBlameParser.Parse(blameOutput);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        output.WriteLine($"[GitBlameParser 1,000 lines / 15 commits] Allocated: {allocated:N0} bytes");

        Assert.Equal(1000, lines.Count);
        Assert.Equal(1, lines[0].LineNumber);
        Assert.Equal("Developer 1", lines[0].Author);
        Assert.Equal("dev1@example.com", lines[0].AuthorEmail);
        Assert.Equal(TimeSpan.FromHours(8), lines[0].AuthorTime.Offset);
        Assert.False(lines[0].IsUncommitted);
        // Repeated commit lines reuse cached strings via AlternateLookup without re-allocating.
        Assert.Same(lines[0].CommitHash, lines[15].CommitHash);
        Assert.Same(lines[0].ShortHash, lines[15].ShortHash);
        Assert.Same(lines[0].Author, lines[15].Author);
        Assert.True(lines[999].IsUncommitted);
        Assert.Equal(GitBlameParser.UncommittedLabel, lines[999].Author);
        // Baseline was 458,648 bytes; span AlternateLookup caching drops this below 150 KB!
        Assert.True(allocated < 150 * 1024, $"Expected GitBlameParser 1,000 lines < 150 KB, actual: {allocated:N0} bytes.");
    }

    // -------------------------------------------------------------------------
    // 3. JsoncParser & ConfigurationSnapshot: Parity & Allocation Budgets
    // -------------------------------------------------------------------------

    [Fact]
    public void JsoncParser_CommentsUrlsTrailingCommasAndFastPath_ParityAndAllocationBudget()
    {
        // Pure JSON (no comments, no trailing commas, includes URLs with "//" inside strings)
        var pureSb = new StringBuilder();
        pureSb.AppendLine("{");
        for (int i = 0; i < 100; i++)
        {
            string comma = i < 99 ? "," : "";
            pureSb.AppendLine($"  \"setting.key.{i:D3}\": \"https://example.com/path/{i}/items\"{comma}");
        }
        pureSb.AppendLine("}");
        string pureJson = pureSb.ToString();

        // Rich JSONC with single-line comments, multi-line block comments, URLs inside strings,
        // escaped unicode/quote keys, and nested trailing commas
        var jsoncSb = new StringBuilder();
        jsoncSb.AppendLine("// Header comment");
        jsoncSb.AppendLine("{");
        jsoncSb.AppendLine("  /* multi-line");
        jsoncSb.AppendLine("     block comment */");
        for (int i = 0; i < 100; i++)
        {
            jsoncSb.AppendLine($"  \"setting.key.{i:D3}\": {{ \"url\": \"https://example.com/a//b/*c*/{i}\", \"items\": [1, 2, 3,], }}, // inline {i}");
        }
        jsoncSb.AppendLine("}");
        string richJsonc = jsoncSb.ToString();

        // Fast-path JSON with zero '/' and zero ','
        const string noSlashNoComma = "{ \"editor.tabSize\": 4 }";

        // Warmup
        _ = JsoncParser.ParseObject(pureJson);
        _ = JsoncParser.ParseObject(richJsonc);
        _ = JsoncParser.ParseObject(noSlashNoComma);

        long beforePure = GC.GetAllocatedBytesForCurrentThread();
        var pureRes = JsoncParser.ParseObject(pureJson);
        long allocPure = GC.GetAllocatedBytesForCurrentThread() - beforePure;

        long beforeRich = GC.GetAllocatedBytesForCurrentThread();
        var richRes = JsoncParser.ParseObject(richJsonc);
        long allocRich = GC.GetAllocatedBytesForCurrentThread() - beforeRich;

        long beforeFast = GC.GetAllocatedBytesForCurrentThread();
        var fastRes = JsoncParser.ParseObject(noSlashNoComma);
        long allocFast = GC.GetAllocatedBytesForCurrentThread() - beforeFast;

        output.WriteLine($"[JsoncParser 100 entries] Pure JSON: {allocPure:N0} bytes | Rich JSONC: {allocRich:N0} bytes | Fast no-slash/no-comma: {allocFast:N0} bytes");

        Assert.True(pureRes.Succeeded);
        Assert.Empty(pureRes.Comments);
        Assert.Equal(100, pureRes.TopLevelPropertyLocations.Count);
        Assert.Equal("https://example.com/path/42/items", pureRes.RootElement!.Value.GetProperty("setting.key.042").GetString());

        Assert.True(richRes.Succeeded);
        Assert.Equal(102, richRes.Comments.Count);
        Assert.Equal(100, richRes.TopLevelPropertyLocations.Count);
        Assert.Equal("https://example.com/a//b/*c*/77", richRes.RootElement!.Value.GetProperty("setting.key.077").GetProperty("url").GetString());
        Assert.Equal(3, richRes.RootElement!.Value.GetProperty("setting.key.077").GetProperty("items").GetArrayLength());

        Assert.True(fastRes.Succeeded);
        Assert.Empty(fastRes.Comments);
        Assert.Equal(4, fastRes.RootElement!.Value.GetProperty("editor.tabSize").GetInt32());

        // Reflection-free escaped top-level key decoding parity (`\"`, `\\`, `\u0041`)
        var escapedKeyRes = JsoncParser.ParseObject("{ \"a\\\"b\\\\\\u0041\": \"https://example.com\", }");
        Assert.True(escapedKeyRes.Succeeded);
        Assert.True(escapedKeyRes.TopLevelPropertyLocations.ContainsKey("a\"b\\A"));
        Assert.Equal("https://example.com", escapedKeyRes.RootElement!.Value.GetProperty("a\"b\\A").GetString());

        // Baselines were: Pure 108,456 bytes | Rich 170,576 bytes.
        Assert.True(allocPure < 40 * 1024, $"Expected JsoncParser pure 100-entry JSON < 40 KB, actual: {allocPure:N0} bytes.");
        Assert.True(allocRich < 80 * 1024, $"Expected JsoncParser rich 100-entry JSONC < 80 KB, actual: {allocRich:N0} bytes.");
        Assert.True(allocFast < 2 * 1024, $"Expected JsoncParser fast-path object < 2 KB, actual: {allocFast:N0} bytes.");
    }

    [Fact]
    public async Task ConfigurationSnapshot_HotPathLookups_ParityAndAllocationBudget()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "cfg-profile");
        var wsDir = Path.Combine(tempRoot.FullName, "cfg-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));

        await File.WriteAllTextAsync(Path.Combine(profileDir, "settings.json"), """
            {
              "editor.tabSize": 2,
              "editor.fontSize": 15,
              "[csharp]": {
                "editor.tabSize": 4
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(wsDir, ".vscode", "settings.json"), """
            {
              "editor.tabSize": 3,
              "[typescript]": {
                "editor.tabSize": 2
              }
            }
            """);

        await using var service = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
            DebounceDelay = TimeSpan.FromMilliseconds(25),
        });
        await service.LoadAsync(startWatching: false);

        var snap = service.Snapshot;
        var fileUri = new Uri(Path.Combine(wsDir, "src", "Program.cs"));

        // Warmup & parity checks (base, folder+lang, section lookup, missing key)
        Assert.True(snap.TryGetRaw("editor.tabSize", out var vBase));
        Assert.Equal(3, vBase.GetInt32());
        Assert.True(snap.TryGetRaw("editor.tabSize", out var vCs, fileUri, "csharp"));
        Assert.Equal(4, vCs.GetInt32());
        Assert.True(snap.TryGetRaw("editor.tabSize", out var vTs, fileUri, "typescript"));
        Assert.Equal(2, vTs.GetInt32());
        Assert.True(snap.TryGetRaw("editor", out var editorSection));
        Assert.Equal(3, editorSection.GetProperty("tabSize").GetInt32());
        Assert.Equal(15, editorSection.GetProperty("fontSize").GetInt32());
        Assert.False(snap.TryGetRaw("nonexistent.setting.key", out _));

        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            if (snap.TryGetRaw("editor.tabSize", out var e1))
                sum += e1.GetInt32();
            if (snap.TryGetRaw("editor.tabSize", out var e2, fileUri, "csharp"))
                sum += e2.GetInt32();
            if (snap.TryGetRaw("nonexistent.setting.key", out _))
                sum += 1;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        output.WriteLine($"[ConfigurationSnapshot 3,000 TryGetRaw calls] Allocated: {allocated:N0} bytes");
        Assert.Equal(7000, sum);
        // Baseline was 3,264,000 bytes; FrozenDictionary + precomputed folder/section lookups reduce this to ~0 bytes!
        Assert.True(allocated < 4 * 1024, $"Expected 3,000 hot-path TryGetRaw calls < 4 KB, actual: {allocated:N0} bytes.");
    }

    [Fact]
    public void CodeLens_AnalyzeDocument_PeerFilesHonourBomsSkipOversize_AndAllocateNoPerFileText()
    {
        var ws = Path.Combine(tempRoot.FullName, "peer-ws");
        var mainPath = WriteFile("peer-ws/Main.cs", "namespace Peers;\npublic sealed class PeerTarget\n{\n}\n");

        var utf8Bom = Path.Combine(ws, "Utf8Bom.cs");
        File.WriteAllText(utf8Bom, "class A { PeerTarget x; PeerTarget y; }\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var utf16 = Path.Combine(ws, "Utf16.cs");
        File.WriteAllText(utf16, "class B { PeerTarget z; }\n", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        // > 256 KiB peers are skipped entirely.
        var oversize = new StringBuilder(300 * 1024);
        while (oversize.Length < 300 * 1024)
            oversize.AppendLine("// filler PeerTarget PeerTarget PeerTarget");
        oversize.AppendLine("class Big { PeerTarget big; }");
        WriteFile("peer-ws/Oversize.cs", oversize.ToString());

        const int PlainPeers = 40;
        long plainPeerBytes = 0;
        for (int i = 0; i < PlainPeers; i++)
        {
            var body = new StringBuilder(20 * 1024);
            body.Append("class Peer").Append(i).AppendLine(" { PeerTarget t; }");
            while (body.Length < 20 * 1024)
                body.Append("    // padding line ").Append(i).AppendLine(" lorem ipsum dolor sit amet");
            plainPeerBytes += new FileInfo(WriteFile($"peer-ws/plain/Peer{i}.cs", body.ToString())).Length;
        }

        var mainText = File.ReadAllText(mainPath);
        var mainUri = new Uri(Path.GetFullPath(mainPath));
        IReadOnlyList<ReferenceCodeLensEntry> Analyze() => WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
            mainText, mainUri, "csharp", ws, openDocumentsByRealPath: null, CancellationToken.None);

        var entry = Assert.Single(Analyze(), static e => e.Declaration.SymbolName == "PeerTarget");
        Assert.Equal(2 + 1 + PlainPeers, entry.ReferenceCount);

        var locations = WorkspaceReferenceCodeLensAnalyzer.FindReferenceLocations(
            "PeerTarget", mainText, mainUri, "csharp", ws, openDocumentsByRealPath: null, CancellationToken.None);
        Assert.Equal(1 + 2 + 1 + PlainPeers, locations.Count);
        Assert.DoesNotContain(locations, static l => l.TargetUri.LocalPath.EndsWith("Oversize.cs", StringComparison.OrdinalIgnoreCase));

        // Peer files are decoded into pooled buffers: materializing them as strings alone would cost
        // 2 bytes per byte read (File.ReadAllText cost ~5x), so stay well below the bytes scanned.
        long before = GC.GetAllocatedBytesForCurrentThread();
        Analyze();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"AnalyzeDocument over {PlainPeers + 3} peers ({plainPeerBytes:N0} B): {allocated:N0} B allocated");
        Assert.True(allocated < plainPeerBytes / 4,
            $"Expected peer scan to allocate < {plainPeerBytes / 4:N0} B (no per-file text), actual: {allocated:N0} B.");
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); }
        catch { }
    }
}
