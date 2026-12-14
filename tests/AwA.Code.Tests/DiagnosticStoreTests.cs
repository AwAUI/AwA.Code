using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Tests;

public sealed class DiagnosticStoreTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-diag-store-");

    private Uri UriFor(string relativePath)
    {
        var full = Path.Combine(tempRoot.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!File.Exists(full))
            File.WriteAllText(full, string.Empty);
        return new Uri(full);
    }

    private static WorkspaceDiagnosticEntry Entry(
        int line,
        int col,
        WorkspaceDiagnosticSeverity severity,
        string message,
        string? source = null,
        string? code = null) =>
        new(line, col, line, col + 1, severity, message, source, code);

    [Fact]
    public void MultiProviderIsolation_MergesPerFileAndClearingOneProviderNeverAffectsOthers()
    {
        var store = new WorkspaceDiagnosticStore();
        var tsUri = UriFor("src/app.ts");
        var pyUri = UriFor("src/main.py");
        var csUri = UriFor("src/Program.cs");

        Assert.True(store.Publish("typescript", 1, tsUri, 3, [Entry(4, 2, WorkspaceDiagnosticSeverity.Error, "TS2304: Cannot find name 'foo'", "ts", "2304")]));
        Assert.True(store.Publish("eslint", 1, tsUri, 3, [Entry(1, 1, WorkspaceDiagnosticSeverity.Warning, "Unused import", "eslint", "no-unused-vars")]));
        Assert.True(store.Publish("pyright", 1, pyUri, 2, [Entry(10, 5, WorkspaceDiagnosticSeverity.Error, "Undefined variable", "pyright", "reportUndefinedVariable")]));
        Assert.True(store.Publish("csharp-ls", 1, csUri, 1, [Entry(8, 1, WorkspaceDiagnosticSeverity.Information, "Simplify member access", "IDE", "IDE0001")]));

        var counts = store.GetCounts();
        Assert.Equal(new WorkspaceDiagnosticCounts(Errors: 2, Warnings: 1, Information: 1, Hints: 0), counts);
        Assert.Equal(4, counts.Total);

        // Two providers on app.ts merge into a single WorkspaceDiagnosticFileGroup.
        var snap = store.GetSnapshot();
        Assert.Equal(3, snap.FileGroups.Count);
        var tsGroup = snap.FileGroups.Single(g => g.CanonicalUriKey == WorkspaceDiagnosticStore.NormalizeUriKey(tsUri));
        Assert.Equal(2, tsGroup.Items.Count);
        Assert.Equal("eslint", tsGroup.Items[0].ProviderId);
        Assert.Equal("typescript", tsGroup.Items[1].ProviderId);

        // Restarting TypeScript (clearing typescript provider) MUST NOT touch eslint, pyright, or csharp-ls diagnostics.
        Assert.True(store.ClearProvider("typescript", maxGeneration: 1));
        Assert.False(store.ClearProvider("typescript", maxGeneration: 1)); // Already cleared -> no-op.

        var afterClear = store.GetCounts();
        Assert.Equal(new WorkspaceDiagnosticCounts(Errors: 1, Warnings: 1, Information: 1, Hints: 0), afterClear);
        var tsRemaining = Assert.Single(store.GetDocumentDiagnostics(tsUri));
        Assert.Equal("eslint", tsRemaining.ProviderId);
        Assert.Single(store.GetDocumentDiagnostics(pyUri));
        Assert.Single(store.GetDocumentDiagnostics(csUri));

        // Late generation 1 packet from retired typescript session is rejected; generation 2 is accepted.
        Assert.False(store.Publish("typescript", 1, tsUri, 4, [Entry(2, 1, WorkspaceDiagnosticSeverity.Error, "stale gen 1")]));
        Assert.True(store.Publish("typescript", 2, tsUri, 1, [Entry(2, 1, WorkspaceDiagnosticSeverity.Hint, "fresh gen 2")]));
        Assert.Equal(new WorkspaceDiagnosticCounts(Errors: 1, Warnings: 1, Information: 1, Hints: 1), store.GetCounts());
    }

    [Fact]
    public void Publish_RejectsStaleGenerationsAndStaleVersions_TagsUnverifiedVersions_AndClearsOnEmptyBatch()
    {
        var store = new WorkspaceDiagnosticStore();
        var uri = UriFor("src/editor.ts");
        var events = new List<WorkspaceDiagnosticChangeEvent>();
        store.Changed += e =>
        {
            // Verify subscriber can safely query store without deadlock.
            _ = store.GetCounts();
            _ = store.GetSnapshot();
            events.Add(e);
        };

        // Initial publish at generation 2, version 5.
        Assert.True(store.Publish("ts", 2, uri, 5, [Entry(2, 1, WorkspaceDiagnosticSeverity.Error, "err v5")]));
        Assert.Single(events);
        Assert.True(Assert.Single(store.GetDocumentDiagnostics(uri)).IsVersionVerified);

        // Older generation (1 < 2) rejected.
        Assert.False(store.Publish("ts", 1, uri, 99, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "stale gen")]));
        Assert.Single(events);

        // Same generation, older version (4 < 5) rejected.
        Assert.False(store.Publish("ts", 2, uri, 4, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "stale ver")]));
        Assert.Single(events);

        // Same generation, same version with identical payload -> accepted without firing duplicate Changed event.
        Assert.True(store.Publish("ts", 2, uri, 5, [Entry(2, 1, WorkspaceDiagnosticSeverity.Error, "err v5")]));
        Assert.Single(events);

        // Unversioned publish marks IsVersionVerified = false.
        Assert.True(store.Publish("ts", 2, uri, null, [Entry(3, 1, WorkspaceDiagnosticSeverity.Warning, "unverified")]));
        Assert.Equal(2, events.Count);
        var unverifiedItem = Assert.Single(store.GetDocumentDiagnostics(uri));
        Assert.False(unverifiedItem.IsVersionVerified);
        Assert.Null(unverifiedItem.DocumentVersion);

        // Version 4 is STILL rejected because watermark retained v5 within generation 2.
        Assert.False(store.Publish("ts", 2, uri, 4, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "late v4")]));

        // Empty batch clears diagnostics for (ts, uri) and updates version watermark to v6.
        Assert.True(store.Publish("ts", 2, uri, 6, []));
        Assert.Equal(3, events.Count);
        Assert.Empty(store.GetDocumentDiagnostics(uri));
        Assert.Equal(0, store.GetCounts().Total);

        // Duplicate empty batch at v7 does not fire spurious Changed event, and blocks late v6.
        Assert.True(store.Publish("ts", 2, uri, 7, []));
        Assert.Equal(3, events.Count);
        Assert.False(store.Publish("ts", 2, uri, 6, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "late v6")]));

        // Newer generation (3 > 2) resets version baseline and accepts version 1.
        Assert.True(store.Publish("ts", 3, uri, 1, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "new gen v1")]));
        Assert.Equal(4, events.Count);
        Assert.Equal("new gen v1", Assert.Single(store.GetDocumentDiagnostics(uri)).Message);
    }

    [Fact]
    public void ClearProviderWithMaxGeneration_PreservesNewerGenerationWithinSameProvider()
    {
        var store = new WorkspaceDiagnosticStore();
        var fileA = UriFor("a.ts");
        var fileB = UriFor("b.ts");

        Assert.True(store.Publish("ts", 1, fileA, 1, [Entry(1, 1, WorkspaceDiagnosticSeverity.Error, "old gen")]));
        Assert.True(store.Publish("ts", 2, fileB, 1, [Entry(1, 1, WorkspaceDiagnosticSeverity.Warning, "new gen")]));

        Assert.True(store.ClearProvider("ts", maxGeneration: 1));
        Assert.Empty(store.GetDocumentDiagnostics(fileA));
        var remaining = Assert.Single(store.GetDocumentDiagnostics(fileB));
        Assert.Equal(2, remaining.SessionGeneration);
        Assert.Equal("new gen", remaining.Message);
    }

    [Fact]
    public void ClearDocumentAndClearAll_ResetWatermarksAndAllowReopenFromVersionOne()
    {
        var store = new WorkspaceDiagnosticStore();
        var uri = UriFor("reopen.cs");

        Assert.True(store.Publish("csharp-ls", 1, uri, 10, [Entry(5, 1, WorkspaceDiagnosticSeverity.Error, "CS0103")]));
        Assert.True(store.Publish("analyzer", 1, uri, 10, [Entry(6, 1, WorkspaceDiagnosticSeverity.Warning, "CA1822")]));

        // Clear only one provider for the document.
        Assert.True(store.ClearDocument(uri, providerId: "analyzer"));
        Assert.Single(store.GetDocumentDiagnostics(uri));

        // Clear remaining providers for the document -> closing document resets version watermark.
        Assert.True(store.ClearDocument(uri));
        Assert.Empty(store.GetDocumentDiagnostics(uri));
        Assert.False(store.ClearDocument(uri)); // Already empty.

        // Reopened document starts back at version 1 under same generation -> accepted.
        Assert.True(store.Publish("csharp-ls", 1, uri, 1, [Entry(1, 1, WorkspaceDiagnosticSeverity.Information, "reopened")]));
        Assert.Single(store.GetDocumentDiagnostics(uri));

        Assert.True(store.ClearAll());
        Assert.Equal(WorkspaceDiagnosticCounts.Empty, store.GetCounts());
        Assert.False(store.ClearAll());
    }

    [Fact]
    public void GetSnapshot_SortsDeterministicallyAndAppliesFiltersSeparatingTotalAndFilteredCounts()
    {
        var store = new WorkspaceDiagnosticStore();
        var fileZ = UriFor("z_file.ts");
        var fileA = UriFor("a_file.ts");

        // Publish out of order: z_file first, and unsorted positions/severities/messages inside a_file.
        store.Publish("ts", 1, fileZ, 1, [Entry(2, 1, WorkspaceDiagnosticSeverity.Hint, "Consider const", "ts", "80001")]);
        store.Publish("ts", 1, fileA, 1,
        [
            Entry(10, 1, WorkspaceDiagnosticSeverity.Warning, "Line 10 warning", "ts", "W1"),
            Entry(3, 5, WorkspaceDiagnosticSeverity.Warning, "Same pos warning", "ts", "W2"),
            Entry(3, 5, WorkspaceDiagnosticSeverity.Error, "B error at same pos", "ts", "E2"),
            Entry(3, 5, WorkspaceDiagnosticSeverity.Error, "A error at same pos", "ts", "E1"),
            Entry(3, 2, WorkspaceDiagnosticSeverity.Information, "Earlier column info", "ts", "I1"),
        ]);

        var full = store.GetSnapshot();
        Assert.Equal(2, full.FileGroups.Count);
        Assert.Equal(WorkspaceDiagnosticStore.NormalizeUriKey(fileA), full.FileGroups[0].CanonicalUriKey);
        Assert.Equal(WorkspaceDiagnosticStore.NormalizeUriKey(fileZ), full.FileGroups[1].CanonicalUriKey);

        var aMessages = full.FileGroups[0].Items.Select(static i => i.Message).ToArray();
        Assert.Equal(
            [
                "Earlier column info",   // line 3, col 2
                "A error at same pos",   // line 3, col 5, Error, "A..."
                "B error at same pos",   // line 3, col 5, Error, "B..."
                "Same pos warning",      // line 3, col 5, Warning
                "Line 10 warning",       // line 10, col 1
            ],
            aMessages);

        Assert.Equal(new WorkspaceDiagnosticCounts(2, 2, 1, 1), full.TotalCounts);
        Assert.Equal(full.TotalCounts, full.FilteredCounts);

        // Severity filter: errors only.
        var errorsOnly = store.GetSnapshot(new WorkspaceDiagnosticFilter(
            IncludeErrors: true,
            IncludeWarnings: false,
            IncludeInformation: false,
            IncludeHints: false));
        Assert.Equal(new WorkspaceDiagnosticCounts(2, 2, 1, 1), errorsOnly.TotalCounts);
        Assert.Equal(new WorkspaceDiagnosticCounts(2, 0, 0, 0), errorsOnly.FilteredCounts);
        Assert.Single(errorsOnly.FileGroups);
        Assert.Equal(2, errorsOnly.FlatItems.Count);

        // Search text filter (matches code, message, or filename case-insensitively).
        var searchByCode = store.GetSnapshot(new WorkspaceDiagnosticFilter(SearchText: "80001"));
        Assert.Equal(1, searchByCode.FilteredCounts.Total);
        Assert.Equal("Consider const", Assert.Single(searchByCode.FlatItems).Message);

        // Current-file-only filter.
        var currentOnly = store.GetSnapshot(new WorkspaceDiagnosticFilter(CurrentFileOnlyUri: fileZ));
        Assert.Equal(1, currentOnly.FilteredCounts.Total);
        Assert.Equal(WorkspaceDiagnosticStore.NormalizeUriKey(fileZ), Assert.Single(currentOnly.FileGroups).CanonicalUriKey);
    }

    [Fact]
    public void FindNextDiagnostic_SupportsForwardBackwardCrossFileAndCurrentFileCircularNavigation()
    {
        var store = new WorkspaceDiagnosticStore();
        var fileA = UriFor("a.ts");
        var fileB = UriFor("b.ts");
        var fileC = UriFor("c.ts");
        var cleanFile = UriFor("b_clean.ts");

        store.Publish("ts", 1, fileA, 1,
        [
            Entry(2, 5, WorkspaceDiagnosticSeverity.Error, "A1"),
            Entry(8, 1, WorkspaceDiagnosticSeverity.Warning, "A2"),
        ]);
        store.Publish("ts", 1, fileB, 1,
        [
            Entry(4, 3, WorkspaceDiagnosticSeverity.Error, "B1"),
        ]);
        store.Publish("ts", 1, fileC, 1,
        [
            Entry(1, 1, WorkspaceDiagnosticSeverity.Information, "C1"),
            Entry(9, 2, WorkspaceDiagnosticSeverity.Error, "C2"),
        ]);

        // Forward F8 cycle: A(1,1) -> A1 -> A2 -> B1 -> C1 -> C2 -> wraps to A1.
        var n1 = store.FindNextDiagnostic(fileA, 1, 1);
        Assert.Equal("A1", n1?.Message);
        var n2 = store.FindNextDiagnostic(n1!.DocumentUri, n1.StartLineNumber, n1.StartColumn);
        Assert.Equal("A2", n2?.Message);
        var n3 = store.FindNextDiagnostic(n2!.DocumentUri, n2.StartLineNumber, n2.StartColumn);
        Assert.Equal("B1", n3?.Message);
        var n4 = store.FindNextDiagnostic(n3!.DocumentUri, n3.StartLineNumber, n3.StartColumn);
        Assert.Equal("C1", n4?.Message);
        var n5 = store.FindNextDiagnostic(n4!.DocumentUri, n4.StartLineNumber, n4.StartColumn);
        Assert.Equal("C2", n5?.Message);
        var n6 = store.FindNextDiagnostic(n5!.DocumentUri, n5.StartLineNumber, n5.StartColumn);
        Assert.Equal("A1", n6?.Message);

        // Backward Shift+F8 cycle: A1 -> C2 -> C1 -> B1 -> A2 -> A1.
        var p1 = store.FindNextDiagnostic(fileA, 2, 5, backwards: true);
        Assert.Equal("C2", p1?.Message);
        var p2 = store.FindNextDiagnostic(p1!.DocumentUri, p1.StartLineNumber, p1.StartColumn, backwards: true);
        Assert.Equal("C1", p2?.Message);
        var p3 = store.FindNextDiagnostic(p2!.DocumentUri, p2.StartLineNumber, p2.StartColumn, backwards: true);
        Assert.Equal("B1", p3?.Message);
        var p4 = store.FindNextDiagnostic(p3!.DocumentUri, p3.StartLineNumber, p3.StartColumn, backwards: true);
        Assert.Equal("A2", p4?.Message);
        var p5 = store.FindNextDiagnostic(p4!.DocumentUri, p4.StartLineNumber, p4.StartColumn, backwards: true);
        Assert.Equal("A1", p5?.Message);

        // Current-file-only wraps strictly inside fileA.
        var curNext = store.FindNextDiagnostic(fileA, 8, 1, backwards: false, currentFileOnly: true);
        Assert.Equal("A1", curNext?.Message);
        var curPrev = store.FindNextDiagnostic(fileA, 2, 5, backwards: true, currentFileOnly: true);
        Assert.Equal("A2", curPrev?.Message);
        Assert.Null(store.FindNextDiagnostic(cleanFile, 1, 1, currentFileOnly: true));

        // From a clean file between b.ts and c.ts: forward jumps to c.ts (C1), backward jumps to b.ts (B1).
        Assert.Equal("C1", store.FindNextDiagnostic(cleanFile, 1, 1, backwards: false)?.Message);
        Assert.Equal("B1", store.FindNextDiagnostic(cleanFile, 1, 1, backwards: true)?.Message);

        // Navigation respects filter (errors only: A1 -> B1 -> C2 -> A1).
        var errorsFilter = new WorkspaceDiagnosticFilter(IncludeErrors: true, IncludeWarnings: false, IncludeInformation: false, IncludeHints: false);
        var err1 = store.FindNextDiagnostic(fileA, 2, 5, filter: errorsFilter);
        Assert.Equal("B1", err1?.Message);
        var err2 = store.FindNextDiagnostic(err1!.DocumentUri, err1.StartLineNumber, err1.StartColumn, filter: errorsFilter);
        Assert.Equal("C2", err2?.Message);
    }

    [Fact]
    public async Task ConcurrentPublishClearAndSnapshot_RemainsConsistentAndThreadSafe()
    {
        var store = new WorkspaceDiagnosticStore();
        var uris = Enumerable.Range(0, 6).Select(i => UriFor($"concurrent_{i}.cs")).ToArray();

        var tasks = new List<Task>();
        for (int p = 0; p < 4; p++)
        {
            var provider = $"provider-{p}";
            tasks.Add(Task.Run(() =>
            {
                for (int iter = 1; iter <= 40; iter++)
                {
                    var uri = uris[iter % uris.Length];
                    store.Publish(provider, 1, uri, iter, [Entry(iter, 1, WorkspaceDiagnosticSeverity.Warning, $"msg-{iter}")]);
                    if (iter % 10 == 0)
                        store.Publish(provider, 1, uri, iter + 1, []);
                    _ = store.GetCounts();
                    _ = store.GetSnapshot();
                }
            }));
        }

        await Task.WhenAll(tasks);

        var finalSnap = store.GetSnapshot();
        Assert.Equal(finalSnap.TotalCounts, store.GetCounts());
        Assert.Equal(finalSnap.FlatItems.Count, finalSnap.TotalCounts.Total);
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }
}
