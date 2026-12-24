using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Desktop.LanguageServices;

/// <summary>
/// Unified cross-file LSP <c>WorkspaceEdit</c> executor bridging <see cref="LanguageClientWorkspaceEdit"/>
/// to <see cref="WorkspaceEditTransactionCoordinator"/>, <see cref="DocumentSessionRegistry"/>, and
/// <see cref="EditorDocument.ApplyEdits"/>.
/// Guarantees:
/// - Rejects any unsupported resource operations (create/rename/delete) atomically with zero mutations.
/// - Validates unopened targets strictly reside inside active trusted workspace roots and exist on disk.
/// - Acquires temporary <see cref="DocumentLeaseKind.Background"/> leases for unopened targets (never writes to disk).
/// - Preflight-validates all open + unopened targets in stable canonical URI order before committing any buffer.
/// - Commits each document via <see cref="EditorDocument.ApplyEdits"/> as a single undoable step (never <c>SetText</c>).
/// - Rolls back in reverse order and releases newly acquired clean leases on any failure.
/// - Keeps modified unopened files as dirty working copies and optionally shows them as background tabs without stealing focus.
/// </summary>
internal static class LspWorkspaceEditCoordinator
{
    public static WorkspaceEditPreviewPlan BuildPreview(
        Workbench owner,
        LanguageClientWorkspaceEdit edit)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(edit);

