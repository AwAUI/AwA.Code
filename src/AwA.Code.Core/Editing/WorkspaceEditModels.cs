namespace AwA.Code.Core.Editing;

public enum WorkspaceEditOperationKind
{
    TextEdit = 0,
    ResourceCreate = 1,
    ResourceDelete = 2,
    ResourceRename = 3,
    NotebookCellEdit = 4,
    SnippetTextEdit = 5,
    StagedEdit = 6,
    Unsupported = 7,
}

public enum WorkspaceEditEndOfLine
{
    Lf = 0,
    Crlf = 1,
}

public readonly record struct WorkspaceTextEdit(
    OneBasedRange Range,
    string Text,
    bool ForceMoveMarkers = false);

public sealed record WorkspaceTextEditEntry(
    Uri Resource,
    WorkspaceTextEdit Edit,
    int? ExpectedDocumentVersion = null,
    string? UndoGroupId = null,
    long? ExpectedSessionId = null);

public sealed record WorkspaceEditOperation
{
    private WorkspaceEditOperation(
        WorkspaceEditOperationKind kind,
        WorkspaceTextEditEntry? textEdit,
        Uri? resource,
        string? description)
    {
        Kind = kind;
        TextEdit = textEdit;
        Resource = resource;
        Description = description;
    }

    public WorkspaceEditOperationKind Kind { get; }
    public WorkspaceTextEditEntry? TextEdit { get; }
    public Uri? Resource { get; }
    public string? Description { get; }

    public static WorkspaceEditOperation Text(WorkspaceTextEditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.Resource);
        return new(WorkspaceEditOperationKind.TextEdit, entry, entry.Resource, null);
    }

    public static WorkspaceEditOperation Unsupported(
        WorkspaceEditOperationKind kind,
        Uri? resource,
        string description)
    {
        if (kind == WorkspaceEditOperationKind.TextEdit)
            throw new ArgumentException("Unsupported operation kind cannot be TextEdit.", nameof(kind));
        return new(kind, null, resource, description);
    }
}

/// <summary>
/// Unified transaction input shared by $tryApplyWorkspaceEdit and $tryApplyEdits (TextEditor.edit).
/// </summary>
public sealed record WorkspaceEditRequest
{
    public required string WindowId { get; init; }
    public required IReadOnlyList<WorkspaceEditOperation> Operations { get; init; }
    public string? SourceEditorId { get; init; }
    public Uri? SourceResource { get; init; }
    public int? SourceDocumentVersion { get; init; }
    public long? SourceSessionId { get; init; }
    public bool UndoStopBefore { get; init; } = true;
    public bool UndoStopAfter { get; init; } = true;
    public WorkspaceEditEndOfLine? SetEndOfLine { get; init; }
    public string? Source { get; init; }
    public string? UndoGroupId { get; init; }
    public bool RequireExpectedVersion { get; init; }
    public bool AllowUnopenedTargets { get; init; }

    /// <summary>
    /// Creates a transaction for TextEditor.edit ($tryApplyEdits), preserving editorId,
    /// documentVersionId, undoStopBefore/After, and optional setEndOfLine without dropping options.
    /// </summary>
    public static WorkspaceEditRequest FromTextEditorEdit(
        string windowId,
        string editorId,
        Uri resource,
        int documentVersionId,
        IReadOnlyList<WorkspaceTextEdit> edits,
        bool undoStopBefore = true,
        bool undoStopAfter = true,
        WorkspaceEditEndOfLine? setEndOfLine = null,
        string? source = "textEditor.edit",
        string? undoGroupId = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(windowId);
        ArgumentException.ThrowIfNullOrEmpty(editorId);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(edits);

        var operations = new WorkspaceEditOperation[edits.Count];
        for (int i = 0; i < edits.Count; i++)
        {
            operations[i] = WorkspaceEditOperation.Text(
                new WorkspaceTextEditEntry(resource, edits[i], documentVersionId, undoGroupId));
        }

        return new WorkspaceEditRequest
        {
            WindowId = windowId,
            Operations = operations,
            SourceEditorId = editorId,
            SourceResource = resource,
            SourceDocumentVersion = documentVersionId,
            UndoStopBefore = undoStopBefore,
            UndoStopAfter = undoStopAfter,
            SetEndOfLine = setEndOfLine,
            Source = source,
            UndoGroupId = undoGroupId,
            RequireExpectedVersion = true,
        };
    }
}

public enum WorkspaceEditFailureReason
{
    None = 0,
    UnsupportedOperation = 1,
    TargetNotFound = 2,
    TargetDisposed = 3,
    TargetMismatch = 4,
    WindowMismatch = 5,
    ReadOnly = 6,
    MirrorOutOfSync = 7,
    MissingExpectedVersion = 8,
    ConflictingExpectedVersions = 9,
    VersionMismatch = 10,
    InvalidRange = 11,
    SurrogatePairBoundary = 12,
    OverlappingRanges = 13,
    InvalidText = 14,
    InvalidEndOfLine = 15,
    CommitFailed = 16,
    SessionMismatch = 17,
}

