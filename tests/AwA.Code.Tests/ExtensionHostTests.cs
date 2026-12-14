using System.Text;
using AwA.Code.Core;

namespace AwA.Code.Tests;

public sealed class ExtensionHostTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-exthost-core-");

    [Fact]
    public async Task WorkingCopyVersionAndChangedEventTrackEditsAndSaves()
    {
        var path = Path.Combine(tempRoot.FullName, "sample.txt");
        await File.WriteAllTextAsync(path, "a😀中\nnext");
        var docs = new Documents(new LocalTextFiles());
        var doc = await docs.OpenAsync(path);

        var changes = new List<WorkingCopyChange>();
        var saves = new List<WorkingCopySave>();
        doc.Changed += changes.Add;
        doc.DidSave += saves.Add;

        var initial = doc.CaptureSnapshot();
        Assert.Equal("a😀中\nnext", initial.Text);
        Assert.Equal(1, initial.Version);
        Assert.False(initial.Dirty);

        doc.Edit("a😀中\nnext"); // no-op
        Assert.Equal(1, doc.Version);
        Assert.Empty(changes);

        doc.Edit("a😀文\nnext");
        Assert.Equal(2, doc.Version);
        var change = Assert.Single(changes);
        Assert.Equal("a😀中\nnext", change.PreviousText);
        Assert.Equal("a😀文\nnext", change.CurrentText);
        Assert.Equal(2, change.Version);
        Assert.True(change.Dirty);

        await doc.SaveAsync();
        var save = Assert.Single(saves);
        Assert.Equal(2, save.Version);
        Assert.False(save.Dirty);
        Assert.False(doc.Dirty);
    }

    [Fact]
    public void TextDeltaCalculatorComputesExactUtf16RangesForSurrogatePairs()
    {
        var edit = TextDeltaCalculator.ComputeSingleEdit("a😀中\nnext", "a😀文\nnext");
        Assert.Equal(3, edit.RangeOffset);
        Assert.Equal(1, edit.RangeLength);
        Assert.Equal("文", edit.Text);
        Assert.Equal(new TextRange(1, 4, 1, 5), edit.Range);

        // Replacing across a newline updates line/column accurately.
        var multi = TextDeltaCalculator.ComputeSingleEdit("one\ntwo\nthree", "one\nTWO\nFOUR\nthree");
        Assert.Equal(4, multi.RangeOffset);
        Assert.Equal(3, multi.RangeLength);
        Assert.Equal("TWO\nFOUR", multi.Text);
        Assert.Equal(new TextRange(2, 1, 2, 4), multi.Range);

        // Surrogate pair replacement does not split high/low surrogates.
        var emoji = TextDeltaCalculator.ComputeSingleEdit("x😀y", "x😄y");
        Assert.Equal(1, emoji.RangeOffset);
        Assert.Equal(2, emoji.RangeLength);
        Assert.Equal("😄", emoji.Text);
        Assert.Equal(new TextRange(1, 2, 1, 4), emoji.Range);
    }

    [Fact]
    public async Task MirrorSerializesEditsDuringInFlightOpenStrictlyAfterOpen()
    {
        var path = Path.Combine(tempRoot.FullName, "race.txt");
        await File.WriteAllTextAsync(path, "hello");
        var docs = new Documents(new LocalTextFiles());
        var doc = await docs.OpenAsync(path);

        var bridge = new FakeDocumentBridge { HoldOpen = true };
        var openTask = WorkingCopyDocumentMirror.OpenAsync(bridge, doc, "plaintext");
        await bridge.OpenEntered.Task;

        // Edit happens while SyncDocumentOpenAsync is still in flight.
        doc.Edit("hello world");
        doc.Edit("hello world!");

        // No change call may arrive before open completes.
        Assert.Equal(["open(v1,dirty=False,text=hello)"], bridge.Events);

        bridge.ReleaseOpen.TrySetResult();
        await using var mirror = await openTask;
        await mirror.FlushAsync();

        Assert.Equal(
            [
                "open(v1,dirty=False,text=hello)",
                "change(v2,dirty=True,offset=5,len=0,text= world)",
                "change(v3,dirty=True,offset=11,len=0,text=!)",
            ],
            bridge.Events);
    }

    [Fact]
    public async Task MirrorPropagatesSyncFailureOnFlushAndStillClosesAndUnsubscribesOnDispose()
    {
        var path = Path.Combine(tempRoot.FullName, "fault.txt");
        await File.WriteAllTextAsync(path, "v0");
        var docs = new Documents(new LocalTextFiles());
        var doc = await docs.OpenAsync(path);

        var bridge = new FakeDocumentBridge { FailNextChangeWith = new InvalidOperationException("change-1 boom") };
        var reportedFaults = new List<Exception>();

        var mirror = await WorkingCopyDocumentMirror.OpenAsync(bridge, doc, "plaintext");
        mirror.SyncFailed += reportedFaults.Add;

        doc.Edit("v1");
        doc.Edit("v2"); // queued after a failing change; must NOT run on desynchronized mirror

        var flushEx = await Assert.ThrowsAsync<InvalidOperationException>(() => mirror.FlushAsync());
        Assert.Equal("change-1 boom", flushEx.Message);
        Assert.Same(flushEx, mirror.Fault);
        Assert.Same(flushEx, Assert.Single(reportedFaults));

        // DisposeAsync must still close the document on the bridge AND propagate the fault.
        var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await mirror.DisposeAsync());
        Assert.Equal("change-1 boom", disposeEx.Message);

        Assert.Equal(
            [
                "open(v1,dirty=False,text=v0)",
                "change-fail(v2)",
                "close",
            ],
            bridge.Events);

        // Further edits after dispose must not hit the bridge.
        doc.Edit("v3");
        Assert.Equal(3, bridge.Events.Count);
    }

    [Fact]
    public async Task MirrorOpenFailureUnsubscribesWithoutCallingClose()
    {
        var path = Path.Combine(tempRoot.FullName, "open-fail.txt");
        await File.WriteAllTextAsync(path, "v0");
        var docs = new Documents(new LocalTextFiles());
        var doc = await docs.OpenAsync(path);

        var bridge = new FakeDocumentBridge { FailOpenWith = new IOException("open boom") };
        var ex = await Assert.ThrowsAsync<IOException>(() => WorkingCopyDocumentMirror.OpenAsync(bridge, doc, "plaintext"));
        Assert.Equal("open boom", ex.Message);

        doc.Edit("v1");
        Assert.Equal(["open-fail"], bridge.Events);
    }

    [Fact]
    public async Task MirrorPreservesDirtyStateWhenNewerEditArrivesDuringInFlightSave()
    {
        var store = new ControlledStore("v0");
        var docs = new Documents(store);
        var doc = await docs.OpenAsync(Path.Combine(tempRoot.FullName, "save-race.txt"));
        var bridge = new FakeDocumentBridge();

        await using var mirror = await WorkingCopyDocumentMirror.OpenAsync(bridge, doc, "plaintext");
        doc.Edit("v1");
        var saveInFlight = doc.SaveAsync();
        await store.WriteStarted.Task;

        // Newer edit while saving v1 -> WorkingCopy remains dirty after v1 finishes writing.
        doc.Edit("v2");
        store.ReleaseWrite.TrySetResult();
        await saveInFlight;
        await mirror.FlushAsync();

        Assert.True(doc.Dirty);
        Assert.Contains("saved(dirty=True)", bridge.Events);

        // Second save writes v2 cleanly -> saved(dirty=False).
        await doc.SaveAsync();
        await mirror.FlushAsync();

        Assert.False(doc.Dirty);
        Assert.Equal("saved(dirty=False)", bridge.Events[^1]);
    }

    private sealed class FakeDocumentBridge : IExtensionHostDocumentBridge
    {
        public readonly List<string> Events = [];
        public readonly TaskCompletionSource OpenEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldOpen;
        public Exception? FailOpenWith;
        public Exception? FailNextChangeWith;

        public async Task SyncDocumentOpenAsync(Uri uri, string languageId, int versionId, string text, string eol, bool isDirty, string encoding = "utf8", CancellationToken cancellation = default)
        {
            if (FailOpenWith is not null)
            {
                Events.Add("open-fail");
                throw FailOpenWith;
            }
            Events.Add($"open(v{versionId},dirty={isDirty},text={text})");
            OpenEntered.TrySetResult();
            if (HoldOpen) await ReleaseOpen.Task.ConfigureAwait(false);
        }

        public Task SyncDocumentChangeAsync(Uri uri, int versionId, IReadOnlyList<TextDocumentContentChange> changes, string eol, bool isDirty, bool isUndoing = false, bool isRedoing = false, CancellationToken cancellation = default)
        {
            if (FailNextChangeWith is { } ex)
            {
                FailNextChangeWith = null;
                Events.Add($"change-fail(v{versionId})");
                return Task.FromException(ex);
            }
            var c = changes[0];
            Events.Add($"change(v{versionId},dirty={isDirty},offset={c.RangeOffset},len={c.RangeLength},text={c.Text})");
            return Task.CompletedTask;
        }

        public Task SyncDocumentSavedAsync(Uri uri, bool isDirty = false, CancellationToken cancellation = default)
        {
            Events.Add($"saved(dirty={isDirty})");
            return Task.CompletedTask;
        }

        public Task SyncDocumentCloseAsync(Uri uri, CancellationToken cancellation = default)
        {
            Events.Add("close");
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledStore(string initial) : ITextFiles
    {
        private int writes;
        public readonly TaskCompletionSource WriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile(initial, new UTF8Encoding(false), "\n", "0"));

        public async Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default)
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                WriteStarted.TrySetResult();
                await ReleaseWrite.Task.ConfigureAwait(false);
            }
            return baseline with { Text = text, Fingerprint = writes.ToString() };
        }
    }

    public void Dispose()
    {
        if (tempRoot.Exists)
            tempRoot.Delete(recursive: true);
    }
}
