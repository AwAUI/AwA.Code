using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave28DesktopPerfAndMemoryTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave28-perf-");

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    // -------------------------------------------------------------------------
    // 1. ImagePreviewView: 0 SVG parses in ctor, stable PropsEqual across fresh
    //    delegates, OnUnmount state reset, and hidden bitmap trimming.
    // -------------------------------------------------------------------------

    [Fact]
    public Task ImagePreviewView_LazySvgParse_StablePropsEqual_OnUnmountReset_AndHiddenBitmapTrim() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, wsDir) = CreateWorkspace("img-preview");
            var previewOwner = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = Path.Combine(tempRoot.FullName, "image-preview-profile"),
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            const string svgXml = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32\" height=\"32\"><rect width=\"32\" height=\"32\" fill=\"#0078d4\"/></svg>";
            var svgPath = WriteFile(wsDir, "icon.svg", svgXml);
            var pngPath = Path.Combine(wsDir, "pixel.png");
            File.WriteAllBytes(pngPath, MinimalPngBytes);

            var svgDesc = new ImagePreviewDescriptor(
                FilePath: svgPath,
                FileName: "icon.svg",
                ByteLength: svgXml.Length,
                FormatLabel: "SVG",
                IsSvg: true,
                SvgSourceText: svgXml);

            long parsesBefore = ImagePreviewView.SvgParseCountForTesting;
            int actionCallsA = 0;
            int actionCallsB = 0;

            // Constructor MUST perform 0 SVG parses!
            var view1 = new ImagePreviewView(
                previewOwner,
                svgDesc,
                isDarkTheme: true,
                onOpenSvgSource: () => actionCallsA++,
                onRevealInOs: () => actionCallsA++,
                onOpenInSystem: () => actionCallsA++);
            var view2 = new ImagePreviewView(
                previewOwner,
                svgDesc,
                isDarkTheme: true,
                onOpenSvgSource: () => actionCallsB++,
                onRevealInOs: () => actionCallsB++,
                onOpenInSystem: () => actionCallsB++);

            Assert.Equal(parsesBefore, ImagePreviewView.SvgParseCountForTesting);
            Assert.IsType<ImagePreviewLoadingState>(view1.CurrentLoadStateForTesting.Value);

            // PropsEqual MUST return true across fresh delegate closures!
            Assert.True(view1.CheckPropsEqualForTesting(view2));

            // BinaryFilePlaceholderView PropsEqual MUST also ignore delegate identity!
            var binDesc = new BinaryPlaceholderDescriptor(pngPath, "pixel.png", MinimalPngBytes.Length, "binary");
            var bin1 = new BinaryFilePlaceholderView(previewOwner, binDesc, isDarkTheme: true, onOpenInSystem: () => actionCallsA++, onRevealInOs: () => actionCallsA++);
            var bin2 = new BinaryFilePlaceholderView(previewOwner, binDesc, isDarkTheme: true, onOpenInSystem: () => actionCallsB++, onRevealInOs: () => actionCallsB++);
            Assert.True(bin1.CheckPropsEqualForTesting(bin2));

            // Mounting SVG parses lazily ONCE.
            using (var svgHost = new ArcTestHost(800, 600))
            {
                svgHost.Mount(view1);
                await ui.WaitUntilAsync(svgHost, () => svgHost.FindAllBySlot("image-preview-svg").Count == 1);
                Assert.Equal(parsesBefore + 1, ImagePreviewView.SvgParseCountForTesting);
                Assert.IsType<SvgPreviewPayload>(view1.CurrentLoadStateForTesting.Value);
            }

            // OnUnmount MUST reset loadState back to ImagePreviewLoadingState.
            Assert.IsType<ImagePreviewLoadingState>(view1.CurrentLoadStateForTesting.Value);

            // Raster PNG decodes on mount, TrimHiddenBitmap disposes owned bitmap & resets loadState cleanly.
            var pngDesc = new ImagePreviewDescriptor(
                FilePath: pngPath,
                FileName: "pixel.png",
                ByteLength: MinimalPngBytes.Length,
                FormatLabel: "PNG",
                IsSvg: false,
                SvgSourceText: null);
            var pngView = new ImagePreviewView(previewOwner, pngDesc, isDarkTheme: true);

            using (var pngHost = new ArcTestHost(800, 600))
            {
                pngHost.Mount(pngView);
                await ui.WaitUntilAsync(pngHost, () => pngView.HasOwnedBitmap && pngHost.FindAllBySlot("image-preview-raster").Count == 1);

                pngView.TrimHiddenBitmap();
                pngHost.Frame();
                Assert.False(pngView.HasOwnedBitmap);
                Assert.IsType<ImagePreviewLoadingState>(pngView.CurrentLoadStateForTesting.Value);

                // Re-showing reloads cleanly!
                pngView.ReloadIfTrimmedOnUi();
                await ui.WaitUntilAsync(pngHost, () => pngView.HasOwnedBitmap && pngHost.FindAllBySlot("image-preview-raster").Count == 1);
            }

            // Unmounting disposes owned bitmap & resets loadState so no disposed ImageSource lingers.
            Assert.False(pngView.HasOwnedBitmap);
            Assert.IsType<ImagePreviewLoadingState>(pngView.CurrentLoadStateForTesting.Value);
        });

    // -------------------------------------------------------------------------
    // 2. ExtensionOutputLineRingBuffer bounds + Clear releases array +
    //    ExtensionOutputChannelSnapshot lazy Content + virtualized OutputPanel.
    // -------------------------------------------------------------------------

    [Fact]
    public void ExtensionOutputRingBuffer_EnforcesLineAndCharBounds_AndClearReleasesBackingArray()
    {
        var ring = new ExtensionOutputLineRingBuffer();

        // Append 12,500 lines -> capped strictly at 10,000 lines.
        var sb = new StringBuilder();
        for (int i = 0; i < 12_500; i++)
            sb.Append("line-").Append(i.ToString(CultureInfo.InvariantCulture)).Append('\n');
        ring.Append(sb.ToString());

        Assert.True(ring.Count <= ExtensionOutputLineRingBuffer.DefaultMaxLines);
        Assert.True(ring.TotalChars <= ExtensionOutputLineRingBuffer.DefaultMaxChars);
        var lines = ring.SnapshotLines();
        Assert.Equal(ring.Count, lines.Length);
        Assert.DoesNotContain(lines, static l => l == "line-0");
        Assert.Contains(lines, static l => l == "line-12499");

        // Snapshot exposes Lines directly and lazily materializes Content.
        var snap = new ExtensionOutputChannelSnapshot("ch-1", "Ext Channel", lines, 2, DateTimeOffset.UtcNow);
        Assert.Same(lines, snap.Lines);
        Assert.Same(lines, snap.GetLines());
        Assert.Contains("line-12499", snap.Content, StringComparison.Ordinal);

        // Enforce 1 MiB char cap when lines are wide.
        var wideLine = new string('X', 2048) + "\n";
        for (int i = 0; i < 800; i++)
            ring.Append(wideLine);
        Assert.True(ring.TotalChars <= ExtensionOutputLineRingBuffer.DefaultMaxChars);

        // Clear immediately releases the backing array and resets counts to 0.
        ring.Clear();
        Assert.Equal(0, ring.Count);
        Assert.Equal(0, ring.Capacity);
        Assert.Equal(0, ring.TotalChars);
        Assert.Empty(ring.SnapshotLines());
    }

    [Fact]
    public Task OutputPanel_VirtualizesLargeChannelOutputs_KeepingDomNodeCountBounded() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("output-virt");
            var filePath = WriteFile(wsDir, "app.cs", "class App {}\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateWorkbench(filePath, profileDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenBottomPanelTab(Workbench.OutputBottomPanelTabId);
            shell.SelectOutputChannel(Workbench.WorkbenchOutputChannel);
            shell.ClearOutputChannel(Workbench.WorkbenchOutputChannel);

            for (int i = 0; i < 400; i++)
                shell.AppendOutputLine(Workbench.WorkbenchOutputChannel, $"build-step-{i}");

            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("output-panel").FirstOrDefault()?.GetAttribute("data-virtualized") == "true");

            var panelEl = Assert.Single(host.FindAllBySlot("output-panel"));
            Assert.Equal("400", panelEl.GetAttribute("data-line-count"));
            var renderedLines = host.FindAllBySlot("output-line");
            Assert.InRange(renderedLines.Count, 1, 120);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Memoized GetProblemsSnapshot() + Virtualized ProblemsPanel & SearchPanel
    // -------------------------------------------------------------------------

    [Fact]
    public Task ProblemsSnapshot_MemoizesAcrossConsecutiveCalls_AndVirtualizesProblemsAndSearchPanels() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("problems-search-virt");
            var linesBuilder = new StringBuilder();
            for (int i = 0; i < 220; i++)
                linesBuilder.Append("var wave28Token").Append(i).Append(" = \"wave28Match\";\n");
            var fileA = WriteFile(wsDir, "Big.cs", linesBuilder.ToString());
            var uriA = CanonicalUri(fileA);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateWorkbench(fileA, profileDir, initialSidebarView: "search");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Publish 220 diagnostics into DiagnosticStore.
            var diags = new List<WorkspaceDiagnosticEntry>(220);
            for (int i = 0; i < 220; i++)
            {
                diags.Add(new WorkspaceDiagnosticEntry(
                    StartLineNumber: i + 1,
                    StartColumn: 1,
                    EndLineNumber: i + 1,
                    EndColumn: 10,
                    Severity: i % 2 == 0 ? WorkspaceDiagnosticSeverity.Error : WorkspaceDiagnosticSeverity.Warning,
                    Message: $"Diagnostic message #{i}",
                    Source: "test",
                    Code: $"CS{1000 + i}"));
            }
            shell.DiagnosticStore.Publish("wave28-test", 1, uriA, 1, diags);
            await ui.DrainUiAsync(host, shell);

            // Consecutive GetProblemsSnapshot() calls with unchanged revision & filter return the EXACT same cached instance!
            var snap1 = shell.GetProblemsSnapshot();
            var snap2 = shell.GetProblemsSnapshot();
            Assert.Same(snap1, snap2);
            Assert.Equal(220, snap1.FlatItems.Count);

            // Changing filter invalidates cache and returns fresh filtered snapshot (which is itself memoized).
            shell.SetProblemsFilterText("message #199");
            await ui.DrainUiAsync(host, shell);
            var filtered1 = shell.GetProblemsSnapshot();
            var filtered2 = shell.GetProblemsSnapshot();
            Assert.NotSame(snap1, filtered1);
            Assert.Same(filtered1, filtered2);
            Assert.Single(filtered1.FlatItems);

            // Reset filter -> open Problems panel -> verify viewport virtualization keeps DOM bounded!
            shell.SetProblemsFilterText("");
            shell.OpenProblemsPanel();
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("problems-list").FirstOrDefault()?.GetAttribute("data-virtualized") == "true");

            var problemsList = Assert.Single(host.FindAllBySlot("problems-list"));
            Assert.Equal("221", problemsList.GetAttribute("data-total-rows")); // 1 file group + 220 items
            var renderedProblemRows = host.FindAllBySlot("problem-row");
            Assert.InRange(renderedProblemRows.Count, 1, 120);

            // Flat view also virtualizes cleanly.
            shell.SetProblemsFlatView(true);
            await ui.DrainUiAsync(host, shell);
            var flatList = Assert.Single(host.FindAllBySlot("problems-list"));
            Assert.Equal("true", flatList.GetAttribute("data-virtualized"));
            Assert.InRange(host.FindAllBySlot("problem-row").Count, 1, 120);

            // SearchPanel virtualizes > 150 matches cleanly!
            var searchResult = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("wave28Match"));
            Assert.Equal(220, searchResult.TotalMatchCount);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("search-results").FirstOrDefault()?.GetAttribute("data-virtualized") == "true");

            var searchList = Assert.Single(host.FindAllBySlot("search-results"));
            Assert.Equal("221", searchList.GetAttribute("data-total-rows")); // 1 file group + 220 matches
            Assert.InRange(host.FindAllBySlot("search-match-item").Count, 1, 120);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Lazy CaptureOpenDocuments on LSP Hover/Definition/CodeLens +
    //    WorkspaceSymbolNavigationAnalyzer.FileCache MemoryTrimCoordinator trim.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WorkspaceHoverAndCodeLens_DoNotCaptureOpenDocumentsWhenLspSucceeds_AndFileCacheTrimsViaCoordinator()
    {
        var (_, wsDir) = CreateWorkspace("lazy-providers");
        var fileA = WriteFile(wsDir, "Alpha.cs", "public sealed class Alpha\n{\n    public void Run()\n    {\n        Beta.Help();\n    }\n}\n");
        var fileB = WriteFile(wsDir, "Beta.cs", "public sealed class Beta\n{\n    public static void Help()\n    {\n    }\n}\n");
        var uriA = CanonicalUri(fileA);

        using var doc = new EditorDocument(uriA, File.ReadAllText(fileA), "csharp");

        int captureCount = 0;
        var lspHost = new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
            CaptureOpenDocuments = () =>
            {
                Interlocked.Increment(ref captureCount);
                return new Dictionary<string, (Uri, string)>(StringComparer.Ordinal);
            },
            RequestLspHoverAsync = (_, _, _, _) => Task.FromResult<LanguageClientHover?>(
                new LanguageClientHover(["```csharp\nvoid Beta.Help()\n```"], 5, 14, 5, 18)),
            RequestLspDefinitionAsync = (_, _, _, _) => Task.FromResult<IReadOnlyList<LanguageClientLocation>>(
                [new LanguageClientLocation(CanonicalUri(fileB), 3, 24, 3, 28)]),
        };

        var hoverProvider = new WorkspaceHoverProvider(lspHost);
        var hover = await hoverProvider.ProvideHoverAsync(doc, new TextPosition(5, 15));
        Assert.NotNull(hover);
        Assert.True(hover!.IsFromLsp);
        Assert.Equal(0, Volatile.Read(ref captureCount));

        var defProvider = new WorkspaceDefinitionProvider(lspHost);
        var defs = await defProvider.ProvideDefinitionAsync(doc, new TextPosition(5, 15));
        Assert.Single(defs);
        Assert.True(defs[0].IsFromLsp);
        Assert.Equal(0, Volatile.Read(ref captureCount));

        // WorkspaceReferenceCodeLensProvider skips contextProvider & local 160-file scan when LSP provides lenses!
        int codeLensContextCalls = 0;
        var lspCodeLensProvider = new WorkspaceReferenceCodeLensProvider(
            contextProvider: () =>
            {
                Interlocked.Increment(ref codeLensContextCalls);
                return (wsDir, null);
            },
            lspCodeLensFetcher: (_, _) => Task.FromResult<IReadOnlyList<LspCodeLens>>(
                [
                    new LspCodeLens(
                        new LspRange(new LspPosition(0, 20), new LspPosition(0, 25)),
                        new LspCommand("3 references", "csharp.showReferences", null),
                        null),
                ]));

        var lspLenses = await lspCodeLensProvider.ProvideCodeLensesAsync(doc, CancellationToken.None);
        Assert.NotNull(lspLenses);
        Assert.Single(lspLenses!);
        Assert.Equal("3 references", lspLenses![0].Command?.Title);
        Assert.Equal(0, Volatile.Read(ref codeLensContextCalls));

        // When LSP returns no lenses, local fallback runs cleanly!
        var fallbackCodeLensProvider = new WorkspaceReferenceCodeLensProvider(
            contextProvider: () =>
            {
                Interlocked.Increment(ref codeLensContextCalls);
                return (wsDir, null);
            },
            lspCodeLensFetcher: (_, _) => Task.FromResult<IReadOnlyList<LspCodeLens>>([]));

        var localLenses = await fallbackCodeLensProvider.ProvideCodeLensesAsync(doc, CancellationToken.None);
        Assert.NotNull(localLenses);
        Assert.NotEmpty(localLenses!);
        Assert.Equal(1, Volatile.Read(ref codeLensContextCalls));

        // Huge documents (> 12,000 lines) bypass local heuristic full-document scan (preventing 6MB GetText + regex storms),
        // while external LSP CodeLens still works cleanly at any file size.
        var hugeSb = new System.Text.StringBuilder(350 * 1024);
        for (int line = 0; line < 12_500; line++)
            hugeSb.Append("public void Method").Append(line).Append("() { }\n");
        var hugeFile = WriteFile(wsDir, "Huge.cs", hugeSb.ToString());
        using var hugeDoc = new EditorDocument(CanonicalUri(hugeFile), hugeSb.ToString(), "csharp");

        int hugeContextCalls = 0;
        var hugeLocalProvider = new WorkspaceReferenceCodeLensProvider(
            contextProvider: () =>
            {
                Interlocked.Increment(ref hugeContextCalls);
                return (wsDir, null);
            },
            lspCodeLensFetcher: (_, _) => Task.FromResult<IReadOnlyList<LspCodeLens>>([]));
        var hugeLocalLenses = await hugeLocalProvider.ProvideCodeLensesAsync(hugeDoc, CancellationToken.None);
        Assert.NotNull(hugeLocalLenses);
        Assert.Empty(hugeLocalLenses!);
        Assert.Equal(0, Volatile.Read(ref hugeContextCalls));

        var hugeLspLenses = await lspCodeLensProvider.ProvideCodeLensesAsync(hugeDoc, CancellationToken.None);
        Assert.NotNull(hugeLspLenses);
        Assert.Single(hugeLspLenses!);

        // WorkspaceSymbolNavigationAnalyzer.FileCache registers lazily & clears on MemoryTrimCoordinator.Shared.TrimNow()!
        WorkspaceSymbolNavigationAnalyzer.TrimFileCache();
        Assert.Equal(0, WorkspaceSymbolNavigationAnalyzer.CachedFileCount);
        Assert.False(WorkspaceSymbolNavigationAnalyzer.IsFileCacheTrimmerRegistered);

        var offlineDefs = WorkspaceSymbolNavigationAnalyzer.FindDefinitions(
            "Help",
            new AwA.Arc.Editor.TextRange(5, 14, 5, 18),
            new TextPosition(5, 15),
            File.ReadAllText(fileA),
            uriA,
            "csharp",
            wsDir,
            openDocs: null,
            preferHeadersFirst: false,
            CancellationToken.None);
        Assert.NotEmpty(offlineDefs);
        Assert.True(WorkspaceSymbolNavigationAnalyzer.CachedFileCount >= 1);
        Assert.True(WorkspaceSymbolNavigationAnalyzer.CachedFileApproxBytes > 0);
        Assert.True(WorkspaceSymbolNavigationAnalyzer.IsFileCacheTrimmerRegistered);

        MemoryTrimCoordinator.Shared.TrimNow(compactGc: false);
        Assert.Equal(0, WorkspaceSymbolNavigationAnalyzer.CachedFileCount);
        Assert.Equal(0, WorkspaceSymbolNavigationAnalyzer.CachedFileApproxBytes);
        Assert.False(WorkspaceSymbolNavigationAnalyzer.IsFileCacheTrimmerRegistered);
    }

    // -------------------------------------------------------------------------
    // 5. CollectLocalWorkspaceSymbols prunes node_modules BEFORE descending.
    // -------------------------------------------------------------------------

    [Fact]
    public void CollectLocalWorkspaceSymbols_SkipsNodeModulesWithoutDescending()
    {
        var (_, wsDir) = CreateWorkspace("symbol-walk-prune");
        WriteFile(wsDir, "src/Service.cs", "public sealed class GoodService {}\n");
        WriteFile(wsDir, "node_modules/evil-pkg/Evil.cs", "public sealed class EvilNodeModuleClass {}\n");
        WriteFile(wsDir, "node_modules/evil-pkg/nested/Deep.cs", "public sealed class DeepHiddenClass {}\n");
        WriteFile(wsDir, "bin/Debug/Generated.cs", "public sealed class BinGeneratedClass {}\n");

        var visitedDirs = new List<string>();
        var symbols = Workbench.CollectLocalWorkspaceSymbols(
            openDocs: new Dictionary<string, (Uri, string, string)>(Documents.PathComparer),
            indexedFiles: [],
            workspaceRoots: [wsDir],
            query: "",
            maxFiles: 64,
            ct: CancellationToken.None,
            onDirectoryVisitedForTesting: dir => visitedDirs.Add(dir));

        Assert.Contains(symbols, static s => s.Name == "GoodService");
        Assert.DoesNotContain(symbols, static s => s.Name == "EvilNodeModuleClass");
        Assert.DoesNotContain(symbols, static s => s.Name == "DeepHiddenClass");
        Assert.DoesNotContain(symbols, static s => s.Name == "BinGeneratedClass");

        // Crucially: node_modules and bin were NEVER entered!
        Assert.DoesNotContain(visitedDirs, static d => d.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(visitedDirs, static d => Path.GetFileName(d).Equals("bin", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // 6. OnRecoverySessionContentChanged defers BuildDraftBackupInput until
    //    debounce timer fires + caches SHA-256 RecoveryDocumentId.
    // -------------------------------------------------------------------------

    [Fact]
    public Task RecoverySessionContentChanged_DefersMaterializationUntilDebounceFires_AndCachesDocumentId() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("deferred-recovery");
            var filePath = WriteFile(wsDir, "Draft.cs", "class Draft { int x = 0; }\n");
            var uri = CanonicalUri(filePath);

            // RecoveryDocumentId is cached across repeated calls.
            var id1 = Workbench.BuildRecoveryDocumentId(uri);
            var id2 = Workbench.BuildRecoveryDocumentId(uri);
            Assert.Same(id1, id2);

            var fakeTime = new DeterministicTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            using var host = new ArcTestHost(1200, 800);
            var shell = CreateWorkbench(filePath, profileDir);
            shell.SetRecoveryTimeProviderForTesting(fakeTime);
            shell.InitializeLayoutTreeAndRecovery();
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            long materializeBefore = shell.DraftBackupMaterializeCountForTesting;
            var buffer = shell.ActiveEditor!.Document!;

            // Perform 15 rapid keystrokes within the 750ms debounce window.
            for (int i = 0; i < 15; i++)
            {
                int lastLine = buffer.LineCount;
                int lastCol = buffer.GetLineContent(lastLine).Length + 1;
                buffer.ApplyEdits(new EditorDocumentEditBatch(
                    buffer.Version,
                    [new EditorDocumentEdit(lastLine, lastCol, lastLine, lastCol, $"// edit {i}\n")]));
                fakeTime.Advance(TimeSpan.FromMilliseconds(50));
            }
            await ui.DrainUiAsync(host, shell);

            // ZERO calls to BuildDraftBackupInput during rapid typing!
            Assert.Equal(materializeBefore, shell.DraftBackupMaterializeCountForTesting);
            Assert.True(shell.HasPendingDeferredDraftForTesting(uri));

            // Advance past the 750ms debounce window -> materializes ONCE and commits draft!
            fakeTime.Advance(TimeSpan.FromMilliseconds(800));
            await shell.WaitForRecoverySchedulerIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(materializeBefore + 1, shell.DraftBackupMaterializeCountForTesting);
            Assert.False(shell.HasPendingDeferredDraftForTesting(uri));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 7. Single-read OpenFileWithLifecycleAsync for UTF-8 (spanning 16 KiB boundary)
    //    + graceful fallback for late NUL binary file past 16 KiB.
    // -------------------------------------------------------------------------

    [Fact]
    public Task OpenFileWithLifecycleAsync_UsesSingleReadFastPathForUtf8_AndFallsBackForLateBinaryNul() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("single-read-open");
            var readmePath = WriteFile(wsDir, "README.md", "# Start\n");

            // Build a ~32 KiB UTF-8 file with multi-byte Chinese characters straddling byte 16,384!
            var contentSb = new StringBuilder(36_000);
            for (int i = 0; i < 600; i++)
                contentSb.Append("// 注释行 ").Append(i).Append(" —— Wave 28 单次读取测试，跨 16 KiB 边界 UTF-8 校验\n");
            var largeUtf8Text = contentSb.ToString();
            Assert.True(Encoding.UTF8.GetByteCount(largeUtf8Text) > 24 * 1024);
            var utf8Path = WriteFile(wsDir, "LargeUtf8.cs", largeUtf8Text);

            // Build a 20 KiB file that is pure ASCII for the first 18 KiB, then contains a NUL byte!
            var lateNulBytes = new byte[20 * 1024];
            Array.Fill(lateNulBytes, (byte)'A');
            lateNulBytes[18_000] = 0;
            var lateNulPath = Path.Combine(wsDir, "late-nul.dat");
            File.WriteAllBytes(lateNulPath, lateNulBytes);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateWorkbench(readmePath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            long fastPathBefore = shell.SingleReadUtfFastPathCountForTesting;
            long fullInspectBefore = shell.FullInspectReadFallbackCountForTesting;

            var openedTab = await ui.PumpWhileWaitingAsync(
                host,
                shell.OpenFileWithLifecycleAsync(
                    CanonicalUri(utf8Path),
                    viewColumn: null,
                    preserveFocus: false,
                    selection: null,
                    openAsPreview: false,
                    cancellation: CancellationToken.None));

            Assert.NotNull(openedTab);
            Assert.Equal(largeUtf8Text, openedTab!.Document.Text);
            Assert.Equal(fastPathBefore + 1, shell.SingleReadUtfFastPathCountForTesting);
            Assert.Equal(fullInspectBefore, shell.FullInspectReadFallbackCountForTesting);

            // Late-NUL file past 16 KiB seamlessly falls back and opens BinaryFilePlaceholderView!
            var lateNulTab = await ui.PumpWhileWaitingAsync(
                host,
                shell.OpenFileWithLifecycleAsync(
                    CanonicalUri(lateNulPath),
                    viewColumn: null,
                    preserveFocus: false,
                    selection: null,
                    openAsPreview: false,
                    cancellation: CancellationToken.None));
            Assert.NotNull(lateNulTab);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("binary-file-placeholder").Count == 1);
            Assert.Equal(fullInspectBefore + 1, shell.FullInspectReadFallbackCountForTesting);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 8. Coalesced afterDelay AutoSave + Memory Trim of QuickOpen Index
    // -------------------------------------------------------------------------

    [Fact]
    public Task CoalescedAutoSaveAfterDelay_SavesCleanlyAfterBurstEdits_AndTrimMemoryClearsQuickOpenIndex() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("coalesced-autosave");
            var filePath = WriteFile(wsDir, "AutoSaveTarget.cs", "class AutoSaveTarget {}\n");
            WriteFile(wsDir, "Peer.cs", "class Peer {}\n");
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                """{ "files.autoSave": "afterDelay", "files.autoSaveDelay": 150 }""",
                Utf8NoBom);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateWorkbench(filePath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask());
            await ui.DrainUiAsync(host, shell);

            var buffer = shell.ActiveEditor!.Document!;
            for (int i = 0; i < 8; i++)
            {
                int lastLine = buffer.LineCount;
                int lastCol = buffer.GetLineContent(lastLine).Length + 1;
                buffer.ApplyEdits(new EditorDocumentEditBatch(
                    buffer.Version,
                    [new EditorDocumentEdit(lastLine, lastCol, lastLine, lastCol, $"// burst-{i}\n")]));
            }
            Assert.True(shell.ActiveDocument!.Dirty);

            // Single coalesced timer saves cleanly after delay without per-keystroke CTS/Task churn.
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument is { Dirty: false } &&
                      File.ReadAllText(filePath).Contains("// burst-7", StringComparison.Ordinal),
                timeoutMs: 6000);

            // Populate Quick Open file index, then close Quick Open and run TrimMemoryNow -> index released!
            shell.OpenQuickOpen("");
            await ui.WaitUntilAsync(host, () => shell.CachedQuickOpenFileCountForTesting >= 2);
            shell.CloseQuickOpen(restoreFocus: false);
            await ui.DrainUiAsync(host, shell);

            shell.TrimMemoryNow(compactGc: false);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.CachedQuickOpenFileCountForTesting);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static Workbench CreateWorkbench(string initialPath, string profileDir, string initialSidebarView = "files") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Wave28PerfTest",
        };
        thread.Start();
        return completion.Task;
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
            var deadline = Environment.TickCount64 + 5000;
            while (shell.IsBusy && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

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
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 8000)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + timeoutMs;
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
            Assert.True(condition(), "Condition did not become true before timeout.");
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

    private sealed class DeterministicTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private sealed class FakeTimer(DeterministicTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? DueAtUtc;
            public TimeSpan Period = Timeout.InfiniteTimeSpan;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.sync)
                {
                    if (Disposed)
                        return false;

                    Period = period;
                    DueAtUtc = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : owner.nowUtc + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner.sync)
                {
                    Disposed = true;
                    DueAtUtc = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly Lock sync = new();
        private readonly List<FakeTimer> timers = [];
        private DateTimeOffset nowUtc = startUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (sync)
                return nowUtc;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (sync)
            {
                timers.Add(timer);
                timer.Change(dueTime, period);
            }
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));

            DateTimeOffset target;
            lock (sync)
                target = nowUtc + delta;

            while (true)
            {
                FakeTimer? nextDue = null;
                DateTimeOffset nextTime = DateTimeOffset.MaxValue;

                lock (sync)
                {
                    foreach (var t in timers)
                    {
                        if (!t.Disposed && t.DueAtUtc.HasValue && t.DueAtUtc.Value <= target && t.DueAtUtc.Value < nextTime)
                        {
                            nextTime = t.DueAtUtc.Value;
                            nextDue = t;
                        }
                    }

                    if (nextDue is null)
                    {
                        nowUtc = target;
                        return;
                    }

                    nowUtc = nextTime;
                    nextDue.DueAtUtc = nextDue.Period == Timeout.InfiniteTimeSpan
                        ? null
                        : nextTime + nextDue.Period;
                }

                nextDue.Callback(nextDue.State);
            }
        }
    }
}
