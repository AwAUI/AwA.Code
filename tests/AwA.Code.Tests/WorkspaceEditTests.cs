using System.Runtime.CompilerServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwAUI.UI;

namespace AwA.Code.Tests;

internal static class WorkspaceEditArcThemeBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Initialize ArcThemeManager's global State<T> cells before any test binds a thread-local
        // TestDispatcher, preventing s_tokens from pinning permanently to an ephemeral test thread.
        var previous = Reactive.CurrentThreadDispatcher;
        Reactive.CurrentThreadDispatcher = null;
        try
        {
            _ = ArcThemeManager.Peek();
            _ = ArcThemeManager.PeekTokens();
        }
        finally
        {
            Reactive.CurrentThreadDispatcher = previous;
        }
    }
}

// Share xUnit's UI test collection with WorkbenchTests so ArcThemeManager's global reactive
// cells are never observed concurrently across UI test threads, while leaving all non-UI tests parallel.
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkspaceEditTests : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("awacode-edit-tx-");
    private string PathIn(string name) => Path.Combine(workspace.FullName, name);

    [Fact]
    public void CoordinateConverterMapsZeroBasedOneBasedAndUtf16OffsetsWithoutDoubleShift()
    {
        const string sample = "a😀中\nsecond";

        // Public VS Code API 0-based (0, 3) -> protocol/Arc 1-based (1, 4) -> UTF-16 offset 3.
        var zero = new ZeroBasedPosition(0, 3);
        var one = TextCoordinateConverter.ToOneBased(zero);
        Assert.Equal(new OneBasedPosition(1, 4), one);
        Assert.Equal(zero, TextCoordinateConverter.ToZeroBased(one));

        Assert.True(TextCoordinateConverter.TryGetUtf16Offset(sample, zero, out var offsetFromZero, out var errZero));
        Assert.Equal(TextCoordinateError.None, errZero);
        Assert.Equal(3, offsetFromZero);

        Assert.True(TextCoordinateConverter.TryGetUtf16Offset(sample, one, out var offsetFromOne, out var errOne));
        Assert.Equal(TextCoordinateError.None, errOne);
        Assert.Equal(3, offsetFromOne);

        Assert.True(TextCoordinateConverter.TryGetOneBasedPosition(sample, 3, out var roundTripOne, out _));
        Assert.Equal(one, roundTripOne);
        Assert.True(TextCoordinateConverter.TryGetZeroBasedPosition(sample, 3, out var roundTripZero, out _));
        Assert.Equal(zero, roundTripZero);

        // Surrogate pair interior: 0-based (0, 2) == 1-based (1, 3) == UTF-16 offset 2.
        Assert.False(TextCoordinateConverter.TryGetUtf16Offset(sample, new ZeroBasedPosition(0, 2), out _, out var errSurrZero));
        Assert.Equal(TextCoordinateError.SurrogatePairBoundary, errSurrZero);
        Assert.False(TextCoordinateConverter.TryGetUtf16Offset(sample, new OneBasedPosition(1, 3), out _, out var errSurrOne));
        Assert.Equal(TextCoordinateError.SurrogatePairBoundary, errSurrOne);
        Assert.False(TextCoordinateConverter.TryGetOneBasedPosition(sample, 2, out _, out var errSurrOff));
        Assert.Equal(TextCoordinateError.SurrogatePairBoundary, errSurrOff);

        // CRLF boundary check: "a\r\nb" -> offset 2 is inside CRLF.
        const string crlf = "a\r\nb";
        Assert.True(TextCoordinateConverter.TryGetOneBasedPosition(crlf, 1, out var beforeCr, out _));
        Assert.Equal(new OneBasedPosition(1, 2), beforeCr);
        Assert.False(TextCoordinateConverter.TryGetOneBasedPosition(crlf, 2, out _, out var errCrLf));
        Assert.Equal(TextCoordinateError.InsideCrLf, errCrLf);
        Assert.True(TextCoordinateConverter.TryGetOneBasedPosition(crlf, 3, out var line2, out _));
        Assert.Equal(new OneBasedPosition(2, 1), line2);

        // EOL / surrogate string checks.
        Assert.False(TextCoordinateConverter.HasInvalidOrMixedEndOfLine("a\nb\nc"));
        Assert.False(TextCoordinateConverter.HasInvalidOrMixedEndOfLine("a\r\nb\r\nc"));
        Assert.True(TextCoordinateConverter.HasInvalidOrMixedEndOfLine("a\rb"));
        Assert.True(TextCoordinateConverter.HasInvalidOrMixedEndOfLine("a\r\nb\nc"));
        Assert.True(TextCoordinateConverter.HasUnpairedSurrogate("x\uD83Dy"));
        Assert.True(TextCoordinateConverter.HasUnpairedSurrogate("x\uDE00y"));
        Assert.False(TextCoordinateConverter.HasUnpairedSurrogate("a😀中"));
    }

    [Fact]
    public async Task EndToEndSplitViewWorkspaceEditOnSurrogateTextSupportsSingleUndoAndRejectsReplay()
    {
        var path = PathIn("sample.txt");
        await File.WriteAllTextAsync(path, "a😀中\nsecond", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var copy = await documents.OpenAsync(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copy.Path));

        using var buffer = new EditorDocument(uri, copy.Text);
        var initialAlt = buffer.AlternativeVersion;
        var adapter = new ArcDocumentAdapter("win-1", copy, buffer);
        var resolver = new TestResolver();
        resolver.AddDocument(adapter);

        using var left = new ArcTestHost();
        using var right = new ArcTestHost();
        var viewA = new CodeEditor(buffer);
        var viewB = new CodeEditor(buffer);
        left.Mount(viewA);
        right.Mount(viewB);
        viewA.SetPosition(new TextPosition(1, 1));
        viewB.SetPosition(new TextPosition(2, 4));

        var contentEvents = new List<EditorDocumentContentChangedEvent>();
        buffer.ContentChanged += e => contentEvents.Add(e);

        // Convert once from 0-based VS Code API range to 1-based protocol/Arc range.
        var oneBasedRange = TextCoordinateConverter.ToOneBased(
            new ZeroBasedRange(new ZeroBasedPosition(0, 3), new ZeroBasedPosition(0, 4)));

        var request = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Source = "workspace.applyEdit",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                    uri,
                    new WorkspaceTextEdit(oneBasedRange, "新"),
                    ExpectedDocumentVersion: adapter.HostMirrorVersion,
                    UndoGroupId: "grp-1")),
            ],
        };

        var result = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
        left.Frame();
        right.Frame();

        Assert.True(result.Applied);
        Assert.True(result.Changed);
        var outcome = Assert.Single(result.Targets);
        Assert.True(outcome.VersionVerified);
        Assert.Equal(1, outcome.ExpectedHostMirrorVersion);
        Assert.Equal("a😀新\nsecond", buffer.GetText());
        Assert.Equal("a😀新\nsecond", viewA.GetText());
        Assert.Equal("a😀新\nsecond", viewB.GetText());
        Assert.Equal("a😀新\nsecond", copy.Text);
        Assert.True(copy.Dirty);
        Assert.Equal(new TextPosition(1, 1), viewA.GetPosition());
        Assert.Equal(new TextPosition(2, 4), viewB.GetPosition());
        Assert.True(viewA.CanUndo);
        Assert.True(viewB.CanUndo);

        var evt = Assert.Single(contentEvents);
        var delta = Assert.Single(evt.Changes);
        Assert.Equal(3, delta.RangeOffset);
        Assert.Equal(1, delta.RangeLength);
        Assert.Equal("新", delta.Text);

        // Sync host mirror to reflect applied change, then replay stale request -> must reject.
        adapter.SyncHostMirror();
        var replay = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
        Assert.False(replay.Applied);
        Assert.Equal(WorkspaceEditFailureReason.VersionMismatch, replay.FailureReason);
        Assert.True(replay.RequiresResync);
        Assert.Equal("a😀新\nsecond", buffer.GetText());
        Assert.Equal("a😀新\nsecond", viewA.GetText());
        Assert.Equal("a😀新\nsecond", viewB.GetText());
        Assert.Single(contentEvents);

        // Single undo from right view restores both views and WorkingCopy.
        Assert.True(viewB.Undo());
        left.Frame();
        right.Frame();
        Assert.Equal("a😀中\nsecond", buffer.GetText());
        Assert.Equal("a😀中\nsecond", viewA.GetText());
        Assert.Equal("a😀中\nsecond", viewB.GetText());
        Assert.Equal("a😀中\nsecond", copy.Text);
        Assert.Equal(initialAlt, buffer.AlternativeVersion);
        Assert.False(copy.Dirty);
        Assert.False(viewA.CanUndo);
        Assert.False(viewB.CanUndo);
        Assert.True(viewA.CanRedo);
        Assert.True(viewB.CanRedo);

        // Single redo from left view re-applies across both views and WorkingCopy.
        Assert.True(viewA.Redo());
        left.Frame();
        right.Frame();
        Assert.Equal("a😀新\nsecond", buffer.GetText());
        Assert.Equal("a😀新\nsecond", viewA.GetText());
        Assert.Equal("a😀新\nsecond", viewB.GetText());
        Assert.Equal("a😀新\nsecond", copy.Text);
        Assert.True(copy.Dirty);
        Assert.Empty(left.Diagnostics);
        Assert.Empty(right.Diagnostics);
    }

    [Fact]
    public async Task MixedSupportedAndUnsupportedOperationsRejectEntireBatchWithZeroSideEffects()
    {
        var path = PathIn("mixed.txt");
        var initialBytes = new UTF8Encoding(false).GetBytes("hello world");
        await File.WriteAllBytesAsync(path, initialBytes);
        var documents = new Documents(new LocalTextFiles());
        var copy = await documents.OpenAsync(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copy.Path));
        using var buffer = new EditorDocument(uri, copy.Text);
        var adapter = new ArcDocumentAdapter("win-1", copy, buffer);
        var resolver = new TestResolver();
        resolver.AddDocument(adapter);

        int events = 0;
        buffer.ContentChanged += _ => events++;

        var unsupportedKinds = new[]
        {
            WorkspaceEditOperationKind.ResourceCreate,
            WorkspaceEditOperationKind.ResourceDelete,
            WorkspaceEditOperationKind.ResourceRename,
            WorkspaceEditOperationKind.NotebookCellEdit,
            WorkspaceEditOperationKind.SnippetTextEdit,
            WorkspaceEditOperationKind.StagedEdit,
            WorkspaceEditOperationKind.Unsupported,
        };

        foreach (var kind in unsupportedKinds)
        {
            var request = new WorkspaceEditRequest
            {
                WindowId = "win-1",
                Operations =
                [
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                        uri,
                        new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 6), "HELLO"),
                        ExpectedDocumentVersion: adapter.HostMirrorVersion)),
                    WorkspaceEditOperation.Unsupported(kind, uri, $"unsupported {kind}"),
                ],
            };

            var result = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
            Assert.False(result.Applied);
            Assert.Equal(WorkspaceEditFailureReason.UnsupportedOperation, result.FailureReason);
            Assert.Equal(1, result.FailedOperationIndex);
            Assert.Equal("hello world", buffer.GetText());
            Assert.Equal("hello world", copy.Text);
            Assert.False(copy.Dirty);
            Assert.False(buffer.CanUndo);
            Assert.Equal(0, events);
            Assert.Equal(initialBytes, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task MultiDocumentBatchPreflightPreventsPartialWriteAcrossDocuments()
    {
        var pathA = PathIn("a.txt");
        var pathB = PathIn("b.txt");
        await File.WriteAllTextAsync(pathA, "alpha", new UTF8Encoding(false));
        await File.WriteAllTextAsync(pathB, "a😀中", new UTF8Encoding(false));

        var documents = new Documents(new LocalTextFiles());
        var copyA = await documents.OpenAsync(pathA);
        var copyB = await documents.OpenAsync(pathB);
        var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copyA.Path));
        var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copyB.Path));

        using var docA = new EditorDocument(uriA, copyA.Text);
        using var docB = new EditorDocument(uriB, copyB.Text);
        var adapterA = new ArcDocumentAdapter("win-1", copyA, docA);
        var adapterB = new ArcDocumentAdapter("win-1", copyB, docB);
        var resolver = new TestResolver();
        resolver.AddDocument(adapterA);
        resolver.AddDocument(adapterB);

        int eventsA = 0;
        int eventsB = 0;
        docA.ContentChanged += _ => eventsA++;
        docB.ContentChanged += _ => eventsB++;

        // Doc A edit is valid, Doc B edit splits UTF-16 surrogate pair at (1, 3).
        var request = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                    uriA,
                    new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 6), "ALPHA"),
                    ExpectedDocumentVersion: adapterA.HostMirrorVersion)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                    uriB,
                    new WorkspaceTextEdit(new OneBasedRange(1, 3, 1, 4), "X"),
                    ExpectedDocumentVersion: adapterB.HostMirrorVersion)),
            ],
        };

        var result = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
        Assert.False(result.Applied);
        Assert.Equal(WorkspaceEditFailureReason.SurrogatePairBoundary, result.FailureReason);
        Assert.Equal(uriB, result.FailedResource);
        Assert.Equal(1, result.FailedOperationIndex);

        // Neither Doc A nor Doc B was mutated.
        Assert.Equal("alpha", docA.GetText());
        Assert.Equal("a😀中", docB.GetText());
        Assert.Equal(1, docA.Version);
        Assert.Equal(1, docB.Version);
        Assert.False(docA.CanUndo);
        Assert.False(docB.CanUndo);
        Assert.Equal(0, eventsA);
        Assert.Equal(0, eventsB);
    }

    [Fact]
    public async Task TextEditorEditTargetsSourceViewNotActiveEditorAndPreservesOptions()
    {
        var pathA = PathIn("left.txt");
        var pathB = PathIn("right.txt");
        await File.WriteAllTextAsync(pathA, "one\ntwo", new UTF8Encoding(false));
        await File.WriteAllTextAsync(pathB, "other", new UTF8Encoding(false));

        var documents = new Documents(new LocalTextFiles());
        var copyA = await documents.OpenAsync(pathA);
        var copyB = await documents.OpenAsync(pathB);
        var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copyA.Path));
        var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copyB.Path));

        using var docA = new EditorDocument(uriA, copyA.Text);
        using var docB = new EditorDocument(uriB, copyB.Text);
        var adapterA = new ArcDocumentAdapter("win-1", copyA, docA);
        var adapterB = new ArcDocumentAdapter("win-1", copyB, docB);
        var resolver = new TestResolver();
        resolver.AddDocument(adapterA);
        resolver.AddDocument(adapterB);
        resolver.BindEditor("editor-left", adapterA);
        resolver.BindEditor("editor-right", adapterB);

        // Active editor switched to editor-right, but request came from editor-left.
        var req = WorkspaceEditRequest.FromTextEditorEdit(
            windowId: "win-1",
            editorId: "editor-left",
            resource: uriA,
            documentVersionId: adapterA.HostMirrorVersion,
            edits: [new WorkspaceTextEdit(new OneBasedRange(2, 1, 2, 4), "TWO")],
            undoStopBefore: true,
            undoStopAfter: true,
            setEndOfLine: WorkspaceEditEndOfLine.Crlf);

        var result = WorkspaceEditTransactionCoordinator.Execute(req, resolver);
        Assert.True(result.Applied);
        Assert.True(result.Changed);
        Assert.Equal("one\r\nTWO", docA.GetText());
        Assert.Equal("\r\n", docA.EndOfLine);
        Assert.Equal("other", docB.GetText());

        // Single undo reverts both text and EOL on docA.
        Assert.True(docA.Undo());
        Assert.Equal("one\ntwo", docA.GetText());
        Assert.Equal("\n", docA.EndOfLine);

        // Once the originating editor closes/unbinds, TextEditor.edit is rejected.
        resolver.UnbindEditor("editor-left");
        var closedReq = WorkspaceEditRequest.FromTextEditorEdit(
            windowId: "win-1",
            editorId: "editor-left",
            resource: uriA,
            documentVersionId: adapterA.HostMirrorVersion,
            edits: [new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "ONE")]);
        var closedResult = WorkspaceEditTransactionCoordinator.Execute(closedReq, resolver);
        Assert.False(closedResult.Applied);
        Assert.Equal(WorkspaceEditFailureReason.TargetNotFound, closedResult.FailureReason);
    }

    [Fact]
    public async Task UnversionedWorkspaceEditDoesNotFabricateVersionAndGuardsWindowPermissionAndMirrorSync()
    {
        var path = PathIn("policy.txt");
        await File.WriteAllTextAsync(path, "abc", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var copy = await documents.OpenAsync(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copy.Path));

        using var doc = new EditorDocument(uri, copy.Text);
        var adapter = new ArcDocumentAdapter("win-1", copy, doc);
        var resolver = new TestResolver();
        resolver.AddDocument(adapter);

        // Wrong window rejected.
        var wrongWindow = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-2",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "A"), 1))],
        }, resolver);
        Assert.False(wrongWindow.Applied);
        Assert.Equal(WorkspaceEditFailureReason.WindowMismatch, wrongWindow.FailureReason);

        // Read-only rejected.
        adapter.IsWritable = false;
        var ro = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "A"), 1))],
        }, resolver);
        Assert.False(ro.Applied);
        Assert.Equal(WorkspaceEditFailureReason.ReadOnly, ro.FailureReason);
        adapter.IsWritable = true;

        // NUL and mixed EOL rejected before hitting document.
        var nul = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "A\0B"), 1))],
        }, resolver);
        Assert.False(nul.Applied);
        Assert.Equal(WorkspaceEditFailureReason.InvalidText, nul.FailureReason);

        var mixedEol = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "a\r\nb\nc"), 1))],
        }, resolver);
        Assert.False(mixedEol.Applied);
        Assert.Equal(WorkspaceEditFailureReason.InvalidEndOfLine, mixedEol.FailureReason);

        // Strict mode rejects missing version instead of fabricating it.
        var strictMissing = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            RequireExpectedVersion = true,
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "A"), ExpectedDocumentVersion: null))],
        }, resolver);
        Assert.False(strictMissing.Applied);
        Assert.Equal(WorkspaceEditFailureReason.MissingExpectedVersion, strictMissing.FailureReason);

        // Non-strict workspace edit with null version succeeds while explicitly reporting VersionVerified == false.
        var unversioned = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            RequireExpectedVersion = false,
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "A"), ExpectedDocumentVersion: null))],
        }, resolver);
        Assert.True(unversioned.Applied);
        var targetOutcome = Assert.Single(unversioned.Targets);
        Assert.False(targetOutcome.VersionVerified);
        Assert.Null(targetOutcome.ExpectedHostMirrorVersion);
        Assert.Equal("Abc", doc.GetText());

        // Now host mirror is behind EditorDocument (unsynchronized): next edit must fail with MirrorOutOfSync + RequiresResync.
        var unsynced = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 2, 1, 3), "B"), ExpectedDocumentVersion: 1))],
        }, resolver);
        Assert.False(unsynced.Applied);
        Assert.Equal(WorkspaceEditFailureReason.MirrorOutOfSync, unsynced.FailureReason);
        Assert.True(unsynced.RequiresResync);
        Assert.Equal("Abc", doc.GetText());
    }

    [Fact]
    public async Task SaveInterleavedWithBatchEditRetainsNewerDirtyVersionAndUndoHistory()
    {
        var store = new ControlledTextFiles("v0");
        var documents = new Documents(store);
        var copy = await documents.OpenAsync(PathIn("interleave.txt"));
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(copy.Path));

        using var doc = new EditorDocument(uri, copy.Text);
        var adapter = new ArcDocumentAdapter("win-1", copy, doc);
        var resolver = new TestResolver();
        resolver.AddDocument(adapter);

        // Batch 1 -> v1, start saving v1 (held in flight).
        var b1 = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 3), "v1"), adapter.HostMirrorVersion))],
        }, resolver);
        Assert.True(b1.Applied);
        adapter.SyncHostMirror();
        Assert.Equal("v1", copy.Text);
        Assert.True(copy.Dirty);

        var saveV1 = copy.SaveAsync();
        await store.WriteStarted.Task;

        // Batch 2 -> v2 while v1 save is still in flight.
        var b2 = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = [WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uri, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 3), "v2"), adapter.HostMirrorVersion))],
        }, resolver);
        Assert.True(b2.Applied);
        adapter.SyncHostMirror();
        Assert.Equal("v2", doc.GetText());
        Assert.Equal("v2", copy.Text);

        // Complete v1 save -> WorkingCopy must retain newer v2 text and remain dirty.
        store.AllowWrite.TrySetResult();
        await saveV1;
        Assert.Equal("v1", copy.Saved.Text);
        Assert.Equal("v2", copy.Text);
        Assert.Equal("v2", doc.GetText());
        Assert.True(copy.Dirty);

        // Single undo steps back to v1 (matching Saved -> Dirty becomes false).
        Assert.True(doc.Undo());
        Assert.Equal("v1", doc.GetText());
        Assert.Equal("v1", copy.Text);
        Assert.False(copy.Dirty);
    }

    [Fact]
    public async Task StaleEditFromClosedSessionIsRejectedAfterReopeningSameUriWithZeroSideEffects()
    {
        var path = PathIn("reopen-stale.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        long oldSessionId;
        int oldVersion;
        using (var firstLease = await documents.AcquireLeaseAsync(path, DocumentLeaseKind.View))
        using (var firstDoc = new EditorDocument(uri, firstLease.Document.Text))
        {
            oldSessionId = firstLease.Document.DocumentId;
            oldVersion = firstDoc.Version;
            Assert.Equal(DocumentReleaseStatus.Released, firstLease.Release());
        }

        // Reopen the same URI -> new WorkingCopy & EditorDocument both start back at version 1,
        // but SessionId is distinct.
        using var secondLease = await documents.AcquireLeaseAsync(path, DocumentLeaseKind.View);
        using var secondDoc = new EditorDocument(uri, secondLease.Document.Text);
        Assert.NotEqual(oldSessionId, secondLease.Document.DocumentId);
        Assert.Equal(oldVersion, secondDoc.Version);

        var adapter = new ArcDocumentAdapter("win-1", secondLease.Document, secondDoc, secondLease.Document.DocumentId);
        var resolver = new TestResolver();
        resolver.AddDocument(adapter);

        int events = 0;
        secondDoc.ContentChanged += _ => events++;

        var staleRequest = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                    uri,
                    new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 9), "CORRUPTED"),
                    ExpectedDocumentVersion: oldVersion,
                    ExpectedSessionId: oldSessionId)),
            ],
        };

        var result = WorkspaceEditTransactionCoordinator.Execute(staleRequest, resolver);
        Assert.False(result.Applied);
        Assert.Equal(WorkspaceEditFailureReason.SessionMismatch, result.FailureReason);
        Assert.True(result.RequiresResync);
        Assert.Equal("original", secondDoc.GetText());
        Assert.Equal("original", secondLease.Document.Text);
        Assert.False(secondLease.Document.Dirty);
        Assert.False(secondDoc.CanUndo);
        Assert.Equal(0, events);
    }

    public void Dispose()
    {
        try { workspace.Delete(true); }
        catch { }
    }

    private sealed class ArcDocumentAdapter : IWorkspaceEditDocument
    {
        private readonly WorkingCopy workingCopy;
        private readonly EditorDocument document;
        private int syncedArcVersion;

        public ArcDocumentAdapter(string windowId, WorkingCopy workingCopy, EditorDocument document, long sessionId = 0)
        {
            WindowId = windowId;
            SessionId = sessionId;
            this.workingCopy = workingCopy;
            this.document = document;
            HostMirrorVersion = document.Version;
            syncedArcVersion = document.Version;
            this.document.Changed += OnDocumentChanged;
        }

        public Uri CanonicalUri => document.Resource;
        public string WindowId { get; }
        public long SessionId { get; }
        public bool IsDisposed => document.IsDisposed;
        public bool IsWritable { get; set; } = true;
        public int HostMirrorVersion { get; private set; }
        public int WorkingCopyVersion => workingCopy.Version;
        public int EditorDocumentVersion => document.Version;
        public bool IsMirrorSynchronized => !document.IsDisposed && syncedArcVersion == document.Version;
        public WorkspaceEditEndOfLine EndOfLine =>
            document.EndOfLineSequence == EndOfLineSequence.CRLF ? WorkspaceEditEndOfLine.Crlf : WorkspaceEditEndOfLine.Lf;

        public void SyncHostMirror()
        {
            HostMirrorVersion = document.Version;
            syncedArcVersion = document.Version;
        }

        public WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch)
        {
            var result = document.ValidateEdits(ToArcBatch(batch));
            return result.IsValid
                ? WorkspaceEditValidationResult.Valid()
                : WorkspaceEditValidationResult.Invalid(MapReason(result.FailureReason), result.Message ?? "Invalid edit", result.FailedEditIndex);
        }

        public WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch)
        {
            var result = document.ApplyEdits(ToArcBatch(batch));
            return new WorkspaceEditCommitResult(
                result.Applied,
                result.Changed,
                result.VersionBefore,
                result.VersionAfter,
                result.AlternativeVersionAfter,
                MapReason(result.FailureReason),
                result.Message,
                result.FailedEditIndex);
        }

        public bool TryRollbackLastCommit() => !document.IsDisposed && document.Undo();

        private void OnDocumentChanged()
        {
            if (!document.IsDisposed)
            {
                workingCopy.Edit(document.GetText());
            }
        }

        private static EditorDocumentEditBatch ToArcBatch(WorkspaceEditDocumentBatch batch)
        {
            var edits = new EditorDocumentEdit[batch.Edits.Count];
            for (int i = 0; i < batch.Edits.Count; i++)
            {
                var e = batch.Edits[i];
                edits[i] = new EditorDocumentEdit(
                    e.Range.StartLineNumber,
                    e.Range.StartColumn,
                    e.Range.EndLineNumber,
                    e.Range.EndColumn,
                    e.Text,
                    e.ForceMoveMarkers);
            }

            return new EditorDocumentEditBatch(batch.ExpectedArcVersion, edits)
            {
                UndoStopBefore = batch.UndoStopBefore,
                UndoStopAfter = batch.UndoStopAfter,
                SetEndOfLine = batch.SetEndOfLine switch
                {
                    WorkspaceEditEndOfLine.Lf => EndOfLineSequence.LF,
                    WorkspaceEditEndOfLine.Crlf => EndOfLineSequence.CRLF,
                    _ => null,
                },
                Source = batch.Source,
                UndoGroupId = batch.UndoGroupId,
            };
        }

        private static WorkspaceEditFailureReason MapReason(EditorDocumentEditFailureReason reason) => reason switch
        {
            EditorDocumentEditFailureReason.None => WorkspaceEditFailureReason.None,
            EditorDocumentEditFailureReason.Disposed => WorkspaceEditFailureReason.TargetDisposed,
            EditorDocumentEditFailureReason.ReadOnly => WorkspaceEditFailureReason.ReadOnly,
            EditorDocumentEditFailureReason.VersionMismatch => WorkspaceEditFailureReason.VersionMismatch,
            EditorDocumentEditFailureReason.InvalidRange => WorkspaceEditFailureReason.InvalidRange,
            EditorDocumentEditFailureReason.SurrogatePairBoundary => WorkspaceEditFailureReason.SurrogatePairBoundary,
            EditorDocumentEditFailureReason.OverlappingRanges => WorkspaceEditFailureReason.OverlappingRanges,
            EditorDocumentEditFailureReason.InvalidText => WorkspaceEditFailureReason.InvalidText,
            EditorDocumentEditFailureReason.InvalidEndOfLine => WorkspaceEditFailureReason.InvalidEndOfLine,
            _ => WorkspaceEditFailureReason.CommitFailed,
        };
    }

    private sealed class TestResolver : IWorkspaceEditTargetResolver
    {
        private readonly Dictionary<string, IWorkspaceEditDocument> byUri = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IWorkspaceEditDocument> byEditor = new(StringComparer.Ordinal);

        public void AddDocument(IWorkspaceEditDocument doc) =>
            byUri[WorkspaceEditTransactionCoordinator.CanonicalUriKey(doc.CanonicalUri)] = doc;

        public void BindEditor(string editorId, IWorkspaceEditDocument doc) => byEditor[editorId] = doc;
        public void UnbindEditor(string editorId) => byEditor.Remove(editorId);

        public IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri) =>
            byUri.GetValueOrDefault(WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri));

        public IWorkspaceEditDocument? ResolveByEditorId(string editorId) =>
            byEditor.GetValueOrDefault(editorId);
    }

    private sealed class ControlledTextFiles(string initialText) : ITextFiles
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile(initialText, new UTF8Encoding(false), "\n", "fp-0"));

        public async Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default)
        {
            WriteStarted.TrySetResult();
            await AllowWrite.Task.WaitAsync(cancellation);
            return baseline with { Text = text, Fingerprint = $"fp-{text}" };
        }
    }
}
