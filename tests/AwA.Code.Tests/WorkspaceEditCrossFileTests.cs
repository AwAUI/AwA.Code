using AwA.Code.Core.Editing;

namespace AwA.Code.Tests;

public sealed class WorkspaceEditCrossFileTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-ws-edit-xfile-");

    private Uri UriFor(string name) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.Combine(tempRoot.FullName, name)));

    [Fact]
    public void MultiFileCommit_AcquiresAndCommitsInStableCanonicalUriOrderWhilePreservingOriginalFailedOperationIndex()
    {
        var uriZ = UriFor("z_last.ts");
        var uriA = UriFor("a_first.ts");
        var uriM = UriFor("m_middle.ts");

        var trace = new List<string>();
        var docZ = new MockWorkspaceEditDocument("win-1", uriZ, "let oldName = 1;", trace);
        var docA = new MockWorkspaceEditDocument("win-1", uriA, "export const oldName = 2;", trace);
        var docM = new MockWorkspaceEditDocument("win-1", uriM, "console.log(oldName);", trace);

        var resolver = new MockResolver();
        resolver.Add(docZ);
        resolver.Add(docA);
        resolver.Add(docM);

        // Request operations intentionally out of alphabetical URI order: Z (0), A (1), M (2).
        var request = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Source = "lsp.rename",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriZ, new WorkspaceTextEdit(new OneBasedRange(1, 5, 1, 12), "newName"), ExpectedDocumentVersion: 1)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 14, 1, 21), "newName"), ExpectedDocumentVersion: 1)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriM, new WorkspaceTextEdit(new OneBasedRange(1, 13, 1, 20), "newName"), ExpectedDocumentVersion: 1)),
            ],
        };

        var result = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
        Assert.True(result.Applied);
        Assert.True(result.Changed);
        Assert.Null(result.RolledBackTargets);
        Assert.Null(result.UnrecoverableTargets);

        // Validation and commit strictly follow CanonicalUriKey Ordinal order: a_first -> m_middle -> z_last.
        Assert.Equal(
            [
                "validate:a_first.ts",
                "validate:m_middle.ts",
                "validate:z_last.ts",
                "commit:a_first.ts",
                "commit:m_middle.ts",
                "commit:z_last.ts",
            ],
            trace);

        Assert.Equal([uriA, uriM, uriZ], result.Targets.Select(static t => t.CanonicalUri).ToArray());
        Assert.Equal("export const newName = 2;", docA.Text);
        Assert.Equal("console.log(newName);", docM.Text);
        Assert.Equal("let newName = 1;", docZ.Text);

        // Failure in z_last (originally operation index 0) STILL maps FailedOperationIndex to 0 even though it was validated 3rd.
        var failReq = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriZ, new WorkspaceTextEdit(new OneBasedRange(99, 1, 99, 2), "bad"), ExpectedDocumentVersion: docZ.HostMirrorVersion)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 2), "E"), ExpectedDocumentVersion: docA.HostMirrorVersion)),
            ],
        };

        var failResult = WorkspaceEditTransactionCoordinator.Execute(failReq, resolver);
        Assert.False(failResult.Applied);
        Assert.Equal(WorkspaceEditFailureReason.InvalidRange, failResult.FailureReason);
        Assert.Equal(uriZ, failResult.FailedResource);
        Assert.Equal(0, failResult.FailedOperationIndex);
    }

    [Fact]
    public void BuildPreview_SummarizesFilesOpenStatusExpectedVersionsAndUnsupportedOperations()
    {
        var uriZ = UriFor("z_closed.cs");
        var uriA = UriFor("a_open.cs");
        var uriB = UriFor("b_closed.cs");

        var openSet = new HashSet<string>(StringComparer.Ordinal)
        {
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(uriA),
        };

        var request = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            AllowUnopenedTargets = true,
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriZ, new WorkspaceTextEdit(new OneBasedRange(2, 1, 2, 5), "Bar"), ExpectedDocumentVersion: null)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "Bar"), ExpectedDocumentVersion: 7)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(5, 1, 5, 4), "Bar"), ExpectedDocumentVersion: 7)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(3, 1, 3, 4), "Bar"), ExpectedDocumentVersion: 2)),
            ],
        };

        var preview = WorkspaceEditTransactionCoordinator.BuildPreview(
            request,
            uri => openSet.Contains(WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri)));

        Assert.False(preview.HasUnsupportedOperations);
        Assert.Null(preview.UnsupportedOperationIndex);
        Assert.Null(preview.UnsupportedOperationReason);
        Assert.Equal(4, preview.TotalEditCount);
        Assert.Equal(3, preview.FileCount);
        Assert.Equal(2, preview.UnopenedFileCount);
        Assert.True(preview.RequiresUnopenedTargets);

        // Files are deterministically sorted by canonical URI key: a_open -> b_closed -> z_closed.
        Assert.Equal(uriA, preview.Files[0].CanonicalUri);
        Assert.Equal(2, preview.Files[0].EditCount);
        Assert.True(preview.Files[0].IsCurrentlyOpen);
        Assert.Equal(7, preview.Files[0].ExpectedVersion);
        Assert.Equal(2, preview.Files[0].Edits.Count);

        Assert.Equal(uriB, preview.Files[1].CanonicalUri);
        Assert.Equal(1, preview.Files[1].EditCount);
        Assert.False(preview.Files[1].IsCurrentlyOpen);
        Assert.Equal(2, preview.Files[1].ExpectedVersion);

        Assert.Equal(uriZ, preview.Files[2].CanonicalUri);
        Assert.Equal(1, preview.Files[2].EditCount);
        Assert.False(preview.Files[2].IsCurrentlyOpen);
        Assert.Null(preview.Files[2].ExpectedVersion);

        // Mixed unsupported resource operation is flagged cleanly in preview with exact index and reason.
        var mixedRequest = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "Bar"))),
                WorkspaceEditOperation.Unsupported(WorkspaceEditOperationKind.ResourceRename, uriB, "file rename not enabled"),
            ],
        };

        var mixedPreview = WorkspaceEditTransactionCoordinator.BuildPreview(mixedRequest, _ => true);
        Assert.True(mixedPreview.HasUnsupportedOperations);
        Assert.Equal(1, mixedPreview.UnsupportedOperationIndex);
        Assert.Contains("ResourceRename", mixedPreview.UnsupportedOperationReason);
        Assert.Equal(1, mixedPreview.TotalEditCount);
        Assert.Single(mixedPreview.Files);
    }

    [Fact]
    public void MixedUnsupportedResourceOperation_RejectsEntireCrossFileBatchWithZeroMutations()
    {
        var uriA = UriFor("alpha.py");
        var uriB = UriFor("beta.py");
        var trace = new List<string>();
        var docA = new MockWorkspaceEditDocument("win-1", uriA, "def foo(): pass", trace);
        var docB = new MockWorkspaceEditDocument("win-1", uriB, "foo()", trace);
        var resolver = new MockResolver();
        resolver.Add(docA);
        resolver.Add(docB);

        var request = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 5, 1, 8), "bar"), 1)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "bar"), 1)),
                WorkspaceEditOperation.Unsupported(WorkspaceEditOperationKind.ResourceDelete, uriB, "delete not supported"),
            ],
        };

        var result = WorkspaceEditTransactionCoordinator.Execute(request, resolver);
        Assert.False(result.Applied);
        Assert.Equal(WorkspaceEditFailureReason.UnsupportedOperation, result.FailureReason);
        Assert.Equal(2, result.FailedOperationIndex);
        Assert.Empty(trace); // Never even touched ValidateBatch or CommitBatch.
        Assert.Equal("def foo(): pass", docA.Text);
        Assert.Equal("foo()", docB.Text);
    }

    [Fact]
    public void CommitFailureOnLaterFile_RollsBackCommittedFilesInReverseOrderAndReportsRolledBackAndUnrecoverableTargets()
    {
        var uriA = UriFor("a.ts");
        var uriB = UriFor("b.ts");
        var uriC = UriFor("c.ts");

        // Case 1: 2nd file fails commit -> 1st file rolled back cleanly.
        {
            var trace = new List<string>();
            var docA = new MockWorkspaceEditDocument("win-1", uriA, "oldA", trace) { CanRollback = true };
            var docB = new MockWorkspaceEditDocument("win-1", uriB, "oldB", trace) { FailCommit = true };
            var resolver = new MockResolver();
            resolver.Add(docA);
            resolver.Add(docB);

            var req = new WorkspaceEditRequest
            {
                WindowId = "win-1",
                Operations =
                [
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 5), "newB"), 1)),
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 5), "newA"), 1)),
                ],
            };

            var res = WorkspaceEditTransactionCoordinator.Execute(req, resolver);
            Assert.False(res.Applied);
            Assert.Equal(WorkspaceEditFailureReason.CommitFailed, res.FailureReason);
            Assert.Equal(uriB, res.FailedResource);
            Assert.Equal(0, res.FailedOperationIndex); // Original index of uriB!
            Assert.Equal([uriA], res.RolledBackTargets);
            Assert.NotNull(res.UnrecoverableTargets);
            Assert.Empty(res.UnrecoverableTargets!);
            Assert.False(res.RequiresResync);
            Assert.Equal("oldA", docA.Text);
            Assert.Equal("oldB", docB.Text);
        }

        // Case 2: 3rd file fails commit -> reverse rollback order (B then A), with A unrecoverable.
        {
            var trace = new List<string>();
            var docA = new MockWorkspaceEditDocument("win-1", uriA, "oldA", trace) { CanRollback = false };
            var docB = new MockWorkspaceEditDocument("win-1", uriB, "oldB", trace) { CanRollback = true };
            var docC = new MockWorkspaceEditDocument("win-1", uriC, "oldC", trace) { FailCommit = true };
            var resolver = new MockResolver();
            resolver.Add(docA);
            resolver.Add(docB);
            resolver.Add(docC);

            var req = new WorkspaceEditRequest
            {
                WindowId = "win-1",
                Operations =
                [
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriC, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 5), "newC"), 1)),
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 5), "newA"), 1)),
                    WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 5), "newB"), 1)),
                ],
            };

            var res = WorkspaceEditTransactionCoordinator.Execute(req, resolver);
            Assert.False(res.Applied);
            Assert.Equal(WorkspaceEditFailureReason.CommitFailed, res.FailureReason);
            Assert.Equal(uriC, res.FailedResource);
            Assert.Equal(0, res.FailedOperationIndex);
            Assert.Equal([uriB], res.RolledBackTargets);
            Assert.Equal([uriA], res.UnrecoverableTargets);
            Assert.True(res.RequiresResync);

            Assert.Equal("oldB", docB.Text);
            Assert.Equal("newA", docA.Text); // Could not roll back.
            Assert.Equal("oldC", docC.Text);

            // Verify reverse rollback invocation order: rollback:b.ts strictly before rollback:a.ts.
            int idxRollbackB = trace.IndexOf("rollback:b.ts");
            int idxRollbackA = trace.IndexOf("rollback:a.ts");
            Assert.True(idxRollbackB >= 0 && idxRollbackA > idxRollbackB);
        }
    }

    [Fact]
    public void Utf16SurrogatePairBoundary_RejectsBatchAtomicallyAcrossFiles()
    {
        var uriA = UriFor("a_ok.txt");
        var uriB = UriFor("b_emoji.txt");
        var trace = new List<string>();
        var docA = new MockWorkspaceEditDocument("win-1", uriA, "hello", trace);
        // "a😀中": col 1='a', col 2=high surrogate, col 3=low surrogate (INVALID boundary!), col 4='中'.
        var docB = new MockWorkspaceEditDocument("win-1", uriB, "a😀中", trace);
        var resolver = new MockResolver();
        resolver.Add(docA);
        resolver.Add(docB);

        // Splitting surrogate pair at (1, 3) in docB must fail preflight before docA is committed.
        var splitRequest = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 6), "HELLO"), 1)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(1, 3, 1, 4), "X"), 1)),
            ],
        };

        var splitResult = WorkspaceEditTransactionCoordinator.Execute(splitRequest, resolver);
        Assert.False(splitResult.Applied);
        Assert.Equal(WorkspaceEditFailureReason.SurrogatePairBoundary, splitResult.FailureReason);
        Assert.Equal(uriB, splitResult.FailedResource);
        Assert.Equal(1, splitResult.FailedOperationIndex);
        Assert.Equal("hello", docA.Text);
        Assert.Equal("a😀中", docB.Text);
        Assert.DoesNotContain(trace, static t => t.StartsWith("commit:", StringComparison.Ordinal));

        // Unpaired surrogate in replacement text is rejected before touching any document.
        var unpairedReplacement = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 6), "bad\uD83D"), 1)),
            ],
        };

        var unpairedResult = WorkspaceEditTransactionCoordinator.Execute(unpairedReplacement, resolver);
        Assert.False(unpairedResult.Applied);
        Assert.Equal(WorkspaceEditFailureReason.SurrogatePairBoundary, unpairedResult.FailureReason);
        Assert.Equal(0, unpairedResult.FailedOperationIndex);

        // Valid replacement right after surrogate pair (col 4..5 replaces '中' with '新') succeeds cleanly.
        var validEmojiRequest = new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations =
            [
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriA, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 6), "HELLO"), 1)),
                WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriB, new WorkspaceTextEdit(new OneBasedRange(1, 4, 1, 5), "新"), 1)),
            ],
        };

        var validResult = WorkspaceEditTransactionCoordinator.Execute(validEmojiRequest, resolver);
        Assert.True(validResult.Applied);
        Assert.Equal("HELLO", docA.Text);
        Assert.Equal("a😀新", docB.Text);
    }

    [Fact]
    public void AllowUnopenedTargetsPolicy_BlocksUnopenedByDefaultAndPreservesWasAlreadyOpenFlagWhenAllowed()
    {
        var uriOpen = UriFor("a_open.ts");
        var uriUnopened = UriFor("b_leased.ts");
        var trace = new List<string>();
        var openDoc = new MockWorkspaceEditDocument("win-1", uriOpen, "foo", trace) { WasAlreadyOpen = true };
        var leasedDoc = new MockWorkspaceEditDocument("win-1", uriUnopened, "foo", trace) { WasAlreadyOpen = false };

        var resolver = new MockResolver();
        resolver.Add(openDoc);
        resolver.Add(leasedDoc);

        WorkspaceEditOperation[] ops =
        [
            WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriOpen, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "bar"), 1)),
            WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(uriUnopened, new WorkspaceTextEdit(new OneBasedRange(1, 1, 1, 4), "bar"), 1)),
        ];

        // Default AllowUnopenedTargets == false rejects leased unopened target with zero side effects.
        var rejected = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            Operations = ops,
        }, resolver);

        Assert.False(rejected.Applied);
        Assert.Equal(WorkspaceEditFailureReason.TargetNotFound, rejected.FailureReason);
        Assert.Equal(uriUnopened, rejected.FailedResource);
        Assert.Equal(1, rejected.FailedOperationIndex);
        Assert.Equal("foo", openDoc.Text);
        Assert.Equal("foo", leasedDoc.Text);

        // AllowUnopenedTargets == true commits both and accurately tags WasAlreadyOpen in outcomes.
        var allowed = WorkspaceEditTransactionCoordinator.Execute(new WorkspaceEditRequest
        {
            WindowId = "win-1",
            AllowUnopenedTargets = true,
            Operations = ops,
        }, resolver);

        Assert.True(allowed.Applied);
        Assert.Equal(2, allowed.Targets.Count);
        Assert.True(allowed.Targets[0].WasAlreadyOpen);
        Assert.False(allowed.Targets[1].WasAlreadyOpen);
        Assert.Equal("bar", openDoc.Text);
        Assert.Equal("bar", leasedDoc.Text);
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class MockWorkspaceEditDocument(
        string windowId,
        Uri canonicalUri,
        string initialText,
        List<string> trace) : IWorkspaceEditDocument
    {
        private string? previousText;
        private int previousVersion;
        private int version = 1;

        public string Text { get; private set; } = initialText;
        public Uri CanonicalUri { get; } = canonicalUri;
        public string WindowId { get; } = windowId;
        public bool WasAlreadyOpen { get; set; } = true;
        public bool IsDisposed { get; set; }
        public bool IsWritable { get; set; } = true;
        public int HostMirrorVersion => version;
        public int WorkingCopyVersion => version;
        public int EditorDocumentVersion => version;
        public bool IsMirrorSynchronized => true;
        public WorkspaceEditEndOfLine EndOfLine => WorkspaceEditEndOfLine.Lf;

        public bool FailCommit { get; set; }
        public bool CanRollback { get; set; } = true;

        private string FileLabel => Path.GetFileName(CanonicalUri.LocalPath);

        public WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch)
        {
            trace.Add($"validate:{FileLabel}");
            for (int i = 0; i < batch.Edits.Count; i++)
            {
                var edit = batch.Edits[i];
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.Start, out _, out var startErr))
                    return WorkspaceEditValidationResult.Invalid(MapCoordError(startErr), "Invalid start coordinate", i);
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.End, out _, out var endErr))
                    return WorkspaceEditValidationResult.Invalid(MapCoordError(endErr), "Invalid end coordinate", i);
            }

            return WorkspaceEditValidationResult.Valid();
        }

        public WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch)
        {
            trace.Add($"commit:{FileLabel}");
            if (FailCommit)
            {
                return new WorkspaceEditCommitResult(
                    Applied: false,
                    Changed: false,
                    VersionBefore: version,
                    VersionAfter: version,
                    AlternativeVersionAfter: version,
                    FailureReason: WorkspaceEditFailureReason.CommitFailed,
                    Message: $"Simulated commit failure on {FileLabel}");
            }

            var resolved = new List<(int Start, int End, string Replacement)>(batch.Edits.Count);
            for (int i = 0; i < batch.Edits.Count; i++)
            {
                var edit = batch.Edits[i];
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.Start, out int start, out var startErr))
                    return new WorkspaceEditCommitResult(false, false, version, version, version, MapCoordError(startErr), "Invalid start", i);
                if (!TextCoordinateConverter.TryGetUtf16Offset(Text, edit.Range.End, out int end, out var endErr))
                    return new WorkspaceEditCommitResult(false, false, version, version, version, MapCoordError(endErr), "Invalid end", i);
                resolved.Add((start, end, edit.Text));
            }

            // Apply edits from end to start so earlier offsets remain valid.
            resolved.Sort(static (a, b) => b.Start.CompareTo(a.Start));
            var next = Text;
            for (int i = 0; i < resolved.Count; i++)
            {
                var (start, end, replacement) = resolved[i];
                next = string.Concat(next.AsSpan(0, start), replacement, next.AsSpan(end));
            }

            previousText = Text;
            previousVersion = version;
            bool changed = !string.Equals(next, Text, StringComparison.Ordinal);
            Text = next;
            if (changed)
                version++;

            return new WorkspaceEditCommitResult(
                Applied: true,
                Changed: changed,
                VersionBefore: previousVersion,
                VersionAfter: version,
                AlternativeVersionAfter: version);
        }

        public bool TryRollbackLastCommit()
        {
            trace.Add($"rollback:{FileLabel}");
            if (!CanRollback || previousText is null)
                return false;

            Text = previousText;
            version = previousVersion;
            previousText = null;
            return true;
        }

        private static WorkspaceEditFailureReason MapCoordError(TextCoordinateError err) => err switch
        {
            TextCoordinateError.SurrogatePairBoundary => WorkspaceEditFailureReason.SurrogatePairBoundary,
            TextCoordinateError.InsideCrLf => WorkspaceEditFailureReason.InvalidEndOfLine,
            _ => WorkspaceEditFailureReason.InvalidRange,
        };
    }

    private sealed class MockResolver : IWorkspaceEditTargetResolver
    {
        private readonly Dictionary<string, IWorkspaceEditDocument> byUri = new(StringComparer.Ordinal);

        public void Add(IWorkspaceEditDocument doc) =>
            byUri[WorkspaceEditTransactionCoordinator.CanonicalUriKey(doc.CanonicalUri)] = doc;

        public IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri) =>
            byUri.GetValueOrDefault(WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri));

        public IWorkspaceEditDocument? ResolveByEditorId(string editorId) => null;
    }
}
