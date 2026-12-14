using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class EditorSnapshotTests
{
    private sealed class Files : ITextFiles
    {
        public TaskCompletionSource AllowWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile("a\n\U0001f680", Encoding.UTF8, "\n", "before"));

        public async Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default)
        {
            await AllowWrite.Task.WaitAsync(cancellation);
            return baseline with { Text = text };
        }
    }

    private static async Task<EditorSession> Open(Files files) =>
        new(await new Documents(files).OpenAsync(Path.Combine(Path.GetTempPath(), "editor-test.txt")));

    private static void Edit(EditorSession s, string text, int endColumn = 1) =>
        s.Buffer.ApplyEdits(new EditorDocumentEditBatch(s.Buffer.Version, [new EditorDocumentEdit(1, 1, 1, endColumn, text)]));

    [Fact]
    public async Task EqualLengthReplacementsUndoAndEolPreserveNormalizedVersions()
    {
        using var s = await Open(new Files());
        Edit(s, "b", 2);
        Edit(s, "c", 2);
        Assert.Equal(3, s.Document.Version);
        Assert.True(s.Document.Dirty);
        Assert.True(s.Buffer.Undo());
        Assert.True(s.Buffer.Undo());
        Assert.False(s.Document.Dirty);
        var baseline = s.Document.CaptureSnapshot();
        s.Buffer.ApplyEdits(new EditorDocumentEditBatch(s.Buffer.Version, []) { SetEndOfLine = EndOfLineSequence.CRLF });
        Assert.Equal("\r\n", s.Buffer.EndOfLine);
        Assert.Equal(baseline, s.Document.CaptureSnapshot());
        var changes = new List<WorkingCopyChange>();
        s.Document.Changed += changes.Add;
        Edit(s, "x\ny");
        var change = Assert.Single(changes);
        Assert.Equal(baseline.Text, change.PreviousText);
        Assert.Equal("x\nya\n\U0001f680", change.CurrentText);
        Assert.Equal(MirrorExtent.FromText(change.CurrentText), MirrorExtent.Capture(s.Buffer));
    }

    [Fact]
    public async Task EditsDuringSaveRemainDirtyUntilUndo()
    {
        var files = new Files();
        using var s = await Open(files);
        Edit(s, "first");
        var saving = s.Document.SaveAsync();
        Edit(s, "second");
        files.AllowWrite.SetResult();
        await saving;
        Assert.Equal("firsta\n\U0001f680", s.Document.Saved.Text);
        Assert.True(s.Document.Dirty);
        Assert.True(s.Buffer.Undo());
        Assert.False(s.Document.Dirty);
        Assert.True(s.Buffer.Redo());
        s.Dispose();
        Assert.Equal("secondfirsta\n\U0001f680", s.Document.Text);
    }

    [Fact]
    public async Task BacklogCoalescesToOneVersionedSnapshotAndRespectsSaveBoundaries()
    {
        using var s = await Open(new Files());
        var queue = new DocumentSyncQueue();
        var pending = new List<DocumentSyncQueue.Pending>();
        s.ContentChanged += (session, e) => { if (queue.Push(session, e) is { } item) pending.Add(item); };
        for (int i = 0; i < 200; i++) Edit(s, "x");
        Assert.Equal(DocumentSyncQueue.MaxDeltas + 1, pending.Count);
        var flush = pending[^1];
        Assert.Null(flush.Delta);
        Assert.Equal(s.Buffer.Version, flush.ArcVersion);
        Assert.Equal(s.Document.Version, flush.WorkingCopyVersion);
        var saved = s.Buffer.GetText();
        queue.Seal();
        Edit(s, "z");
        Assert.Equal(saved, flush.Snapshot!.GetText());
        Assert.Equal(s.Buffer.GetText(), pending[^1].Snapshot!.GetText());
        var mirror = "a\n\U0001f680";
        foreach (var item in pending)
        {
            queue.BeginSend(item);
            if (item.Delta is { } delta)
            {
                var edit = Assert.Single(delta.Changes);
                mirror = mirror.Remove(edit.RangeOffset, edit.RangeLength).Insert(edit.RangeOffset, edit.Text);
            }
            else
            {
                var replacement = MirrorExtent.FromText(mirror).ReplaceWith(item.Snapshot!.GetText());
                mirror = mirror.Remove(replacement.RangeOffset, replacement.RangeLength).Insert(replacement.RangeOffset, replacement.Text);
            }
            Assert.Equal(MirrorExtent.FromText(mirror), item.Extent);
        }
        Assert.Equal(s.Document.Text, mirror);
        Edit(s, "q");
        Assert.NotNull(pending[^1].Delta);
    }

    [Fact]
    public async Task OversizedPasteBypassesDeltaQueueAndDoesNotChangeInFlightSnapshot()
    {
        using var s = await Open(new Files());
        var queue = new DocumentSyncQueue();
        DocumentSyncQueue.Pending? latest = null;
        s.ContentChanged += (session, e) => latest = queue.Push(session, e);
        Edit(s, new string('a', DocumentSyncQueue.MaxBytes / 2));
        Assert.NotNull(latest?.Snapshot);
        var sending = latest!;
        queue.BeginSend(sending);
        Edit(s, "z");
        Assert.NotNull(latest?.Delta);
        Assert.Equal(s.Document.Text[1..], sending.Snapshot!.GetText());
    }

    [Fact]
    public async Task ViewStateSnapshotClampsSurrogateBoundariesAndDocumentsArcApiCapabilities()
    {
        var caps = EditorViewStateCapabilities.Current;
        Assert.True(caps.SelectionsSupported);
        Assert.True(caps.ScrollPositionSupported);
        Assert.True(caps.FoldingStateSupported);
        Assert.True(caps.TextFocusEventSupported);
        Assert.Equal(string.Empty, caps.MissingArcApiNotes);

        using var s = await Open(new Files());
        var tab = new EditorTab(s, new EditorGroup());
        // Line 2 is "🚀" (UTF-16 length 2, max col 3; col 2 splits the surrogate pair).
        tab.RestoreViewState(new EditorViewStateSnapshot(
            Selections:
            [
                new ExtensionSelection(2, 2, 2, 99),
                new ExtensionSelection(99, 99, 1, 1),
            ],
            RevealLineNumber: 2));

        var captured = tab.CaptureViewState();
        Assert.Equal(2, captured.Selections.Count);
        // Column 2 inside surrogate pair is nudged out to column 3; out-of-range line/col clamped.
        Assert.Equal(new ExtensionSelection(2, 3, 2, 3), captured.Selections[0]);
        Assert.Equal(new ExtensionSelection(2, 3, 1, 1), captured.Selections[1]);
        Assert.Equal(2, captured.RevealLineNumber);
    }
}
