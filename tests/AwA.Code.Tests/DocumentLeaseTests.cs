using System.Text;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class DocumentLeaseTests : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("awacode-lease-");
    private string PathIn(string name) => Path.Combine(workspace.FullName, name);

    [Fact]
    public async Task ConcurrentOpensCoalesceToOneReadOneWorkingCopyAndOneEditorSession()
    {
        var files = new ControlledTextFiles("alpha\nbeta");
        var documents = new Documents(files);
        var registry = new DocumentSessionRegistry(documents);
        var pathA = PathIn("shared.txt");
        var pathAlias = PathIn("./shared.txt");
        var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(pathA));
        var uriAlias = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(pathAlias));

        var openViewTask = registry.OpenLeaseAsync(uriA, DocumentLeaseKind.View);
        var openSplitTask = registry.OpenLeaseAsync(uriAlias, DocumentLeaseKind.View);
        var openBgTask = registry.EnsureBackgroundLeaseAsync(uriA);

        await files.ReadStarted.Task;
        files.AllowRead.TrySetResult();

        var viewLease1 = await openViewTask;
        var viewLease2 = await openSplitTask;
        var bgSession = await openBgTask;

        Assert.Equal(1, files.ReadCount);
        Assert.Same(viewLease1.Session, viewLease2.Session);
        Assert.Same(viewLease1.Session, bgSession);
        Assert.Same(viewLease1.Session.Document, viewLease2.Session.Document);
        Assert.Same(viewLease1.Session.Buffer, viewLease2.Session.Buffer);
        Assert.Equal(3, registry.GetLeaseCount(viewLease1.Session));
        Assert.Equal(2, registry.GetLeaseCount(viewLease1.Session, DocumentLeaseKind.View));
        Assert.Equal(1, registry.GetLeaseCount(viewLease1.Session, DocumentLeaseKind.Background));

        // Duplicate release on viewLease1 is idempotent and must not decrement viewLease2.
        Assert.Equal(DocumentReleaseStatus.StillLeased, viewLease1.Release());
        Assert.Equal(DocumentReleaseStatus.AlreadyClosed, viewLease1.Release());
        viewLease1.Dispose();
        Assert.Equal(2, registry.GetLeaseCount(viewLease2.Session));
        Assert.False(viewLease2.Session.IsDisposed);

        // Background lease release keeps session alive while viewLease2 is still held.
        registry.ReleaseBackgroundLeases();
        Assert.Equal(1, registry.GetLeaseCount(viewLease2.Session));
        Assert.False(viewLease2.Session.IsDisposed);

        // Last lease release disposes the session and releases the WorkingCopy.
        Assert.Equal(DocumentReleaseStatus.Released, viewLease2.Release());
        Assert.Equal(DocumentReleaseStatus.AlreadyClosed, viewLease2.Release());
        Assert.True(viewLease2.Session.IsDisposed);
        Assert.True(viewLease2.Session.Document.IsReleased);
        Assert.Empty(registry.GetOpenSessions());
    }

    [Fact]
    public async Task CancellingOneConcurrentOpenerDoesNotCancelSharedLoadOrLeakFailedEntry()
    {
        var files = new ControlledTextFiles("initial");
        var documents = new Documents(files);
        var path = PathIn("cancel-race.txt");

        using var cts = new CancellationTokenSource();
        var t1 = documents.AcquireLeaseAsync(path, DocumentLeaseKind.View, cts.Token);
        var t2 = documents.AcquireLeaseAsync(path, DocumentLeaseKind.Background, CancellationToken.None);

        await files.ReadStarted.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);

        files.AllowRead.TrySetResult();
        using var lease2 = await t2;
        Assert.Equal(1, files.ReadCount);
        Assert.Equal(1, documents.GetActiveLeaseCount(lease2.Document));
        Assert.Equal(DocumentReleaseStatus.Released, lease2.Release());

        // Failed load when caller cancels must clean up open entry so next open succeeds.
        var flaky = new ControlledTextFiles("recovered") { FailNextRead = true };
        var flakyDocs = new Documents(flaky);
        var flakyPath = PathIn("flaky.txt");
        using var ctsFail = new CancellationTokenSource();
        var failing = flakyDocs.AcquireLeaseAsync(flakyPath, DocumentLeaseKind.View, ctsFail.Token);
        await flaky.ReadStarted.Task;
        ctsFail.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failing);
        flaky.AllowRead.TrySetResult();
        await Assert.ThrowsAsync<IOException>(() => flaky.LastReadTask!);
        await WaitForOrphanCleanupAsync(flakyDocs);

        // Next open retries cleanly instead of observing a stuck faulted task.
        flaky.FailNextRead = false;
        flaky.AllowRead.TrySetResult();
        using var recovered = await flakyDocs.AcquireLeaseAsync(flakyPath, DocumentLeaseKind.View);
        Assert.Equal("recovered", recovered.Document.Text);
    }

    [Fact]
    public async Task ClosingViewDuringCleanSaveKeepsSessionAliveUntilSaveCompletesThenDisposes()
    {
        var files = new ControlledTextFiles("v0");
        files.AllowRead.TrySetResult();
        var documents = new Documents(files);
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(PathIn("saving-clean.txt")));

        var viewLease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var session = viewLease.Session;
        var applied = session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(1, 1, 1, 3, "v1")]));
        Assert.True(applied.Applied);
        Assert.True(session.Document.Dirty);

        var saveTask = registry.SaveSessionAsync(session);
        await files.WriteStarted.Task;

        Assert.True(session.Document.HasPendingSaves);
        Assert.True(registry.IsLastViewBlockedBySave(viewLease));
        Assert.True(registry.HasAnyPendingSaves());

        // Even if the view lease is released while save is in flight, the Save lease keeps the session alive.
        Assert.Equal(DocumentReleaseStatus.StillLeased, viewLease.Release());
        Assert.False(session.IsDisposed);
        Assert.False(session.Document.IsReleased);
        Assert.Equal(0, registry.GetLeaseCount(session, DocumentLeaseKind.View));
        Assert.Equal(1, registry.GetLeaseCount(session, DocumentLeaseKind.Save));

        files.AllowWrite.TrySetResult();
        var outcome = await saveTask;
        Assert.True(outcome.Saved);
        Assert.False(outcome.Dirty);
        Assert.Equal(DocumentReleaseStatus.Released, outcome.PostSaveReleaseStatus);
        Assert.True(session.IsDisposed);
        Assert.True(session.Document.IsReleased);
        Assert.False(registry.HasAnyPendingSaves());
    }

    [Fact]
    public async Task EditDuringInFlightSavePreservesNewerDirtyVersionAndClearsSaveLease()
    {
        var files = new ControlledTextFiles("v0");
        files.AllowRead.TrySetResult();
        var documents = new Documents(files);
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(PathIn("saving-dirty.txt")));

        var viewLease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        var session = viewLease.Session;
        Assert.True(session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(1, 1, 1, 3, "v1")])).Applied);

        var saveTask = registry.SaveSessionAsync(session);
        await files.WriteStarted.Task;

        // Edit to v2 while v1 is still writing to disk.
        Assert.True(session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            session.Buffer.Version,
            [new EditorDocumentEdit(1, 1, 1, 3, "v2")])).Applied);

        // View closes while save is in flight.
        Assert.Equal(DocumentReleaseStatus.StillLeased, viewLease.Release());

        files.AllowWrite.TrySetResult();
        var outcome = await saveTask;
        Assert.False(outcome.Saved);
        Assert.True(outcome.Dirty);
        Assert.Equal(DocumentReleaseStatus.Dirty, outcome.PostSaveReleaseStatus);
        Assert.False(session.IsDisposed);
        Assert.Equal("v1", session.Document.Saved.Text);
        Assert.Equal("v2", session.Document.Text);
        Assert.Equal("v2", session.Buffer.GetText());
        Assert.False(registry.HasAnyPendingSaves());
        Assert.Equal(0, registry.GetLeaseCount(session, DocumentLeaseKind.Save));
        Assert.Equal(1, registry.GetLeaseCount(session, DocumentLeaseKind.Background));

        // Reopening the same URI reattaches to the preserved dirty session with full undo history.
        var reopened = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        Assert.Same(session, reopened.Session);
        Assert.Equal("v2", reopened.Session.Buffer.GetText());
        Assert.True(reopened.Session.Buffer.Undo());
        Assert.Equal("v1", reopened.Session.Buffer.GetText());
        Assert.False(reopened.Session.Document.Dirty);

        registry.ReleaseBackgroundLeases();
        Assert.Equal(DocumentReleaseStatus.Released, reopened.Release());
        Assert.True(session.IsDisposed);
    }

    [Fact]
    public async Task LastLeaseReleaseReturnsDirtyAndRetainsLeaseWhenCancelledAndSaveInProgressWhenWriting()
    {
        var files = new ControlledTextFiles("v0");
        files.AllowRead.TrySetResult();
        var documents = new Documents(files);
        var path = PathIn("direct-lease.txt");

        var lease = await documents.AcquireLeaseAsync(path, DocumentLeaseKind.View);
        lease.Document.Edit("v1");

        // Dirty close without discard refuses release and keeps the lease intact (cancel-close safe).
        Assert.Equal(DocumentReleaseStatus.Dirty, lease.Release(discard: false));
        Assert.False(lease.IsReleased);
        Assert.False(lease.Document.IsReleased);
        Assert.Equal(1, documents.GetActiveLeaseCount(lease.Document));

        // Start a save directly on WorkingCopy: release must report SaveInProgress even with discard: true.
        var saving = lease.Document.SaveAsync();
        await files.WriteStarted.Task;
        Assert.Equal(DocumentReleaseStatus.SaveInProgress, lease.Release(discard: true));
        Assert.False(lease.IsReleased);

        files.AllowWrite.TrySetResult();
        await saving;
        Assert.Equal(DocumentReleaseStatus.Released, lease.Release(discard: false));
        Assert.True(lease.IsReleased);
        Assert.True(lease.Document.IsReleased);
    }

    [Fact]
    public async Task ShutdownRejectsLateInFlightOpenWithoutLeakingSessionOrWorkingCopy()
    {
        var files = new ControlledTextFiles("late");
        var documents = new Documents(files);
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(PathIn("late.txt")));

        var opening = registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        await files.ReadStarted.Task;

        registry.DisposeAll();
        files.AllowRead.TrySetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => opening);
        Assert.Empty(registry.GetOpenSessions());
    }

    [Fact]
    public async Task ForeignDocumentsOrRegistryCannotCorruptOrReleaseActiveLease()
    {
        var path = PathIn("cross-registry.txt");
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(path));

        var filesA = new ControlledTextFiles("window-a");
        filesA.AllowRead.TrySetResult();
        var filesB = new ControlledTextFiles("window-b");
        filesB.AllowRead.TrySetResult();

        var documentsA = new Documents(filesA);
        var documentsB = new Documents(filesB);

        // 1. Documents-level cross-owner protection: B attempting to release A's lease must NOT mark it released.
        var docLeaseA = await documentsA.AcquireLeaseAsync(path, DocumentLeaseKind.View);
        Assert.Equal(DocumentReleaseStatus.AlreadyClosed, documentsB.TryReleaseLease(docLeaseA, discard: true));
        Assert.False(docLeaseA.IsReleased);
        Assert.False(docLeaseA.Document.IsReleased);
        Assert.Equal(1, documentsA.GetActiveLeaseCount(docLeaseA.Document));

        // Original owner A can still cleanly release its lease.
        Assert.Equal(DocumentReleaseStatus.Released, docLeaseA.Release());
        Assert.True(docLeaseA.IsReleased);
        Assert.True(docLeaseA.Document.IsReleased);
        Assert.Equal(0, documentsA.GetActiveLeaseCount(docLeaseA.Document));

        // 2. DocumentSessionRegistry-level cross-window protection.
        var registryA = new DocumentSessionRegistry(documentsA);
        var registryB = new DocumentSessionRegistry(documentsB);

        var sessionLeaseA = await registryA.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        Assert.Equal(DocumentReleaseStatus.AlreadyClosed, registryB.ReleaseLease(sessionLeaseA, discard: true));
        Assert.False(sessionLeaseA.IsReleased);
        Assert.False(sessionLeaseA.Session.IsDisposed);
        Assert.Equal(1, registryA.GetLeaseCount(sessionLeaseA.Session));

        // Original registry A can still cleanly release and dispose its session.
        Assert.Equal(DocumentReleaseStatus.Released, sessionLeaseA.Release());
        Assert.True(sessionLeaseA.IsReleased);
        Assert.True(sessionLeaseA.Session.IsDisposed);
        Assert.Empty(registryA.GetOpenSessions());
    }

    [Fact]
    public async Task CancellingSoleAcquireLeaseWaiterCleansUpUnownedOpenEntryOnSuccessAndSyncFailure()
    {
        // 1. Sole AcquireLeaseAsync waiter cancels while load is in flight; load then SUCCEEDS.
        //    No unowned open entry may remain in Documents, so the next open reads fresh disk content.
        var files = new ControlledTextFiles("v1");
        var documents = new Documents(files);
        var path = PathIn("sole-cancel-success.txt");

        using (var cts = new CancellationTokenSource())
        {
            var cancelledOpen = documents.AcquireLeaseAsync(path, DocumentLeaseKind.View, cts.Token);
            await files.ReadStarted.Task;
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledOpen);
        }

        // Complete the abandoned read; Documents must clean up the unowned WorkingCopy automatically.
        files.AllowRead.TrySetResult();
        await files.LastReadTask!;
        await WaitForOrphanCleanupAsync(documents);

        // Next open must start a fresh read (ReadCount == 2) instead of returning the stale orphaned "v1".
        files.CurrentText = "v2";
        using (var freshLease = await documents.AcquireLeaseAsync(path, DocumentLeaseKind.View))
        {
            Assert.Equal(2, files.ReadCount);
            Assert.Equal("v2", freshLease.Document.Text);
            Assert.Equal(1, documents.GetActiveLeaseCount(freshLease.Document));
            Assert.Equal(DocumentReleaseStatus.Released, freshLease.Release());
        }

        // 2. Synchronous failure thrown directly from ITextFiles.ReadAsync leaves no stuck open entry.
        var syncFlaky = new SyncFailingTextFiles("sync-recovered");
        var syncDocs = new Documents(syncFlaky);
        var syncPath = PathIn("sync-fail.txt");

        await Assert.ThrowsAsync<IOException>(() => syncDocs.AcquireLeaseAsync(syncPath, DocumentLeaseKind.View));
        Assert.Equal(1, syncFlaky.ReadCount);

        using var retryLease = await syncDocs.AcquireLeaseAsync(syncPath, DocumentLeaseKind.View);
        Assert.Equal(2, syncFlaky.ReadCount);
        Assert.Equal("sync-recovered", retryLease.Document.Text);
        Assert.Equal(DocumentReleaseStatus.Released, retryLease.Release());
    }

    [Fact]
    public async Task LastSessionLeaseRejectedByDirtyOrSaveInProgressRemainsLiveAndRetriesCleanly()
    {
        var files = new ControlledTextFiles("initial");
        files.AllowRead.TrySetResult();
        var documents = new Documents(files);
        var registry = new DocumentSessionRegistry(documents);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(PathIn("retry-last-lease.txt")));

        // Dirty rejection keeps last lease live; retry with discard: true succeeds.
        var lease1 = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        lease1.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            lease1.Session.Buffer.Version,
            [new EditorDocumentEdit(1, 1, 1, 8, "dirty-1")]));
        Assert.True(lease1.Session.Document.Dirty);

        Assert.Equal(DocumentReleaseStatus.Dirty, lease1.Release(discard: false));
        Assert.False(lease1.IsReleased);
        Assert.False(lease1.Session.IsDisposed);
        Assert.Equal(1, registry.GetLeaseCount(lease1.Session));

        Assert.Equal(DocumentReleaseStatus.Released, lease1.Release(discard: true));
        Assert.True(lease1.IsReleased);
        Assert.True(lease1.Session.IsDisposed);

        // SaveInProgress rejection on the sole session lease keeps lease live; retry after save succeeds.
        var lease2 = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View);
        lease2.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
            lease2.Session.Buffer.Version,
            [new EditorDocumentEdit(1, 1, 1, 8, "dirty-2")]));

        var directSave = lease2.Session.Document.SaveAsync();
        await files.WriteStarted.Task;

        Assert.Equal(DocumentReleaseStatus.SaveInProgress, lease2.Release(discard: false));
        Assert.Equal(DocumentReleaseStatus.SaveInProgress, lease2.Release(discard: true));
        Assert.False(lease2.IsReleased);
        Assert.False(lease2.Session.IsDisposed);
        Assert.Equal(1, registry.GetLeaseCount(lease2.Session));

        files.AllowWrite.TrySetResult();
        await directSave;

        Assert.Equal(DocumentReleaseStatus.Released, lease2.Release(discard: false));
        Assert.True(lease2.IsReleased);
        Assert.True(lease2.Session.IsDisposed);
        Assert.Empty(registry.GetOpenSessions());
    }

    public void Dispose()
    {
        try { workspace.Delete(true); }
        catch { }
    }

    private static async Task WaitForOrphanCleanupAsync(Documents documents)
    {
        // The file read completes before the load continuation removes its orphan.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (documents.OpenCount != 0)
            await Task.Delay(10, timeout.Token);
    }

    private sealed class ControlledTextFiles(string initialText) : ITextFiles
    {
        public string CurrentText { get; set; } = initialText;
        public int ReadCount { get; private set; }
        public bool FailNextRead { get; set; }
        public TaskCompletionSource ReadStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowRead { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? LastReadTask { get; private set; }
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default)
        {
            var task = ReadCoreAsync(cancellation);
            LastReadTask = task;
            return task;
        }

        private async Task<TextFile> ReadCoreAsync(CancellationToken cancellation)
        {
            ReadCount++;
            ReadStarted.TrySetResult();
            await AllowRead.Task.WaitAsync(cancellation);
            if (FailNextRead)
            {
                ReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                AllowRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
                throw new IOException("simulated read failure");
            }
            return new TextFile(CurrentText, new UTF8Encoding(false), "\n", $"fp-{ReadCount}");
        }

        public async Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default)
        {
            WriteStarted.TrySetResult();
            await AllowWrite.Task.WaitAsync(cancellation);
            return baseline with { Text = text, Fingerprint = $"fp-{text}" };
        }
    }

    private sealed class SyncFailingTextFiles(string recoveredText) : ITextFiles
    {
        public int ReadCount { get; private set; }

        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default)
        {
            ReadCount++;
            if (ReadCount == 1)
                throw new IOException("synchronous read failure");
            return Task.FromResult(new TextFile(recoveredText, new UTF8Encoding(false), "\n", "fp-sync"));
        }

        public Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default) =>
            Task.FromResult(baseline with { Text = text, Fingerprint = $"fp-{text}" });
    }
}