public sealed record WorkspaceEditDocumentBatch(
    Uri CanonicalUri,
    int ExpectedArcVersion,
    int? ExpectedHostMirrorVersion,
    bool VersionVerified,
    int WorkingCopyVersionAtPlan,
    IReadOnlyList<WorkspaceTextEdit> Edits,
    bool UndoStopBefore,
    bool UndoStopAfter,
    WorkspaceEditEndOfLine? SetEndOfLine,
    string? Source,
    string? UndoGroupId);

public sealed record WorkspaceEditValidationResult(
    bool IsValid,
    WorkspaceEditFailureReason FailureReason,
    string? Message = null,
    int? FailedEditIndex = null)
{
    public static WorkspaceEditValidationResult Valid() => new(true, WorkspaceEditFailureReason.None);

    public static WorkspaceEditValidationResult Invalid(
        WorkspaceEditFailureReason reason,
        string message,
        int? failedEditIndex = null) =>
        new(false, reason, message, failedEditIndex);
}

public sealed record WorkspaceEditCommitResult(
    bool Applied,
    bool Changed,
    int VersionBefore,
    int VersionAfter,
    int AlternativeVersionAfter,
    WorkspaceEditFailureReason FailureReason = WorkspaceEditFailureReason.None,
    string? Message = null,
    int? FailedEditIndex = null);

public sealed record WorkspaceEditFilePreview(
    Uri CanonicalUri,
    int EditCount,
    bool IsCurrentlyOpen,
    int? ExpectedVersion,
    IReadOnlyList<WorkspaceTextEdit> Edits);

public sealed record WorkspaceEditPreviewPlan(
    IReadOnlyList<WorkspaceEditFilePreview> Files,
    int TotalEditCount,
    bool HasUnsupportedOperations,
    int? UnsupportedOperationIndex = null,
    string? UnsupportedOperationReason = null)
{
    public int FileCount => Files.Count;
    public int UnopenedFileCount => Files.Count(static f => !f.IsCurrentlyOpen);
    public bool RequiresUnopenedTargets => UnopenedFileCount > 0;
}

public sealed record WorkspaceEditTargetOutcome(
    Uri CanonicalUri,
    bool VersionVerified,
    int? ExpectedHostMirrorVersion,
    bool Changed,
    int ArcVersionBefore,
    int ArcVersionAfter,
    int AlternativeVersionAfter,
    bool WasAlreadyOpen = true);

public sealed record WorkspaceEditExecutionResult(
    bool Applied,
    bool Changed,
    WorkspaceEditFailureReason FailureReason,
    string? Message,
    bool RequiresResync,
    Uri? FailedResource,
    int? FailedOperationIndex,
    IReadOnlyList<WorkspaceEditTargetOutcome> Targets,
    IReadOnlyList<Uri>? RolledBackTargets = null,
    IReadOnlyList<Uri>? UnrecoverableTargets = null)
{
    public static WorkspaceEditExecutionResult Succeeded(bool changed, IReadOnlyList<WorkspaceEditTargetOutcome> targets) =>
        new(true, changed, WorkspaceEditFailureReason.None, null, false, null, null, targets);

    public static WorkspaceEditExecutionResult Rejected(
        WorkspaceEditFailureReason reason,
        string message,
        Uri? failedResource = null,
        int? failedOperationIndex = null,
        bool requiresResync = false,
        IReadOnlyList<Uri>? rolledBackTargets = null,
        IReadOnlyList<Uri>? unrecoverableTargets = null) =>
        new(false, false, reason, message, requiresResync, failedResource, failedOperationIndex, [], rolledBackTargets, unrecoverableTargets);
}

/// <summary>
/// UI-thread document adapter bridged by AwA.Code.Desktop to WorkingCopy + EditorDocument + Host mirror state.
/// </summary>
public interface IWorkspaceEditDocument
{
    Uri CanonicalUri { get; }
    string WindowId { get; }
    long SessionId => 0;
    bool WasAlreadyOpen => true;
    bool IsDisposed { get; }
    bool IsWritable { get; }
    int HostMirrorVersion { get; }
    int WorkingCopyVersion { get; }
    int EditorDocumentVersion { get; }
    bool IsMirrorSynchronized { get; }
    WorkspaceEditEndOfLine EndOfLine { get; }

    WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch);
    WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch);
    bool TryRollbackLastCommit() => false;
}

public interface IWorkspaceEditTargetResolver
{
    IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri);
    IWorkspaceEditDocument? ResolveByEditorId(string editorId);
}