        var (request, _) = BuildWorkspaceEditRequest(
            windowId: owner.WindowId.Value,
            edit: edit,
            source: "lsp.preview",
            resolveCanonicalUri: uri => owner.ResolveOpenSessionUriForLsp(uri) ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri));

        return WorkspaceEditTransactionCoordinator.BuildPreview(
            request,
            uri => owner.ResolveOpenSessionUriForLsp(uri) is not null);
    }

    public static async Task<LspWorkspaceEditApplyResult> ExecuteAsync(
        Workbench owner,
        LanguageClientWorkspaceEdit edit,
        string source,
        bool openModifiedUnopenedFilesInTab,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(edit);

        var expectedEpoch = owner.WorkspaceEpoch;
        if (!owner.WindowScope.IsActive || !owner.UiDispatcher.IsAlive || owner.IsTeardownStarted)
            return LspWorkspaceEditApplyResult.Rejected("Window is closed or tearing down.");

        if (!owner.IsWorkspaceTrusted)
            return LspWorkspaceEditApplyResult.Rejected("Workspace is not trusted; refusing to apply LSP workspace edit.");

        var initialPreview = BuildPreview(owner, edit);
        if (edit.HasResourceOperations || initialPreview.HasUnsupportedOperations)
        {
            return LspWorkspaceEditApplyResult.Rejected(
                initialPreview.UnsupportedOperationReason ?? "Resource operations (create, rename, delete) are not supported in LSP workspace edits.",
                preview: initialPreview,
                failedOperationIndex: initialPreview.UnsupportedOperationIndex);
        }

        if (edit.IsEmpty || initialPreview.TotalEditCount == 0)
            return LspWorkspaceEditApplyResult.Empty(initialPreview);

        // Step 1: On UI thread, classify targets into already-open vs unopened and validate path boundaries.
        TargetPlanResult plan;
        try
        {
            plan = await owner.InvokeOnUiAsync(() => PlanTargetsOnUi(owner, edit, expectedEpoch), cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return LspWorkspaceEditApplyResult.Rejected("Window is closed.", initialPreview);
        }

        if (plan.FailureReason is not null)
        {
            return LspWorkspaceEditApplyResult.Rejected(
                plan.FailureReason,
                preview: initialPreview,
                failedOperationIndex: plan.FailedOperationIndex);
        }

        // Step 2: Acquire temporary background leases for unopened targets in deterministic order (no disk writes).
        var acquiredUnopened = new List<AcquiredUnopenedTarget>(plan.UnopenedTargets.Count);
        var acquiredByRealKey = new Dictionary<string, AcquiredUnopenedTarget>(StringComparer.Ordinal);
        try
        {
            for (int i = 0; i < plan.UnopenedTargets.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var target = plan.UnopenedTargets[i];
                var lease = await owner.DocumentSessions
                    .OpenLeaseAsync(target.CanonicalUri, DocumentLeaseKind.Background, cancellation)
                    .ConfigureAwait(false);

                var entry = new AcquiredUnopenedTarget(target.RealUriKey, lease.Session.CanonicalUri, lease);
                acquiredUnopened.Add(entry);
                acquiredByRealKey[target.RealUriKey] = entry;
            }

            // Step 3: Preflight-validate and commit atomically on UI thread via WorkspaceEditTransactionCoordinator.
            return await owner.InvokeOnUiAsync(() =>
            {
                if (!owner.WindowScope.IsActive || owner.IsTeardownStarted)
                {
                    ReleaseAllLeasesSafely(acquiredUnopened);
                    return LspWorkspaceEditApplyResult.Rejected("Window closed before workspace edit could be committed.", initialPreview);
                }

                if (owner.WorkspaceEpoch != expectedEpoch)
                {
                    ReleaseAllLeasesSafely(acquiredUnopened);
                    return LspWorkspaceEditApplyResult.Rejected("Workspace changed before workspace edit could be committed.", initialPreview);
                }

                if (!owner.IsWorkspaceTrusted)
                {
                    ReleaseAllLeasesSafely(acquiredUnopened);
                    return LspWorkspaceEditApplyResult.Rejected("Workspace trust was revoked before workspace edit could be committed.", initialPreview);
                }

                var targetsByCanonicalKey = new Dictionary<string, ResolvedTargetEntry>(StringComparer.Ordinal);
                var canonicalByRealKey = new Dictionary<string, Uri>(StringComparer.Ordinal);

                // Resolve open targets fresh on UI thread to ensure none were disposed concurrently.
                foreach (var open in plan.OpenTargets)
                {
                    var liveSession = owner.FindOpenSessionForLspOnUi(open.CanonicalUri);
                    if (liveSession is null || liveSession.IsDisposed)
                    {
                        ReleaseAllLeasesSafely(acquiredUnopened);
                        return LspWorkspaceEditApplyResult.Rejected(
                            $"Open document '{open.CanonicalUri}' was closed before edits could be applied.",
                            initialPreview);
                    }

                    var cKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(liveSession.CanonicalUri);
                    targetsByCanonicalKey[cKey] = new ResolvedTargetEntry(liveSession, WasAlreadyOpen: true, BackgroundLease: null);
                    canonicalByRealKey[open.RealUriKey] = liveSession.CanonicalUri;
                }

                // Add acquired unopened targets.
                foreach (var acq in acquiredUnopened)
                {
                    if (acq.Lease.Session.IsDisposed)
                    {
                        ReleaseAllLeasesSafely(acquiredUnopened);
                        return LspWorkspaceEditApplyResult.Rejected(
                            $"Document '{acq.CanonicalUri}' was disposed before edits could be applied.",
                            initialPreview);
                    }

                    var cKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(acq.Lease.Session.CanonicalUri);
                    if (!targetsByCanonicalKey.ContainsKey(cKey))
                    {
                        bool alreadyInTab = owner.HasAnyTabForSessionOnUi(acq.Lease.Session);
                        targetsByCanonicalKey[cKey] = new ResolvedTargetEntry(
                            acq.Lease.Session,
                            WasAlreadyOpen: alreadyInTab,
                            BackgroundLease: acq.Lease);
                    }
                    canonicalByRealKey[acq.RealUriKey] = acq.Lease.Session.CanonicalUri;
                }

                var (request, totalEdits) = BuildWorkspaceEditRequest(
                    windowId: owner.WindowId.Value,
                    edit: edit,
                    source: string.IsNullOrWhiteSpace(source) ? "lsp" : source,
                    resolveCanonicalUri: uri =>
                    {
                        var rKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(uri);
                        return canonicalByRealKey.TryGetValue(rKey, out var resolved)
                            ? resolved
                            : WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri);
                    });

                var preview = WorkspaceEditTransactionCoordinator.BuildPreview(
                    request,
                    uri =>
                    {
                        var cKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri);
                        return targetsByCanonicalKey.TryGetValue(cKey, out var t) && t.WasAlreadyOpen;
                    });

                var resolver = new LspTargetResolver(owner, owner.WindowId.Value, targetsByCanonicalKey);
                var execResult = WorkspaceEditTransactionCoordinator.Execute(request, resolver);

                if (!execResult.Applied)
                {
                    ReleaseAllLeasesSafely(acquiredUnopened);
                    return LspWorkspaceEditApplyResult.Rejected(
                        execResult.Message ?? $"Workspace edit rejected ({execResult.FailureReason}).",
                        preview: preview,
                        failedOperationIndex: execResult.FailedOperationIndex);
                }

                var modifiedFiles = new List<Uri>();
                var openedUnopenedFiles = new List<Uri>();
                var changedCanonicalKeys = new HashSet<string>(StringComparer.Ordinal);

                for (int i = 0; i < execResult.Targets.Count; i++)
                {
                    var outcome = execResult.Targets[i];
                    if (!outcome.Changed)
                        continue;

                    modifiedFiles.Add(outcome.CanonicalUri);
                    changedCanonicalKeys.Add(WorkspaceEditTransactionCoordinator.CanonicalUriKey(outcome.CanonicalUri));
                    if (!outcome.WasAlreadyOpen)
                        openedUnopenedFiles.Add(outcome.CanonicalUri);
                }

                // Post-commit lease & tab presentation handling for previously unopened files:
                // - Unchanged unopened files -> release temporary background lease cleanly.
                // - Modified unopened files -> keep dirty working copy (NEVER write to disk!);
                //   when openModifiedUnopenedFilesInTab == true, open as a background tab in active group
                //   without stealing focus from the user's current editor, then hand off lease ownership to the tab's View lease.
                EditorTab? previousActiveTab = openModifiedUnopenedFilesInTab
                    ? owner.GetCurrentActiveTabForLspOnUi()
                    : null;
                EditorGroup? targetGroup = openModifiedUnopenedFilesInTab
                    ? owner.GetPrimaryEditorGroupForLspTest()
                    : null;
                bool openedAnyBackgroundTab = false;

                foreach (var acq in acquiredUnopened)
                {
                    var cKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(acq.Lease.Session.CanonicalUri);
                    bool wasModified = changedCanonicalKeys.Contains(cKey);
                    bool alreadyHadTab = targetsByCanonicalKey.TryGetValue(cKey, out var entry) && entry.WasAlreadyOpen;

                    if (!wasModified || alreadyHadTab)
                    {
                        // Clean unopened target (or raced existing tab): release temporary background lease.
                        try { acq.Lease.Release(discard: false); } catch { }
                        continue;
                    }

                    if (openModifiedUnopenedFilesInTab && targetGroup is not null)
                    {
                        owner.ShowSessionInGroupCore(acq.Lease.Session, targetGroup, preserveFocus: true);
                        // Tab now owns a View lease; release the temporary Background lease so closing the tab
                        // sees a single View lease and properly triggers the dirty save confirmation prompt.
                        try { acq.Lease.Release(discard: false); } catch { }
                        openedAnyBackgroundTab = true;
                    }
                    // When openModifiedUnopenedFilesInTab == false, retain the dirty background lease in memory
                    // without writing to disk or discarding the modified buffer.
                }

                // ShowSessionInGroupCore activates a new tab when added to the currently active group;
                // restore focus/selection back to the user's previously active tab so background edits never steal focus.
                if (openedAnyBackgroundTab && previousActiveTab is not null && !previousActiveTab.Session.IsDisposed)
                {
                    owner.RestoreActiveTabAfterBackgroundOpenOnUi(previousActiveTab);
                }

                return new LspWorkspaceEditApplyResult(
                    Applied: true,
                    FailureReason: null,
                    ModifiedFiles: modifiedFiles,
                    OpenedUnopenedFiles: openedUnopenedFiles,
                    TotalEditCount: totalEdits,
                    Preview: preview);
            }, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ReleaseAllLeasesSafely(acquiredUnopened);
            throw;
        }
        catch (Exception ex)
        {
            ReleaseAllLeasesSafely(acquiredUnopened);
            return LspWorkspaceEditApplyResult.Rejected($"Workspace edit failed: {ex.Message}", initialPreview);
        }
    }

    private static TargetPlanResult PlanTargetsOnUi(
        Workbench owner,
        LanguageClientWorkspaceEdit edit,
        long expectedEpoch)
    {
        if (!owner.WindowScope.IsActive || owner.IsTeardownStarted)
            return TargetPlanResult.Failed("Window is closed or tearing down.");
        if (owner.WorkspaceEpoch != expectedEpoch)
            return TargetPlanResult.Failed("Workspace changed while planning LSP workspace edit.");
        if (!owner.IsWorkspaceTrusted)
            return TargetPlanResult.Failed("Workspace is not trusted; refusing to apply LSP workspace edit.");

        var trustedRoots = CollectNormalizedWorkspaceRoots(owner);
        var openTargets = new List<PlannedTargetUri>();
        var unopenedTargets = new List<PlannedTargetUri>();
        var seenRealKeys = new HashSet<string>(StringComparer.Ordinal);

        int opIndex = 0;
        for (int i = 0; i < edit.DocumentEdits.Count; i++)
        {
            var docEdit = edit.DocumentEdits[i];
            int firstOpForDoc = opIndex;
            opIndex += docEdit.Edits.Count;

            if (docEdit.Edits.Count == 0)
                continue;

            var uri = docEdit.DocumentUri;
            if (uri is null)
                return TargetPlanResult.Failed("Workspace edit contains a null document URI.", firstOpForDoc);

            var realKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(uri);
            if (!seenRealKeys.Add(realKey))
                continue;

            var openSession = owner.FindOpenSessionForLspOnUi(uri);
            if (openSession is not null)
            {
                if (openSession.IsDisposed)
                    return TargetPlanResult.Failed($"Target document '{uri}' has been disposed.", firstOpForDoc);
                openTargets.Add(new PlannedTargetUri(realKey, openSession.CanonicalUri));
                continue;
            }

            // Unopened file: MUST be a local file URI, exist on disk, and reside inside a trusted workspace root!
            if (!uri.IsFile)
            {
                return TargetPlanResult.Failed(
                    $"Unopened target '{uri}' is not a local file URI.",
                    firstOpForDoc);
            }

            string rawPath = uri.LocalPath;
            if (string.IsNullOrWhiteSpace(rawPath) ||
                rawPath.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                HasParentTraversalSegment(rawPath))
            {
                return TargetPlanResult.Failed(
                    $"Unopened target path '{uri}' is invalid.",
                    firstOpForDoc);
            }

            string fullPath;
            string realPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
                realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
            }
            catch
            {
                return TargetPlanResult.Failed(
                    $"Unopened target path '{uri}' could not be resolved.",
                    firstOpForDoc);
            }

            if (!File.Exists(fullPath))
            {
                return TargetPlanResult.Failed(
                    $"Unopened target file '{fullPath}' does not exist on disk.",
                    firstOpForDoc);
            }

            if (trustedRoots.Count == 0 || !IsPathWithinAnyRoot(realPath, trustedRoots))
            {
                return TargetPlanResult.Failed(
                    $"Refusing to edit unopened file '{fullPath}' outside the trusted workspace.",
                    firstOpForDoc);
            }

            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));
            unopenedTargets.Add(new PlannedTargetUri(realKey, canonicalUri));
        }

        // Sort unopened targets deterministically by canonical URI key before acquiring leases.
        unopenedTargets.Sort(static (a, b) => StringComparer.Ordinal.Compare(
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(a.CanonicalUri),
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(b.CanonicalUri)));

        return TargetPlanResult.Success(openTargets, unopenedTargets);
    }

    private static List<string> CollectNormalizedWorkspaceRoots(Workbench owner)
    {
        var roots = new List<string>();
        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                var normalized = LanguageServerConfigParser.NormalizePathWithRealTarget(path);
                if (!roots.Contains(normalized, comparer))
                    roots.Add(normalized);
            }
            catch
            {
            }
        }

        var mounted = owner.WorkspaceRoots;
        for (int i = 0; i < mounted.Count; i++)
            TryAdd(mounted[i].FullPath);

        var snapshot = owner.ConfigurationSnapshot;
        for (int i = 0; i < snapshot.WorkspaceFolders.Count; i++)
            TryAdd(snapshot.WorkspaceFolders[i].FullPath);

        TryAdd(owner.WorkspaceFolderPath);
        TryAdd(owner.WorkspaceScope?.WorkspaceRootPath);
        return roots;
    }

    private static bool HasParentTraversalSegment(string path)
    {
        var span = path.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '/' || span[i] == '\\')
            {
                var segment = span.Slice(start, i - start);
                if (segment.SequenceEqual(".."))
                    return true;
                start = i + 1;
            }
        }
        return false;
    }

    private static bool IsPathWithinAnyRoot(string normalizedRealPath, List<string> normalizedRoots)
    {
        for (int i = 0; i < normalizedRoots.Count; i++)
        {
            if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedRealPath, normalizedRoots[i]))
                return true;
        }
        return false;
    }

    private static (WorkspaceEditRequest Request, int TotalEditCount) BuildWorkspaceEditRequest(
        string windowId,
        LanguageClientWorkspaceEdit edit,
        string source,
        Func<Uri, Uri> resolveCanonicalUri)
    {
        var operations = new List<WorkspaceEditOperation>();
        int totalEditCount = 0;

        for (int i = 0; i < edit.DocumentEdits.Count; i++)
        {
            var docEdit = edit.DocumentEdits[i];
            var resolvedUri = resolveCanonicalUri(docEdit.DocumentUri);
            for (int j = 0; j < docEdit.Edits.Count; j++)
            {
                var te = docEdit.Edits[j];
                var range = new OneBasedRange(
                    te.StartLineNumber,
                    te.StartColumn,
                    te.EndLineNumber,
                    te.EndColumn);
                var entry = new WorkspaceTextEditEntry(
                    Resource: resolvedUri,
                    Edit: new WorkspaceTextEdit(range, te.NewText),
                    ExpectedDocumentVersion: docEdit.Version);
                operations.Add(WorkspaceEditOperation.Text(entry));
                totalEditCount++;
            }
        }

        for (int i = 0; i < edit.ResourceOperations.Count; i++)
        {
            var op = edit.ResourceOperations[i];
            var (kind, resource, description) = op.Kind switch
            {
                LanguageClientResourceOperationKind.Create => (
                    WorkspaceEditOperationKind.ResourceCreate,
                    op.Uri,
                    "File creation in LSP workspace edit is not supported."),
                LanguageClientResourceOperationKind.Rename => (
                    WorkspaceEditOperationKind.ResourceRename,
                    op.OldUri ?? op.NewUri,
                    "File rename in LSP workspace edit is not supported."),
                _ => (
                    WorkspaceEditOperationKind.ResourceDelete,
                    op.Uri,
                    "File deletion in LSP workspace edit is not supported."),
            };

            operations.Add(WorkspaceEditOperation.Unsupported(kind, resource, description));
        }

        var request = new WorkspaceEditRequest
        {
            WindowId = windowId,
            Operations = operations,
            Source = source,
            UndoStopBefore = true,
            UndoStopAfter = true,
            RequireExpectedVersion = false,
            AllowUnopenedTargets = true,
        };

        return (request, totalEditCount);
    }

    private static void ReleaseAllLeasesSafely(List<AcquiredUnopenedTarget> leases)
    {
        for (int i = leases.Count - 1; i >= 0; i--)
        {
            try
            {
                if (!leases[i].Lease.IsReleased)
                    leases[i].Lease.Release(discard: false);
            }
            catch
            {
            }
        }
    }

    private static WorkspaceEditFailureReason MapArcFailure(EditorDocumentEditFailureReason reason) => reason switch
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

    private static EndOfLineSequence? MapArcEol(WorkspaceEditEndOfLine? eol) => eol switch
    {
        WorkspaceEditEndOfLine.Lf => EndOfLineSequence.LF,
        WorkspaceEditEndOfLine.Crlf => EndOfLineSequence.CRLF,
        _ => null,
    };

    private sealed record PlannedTargetUri(string RealUriKey, Uri CanonicalUri);

    private sealed record AcquiredUnopenedTarget(string RealUriKey, Uri CanonicalUri, DocumentSessionLease Lease);

    private sealed record ResolvedTargetEntry(
        EditorSession Session,
        bool WasAlreadyOpen,
        DocumentSessionLease? BackgroundLease);

    private sealed record TargetPlanResult(
        string? FailureReason,
        int? FailedOperationIndex,
        IReadOnlyList<PlannedTargetUri> OpenTargets,
        IReadOnlyList<PlannedTargetUri> UnopenedTargets)
    {
        public static TargetPlanResult Failed(string reason, int? failedOpIndex = null) =>
            new(reason, failedOpIndex, [], []);

        public static TargetPlanResult Success(
            IReadOnlyList<PlannedTargetUri> openTargets,
            IReadOnlyList<PlannedTargetUri> unopenedTargets) =>
            new(null, null, openTargets, unopenedTargets);
    }

    private sealed class LspTargetResolver(
        Workbench owner,
        string windowId,
        Dictionary<string, ResolvedTargetEntry> targetsByCanonicalKey) : IWorkspaceEditTargetResolver
    {
        public IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri)
        {
            var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
            if (!targetsByCanonicalKey.TryGetValue(key, out var entry))
                return null;

            return new LspEditDocumentAdapter(owner, entry.Session, entry.WasAlreadyOpen, windowId);
        }

        public IWorkspaceEditDocument? ResolveByEditorId(string editorId) => null;
    }

    private sealed class LspEditDocumentAdapter(
        Workbench owner,
        EditorSession session,
        bool wasAlreadyOpen,
        string windowId) : IWorkspaceEditDocument
    {
        public Uri CanonicalUri => session.CanonicalUri;
        public string WindowId => windowId;
        public long SessionId => session.SessionId;
        public bool WasAlreadyOpen => wasAlreadyOpen;
        public bool IsDisposed => session.IsDisposed || session.Buffer.IsDisposed;
        public bool IsWritable => !IsDisposed && !owner.IsSessionReadOnlyOnUi(session);
        public int HostMirrorVersion => IsDisposed ? 0 : session.Buffer.Version;
        public int WorkingCopyVersion => IsDisposed ? 0 : session.Document.Version;
        public int EditorDocumentVersion => IsDisposed ? 0 : session.Buffer.Version;
        public bool IsMirrorSynchronized => !IsDisposed;
        public WorkspaceEditEndOfLine EndOfLine =>
            !IsDisposed && session.Buffer.EndOfLine == "\r\n"
                ? WorkspaceEditEndOfLine.Crlf
                : WorkspaceEditEndOfLine.Lf;

        public WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch)
        {
            var arcBatch = ToArcBatch(batch);
            var validation = session.Buffer.ValidateEdits(arcBatch);
            return validation.IsValid
                ? WorkspaceEditValidationResult.Valid()
                : WorkspaceEditValidationResult.Invalid(
                    MapArcFailure(validation.FailureReason),
                    validation.Message ?? "Arc EditorDocument validation failed.",
                    validation.FailedEditIndex);
        }

        public WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch)
        {
            var arcBatch = ToArcBatch(batch);
            var result = session.Buffer.ApplyEdits(arcBatch);
            return new WorkspaceEditCommitResult(
                result.Applied,
                result.Changed,
                result.VersionBefore,
                result.VersionAfter,
                result.AlternativeVersionAfter,
                MapArcFailure(result.FailureReason),
                result.Message,
                result.FailedEditIndex);
        }

        public bool TryRollbackLastCommit() => !IsDisposed && session.Buffer.Undo();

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
                SetEndOfLine = MapArcEol(batch.SetEndOfLine),
                Source = batch.Source,
                UndoGroupId = batch.UndoGroupId,
            };
        }
    }
}
