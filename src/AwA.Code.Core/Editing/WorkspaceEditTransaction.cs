namespace AwA.Code.Core.Editing;

/// <summary>
/// Pure all-or-nothing transaction coordinator for WorkspaceEdit and TextEditor.edit.
/// Performs unsupported-op rejection, text/EOL safety checks, window/permission/mirror/version verification,
/// and full multi-target preflight validation before mutating any document.
/// </summary>
public static class WorkspaceEditTransactionCoordinator
{
    public static string CanonicalUriKey(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsFile)
        {
            var fullPath = Path.GetFullPath(GetNormalizedLocalPath(uri));
            return OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
        }

        return uri.AbsoluteUri;
    }

    public static Uri CanonicalizeUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsFile ? new Uri(Path.GetFullPath(GetNormalizedLocalPath(uri))) : uri;
    }

    /// <summary>
    /// Unescapes percent-encoded Windows drive colons in <c>file://</c> URIs (for example
    /// <c>file:///c%3A/Users/...</c> emitted by Roslyn and VS Code LSP servers) so <see cref="Uri"/>
    /// parses the drive root cleanly on Windows.
    /// </summary>
    public static string NormalizeFileUriString(string uriString)
    {
        if (string.IsNullOrWhiteSpace(uriString))
            return uriString;

        int prefixLen = 0;
        if (uriString.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            prefixLen = "file:///".Length;
        else if (uriString.StartsWith("file://localhost/", StringComparison.OrdinalIgnoreCase))
            prefixLen = "file://localhost/".Length;

        if (prefixLen > 0 &&
            uriString.Length >= prefixLen + 4 &&
            char.IsAsciiLetter(uriString[prefixLen]) &&
            uriString[prefixLen + 1] == '%' &&
            uriString[prefixLen + 2] == '3' &&
            (uriString[prefixLen + 3] == 'A' || uriString[prefixLen + 3] == 'a') &&
            (uriString.Length == prefixLen + 4 || uriString[prefixLen + 4] == '/'))
        {
            return string.Concat(uriString.AsSpan(0, prefixLen + 1), ":", uriString.AsSpan(prefixLen + 4));
        }

        return uriString;
    }

    /// <summary>
    /// Extracts a normalized local path from a file <see cref="Uri"/>, repairing leading-slash Windows drive
    /// paths (<c>\c:\...</c> / <c>/c:/...</c>) produced when an LSP server percent-encodes the drive colon.
    /// </summary>
    public static string GetNormalizedLocalPath(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return NormalizeWindowsDriveLocalPath(uri.LocalPath, OperatingSystem.IsWindows());
    }

    internal static string NormalizeWindowsDriveLocalPath(string localPath, bool isWindows)
    {
        if (!isWindows || string.IsNullOrEmpty(localPath))
            return localPath;

        if (localPath.Length >= 3 &&
            (localPath[0] == '\\' || localPath[0] == '/') &&
            char.IsAsciiLetter(localPath[1]) &&
            localPath[2] == ':' &&
            (localPath.Length == 3 || localPath[3] == '\\' || localPath[3] == '/'))
        {
            return localPath[1..].Replace('/', '\\');
        }

        return localPath;
    }

    /// <summary>
    /// Builds a lock-free, side-effect-free preview plan summarizing all target files (sorted stably
    /// by canonical resource key), edit counts, open/unopened status, expected versions, and any
    /// unsupported operations that would cause the transaction to be rejected.
    /// </summary>
    public static WorkspaceEditPreviewPlan BuildPreview(
        WorkspaceEditRequest request,
        Func<Uri, bool> isDocumentOpen)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(isDocumentOpen);
        ArgumentNullException.ThrowIfNull(request.Operations);

        var grouped = new Dictionary<string, UriGroup>(StringComparer.Ordinal);
        var orderedGroups = new List<UriGroup>();
        string? sourceResourceKey = request.SourceResource is not null
            ? CanonicalUriKey(CanonicalizeUri(request.SourceResource))
            : null;

        bool hasUnsupported = false;
        int? unsupportedIndex = null;
        string? unsupportedReason = null;
        int totalEditCount = 0;

        for (int i = 0; i < request.Operations.Count; i++)
        {
            var op = request.Operations[i];
            if (op is null)
            {
                if (!hasUnsupported)
                {
                    hasUnsupported = true;
                    unsupportedIndex = i;
                    unsupportedReason = $"Operation at index {i} is null.";
                }
                continue;
            }

            if (op.Kind != WorkspaceEditOperationKind.TextEdit || op.TextEdit is null)
            {
                if (!hasUnsupported)
                {
                    hasUnsupported = true;
                    unsupportedIndex = i;
                    unsupportedReason = $"Unsupported workspace edit operation '{op.Kind}' at index {i}: {op.Description ?? "not supported"}.";
                }
                continue;
            }

            var entry = op.TextEdit;
            var canonical = CanonicalizeUri(entry.Resource);
            var key = CanonicalUriKey(canonical);

            if (!grouped.TryGetValue(key, out var group))
            {
                group = new UriGroup(canonical, key);
                if (request.SourceDocumentVersion.HasValue &&
                    sourceResourceKey is not null &&
                    string.Equals(sourceResourceKey, key, StringComparison.Ordinal))
                {
                    group.ExpectedVersion = request.SourceDocumentVersion.Value;
                }

                grouped[key] = group;
                orderedGroups.Add(group);
            }

            if (entry.ExpectedDocumentVersion.HasValue && !group.ExpectedVersion.HasValue)
                group.ExpectedVersion = entry.ExpectedDocumentVersion.Value;

            group.Edits.Add(entry.Edit);
            group.OperationIndices.Add(i);
            totalEditCount++;
        }

        orderedGroups.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.CanonicalKey, b.CanonicalKey));

        var files = new WorkspaceEditFilePreview[orderedGroups.Count];
        for (int i = 0; i < orderedGroups.Count; i++)
        {
            var group = orderedGroups[i];
            files[i] = new WorkspaceEditFilePreview(
                CanonicalUri: group.CanonicalUri,
                EditCount: group.Edits.Count,
                IsCurrentlyOpen: isDocumentOpen(group.CanonicalUri),
                ExpectedVersion: group.ExpectedVersion,
                Edits: group.Edits.AsReadOnly());
        }

        return new WorkspaceEditPreviewPlan(
            Files: files,
            TotalEditCount: totalEditCount,
            HasUnsupportedOperations: hasUnsupported,
            UnsupportedOperationIndex: unsupportedIndex,
            UnsupportedOperationReason: unsupportedReason);
    }

    public static WorkspaceEditExecutionResult Execute(
        WorkspaceEditRequest request,
        IWorkspaceEditTargetResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(request.Operations);
        ArgumentException.ThrowIfNullOrEmpty(request.WindowId);

        if (request.SetEndOfLine is { } requestedEol &&
            requestedEol != WorkspaceEditEndOfLine.Lf &&
            requestedEol != WorkspaceEditEndOfLine.Crlf)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.InvalidEndOfLine,
                $"Unsupported end-of-line value '{requestedEol}'.");
        }

        // 1. Reject the entire batch if any operation is unsupported or contains invalid text/range.
        for (int i = 0; i < request.Operations.Count; i++)
        {
            var op = request.Operations[i];
            if (op is null)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.UnsupportedOperation,
                    $"Operation at index {i} is null.",
                    failedOperationIndex: i);
            }

            if (op.Kind != WorkspaceEditOperationKind.TextEdit || op.TextEdit is null)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.UnsupportedOperation,
                    $"Unsupported workspace edit operation '{op.Kind}' at index {i}: {op.Description ?? "not supported"}.",
                    op.Resource,
                    i);
            }

            var entry = op.TextEdit;
            var edit = entry.Edit;
            if (edit.Text is null)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.InvalidText,
                    $"Text edit at index {i} has null replacement text.",
                    entry.Resource,
                    i);
            }

            if (edit.Text.Contains('\0'))
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.InvalidText,
                    $"Text edit at index {i} contains a NUL character.",
                    entry.Resource,
                    i);
            }

            if (TextCoordinateConverter.HasUnpairedSurrogate(edit.Text))
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.SurrogatePairBoundary,
                    $"Text edit at index {i} contains an unpaired UTF-16 surrogate code unit.",
                    entry.Resource,
                    i);
            }

            if (TextCoordinateConverter.HasInvalidOrMixedEndOfLine(edit.Text))
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.InvalidEndOfLine,
                    $"Text edit at index {i} contains lone CR or mixed line endings.",
                    entry.Resource,
                    i);
            }

            if (!edit.Range.IsOrdered)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.InvalidRange,
                    $"Text edit at index {i} has an inverted range.",
                    entry.Resource,
                    i);
            }
        }

        // 2. Group operations by target and resolve live documents.
        var plans = new List<PlannedTarget>();
        if (!string.IsNullOrEmpty(request.SourceEditorId))
        {
            var failure = BuildSourceEditorPlan(request, resolver, plans);
            if (failure is not null) return failure;
        }
        else
        {
            if (request.Operations.Count == 0)
            {
                return WorkspaceEditExecutionResult.Succeeded(changed: false, targets: []);
            }

            var failure = BuildWorkspaceUriPlans(request, resolver, plans);
            if (failure is not null) return failure;
        }

        // 3. Preflight validate every target before mutating any document.
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var validation = plan.Target.ValidateBatch(plan.Batch);
            if (!validation.IsValid)
            {
                int? failedOpIndex = validation.FailedEditIndex is { } idx && idx >= 0 && idx < plan.OperationIndices.Count
                    ? plan.OperationIndices[idx]
                    : plan.FirstOperationIndex;
                return WorkspaceEditExecutionResult.Rejected(
                    validation.FailureReason,
                    validation.Message ?? "Document preflight validation failed.",
                    plan.Target.CanonicalUri,
                    failedOpIndex,
                    requiresResync: validation.FailureReason is WorkspaceEditFailureReason.MirrorOutOfSync or WorkspaceEditFailureReason.VersionMismatch);
            }
        }

        // 4. Commit atomically per document; roll back already-committed documents if a later target fails unexpectedly.
        var committed = new List<IWorkspaceEditDocument>(plans.Count);
        var outcomes = new List<WorkspaceEditTargetOutcome>(plans.Count);
        bool anyChanged = false;

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var commit = plan.Target.CommitBatch(plan.Batch);
            if (!commit.Applied)
            {
                List<Uri>? rolledBack = null;
                List<Uri>? unrecoverable = null;
                if (committed.Count > 0)
                {
                    rolledBack = [];
                    unrecoverable = [];
                    for (int r = committed.Count - 1; r >= 0; r--)
                    {
                        var committedTarget = committed[r];
                        bool rolledBackOk;
                        try
                        {
                            rolledBackOk = committedTarget.TryRollbackLastCommit();
                        }
                        catch
                        {
                            rolledBackOk = false;
                        }

                        if (rolledBackOk)
                            rolledBack.Add(committedTarget.CanonicalUri);
                        else
                            unrecoverable.Add(committedTarget.CanonicalUri);
                    }
                }

                int? failedOpIndex = commit.FailedEditIndex is { } idx && idx >= 0 && idx < plan.OperationIndices.Count
                    ? plan.OperationIndices[idx]
                    : plan.FirstOperationIndex;
                var reason = commit.FailureReason == WorkspaceEditFailureReason.None
                    ? WorkspaceEditFailureReason.CommitFailed
                    : commit.FailureReason;
                return WorkspaceEditExecutionResult.Rejected(
                    reason,
                    commit.Message ?? "Document commit failed.",
                    plan.Target.CanonicalUri,
                    failedOpIndex,
                    requiresResync: reason is WorkspaceEditFailureReason.MirrorOutOfSync or WorkspaceEditFailureReason.VersionMismatch
                        || unrecoverable is { Count: > 0 },
                    rolledBackTargets: rolledBack,
                    unrecoverableTargets: unrecoverable);
            }

            if (commit.Changed)
            {
                committed.Add(plan.Target);
                anyChanged = true;
            }

            outcomes.Add(new WorkspaceEditTargetOutcome(
                plan.Target.CanonicalUri,
                plan.Batch.VersionVerified,
                plan.Batch.ExpectedHostMirrorVersion,
                commit.Changed,
                commit.VersionBefore,
                commit.VersionAfter,
                commit.AlternativeVersionAfter,
                plan.Target.WasAlreadyOpen));
        }

        return WorkspaceEditExecutionResult.Succeeded(anyChanged, outcomes);
    }

    private static WorkspaceEditExecutionResult? BuildSourceEditorPlan(
        WorkspaceEditRequest request,
        IWorkspaceEditTargetResolver resolver,
        List<PlannedTarget> plans)
    {
        var target = resolver.ResolveByEditorId(request.SourceEditorId!);
        if (target is null)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.TargetNotFound,
                $"Source editor '{request.SourceEditorId}' was not found or has already closed.",
                request.SourceResource);
        }

        if (target.IsDisposed)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.TargetDisposed,
                $"Source editor '{request.SourceEditorId}' document is already disposed.",
                target.CanonicalUri);
        }

        var targetKey = CanonicalUriKey(target.CanonicalUri);
        if (request.SourceResource is not null && CanonicalUriKey(request.SourceResource) != targetKey)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.TargetMismatch,
                $"Source editor '{request.SourceEditorId}' is bound to '{target.CanonicalUri}', not '{request.SourceResource}'.",
                request.SourceResource);
        }

        var edits = new List<WorkspaceTextEdit>(request.Operations.Count);
        var indices = new List<int>(request.Operations.Count);
        int? expectedVersion = request.SourceDocumentVersion;
        long? expectedSessionId = request.SourceSessionId;
        bool hasMissingVersion = request.RequireExpectedVersion && !expectedVersion.HasValue;
        string? undoGroupId = request.UndoGroupId;

        for (int i = 0; i < request.Operations.Count; i++)
        {
            var entry = request.Operations[i].TextEdit!;
            if (CanonicalUriKey(entry.Resource) != targetKey)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.TargetMismatch,
                    $"TextEditor.edit entry at index {i} targets '{entry.Resource}', which does not match source editor document '{target.CanonicalUri}'.",
                    entry.Resource,
                    i);
            }

            if (entry.ExpectedSessionId.HasValue)
            {
                if (expectedSessionId.HasValue && expectedSessionId.Value != entry.ExpectedSessionId.Value)
                {
                    return WorkspaceEditExecutionResult.Rejected(
                        WorkspaceEditFailureReason.SessionMismatch,
                        $"Conflicting expected session ids ({expectedSessionId.Value} vs {entry.ExpectedSessionId.Value}) for '{target.CanonicalUri}'.",
                        target.CanonicalUri,
                        i,
                        requiresResync: true);
                }

                expectedSessionId = entry.ExpectedSessionId.Value;
            }

            if (entry.ExpectedDocumentVersion.HasValue)
            {
                if (expectedVersion.HasValue && expectedVersion.Value != entry.ExpectedDocumentVersion.Value)
                {
                    return WorkspaceEditExecutionResult.Rejected(
                        WorkspaceEditFailureReason.ConflictingExpectedVersions,
                        $"Conflicting expected document versions ({expectedVersion.Value} vs {entry.ExpectedDocumentVersion.Value}) for '{target.CanonicalUri}'.",
                        target.CanonicalUri,
                        i);
                }

                expectedVersion = entry.ExpectedDocumentVersion.Value;
            }
            else if (request.RequireExpectedVersion && !expectedVersion.HasValue)
            {
                hasMissingVersion = true;
            }

            undoGroupId ??= entry.UndoGroupId;
            edits.Add(entry.Edit);
            indices.Add(i);
        }

        return FinalizeTargetPlan(
            request,
            target,
            edits,
            indices,
            expectedVersion,
            expectedSessionId,
            hasMissingVersion,
            undoGroupId,
            plans);
    }

    private static WorkspaceEditExecutionResult? BuildWorkspaceUriPlans(
        WorkspaceEditRequest request,
        IWorkspaceEditTargetResolver resolver,
        List<PlannedTarget> plans)
    {
        var grouped = new Dictionary<string, UriGroup>(StringComparer.Ordinal);
        var orderedGroups = new List<UriGroup>();

        for (int i = 0; i < request.Operations.Count; i++)
        {
            var entry = request.Operations[i].TextEdit!;
            var canonical = CanonicalizeUri(entry.Resource);
            var key = CanonicalUriKey(canonical);

            if (!grouped.TryGetValue(key, out var group))
            {
                group = new UriGroup(canonical, key);
                grouped[key] = group;
                orderedGroups.Add(group);
            }

            if (entry.ExpectedSessionId.HasValue)
            {
                if (group.ExpectedSessionId.HasValue && group.ExpectedSessionId.Value != entry.ExpectedSessionId.Value)
                {
                    return WorkspaceEditExecutionResult.Rejected(
                        WorkspaceEditFailureReason.SessionMismatch,
                        $"Conflicting expected session ids ({group.ExpectedSessionId.Value} vs {entry.ExpectedSessionId.Value}) for '{canonical}'.",
                        canonical,
                        i,
                        requiresResync: true);
                }

                group.ExpectedSessionId = entry.ExpectedSessionId.Value;
            }

            if (entry.ExpectedDocumentVersion.HasValue)
            {
                if (group.ExpectedVersion.HasValue && group.ExpectedVersion.Value != entry.ExpectedDocumentVersion.Value)
                {
                    return WorkspaceEditExecutionResult.Rejected(
                        WorkspaceEditFailureReason.ConflictingExpectedVersions,
                        $"Conflicting expected document versions ({group.ExpectedVersion.Value} vs {entry.ExpectedDocumentVersion.Value}) for '{canonical}'.",
                        canonical,
                        i);
                }

                group.ExpectedVersion = entry.ExpectedDocumentVersion.Value;
            }
            else
            {
                group.HasUnversionedEntry = true;
            }

            group.UndoGroupId ??= entry.UndoGroupId;
            group.Edits.Add(entry.Edit);
            group.OperationIndices.Add(i);
        }

        // Acquire write plans in stable canonical resource key order while preserving original operation indices.
        orderedGroups.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.CanonicalKey, b.CanonicalKey));

        for (int i = 0; i < orderedGroups.Count; i++)
        {
            var group = orderedGroups[i];
            var target = resolver.ResolveByUri(group.CanonicalUri);
            if (target is null)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.TargetNotFound,
                    $"Target document '{group.CanonicalUri}' is not open.",
                    group.CanonicalUri,
                    group.OperationIndices[0]);
            }

            if (!request.AllowUnopenedTargets && !target.WasAlreadyOpen)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.TargetNotFound,
                    $"Target document '{group.CanonicalUri}' is not open and the edit request does not allow unopened targets.",
                    target.CanonicalUri,
                    group.OperationIndices[0]);
            }

            if (target.IsDisposed)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.TargetDisposed,
                    $"Target document '{group.CanonicalUri}' has been disposed.",
                    target.CanonicalUri,
                    group.OperationIndices[0]);
            }

            var failure = FinalizeTargetPlan(
                request,
                target,
                group.Edits,
                group.OperationIndices,
                group.ExpectedVersion,
                group.ExpectedSessionId,
                group.HasUnversionedEntry,
                group.UndoGroupId ?? request.UndoGroupId,
                plans);
            if (failure is not null) return failure;
        }

        return null;
    }

    private static WorkspaceEditExecutionResult? FinalizeTargetPlan(
        WorkspaceEditRequest request,
        IWorkspaceEditDocument target,
        IReadOnlyList<WorkspaceTextEdit> edits,
        IReadOnlyList<int> operationIndices,
        int? expectedHostVersion,
        long? expectedSessionId,
        bool hasMissingVersion,
        string? undoGroupId,
        List<PlannedTarget> plans)
    {
        int? firstOp = operationIndices.Count > 0 ? operationIndices[0] : null;

        if (!string.Equals(target.WindowId, request.WindowId, StringComparison.Ordinal))
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.WindowMismatch,
                $"Document '{target.CanonicalUri}' belongs to window '{target.WindowId}', not '{request.WindowId}'.",
                target.CanonicalUri,
                firstOp);
        }

        if (expectedSessionId.HasValue && target.SessionId != 0 && expectedSessionId.Value != target.SessionId)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.SessionMismatch,
                $"Stale document session for '{target.CanonicalUri}': expected session {expectedSessionId.Value}, actual {target.SessionId}.",
                target.CanonicalUri,
                firstOp,
                requiresResync: true);
        }

        if (!target.IsWritable)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.ReadOnly,
                $"Document '{target.CanonicalUri}' is read-only.",
                target.CanonicalUri,
                firstOp);
        }

        if (!target.IsMirrorSynchronized)
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.MirrorOutOfSync,
                $"Host document mirror for '{target.CanonicalUri}' is out of sync with the live editor buffer; resynchronization required.",
                target.CanonicalUri,
                firstOp,
                requiresResync: true);
        }

        if (request.RequireExpectedVersion && (hasMissingVersion || !expectedHostVersion.HasValue))
        {
            return WorkspaceEditExecutionResult.Rejected(
                WorkspaceEditFailureReason.MissingExpectedVersion,
                $"Document '{target.CanonicalUri}' edit requires an explicit expected document version.",
                target.CanonicalUri,
                firstOp);
        }

        bool versionVerified = false;
        if (expectedHostVersion.HasValue)
        {
            if (expectedHostVersion.Value != target.HostMirrorVersion)
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.VersionMismatch,
                    $"Stale host mirror version for '{target.CanonicalUri}': expected {expectedHostVersion.Value}, actual {target.HostMirrorVersion}.",
                    target.CanonicalUri,
                    firstOp,
                    requiresResync: true);
            }

            versionVerified = true;
        }

        var batch = new WorkspaceEditDocumentBatch(
            target.CanonicalUri,
            target.EditorDocumentVersion,
            expectedHostVersion,
            versionVerified,
            target.WorkingCopyVersion,
            edits,
            request.UndoStopBefore,
            request.UndoStopAfter,
            request.SetEndOfLine,
            request.Source,
            undoGroupId);

        plans.Add(new PlannedTarget(target, batch, operationIndices));
        return null;
    }

    private sealed class UriGroup(Uri canonicalUri, string canonicalKey)
    {
        public Uri CanonicalUri { get; } = canonicalUri;
        public string CanonicalKey { get; } = canonicalKey;
        public List<WorkspaceTextEdit> Edits { get; } = [];
        public List<int> OperationIndices { get; } = [];
        public int? ExpectedVersion { get; set; }
        public long? ExpectedSessionId { get; set; }
        public bool HasUnversionedEntry { get; set; }
        public string? UndoGroupId { get; set; }
    }

    private sealed record PlannedTarget(
        IWorkspaceEditDocument Target,
        WorkspaceEditDocumentBatch Batch,
        IReadOnlyList<int> OperationIndices)
    {
        public int? FirstOperationIndex => OperationIndices.Count > 0 ? OperationIndices[0] : null;
    }
}
