using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class EditorLifetimeTests : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("awacode-lifetime-");
    private string PathIn(string name) => Path.Combine(workspace.FullName, name);

    [Fact]
    public async Task RemountPreservesIndependentDirectionalMultiSelectionsAndUndoHistory()
    {
        var path = PathIn("remount.txt");
        await File.WriteAllTextAsync(path, "a😀中\nsecond line\nthird line", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var leaseA = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var leaseB = registry.TryAcquireLease(leaseA.Session, DocumentLeaseKind.View)!;
        var session = leaseA.Session;

        // Make a batch edit so undo history exists before remounting.
        Assert.True(session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(3, 1, 3, 6, "THIRD")])).Applied);

        var groupA = new EditorGroup();
        var groupB = new EditorGroup();
        var tabA = new EditorTab(session, groupA) { Lease = leaseA };
        var tabB = new EditorTab(session, groupB) { Lease = leaseB };
        var minimap = new State<bool>(true);
        var wrap = new State<bool>(false);

        using var hostB = new ArcTestHost();
        hostB.Mount(new EditorPane(tabB, minimap, wrap));
        tabB.ApplySelections(
        [
            new ExtensionSelection(2, 2, 2, 7),
            new ExtensionSelection(3, 1, 3, 6),
        ], "api");

        // Mount tabA, set a backwards directional selection over "中" (col 5 -> col 4), then unmount & remount.
        using (var hostA1 = new ArcTestHost())
        {
            hostA1.Mount(new EditorPane(tabA, minimap, wrap));
            Assert.Equal(1, tabA.ViewGeneration);
            tabA.View!.SetSelections([new EditorSelection(1, 5, 1, 4)], "api");
            hostA1.Frame();
            Assert.Equal(2, session.Buffer.ViewCount);
        }

        // After hostA1 unmounts, tabA.View is cleared, but captured selection survives.
        Assert.Null(tabA.View);
        Assert.Equal(1, session.Buffer.ViewCount);
        var capturedA = Assert.Single(tabA.Selections);
        Assert.Equal(new ExtensionSelection(1, 5, 1, 4), capturedA);

        using (var hostA2 = new ArcTestHost())
        {
            hostA2.Mount(new EditorPane(tabA, minimap, wrap));
            Assert.Equal(2, tabA.ViewGeneration);
            Assert.NotNull(tabA.View);
            var restored = Assert.Single(tabA.View!.GetSelections());
            Assert.Equal(new EditorSelection(1, 5, 1, 4), restored);

            // Tab B's independent multi-selections remain untouched.
            var liveB = tabB.View!.GetSelections();
            Assert.Equal(2, liveB.Count);
            Assert.Equal(new EditorSelection(2, 2, 2, 7), liveB[0]);
            Assert.Equal(new EditorSelection(3, 1, 3, 6), liveB[1]);

            // Shared undo history survived remount with zero SetText reset.
            Assert.True(tabA.View.Undo());
            Assert.Equal("a😀中\nsecond line\nthird line", session.Buffer.GetText());
            Assert.Equal("a😀中\nsecond line\nthird line", tabB.View.GetText());
            Assert.Empty(hostA2.Diagnostics);
        }

        Assert.Equal(DocumentReleaseStatus.StillLeased, leaseA.Release());
        Assert.Equal(DocumentReleaseStatus.Released, leaseB.Release());
        Assert.Empty(hostB.Diagnostics);
    }

    [Fact]
    public async Task SplitMoveAcquiresTargetLeaseBeforeReleasingSourceAndPreservesViewStateAndHistory()
    {
        var path = PathIn("move.txt");
        await File.WriteAllTextAsync(path, "one\ntwo\nthree", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var sourceLease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var session = sourceLease.Session;
        Assert.True(session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(2, 1, 2, 4, "TWO")])).Applied);

        var sourceTab = new EditorTab(session, new EditorGroup()) { Lease = sourceLease };
        var minimap = new State<bool>(true);
        var wrap = new State<bool>(false);

        using var sourceHost = new ArcTestHost();
        sourceHost.Mount(new EditorPane(sourceTab, minimap, wrap));
        sourceTab.View!.SetSelections([new EditorSelection(3, 2, 3, 5)], "api");
        sourceHost.Frame();

        // Simulate move: capture view state -> acquire target lease FIRST -> restore -> release source lease.
        var snapshot = sourceTab.CaptureViewState();
        var targetLease = registry.TryAcquireLease(session, DocumentLeaseKind.View);
        Assert.NotNull(targetLease);
        Assert.Equal(2, registry.GetLeaseCount(session));

        var targetTab = new EditorTab(session, new EditorGroup()) { Lease = targetLease };
        targetTab.RestoreViewState(snapshot);

        Assert.Equal(DocumentReleaseStatus.StillLeased, sourceLease.Release());
        Assert.Equal(1, registry.GetLeaseCount(session));
        Assert.False(session.IsDisposed);

        using var targetHost = new ArcTestHost();
        targetHost.Mount(new EditorPane(targetTab, minimap, wrap));
        var restored = Assert.Single(targetTab.View!.GetSelections());
        Assert.Equal(new EditorSelection(3, 2, 3, 5), restored);

        // Undo works on moved view and reverts edit made prior to move.
        Assert.True(targetTab.View.Undo());
        Assert.Equal("one\ntwo\nthree", session.Buffer.GetText());
        Assert.Equal(DocumentReleaseStatus.Released, targetLease!.Release());
        Assert.True(session.IsDisposed);
    }

    [Fact]
    public async Task StaleUnmountNeverClearsNewlyAttachedViewAndLastViewDefersModelDisposal()
    {
        var path = PathIn("stale-unmount.txt");
        await File.WriteAllTextAsync(path, "hello", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var lease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var session = lease.Session;
        var tab = new EditorTab(session, new EditorGroup()) { Lease = lease };
        var minimap = new State<bool>(true);
        var wrap = new State<bool>(false);

        using var host1 = new ArcTestHost();
        host1.Mount(new EditorPane(tab, minimap, wrap));
        var oldEditor = tab.View!;
        Assert.NotNull(oldEditor);

        using var host2 = new ArcTestHost();
        var newEditor = new CodeEditor(session.Buffer);
        host2.Mount(newEditor);
        tab.AttachView(newEditor);
        Assert.Same(newEditor, tab.View);

        // Old unmount runs after new attachment -> must not clear tab.View.
        tab.DetachView(oldEditor);
        Assert.Same(newEditor, tab.View);

        // Releasing last lease while views are still mounted marks session/document disposed
        // without crashing mounted views; model disposal completes after last view unmounts.
        Assert.Equal(DocumentReleaseStatus.Released, lease.Release());
        Assert.True(session.IsDisposed);
        Assert.True(session.Buffer.IsDisposed);
    }

    [Fact]
    public async Task EditorPaneRightClickCapturesTargetContextSnapshotBeforeFocusShift()
    {
        var path = PathIn("ctx.txt");
        await File.WriteAllTextAsync(path, "alpha\nbeta", new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var lease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var session = lease.Session;
        var tab = new EditorTab(session, new EditorGroup()) { Lease = lease };
        var minimap = new State<bool>(true);
        var wrap = new State<bool>(false);

        EditorPaneContextRequest? captured = null;
        var focusEvents = new List<bool>();
        var pane = new EditorPane(tab, minimap, wrap)
        {
            IsActiveTab = _ => false,
            OnContextMenuRequested = req => captured = req,
            OnFocusChanged = (_, focused) => focusEvents.Add(focused),
        };

        using var host = new ArcTestHost();
        host.Mount(pane);
        tab.ApplySelections([new ExtensionSelection(1, 1, 1, 6)], "api");
        host.Frame();

        var editorElement = host.FindAll(e => e.GetAttribute("data-slot") == "arc-code-editor").Single();
        var box = editorElement.GetBoundingClientRect();
        var clickPoint = new Point(box.X + 20, box.Y + 20);
        host.PointerDown(clickPoint, PointerButtons.Right);
        host.PointerUp(clickPoint, PointerButtons.Right);
        host.Frame();

        Assert.NotNull(captured);
        Assert.Same(tab, captured!.Tab);
        Assert.Equal(tab.EditorId, captured.EditorId);
        Assert.Equal(session.SessionId, captured.SessionId);
        Assert.Equal(tab.ViewGeneration, captured.ViewGeneration);
        Assert.False(captured.WasActiveView);
        Assert.False(captured.IsReadOnly);
        Assert.True(captured.HasSelection);

        tab.View!.FocusEditor();
        host.Frame();
        Assert.True(tab.IsFocused);
        Assert.Contains(true, focusEvents);
        Assert.Equal(DocumentReleaseStatus.Released, lease.Release());
    }

    [Fact]
    public async Task RemountPreservesIndependentScrollAndCollapsedFoldingRanges()
    {
        var sb = new StringBuilder();
        sb.AppendLine("void BlockOne() {");
        for (int i = 1; i <= 10; i++)
            sb.AppendLine($"    var a{i} = {i};");
        sb.AppendLine("}");
        for (int i = 1; i <= 180; i++)
            sb.AppendLine($"// filler line {i}");

        var path = PathIn("scroll-fold.cs");
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(false));
        var documents = new Documents(new LocalTextFiles());
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var leaseA = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var leaseB = registry.TryAcquireLease(leaseA.Session, DocumentLeaseKind.View)!;
        var session = leaseA.Session;
        var tabA = new EditorTab(session, new EditorGroup()) { Lease = leaseA };
        var tabB = new EditorTab(session, new EditorGroup()) { Lease = leaseB };
        var minimap = new State<bool>(true);
        var wrap = new State<bool>(false);

        using var hostB = new ArcTestHost();
        hostB.Mount(new EditorPane(tabB, minimap, wrap));
        hostB.Frame();
        var siblingSelection = new EditorSelection(2, 5, 2, 10);
        tabB.View!.SetSelections([siblingSelection], "api");
        hostB.Frame();

        // Perform a shared edit before remount to prove remount + RestoreViewState never resets undo/redo history.
        var originalText = session.Buffer.GetText();
        var editResult = session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(120, 1, 120, 1, "// edited-before-remount ")]));
        Assert.True(editResult.Applied);
        var editedText = session.Buffer.GetText();
        var versionAfterEdit = session.Buffer.Version;

        CodeEditorViewState beforeUnmount;
        var expectedSelections = new[]
        {
            new EditorSelection(120, 15, 120, 4), // directed RTL primary selection
            new EditorSelection(121, 2, 121, 9),  // secondary LTR selection
        };
        using (var hostA1 = new ArcTestHost())
        {
            hostA1.Mount(new EditorPane(tabA, minimap, wrap));
            // Fold block starting at line 1, scroll down, and set directed multi-selections independently of tabB.
            tabA.View!.FocusEditor();
            hostA1.Frame();
            tabA.View.SetPosition(new TextPosition(1, 1));
            await tabA.View.ExecuteCommand("editor.fold");
            tabA.View.RevealLineInCenter(120);
            hostA1.AdvanceClock(500);
            hostA1.Frame();
            tabA.View.SetSelections(expectedSelections, "api");
            hostA1.Frame();

            beforeUnmount = tabA.View.CaptureViewState()!;
            Assert.NotNull(beforeUnmount);
            Assert.True(beforeUnmount.FirstVisiblePosition.LineNumber > 50);
            Assert.NotEmpty(beforeUnmount.CollapsedFoldRanges);
            Assert.Equal(expectedSelections, beforeUnmount.Selections);
        }

        // Remount tabA in a fresh host -> directed multi-selections, scroll position, collapsed folds, AND shared undo history must be preserved!
        using (var hostA2 = new ArcTestHost())
        {
            hostA2.Mount(new EditorPane(tabA, minimap, wrap));
            hostA2.Frame();

            var afterRemount = tabA.View!.CaptureViewState()!;
            Assert.NotNull(afterRemount);
            Assert.Equal(beforeUnmount.FirstVisiblePosition.LineNumber, afterRemount.FirstVisiblePosition.LineNumber);
            Assert.Equal(beforeUnmount.CollapsedFoldRanges, afterRemount.CollapsedFoldRanges);
            Assert.Equal(beforeUnmount.Selections, afterRemount.Selections);
            Assert.Equal(SelectionDirection.RightToLeft, afterRemount.Selections[0].Direction);
            Assert.Equal(SelectionDirection.LeftToRight, afterRemount.Selections[1].Direction);

            // Sibling split view tabB remains independently at top with no folds and its own selection.
            var stateB = tabB.View!.CaptureViewState()!;
            Assert.Equal(1, stateB.FirstVisiblePosition.LineNumber);
            Assert.Empty(stateB.CollapsedFoldRanges);
            Assert.Equal([siblingSelection], stateB.Selections);

            // Shared EditorDocument version & undo/redo stack stayed intact across remount + RestoreViewState.
            Assert.Equal(versionAfterEdit, session.Buffer.Version);
            Assert.Equal(editedText, session.Buffer.GetText());
            Assert.True(tabA.View.CanUndo);
            Assert.True(tabB.View.CanUndo);

            Assert.True(tabA.View.Undo());
            Assert.Equal(originalText, session.Buffer.GetText());
            Assert.Equal(originalText, tabB.View.GetText());

            Assert.True(tabB.View.Redo());
            Assert.Equal(editedText, session.Buffer.GetText());
            Assert.Equal(editedText, tabA.View.GetText());
        }

        Assert.Equal(DocumentReleaseStatus.StillLeased, leaseA.Release());
        Assert.Equal(DocumentReleaseStatus.Released, leaseB.Release(discard: true));
    }

    public void Dispose()
    {
        try { workspace.Delete(true); }
        catch { }
    }
}
