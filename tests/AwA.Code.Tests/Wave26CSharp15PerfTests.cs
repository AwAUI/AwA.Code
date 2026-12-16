using System.Runtime.CompilerServices;
using System.Text;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Layout;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI.Platform;
using Xunit.Abstractions;
using EditorTextRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Tests;

public sealed class Wave26CSharp15PerfTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave26c-perf-");

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return Path.GetFullPath(fullPath);
    }

    // =========================================================================
    // 1. WorkspaceFiles: FrozenSet AlternateLookup, SearchValues, and Scan Budget
    // =========================================================================

    [Fact]
    public void WorkspaceFiles_IgnoredPathLookupsAndDirectoryScan_ZeroAllocSpanChecksAndLowScanBudget()
    {
        // Correctness checks on FrozenSet + AlternateLookup<ReadOnlySpan<char>> & SearchValues<char>.
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName(".git".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName("NODE_MODULES".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName("Bin".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName("obj".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName("TestResults".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName("__pycache__".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName(".vs".AsSpan()));
        Assert.True(WorkspaceFiles.IsPrunedDirectoryName(".venv".AsSpan()));
        Assert.False(WorkspaceFiles.IsPrunedDirectoryName("src".AsSpan()));
        Assert.False(WorkspaceFiles.IsPrunedDirectoryName("binary".AsSpan()));
        Assert.False(WorkspaceFiles.IsPrunedDirectoryName(ReadOnlySpan<char>.Empty));

        Assert.True(WorkspaceFiles.ContainsPrunedDirectorySegment("repo/src/obj/Debug/file.cs".AsSpan()));
        Assert.True(WorkspaceFiles.ContainsPrunedDirectorySegment(@"repo\NODE_MODULES\pkg\index.js".AsSpan()));
        Assert.True(WorkspaceFiles.ContainsPrunedDirectorySegment(".git/config".AsSpan()));
        Assert.False(WorkspaceFiles.ContainsPrunedDirectorySegment("repo/src/Features/WorkspaceFiles.cs".AsSpan()));

        Assert.False(WorkspaceFiles.HasInvalidPathChars("src/AwA.Code.Core/WorkspaceFiles.cs".AsSpan()));
        Assert.True(WorkspaceFiles.HasInvalidPathChars("src/bad\0name.cs".AsSpan()));

        Span<char> relBuf = stackalloc char[128];
        Assert.True(WorkspaceFiles.TryFormatRelativePath(
            @"/workspace/project".AsSpan(),
            @"/workspace/project/src/Core/WorkspaceFiles.cs".AsSpan(),
            relBuf,
            out int relWritten));
        Assert.Equal("src/Core/WorkspaceFiles.cs", relBuf[..relWritten].ToString());

        Assert.True(WorkspaceFiles.TryFormatRelativePath(
            @"C:\work\proj\".AsSpan(),
            @"C:\work\proj\src\App\Main.cs".AsSpan(),
            relBuf,
            out int winWritten));
        Assert.Equal("src/App/Main.cs", relBuf[..winWritten].ToString());

        Assert.False(WorkspaceFiles.TryFormatRelativePath(
            @"/workspace/project".AsSpan(),
            @"/workspace/project-other/file.cs".AsSpan(),
            relBuf,
            out _));

        // Warmup & measure 10,000 span checks -> must be strictly 0 bytes allocated!
        _ = RunWorkspaceFilesZeroAllocLoop(iterations: 32);

        long beforeSpan = GC.GetAllocatedBytesForCurrentThread();
        int spanChecksum = RunWorkspaceFilesZeroAllocLoop(iterations: 10_000);
        long spanAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeSpan;

        Assert.True(spanChecksum > 0);
        Assert.Equal(0L, spanAllocated);
        output.WriteLine($"[WorkspaceFiles span lookups] 10,000 iterations allocated: {spanAllocated:N0} bytes");

        // Build a real directory tree with 40 source files + 8 pruned folders containing decoys.
        string[] prunedDirs = [".git", "node_modules", "bin", "obj", "TestResults", "__pycache__", ".vs", ".venv"];
        for (int i = 0; i < prunedDirs.Length; i++)
            WriteFile($"{prunedDirs[i]}/WidgetItem_{i:D2}.cs", "// pruned decoy");

        for (int i = 0; i < 40; i++)
            WriteFile($"src/mod_{i % 4}/WidgetItem_{i:D2}.cs", $"// source {i}");
        WriteFile("README.md", "# readme");

        // Warmup filesystem scan
        var warmChildren = WorkspaceFiles.Children(tempRoot.FullName);
        var warmFound = WorkspaceFiles.Find(tempRoot.FullName, "WidgetItem", CancellationToken.None);
        Assert.Equal(40, warmFound.Length);
        Assert.True(warmChildren.Length >= 10);

        // Verify directory-before-file sorting in Children() and exact pruning in Find().
        int lastDirIdx = Array.FindLastIndex(warmChildren, static e => e.IsDirectory);
        int firstFileIdx = Array.FindIndex(warmChildren, static e => !e.IsDirectory);
        Assert.True(lastDirIdx >= 0 && firstFileIdx > lastDirIdx);
        Assert.All(warmFound, e => Assert.False(WorkspaceFiles.ContainsPrunedDirectorySegment(
            Path.GetRelativePath(tempRoot.FullName, e.Path).AsSpan())));

        long beforeChildren = GC.GetAllocatedBytesForCurrentThread();
        var children = WorkspaceFiles.Children(tempRoot.FullName);
        long allocChildren = GC.GetAllocatedBytesForCurrentThread() - beforeChildren;

        long beforeFind = GC.GetAllocatedBytesForCurrentThread();
        var found = WorkspaceFiles.Find(tempRoot.FullName, "WidgetItem", CancellationToken.None);
        long allocFind = GC.GetAllocatedBytesForCurrentThread() - beforeFind;

        output.WriteLine($"[WorkspaceFiles.Children ({children.Length} entries)] Allocated: {allocChildren:N0} bytes");
        output.WriteLine($"[WorkspaceFiles.Find ({found.Length} matches, 8 pruned dirs)] Allocated: {allocFind:N0} bytes");

        Assert.Equal(40, found.Length);
        Assert.True(allocChildren < 16 * 1024, $"Expected WorkspaceFiles.Children < 16 KB, actual: {allocChildren:N0} bytes.");
        Assert.True(allocFind < 64 * 1024, $"Expected WorkspaceFiles.Find across 40 matches < 64 KB, actual: {allocFind:N0} bytes.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWorkspaceFilesZeroAllocLoop(int iterations)
    {
        ReadOnlySpan<char> root = "/workspace/repo";
        ReadOnlySpan<char> full = "/workspace/repo/src/Core/WorkspaceFiles.cs";
        ReadOnlySpan<char> prunedPath = "src/sub/node_modules/pkg/index.js";
        ReadOnlySpan<char> cleanPath = "src/AwA.Code.Core/WorkspaceFiles.cs";
        Span<char> dest = stackalloc char[64];

        int acc = 0;
        for (int i = 0; i < iterations; i++)
        {
            if (WorkspaceFiles.IsPrunedDirectoryName("NODE_MODULES")) acc++;
            if (!WorkspaceFiles.IsPrunedDirectoryName("Features")) acc++;
            if (WorkspaceFiles.ContainsPrunedDirectorySegment(prunedPath)) acc++;
            if (!WorkspaceFiles.ContainsPrunedDirectorySegment(cleanPath)) acc++;
            if (!WorkspaceFiles.HasInvalidPathChars(cleanPath)) acc++;
            if (WorkspaceFiles.TryFormatRelativePath(root, full, dest, out int written)) acc += written;
            acc += WorkspaceFiles.GetFileNameSpan(full).Length;
        }
        return acc;
    }

    // =========================================================================
    // 2. EditorHoverAndNavigationProviders: Zero-Alloc BuiltInQuickHints & 1,000-Line C# Scan
    // =========================================================================

    [Fact]
    public void EditorHoverAndNavigationProviders_BuiltInQuickHintsSpanLookup_IsZeroAllocation()
    {
        // Verify correctness across C#, TS, and Python built-ins.
        Assert.True(WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(
            "public async ValueTask<int> ExecuteAsync(CancellationToken ct)".AsSpan(),
            column: 10,
            out var asyncHint,
            out int asyncStart,
            out int asyncEnd));
        Assert.Equal("keyword async", asyncHint.Signature);
        Assert.Equal(8, asyncStart);
        Assert.Equal(13, asyncEnd);

        Assert.True(WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(
            "public async ValueTask<int> ExecuteAsync(CancellationToken ct)".AsSpan(),
            column: 18,
            out var valueTaskHint,
            out _,
            out _));
        Assert.Contains("ValueTask", valueTaskHint.Signature, StringComparison.Ordinal);

        Assert.True(WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHint("union".AsSpan(), out var unionHint));
        Assert.Equal("keyword union", unionHint.Signature);

        Assert.False(WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHint("MyCustomDomainSymbol".AsSpan(), out _));

        // Run the complete workload before sampling so loop promotion and frozen
        // dictionary setup occur outside the zero-allocation measurement.
        const int iterations = 10_000;
        _ = RunBuiltInQuickHintsLookupLoop(iterations);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = RunBuiltInQuickHintsLookupLoop(iterations);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(checksum > 0);
        Assert.Equal(0L, allocated);
        output.WriteLine($"[BuiltInQuickHints FrozenDictionary AlternateLookup] 10,000 hover lookups allocated: {allocated:N0} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunBuiltInQuickHintsLookupLoop(int iterations)
    {
        ReadOnlySpan<char> csLine = "public async ValueTask<int> RunAsync(CancellationToken token) => await Task.FromResult(0);";
        ReadOnlySpan<char> tsLine = "export async function loadData(): Promise<void> { const x = 1; }";
        ReadOnlySpan<char> pyLine = "def compute_total(value): return None";

        int acc = 0;
        for (int i = 0; i < iterations; i++)
        {
            if (WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(csLine, 10, out var h1, out _, out _))
                acc += h1.Signature.Length;
            if (WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(csLine, 16, out var h2, out _, out _))
                acc += h2.Signature.Length;
            if (WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(csLine, 42, out var h3, out _, out _))
                acc += h3.Signature.Length;
            if (WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(tsLine, 38, out var h4, out _, out _))
                acc += h4.Signature.Length;
            if (WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHintAtColumn(pyLine, 35, out var h5, out _, out _))
                acc += h5.Signature.Length;
            if (!WorkspaceSymbolNavigationAnalyzer.TryLookupBuiltInQuickHint("NonExistentHoverToken", out _))
                acc++;
        }
        return acc;
    }

    [Fact]
    public void EditorHoverAndNavigationProviders_ThousandLineCSharpDeclarationScan_ParityAndLowAllocationBudget()
    {
        var sb = new StringBuilder(64 * 1024);
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("namespace AwA.PerfBench;");
        sb.AppendLine();
        sb.AppendLine("/*");
        sb.AppendLine(" * Block comment decoy: public class TelemetryPipeline { public int ProcessTelemetryBatchAsync() => 0; }");
        sb.AppendLine(" */");
        sb.AppendLine("/// <summary>High-throughput telemetry batch processor.</summary>");
        sb.AppendLine("public sealed class TelemetryPipeline");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>Processes a single telemetry batch asynchronously.</summary>");
        sb.AppendLine("    /// <param name=\"channel\">Logical telemetry channel name.</param>");
        sb.AppendLine("    /// <returns>Number of accepted records.</returns>");
        sb.AppendLine("    public async ValueTask<int> ProcessTelemetryBatchAsync(string channel, CancellationToken batchToken)");
        sb.AppendLine("    {");
        sb.AppendLine("        // Decoy comment: var ProcessTelemetryBatchAsync = 0;");
        sb.AppendLine("        var activePipeline = this;");
        sb.AppendLine("        object payload = activePipeline;");
        sb.AppendLine("        if (payload is not TelemetryPipeline matchedPipeline)");
        sb.AppendLine("            return 0;");
        sb.AppendLine("        if (!int.TryParse(channel, out int parsedCount))");
        sb.AppendLine("            parsedCount = 1;");
        sb.AppendLine("        await Task.Yield();");
        sb.AppendLine("        return matchedPipeline.GetHashCode() + parsedCount + batchToken.GetHashCode();");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Pad to >1,000 lines with realistic C# methods, comments, strings, and call sites.
        for (int i = 0; i < 245; i++)
        {
            sb.AppendLine($"    // Helper batch step {i}: calls ProcessTelemetryBatchAsync on TelemetryPipeline");
            sb.AppendLine($"    public async ValueTask<int> Step{i:D3}Async(TelemetryPipeline pipe, CancellationToken ct)");
            sb.AppendLine("    {");
            sb.AppendLine($"        string tag = \"TelemetryPipeline/ProcessTelemetryBatchAsync/{i}\"; // inline comment");
            sb.AppendLine("        return await pipe.ProcessTelemetryBatchAsync(tag, ct);");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");

        string largeSource = sb.ToString();
        int lineCount = largeSource.AsSpan().Count('\n');
        Assert.True(lineCount >= 1000, $"Expected >= 1,000 lines, got {lineCount}");

        var docUri = new Uri("file:///virtual/bench/TelemetryPipeline.cs");

        // Verify exact declaration & hover parity across type, method + XML doc, local var, pattern var, out var, param, and built-in keyword.
        var typeDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "TelemetryPipeline", "csharp");
        var typeDecl = Assert.Single(typeDecls);
        Assert.Equal(WorkspaceSymbolNavigationAnalyzer.SymbolDeclCategory.Type, typeDecl.Category);
        Assert.Equal(11, typeDecl.LineNumber);
        Assert.Contains("High-throughput telemetry batch processor.", typeDecl.DocumentationMarkdown);

        var methodDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "ProcessTelemetryBatchAsync", "csharp");
        var methodDecl = Assert.Single(methodDecls);
        Assert.Equal(WorkspaceSymbolNavigationAnalyzer.SymbolDeclCategory.Member, methodDecl.Category);
        Assert.Equal(16, methodDecl.LineNumber);
        Assert.Contains("Processes a single telemetry batch asynchronously.", methodDecl.DocumentationMarkdown);
        Assert.Contains("`channel`", methodDecl.DocumentationMarkdown);

        var patternDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "matchedPipeline", "csharp");
        var patternDecl = Assert.Single(patternDecls);
        Assert.Equal("TelemetryPipeline matchedPipeline", patternDecl.Signature);

        var outDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "parsedCount", "csharp");
        Assert.Contains(outDecls, static d => d.Signature == "out int parsedCount");

        var paramDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "batchToken", "csharp");
        Assert.Contains(paramDecls, static d => d.Signature == "(parameter) CancellationToken batchToken");

        var asyncHover = WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
            "async",
            new EditorTextRange(16, 12, 16, 17),
            largeSource,
            docUri,
            "csharp",
            workspaceRoot: null,
            openDocs: null,
            CancellationToken.None);
        Assert.NotNull(asyncHover);
        Assert.Contains("keyword async", asyncHover!.Markdown, StringComparison.Ordinal);

        // Warmup JIT before measuring allocations on the 1,000+ line file.
        _ = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "ProcessTelemetryBatchAsync", "csharp");
        _ = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "async", "csharp");
        _ = WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
            "ProcessTelemetryBatchAsync",
            new EditorTextRange(16, 33, 16, 59),
            largeSource,
            docUri,
            "csharp",
            workspaceRoot: null,
            openDocs: null,
            CancellationToken.None);

        long beforeMethodScan = GC.GetAllocatedBytesForCurrentThread();
        var benchMethodDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "ProcessTelemetryBatchAsync", "csharp");
        long allocMethodScan = GC.GetAllocatedBytesForCurrentThread() - beforeMethodScan;

        long beforeKeywordScan = GC.GetAllocatedBytesForCurrentThread();
        var benchKeywordDecls = WorkspaceSymbolNavigationAnalyzer.ScanDocumentDeclarationsForSymbol(docUri, largeSource, "async", "csharp");
        long allocKeywordScan = GC.GetAllocatedBytesForCurrentThread() - beforeKeywordScan;

        long beforeHover = GC.GetAllocatedBytesForCurrentThread();
        var benchHover = WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
            "ProcessTelemetryBatchAsync",
            new EditorTextRange(16, 33, 16, 59),
            largeSource,
            docUri,
            "csharp",
            workspaceRoot: null,
            openDocs: null,
            CancellationToken.None);
        long allocHover = GC.GetAllocatedBytesForCurrentThread() - beforeHover;

        output.WriteLine($"[1,000+ line C# scan: ProcessTelemetryBatchAsync] Allocated: {allocMethodScan:N0} bytes");
        output.WriteLine($"[1,000+ line C# scan: 'async' (246 occurrences, 0 decls)] Allocated: {allocKeywordScan:N0} bytes");
        output.WriteLine($"[1,000+ line C# BuildLocalHover: ProcessTelemetryBatchAsync] Allocated: {allocHover:N0} bytes");

        Assert.Single(benchMethodDecls);
        Assert.Empty(benchKeywordDecls);
        Assert.NotNull(benchHover);

        // Previously SplitLines + 1,000 StringBuilders + TokenizeHeaderWords allocated > 250 KB per scan!
        // With zero-SplitLines span scanning + stackalloc token ranges + FrozenSet AlternateLookup:
        Assert.True(allocMethodScan < 12 * 1024, $"Expected 1,000-line declaration scan < 12 KB, actual: {allocMethodScan:N0} bytes.");
        Assert.Equal(0L, allocKeywordScan);
        Assert.True(allocHover < 16 * 1024, $"Expected 1,000-line BuildLocalHover < 16 KB, actual: {allocHover:N0} bytes.");
    }

    // =========================================================================
    // 3. ProblemsPanel: Single-Pass Diagnostic Aggregation on 500 Diagnostics
    // =========================================================================

    [Fact]
    public void ProblemsPanel_SinglePassAggregation_500Diagnostics_ParityAndAllocationBudget()
    {
        const int fileCount = 25;
        const int perFile = 20;
        const int totalDiagnostics = fileCount * perFile;

        var store = new WorkspaceDiagnosticStore();
        List<WorkspaceDiagnosticItem> allItems = [with(capacity: totalDiagnostics)];
        var fileUris = new Uri[fileCount];

        // Deliberately insert in reverse file & reverse line order to verify deterministic sorting parity.
        for (int f = fileCount - 1; f >= 0; f--)
        {
            var path = Path.Combine(tempRoot.FullName, $"src/Mod{f % 5:D2}/File_{f:D2}.cs");
            var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));
            var uriKey = WorkspaceDiagnosticStore.NormalizeUriKey(uri);
            fileUris[f] = uri;

            var entries = new WorkspaceDiagnosticEntry[perFile];
            for (int d = perFile - 1; d >= 0; d--)
            {
                var sev = (d % 4) switch
                {
                    0 => WorkspaceDiagnosticSeverity.Error,
                    1 => WorkspaceDiagnosticSeverity.Warning,
                    2 => WorkspaceDiagnosticSeverity.Information,
                    _ => WorkspaceDiagnosticSeverity.Hint,
                };
                string code = sev switch
                {
                    WorkspaceDiagnosticSeverity.Error => "CS0103",
                    WorkspaceDiagnosticSeverity.Warning => "CS0168",
                    WorkspaceDiagnosticSeverity.Information => "IDE0051",
                    _ => "IDE0410",
                };
                string msg = sev == WorkspaceDiagnosticSeverity.Error
                    ? $"The name 'missingSymbol_{d}' does not exist in context"
                    : $"Diagnostic message #{d} for file {f}";

                entries[d] = new WorkspaceDiagnosticEntry(d * 3 + 1, (d % 10) + 1, d * 3 + 1, (d % 10) + 8, sev, msg, "CS", code);
                allItems.Add(new WorkspaceDiagnosticItem(
                    DocumentUri: uri,
                    CanonicalUriKey: uriKey,
                    ProviderId: "csharp-ls",
                    SessionGeneration: 1,
                    DocumentVersion: 1,
                    IsVersionVerified: true,
                    StartLineNumber: entries[d].StartLineNumber,
                    StartColumn: entries[d].StartColumn,
                    EndLineNumber: entries[d].EndLineNumber,
                    EndColumn: entries[d].EndColumn,
                    Severity: sev,
                    Message: msg,
                    Source: "CS",
                    Code: code));
            }

            store.Publish("csharp-ls", 1, uri, 1, entries);
        }

        // 1. Verify 100% parity against WorkspaceDiagnosticStore.GetSnapshot across multiple filters.
        WorkspaceDiagnosticFilter[] filters =
        [
            new(),
            new(SearchText: "cs0168"),
            new(SearchText: "  MISSINGsymbol_4  ", IncludeWarnings: false, IncludeInformation: false, IncludeHints: false),
            new(IncludeErrors: true, IncludeWarnings: true, IncludeInformation: false, IncludeHints: false),
            new(CurrentFileOnlyUri: fileUris[7]),
            new(SearchText: "IDE0410", CurrentFileOnlyUri: fileUris[12]),
        ];

        for (int i = 0; i < filters.Length; i++)
        {
            var expected = store.GetSnapshot(filters[i]);
            var actual = ProblemsPanel.AggregateDiagnostics(allItems, filters[i], revision: expected.Revision);

            Assert.Equal(expected.TotalCounts, actual.TotalCounts);
            Assert.Equal(expected.FilteredCounts, actual.FilteredCounts);
            Assert.Equal(expected.FileGroups.Count, actual.FileGroups.Count);
            Assert.Equal(expected.FlatItems.Count, actual.FlatItems.Count);
            for (int g = 0; g < expected.FileGroups.Count; g++)
            {
                Assert.Equal(expected.FileGroups[g].CanonicalUriKey, actual.FileGroups[g].CanonicalUriKey);
                Assert.Equal(expected.FileGroups[g].Counts, actual.FileGroups[g].Counts);
                Assert.Equal(expected.FileGroups[g].Items.Count, actual.FileGroups[g].Items.Count);
            }
            for (int k = 0; k < expected.FlatItems.Count; k++)
                Assert.Equal(expected.FlatItems[k], actual.FlatItems[k]);
        }

        // Verify zero-alloc helpers on ProblemsPanel.
        Assert.Equal("error", ProblemsPanel.GetSeverityAttributeValue(WorkspaceDiagnosticSeverity.Error));
        Assert.Equal("warning", ProblemsPanel.GetSeverityAttributeValue(WorkspaceDiagnosticSeverity.Warning));
        Assert.Equal("information", ProblemsPanel.GetSeverityAttributeValue(WorkspaceDiagnosticSeverity.Information));
        Assert.Equal("hint", ProblemsPanel.GetSeverityAttributeValue(WorkspaceDiagnosticSeverity.Hint));
        Assert.Equal("CS(IDE0410)", ProblemsPanel.FormatSourceAndCode(allItems[0]));
        Assert.Equal("CS(CS0103)", ProblemsPanel.FormatSourceAndCode(allItems[3]));

        // 2. Measure allocation budgets on 500 diagnostics!
        var searchFilter = new WorkspaceDiagnosticFilter(SearchText: "cs0168");
        var activeFileFilter = new WorkspaceDiagnosticFilter(CurrentFileOnlyUri: fileUris[7]);

        // Warmup JIT
        _ = ProblemsPanel.AggregateDiagnostics(allItems, filter: null);
        _ = ProblemsPanel.AggregateDiagnostics(allItems, searchFilter);
        _ = ProblemsPanel.AggregateDiagnostics(allItems, activeFileFilter);
        _ = RunZeroAllocSearchSpanLoop(allItems, "cs0168".AsSpan());

        long beforeUnfiltered = GC.GetAllocatedBytesForCurrentThread();
        var snapAll = ProblemsPanel.AggregateDiagnostics(allItems, filter: null);
        long allocUnfiltered = GC.GetAllocatedBytesForCurrentThread() - beforeUnfiltered;

        long beforeFiltered = GC.GetAllocatedBytesForCurrentThread();
        var snapSearch = ProblemsPanel.AggregateDiagnostics(allItems, searchFilter);
        long allocFiltered = GC.GetAllocatedBytesForCurrentThread() - beforeFiltered;

        long beforeSearchSpan = GC.GetAllocatedBytesForCurrentThread();
        int searchHits = RunZeroAllocSearchSpanLoop(allItems, "cs0168".AsSpan());
        long allocSearchSpan = GC.GetAllocatedBytesForCurrentThread() - beforeSearchSpan;

        output.WriteLine($"[ProblemsPanel 500 diagnostics unfiltered] Allocated: {allocUnfiltered:N0} bytes ({snapAll.FileGroups.Count} groups, {snapAll.FlatItems.Count} items)");
        output.WriteLine($"[ProblemsPanel 500 diagnostics search 'cs0168'] Allocated: {allocFiltered:N0} bytes ({snapSearch.FlatItems.Count} matches)");
        output.WriteLine($"[ProblemsPanel MatchesSearchSpan x500] Allocated: {allocSearchSpan:N0} bytes ({searchHits} hits)");

        Assert.Equal(500, snapAll.FlatItems.Count);
        Assert.Equal(25, snapAll.FileGroups.Count);
        Assert.Equal(125, snapSearch.FlatItems.Count);
        Assert.Equal(125, searchHits);
        Assert.Equal(0L, allocSearchSpan);
        Assert.True(allocUnfiltered < 32 * 1024, $"Expected 500-diagnostic single-pass aggregation < 32 KB, actual: {allocUnfiltered:N0} bytes.");
        Assert.True(allocFiltered < 20 * 1024, $"Expected 500-diagnostic filtered aggregation < 20 KB, actual: {allocFiltered:N0} bytes.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunZeroAllocSearchSpanLoop(List<WorkspaceDiagnosticItem> items, ReadOnlySpan<char> query)
    {
        int hits = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (ProblemsPanel.MatchesSearchSpan(items[i], query))
                hits++;
        }
        return hits;
    }

    // =========================================================================
    // 4. Non-Boxing C# 15 [Union] readonly struct : IUnion (0 Bytes Boxing!)
    // =========================================================================

    [Fact]
    public void NonBoxingUnions_SashInteractionAndDeclarationMatch_AreExhaustiveAndZeroBytesBoxing()
    {
        // A. Workbench.SashInteractionOutcome correctness & IUnion contract.
        var startDrag = Workbench.EvaluateSashPointerDown(
            "s1",
            SplitAxis.Horizontal,
            PointerButtons.Left,
            pointerId: 7,
            timestamp: TimeSpan.FromMilliseconds(100),
            position: new AwAUI.Point(400, 200),
            hasPreviousClick: false,
            previousSplitId: null,
            previousTimestamp: default,
            previousPosition: default);
        Assert.True(startDrag is Workbench.SashStartDragAction { SplitId: "s1", PointerId: 7, Axis: SplitAxis.Horizontal });
        Assert.True(startDrag.HasValue);
        Assert.True(startDrag.TryGetValue(out Workbench.SashStartDragAction startVal) && startVal.PointerId == 7);
        Assert.False(startDrag.TryGetValue(out Workbench.SashResizeAction _));

        var doubleClick = Workbench.EvaluateSashPointerDown(
            "s1",
            SplitAxis.Horizontal,
            PointerButtons.Left,
            pointerId: 8,
            timestamp: TimeSpan.FromMilliseconds(280),
            position: new AwAUI.Point(402, 201),
            hasPreviousClick: true,
            previousSplitId: "s1",
            previousTimestamp: TimeSpan.FromMilliseconds(100),
            previousPosition: new AwAUI.Point(400, 200));
        Assert.True(doubleClick is Workbench.SashEqualizeAction { SplitId: "s1" });

        var rightClick = Workbench.EvaluateSashPointerDown(
            "s1",
            SplitAxis.Horizontal,
            PointerButtons.Right,
            pointerId: 9,
            timestamp: TimeSpan.FromMilliseconds(500),
            position: new AwAUI.Point(400, 200),
            hasPreviousClick: false,
            previousSplitId: null,
            previousTimestamp: default,
            previousPosition: default);
        Assert.True(rightClick is null);
        Assert.False(rightClick.HasValue);

        var dragStep = Workbench.EvaluateSashDragMove("s1", SplitAxis.Horizontal, containerStart: 0, containerSpan: 1004, pointerCoord: 602, sashThickness: 4);
        Assert.True(dragStep is Workbench.SashResizeAction resizeAction && Math.Abs(resizeAction.DesiredShare - 0.6) < 0.001);

        var clampedHigh = Workbench.EvaluateSashDragMove("s1", SplitAxis.Horizontal, containerStart: 0, containerSpan: 1000, pointerCoord: 9999, sashThickness: 4);
        Assert.True(clampedHigh is Workbench.SashResizeAction { DesiredShare: 0.99 });

        var keyEq = Workbench.EvaluateSashKeyDown("s1", SplitAxis.Horizontal, PhysicalKey.Enter, 0.35);
        Assert.True(keyEq is Workbench.SashEqualizeAction { SplitId: "s1" });

        IUnion boxedSash = dragStep;
        Assert.IsType<Workbench.SashResizeAction>(boxedSash.Value);
        IUnion boxedEmptySash = rightClick;
        Assert.Null(boxedEmptySash.Value);

        // B. WorkspaceSymbolNavigationAnalyzer.DeclarationMatchOutcome correctness & IUnion contract.
        var typeLine = "public sealed class SampleEngine : IDisposable".AsSpan();
        var typeMatch = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(typeLine, typeLine, "SampleEngine".AsSpan(), typesOnly: false);
        Assert.True(typeMatch is WorkspaceSymbolNavigationAnalyzer.TypeDeclarationMatch { StartColumn: 21, EndColumn: 33 });
        Assert.True(typeMatch.HasValue);

        var memberLine = "public int ComputeScore(int seed) => seed * 2;".AsSpan();
        var memberMatch = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(memberLine, memberLine, "ComputeScore".AsSpan(), typesOnly: false);
        Assert.True(memberMatch is WorkspaceSymbolNavigationAnalyzer.MemberDeclarationMatch { StartColumn: 12, EndColumn: 24 });

        var varLine = "var localCount = 42;".AsSpan();
        var varMatch = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(varLine, varLine, "localCount".AsSpan(), typesOnly: false);
        Assert.True(varMatch is WorkspaceSymbolNavigationAnalyzer.ScopedVariableMatch { StartColumn: 5, EndColumn: 15, ExplicitSignature: null });

        var noMatchLine = "return ComputeScore(seed);".AsSpan();
        var noMatch = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(noMatchLine, noMatchLine, "ComputeScore".AsSpan(), typesOnly: false);
        Assert.True(noMatch is null);
        Assert.False(noMatch.HasValue);

        IUnion boxedDecl = memberMatch;
        Assert.IsType<WorkspaceSymbolNavigationAnalyzer.MemberDeclarationMatch>(boxedDecl.Value);
        IUnion boxedNoMatch = noMatch;
        Assert.Null(boxedNoMatch.Value);

        // C. Warmup + 10,000-iteration zero-boxing allocation assertion on BOTH unions!
        _ = RunZeroBoxingUnionsLoop(iterations: 32);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = RunZeroBoxingUnionsLoop(iterations: 10_000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(checksum > 0);
        Assert.Equal(0L, allocated);
        output.WriteLine($"[Non-boxing C# 15 Unions (SashInteractionOutcome + DeclarationMatchOutcome)] 10,000 iterations allocated: {allocated:N0} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunZeroBoxingUnionsLoop(int iterations)
    {
        ReadOnlySpan<char> typeLine = "public sealed class SampleEngine : IDisposable";
        ReadOnlySpan<char> memberLine = "public int ComputeScore(int seed) => seed * 2;";
        ReadOnlySpan<char> varLine = "var localCount = 42;";
        ReadOnlySpan<char> noMatchLine = "return ComputeScore(seed);";

        int acc = 0;
        for (int i = 0; i < iterations; i++)
        {
            var u1 = Workbench.EvaluateSashDragMove("s1", SplitAxis.Horizontal, 0, 1004, 502 + (i & 15), 4);
            var u2 = Workbench.EvaluateSashKeyDown("s1", SplitAxis.Horizontal, PhysicalKey.Enter, 0.4);
            var u3 = Workbench.EvaluateSashPointerDown(
                "s1", SplitAxis.Horizontal, PointerButtons.Left, 1, TimeSpan.FromMilliseconds(10),
                new AwAUI.Point(100, 100), false, null, default, default);
            var u4 = Workbench.EvaluateSashDragMove("s1", SplitAxis.Horizontal, 0, 2, 1, 4);

            acc += ClassifySashOutcome(u1);
            acc += ClassifySashOutcome(u2);
            acc += ClassifySashOutcome(u3);
            acc += ClassifySashOutcome(u4);

            var d1 = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(typeLine, typeLine, "SampleEngine", typesOnly: false);
            var d2 = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(memberLine, memberLine, "ComputeScore", typesOnly: false);
            var d3 = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(varLine, varLine, "localCount", typesOnly: false);
            var d4 = WorkspaceSymbolNavigationAnalyzer.MatchCSharpDeclaration(noMatchLine, noMatchLine, "ComputeScore", typesOnly: false);

            acc += ClassifyDeclarationOutcome(d1);
            acc += ClassifyDeclarationOutcome(d2);
            acc += ClassifyDeclarationOutcome(d3);
            acc += ClassifyDeclarationOutcome(d4);
        }
        return acc;
    }

    // Exhaustive C# 15 union switches with `null =>` (NO `_ =>` wildcard!).
    private static int ClassifySashOutcome(Workbench.SashInteractionOutcome outcome) => outcome switch
    {
        Workbench.SashEqualizeAction eq => eq.SplitId.Length,
        Workbench.SashResizeAction resize => (int)(resize.DesiredShare * 100.0),
        Workbench.SashStartDragAction start => (int)start.PointerId,
        null => 0,
    };

    private static int ClassifyDeclarationOutcome(WorkspaceSymbolNavigationAnalyzer.DeclarationMatchOutcome outcome) => outcome switch
    {
        WorkspaceSymbolNavigationAnalyzer.TypeDeclarationMatch t => t.EndColumn - t.StartColumn,
        WorkspaceSymbolNavigationAnalyzer.MemberDeclarationMatch m => m.EndColumn - m.StartColumn,
        WorkspaceSymbolNavigationAnalyzer.ScopedVariableMatch v => v.EndColumn - v.StartColumn,
        null => 0,
    };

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
